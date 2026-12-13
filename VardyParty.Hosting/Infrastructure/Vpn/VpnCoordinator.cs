using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.Ports;

namespace VardyParty.Hosting;

public sealed record VpnExitBinding(string Host, int Port, string? CertSha256 = null);

public interface IVpnExitHost
{
    Task<VpnExitBinding> StartAsync(IVpnDialer dialer, string serviceBaseUrl, CancellationToken cancellationToken);

    void UseToken(string token);

    Task StopAsync();

    /// <summary>
    /// The LAN address this device would advertise as its exit to the
    /// local-service at <paramref name="serviceBaseUrl"/>, or null when it
    /// cannot tell. Used to recognise this device's own earlier claim.
    /// </summary>
    string? SelectHost(string serviceBaseUrl) => null;

    /// <summary>How many other devices are relaying through this device's exit right now.</summary>
    int PeerCount { get; }

    /// <summary>Raised when <see cref="PeerCount"/> changes.</summary>
    event Action? PeersChanged;
}

/// <summary>
/// Runs the LAN exit proxy for this device. Each proxy start gets its own <see cref="ExitPeerTracker"/>,
/// so a connection still closing on a replaced proxy can only touch that proxy's (retired) tracker and
/// never the count of the session that replaced it.
/// </summary>
public sealed class LanVpnExitHost : IVpnExitHost, IDisposable
{
    private static readonly TimeSpan ExpiryCheck = TimeSpan.FromSeconds(5);

    private readonly IVpnLanAddress _lan;
    private readonly IVpnProxyAuthenticator _authenticator;
    private readonly Func<ExitPeerTracker> _newTracker;
    private readonly object _gate = new();
    private VpnExitProxy? _proxy;
    private ExitPeerTracker? _peers;
    private Action? _peersHandler;
    private Timer? _expiry;
    private bool _disposed;

    public LanVpnExitHost(
        IVpnLanAddress lan,
        IVpnProxyAuthenticator authenticator,
        Func<ExitPeerTracker>? newTracker = null)
    {
        _lan = lan;
        _authenticator = authenticator;
        _newTracker = newTracker ?? (() => new ExitPeerTracker());
    }

    public int PeerCount
    {
        get
        {
            lock (_gate)
            {
                return _peers?.Count ?? 0;
            }
        }
    }

    public event Action? PeersChanged;

    /// <summary>
    /// Starts a new exit proxy and retires the previous one. A Start that is overtaken by a concurrent
    /// <see cref="StopAsync"/> or a later Start still returns the binding of the proxy it started, which is by
    /// then stopped; the caller finds that out the way it finds out any exit that died after starting (the
    /// connection is refused and the exit is treated as not available). It never throws because of the race.
    /// Only a host that has been disposed throws (<see cref="ObjectDisposedException"/>, an
    /// <see cref="InvalidOperationException"/> the coordinator already treats as an attach failure).
    /// </summary>
    public Task<VpnExitBinding> StartAsync(IVpnDialer dialer, string serviceBaseUrl, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        var host = _lan.Select(serviceBaseUrl);
        var address = System.Net.IPAddress.Parse(host);
        VpnExitProxy? previous;
        VpnExitBinding binding;
        bool cleared;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            (previous, cleared) = DetachLocked();
            var tracker = _newTracker();
            Action handler = () => OnTrackerChanged(tracker);
            tracker.Changed += handler;
            var proxy = VpnExitProxy.Start(address, 0, _authenticator, dialer, peers: tracker);
            // Read the endpoint and fingerprint here: once the lock is released a concurrent Stop or
            // Dispose may already have disposed this proxy, and its socket can no longer be read.
            binding = new VpnExitBinding(address.ToString(), proxy.LocalEndpoint.Port, proxy.CertSha256);
            _proxy = proxy;
            _peers = tracker;
            _peersHandler = handler;
        }

        previous?.Stop();
        if (cleared)
        {
            PeersChanged?.Invoke();
        }

