using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Security.Cryptography;
using System.Text;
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

    /// <summary>A caller on this device's own address used the exit recently (see <see cref="ExitPeerTracker.OwnAddressActive"/>).</summary>
    bool OwnAddressActive => false;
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

    public bool OwnAddressActive
    {
        get
        {
            lock (_gate)
            {
                return _peers?.OwnAddressActive ?? false;
            }
        }
    }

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
public sealed class VpnCoordinator : IVpnCoordinator, IVpnStatusSink, IVpnRouteControl, IVpnExitControl, IVpnServerSwitch, IDisposable
{
    private readonly IVpnStartServer? _startServer;

    /// <summary>Test hook: the start chooser the container handed over.</summary>
    internal IVpnStartServer? StartServer => _startServer;

    private readonly IVpnDirectory _directory;
    private readonly IVpnExitHost _exit;
    private readonly IVpnCarrierHost _carrier;
    private readonly TrackedVpnTunnel _tunnel;
    private readonly IVpnSupplyGate _supply;
    private readonly IVpnClientRoute _clientRoute;
    private readonly VpnState _state = new();
    private readonly IVpnProfileStore _profileStore;
    private readonly IVpnUsePreferencesStore? _usePreferences;
    private readonly ILocalServiceTrust? _localServiceTrust;

    private readonly ILogger<VpnCoordinator> _logger;
    internal const int WireProxyHttpPort = 25345;
    private readonly CancellationTokenSource _watch = new();

    public string? ProfileRefusalText =>
        _state.ProfileRefusal is { } reason ? VardyParty.Kernel.VpnRefusalText.ProfileRefused(reason) : null;

    private void NoteProfileRefusal(Exception ex)
    {
        // Any other failure replaces an earlier refusal, so that it does not hide this one.
        _state.ProfileRefusal = ex is VpnProfileRefusedException ? ex.Message : null;
    }

    private string OwnTunnelOnlyStatus() =>
        ProfileRefusalText is { } refused
            ? "VPN is on (this device). " + refused
            : "VPN is on (this device). Reconnecting to local-service (retrying).";

    /// <inheritdoc />
    public bool LocalServiceReachable => !_state.LocalServiceUnreachable;
    internal static readonly TimeSpan AutoStartRetry = TimeSpan.FromSeconds(30);

    /// <summary>
    /// When this device's own tunnel was first seen without verified traffic under the unsaved
    /// default. The default stays on for <see cref="StageMonitorBudget"/> from here, then goes
    /// back to direct; null while verified or when this device is not the exit.
    /// </summary>
    private DateTimeOffset? _autoUnverifiedSinceUtc;
    /// <summary>The route currently installed is the blocking dialer, not a tunnel.</summary>
    private volatile bool _failClosedInstalled;
    /// <summary>
    /// A tunnel CONNECT failed while Use VPN is on. Stays set until a dial
    /// succeeds or VPN is turned off so a later healthy directory poll cannot
    /// paint the exit line over a real failure.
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
    /// <summary>Holds the <see cref="Changed"/> event, the change count and the <see cref="ConnectionState"/> key subscribers were last told about.</summary>
    private readonly VpnStatusPublisher _publisher = new((int)VpnConnectionState.Off);
    private readonly VpnProfileSupply _profileSupply;
    private readonly VpnCarrierLifecycle _carrierLifecycle;
    /// <summary>The last stage written to the log (one info line per transition).</summary>
    private string _loggedPhaseKey = "";
    /// <summary>1 while this device is bringing its own tunnel up and has not switched VPN on yet.</summary>
    private int _tunnelStarting;
    /// <summary>Polls the tunnel's WireGuard stats (handshake, rx/tx) while it comes up.</summary>
    private CancellationTokenSource? _stageMonitor;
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
    /// <summary>
    /// A diagnostics result line held against nominal polls: the text and when the hold ends. One reference, swapped
    /// atomically (the UI, the self-test and the poll run on different threads). Active only while <see cref="Status"/>
    /// still equals the text, so any other status (a real state change) ends it.
    /// </summary>
    private sealed record DiagnosticHold(string Text, long UntilTicks);

    private DiagnosticHold? _diagnosticHold;
    private int _started;
    private int _closed;
    private Task _watchTask = Task.CompletedTask;
    private readonly TimeSpan _pollInterval;
    private readonly TimeProvider _time;
    private readonly TunnelRestartBackoff _restartBackoff = new();
    internal const string DefaultStartFailedStatus = "VPN is off: it could not start. Trying again shortly.";
    private volatile bool _defaultStartFailed;

    /// <summary>How long a device on its own tunnel waits before retrying a failed local-service attach.</summary>
    public static readonly TimeSpan DeferredAttachRetry = TimeSpan.FromMinutes(1);

    /// <summary>How long one self-test may run before diagnostics report a timeout.</summary>
    public static readonly TimeSpan SelfTestBudget = TimeSpan.FromSeconds(25);

    /// <summary>
    /// How long a diagnostics result line (pass, fail, timeout or no answer) is held against nominal status polls. It also
    /// ends at the next user action (Use VPN toggled, diagnostics run again) or a real change of state, so it stays
    /// readable until then instead of being repainted by the 5 s "VPN is on" poll.
    /// </summary>
    public static readonly TimeSpan DiagnosticResultHold = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Test hook: raised at the start of a diagnostics <c>finally</c>, after
    /// this run has served the Diagnose presses it saw and before the
    /// in-flight flag is cleared. Used to press Diagnose in that window.
    /// </summary>
    internal Action? DiagnosticsRunEnding { get; set; }

