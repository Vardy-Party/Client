using VardyParty.Ports;

namespace VardyParty.Presentation;

/// <summary>
/// Paces the homepage VPN chip through every WireGuard stage in order. The coordinator's stage
/// can move several steps between two redraws (a handshake completes in milliseconds), so the
/// chip would jump from "bringing the tunnel up" straight to "connected". This shows each stage
/// the tunnel passed through for at least <see cref="MinimumDwell"/>, in order:
/// config, tunnel up, handshake initiated, handshake complete, verifying traffic, connected.
///
/// Rules:
/// - Forward moves step one stage at a time; each stage it shows was really reached
///   (stages only move forward while a tunnel comes up).
/// - Connected is drawn only after verifying traffic was shown, and only while the coordinator
///   state itself is <see cref="VpnConnectionState.Connected"/>.
/// - Off, a failure, a step backwards (reconnect) and a different exit device show at once:
///   bad news is never delayed. The first draw shows the current stage as it is (nothing to
///   catch up on yet).
/// </summary>
public sealed class VpnStageDisplay(TimeProvider? time = null)
{
    /// <summary>The shortest time each stage stays on screen while catching up.</summary>
    public static readonly TimeSpan MinimumDwell = TimeSpan.FromMilliseconds(700);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private VpnPhaseStatus _shown = new(VpnPhase.Off);
    private DateTimeOffset _shownAt = DateTimeOffset.MinValue;
    private bool _drawn;

    /// <summary>The stage on screen.</summary>
    public VpnPhaseStatus Shown
    {
        get
        {
            lock (_gate)
            {
                return _shown;
            }
        }
    }

    /// <summary>When the next queued stage is due; null when the chip has caught up.</summary>
    public TimeSpan? NextStepIn { get; private set; }

    /// <summary>
    /// The chip to draw now for the coordinator's state and stage, stepping at most one stage
    /// forward per <see cref="MinimumDwell"/>.
    /// </summary>
    public VpnIndicator Update(VpnConnectionState state, VpnPhaseStatus phase)
    {
        lock (_gate)
        {
            var target = Target(state, phase);
            var now = _time.GetUtcNow();
            if (!_drawn || ShowsAtOnce(_shown, target))
            {
                Show(target, now);
            }
            else if (Rank(target.Phase) > Rank(_shown.Phase) && now - _shownAt >= MinimumDwell)
            {
                var next = (VpnPhase)NextRank(_shown.Phase);
                Show(next == target.Phase ? target : target with { Phase = next, FailedAt = VpnPhase.Off, Reason = null }, now);
            }

            if (Rank(target.Phase) > Rank(_shown.Phase))
            {
                var wait = MinimumDwell - (now - _shownAt);
                NextStepIn = wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
            }
            else
            {
                NextStepIn = null;
            }
            _drawn = true;
            return Draw(state, _shown);
        }
    }

    private void Show(VpnPhaseStatus status, DateTimeOffset now)
    {
        if (status != _shown)
        {
            _shown = status;
            _shownAt = now;
        }
    }

    /// <summary>The stage the chip is heading for. Connected only for a connected state.</summary>
    private static VpnPhaseStatus Target(VpnConnectionState state, VpnPhaseStatus phase) => state switch
    {
        VpnConnectionState.Connected => new VpnPhaseStatus(VpnPhase.Connected),
        _ when phase.Phase == VpnPhase.Connected => phase with { Phase = VpnPhase.VerifyingTraffic },
        _ => phase,
    };

    private static bool ShowsAtOnce(VpnPhaseStatus shown, VpnPhaseStatus target) =>
        target.Phase is VpnPhase.Off or VpnPhase.Failed
        || shown.Phase == VpnPhase.Failed
        || (shown.Phase != VpnPhase.Off && !string.Equals(shown.ExitDevice, target.ExitDevice, StringComparison.Ordinal))
        || Rank(target.Phase) <= Rank(shown.Phase);

    private static VpnIndicator Draw(VpnConnectionState state, VpnPhaseStatus shown) => shown.Phase switch
    {
        VpnPhase.Connected when state == VpnConnectionState.Connected => VpnIndicator.Connected,
        VpnPhase.Off => VpnIndicator.From(state == VpnConnectionState.Off ? VpnConnectionState.Off : VpnConnectionState.Reconnecting),
        VpnPhase.Connected => VpnIndicator.From(VpnConnectionState.Reconnecting, shown with { Phase = VpnPhase.VerifyingTraffic }),
        _ => VpnIndicator.From(VpnConnectionState.Reconnecting, shown),
    };

    private static int Rank(VpnPhase phase) => phase switch
    {
        VpnPhase.Off => 0,
        VpnPhase.Failed => 0,
        _ => (int)phase,
    };

    private static int NextRank(VpnPhase phase) => phase is VpnPhase.Off or VpnPhase.Failed
        ? (int)VpnPhase.LoadingConfig
        : (int)phase + 1;
}
