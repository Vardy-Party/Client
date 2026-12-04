using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.Ports;

namespace VardyParty.Hosting;

public sealed record VpnExitBinding(string Host, int Port);

public interface IVpnExitHost
{
    Task<VpnExitBinding> StartAsync(IVpnDialer dialer, string serviceBaseUrl, CancellationToken cancellationToken);

    void UseToken(string token);

    Task StopAsync();
}

public sealed class LanVpnExitHost(IVpnLanAddress lan) : IVpnExitHost
{
    private VpnExitProxy? _proxy;

    public Task<VpnExitBinding> StartAsync(IVpnDialer dialer, string serviceBaseUrl, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        var host = lan.Select(serviceBaseUrl);
        var address = System.Net.IPAddress.Parse(host);
        _proxy?.Stop();
        _proxy = VpnExitProxy.Start(address, 0, "", dialer);
        return Task.FromResult(new VpnExitBinding(address.ToString(), _proxy.LocalEndpoint.Port));
    }

    public void UseToken(string token) => _proxy?.UseToken(token);

    public async Task StopAsync()
    {
        var proxy = _proxy;
        _proxy = null;
        if (proxy is not null)
        {
            await proxy.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Dialer that refuses every connection. Installed when VPN is on but no exit
/// is currently available (watching client still has no tunnel token, or the
/// local wireproxy is being restarted) so callers fail closed rather than
/// dialing direct over the local network.
/// </summary>
public sealed class FailClosedDialer : IVpnDialer
{
    public static readonly FailClosedDialer Instance = new();

    public Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken) =>
        throw new IOException("VPN tunnel is not connected.");
}

/// <summary>
/// Runs the in-app Mullvad WireGuard tunnel for this device's own internet
/// connections (API, playlists, video segments) and, when a local-service is
/// reachable on the LAN, supplies the profile and acts as the LAN exit so
/// local-service scrapes and watching clients share the exact same Mullvad
/// exit IP. Android TV supplies from the profile the local-service already
/// holds (<c>GET /vpn/profile</c>) and never asks for a file. The private key
/// is never logged.
/// </summary>
public sealed class VpnCoordinator : IVpnCoordinator, IDisposable
{
    private readonly IVpnDirectory _directory;
    private readonly IVpnExitHost _exit;
    private readonly IVpnCarrierHost _carrier;
    private readonly IVpnTunnelProgram _tunnel;
    private readonly IVpnSupplyGate _supply;
    private readonly VpnClientTransport? _transport;
    private readonly IVpnProfileStore _profileStore;
    private readonly IVpnUsePreferencesStore? _usePreferences;
    private bool _useVpn;
    private readonly ILogger<VpnCoordinator> _logger;
    private const int WireProxyHttpPort = 25345;
    private readonly CancellationTokenSource _watch = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _conf;
    private bool _weAreExit;
    private bool _attachedToLocalService;
    private int _activeLocalTunnelPort;
    private string? _exitHost;
    private int? _exitPort;
    private string? _tunnelToken;
    private string? _remoteExitHost;
    private int? _remoteExitPort;
    private string? _remoteTunnelToken;
    private string? _lastError;
    /// <summary>Next time a standalone device may retry a deferred exit attach (60s backoff).</summary>
    private DateTimeOffset _nextDeferredAttachUtc = DateTimeOffset.MinValue;
    /// <summary>
    /// True once this device is committed to an exit in this process: it owns
    /// the exit, or it installed a route through another device's exit. Outages
    /// then fail closed (nothing goes direct). A device that has never adopted
    /// an exit is direct by definition: it stays off, shows why, and never
    /// escalates to <see cref="Enabled"/> on the strength of a snapshot alone.
    /// Set where the route is installed (<see cref="UseRemoteTransportIfChanged"/>
    /// and the end of supply), reset in <see cref="ClearExit"/>. The latch is
    /// per process: after a restart a device is never-adopted until its first
    /// complete snapshot.
    /// </summary>
    private bool _hasAdoptedExit;
    /// <summary>The route currently installed is the blocking dialer, not a tunnel.</summary>
    private volatile bool _failClosedInstalled;
    /// <summary>The <see cref="ConnectionState"/> subscribers were last told about.</summary>
    private int _publishedState = (int)VpnConnectionState.Off;
    private long _changeCount;
    private int _restartInProgress;
    private int _started;
    private Task _watchTask = Task.CompletedTask;
    private readonly TimeSpan _pollInterval;
    private readonly TunnelRestartBackoff _restartBackoff = new();

    public VpnCoordinator(
        IVpnDirectory directory,
        IVpnExitHost exit,
        IVpnCarrierHost carrier,
        IVpnTunnelProgram tunnel,
        IVpnSupplyGate? supply = null,
        ILogger<VpnCoordinator>? logger = null,
        VpnClientTransport? transport = null,
        IVpnProfileStore? profileStore = null,
        TimeSpan? pollInterval = null,
        IVpnUsePreferencesStore? usePreferences = null)
    {
        _directory = directory;
        _exit = exit;
        _carrier = carrier;
        _tunnel = tunnel;
        _supply = supply ?? new FixedVpnSupplyGate(true);
        _transport = transport;
        _profileStore = profileStore ?? new InMemoryVpnProfileStore();
        _usePreferences = usePreferences;
        _useVpn = usePreferences?.LoadUseVpn() ?? true;
        _logger = logger ?? NullLogger<VpnCoordinator>.Instance;
        _pollInterval = pollInterval is { } interval && interval > TimeSpan.Zero
            ? interval
            : TimeSpan.FromSeconds(5);
        _tunnel.ExitedUnexpectedly += OnTunnelExitedUnexpectedly;
    }

    public bool Enabled { get; private set; }

    public bool CanSupply => _supply.CanSupply;

    public string Status { get; private set; } = "";

    /// <summary>
    /// Derived from the facts instead of set at each call site, so no site can
    /// be missed: off when not enabled; reconnecting whenever the fail-closed
    /// dialer is installed (tunnel crash restart, displaced owner, and an
    /// adopted device waiting for a token or failing its exit check); connected
    /// once a real dialer is back. A never-adopted device never installs the
    /// blocking dialer, so it is never reconnecting. Every transition raises
    /// <see cref="Changed"/> (see <see cref="PublishStateIfMoved"/>).
    /// </summary>
    public VpnConnectionState ConnectionState =>
        !Enabled
            ? VpnConnectionState.Off
            : _failClosedInstalled
                ? VpnConnectionState.Reconnecting
                : VpnConnectionState.Connected;

    public event Action? Changed;

    public event Action? ProfileRequested;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _watchTask = WatchAsync(_watch.Token);
    }

    /// <summary>
    /// Turns Use VPN on or off for this device. Off is per-Client: the exit
    /// owner (the supplier attached to the local-service) stops the shared
    /// exit; any other device (e.g. Android TV) only detaches its own route
    /// and persists "off", leaving the shared exit up for the other devices.
    /// The persisted opt-out stops the 5s poll from silently re-adopting.
    /// On is device-dependent: a supplier starts its own tunnel. With no
    /// profile on this device it takes the one the local-service holds
    /// (<c>GET /vpn/profile</c>). A head that can prompt asks for a file when
    /// neither store has one; Android TV cannot prompt and reports that no
    /// profile is available. A device that cannot supply probes the
    /// local-service and adopts the exit another device runs, or reports why
    /// there is none. The 5s poll only adopts and watches; supply happens here.
    /// </summary>
    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (!enabled)
        {
            await DisableAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        // Explicit ON clears a persisted opt-out before probing/supplying, so
        // the poll below is allowed to adopt.
        SetUseVpn(true);

        if (!CanSupply)
        {
            await ProbeForExitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        // Check whether another device is already supplying a live exit before
        // loading or supplying our own profile so turning a capable client back
        // on re-adopts the shared exit instead of taking it over.
        VpnSnapshot? snapshot = null;
        try
        {
            snapshot = await _directory.GetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            // No local-service reachable; fall back to local profile / standalone mode.
        }

        if (HasLiveExit(snapshot))
        {
            await ProbeForExitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(_conf))
        {
            _conf = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(_conf))
        {
            _conf = await FetchProfileFromServiceAsync(cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(_conf))
        {
            if (_supply.CanPromptForProfile)
            {
                SetStatus("Choose a WireGuard profile.");
                ProfileRequested?.Invoke();
            }
            else
            {
                SetStatus(NoExitAvailableStatus(snapshot));
            }

            return;
        }

        await SupplyProfileAsync(_conf, cancellationToken).ConfigureAwait(false);
    }

    public async Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default)
    {
        if (!CanSupply)
        {
            SetStatus("This device cannot supply a WireGuard profile.");
            return;
        }

        SetUseVpn(true);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var stored = false;
        try
        {
            _lastError = null;
            await StopLocalTunnelAsync().ConfigureAwait(false);
            ClearExit();
            ClearRemoteTransport();
            Enabled = false;

            await _tunnel.StartAsync(conf, WireProxyHttpPort, cancellationToken).ConfigureAwait(false);
            var boundPort = _tunnel.HttpPort > 0 ? _tunnel.HttpPort : WireProxyHttpPort;
            _activeLocalTunnelPort = boundPort;
            _conf = conf;
            await _profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);

            // Route this device's own internet traffic through the local Mullvad tunnel immediately.
            UseRoute(new WireProxyDialer(boundPort));

            var hasLocalService = await TryProbeLocalServiceAsync(cancellationToken).ConfigureAwait(false);
            if (!hasLocalService)
            {
                _weAreExit = true;
                _hasAdoptedExit = true;
                _attachedToLocalService = false;
                Enabled = true;
                _logger.LogInformation("VPN is on in standalone mode on this device (no local-service found)");
                SetStatus("VPN is on (this device).");
                return;
            }

            var (binding, storedSnapshot, enabled) = await AttachExitToLocalServiceAsync(conf, boundPort, cancellationToken)
                .ConfigureAwait(false);
            stored = true;

            _weAreExit = true;
            _hasAdoptedExit = true;
            _attachedToLocalService = true;
            _exitHost = binding.Host;
            _exitPort = binding.Port;
            _tunnelToken = enabled.TunnelToken;
            Enabled = true;
            _logger.LogInformation(
                "VPN exit is {ExitDevice} via {ServerLabel}",
                enabled.ExitDevice ?? storedSnapshot.ExitDevice,
                enabled.ServerLabel ?? storedSnapshot.ServerLabel);
            SetStatus(ExitStatus(enabled.ExitDevice ?? storedSnapshot.ExitDevice));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            if (stored)
            {
                try
                {
                    await _directory.DisableAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // The profile was not enabled.
                }
            }

            await StopLocalTunnelAsync().ConfigureAwait(false);
            ClearExit();
            ClearRemoteTransport();
            Enabled = false;
            _lastError = ex.Message;
            _logger.LogWarning(ex, "WireGuard VPN startup failed");
            SetStatus(ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default) =>
        RefreshCoreAsync(userRequestedOn: false, cancellationToken);

    /// <summary>
    /// The user asked to turn VPN on from a device that cannot supply a
    /// profile. Probe the local-service exactly as the poll does, then make
    /// sure the switch hears about the outcome even when neither
    /// <see cref="Enabled"/> nor <see cref="Status"/> moved (otherwise the
    /// two-way-bound switch would stay on while VPN is off).
    /// </summary>
    private async Task ProbeForExitAsync(CancellationToken cancellationToken)
    {
        var before = Interlocked.Read(ref _changeCount);
        try
        {
            await RefreshCoreAsync(userRequestedOn: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "VPN probe from a device that cannot supply failed");
            SetStatus("VPN exit is not available.");
        }

        if (Interlocked.Read(ref _changeCount) == before)
        {
            Changed?.Invoke();
        }
    }

    private async Task RefreshCoreAsync(bool userRequestedOn, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Standalone mode (this device is running local wireproxy without local-service):
            // keep local VPN active, and attach to local-service if it appears on the LAN.
            if (_weAreExit && !_attachedToLocalService)
            {
                if (DateTimeOffset.UtcNow < _nextDeferredAttachUtc
                    || string.IsNullOrWhiteSpace(_conf)
                    || _activeLocalTunnelPort <= 0)
                {
                    return;
                }

                if (!await TryProbeLocalServiceAsync(cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                // Never take over a live exit owned by another device.
                try
                {
                    var current = await _directory.GetAsync(cancellationToken).ConfigureAwait(false);
                    if (HasLiveExit(current))
                    {
                        _nextDeferredAttachUtc = DateTimeOffset.UtcNow.AddMinutes(1);
                        return;
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
                {
                    _nextDeferredAttachUtc = DateTimeOffset.UtcNow.AddMinutes(1);
                    return;
                }

                // Reserve before attaching so a failure backs off instead of
                // repeating a store/enable/disable cycle on every 5s tick.
                _nextDeferredAttachUtc = DateTimeOffset.UtcNow.AddMinutes(1);
                try
                {
                    var (binding, storedSnapshot, enabled) = await AttachExitToLocalServiceAsync(
                        _conf,
                        _activeLocalTunnelPort,
                        cancellationToken).ConfigureAwait(false);
                    _nextDeferredAttachUtc = DateTimeOffset.MinValue;
                    _attachedToLocalService = true;
                    _exitHost = binding.Host;
                    _exitPort = binding.Port;
                    _tunnelToken = enabled.TunnelToken;
                    SetEnabledState(true, ExitStatus(enabled.ExitDevice ?? storedSnapshot.ExitDevice));
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
                {
                    // Keep standalone client VPN running even if local-service attach fails transiently.
                    _logger.LogDebug(ex, "Deferred attach to local-service did not succeed; staying in standalone VPN mode");
                }

                return;
            }

            var snapshot = await _directory.GetAsync(cancellationToken).ConfigureAwait(false);

            if (!_useVpn)
            {
                // This device opted out (persisted). Do not adopt the exit and
                // do not tear anything down — stay off. Still read the
                // snapshot so the status can say that a profile is available
                // to use, instead of the bare "VPN is off.".
                _lastError = null;
                SetEnabledState(false, OffStatus(snapshot));
                return;
            }

            if (snapshot is null || !snapshot.Enabled)
            {
                await StopLocalTunnelAsync().ConfigureAwait(false);
                ClearExit();
                ClearRemoteTransport();
                SetEnabledState(
                    false,
                    _lastError ?? (userRequestedOn ? NoExitAvailableStatus(snapshot) : OffStatus(snapshot)));
                return;
            }

            _lastError = null;

            var stillOurExit = _weAreExit
                && _attachedToLocalService
                && _exitPort is not null
                && !string.IsNullOrWhiteSpace(_exitHost)
                && !string.IsNullOrWhiteSpace(_tunnelToken)
                && string.Equals(_exitHost, snapshot.ListenHost, StringComparison.Ordinal)
                && _exitPort == snapshot.ListenPort;

            var wasExitOwner = _weAreExit;
            if (wasExitOwner && !stillOurExit)
            {
                // Displaced owner: another device is now the exit. This device
                // was routing through Mullvad, so it must not go
                // direct while its own tunnel stops and the new route is built.
                UseRoute(FailClosedDialer.Instance);
                await StopLocalTunnelAsync(clearRoute: false).ConfigureAwait(false);
                ClearExit();
                _hasAdoptedExit = true;
            }

            if (stillOurExit)
            {
                RestoreOwnerRouteIfBlocked();
                var healthy = snapshot.ExitReady
                    && snapshot.CarrierConnected != false
                    && _carrier.IsConnected
                    && _carrier.Serves(_exitHost!, _exitPort!.Value, _tunnelToken!);
                if (healthy)
                {
                    SetEnabledState(true, ExitStatus(snapshot.ExitDevice));
                    return;
                }

                await _carrier.StopAsync().ConfigureAwait(false);
                await StartCarrierAsync(_exitHost!, _exitPort!.Value, _tunnelToken!, cancellationToken).ConfigureAwait(false);
                var ready = await _directory.MarkReadyAsync(true, _tunnelToken!, cancellationToken).ConfigureAwait(false);
                if (!ready)
                {
                    // Our local tunnel is up and routed; only the directory
                    // announcement is still pending, so stay "on".
                    SetEnabledState(true, "VPN is on. Exit is not ready yet.");
                    return;
                }

                SetEnabledState(true, ExitStatus(snapshot.ExitDevice));
                return;
            }

            if (!snapshot.ExitReady
                || string.IsNullOrWhiteSpace(snapshot.ListenHost)
                || snapshot.ListenPort is null
                || string.IsNullOrWhiteSpace(snapshot.TunnelToken))
            {
                await _carrier.StopAsync().ConfigureAwait(false);
                if (_hasAdoptedExit)
                {
                    // A device that already routes through the exit must not
                    // go direct because the exit is momentarily unreachable.
                    // Swap the route straight to the blocking dialer: clearing
                    // it first would leave a moment with no route (direct).
                    ForgetRemoteExit();
                    UseRoute(FailClosedDialer.Instance);
                    SetEnabledState(
                        true,
                        string.IsNullOrWhiteSpace(snapshot.TunnelToken)
                            ? "VPN is on. Waiting for a tunnel token; traffic is blocked."
                            : "VPN is on. Exit is not ready yet; traffic is blocked.");
                }
                else
                {
                    // Never adopted: nothing was routed, so stay direct and say why.
                    ClearRemoteTransport();
                    SetEnabledState(false, "VPN exit is not available.");
                }

                return;
            }

            var sameSocket = _carrier.IsConnected
                && _carrier.Serves(snapshot.ListenHost, snapshot.ListenPort.Value, snapshot.TunnelToken)
                && snapshot.CarrierConnected != false;
            if (!sameSocket)
            {
                await _carrier.StopAsync().ConfigureAwait(false);
                await StartCarrierAsync(
                    snapshot.ListenHost,
                    snapshot.ListenPort.Value,
                    snapshot.TunnelToken,
                    cancellationToken).ConfigureAwait(false);
            }

            UseRemoteTransportIfChanged(snapshot.ListenHost, snapshot.ListenPort.Value, snapshot.TunnelToken);
            SetEnabledState(true, ExitStatus(snapshot.ExitDevice));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            // A transient directory or carrier error must never send a device
            // that routes through an exit direct. Only an authoritative "off"
            // snapshot or the user's own Off clears the route.
            if (!_useVpn && !_weAreExit)
            {
                // Opted out by choice: a directory hiccup is not news here. The
                // profile text stays "off" either way.
                SetEnabledState(false, "VPN is off.");
            }
            else if (_weAreExit || _remoteExitHost is not null)
            {
                // Exit owner (keeps its tunnel dialer) or adopted watcher
                // (keeps its last route): status only.
                SetStatus($"VPN is on. {ex.Message} (retrying)");
            }
            else if (_hasAdoptedExit)
            {
                // Adopted, but the route was dropped (incomplete snapshot or an
                // earlier failure). Fail closed until the exit answers again.
                UseRoute(FailClosedDialer.Instance);
                // Drop the cached remote route so the next successful poll
                // reinstalls the real dialer instead of early-returning.
                _remoteExitHost = null;
                _remoteExitPort = null;
                _remoteTunnelToken = null;
                SetEnabledState(true, "VPN is on. Exit check failed; traffic is blocked.");
            }
            else
            {
                // Never adopted: stay direct, report the reason, leave Enabled alone.
                SetStatus(ex.Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _watch.Cancel();
        _tunnel.ExitedUnexpectedly -= OnTunnelExitedUnexpectedly;
        _transport?.Clear();
        try
        {
            _tunnel.StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // The tunnel process had already left.
        }

        if (_tunnel is IDisposable disposableTunnel)
        {
            try
            {
                disposableTunnel.Dispose();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                // The tunnel process had already left.
            }
        }

        try
        {
            _exit.StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // The LAN proxy had already left.
        }

        try
        {
            _carrier.StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or WebSocketException)
        {
            // The carrier socket had already left.
        }

        // Let a poll that is mid-refresh finish (it observes the cancelled
        // token) before the gate it holds is disposed.
        try
        {
            _watchTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // The loop only ends by cancellation.
        }

        _watch.Dispose();
        _gate.Dispose();
    }

    /// <summary>
    /// The device store is empty. Take the conf the local-service already
    /// holds and keep a copy on this device. The conf is never logged.
    /// A null result means there is nothing to supply.
    /// </summary>
    private async Task<string?> FetchProfileFromServiceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var conf = await _directory.FetchProfileAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(conf))
            {
                return null;
            }

            await _profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);
            return conf;
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException)
        {
            _logger.LogDebug(ex, "VPN profile could not be read from the local-service");
            return null;
        }
    }

    private async Task<bool> TryProbeLocalServiceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _directory.GetAsync(cancellationToken).ConfigureAwait(false);
            return !string.IsNullOrWhiteSpace(_directory.ServiceBaseUrl);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException)
        {
            return false;
        }
    }

    private async Task<(VpnExitBinding Binding, VpnSnapshot Stored, VpnSnapshot Enabled)> AttachExitToLocalServiceAsync(
        string conf,
        int boundPort,
        CancellationToken cancellationToken)
    {
        var binding = await _exit.StartAsync(
            new WireProxyDialer(boundPort),
            _directory.ServiceBaseUrl!,
            cancellationToken).ConfigureAwait(false);
        var storedSnapshot = await _directory.StoreAsync(conf, cancellationToken).ConfigureAwait(false);
        VpnSnapshot enabled;
        try
        {
            enabled = await _directory.EnableAsync(binding.Host, binding.Port, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(enabled.TunnelToken))
            {
                throw new InvalidOperationException("local-service did not provide a tunnel token.");
            }

            _exit.UseToken(enabled.TunnelToken);
            await StartCarrierAsync(binding.Host, binding.Port, enabled.TunnelToken, cancellationToken).ConfigureAwait(false);
            var exitReady = await _directory.MarkReadyAsync(true, enabled.TunnelToken, cancellationToken).ConfigureAwait(false);
            if (!exitReady)
            {
                throw new InvalidOperationException("VPN exit is not ready.");
            }
        }
        catch
        {
            try
            {
                await _directory.DisableAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // The profile was not enabled.
            }

            throw;
        }

        return (binding, storedSnapshot, enabled);
    }

    private async Task DisableAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // ONLY the supplier that is the exit of the local-service stops the
            // shared exit. Any other device (e.g. Android TV watching the exit)
            // only turns itself off: it detaches its own route, persists the
            // opt-out, and never asks the local-service to disable the exit
            // the other devices are still using.
            // Per-Client: every off persists "do not use VPN on this device",
            // including the owner. A later exit supplied by another device must
            // not silently switch this device back on.
            var isExitOwner = _weAreExit && _attachedToLocalService;
            SetUseVpn(false);

            // Publish the local off state FIRST. The DoH row, the Use-VPN
            // switch and the status line all read from Enabled/Status via
            // Changed, so they update immediately instead of after the slow
            // server disable and the WebSocket carrier stop below.
            _lastError = null;
            Enabled = false;
            ClearRoute();
            SetStatus("VPN is off.");

            try
            {
                if (isExitOwner)
                {
                    try
                    {
                        await _directory.DisableAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex)
                    {
                        _logger.LogInformation(ex, "VPN disable did not reach the local-service");
                    }
                }

                await StopLocalTunnelAsync().ConfigureAwait(false);
            }
            finally
            {
                ClearExit();
                ClearRemoteTransport();
            }

            // Idempotent: only re-publishes if something above moved it.
            SetEnabledState(false, "VPN is off.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private void SetUseVpn(bool enabled)
    {
        _useVpn = enabled;
        try
        {
            _usePreferences?.SaveUseVpn(enabled);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Persistence failure must never block the VPN toggle.
            _logger.LogDebug(ex, "VPN Use preference could not be saved");
        }
    }

    private async Task StopExitAsync()
    {
        await _tunnel.StopAsync().ConfigureAwait(false);
        await _exit.StopAsync().ConfigureAwait(false);
    }

    private async Task StopLocalTunnelAsync(bool clearRoute = true)
    {
        if (clearRoute)
        {
            ClearRoute();
        }

        await StopExitAsync().ConfigureAwait(false);
        await _carrier.StopAsync().ConfigureAwait(false);
    }

    private void ClearExit()
    {
        _weAreExit = false;
        _attachedToLocalService = false;
        _hasAdoptedExit = false;
        _activeLocalTunnelPort = 0;
        _exitHost = null;
        _exitPort = null;
        _tunnelToken = null;
    }

    private void UseRemoteTransportIfChanged(string listenHost, int listenPort, string tunnelToken)
    {
        // Routing through the exit is what adopts it (see _hasAdoptedExit).
        _hasAdoptedExit = true;
        if (string.Equals(_remoteExitHost, listenHost, StringComparison.Ordinal)
            && _remoteExitPort == listenPort
            && string.Equals(_remoteTunnelToken, tunnelToken, StringComparison.Ordinal)
            && !_failClosedInstalled)
        {
            return;
        }

        _remoteExitHost = listenHost;
        _remoteExitPort = listenPort;
        _remoteTunnelToken = tunnelToken;
        UseRoute(new RemoteExitProxyDialer(listenHost, listenPort, tunnelToken));
    }

    private void UseRoute(IVpnDialer dialer)
    {
        _failClosedInstalled = dialer is FailClosedDialer;
        _transport?.Use(dialer);
        PublishStateIfMoved();
    }

    private void ClearRoute()
    {
        _failClosedInstalled = false;
        _transport?.Clear();
        PublishStateIfMoved();
    }

    /// <summary>
    /// A route change moves <see cref="ConnectionState"/> without a status
    /// line necessarily following, so tell subscribers here. The route is
    /// already installed when this runs, so a Connected event never precedes
    /// a working dialer and a Reconnecting event never precedes the block.
    /// </summary>
    private void PublishStateIfMoved()
    {
        var state = (int)ConnectionState;
        if (Interlocked.Exchange(ref _publishedState, state) == state)
        {
            return;
        }

        Interlocked.Increment(ref _changeCount);
        Changed?.Invoke();
    }

    /// <summary>
    /// Self-heal for the exit owner: if a blocking dialer was left installed,
    /// put the tunnel dialer back. Not while a crash restart is running (that
    /// loop owns the route and the port is not valid yet).
    /// </summary>
    private void RestoreOwnerRouteIfBlocked()
    {
        if (_failClosedInstalled
            && Volatile.Read(ref _restartInProgress) == 0
            && _activeLocalTunnelPort > 0)
        {
            UseRoute(new WireProxyDialer(_activeLocalTunnelPort));
        }
    }

    private static bool HasLiveExit(VpnSnapshot? snapshot) =>
        snapshot is { Enabled: true, ExitReady: true }
        && !string.IsNullOrWhiteSpace(snapshot.ListenHost)
        && snapshot.ListenPort is >= 1 and <= 65535
        && !string.IsNullOrWhiteSpace(snapshot.TunnelToken);

    private static string NoExitAvailableStatus(VpnSnapshot? snapshot) =>
        snapshot is { HasProfile: true }
            ? "A profile is stored but no device is supplying the exit."
            : "No WireGuard profile available from the local-service.";

    private static string OffStatus(VpnSnapshot? snapshot) =>
        snapshot is { HasProfile: true }
            ? "VPN is off. A profile is available to use."
            : "VPN is off.";

    /// <summary>Drop the cached remote exit so the next poll reinstalls its dialer.</summary>
    private void ForgetRemoteExit()
    {
        _remoteExitHost = null;
        _remoteExitPort = null;
        _remoteTunnelToken = null;
    }

    private void ClearRemoteTransport()
    {
        ForgetRemoteExit();
        if (!_weAreExit)
        {
            ClearRoute();
        }
    }

    private async Task StartCarrierAsync(string listenHost, int listenPort, string tunnelToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_directory.ServiceBaseUrl))
        {
            throw new InvalidOperationException("local-service was not found.");
        }

        if (string.IsNullOrWhiteSpace(listenHost) || listenPort is < 1 or > 65535 || string.IsNullOrWhiteSpace(tunnelToken))
        {
            throw new InvalidOperationException("This device has no tunnel token.");
        }

        var access = await _directory.AccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(access))
        {
            throw new InvalidOperationException("Not signed in.");
        }

        var uri = new UriBuilder(_directory.ServiceBaseUrl) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri;
        await _carrier.StartAsync(
            new VpnCarrierRequest(uri, access, _directory.ConnectionId, listenHost, listenPort, tunnelToken),
            cancellationToken).ConfigureAwait(false);
    }

    private void SetEnabledState(bool enabled, string status)
    {
        var changed = Enabled != enabled || !string.Equals(Status, status, StringComparison.Ordinal);
        Enabled = enabled;
        if (changed)
        {
            SetStatus(status);
        }
    }

    private static string ExitStatus(string? device) =>
        string.IsNullOrWhiteSpace(device) ? "VPN is on." : "VPN is on. Exit is " + device + ".";

    private void OnTunnelExitedUnexpectedly()
    {
        if (Interlocked.Exchange(ref _restartInProgress, 1) == 1)
        {
            return;
        }

        _ = RestartLocalTunnelAfterCrashAsync();
    }

    /// <summary>
    /// The tunnel process died on its own. Restart it with backoff, failing
    /// closed (no dialer resolves, nothing goes direct) while we retry. The
    /// user turning VPN off is the stop condition.
    /// </summary>
    private async Task RestartLocalTunnelAfterCrashAsync()
    {
        try
        {
            while (!_watch.IsCancellationRequested)
            {
                if (!Enabled || !_weAreExit || string.IsNullOrWhiteSpace(_conf))
                {
                    return;
                }

                UseRoute(FailClosedDialer.Instance);
                SetStatus("VPN is reconnecting.");

                // Back off before every attempt, not only after failed starts,
                // so a tunnel that becomes ready and dies again cannot spin.
                try
                {
                    await Task.Delay(_restartBackoff.NextDelay(DateTimeOffset.UtcNow), _watch.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    await _gate.WaitAsync(_watch.Token).ConfigureAwait(false);
                    try
                    {
                        if (!Enabled || !_weAreExit)
                        {
                            return;
                        }

                        await _tunnel.StartAsync(_conf, WireProxyHttpPort, _watch.Token).ConfigureAwait(false);
                        var port = _tunnel.HttpPort > 0 ? _tunnel.HttpPort : WireProxyHttpPort;
                        _activeLocalTunnelPort = port;

                        if (!Enabled || !_weAreExit)
                        {
                            await _tunnel.StopAsync().ConfigureAwait(false);
                            return;
                        }

                        if (_attachedToLocalService)
                        {
                            try
                            {
                                // The LAN exit proxy must point at the new port.
                                var (binding, _, enabled) = await AttachExitToLocalServiceAsync(_conf, port, _watch.Token).ConfigureAwait(false);
                                _exitHost = binding.Host;
                                _exitPort = binding.Port;
                                _tunnelToken = enabled.TunnelToken;
                            }
                            catch (Exception ex) when (!_watch.IsCancellationRequested)
                            {
                                // Own tunnel still serves us; the next refresh
                                // re-attaches once the service is reachable again.
                                _logger.LogDebug(ex, "LAN exit re-attach after tunnel restart failed");
                            }
                        }

                        UseRoute(new WireProxyDialer(port));
                        _restartBackoff.MarkStarted(DateTimeOffset.UtcNow);
                        SetStatus(_attachedToLocalService ? ExitStatus(null) : "VPN is on (this device).");
                        return;
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                catch (Exception) when (_watch.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // Keep retrying (the loop backs off before the next attempt).
                    _logger.LogDebug(ex, "WireGuard tunnel restart attempt failed");
                }
            }
        }
        finally
        {
            Volatile.Write(ref _restartInProgress, 0);
        }
    }

    private async Task WatchAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_pollInterval);
        try
        {
            // First poll immediately (not after 5s) to close the window where
            // a watching client would be direct before knowing an exit is wanted.
            await RefreshSafeAsync(cancellationToken).ConfigureAwait(false);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await RefreshSafeAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The app is closing.
        }
    }

    private async Task RefreshSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // One bad tick (e.g. an HttpClient timeout surfacing as
            // OperationCanceledException) must never end the poll loop.
            _logger.LogDebug(ex, "VPN directory poll failed; retrying on the next tick");
        }
    }

    private void SetStatus(string status)
    {
        Status = status;
        Interlocked.Exchange(ref _publishedState, (int)ConnectionState);
        Interlocked.Increment(ref _changeCount);
        Changed?.Invoke();
    }
}
