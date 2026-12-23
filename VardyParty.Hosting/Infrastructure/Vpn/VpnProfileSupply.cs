using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// Profile supply for <see cref="VpnCoordinator"/>: storing a WireGuard profile, turning Use VPN on
/// (<c>SetEnabledAsync(true)</c>, <c>SupplyProfileAsync</c>) and off (<c>DisableAsync</c>). Moved verbatim
/// out of the coordinator, which keeps the shared state and the <see cref="IVpnCoordinator"/> surface and
/// is reached through <c>_c</c>.
/// </summary>
internal sealed class VpnProfileSupply
{
    private readonly VpnCoordinator _c;

    public VpnProfileSupply(VpnCoordinator coordinator)
    {
        _c = coordinator;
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
        _c.SetUseVpn(true);

        // Client#309: from here until a route is up or Use VPN is turned off, nothing goes direct, however this ends.
        _c.HoldRouteBlock();

        if (!_c.CanSupply)
        {
            await _c._carrierLifecycle.ProbeForExitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        // Check whether another device is already supplying a live exit before
        // loading or supplying our own profile so turning a capable client back
        // on re-adopts the shared exit instead of taking it over.
        VpnSnapshot? snapshot = null;
        try
        {
            snapshot = await _c._directory.GetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            // No local-service reachable; fall back to local profile / standalone mode.
        }

        if (VpnCoordinator.HasLiveExit(snapshot))
        {
            await _c._carrierLifecycle.ProbeForExitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(_c._conf))
        {
            _c._conf = await _c._profileStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(_c._conf))
        {
            _c._conf = await FetchProfileFromServiceAsync(cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(_c._conf))
        {
            if (_c._supply.CanPromptForProfile)
            {
                _c.SetStatus("Choose a WireGuard profile.");
                _c.RaiseProfileRequested();
            }
            else
            {
                _c.SetStatus(VpnCoordinator.NoExitAvailableStatus(snapshot));
            }

            return;
        }

        await SupplyProfileAsync(_c._conf, cancellationToken).ConfigureAwait(false);
    }

    internal async Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default)
    {
        if (!_c.CanSupply)
        {
            _c.SetStatus("This device cannot supply a WireGuard profile.");
            return;
        }

        _c.SetUseVpn(true);
        _c.HoldRouteBlock();

        await _c._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var stored = false;
        // Set while this device swaps its own running exit to another profile: the old claim to release if that fails.
        string? switchingClaimToken = null;
        // ... and the profile it was running, to put back.
        string? switchingFrom = null;
        try
        {
            _c._lastError = null;

            // Client#268: this device is the exit and a different profile was picked. Its own live exit is not one to
            // adopt: the tunnel restarts on the new profile and re-claims, without Use VPN off and on again.
            var switching = _c._weAreExit
                && !string.IsNullOrWhiteSpace(_c._conf)
                && !SameProfile(_c._conf, conf);

            if (_c._exitRoleSuspended)
            {
                // The app went to the background while this call was waiting
                // for the gate (Use VPN on, then Home). Never start a tunnel
                // or claim the exit from the background: keep Use VPN on,
                // keep the conf, block traffic; resume starts the tunnel.
                _c._conf = conf;
                await _c._profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);
                _c.UseRoute(FailClosedDialer.Instance);
                _c.SetEnabledState(true, "VPN is on. Paused while the app is in the background.");
                return;
            }

            // LocalService is the authority: if another Client already claimed
            // the profile (enabled) or holds a live exit, never start a second
            // Mullvad WireGuard process — adopt or wait fail-closed (unless the
            // claim is stale past grace and this device can supply).
            var hasLocalService = await _c._carrierLifecycle.TryProbeLocalServiceAsync(cancellationToken).ConfigureAwait(false);
            VpnSnapshot? existing = null;
            Exception? readFailure = null;
            var takeoverStale = false;
            if (hasLocalService)
            {
                try
                {
                    existing = await _c._directory.GetAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
                {
                    // Directory hiccup: fall through and try to become exit.
                    readFailure = ex;
                }

                if (switching && existing is null && _c._attachedToLocalService)
                {
                    // Cannot tell whose claim is live: keep the running exit rather than guess.
                    _c.SetDiagnosticResult(readFailure is VpnAuthException ? SwitchNotAuthorizedStatus : SwitchNotAppliedStatus);
                    return;
                }

                if (VpnCoordinator.HasLiveExit(existing) && switching && _c.IsThisDevicesLiveExit(existing!))
                {
                    takeoverStale = true;
                }
                else if (VpnCoordinator.HasLiveExit(existing))
                {
                    _c.ClearStaleClaimClock();
                    _c._conf = conf;
                    await _c._profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);
                    await _c._carrierLifecycle.AdoptLiveExitAsync(existing!, cancellationToken).ConfigureAwait(false);
                    return;
                }
                else if (existing is { Enabled: true })
                {
                    // Switching: the running profile stays saved until the new tunnel is up.
                    if (!switching)
                    {
                        _c._conf = conf;
                        await _c._profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);
                    }

                    if (_c.IsOwnClaim(existing))
                    {
                        // This device's own earlier claim (app restart or crash
                        // while attached): nobody else runs the exit, so do not
                        // sit fail-closed for the grace. Re-claim it now.
                        _c.ClearStaleClaimClock();
                        takeoverStale = true;
                        _c._logger.LogInformation(
                            "VPN claim at {ListenHost} is this device's own earlier claim; re-claiming without the grace",
                            existing.ListenHost);
                    }
                    else if (switching)
                    {
                        // The claim is another device's now: leave everything to the poll, change nothing.
                        _c.SetDiagnosticResult(SwitchClaimTakenStatus);
                        return;
                    }
                    else
                    {
                        _c.NoteStaleClaim();
                        if (!_c.ShouldTakeOverStaleClaim())
                        {
                            // Claimed but ExitReady briefly false (owner WS blip): wait
                            // as a watcher instead of stealing the Mullvad key.
                            await _c._carrierLifecycle.WaitForClaimedExitAsync(existing, cancellationToken).ConfigureAwait(false);
                            return;
                        }

                        takeoverStale = true;
                        _c._logger.LogInformation(
                            "VPN stale claim by {ExitDevice} past grace; taking over as exit",
                            existing.ExitDevice);
                    }
                }
            }

            else if (switching && _c._attachedToLocalService)
            {
                // The service stopped answering between the pick and the probe: do not go standalone over our own claim.
                _c.SetDiagnosticResult(_c._localServiceUnreachable ? SwitchNotAppliedStatus : SwitchNotAuthorizedStatus);
                return;
            }

            if (switching)
            {
                // Use VPN stays on: block this device's traffic while the exit restarts, never send it direct.
                switchingClaimToken = _c._tunnelToken;
                switchingFrom = _c._conf;
                _c._switchBlockHeld = true;
                _c.SetStatus("Switching the VPN profile…");
                _c.UseRoute(FailClosedDialer.Instance);
                await _c.StopLocalTunnelAsync(clearRoute: false).ConfigureAwait(false);
                _c.ClearExit();
            }
            else
            {
                await _c.StopLocalTunnelAsync().ConfigureAwait(false);
                _c.ClearExit();
                _c.ClearRemoteTransport();
                _c.SetEnabledFlag(false, "starting this device's WireGuard tunnel");
            }

            _c.SetTunnelStage(VpnPhase.LoadingConfig, reset: true);
            _c.SetTunnelStage(VpnPhase.BringingTunnelUp);
            await _c._tunnel.StartAsync(conf, VpnCoordinator.WireProxyHttpPort, cancellationToken).ConfigureAwait(false);
            var boundPort = _c._tunnel.HttpPort > 0 ? _c._tunnel.HttpPort : VpnCoordinator.WireProxyHttpPort;
            _c._activeLocalTunnelPort = boundPort;
            _c.StartTunnelStageMonitor();
            _c._conf = conf;
            await _c._profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);

