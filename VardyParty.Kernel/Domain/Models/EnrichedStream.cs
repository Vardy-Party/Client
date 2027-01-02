namespace VardyParty.Kernel;

/// <summary>
/// Represents a stream that has been enriched with m3u8 resolution and metadata
/// </summary>
public class EnrichedStream
{
    /// <summary>
    /// The original stream from the API
    /// </summary>
    public required Stream Stream { get; set; }

    /// <summary>
    /// Current resolution status of the m3u8 URL
    /// </summary>
    public StreamResolutionStatus Status { get; set; } = StreamResolutionStatus.Pending;

    /// <summary>
    /// The resolved m3u8 URL (after calling GetM3U8UrlAsync on the API)
    /// Null until successfully resolved
    /// </summary>
    public string? ResolvedM3U8Url { get; set; }

    /// <summary>
    /// True when <see cref="ResolvedM3U8Url"/> was set for playback (fresh <c>/play</c>
    /// or warm take) and has not been handed to a player yet. Find-phase probe URLs
    /// leave this false so known single-use rows still re-resolve on attach.
    /// </summary>
    public bool UnusedResolvedUrl { get; set; }

    /// <summary>
    /// The VPN route <see cref="ResolvedM3U8Url"/> was minted under (<c>true</c> through the
    /// VPN, <c>false</c> direct). <c>null</c> when unknown (a URL set from a bare string, or
    /// a row not resolved through LocalService): <see cref="PlaybackUrlReusePolicy.PlanSwitch"/>
    /// does not gate those. The URL and its segment tokens can be bound to the exit IP, so a
    /// known route that differs from the current one means the URL is not reused.
    /// </summary>
    public bool? ResolvedUnderVpn { get; set; }

    /// <summary><c>LocalServiceConnection.ExitGeneration</c> when the URL was asked for; null when unknown.</summary>
    public int? ResolvedUnderExit { get; set; }

    public string? Referer { get; set; }

    /// <summary>
    /// HTTP headers captured by Playwright when the m3u8 playlist was requested in-browser.
    /// </summary>
    public Dictionary<string, string>? RequestHeaders { get; set; }

    /// <summary>
    /// Absolute media URLs captured by LocalService <c>/mp</c> (KDNS / <c>_s2=</c>).
    /// Playlist-relative decoy lines are not playable from HttpClient or LibVLC.
    /// </summary>
    public IReadOnlyList<string>? RewrittenSegments { get; set; }

    /// <summary>
    /// Stream health and metadata extracted from the m3u8 manifest
    /// Populated after m3u8 is resolved and tested
    /// </summary>
    public StreamHealth? Health { get; set; }

    /// <summary>
    /// Protocol CLI-RB-01 (VAR-6): set when this stream was found healthy with Use VPN on and
    /// this device's VPN-off history says its host failed without the VPN. Hosts show it as a
    /// route badge and the "VPN made this stream playable" video-info line, only while VPN is on.
    /// </summary>
    public bool VpnMadePlayable { get; set; }

    /// <summary>
    /// Error message if resolution or testing failed
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Why a <see cref="StreamResolutionStatus.Deferred"/> row was deferred. A
    /// CDN-unreachable row is rechecked after a back-off (2 min, 5 min, then
    /// every 10 min) while the game is live; a local-service row is re-queued
    /// within seconds.
    /// </summary>
    public StreamDeferReason DeferReason { get; set; }

    /// <summary>
    /// The request for this deferred row was never answered (timeout, connection failure, no
    /// endpoint), so the row does not count as "tested".
    /// </summary>
    public bool RequestUnanswered { get; set; }

    /// <summary>
    /// The row's search ran its whole time limit while LocalService reported it: deferred as slow and
    /// not queued again by this search.
    /// </summary>
    public bool SearchRanOut { get; set; }

    /// <summary>
    /// The deferred row's request timed out on a local service that is up and may still be
    /// working on it: slow, not unavailable.
    /// </summary>
    public bool ServiceSlow { get; private set; }

    /// <summary>
    /// The answer the local service still had open when the <see cref="ServiceSlow"/> verdict was taken:
    /// completes once it answers. Null when nothing was open.
    /// </summary>
    public Task? OpenAnswer { get; private set; }

    /// <summary>Records the slow verdict (see <see cref="ServiceSlow"/>) with the answer open at that moment.</summary>
    public void MarkServiceSlow(Task? openAnswer)
    {
        ServiceSlow = true;
        OpenAnswer = openAnswer;
    }

    /// <summary>On a row deferred for <see cref="StreamDeferReason.VpnRefused"/>: viewer wording for LocalService's refusal.</summary>
    public string? VpnRefusalText { get; set; }

    /// <summary>
    /// True on a <see cref="StreamResolutionStatus.Failed"/> row whose page LocalService
    /// loaded cleanly and found no player and no stream chips (<c>/mp</c> reason
    /// <c>no-player</c>). Unlike a transient miss, the orchestrator does not ask that
    /// page again this session. Never set for infrastructure failures (CDN unreachable,
    /// 5xx, timeouts), which stay Deferred and keep retrying.
    /// </summary>
    public bool ConfirmedEmpty { get; private set; }

    /// <summary>Records the confirmed-empty verdict (see <see cref="ConfirmedEmpty"/>).</summary>
    public void MarkConfirmedEmpty() => ConfirmedEmpty = true;

    /// <summary>
    /// Returns the quality label shown in the player UI if metadata is available
    /// (e.g., "1080p 60fps"). Never includes bitrate.
    /// </summary>
    public string GetQualityDisplay()
    {
        if (Health?.Status == StreamHealthStatus.Healthy)
        {
            var label = Health.GetQualityLabel(includeBitrate: false);
            return string.IsNullOrEmpty(label) ? "Unknown Quality" : label;
        }

        return Status switch
        {
            StreamResolutionStatus.Pending => "Loading...",
            StreamResolutionStatus.Resolved => "Testing...",
            StreamResolutionStatus.Healthy => Health?.GetQualityLabel(includeBitrate: false) ?? "Unknown Quality",
            StreamResolutionStatus.Failed => $"Failed: {ErrorMessage}",
            StreamResolutionStatus.Deferred when DeferReason == StreamDeferReason.CdnUnreachable => CdnReachabilityPolicy.RecheckingMessage,
            StreamResolutionStatus.Deferred => "Waiting for local service...",
            _ => "Unknown"
        };
    }

    /// <summary>
    /// Returns whether this stream is ready for playback
    /// (m3u8 resolved AND health check passed)
    /// </summary>
    public bool IsReadyForPlayback => Status == StreamResolutionStatus.Healthy && !string.IsNullOrEmpty(ResolvedM3U8Url);
}

/// <summary>
/// Status of m3u8 URL resolution and health testing for a stream
/// </summary>
public enum StreamResolutionStatus
{
    /// <summary>
    /// Waiting to resolve the m3u8 URL
    /// </summary>
    Pending,

    /// <summary>
    /// M3U8 URL has been resolved but health test is pending
    /// </summary>
    Resolved,

    /// <summary>
    /// M3U8 URL resolved and health test passed
    /// </summary>
    Healthy,

    /// <summary>
    /// M3U8 resolution or health test failed
    /// </summary>
    Failed,

    /// <summary>
    /// Not resolved because of an infrastructure failure (local service
    /// unreachable, discovery miss, our own call timeout). This says nothing
    /// about the stream: it must not be reported to the health API or dropped,
    /// and the orchestrator re-queues it.
    /// </summary>
    Deferred
}
