using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;

namespace VardyParty.Linux.Services;

/// <summary>
/// The Linux head's switch to the pool's current row after Next, Previous or a chip. Whether anything
/// is attached is <see cref="PlaybackPoolCommandActions.SwitchToCurrentAsync"/>'s decision, for a
/// reusable link too (Client#521); this only drives the switching chrome. Free of LibVLC so tests can
/// drive it.
/// </summary>
internal sealed class LinuxIndexSwitch(
    PlaybackPoolCommandActions pool,
    IStreamSwitchingService switching,
    PlaybackSessionController session,
    Action<bool> setSwitchInProgress,
    Action<Action> runWithIndexSwitchSuppressed,
    ILogger logger)
{
    private bool _showSwitchOnAttach;

    /// <summary>Called by the host before every pool attach.</summary>
    public void BeforeAttach()
    {
        if (_showSwitchOnAttach)
            setSwitchInProgress(true);
    }

    public async Task SwitchAsync()
    {
        var current = switching.GetCurrentStream();
        var plan = PlaybackUrlReusePolicy.PlanSwitch(current, DateTimeOffset.UtcNow, switching.CurrentWantsVpn, switching.CurrentExit);
        if (plan.Kind == PlaybackSwitchKind.None)
        {
            return;
        }

        if (plan.Kind == PlaybackSwitchKind.ResolveFresh)
        {
            // Make-before-break: LibVLC keeps the current stream while the one-shot
            // row re-/plays (or takes its warm URL); failure puts the index back.
            // No in-player overlay on Linux - status goes to the log.
            logger.LogInformation(
                "[LinuxVideoPlayerService] One-shot switch to {Channel} ({Reason})",
                current?.Stream?.Channel ?? "(unknown)",
                plan.Reason);
            setSwitchInProgress(true);
            try
            {
                await SwitchPoolAsync().ConfigureAwait(false);
            }
            finally
            {
                setSwitchInProgress(false);
            }
            return;
        }

        // A reusable link is attached or refused before this returns, and only an attach shows
        // the switch: a refused one leaves the stream on screen as it was.
        logger.LogInformation(
            "[LinuxVideoPlayerService] Switching to {Channel} ({Reason})",
            current?.Stream?.Channel ?? "(unknown)",
            plan.Reason);
        Task<bool> switched;
        _showSwitchOnAttach = true;
        try
        {
            switched = SwitchPoolAsync();
        }
        finally
        {
            _showSwitchOnAttach = false;
        }

        // Keep the switch showing until Ready/Error; clear at once when the session rejected it.
        if (await switched.ConfigureAwait(false) && !session.Snapshot.IsPreparing)
            setSwitchInProgress(false);
    }

    private Task<bool> SwitchPoolAsync()
        => pool.SwitchToCurrentAsync(
            force: false,
            status => logger.LogInformation("[LinuxVideoPlayerService] {Status}", status),
            runWithIndexSwitchSuppressed);
}
