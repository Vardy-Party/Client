namespace VardyParty.Kernel;

/// <summary>
/// Stream-resolution rules shared by Streaming and Playback.
/// </summary>
public static class StreamCandidateRules
{
    /// <summary>Countdown pages are not playable candidates.</summary>
    public static bool ShouldSkipCountdown(bool isCountdown) => isCountdown;

    /// <summary>
    /// Cached M3U8 retry: only attach the fresh URL if it exists and differs (token/CDN rotation).
    /// </summary>
    public static bool ShouldAcceptFreshM3U8(string? failedCachedUrl, string? freshUrl)
        => !string.IsNullOrWhiteSpace(freshUrl)
           && !string.Equals(failedCachedUrl, freshUrl, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a session that failed after opening a row on a cached link may ask that row once more.
    /// Not once the session has moved to another row and this one is tried: that would reopen a
    /// channel already tried (Client#541).
    /// </summary>
    public static bool ShouldRetryCachedLink(bool sessionMovedOn, bool rowTried) => !(sessionMovedOn && rowTried);
}
