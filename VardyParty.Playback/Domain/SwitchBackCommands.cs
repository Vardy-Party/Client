using VardyParty.Kernel;
using VardyParty.Ports;
namespace VardyParty.Playback;

/// <summary>Arms or cancels option 2 from a playback command (tested with a fake clock).</summary>
public static class SwitchBackCommands
{
    public static void Apply(
        SwitchBackSession session,
        bool enabled,
        PlaybackCommand cmd,
        SwitchBackCandidate? current,
        DateTimeOffset now,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (!enabled)
            return;

        if (PlaybackPolicy.IsUserNavigationReason(cmd.Reason) || cmd.SwitchPoolToPrevious)
        {
            if (!session.IsArmed)
                return;
            var why = cmd.Reason ?? "user navigation";
            session.Cancel(why);
            log?.Invoke($"[switch-back] cancelled ({why})");
            return;
        }

        if (!cmd.SwitchPoolToNext || current is null)
            return;

        if (!IsCdnUnreachableMoveOn(cmd.Reason))
            return;

        session.Arm(current, now);
        log?.Invoke($"[switch-back] watching row=\"{current.RowName ?? "(unknown)"}\" after CDN unreachable");
    }

    public static bool IsCdnUnreachableMoveOn(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return false;
        if (reason.StartsWith(PlaybackCloseReasons.CdnUnreachable, StringComparison.Ordinal))
            return true;
        return PlaybackPolicy.ClassifyPlaybackError(reason) == PlaybackErrorKind.CdnUnreachable;
    }

    public static SwitchBackCandidate? FromRow(EnrichedStream? row, int? fallbackHeight = null)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.ResolvedM3U8Url))
            return null;

        var height = row.Health?.ProbedVideoHeight is > 0
            ? row.Health.ProbedVideoHeight
            : fallbackHeight is > 0 ? fallbackHeight : null;

        return new SwitchBackCandidate(
            PlaylistUrl: row.ResolvedM3U8Url,
            RowName: PlaylistReloadRowName.ForRow(row),
            IdentityKey: row.Stream?.Url,
            LastHeight: height,
            RequestHeaders: row.RequestHeaders,
            Referer: row.Referer,
            ResolvedUnderVpn: row.ResolvedUnderVpn,
            ResolvedUnderExit: row.ResolvedUnderExit,
            CatalogKey: CatalogRowIdentity.Key(row.Stream));
    }

    /// <summary>
    /// Puts the abandoned playlist back on its pool row and switches to it. Must run
    /// on the UI thread (it drives <see cref="IStreamSwitchingService"/> and the
    /// attach); <see cref="SwitchBackRunner.Create"/> always dispatches it there.
    /// Returns false when the row is no longer in the pool. A channel that is already current again
    /// (an advance came back round to it) is left as it is: attaching its old playlist over the link
    /// it has now would replay footage.
    /// </summary>
    public static bool RestoreAndSwitchTo(IStreamSwitchingService? switching, SwitchBackCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (switching is null)
            return false;

        var row = FindRow(switching, candidate);
        if (row is null)
            return false;
        if (ReferenceEquals(row, switching.GetCurrentStream()))
            return true;

        if (candidate.NewLink is { } link)
        {
            row.RequestHeaders = link.RequestHeaders;
            row.Referer = link.Referer;
            row.RewrittenSegments = link.RewrittenSegments;
        }

        row.ResolvedM3U8Url = candidate.PlaylistUrl;
        row.ResolvedUnderVpn = candidate.ResolvedUnderVpn; // the route this URL was minted under
        row.ResolvedUnderExit = candidate.ResolvedUnderExit;
        row.UnusedResolvedUrl = true;
        return switching.SwitchToRow(row);
    }

    /// <summary>
    /// The candidate's pool row. The playlist names it; the page and chip do when it was cleared or asked for
    /// again. Never the page alone while the chip is known: another chip of it can be numbered first (Client#505).
    /// </summary>
    internal static EnrichedStream? FindRow(IStreamSwitchingService switching, SwitchBackCandidate candidate)
    {
        var rows = switching.GetHealthyStreams();
        return rows.FirstOrDefault(held =>
                   string.Equals(held.ResolvedM3U8Url, candidate.PlaylistUrl, StringComparison.OrdinalIgnoreCase))
               ?? rows.FirstOrDefault(held => IsSameCatalogRow(held, candidate));
    }

    /// <summary>
    /// The channel that was left is showing video again on a newer link: there is nothing to return to.
    /// </summary>
    internal static void NoteShowingVideo(SwitchBackSession session, EnrichedStream? row, string? url)
    {
        if (row is not null
            && session.Candidate is { } left
            && !string.Equals(url, left.PlaylistUrl, StringComparison.OrdinalIgnoreCase)
            && IsSameCatalogRow(row, left))
        {
            session.Cancel("left channel on screen again");
        }
    }

    private static bool IsSameCatalogRow(EnrichedStream row, SwitchBackCandidate candidate) =>
        candidate.CatalogKey is { } key
            ? string.Equals(CatalogRowIdentity.Key(row.Stream), key, StringComparison.OrdinalIgnoreCase)
            : !string.IsNullOrWhiteSpace(candidate.IdentityKey)
              && string.Equals(row.Stream?.Url, candidate.IdentityKey, StringComparison.OrdinalIgnoreCase);
}