            // Route this device's own internet traffic through the local Mullvad tunnel immediately.
            _ = _c.UseOwnTunnelRoute(boundPort);

            if (!hasLocalService)
            {
                _c.ClearStaleClaimClock();
                _c._weAreExit = true;
                _c._reportedExitStageKey = -1;
                _c._hasAdoptedExit = true;
                _c._attachedToLocalService = false;
                _c.ReleaseRouteBlock();
                _c.SetEnabledFlag(true, "this device's tunnel is up (no local-service found)");
                _c._logger.LogInformation("VPN is on in standalone mode on this device (no local-service found)");
                _c.SetStatus("VPN is on (this device).");
                return;
            }

            (VpnExitBinding Binding, VpnSnapshot Stored, VpnSnapshot Enabled) attached;
            try
            {
                attached = await _c._carrierLifecycle.AttachExitToLocalServiceAsync(
                        conf,
                        boundPort,
                        cancellationToken,
                        takeoverStale)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (VpnCoordinator.IsLocalServiceAttachFailure(ex))
            {
                // This device's own tunnel is up and already routes its
                // traffic; only the LAN exit attach failed. Playback does not
                // need local-service, so stay on and let the poll re-attach.
                await _c._carrierLifecycle.StayOnOwnTunnelAfterAttachFailureAsync(ex).ConfigureAwait(false);
                _c.ReleaseRouteBlock();
                return;
            }

            var (binding, storedSnapshot, enabled) = attached;
            stored = true;
            _c.ClearStaleClaimClock();

            _c._weAreExit = true;
            _c._reportedExitStageKey = -1;
            _c._hasAdoptedExit = true;
            _c._attachedToLocalService = true;
            _c._exitHost = binding.Host;
            _c._exitPort = binding.Port;
            _c._tunnelToken = enabled.TunnelToken;
            _c._exitCertSha256 = binding.CertSha256;
            _c.ReleaseRouteBlock();
            _c.SetEnabledFlag(true, "this device's tunnel is up and is the local-service exit");
            _c._logger.LogInformation(
                "VPN exit is {ExitDevice} via {ServerLabel}",
                enabled.ExitDevice ?? storedSnapshot.ExitDevice,
                enabled.ServerLabel ?? storedSnapshot.ServerLabel);
            _c.SetStatus(VpnCoordinator.ExitStatus(enabled.ExitDevice ?? storedSnapshot.ExitDevice));
            if (switchingFrom is not null && WireGuardConfDiagnostics.Validate(conf) is null)
            {
                // Profiles made from one key share a device name, so "Exit is …" can read the same after a switch:
                // check the new exit, whose line names its relay and place.
                _c.ScheduleSelfTestDiagnostics();
            }
        }
        catch (VpnExitInUseException ex)
        {
            // Race: another Client claimed the exit after our GET. Stop any
            // WireGuard we started and adopt theirs — never Disable the live exit.
            await _c.StopLocalTunnelAsync().ConfigureAwait(false);
            _c.ClearExit();
            try
            {
                var snapshot = await _c._directory.GetAsync(CancellationToken.None).ConfigureAwait(false);
                if (VpnCoordinator.HasLiveExit(snapshot))
                {
                    await _c._carrierLifecycle.AdoptLiveExitAsync(snapshot!, CancellationToken.None).ConfigureAwait(false);
                    return;
                }

                if (snapshot is { Enabled: true })
                {
                    _c.NoteStaleClaim();
                    if (_c.ShouldTakeOverStaleClaim())
                    {
                        // Stale past grace: caller already started a local tunnel;
                        // fall through is not available here — wait one poll tick.
                        await _c._carrierLifecycle.WaitForClaimedExitAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
                        return;
                    }

                    // Same claim window as the pre-start GET branch: enabled but
                    // ExitReady briefly false — wait fail-closed, do not turn VPN off.
                    await _c._carrierLifecycle.WaitForClaimedExitAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
                    return;
                }
            }
            catch (Exception adoptEx) when (adoptEx is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
            {
                _c._logger.LogInformation(adoptEx, "VPN exit in use but adopt failed");
            }

            _c.ClearRemoteTransport();
            _c.SetEnabledFlag(false, "the exit profile is in use on another device: " + ex.Message);
            _c._lastError = ex.Message;
            _c._logger.LogInformation(ex, "VPN exit profile is in use on another device");
            _c.SetStatus(ex.Message);
        }
        catch (Exception ex) when (switchingFrom is not null
            && ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            await RestorePreviousProfileAsync(switchingFrom, switchingClaimToken, stored, ex).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            if (stored)
            {
                try
                {
                    await _c._directory.DisableAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // The profile was not enabled.
                }
            }
            await _c.StopLocalTunnelAsync().ConfigureAwait(false);
            _c.ClearExit();
            _c.ClearRemoteTransport();
            _c.SetEnabledFlag(false, "WireGuard VPN startup failed: " + ex.Message);
            _c._lastError = ex.Message;
            _c._logger.LogWarning(ex, "WireGuard VPN startup failed");
            _c.SetStatus(ex.Message);
            _c.ScheduleSelfTestDiagnostics();
        }
        finally
        {
            _c._gate.Release();
        }
    }

