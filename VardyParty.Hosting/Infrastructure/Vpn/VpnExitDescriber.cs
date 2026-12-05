using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// Names the WireGuard exit for the video-info panel. The device name and the
/// relay address come from the loaded profile, so they show as soon as Use
/// VPN is on, with no network call. The relay hostname, city and country come
/// from the provider's public relay list, fetched through the VPN-aware
/// transport (fail-closed while reconnecting, never while VPN is off) and
/// cached for hours. Fail-silent: a failed fetch keeps the profile-only
/// description and retries after <see cref="FailureRetry"/>.
/// </summary>
public sealed class VpnExitDescriber : IVpnExitDescriber
{
    public const string HttpName = "VpnRelayList";

    public static readonly Uri RelayListUri = new("https://api.mullvad.net/public/relays/wireguard/v2");

    public static readonly TimeSpan RelayListTtl = TimeSpan.FromHours(12);

    public static readonly TimeSpan FailureRetry = TimeSpan.FromMinutes(1);

    private readonly IHttpClientFactory _factory;
    private readonly IVpnCoordinator _coordinator;
    private readonly IVpnProfileStore _profileStore;
    private readonly ILogger<VpnExitDescriber> _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private string? _deviceName;
    private string? _endpointHost;
    private string? _peerPublicKey;
    private IReadOnlyList<MullvadRelay>? _relays;
    private DateTimeOffset _relaysAt = DateTimeOffset.MinValue;
    private DateTimeOffset _failedAt = DateTimeOffset.MinValue;
    private Task? _inFlight;

    public VpnExitDescriber(
        IHttpClientFactory factory,
        IVpnCoordinator coordinator,
        IVpnProfileStore profileStore,
        ILogger<VpnExitDescriber> logger,
        TimeProvider? time = null)
    {
        _factory = factory;
        _coordinator = coordinator;
        _profileStore = profileStore;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        coordinator.Changed += () => Updated?.Invoke();
    }

    public event Action? Updated;

    public VpnExitDescription? Current
    {
        get
        {
            if (!_coordinator.Enabled)
            {
                return null;
            }

            lock (_gate)
            {
                if (_deviceName is null && _endpointHost is null)
                {
                    return null;
                }

                var relay = _relays is null ? null : MullvadRelayList.Find(_relays, _peerPublicKey, _endpointHost);
                return new VpnExitDescription(
                    _deviceName,
                    _endpointHost,
                    relay?.Hostname,
                    relay?.City,
                    relay?.Country);
            }
        }
    }

    public async Task EnsureFreshAsync(CancellationToken cancellationToken = default)
    {
        if (!_coordinator.Enabled)
        {
            return;
        }

        await LoadIdentityAsync(cancellationToken).ConfigureAwait(false);

        Task? fetch = null;
        lock (_gate)
        {
            if (_inFlight is not null)
            {
                fetch = _inFlight;
            }
            else if (ShouldFetchUnlocked())
            {
                fetch = _inFlight = FetchAsync(cancellationToken);
                if (fetch.IsCompleted)
                {
                    _inFlight = null;
                }
            }
        }

        if (fetch is not null)
        {
            await fetch.ConfigureAwait(false);
        }
    }

    private bool ShouldFetchUnlocked()
    {
        // Never fetch when VPN is off: that would go direct. While
        // reconnecting the transport is fail-closed, so a fetch just fails.
        if (_coordinator.ConnectionState == VpnConnectionState.Off
            || (_peerPublicKey is null && _endpointHost is null))
        {
            return false;
        }

        var now = _time.GetUtcNow();
        if (_relays is not null && now - _relaysAt < RelayListTtl)
        {
            return false;
        }

        return now - _failedAt >= FailureRetry;
    }

    private async Task LoadIdentityAsync(CancellationToken cancellationToken)
    {
        string? conf;
        try
        {
            conf = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "VPN exit describer could not read the profile");
            return;
        }

        var device = WireGuardConfDiagnostics.DescribeDeviceName(conf);
        var host = WireGuardConfDiagnostics.DescribeEndpointHost(conf);
        var key = WireGuardConfDiagnostics.DescribePeerPublicKey(conf);
        bool changed;
        lock (_gate)
        {
            changed = !string.Equals(device, _deviceName, StringComparison.Ordinal)
                || !string.Equals(host, _endpointHost, StringComparison.Ordinal)
                || !string.Equals(key, _peerPublicKey, StringComparison.Ordinal);
            _deviceName = device;
            _endpointHost = host;
            _peerPublicKey = key;
        }

        if (changed)
        {
            Updated?.Invoke();
        }
    }

    private async Task FetchAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var client = _factory.CreateClient(HttpName);
            using var request = new HttpRequestMessage(HttpMethod.Get, RelayListUri);
            request.Headers.TryAddWithoutValidation("User-Agent", "VardyParty-Client");
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            var relays = MullvadRelayList.Parse(document.RootElement);
            lock (_gate)
            {
                _relays = relays;
                _relaysAt = _time.GetUtcNow();
            }

            var current = Current;
            _logger.LogInformation(
                "VPN exit: {Device} via {Exit}",
                current?.DeviceName ?? "(no device name)",
                current?.ExitLabel ?? "(relay not in the list)");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or TaskCanceledException or InvalidOperationException)
        {
            lock (_gate)
            {
                _failedAt = _time.GetUtcNow();
            }

            _logger.LogInformation("VPN relay list fetch failed ({Message}); showing the profile's relay address", ex.Message);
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
}
