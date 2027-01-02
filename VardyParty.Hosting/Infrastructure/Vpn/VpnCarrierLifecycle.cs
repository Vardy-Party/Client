using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// Carrier lifecycle for <see cref="VpnCoordinator"/>: the directory refresh and probe, attaching this
/// device's exit to LocalService, adopting or watching another device's live exit, becoming the exit,
/// and starting the carrier / detaching on reconnect. The coordinator keeps
/// the <see cref="IVpnCoordinator"/> surface. Shared
/// state is in <see cref="VpnState"/>; the coordinator is reached only through narrow contracts.
/// </summary>
internal sealed class VpnCarrierLifecycle
{
    private readonly IVpnDirectory _directory;
    private readonly IVpnExitHost _exit;
    private readonly IVpnCarrierHost _carrier;
    private readonly IVpnTunnelProgram _tunnel;
    private readonly IVpnSupplyGate _supply;
    private readonly IVpnProfileStore _profileStore;
    private readonly ILocalServiceTrust? _localServiceTrust;
    private readonly ILogger<VpnCoordinator> _logger;
    private readonly TimeProvider _time;
    private readonly VpnStatusPublisher _publisher;
    private readonly VpnState _state;
    private readonly IVpnStatusSink _status;
    private readonly IVpnRouteControl _route;
    private readonly IVpnExitControl _exits;

    public VpnCarrierLifecycle(
        IVpnDirectory directory,
        IVpnExitHost exit,
        IVpnCarrierHost carrier,
        IVpnTunnelProgram tunnel,
        IVpnSupplyGate supply,
        IVpnProfileStore profileStore,
        ILocalServiceTrust? localServiceTrust,
        ILogger<VpnCoordinator> logger,
        TimeProvider time,
        VpnStatusPublisher publisher,
        VpnState state,
        IVpnStatusSink status,
        IVpnRouteControl route,
        IVpnExitControl exits)
    {
        _directory = directory;
        _exit = exit;
        _carrier = carrier;
        _tunnel = tunnel;
        _supply = supply;
        _profileStore = profileStore;
        _localServiceTrust = localServiceTrust;
        _logger = logger;
        _time = time;
        _publisher = publisher;
        _state = state;
        _status = status;
        _route = route;
        _exits = exits;
    }

    /// <summary>Whether the unsaved default may start this device's own exit, pause aside.</summary>
    private bool MayStartDefault(VpnSnapshot? snapshot) =>
        _state.UseVpnChoice is null
        && !_state.HeldThroughMove
        && !_state.HeldAfterLostExit
        && snapshot is { HasProfile: true }
        && _supply.CanSupply
        && !_state.IsOwner
        && !_state.ExitRoleSuspended
        && !(snapshot.Enabled && !_exits.IsOwnClaim(snapshot));

    internal Task RefreshAsync(CancellationToken cancellationToken = default) =>
        RefreshCoreAsync(userRequestedOn: false, cancellationToken);

    /// <summary>
    /// The user asked to turn VPN on from a device that cannot supply a
    /// profile. Probe the local-service exactly as the poll does, then make
    /// sure the switch hears about the outcome even when neither
    /// <see cref="Enabled"/> nor <see cref="Status"/> moved (otherwise the
    /// two-way-bound switch would stay on while VPN is off).
    /// </summary>
    internal async Task ProbeForExitAsync(CancellationToken cancellationToken)
    {
        var before = _publisher.ChangeCount;
        try
        {
            await RefreshCoreAsync(userRequestedOn: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "VPN probe from a device that cannot supply failed");
            _status.SetStatus("VPN exit is not available.");
            _status.ScheduleSelfTestDiagnostics();
        }

        if (_publisher.ChangeCount == before)
        {
            _publisher.Raise();
        }
    }

