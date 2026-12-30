using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>What the VPN collaborators may show and switch on <see cref="VpnCoordinator"/>.</summary>
internal interface IVpnStatusSink
{
    bool Enabled { get; }
    void SetStatus(string status);

    /// <summary>Raises the coordinator's <c>Changed</c> for a fact no other member moves.</summary>
    void RaiseChanged();

    /// <inheritdoc cref="VardyParty.Ports.IVpnCoordinator.StartFailed"/>
    bool StartFailed { get; }

    /// <summary>Nothing will try the failed default start again: stop saying it (Client#457).</summary>
    void ForgetStartFailure();
    void SetEnabledState(bool enabled, string status);
    void SetEnabledFlag(bool enabled, string reason);
    void SetUseVpn(bool enabled);
    void SetTunnelStage(VpnPhase stage, bool reset = false);
    void SetDiagnosticResult(string text);
    void ScheduleSelfTestDiagnostics(bool quiet = false);
    void StartTunnelStageMonitor();
    void LogSavedOnDecision(VpnSnapshot? snapshot);
    void RaiseProfileRequested();
    void NoteProfileRefusal(Exception ex);
    string OwnTunnelOnlyStatus();

    /// <summary>Why local-service refused the profile, as the viewer reads it; null when it has not.</summary>
    string? ProfileRefusalText { get; }
    string WaitingForExitStatus();
}

/// <summary>What the VPN collaborators may do to the client route and its fail-closed block.</summary>
internal interface IVpnRouteControl
{
    int UseRoute(IVpnDialer dialer);
    Task UseOwnTunnelRoute(int port);
    void UseRemoteTransportIfChanged(string listenHost, int listenPort, string pinSha256);
    void ClearRemoteTransport();
    void ForgetRemoteExit();
    void HoldRouteBlock();
    void ReleaseRouteBlock();

    /// <summary>Client#268: keep traffic blocked through a profile swap until the exit claim settles.</summary>
    void KeepRouteBlockedForSwitch();

    void RestoreOwnerRouteIfBlocked();

    /// <summary>This device's tunnel program exited and no tunnel has started or been stopped since (Client#436).</summary>
    bool TunnelHasExited { get; }
    void EnsureAdopterProof();
    IVpnDialer CreateOwnTunnelDialer(int port);
    bool OwnTunnelHoldsTheDefault();

    /// <summary>
    /// Client#424: waits a bounded time for traffic through this device's own tunnel route, checking again
    /// while it waits. False when the time ran out or <paramref name="stillOn"/> stopped holding.
    /// </summary>
    Task<bool> ProveOwnRouteAsync(Func<bool> stillOn, CancellationToken cancellationToken);
}

/// <summary>The exit claim and tunnel actions the VPN collaborators ask <see cref="VpnCoordinator"/> for.</summary>
internal interface IVpnExitControl
{
    bool KeepsKeyWhileFocused { get; }
    Task StopLocalTunnelAsync(bool clearRoute = true);
    Task TryAutoStartExitAsync(CancellationToken cancellationToken);
    Task TryStartSavedOnExitAsync(CancellationToken cancellationToken);
    Task TurnOffUnsavedDefaultAsync(CancellationToken cancellationToken);
    Task TurnOffLockedAsync(bool persist, CancellationToken cancellationToken);
    Task<string?> FetchProfileFromServiceAsync(CancellationToken cancellationToken);

    /// <summary>Client#457: the server to start on instead of <paramref name="conf"/>; null after the start.</summary>
    Task<VpnStartServerPick?> PickStartServerAsync(string conf, CancellationToken cancellationToken);

    /// <summary>
    /// Proves the picked server's route or puts <paramref name="saved"/> back, then releases the pick. Call once
    /// the start has ended, however it ended; the caller holds the gate.
    /// </summary>
    void SettleStartServer(string saved, VpnStartServerPick pick);
    void NoteStaleClaim();
    void ClearStaleClaimClock();
    bool ShouldTakeOverStaleClaim();
    void NoteWantedButNoExit(string status);
    void ClearWantedButNoExit();
    bool IsOtherKeyHolder(VpnSnapshot? snapshot);
    bool IsOwnClaim(VpnSnapshot? snapshot);
    bool IsThisDevicesLiveExit(VpnSnapshot snapshot);
}
