namespace VardyParty.Playback;

/// <summary>
/// How a playback error should be handled. The rule: retry the stream that is
/// playing before switching away from it. Only a confirmed-dead stream switches
/// at once.
/// </summary>
public enum PlaybackErrorKind
{
    /// <summary>
    /// A buffer stall, a segment timeout or 404, a stale playlist, a health decline.
    /// First reload the same URL, then get a fresh <c>/play</c> for the same stream.
    /// </summary>
    Transient,

    /// <summary>
    /// The token was rejected: 401/403/442. Reloading the same URL cannot help, so go
    /// straight to a fresh <c>/play</c>. A playlist body that is not HLS
    /// ("Input does not start with the #EXTM3U header", parsing manifest
    /// malformed) is the same: the bytes are not a playlist, so reload is waste.
    /// A 504 gateway page that mentions #EXTM3U is <see cref="CdnUnreachable"/>
    /// (status checked first).
    /// </summary>
    TokenOrPlaylistInvalid,

    /// <summary>
    /// The stream is gone: playlist 404/410, no m3u8, decoy, the CDN host name
    /// does not resolve, or the format is unsupported. Switch now.
    /// </summary>
    ConfirmedDead,

    /// <summary>
    /// The CDN could not be reached: connection refused, connect or socket
    /// timeout, reset, TLS handshake. Retried like <see cref="Transient"/>; when
    /// the budget runs out the session moves on WITHOUT reporting or removing
    /// the row (<see cref="VardyParty.Kernel.CdnReachabilityPolicy"/>). Never dead.
    /// </summary>
    CdnUnreachable
}

/// <summary>The next step of a same-stream retry.</summary>
public enum SameStreamRetryStep
{
    /// <summary>Re-attach the current URL. The engine reloads the playlist.</summary>
    ReloadPlaylist,

    /// <summary>Resolve a fresh M3U8 for the same pool row and attach it.</summary>
    FreshResolve
}

public static partial class PlaybackPolicy
{
    /// <summary>
    /// How many same-stream retries an established stream gets before the session
    /// switches away. Attempt 1 reloads (for transient errors) and attempts 2-3
    /// fetch a fresh <c>/play</c>.
    /// </summary>
    public const int MaxSameStreamRetries = 3;

    /// <summary>
    /// Shared mid-play hold for every platform (Android ExoPlayer <c>Open</c>,
    /// Windows AMS <c>DownloadRequested</c>, Linux loopback proxy). If the next
    /// retry delay would exceed this budget, give up as
    /// <see cref="PlaybackErrorKind.CdnUnreachable"/> so the session can switch
    /// and option 2 can return later. Never serve a stale last-good playlist.
    /// 2s is short enough to avoid ExoPlayer <c>PlaylistStuckException</c>
    /// (TV 257 at 20:20:21: two 3–4s 503s stalled the picture for ~8s) and is
    /// well under the Windows AMS deferral deadline
    /// (<see cref="WindowsPlaylistDeferralBudget"/>).
    /// </summary>
    public static readonly TimeSpan PlaylistReloadHoldBudget = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Windows Adaptive Media Source must finish a <c>DownloadRequested</c>
    /// deferral within this engine deadline or AMS may abandon the request.
    /// Mid-play retries use <see cref="PlaylistReloadHoldBudget"/>, which is
    /// shorter, so give-up always completes the deferral in time.
    /// </summary>
    public static readonly TimeSpan WindowsPlaylistDeferralBudget = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Wall-clock budget for mid-play same-URL retries in one playback session.
    /// Three 503s of 3–4s cover about 12s; after this the row is kept as
    /// CDN-unreachable and the session switches (option 2 may switch back).
    /// </summary>
    public static readonly TimeSpan PlaylistReloadGiveUpBudget = TimeSpan.FromSeconds(12);

