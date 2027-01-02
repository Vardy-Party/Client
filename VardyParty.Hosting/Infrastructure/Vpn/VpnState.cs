using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>What this device is to the household's VPN exit.</summary>
internal enum VpnRole
{
    /// <summary>Never committed to an exit in this process: traffic is direct until it is.</summary>
    None,

    /// <summary>
    /// Committed to another device's exit: it routed through it, or waited for it blocked. Outages fail closed.
    /// </summary>
    Watcher,

    /// <summary>This device runs the exit (or its own tunnel with no local-service).</summary>
    Owner
}

/// <summary>
/// The state <see cref="VpnCoordinator"/> shares with <see cref="VpnProfileSupply"/> and
/// <see cref="VpnCarrierLifecycle"/>. <see cref="Role"/> and the stage report key change only through the
/// methods here. Callers hold <see cref="Gate"/> where they did before the state moved out of the coordinator.
/// </summary>
internal sealed class VpnState
{
    private volatile bool _localServiceUnreachable;
    private volatile bool _tunnelStoppedUntilAttached;
    private readonly object _deadlineLock = new();
    private CancellationTokenSource? _reattachDeadline;
    private volatile int _activeLocalTunnelPort;
    private int _reportedExitStageKey = -1;

    public SemaphoreSlim Gate { get; } = new(1, 1);

    private readonly object _readsLock = new();
    private CancellationTokenSource _reads = new();
    private int _abandoningReads;

    /// <summary>Client#458: cancels when a read the poll waits on, holding <see cref="Gate"/>, is given up.</summary>
    public CancellationToken ReadsAbandoned
    {
        get
        {
            lock (_readsLock)
            {
                return _reads.Token;
            }
        }
    }

    /// <summary>
    /// Gives up those reads, and any asked for until the result is disposed, so that turning the VPN off does not
    /// wait for them.
    /// </summary>
    public IDisposable AbandonReads()
    {
        CancellationTokenSource reads;
        lock (_readsLock)
        {
            _abandoningReads++;
            reads = _reads;
        }

        // Outside the lock: cancelling runs the read's continuations.
        reads.Cancel();
        return new ReadAbandonment(this);
    }

