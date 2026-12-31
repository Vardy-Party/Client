using VardyParty.Kernel;
using VardyParty.Ports;

namespace VardyParty.Playback;

/// <summary>
/// Client#493: the switch-back check never asks for a link from an earlier exit. It asks for a new link
/// for the watched row first (the row's own, when it already holds one from this exit), then probes that.
/// Until there is one, the stream counts as not answering.
/// </summary>
public sealed class ExitAwareSwitchBackProbe(
    ISwitchBackProbe inner,
    IStreamSwitchingService switching,
    ResolveFreshPlaybackUrlAsync resolveFresh) : ISwitchBackProbe
{
    public async Task<SwitchBackProbeResult> ProbeAsync(SwitchBackCandidate candidate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!IsFromEarlierExit(candidate))
            return await inner.ProbeAsync(candidate, cancellationToken).ConfigureAwait(false);

        var row = SwitchBackCommands.FindRow(switching, candidate);
        if (row is null)
            return SwitchBackProbeResult.Unreachable;

        var url = IsFromEarlierExit(row) || string.IsNullOrWhiteSpace(row.ResolvedM3U8Url)
            ? await resolveFresh(row, cancellationToken).ConfigureAwait(false)
            : row.ResolvedM3U8Url;
        if (string.IsNullOrWhiteSpace(url))
            return SwitchBackProbeResult.Unreachable;

        var renewed = candidate with
        {
            PlaylistUrl = url,
            RequestHeaders = row.RequestHeaders,
            Referer = row.Referer,
            ResolvedUnderVpn = row.ResolvedUnderVpn,
            ResolvedUnderExit = row.ResolvedUnderExit,
        };
        if (IsFromEarlierExit(renewed))
            return SwitchBackProbeResult.Unreachable;

        try
        {
            var result = await inner.ProbeAsync(renewed, cancellationToken).ConfigureAwait(false);
            return result with { Renewed = renewed };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The new link is kept: the next check does not ask for another.
            return SwitchBackProbeResult.Unreachable with { Renewed = renewed };
        }
    }

    private bool IsFromEarlierExit(SwitchBackCandidate candidate) =>
        PlaybackUrlReusePolicy.ResolvedUnderOtherRoute(
            candidate.ResolvedUnderVpn, switching.CurrentWantsVpn, candidate.ResolvedUnderExit, switching.CurrentExit);

    private bool IsFromEarlierExit(EnrichedStream row) =>
        PlaybackUrlReusePolicy.ResolvedUnderOtherRoute(row, switching.CurrentWantsVpn, switching.CurrentExit);
}
