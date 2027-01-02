using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// Profile supply for <see cref="VpnCoordinator"/>: storing a WireGuard profile, turning Use VPN on
/// (<c>SetEnabledAsync(true)</c>, <c>SupplyProfileAsync</c>) and off (<c>DisableAsync</c>).
/// The coordinator keeps the <see cref="IVpnCoordinator"/> surface.
/// Shared state is in <see cref="VpnState"/>; the coordinator is reached only through narrow contracts.
/// </summary>
internal sealed class VpnProfileSupply
{
    private readonly IVpnDirectory _directory;
    private readonly IVpnTunnelProgram _tunnel;
    private readonly IVpnSupplyGate _supply;
    private readonly IVpnProfileStore _profileStore;
    private readonly ILogger<VpnCoordinator> _logger;
    private readonly TimeProvider _time;
    private readonly VpnState _state;
    private readonly IVpnStatusSink _status;
    private readonly IVpnRouteControl _route;
    private readonly IVpnExitControl _exits;
    private readonly VpnCarrierLifecycle _lifecycle;

    public VpnProfileSupply(
        IVpnDirectory directory,
        IVpnTunnelProgram tunnel,
        IVpnSupplyGate supply,
        IVpnProfileStore profileStore,
        ILogger<VpnCoordinator> logger,
        TimeProvider time,
        VpnState state,
        IVpnStatusSink status,
        IVpnRouteControl route,
        IVpnExitControl exits,
        VpnCarrierLifecycle lifecycle)
    {
        _directory = directory;
        _tunnel = tunnel;
        _supply = supply;
        _profileStore = profileStore;
        _logger = logger;
        _time = time;
        _state = state;
        _status = status;
        _route = route;
        _exits = exits;
        _lifecycle = lifecycle;
    }

