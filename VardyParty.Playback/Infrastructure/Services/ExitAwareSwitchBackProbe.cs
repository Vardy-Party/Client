using VardyParty.Kernel;
using VardyParty.Ports;

namespace VardyParty.Playback;

/// <summary>
/// Client#493: the switch-back check never asks for a link from an earlier exit. It asks for a new link
/// for the watched row first (the row's own, when it already holds one from this exit), then probes that.
/// Until there is one, the stream counts as not answering. The link is asked for on a copy of the row: the
/// probe runs off the UI thread and the switch-back may be cancelled meanwhile, so the pool row is not written.
/// </summary>
public sealed class ExitAwareSwitchBackProbe(
    ISwitchBackProbe inner,
    IStreamSwitchingService switching,
    ResolveFreshPlaybackUrlAsync resolveFresh) : ISwitchBackProbe
{
    /// <summary>What earlier probes of <paramref name="candidate"/> showed no longer counts: probe again.</summary>
    public bool IsOutdated(SwitchBackCandidate candidate) => IsFromEarlierExit(candidate);

    public async Task<SwitchBackProbeResult> ProbeAsync(SwitchBackCandidate candidate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!IsFromEarlierExit(candidate))
            return Judge(candidate, await inner.ProbeAsync(candidate, cancellationToken).ConfigureAwait(false));

        var row = SwitchBackCommands.FindRow(switching, candidate);
        if (row is null)
            return SwitchBackProbeResult.Unreachable;

        var link = row;
        var url = row.ResolvedM3U8Url;
        if (IsFromEarlierExit(row) || string.IsNullOrWhiteSpace(url))
        {
            link = CopyOf(row);
            url = await resolveFresh(link, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(url))
            return SwitchBackProbeResult.Unreachable;

        var renewed = candidate with
        {
            PlaylistUrl = url,
            RequestHeaders = link.RequestHeaders,
            Referer = link.Referer,
            ResolvedUnderVpn = link.ResolvedUnderVpn,
            ResolvedUnderExit = link.ResolvedUnderExit,
            NewLink = ReferenceEquals(link, row) ? null : link,
        };
        if (IsFromEarlierExit(renewed))
            return SwitchBackProbeResult.Unreachable;

        try
        {
            var result = await inner.ProbeAsync(renewed, cancellationToken).ConfigureAwait(false);
            return Judge(renewed, result with { Renewed = renewed });
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The new link is kept: the next check does not ask for another.
            return SwitchBackProbeResult.Unreachable with { Renewed = renewed };
        }
    }

    /// <summary>
    /// The exit can change while the probe is out. Its answer, a refusal too, is then about a link no
    /// longer to be used, and counts as no answer: the next check asks for a new link.
    /// </summary>
    private SwitchBackProbeResult Judge(SwitchBackCandidate probed, SwitchBackProbeResult result) =>
        IsFromEarlierExit(probed) ? SwitchBackProbeResult.Unreachable : result;

    private static EnrichedStream CopyOf(EnrichedStream row) => new()
    {
        Stream = row.Stream,
        Status = row.Status,
        Health = row.Health,
        ResolvedM3U8Url = row.ResolvedM3U8Url,
        ResolvedUnderVpn = row.ResolvedUnderVpn,
        ResolvedUnderExit = row.ResolvedUnderExit,
        Referer = row.Referer,
        RequestHeaders = row.RequestHeaders,
        RewrittenSegments = row.RewrittenSegments,
    };

    private bool IsFromEarlierExit(SwitchBackCandidate candidate) =>
        PlaybackUrlReusePolicy.ResolvedUnderOtherRoute(
            candidate.ResolvedUnderVpn, switching.CurrentWantsVpn, candidate.ResolvedUnderExit, switching.CurrentExit);

    private bool IsFromEarlierExit(EnrichedStream row) =>
        PlaybackUrlReusePolicy.ResolvedUnderOtherRoute(row, switching.CurrentWantsVpn, switching.CurrentExit);
}