    private sealed class ReadAbandonment(VpnState state) : IDisposable
    {
        private VpnState? _state = state;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _state, null) is not { } owner)
            {
                return;
            }

            lock (owner._readsLock)
            {
                if (--owner._abandoningReads == 0)
                {
                    owner._reads = new CancellationTokenSource();
                }
            }
        }
    }

    /// <summary>
    /// The role is per process: after a restart a device is <see cref="VpnRole.None"/> until it supplies or
    /// adopts an exit.
    /// </summary>
    public VpnRole Role { get; private set; }

    public bool IsOwner => Role == VpnRole.Owner;

    /// <summary>The device is committed to an exit, its own or another's.</summary>
    public bool HasAdoptedExit => Role != VpnRole.None;

    public void BecomeOwner() => Role = VpnRole.Owner;

    /// <summary>Commit to an exit; an owner stays the owner.</summary>
    public void Adopt()
    {
        if (Role == VpnRole.None)
        {
            Role = VpnRole.Watcher;
            // The poll that led here read the server before there was anything to watch.
            NoteWatchedServer(LastSnapshot?.ServerLabel);
        }
    }

    /// <summary>Give up the exit claim but stay committed, so nothing goes direct.</summary>
    public void StepDownAsOwner()
    {
        if (Role == VpnRole.Owner)
        {
            Role = VpnRole.Watcher;
        }
    }

    /// <summary>Forget the exit entirely: the role and everything known about the exit and local tunnel.</summary>
    public void ResetExit()
    {
        Role = VpnRole.None;
        // The watched server is kept: the same proxy may lead elsewhere by the time it is watched again.
        AttachedToLocalService = false;
        ReattachPending = false;
        DisarmReattachDeadline();
        TunnelStoppedUntilAttached = false;
        LocalServiceUnreachable = false;
        UnansweredSinceStop = 0;
        LastAttachFailure = null;
        ActiveLocalTunnelPort = 0;
        ExitHost = null;
        ExitPort = null;
        TunnelToken = null;
        ExitCertSha256 = null;
        ExitDialer = null;
    }

    /// <summary>True for the first report of this stage key; repeats are not sent again.</summary>
    public bool ClaimStageReport(int key) => Interlocked.Exchange(ref _reportedExitStageKey, key) != key;

    /// <summary>The report of <paramref name="key"/> did not get through, so the next one is sent.</summary>
    public void ReleaseStageReport(int key) => Interlocked.CompareExchange(ref _reportedExitStageKey, -1, key);

    public void ResetStageReport() => _reportedExitStageKey = -1;

    public bool UseVpn { get; set; }

    /// <summary>
    /// The user's own choice; null until they make one. While null, "Use VPN" follows whether the account
    /// has a VPN profile (a device without one is never routed through a VPN).
    /// </summary>
    public bool? UseVpnChoice { get; set; }

    /// <summary>
    /// Client#424: this device moved servers while the default had VPN on, and no tunnel has verified traffic
    /// since. A move the viewer did not ask for never sends them direct, so until then VPN is held as a saved On
    /// is. Never persisted.
    /// </summary>
    public bool HeldThroughMove { get; set; }

    /// <summary>
    /// Client#531: another device's exit, used by default, went away, or the app was paused while on it. VPN is held
    /// as a saved On is until this device's own traffic is verified or Use VPN goes off; a server pick or move
    /// does not end it. Never persisted.
    /// </summary>
    public bool HeldAfterLostExit { get; set; }

    /// <summary>Client#457: this process has started its own tunnel at least once, so it is past its start.</summary>
    public bool TunnelHasStarted { get; set; }

    /// <summary>
    /// Client#457: the start went to the recommended server, which has not carried traffic yet. The unsaved
    /// default is held until it has, or the saved server is back.
    /// </summary>
    public bool SettlingStartServer { get; set; }

    /// <summary>VPN is to be started again after a failed start: the viewer saved On, or a server move holds it on.</summary>
    public bool KeepsVpnOn => UseVpnChoice == true || HeldThroughMove || HeldAfterLostExit;

    public string? Conf { get; set; }

    /// <summary>
    /// Client#424: while this device tries a server whose route has not carried traffic yet, the profile
    /// that did. It is what stays saved, and what a failed switch puts back.
    /// </summary>
    public string? ProvenConf { get; set; }

    /// <summary>The profile to keep across a restart: never one on a server that is not proven.</summary>
    public string? ConfToKeep => ProvenConf ?? Conf;

    public bool AttachedToLocalService { get; set; }

    private int _exitAttaches;

    /// <summary>How many times this device has attached its exit to local-service (a re-attach counts).</summary>
    public int ExitAttaches => Volatile.Read(ref _exitAttaches);

    public void NoteExitAttached() => Interlocked.Increment(ref _exitAttaches);

    /// <summary>
    /// Client#436, Client#444: this device's exit is not attached as it should be; the poll tries again.
    /// </summary>
    public bool ReattachPending { get; set; }

    /// <summary>
    /// Client#439, Client#444: armed while the attached exit's claim may not be ready, until it is confirmed again.
    /// Cancels when this device's tunnel must no longer be running; it runs on the monotonic clock and needs no poll.
    /// </summary>
    // The deadline is armed by the tunnel's exit and fires on the timer, both without the gate, so it has a lock of
    // its own. A deadline is armed only while it may still stop the tunnel: firing and disarming both end it.
    public bool HasReattachDeadline
    {
        get
        {
            lock (_deadlineLock)
            {
                return _reattachDeadline is not null;
            }
        }
    }

    /// <summary>Cancels when the armed deadline passes; never cancels when none is armed.</summary>
    public CancellationToken ReattachDeadlineToken
    {
        get
        {
            lock (_deadlineLock)
            {
                return _reattachDeadline?.Token ?? CancellationToken.None;
            }
        }
    }

    /// <summary>False when a deadline is armed already, which is then not moved.</summary>
    public bool TryArmReattachDeadline(CancellationTokenSource deadline)
    {
        lock (_deadlineLock)
        {
            if (_reattachDeadline is not null)
            {
                return false;
            }

            _reattachDeadline = deadline;
            return true;
        }
    }

    /// <summary>Once this returns, the deadline's <see cref="TryFireReattachDeadline"/> has finished or never runs.</summary>
    public void DisarmReattachDeadline()
    {
        lock (_deadlineLock)
        {
            _reattachDeadline?.Dispose();
            _reattachDeadline = null;
        }
    }

    /// <summary>
    /// Runs <paramref name="stop"/> only if <paramref name="deadline"/> is still the armed one, and ends it, as one
    /// step with any arm or disarm.
    /// </summary>
    public bool TryFireReattachDeadline(CancellationTokenSource deadline, Action stop)
    {
        lock (_deadlineLock)
        {
            if (!ReferenceEquals(_reattachDeadline, deadline))
            {
                return false;
            }

            _reattachDeadline = null;
            stop();
            return true;
        }
    }

    /// <summary>
    /// Client#439, Client#444: this device is still the exit on paper but has stopped its own tunnel, because it does
    /// not hold a ready claim and another device may take the exit. Traffic stays blocked until an attach succeeds.
    /// </summary>
    public bool TunnelStoppedUntilAttached
    {
        get => _tunnelStoppedUntilAttached;
        set => _tunnelStoppedUntilAttached = value;
    }

    /// <summary>The last poll or probe could not reach local-service. Says nothing about this device's own tunnel.</summary>
    public bool LocalServiceUnreachable
    {
        get => _localServiceUnreachable;
        set => _localServiceUnreachable = value;
    }

    /// <summary>Polls in a row with no answer while a never-joined exit is stopped (Client#453).</summary>
    public int UnansweredSinceStop { get; set; }

    /// <summary>The last attach refusal that was logged, so a repeated refusal is logged once, not on every retry.</summary>
    public string? LastAttachFailure { get; set; }

    /// <summary>Why LocalService last refused to store the profile, until an attach succeeds or Use VPN goes off.</summary>
    public string? ProfileRefusal { get; set; }

    public int ActiveLocalTunnelPort
    {
        get => _activeLocalTunnelPort;
        set => _activeLocalTunnelPort = value;
    }

    public string? ExitHost { get; set; }

    public int? ExitPort { get; set; }

    public string? TunnelToken { get; set; }

    public string? ExitCertSha256 { get; set; }

    public IVpnDialer? ExitDialer { get; set; }

    public DateTimeOffset NextAutoStartUtc { get; set; } = DateTimeOffset.MinValue;

    public string? RemoteExitHost { get; set; }

    public int? RemoteExitPort { get; set; }

    public string? RemoteTunnelToken { get; set; }

    public string? LastError { get; set; }

    /// <summary>
    /// Client#529: why the last start of this device's exit failed, said again on the polls that wait out the
    /// retry pause. A new start, or a profile picked or switched on, forgets it.
    /// </summary>
    public string? StartFailure { get; set; }

    /// <summary>Next time a standalone device may retry a deferred exit attach (60s backoff).</summary>
    public DateTimeOffset NextDeferredAttachUtc { get; set; } = DateTimeOffset.MinValue;

    /// <summary>Last directory snapshot this process read (for diagnostic wording only).</summary>
    public VpnSnapshot? LastSnapshot
    {
        get => _lastSnapshot;
        set
        {
            _lastSnapshot = value;
            if (Role == VpnRole.Watcher)
            {
                NoteWatchedServer(value?.ServerLabel);
            }
        }
    }

    /// <summary>Client#456: a watcher's route stays as it is while the owner moves to another server.</summary>
    private void NoteWatchedServer(string? server)
    {
        if (string.IsNullOrWhiteSpace(server))
        {
            return;
        }

        var previous = _watchedServer;
        _watchedServer = server;
        if (previous is not null && !string.Equals(previous, server, StringComparison.OrdinalIgnoreCase))
        {
            WatchedServerChanged?.Invoke();
        }
    }

    /// <summary>Raised when the server of the exit this device watches through changes.</summary>
    public Action? WatchedServerChanged { get; set; }

    private VpnSnapshot? _lastSnapshot;
    private string? _watchedServer;

    /// <summary>
    /// The app is not in the foreground (Android: no started activity). This device must not be, or become,
    /// the local-service exit; its own tunnel and Use VPN stay as the user set them.
    /// </summary>
    public bool ExitRoleSuspended { get; set; }

    /// <summary>
    /// First time this process saw LocalService Enabled without a live exit while Use VPN is on. After
    /// <see cref="VpnCoordinator.StaleClaimGrace"/> a CanSupply device takeover-enables instead of waiting forever.
    /// </summary>
    public DateTimeOffset? StaleClaimSinceUtc { get; set; }
}
