using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// Cached public-IP geolocation for the active WireGuard exit. The HTTP call goes
/// through the VPN-aware transport (see <c>VardyPartyHttpClientServiceCollectionExtensions</c>)
/// and only runs while <see cref="IVpnCoordinator.ConnectionState"/> is
/// <see cref="VpnConnectionState.Connected"/> so the device's real ISP IP is
/// never sent when VPN is off. Fail-silent: any error just leaves the old value
/// (or null) and waits out the cache TTL before retrying.
/// </summary>
public sealed class GeoLocationProbe : IGeoLocationProbe
{
    public const string HttpName = "GeoProbe";

    /// <summary>Generic IP/geo JSON — any WireGuard exit.</summary>
    private static readonly Uri GenericProbeUri = new("https://ifconfig.co/json");

    /// <summary>
    /// Provider exit-assert geo URL — only when the loaded conf Endpoint is a
    /// Mullvad relay (same rule as LocalService self-test).
    /// </summary>
    private static readonly Uri ProviderExitAssertUri = new("https://am.i.mullvad.net/json");

    /// <summary>At most one probe per TTL while Connected.</summary>
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly IHttpClientFactory _factory;
    private readonly IVpnCoordinator _coordinator;
    private readonly IVpnProfileStore? _profileStore;
    private readonly ILogger<GeoLocationProbe> _logger;
    private readonly object _gate = new();
    private GeoLocation? _current;
    private DateTimeOffset _probedAt = DateTimeOffset.MinValue;
    private Task? _inFlight;
    private long _generation;

    public GeoLocationProbe(
        IHttpClientFactory factory,
        IVpnClientTransport vpn,
        IVpnCoordinator coordinator,
        ILogger<GeoLocationProbe> logger,
        IVpnProfileStore? profileStore = null)
    {
        _factory = factory;
        _coordinator = coordinator;
        _profileStore = profileStore;
        _logger = logger;
        // A tunnel dialer change switches the exit — drop the old location so
        // the next overlay refresh re-probes instead of showing the previous exit.
        vpn.Changed += ResetCachedLocation;
        coordinator.Changed += OnCoordinatorChanged;
    }

    public GeoLocation? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public event Action? Updated;

    public Task EnsureFreshAsync(CancellationToken cancellationToken = default)
    {
        if (_coordinator.ConnectionState != VpnConnectionState.Connected)
        {
            return Task.CompletedTask;
        }

        lock (_gate)
        {
            if (_coordinator.ConnectionState != VpnConnectionState.Connected)
            {
                return Task.CompletedTask;
            }

            if (_inFlight is not null)
                return _inFlight;

            if (DateTimeOffset.UtcNow - _probedAt < CacheTtl)
                return Task.CompletedTask;

            var generation = _generation;
            var task = ProbeAndStoreAsync(generation, cancellationToken);
            _inFlight = task;
            // A synchronously-completing probe already ran its finally (which
            // cleared _inFlight) before we assigned the task; do not resurrect it.
            if (task.IsCompleted)
                _inFlight = null;
            return task;
        }
    }

    private void OnCoordinatorChanged()
    {
        if (_coordinator.ConnectionState == VpnConnectionState.Off)
        {
            ResetCachedLocation();
        }
    }

    private void ResetCachedLocation()
    {
        bool hadLocation;
        lock (_gate)
        {
            hadLocation = _current is not null;
            _current = null;
            _probedAt = DateTimeOffset.MinValue;
            _generation++;
        }

        if (hadLocation)
        {
            Updated?.Invoke();
        }
    }

    private async Task ProbeAndStoreAsync(long generation, CancellationToken cancellationToken)
    {
        try
        {
            var result = await ProbeAsync(cancellationToken);
            lock (_gate)
            {
                // A tunnel toggle or VPN turn-off during the request bumps the
                // generation; the result describes an old or non-VPN exit and
                // must not be shown.
                if (generation == _generation && _coordinator.ConnectionState == VpnConnectionState.Connected)
                {
                    if (result is not null)
                        _current = result;

                    _probedAt = DateTimeOffset.UtcNow;
                }
            }
        }
        catch (Exception ex)
        {
            // Stamped so a dead network does not retry on every overlay tick.
            lock (_gate)
            {
                if (generation == _generation)
                    _probedAt = DateTimeOffset.UtcNow;
            }

            // Information, not Debug: release logs need to say why the
            // video-info panel has no Location line.
            _logger.LogInformation("Geo-location probe failed: {Message}", ex.Message);
        }
        finally
        {
            lock (_gate)
            {
                _inFlight = null;
            }

            Updated?.Invoke();
        }
    }

    private async Task<GeoLocation?> ProbeAsync(CancellationToken cancellationToken)
    {
        var probeUri = await ResolveProbeUriAsync(cancellationToken).ConfigureAwait(false);
        using var client = _factory.CreateClient(HttpName);
        using var request = new HttpRequestMessage(HttpMethod.Get, probeUri);
        request.Headers.TryAddWithoutValidation("User-Agent", "VardyParty-Client");
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
        var root = document.RootElement;

        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.True)
            return null;

        var city = Get(root, "city");
        var region = Get(root, "region");
        var country = Get(root, "country")
            ?? Get(root, "country_name")
            ?? Get(root, "country_iso");
        var ip = Get(root, "ip");

        var label = string.Join(", ", new[] { city, region, country }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (string.IsNullOrWhiteSpace(label))
            return null;

        return new GeoLocation(ip, label);
    }

    private async Task<Uri> ResolveProbeUriAsync(CancellationToken cancellationToken)
    {
        if (_profileStore is null)
        {
            return GenericProbeUri;
        }

        try
        {
            var conf = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (WireGuardConfDiagnostics.LooksLikeMullvadRelay(conf))
            {
                return ProviderExitAssertUri;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            // Fall through to the generic probe.
        }

        return GenericProbeUri;
    }

    private static string? Get(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