    /// <summary>Option 2 playlist-only re-probes: 5s, 15s, then 30s / 60s / 120s backoff.</summary>
    public static readonly TimeSpan[] SwitchBackProbeSchedule =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(120)
    ];

    /// <summary>
    /// Minimum time on the backup before auto-returning to a recovered user-chosen
    /// stream that is not clearly higher resolution (flap guard).
    /// </summary>
    public static readonly TimeSpan SwitchBackMinBackupDwell = TimeSpan.FromSeconds(30);

    public static bool IsUserNavigationReason(string? reason) =>
        reason is not null
        && (reason.Equals("User next", StringComparison.Ordinal)
            || reason.Equals("User previous", StringComparison.Ordinal)
            || reason.StartsWith("User ", StringComparison.Ordinal));

    /// <summary>
    /// Extra fresh <c>/play</c> attempts when a scrape returns no URL for a stream
    /// that was already playing. A wedd/premium page often emits an unsigned
    /// playlist first (rejected: no video bytes) and a signed one on the next
    /// scrape. 1 Nov 2026: Liveverse was removed after two such rejects.
    /// </summary>
    public const int EmptyFreshPlayExtraAttempts = 2;

    /// <summary>A health decline gets one reload before the stream is declined.</summary>
    public const int MaxHealthDeclineRetries = 1;

    /// <summary>
    /// The retry budget refills after this long without an error. Tokens that
    /// expire every couple of minutes then get a fresh <c>/play</c> each time,
    /// instead of the stream being dropped after the third expiry.
    /// </summary>
    public static readonly TimeSpan SameStreamRetryWindow = TimeSpan.FromSeconds(90);

    private static readonly string[] ConfirmedDeadMarkers =
    [
        "no m3u8",
        "decoy",
        // Windows MediaPlayerError.SourceNotSupported / AdaptiveMediaSource
        // "Unsupported…" statuses — before token/CDN so format death switches now.
        "source not supported",
        "not supported",
        "unsupported",
        "decoder init",
        "mediacodecvideodecoderexception"
    ];

    private static readonly string[] TokenMarkers =
    [
        "401",
        "403",
        "442",
        "forbidden",
        "unauthorized",
        "invalid http content type"
    ];

    private static readonly string[] PlaylistContextMarkers =
    [
        "m3u8",
        "playlist",
        "manifest"
    ];

    /// <summary>
    /// Classifies an engine error message. Hosts must put the cause chain in
    /// the message (Android "Source error" alone carries nothing). An unknown
    /// message counts as <see cref="PlaybackErrorKind.Transient"/>, so the
    /// stream is retried and not dropped.
    /// </summary>
    public static PlaybackErrorKind ClassifyPlaybackError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return PlaybackErrorKind.Transient;

        // Our own CDN-unreachable verdict (KeepCdnUnreachableAndMoveOn, a Windows
        // network failure with no dead/auth status): already classified by status.
        if (message.StartsWith(VardyParty.Kernel.PlaybackCloseReasons.CdnUnreachable, StringComparison.Ordinal))
            return PlaybackErrorKind.CdnUnreachable;

        // The adaptive source never built inside its budget: the host could not be reached
        // in time. Never dead, never reported (docs/STREAM_PLAYBACK_RULES.md), whatever
        // else the message happens to mention.
        if (IsManifestCreationTimeout(message))
            return PlaybackErrorKind.CdnUnreachable;

        var text = message.ToLowerInvariant();

        // A playlist that is 404/410 is gone. A segment 404 is often a transient
        // CDN edge miss, so it stays Transient and the fresh /play decides.
        if ((ContainsStatus(text, "404") || ContainsStatus(text, "410"))
            && PlaylistContextMarkers.Any(text.Contains))
        {
            return PlaybackErrorKind.ConfirmedDead;
        }

        // DNS failure stays dead (a retired or fake host); checked before the
        // connect markers so "network connection failed ... unable to resolve
        // host" is dead, not CDN unreachable.
        if (VardyParty.Kernel.CdnReachabilityPolicy.MentionsHostNotResolved(text))
            return PlaybackErrorKind.ConfirmedDead;

        // Auth before "source not supported": Windows often stamps SourceNotSupported
        // for HTTP 403 (0x80190193 Forbidden) — that is a token reject, not format death.
        foreach (var marker in TokenMarkers)
        {
            if (marker.All(char.IsDigit) ? ContainsStatus(text, marker) : text.Contains(marker, StringComparison.Ordinal))
                return PlaybackErrorKind.TokenOrPlaylistInvalid;
        }

        foreach (var marker in ConfirmedDeadMarkers)
        {
            if (text.Contains(marker, StringComparison.Ordinal))
                return PlaybackErrorKind.ConfirmedDead;
        }

        // Could not reach the CDN: never dead (connect refused / timed out,
        // reset, TLS; Media3 2001/2002 network connection failed / timeout).
        // A 5xx playlist body is the same kind of miss: the 1 Nov 2026 TV black
        // screen was a 504 gateway page parsed as "not #EXTM3U", then a 13s
        // /play of a URL that was still good.
        if (VardyParty.Kernel.CdnReachabilityPolicy.MentionsConnectFailure(text)
            || text.Contains("network connection failed", StringComparison.Ordinal)
            || text.Contains("network connection timeout", StringComparison.Ordinal)
            || ContainsStatus(text, "500")
            || ContainsStatus(text, "502")
            || ContainsStatus(text, "503")
            || ContainsStatus(text, "504")
            || IsStuckLivePlaylistFailure(message))
        {
            return PlaybackErrorKind.CdnUnreachable;
        }

        // Non-HLS body (gateway HTML, empty, wrong content-type bytes). Reloading
        // the same URL only prolongs a black screen; one fresh /play then move on.
        if (IsMalformedPlaylistBody(text))
            return PlaybackErrorKind.TokenOrPlaylistInvalid;

        return PlaybackErrorKind.Transient;
    }

    /// <summary>
    /// ExoPlayer/Media3 got bytes that are not an HLS playlist (no <c>#EXTM3U</c>).
    /// </summary>
    public static bool IsMalformedPlaylistBody(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;
        var text = message.ToLowerInvariant();
        return text.Contains("#extm3u", StringComparison.Ordinal)
               || text.Contains("parsing manifest malformed", StringComparison.Ordinal)
               || text.Contains("contentismalformed", StringComparison.Ordinal)
               || IsManifestParseFailure(message);
    }

    /// <summary>
    /// Windows <c>AdaptiveMediaSource</c> could not build a source from the manifest
    /// ("Adaptive source failed: ManifestParseFailure"): a variant or audio playlist
    /// came back as a non-playlist body (a 401 JSON, an HTML page). Attaching the same
    /// URL again cannot change that, so it is treated like a malformed playlist body:
    /// one fresh <c>/play</c>, never a reload, and a fresh URL identical to the one
    /// that just failed is not attached (<see cref="ShouldAcceptFreshAfterStartFailure"/>).
    /// </summary>
    public static bool IsManifestParseFailure(string? message)
        => !string.IsNullOrWhiteSpace(message)
           && message.Contains("ManifestParseFailure", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The adaptive source did not build, either because a playlist was not a playlist
    /// (<see cref="IsManifestParseFailure"/>, malformed body) or because it did not build in
    /// time (<see cref="IsManifestCreationTimeout"/>, CDN unreachable, never dead). The
    /// two are classified differently: only the parse failure is a malformed playlist body.
    /// </summary>
    public static bool IsManifestCreationFailure(string? message)
        => IsManifestParseFailure(message) || IsManifestCreationTimeout(message);

    /// <summary>Marker the Windows adapter puts in the start error when the source did not build in time.</summary>
    public const string ManifestCreationTimedOutMarker = "ManifestCreationTimedOut";

    /// <summary>
    /// How long building the engine's source (master fetch, cookie seeding, variant and audio
    /// playlists) may take before the attach fails. Shorter than the 20s Windows start failsafe
    /// so a host the machine cannot reach directly never holds the switch pipeline.
    /// </summary>
    public static readonly TimeSpan AdaptiveSourceCreateTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Budget when another stream is already playing (a Next, Previous or chip pick): the old
    /// picture stays up while the create runs, so a host that cannot be built should fail fast
    /// instead of leaving the viewer pressing a button that seems dead. The first attach keeps
    /// the longer <see cref="AdaptiveSourceCreateTimeout"/>.
    /// </summary>
    public static readonly TimeSpan AdaptiveSourceSwitchCreateTimeout = TimeSpan.FromSeconds(8);

    public static TimeSpan AdaptiveSourceBudget(bool anotherStreamIsPlaying)
        => anotherStreamIsPlaying ? AdaptiveSourceSwitchCreateTimeout : AdaptiveSourceCreateTimeout;

    /// <summary>
    /// The source did not build inside its budget (<see cref="AdaptiveSourceBudget"/>). It is
    /// classified <see cref="PlaybackErrorKind.CdnUnreachable"/>: never dead, never reported. A
    /// fresh <c>/play</c> names the same unreachable host, so there is no same-stream retry
    /// and no fresh <c>/play</c> on a first attach either. A switch goes back to the playing
    /// stream at once and keeps the target; a first attach keeps the row and moves on.
    /// </summary>
    public static bool IsManifestCreationTimeout(string? message)
        => !string.IsNullOrWhiteSpace(message)
           && message.Contains(ManifestCreationTimedOutMarker, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A fresh <c>/play</c> after a manifest-creation failure is only worth attaching
    /// when it names a different URL; the same URL fails the same way (and costs the
    /// player another start, plus the switch target's turn).
    /// </summary>
    public static bool ShouldAcceptFreshAfterStartFailure(string? failedUrl, string? freshUrl)
        => !string.IsNullOrWhiteSpace(freshUrl)
           && !string.Equals(failedUrl?.Trim(), freshUrl.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether an established stream gets another same-stream attempt.
    /// <paramref name="retriesUsed"/> is how many have run in the current window.
    /// </summary>
    public static bool ShouldRetrySameStream(PlaybackErrorKind kind, int retriesUsed)
        => kind != PlaybackErrorKind.ConfirmedDead && retriesUsed < MaxSameStreamRetries;

    /// <summary>
    /// Attempt 1 of a transient or CDN-unreachable error reloads the same URL.
    /// Any later attempt, or any token or playlist error, fetches a fresh <c>/play</c>.
    /// </summary>
    public static SameStreamRetryStep NextSameStreamRetryStep(PlaybackErrorKind kind, int attempt)
        => kind is PlaybackErrorKind.Transient or PlaybackErrorKind.CdnUnreachable && attempt <= 1
            ? SameStreamRetryStep.ReloadPlaylist
            : SameStreamRetryStep.FreshResolve;

    /// <summary>
    /// The wait before a same-stream fresh <c>/play</c>: 0s for attempt 1, then
    /// 1s, then 3s. This keeps a flapping CDN from being hammered.
    /// </summary>
    public static TimeSpan SameStreamRetryBackoff(int attempt) => attempt switch
    {
        <= 1 => TimeSpan.Zero,
        2 => TimeSpan.FromSeconds(1),
        _ => TimeSpan.FromSeconds(3)
    };

    /// <summary>
    /// Whether the retry budget refills, because the last retry was long enough ago.
    /// </summary>
    public static bool ShouldResetSameStreamRetries(DateTimeOffset? lastRetryAt, DateTimeOffset now)
        => lastRetryAt is null || now - lastRetryAt.Value >= SameStreamRetryWindow;

    /// <summary>
    /// A stream that has not started gets one fresh <c>/play</c> before it is
    /// dropped. A failed cached URL always gets one (the original rule). A fresh
    /// URL gets one too, unless the error already proves the stream is dead.
    /// </summary>
    public static bool ShouldRetryFreshOnStartError(PlaybackSessionSnapshot snapshot, PlaybackErrorKind kind)
        => ShouldRetryFreshResolve(snapshot)
           || (!snapshot.CacheRetryUsed
               && !snapshot.HasEstablishedPlayback
               && kind != PlaybackErrorKind.ConfirmedDead);

    /// <summary>
    /// Builds the message an engine Error carries: the message, the error-code
    /// name, then the cause chain. Android's "Source error" alone cannot be
    /// classified. The cause ("ParserException: Input does not start with the
    /// #EXTM3U header", an expired token) is what makes the retry work.
    /// </summary>
    public static string BuildEngineErrorMessage(string? message, int? errorCode, string? causeSummary)
    {
        var parts = new List<string>(3) { string.IsNullOrWhiteSpace(message) ? "Playback error" : message.Trim() };
        var codeName = DescribeExoErrorCode(errorCode);
        if (codeName != null)
            parts.Add($"[{codeName}]");
        if (!string.IsNullOrWhiteSpace(causeSummary))
            parts.Add(causeSummary.Trim());
        return string.Join(' ', parts);
    }

    /// <summary>
    /// After a mid-play playlist give-up classified as CDN-unreachable, the
    /// player may keep playing the live buffer (~<see cref="DesiredLiveOffsetSeconds"/>)
    /// and then surface a parse error ("not #EXTM3U") when the buffer runs out —
    /// often because Media3 retried the open and read an empty body. Prefer the
    /// give-up wording so <see cref="ClassifyPlaybackError"/> stays
    /// <see cref="PlaybackErrorKind.CdnUnreachable"/> and the row is kept for a recheck,
    /// not marked tried+failed.
    /// </summary>
    public static string ResolvePlayerErrorAfterPlaylistGiveUp(string builtMessage, PlaylistReloadSession? session)
    {
        if (session?.LastGiveUpKind == PlaybackErrorKind.CdnUnreachable
            && !string.IsNullOrWhiteSpace(session.LastGiveUpMessage)
            && ClassifyPlaybackError(builtMessage) == PlaybackErrorKind.TokenOrPlaylistInvalid)
        {
            return session.LastGiveUpMessage!;
        }

        return builtMessage;
    }

    /// <summary>
    /// Media3 <c>PlaybackException</c> error-code names (the stable public
    /// constants). Unknown codes return null.
    /// </summary>
    public static string? DescribeExoErrorCode(int? errorCode) => errorCode switch
    {
        1002 => "behind live window",
        1003 => "timeout",
        2000 => "io unspecified",
        2001 => "network connection failed",
        2002 => "network connection timeout",
        2003 => "invalid http content type",
        2004 => "bad http status",
        2005 => "file not found",
        3001 => "parsing container malformed",
        3002 => "parsing manifest malformed",
        3003 => "parsing container unsupported",
        3004 => "parsing manifest unsupported",
        4001 => "decoder init failed",
        4002 => "decoder query failed",
        4003 => "decoding failed",
        4004 => "decoding format exceeds capabilities",
        4005 => "decoding format unsupported",
        _ => null
    };

    private static bool ContainsStatus(string text, string code)
    {
        var index = text.IndexOf(code, StringComparison.Ordinal);
        while (index >= 0)
        {
            var before = index == 0 || !char.IsDigit(text[index - 1]);
            var afterIndex = index + code.Length;
            var after = afterIndex >= text.Length || !char.IsDigit(text[afterIndex]);
            if (before && after)
                return true;
            index = text.IndexOf(code, index + 1, StringComparison.Ordinal);
        }

        return false;
    }
}