    internal async Task RefreshCoreAsync(bool userRequestedOn, CancellationToken cancellationToken)
    {
        await _state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Paused in the background: do not start a tunnel, adopt, or
            // become the exit. SetForegroundAsync resumes.
            if (_state.ExitRoleSuspended)
            {
                return;
            }

            if (IsReattaching)
            {
                await PollPendingReattachAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            // Standalone mode (this device is running local wireproxy without local-service):
            // keep local VPN active, and attach to local-service if it appears on the LAN.
            if (_state.IsOwner && !_state.AttachedToLocalService)
            {
                if (_state.UseVpnChoice is null && !_route.OwnTunnelHoldsTheDefault())
                {
                    // The unsaved default started this tunnel and it never carried traffic.
                    _logger.LogWarning("VPN default turned off: this device's tunnel did not verify traffic (no saved choice)");
                    await _exits.TurnOffUnsavedDefaultAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (_time.GetUtcNow() < _state.NextDeferredAttachUtc
                    || string.IsNullOrWhiteSpace(_state.Conf)
                    || _state.ActiveLocalTunnelPort <= 0)
                {
                    return;
                }

                // Each 5s poll probes; a miss is silent, so this poll cadence is the backoff and cannot flood the log.
                // Nothing answering is no local service. An answered error is a failed attach (Client#453).
                var (found, refused) = await ProbeLocalServiceAsync(cancellationToken).ConfigureAwait(false);
                if (!found)
                {
                    if (refused is not null)
                    {
                        await StopAfterAttachFailureAsync(refused).ConfigureAwait(false);
                    }

                    return;
                }

                // One Mullvad key, one session. A device that keeps the key
                // while focused (Android in front on its own tunnel) takes the
                // claim back from any other device, so no other device is the
                // exit while it is in front; its tunnel stops only when it
                // cannot hold a ready claim. Any other device on its own tunnel
                // stands down for a live exit and routes through it (as an
                // attached owner does), and re-claims only its own claim.
                VpnSnapshot? current;
                try
                {
                    current = await _directory.GetAsync(cancellationToken).ConfigureAwait(false);
                    _state.LastSnapshot = current;
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
                {
                    if (VpnLocalServiceReachability.IsAnswered(ex))
                    {
                        await StopAfterAttachFailureAsync(ex).ConfigureAwait(false);
                    }
                    else
                    {
                        _state.NextDeferredAttachUtc = _time.GetUtcNow() + VpnCoordinator.DeferredAttachRetry;
                    }

                    return;
                }

                var keepsKey = _exits.KeepsKeyWhileFocused;
                // First holder keeps the key: a second focused Android that
                // sees another key holder's live claim stands down instead of
                // taking over. A key holder still takes the claim back from a
                // non-holder (e.g. Windows after a LocalService restart).
                // A flagged claim that is not live is not a holder still
                // serving: wait StaleClaimGrace, then take over (same rule
                // as SupplyProfileAsync and the watcher branch). A no-takeover
                // attach would be refused and would retry forever.
                if (VpnCoordinator.HasLiveExit(current) && (!keepsKey || _exits.IsOtherKeyHolder(current)))
                {
                    _exits.ClearStaleClaimClock();
                    await StandDownForLiveExitAsync(current!, cancellationToken).ConfigureAwait(false);
                    return;
                }

                bool reclaimOwn;
                if (_exits.IsOtherKeyHolder(current) && !VpnCoordinator.HasLiveExit(current))
                {
                    _exits.NoteStaleClaim();
                    if (!_exits.ShouldTakeOverStaleClaim())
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
                    _exits.ClearStaleClaimClock();
                    reclaimOwn = _exits.IsOwnClaim(current)
                        || (keepsKey && current is { Enabled: true } && !_exits.IsOtherKeyHolder(current));
                }

                // Client#436: never offer the LAN an exit whose tunnel is gone. Standing down above still applies.
                if (_route.TunnelHasExited)
                {
                    return;
                }

                try
                {
                    var (binding, storedSnapshot, enabled) = await AttachExitToLocalServiceAsync(
                        _state.Conf,
                        _state.ActiveLocalTunnelPort,
                        cancellationToken,
                        reclaimOwn).ConfigureAwait(false);
                    _state.LastAttachFailure = null;
                    _state.ProfileRefusal = null;
                    _state.AttachedToLocalService = true;
                    _state.ExitHost = binding.Host;
                    _state.ExitPort = binding.Port;
                    _state.TunnelToken = enabled.TunnelToken;
                    _state.ExitCertSha256 = binding.CertSha256;
                    _status.SetEnabledState(true, VpnCoordinator.ExitStatus(enabled.ExitDevice ?? storedSnapshot.ExitDevice));
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
                {
                    // The service answered (the probe above reached it) and would not take this device.
                    await StopAfterAttachFailureAsync(ex).ConfigureAwait(false);
                }
                return;
            }

            VpnSnapshot? snapshot;
            try
            {
                snapshot = await ReadClaimAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (_status.StartFailed && ex is not OperationCanceledException)
            {
                _status.ForgetStartFailure();
                throw;
            }
            catch (Exception ex) when (MayStartSavedOnWithoutService(ex))
            {
                // Client#294: Use VPN is saved on, this device has its own profile, and nothing answered (or the
                // certificate was refused, so nothing is sent there). Standalone: run this device's own tunnel.
                // Two polls in a row, so a service that is just restarting is not raced for the key.
                if (++_savedOnMisses < 2
                    || string.IsNullOrWhiteSpace(await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(false)))
                {
                    throw;
                }

                _savedOnMisses = 0;
                await _exits.TryStartSavedOnExitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            _savedOnMisses = 0;
            _state.LocalServiceUnreachable = false;
            _state.LastSnapshot = snapshot;

            // Client#457: the default is only tried again while these hold.
            if (_status.StartFailed && !MayStartDefault(snapshot))
            {
                _status.ForgetStartFailure();
            }

            if (_state.UseVpnChoice is null && snapshot is not null)
            {
                // No choice made yet: on only while the profile is known to work (a live exit
                // is up, or this device's own tunnel is), never merely because one is stored.
                // Never persisted, so it follows the exit until the user picks. A stored but
                // dead profile leaves the app direct.
                // This device's own tunnel is judged by its own verified traffic (the snapshot
                // shows it as a ready exit the moment it attaches); another device's exit by
                // the snapshot.
                var autoOn = snapshot.HasProfile
                    && (_state.IsOwner
                        ? _status.Enabled && _route.OwnTunnelHoldsTheDefault()
                        : VpnCoordinator.HasLiveExit(snapshot));
                if (autoOn && !_state.UseVpn)
                {
                    _state.UseVpn = true;
                    _directory.SetUseVpn(true);
                }
                else if (!autoOn && _state.UseVpn && _state is { IsOwner: false, HasAdoptedExit: true })
                {
                    // Client#531: the exit this device routed through has gone. That is not the viewer asking to go
                    // direct: VPN stays on, blocked, until this device's own tunnel is up (or an exit is back).
                    if (!_state.HeldAfterLostExit)
                    {
                        _logger.LogInformation("VPN exit gone while on by default: holding VPN on and traffic blocked until a tunnel is up");
                        _state.HeldAfterLostExit = true;
                    }

                    _route.HoldRouteBlock();
                }
                else if (!autoOn && _state.UseVpn && !_state.HeldThroughMove && !_state.HeldAfterLostExit)
                {
                    _logger.LogWarning("VPN default turned off: the exit is no longer available or its traffic is not verified (no saved choice)");
                    await _exits.TurnOffUnsavedDefaultAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }
                else if (!autoOn
                    && MayStartDefault(snapshot)
                    && _time.GetUtcNow() >= _state.NextAutoStartUtc)
                {
                    // Nothing is live and this device can supply it: try to start it, exactly as
                    // an explicit On would. Known to work = the start succeeded; otherwise back to
                    // direct, retried after a pause, and nothing is saved.
                    await _exits.TryAutoStartExitAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            else if (_state.UseVpnChoice is null && _state.IsOwner && _status.Enabled && !_route.OwnTunnelHoldsTheDefault())
            {
                // No local-service snapshot to judge by, and the own tunnel never verified.
                _logger.LogWarning("VPN default turned off: this device's tunnel did not verify traffic (no saved choice)");
                await _exits.TurnOffUnsavedDefaultAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!_state.UseVpn)
            {
                // This device opted out (persisted). Do not adopt the exit and
                // do not tear anything down — stay off. Still read the
                // snapshot so the status can say that a profile is available
                // to use, instead of the bare "VPN is off.".
                _state.LastError = null;
                _exits.ClearWantedButNoExit();
                _status.SetEnabledState(false, _status.StartFailed
                    ? VpnCoordinator.DefaultStartFailedStatus
                    : VpnCoordinator.OffStatus(snapshot));
                return;
            }

            if (snapshot is null || !snapshot.Enabled)
            {
                if (_state.IsOwner)
                {
                    if (snapshot is null)
                    {
                        // Nothing says what became of the claim: the deadline started by the read keeps running.
                        _status.SetEnabledState(true, _status.OwnTunnelOnlyStatus());
                        return;
                    }

                    // Client#444: local-service released this device's claim (restart, reboot, owner grace).
                    _logger.LogWarning("VPN exit claim is gone from local-service ({Reason}); joining again",
                        VpnLogText.Clean(snapshot.ReleaseReason ?? "released"));
                    _state.ReattachPending = true;
                    await ActOnClaimAsync(snapshot, cancellationToken).ConfigureAwait(false);
                    return;
                }
                // A supplier that is on (watching another device's exit, or
                // waiting on a dead claim LocalService has now released) becomes
                // the exit itself instead of going off: Use VPN is per device.
                // Never after this device's own Off (_useVpn) or a failed start
                // (Enabled is false then), so it cannot spin re-enabling.
                var reclaimReleasedClaim = _state.UseVpn
                    && _supply.CanSupply
                    && (_state.StaleClaimSinceUtc is not null || _status.Enabled);

                // A saved On, found again after a restart: Use VPN is on but this device has no exit
                // and nobody holds one. Start it exactly as the switch does (the unsaved default and
                // the switch both did; the saved choice did not, and sat blocked until toggled). Never
                // after the viewer's own Off (_useVpn is then false and the poll returned above),
                // never from the background, never when a live exit exists (that branch adopts it),
                // and a failed start backs off instead of spinning.
                var inRetryPause = false;
                if (!reclaimReleasedClaim && _state.KeepsVpnOn && _state.UseVpn && !_status.Enabled)
                {
                    // (A suspended exit role never reaches here: the poll returns at its first line.)
                    _status.LogSavedOnDecision(snapshot);
                    if (_supply.CanSupply)
                    {
                        // Client#309: with no exit to start (no profile, say) this device still must not go direct.
                        _route.HoldRouteBlock();
                    }

                    inRetryPause = _supply.CanSupply
                        && snapshot is { HasProfile: true }
                        && _time.GetUtcNow() < _state.NextAutoStartUtc;
                    var why = !_supply.CanSupply
                        ? "this device cannot supply a profile"
                        : snapshot is null
                            ? "local-service not found"
                            : !snapshot.HasProfile
                                ? "local-service holds no profile"
                                : inRetryPause
                                    ? "waiting out the retry pause after a failed start"
                                    : null;
                    if (why is null)
                    {
                        _exits.ClearStaleClaimClock();
                        await _exits.TryStartSavedOnExitAsync(cancellationToken).ConfigureAwait(false);
                        return;
                    }
                }

                _exits.ClearStaleClaimClock();
                if (reclaimReleasedClaim && _state.ExitRoleSuspended)
                {
                    // In the background: never become the exit. Keep Use VPN
                    // and block traffic until the app is back in front, when
                    // this poll reclaims a still-free exit.
                    await _carrier.StopAsync().ConfigureAwait(false);
                    _route.ForgetRemoteExit();
                    _route.UseRoute(FailClosedDialer.Instance);
                    _status.SetEnabledState(true, "VPN is on. Waiting for an exit while the app is in the background; traffic is blocked.");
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
                        _status.SetStatus("VPN exit is in use on another device; reconnecting.");
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
                    {
                        _logger.LogInformation(ex, "VPN become-exit after released claim failed");
                        // Client#532: a failed start waits out the retry pause, as a saved On's does.
                        _state.NextAutoStartUtc = _time.GetUtcNow() + VpnCoordinator.AutoStartRetry;
                        _state.StartFailure = ex.Message;
                        _status.SetEnabledState(false, ex.Message);
                        if (ex.Message == WireProxyHost.CouldNotBeStarted)
                        {
                            _state.LastError = ex.Message;
                        }

                        // Client#502: with no exit left to check, local-service's answer would only cover the reason.
                        if (_state.HasAdoptedExit)
                        {
                            _status.ScheduleSelfTestDiagnostics();
                        }
                    }

                    return;
                }

                // Client#531: a device that was on an exit and cannot start its own stays blocked, never direct.
                if (_state is { KeepsVpnOn: true, UseVpn: true, HasAdoptedExit: true })
                {
                    _route.HoldRouteBlock();
                }

                await _exits.StopLocalTunnelAsync().ConfigureAwait(false);
                _state.ResetExit();
                _route.ClearRemoteTransport();
                // Client#529: a poll that only waits out the retry pause has nothing newer to say than why.
                var noExitStatus = _state.LastError
                    ?? (inRetryPause ? _state.StartFailure : null)
                    ?? VpnCoordinator.NoExitAvailableStatus(snapshot);
                _status.SetEnabledState(false, noExitStatus);
                _exits.NoteWantedButNoExit(noExitStatus);
                return;
            }

            _state.LastError = null;

            var stillOurExit = _state.IsOwner
                && _state.AttachedToLocalService
                && _state.ExitPort is not null
                && !string.IsNullOrWhiteSpace(_state.ExitHost)
                && !string.IsNullOrWhiteSpace(_state.TunnelToken)
                && string.Equals(_state.ExitHost, snapshot.ListenHost, StringComparison.Ordinal)
                && _state.ExitPort == snapshot.ListenPort;

            var wasExitOwner = _state.IsOwner;
            if (wasExitOwner && !stillOurExit)
            {
                if (VpnCoordinator.HasLiveExit(snapshot)
                    && (!_exits.KeepsKeyWhileFocused || _exits.IsOtherKeyHolder(snapshot)))
                {
                    // Displaced owner, or the later of two focused Androids: another device runs the live exit
                    // on the same Mullvad key (one key, one session).
                    await StandDownForLiveExitAsync(snapshot, cancellationToken).ConfigureAwait(false);
                    return;
                }

                // Client#444: the claim is not this device's ready one. It takes it back, or stops and watches.
                _logger.LogWarning("VPN exit claim on local-service is no longer this device's");
                _state.ReattachPending = true;
                await ActOnClaimAsync(snapshot, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (stillOurExit)
            {
                _route.RestoreOwnerRouteIfBlocked();
                if (_route.TunnelHasExited)
                {
                    // Client#436: nothing is restarted or marked ready for a tunnel that is gone.
                    return;
                }

                var healthy = snapshot.ExitReady
                    && snapshot.CarrierConnected != false
                    && _carrier.IsConnected
                    && _carrier.Serves(_state.ExitHost!, _state.ExitPort!.Value, _state.ExitCertSha256);
                if (healthy)
                {
                    ClaimConfirmed();
                    _status.SetEnabledState(true, VpnCoordinator.ExitStatus(snapshot.ExitDevice));
                    return;
                }

                // Client#444: the claim is not ready, so another device's wait may have begun.
                ArmReattachDeadline();
                using var whileRunning = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _state.ReattachDeadlineToken);
                await _carrier.StopAsync().ConfigureAwait(false);
                await StartCarrierAsync(_state.ExitHost!, _state.ExitPort!.Value, _state.TunnelToken!, whileRunning.Token, _state.ExitCertSha256, _state.ExitDialer).ConfigureAwait(false);
                if (_state.TunnelStoppedUntilAttached)
                {
                    return;
                }

                var ready = await _directory.MarkReadyAsync(true, _state.TunnelToken!, whileRunning.Token).ConfigureAwait(false);
                if (!ready)
                {
                    // Our local tunnel is up and routed; only the directory
                    // announcement is still pending, so stay "on".
                    _status.SetEnabledState(true, "VPN is on. Exit is not ready yet.");
                    return;
                }

                ClaimConfirmed();
                _status.SetEnabledState(true, VpnCoordinator.ExitStatus(snapshot.ExitDevice));
                return;
            }

            if (!snapshot.ExitReady
                || string.IsNullOrWhiteSpace(snapshot.ListenHost)
                || snapshot.ListenPort is null
                || string.IsNullOrWhiteSpace(snapshot.ExitCertSha256))
            {
                _exits.NoteStaleClaim();
                // This device's own claim (left by a restart) is not waited out: nobody else runs that exit.
                if (_state.UseVpn && _supply.CanSupply && !_state.ExitRoleSuspended
                    && (_exits.IsOwnClaim(snapshot) || _exits.ShouldTakeOverStaleClaim()))
                {
                    // Client#531: a takeover that failed waits out the retry pause; traffic stays as it was blocked.
                    if (_time.GetUtcNow() < _state.NextAutoStartUtc)
                    {
                        return;
                    }

                    _logger.LogInformation(
                        "VPN poll: stale claim by {ExitDevice}; taking over as exit",
                        snapshot.ExitDevice);
                    try
                    {
                        await BecomeExitWhileHoldingGateAsync(cancellationToken, takeover: true).ConfigureAwait(false);
                        // A start that did not make this device the exit (no profile, say) waits too.
                        if (!(_status.Enabled && _state.IsOwner))
                        {
                            _state.NextAutoStartUtc = _time.GetUtcNow() + VpnCoordinator.AutoStartRetry;
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException or VpnExitInUseException)
                    {
                        _logger.LogInformation(ex, "VPN stale-claim takeover failed");
                        // Another device taking the claim first is expected and not waited out: the next poll adopts it.
                        if (ex is not VpnExitInUseException)
                        {
                            _state.NextAutoStartUtc = _time.GetUtcNow() + VpnCoordinator.AutoStartRetry;
                        }
                        _route.UseRoute(FailClosedDialer.Instance);
                        if (ex is VpnExitInUseException)
                        {
                            _status.SetEnabledState(true, "VPN is on. Exit takeover failed; traffic is blocked.");
                            _status.ScheduleSelfTestDiagnostics();
                        }
                        else
                        {
                            _state.StartFailure = ex.Message;
                            if (ex.Message == WireProxyHost.CouldNotBeStarted)
                            {
                                _state.LastError = ex.Message;
                            }

                            _status.SetEnabledState(true, "VPN is on. Exit takeover failed; traffic is blocked. " + ex.Message);
                            // Client#502: with no exit left to check, local-service's answer would only cover the reason.
                            if (_state.HasAdoptedExit)
                            {
                                _status.ScheduleSelfTestDiagnostics();
                            }
                        }
                    }

                    return;
                }

                await _carrier.StopAsync().ConfigureAwait(false);
                if (_state.HasAdoptedExit)
                {
                    // A device that already routes through the exit must not
                    // go direct because the exit is momentarily unreachable.
                    // Swap the route straight to the blocking dialer: clearing
                    // it first would leave a moment with no route (direct).
                    _route.ForgetRemoteExit();
                    _route.UseRoute(FailClosedDialer.Instance);
                    // A device that can take the exit over shows the countdown to that takeover; one that can not keeps the plain text.
                    var supplierWaiting = _state.UseVpn && _supply.CanSupply && !_state.ExitRoleSuspended;
                    _status.SetEnabledState(
                        true,
                        supplierWaiting
                            ? _status.WaitingForExitStatus()
                            : string.IsNullOrWhiteSpace(snapshot.ExitCertSha256)
                                ? "VPN is on. Waiting for a tunnel token; traffic is blocked."
                                : VpnCoordinator.WaitingForExitToBeReadyStatus);
                    _status.ScheduleSelfTestDiagnostics();
                }
                else
                {
                    // Never adopted: nothing was routed, so stay direct and say why.
                    _route.ClearRemoteTransport();
                    _status.SetEnabledState(false, "VPN exit is not available.");
                    _status.ScheduleSelfTestDiagnostics();
                }

                return;
            }

            _exits.ClearStaleClaimClock();
            await WatchLiveExitAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        catch (VpnAuthException ex)
        {
            _savedOnMisses = 0;
            // GET /vpn still 401 after a token refresh: this device's sign-in,
            // not the exit, is the problem. Keep whatever route is installed
            // (never go direct, never fail closed on top of a working tunnel),
            // do not run the tunnel self-test, and retry on the next tick.
            _logger.LogInformation(ex, "VPN directory poll unauthorised after token refresh; keeping the current route");
            if (!_state.UseVpn && !_state.IsOwner)
            {
                _status.SetEnabledState(false, "VPN is off.");
            }
            else if (_status.Enabled)
            {
                _status.SetStatus("VPN is on. Refreshing sign-in with local-service (retrying).");
            }
            else
            {
                _status.SetStatus(ex.Message);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            // An answer between two saved-On misses starts the count again (Client#303). A first miss is
            // rethrown to here itself, so it must not clear its own count.
            if (!IsNoServiceAnswer(ex))
            {
                _savedOnMisses = 0;
            }

            // A transient directory or carrier error must never send a device
            // that routes through an exit direct. Only an authoritative "off"
            // snapshot or the user's own Off clears the route.
            if (!_state.UseVpn && !_state.IsOwner)
            {
                // Opted out by choice: a directory hiccup is not news here. The
                // profile text stays "off" either way.
                _status.SetEnabledState(false, "VPN is off.");
            }
            else if (_state.IsOwner || _state.RemoteExitHost is not null)
            {
                // Exit owner (keeps its tunnel dialer) or adopted watcher
                // (keeps its last route): status only.
                _status.SetStatus($"VPN is on. {ex.Message} (retrying)");
                _status.ScheduleSelfTestDiagnostics();
            }
            else if (_state.HasAdoptedExit)
            {
                // Adopted, but the route was dropped (incomplete snapshot or an
                // earlier failure). Fail closed until the exit answers again.
                _route.UseRoute(FailClosedDialer.Instance);
                // Drop the cached remote route so the next successful poll
                // reinstalls the real dialer instead of early-returning.
                _state.RemoteExitHost = null;
                _state.RemoteExitPort = null;
                _state.RemoteTunnelToken = null;
                _status.SetEnabledState(true, "VPN is on. Exit check failed; traffic is blocked.");
                _status.ScheduleSelfTestDiagnostics();
            }
            else
            {
                // Never adopted: stay direct, report the reason, leave Enabled alone.
                // A program that will not start is the thing to say until it does (Client#381).
                _status.SetStatus(_state.LastError == WireProxyHost.CouldNotBeStarted ? _state.LastError : ex.Message);
                _status.ScheduleSelfTestDiagnostics();
            }
        }
        finally
        {
            _state.Gate.Release();
        }
    }

    /// <summary>
    /// The poll's read of the claim. Client#444: an attached exit's deadline runs while the read is out, and goes on
    /// when nothing answers or the read fails with the carrier down: the claim may then not be ready. An answer that
    /// refuses the read while the carrier is up leaves the claim as it was.
    /// </summary>
    private async Task<VpnSnapshot?> ReadClaimAsync(CancellationToken cancellationToken)
    {
        var attachedExit = _state is { IsOwner: true, AttachedToLocalService: true, UseVpn: true };
        // A deadline an earlier poll started is ended only by a confirmed claim.
        var armedByThisRead = attachedExit && !_state.HasReattachDeadline;
        if (attachedExit)
        {
            ArmReattachDeadline();
        }

        try
        {
            return await _directory.GetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (attachedExit && !cancellationToken.IsCancellationRequested)
        {
            if (!IsNoServiceAnswer(ex) && _carrier.IsConnected)
            {
                if (armedByThisRead)
                {
                    ClaimConfirmed();
                }
            }
            else if (VpnLocalServiceReachability.IsUnreachable(ex) && !_carrier.IsConnected)
            {
                _state.LocalServiceUnreachable = true;
            }

            throw;
        }
    }

    /// <summary>The claim is held: the deadline ends. A tunnel that has exited keeps it.</summary>
    private void ClaimConfirmed()
    {
        if (!_route.TunnelHasExited)
        {
            _state.DisarmReattachDeadline();
        }
    }

    /// <summary>Polls in a row that found no local-service while a saved On waited to start.</summary>
    private int _savedOnMisses;

    /// <summary>Nothing answered, or the certificate was refused so nothing was sent.</summary>
    private static bool IsNoServiceAnswer(Exception exception) =>
        VpnLocalServiceReachability.IsUnreachable(exception)
        || exception is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
        || exception is HttpRequestException { InnerException: System.Security.Authentication.AuthenticationException };

    private bool MayStartSavedOnWithoutService(Exception exception) =>
        IsNoServiceAnswer(exception)
        && _state.KeepsVpnOn
        && _state.UseVpn
        && _supply.CanSupply
        && !_status.Enabled
        && !_state.IsOwner
        && !_state.HasAdoptedExit
        && !_state.ExitRoleSuspended
        && _time.GetUtcNow() >= _state.NextAutoStartUtc;

    /// <summary>
    /// Whether a local-service is there to attach to. <c>Refused</c> is the error it answered with (Client#453); it is
    /// null when it gave no answer: nothing there, a refused certificate, or nothing sent (no token).
    /// </summary>
    internal async Task<(bool Found, Exception? Refused)> ProbeLocalServiceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _directory.GetAsync(cancellationToken).ConfigureAwait(false);
            var found = !string.IsNullOrWhiteSpace(_directory.ServiceBaseUrl);
            _state.LocalServiceUnreachable = !found;
            return (found, null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException)
        {
            // Only "nothing answered" is no local service; a refusal means it is there.
            _state.LocalServiceUnreachable = VpnLocalServiceReachability.IsUnreachable(ex);
            return (false, VpnLocalServiceReachability.IsAnswered(ex) ? ex : null);
        }
    }

    internal async Task<(VpnExitBinding Binding, VpnSnapshot Stored, VpnSnapshot Enabled)> AttachExitToLocalServiceAsync(
        string conf,
        int boundPort,
        CancellationToken cancellationToken,
        bool takeover = false,
        bool reattach = false,
        bool storeAgain = false,
        Func<CancellationToken, Task>? beforeReady = null)
    {
        var exitDialer = _route.CreateOwnTunnelDialer(boundPort);
        var binding = await _exit.StartAsync(
            exitDialer,
            _directory.ServiceBaseUrl!,
            cancellationToken).ConfigureAwait(false);

        // Re-attach after our own tunnel restart (reattach): the claim is kept and nothing is torn down or released
        // on failure. While the claim is still Enabled the profile is stored already and a PUT would 409 (in use),
        // so only listen and token rotate; a claim that is off, or one being taken back, is stored again.
        VpnSnapshot storedSnapshot;
        VpnSnapshot enabled;
        string? claimToken = null;
        try
        {
            if (reattach && !storeAgain && !takeover)
            {
                storedSnapshot = await _directory.GetAsync(cancellationToken).ConfigureAwait(false)
                    ?? new VpnSnapshot(true, true, false, null, null, null, null, null);
            }
            else
            {
                try
                {
                    storedSnapshot = await _directory.StoreAsync(conf, cancellationToken, takeover).ConfigureAwait(false);
                }
                catch
                {
                    // Nothing was stored, so there is nothing to disable.
                    if (!reattach)
                    {
                        await StopHalfAttachedExitAsync().ConfigureAwait(false);
                    }

                    throw;
                }
            }

            enabled = await _directory.EnableAsync(
                    binding.Host,
                    binding.Port,
                    cancellationToken,
                    takeover,
                    ownerKeepsKey: _exits.KeepsKeyWhileFocused,
                    exitCertSha256: binding.CertSha256,
                    tunnelToken: reattach && !takeover ? _state.TunnelToken : null)
                .ConfigureAwait(false);
            claimToken = enabled.TunnelToken;
            if (string.IsNullOrWhiteSpace(claimToken))
            {
                throw new InvalidOperationException("local-service did not provide a tunnel token.");
            }

            if (reattach)
            {
                // The claim is this new one whatever happens next, so this is what a later release or retry uses.
                _state.ExitHost = binding.Host;
                _state.ExitPort = binding.Port;
                _state.TunnelToken = claimToken;
                _state.ExitCertSha256 = binding.CertSha256;
            }

            _exit.UseToken(claimToken);
            _state.ExitDialer = exitDialer;
            await StartCarrierAsync(binding.Host, binding.Port, claimToken, cancellationToken, binding.CertSha256, exitDialer).ConfigureAwait(false);
            if (beforeReady is not null)
            {
                await beforeReady(cancellationToken).ConfigureAwait(false);
            }

            var exitReady = await _directory.MarkReadyAsync(true, claimToken, cancellationToken).ConfigureAwait(false);
            if (!exitReady)
            {
                throw new InvalidOperationException("VPN exit is not ready.");
            }
        }
        catch (VpnExitInUseException)
        {
            // Another Client holds the live exit. Do not Disable — that would
            // tear down their WireGuard session. Caller adopts instead.
            if (!reattach)
            {
                await StopHalfAttachedExitAsync().ConfigureAwait(false);
            }

            throw;
        }
        catch
        {
            if (!reattach)
            {
                // Client#444: another device can take a released claim at once, so this tunnel stops first.
                _state.TunnelStoppedUntilAttached = true;
                _route.UseRoute(FailClosedDialer.Instance);
                await _exits.StopLocalTunnelAsync(clearRoute: false).ConfigureAwait(false);
                await ReleaseFailedClaimAsync(claimToken).ConfigureAwait(false);
            }

            throw;
        }

        _state.ReattachPending = false;
        _state.NoteExitAttached();
        // A tunnel that exited again during this attach keeps the deadline.
        ClaimConfirmed();

        return (binding, storedSnapshot, enabled);
    }

    /// <summary>
    /// The one rule (Client#439, Client#444): the exit's tunnel runs only while local-service holds its claim ready.
    /// A claim known to be free or another's stops it at once. A claim that may not be ready (the tunnel exited, the
    /// carrier dropped, local-service did not answer) stops it after this long unless it is confirmed again. Another
    /// device takes over a claim that has not been ready for <see cref="VpnCoordinator.StaleClaimGrace"/>, and
    /// local-service releases one whose owner has been gone that long, so the difference is margin for the poll.
    /// </summary>
    internal static readonly TimeSpan ReattachStopAfter = VpnCoordinator.StaleClaimGrace - TimeSpan.FromSeconds(10);

    internal const string StoppedUntilAttachedStatus =
        "VPN is on. This device could not join local-service, so its tunnel is stopped and traffic is blocked (retrying).";

    private const string TunnelWouldNotStartStatus =
        "VPN is on. This device's VPN tunnel would not start, so traffic is blocked (retrying).";

    /// <summary>This device is the exit and has yet to attach, or to attach again.</summary>
    private bool IsReattaching =>
        _state is { IsOwner: true, AttachedToLocalService: true }
        && (_state.ReattachPending || _state.TunnelStoppedUntilAttached
            || (_state.HasReattachDeadline && _route.TunnelHasExited));

    /// <summary>
    /// Starts the one deadline after which this device's tunnel is stopped, unless it has attached again. Safe to
    /// repeat: a running deadline is not moved.
    /// </summary>
    internal void ArmReattachDeadline()
    {
        if (_state.HasReattachDeadline || _state.TunnelStoppedUntilAttached)
        {
            return;
        }

        var deadline = new CancellationTokenSource(ReattachStopAfter, _time);
        if (!_state.TryArmReattachDeadline(deadline))
        {
            deadline.Dispose();
            return;
        }

        deadline.Token.Register(() => OnReattachOverdue(deadline));
    }

    /// <summary>
    /// Runs on the timer, without the gate, so nothing that holds it (a poll, an attach, a carrier closing) can
    /// keep the tunnel running: block and stop first, then tidy up under the gate.
    /// </summary>
    private void OnReattachOverdue(CancellationTokenSource deadline)
    {
        // One step with disarm: an attach, or Use VPN going off, that disarmed first leaves tunnel and route alone,
        // and one that disarms afterwards sees the stop and undoes or keeps it in its own order.
        var stopTunnel = false;
        _state.TryFireReattachDeadline(deadline, () =>
        {
            if (_state.UseVpn && _state.IsOwner)
            {
                _state.TunnelStoppedUntilAttached = true;
                _route.UseRoute(FailClosedDialer.Instance);
                stopTunnel = true;
            }
        });
        if (stopTunnel)
        {
            _logger.LogWarning("VPN exit could not be attached again in time; this device's tunnel is stopped and traffic is blocked");
            _ = StopOverdueTunnelAsync();
        }
    }

    private async Task StopOverdueTunnelAsync()
    {
        try
        {
            await _tunnel.StopAsync().ConfigureAwait(false);
            await _state.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_state.TunnelStoppedUntilAttached)
                {
                    await StopTunnelUntilAttachedAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _state.Gate.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // The app is closing.
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or WebSocketException)
        {
            _logger.LogWarning(ex, "VPN tunnel or exit did not stop cleanly; the next poll tries again");
        }
    }

    /// <summary>
    /// Client#436: attaches the exit again after a tunnel restart (caller holds the gate). On failure the claim and
    /// its latest token are kept, the carrier is closed, which leaves the claim not ready, and the next poll tries
    /// again. Client#439: a tunnel stopped by <see cref="ArmReattachDeadline"/> is started again only once
    /// local-service has accepted this device's claim and its carrier is up, and before the exit is marked ready.
    /// </summary>
    internal async Task<Exception?> ReattachExitAsync(
        int port,
        CancellationToken cancellationToken,
        bool takeover = false,
        bool storeAgain = false)
    {
        var stopped = _state.TunnelStoppedUntilAttached;
        ArmReattachDeadline();

        // Each attempt is bounded, so none holds the gate for good; while the tunnel runs, the deadline bounds it too.
        using var budget = new CancellationTokenSource(ReattachStopAfter, _time);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            budget.Token,
            _state.ReattachDeadlineToken);
        var deadlinePassed = _state.ReattachDeadlineToken;
        var tunnelFailed = false;

        async Task StartStoppedTunnelAsync(CancellationToken token)
        {
            if (!_state.TunnelStoppedUntilAttached)
            {
                return;
            }

            try
            {
                await _tunnel.StartAsync(_state.Conf!, VpnCoordinator.WireProxyHttpPort, token).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                tunnelFailed = true;
                throw;
            }

            var bound = _tunnel.HttpPort > 0 ? _tunnel.HttpPort : VpnCoordinator.WireProxyHttpPort;
            _state.ActiveLocalTunnelPort = bound;
            _state.TunnelStoppedUntilAttached = false;
            stopped = true;
            _status.StartTunnelStageMonitor();
            _ = _route.UseOwnTunnelRoute(bound);
        }

        try
        {
            await AttachExitToLocalServiceAsync(
                    _state.Conf!,
                    port,
                    attempt.Token,
                    takeover,
                    reattach: true,
                    storeAgain,
                    StartStoppedTunnelAsync)
                .ConfigureAwait(false);
            _state.LastAttachFailure = null;
            _state.ProfileRefusal = null;
            _route.ReleaseRouteBlock();
            return null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _state.ReattachPending = true;
            var failure = ex.GetType().Name + ": " + ex.Message;
            if (!string.Equals(_state.LastAttachFailure, failure, StringComparison.Ordinal))
            {
                _state.LastAttachFailure = failure;
                _logger.LogWarning("VPN exit could not be attached again; trying at the next poll: {Failure}",
                    VpnLogText.Clean(failure));
            }

            _status.NoteProfileRefusal(ex);
            // A tunnel this attempt started is stopped again: it may not run without the claim.
            if (stopped || _state.TunnelStoppedUntilAttached || deadlinePassed.IsCancellationRequested)
            {
                await StopTunnelUntilAttachedAsync(tunnelFailed ? TunnelWouldNotStartStatus : StoppedUntilAttachedStatus)
                    .ConfigureAwait(false);
            }
            else
            {
                await _carrier.StopAsync().ConfigureAwait(false);
                _status.SetEnabledState(true, _status.OwnTunnelOnlyStatus());
            }

            return ex;
        }
    }

    /// <summary>
    /// Client#439: blocks this device's traffic and stops its tunnel, LAN exit and carrier. The claim is left to
    /// local-service; the polls try to attach again. Caller holds the gate. Safe to repeat.
    /// </summary>
    internal async Task StopTunnelUntilAttachedAsync(string status = StoppedUntilAttachedStatus)
    {
        // Client#298: why local-service refused the profile stays readable.
        if (_status.ProfileRefusalText is { } refused)
        {
            status = "VPN is on. " + refused.TrimEnd('.') + ". This device's tunnel is stopped and traffic is blocked (retrying).";
        }

        _state.TunnelStoppedUntilAttached = true;
        // Nothing left to stop later, and the next exit must be able to arm a fresh one.
        _state.DisarmReattachDeadline();
        _route.UseRoute(FailClosedDialer.Instance);
        await _exits.StopLocalTunnelAsync(clearRoute: false).ConfigureAwait(false);
        _status.SetEnabledState(true, status);
    }

    /// <summary>
    /// A poll while the exit has to attach again (caller holds the gate). Another device's claim ends this device's:
    /// it stops its tunnel and watches, unless it is a focused key holder with a running tunnel, which takes the
    /// claim back. Otherwise it tries to attach again.
    /// </summary>
    private async Task PollPendingReattachAsync(CancellationToken cancellationToken)
    {
        if (_state.UseVpnChoice is null && !_route.OwnTunnelHoldsTheDefault())
        {
            _logger.LogWarning("VPN default turned off: this device's tunnel did not verify traffic (no saved choice)");
            await _exits.TurnOffUnsavedDefaultAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        VpnSnapshot? snapshot;
        using var budget = new CancellationTokenSource(ReattachStopAfter / 4, _time);
        var abandoned = _state.ReadsAbandoned;
        try
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token, abandoned);
            snapshot = await _directory.GetAsync(read.Token).ConfigureAwait(false);
            _state.LastSnapshot = snapshot;
            _state.LocalServiceUnreachable = false;
            _state.UnansweredSinceStop = 0;
        }
        catch (Exception) when (abandoned.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Client#458: whoever turns the VPN off is waiting for the gate.
            return;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _state.LocalServiceUnreachable = VpnLocalServiceReachability.IsUnreachable(ex);
            _logger.LogDebug(ex, "VPN exit claim could not be read while attaching again");
            // Client#453: a device that never had a claim runs alone again once nothing answers, twice in a row as a
            // saved On does (Client#294).
            // A read this poll's budget cut short (a hanging connect, slow discovery) got no answer either.
            var neverJoined = _state is { TunnelStoppedUntilAttached: true, ExitHost: null };
            var unanswered = IsNoServiceAnswer(ex) || budget.IsCancellationRequested
                || (neverJoined && await NothingAnswersWithoutSignInAsync(ex, confirming: false, cancellationToken).ConfigureAwait(false));
            _state.UnansweredSinceStop = unanswered ? _state.UnansweredSinceStop + 1 : 0;
            if (_state.UnansweredSinceStop >= 2 && neverJoined)
            {
                await ReadAgainOrRunAloneAsync(cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        await ActOnClaimAsync(snapshot, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A read with no budget of the poll's own, so that a local-service that is only slow is not missed: what it
    /// answers is acted on (Client#458), and with nothing there the device runs alone again.
    /// </summary>
    private async Task ReadAgainOrRunAloneAsync(CancellationToken cancellationToken)
    {
        var abandoned = _state.ReadsAbandoned;
        VpnSnapshot? answer;
        try
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, abandoned);
            answer = await _directory.GetAsync(read.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (!abandoned.IsCancellationRequested
                && (IsNoServiceAnswer(ex) || await NothingAnswersWithoutSignInAsync(ex, confirming: true, cancellationToken).ConfigureAwait(false))
                && !abandoned.IsCancellationRequested)
            {
                await _exits.TryStartSavedOnExitAsync(cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        _state.LastSnapshot = answer;
        _state.LocalServiceUnreachable = false;
        _state.UnansweredSinceStop = 0;
        await ActOnClaimAsync(answer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Client#458: a read that failed before anything was sent (no token can be had) says nothing about
    /// local-service, so its address is asked without one. The poll's ask has its budget; the confirming ask has
    /// none, so that a local-service that is only slow is not taken to be absent.
    /// </summary>
    private async Task<bool> NothingAnswersWithoutSignInAsync(
        Exception failure, bool confirming, CancellationToken cancellationToken)
    {
        if (VpnLocalServiceReachability.IsAnswered(failure))
        {
            return false;
        }

        var abandoned = _state.ReadsAbandoned;
        using var budget = confirming ? null : new CancellationTokenSource(ReattachStopAfter / 4, _time);
        using var ask = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, budget?.Token ?? CancellationToken.None, abandoned);
        try
        {
            return !await _directory.AnswersAsync(ask.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Only the poll's budget cutting it short says nothing answered: anything else leaves the block.
            _logger.LogDebug(ex, "VPN: local-service could not be asked without a sign-in");
            return budget is { IsCancellationRequested: true } && !abandoned.IsCancellationRequested;
        }
    }

    private async Task<bool> IsStillOwnClaimAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var budget = new CancellationTokenSource(ReattachStopAfter / 4, _time);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
            return _exits.IsOwnClaim(await _directory.GetAsync(read.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "VPN exit claim could not be read before taking it back");
            return false;
        }
    }

    /// <summary>
    /// What an exit that has to attach does about the claim it just read (caller holds the gate).
    /// </summary>
    private async Task ActOnClaimAsync(VpnSnapshot? snapshot, CancellationToken cancellationToken)
    {
        // A released claim can be taken at once, so the tunnel stops before this device asks for it again. A focused
        // key holder asks first with its tunnel running, and stops if that fails.
        var released = snapshot is { Enabled: false };
        if (released && !_exits.KeepsKeyWhileFocused && !_state.TunnelStoppedUntilAttached)
        {
            await StopTunnelUntilAttachedAsync().ConfigureAwait(false);
        }

        var stopped = _state.TunnelStoppedUntilAttached;
        // With no token for it, this device's own claim (a release that did not get through) has to be taken back.
        var ownClaim = _exits.IsOwnClaim(snapshot);
        var takeBack = _state.TunnelToken is null && ownClaim;
        var fromAnother = false;
        if (!ownClaim
            && snapshot is { Enabled: true, ListenHost: { Length: > 0 } host }
            && !string.Equals(host, _state.ExitHost, StringComparison.Ordinal))
        {
            // The documented focused rule: a key holder in front keeps its tunnel and takes its claim back.
            takeBack = !stopped && _exits.KeepsKeyWhileFocused && !_exits.IsOtherKeyHolder(snapshot);
            fromAnother = takeBack;
            if (!takeBack)
            {
                if (VpnCoordinator.HasLiveExit(snapshot))
                {
                    await StandDownForLiveExitAsync(snapshot, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await WaitForClaimedExitAsync(snapshot, cancellationToken).ConfigureAwait(false);
                }

                return;
            }
        }

        if (!stopped)
        {
            // The restart attaches once the new program is up.
            if (_route.TunnelHasExited)
            {
                return;
            }

            _route.RestoreOwnerRouteIfBlocked();
        }

        // local-service may have lost the profile (a claim that is off): it is stored again before the enable.
        var failure = await ReattachExitAsync(
                _state.ActiveLocalTunnelPort,
                cancellationToken,
                takeBack,
                storeAgain: snapshot is { Enabled: false })
            .ConfigureAwait(false);
        // This device's own claim refused the token held: the enable that rotated it applied and its answer was lost.
        // The claim is read again first: another device may have taken it since, and it is not taken over.
        if (failure is VpnExitInUseException && ownClaim && !takeBack
            && await IsStillOwnClaimAsync(cancellationToken).ConfigureAwait(false))
        {
            failure = await ReattachExitAsync(_state.ActiveLocalTunnelPort, cancellationToken, takeover: true)
                .ConfigureAwait(false);
        }

        if (failure is null)
        {
            _status.SetEnabledState(true, VpnCoordinator.ExitStatus(snapshot?.ExitDevice));
        }
        else if ((released || fromAnother) && !_state.TunnelStoppedUntilAttached)
        {
            await StopTunnelUntilAttachedAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Turns off the claim a failed attach made (Client#333). local-service ends an enabled claim only for its own
    /// tunnel token or a takeover, so the release carries the token; one that another device has taken since keeps
    /// that device's token and is refused. Never throws over the failure that brought us here.
    /// </summary>
    private async Task ReleaseFailedClaimAsync(string? claimToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(claimToken))
            {
                await _directory.DisableAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await _directory.DisableOwnClaimAsync(claimToken, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
        {
            // Without a token: nothing was enabled. With one: the claim is no longer ours, or local-service is gone.
            _logger.LogInformation(ex, "VPN exit release after a failed attach did not apply");
        }
    }

    /// <summary>
    /// A failed attach leaves no exit listener or carrier behind (Client#215). Not called for the re-attach after
    /// a tunnel restart, which keeps them while this device still counts as attached.
    /// </summary>
    private async Task StopHalfAttachedExitAsync()
    {
        await _exit.StopAsync().ConfigureAwait(false);
        await _carrier.StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Become a watcher of an exit another Client already runs. Caller holds
    /// <see cref="_gate"/> and must not start a local WireGuard process.
    /// </summary>
    internal async Task AdoptLiveExitAsync(VpnSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (_exits.IsThisDevicesLiveExit(snapshot))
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

        await _exits.StopLocalTunnelAsync().ConfigureAwait(false);
        _state.ResetExit();
        _state.StepDownAsOwner();
        _state.AttachedToLocalService = false;

        var pin = snapshot.ExitCertSha256 ?? "";
        await StartCarrierAsync(
            snapshot.ListenHost!,
            snapshot.ListenPort!.Value,
            snapshot.TunnelToken,
            cancellationToken,
            pin).ConfigureAwait(false);
        _route.UseRemoteTransportIfChanged(
            snapshot.ListenHost!,
            snapshot.ListenPort.Value,
            pin);
        _state.LastSnapshot = snapshot;
        _state.Adopt();
        _route.ReleaseRouteBlock();
        _status.SetEnabledFlag(true, "adopted the exit run by " + (snapshot.ExitDevice ?? "another device"));
        _logger.LogInformation(
            "VPN exit adopted; profile in use by {ExitDevice}",
            snapshot.ExitDevice);
        _status.SetStatus(VpnCoordinator.AdoptedExitStatus(snapshot.ExitDevice));
    }

    /// <summary>
    /// This device ran its own tunnel and another device now holds the live
    /// exit on the same Mullvad key. Caller holds <see cref="_gate"/>. The route
    /// is swapped straight to the blocking dialer (never direct) while this
    /// device's tunnel stops, then to the other device's exit. A failure to
    /// reach that exit leaves the block in place (outer catch).
    /// </summary>
    internal async Task StandDownForLiveExitAsync(VpnSnapshot snapshot, CancellationToken cancellationToken)
    {
        _logger.LogWarning(
            "VPN exit displaced: {ExitDevice} at {ListenHost}:{ListenPort} is the live exit; stopping this device's tunnel",
            snapshot.ExitDevice,
            snapshot.ListenHost,
            snapshot.ListenPort);
        _route.UseRoute(FailClosedDialer.Instance);
        await _exits.StopLocalTunnelAsync(clearRoute: false).ConfigureAwait(false);
        _state.ResetExit();
        _state.Adopt();
        _exits.ClearStaleClaimClock();
        await WatchLiveExitAsync(snapshot, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Route through another device's live exit (caller checked <see cref="HasLiveExit"/>).</summary>
    internal async Task WatchLiveExitAsync(VpnSnapshot snapshot, CancellationToken cancellationToken)
    {
        _state.LastSnapshot = snapshot;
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

        _route.UseRemoteTransportIfChanged(listenHost, listenPort, pin);
        _route.EnsureAdopterProof();
        _status.SetEnabledState(true, VpnCoordinator.AdoptedExitStatus(snapshot.ExitDevice));
    }

    /// <summary>
    /// Profile is enabled on LocalService but the exit is not ready yet. Stay
    /// fail-closed as a watcher; the 5s poll adopts when ExitReady returns.
    /// </summary>
    internal async Task WaitForClaimedExitAsync(VpnSnapshot snapshot, CancellationToken cancellationToken)
    {
        _exits.NoteStaleClaim();
        // Blocked before the tunnel stops, so there is no moment with no route (direct).
        _route.UseRoute(FailClosedDialer.Instance);
        await _exits.StopLocalTunnelAsync(clearRoute: false).ConfigureAwait(false);
        _state.ResetExit();
        _state.StepDownAsOwner();
        _state.AttachedToLocalService = false;
        _state.LastSnapshot = snapshot;
        _state.Adopt();
        // The exit's name is the WireGuard identity every Client shares, not a device: it stays in the log
        // only, and the user sees a plain wait with its bound.
        _status.SetEnabledFlag(true, "waiting for the exit to be released");
        _logger.LogInformation(
            "VPN profile claimed by {ExitDevice}; waiting for exit ready (takeover after {Grace}s if it stays unready)",
            snapshot.ExitDevice,
            (int)VpnCoordinator.StaleClaimGrace.TotalSeconds);
        _status.SetStatus(_status.WaitingForExitStatus());
        _ = cancellationToken;
    }

    /// <summary>
    /// Caller already holds <see cref="_gate"/>. Start local wireproxy and attach
    /// (optionally with takeover) so this device becomes the LAN exit.
    /// </summary>
    internal async Task BecomeExitWhileHoldingGateAsync(CancellationToken cancellationToken, bool takeover = false)
    {
        _state.StartFailure = null;
        if (string.IsNullOrWhiteSpace(_state.Conf))
        {
            _state.Conf = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(_state.Conf))
        {
            _state.Conf = await _exits.FetchProfileFromServiceAsync(cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(_state.Conf))
        {
            _status.SetEnabledState(false, "Choose a WireGuard profile.");
            if (_supply.CanPromptForProfile)
            {
                _status.RaiseProfileRequested();
            }

            return;
        }

        // Client#457: the first tunnel connects once, to the recommended server, else to the saved one.
        // Asked before anything is torn down, so that the wait does not lengthen a gap between routes.
        var saved = _state.Conf;
        var pick = await _exits.PickStartServerAsync(saved, cancellationToken).ConfigureAwait(false);

        // The pick holds Finds: everything from here on has to reach the settle below.
        try
        {
            // Client#528: what follows drops the route in use. While VPN is to stay on, block instead, so a start
            // that fails (or is slow) never leaves traffic direct.
            if (_state.KeepsVpnOn)
            {
                _route.HoldRouteBlock();
            }

            await _exits.StopLocalTunnelAsync().ConfigureAwait(false);
            _state.ResetExit();
            _route.ClearRemoteTransport();

            if (pick is not null)
            {
                // Saved only once it has carried traffic; see VpnState.ProvenConf.
                _state.ProvenConf = saved;
                _state.Conf = pick.Conf;
                _state.SettlingStartServer = true;
            }

            await StartOwnExitAsync(takeover, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (pick is not null)
            {
                _exits.SettleStartServer(saved, pick);
            }
        }
    }

    private async Task StartOwnExitAsync(bool takeover, CancellationToken cancellationToken)
    {
        _status.SetTunnelStage(VpnPhase.LoadingConfig, reset: true);
        _status.SetTunnelStage(VpnPhase.BringingTunnelUp);
        try
        {
            await _tunnel.StartAsync(_state.Conf!, VpnCoordinator.WireProxyHttpPort, cancellationToken).ConfigureAwait(false);
            _state.TunnelHasStarted = true;
        }
        catch
        {
            // Nothing is coming up any more: leave "connecting". The route block stays as it was.
            await _exits.StopLocalTunnelAsync(clearRoute: false).ConfigureAwait(false);
            _state.ResetExit();
            throw;
        }

        if (_state.LastError == WireProxyHost.CouldNotBeStarted)
        {
            _state.LastError = null;
        }

        var boundPort = _tunnel.HttpPort > 0 ? _tunnel.HttpPort : VpnCoordinator.WireProxyHttpPort;
        _state.ActiveLocalTunnelPort = boundPort;
        _status.StartTunnelStageMonitor();
        await _profileStore.SaveAsync(_state.ConfToKeep!, cancellationToken).ConfigureAwait(false);
        // Fire and forget on purpose: the probe never faults, and awaiting it here would hold the gate for seconds.
        _ = _route.UseOwnTunnelRoute(boundPort);

        var (found, refused) = await ProbeLocalServiceAsync(cancellationToken).ConfigureAwait(false);
        if (refused is not null)
        {
            await StopAfterAttachFailureAsync(refused).ConfigureAwait(false);
            return;
        }

        if (!found)
        {
            _exits.ClearStaleClaimClock();
            _state.BecomeOwner();
            _state.ResetStageReport();
            _state.AttachedToLocalService = false;
            _status.SetEnabledFlag(true, "this device's tunnel is up (no local-service found)");
            _status.SetStatus("VPN is on (this device).");
            return;
        }

        (VpnExitBinding Binding, VpnSnapshot Stored, VpnSnapshot Enabled) attached;
        try
        {
            attached = await AttachExitToLocalServiceAsync(
                    _state.Conf!,
                    boundPort,
                    cancellationToken,
                    takeover)
                .ConfigureAwait(false);
        }
        catch (VpnExitInUseException)
        {
            // Another device runs the exit on this Mullvad key: do not run a
            // second WireGuard session on the same key. The caller decides.
            await _exits.StopLocalTunnelAsync().ConfigureAwait(false);
            _state.ResetExit();
            throw;
        }
        catch (Exception ex) when (VpnCoordinator.IsLocalServiceAttachFailure(ex))
        {
            await StopAfterAttachFailureAsync(ex).ConfigureAwait(false);
            return;
        }

        var (binding, storedSnapshot, enabled) = attached;
        _state.ProfileRefusal = null;
        _exits.ClearStaleClaimClock();
        _state.BecomeOwner();
        _state.ResetStageReport();
        _state.AttachedToLocalService = true;
        _state.ExitHost = binding.Host;
        _state.ExitPort = binding.Port;
        _state.TunnelToken = enabled.TunnelToken;
        _state.ExitCertSha256 = binding.CertSha256;
        _status.SetEnabledFlag(true, "this device became the local-service exit");
        _logger.LogInformation(
            "VPN exit is {ExitDevice} via {ServerLabel}",
            enabled.ExitDevice ?? storedSnapshot.ExitDevice,
            enabled.ServerLabel ?? storedSnapshot.ServerLabel);
        _status.SetStatus(VpnCoordinator.ExitStatus(enabled.ExitDevice ?? storedSnapshot.ExitDevice));
    }

    internal async Task StartCarrierAsync(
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

    /// <summary>
    /// Client#444: local-service was there and attaching this device as its exit failed, so another device can take
    /// the exit at once. The tunnel is stopped and traffic blocked; the polls try to attach again. Caller holds the
    /// gate.
    /// </summary>
    internal async Task StopAfterAttachFailureAsync(Exception ex)
    {
        _exits.ClearStaleClaimClock();
        _state.BecomeOwner();
        _state.ResetStageReport();
        _state.AttachedToLocalService = true;
        _state.ReattachPending = true;
        _state.ExitHost = null;
        _state.ExitPort = null;
        _state.TunnelToken = null;
        _state.ExitCertSha256 = null;
        _logger.LogWarning(ex, "VPN local-service exit attach failed; this device's tunnel is stopped and traffic is blocked");
        _status.NoteProfileRefusal(ex);
        await StopTunnelUntilAttachedAsync().ConfigureAwait(false);
        // A service that refused the profile has nothing to test against, and its result would replace the reason.
        if (_state.ProfileRefusal is null)
        {
            _status.ScheduleSelfTestDiagnostics();
        }
    }
}