    /// <summary>
    /// Client#268: the new profile would not come up. Release the claim, put the previous profile back and restart
    /// it, traffic blocked in between. If that fails too, Use VPN stays on and blocked, and the poll retries.
    /// Caller holds the gate.
    /// </summary>
    private async Task RestorePreviousProfileAsync(string previous, string? claimToken, bool stored, Exception failure)
    {
        _c._logger.LogWarning(failure, "VPN profile switch failed; restarting the previous profile");
        try
        {
            if (stored)
            {
                await _c._directory.DisableAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else if (claimToken is not null)
            {
                await _c._directory.DisableOwnClaimAsync(claimToken, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
        {
            _c._logger.LogInformation(ex, "VPN claim release after a failed profile switch did not get through");
        }

        await _c.StopLocalTunnelAsync().ConfigureAwait(false);
        _c.ClearExit();
        _c.ForgetRemoteExit();
        _c._conf = previous;
        await _c._profileStore.SaveAsync(previous, CancellationToken.None).ConfigureAwait(false);
        try
        {
            await _c._carrierLifecycle.BecomeExitWhileHoldingGateAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            _c._logger.LogWarning(ex, "The previous VPN profile did not restart either");
        }

        var notApplied = "The new WireGuard profile was not applied: " + failure.Message.TrimEnd('.') + ".";
        if (_c.Enabled && _c._weAreExit)
        {
            _c.ReleaseRouteBlock();
            _c.SetDiagnosticResult(notApplied + " Still using the previous one.");
            return;
        }

        await _c.StopLocalTunnelAsync().ConfigureAwait(false);
        _c.ClearExit();
        _c.SetEnabledFlag(false, "the VPN profile switch failed and the previous profile did not restart");
        _c._lastError = notApplied + " The previous one did not restart; traffic stays blocked, retrying.";
        _c._nextAutoStartUtc = _c._time.GetUtcNow() + VpnCoordinator.AutoStartRetry;
        _c.SetStatus(_c._lastError);
        _c.ScheduleSelfTestDiagnostics();
    }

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
        await _c._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _c.TurnOffLockedAsync(persist: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _c._gate.Release();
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
            var conf = await _c._directory.FetchProfileAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(conf))
            {
                return null;
            }

            await _c._profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);
            return conf;
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException)
        {
            _c._logger.LogDebug(ex, "VPN profile could not be read from the local-service");
            return null;
        }
    }
}