    /// <summary>
    /// Matches LocalService owner-gone grace before reclaiming a dead claim. The grace is for an unclean loss
    /// (crash, network drop): a clean close releases the claim at once (<see cref="CloseReleaseBudget"/>). The
    /// clock starts when this device first sees an unready claim and a timer from the injected clock wakes the
    /// poll loop at its end, so a switch-on waits at most this long; a claim the service releases sooner is taken
    /// at the very next poll.
    /// </summary>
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
        IVpnClientRoute route,
        IVpnSupplyGate? supply = null,
        ILogger<VpnCoordinator>? logger = null,
        IVpnProfileStore? profileStore = null,
        TimeSpan? pollInterval = null,
        IVpnUsePreferencesStore? usePreferences = null,
        TimeProvider? time = null,
        ILocalServiceTrust? localServiceTrust = null,
        Func<int, IVpnDialer>? ownRouteDialerFactory = null,
        IVpnStartServer? startServer = null)
    {
        _startServer = startServer;
        _ownRouteDialerFactory = ownRouteDialerFactory ?? (port => new WireProxyDialer(port));
        _localServiceTrust = localServiceTrust;
        _directory = directory;
        _exit = exit;
        _carrier = carrier;
        _tunnel = new TrackedVpnTunnel(tunnel, logger);
        _supply = supply ?? new FixedVpnSupplyGate(true);
        ArgumentNullException.ThrowIfNull(route);
        _clientRoute = route;
        _state.WatchedServerChanged = route.NoteExitChanged;
        _profileStore = profileStore ?? new InMemoryVpnProfileStore();
        _usePreferences = usePreferences;
        _state.UseVpnChoice = usePreferences?.LoadUseVpn();
        _state.UseVpn = _state.UseVpnChoice ?? false;
        _directory.SetUseVpn(_state.UseVpn);
        _logger = logger ?? NullLogger<VpnCoordinator>.Instance;
        _time = time ?? TimeProvider.System;
        _pollInterval = pollInterval is { } interval && interval > TimeSpan.Zero
            ? interval
            : TimeSpan.FromSeconds(5);
        _carrierLifecycle = NewCarrierLifecycle();
        _profileSupply = NewProfileSupply(_carrierLifecycle);
        _tunnel.ExitedUnexpectedly += OnTunnelExitedUnexpectedly;
        _tunnel.StageReached += OnTunnelStageReached;
        _exit.PeersChanged += OnExitPeersChanged;
        _clientRoute.ConnectFailed += OnTransportConnectFailed;
        _clientRoute.ConnectSucceeded += OnTransportConnectSucceeded;

        // Client#309: a saved On is blocked from the start, before any poll and whatever the polls then find.
        if (_state.UseVpnChoice == true)
        {
            HoldRouteBlock();
        }
    }

    private VpnCarrierLifecycle NewCarrierLifecycle() =>
        new(_directory, _exit, _carrier, _tunnel, _supply, _profileStore, _localServiceTrust, _logger, _time, _publisher,
            _state, this, this, this);

    private VpnProfileSupply NewProfileSupply(VpnCarrierLifecycle lifecycle) =>
        new(_directory, _tunnel, _supply, _profileStore, _logger, _time, _state, this, this, this, lifecycle);

    /// <summary>Test hooks: the shared state, and a collaborator wired as the coordinator wires its own.</summary>
    internal VpnState State => _state;

    internal VpnCarrierLifecycle CreateCarrierLifecycle() => NewCarrierLifecycle();

    internal VpnProfileSupply CreateProfileSupply() => NewProfileSupply(NewCarrierLifecycle());

    public bool Enabled { get; private set; }

    /// <summary>
    /// Use VPN is on for this device (the viewer's choice, or the default turned on), whether or not an
    /// exit is up. It is what LocalLanPlayService reads to decide whether to send "VPN off", so a device
    /// that wants VPN but has no exit is reported as such (Reconnecting), never as off.
    /// </summary>
    public bool WantsVpn => _state.UseVpn || Enabled;

    /// <summary>Other devices relaying through this device's exit; zero when this device is not the exit.</summary>
    public int ExitClientCount => _state.IsOwner ? _exit.PeerCount : 0;

    /// <inheritdoc />
    public bool LocalServiceUsingExit => _state.IsOwner && (_carrier.RelayedRecently || _exit.OwnAddressActive);

    public bool UsesRemoteExit => !_state.IsOwner && _state.HasAdoptedExit;

    public VpnProfileInUse? RemoteProfileInUse
    {
        get
        {
            if (!UsesRemoteExit || _state.LastSnapshot is not { } snapshot)
            {
                return null;
            }

            // The service's report names the profile in use and its relay; the conf (a private key) is not read.
            return new VpnProfileInUse(
                string.IsNullOrWhiteSpace(snapshot.ExitDevice) ? null : snapshot.ExitDevice,
                string.IsNullOrWhiteSpace(snapshot.ServerLabel) ? null : snapshot.ServerLabel,
                WireGuardConfDiagnostics.HostOfEndpoint(snapshot.ServerLabel));
        }
    }

    private void OnExitPeersChanged() => _publisher.Raise();

    public bool CanSupply => _supply.CanSupply;

    public string Status { get; private set; } = "";

    /// <summary>
    /// Derived from the facts instead of set at each call site, so no site can
    /// be missed: off when not enabled and Use VPN is off; reconnecting when Use VPN is on but no exit is
    /// up (traffic is blocked and play calls are refused, so the chip must say so); reconnecting whenever the fail-closed
    /// dialer is installed (tunnel crash restart, displaced owner, and an
    /// adopted device waiting for a token or failing its exit check) or a sticky
    /// CONNECT fault is latched; connected once a real dialer is back and
    /// CONNECT is succeeding again. A never-adopted device never installs the
    /// blocking dialer, so it is never reconnecting. Every transition raises
    /// <see cref="Changed"/> (see <see cref="PublishStateIfMoved"/>).
    /// </summary>
    public VpnConnectionState ConnectionState =>
        !Enabled
            ? (_state.UseVpn ? VpnConnectionState.Reconnecting : VpnConnectionState.Off)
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
    private bool CarrierDown => _state.IsOwner && _state.AttachedToLocalService && !_carrier.IsConnected;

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

            // Wants VPN, no exit and no tunnel being brought up: there is no WireGuard stage to show.
            // The chip says not connected; the status line says why.
            if (!Enabled && Volatile.Read(ref _tunnelStarting) == 0)
            {
                return new VpnPhaseStatus(VpnPhase.Off);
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
        if (_realRouteInstalled && _state.ActiveLocalTunnelPort <= 0)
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

    private void StartTunnelStageMonitor()
    {
        var monitor = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _stageMonitor, monitor);
        previous?.Cancel();
        _ = Task.Run(() => MonitorTunnelStagesAsync(monitor.Token));
    }

    private void StopTunnelStageMonitor() => Interlocked.Exchange(ref _stageMonitor, null)?.Cancel();

    /// <summary>
    /// Watches this device's tunnel come up: handshake stages from WireGuard's own stats. Traffic is
    /// proven elsewhere, by <see cref="UseOwnTunnelRoute"/> right after the route is installed (one
    /// probe, one log line); the monitor only watches. A tunnel program without stats (older build)
    /// falls back to its log lines.
    /// </summary>
    internal async Task MonitorTunnelStagesAsync(CancellationToken cancellationToken)
    {
        var deadline = _time.GetUtcNow() + StageMonitorBudget;
        var sawStats = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested && _time.GetUtcNow() < deadline)
            {
                var stats = await _tunnel.ReadStatsAsync(cancellationToken).ConfigureAwait(false);
                if (stats is { } read)
                {
                    sawStats = true;
                    ApplyTunnelStats(read);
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
        // While this device brings up its own tunnel there is no other device's stage to show.
        if (_state.IsOwner || Volatile.Read(ref _tunnelStarting) == 1)
        {
            return null;
        }

        // ExitDevice is also the saved profile's name when no device is using it: only a
        // claimed exit (Enabled) is another device's.
        var snapshot = _state.LastSnapshot;
        if (snapshot is null || !snapshot.Enabled || string.IsNullOrWhiteSpace(snapshot.ExitDevice))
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
        var token = _state.TunnelToken;
        if (!_state.IsOwner || string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        var phase = PhaseStatus;
        var key = ((int)phase.Phase * 8) + (int)phase.FailedAt;
        if (!_state.ClaimStageReport(key))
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
                _state.ReleaseStageReport(key);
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
            ProveOwnRouteAfterHandshake();
        }
    }

    /// <summary>The route generation already checked again after its handshake; guarded by <see cref="_routeLock"/>.</summary>
    private int _handshakeProofGeneration;

    /// <summary>
    /// A handshake can finish after the traffic check has given up (95 s on a TV, #398), and nothing
    /// else proves an exit's own route, so it stayed "verifying". Checks once more per installed route.
    /// </summary>
    private void ProveOwnRouteAfterHandshake()
    {
        IVpnDialer dialer;
        int generation;
        var port = _state.ActiveLocalTunnelPort;
        lock (_routeLock)
        {
            if (port <= 0
                || !_realRouteInstalled
                || _failClosedInstalled
                || Volatile.Read(ref _routeVerified) == 1
                || _probeCts is not null
                || _installedDialer is null
                || _handshakeProofGeneration == _routeGeneration)
            {
                return;
            }

            _handshakeProofGeneration = _routeGeneration;
            dialer = _installedDialer;
            generation = _routeGeneration;
        }

        _ = ProbeInstalledRouteAsync(dialer, generation, port);
    }

    public event Action? Changed
    {
        add => _publisher.Changed += value;
        remove => _publisher.Changed -= value;
    }

    public event Action? ProfileRequested;

    private void RaiseProfileRequested() => ProfileRequested?.Invoke();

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
    public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        // The viewer acted: a held diagnostics line has been read and must not outlive the switch.
        Volatile.Write(ref _diagnosticHold, null);
        return enabled
            ? UnlessAbandoned(_profileSupply.SetEnabledAsync(true, cancellationToken))
            : TurnOffAsync(cancellationToken);
    }

    // Client#559: a start in progress is not waited for.
    private async Task TurnOffAsync(CancellationToken cancellationToken)
    {
        using var abandoned = _tunnel.AbandonStarts();
        await _profileSupply.SetEnabledAsync(false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A start given up by Use VPN going off is not an error for whoever asked for it.</summary>
    private static async Task UnlessAbandoned(Task work)
    {
        try
        {
            await work.ConfigureAwait(false);
        }
        catch (TunnelStartAbandonedException)
        {
        }
    }

    public Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default)
    {
        // The viewer picked a profile: a held diagnostics line must not cover what happens next.
        Volatile.Write(ref _diagnosticHold, null);
        return UnlessAbandoned(_profileSupply.SupplyProfileAsync(conf, cancellationToken));
    }

    public async Task ForgetProfileAsync(string conf, CancellationToken cancellationToken = default)
    {
        await _state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Only while Use VPN is off: a running tunnel keeps the profile it is using.
            if (!WantsVpn && !string.IsNullOrWhiteSpace(_state.Conf) && VpnProfileLibrary.Same(_state.Conf, conf))
            {
                _state.Conf = null;
            }
        }
        finally
        {
            _state.Gate.Release();
        }
    }

    /// <inheritdoc />
    public string? RunningProfile =>
        // The tunnel, not the role: it is up before local-service has attached it.
        _state.ActiveLocalTunnelPort > 0 && !_state.TunnelStoppedUntilAttached && !_state.ExitRoleSuspended
            ? _state.Conf
            : null;

    /// <inheritdoc />
    public string? OwnTunnelProfile =>
        _state.UseVpn
        && _state.IsOwner
        && !_state.ExitRoleSuspended
        && Volatile.Read(ref _restartInProgress) == 0
        && ConnectionState == VpnConnectionState.Connected
            ? _state.Conf
            : null;

    /// <inheritdoc />
    public bool StartFailed => _defaultStartFailed && !WantsVpn && _state.UseVpnChoice is null;

    void IVpnStatusSink.RaiseChanged() => _publisher.Raise();

    void IVpnStatusSink.ForgetStartFailure()
    {
        if (!_defaultStartFailed)
        {
            return;
        }

        _defaultStartFailed = false;
        if (Status == DefaultStartFailedStatus)
        {
            SetStatus("VPN is off.");
        }

        _publisher.Raise();
    }

    /// <inheritdoc />
    public async Task<bool> SwitchServerAsync(string running, string moved, Func<bool> stillWanted, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _profileSupply.SwitchServerAsync(running, moved, stillWanted, cancellationToken).ConfigureAwait(false);
        }
        catch (TunnelStartAbandonedException)
        {
            return false;
        }
    }

    Task<VpnStartServerPick?> IVpnExitControl.PickStartServerAsync(string conf, CancellationToken cancellationToken) =>
        _startServer is null || _state.TunnelHasStarted
            ? Task.FromResult<VpnStartServerPick?>(null)
            : _startServer.PickAsync(conf, cancellationToken);

    void IVpnExitControl.SettleStartServer(string saved, VpnStartServerPick pick)
    {
        if (!_state.IsOwner || _state.Conf is not { } running || !VpnProfileSupply.SameProfile(running, pick.Conf))
        {
            // The start failed, or another device has the exit: the saved profile is what there is.
            _state.Conf = saved;
            _state.ProvenConf = null;
            _state.SettlingStartServer = false;
            pick.NotJudged();
            pick.Hold.Dispose();
            return;
        }

        _ = Task.Run(() => SettleStartServerAsync(saved, pick));
    }

    private async Task SettleStartServerAsync(string saved, VpnStartServerPick pick)
    {
        try
        {
            if (!await _profileSupply.SettleMovedServerAsync(saved, pick.Conf, _watch.Token).ConfigureAwait(false))
            {
                pick.NotJudged();
            }

            // A move back holds the unsaved default on; after a start, nothing has been proven to hold it for.
            _state.HeldThroughMove = false;
        }
        catch (Exception ex) when (_watch.IsCancellationRequested && ex is OperationCanceledException or ObjectDisposedException)
        {
            // The app is closing: the saved profile is still the proven one.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Settling the recommended VPN server failed");
        }
        finally
        {
            _state.SettlingStartServer = false;
            pick.Hold.Dispose();
        }
    }

    /// <summary>How long a new server has to carry traffic before the previous one is put back.</summary>
    internal TimeSpan ServerProofBudget { get; set; } = StageMonitorBudget;

    private static readonly TimeSpan ServerProofPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>True once traffic went through this device's own tunnel route, as installed now.</summary>
    private bool IsOwnRouteProven =>
        _realRouteInstalled && !_failClosedInstalled && Volatile.Read(ref _routeVerified) == 1;

    private async Task<bool> ProveOwnRouteAsync(Func<bool> stillOn, CancellationToken cancellationToken)
    {
        var deadline = _time.GetUtcNow() + ServerProofBudget;
        while (stillOn())
        {
            if (IsOwnRouteProven)
            {
                return true;
            }

            if (_time.GetUtcNow() >= deadline)
            {
                return false;
            }

            EnsureOwnRouteProof();
            await Task.Delay(ServerProofPoll, _time, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>Starts another check of the installed own-tunnel route when none is running.</summary>
    private void EnsureOwnRouteProof()
    {
        IVpnDialer dialer;
        int generation;
        var port = _state.ActiveLocalTunnelPort;
        lock (_routeLock)
        {
            if (port <= 0
                || !_realRouteInstalled
                || _failClosedInstalled
                || Volatile.Read(ref _routeVerified) == 1
                || _probeCts is not null
                || _installedDialer is null)
            {
                return;
            }

            dialer = _installedDialer;
            generation = _routeGeneration;
        }

        _ = ProbeInstalledRouteAsync(dialer, generation, port);
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default) =>
        UnlessAbandoned(_carrierLifecycle.RefreshAsync(cancellationToken));

    /// <summary>
    /// Menu / failure path: name the broken hop. A sticky CONNECT fault already
    /// flips the chip to reconnecting; this fills in the hop-aware status text.
    /// </summary>
    public Task RunDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        if (!_state.UseVpn && !Enabled)
        {
            SetStatus("Turn Use VPN on before running diagnostics.");
            return Task.CompletedTask;
        }

        if (_supply.CanPromptForProfile && string.IsNullOrWhiteSpace(_state.Conf))
        {
            SetStatus("Choose a WireGuard profile.");
            return Task.CompletedTask;
        }

        // A run already in flight becomes Loud and ends on a terminal line.
        // A press that arrives after that run has served its id starts one
        // more run from finally (it must not be cleared here).
        Interlocked.Increment(ref _diagnosticsRequestId);
        Volatile.Write(ref _diagnosticHold, null); // a new run replaces the held line
        _state.LastError = null; // the viewer asked: the hop checks may now replace the reason
        SetStatus("Running VPN diagnostics…");
        ScheduleSelfTestDiagnostics();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1)
        {
            return;
        }

        _watch.Cancel();
        _state.DisarmReattachDeadline();
        _exit.PeersChanged -= OnExitPeersChanged;
        _tunnel.ExitedUnexpectedly -= OnTunnelExitedUnexpectedly;
        _tunnel.StageReached -= OnTunnelStageReached;
        _clientRoute.ConnectFailed -= OnTransportConnectFailed;
        _clientRoute.ConnectSucceeded -= OnTransportConnectSucceeded;

        _clientRoute.Clear();

        // Let a poll that is mid-refresh end first (it observes the cancelled token), so it cannot re-claim
        // what is released below; then release under the gate. Both waits are bounded.
        try
        {
            _watchTask.Wait(CloseReleaseBudget);
        }
        catch (AggregateException)
        {
            // The loop only ends by cancellation.
        }

        ReleaseOwnClaimOnClose();
        try
        {
            _tunnel.StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // The tunnel process had already left.
        }

        try
        {
            _tunnel.Dispose();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // The tunnel process had already left.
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

        // A second Dispose finds these already disposed; both are idempotent.
        _staleClaimTimer?.Dispose();
        _watch.Dispose();
        _state.Gate.Dispose();
    }

    /// <summary>
    /// Longest a clean close waits (for a poll in flight, then for LocalService to confirm the release). The
    /// close is synchronous, so it can block the caller up to this long twice; an unreachable service never
    /// hangs it, and the service's owner-gone grace still frees the claim if the release does not get through.
    /// </summary>
    internal TimeSpan CloseReleaseBudget { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Starts the close-time release on a thread of its own (Client#312). Replaceable in tests.</summary>
    internal Func<Func<Task>, Task> StartCloseRelease { get; set; } = release =>
        Task.Factory.StartNew(release, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    /// <summary>
    /// A clean close by the exit owner releases its claim at once with its token, so adopters are not left
    /// waiting out the service's owner-gone grace (reserved for an unclean loss: crash, network drop). Same order
    /// as the explicit off path: the claim is released before the tunnel stops, so adopters never route into a
    /// half-torn-down exit. The token and exit flag are cleared afterwards so nothing can reuse them.
    /// </summary>
    private void ReleaseOwnClaimOnClose()
    {
        var gateHeld = false;
        try
        {
            gateHeld = _state.Gate.Wait(CloseReleaseBudget);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var token = _state.IsOwner ? _state.TunnelToken : null;
        _state.StepDownAsOwner();
        _state.TunnelToken = null;
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        if (!gateHeld)
        {
            _logger.LogWarning("VPN close: a refresh is still running; releasing the claim anyway");
        }

        try
        {
            using var budget = new CancellationTokenSource(CloseReleaseBudget);
            // On its own thread, not the pool: the close blocks while it waits, and a loaded device may
            // have no free pool thread, which would use up the budget before the release was ever sent.
            var release = StartCloseRelease(() => _directory.DisableOwnClaimAsync(token, budget.Token));
            _ = release.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            if (release.Wait(CloseReleaseBudget))
            {
                _logger.LogWarning("VPN claim released on local-service: this device is closing");
            }
            else
            {
                _logger.LogWarning("VPN claim release on close timed out; the local-service owner-gone grace applies");
            }
        }
        catch (AggregateException ex)
        {
            // The task wraps every failure of the release, a synchronous throw included.
            _logger.LogWarning(ex.GetBaseException(), "VPN claim release on close did not reach the local-service; its owner-gone grace applies");
        }
        catch (TaskSchedulerException ex)
        {
            // No thread could be started. The close still has to stop the tunnel, exit and carrier.
            _logger.LogWarning(ex, "VPN claim release on close could not be started; the local-service owner-gone grace applies");
        }
    }
    /// <summary>
    /// What a device that cannot take the exit over shows while the exit it was using is not ready: it is waiting for that exit
    /// (it cannot do anything else), and traffic stays blocked meanwhile.
    /// </summary>
    internal const string WaitingForExitToBeReadyStatus = "VPN is on. Waiting for the exit to be ready; traffic is blocked.";

    /// <summary>Progress while this device waits for another device's unready claim to release or time out.</summary>
    private string WaitingForExitStatus()
    {
        var elapsed = _state.StaleClaimSinceUtc is { } since ? _time.GetUtcNow() - since : TimeSpan.Zero;
        var seconds = (int)Math.Clamp(elapsed.TotalSeconds, 0, StaleClaimGrace.TotalSeconds);
        return "VPN is on. Waiting for the exit: " + seconds + " s of " + (int)StaleClaimGrace.TotalSeconds + " s; traffic is blocked.";
    }

    private ITimer? _staleClaimTimer;
    private readonly SemaphoreSlim _staleDeadline = new(0);

    private void NoteStaleClaim()
    {
        if (_state.StaleClaimSinceUtc is not null)
        {
            return;
        }

        _state.StaleClaimSinceUtc = _time.GetUtcNow();

        // One timer from the injected clock: at the end of the grace it only signals the poll loop, which runs one
        // gated refresh (and only if the takeover is due). The wait is therefore StaleClaimGrace, not plus a poll.
        _staleClaimTimer?.Dispose();
        _staleClaimTimer = _time.CreateTimer(_ => SignalStaleDeadline(), null, StaleClaimGrace, Timeout.InfiniteTimeSpan);
    }

    private void SignalStaleDeadline()
    {
        try
        {
            _staleDeadline.Release();
        }
        catch (ObjectDisposedException)
        {
            // The app is closing.
        }
    }
    private void ClearStaleClaimClock()
    {
        _state.StaleClaimSinceUtc = null;
        _staleClaimTimer?.Dispose();
        _staleClaimTimer = null;
    }

    /// <summary>
    /// In front, on a head that keeps the shared key while focused
    /// (<see cref="IVpnSupplyGate.KeepsKeyWhileFocused"/>).
    /// </summary>
    private bool KeepsKeyWhileFocused => _supply.KeepsKeyWhileFocused && !_state.ExitRoleSuspended;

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
        && _state.StaleClaimSinceUtc is { } since
        && _time.GetUtcNow() - since >= StaleClaimGrace;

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
        // Each try speaks for itself: an earlier failure says nothing about this one.
        _defaultStartFailed = false;
        _state.UseVpn = true;
        _directory.SetUseVpn(true);
        Exception? failure = null;
        try
        {
            await _carrierLifecycle.BecomeExitWhileHoldingGateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TunnelStartAbandonedException)
        {
            // Client#559: nobody chose it, so a start given up leaves the default off.
            _state.UseVpn = false;
            _directory.SetUseVpn(false);
            throw;
        }
        catch (Exception ex) when (ex is VpnExitInUseException or InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            failure = ex;
        }

        if (failure is null && Enabled && _state.IsOwner)
        {
            _state.NextAutoStartUtc = DateTimeOffset.MinValue;
            _autoUnverifiedSinceUtc = Volatile.Read(ref _routeVerified) == 1 ? null : _time.GetUtcNow();
            return;
        }

        _state.NextAutoStartUtc = _time.GetUtcNow() + AutoStartRetry;
        _logger.LogWarning(failure, "VPN default could not start this device's exit; staying direct and retrying later (no saved choice)");
        await TurnOffLockedAsync(persist: false, cancellationToken).ConfigureAwait(false);
        if (failure is not null and not VpnExitInUseException)
        {
            // Client#457: off without being asked is said, not only logged.
            _defaultStartFailed = true;
            SetStatus(DefaultStartFailedStatus);
        }
    }

    /// <summary>
    /// A saved On (an explicit choice, kept across restarts) with no exit anywhere: start this device's
    /// own exit exactly as the switch does (caller holds the gate). Use VPN stays on whatever happens:
    /// traffic is blocked, never direct, until the new tunnel verifies traffic (the route proof). A
    /// failed start keeps the switch on, says why, and the next try is <see cref="AutoStartRetry"/> away
    /// so the poll never spins. Nothing new is saved.
    /// </summary>
    private async Task TryStartSavedOnExitAsync(CancellationToken cancellationToken)
    {
        HoldRouteBlock();
        try
        {
            await _carrierLifecycle.BecomeExitWhileHoldingGateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (VpnExitInUseException ex)
        {
            // Another device claimed the exit first (Windows and a phone both saved On): expected, not
            // a fault. No pause; the next poll adopts it. Use VPN stays on.
            _logger.LogInformation(ex, "VPN held on: another device claimed the exit first; the next poll adopts it");
            SetStatus("VPN exit is in use on another device; reconnecting.");
            return;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            // Say why and wait out the retry pause. Use VPN stays on; traffic stays
            // blocked. (BecomeExit already tears down on the claim race, and stops its tunnel and blocks on an
            // attach failure; what can still throw here fails before any route is installed.)
            _state.NextAutoStartUtc = _time.GetUtcNow() + AutoStartRetry;
            _logger.LogWarning(
                ex,
                "VPN held on (saved On, or on by default): this device's exit could not start ({Cause}); Use VPN stays on, traffic stays blocked, retrying in {Seconds}s",
                VpnLogText.Clean(ex.Message),
                (int)AutoStartRetry.TotalSeconds);
            _state.StartFailure = ex.Message;
            SetEnabledState(false, ex.Message);
            if (ex.Message == WireProxyHost.CouldNotBeStarted)
            {
                _state.LastError = ex.Message;
            }

            // Client#489: with no exit left to check, local-service's answer would only cover the reason.
            if (_state.HasAdoptedExit)
            {
                ScheduleSelfTestDiagnostics();
            }

            return;
        }

        if (Enabled && _state.IsOwner)
        {
            ReleaseRouteBlock();
            _state.NextAutoStartUtc = DateTimeOffset.MinValue;
            return;
        }

        // The start returned without making this device the exit (for example no profile to load): it
        // has already said why. Pause instead of asking again at once.
        _state.NextAutoStartUtc = _time.GetUtcNow() + AutoStartRetry;
        _logger.LogWarning(
            "VPN held on (saved On, or on by default): this device's exit did not start; Use VPN stays on, traffic stays blocked, retrying in {Seconds}s",
            (int)AutoStartRetry.TotalSeconds);
    }

    private string _loggedSavedOnDecision = "";
    private DateTimeOffset _wantedButNoExitSinceUtc;
    private DateTimeOffset _wantedButNoExitLoggedUtc;

    /// <summary>
    /// One Information line whenever the stable facts about a saved On change: the saved choice, whether
    /// this device can supply, whether LocalService knows a profile, and whether this device would start
    /// its exit. The outcome of a start goes through the failure Warning, so a failing start does not
    /// repeat this line. No profile text, key or address.
    /// </summary>
    private void LogSavedOnDecision(VpnSnapshot? snapshot)
    {
        var line = $"choice={(_state.UseVpnChoice is null ? "none" : _state.UseVpnChoice.Value ? "on" : "off")} canSupply={CanSupply} "
            + $"hasProfile={snapshot?.HasProfile == true} localService={(snapshot is null ? "no snapshot" : snapshot.Enabled ? "claim held" : "no claim")} "
            + $"suspended={_state.ExitRoleSuspended} willStartExit={CanSupply && snapshot?.HasProfile == true && !_state.ExitRoleSuspended}";
        if (string.Equals(Interlocked.Exchange(ref _loggedSavedOnDecision, line), line, StringComparison.Ordinal))
        {
            return;
        }

        _logger.LogInformation("VPN startup decision: {Decision}", VpnLogText.Clean(line));
    }

    /// <summary>Forget the wanted-but-no-exit clock (the viewer turned Use VPN off), so a later episode starts at zero.</summary>
    private void ClearWantedButNoExit()
    {
        _wantedButNoExitSinceUtc = default;
        _wantedButNoExitLoggedUtc = default;
    }

    /// <summary>
    /// The viewer wants VPN but no exit is up. Say so in the log once it has lasted more than a few
    /// seconds (and at most once a minute after that), so wanted-state and actual-state never differ silently.
    /// </summary>
    private void NoteWantedButNoExit(string status)
    {
        var now = _time.GetUtcNow();
        if (_wantedButNoExitSinceUtc == default)
        {
            _wantedButNoExitSinceUtc = now;
            return;
        }

        if (now - _wantedButNoExitSinceUtc >= WantedButNoExitLogAfter && now - _wantedButNoExitLoggedUtc >= TimeSpan.FromMinutes(1))
        {
            _wantedButNoExitLoggedUtc = now;
            _logger.LogWarning(
                "VPN wanted but no exit for {Seconds}s: Use VPN is on, this device has no live exit, play calls are refused, traffic is blocked ({Status})",
                (int)(now - _wantedButNoExitSinceUtc).TotalSeconds,
                VpnLogText.Clean(status));
        }
    }

    internal static readonly TimeSpan WantedButNoExitLogAfter = TimeSpan.FromSeconds(10);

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
            _state.HeldThroughMove = false;
            _state.HeldAfterLostExit = false;
            return true;
        }

        if (_state.HeldThroughMove || _state.HeldAfterLostExit || _state.SettlingStartServer || _state.TunnelStoppedUntilAttached)
        {
            // Client#424: no grace runs while a server move holds VPN on; see VpnState.HeldThroughMove.
            // Client#439: nor while the tunnel is stopped, which can verify nothing; the block is held.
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
        if (_state.IsOwner)
        {
            _state.NextAutoStartUtc = _time.GetUtcNow() + AutoStartRetry;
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
        var ownClaimToken = _state.IsOwner ? _state.TunnelToken : null;
        _autoUnverifiedSinceUtc = null;
        _state.HeldThroughMove = false;
        _state.HeldAfterLostExit = false;
        if (persist)
        {
            SetUseVpn(false);
        }
        else
        {
            _state.UseVpn = false;
            _directory.SetUseVpn(false);
        }

        ClearStaleClaimClock();

        // Publish the local off state FIRST. The DoH row, the Use-VPN
        // switch and the status line all read from Enabled/Status via
        // Changed, so they update immediately instead of after the slow
        // server disable and the WebSocket carrier stop below.
        _state.LastError = null;
        SetEnabledFlag(false, "turned off on this device");
        // Client#439: before the route is cleared, so a deadline firing now cannot block it again afterwards.
        _state.DisarmReattachDeadline();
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
            _state.ResetExit();
            ClearRemoteTransport();
        }

        // Idempotent: only re-publishes if something above moved it.
        SetEnabledState(false, "VPN is off.");
    }

    private void SetUseVpn(bool enabled)
    {
        _state.UseVpn = enabled;
        _state.UseVpnChoice = enabled;
        _switchBlockHeld &= enabled;
        _blockHeld &= enabled;
        if (!enabled)
        {
            _state.ProfileRefusal = null;
        }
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
    internal void SetEnabledFlag(bool enabled, string reason)
    {
        if (Enabled == enabled)
        {
            return;
        }

        Enabled = enabled;
        if (enabled)
        {
            _defaultStartFailed = false;
            Volatile.Write(ref _tunnelStarting, 0);
            _wantedButNoExitSinceUtc = default;
        }

        _logger.LogWarning("VPN switched {State}: {Reason}", enabled ? "on" : "off", reason);
    }

    /// <summary>
    /// local-service failures while attaching as its LAN exit. The exit being
    /// in use on another device is not one: that is about the Mullvad key.
    /// </summary>
    internal static bool IsLocalServiceAttachFailure(Exception ex) =>
        ex is not VpnExitInUseException
        && ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException;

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
        // Client#559: going to the background gives up a start in progress rather than waiting for it.
        using var abandoned = foreground ? null : _tunnel.AbandonStarts();
        await UnlessAbandoned(ChangeForegroundAsync(foreground, cancellationToken)).ConfigureAwait(false);
    }

    private async Task ChangeForegroundAsync(bool foreground, CancellationToken cancellationToken)
    {
        await _state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (foreground)
            {
                if (!_state.ExitRoleSuspended)
                {
                    return;
                }

                _state.ExitRoleSuspended = false;
                _state.NextDeferredAttachUtc = DateTimeOffset.MinValue;
                _logger.LogInformation("VPN: app is in the foreground; resuming the tunnel if Use VPN is on");
                if (_state.UseVpn)
                {
                    await ResumeAfterBackgroundAsync(cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            if (_state.ExitRoleSuspended)
            {
                return;
            }

            _state.ExitRoleSuspended = true;
            // Client#531: remembered across the pause, which forgets the role: on by default on another device's exit.
            if (_state is { UseVpnChoice: null, UseVpn: true, IsOwner: false, HasAdoptedExit: true })
            {
                _state.HeldAfterLostExit = true;
            }

            if (_state.IsOwner && _state.AttachedToLocalService)
            {
                try
                {
                    // Present the claim's token: without it LocalService refuses the release
                    // (409, logged below) and keeps failing play calls closed.
                    if (!string.IsNullOrWhiteSpace(_state.TunnelToken))
                    {
                        await _directory.DisableOwnClaimAsync(_state.TunnelToken, cancellationToken).ConfigureAwait(false);
                    }
                    else if (!_state.TunnelStoppedUntilAttached)
                    {
                        // Client#444: a device that never got its claim has none to release; this would be another's.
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

            // Blocked and held blocked: nothing goes direct while the tunnel stops or is started again on
            // return, so the same server started again is not a change of exit (Client#456).
            _blockHeld = true;
            UseRoute(FailClosedDialer.Instance);
            await StopLocalTunnelAsync(clearRoute: false).ConfigureAwait(false);
            _state.ResetExit();
            ForgetRemoteExit();
            _logger.LogInformation("VPN: app is in the background; this device's tunnel is stopped and the exit claim is released; Use VPN stays on");
            SetEnabledState(true, "VPN is on. Paused while the app is in the background.");
        }
        finally
        {
            _state.Gate.Release();
        }
    }

    /// <summary>
    /// Caller holds <see cref="VpnState.Gate"/>. Use VPN is on and the app is in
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
            _state.LastSnapshot = current;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
        {
            // No local-service: fall through and start this device's tunnel.
            _logger.LogInformation(ex, "VPN resume: local-service was not reachable; starting this device's tunnel");
        }

        if (HasLiveExit(current))
        {
            await _carrierLifecycle.AdoptLiveExitAsync(current!, cancellationToken).ConfigureAwait(false);
            return;
        }

        // If the release on the way to the background never reached
        // local-service, the claim there is still this device's own: re-claim
        // it at once (same rule as the refresh path and SupplyProfileAsync).
        // A claim that is not ours is never taken over.
        try
        {
            await _carrierLifecycle.BecomeExitWhileHoldingGateAsync(cancellationToken, takeover: IsOwnClaim(current)).ConfigureAwait(false);
        }
        catch (VpnExitInUseException ex)
        {
            _logger.LogInformation(ex, "VPN resume: another device claimed the exit first");
            try
            {
                current = await _directory.GetAsync(cancellationToken).ConfigureAwait(false);
                _state.LastSnapshot = current;
            }
            catch (Exception readEx) when (readEx is InvalidOperationException or IOException or HttpRequestException)
            {
                current = null;
            }

            if (HasLiveExit(current))
            {
                await _carrierLifecycle.AdoptLiveExitAsync(current!, cancellationToken).ConfigureAwait(false);
                return;
            }

            UseRoute(FailClosedDialer.Instance);
            SetEnabledState(true, "VPN exit is in use on another device; reconnecting.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            _logger.LogInformation(ex, "VPN resume after background did not finish");
            UseRoute(FailClosedDialer.Instance);
            if (ex.Message == WireProxyHost.CouldNotBeStarted)
            {
                // Nothing will reconnect by itself: say why, and let a saved On retry after its pause.
                _state.LastError = ex.Message;
                SetEnabledState(false, ex.Message);
                return;
            }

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

    private void UseRemoteTransportIfChanged(string listenHost, int listenPort, string pinSha256)
    {
        // Routing through the exit is what adopts it (see _state.HasAdoptedExit).
        _state.Adopt();
        // Skip only when this very exit's dialer is still installed. A route cleared since
        // (stopping this device's own tunnel clears it) must be reinstalled, or traffic would
        // go direct while VPN is wanted (CLI-FC-01, CLI-KEY-02).
        if (string.Equals(_state.RemoteExitHost, listenHost, StringComparison.Ordinal)
            && _state.RemoteExitPort == listenPort
            && string.Equals(_state.RemoteTunnelToken, pinSha256, StringComparison.Ordinal)
            && _realRouteInstalled
            && !_failClosedInstalled)
        {
            return;
        }

        _state.RemoteExitHost = listenHost;
        _state.RemoteExitPort = listenPort;
        _state.RemoteTunnelToken = pinSha256;
        var dialer = RemoteDialerFactory?.Invoke(listenHost, listenPort, pinSha256)
            ?? new RemoteExitProxyDialer(listenHost, listenPort, _directory.AccessTokenAsync, pinSha256);
        var generation = UseRoute(dialer, $"remote:{listenHost}:{listenPort}:{pinSha256}");
        StartAdopterProof(dialer, generation);
    }

    /// <summary>
    /// An adopter proves the exit it routes through the same way an owner proves its own tunnel: one TCP
    /// connect through the installed route. Without it the proof waited for some unrelated request to dial,
    /// and requests were held back by the very state that waited for them (an owner that dropped and returned
    /// left the adopter on verifying-traffic until Use VPN was toggled, Client#229).
    /// </summary>
    private void StartAdopterProof(IVpnDialer dialer, int generation)
    {
        if (_state.IsOwner)
        {
            return;
        }

        _ = ProbeInstalledRouteAsync(dialer, generation, _state.ActiveLocalTunnelPort);
    }

    /// <summary>
    /// Called on each poll while an exit is adopted and the installed route is still unproven: starts another
    /// proof when none is running and the last failed one is at least <see cref="AdopterProofCooldown"/> old.
    /// Callers hold <see cref="VpnState.Gate"/>; the one-at-a-time rule is enforced when the probe registers under
    /// <see cref="_routeLock"/>, so overlapping callers could not start two anyway.
    /// </summary>
    private void EnsureAdopterProof()
    {
        IVpnDialer? dialer;
        int generation;
        lock (_routeLock)
        {
            if (_state.IsOwner
                || !_realRouteInstalled
                || _failClosedInstalled
                || Volatile.Read(ref _routeVerified) == 1
                || _probeCts is not null
                || _installedDialer is null
                || (_adopterProofFailedUtc is { } failed && _time.GetUtcNow() - failed < AdopterProofCooldown))
            {
                return;
            }

            dialer = _installedDialer;
            generation = _routeGeneration;
        }

        StartAdopterProof(dialer, generation);
    }

    /// <summary>
    /// Makes route installs, clears and proofs atomic with each other: the route flags, the generation, the
    /// proof flag and the probe token only change together under this lock, so a proof taken on a replaced
    /// route can never be recorded for the route that replaced it.
    /// </summary>
    private readonly object _routeLock = new();

    /// <summary>Counts route installs and clears; a proof taken on an older route never counts for the current one.</summary>
    private int _routeGeneration;

    /// <summary>Cancels the probe of the route installed now. Replaced or cleared routes cancel it; guarded by <see cref="_routeLock"/>.</summary>
    private CancellationTokenSource? _probeCts;

    /// <summary>The dialer installed as the route now (null when cleared); the adopter's proof dials through it. Guarded by <see cref="_routeLock"/>.</summary>
    private IVpnDialer? _installedDialer;

    /// <summary>When the last adopter proof ran out of attempts without verifying (cleared by a new route install). Guarded by <see cref="_routeLock"/>.</summary>
    private DateTimeOffset? _adopterProofFailedUtc;

    /// <summary>
    /// After a failed adopter proof (up to ~27 s of dialing), the per-poll retry waits this long before the next
    /// one, so an exit that is up but unreachable is probed about once per cycle instead of near-continuously.
    /// A newly installed route is proved at once regardless.
    /// </summary>
    internal static readonly TimeSpan AdopterProofCooldown = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The one place a dialer for this device's own tunnel port is built (the installed route, the probe
    /// and the exit's own dialer all come from it). Production passes nothing and gets a
    /// <see cref="WireProxyDialer"/>; tests pass a fake so nothing reaches a wireproxy on the developer's machine.
    /// </summary>
    private readonly Func<int, IVpnDialer> _ownRouteDialerFactory;

    internal IVpnDialer CreateOwnTunnelDialer(int port) =>
        new OwnTunnelExitDialer(port, _ownRouteDialerFactory, _tunnel, () => _state.TunnelStoppedUntilAttached);

    /// <summary>
    /// What the LAN exit dials through. It refuses while the tunnel program is gone or deliberately stopped
    /// (Client#439), and follows a restart to another port, so nobody's traffic is sent to a loopback port
    /// another program could take (Client#436).
    /// </summary>
    internal sealed class OwnTunnelExitDialer(int builtPort, Func<int, IVpnDialer> factory, TrackedVpnTunnel tunnel, Func<bool> stopped) : IVpnDialer
    {
        public IVpnDialer Inner { get; } = factory(builtPort);

        public Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken)
        {
            if (tunnel.HasExited || stopped())
            {
                return FailClosedDialer.Instance.DialAsync(host, port, cancellationToken);
            }

            var current = tunnel.HttpPort;
            var dialer = current > 0 && current != builtPort ? factory(current) : Inner;
            return dialer.DialAsync(host, port, cancellationToken);
        }
    }

    /// <summary>
    /// Builds the dialer for another device's exit (host, port, certificate pin). Production uses the real
    /// <see cref="RemoteExitProxyDialer"/>; tests set a fake so the adopter's proof never touches a network.
    /// </summary>
    internal Func<string, int, string, IVpnDialer>? RemoteDialerFactory { get; set; }

    /// <summary>A route proof is in flight (tests wait on it instead of sleeping).</summary>
    internal bool IsRouteProbeRunning
    {
        get
        {
            lock (_routeLock)
            {
                return _probeCts is not null;
            }
        }
    }

    /// <summary>True once traffic was proven through the route installed now (tests assert the fact, not the derived state).</summary>
    internal bool IsRouteVerified => Volatile.Read(ref _routeVerified) == 1;

    /// <summary>Connect attempts the route probe makes while its route stays installed.</summary>
    internal const int RouteProbeAttempts = 3;

    /// <summary>Longest one probe connect may take. Three attempts plus backoff stay well inside <see cref="StageMonitorBudget"/>.</summary>
    internal static readonly TimeSpan RouteProbeAttemptTimeout = TimeSpan.FromSeconds(8);

    /// <summary>Wait before probe attempt n+1 is n times this (a handshake may still be in progress). Tests set it to zero.</summary>
    internal TimeSpan RouteProbeBackoff { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Installs this device's own WireGuard tunnel as the route, then proves it at once: a TCP connect
    /// through the dialer that was just installed (an IP, so no DNS). Installing a route resets the
    /// proof, and without this the chip stayed on verifying-traffic until some unrelated app request
    /// happened to dial (on an idle TV, the next minute's fixtures poll). The probe retries a few times
    /// because wireproxy may still be handshaking. A failed probe changes nothing: the route stays
    /// unverified and fail-closed rules apply as before. Callers may ignore the returned task: the probe
    /// swallows every failure, so it never faults, and it must never be awaited while holding
    /// <see cref="VpnState.Gate"/> (a dial can take seconds).
    /// </summary>
    internal Task UseOwnTunnelRoute(int port)
    {
        var dialer = _ownRouteDialerFactory(port);
        int generation;
        // Checked and installed under one lock: an exit either blocks here or replaces the route just installed.
        lock (_routeLock)
        {
            if (_tunnel.HasExited || _state.TunnelStoppedUntilAttached)
            {
                dialer = FailClosedDialer.Instance;
            }

            generation = InstallRouteLocked(dialer, OwnExitName(_state.Conf));
        }

        PublishStateIfMoved();
        return dialer is FailClosedDialer ? Task.CompletedTask : ProbeInstalledRouteAsync(dialer, generation, port);
    }

    /// <summary>
    /// Names this device's own exit by the server it reaches, so that a profile rewritten for the same server
    /// is not a change of exit (Client#456). Holds nothing from the profile in the clear.
    /// </summary>
    internal static string OwnExitName(string? conf)
    {
        var server = string.Join(
            '\n',
            (conf ?? string.Empty).Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.StartsWith("PublicKey", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("Endpoint", StringComparison.OrdinalIgnoreCase)));
        return "own:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server)));
    }

    private async Task ProbeInstalledRouteAsync(IVpnDialer dialer, int generation, int port)
    {
        CancellationTokenSource? probe = null;
        try
        {
            probe = CancellationTokenSource.CreateLinkedTokenSource(_watch.Token);
            lock (_routeLock)
            {
                // One probe per installed route: a second caller finds the slot taken and stands down.
                if (generation != _routeGeneration || _probeCts is not null)
                {
                    return;
                }

                _probeCts = probe;
            }

            Exception? last = null;
            for (var attempt = 1; attempt <= RouteProbeAttempts; attempt++)
            {
                try
                {
                    using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(probe.Token);
                    attemptTimeout.CancelAfter(RouteProbeAttemptTimeout);
                    var stream = await dialer.DialAsync(TrafficCheckHost, TrafficCheckPort, attemptTimeout.Token).ConfigureAwait(false);
                    await stream.DisposeAsync().ConfigureAwait(false);
                    if (TryMarkRouteVerified(generation, port))
                    {
                        _logger.LogInformation(
                            _state.IsOwner || !_state.HasAdoptedExit
                                ? "VPN traffic verified: a TCP connection completed through this device's WireGuard tunnel"
                                : "VPN traffic verified: a TCP connection completed through the adopted exit");
                    }

                    return;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException && !probe.IsCancellationRequested)
                {
                    last = ex;
                }

                if (attempt < RouteProbeAttempts)
                {
                    await Task.Delay(RouteProbeBackoff * attempt, _time, probe.Token).ConfigureAwait(false);
                }
            }

            lock (_routeLock)
            {
                if (generation == _routeGeneration)
                {
                    _adopterProofFailedUtc = _time.GetUtcNow();
                }
            }

            _logger.LogWarning(
                _state.IsOwner || !_state.HasAdoptedExit
                    ? "VPN traffic check through this device's tunnel failed after {Attempts} attempts: {Error}"
                    : "VPN traffic check through the adopted exit failed after {Attempts} attempts: {Error}",
                RouteProbeAttempts,
                VpnLogText.Clean(last is null ? "no error" : last.GetType().Name + ": " + last.Message));
        }
        catch (OperationCanceledException) when (probe is { IsCancellationRequested: true })
        {
            // The route was replaced or cleared (or the coordinator is shutting down): nothing to prove.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "VPN route probe stopped");
        }
        finally
        {
            if (probe is not null)
            {
                lock (_routeLock)
                {
                    if (ReferenceEquals(_probeCts, probe))
                    {
                        _probeCts = null;
                    }
                }

                probe.Dispose();
            }
        }
    }

    /// <summary>Installs a route and returns the generation that install created (call with <see cref="_routeLock"/> free).</summary>
    internal int UseRoute(IVpnDialer dialer) => UseRoute(dialer, null);

    private int UseRoute(IVpnDialer dialer, string? exit)
    {
        int generation;
        lock (_routeLock)
        {
            generation = InstallRouteLocked(dialer, exit);
        }

        PublishStateIfMoved();
        return generation;
    }

    private int InstallRouteLocked(IVpnDialer dialer, string? exit = null)
    {
        var generation = ++_routeGeneration;
        _probeCts?.Cancel();
        _probeCts = null;
        _installedDialer = dialer;
        _adopterProofFailedUtc = null;
        _failClosedInstalled = dialer is FailClosedDialer;
        _realRouteInstalled = dialer is not FailClosedDialer;
        Interlocked.Exchange(ref _routeVerified, 0);
        // Failures against the previous route say nothing about the new one.
        ResetConnectFailures();
        _clientRoute.Use(dialer, exit);
        return generation;
    }

    /// <summary>
    /// Client#293 and #309: set when the app starts with a saved On and when the viewer switches Use VPN on; held
    /// until a route is up or Use VPN is turned off. A start that fails, and the polls that follow it, must leave
    /// traffic blocked, never direct.
    /// </summary>
    private volatile bool _blockHeld;

    /// <summary>
    /// Client#268: set while this device swaps its running exit to another profile, and kept if that goes wrong,
    /// until the exit claim has settled or Use VPN is turned off. Routing through the local tunnel is not enough:
    /// the attach can still lose the claim and tear it down. No teardown may leave traffic direct meanwhile.
    /// </summary>
    private volatile bool _switchBlockHeld;

    /// <summary>Block traffic now, unless a real route is already installed, and keep it blocked (see <see cref="_blockHeld"/>).</summary>
    private void HoldRouteBlock()
    {
        _blockHeld = true;
        if (!_realRouteInstalled)
        {
            UseRoute(FailClosedDialer.Instance);
        }
    }

    /// <summary>The route has settled: a later teardown follows the ordinary rules again.</summary>
    private void ReleaseRouteBlock()
    {
        _switchBlockHeld = false;
        _blockHeld = false;
    }

    private void ClearRoute()
    {
        if ((_switchBlockHeld || _blockHeld) && _state.UseVpn)
        {
            UseRoute(FailClosedDialer.Instance);
            return;
        }

        lock (_routeLock)
        {
            // A probe still in flight for the route being cleared must not verify whatever comes next.
            _routeGeneration++;
            _probeCts?.Cancel();
            _probeCts = null;
            _installedDialer = null;
            _failClosedInstalled = false;
            _realRouteInstalled = false;
            Interlocked.Exchange(ref _routeVerified, 0);
            Interlocked.Exchange(ref _connectFaultSticky, 0);
            ResetConnectFailures();
            _clientRoute.Clear();
        }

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
        if (!_publisher.TryMove(state, force))
        {
            return;
        }

        LogPhaseIfChanged();
        ReportExitStageIfOwner();
        _publisher.Raise();
    }

    /// <summary>
    /// Self-heal for the exit owner: if a blocking dialer was left installed,
    /// put the tunnel dialer back. Not while a crash restart is running (that
    /// loop owns the route and the port is not valid yet).
    /// </summary>
    internal void RestoreOwnerRouteIfBlocked()
    {
        if (_failClosedInstalled
            && !_tunnel.HasExited
            && !_state.TunnelStoppedUntilAttached
            && Volatile.Read(ref _restartInProgress) == 0
            && _state.ActiveLocalTunnelPort > 0)
        {
            _ = UseOwnTunnelRoute(_state.ActiveLocalTunnelPort);
        }
    }

    /// <summary>The snapshot's live exit is the exit this device is running right now.</summary>
    private bool IsThisDevicesLiveExit(VpnSnapshot snapshot) =>
        _state.IsOwner
        && _state.AttachedToLocalService
        && _state.ExitPort is not null
        && !string.IsNullOrWhiteSpace(_state.ExitHost)
        && string.Equals(_state.ExitHost, snapshot.ListenHost, StringComparison.Ordinal)
        && _state.ExitPort == snapshot.ListenPort;

    internal static bool HasLiveExit(VpnSnapshot? snapshot) =>
        snapshot is { Enabled: true, ExitReady: true }
        && !string.IsNullOrWhiteSpace(snapshot.ListenHost)
        && snapshot.ListenPort is >= 1 and <= 65535
        && !string.IsNullOrWhiteSpace(snapshot.ExitCertSha256);

    internal static string NoExitAvailableStatus(VpnSnapshot? snapshot) =>
        snapshot is { HasProfile: true }
            ? "A profile is stored but no device is supplying the exit."
            : "No WireGuard profile available from the local-service.";

    internal static string OffStatus(VpnSnapshot? snapshot) =>
        snapshot is { HasProfile: true }
            ? "VPN is off. A profile is available to use."
            : "VPN is off.";

    /// <summary>Drop the cached remote exit so the next poll reinstalls its dialer.</summary>
    private void ForgetRemoteExit()
    {
        _state.RemoteExitHost = null;
        _state.RemoteExitPort = null;
        _state.RemoteTunnelToken = null;
    }

    internal void ClearRemoteTransport()
    {
        ForgetRemoteExit();
        if (!_state.IsOwner)
        {
            ClearRoute();
        }
    }

    internal void SetEnabledState(bool enabled, string status)
    {
        // CONNECT faults and self-test / diagnostics lines own the status
        // row. Healthy directory polls must not paint the exit line over them
        // before the user can read the hop (5s poll was wiping it).
        if (Enabled != enabled)
        {
            // The enabled flag moved (exit dropped or came back): a real state change ends the hold.
            Volatile.Write(ref _diagnosticHold, null);
        }

        // Another device's exit adopted after a failed start is a real route: the block is over.
        if (enabled && _blockHeld && _clientRoute.CurrentDialer is { } route && route is not FailClosedDialer)
        {
            _blockHeld = false;
        }

        if (IsHeldDiagnosticStatus(Status) && IsNominalConnectedStatus(status))
        {
            var enabledMoved = Enabled != enabled;
            SetEnabledFlag(enabled, status);
            if (enabledMoved)
            {
                PublishStateIfMoved();
                _publisher.Announce();
            }

            return;
        }

        status = StatusForTunnel(status);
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
        || DiagnosticHoldActive(status)
        || (IsRunningDiagnosticsStatus(status) && Volatile.Read(ref _selfTestInFlight) != 0);

    /// <summary>A diagnostics result (pass or fail) is on the row and its hold has not ended or been cleared.</summary>
    private bool DiagnosticHoldActive(string status) =>
        Volatile.Read(ref _diagnosticHold) is { } hold
        && _time.GetUtcNow().UtcTicks < hold.UntilTicks
        && string.Equals(status, hold.Text, StringComparison.Ordinal)
        // A line that says the tunnel is stopped is not held once it has started again.
        && (_state.TunnelStoppedUntilAttached
            || !status.StartsWith(VpnCarrierLifecycle.StoppedUntilAttachedStatus, StringComparison.Ordinal));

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
            && VpnSelfTestStatus.IsRateLimited(report.Error))
        {
            return false;
        }

        return true;
    }

    /// <summary>The menu's line while this device is the exit (#398).</summary>
    internal static string ExitStatus(string? device) =>
        string.IsNullOrWhiteSpace(device)
            ? "VPN is on. This device is the exit."
            : "VPN is on. This device is the exit: " + device + ".";

    /// <summary>The menu's line while this device routes through another device's exit (#398).</summary>
    internal static string AdoptedExitStatus(string? device) =>
        string.IsNullOrWhiteSpace(device)
            ? "VPN is on. Using another device's exit."
            : "VPN is on. Using another device's exit: " + device + ".";

    private void OnTunnelExitedUnexpectedly()
    {
        // A stop or a new start may have replaced the run since the exit was counted.
        if (!_tunnel.HasExited)
        {
            return;
        }

        // Block at once, whatever holds the gate. A route not installed yet is blocked by UseOwnTunnelRoute.
        lock (_routeLock)
        {
            if (_realRouteInstalled && _state.ActiveLocalTunnelPort > 0)
            {
                InstallRouteLocked(FailClosedDialer.Instance);
            }
        }

        PublishStateIfMoved();

        // Client#439: from here the claim can stop being ready, so another device's wait may have begun.
        if (IsRestartWanted && _state.AttachedToLocalService)
        {
            _carrierLifecycle.ArmReattachDeadline();
        }

        // Said at once: the restart may wait for a poll that holds the gate.
        if (IsRestartWanted)
        {
            SetStatus(ReconnectingStatus);
        }

        StartTunnelRestart();
    }

    /// <summary>VPN is on with this device as the exit, so a dead tunnel is to be started again.</summary>
    private bool IsRestartWanted => Enabled && _state.IsOwner && !string.IsNullOrWhiteSpace(_state.Conf);

    /// <summary>A restart is under way (tests wait for it to end instead of sleeping).</summary>
    internal bool IsTunnelRestartRunning => Volatile.Read(ref _restartInProgress) == 1;

    /// <summary>The wait before a restart attempt; tests hold it so the blocked state cannot slip past them.</summary>
    internal Func<TimeSpan, CancellationToken, Task> RestartDelay { get; set; } = Task.Delay;

    private void StartTunnelRestart()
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
    /// user turning VPN off is the stop condition, as is the unsaved default
    /// going back to direct (<see cref="OwnTunnelHoldsTheDefault"/>). A start in progress holds
    /// <see cref="VpnState.Gate"/>, so whether this device is the exit is only
    /// asked once it has finished (Client#436).
    /// </summary>
    private async Task RestartLocalTunnelAfterCrashAsync()
    {
        // The exits already taken into account; one that arrives later starts another run.
        var seen = 0;
        var keyInUse = false;

        bool StillWanted()
        {
            seen = _tunnel.Exits;
            return _tunnel.HasExited && IsRestartWanted;
        }

        try
        {
            while (!_watch.IsCancellationRequested)
            {
                await _state.Gate.WaitAsync(_watch.Token).ConfigureAwait(false);
                try
                {
                    if (!StillWanted())
                    {
                        return;
                    }

                    UseRoute(FailClosedDialer.Instance);
                    SetStatus(ReconnectingStatus);
                }
                finally
                {
                    _state.Gate.Release();
                }

                // Back off before every attempt, not only after failed starts,
                // so a tunnel that becomes ready and dies again cannot spin.
                await RestartDelay(_restartBackoff.NextDelay(DateTimeOffset.UtcNow), _watch.Token).ConfigureAwait(false);

                try
                {
                    await _state.Gate.WaitAsync(_watch.Token).ConfigureAwait(false);
                    try
                    {
                        if (!StillWanted())
                        {
                            return;
                        }

                        // Client#439: overdue, so the tunnel is not started again before local-service has the claim.
                        if (_state.TunnelStoppedUntilAttached)
                        {
                            return;
                        }

                        SetTunnelStage(VpnPhase.LoadingConfig, reset: true);
                        SetTunnelStage(VpnPhase.BringingTunnelUp);
                        await _tunnel.StartAsync(_state.Conf!, WireProxyHttpPort, _watch.Token).ConfigureAwait(false);
                        // Overdue while the program was starting.
                        if (_state.TunnelStoppedUntilAttached)
                        {
                            await _tunnel.StopAsync().ConfigureAwait(false);
                            return;
                        }

                        var port = _tunnel.HttpPort > 0 ? _tunnel.HttpPort : WireProxyHttpPort;
                        _state.ActiveLocalTunnelPort = port;
                        StartTunnelStageMonitor();

                        if (!Enabled || !_state.IsOwner)
                        {
                            await _tunnel.StopAsync().ConfigureAwait(false);
                            return;
                        }

                        // The LAN exit proxy must point at the new port.
                        var failure = _state.AttachedToLocalService
                            ? await _carrierLifecycle.ReattachExitAsync(port, _watch.Token).ConfigureAwait(false)
                            : null;
                        keyInUse = failure is VpnExitInUseException;
                        if (_state.TunnelStoppedUntilAttached)
                        {
                            return;
                        }

                        _ = UseOwnTunnelRoute(port);
                        _restartBackoff.MarkStarted(DateTimeOffset.UtcNow);
                        if (_tunnel.HasExited)
                        {
                            // It died again while this restart was finishing.
                            continue;
                        }

                        // A failed re-attach has already said why.
                        if (failure is null)
                        {
                            SetStatus(_state.AttachedToLocalService ? ExitStatus(null) : "VPN is on (this device).");
                        }

                        return;
                    }
                    finally
                    {
                        _state.Gate.Release();
                    }
                }
                catch (Exception ex) when (!_watch.IsCancellationRequested)
                {
                    // Keep retrying (the loop backs off before the next attempt).
                    _logger.LogDebug(ex, "WireGuard tunnel restart attempt failed");
                }
            }
        }
        catch (Exception) when (_watch.IsCancellationRequested)
        {
            // The app is closing.
        }
        finally
        {
            Volatile.Write(ref _restartInProgress, 0);
            if (keyInUse && !_watch.IsCancellationRequested)
            {
                _ = RefreshSafeAsync(_watch.Token);
            }

            if (_tunnel.Exits != seen && !_watch.IsCancellationRequested)
            {
                StartTunnelRestart();
            }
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
            Task<bool>? tick = null;
            Task? deadline = null;
            while (true)
            {
                tick ??= timer.WaitForNextTickAsync(cancellationToken).AsTask();
                deadline ??= _staleDeadline.WaitAsync(cancellationToken);
                var done = await Task.WhenAny(tick, deadline).ConfigureAwait(false);
                if (done == tick)
                {
                    if (!await tick.ConfigureAwait(false))
                    {
                        break;
                    }

                    tick = null;
                    await RefreshSafeAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await deadline.ConfigureAwait(false);
                    deadline = null;
                    if (ShouldTakeOverStaleClaim())
                    {
                        await RefreshSafeAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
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
            await _carrierLifecycle.RefreshAsync(cancellationToken).ConfigureAwait(false);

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

    private const string ReconnectingStatus = "VPN is reconnecting.";

    /// <summary>No line says VPN is on while the tunnel is gone.</summary>
    private string StatusForTunnel(string status) =>
        _tunnel.HasExited && status.StartsWith("VPN is on", StringComparison.Ordinal)
            ? ReconnectingStatus
            : status;

    private void SetStatus(string status)
    {
        Status = StatusForTunnel(status);
        _publisher.Record(PublishKey());
        LogPhaseIfChanged();
        ReportExitStageIfOwner();
        _publisher.Raise();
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
        if (!_state.UseVpn && !Enabled)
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

    private void OnTransportConnectSucceeded() => CompleteProof(generation: null, port: 0);

    /// <summary>
    /// Records a proof from the route probe only if the route it was taken on is still the installed one:
    /// the generation, the installed flag and the tunnel port are checked and the proof flag is set in one
    /// step under <see cref="_routeLock"/>, so an install or clear cannot slip in between.
    /// </summary>
    private bool TryMarkRouteVerified(int generation, int port) => CompleteProof(generation, port);

    private bool CompleteProof(int? generation, int port)
    {
        bool firstProof;
        lock (_routeLock)
        {
            if (generation is { } expected
                && (expected != _routeGeneration || !_realRouteInstalled || _state.ActiveLocalTunnelPort != port))
            {
                return false;
            }

            firstProof = _realRouteInstalled && Interlocked.Exchange(ref _routeVerified, 1) == 0;
        }

        ResetConnectFailures();
        if (Interlocked.Exchange(ref _connectFaultSticky, 0) == 0)
        {
            if (firstProof)
            {
                PublishStateIfMoved();
            }

            return true;
        }

        PublishStateIfMoved();
        // Release held CONNECT / failed-diagnostic Status so the chip and the
        // next Exit poll are not stuck on the old fault after recovery.
        if (Enabled && IsHeldDiagnosticStatus(Status))
        {
            SetStatus("VPN is on.");
        }

        return true;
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
    internal void ScheduleSelfTestDiagnostics(bool quiet = false)
    {
        if (_supply.CanPromptForProfile && string.IsNullOrWhiteSpace(_state.Conf))
        {
            return;
        }

        // Client#381: with a program that will not start there is no tunnel to check, and the
        // result would only cover the reason.
        if (_state.LastError == WireProxyHost.CouldNotBeStarted)
        {
            return;
        }

        // A diagnostics result the viewer is meant to read (SetDiagnosticResult) is held against polls; a loud poll
        // that starts another run now would end it and re-arm the hold from its own result. Asking again (Run
        // diagnostics) clears the hold first, so it is never blocked here (Client#255 item 1). A quiet run is the
        // debounced CONNECT-failure probe: it leaves the status alone unless it proves the tunnel is broken, and that
        // verdict must not be hidden by a held result, so it is exempt.
        if (!quiet && DiagnosticHoldActive(Status))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _selfTestInFlight, 1, 0) != 0)
        {
            return;
        }

        _ = RunSelfTestDiagnosticsAsync(quiet);
    }

    /// <summary>Client#444: a diagnostics line never covers that this device's tunnel is stopped.</summary>
    private string KeepStopped(string line) =>
        _state.TunnelStoppedUntilAttached ? VpnCarrierLifecycle.StoppedUntilAttachedStatus + " " + line : line;

    private async Task RunSelfTestDiagnosticsAsync(bool quiet)
    {
        // Loud: a menu request that this run has not already served, or a
        // non-quiet failure run. Loud runs always end on a terminal status line.
        bool Loud() =>
            !quiet
            || Volatile.Read(ref _diagnosticsRequestId) > Volatile.Read(ref _diagnosticsServedId);
        using var budget = new CancellationTokenSource(SelfTestBudget, _time);
        var stale = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_watch.Token, budget.Token);

            // Verify the conf this device feeds wireproxy before trusting the
            // local-service path. Never put key material into Status.
            var localConf = _state.Conf;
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
                ? (_state.IsOwner || _supply.CanSupply ? "no WireGuard conf loaded on this device" : null)
                : WireGuardConfDiagnostics.Validate(localConf);

            var attaches = _state.ExitAttaches;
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
                    SetDiagnosticResult(KeepStopped(VpnSelfTestStatus.Incomplete));
                }

                return;
            }

            // Picker became the right next step while the probe ran.
            if (_supply.CanPromptForProfile && string.IsNullOrWhiteSpace(_state.Conf) && string.IsNullOrWhiteSpace(localConf))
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
                SetDiagnosticResult(KeepStopped(
                    "VPN self-test failed at conf.local: " + localConfError
                    + (report.Ok ? "" : " | service: " + service)));
                return;
            }

            var tunnelPathFailed = !report.Ok && IsTunnelPathFailure(report);
            var latch = tunnelPathFailed
                && SelfTestFailureIsThisDevicesPath(_state.Role, _state.AttachedToLocalService, report.FailedHop);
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

            // Name the profile first: a report from another laptop or profile must not be mistaken for this one.
            // On another device's exit that is its profile, not the one saved here (Client#391).
            var inUse = RemoteProfileInUse;
            var profileName = inUse is not null
                ? inUse.DeviceName
                : WireGuardConfDiagnostics.DescribeDeviceName(localConf)
                  ?? (string.IsNullOrWhiteSpace(_state.LastSnapshot?.ExitDevice) ? null : _state.LastSnapshot!.ExitDevice);
            var endpoint = inUse is not null ? inUse.Endpoint : WireGuardConfDiagnostics.DescribeEndpoint(localConf);
            // Client#457: the line names the server and place where the provider's list knows them.
            string? server = null;
            try
            {
                if (_startServer is not null)
                {
                    server = await _startServer.DescribeAsync(
                            inUse is null ? WireGuardConfDiagnostics.DescribePeerPublicKey(localConf) : null,
                            WireGuardConfDiagnostics.HostOfEndpoint(endpoint),
                            linked.Token)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!_watch.IsCancellationRequested)
            {
                // Only the name is missing: the finished report is shown with the endpoint.
            }

            // Client#268: the profile was switched while this run was in flight. Its answer is about the old exit, so
            // it must not put the old name back on the row; ask again about the new one. Checked after the naming
            // above, which can wait on the relay list (Client#480).
            if (!string.IsNullOrWhiteSpace(localConf) && !string.IsNullOrWhiteSpace(_state.Conf)
                && !VpnProfileSupply.SameProfile(localConf, _state.Conf))
            {
                _logger.LogInformation("VPN self-test result dropped: the profile changed while it ran");
                stale = true;
                return;
            }

            // Client#488: the exit was attached while this run was in flight. A late answer is about local-service
            // before that, and the check asked for after the attach was skipped because this run held the slot.
            if (_state.ExitAttaches != attaches)
            {
                _logger.LogInformation("VPN self-test result dropped: the exit was attached while it ran");
                stale = true;
                return;
            }

            var text = VpnSelfTestStatus.Format(report, profileName, server ?? endpoint);

            if (tunnelPathFailed && !latch)
            {
                // local-service's view of its own exit, not this device's
                // tunnel: report it, never flip this device's state for it.
                _logger.LogInformation(
                    "VPN self-test failure at {Hop} is local-service's exit path, not this device's tunnel",
                    report.FailedHop);
                // "This device" only where its own tunnel is in fact up: it may have none (Client#485).
                // Asked now, after the await above: the role may have changed, and another exit is not its own tunnel.
                var ownTunnelOn = !_state.TunnelStoppedUntilAttached
                    && _state.ActiveLocalTunnelPort > 0
                    && (_state.IsOwner || IsOwnRouteProven);
                text = (ownTunnelOn ? "VPN is on (this device). " : "")
                    + "local-service reports: " + text;
            }

            text = KeepStopped(text);

            // Hold the diagnostic line against the 5s directory poll. Only
            // latch Reconnecting when this device's own path failed — not when
            // egress.probe is a throttled geo lookup after proxy.open already
            // proved the VPN works, and not for LocalService's own exit state.
            if (latch)
            {
                Interlocked.Exchange(ref _connectFaultSticky, 1);
            }

            if (!report.Ok)
            {
                // The line says what it means; the service's own code and detail stay in the log.
                _logger.LogInformation("VPN self-test failed at {Hop}: {Detail}", report.FailedHop, report.Error);
            }

            // A result the viewer asked for stays readable (held against the nominal poll) until their next action.
            if (loud || latch)
            {
                SetDiagnosticResult(text);
            }
            else
            {
                SetStatus(text);
            }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !_watch.IsCancellationRequested)
        {
            var text = KeepStopped(SelfTestTimeoutStatus());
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
                SetDiagnosticResult(KeepStopped("VPN diagnostics failed: " + ex.Message));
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
            if (stale)
            {
                // Counted as a new request, after this run was marked served: the block below starts it.
                Interlocked.Increment(ref _diagnosticsRequestId);
            }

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
    /// could not run), or a result the viewer asked for. The line is held against nominal "VPN is on…" polls for at most
    /// <see cref="DiagnosticResultHold"/> so it can be read. The hold ends early when the status changes, the enabled flag
    /// moves, Use VPN is toggled, or a new run starts.
    /// </summary>
    private void SetDiagnosticResult(string text)
    {
        SetStatus(text);
        Volatile.Write(ref _diagnosticHold, new DiagnosticHold(text, (_time.GetUtcNow() + DiagnosticResultHold).UtcTicks));
    }

    private string SelfTestTimeoutStatus()
    {
        var snapshot = _state.LastSnapshot;
        if (!_state.IsOwner && snapshot is { Enabled: true } && !string.IsNullOrWhiteSpace(snapshot.ExitDevice))
        {
            return "VPN exit is in use by " + snapshot.ExitDevice + " and is not responding.";
        }

        return VpnSelfTestStatus.Incomplete;
    }

    /// <summary>
    /// Whether a self-test hop failure reported by LocalService is about the
    /// path this device's own traffic takes. Only a watcher's traffic goes
    /// through LocalService's exit, so for it every tunnel-path hop counts.
    /// The attached exit owner: only the hops that go through its tunnel
    /// (<c>proxy.*</c>, <c>egress.*</c>), not LocalService's own
    /// <c>vpn.*</c> / <c>exit.*</c> / <c>tunnel.*</c> state. Every other device
    /// has LocalService nowhere in its path, so nothing counts: that includes a
    /// device whose server move or start has its own tunnel up and no role yet,
    /// while LocalService holds the new profile with its VPN off (Client#485).
    /// It also covers a watch that failed before this device was committed to it
    /// (the carrier to the other exit would not start): that no longer marks
    /// Failed either. The poll's status says why, a held block stays in place and
    /// <see cref="ConnectionState"/> still does not read connected.
    /// </summary>
    internal static bool SelfTestFailureIsThisDevicesPath(VpnRole role, bool attachedToLocalService, string? failedHop)
    {
        if (role == VpnRole.Watcher)
        {
            return true;
        }

        if (!attachedToLocalService)
        {
            return false;
        }

        var hop = failedHop ?? "";
        return hop.StartsWith("proxy.", StringComparison.Ordinal)
            || hop.StartsWith("egress.", StringComparison.Ordinal);
    }

    bool IVpnStatusSink.Enabled => Enabled;

    void IVpnStatusSink.SetStatus(string status) => SetStatus(status);

    void IVpnStatusSink.SetEnabledState(bool enabled, string status) => SetEnabledState(enabled, status);

    void IVpnStatusSink.SetEnabledFlag(bool enabled, string reason) => SetEnabledFlag(enabled, reason);

    void IVpnStatusSink.SetUseVpn(bool enabled) => SetUseVpn(enabled);

    void IVpnStatusSink.SetTunnelStage(VpnPhase stage, bool reset) => SetTunnelStage(stage, reset);

    void IVpnStatusSink.SetDiagnosticResult(string text) => SetDiagnosticResult(text);

    void IVpnStatusSink.ScheduleSelfTestDiagnostics(bool quiet) => ScheduleSelfTestDiagnostics(quiet);

    void IVpnStatusSink.StartTunnelStageMonitor() => StartTunnelStageMonitor();

    void IVpnStatusSink.LogSavedOnDecision(VpnSnapshot? snapshot) => LogSavedOnDecision(snapshot);

    void IVpnStatusSink.RaiseProfileRequested() => RaiseProfileRequested();

    void IVpnStatusSink.NoteProfileRefusal(Exception ex) => NoteProfileRefusal(ex);

    string IVpnStatusSink.OwnTunnelOnlyStatus() => OwnTunnelOnlyStatus();

    string IVpnStatusSink.WaitingForExitStatus() => WaitingForExitStatus();

    int IVpnRouteControl.UseRoute(IVpnDialer dialer) => UseRoute(dialer);

    Task IVpnRouteControl.UseOwnTunnelRoute(int port) => UseOwnTunnelRoute(port);

    void IVpnRouteControl.UseRemoteTransportIfChanged(string listenHost, int listenPort, string pinSha256) =>
        UseRemoteTransportIfChanged(listenHost, listenPort, pinSha256);

    void IVpnRouteControl.ClearRemoteTransport() => ClearRemoteTransport();

    void IVpnRouteControl.ForgetRemoteExit() => ForgetRemoteExit();

    void IVpnRouteControl.HoldRouteBlock() => HoldRouteBlock();

    void IVpnRouteControl.ReleaseRouteBlock() => ReleaseRouteBlock();

    void IVpnRouteControl.KeepRouteBlockedForSwitch() => _switchBlockHeld = true;

    void IVpnRouteControl.RestoreOwnerRouteIfBlocked() => RestoreOwnerRouteIfBlocked();

    void IVpnRouteControl.EnsureAdopterProof() => EnsureAdopterProof();

    IVpnDialer IVpnRouteControl.CreateOwnTunnelDialer(int port) => CreateOwnTunnelDialer(port);

    bool IVpnRouteControl.OwnTunnelHoldsTheDefault() => OwnTunnelHoldsTheDefault();
    bool IVpnRouteControl.TunnelHasExited => _tunnel.HasExited;

    Task<bool> IVpnRouteControl.ProveOwnRouteAsync(Func<bool> stillOn, CancellationToken cancellationToken) =>
        ProveOwnRouteAsync(stillOn, cancellationToken);

    bool IVpnExitControl.KeepsKeyWhileFocused => KeepsKeyWhileFocused;

    Task IVpnExitControl.StopLocalTunnelAsync(bool clearRoute) => StopLocalTunnelAsync(clearRoute);

    Task IVpnExitControl.TryAutoStartExitAsync(CancellationToken cancellationToken) =>
        TryAutoStartExitAsync(cancellationToken);

    Task IVpnExitControl.TryStartSavedOnExitAsync(CancellationToken cancellationToken) =>
        TryStartSavedOnExitAsync(cancellationToken);

    Task IVpnExitControl.TurnOffUnsavedDefaultAsync(CancellationToken cancellationToken) =>
        TurnOffUnsavedDefaultAsync(cancellationToken);

    Task IVpnExitControl.TurnOffLockedAsync(bool persist, CancellationToken cancellationToken) =>
        TurnOffLockedAsync(persist, cancellationToken);

    Task<string?> IVpnExitControl.FetchProfileFromServiceAsync(CancellationToken cancellationToken) =>
        _profileSupply.FetchProfileFromServiceAsync(cancellationToken);

    void IVpnExitControl.NoteStaleClaim() => NoteStaleClaim();

    void IVpnExitControl.ClearStaleClaimClock() => ClearStaleClaimClock();

    bool IVpnExitControl.ShouldTakeOverStaleClaim() => ShouldTakeOverStaleClaim();

    void IVpnExitControl.NoteWantedButNoExit(string status) => NoteWantedButNoExit(status);

    void IVpnExitControl.ClearWantedButNoExit() => ClearWantedButNoExit();

    bool IVpnExitControl.IsOtherKeyHolder(VpnSnapshot? snapshot) => IsOtherKeyHolder(snapshot);

    bool IVpnExitControl.IsOwnClaim(VpnSnapshot? snapshot) => IsOwnClaim(snapshot);

    bool IVpnExitControl.IsThisDevicesLiveExit(VpnSnapshot snapshot) => IsThisDevicesLiveExit(snapshot);
}
