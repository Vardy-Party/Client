using VardyParty.Kernel;

namespace VardyParty.Presentation;

/// <summary>
/// What the host page must do after one stream-resolution outcome:
/// whether the shell selection (picked game) is released, and which error —
/// if any — goes on the homepage banner.
/// </summary>
/// <param name="ClearSelection">
/// Release <c>HomeShellViewModel</c>/<c>SelectionState</c> so a repeat click
/// on the same card starts a fresh resolution instead of being swallowed by
/// the "already running for this game" guard.
/// </param>
/// <param name="ErrorMessage">Banner copy, or null when nothing to surface.</param>
public sealed record StreamResolutionOutcomePlan(bool ClearSelection, string? ErrorMessage);

/// <summary>
/// Shared outcome handling for the stream-resolution host pages
/// (LinuxHomePage and the MAUI head's HomeHostPage). Field failure this
/// codifies: the no-working-streams outcome left the picked game latched as
/// the shell selection and surfaced nothing, so the card looked dead — the
/// same-game guard ate every re-click until an app restart. EVERY terminal
/// outcome now maps to an explicit plan; failure outcomes always release the
/// selection and always say something.
/// </summary>
public static class StreamResolutionOutcomeUx
{
    /// <summary>Banner for the no-healthy-streams dead end.</summary>
    public const string NoHealthyStreamsMessage =
        "No healthy streams found — try again or pick another game";

    /// <summary>
    /// Banner when the orchestrator refused to start because the previous
    /// resolution session hadn't released yet (see
    /// <c>StreamResolutionOutcome.StartRefused</c>). Without this the click
    /// was a complete no-op — no overlay, no banner, nothing.
    /// </summary>
    public const string ResolverBusyMessage =
        "Still finishing the previous stream search — try again in a moment";

    /// <summary>Banner when LocalService is not running or unreachable on the LAN.</summary>
    public const string LocalServiceUnavailableMessage =
        "Local service unavailable. Ensure VardyParty Local Service is running on your LAN.";

    /// <summary>Banner when LocalService is up but had not answered when the search ended.</summary>
    public const string LocalServiceSlowMessage =
        "The local service has not answered yet. It may still be looking; try again in a moment.";

    /// <summary>Answer to a pick made while the local service is known to be unavailable.</summary>
    public const string PickRefusedMessage =
        "Can't search for streams while the local service is unavailable.";

    /// <summary>
    /// The line for a refused pick: what cannot happen, then the warning's own reason, without saying
    /// "local service unavailable" a second time.
    /// </summary>
    public static string PickRefused(string warning)
    {
        const string Opening = "Local service unavailable.";
        var reason = warning.StartsWith(Opening, StringComparison.Ordinal) ? warning[Opening.Length..].Trim() : warning.Trim();
        return reason.Length == 0 ? PickRefusedMessage : $"{PickRefusedMessage} {reason}";
    }

    /// <summary>
    /// Whether the error line is about the local service being away, so it is taken down as soon as the service
    /// is found again (Client#294).
    /// </summary>
    public static bool ClearsWhenLocalServiceIsBack(string? serviceError) =>
        serviceError == LocalServiceUnavailableMessage
        || serviceError?.StartsWith(PickRefusedMessage, StringComparison.Ordinal) == true;

    /// <summary>
    /// Whether a change of the local-service warning takes the error line down: the service is back, or the
    /// warning now gives a reason that the "is it running?" line would hide (Client#365).
    /// </summary>
    public static bool ClearsOnWarning(string? serviceError, string? warning) =>
        warning is null
            ? ClearsWhenLocalServiceIsBack(serviceError)
            : serviceError == LocalServiceUnavailableMessage && warning != LocalServiceUnavailableMessage;

    /// <summary>Banner when Use VPN is on but LocalService has no live exit yet (the service itself is fine).</summary>
    public const string VpnNoExitMessage =
        VpnRefusalText.ExitOfflineText;

    /// <summary>Banner when the video engine cannot run (the player result normally carries its own detail).</summary>
    public const string PlayerUnavailableMessage =
        "Video player unavailable on this computer. Restart the app, or reinstall it if this keeps happening.";

    /// <summary>Fallback when playback failed without its own message.</summary>
    public const string StreamUnavailableMessage = "Stream unavailable";

    /// <summary>Plan for a normally-delivered outcome (no exception thrown).</summary>
    public static StreamResolutionOutcomePlan Plan(StreamResolutionOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        if (outcome.UserClosed)
        {
            return new StreamResolutionOutcomePlan(ClearSelection: true, ErrorMessage: null);
        }

        if (!string.IsNullOrWhiteSpace(outcome.RemoteComputeError))
        {
            return new StreamResolutionOutcomePlan(ClearSelection: true, outcome.RemoteComputeError);
        }

        if (outcome.PlayerUnavailable)
        {
            var detail = outcome.PlaybackResult?.Message;
            return new StreamResolutionOutcomePlan(
                ClearSelection: true,
                string.IsNullOrWhiteSpace(detail) ? PlayerUnavailableMessage : detail);
        }

        if (outcome.VpnRefused)
        {
            return new StreamResolutionOutcomePlan(
                ClearSelection: true,
                string.IsNullOrWhiteSpace(outcome.VpnRefusalText) ? VpnNoExitMessage : outcome.VpnRefusalText);
        }

        if (outcome.LocalServiceUnavailable)
        {
            // Client#365: a refused service is running, so "ensure it is running" would mislead.
            return new StreamResolutionOutcomePlan(
                ClearSelection: true,
                string.IsNullOrWhiteSpace(outcome.LocalServiceRefusal)
                    ? LocalServiceUnavailableMessage
                    : PickRefused(outcome.LocalServiceRefusal));
        }

        if (outcome.LocalServiceSlow)
        {
            return new StreamResolutionOutcomePlan(ClearSelection: true, LocalServiceSlowMessage);
        }

        if (outcome.NoWorkingStreams)
        {
            return new StreamResolutionOutcomePlan(ClearSelection: true, NoHealthyStreamsMessage);
        }

        if (outcome.StartRefused)
        {
            return new StreamResolutionOutcomePlan(ClearSelection: true, ResolverBusyMessage);
        }

        if (outcome.PlaybackResult is { Success: false } failed)
        {
            var message = string.IsNullOrWhiteSpace(failed.Message)
                ? StreamUnavailableMessage
                : failed.Message;
            return new StreamResolutionOutcomePlan(ClearSelection: true, message);
        }

        // Natural end of a successful session: the resume-after-player
        // decision (HomePlaybackIntent.DecideResumeAfterPlayer) owns the
        // selection from here.
        return new StreamResolutionOutcomePlan(ClearSelection: false, ErrorMessage: null);
    }

    /// <summary>Plan for an exception escaping the resolution flow.</summary>
    public static StreamResolutionOutcomePlan PlanException(string? exceptionMessage) =>
        new(ClearSelection: true,
            string.IsNullOrWhiteSpace(exceptionMessage) ? StreamUnavailableMessage : exceptionMessage);
}