    internal async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (!enabled)
        {
            await DisableAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        // Explicit ON clears a persisted opt-out before probing/supplying, so
        // the poll below is allowed to adopt.
        _status.SetUseVpn(true);

        // Client#309: from here until a route is up or Use VPN is turned off, nothing goes direct, however this ends.
        _route.HoldRouteBlock();

        if (!_supply.CanSupply)
        {
            await _lifecycle.ProbeForExitAsync(cancellationToken).ConfigureAwait(false);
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

        if (VpnCoordinator.HasLiveExit(snapshot))
        {
            await _lifecycle.ProbeForExitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(_state.Conf))
        {
            _state.Conf = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(_state.Conf))
        {
            _state.Conf = await FetchProfileFromServiceAsync(cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(_state.Conf))
        {
            if (_supply.CanPromptForProfile)
            {
                _status.SetStatus("Choose a WireGuard profile.");
                _status.RaiseProfileRequested();
            }
            else
            {
                _status.SetStatus(VpnCoordinator.NoExitAvailableStatus(snapshot));
            }

            return;
        }

        await SupplyProfileAsync(_state.Conf, cancellationToken).ConfigureAwait(false);
    }

    internal Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default) =>
        SupplyAsync(conf, null, null, cancellationToken);

    /// <summary>
    /// Client#424: the same switch, but only for the tunnel this device still runs on <paramref name="running"/>.
    /// It never turns Use VPN on, saves a choice or adopts another device's exit.
    /// </summary>
    /// <remarks>
    /// The tunnel coming up says nothing about the server: WireGuard starts without a handshake. The new route has
    /// to carry traffic within a bounded time, or the previous profile is restarted. Until then the previous profile
    /// is the one saved, so an app closed meanwhile starts on it again. The caller holds
    /// <see cref="ViewingActivity"/> for the whole of this, so no Find starts on an unproven route.
    /// </remarks>
    internal async Task<bool> SwitchServerAsync(string running, string moved, Func<bool> stillWanted, CancellationToken cancellationToken)
    {
        if (!await SupplyAsync(moved, running, stillWanted, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        return await SettleMovedServerAsync(running, moved, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The second half of a move, once the tunnel has been started on <paramref name="moved"/> with
    /// <paramref name="running"/> as the proven profile: save it when it carries traffic, else put
    /// <paramref name="running"/> back. False when the new server was not judged.
    /// </summary>
    internal async Task<bool> SettleMovedServerAsync(string running, string moved, CancellationToken cancellationToken)
    {
        // Client#444: the attach failed and the tunnel is stopped, so the new server was not tried.
        await _state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state.TunnelStoppedUntilAttached
                && !string.IsNullOrWhiteSpace(_state.Conf)
                && SameProfile(_state.Conf, moved))
            {
                _state.Conf = running;
                _state.ProvenConf = null;
                return false;
            }
        }
        finally
        {
            _state.Gate.Release();
        }

        bool StillOnMoved() =>
            _state.UseVpn
            && _state.IsOwner
            && !_state.ExitRoleSuspended
            && !string.IsNullOrWhiteSpace(_state.Conf)
            && SameProfile(_state.Conf, moved);

        var onMoved = StillOnMoved();
        var proven = await _route.ProveOwnRouteAsync(StillOnMoved, cancellationToken).ConfigureAwait(false);
        // Client#457: VPN turned off, paused or changed before the route was proven or failed. Not judged.
        var abandoned = !proven && !StillOnMoved() && (onMoved || !_state.UseVpn || _state.ExitRoleSuspended);
        var rolledBack = false;
        if (!proven && StillOnMoved())
        {
            _logger.LogWarning("The new VPN server carried no traffic; restarting the previous profile");
            try
            {
                rolledBack = await SupplyAsync(running, moved, () => true, cancellationToken).ConfigureAwait(false);
            }
            catch (TunnelStartAbandonedException)
            {
                // Client#559: not judged, and what was proven is put back below.
                abandoned = true;
            }
        }

        var saved = false;
        await _state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The viewer may have supplied a profile meanwhile: theirs is already saved.
            if (_state.ProvenConf is null)
            {
                return !abandoned;
            }

            _state.ProvenConf = null;
            if (!string.IsNullOrWhiteSpace(_state.Conf) && SameProfile(_state.Conf, moved))
            {
                if (proven)
                {
                    await _profileStore.SaveAsync(moved, cancellationToken).ConfigureAwait(false);
                    saved = true;
                }
                else
                {
                    // Nothing runs it any more (Use VPN off, background, another device's exit).
                    _state.Conf = running;
                }
            }
            else if (rolledBack && _status.Enabled && _state.IsOwner)
            {
                _status.SetDiagnosticResult(ServerCarriedNothingStatus);
            }
        }
        finally
        {
            _state.Gate.Release();
        }

        // Client#457: the saved profile names the exit, and only now is it the new one.
        if (saved)
        {
            _status.RaiseChanged();
        }

        return !abandoned;
    }

    /// <summary>True when this device's tunnel was stopped to start <paramref name="conf"/>.</summary>
    private async Task<bool> SupplyAsync(string conf, string? onlyReplacing, Func<bool>? stillWanted, CancellationToken cancellationToken)
    {
        // Client#424: a move the viewer did not ask for reports nothing when it does not happen.
        var automatic = onlyReplacing is not null;
        if (!_supply.CanSupply)
        {
            _status.SetStatus("This device cannot supply a WireGuard profile.");
            return false;
        }

        if (onlyReplacing is null)
        {
            _status.SetUseVpn(true);
            _route.HoldRouteBlock();
        }

        await _state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var stored = false;
        var restarted = false;
        // Set while this device swaps its own running exit to another profile: the old claim to release if that fails.
        string? switchingClaimToken = null;
        // ... and the profile it was running, to put back.
        string? switchingFrom = null;
        var heldBefore = _state.HeldThroughMove;
        try
        {
            // The viewer may have acted while this waited for the gate.
            if (onlyReplacing is not null
                && !(_state.UseVpn
                    && _state.IsOwner
                    && !_state.ExitRoleSuspended
                    && !_state.TunnelStoppedUntilAttached
                    && !string.IsNullOrWhiteSpace(_state.Conf)
                    && SameProfile(_state.Conf, onlyReplacing)
                    && stillWanted!()))
            {
                return false;
            }

            _state.LastError = null;
            _state.StartFailure = null;

            // What to put back if this goes wrong: never a server that has carried nothing.
            // It changes only where the running profile does: a refused pick leaves the move as it was.
            var proven = _state.ProvenConf;
            // Restoring the profile that ran before an unproven server.
            var rollingBack = proven is not null && automatic && SameProfile(conf, proven);

            // Client#268: this device is the exit and a different profile was picked. Its own live exit is not one to
            // adopt: the tunnel restarts on the new profile and re-claims, without Use VPN off and on again.
            var switching = _state.IsOwner
                && !string.IsNullOrWhiteSpace(_state.Conf)
                && !SameProfile(_state.Conf, conf);

            if (_state.ExitRoleSuspended)
            {
                // The app went to the background while this call was waiting
                // for the gate (Use VPN on, then Home). Never start a tunnel
                // or claim the exit from the background: keep Use VPN on,
                // keep the conf, block traffic; resume starts the tunnel.
                _state.Conf = conf;
                _state.ProvenConf = null;
                await _profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);
                _route.UseRoute(FailClosedDialer.Instance);
                _status.SetEnabledState(true, "VPN is on. Paused while the app is in the background.");
                return false;
            }

            // LocalService is the authority: if another Client already claimed
            // the profile (enabled) or holds a live exit, never start a second
            // Mullvad WireGuard process — adopt or wait fail-closed (unless the
            // claim is stale past grace and this device can supply).
            var (hasLocalService, probeRefused) = await _lifecycle.ProbeLocalServiceAsync(cancellationToken).ConfigureAwait(false);
            VpnSnapshot? existing = null;
            Exception? readFailure = null;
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
                    readFailure = ex;
                }

                if (switching && !rollingBack && existing is null && _state.AttachedToLocalService)
                {
                    // Cannot tell whose claim is live: keep the running exit rather than guess.
                    if (!automatic)
                    {
                        _status.SetDiagnosticResult(readFailure is VpnAuthException ? SwitchNotAuthorizedStatus : SwitchNotAppliedStatus);
                    }

                    return false;
                }

                if (VpnCoordinator.HasLiveExit(existing) && switching && _exits.IsThisDevicesLiveExit(existing!))
                {
                    takeoverStale = true;
                }
                else if (VpnCoordinator.HasLiveExit(existing))
                {
                    if (automatic)
                    {
                        return false;
                    }

                    _exits.ClearStaleClaimClock();
                    _state.Conf = conf;
                    _state.ProvenConf = null;
                    await _profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);
                    await _lifecycle.AdoptLiveExitAsync(existing!, cancellationToken).ConfigureAwait(false);
                    return false;
                }
                else if (existing is { Enabled: true })
                {
                    // Switching: the running profile stays saved until the new tunnel is up.
                    if (!switching)
                    {
                        _state.Conf = conf;
                        _state.ProvenConf = null;
                        await _profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);
                    }

                    if (_exits.IsOwnClaim(existing))
                    {
                        // This device's own earlier claim (app restart or crash
                        // while attached): nobody else runs the exit, so do not
                        // sit fail-closed for the grace. Re-claim it now.
                        _exits.ClearStaleClaimClock();
                        takeoverStale = true;
                        _logger.LogInformation(
                            "VPN claim at {ListenHost} is this device's own earlier claim; re-claiming without the grace",
                            existing.ListenHost);
                    }
                    else if (switching)
                    {
                        // The claim is another device's now: leave everything to the poll, change nothing.
                        if (!automatic)
                        {
                            _status.SetDiagnosticResult(SwitchClaimTakenStatus);
                        }

                        return false;
                    }
                    else
                    {
                        _exits.NoteStaleClaim();
                        if (!_exits.ShouldTakeOverStaleClaim())
                        {
                            // Claimed but ExitReady briefly false (owner WS blip): wait
                            // as a watcher instead of stealing the Mullvad key.
                            await _lifecycle.WaitForClaimedExitAsync(existing, cancellationToken).ConfigureAwait(false);
                            return false;
                        }

                        takeoverStale = true;
                        _logger.LogInformation(
                            "VPN stale claim by {ExitDevice} past grace; taking over as exit",
                            existing.ExitDevice);
                    }
                }
            }

            else if (switching && !rollingBack && _state.AttachedToLocalService)
            {
                // The service stopped answering between the pick and the probe: do not go standalone over our own claim.
                if (!automatic)
                {
                    _status.SetDiagnosticResult(_state.LocalServiceUnreachable ? SwitchNotAppliedStatus : SwitchNotAuthorizedStatus);
                }

                return false;
            }

            restarted = true;
            _state.ProvenConf = automatic ? proven ?? onlyReplacing : null;
            // The viewer never chose, so only the unsaved default has VPN on: a move of ours must not end it.
            _state.HeldThroughMove = automatic && _state.UseVpnChoice is null;
            if (switching)
            {
                // Use VPN stays on: block this device's traffic while the exit restarts, never send it direct.
                switchingClaimToken = _state.TunnelToken;
                switchingFrom = proven ?? _state.Conf;
                _route.KeepRouteBlockedForSwitch();
                _status.SetStatus(automatic ? "Changing the VPN server…" : "Switching the VPN profile…");
                _route.UseRoute(FailClosedDialer.Instance);
                await _exits.StopLocalTunnelAsync(clearRoute: false).ConfigureAwait(false);
                _state.ResetExit();
            }
            else
            {
                await _exits.StopLocalTunnelAsync().ConfigureAwait(false);
                _state.ResetExit();
                _route.ClearRemoteTransport();
                _status.SetEnabledFlag(false, "starting this device's WireGuard tunnel");
            }

            _status.SetTunnelStage(VpnPhase.LoadingConfig, reset: true);
            _status.SetTunnelStage(VpnPhase.BringingTunnelUp);
            await _tunnel.StartAsync(conf, VpnCoordinator.WireProxyHttpPort, cancellationToken).ConfigureAwait(false);
            _state.TunnelHasStarted = true;
            if (_state.LastError == WireProxyHost.CouldNotBeStarted)
            {
                _state.LastError = null;
            }

            var boundPort = _tunnel.HttpPort > 0 ? _tunnel.HttpPort : VpnCoordinator.WireProxyHttpPort;
            // Before the port: once there is a port, Conf is what runs on it (Client#550).
            _state.Conf = conf;
            _state.ActiveLocalTunnelPort = boundPort;
            _status.StartTunnelStageMonitor();
            // An automatic move is saved by its caller once the new route has carried traffic.
            if (!automatic)
            {
                await _profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);
            }

            // Route this device's own internet traffic through the local Mullvad tunnel immediately.
            _ = _route.UseOwnTunnelRoute(boundPort);

            if (probeRefused is not null)
            {
                // Client#453: an answered error is a failed attach.
                await _lifecycle.StopAfterAttachFailureAsync(probeRefused).ConfigureAwait(false);
                return true;
            }

            if (!hasLocalService)
            {
                _exits.ClearStaleClaimClock();
                _state.BecomeOwner();
                _state.ResetStageReport();
                _state.AttachedToLocalService = false;
                _route.ReleaseRouteBlock();
                _status.SetEnabledFlag(true, "this device's tunnel is up (no local-service found)");
                _logger.LogInformation("VPN is on in standalone mode on this device (no local-service found)");
                _status.SetStatus("VPN is on (this device).");
                return true;
            }

            (VpnExitBinding Binding, VpnSnapshot Stored, VpnSnapshot Enabled) attached;
            try
            {
                attached = await _lifecycle.AttachExitToLocalServiceAsync(
                        conf,
                        boundPort,
                        cancellationToken,
                        takeoverStale)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (VpnCoordinator.IsLocalServiceAttachFailure(ex))
            {
                // Client#444: stay on, blocked, and let the poll attach.
                await _lifecycle.StopAfterAttachFailureAsync(ex).ConfigureAwait(false);
                return true;
            }

            var (binding, storedSnapshot, enabled) = attached;
            stored = true;
            _exits.ClearStaleClaimClock();

            _state.BecomeOwner();
            _state.ResetStageReport();
            _state.AttachedToLocalService = true;
            _state.ExitHost = binding.Host;
            _state.ExitPort = binding.Port;
            _state.TunnelToken = enabled.TunnelToken;
            _state.ExitCertSha256 = binding.CertSha256;
            _route.ReleaseRouteBlock();
            _status.SetEnabledFlag(true, "this device's tunnel is up and is the local-service exit");
            _logger.LogInformation(
                "VPN exit is {ExitDevice} via {ServerLabel}",
                enabled.ExitDevice ?? storedSnapshot.ExitDevice,
                enabled.ServerLabel ?? storedSnapshot.ServerLabel);
            _status.SetStatus(VpnCoordinator.ExitStatus(enabled.ExitDevice ?? storedSnapshot.ExitDevice));
            if (switchingFrom is not null && WireGuardConfDiagnostics.Validate(conf) is null)
            {
                // Profiles made from one key share a device name, so the exit line can read the same after a switch:
                // check the new exit, whose line names its relay and place.
                _status.ScheduleSelfTestDiagnostics();
            }
        }
        catch (TunnelStartAbandonedException)
        {
            // Client#559: Use VPN is going off, or the app to the background. The claim of the exit this device
            // was switching is still its own, and only here is its token.
            await ReleaseSwitchingClaimAsync(switchingClaimToken).ConfigureAwait(false);
            if (automatic)
            {
                // A move that did not happen. A rollback given up leaves the profile to put back to its caller.
                if (_state.ProvenConf is { } kept && _state.Conf is { } running && SameProfile(running, kept))
                {
                    _state.ProvenConf = null;
                }

                _state.HeldThroughMove = heldBefore;
            }
            else
            {
                // The viewer picked it: it is the profile, and what starts next.
                _state.Conf = conf;
                _state.ProvenConf = null;
                await _profileStore.SaveAsync(conf, CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }
        catch (VpnExitInUseException ex)
        {
            // Race: another Client claimed the exit after our GET. Stop any
            // WireGuard we started and adopt theirs — never Disable the live exit.
            await _exits.StopLocalTunnelAsync().ConfigureAwait(false);
            _state.ResetExit();
            try
            {
                var snapshot = await _directory.GetAsync(CancellationToken.None).ConfigureAwait(false);
                if (VpnCoordinator.HasLiveExit(snapshot))
                {
                    await _lifecycle.AdoptLiveExitAsync(snapshot!, CancellationToken.None).ConfigureAwait(false);
                    return restarted;
                }

                if (snapshot is { Enabled: true })
                {
                    _exits.NoteStaleClaim();
                    if (_exits.ShouldTakeOverStaleClaim())
                    {
                        // Stale past grace: caller already started a local tunnel;
                        // fall through is not available here — wait one poll tick.
                        await _lifecycle.WaitForClaimedExitAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
                        return restarted;
                    }

                    // Same claim window as the pre-start GET branch: enabled but
                    // ExitReady briefly false — wait fail-closed, do not turn VPN off.
                    await _lifecycle.WaitForClaimedExitAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
                    return restarted;
                }
            }
            catch (Exception adoptEx) when (adoptEx is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
            {
                _logger.LogInformation(adoptEx, "VPN exit in use but adopt failed");
            }

            _route.ClearRemoteTransport();
            _status.SetEnabledFlag(false, "the exit profile is in use on another device: " + ex.Message);
            _state.LastError = ex.Message;
            _logger.LogInformation(ex, "VPN exit profile is in use on another device");
            _status.SetStatus(ex.Message);
        }
        catch (Exception ex) when (switchingFrom is not null
            && ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            await RestorePreviousProfileAsync(switchingFrom, switchingClaimToken, stored, automatic, ex).ConfigureAwait(false);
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
            await _exits.StopLocalTunnelAsync().ConfigureAwait(false);
            _state.ResetExit();
            _route.ClearRemoteTransport();
            _status.SetEnabledFlag(false, "WireGuard VPN startup failed: " + ex.Message);
            _state.LastError = ex.Message;
            _logger.LogWarning(ex, "WireGuard VPN startup failed");
            _status.SetStatus(ex.Message);
        }
        finally
        {
            _state.Gate.Release();
        }

        return restarted;
    }

    private async Task ReleaseSwitchingClaimAsync(string? claimToken)
    {
        if (claimToken is null)
        {
            return;
        }

        try
        {
            await _directory.DisableOwnClaimAsync(claimToken, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
        {
            _logger.LogInformation(ex, "VPN claim release after a switch was given up did not get through");
        }
    }

    /// <summary>
    /// Client#268: the new profile would not come up. Release the claim, put the previous profile back and restart
    /// it, traffic blocked in between. If that fails too, Use VPN stays on and blocked, and the poll retries.
    /// Caller holds the gate.
    /// </summary>
    private async Task RestorePreviousProfileAsync(string previous, string? claimToken, bool stored, bool automatic, Exception failure)
    {
        _logger.LogWarning(failure, "VPN profile switch failed; restarting the previous profile");
        try
        {
            if (stored)
            {
                await _directory.DisableAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else if (claimToken is not null)
            {
                await _directory.DisableOwnClaimAsync(claimToken, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
        {
            _logger.LogInformation(ex, "VPN claim release after a failed profile switch did not get through");
        }

        await _exits.StopLocalTunnelAsync().ConfigureAwait(false);
        _state.ResetExit();
        _route.ForgetRemoteExit();
        _state.Conf = previous;
        await _profileStore.SaveAsync(previous, CancellationToken.None).ConfigureAwait(false);
        try
        {
            await _lifecycle.BecomeExitWhileHoldingGateAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            _logger.LogWarning(ex, "The previous VPN profile did not restart either");
        }

        var notApplied = (automatic ? "The VPN server was not changed: " : "The new WireGuard profile was not applied: ")
            + failure.Message.TrimEnd('.') + ".";
        if (_state.TunnelStoppedUntilAttached)
        {
            // Client#444: the previous profile is not attached yet; the poll starts it once it is.
            _status.SetDiagnosticResult(notApplied + " Traffic stays blocked until local-service accepts this device.");
            return;
        }

        if (_status.Enabled && _state.IsOwner)
        {
            _route.ReleaseRouteBlock();
            _status.SetDiagnosticResult(notApplied + " Still using the previous one."
                + (automatic ? " It will be tried again later." : ""));
            return;
        }

        await _exits.StopLocalTunnelAsync().ConfigureAwait(false);
        _state.ResetExit();
        _status.SetEnabledFlag(false, "the VPN profile switch failed and the previous profile did not restart");
        _state.LastError = notApplied + " The previous one did not restart; traffic stays blocked, retrying.";
        _state.NextAutoStartUtc = _time.GetUtcNow() + VpnCoordinator.AutoStartRetry;
        _status.SetStatus(_state.LastError);
    }

    internal const string ServerCarriedNothingStatus =
        "The new VPN server carried no traffic. Back on the previous one; it will be tried again later.";

    private const string SwitchNotAuthorizedStatus =
        "The new WireGuard profile was not applied: the local service refused the request. The current exit keeps running; check you are signed in and try again.";

    private const string SwitchClaimTakenStatus =
        "The new WireGuard profile was not applied: another device is taking over the exit. Try again in a moment.";

    private const string SwitchNotAppliedStatus =
        "The new WireGuard profile was not applied: the local service did not answer. The current exit keeps running; try again.";

    /// <summary>The same WireGuard text, whatever its line endings. Never logged.</summary>
    internal static bool SameProfile(string left, string right) =>
        string.Equals(
            left.Replace("\r\n", "\n").Trim(),
            right.Replace("\r\n", "\n").Trim(),
            StringComparison.Ordinal);

    internal async Task DisableAsync(CancellationToken cancellationToken)
    {
        await _state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _exits.TurnOffLockedAsync(persist: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _state.Gate.Release();
        }
    }

    /// <summary>
    /// The device store is empty. Take the conf the local-service already
    /// holds and keep a copy on this device. The conf is never logged.
    /// A null result means there is nothing to supply.
    /// </summary>
    internal async Task<string?> FetchProfileFromServiceAsync(CancellationToken cancellationToken)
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
}
