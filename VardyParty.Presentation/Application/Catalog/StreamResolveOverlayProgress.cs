using VardyParty.Kernel;

namespace VardyParty.Presentation;

/// <summary>What the finding-streams overlay shows for one progress update; every host paints this.</summary>
/// <param name="Title">The heading, empty once the search has ended.</param>
/// <param name="StatusLine">Its own line under the game name; empty when there is nothing to add.</param>
/// <param name="Spinning">Checking now: the moving indicator, in place of the stopped or filling bar.</param>
public sealed record StreamResolveOverlayView(
    string Title,
    string StatusLine,
    bool Spinning,
    double Fraction,
    string CountLabel);

/// <summary>
/// Finding-streams overlay: how full the bar is, and when it must spin
/// instead of sitting at 0. Android TV's determinate <c>ProgressBar</c>
/// draws nothing at progress 0, so the first seconds of a pick look idle.
/// </summary>
public static class StreamResolveOverlayProgress
{
    /// <summary>A stopped bar: visible (Android TV draws nothing at 0) and plainly not finished.</summary>
    public const double WaitingFraction = 0.05;

    public static StreamResolveOverlayView View(StreamResolutionProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var ended = !progress.StillChecking && IsExhaustedStatus(progress.Status);
        var waiting = progress.StillChecking && progress.NextCheckInSeconds is not null;
        // Still going with nothing tested (an empty bar draws nothing on Android TV), or with every
        // known stream tested (a full bar would look finished).
        var emptyOrFull = progress is { IsResolving: true, HealthyStreams: 0 }
            && (progress.StreamsTested == 0
                || (progress.TotalStreams > 0 && progress.StreamsTested >= progress.TotalStreams));
        var spinning = !ended && !waiting
            && (progress.StillChecking || emptyOrFull || IsIndeterminate(progress.TotalStreams, ended));

        var title = ended ? string.Empty : progress.Status == "Playing..." ? "Now Playing" : "Finding streams...";
        var count = FormatCountLabel(
            progress.StreamsTested,
            progress.HealthyStreams,
            progress.TotalStreams,
            indeterminate: progress.TotalStreams <= 0 && !ended,
            progress.SameStreamPages);

        return new StreamResolveOverlayView(
            title,
            StatusLine(progress),
            spinning,
            waiting ? WaitingFraction : Fraction(progress.StreamsTested, progress.TotalStreams),
            count);
    }

    private static string StatusLine(StreamResolutionProgress progress)
    {
        // Still checking, so "try again in a minute" would tell the viewer to do the opposite.
        if (progress.StillChecking && progress.Status == StreamResolutionProgress.ServiceStartingStatus)
        {
            const string starting = "Local service is starting: its browser is still installing";
            return progress.NextCheckInSeconds is { } wait
                ? $"{starting} (checking again in {wait}s)"
                : starting;
        }

        if (progress is { StillChecking: true, NextCheckInSeconds: { } seconds })
        {
            if (progress.Status == StreamResolutionProgress.NothingYetStatus)
                return $"Nothing yet, checking again in {seconds}s";

            // The CDN recheck states its own next check.
            if (!progress.Status.Contains("next check in", StringComparison.OrdinalIgnoreCase))
                return $"{progress.Status} (checking again in {seconds}s)";
        }

        return DetailLine(progress.Status) ?? string.Empty;
    }

    public static double Fraction(int streamsTested, int totalStreams)
    {
        if (totalStreams <= 0)
            return 0;

        return Math.Clamp((double)streamsTested / totalStreams, 0, 1);
    }

    /// <summary>
    /// Spin until the resolver publishes a candidate total. Stop spinning on
    /// the no-healthy dead end so the empty bar is not mistaken for work.
    /// </summary>
    public static bool IsIndeterminate(int totalStreams, bool noHealthyFound) =>
        totalStreams <= 0 && !noHealthyFound;

    /// <summary>
    /// Orchestrator copy is "No working streams found" / "No streams found"
    /// (not "No healthy streams"). Hosts used the latter and never left spin.
    /// </summary>
    public static bool IsExhaustedStatus(string? status)
    {
        if (string.IsNullOrEmpty(status) || status == StreamResolutionProgress.NothingYetStatus)
            return false;

        return status.Contains("No working streams", StringComparison.OrdinalIgnoreCase)
            || status.Contains("No streams found", StringComparison.OrdinalIgnoreCase)
            || status.Contains("No healthy streams", StringComparison.OrdinalIgnoreCase)
            || status.Contains("Local service unavailable", StringComparison.OrdinalIgnoreCase)
            || status.Contains(PlaybackCloseReasons.LocalServiceSlow, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Hide status text that only repeats the modal title ("Finding streams" /
    /// "Searching for streams", with or without trailing ellipsis). Matchup
    /// subtitles and progress statuses stay visible.
    /// </summary>
    public static bool ShouldShowStatusSubtitle(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return false;

        var normalized = status.Trim().TrimEnd('.').Trim();
        return !string.Equals(normalized, "Searching for streams", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(normalized, "Finding streams", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The status worth its own line under the matchup. Generic searching copy
    /// is already the title, so null adds nothing.
    /// </summary>
    public static string? DetailLine(string? status) =>
        ShouldShowStatusSubtitle(status) ? status!.Trim() : null;

    /// <summary>
    /// Count line for the finding-streams modal. Before testing begins while the
    /// candidate total is unknown, "0 tested • 0 healthy" is meaningless — return
    /// empty so hosts hide the label. Once streams are being tested, display progress.
    /// </summary>
    public static string FormatCountLabel(
        int streamsTested,
        int healthyStreams,
        int totalStreams,
        bool indeterminate,
        int sameStreamPages = 0)
    {
        if (streamsTested == 0 && healthyStreams == 0 && (indeterminate || totalStreams <= 0))
            return string.Empty;

        // Pages that resolved to a stream already counted: shown, not double-counted.
        var same = sameStreamPages > 0 ? $" (+{sameStreamPages} same stream)" : string.Empty;

        if (totalStreams > 0)
            return $"{totalStreams} total • {streamsTested} tested • {healthyStreams} healthy{same}";

        return $"{streamsTested} tested • {healthyStreams} healthy{same}";
    }
}