        return Task.FromResult(binding);
    }

    public void UseToken(string token)
    {
        VpnExitProxy? proxy;
        lock (_gate)
        {
            proxy = _proxy;
        }

        proxy?.UseToken(token);
    }

    public string? SelectHost(string serviceBaseUrl) => _lan.Select(serviceBaseUrl);

    public async Task StopAsync()
    {
        VpnExitProxy? proxy;
        bool cleared;
        lock (_gate)
        {
            (proxy, cleared) = DetachLocked();
        }

        if (cleared)
        {
            PeersChanged?.Invoke();
        }

        if (proxy is not null)
        {
            await proxy.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        VpnExitProxy? proxy;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            (proxy, _) = DetachLocked();
        }

        proxy?.Stop();
    }

    /// <summary>
    /// Retires the running session under the lock: unhooks and clears its tracker (so listeners see the
    /// count fall to zero, then nothing more from it), and stops the expiry timer. The caller stops the
    /// returned proxy outside the lock.
    /// </summary>
    private (VpnExitProxy? Proxy, bool Cleared) DetachLocked()
    {
        var proxy = _proxy;
        var tracker = _peers;
        var handler = _peersHandler;
        var cleared = false;
        _proxy = null;
        _peers = null;
        _peersHandler = null;
        _expiry?.Dispose();
        _expiry = null;
        if (tracker is not null && handler is not null)
        {
            // Clear while still subscribed so the chip hears the count drop, then detach for good.
            cleared = !_disposed && tracker.Count > 0;
            tracker.Changed -= handler;
            tracker.Clear();
        }

        return (proxy, cleared);
    }

    private void OnTrackerChanged(ExitPeerTracker tracker)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(tracker, _peers))
            {
                return;
            }

            if (tracker.Count > 0)
            {
                // A caller counts for a short while after its last connection; this lets that window
                // lapse. The timer only exists while someone is counted.
                _expiry ??= new Timer(_ => Expire(tracker), null, ExpiryCheck, ExpiryCheck);
            }
            else
            {
                _expiry?.Dispose();
                _expiry = null;
            }
        }

        PeersChanged?.Invoke();
    }

    private void Expire(ExitPeerTracker tracker)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(tracker, _peers))
            {
                return;
            }
        }

        tracker.Refresh();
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
    private readonly ILocalServiceTrust? _localServiceTrust;
    private bool _useVpn;

    // The user's own choice; null until they make one. While null, "Use VPN" follows whether
    // the account has a VPN profile (a device without one is never routed through a VPN).
    private bool? _useVpnChoice;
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
    private string? _exitCertSha256;
    private IVpnDialer? _exitDialer;
    private DateTimeOffset _nextAutoStartUtc = DateTimeOffset.MinValue;
    internal static readonly TimeSpan AutoStartRetry = TimeSpan.FromSeconds(30);

    /// <summary>
    /// When this device's own tunnel was first seen without verified traffic under the unsaved
    /// default. The default stays on for <see cref="StageMonitorBudget"/> from here, then goes
    /// back to direct; null while verified or when this device is not the exit.
    /// </summary>
    private DateTimeOffset? _autoUnverifiedSinceUtc;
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
    /// <summary>
    /// A tunnel CONNECT failed while Use VPN is on. Stays set until a dial
    /// succeeds or VPN is turned off so a later healthy directory poll cannot
    /// paint "Exit is …" over a real failure.
    /// </summary>
    private int _connectFaultSticky;
    /// <summary>A tunnel or exit dialer (not the blocking one) is the installed route.</summary>
    private volatile bool _realRouteInstalled;
    /// <summary>
    /// 1 once a connection through the installed route succeeded. Reset whenever the route
    /// changes, so the chip never says connected for a tunnel nobody has proven works.
    /// </summary>
    private int _routeVerified;
    /// <summary>Furthest WireGuard stage this device's own tunnel reached since it was last started.</summary>
    private int _tunnelStage = (int)VpnPhase.Off;
    /// <summary>Short reason for the last failure, shown with the failed stage.</summary>
    private volatile string? _failureReason;
    /// <summary>The <see cref="ConnectionState"/> subscribers were last told about.</summary>
    private int _publishedState = (int)VpnConnectionState.Off;
    private int _reportedExitStageKey = -1;
    /// <summary>The last stage written to the log (one info line per transition).</summary>
    private string _loggedPhaseKey = "";
    /// <summary>1 while this device is bringing its own tunnel up and has not switched VPN on yet.</summary>
    private int _tunnelStarting;
    /// <summary>Polls the tunnel's WireGuard stats (handshake, rx/tx) while it comes up.</summary>
    private CancellationTokenSource? _stageMonitor;
    private long _changeCount;
    private int _restartInProgress;
    private int _selfTestInFlight;
    /// <summary>
    /// Diagnose presses (menu). Incremented on each press. A run serves every
    /// id it has seen by the time it ends; a later increment stays pending and
    /// starts one more run from <c>finally</c>.
    /// </summary>
    private int _diagnosticsRequestId;

    /// <summary>The last <see cref="_diagnosticsRequestId"/> a run has already served.</summary>
    private int _diagnosticsServedId;
    /// <summary>A diagnostics timeout / no-answer line stays on the status row against nominal polls until then.</summary>
    private DateTimeOffset _diagnosticResultHeldUntilUtc = DateTimeOffset.MinValue;
    /// <summary>Last directory snapshot this process read (for diagnostic wording only).</summary>
    private VpnSnapshot? _lastSnapshot;
    /// <summary>
    /// The app is not in the foreground (Android: no started activity). This
    /// device must not be, or become, the local-service exit; its own tunnel
    /// and Use VPN stay as the user set them.
    /// </summary>
    private bool _exitRoleSuspended;
    private int _started;
    private Task _watchTask = Task.CompletedTask;
    private readonly TimeSpan _pollInterval;
    private readonly TimeProvider _time;
    private readonly TunnelRestartBackoff _restartBackoff = new();
    /// <summary>
    /// First time this process saw LocalService Enabled without a live exit while
    /// Use VPN is on. After <see cref="StaleClaimGrace"/> a CanSupply device
    /// takeover-enables instead of waiting forever.
    /// </summary>
    private DateTimeOffset? _staleClaimSinceUtc;

    /// <summary>How long a device on its own tunnel waits before retrying a failed local-service attach.</summary>
    public static readonly TimeSpan DeferredAttachRetry = TimeSpan.FromMinutes(1);

    /// <summary>How long one self-test may run before diagnostics report a timeout.</summary>
    public static readonly TimeSpan SelfTestBudget = TimeSpan.FromSeconds(25);

    /// <summary>How long a diagnostics timeout / no-answer line is held against nominal status polls.</summary>
    public static readonly TimeSpan DiagnosticResultHold = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Test hook: raised at the start of a diagnostics <c>finally</c>, after
    /// this run has served the Diagnose presses it saw and before the
    /// in-flight flag is cleared. Used to press Diagnose in that window.
    /// </summary>
    internal Action? DiagnosticsRunEnding { get; set; }

    /// <summary>Matches LocalService owner-gone grace before reclaiming a dead claim.</summary>
    public static readonly TimeSpan StaleClaimGrace = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Consecutive tunnel dial failures (within <see cref="ConnectFailureWindow"/>,
    /// with no successful dial in between) needed before a CONNECT fault
    /// latches Reconnecting. One proxy close mid-CONNECT is usually a blip that
    /// the HTTP retry rides out (TV, 5 Dec 20:21); it must not flip the chip.
    /// </summary>
    public const int ConnectFailureThreshold = 3;

    /// <summary>Window in which <see cref="ConnectFailureThreshold"/> failures must land.</summary>
    public static readonly TimeSpan ConnectFailureWindow = TimeSpan.FromSeconds(20);

    private readonly object _connectFailureGate = new();
    private int _connectFailureCount;
    private DateTimeOffset _connectFailureFirstUtc;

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
        IVpnUsePreferencesStore? usePreferences = null,
        TimeProvider? time = null,
        ILocalServiceTrust? localServiceTrust = null)
    {
        _localServiceTrust = localServiceTrust;
        _directory = directory;
        _exit = exit;
        _carrier = carrier;
        _tunnel = tunnel;
        _supply = supply ?? new FixedVpnSupplyGate(true);
        _transport = transport;
        _profileStore = profileStore ?? new InMemoryVpnProfileStore();
        _usePreferences = usePreferences;
        _useVpnChoice = usePreferences?.LoadUseVpn();
        _useVpn = _useVpnChoice ?? false;
        _directory.SetUseVpn(_useVpn);
        _logger = logger ?? NullLogger<VpnCoordinator>.Instance;
        _time = time ?? TimeProvider.System;
        _pollInterval = pollInterval is { } interval && interval > TimeSpan.Zero
            ? interval
            : TimeSpan.FromSeconds(5);
        _tunnel.ExitedUnexpectedly += OnTunnelExitedUnexpectedly;
        _tunnel.StageReached += OnTunnelStageReached;
        _exit.PeersChanged += OnExitPeersChanged;
        if (_transport is not null)
        {
            _transport.ConnectFailed += OnTransportConnectFailed;
            _transport.ConnectSucceeded += OnTransportConnectSucceeded;
        }
    }

    public bool Enabled { get; private set; }

    /// <summary>Other devices relaying through this device's exit; zero when this device is not the exit.</summary>
    public int ExitClientCount => _weAreExit ? _exit.PeerCount : 0;

    private void OnExitPeersChanged() => Changed?.Invoke();

    public bool CanSupply => _supply.CanSupply;

    public string Status { get; private set; } = "";

    /// <summary>
    /// Derived from the facts instead of set at each call site, so no site can
    /// be missed: off when not enabled; reconnecting whenever the fail-closed
    /// dialer is installed (tunnel crash restart, displaced owner, and an
    /// adopted device waiting for a token or failing its exit check) or a sticky
    /// CONNECT fault is latched; connected once a real dialer is back and
    /// CONNECT is succeeding again. A never-adopted device never installs the
    /// blocking dialer, so it is never reconnecting. Every transition raises
    /// <see cref="Changed"/> (see <see cref="PublishStateIfMoved"/>).
    /// </summary>
    public VpnConnectionState ConnectionState =>
        !Enabled
            ? VpnConnectionState.Off
            : _failClosedInstalled
              || Volatile.Read(ref _connectFaultSticky) != 0
              || !_realRouteInstalled
              || Volatile.Read(ref _routeVerified) == 0
              || CarrierDown
                ? VpnConnectionState.Reconnecting
                : VpnConnectionState.Connected;

    /// <summary>
    /// This device is LocalService's exit but its carrier (the link LocalService relays through)
    /// is down: LocalService cannot use the VPN, so the chip must not say connected even though
    /// this device's own tunnel is verified (Jon, 6 Dec 2026).
    /// </summary>
    private bool CarrierDown => _weAreExit && _attachedToLocalService && !_carrier.IsConnected;

    /// <summary>
    /// The WireGuard stage behind <see cref="ConnectionState"/>. Connected only when the state is
    /// (a proven route); a latched fault is <see cref="VpnPhase.Failed"/> at the stage reached.
    /// </summary>
    public VpnPhaseStatus PhaseStatus
    {
        get
        {
            var state = ConnectionState;
            if (state == VpnConnectionState.Connected)
            {
                return new VpnPhaseStatus(VpnPhase.Connected);
            }

            var stage = (VpnPhase)Volatile.Read(ref _tunnelStage);
            if (state == VpnConnectionState.Off)
            {
                // Bringing this device's own tunnel up before VPN is switched on: show the
                // real WireGuard stage reached so far, never connected.
                return Volatile.Read(ref _tunnelStarting) == 1
                       && stage is >= VpnPhase.LoadingConfig and <= VpnPhase.VerifyingTraffic
                    ? new VpnPhaseStatus(stage)
                    : new VpnPhaseStatus(VpnPhase.Off);
            }

            // Playing through another device's exit: show that device's WireGuard stage
            // (from LocalService's /vpn), named, never a provider name.
            if (RemoteExitPhase() is { } remote)
            {
                return remote;
            }

            var reached = StageReachedSoFar(stage);
            return Volatile.Read(ref _connectFaultSticky) != 0
                ? new VpnPhaseStatus(VpnPhase.Failed, reached, _failureReason)
                : new VpnPhaseStatus(reached);
        }
    }

    /// <summary>
    /// The stage to show: this device's own tunnel reports its own handshake stages; a route
    /// through another device's exit (or a tunnel past its handshake) is verifying traffic.
    /// </summary>
    private VpnPhase StageReachedSoFar(VpnPhase tunnelStage)
    {
        // A route through another device's exit has no handshake of its own to show.
        if (_realRouteInstalled && _activeLocalTunnelPort <= 0)
        {
            return VpnPhase.VerifyingTraffic;
        }

        return tunnelStage is VpnPhase.Off or VpnPhase.Connected or VpnPhase.Failed
            ? VpnPhase.BringingTunnelUp
            : tunnelStage;
    }

    /// <summary>Moves this device's tunnel stage forward (or resets it) and tells subscribers.</summary>
    private void SetTunnelStage(VpnPhase stage, bool reset = false)
    {
        int current;
        do
        {
            current = Volatile.Read(ref _tunnelStage);
            if (!reset && (int)stage <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _tunnelStage, (int)stage, current) != current);

        if (reset && stage == VpnPhase.LoadingConfig)
        {
            Volatile.Write(ref _tunnelStarting, 1);
        }

        PublishStateIfMoved(force: true);
    }

    /// <summary>How often the tunnel's WireGuard stats are read while it comes up.</summary>
    internal static readonly TimeSpan StageMonitorInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>How long the stats are watched for a handshake and proven traffic.</summary>
    internal static readonly TimeSpan StageMonitorBudget = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Where the traffic check dials through the tunnel (an IP, so no DNS): a TCP connect that
    /// completes through WireGuard is real two-way traffic, and also triggers the handshake,
    /// which WireGuard otherwise only starts on the first packet.
    /// </summary>
    internal const string TrafficCheckHost = "1.1.1.1";

    internal const int TrafficCheckPort = 443;

    /// <summary>
    /// Moves the stage forward from the tunnel's real WireGuard stats: bytes sent means a
    /// handshake initiation went out; a latest-handshake time means it completed.
    /// </summary>
    internal void ApplyTunnelStats(WireGuardTunnelStats stats)
    {
        if (stats.TxBytes > 0 || stats.HasHandshake)
        {
            SetTunnelStage(VpnPhase.HandshakeInitiated);
        }

        if (stats.HasHandshake)
        {
            OnTunnelStageReached(VpnPhase.HandshakeComplete);
        }
    }

    private void StartTunnelStageMonitor(int port)
    {
        var monitor = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _stageMonitor, monitor);
        previous?.Cancel();
        _ = Task.Run(() => MonitorTunnelStagesAsync(port, monitor.Token));
    }

    private void StopTunnelStageMonitor() => Interlocked.Exchange(ref _stageMonitor, null)?.Cancel();

    /// <summary>
    /// Watches this device's tunnel come up: handshake stages from WireGuard's own stats, and
    /// traffic verified by a real TCP connect through the tunnel. A tunnel program without
    /// stats (older build) falls back to its log lines.
    /// </summary>
    internal async Task MonitorTunnelStagesAsync(int port, CancellationToken cancellationToken)
    {
        var deadline = _time.GetUtcNow() + StageMonitorBudget;
        var sawStats = false;
        var checkedTraffic = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested && _time.GetUtcNow() < deadline)
            {
                var stats = await _tunnel.ReadStatsAsync(cancellationToken).ConfigureAwait(false);
                if (stats is { } read)
                {
                    sawStats = true;
                    ApplyTunnelStats(read);
                    if (!checkedTraffic)
                    {
                        checkedTraffic = true;
                        _ = CheckTrafficThroughTunnelAsync(port, cancellationToken);
                    }

                    if (read.HasHandshake && Volatile.Read(ref _routeVerified) == 1)
                    {
                        return;
                    }
                }
                else if (!sawStats)
                {
                    return;
                }

                await Task.Delay(StageMonitorInterval, _time, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "VPN stage monitor stopped");
        }
    }

    private async Task CheckTrafficThroughTunnelAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var stream = await new WireProxyDialer(port)
                .DialAsync(TrafficCheckHost, TrafficCheckPort, timeout.Token)
                .ConfigureAwait(false);
            await stream.DisposeAsync().ConfigureAwait(false);
            if (_activeLocalTunnelPort == port)
            {
                _logger.LogInformation("VPN traffic verified: a TCP connection completed through this device's WireGuard tunnel");
                OnTransportConnectSucceeded();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning("VPN traffic check through this device's tunnel failed: {Error}",
                VpnLogText.Clean(ex.GetType().Name + ": " + ex.Message));
        }
    }

    /// <summary>One info line per WireGuard stage transition (logcat adds the time). No provider name.</summary>
    private void LogPhaseIfChanged()
    {
        var phase = PhaseStatus;
        var key = VpnStageWire.ToWire(phase.Phase) + "|" + VpnStageWire.ToWire(phase.FailedAt) + "|" + phase.ExitDevice;
        if (string.Equals(Interlocked.Exchange(ref _loggedPhaseKey, key), key, StringComparison.Ordinal))
        {
            return;
        }

        var whose = string.IsNullOrWhiteSpace(phase.ExitDevice)
            ? "this device"
            : VpnLogText.Clean(phase.ExitDevice) + " exit";
        if (phase.Phase == VpnPhase.Failed)
        {
            _logger.LogWarning("VPN stage: failed at {Stage} ({Whose}): {Reason}",
                VpnStageWire.ToWire(phase.FailedAt), whose, VpnLogText.Clean(phase.Reason ?? ""));
        }
        else
        {
            _logger.LogInformation("VPN stage: {Stage} ({Whose})", VpnStageWire.ToWire(phase.Phase), whose);
        }
    }

    /// <summary>
    /// The remote exit's stage while this device routes through another device's exit and
    /// is not connected. A remote "connected" still reads as verifying traffic here: this
    /// device has not proven its own route through it yet.
    /// </summary>
    private VpnPhaseStatus? RemoteExitPhase()
    {
        if (_weAreExit)
        {
            return null;
        }

        var snapshot = _lastSnapshot;
        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.ExitDevice))
        {
            return null;
        }

        var reported = snapshot.ExitStage?.ToPhaseStatus(snapshot.ExitDevice)
                       ?? new VpnPhaseStatus(snapshot.ExitReady ? VpnPhase.VerifyingTraffic : VpnPhase.BringingTunnelUp, ExitDevice: snapshot.ExitDevice);
        return reported.Phase is VpnPhase.Connected or VpnPhase.Off
            ? reported with { Phase = VpnPhase.VerifyingTraffic }
            : reported;
    }

    /// <summary>
    /// The exit owner reports each new WireGuard stage to LocalService (best effort; an older
    /// LocalService without <c>/vpn/stage</c> just ignores it).
    /// </summary>
    private void ReportExitStageIfOwner()
    {
        var token = _tunnelToken;
        if (!_weAreExit || string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        var phase = PhaseStatus;
        var key = ((int)phase.Phase * 8) + (int)phase.FailedAt;
        if (Interlocked.Exchange(ref _reportedExitStageKey, key) == key)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _directory.ReportExitStageAsync(token, phase, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "VPN exit stage report to local-service failed ({Stage})", VpnStageWire.ToWire(phase.Phase));
                Interlocked.CompareExchange(ref _reportedExitStageKey, -1, key);
            }
        });
    }

    /// <summary>The tunnel program reported a WireGuard stage (internal so tests can report one).</summary>
    internal void OnTunnelStageReached(VpnPhase stage)
    {
        SetTunnelStage(stage);
        if (stage == VpnPhase.HandshakeComplete)
        {
            // Handshake done: the next stage is proving traffic through the tunnel.
            SetTunnelStage(VpnPhase.VerifyingTraffic);
        }
    }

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

            if (_exitRoleSuspended)
            {
                // The app went to the background while this call was waiting
                // for the gate (Use VPN on, then Home). Never start a tunnel
                // or claim the exit from the background: keep Use VPN on,
                // keep the conf, block traffic; resume starts the tunnel.
                _conf = conf;
                await _profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);
                UseRoute(FailClosedDialer.Instance);
                SetEnabledState(true, "VPN is on. Paused while the app is in the background.");
                return;
            }

            // LocalService is the authority: if another Client already claimed
            // the profile (enabled) or holds a live exit, never start a second
            // Mullvad WireGuard process — adopt or wait fail-closed (unless the
            // claim is stale past grace and this device can supply).
            var hasLocalService = await TryProbeLocalServiceAsync(cancellationToken).ConfigureAwait(false);
            VpnSnapshot? existing = null;
            var takeoverStale = false;
            if (hasLocalService)
            {
                try
                {
                    existing = await _directory.GetAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
                {
                    // Directory hiccup: fall through and try to become exit.
                }

                if (HasLiveExit(existing))
                {
                    ClearStaleClaimClock();
                    _conf = conf;
                    await _profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);
                    await AdoptLiveExitAsync(existing!, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (existing is { Enabled: true })
                {
                    _conf = conf;
                    await _profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);
                    if (IsOwnClaim(existing))
                    {
                        // This device's own earlier claim (app restart or crash
                        // while attached): nobody else runs the exit, so do not
                        // sit fail-closed for the grace. Re-claim it now.
                        ClearStaleClaimClock();
                        takeoverStale = true;
                        _logger.LogInformation(
                            "VPN claim at {ListenHost} is this device's own earlier claim; re-claiming without the grace",
                            existing.ListenHost);
                    }
                    else
                    {
                        NoteStaleClaim();
                        if (!ShouldTakeOverStaleClaim())
                        {
                            // Claimed but ExitReady briefly false (owner WS blip): wait
                            // as a watcher instead of stealing the Mullvad key.
                            await WaitForClaimedExitAsync(existing, cancellationToken).ConfigureAwait(false);
                            return;
                        }

                        takeoverStale = true;
                        _logger.LogInformation(
                            "VPN stale claim by {ExitDevice} past grace; taking over as exit",
                            existing.ExitDevice);
                    }
                }
            }

            await StopLocalTunnelAsync().ConfigureAwait(false);
            ClearExit();
            ClearRemoteTransport();
            SetEnabledFlag(false, "starting this device's WireGuard tunnel");

            SetTunnelStage(VpnPhase.LoadingConfig, reset: true);
            SetTunnelStage(VpnPhase.BringingTunnelUp);
            await _tunnel.StartAsync(conf, WireProxyHttpPort, cancellationToken).ConfigureAwait(false);
            var boundPort = _tunnel.HttpPort > 0 ? _tunnel.HttpPort : WireProxyHttpPort;
            _activeLocalTunnelPort = boundPort;
            StartTunnelStageMonitor(boundPort);
            _conf = conf;
            await _profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);

            // Route this device's own internet traffic through the local Mullvad tunnel immediately.
            UseRoute(new WireProxyDialer(boundPort));

            if (!hasLocalService)
            {
                ClearStaleClaimClock();
                _weAreExit = true;
                _reportedExitStageKey = -1;
                _hasAdoptedExit = true;
                _attachedToLocalService = false;
                SetEnabledFlag(true, "this device's tunnel is up (no local-service found)");
                _logger.LogInformation("VPN is on in standalone mode on this device (no local-service found)");
                SetStatus("VPN is on (this device).");
                return;
            }

            (VpnExitBinding Binding, VpnSnapshot Stored, VpnSnapshot Enabled) attached;
            try
            {
                attached = await AttachExitToLocalServiceAsync(
                        conf,
                        boundPort,
                        cancellationToken,
                        takeoverStale)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (IsLocalServiceAttachFailure(ex))
            {
                // This device's own tunnel is up and already routes its
                // traffic; only the LAN exit attach failed. Playback does not
                // need local-service, so stay on and let the poll re-attach.
                await StayOnOwnTunnelAfterAttachFailureAsync(ex).ConfigureAwait(false);
                return;
            }

            var (binding, storedSnapshot, enabled) = attached;
            stored = true;
            ClearStaleClaimClock();

            _weAreExit = true;
            _reportedExitStageKey = -1;
            _hasAdoptedExit = true;
            _attachedToLocalService = true;
            _exitHost = binding.Host;
            _exitPort = binding.Port;
            _tunnelToken = enabled.TunnelToken;
            _exitCertSha256 = binding.CertSha256;
            SetEnabledFlag(true, "this device's tunnel is up and is the local-service exit");
            _logger.LogInformation(
                "VPN exit is {ExitDevice} via {ServerLabel}",
                enabled.ExitDevice ?? storedSnapshot.ExitDevice,
                enabled.ServerLabel ?? storedSnapshot.ServerLabel);
            SetStatus(ExitStatus(enabled.ExitDevice ?? storedSnapshot.ExitDevice));
        }
        catch (VpnExitInUseException ex)
        {
            // Race: another Client claimed the exit after our GET. Stop any
            // WireGuard we started and adopt theirs — never Disable the live exit.
            await StopLocalTunnelAsync().ConfigureAwait(false);
            ClearExit();
            try
            {
                var snapshot = await _directory.GetAsync(CancellationToken.None).ConfigureAwait(false);
                if (HasLiveExit(snapshot))
                {
                    await AdoptLiveExitAsync(snapshot!, CancellationToken.None).ConfigureAwait(false);
                    return;
                }

                if (snapshot is { Enabled: true })
                {
                    NoteStaleClaim();
                    if (ShouldTakeOverStaleClaim())
                    {
                        // Stale past grace: caller already started a local tunnel;
                        // fall through is not available here — wait one poll tick.
                        await WaitForClaimedExitAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
                        return;
                    }

                    // Same claim window as the pre-start GET branch: enabled but
                    // ExitReady briefly false — wait fail-closed, do not turn VPN off.
                    await WaitForClaimedExitAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
                    return;
                }
            }
            catch (Exception adoptEx) when (adoptEx is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
            {
                _logger.LogInformation(adoptEx, "VPN exit in use but adopt failed");
            }

            ClearRemoteTransport();
            SetEnabledFlag(false, "the exit profile is in use on another device: " + ex.Message);
            _lastError = ex.Message;
            _logger.LogInformation(ex, "VPN exit profile is in use on another device");
            SetStatus(ex.Message);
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
            SetEnabledFlag(false, "WireGuard VPN startup failed: " + ex.Message);
            _lastError = ex.Message;
            _logger.LogWarning(ex, "WireGuard VPN startup failed");
            SetStatus(ex.Message);
            ScheduleSelfTestDiagnostics();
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
            ScheduleSelfTestDiagnostics();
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
            // Paused in the background: do not start a tunnel, adopt, or
            // become the exit. SetForegroundAsync resumes.
            if (_exitRoleSuspended)
            {
                return;
            }

            // Standalone mode (this device is running local wireproxy without local-service):
            // keep local VPN active, and attach to local-service if it appears on the LAN.
            if (_weAreExit && !_attachedToLocalService)
            {
                if (_useVpnChoice is null && !OwnTunnelHoldsTheDefault())
                {
                    // The unsaved default started this tunnel and it never carried traffic.
                    _logger.LogWarning("VPN default turned off: this device's tunnel did not verify traffic (no saved choice)");
                    await TurnOffUnsavedDefaultAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (_time.GetUtcNow() < _nextDeferredAttachUtc
                    || string.IsNullOrWhiteSpace(_conf)
                    || _activeLocalTunnelPort <= 0)
                {
                    return;
                }

                if (!await TryProbeLocalServiceAsync(cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                // One Mullvad key, one session. A device that keeps the key
                // while focused (Android in front on its own tunnel) takes the
                // claim back from any other device, so no other device is the
                // exit while it is in front; its tunnel is never stopped for
                // local-service state. Any other device on its own tunnel
                // stands down for a live exit and routes through it (as an
                // attached owner does), and re-claims only its own claim.
                VpnSnapshot? current;
                try
                {
                    current = await _directory.GetAsync(cancellationToken).ConfigureAwait(false);
                    _lastSnapshot = current;
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
                {
                    _nextDeferredAttachUtc = _time.GetUtcNow() + DeferredAttachRetry;
                    return;
                }

                var keepsKey = KeepsKeyWhileFocused;
                // First holder keeps the key: a second focused Android that
                // sees another key holder's live claim stands down instead of
                // taking over. A key holder still takes the claim back from a
                // non-holder (e.g. Windows after a LocalService restart).
                // A flagged claim that is not live is not a holder still
                // serving: wait StaleClaimGrace, then take over (same rule
                // as SupplyProfileAsync and the watcher branch). A no-takeover
                // attach would be refused and would retry forever.
                if (HasLiveExit(current) && (!keepsKey || IsOtherKeyHolder(current)))
                {
                    ClearStaleClaimClock();
                    await StandDownForLiveExitAsync(current!, cancellationToken).ConfigureAwait(false);
                    return;
                }

                bool reclaimOwn;
                if (IsOtherKeyHolder(current) && !HasLiveExit(current))
                {
                    NoteStaleClaim();
                    if (!ShouldTakeOverStaleClaim())
                    {
                        return;
                    }

                    _logger.LogInformation(
                        "VPN standalone: stale key-holder claim by {ExitDevice}; taking over as exit",
                        current!.ExitDevice);
                    reclaimOwn = true;
                }
                else
                {
                    ClearStaleClaimClock();
                    reclaimOwn = IsOwnClaim(current)
                        || (keepsKey && current is { Enabled: true } && !IsOtherKeyHolder(current));
                }

                // Reserve before attaching so a failure backs off instead of
                // repeating a store/enable/disable cycle on every 5s tick.
                // A focused key holder is entitled to the claim, so a failed
                // attach retries on the next 5s poll, never past StaleClaimGrace
                // (otherwise another device takes the claim at 30s).
                _nextDeferredAttachUtc = keepsKey
                    ? DateTimeOffset.MinValue
                    : _time.GetUtcNow() + DeferredAttachRetry;
                try
                {
                    var (binding, storedSnapshot, enabled) = await AttachExitToLocalServiceAsync(
                        _conf,
                        _activeLocalTunnelPort,
                        cancellationToken,
                        reclaimOwn).ConfigureAwait(false);
                    _nextDeferredAttachUtc = DateTimeOffset.MinValue;
                    _attachedToLocalService = true;
                    _exitHost = binding.Host;
                    _exitPort = binding.Port;
                    _tunnelToken = enabled.TunnelToken;
                    _exitCertSha256 = binding.CertSha256;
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
            _lastSnapshot = snapshot;

            if (_useVpnChoice is null && snapshot is not null)
            {
                // No choice made yet: on only while the profile is known to work (a live exit
                // is up, or this device's own tunnel is), never merely because one is stored.
                // Never persisted, so it follows the exit until the user picks. A stored but
                // dead profile leaves the app direct.
                // This device's own tunnel is judged by its own verified traffic (the snapshot
                // shows it as a ready exit the moment it attaches); another device's exit by
                // the snapshot.
                var autoOn = snapshot.HasProfile
                    && (_weAreExit
                        ? Enabled && OwnTunnelHoldsTheDefault()
                        : HasLiveExit(snapshot));
                if (autoOn && !_useVpn)
                {
                    _useVpn = true;
                    _directory.SetUseVpn(true);
                }
                else if (!autoOn && _useVpn)
                {
                    _logger.LogWarning("VPN default turned off: the exit is no longer available or its traffic is not verified (no saved choice)");
                    await TurnOffUnsavedDefaultAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }
                else if (!autoOn
                    && snapshot.HasProfile
                    && CanSupply
                    && !_weAreExit
                    && !_exitRoleSuspended
                    && !(snapshot.Enabled && !IsOwnClaim(snapshot))
                    && _time.GetUtcNow() >= _nextAutoStartUtc)
                {
                    // Nothing is live and this device can supply it: try to start it, exactly as
                    // an explicit On would. Known to work = the start succeeded; otherwise back to
                    // direct, retried after a pause, and nothing is saved.
                    await TryAutoStartExitAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            else if (_useVpnChoice is null && _weAreExit && Enabled && !OwnTunnelHoldsTheDefault())
            {
                // No local-service snapshot to judge by, and the own tunnel never verified.
                _logger.LogWarning("VPN default turned off: this device's tunnel did not verify traffic (no saved choice)");
                await TurnOffUnsavedDefaultAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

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
                if (_weAreExit)
                {
                    // This device runs its own WireGuard tunnel and its playback
                    // goes through it, not through local-service. local-service
                    // losing or releasing our claim (restart, reboot, 30s owner
                    // grace) only ends our role as its LAN exit: keep the tunnel,
                    // keep the route and keep Use VPN on; re-attach on the next tick.
                    await DetachFromLocalServiceKeepTunnelAsync(
                            snapshot is null
                                ? "local-service was not found"
                                : "local-service no longer holds this device's exit claim"
                                    + (string.IsNullOrWhiteSpace(snapshot.ReleaseReason) ? "" : " (" + snapshot.ReleaseReason + ")"))
                        .ConfigureAwait(false);
                    return;
                }

                // A supplier that is on (watching another device's exit, or
                // waiting on a dead claim LocalService has now released) becomes
                // the exit itself instead of going off: Use VPN is per device.
                // Never after this device's own Off (_useVpn) or a failed start
                // (Enabled is false then), so it cannot spin re-enabling.
                var reclaimReleasedClaim = _useVpn
                    && CanSupply
                    && (_staleClaimSinceUtc is not null || Enabled);
                ClearStaleClaimClock();
                if (reclaimReleasedClaim && _exitRoleSuspended)
                {
                    // In the background: never become the exit. Keep Use VPN
                    // and block traffic until the app is back in front, when
                    // this poll reclaims a still-free exit.
                    await _carrier.StopAsync().ConfigureAwait(false);
                    ForgetRemoteExit();
                    UseRoute(FailClosedDialer.Instance);
                    SetEnabledState(true, "VPN is on. Waiting for an exit while the app is in the background; traffic is blocked.");
                    return;
                }

                if (reclaimReleasedClaim)
                {
                    try
                    {
                        await BecomeExitWhileHoldingGateAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (VpnExitInUseException ex)
                    {
                        // Another device claimed the exit first; the next poll
                        // adopts it. Use VPN stays on.
                        _logger.LogInformation(ex, "VPN become-exit: another device claimed the exit first");
                        SetStatus("VPN exit is in use on another device; reconnecting.");
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
                    {
                        _logger.LogInformation(ex, "VPN become-exit after released claim failed");
                        SetEnabledState(false, ex.Message);
                        ScheduleSelfTestDiagnostics();
                    }

                    return;
                }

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
                if (!HasLiveExit(snapshot))
                {
                    // Enabled but not a live exit: LocalService restarted with a
                    // restored claim and no listen details yet, a half-written
                    // claim, or a claim nobody is serving. That is not another
                    // device running this Mullvad key, so nothing here may stop
                    // this device's tunnel: keep the tunnel, the route and the
                    // switch, end only the LAN exit role, and re-attach later.
                    await DetachFromLocalServiceKeepTunnelAsync(
                            "local-service shows an exit claim that is not live and is not this device's")
                        .ConfigureAwait(false);
                    return;
                }

                if (KeepsKeyWhileFocused)
                {
                    if (IsOtherKeyHolder(snapshot))
                    {
                        // First holder keeps the key: this device lost a race
                        // or is the later focused Android, so stand down.
                        await StandDownForLiveExitAsync(snapshot, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    // Focused on its own tunnel, this device keeps the key:
                    // a non-holder took the claim, so keep the tunnel and
                    // route; the next tick takes the claim back with takeover.
                    await DetachFromLocalServiceKeepTunnelAsync(
                            "another device took the exit claim; this device keeps the VPN key while in front")
                        .ConfigureAwait(false);
                    return;
                }

                // Displaced owner: another device runs the live exit on the
                // same Mullvad key (one key, one session).
                await StandDownForLiveExitAsync(snapshot, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (stillOurExit)
            {
                RestoreOwnerRouteIfBlocked();
                var healthy = snapshot.ExitReady
                    && snapshot.CarrierConnected != false
                    && _carrier.IsConnected
                    && _carrier.Serves(_exitHost!, _exitPort!.Value, _exitCertSha256);
                if (healthy)
                {
                    SetEnabledState(true, ExitStatus(snapshot.ExitDevice));
                    return;
                }

                await _carrier.StopAsync().ConfigureAwait(false);
                await StartCarrierAsync(_exitHost!, _exitPort!.Value, _tunnelToken!, cancellationToken, _exitCertSha256, _exitDialer).ConfigureAwait(false);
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
                || string.IsNullOrWhiteSpace(snapshot.ExitCertSha256))
            {
                NoteStaleClaim();
                if (_useVpn && CanSupply && !_exitRoleSuspended && ShouldTakeOverStaleClaim())
                {
                    _logger.LogInformation(
                        "VPN poll: stale claim by {ExitDevice}; taking over as exit",
                        snapshot.ExitDevice);
                    try
                    {
                        await BecomeExitWhileHoldingGateAsync(cancellationToken, takeover: true).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException or VpnExitInUseException)
                    {
                        _logger.LogInformation(ex, "VPN stale-claim takeover failed");
                        UseRoute(FailClosedDialer.Instance);
                        SetEnabledState(true, "VPN is on. Exit takeover failed; traffic is blocked.");
                        ScheduleSelfTestDiagnostics();
                    }

                    return;
                }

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
                        string.IsNullOrWhiteSpace(snapshot.ExitCertSha256)
                            ? "VPN is on. Waiting for a tunnel token; traffic is blocked."
                            : "VPN is on. Exit is not ready yet; traffic is blocked.");
                    ScheduleSelfTestDiagnostics();
                }
                else
                {
                    // Never adopted: nothing was routed, so stay direct and say why.
                    ClearRemoteTransport();
                    SetEnabledState(false, "VPN exit is not available.");
                    ScheduleSelfTestDiagnostics();
                }

                return;
            }

            ClearStaleClaimClock();
            await WatchLiveExitAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        catch (VpnAuthException ex)
        {
            // GET /vpn still 401 after a token refresh: this device's sign-in,
            // not the exit, is the problem. Keep whatever route is installed
            // (never go direct, never fail closed on top of a working tunnel),
            // do not run the tunnel self-test, and retry on the next tick.
            _logger.LogInformation(ex, "VPN directory poll unauthorised after token refresh; keeping the current route");
            if (!_useVpn && !_weAreExit)
            {
                SetEnabledState(false, "VPN is off.");
            }
            else if (Enabled)
            {
                SetStatus("VPN is on. Refreshing sign-in with local-service (retrying).");
            }
            else
            {
                SetStatus(ex.Message);
            }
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
                ScheduleSelfTestDiagnostics();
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
                ScheduleSelfTestDiagnostics();
            }
            else
            {
                // Never adopted: stay direct, report the reason, leave Enabled alone.
                SetStatus(ex.Message);
                ScheduleSelfTestDiagnostics();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Menu / failure path: name the broken hop. A sticky CONNECT fault already
    /// flips the chip to reconnecting; this fills in the hop-aware status text.
    /// </summary>
    public Task RunDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        if (!_useVpn && !Enabled)
        {
            SetStatus("Turn Use VPN on before running diagnostics.");
            return Task.CompletedTask;
        }

        if (_supply.CanPromptForProfile && string.IsNullOrWhiteSpace(_conf))
        {
            SetStatus("Choose a WireGuard profile.");
            return Task.CompletedTask;
        }

        // A run already in flight becomes Loud and ends on a terminal line.
        // A press that arrives after that run has served its id starts one
        // more run from finally (it must not be cleared here).
        Interlocked.Increment(ref _diagnosticsRequestId);
        SetStatus("Running VPN diagnostics…");
        ScheduleSelfTestDiagnostics();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _watch.Cancel();
        _exit.PeersChanged -= OnExitPeersChanged;
        _tunnel.ExitedUnexpectedly -= OnTunnelExitedUnexpectedly;
        _tunnel.StageReached -= OnTunnelStageReached;
        if (_transport is not null)
        {
            _transport.ConnectFailed -= OnTransportConnectFailed;
            _transport.ConnectSucceeded -= OnTransportConnectSucceeded;
        }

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
        CancellationToken cancellationToken,
        bool takeover = false)
    {
        var exitDialer = new WireProxyDialer(boundPort);
        var binding = await _exit.StartAsync(
            exitDialer,
            _directory.ServiceBaseUrl!,
            cancellationToken).ConfigureAwait(false);

        // Re-attach after our own tunnel restart: profile is already stored and
        // still Enabled. PUT would 409 (in use). Only rotate listen + token.
        var reattach = _weAreExit && _attachedToLocalService && !takeover;
        VpnSnapshot storedSnapshot;
        if (reattach)
        {
            storedSnapshot = await _directory.GetAsync(cancellationToken).ConfigureAwait(false)
                ?? new VpnSnapshot(true, true, false, null, null, null, null, null);
        }
        else
        {
            storedSnapshot = await _directory.StoreAsync(conf, cancellationToken, takeover).ConfigureAwait(false);
        }

        VpnSnapshot enabled;
        try
        {
            enabled = await _directory.EnableAsync(
                    binding.Host,
                    binding.Port,
                    cancellationToken,
                    takeover,
                    ownerKeepsKey: KeepsKeyWhileFocused,
                    exitCertSha256: binding.CertSha256)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(enabled.TunnelToken))
            {
                throw new InvalidOperationException("local-service did not provide a tunnel token.");
            }

            _exit.UseToken(enabled.TunnelToken);
            _exitDialer = exitDialer;
            await StartCarrierAsync(binding.Host, binding.Port, enabled.TunnelToken, cancellationToken, binding.CertSha256, exitDialer).ConfigureAwait(false);
            var exitReady = await _directory.MarkReadyAsync(true, enabled.TunnelToken, cancellationToken).ConfigureAwait(false);
            if (!exitReady)
            {
                throw new InvalidOperationException("VPN exit is not ready.");
            }
        }
        catch (VpnExitInUseException)
        {
            // Another Client holds the live exit. Do not Disable — that would
            // tear down their WireGuard session. Caller adopts instead.
            throw;
        }
        catch
        {
            if (!reattach)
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

            throw;
        }

        return (binding, storedSnapshot, enabled);
    }

    /// <summary>
    /// Become a watcher of an exit another Client already runs. Caller holds
    /// <see cref="_gate"/> and must not start a local WireGuard process.
    /// </summary>
    private async Task AdoptLiveExitAsync(VpnSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (IsThisDevicesLiveExit(snapshot))
        {
            // The live exit is the one this device just became (a second flow, e.g. the profile
            // supply racing the poll, read it back). Adopting it would stop this device's own
            // tunnel and then route through its now-closed listener: keep running it.
            _logger.LogInformation(
                "VPN live exit at {ListenHost}:{ListenPort} is this device's own; keeping it",
                snapshot.ListenHost,
                snapshot.ListenPort);
            return;
        }

        await StopLocalTunnelAsync().ConfigureAwait(false);
        ClearExit();
        _weAreExit = false;
        _attachedToLocalService = false;

        var pin = snapshot.ExitCertSha256 ?? "";
        await StartCarrierAsync(
            snapshot.ListenHost!,
            snapshot.ListenPort!.Value,
            snapshot.TunnelToken,
            cancellationToken,
            pin).ConfigureAwait(false);
        UseRemoteTransportIfChanged(
            snapshot.ListenHost!,
            snapshot.ListenPort.Value,
            pin);
        _hasAdoptedExit = true;
        SetEnabledFlag(true, "adopted the exit run by " + (snapshot.ExitDevice ?? "another device"));
        _logger.LogInformation(
            "VPN exit adopted; profile in use by {ExitDevice}",
            snapshot.ExitDevice);
        SetStatus(ExitStatus(snapshot.ExitDevice));
    }

    /// <summary>
    /// This device ran its own tunnel and another device now holds the live
    /// exit on the same Mullvad key. Caller holds <see cref="_gate"/>. The route
    /// is swapped straight to the blocking dialer (never direct) while this
    /// device's tunnel stops, then to the other device's exit. A failure to
    /// reach that exit leaves the block in place (outer catch).
    /// </summary>
    private async Task StandDownForLiveExitAsync(VpnSnapshot snapshot, CancellationToken cancellationToken)
    {
        _logger.LogWarning(
            "VPN exit displaced: {ExitDevice} at {ListenHost}:{ListenPort} is the live exit; stopping this device's tunnel",
            snapshot.ExitDevice,
            snapshot.ListenHost,
            snapshot.ListenPort);
        UseRoute(FailClosedDialer.Instance);
        await StopLocalTunnelAsync(clearRoute: false).ConfigureAwait(false);
        ClearExit();
        _hasAdoptedExit = true;
        ClearStaleClaimClock();
        await WatchLiveExitAsync(snapshot, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Route through another device's live exit (caller checked <see cref="HasLiveExit"/>).</summary>
    private async Task WatchLiveExitAsync(VpnSnapshot snapshot, CancellationToken cancellationToken)
    {
        var listenHost = snapshot.ListenHost!;
        var listenPort = snapshot.ListenPort!.Value;
        var tunnelToken = snapshot.TunnelToken ?? "";
        var pin = snapshot.ExitCertSha256 ?? "";
        var sameSocket = _carrier.IsConnected
            && _carrier.Serves(listenHost, listenPort, pin)
            && snapshot.CarrierConnected != false;
        if (!sameSocket)
        {
            await _carrier.StopAsync().ConfigureAwait(false);
            await StartCarrierAsync(listenHost, listenPort, tunnelToken, cancellationToken, pin).ConfigureAwait(false);
        }

        UseRemoteTransportIfChanged(listenHost, listenPort, pin);
        SetEnabledState(true, ExitStatus(snapshot.ExitDevice));
    }

    /// <summary>
    /// Profile is enabled on LocalService but the exit is not ready yet. Stay
    /// fail-closed as a watcher; the 5s poll adopts when ExitReady returns.
    /// </summary>
    private async Task WaitForClaimedExitAsync(VpnSnapshot snapshot, CancellationToken cancellationToken)
    {
        NoteStaleClaim();
        await StopLocalTunnelAsync().ConfigureAwait(false);
        ClearExit();
        _weAreExit = false;
        _attachedToLocalService = false;
        _hasAdoptedExit = true;
        UseRoute(FailClosedDialer.Instance);
        SetEnabledFlag(true, "waiting for the exit claimed by " + (snapshot.ExitDevice ?? "another device"));
        _logger.LogInformation(
            "VPN profile claimed by {ExitDevice}; waiting for exit ready",
            snapshot.ExitDevice);
        SetStatus(
            string.IsNullOrWhiteSpace(snapshot.ExitDevice)
                ? "VPN is on. Exit is not ready yet; traffic is blocked."
                : "VPN is on. Exit is " + snapshot.ExitDevice + " (not ready yet); traffic is blocked.");
        _ = cancellationToken;
    }

    /// <summary>
    /// Caller already holds <see cref="_gate"/>. Start local wireproxy and attach
    /// (optionally with takeover) so this device becomes the LAN exit.
    /// </summary>
    private async Task BecomeExitWhileHoldingGateAsync(CancellationToken cancellationToken, bool takeover = false)
    {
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
            SetEnabledState(false, "Choose a WireGuard profile.");
            if (_supply.CanPromptForProfile)
            {
                ProfileRequested?.Invoke();
            }

            return;
        }

        await StopLocalTunnelAsync().ConfigureAwait(false);
        ClearExit();
        ClearRemoteTransport();

        SetTunnelStage(VpnPhase.LoadingConfig, reset: true);
        SetTunnelStage(VpnPhase.BringingTunnelUp);
        await _tunnel.StartAsync(_conf, WireProxyHttpPort, cancellationToken).ConfigureAwait(false);
        var boundPort = _tunnel.HttpPort > 0 ? _tunnel.HttpPort : WireProxyHttpPort;
        _activeLocalTunnelPort = boundPort;
        StartTunnelStageMonitor(boundPort);
        await _profileStore.SaveAsync(_conf, cancellationToken).ConfigureAwait(false);
        UseRoute(new WireProxyDialer(boundPort));

        if (!await TryProbeLocalServiceAsync(cancellationToken).ConfigureAwait(false))
        {
            ClearStaleClaimClock();
            _weAreExit = true;
            _reportedExitStageKey = -1;
            _hasAdoptedExit = true;
            _attachedToLocalService = false;
            SetEnabledFlag(true, "this device's tunnel is up (no local-service found)");
            SetStatus("VPN is on (this device).");
            return;
        }

        (VpnExitBinding Binding, VpnSnapshot Stored, VpnSnapshot Enabled) attached;
        try
        {
            attached = await AttachExitToLocalServiceAsync(
                    _conf,
                    boundPort,
                    cancellationToken,
                    takeover)
                .ConfigureAwait(false);
        }
        catch (VpnExitInUseException)
        {
            // Another device runs the exit on this Mullvad key: do not run a
            // second WireGuard session on the same key. The caller decides.
            await StopLocalTunnelAsync().ConfigureAwait(false);
            ClearExit();
            throw;
        }
        catch (Exception ex) when (IsLocalServiceAttachFailure(ex))
        {
            await StayOnOwnTunnelAfterAttachFailureAsync(ex).ConfigureAwait(false);
            return;
        }

        var (binding, storedSnapshot, enabled) = attached;
        ClearStaleClaimClock();
        _weAreExit = true;
        _reportedExitStageKey = -1;
        _hasAdoptedExit = true;
        _attachedToLocalService = true;
        _exitHost = binding.Host;
        _exitPort = binding.Port;
        _tunnelToken = enabled.TunnelToken;
        _exitCertSha256 = binding.CertSha256;
        SetEnabledFlag(true, "this device became the local-service exit");
        _logger.LogInformation(
            "VPN exit is {ExitDevice} via {ServerLabel}",
            enabled.ExitDevice ?? storedSnapshot.ExitDevice,
            enabled.ServerLabel ?? storedSnapshot.ServerLabel);
        SetStatus(ExitStatus(enabled.ExitDevice ?? storedSnapshot.ExitDevice));
    }

    private void NoteStaleClaim()
    {
        _staleClaimSinceUtc ??= _time.GetUtcNow();
    }

    private void ClearStaleClaimClock()
    {
        _staleClaimSinceUtc = null;
    }

    /// <summary>
    /// In front, on a head that keeps the shared key while focused
    /// (<see cref="IVpnSupplyGate.KeepsKeyWhileFocused"/>).
    /// </summary>
    private bool KeepsKeyWhileFocused => _supply.KeepsKeyWhileFocused && !_exitRoleSuspended;

    /// <summary>
    /// An enabled claim whose owner is a focused key holder, and whose
    /// listen host is not this device's. A live one means the first holder
    /// still has the key (stand down). A not-live one is a dead claim: wait
    /// <see cref="StaleClaimGrace"/>, then take over.
    /// </summary>
    private bool IsOtherKeyHolder(VpnSnapshot? snapshot) =>
        snapshot is { Enabled: true, OwnerKeepsKey: true }
        && !ListenHostIsThisDevice(snapshot.ListenHost);

    private bool ShouldTakeOverStaleClaim() =>
        CanSupply
        && _staleClaimSinceUtc is { } since
        && _time.GetUtcNow() - since >= StaleClaimGrace;

    private async Task DisableAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await TurnOffLockedAsync(persist: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The unsaved default for a device that can supply: start the tunnel and take the exit
    /// (caller holds the gate). The default stays on only while the tunnel verifies traffic: a
    /// successful start begins a <see cref="StageMonitorBudget"/> grace window (see
    /// <see cref="OwnTunnelHoldsTheDefault"/>), after which an unverified tunnel goes back to
    /// direct. On any start failure the device returns to direct at once and the next try is
    /// <see cref="AutoStartRetry"/> away.
    /// </summary>
    private async Task TryAutoStartExitAsync(CancellationToken cancellationToken)
    {
        _useVpn = true;
        _directory.SetUseVpn(true);
        Exception? failure = null;
        try
        {
            await BecomeExitWhileHoldingGateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is VpnExitInUseException or InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            failure = ex;
        }

        if (failure is null && Enabled && _weAreExit)
        {
            _nextAutoStartUtc = DateTimeOffset.MinValue;
            _autoUnverifiedSinceUtc = Volatile.Read(ref _routeVerified) == 1 ? null : _time.GetUtcNow();
            return;
        }

        _nextAutoStartUtc = _time.GetUtcNow() + AutoStartRetry;
        _logger.LogWarning(failure, "VPN default could not start this device's exit; staying direct and retrying later (no saved choice)");
        await TurnOffLockedAsync(persist: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether this device's own tunnel may keep the unsaved default on: its traffic is verified,
    /// or it is still inside the <see cref="StageMonitorBudget"/> grace window since it was first
    /// seen unverified. An explicit choice never asks this: an explicit On stays on and fails
    /// closed.
    /// </summary>
    private bool OwnTunnelHoldsTheDefault()
    {
        if (Volatile.Read(ref _routeVerified) == 1)
        {
            _autoUnverifiedSinceUtc = null;
            return true;
        }

        var now = _time.GetUtcNow();
        _autoUnverifiedSinceUtc ??= now;
        return now - _autoUnverifiedSinceUtc.Value < StageMonitorBudget;
    }

    /// <summary>
    /// The unsaved default goes back to direct (caller holds the gate). When this device was the
    /// exit, the next automatic start waits <see cref="AutoStartRetry"/> so a dead profile is not
    /// restarted on every poll.
    /// </summary>
    private async Task TurnOffUnsavedDefaultAsync(CancellationToken cancellationToken)
    {
        if (_weAreExit)
        {
            _nextAutoStartUtc = _time.GetUtcNow() + AutoStartRetry;
        }

        await TurnOffLockedAsync(persist: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Turns this device's VPN off (caller holds the gate). <paramref name="persist"/> is false for
    /// the automatic default going back to direct: the choice stays unmade.
    /// </summary>
    private async Task TurnOffLockedAsync(bool persist, CancellationToken cancellationToken)
    {
        // ONLY the supplier that is the exit of the local-service stops the
        // shared exit. Any other device (e.g. Android TV watching the exit)
        // only turns itself off: it detaches its own route and never asks the
        // local-service to disable the exit the other devices are still using.
        // An explicit off (persist) saves "do not use VPN on this device",
        // including for the owner, so a later exit supplied by another device
        // does not silently switch this device back on. The automatic default
        // going back to direct (persist false) saves nothing: the choice stays
        // unmade and the default can turn on again.
        // The claim is ours whenever this device is the exit and holds its token, even
        // while the LAN attach is between retries: release it with that token, or
        // LocalService keeps failing every play call closed for a VPN nobody wants.
        var ownClaimToken = _weAreExit ? _tunnelToken : null;
        _autoUnverifiedSinceUtc = null;
        if (persist)
        {
            SetUseVpn(false);
        }
        else
        {
            _useVpn = false;
            _directory.SetUseVpn(false);
        }

        ClearStaleClaimClock();

        // Publish the local off state FIRST. The DoH row, the Use-VPN
        // switch and the status line all read from Enabled/Status via
        // Changed, so they update immediately instead of after the slow
        // server disable and the WebSocket carrier stop below.
        _lastError = null;
        SetEnabledFlag(false, "turned off on this device");
        ClearRoute();
        SetStatus("VPN is off.");

        try
        {
            if (!string.IsNullOrWhiteSpace(ownClaimToken))
            {
                try
                {
                    await _directory.DisableOwnClaimAsync(ownClaimToken, cancellationToken).ConfigureAwait(false);
                    _logger.LogWarning("VPN claim released on local-service: turned off on this device");
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
                {
                    _logger.LogWarning(ex, "VPN claim release did not reach the local-service; play calls go direct with the VPN-off flag");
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

    private void SetUseVpn(bool enabled)
    {
        _useVpn = enabled;
        _useVpnChoice = enabled;
        _directory.SetUseVpn(enabled);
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
        StopTunnelStageMonitor();
        Volatile.Write(ref _tunnelStarting, 0);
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

    /// <summary>
    /// Every change of <see cref="Enabled"/> (the Use VPN switch) goes through
    /// here so the reason is always in the log, at Warning so Android's log
    /// pruning keeps it next to the app's chatty Information lines.
    /// </summary>
    private void SetEnabledFlag(bool enabled, string reason)
    {
        if (Enabled == enabled)
        {
            return;
        }

        Enabled = enabled;
        if (enabled)
        {
            Volatile.Write(ref _tunnelStarting, 0);
        }

        _logger.LogWarning("VPN switched {State}: {Reason}", enabled ? "on" : "off", reason);
    }

    /// <summary>
    /// local-service failures while attaching as its LAN exit. The exit being
    /// in use on another device is not one: that is about the Mullvad key.
    /// </summary>
    private static bool IsLocalServiceAttachFailure(Exception ex) =>
        ex is not VpnExitInUseException
        && ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException;

    /// <summary>
    /// This device's tunnel is up and routed; attaching it as local-service's
    /// LAN exit failed. Undo the half-attach, stay on in standalone mode, and
    /// let the poll retry the attach after <see cref="DeferredAttachRetry"/>.
    /// </summary>
    private async Task StayOnOwnTunnelAfterAttachFailureAsync(Exception ex)
    {
        await _exit.StopAsync().ConfigureAwait(false);
        await _carrier.StopAsync().ConfigureAwait(false);
        ClearStaleClaimClock();
        _weAreExit = true;
        _reportedExitStageKey = -1;
        _hasAdoptedExit = true;
        _attachedToLocalService = false;
        _exitHost = null;
        _exitPort = null;
        _tunnelToken = null;
        _exitCertSha256 = null;
        _nextDeferredAttachUtc = _time.GetUtcNow() + DeferredAttachRetry;
        _logger.LogWarning(ex, "VPN local-service exit attach failed; this device's tunnel stays up");
        SetEnabledState(true, "VPN is on (this device). Reconnecting to local-service (retrying).");
        ScheduleSelfTestDiagnostics();
    }

    /// <summary>
    /// local-service lost or released this device's exit claim. Only the LAN
    /// exit role ends: the WireGuard tunnel, the route through it and Use VPN
    /// all stay as they are. The next poll re-attaches (standalone branch).
    /// </summary>
    private async Task DetachFromLocalServiceKeepTunnelAsync(
        string reason,
        string status = "VPN is on (this device). Reconnecting to local-service (retrying).")
    {
        var wasAttached = _attachedToLocalService;
        if (wasAttached)
        {
            await _exit.StopAsync().ConfigureAwait(false);
            await _carrier.StopAsync().ConfigureAwait(false);
        }

        ClearStaleClaimClock();
        _attachedToLocalService = false;
        _hasAdoptedExit = true;
        _exitHost = null;
        _exitPort = null;
        _tunnelToken = null;
        _exitCertSha256 = null;
        _nextDeferredAttachUtc = DateTimeOffset.MinValue;
        RestoreOwnerRouteIfBlocked();
        if (wasAttached)
        {
            _logger.LogWarning("VPN local-service exit detached ({Reason}); this device's tunnel stays up", reason);
        }

        SetEnabledState(true, status);
    }

    /// <summary>
    /// The app went to the background (<paramref name="foreground"/> false) or
    /// came back. In the background this is a lifecycle pause, not a user
    /// switch-off: the exit claim is released, this device's own wireproxy
    /// process is stopped (one Mullvad key, one session), and Use VPN stays
    /// on — never <see cref="SetEnabledAsync"/> false, and no foreground
    /// service. Playback is stopped by the Android player on OnPause/OnStop.
    /// Back in front, if Use VPN is still on, this device restarts its own
    /// tunnel and re-attaches as the exit only when it is free (no takeover);
    /// a live exit on another device is adopted instead of starting a second
    /// session on the same key.
    /// </summary>
    public async Task SetForegroundAsync(bool foreground, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (foreground)
            {
                if (!_exitRoleSuspended)
                {
                    return;
                }

                _exitRoleSuspended = false;
                _nextDeferredAttachUtc = DateTimeOffset.MinValue;
                _logger.LogInformation("VPN: app is in the foreground; resuming the tunnel if Use VPN is on");
                if (_useVpn)
                {
                    await ResumeAfterBackgroundAsync(cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            if (_exitRoleSuspended)
            {
                return;
            }

            _exitRoleSuspended = true;
            if (_weAreExit && _attachedToLocalService)
            {
                try
                {
                    // Present the claim's token: without it LocalService refuses the release
                    // (409, logged below) and keeps failing play calls closed.
                    if (!string.IsNullOrWhiteSpace(_tunnelToken))
                    {
                        await _directory.DisableOwnClaimAsync(_tunnelToken, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await _directory.DisableAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
                {
                    // local-service is gone or already released the claim; the
                    // owner-gone grace there releases it either way.
                    _logger.LogInformation(ex, "VPN exit release did not reach local-service");
                }
            }

            await StopLocalTunnelAsync().ConfigureAwait(false);
            ClearExit();
            ClearRemoteTransport();
            UseRoute(FailClosedDialer.Instance);
            _logger.LogInformation("VPN: app is in the background; this device's tunnel is stopped and the exit claim is released; Use VPN stays on");
            SetEnabledState(true, "VPN is on. Paused while the app is in the background.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Caller holds <see cref="_gate"/>. Use VPN is on and the app is in
    /// front again: start this device's own tunnel and attach as the exit
    /// only if it is free; if another device already holds a live exit,
    /// adopt it so there is never a second session on the same Mullvad key.
    /// </summary>
    private async Task ResumeAfterBackgroundAsync(CancellationToken cancellationToken)
    {
        VpnSnapshot? current = null;
        try
        {
            current = await _directory.GetAsync(cancellationToken).ConfigureAwait(false);
            _lastSnapshot = current;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
        {
            // No local-service: fall through and start this device's tunnel.
            _logger.LogInformation(ex, "VPN resume: local-service was not reachable; starting this device's tunnel");
        }

        if (HasLiveExit(current))
        {
            await AdoptLiveExitAsync(current!, cancellationToken).ConfigureAwait(false);
            return;
        }

        // If the release on the way to the background never reached
        // local-service, the claim there is still this device's own: re-claim
        // it at once (same rule as the refresh path and SupplyProfileAsync).
        // A claim that is not ours is never taken over.
        try
        {
            await BecomeExitWhileHoldingGateAsync(cancellationToken, takeover: IsOwnClaim(current)).ConfigureAwait(false);
        }
        catch (VpnExitInUseException ex)
        {
            _logger.LogInformation(ex, "VPN resume: another device claimed the exit first");
            try
            {
                current = await _directory.GetAsync(cancellationToken).ConfigureAwait(false);
                _lastSnapshot = current;
            }
            catch (Exception readEx) when (readEx is InvalidOperationException or IOException or HttpRequestException)
            {
                current = null;
            }

            if (HasLiveExit(current))
            {
                await AdoptLiveExitAsync(current!, cancellationToken).ConfigureAwait(false);
                return;
            }

            UseRoute(FailClosedDialer.Instance);
            SetEnabledState(true, "VPN exit is in use on another device; reconnecting.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            _logger.LogInformation(ex, "VPN resume after background did not finish");
            UseRoute(FailClosedDialer.Instance);
            SetEnabledState(true, "VPN is on. Reconnecting (retrying).");
        }
    }

    /// <summary>
    /// An enabled claim that is not a live exit and whose listen host is the
    /// LAN address this device advertises to that local-service: this device's
    /// own earlier claim (the WireGuard device name in the snapshot is the
    /// same for every Client, so it cannot identify the claimant).
    /// </summary>
    private bool IsOwnClaim(VpnSnapshot? snapshot) =>
        snapshot is { Enabled: true }
        && !HasLiveExit(snapshot)
        && ListenHostIsThisDevice(snapshot.ListenHost);

    private bool ListenHostIsThisDevice(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)
            || string.IsNullOrWhiteSpace(_directory.ServiceBaseUrl))
        {
            return false;
        }

        string? ours;
        try
        {
            ours = _exit.SelectHost(_directory.ServiceBaseUrl);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or IOException or System.Net.Sockets.SocketException)
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(ours)
            && string.Equals(ours, host, StringComparison.Ordinal);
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
        _exitCertSha256 = null;
        _exitDialer = null;
    }

    private void UseRemoteTransportIfChanged(string listenHost, int listenPort, string pinSha256)
    {
        // Routing through the exit is what adopts it (see _hasAdoptedExit).
        _hasAdoptedExit = true;
        // Skip only when this very exit's dialer is still installed. A route cleared since
        // (stopping this device's own tunnel clears it) must be reinstalled, or traffic would
        // go direct while VPN is wanted (CLI-FC-01, CLI-KEY-02).
        if (string.Equals(_remoteExitHost, listenHost, StringComparison.Ordinal)
            && _remoteExitPort == listenPort
            && string.Equals(_remoteTunnelToken, pinSha256, StringComparison.Ordinal)
            && _realRouteInstalled
            && !_failClosedInstalled)
        {
            return;
        }

        _remoteExitHost = listenHost;
        _remoteExitPort = listenPort;
        _remoteTunnelToken = pinSha256;
        UseRoute(new RemoteExitProxyDialer(listenHost, listenPort, _directory.AccessTokenAsync, pinSha256));
    }

    private void UseRoute(IVpnDialer dialer)
    {
        _failClosedInstalled = dialer is FailClosedDialer;
        _realRouteInstalled = dialer is not FailClosedDialer;
        Interlocked.Exchange(ref _routeVerified, 0);
        // Failures against the previous route say nothing about the new one.
        ResetConnectFailures();
        _transport?.Use(dialer);
        PublishStateIfMoved();
    }

    private void ClearRoute()
    {
        _failClosedInstalled = false;
        _realRouteInstalled = false;
        Interlocked.Exchange(ref _routeVerified, 0);
        Interlocked.Exchange(ref _connectFaultSticky, 0);
        ResetConnectFailures();
        _transport?.Clear();
        PublishStateIfMoved();
    }

    /// <summary>
    /// A route change moves <see cref="ConnectionState"/> without a status
    /// line necessarily following, so tell subscribers here. The route is
    /// already installed when this runs, so a Connected event never precedes
    /// a working dialer and a Reconnecting event never precedes the block.
    /// </summary>
    private int PublishKey()
    {
        var phase = PhaseStatus;
        return ((int)ConnectionState * 64) + ((int)phase.Phase * 8) + (int)phase.FailedAt
               + (phase.ExitDevice is null ? 0 : 1024);
    }

    private void PublishStateIfMoved(bool force = false)
    {
        var state = PublishKey();
        if (Interlocked.Exchange(ref _publishedState, state) == state && !force)
        {
            return;
        }

        Interlocked.Increment(ref _changeCount);
        LogPhaseIfChanged();
        ReportExitStageIfOwner();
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

    /// <summary>The snapshot's live exit is the exit this device is running right now.</summary>
    private bool IsThisDevicesLiveExit(VpnSnapshot snapshot) =>
        _weAreExit
        && _attachedToLocalService
        && _exitPort is not null
        && !string.IsNullOrWhiteSpace(_exitHost)
        && string.Equals(_exitHost, snapshot.ListenHost, StringComparison.Ordinal)
        && _exitPort == snapshot.ListenPort;

    private static bool HasLiveExit(VpnSnapshot? snapshot) =>
        snapshot is { Enabled: true, ExitReady: true }
        && !string.IsNullOrWhiteSpace(snapshot.ListenHost)
        && snapshot.ListenPort is >= 1 and <= 65535
        && !string.IsNullOrWhiteSpace(snapshot.ExitCertSha256);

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

    private async Task StartCarrierAsync(
        string listenHost,
        int listenPort,
        string? tunnelToken,
        CancellationToken cancellationToken,
        string? exitCertSha256 = null,
        IVpnDialer? localExit = null)
    {
        if (string.IsNullOrWhiteSpace(_directory.ServiceBaseUrl))
        {
            throw new InvalidOperationException("local-service was not found.");
        }

        if (string.IsNullOrWhiteSpace(listenHost) || listenPort is < 1 or > 65535)
        {
            throw new InvalidOperationException("This device has no tunnel token.");
        }

        var access = await _directory.AccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(access))
        {
            throw new InvalidOperationException("Not signed in.");
        }

        // New clients are HTTPS-only: the access token goes on the websocket upgrade, so a
        // plain-HTTP LocalService base is refused (tests that do not wire trust may still use ws).
        var secure = _directory.ServiceBaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (_localServiceTrust is not null && !secure)
        {
            throw new LocalServiceDowngradeException(LocalServiceTls.DowngradeMessage);
        }

        var uri = new UriBuilder(_directory.ServiceBaseUrl) { Scheme = secure ? "wss" : "ws", Path = "/vpn/tunnel" }.Uri;
        await _carrier.StartAsync(
            new VpnCarrierRequest(
                uri,
                access,
                _directory.ConnectionId,
                listenHost,
                listenPort,
                tunnelToken ?? "",
                ExitCertSha256: exitCertSha256,
                AccessTokenProvider: _directory.AccessTokenAsync,
                LocalServicePinSha256: _localServiceTrust?.Pin?.Sha256,
                LocalExit: localExit),
            cancellationToken).ConfigureAwait(false);
    }

    private void SetEnabledState(bool enabled, string status)
    {
        // CONNECT faults and self-test / diagnostics lines own the status
        // row. Healthy directory polls must not paint "Exit is …" over them
        // before the user can read the hop (5s poll was wiping it).
        if ((IsHeldDiagnosticStatus(Status) || _time.GetUtcNow() < _diagnosticResultHeldUntilUtc)
            && IsNominalConnectedStatus(status))
        {
            var enabledMoved = Enabled != enabled;
            SetEnabledFlag(enabled, status);
            if (enabledMoved)
            {
                PublishStateIfMoved();
                Interlocked.Increment(ref _changeCount);
                Changed?.Invoke();
            }

            return;
        }

        var changed = Enabled != enabled || !string.Equals(Status, status, StringComparison.Ordinal);
        SetEnabledFlag(enabled, status);
        if (changed)
        {
            SetStatus(status);
        }
    }

    private static bool IsNominalConnectedStatus(string status) =>
        status.StartsWith("VPN is on.", StringComparison.Ordinal)
        || string.Equals(status, "VPN is on (this device).", StringComparison.Ordinal);

    /// <summary>
    /// Status lines a nominal poll must not paint over. "Running VPN
    /// diagnostics…" only while a self-test is actually in flight: once it
    /// has ended it must never pin the row (Windows sat on it for good).
    /// </summary>
    private bool IsHeldDiagnosticStatus(string status) =>
        status.StartsWith("VPN CONNECT failed", StringComparison.Ordinal)
        || status.StartsWith("VPN self-test failed", StringComparison.Ordinal)
        || (IsRunningDiagnosticsStatus(status) && Volatile.Read(ref _selfTestInFlight) != 0);

    private static bool IsRunningDiagnosticsStatus(string status) =>
        status.StartsWith("Running VPN diagnostics", StringComparison.Ordinal);

    /// <summary>
    /// True when a self-test failure means CONNECT / tunnel / exit is broken,
    /// not merely that the public IP probe endpoint rate-limited us, and not a
    /// client-side LocalService API / auth miss (404 endpoint missing, etc.).
    /// </summary>
    private static bool IsTunnelPathFailure(VpnSelfTestReport report)
    {
        if (report.Ok)
        {
            return false;
        }

        var hop = report.FailedHop ?? "";
        if (hop.StartsWith("connection.", StringComparison.Ordinal)
            || hop.StartsWith("auth.", StringComparison.Ordinal)
            || hop.StartsWith("response.", StringComparison.Ordinal))
        {
            return false;
        }

        if (string.Equals(hop, "egress.probe", StringComparison.Ordinal)
            && report.ViaVpn
            && IsRateLimitedProbeError(report.Error))
        {
            return false;
        }

        return true;
    }

    private static bool IsRateLimitedProbeError(string? error) =>
        !string.IsNullOrWhiteSpace(error)
        && (error.Contains("429", StringComparison.Ordinal)
            || error.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase));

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

                        SetTunnelStage(VpnPhase.LoadingConfig, reset: true);
                        SetTunnelStage(VpnPhase.BringingTunnelUp);
                        await _tunnel.StartAsync(_conf, WireProxyHttpPort, _watch.Token).ConfigureAwait(false);
                        var port = _tunnel.HttpPort > 0 ? _tunnel.HttpPort : WireProxyHttpPort;
                        _activeLocalTunnelPort = port;
                        StartTunnelStageMonitor(port);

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
                                _exitCertSha256 = binding.CertSha256;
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

            // The carrier to LocalService has no change event: each poll re-checks it so the
            // chip leaves Connected within one poll of the carrier dropping (and comes back).
            PublishStateIfMoved();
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
        Interlocked.Exchange(ref _publishedState, PublishKey());
        Interlocked.Increment(ref _changeCount);
        LogPhaseIfChanged();
        ReportExitStageIfOwner();
        Changed?.Invoke();
    }

    /// <summary>
    /// A tunnel CONNECT failed while Use VPN is on. A single failure (proxy
    /// closed mid-CONNECT, one dial timeout) is debounced: it is logged and a
    /// quiet health probe runs, which latches Reconnecting only if the tunnel
    /// path itself is broken. <see cref="ConnectFailureThreshold"/> consecutive
    /// failures inside <see cref="ConnectFailureWindow"/> latch Reconnecting +
    /// status until a dial succeeds (or VPN is turned off), then diagnose. A
    /// successful dial in between resets the count.
    /// </summary>
    private void OnTransportConnectFailed(Exception ex)
    {
        if (!_useVpn && !Enabled)
        {
            return;
        }

        // FailClosedDialer refusals are intentional policy while waiting for a
        // claimed exit / outage — not a tunnel fault. Do not latch sticky,
        // overwrite wait/blocked status, or schedule self-test.
        if (_failClosedInstalled)
        {
            return;
        }

        var detail = ex switch
        {
            OperationCanceledException => "CONNECT timed out or was cancelled",
            TimeoutException => "CONNECT timed out",
            _ => string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message
        };

        if (!RecordConnectFailure(out var failures))
        {
            _logger.LogInformation(
                "VPN tunnel CONNECT failed ({Failures}/{Threshold} within {WindowSeconds}s); not reconnecting yet: {Detail}",
                failures,
                ConnectFailureThreshold,
                (int)ConnectFailureWindow.TotalSeconds,
                detail);
            ScheduleSelfTestDiagnostics(quiet: true);
            return;
        }

        _logger.LogWarning(
            ex,
            "VPN tunnel CONNECT failed {Failures} times within {WindowSeconds}s: {Detail}",
            failures,
            (int)ConnectFailureWindow.TotalSeconds,
            detail);
        _failureReason = detail;
        Interlocked.Exchange(ref _connectFaultSticky, 1);
        SetStatus("VPN CONNECT failed: " + detail + " — diagnosing…");
        ScheduleSelfTestDiagnostics();
    }

    /// <summary>
    /// Counts one dial failure. Returns true once
    /// <see cref="ConnectFailureThreshold"/> consecutive failures have landed
    /// inside <see cref="ConnectFailureWindow"/> of the first one.
    /// </summary>
    private bool RecordConnectFailure(out int failures)
    {
        var now = _time.GetUtcNow();
        lock (_connectFailureGate)
        {
            if (_connectFailureCount == 0 || now - _connectFailureFirstUtc > ConnectFailureWindow)
            {
                _connectFailureFirstUtc = now;
                _connectFailureCount = 0;
            }

            _connectFailureCount++;
            failures = _connectFailureCount;
            return failures >= ConnectFailureThreshold;
        }
    }

    private void ResetConnectFailures()
    {
        lock (_connectFailureGate)
        {
            _connectFailureCount = 0;
        }
    }

    /// <summary>
    /// A dial through the tunnel succeeded. Reset the failure debounce and
    /// clear the sticky CONNECT fault so the chip can return to Connected and
    /// directory polls may set Exit status.
    /// </summary>
    /// <summary>What a dial that got through the route does (tests have no real exit to dial).</summary>
    internal void MarkRouteVerified() => OnTransportConnectSucceeded();

    private void OnTransportConnectSucceeded()
    {
        ResetConnectFailures();
        var firstProof = _realRouteInstalled && Interlocked.Exchange(ref _routeVerified, 1) == 0;
        if (Interlocked.Exchange(ref _connectFaultSticky, 0) == 0)
        {
            if (firstProof)
            {
                PublishStateIfMoved();
            }

            return;
        }

        PublishStateIfMoved();
        // Release held CONNECT / failed-diagnostic Status so the chip and the
        // next Exit poll are not stuck on the old fault after recovery.
        if (Enabled && IsHeldDiagnosticStatus(Status))
        {
            SetStatus("VPN is on.");
        }
    }

    /// <summary>
    /// Asks the local-service to name the broken hop on the VPN egress path
    /// and replaces <see cref="Status"/> with that diagnostic. Runs after a
    /// VPN failure or an explicit <see cref="RunDiagnosticsAsync"/> call. One
    /// in flight at a time. Skipped while this device still needs the user to
    /// pick a WireGuard file — self-test must not overwrite "Choose a
    /// WireGuard profile." (see Vardy-Party/Client#187).
    /// </summary>
    /// <param name="quiet">
    /// Health probe after a debounced CONNECT failure: leaves <see cref="Status"/>
    /// alone unless the probe proves the tunnel path (or this device's conf) is
    /// broken, in which case it latches Reconnecting like a loud run.
    /// </param>
    private void ScheduleSelfTestDiagnostics(bool quiet = false)
    {
        if (_supply.CanPromptForProfile && string.IsNullOrWhiteSpace(_conf))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _selfTestInFlight, 1, 0) != 0)
        {
            return;
        }

        _ = RunSelfTestDiagnosticsAsync(quiet);
    }

    private async Task RunSelfTestDiagnosticsAsync(bool quiet)
    {
        // Loud: a menu request that this run has not already served, or a
        // non-quiet failure run. Loud runs always end on a terminal status line.
        bool Loud() =>
            !quiet
            || Volatile.Read(ref _diagnosticsRequestId) > Volatile.Read(ref _diagnosticsServedId);
        using var budget = new CancellationTokenSource(SelfTestBudget, _time);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_watch.Token, budget.Token);

            // Verify the conf this device feeds wireproxy before trusting the
            // local-service path. Never put key material into Status.
            var localConf = _conf;
            if (string.IsNullOrWhiteSpace(localConf))
            {
                try
                {
                    localConf = await _profileStore.LoadAsync(linked.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException)
                {
                    localConf = null;
                }
            }

            // Still no file: keep the actionable picker wording. Do not ask
            // LocalService and paint tunnel.connected over "Choose a profile".
            if (string.IsNullOrWhiteSpace(localConf) && _supply.CanPromptForProfile)
            {
                if (Loud())
                {
                    SetStatus("Choose a WireGuard profile.");
                }

                return;
            }

            var localConfError = string.IsNullOrWhiteSpace(localConf)
                ? (_weAreExit || _supply.CanSupply ? "no WireGuard conf loaded on this device" : null)
                : WireGuardConfDiagnostics.Validate(localConf);

            var report = await _directory.RunSelfTestAsync(linked.Token).ConfigureAwait(false);
            if (_watch.IsCancellationRequested)
            {
                return;
            }

            if (report is null)
            {
                _logger.LogWarning("VPN self-test returned no report");
                if (Loud())
                {
                    SetDiagnosticResult("VPN diagnostics did not get an answer from local-service.");
                }

                return;
            }

            // Picker became the right next step while the probe ran.
            if (_supply.CanPromptForProfile && string.IsNullOrWhiteSpace(_conf) && string.IsNullOrWhiteSpace(localConf))
            {
                if (Loud())
                {
                    SetStatus("Choose a WireGuard profile.");
                }

                return;
            }

            if (localConfError is not null)
            {
                var service = VpnSelfTestStatus.Format(report);
                // Local conf is this device's supply fault — block until fixed.
                Interlocked.Exchange(ref _connectFaultSticky, 1);
                SetStatus(
                    "VPN self-test failed at conf.local: " + localConfError
                    + (report.Ok ? "" : " | service: " + service));
                return;
            }

            var tunnelPathFailed = !report.Ok && IsTunnelPathFailure(report);
            var latch = tunnelPathFailed && SelfTestFailureIsThisDevicesPath(report);
            var loud = Loud();
            if (!loud && !latch)
            {
                // Debounced blip and the probe says this device's path is
                // fine: keep the current chip and status; the failure count
                // still escalates if more dials fail.
                _logger.LogInformation(
                    "VPN health probe after a CONNECT failure: {Result}",
                    report.Ok
                        ? "ok"
                        : "failure at " + report.FailedHop + (tunnelPathFailed ? " (not this device's path)" : ""));
                return;
            }

            var text = VpnSelfTestStatus.Format(report);
            var endpoint = WireGuardConfDiagnostics.DescribeEndpoint(localConf);
            if (report.Ok && !string.IsNullOrWhiteSpace(endpoint))
            {
                text += " Conf Endpoint " + endpoint + ".";
            }

            if (tunnelPathFailed && !latch)
            {
                // local-service's view of its own exit, not this device's
                // tunnel: report it, never flip this device's state for it.
                _logger.LogInformation(
                    "VPN self-test failure at {Hop} is local-service's exit path, not this device's tunnel",
                    report.FailedHop);
                text = "VPN is on (this device). local-service reports: " + text;
            }

            // Hold the diagnostic line against the 5s "Exit is …" poll. Only
            // latch Reconnecting when this device's own path failed — not when
            // egress.probe is a throttled geo lookup after proxy.open already
            // proved the VPN works, and not for LocalService's own exit state.
            if (latch)
            {
                Interlocked.Exchange(ref _connectFaultSticky, 1);
            }

            SetStatus(text);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !_watch.IsCancellationRequested)
        {
            var text = SelfTestTimeoutStatus();
            _logger.LogWarning(
                "VPN self-test did not finish within {BudgetSeconds:0}s: {Status}",
                SelfTestBudget.TotalSeconds,
                text);
            if (Loud() || IsRunningDiagnosticsStatus(Status))
            {
                SetDiagnosticResult(text);
            }
        }
        catch (OperationCanceledException)
        {
            // The coordinator is being disposed.
        }
        catch (Exception ex) when (
            ex is InvalidOperationException
                or IOException
                or HttpRequestException
                or WebSocketException)
        {
            _logger.LogWarning(ex, "VPN self-test could not run");
            if (Loud() || IsRunningDiagnosticsStatus(Status))
            {
                SetDiagnosticResult("VPN diagnostics failed: " + ex.Message);
            }
        }
        finally
        {
            // Serve Diagnose presses seen during this run before releasing
            // the in-flight slot. A press that arrives after this (the
            // window the previous clear-request-first finally lost) stays
            // pending and starts one more run. Never paint "did not finish"
            // over that press.
            if (Loud())
            {
                Interlocked.Exchange(ref _diagnosticsServedId, Volatile.Read(ref _diagnosticsRequestId));
            }

            DiagnosticsRunEnding?.Invoke();

            Interlocked.Exchange(ref _selfTestInFlight, 0);
            if (!_watch.IsCancellationRequested
                && Volatile.Read(ref _diagnosticsRequestId) > Volatile.Read(ref _diagnosticsServedId))
            {
                if (!IsRunningDiagnosticsStatus(Status))
                {
                    SetStatus("Running VPN diagnostics…");
                }

                ScheduleSelfTestDiagnostics();
            }

            if (!_watch.IsCancellationRequested
                && Volatile.Read(ref _selfTestInFlight) == 0
                && IsRunningDiagnosticsStatus(Status))
            {
                // Belt and braces: nothing above may leave the row on
                // "Running VPN diagnostics…" once no run is in flight.
                _logger.LogWarning("VPN diagnostics ended without a result line");
                SetDiagnosticResult("VPN diagnostics did not finish. Try again.");
            }
        }
    }

    /// <summary>
    /// A diagnostics run that produced no hop report (timed out, no answer,
    /// could not run). The line is held against nominal "VPN is on…" polls for
    /// <see cref="DiagnosticResultHold"/> so it can be read, then yields.
    /// </summary>
    private void SetDiagnosticResult(string text)
    {
        _diagnosticResultHeldUntilUtc = _time.GetUtcNow() + DiagnosticResultHold;
        SetStatus(text);
    }

    private string SelfTestTimeoutStatus()
    {
        var snapshot = _lastSnapshot;
        if (!_weAreExit && snapshot is { Enabled: true } && !string.IsNullOrWhiteSpace(snapshot.ExitDevice))
        {
            return "VPN exit is in use by " + snapshot.ExitDevice + " and is not responding.";
        }

        return "VPN diagnostics timed out.";
    }

    /// <summary>
    /// Whether a self-test hop failure reported by LocalService is about the
    /// path this device's own traffic takes. A watcher's traffic goes through
    /// LocalService's exit, so every tunnel-path hop counts. A device on its
    /// own tunnel that is not attached has LocalService nowhere in its path:
    /// nothing counts. The attached exit owner: only the hops that go through
    /// its tunnel (<c>proxy.*</c>, <c>egress.*</c>), not LocalService's own
    /// <c>vpn.*</c> / <c>exit.*</c> / <c>tunnel.*</c> state.
    /// </summary>
    private bool SelfTestFailureIsThisDevicesPath(VpnSelfTestReport report)
    {
        if (!_weAreExit)
        {
            return true;
        }

        if (!_attachedToLocalService)
        {
            return false;
        }

        var hop = report.FailedHop ?? "";
        return hop.StartsWith("proxy.", StringComparison.Ordinal)
            || hop.StartsWith("egress.", StringComparison.Ordinal);
    }
}
