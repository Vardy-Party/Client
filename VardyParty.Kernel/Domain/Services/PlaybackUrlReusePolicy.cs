namespace VardyParty.Kernel;

public enum PlaybackSwitchKind
{
    /// <summary>Nothing playable on the row.</summary>
    None,

    /// <summary>Play the row's cached URL now; a failed start re-/plays once.</summary>
    AttachCached,

    /// <summary>Resolve via <c>/play</c> (or a warm pre-resolve) while the current stream keeps playing.</summary>
    ResolveFresh,
}

public readonly record struct PlaybackSwitchPlan(PlaybackSwitchKind Kind, string? Url, string Reason);

/// <summary>
/// Cached-vs-fresh m3u8 decisions shared by every player host and the orchestrator.
/// <para>
/// One-shot rows (<see cref="RequiresFreshM3u8ForPlayback"/>: soak headers or rewritten media)
/// historically re-/played on every attach. A row may reuse its cached URL when
/// <see cref="EnrichedStream.UnusedResolvedUrl"/> (just resolved for playback / warm take),
/// when LocalService <c>/mp</c> already streamed a probe-ready playlist whose token still
/// has <see cref="MinComfortableLife"/> (or <see cref="EnrichedStream.UnusedResolvedUrl"/>
/// for a first-use harvest with unreadable expiry), or when the token expiry is readable,
/// more than <see cref="MinComfortableLife"/> remains, and the row is not
/// <see cref="IsKnownSingleUse"/> (Cookie-bound FB session or a registered single-use host).
/// Unreadable FB find-phase expiry stays on the fresh path.
/// </para>
/// </summary>
public static class PlaybackUrlReusePolicy
{
    /// <summary>Token life a cached or warm URL needs to be played without a new <c>/play</c>.</summary>
    public static readonly TimeSpan MinComfortableLife = TimeSpan.FromSeconds(60);

    /// <summary>Warm URLs are refreshed this long before they stop being comfortable.</summary>
    public static readonly TimeSpan PrewarmRefreshLead = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Tokens issued for less than this (cowedd ~2 min) are kept warm only for the
    /// immediate next stream, so LocalService is not re-scraped every minute for depth 2.
    /// </summary>
    public static readonly TimeSpan LongLivedTokenLifetime = TimeSpan.FromMinutes(5);

    /// <summary>How many upcoming streams in switch order are pre-resolved.</summary>
    public const int PrewarmDepth = 2;

    /// <summary>
    /// Fetch the next token for the stream that is playing once this much life remains
    /// (<see cref="MinComfortableLife"/> plus <see cref="PrewarmRefreshLead"/>).
    /// wedd/cowedd tokens last about two minutes; waiting for the playlist to fail
    /// is the progress bar.
    /// </summary>
    public static readonly TimeSpan PlayingLinkRefreshLead = TimeSpan.FromSeconds(90);

    private static readonly object HostGate = new();
    private static string[] _singleUseHostSuffixes = [];

    /// <summary>Marks a CDN host (suffix match) whose m3u8 tokens burn on first use.</summary>
    public static void RegisterSingleUseHost(string hostSuffix)
    {
        if (string.IsNullOrWhiteSpace(hostSuffix))
            return;
        lock (HostGate)
        {
            _singleUseHostSuffixes = [.. _singleUseHostSuffixes, hostSuffix.Trim().TrimStart('.')];
        }
    }

    internal static void ResetSingleUseHostsForTests()
    {
        lock (HostGate)
        {
            _singleUseHostSuffixes = [];
        }
    }

    /// <summary>
    /// Pool row already carries soak headers / rewritten samples from find -
    /// treat as one-shot FB/V1 (or V2) and re-resolve before the player unless reusable.
    /// </summary>
    public static bool RequiresFreshM3u8ForPlayback(EnrichedStream? stream)
    {
        if (stream is null)
            return false;

        if (V2RewrittenSegment.HasProbeReady(stream.RewrittenSegments))
            return true;

        return HasPlaybackSoakHeaders(stream.RequestHeaders);
    }

