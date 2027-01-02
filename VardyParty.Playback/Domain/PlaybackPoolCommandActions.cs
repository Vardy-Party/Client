using VardyParty.Kernel;
using VardyParty.Ports;

namespace VardyParty.Playback;

public delegate Task<string?> ResolveFreshPlaybackUrlAsync(
    EnrichedStream stream,
    CancellationToken cancellationToken);

/// <summary>
/// Pool + fresh-resolve actions for every host (Android, Windows, Linux, iOS, MacCatalyst).
/// Lives in Playback so OS players do not each reimplement retry/accept. Playback does not
/// reference <c>IApiService</c>; hosts pass a resolve delegate.
/// Fresh URLs are accepted only via <see cref="PlaybackPolicy.ShouldAcceptFreshM3U8"/> against
/// <see cref="PlaybackSessionController.Snapshot"/> current URL — not a host-local field.
/// </summary>
public sealed class PlaybackPoolCommandActions(
    PlaybackSessionController session,
    IStreamSwitchingService switching,
    ResolveFreshPlaybackUrlAsync? resolveFresh,
    Action<string, bool, bool> attachViaSession,
    Action<PlaybackCommand> applyCommand,
    Action? clearMeasuredPicture = null)
{
    // Every host builds one of these per session. Wiring the live pool count here
    // means no host can hand the controller a stale count again (Android synced
    // only on user navigation, and an established error closed the whole session).
    private readonly bool _healthyCountWired = WireHealthyCount(session, switching);

    private readonly HandedToPlayer _handed = TrackHandedToPlayer(session, switching);

    /// <summary>Test seam: delay before a same-stream fresh /play retry.</summary>
    internal Func<TimeSpan, Task> DelayAsync { get; set; } = static d => d > TimeSpan.Zero ? Task.Delay(d) : Task.CompletedTask;

    private static bool WireHealthyCount(PlaybackSessionController session, IStreamSwitchingService switching)
    {
        session.HealthyStreamCountProvider = () => switching.GetHealthyStreams().Count;

        // Tried-this-cycle (docs "No loops"): a stream that fails for a stream reason is
        // skipped by Next/auto-advance; one that shows video is cleared; the session asks
        // the pool whether anything untried is left before advancing.
        session.ConfigureCycleTracking(
            streamFailed: (url, reason, feedFailed) =>
                switching.MarkTriedInCycle(FindRowByUrl(switching, url) ?? switching.GetCurrentStream(), feedFailed ? url : null, reason),
            streamConfirmed: url =>
            {
                var row = FindRowByUrl(switching, url) ?? switching.GetCurrentStream();
                switching.ClearTriedInCycle(row, url);
                switching.ConfirmPlaying(row);
                SwitchBackCommands.NoteShowingVideo(session.SwitchBack, row, url);
            },
            untriedStreamAvailable: switching.HasUntriedOther);
        session.ConfigureViewerNavigation(switching.NoteViewerNavigation);
        session.NewerAnswerProvider = switching.HasUntriedNewerAnswerForCurrent;
        session.UntriedAfterRemovalProvider = switching.HasUntriedAfterRemovingCurrent;
        session.ConfigureStrainReport(switching.NotePlaybackStrain, switching.NotePlaybackHealthy);
        return true;
    }

    // The row whose address was last handed to the player, whether or not it has shown video.
    private sealed class HandedToPlayer
    {
        public EnrichedStream? Row;
        public string? Url;
    }

    private static HandedToPlayer TrackHandedToPlayer(PlaybackSessionController session, IStreamSwitchingService switching)
    {
        var handed = new HandedToPlayer();
        session.ConfigureAttachReport(url =>
        {
            handed.Row = FindRowByUrl(switching, url) ?? switching.GetCurrentStream();
            handed.Url = url;
        });
        return handed;
    }

    private EnrichedStream? ChannelHandedToPlayer(string playingUrl)
        => !session.HasAbandoned(playingUrl)
           && _handed.Row is { } row && string.Equals(_handed.Url, playingUrl, StringComparison.OrdinalIgnoreCase)
            ? switching.ChannelOf(row)
            : null;

    private static EnrichedStream? FindRowByUrl(IStreamSwitchingService switching, string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        foreach (var row in switching.GetHealthyStreams())
        {
            if (string.Equals(row.ResolvedM3U8Url, url, StringComparison.OrdinalIgnoreCase))
                return row;
        }

        return null;
    }

    /// <summary>
    /// Rule 3 (docs "No loops"): after <c>/play</c>, a target whose m3u8 identity is a feed
    /// that failed this cycle, or the feed already playing on another row, is a duplicate.
    /// Returns why, or null when <paramref name="targetUrl"/> is new.
    /// </summary>
    public string? DuplicateFeedReason(EnrichedStream? target, string? targetUrl, string? playingUrl, bool force = false)
    {
        if (string.IsNullOrWhiteSpace(targetUrl))
            return null;
        if (switching.FailedFeedReason(targetUrl) is { } failed)
            return $"Same feed as a failed stream ({failed})";
        if (force || string.IsNullOrWhiteSpace(playingUrl))
            return null;
        var targetKey = StreamUrlNormalizer.M3u8IdentityKey(targetUrl);
        // The row on screen can have lost the address the player was given (Client#516).
        var playing = FindPlayingRow(playingUrl, target) ?? switching.RowOnScreen;
        return targetKey.Length > 0
               && playing is not null
               && !ReferenceEquals(playing, target)
               && string.Equals(targetKey, StreamUrlNormalizer.M3u8IdentityKey(playingUrl), StringComparison.OrdinalIgnoreCase)
            ? "Same feed as the playing stream"
            : null;
    }

    /// <summary>
    /// Skips a duplicate switch target (Rule 3): marks the row tried, puts the pool index
    /// back on the playing row (suppressed, no re-attach), then moves on to the next
    /// untried stream, or tells the user there is none. Nothing is reported or removed.
    /// </summary>
    public void SkipDuplicateTarget(
        EnrichedStream target,
        string why,
        string? playingUrl,
        Action<string>? showStatus,
        Action<Action> runWithIndexSwitchSuppressed)
    {
        switching.MarkTriedInCycle(target, null, why);
        var playing = FindPlayingRow(playingUrl, target);
        ReturnToStreamOnScreen(playingUrl, playing, runWithIndexSwitchSuppressed);
        if (switching.HasUntriedOther())
        {
            applyCommand(PlaybackCommand.FromEffects([new PlaybackEffect(PlaybackEffectKind.AdvanceToNext, Reason: why)]));
            return;
        }

        showStatus?.Invoke(PlaybackPolicy.NoOtherWorkingStreamText);
        // A picture still in the player is left to it, even when no row holds its address.
        if (playing is null && (string.IsNullOrWhiteSpace(playingUrl) || session.HasAbandoned(playingUrl)))
            applyCommand(PlaybackCommand.FromEffects(session.NotifyNoUntriedStream()));
    }

    /// <summary>
    /// A switch whose target could not be resolved (Next / chip onto a row whose fresh
    /// resolve returned nothing or LocalService was unavailable). The user asked to move,
    /// so do not silently stay: tell them, mark the target tried this cycle (docs "No
    /// loops"; nothing is reported or removed), put the index back on the playing row
    /// without re-attaching it, then advance to the next untried row. Only when no other
    /// row is left does the player stay where it is, with the index on the row on screen.
    /// </summary>
    public void SkipFailedSwitchTarget(
        EnrichedStream target,
        string? playingUrl,
        Action<string>? showStatus,
        Action<Action> runWithIndexSwitchSuppressed)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(runWithIndexSwitchSuppressed);
        var channel = target.Stream?.Channel;
        // Back on the channel the player never left (the next one had not been handed to it): the
        // index is already there and nothing failed.
        if (!string.IsNullOrWhiteSpace(playingUrl)
            && string.IsNullOrWhiteSpace(target.ResolvedM3U8Url)
            && ReferenceEquals(target, ChannelHandedToPlayer(playingUrl)))
        {
            return;
        }

        switching.MarkTriedInCycle(target, null, "Couldn't switch");
        var playing = FindPlayingRow(playingUrl, target);
        ReturnToStreamOnScreen(playingUrl, playing, runWithIndexSwitchSuppressed);
        if (switching.HasUntriedOther())
        {
            showStatus?.Invoke(PlaybackUrlReusePolicy.SwitchFailedMovingOnText(channel));
            applyCommand(PlaybackCommand.FromEffects([new PlaybackEffect(PlaybackEffectKind.AdvanceToNext, Reason: "Couldn't switch")]));
            return;
        }

        showStatus?.Invoke(PlaybackUrlReusePolicy.SwitchFailedText(channel));
        if (playing is null && session.HasAbandoned(playingUrl))
        {
            // Nothing is in the player and nothing is left to try: never rest on a stopped picture.
            applyCommand(PlaybackCommand.FromEffects(session.NotifyNoUntriedStream()));
            return;
        }

        if (playing is null)
        {
            if (!string.IsNullOrWhiteSpace(playingUrl) || string.IsNullOrWhiteSpace(target.ResolvedM3U8Url))
                return;
            if (IsFromOtherRoute(target))
                applyCommand(PlaybackCommand.FromEffects(session.NotifyNoUntriedStream()));
            else
                AttachAndConsume(target, target.ResolvedM3U8Url, true, true);
        }
    }

    public void ClearCurrentResolvedUrl()
    {
        var failed = switching.GetCurrentStream();
        if (failed != null)
        {
            failed.ResolvedM3U8Url = null;
            failed.UnusedResolvedUrl = false;
        }
    }

    private static void MarkResolvedUrlConsumed(EnrichedStream? row)
    {
        if (row != null)
            row.UnusedResolvedUrl = false;
    }

    private void AttachAndConsume(EnrichedStream row, string url, bool usedCachedUrl, bool force)
    {
        MarkResolvedUrlConsumed(row);
        // A measured size belongs to the row that was on screen: it must not be shown or stored for another.
        if (!ReferenceEquals(row, switching.RowOnScreen))
            clearMeasuredPicture?.Invoke();
        attachViaSession(url, usedCachedUrl, force);
    }

    public void RemoveCurrentFromPool() => switching.RemoveCurrentStream();

    public void SyncHealthyStreamCount()
        => session.SetHealthyStreamCount(switching.GetHealthyStreams().Count);

    public void SwitchPoolToPrevious() => switching.SwitchToPreviousStream();

    /// <summary>
    /// The viewer pressed Next or Previous (not an automatic advance): they have chosen where to
    /// watch, so there is no return to the stream left behind. For heads whose Next/Previous does not
    /// go through <see cref="MediaEngineEvent.UserNext"/>.
    /// </summary>
    public void NotifyViewerNavigation(bool next)
    {
        session.SwitchBack.Cancel(next ? "User next" : "User previous");
        switching.NoteViewerNavigation(next);
    }

    public async Task AttachCurrentFromPoolAsync()
    {
        var current = switching.GetCurrentStream();
        if (current == null)
            return;

        // A promoted fallback / following row that already failed this cycle is never
        // replayed (docs "No loops"): move to the next untried row, or stop.
        if (switching.IsSkippedInCycle(current))
        {
            if ((current = MoveToNextUntried(current)) == null)
            {
                applyCommand(PlaybackCommand.FromEffects(session.NotifyNoUntriedStream()));
                return;
            }
        }

        // FB/V1 soak tokens are one-shot. Find/prefetch ResolvedM3U8Url is often
        // already burned — always /play again when a resolver is wired. Fall back
        // to the cached URL only when fresh resolve fails (and mark usedCachedUrl
        // so ShouldRetryFreshResolve can still fire once).
        // Expiry-aware reuse: a readable token with comfortable life left (and not a
        // known single-use source) plays now; a failed start still re-/plays once.
        // A URL minted under the other VPN route can be bound to the old exit: never attached,
        // neither as a reuse nor as the fallback below.
        var otherRoute = IsFromOtherRoute(current);
        if (resolveFresh != null
            && !otherRoute
            && (PlaybackUrlReusePolicy.CanReuseCached(current, DateTimeOffset.UtcNow)
                || PlaybackUrlReusePolicy.CanTryProbedLink(current, DateTimeOffset.UtcNow)))
        {
            if (TryRejectFailedFeed(current.ResolvedM3U8Url))
                return;
            AttachAndConsume(current, current.ResolvedM3U8Url!, true, true);
            return;
        }

        // The answer is for this row and this attach: not for one the viewer or the session has left.
        var generation = session.Snapshot.AttachGeneration;
        bool Left() => session.Snapshot.State == PlaybackSessionState.Closed
            || session.Snapshot.AttachGeneration != generation
            || !ReferenceEquals(switching.GetCurrentStream(), current);

        string? url = null;
        var usedCachedUrl = false;
        if (current.Stream != null && resolveFresh != null)
        {
            try
            {
                url = await resolveFresh(current, CancellationToken.None);
                if (Left())
                    return;
                // PlaybackUrlResolver.Apply sets UnusedResolvedUrl; mocks may only return a URL.
                if (!string.IsNullOrWhiteSpace(url))
                {
                    current.ResolvedM3U8Url = url;
                    current.UnusedResolvedUrl = true;
                }
            }
            catch (InfrastructureUnavailableException ex) when (otherRoute)
            {
                // No verdict on the row, and no link that may be attached: the next row needs the same service.
                if (!Left())
                    applyCommand(PlaybackCommand.FromEffects(session.NotifyFreshResolveInfrastructureUnavailable(
                    $"{PlaybackCloseReasons.For(ex)}: {ex.Message}")));
                return;
            }
            catch
            {
                // Fall through to cached URL below.
            }
        }

        if (Left())
            return;

        if (string.IsNullOrWhiteSpace(url) && !otherRoute)
        {
            url = current.ResolvedM3U8Url;
            usedCachedUrl = !string.IsNullOrWhiteSpace(url);
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            // Client#456: nothing may be attached for this row, so it is passed over for the next one.
            if (otherRoute)
                await AttachNextAfterAsync(current);
            return;
        }

        if (TryRejectFailedFeed(url))
            return;

        AttachAndConsume(current, url, usedCachedUrl, true);
    }

    private bool IsFromOtherRoute(EnrichedStream row) =>
        PlaybackUrlReusePolicy.ResolvedUnderOtherRoute(row, switching.CurrentWantsVpn, switching.CurrentExit);

    /// <summary>Marks the row tried this cycle (nothing is reported or removed) and attaches the next untried one.</summary>
    private async Task AttachNextAfterAsync(EnrichedStream row)
    {
        switching.MarkTriedInCycle(row, null, "Couldn't get a link");
        if (MoveToNextUntried(row) is null)
        {
            applyCommand(PlaybackCommand.FromEffects(session.NotifyNoUntriedStream()));
            return;
        }

        await AttachCurrentFromPoolAsync();
    }

    /// <summary>
    /// Moves the index to the next untried row in channel order, without the index publication hosts attach on:
    /// the caller attaches it. Null when there is none.
    /// </summary>
    private EnrichedStream? MoveToNextUntried(EnrichedStream from)
    {
        var rows = switching.GetHealthyStreams().ToList();
        var start = rows.FindIndex(row => ReferenceEquals(row, from));
        for (var step = 1; step <= rows.Count; step++)
        {
            var row = rows[(start + step) % rows.Count];
            if (!ReferenceEquals(row, from) && !switching.IsSkippedInCycle(row) && switching.ReturnIndexTo(row))
                return row;
        }

        return null;
    }

    /// <summary>Rule 3 on the auto-advance path: a URL whose feed failed this cycle is skipped, inheriting that failure.</summary>
    private bool TryRejectFailedFeed(string? url)
    {
        if (switching.FailedFeedReason(url) is not { } failed)
            return false;
        applyCommand(PlaybackCommand.FromEffects(session.NotifyDuplicateOfFailed($"Same feed as a failed stream ({failed})")));
        return true;
    }

    /// <summary>
    /// How to switch onto <paramref name="target"/>. A row with no link is left alone while a stream
    /// is in the player. Once the session has moved on from that one there is nothing to leave alone,
    /// so the row is asked for a link instead of leaving a stopped picture.
    /// </summary>
    public PlaybackSwitchPlan PlanSwitch(EnrichedStream? target)
    {
        var plan = PlaybackUrlReusePolicy.PlanSwitch(target, DateTimeOffset.UtcNow, switching.CurrentWantsVpn, switching.CurrentExit);
        if (plan.Kind != PlaybackSwitchKind.None || target?.Stream is null || resolveFresh is null)
            return plan;

        var playingUrl = session.Snapshot.CurrentUrl;
        if (session.HasAbandoned(playingUrl))
            return new PlaybackSwitchPlan(PlaybackSwitchKind.ResolveFresh, null, "nothing in the player and no link");

        // The viewer's Next or Previous onto a channel left as too slow: its link was cleared, so ask
        // for a new one. Never for the channel on screen, which would show watched footage again
        // (Client#551).
        return switching.IsViewerChoice(target)
               && !string.IsNullOrWhiteSpace(playingUrl)
               && string.IsNullOrWhiteSpace(target.ResolvedM3U8Url)
               && !ReferenceEquals(target, ChannelStillInPlayer(playingUrl))
            ? new PlaybackSwitchPlan(PlaybackSwitchKind.ResolveFresh, null, "no link on the row")
            : plan;
    }

    /// <summary>
    /// The channel the player still holds: the one last handed to it, even before it has shown a
    /// picture. The row last seen playing only when nothing is recorded as handed over.
    /// </summary>
    private EnrichedStream? ChannelStillInPlayer(string playingUrl)
        => ChannelHandedToPlayer(playingUrl) ?? switching.RowOnScreen;

    /// <summary>
    /// Make-before-break index-driven switch (Next / Previous / chip) onto the pool's
    /// current row. Reusable URLs (<see cref="PlaybackUrlReusePolicy.PlanSwitch"/>) attach
    /// straight away with one fresh retry on a failed start. Otherwise the stream that is
    /// playing keeps playing while <c>/play</c> (or a warm pre-resolve) runs, with
    /// <paramref name="showStatus"/> told "Switching to X..."; on failure the pool index is
    /// put back on the playing row (without re-attaching it) and the error is shown.
    /// </summary>
    /// <returns>True when a new source was handed to the player.</returns>
    public async Task<bool> SwitchToCurrentAsync(
        bool force,
        Action<string>? showStatus,
        Action<Action> runWithIndexSwitchSuppressed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runWithIndexSwitchSuppressed);
        var target = switching.GetCurrentStream();
        var playingUrl = session.Snapshot.CurrentUrl;
        var plan = PlanSwitch(target);
        if (plan.Kind == PlaybackSwitchKind.None || target is null)
            return false;

        if (plan.Kind == PlaybackSwitchKind.AttachCached || resolveFresh is null)
        {
            var cached = plan.Url ?? target.ResolvedM3U8Url;
            if (string.IsNullOrWhiteSpace(cached))
            {
                MarkResolvedUrlConsumed(target);
                return false;
            }

            if (!force && session.IsInPlayer(playingUrl, cached))
            {
                // Orchestrator already opened this URL (or same attach) — do not re-/play.
                if (!SkipTargetHoldingThePicture(target, cached, playingUrl, showStatus, runWithIndexSwitchSuppressed))
                    MarkResolvedUrlConsumed(target);
                return false;
            }

            if (DuplicateFeedReason(target, cached, playingUrl, force) is { } dupCached)
            {
                SkipDuplicateTarget(target, dupCached, playingUrl, showStatus, runWithIndexSwitchSuppressed);
                return false;
            }

            // Only a link that is attached replaces a pending same-stream retry: a refused one
            // leaves the retry to bring the picture back.
            session.CancelSameStreamRecovery();
            AttachAndConsume(target, cached, true, true);
            return true;
        }

        // The index is off the playing row while /play runs, so a pending retry would ask for the target.
        session.CancelSameStreamRecovery();
        var playing = FindPlayingRow(playingUrl, target);
        var channel = target.Stream?.Channel;
        showStatus?.Invoke(PlaybackUrlReusePolicy.SwitchPendingText(channel));

        string? fresh = null;
        try
        {
            fresh = await resolveFresh(target, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch
        {
            // Treated as a failed switch below.
        }

        // A newer switch owns the pool now.
        if (cancellationToken.IsCancellationRequested || !ReferenceEquals(switching.GetCurrentStream(), target))
            return false;

        if (string.IsNullOrWhiteSpace(fresh))
        {
            SkipFailedSwitchTarget(target, playingUrl, showStatus, runWithIndexSwitchSuppressed);
            return false;
        }

        if (!force && session.IsInPlayer(playingUrl, fresh))
        {
            if (!SkipTargetHoldingThePicture(target, fresh, playingUrl, showStatus, runWithIndexSwitchSuppressed))
                MarkResolvedUrlConsumed(target);
            return false;
        }

        if (DuplicateFeedReason(target, fresh, playingUrl, force) is { } dupFresh)
        {
            SkipDuplicateTarget(target, dupFresh, playingUrl, showStatus, runWithIndexSwitchSuppressed);
            return false;
        }

        AttachAndConsume(target, fresh, false, true);
        return true;
    }

    /// <summary>
    /// For a switch onto <paramref name="target"/> whose address is the one in the player, on every head
    /// (Client#482). When the picture is another channel's, the target is the playing feed: it gives up that
    /// address and is skipped, and the channel goes back to the picture, even when no row holds the address
    /// any more. False, with nothing done, when the picture is the target's own.
    /// </summary>
    public bool SkipTargetHoldingThePicture(
        EnrichedStream target,
        string url,
        string? playingUrl,
        Action<string>? showStatus,
        Action<Action> runWithIndexSwitchSuppressed)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!session.IsInPlayer(playingUrl, url)
            || ChannelStillInPlayer(playingUrl!) is not { } held
            || ReferenceEquals(held, target))
        {
            return false;
        }

        var why = DuplicateFeedReason(target, url, playingUrl) ?? "Same feed as the playing stream";
        // Left on the row, the address would claim the picture for it.
        if (string.Equals(target.ResolvedM3U8Url, url, StringComparison.OrdinalIgnoreCase))
        {
            target.ResolvedM3U8Url = null;
            target.UnusedResolvedUrl = false;
        }

        SkipDuplicateTarget(target, why, playingUrl, showStatus, runWithIndexSwitchSuppressed);
        return true;
    }

    /// <summary>Pool row whose resolved URL is the one the session is playing.</summary>
    internal EnrichedStream? FindPlayingRow(string? playingUrl, EnrichedStream? exclude)
    {
        // No row is playing an address the session has moved on from, even one warmed with it again.
        if (string.IsNullOrWhiteSpace(playingUrl) || session.HasAbandoned(playingUrl))
            return null;
        foreach (var row in switching.GetHealthyStreams())
        {
            if (!ReferenceEquals(row, exclude)
                && string.Equals(row.ResolvedM3U8Url, playingUrl, StringComparison.OrdinalIgnoreCase))
            {
                return row;
            }
        }

        return null;
    }

    /// <summary>
    /// Revert after a failed switch: move the pool index to the row whose resolved URL
    /// is <paramref name="playingUrl"/> (the last-good stream). No-op when no row
    /// matches or it is already current. Callers hold index-switch suppression.
    /// </summary>
    /// <returns>True when the index moved.</returns>
    public bool RevertIndexToPlayingUrl(string? playingUrl)
    {
        var row = FindPlayingRow(playingUrl, exclude: null);
        if (row is null || ReferenceEquals(row, switching.GetCurrentStream()))
            return false;

        return switching.SwitchToRow(row);
    }

    // The row is already playing: re-attaching it would re-/play the stream being left, so the
    // index goes back without the publication hosts attach on.
    private void RevertIndexTo(EnrichedStream playing, Action<Action> runWithIndexSwitchSuppressed)
        => runWithIndexSwitchSuppressed(() => switching.ReturnIndexTo(playing));

    /// <summary>
    /// Puts the index back on the stream on screen before moving on from a skipped target. Its row's
    /// address can move (cleared after a failure, or answered again) so that no row holds what the
    /// player was given; the channel of the row handed to the player is then the one, even before it
    /// shows video (Client#517), else the row on screen. Moving on starts after it, so it is never
    /// attached again (Client#483), and with nothing to move on to the index does not rest on the
    /// failed target, where a newer answer would be shown without being attached (Client#471).
    /// </summary>
    private void ReturnToStreamOnScreen(
        string? playingUrl,
        EnrichedStream? playing,
        Action<Action> runWithIndexSwitchSuppressed)
    {
        if (playing is null && !string.IsNullOrWhiteSpace(playingUrl))
            playing = ChannelHandedToPlayer(playingUrl) ?? switching.RowOnScreen;
        if (playing is not null)
            RevertIndexTo(playing, runWithIndexSwitchSuppressed);
    }

    public async Task RetryFreshResolveAsync()
    {
        var generation = session.Snapshot.AttachGeneration;
        try
        {
            var current = switching.GetCurrentStream();
            var snapshot = session.Snapshot;
            var recovering = snapshot.IsRecovering;
            // The answer is for the attach that asked: not for one the session or user has left.
            bool Left() => session.Snapshot.AttachGeneration != generation
                || session.IsLeavingSlowStream
                || !ReferenceEquals(switching.GetCurrentStream(), current);
            if (recovering)
            {
                if (snapshot.SameStreamRetries <= 1)
                    PlaybackRecoverySignals.RaiseSameStreamRetryStarted();

                // Same-stream retry: back off before the next /play (0s, 1s, 3s).
                await DelayAsync(PlaybackPolicy.SameStreamRetryBackoff(snapshot.SameStreamRetries)).ConfigureAwait(false);

                // The user moved on while we waited, so this retry is stale.
                if (!session.Snapshot.IsRecovering || !ReferenceEquals(switching.GetCurrentStream(), current))
                    return;
            }

            string? fresh = null;
            if (current != null && resolveFresh != null)
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        fresh = await resolveFresh(current, CancellationToken.None).ConfigureAwait(false);
                        break;
                    }
                    catch (InfrastructureUnavailableException ex)
                        when (InfrastructureRetryPolicy.ShouldRetryFreshResolve(ex, attempt))
                    {
                        // Service blip, not the stream: wait and ask again.
                        await DelayAsync(InfrastructureRetryPolicy.FreshResolveDelays[attempt]).ConfigureAwait(false);
                        if (IsStale(recovering, current))
                            return;
                    }
                }
            }
            if (Left() || (recovering && !session.Snapshot.IsRecovering))
                return;

            // During a same-stream retry, the same URL counts too. Reattaching
            // reloads the playlist, and some CDNs re-sign a stable URL server-side.
            // Exception: the start failed building its adaptive source (a manifest the
            // player cannot parse). The same URL fails the same way, so only a different
            // URL is attached; otherwise the session reverts at once instead of waiting
            // out another start.
            var accept = recovering
                ? (session.Snapshot.IsManifestCreationFailure
                    ? PlaybackPolicy.ShouldAcceptFreshAfterStartFailure(session.Snapshot.CurrentUrl, fresh)
                    : !string.IsNullOrWhiteSpace(fresh))
                : !string.IsNullOrWhiteSpace(fresh)
                  && PlaybackPolicy.ShouldAcceptFreshM3U8(session.Snapshot.CurrentUrl, fresh);
            if (!accept)
            {
                applyCommand(PlaybackCommand.FromEffects(session.NotifyFreshResolveUnavailable()));
                return;
            }

            if (current != null)
            {
                current.ResolvedM3U8Url = fresh;
                current.UnusedResolvedUrl = true;
                AttachAndConsume(current, fresh!, false, true);
            }
            else
            {
                attachViaSession(fresh!, false, true);
            }
        }
        catch (InfrastructureUnavailableException ex)
        {
            // Retries exhausted (or MP disabled / auth): defer, never report or drop.
            if (generation != session.Snapshot.AttachGeneration || session.IsLeavingSlowStream)
                return;
            applyCommand(PlaybackCommand.FromEffects(session.NotifyFreshResolveInfrastructureUnavailable(
                $"{PlaybackCloseReasons.For(ex)}: {ex.Message}")));
        }
        catch (Exception ex)
        {
            if (generation != session.Snapshot.AttachGeneration || session.IsLeavingSlowStream)
                return;
            applyCommand(PlaybackCommand.FromEffects(session.NotifyFreshResolveUnavailable(ex.Message)));
        }
    }

    /// <summary>
    /// The user moved to another row (or the session closed) while an
    /// infrastructure retry waited.
    /// </summary>
    private bool IsStale(bool recovering, EnrichedStream current)
        => session.Snapshot.State == PlaybackSessionState.Closed
           || (recovering && !session.Snapshot.IsRecovering)
           || !ReferenceEquals(switching.GetCurrentStream(), current);
}
