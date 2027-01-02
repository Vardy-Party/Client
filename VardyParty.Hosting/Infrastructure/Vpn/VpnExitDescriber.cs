using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// Names the WireGuard exit for the video-info panel. The device name and the
/// relay address come from the profile in use: this device's own, loaded with
/// no network call, or the one the other device runs, as local-service reports it. The relay hostname, city and country come
/// from the provider's public relay list, fetched through the VPN while a
/// verified exit exists and directly otherwise (Client#457), and cached for
/// hours. The panel never fetches it while VPN is off. Fail-silent: a failed fetch keeps the profile-only
/// description and retries after <see cref="FailureRetry"/>. One fetch is
/// shared by every caller and runs on the describer's own lifetime and
/// <see cref="FetchTimeout"/>, never on a caller's token, so one overlay
/// closing cannot fail it for the others. <see cref="EnsureFreshAsync"/>
/// never throws, so heads can call it fire-and-forget.
/// </summary>
public sealed class VpnExitDescriber : IVpnExitDescriber, IVpnRelayList, IDisposable
{
    public const string HttpName = "VpnRelayList";

    public static readonly Uri RelayListUri = new("https://api.mullvad.net/public/relays/wireguard/v2");

    public static readonly TimeSpan RelayListTtl = TimeSpan.FromHours(12);

    public static readonly TimeSpan FailureRetry = TimeSpan.FromMinutes(1);

    /// <summary>Whole relay-list fetch, also the named HttpClient's timeout.</summary>
    public static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(15);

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
    private readonly CancellationTokenSource _disposed = new();
    private int _disposeCalls;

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
        coordinator.Changed += OnCoordinatorChanged;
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

                var relay = _relays is null ? null : WireGuardRelayList.Find(_relays, _peerPublicKey, _endpointHost);
                return new VpnExitDescription(
                    _deviceName,
                    _endpointHost,
                    relay?.Hostname,
                    relay?.City,
                    relay?.Country);
            }
        }
    }

    /// <summary>A switched profile is named at once (Client#268): reread it, without fetching anything.</summary>
    private void OnCoordinatorChanged()
    {
        Updated?.Invoke();
        bool loaded;
        lock (_gate)
        {
            loaded = _deviceName is not null || _endpointHost is not null;
        }

        // Nothing read yet means nothing can be stale: the panel reads it when it opens.
        if (loaded && _coordinator.Enabled && !_disposed.IsCancellationRequested)
        {
            _ = ReloadIdentityQuietlyAsync();
        }
    }

    private async Task ReloadIdentityQuietlyAsync()
    {
        try
        {
            await LoadIdentityAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "VPN exit describer could not reread the profile");
        }
    }

    public async Task EnsureFreshAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!_coordinator.Enabled || _disposed.IsCancellationRequested)
            {
                return;
            }

            await LoadIdentityAsync(cancellationToken).ConfigureAwait(false);

            Task? fetch;
            lock (_gate)
            {
                fetch = _inFlight;
                if (fetch is null && ShouldFetchUnlocked())
                {
                    // Started on the pool, so it never runs (or raises
                    // Updated) under this lock; its finally clears _inFlight
                    // only after this assignment because it needs the lock.
                    fetch = _inFlight = Task.Run(FetchAsync);
                }
            }

            if (fetch is not null)
            {
                // The caller's token only ends this caller's wait.
                await fetch.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _disposed.IsCancellationRequested)
        {
            // The caller stopped waiting (overlay closed) or the app is closing.
        }
        catch (Exception ex)
        {
            // Fire-and-forget callers: never leave an unobserved exception.
            _logger.LogWarning(ex, "VPN exit description refresh failed");
        }
    }

    public async Task<IReadOnlyList<MullvadRelay>?> GetRelaysAsync(CancellationToken cancellationToken = default)
    {
        Task? fetch;
        lock (_gate)
        {
            fetch = _inFlight;
            var now = _time.GetUtcNow();
            // Does not wait for the VPN (Client#457): a start needs it before the tunnel is up.
            if (fetch is null
                && !_disposed.IsCancellationRequested
                && (_relays is null || now - _relaysAt >= RelayListTtl)
                && now - _failedAt >= FailureRetry)
            {
                fetch = _inFlight = Task.Run(FetchAsync);
            }
        }

        if (fetch is not null)
        {
            await fetch.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        lock (_gate)
        {
            return _relays;
        }
    }

    /// <summary>Safe to repeat: the container disposes it once per registration that resolved it.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeCalls, 1) == 1)
        {
            return;
        }

        _coordinator.Changed -= OnCoordinatorChanged;
        _disposed.Cancel();
        _disposed.Dispose();
    }

    private bool ShouldFetchUnlocked()
    {
        // Never fetch when VPN is off: nothing to name, and it would go direct.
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
        // Another device's exit is named by its profile, never by the one saved here (Client#391).
        if (_coordinator.RemoteProfileInUse is { } inUse)
        {
            SetIdentity(inUse.DeviceName, inUse.EndpointHost, null);
            return;
        }

        // Client#550: the running tunnel is named from what it was started on; the saved profile keeps the
        // previous server until the new one has carried traffic.
        var conf = _coordinator.RunningProfile;
        if (conf is null)
        {
            try
            {
                var saved = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(false);
                // A tunnel that started during the read wins: a later reload may already have named it.
                conf = _coordinator.RunningProfile ?? saved;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                _logger.LogDebug(ex, "VPN exit describer could not read the profile");
                return;
            }
        }

        SetIdentity(
            WireGuardConfDiagnostics.DescribeDeviceName(conf),
            WireGuardConfDiagnostics.DescribeEndpointHost(conf),
            WireGuardConfDiagnostics.DescribePeerPublicKey(conf));
    }

    private void SetIdentity(string? device, string? host, string? key)
    {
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
            // Client#457: a server move is logged too, not only a fresh relay list.
            if (Current is { RelayHostname: not null } exit)
            {
                _logger.LogInformation("VPN exit: {Device} via {Exit}", exit.DeviceName ?? "(no device name)", exit.ExitLabel);
            }

            Updated?.Invoke();
        }
    }

    private async Task FetchAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(FetchTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token, timeout.Token);
            var cancellationToken = linked.Token;
            using var client = _factory.CreateClient(HttpName);
            using var request = new HttpRequestMessage(HttpMethod.Get, RelayListUri);
            request.Headers.TryAddWithoutValidation("User-Agent", "VardyParty-Client");
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            var relays = WireGuardRelayList.Parse(document.RootElement);
            lock (_gate)
            {
                _relays = relays;
                _relaysAt = _time.GetUtcNow();
            }

            // Null when the list was read before any tunnel was up: there is no exit to name yet.
            if (Current is { } current)
            {
                _logger.LogInformation(
                    "VPN exit: {Device} via {Exit}",
                    current.DeviceName ?? "(no device name)",
                    current.ExitLabel ?? "(relay not in the list)");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidOperationException)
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