    /// <summary>Cookie, Referer or Origin with a value.</summary>
    public static bool HasPlaybackSoakHeaders(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
            return false;

        foreach (var pair in headers)
        {
            if (string.IsNullOrWhiteSpace(pair.Value))
                continue;

            if (pair.Key.Equals("cookie", StringComparison.OrdinalIgnoreCase)
                || pair.Key.Equals("referer", StringComparison.OrdinalIgnoreCase)
                || pair.Key.Equals("origin", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Sources whose token is bound to one fetch or one browser session: never reuse,
    /// never pre-resolve. MP harvest rows with probe-ready rewritten segments are
    /// <em>not</em> included — LocalService already streamed those playlists to the client.
    /// </summary>
    public static bool IsKnownSingleUse(EnrichedStream? stream)
    {
        if (stream is null)
            return false;

        if (stream.RequestHeaders is { } headers
            && headers.Any(pair => pair.Key.Equals("cookie", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(pair.Value)))
        {
            return true;
        }

        return IsSingleUseHost(stream.ResolvedM3U8Url);
    }

    public static bool IsSingleUseHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        var host = uri.Host;
        foreach (var suffix in Volatile.Read(ref _singleUseHostSuffixes))
        {
            if (host.Equals(suffix, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool HasComfortableLife(string? url, DateTimeOffset now)
        => M3u8TokenExpiry.RemainingLife(url, now) is { } left && left > MinComfortableLife;

    /// <summary>
    /// True when a one-shot row's cached URL may be played straight away (with the
    /// usual one fresh retry on a failed start).
    /// </summary>
    public static bool CanReuseCached(EnrichedStream? stream, DateTimeOffset now)
    {
        if (stream?.Stream is null || string.IsNullOrWhiteSpace(stream.ResolvedM3U8Url))
            return false;

        // Fresh /play or warm take applied for this attach — do not burn a second Chromium slot.
        if (stream.UnusedResolvedUrl)
            return true;

        // /mp harvest: only reuse while the token still has comfortable life. Unreadable
        // expiry needs UnusedResolvedUrl (handled above) so stale harvests do not AttachCached forever.
        if (V2RewrittenSegment.HasProbeReady(stream.RewrittenSegments))
            return HasComfortableLife(stream.ResolvedM3U8Url, now);

        return !IsKnownSingleUse(stream) && HasComfortableLife(stream.ResolvedM3U8Url, now);
    }

    /// <summary>
    /// MP (V2) row: resolved through LocalService <c>/mp</c> (a chip of an MP page).
    /// </summary>
    public static bool IsV2Row(EnrichedStream? row)
    {
        if (row?.Stream is not { } stream)
            return false;
        return stream.RequiresV2StreamSelection
            || string.Equals(stream.Source, "mp", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stream.ResolveCatalogSource(), "mp", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Rule 12 on every switch onto an MP (V2) chip, not only the first picture (Jon,
    /// 13 Nov 2026: "i am used to v2 switching being immediate"): a chip whose probed (or
    /// harvested) link has an unreadable token expiry is played on that link straight away,
    /// with no <c>/mp</c> round trip first. A link that genuinely cannot be reused goes
    /// fresh: no link, a known single-use source, or a readable expiry without
    /// <see cref="MinComfortableLife"/> (that case is <see cref="CanReuseCached"/>'s). A
    /// failed start re-resolves once (<c>PlaybackSessionController</c>'s cached-URL retry),
    /// then Next moves on.
    /// <para>
    /// FB/V1 rows follow the same rule (Jon, 13 Nov 2026: "there is a delay switching to
    /// v1" - Windows 19:47:29 and 19:49:31, Next onto LiveStreams waited 11-12s on a fresh
    /// <c>/play</c> while its probed link sat on the row). A V1 soak token the health check
    /// already burned fails its start at once (a 403 in ~0.1s) and re-resolves once, so the
    /// worst case costs what the fresh path always cost. Still fresh: no link, a cookie-bound
    /// session, a registered single-use host (<see cref="IsKnownSingleUse"/>), and a readable
    /// expiry without <see cref="MinComfortableLife"/>.
    /// </para>
    /// </summary>
    public static bool CanTryProbedLink(EnrichedStream? row, DateTimeOffset now)
    {
        if (row?.Stream is null || string.IsNullOrWhiteSpace(row.ResolvedM3U8Url))
            return false;
        // A non-MP row carrying an old harvest (no UnusedResolvedUrl) stays fresh, so a stale
        // harvest is not attached forever (CanReuseCached).
        if (!IsV2Row(row) && V2RewrittenSegment.HasProbeReady(row.RewrittenSegments))
            return false;
        if (IsKnownSingleUse(row))
            return false;
        return M3u8TokenExpiry.RemainingLife(row.ResolvedM3U8Url, now) is null;
    }

    /// <summary>
    /// The row's URL was minted under one VPN route and the connection is on the other, or
    /// through an earlier exit (Client#456). Each pair must be known: an unstamped row (a bare
    /// URL, a probed candidate) or a host with no route source is not gated.
    /// </summary>
    public static bool ResolvedUnderOtherRoute(EnrichedStream? row, bool? currentWantsVpn, int? currentExit = null)
        => ResolvedUnderOtherRoute(row?.ResolvedUnderVpn, currentWantsVpn, row?.ResolvedUnderExit, currentExit);

    /// <inheritdoc cref="ResolvedUnderOtherRoute(EnrichedStream?, bool?, int?)"/>
    public static bool ResolvedUnderOtherRoute(
        bool? resolvedUnderVpn,
        bool? currentWantsVpn,
        int? resolvedUnderExit = null,
        int? currentExit = null)
        => (resolvedUnderVpn is { } resolvedUnder && currentWantsVpn is { } now && resolvedUnder != now)
            || (resolvedUnderExit is { } exit && currentExit is { } current && exit != current);

    /// <summary>
    /// Decision for an index-driven switch onto <paramref name="current"/>.
    /// <para>
    /// Route gate: a playback URL and its segment tokens can be bound to the exit IP, so a
    /// row resolved under one VPN route (<see cref="EnrichedStream.ResolvedUnderVpn"/>) is
    /// never attached after the connection flipped to the other
    /// (<paramref name="currentWantsVpn"/>); it resolves fresh instead (a 471 on the
    /// segments otherwise). Nothing is marked bad and nothing is replayed: the picture
    /// that is playing keeps playing while the fresh URL resolves.
    /// </para>
    /// </summary>
    public static PlaybackSwitchPlan PlanSwitch(EnrichedStream? current, DateTimeOffset now, bool? currentWantsVpn = null, int? currentExit = null)
    {
        if (current?.Stream is null)
            return new PlaybackSwitchPlan(PlaybackSwitchKind.None, null, "no current stream");

        var url = current.ResolvedM3U8Url;
        if (!string.IsNullOrWhiteSpace(url) && ResolvedUnderOtherRoute(current, currentWantsVpn, currentExit))
        {
            return new PlaybackSwitchPlan(
                PlaybackSwitchKind.ResolveFresh,
                null,
                "resolved under the other VPN route or an earlier exit: the URL can be bound to it");
        }

        if (!RequiresFreshM3u8ForPlayback(current))
        {
            return string.IsNullOrWhiteSpace(url)
                ? new PlaybackSwitchPlan(PlaybackSwitchKind.None, null, "no cached URL")
                : new PlaybackSwitchPlan(PlaybackSwitchKind.AttachCached, url, "not one-shot");
        }

        if (CanReuseCached(current, now))
        {
            if (current.UnusedResolvedUrl)
            {
                return new PlaybackSwitchPlan(
                    PlaybackSwitchKind.AttachCached,
                    url,
                    "unused playback URL");
            }

            if (V2RewrittenSegment.HasProbeReady(current.RewrittenSegments))
            {
                var mpLeft = M3u8TokenExpiry.RemainingLife(url, now)!.Value;
                return new PlaybackSwitchPlan(
                    PlaybackSwitchKind.AttachCached,
                    url,
                    $"mp harvest streamed to client ({(int)mpLeft.TotalSeconds}s left)");
            }

            var left = M3u8TokenExpiry.RemainingLife(url, now)!.Value;
            return new PlaybackSwitchPlan(
                PlaybackSwitchKind.AttachCached,
                url,
                $"token has {(int)left.TotalSeconds}s left");
        }

        if (CanTryProbedLink(current, now))
        {
            return new PlaybackSwitchPlan(
                PlaybackSwitchKind.AttachCached,
                url,
                IsV2Row(current)
                    ? "probed MP chip link, expiry unknown: play it now; a failed start re-resolves once"
                    : "probed link, expiry unknown: play it now; a failed start re-resolves once");
        }

        var mpStale = V2RewrittenSegment.HasProbeReady(current.RewrittenSegments)
            && M3u8TokenExpiry.RemainingLife(url, now) is not null
            && !HasComfortableLife(url, now);

        return new PlaybackSwitchPlan(
            PlaybackSwitchKind.ResolveFresh,
            null,
            IsKnownSingleUse(current)
                ? "known single-use token"
                : mpStale
                    ? "mp harvest token expired or too close"
                    : "token expiry unknown or too close");
    }

    /// <summary>
    /// The playing URL should be re-resolved now, while it still works.
    /// No readable expiry is not anticipated here (a timer swap would rebuffer a healthy player).
    /// </summary>
    public static bool NeedsPlayingLinkRefresh(string? playingUrl, DateTimeOffset now)
    {
        if (M3u8TokenExpiry.RemainingLife(playingUrl, now) is not { } left)
            return false;
        return left > TimeSpan.Zero && left <= PlayingLinkRefreshLead;
    }

    /// <summary>
    /// Rows the background pre-resolver may keep warm. Probe-ready MP harvest is
    /// excluded — LocalService already streamed the playlist; re-fetching during
    /// the playback-priority window fights <see cref="FirstPlayOpenStrategy"/>.
    /// An MP chip that already has its probed link is excluded too: Next plays that link at
    /// once (<see cref="CanTryProbedLink"/>), and a pre-resolve would only start another
    /// <c>POST /mp</c> beside the page's harvest (TV log 13 Nov 2026, 18:40:32).
    /// </summary>
    public static bool ShouldPrewarm(EnrichedStream? stream)
        => stream?.Stream is not null
            && RequiresFreshM3u8ForPlayback(stream)
            && !IsKnownSingleUse(stream)
            && !V2RewrittenSegment.HasProbeReady(stream.RewrittenSegments)
            && !(IsV2Row(stream) && !string.IsNullOrWhiteSpace(stream.ResolvedM3U8Url));

    /// <summary>
    /// Whether the pre-resolver should (re)resolve a candidate at <paramref name="depth"/>
    /// (0 = immediate next) given its warm entry, if any.
    /// </summary>
    public static bool NeedsPrewarmRefresh(
        DateTimeOffset? warmExpiry,
        DateTimeOffset? warmResolvedAt,
        int depth,
        DateTimeOffset now)
    {
        if (warmExpiry is not { } expiry)
            return true;

        if (expiry - now > MinComfortableLife + PrewarmRefreshLead)
            return false;

        if (depth > 0
            && warmResolvedAt is { } resolvedAt
            && expiry - resolvedAt < LongLivedTokenLifetime)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Up to <paramref name="depth"/> visible pool rows after <paramref name="current"/>
    /// in Next order (wrapping), never the current row. Rows for which
    /// <paramref name="isSkipped"/> returns true (tried or failed this cycle) are
    /// passed over, just as Next passes over them.
    /// </summary>
    public static IReadOnlyList<EnrichedStream> UpcomingInSwitchOrder(
        IReadOnlyList<EnrichedStream> healthy,
        EnrichedStream? current,
        int depth,
        Func<EnrichedStream, bool>? isSkipped = null)
    {
        ArgumentNullException.ThrowIfNull(healthy);
        var result = new List<EnrichedStream>();
        if (healthy.Count == 0 || depth <= 0)
            return result;

        var start = -1;
        for (var i = 0; i < healthy.Count; i++)
        {
            if (ReferenceEquals(healthy[i], current))
            {
                start = i;
                break;
            }
        }

        for (var step = 1; step <= healthy.Count && result.Count < depth; step++)
        {
            var row = healthy[(start + step + healthy.Count) % healthy.Count];
            if (ReferenceEquals(row, current) || result.Contains(row) || isSkipped?.Invoke(row) == true)
                continue;
            result.Add(row);
        }

        return result;
    }

    /// <summary>
    /// Best-tier order (High, then Medium, then finding; lowest channel number within a
    /// tier). Not used for Next, auto-advance or prewarm — those use
    /// <see cref="UpcomingInSwitchOrder"/>. With no <paramref name="tierOf"/> this is
    /// <see cref="UpcomingInSwitchOrder"/>.
    /// </summary>
    public static IReadOnlyList<EnrichedStream> UpcomingInBackupOrder(
        IReadOnlyList<EnrichedStream> healthy,
        EnrichedStream? current,
        int depth,
        Func<EnrichedStream, StreamTier>? tierOf)
    {
        ArgumentNullException.ThrowIfNull(healthy);
        if (tierOf is null)
            return UpcomingInSwitchOrder(healthy, current, depth);
        if (depth <= 0)
            return new List<EnrichedStream>();

        return healthy
            .Select((row, index) => (Row: row, Index: index))
            .Where(x => !ReferenceEquals(x.Row, current))
            .OrderBy(x => tierOf(x.Row))
            .ThenBy(x => x.Index)
            .Select(x => x.Row)
            .Take(depth)
            .ToList();
    }

    public static string SwitchPendingText(string? channel)
        => $"Switching to {Label(channel)}\u2026";

    public static string SwitchFailedText(string? channel)
        => $"Couldn't switch to {Label(channel)} - staying on the current stream";

    public static string SwitchFailedMovingOnText(string? channel)
        => $"Couldn't switch to {Label(channel)} - trying the next stream";

    private static string Label(string? channel)
        => string.IsNullOrWhiteSpace(channel) ? "next stream" : channel.Trim();
}
