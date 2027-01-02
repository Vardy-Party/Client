using VardyParty.Kernel;

namespace VardyParty.Playback;

/// <summary>
/// Cross-platform playback state machine. OS engines feed <see cref="MediaEngineEvent"/>;
/// hosts execute returned <see cref="PlaybackEffect"/>s (attach, pool, health, close).
/// </summary>
public sealed class PlaybackSessionController
{
    private StreamMetricsWindow _metricsWindow = new();
    private readonly Queue<(DateTimeOffset At, TimeSpan Stalled)> _stalls = new();
    private DateTimeOffset? _lastStallCheck;
    private DateTimeOffset? _leftForSlownessAt;
    /// <summary>When the attached stream first showed a picture; null while it is still a first load.</summary>
    private DateTimeOffset? _pictureShownAt;
    private PlaylistReloadSession? _playlistReload;
    private PlaybackSessionState _state = PlaybackSessionState.Idle;
    private long _attachGeneration;
    private string? _currentUrl;
    private string? _lastGoodUrl;
    private bool _hasEstablishedPlayback;
    private bool _isPreparing;
    private bool _usedCachedUrl;
    private bool _cacheRetryUsed;
    private int _healthyStreamCount;
    private bool _isBuffering;
    private int _consecutiveDownloadFailures;
    private int _consecutiveRefusedDownloads;

    // Same-stream recovery: an established stream that errors is retried
    // (reload, then a fresh /play) before the session switches away from it.
    private readonly Func<DateTimeOffset> _clock;
    private bool _recovering;
    private bool _recoveryAttachPending;
    /// <summary>
    /// Start-error fresh <c>/play</c> is in flight (never established). Chrome-only:
    /// must not set <see cref="_recovering"/> — pool actions treat that as same-stream recovery.
    /// </summary>
    private bool _awaitingFreshResolve;
    private int _sameStreamRetries;
    private DateTimeOffset? _lastSameStreamRetryAt;
    /// <summary>
    /// Player saw a non-HLS playlist body. At most one fresh <c>/play</c>; an empty
    /// scrape advances immediately (no multi-minute EmptyFreshPlay loop).
    /// </summary>
    private bool _malformedPlaylistRecovery;
    private bool _manifestCreationFailure;
    private bool _manifestCreationTimedOut;
    public SwitchBackSession SwitchBack { get; } = new();
    public bool SwitchBackEnabled { get; set; } = true;

    // Same-stream recovery of a SWITCH TARGET (a row we switched to that has not
    // played yet, with a last-good stream to fall back on). A failure that is not
    // confirmed dead retries the target first; if the budget runs out it reverts
    // to last good WITHOUT reporting or removing the target (docs "Failed switch").
    private bool _recoveringSwitch;

    // Audio-only detection (docs "Audio-only streams"). Per attach: Ready time, whether
    // the engine has shown a picture, and whether the session has confirmed it.
    private bool _videoConfirmed;
    private bool _videoSeen;
    private DateTimeOffset? _readyAt;

    // Feeds (m3u8 identity keys) that failed this cycle. A last-good stream whose feed
    // failed is never reverted to (docs "No loops").
    private readonly Dictionary<string, DateTimeOffset> _failedFeeds = new(StringComparer.OrdinalIgnoreCase);
    // Rows skipped as CDN unreachable (unreported, kept in the pool) since the
    // last Ready. A full lap of the pool with nothing playing closes the session
    // instead of cycling through blocked rows forever.
    private int _cdnUnreachableSkips;

    // The attach last moved on from with no verdict on it (CDN unreachable).
    private string? _abandonedUrl;

    public PlaybackSessionController(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Segments this player has fetched, for the no-replay rule. Adapters record every
    /// segment download here and hand it to each attach's <see cref="PlaylistReloadSession"/>
    /// so a same-URL reattach (or switch-back) never replays watched video.
    /// </summary>
    public PlayedSegmentMemory PlayedSegments { get; } = new();

    /// <summary>
    /// When true, Ready alone does not make a stream "working": it must also show a
    /// picture (<see cref="MediaEngineEventKind.VideoProbe"/> with video). A stream that is
    /// Ready for <see cref="NoVideoTimeout"/> with no picture fails with
    /// <see cref="PlaybackPolicy.NoVideoReason"/>, and only a stream with video becomes
    /// last good. Android turns it on (ExoPlayer raises READY for audio-only HLS).
    /// </summary>
    /// <remarks>Set through <see cref="EnableVideoConfirmation"/> (a method, so property-filling
    /// test fixtures never turn it on by accident).</remarks>
    public bool RequireVideoConfirmation { get; private set; }

    /// <summary>How long after Ready a stream may go without a picture. Default <see cref="PlaybackPolicy.NoVideoTimeout"/>.</summary>
    public TimeSpan NoVideoTimeout { get; private set; } = PlaybackPolicy.NoVideoTimeout;

    /// <summary>Turns on video confirmation (Android). <paramref name="noVideoTimeout"/> overrides the default 8s.</summary>
    public void EnableVideoConfirmation(TimeSpan? noVideoTimeout = null)
    {
        RequireVideoConfirmation = true;
        if (noVideoTimeout is { } t && t > TimeSpan.Zero)
            NoVideoTimeout = t;
    }

    /// <summary>
    /// Called when a stream fails for a stream reason, BEFORE the effects run (the pool's
    /// current row is still the failing one): (url, reason, feedFailed). Infrastructure
    /// failures never call it. <see cref="PlaybackPoolCommandActions"/> wires it to
    /// <see cref="Ports.IStreamSwitchingService.MarkTriedInCycle"/>.
    /// </summary>
    public Action<string?, string, bool>? StreamFailedInCycle { get; private set; }

    /// <summary>Called when the current stream confirms video (clears its tried mark).</summary>
    public Action<string?>? StreamConfirmedInCycle { get; private set; }

    /// <summary>
    /// True when the pool has a stream other than the current one that has not failed
    /// this cycle. Next and auto-advance only go to untried streams; when there is none
    /// the session stops instead of looping. Null means "assume yes" (old behaviour).
    /// </summary>
    public Func<bool>? UntriedStreamAvailableProvider { get; private set; }

    /// <summary>
    /// The same question for a failure that removes the current row, when a duplicate or newer answer
    /// hidden behind it takes its number. Null falls back to <see cref="UntriedStreamAvailableProvider"/>.
    /// </summary>
    public Func<bool>? UntriedAfterRemovalProvider { get; set; }

    /// <summary>Told each address the session hands to the player.</summary>
    public Action<string>? AttachStarted { get; private set; }

    /// <summary>Wires <see cref="AttachStarted"/> (a method, so property-filling fixtures leave it null).</summary>
    public void ConfigureAttachReport(Action<string>? started) => AttachStarted = started;

    /// <summary>Told, with true for Next, that the viewer is about to move.</summary>
    public Action<bool>? ViewerNavigating { get; private set; }

    /// <summary>Wires <see cref="ViewerNavigating"/> (a method, so property-filling fixtures leave it null).</summary>
    public void ConfigureViewerNavigation(Action<bool>? navigating) => ViewerNavigating = navigating;

    /// <summary>
    /// Wires the cycle sinks (a method, not setters, so property-filling fixtures leave them null).
    /// <see cref="PlaybackPoolCommandActions"/> calls it with the pool.
    /// </summary>
    public void ConfigureCycleTracking(
        Action<string?, string, bool>? streamFailed,
        Action<string?>? streamConfirmed,
        Func<bool>? untriedStreamAvailable)
    {
        StreamFailedInCycle = streamFailed;
        StreamConfirmedInCycle = streamConfirmed;
        UntriedStreamAvailableProvider = untriedStreamAvailable;
    }

    /// <summary>Told each tick that the stream is, or has just been, loading or stalling.</summary>
    public Action? PlaybackStrained { get; private set; }

    /// <summary>Told each tick that the stream has been playing without a stall.</summary>
    public Action? PlaybackHealthy { get; private set; }

    /// <summary>Wires <see cref="PlaybackStrained"/> (a method, so property-filling fixtures leave it null).</summary>
    public void ConfigureStrainReport(Action? strained, Action? healthy = null)
    {
        PlaybackStrained = strained;
        PlaybackHealthy = healthy;
    }

    /// <summary>True when <paramref name="url"/>'s feed failed this cycle.</summary>
    public bool IsFeedFailedInCycle(string? url)
    {
        var key = FeedKey(url);
        if (key.Length == 0 || !_failedFeeds.TryGetValue(key, out var at))
            return false;
        if (_clock() - at < PlaybackPolicy.FailedInCycleTtl)
            return true;
        _failedFeeds.Remove(key);
        return false;
    }

    /// <summary>
    /// Live pool size. When set, every engine event reads it first, so a stale
    /// count cannot close the session while the pool still has streams. Android
    /// used to sync only on user navigation: a count of 1 closed the player at
    /// 17:08:43 on 31 Oct 2026 with more streams in the pool.
    /// <see cref="PlaybackPoolCommandActions"/> wires it.
    /// </summary>
    public Func<int>? HealthyStreamCountProvider { get; set; }

    /// <summary>
    /// Whether the current pool entry holds a newer, untried answer for its page and chip, which
    /// takes the channel when the entry is removed.
    /// </summary>
    public Func<bool>? NewerAnswerProvider { get; set; }

    public PlaybackSessionSnapshot Snapshot => new()
    {
        State = _state,
        AttachGeneration = _attachGeneration,
        CurrentUrl = _currentUrl,
        LastGoodUrl = _lastGoodUrl,
        HasEstablishedPlayback = _hasEstablishedPlayback,
        IsPreparing = _isPreparing,
        UsedCachedUrl = _usedCachedUrl,
        CacheRetryUsed = _cacheRetryUsed,
        HealthyStreamCount = _healthyStreamCount,
        IsBuffering = _isBuffering,
        ConsecutiveDownloadFailures = _consecutiveDownloadFailures,
        IsRecovering = _recovering,
        IsRecoveringSwitch = _recoveringSwitch,
        IsAwaitingFreshResolve = _awaitingFreshResolve,
        IsManifestCreationFailure = _manifestCreationFailure,
        SameStreamRetries = _sameStreamRetries,
        IsVideoConfirmed = _videoConfirmed
    };

    public StreamMetricsWindow MetricsWindow => _metricsWindow;

    /// <summary>Host updates pool size whenever healthy streams change.</summary>
    public void SetHealthyStreamCount(int count) => _healthyStreamCount = Math.Max(0, count);

    /// <summary>
    /// The playing token was refreshed before it expired. Keep the same generation and
    /// the video confirmation so the audio-only guard does not trip.
    /// </summary>
    public void NoteRefreshedPlayingUrl(string url)
    {
        if (_state == PlaybackSessionState.Closed || !_hasEstablishedPlayback || string.IsNullOrWhiteSpace(url))
            return;
        _currentUrl = url;
        _lastGoodUrl = url;
    }

    /// <summary>
    /// Begin attaching a URL. Increments generation. Call before the OS engine Prepare/SetSource.
    /// </summary>
    public IReadOnlyList<PlaybackEffect> BeginAttach(string url, bool usedCachedUrl = false, bool force = false)
    {
        if (_state == PlaybackSessionState.Closed)
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Session closed")];

        // An address the session has moved on from is attached again, forced or not.
        var held = HasAbandoned(_currentUrl) ? null : _currentUrl;
        if (!force && !PlaybackPolicy.CanAttach(held, url, _isPreparing))
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Attach rejected")];

        var isRecoveryAttach = _recoveryAttachPending;
        _recoveryAttachPending = false;
        _awaitingFreshResolve = false;

        _attachGeneration++;
        var previousUrl = _currentUrl;
        _currentUrl = url;
        // A retry of the same stream keeps its stalled time; another stream starts with none.
        if (!isRecoveryAttach && !string.Equals(previousUrl, url, StringComparison.OrdinalIgnoreCase))
        {
            ResetStallClock();
            _pictureShownAt = null;
            // A new stream is loading: what the last one earned does not carry over (rule 16).
            if (previousUrl is not null)
                ReportStrain();
        }

        _leftForSlownessAt = null;
        _abandonedUrl = null;
        _playlistReload = null;
        _isPreparing = true;
        _isBuffering = false;
        _usedCachedUrl = usedCachedUrl;
        _consecutiveDownloadFailures = 0;
        _consecutiveRefusedDownloads = 0;
        _videoConfirmed = false;
        _videoSeen = false;
        _readyAt = null;
        // Cache retry flag is sticky for the stream attempt until established or failed start completes.
        AttachStarted?.Invoke(url);

        if (isRecoveryAttach && _recovering)
        {
            // Fresh /play for the SAME stream: this is not a switch. A failure goes
            // back to the retry budget, never to revert-to-last-good (the same row).
            _state = PlaybackSessionState.Buffering;
            _metricsWindow = new StreamMetricsWindow();
        }
        else
        {
            // Any other attach is a different stream (start, user Next or Prev,
            // advance after a fail), so it gets a fresh retry budget.
            ResetSameStreamRecovery(clearBudget: true);
            if (_hasEstablishedPlayback)
                _state = PlaybackSessionState.Switching;
            else
                _state = PlaybackSessionState.Starting;
        }

        return
        [
            new PlaybackEffect(PlaybackEffectKind.Attach, Url: url, Generation: _attachGeneration)
        ];
    }

    public IReadOnlyList<PlaybackEffect> Handle(MediaEngineEvent engineEvent)
    {
        if (_state == PlaybackSessionState.Closed)
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Session closed")];

        RefreshHealthyStreamCount();

        if (IsLeavingSlowStream && IgnoreFromLeftStream(engineEvent))
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Leaving a slow stream")];

        return engineEvent.Kind switch
        {
            MediaEngineEventKind.Ready => OnReady(engineEvent),
            MediaEngineEventKind.BufferingChanged => OnBuffering(engineEvent),
            MediaEngineEventKind.MetricsSample => OnMetrics(engineEvent),
            MediaEngineEventKind.Error => OnError(engineEvent),
            MediaEngineEventKind.Ended => OnEnded(engineEvent),
            MediaEngineEventKind.UserNext => OnUserNavigate(next: true),
            MediaEngineEventKind.UserPrevious => OnUserNavigate(next: false),
            MediaEngineEventKind.UserClose => OnUserClose(),
            MediaEngineEventKind.UserReportBad => OnUserReportBad(engineEvent.Message),
            MediaEngineEventKind.VideoProbe => OnVideoProbe(engineEvent),
            MediaEngineEventKind.StallCheck => OnStallCheck(engineEvent),
            _ => [new PlaybackEffect(PlaybackEffectKind.None)]
        };
    }

    public IReadOnlyList<PlaybackEffect> NotifyFreshResolveUnavailable(string? reason = null)
    {
        if (_state == PlaybackSessionState.Closed)
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Session closed")];
        if (IsLeavingSlowStream)
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Leaving a slow stream")];

        RefreshHealthyStreamCount();
        var message = reason ?? "Fresh M3U8 unavailable";

        if (_recovering && _recoveringSwitch && _hasEstablishedPlayback)
        {
            // A switch target's fresh /play came back empty: spend an attempt; when
            // the budget is gone go back to last good, keeping the target unreported.
            // Malformed-playlist recovery: one empty is enough — revert now.
            _recoveryAttachPending = false;
            if (_malformedPlaylistRecovery)
                return RevertSwitchKeepingTarget(message);
            var retry = TryRecoverSameStream(message, PlaybackErrorKind.TokenOrPlaylistInvalid);
            return retry ?? RevertSwitchKeepingTarget(message);
        }

        if (_recovering && _hasEstablishedPlayback)
        {
            // A same-stream fresh /play came back empty. That can be a slow service
            // or an unsigned playlist sampled before the signed one. Keep scraping
            // a little longer, then move on without reporting or removing the row:
            // the channel was playing, so an empty scrape is not proof it is dead.
            // Exception: non-HLS body already proved the cached URL unusable — do not
            // burn ~20s LocalService scrapes (TV black screen 4 Nov 2026 ~100s).
            _recoveryAttachPending = false;
            if (_malformedPlaylistRecovery)
                return KeepUnresolvedPlayAndMoveOn(message);
            var retry = TryRecoverSameStream(
                message,
                PlaybackErrorKind.TokenOrPlaylistInvalid,
                PlaybackPolicy.MaxSameStreamRetries + PlaybackPolicy.EmptyFreshPlayExtraAttempts);
            return retry ?? KeepUnresolvedPlayAndMoveOn(message);
        }

        // Host tried RetryFreshResolve but got nothing / same URL — treat as failed start.
        _cacheRetryUsed = true;
        return FailStartOrAdvance(message);
    }

    /// <summary>
    /// A fresh <c>/play</c> (start retry or same-stream retry) could not get a
    /// verdict from the local service even after
    /// <see cref="InfrastructureRetryPolicy.FreshResolveDelays"/>: unreachable,
    /// timed out, its own 5xx, MP disabled or auth. That says nothing about the
    /// stream, so unlike <see cref="NotifyFreshResolveUnavailable"/> there is no
    /// ReportFailed, no RemoveCurrentFromPool and no same-stream budget spent.
    /// The session closes with <see cref="PlaybackCloseReasons.LocalServiceUnavailable"/>
    /// and the orchestrator defers: every row stays in the pool, unreported.
    /// It does not advance: the next row needs the same service, and a no-remove
    /// advance could ping-pong between rows.
    /// </summary>
    public IReadOnlyList<PlaybackEffect> NotifyFreshResolveInfrastructureUnavailable(string? reason = null)
    {
        if (_state == PlaybackSessionState.Closed)
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Session closed")];

        if (_recoveringSwitch && _hasEstablishedPlayback && HasEligibleLastGood())
        {
            // Retrying a switch target and the service is unreachable: nothing was
            // learned about either stream. Keep watching last good, report nothing.
            return RevertSwitchKeepingTarget(PlaybackCloseReasons.Infrastructure(reason), clearTargetUrl: false);
        }

        return CloseForInfrastructure(reason);
    }

    private List<PlaybackEffect> CloseForInfrastructure(string? reason)
    {
        ResetSameStreamRecovery(clearBudget: true);
        _isPreparing = false;
        _state = PlaybackSessionState.Failed;
        var message = PlaybackCloseReasons.Infrastructure(reason);
        return
        [
            new PlaybackEffect(PlaybackEffectKind.Stop, Reason: message),
            new PlaybackEffect(PlaybackEffectKind.CloseSession, Reason: message)
        ];
    }

    /// <summary>
    /// The pool row about to be attached resolved (at <c>/play</c>) to a feed that already
    /// failed this cycle: sportylive, alxsports ch-9 and smlbn all resolved to premium261
    /// (audio only) on 31 Oct 2026. It is the same failure, so the row is skipped and
    /// dropped without being played or reported, and the session moves to the next untried
    /// stream (or stops when there is none).
    /// </summary>
    public IReadOnlyList<PlaybackEffect> NotifyDuplicateOfFailed(string reason)
    {
        if (_state == PlaybackSessionState.Closed)
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Session closed")];

        RefreshHealthyStreamCount();
        ResetSameStreamRecovery(clearBudget: true);
        _isPreparing = false;
        // Row only: the feed is already marked.
        NotifyFailedInCycle(null, reason, feedFailed: false);

        var effects = new List<PlaybackEffect>
        {
            new(PlaybackEffectKind.ClearResolvedUrl, Reason: reason),
            new(PlaybackEffectKind.RemoveCurrentFromPool, Reason: reason)
        };
        _healthyStreamCount = CountAfterRemovingCurrent();
        if (_healthyStreamCount >= 1 && HasUntriedReplacement())
        {
            effects.Add(new PlaybackEffect(PlaybackEffectKind.AdvanceToNext, Reason: reason));
            return effects;
        }

        effects.AddRange(StopWithNothingUntried(reason));
        return effects;
    }

    /// <summary>
    /// The pool has nothing untried to attach. Go back to a last-good stream that showed
    /// video and has not failed, or stop with <see cref="PlaybackPolicy.NoWorkingStreamReason"/>.
    /// </summary>
    public IReadOnlyList<PlaybackEffect> NotifyNoUntriedStream()
    {
        if (_state == PlaybackSessionState.Closed)
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Session closed")];
        ResetSameStreamRecovery(clearBudget: true);
        _isPreparing = false;
        return StopWithNothingUntried(PlaybackPolicy.NoWorkingStreamReason);
    }

    private List<PlaybackEffect> StopWithNothingUntried(string reason)
    {
        // Left as CDN unreachable, so nothing of it is in the player: there is no picture to stay on
        // (Client#538). Closing this way keeps every row and has them rechecked.
        // Whether or not it ever showed video; a different, still eligible last good is gone back to.
        if (HasAbandoned(_currentUrl) && (!HasEligibleLastGood() || HasAbandoned(_lastGoodUrl)))
        {
            _state = PlaybackSessionState.Failed;
            return [new PlaybackEffect(PlaybackEffectKind.CloseSession, Reason: $"{PlaybackCloseReasons.CdnUnreachable}: {reason}")];
        }

        if (HasEligibleLastGood())
        {
            // Already on it (it is still playing): keep watching it.
            if (string.Equals(_lastGoodUrl, _currentUrl, StringComparison.OrdinalIgnoreCase))
                return [new PlaybackEffect(PlaybackEffectKind.None, Reason: PlaybackPolicy.NoOtherWorkingStreamText)];
            return [RevertToLastGoodEffect($"No untried stream - back to last good. ({reason})")];
        }

        _state = PlaybackSessionState.Failed;
        return [new PlaybackEffect(PlaybackEffectKind.CloseSession, Reason: PlaybackPolicy.NoWorkingStreamReason)];
    }

    /// <summary>
    /// Windows AdaptiveMediaSource download failures. After
    /// <see cref="PlaybackPolicy.MaxConsecutiveDownloadFailures"/> this is a hard Error.
    /// </summary>
    /// <param name="statusCode">HTTP status of the failed download (0 when unknown).
    /// <see cref="PlaybackPolicy.MaxConsecutiveRefusedDownloads"/> refused (401/403) ones in a
    /// row are a hard Error at once: Windows 13 Nov 2026, every fhlsport955 segment of three
    /// V2 chips was 403 and the black screen lasted until Media Foundation gave up (~5s).</param>
    public IReadOnlyList<PlaybackEffect> NotifyDownloadFailure(string? reason = null, int statusCode = 0)
    {
        if (_state == PlaybackSessionState.Closed)
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Session closed")];
        if (IsLeavingSlowStream)
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Leaving a slow stream")];

        RefreshHealthyStreamCount();
        _consecutiveDownloadFailures++;
        _consecutiveRefusedDownloads = PlaybackPolicy.IsRefusedStatus(statusCode) ? _consecutiveRefusedDownloads + 1 : 0;
        if (!PlaybackPolicy.IsHardDownloadFailure(_consecutiveDownloadFailures, _consecutiveRefusedDownloads))
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Download failure below threshold")];

        var refused = _consecutiveRefusedDownloads >= PlaybackPolicy.MaxConsecutiveRefusedDownloads;
        var message = refused
            ? PlaybackPolicy.RefusedDownloadReason(statusCode) + (string.IsNullOrWhiteSpace(reason) ? string.Empty : $": {reason}")
            : reason ?? "Consecutive download failures";
        return OnError(new MediaEngineEvent
        {
            Kind = MediaEngineEventKind.Error,
            Generation = _attachGeneration,
            Message = message
        });
    }

    /// <summary>
    /// An index-driven switch that started outside the engine event path replaces any same-stream
    /// retry in flight. It says nothing about the switch-back: an automatic advance takes this path
    /// too (Client#521). The viewer's Next/Previous cancels that.
    /// </summary>
    public void CancelSameStreamRecovery() => ResetSameStreamRecovery(clearBudget: true);

    /// <summary>
    /// A successful segment/manifest download resets the consecutive-failure counter.
    /// </summary>
    public void NotifyDownloadSuccess()
    {
        _consecutiveDownloadFailures = 0;
        _consecutiveRefusedDownloads = 0;
    }

    public void Reset()
    {
        _state = PlaybackSessionState.Idle;
        _attachGeneration = 0;
        _currentUrl = null;
        _lastGoodUrl = null;
        _hasEstablishedPlayback = false;
        _isPreparing = false;
        _usedCachedUrl = false;
        _cacheRetryUsed = false;
        _healthyStreamCount = 0;
        _isBuffering = false;
        _consecutiveDownloadFailures = 0;
        _consecutiveRefusedDownloads = 0;
        _metricsWindow = new StreamMetricsWindow();
        _videoConfirmed = false;
        _videoSeen = false;
        _readyAt = null;
        _failedFeeds.Clear();
        ResetStallClock();
        _pictureShownAt = null;
        _leftForSlownessAt = null;
        _playlistReload = null;
        ResetSameStreamRecovery(clearBudget: true);
    }

    private IReadOnlyList<PlaybackEffect> OnReady(MediaEngineEvent e)
    {
        if (!PlaybackPolicy.IsCurrentGeneration(Snapshot, e.Generation))
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Stale Ready")];

        _isPreparing = false;
        _isBuffering = false;
        _hasEstablishedPlayback = true;
        _cacheRetryUsed = false;
        _usedCachedUrl = false;
        _consecutiveDownloadFailures = 0;
        _consecutiveRefusedDownloads = 0;
        _cdnUnreachableSkips = 0;
        _state = PlaybackSessionState.Playing;
        // The retry worked. The budget refills once SameStreamRetryWindow passes
        // with no error.
        _recovering = false;
        _recoveryAttachPending = false;
        _awaitingFreshResolve = false;
        _recoveringSwitch = false;

        if (!RequireVideoConfirmation)
        {
            // Hosts without video confirmation (Apple, or a host that has not
            // called EnableVideoConfirmation): Ready is the picture, so it is also
            // the "stream confirmed" moment. Without this the pool never cleared
            // tried-this-cycle marks there and the switch counter/trace
            // (IStreamSwitchingService.PlayingConfirmed) never saw a switch (Windows log
            // 13 Nov 2026 19:41:28: LiveStreams played, from_row stayed techydeals).
            _pictureShownAt ??= _clock();
            _lastGoodUrl = _currentUrl;
            var key = FeedKey(_currentUrl);
            if (key.Length > 0)
                _failedFeeds.Remove(key);
            try { StreamConfirmedInCycle?.Invoke(_currentUrl); }
            catch { /* the pool mark is advisory */ }
            return
            [
                new PlaybackEffect(PlaybackEffectKind.MarkEstablished, Url: _currentUrl, Generation: _attachGeneration),
                new PlaybackEffect(PlaybackEffectKind.ReportWorking, Url: _currentUrl, Generation: _attachGeneration)
            ];
        }

        // Ready is not "working" yet: ExoPlayer raises READY for an audio-only HLS feed
        // (premium261, 0x0, looping AAC). Last good and ReportWorking wait for a picture.
        _readyAt ??= _clock();
        var effects = new List<PlaybackEffect>
        {
            new(PlaybackEffectKind.MarkEstablished, Url: _currentUrl, Generation: _attachGeneration)
        };
        if (!_videoConfirmed && _videoSeen)
            ConfirmVideo(effects);
        return effects;
    }

    private IReadOnlyList<PlaybackEffect> OnVideoProbe(MediaEngineEvent e)
    {
        if (!PlaybackPolicy.IsCurrentGeneration(Snapshot, e.Generation))
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Stale VideoProbe")];

        if (!RequireVideoConfirmation || _videoConfirmed)
            return [new PlaybackEffect(PlaybackEffectKind.None)];

        if (e.HasVideo == true)
        {
            _videoSeen = true;
            if (_readyAt is null || _isPreparing)
                return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Video before Ready")];
            var effects = new List<PlaybackEffect>();
            ConfirmVideo(effects);
            return effects;
        }

        // Sound but no picture. Wait out a same-stream retry or a prepare first.
        if (_recovering || _isPreparing || _state is not (PlaybackSessionState.Playing or PlaybackSessionState.Buffering))
            return [new PlaybackEffect(PlaybackEffectKind.None)];

        if (!PlaybackPolicy.HasNoVideoTimedOut(_readyAt, _clock(), NoVideoTimeout))
            return [new PlaybackEffect(PlaybackEffectKind.None)];

        return FailNoVideo();
    }

    /// <summary>
    /// The stream played for <see cref="NoVideoTimeout"/> with no picture. It is a stream
    /// failure: reported failed (never working), its feed is marked failed for the cycle,
    /// and the session goes back to a last good stream with video, or on to the next
    /// untried stream. It is not retried: a reload gives the same audio-only feed.
    /// </summary>
    private List<PlaybackEffect> FailNoVideo()
    {
        var reason = PlaybackPolicy.NoVideoReason;
        _readyAt = null;
        ResetSameStreamRecovery(clearBudget: true);
        if (HasEligibleLastGood() && !SameFeed(_lastGoodUrl, _currentUrl))
            return FailSwitchAndRevert(reason);
        return FailEstablishedOrAdvance(reason);
    }

    private void ConfirmVideo(List<PlaybackEffect> effects)
    {
        _videoConfirmed = true;
        _pictureShownAt ??= _clock();
        _lastGoodUrl = _currentUrl;
        var key = FeedKey(_currentUrl);
        if (key.Length > 0)
            _failedFeeds.Remove(key);
        try { StreamConfirmedInCycle?.Invoke(_currentUrl); }
        catch { /* the pool mark is advisory */ }
        effects.Add(new PlaybackEffect(PlaybackEffectKind.ReportWorking, Url: _currentUrl, Generation: _attachGeneration));
    }

    /// <summary>
    /// Adds up the time the viewer has spent looking at no moving picture: loading, buffering or
    /// waiting on a retry. Over <see cref="PlaybackPolicy.StallSwitchLimit"/> (or
    /// <see cref="PlaybackPolicy.FirstLoadLimit"/> before the first picture) the session leaves the
    /// stream, provided there is another one to go to. Without one it keeps trying.
    /// </summary>
    private IReadOnlyList<PlaybackEffect> OnStallCheck(MediaEngineEvent e)
    {
        if (!PlaybackPolicy.IsCurrentGeneration(Snapshot, e.Generation)
            || _state is PlaybackSessionState.Idle or PlaybackSessionState.Failed or PlaybackSessionState.Closed)
            return [new PlaybackEffect(PlaybackEffectKind.None)];

        var now = _clock();
        if (_leftForSlownessAt is { } leftAt)
        {
            ReportStrain();
            if (now - leftAt < PlaybackPolicy.SlowSwitchRearmDelay)
                return [new PlaybackEffect(PlaybackEffectKind.None)];

            // Nothing was attached: the switch failed. Time this stream again.
            _leftForSlownessAt = null;
            ResetStallClock();
        }

        var gap = _lastStallCheck is { } last ? now - last : TimeSpan.Zero;
        _lastStallCheck = now;
        // A long silence means the app was away: what it had counted is stale.
        if (gap > PlaybackPolicy.StallWindow / 3)
            _stalls.Clear();
        if (gap > PlaybackPolicy.StallCheckMaxGap)
            gap = PlaybackPolicy.StallCheckMaxGap;

        var stalled = _isPreparing || _isBuffering || _recovering || _awaitingFreshResolve;
        if (stalled && gap > TimeSpan.Zero)
            _stalls.Enqueue((now, gap));
        while (_stalls.Count > 0 && now - _stalls.Peek().At >= PlaybackPolicy.StallWindow)
            _stalls.Dequeue();

        // A first load has its own, longer limit. Once the picture is up, only the stalls since
        // then count, so a slow start does not leave a brief rebuffer over the limit.
        var limit = _pictureShownAt is null ? PlaybackPolicy.FirstLoadLimit : PlaybackPolicy.StallSwitchLimit;
        var total = TimeSpan.Zero;
        foreach (var (at, duration) in _stalls)
        {
            if (_pictureShownAt is null || at > _pictureShownAt)
                total += duration;
        }

        if (stalled || _stalls.Count > 0)
            ReportStrain();
        else
            ReportHealthy();

        if (!stalled || total < limit || _healthyStreamCount <= 1
            || !(HasUntriedStream() || (_playlistReload?.FirstUnresolvedFailureAt is not null && HasNewerAnswer())))
            return [new PlaybackEffect(PlaybackEffectKind.None)];

        return LeaveSlowStream();
    }

    /// <summary>The session has asked to switch away from a slow stream and nothing has attached yet.</summary>
    public bool IsLeavingSlowStream => _leftForSlownessAt is not null;

    /// <summary>
    /// Whether the session has moved on from <paramref name="url"/> with nothing of it left in the
    /// player (CDN unreachable, unmarked). A stream left for slowness stays attached until the next
    /// one is ready, so it does not count.
    /// </summary>
    public bool HasAbandoned(string? url)
        => !string.IsNullOrWhiteSpace(url)
           && string.Equals(_abandonedUrl, url, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The one answer, for every head, to whether the player already has <paramref name="url"/> when
    /// it is playing <paramref name="playingUrl"/>, so that switching to it does nothing. An address
    /// the session has moved on from is not in the player.
    /// </summary>
    public bool IsInPlayer(string? playingUrl, string? url)
        => !HasAbandoned(playingUrl)
           && !string.IsNullOrWhiteSpace(url)
           && string.Equals(playingUrl, url, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The host's playlist reload facts for the current attach, so a stream left during a reload
    /// outage can be returned to (switch-back).
    /// </summary>
    public void TrackPlaylistReload(PlaylistReloadSession reload) => _playlistReload = reload;

    /// <summary>
    /// The left stream stays attached until the next one is ready. Its failures must not reload
    /// it, or remove whatever row the pool has moved on to. Only its picture state is noted, so
    /// that a switch that never lands is timed again.
    /// </summary>
    private bool IgnoreFromLeftStream(MediaEngineEvent e)
    {
        switch (e.Kind)
        {
            case MediaEngineEventKind.Ready:
                _isPreparing = false;
                _isBuffering = false;
                return true;
            case MediaEngineEventKind.BufferingChanged:
                _isBuffering = e.IsBuffering == true;
                return true;
            case MediaEngineEventKind.Error:
            case MediaEngineEventKind.Ended:
                _isBuffering = true;
                return true;
            case MediaEngineEventKind.MetricsSample:
            case MediaEngineEventKind.VideoProbe:
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Too slow is not dead: nothing is reported and the row stays in the pool under its
    /// channel number. It is skipped for this cycle and its URL cleared, so a later visit
    /// gets a fresh <c>/play</c>. The stream is not reloaded, which would replay footage.
    /// </summary>
    private List<PlaybackEffect> LeaveSlowStream()
    {
        var reason = PlaybackPolicy.TooSlowReason;
        ResetStallClock();

        // Its playlist is failing to reload: this is an outage, so arrange to come back.
        if (_playlistReload?.FirstUnresolvedFailureAt is not null && CanSwitchAwayFromCdnUnreachable())
        {
            // The slow stream stays in the player until another is ready: leaving it abandons nothing.
            var abandoned = _abandonedUrl;
            var outage = KeepCdnUnreachableAndMoveOn(reason);
            _abandonedUrl = abandoned;
            _leftForSlownessAt = _clock();
            _isBuffering = true;
            return outage;
        }

        ResetSameStreamRecovery(clearBudget: true);
        NotifyFailedInCycle(_currentUrl, reason, feedFailed: false);
        _leftForSlownessAt = _clock();
        // The next attach must not be refused as "already preparing"; this one still counts as
        // stalled if nothing replaces it.
        _isPreparing = false;
        _isBuffering = true;
        _awaitingFreshResolve = false;
        _cacheRetryUsed = false;
        // With no last good to go back to, the next stream is a fresh start and gets the
        // start retry rather than being removed on its first error.
        if (!HasEligibleLastGood())
            _hasEstablishedPlayback = false;
        return
        [
            new PlaybackEffect(PlaybackEffectKind.ClearResolvedUrl, Url: _currentUrl, Reason: reason),
            new PlaybackEffect(PlaybackEffectKind.AdvanceToNext, Reason: reason)
        ];
    }

    private void ReportStrain()
    {
        try { PlaybackStrained?.Invoke(); }
        catch { /* advisory: testing priority must never affect playback */ }
    }

    private void ReportHealthy()
    {
        try { PlaybackHealthy?.Invoke(); }
        catch { /* advisory: testing priority must never affect playback */ }
    }

    private void ResetStallClock()
    {
        _stalls.Clear();
        _lastStallCheck = null;
    }

    private IReadOnlyList<PlaybackEffect> OnBuffering(MediaEngineEvent e)
    {
        if (!PlaybackPolicy.IsCurrentGeneration(Snapshot, e.Generation))
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Stale Buffering")];

        var buffering = e.IsBuffering == true;
        _isBuffering = buffering;

        var effects = new List<PlaybackEffect>
        {
            new(PlaybackEffectKind.RaiseBuffering, Reason: buffering ? "buffering" : "not-buffering", Generation: e.Generation)
        };

        if (buffering && _state is PlaybackSessionState.Playing or PlaybackSessionState.Buffering)
        {
            _state = PlaybackSessionState.Buffering;
            _metricsWindow.AddBufferingEvent();
            if (e.BitrateKbps is int br)
                _metricsWindow.AddBitrate(br);

            if (!_recovering && PlaybackPolicy.IsHealthDeclined(_metricsWindow))
                effects.AddRange(DeclineOrRecover("Health declined (buffering)"));
        }
        else if (!buffering && _state == PlaybackSessionState.Buffering && _hasEstablishedPlayback)
        {
            _state = PlaybackSessionState.Playing;
        }

        return effects;
    }

    private IReadOnlyList<PlaybackEffect> OnMetrics(MediaEngineEvent e)
    {
        if (!PlaybackPolicy.IsCurrentGeneration(Snapshot, e.Generation))
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Stale Metrics")];

        _metricsWindow.ResetIfExpired();
        if (e.BitrateKbps is int br)
            _metricsWindow.AddBitrate(br);
        if (e.IsBuffering == true)
            _metricsWindow.AddBufferingEvent();

        if (_hasEstablishedPlayback &&
            !_recovering &&
            _state is PlaybackSessionState.Playing or PlaybackSessionState.Buffering &&
            PlaybackPolicy.IsHealthDeclined(_metricsWindow))
        {
            return DeclineOrRecover("Health declined (metrics)");
        }

        return [new PlaybackEffect(PlaybackEffectKind.None)];
    }

    private IReadOnlyList<PlaybackEffect> OnError(MediaEngineEvent e)
    {
        // Hosts must not raise Error for ExoPlayer null "error cleared" callbacks.
        if (!PlaybackPolicy.IsCurrentGeneration(Snapshot, e.Generation))
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Stale Error")];

        _isPreparing = false;
        _metricsWindow.AddError();

        var reason = string.IsNullOrWhiteSpace(e.Message) ? "Playback error" : e.Message;
        var kind = PlaybackPolicy.ClassifyPlaybackError(reason);
        if (PlaybackPolicy.IsMalformedPlaylistBody(reason))
            _malformedPlaylistRecovery = true;
        _manifestCreationFailure = PlaybackPolicy.IsManifestCreationFailure(reason);
        _manifestCreationTimedOut = PlaybackPolicy.IsManifestCreationTimeout(reason);

        // A switch target that is already being retried errored again: keep
        // retrying it within the budget; dead reports and removes it; an empty
        // budget goes back to last good and keeps the target, unreported.
        if (_recoveringSwitch && _recovering && _hasEstablishedPlayback)
        {
            if (kind == PlaybackErrorKind.ConfirmedDead)
                return FailSwitchAndRevert(reason);
            return TryRecoverSameStream(reason, kind) ?? RevertSwitchKeepingTarget(reason);
        }

        // The stream that is playing (or a same-stream retry of it) errored:
        // retry it before switching away. Only a confirmed-dead error, or an
        // empty budget, switches.
        if (_hasEstablishedPlayback
            && (_recovering || _state is PlaybackSessionState.Playing or PlaybackSessionState.Buffering))
        {
            // Non-HLS body (Hadcrack / Matchix decoy, expired playlist HTML): a
            // same-URL reload is useless, and a fresh /play wait is a black screen
            // (Bravia 8 Nov 2026 — closed to home after the wait). When another
            // pool row is available, cut over now via AdvanceToNext (host uses the
            // make-before-break Next path / AttachCached when prewarmed).
            RefreshHealthyStreamCount();
            if (PlaybackPolicy.IsMalformedPlaylistBody(reason)
                && _healthyStreamCount > 1
                && (HasUntriedStream() || HasNewerAnswer()))
            {
                return KeepUnresolvedPlayAndMoveOn(reason);
            }

            // CDN unreachable mid-play: option 1 already retried the playlist in
            // the fetch layer. A same-URL reload or a fresh /play restarts at the
            // live offset and re-shows watched segments ("like the Matrix"), so
            // switch to another row instead and let option 2 return. Only a lone
            // row (nothing to switch to) still gets the same-stream retries.
            if (kind == PlaybackErrorKind.CdnUnreachable && CanSwitchAwayFromCdnUnreachable())
                return KeepCdnUnreachableAndMoveOn(reason);

            return TryRecoverSameStream(reason, kind) ?? FailEstablishedOrAdvance(reason);
        }

        if (PlaybackPolicy.ShouldRevertAfterFailedSwitch(Snapshot) && HasEligibleLastGood())
        {
            // Same classification as an established stream: only a confirmed-dead
            // switch target is reported and removed. A token/playlist blip ("Input
            // does not start with the #EXTM3U header") or a transient error retries
            // the target first (reload, then fresh /play). 4Kstream was dropped on
            // its first #EXTM3U blip at 20:26:20 UK on 31 Oct 2026 after playing 1080p.
            if (kind == PlaybackErrorKind.ConfirmedDead)
                return FailSwitchAndRevert(reason);

            var retry = TryRecoverSameStream(reason, kind);
            if (retry != null)
            {
                _recoveringSwitch = true;
                return retry;
            }

            return RevertSwitchKeepingTarget(reason);
        }

        // Established but still Switching should have hit ShouldRevert; if last-good missing, advance.
        if (_hasEstablishedPlayback)
            return FailEstablishedOrAdvance(reason);

        // A build timeout names an unreachable host: a fresh /play would return the same
        // host, so go straight to FailStartOrAdvance (CdnUnreachable: kept, unreported).
        if (!_manifestCreationTimedOut && PlaybackPolicy.ShouldRetryFreshOnStartError(Snapshot, kind))
        {
            // Retry first, report later: ReportFailed is sent only if this retry
            // also fails (FailStartOrAdvance). A token rejected once is not a dead stream.
            // Chrome bit only — do NOT set _recovering / _recoveryAttachPending: those mean
            // established same-stream recovery (pool accepts unchanged URL, BeginAttach stays
            // Buffering). Player is Error with no prepare until AttachEngine.
            _cacheRetryUsed = true;
            _awaitingFreshResolve = true;
            _isPreparing = false;
            return
            [
                new PlaybackEffect(PlaybackEffectKind.ClearResolvedUrl, Url: _currentUrl, Reason: reason),
                new PlaybackEffect(PlaybackEffectKind.RetryFreshResolve, Url: _currentUrl, Reason: reason, Generation: _attachGeneration)
            ];
        }

        return FailStartOrAdvance(reason);
    }

    private IReadOnlyList<PlaybackEffect> OnEnded(MediaEngineEvent e)
    {
        if (!PlaybackPolicy.IsCurrentGeneration(Snapshot, e.Generation))
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Stale Ended")];

        // End-of-stream: do not auto-advance by default (matches Android listener today).
        _isPreparing = false;
        return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Playback ended")];
    }

    private IReadOnlyList<PlaybackEffect> OnUserNavigate(bool next)
    {
        // Never mark bad on user navigation.
        if (!PlaybackPolicy.CanUserNavigate(Snapshot, _healthyStreamCount))
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: "Navigate not allowed")];

        // Before asking what is left: the viewer may go to a channel that was only too slow.
        try { ViewerNavigating?.Invoke(next); }
        catch { /* the pool mark is advisory */ }

        // Every other stream failed this cycle: stay put (Back still closes) instead of
        // cycling back onto a stream that already failed.
        if (!HasUntriedStream())
            return [new PlaybackEffect(PlaybackEffectKind.None, Reason: PlaybackPolicy.NoOtherWorkingStreamText)];

        // The user picked another stream, so drop any same-stream retry and
        // cancel auto-return to a recovering row.
        SwitchBack.Cancel(next ? "User next" : "User previous");
        ResetSameStreamRecovery(clearBudget: true);

        // Abandon a stuck/in-flight prepare so BeginAttach for the next URL is allowed.
        // Without this, CanAttach(isPreparing: true) rejects the index-driven switch
        // after AdvanceToNext (Android TV: toast only, player never changes).
        _isPreparing = false;

        return
        [
            new PlaybackEffect(
                next ? PlaybackEffectKind.AdvanceToNext : PlaybackEffectKind.AdvanceToPrevious,
                Reason: next ? "User next" : "User previous")
        ];
    }

    private IReadOnlyList<PlaybackEffect> OnUserClose()
    {
        _state = PlaybackSessionState.Closed;
        _isPreparing = false;
        return
        [
            new PlaybackEffect(PlaybackEffectKind.Stop),
            new PlaybackEffect(PlaybackEffectKind.CloseSession, Reason: PlaybackCloseReasons.UserClosed)
        ];
    }

    private IReadOnlyList<PlaybackEffect> OnUserReportBad(string? reason)
    {
        var message = reason ?? "User reported bad stream";
        NotifyFailedInCycle(_currentUrl, message, PlaybackPolicy.FailureMarksFeed(message));
        var effects = new List<PlaybackEffect>
        {
            new(PlaybackEffectKind.ReportFailed, Reason: message, Generation: _attachGeneration),
            new(PlaybackEffectKind.ClearResolvedUrl, Url: _currentUrl, Reason: message),
            new(PlaybackEffectKind.RemoveCurrentFromPool, Reason: message)
        };

        var remaining = CountAfterRemovingCurrent();
        _healthyStreamCount = remaining;

        if (remaining >= 1 && HasUntriedReplacement())
        {
            effects.Add(new PlaybackEffect(PlaybackEffectKind.AdvanceToNext, Reason: message));
        }
        else if (remaining >= 1)
        {
            effects.AddRange(StopWithNothingUntried(message));
        }
        else
        {
            _state = PlaybackSessionState.Failed;
            effects.Add(new PlaybackEffect(PlaybackEffectKind.CloseSession, Reason: message));
        }

        return effects;
    }

    /// <summary>
    /// Plans the next same-stream retry, or returns null when the error is
    /// confirmed dead or the budget is empty (the caller then switches). Nothing
    /// is reported while retrying.
    /// </summary>
    private List<PlaybackEffect>? TryRecoverSameStream(
        string reason,
        PlaybackErrorKind kind,
        int maxAttempts = PlaybackPolicy.MaxSameStreamRetries)
    {
        var now = _clock();
        if (!_recovering && PlaybackPolicy.ShouldResetSameStreamRetries(_lastSameStreamRetryAt, now))
            _sameStreamRetries = 0;

        // Non-HLS body: one fresh /play only (reload of the same bytes is useless).
        if (_malformedPlaylistRecovery)
            maxAttempts = Math.Min(maxAttempts, 1);

        // The source never built in time: the same host is still unreachable, so neither a
        // reload nor a fresh /play can help. Switch (or revert) now.
        if (_manifestCreationTimedOut)
            maxAttempts = 0;

        if (kind == PlaybackErrorKind.ConfirmedDead || _sameStreamRetries >= maxAttempts)
            return null;

        _sameStreamRetries++;
        _lastSameStreamRetryAt = now;
        _recovering = true;
        // Every failure past the threshold re-enters OnError. Without this reset,
        // one burst of segment failures burned the whole budget in a single tick.
        _consecutiveDownloadFailures = 0;
        _consecutiveRefusedDownloads = 0;
        _isBuffering = true;
        _state = PlaybackSessionState.Buffering;
        _metricsWindow = new StreamMetricsWindow();

        var attempt = _sameStreamRetries;
        var label = $"Same-stream retry {attempt}/{maxAttempts}";
        var effects = new List<PlaybackEffect>
        {
            new(PlaybackEffectKind.RaiseBuffering, Reason: "buffering", Generation: _attachGeneration)
        };

        var step = PlaybackPolicy.NextSameStreamRetryStep(kind, attempt);
        if (step == SameStreamRetryStep.ReloadPlaylist && !string.IsNullOrWhiteSpace(_currentUrl))
        {
            // Re-attach the same URL in the same generation. A Ready or Error from
            // the reload counts for this stream, like a revert.
            _isPreparing = true;
            effects.Add(new PlaybackEffect(
                PlaybackEffectKind.Attach,
                Url: _currentUrl,
                Reason: $"{label}: reload playlist ({reason})",
                Generation: _attachGeneration));
            return effects;
        }

        _isPreparing = false;
        _recoveryAttachPending = true;
        effects.Add(new PlaybackEffect(
            PlaybackEffectKind.RetryFreshResolve,
            Url: _currentUrl,
            Reason: $"{label}: fresh /play ({reason})",
            Generation: _attachGeneration));
        return effects;
    }

    /// <summary>
    /// A health decline (too much buffering, low bitrate) gets one playlist
    /// reload, which clears a stale live window. A stream that is still
    /// degraded after that is declined and switched; it isn't worth three
    /// retries of a bad picture.
    /// </summary>
    private List<PlaybackEffect> DeclineOrRecover(string reason)
        => TryRecoverSameStream(reason, PlaybackErrorKind.Transient, PlaybackPolicy.MaxHealthDeclineRetries)
           ?? FailEstablishedOrAdvance(reason);

    private void ResetSameStreamRecovery(bool clearBudget)
    {
        _recovering = false;
        _recoveryAttachPending = false;
        _awaitingFreshResolve = false;
        _recoveringSwitch = false;
        _malformedPlaylistRecovery = false;
        _manifestCreationFailure = false;
        _manifestCreationTimedOut = false;
        if (clearBudget)
        {
            _sameStreamRetries = 0;
            _lastSameStreamRetryAt = null;
        }
    }

    private void RefreshHealthyStreamCount()
    {
        if (HealthyStreamCountProvider is not { } provider)
            return;

        try
        {
            _healthyStreamCount = Math.Max(0, provider());
        }
        catch
        {
            // Keep the last known count if the pool cannot be read.
        }
    }

    private bool HasNewerAnswer()
    {
        try
        {
            return NewerAnswerProvider?.Invoke() == true;
        }
        catch
        {
            return false;
        }
    }

    private int CountAfterRemovingCurrent()
        => Math.Max(0, _healthyStreamCount - 1) + (HasNewerAnswer() ? 1 : 0);

    /// <summary>
    /// For a failure that keeps the entry: put its newer answer on the channel and play that,
    /// rather than leave or close with it untried. Nothing is reported.
    /// </summary>
    private static List<PlaybackEffect> ReplaceWithNewerAnswer(List<PlaybackEffect> effects, string reason)
    {
        effects.Add(new PlaybackEffect(PlaybackEffectKind.RemoveCurrentFromPool, Reason: reason));
        effects.Add(new PlaybackEffect(PlaybackEffectKind.AdvanceToNext, Reason: reason));
        return effects;
    }

    private List<PlaybackEffect> FailSwitchAndRevert(string reason)
    {
        ResetSameStreamRecovery(clearBudget: true);
        NotifyFailedInCycle(_currentUrl, reason, PlaybackPolicy.FailureMarksFeed(reason));
        var effects = new List<PlaybackEffect>
        {
            new(PlaybackEffectKind.ReportFailed, Reason: reason, Generation: _attachGeneration),
            new(PlaybackEffectKind.ClearResolvedUrl, Url: _currentUrl, Reason: reason),
            new(PlaybackEffectKind.RemoveCurrentFromPool, Reason: reason)
        };

        _healthyStreamCount = CountAfterRemovingCurrent();

        if (HasEligibleLastGood())
        {
            // Revert attaches last-good without treating it as a new switch failure loop.
            // Only a last good that showed video and has not failed this cycle.
            effects.Add(RevertToLastGoodEffect($"Switch failed — reverted to last good. ({reason})"));
        }
        else if (_healthyStreamCount >= 1 && HasUntriedReplacement())
        {
            effects.Add(new PlaybackEffect(PlaybackEffectKind.AdvanceToNext, Reason: reason));
        }
        else if (_healthyStreamCount >= 1)
        {
            effects.AddRange(StopWithNothingUntried(reason));
        }
        else
        {
            _state = PlaybackSessionState.Failed;
            effects.Add(new PlaybackEffect(PlaybackEffectKind.CloseSession, Reason: reason));
        }

        return effects;
    }

    /// <summary>
    /// A switch target failed without being proven dead (retries used up, or the
    /// service could not answer). Go back to the last-good stream and keep the
    /// target in the pool, unreported: a #EXTM3U blip or a slow /play is not a
    /// dead stream. Its resolved URL is cleared (usually a burned one-shot token)
    /// so the next visit gets a fresh /play.
    /// </summary>
    private List<PlaybackEffect> RevertSwitchKeepingTarget(string reason, bool clearTargetUrl = true)
    {
        ResetSameStreamRecovery(clearBudget: true);
        var effects = new List<PlaybackEffect>();
        if (clearTargetUrl)
        {
            // The target stays in the pool, unreported, but Next skips it for the cycle
            // (row only: a token blip says nothing about the feed). Infrastructure
            // (clearTargetUrl: false) marks nothing.
            NotifyFailedInCycle(_currentUrl, reason, feedFailed: false);
            effects.Add(new PlaybackEffect(PlaybackEffectKind.ClearResolvedUrl, Url: _currentUrl, Reason: reason));
        }

        if (HasEligibleLastGood())
        {
            effects.Add(RevertToLastGoodEffect($"Switch did not start - back to last good, stream kept. ({reason})"));
            return effects;
        }

        // Infrastructure never drops a stream: with nothing to go back to, defer.
        if (!clearTargetUrl)
            return CloseForInfrastructure(reason);

        // No last good to go back to: same as before (should not happen while switching).
        return FailEstablishedOrAdvance(reason);
    }

    /// <summary>
    /// Re-attach the last-good stream in the same generation. It showed video before, so
    /// it is confirmed again at once (no new no-video timer).
    /// </summary>
    private PlaybackEffect RevertToLastGoodEffect(string reason)
    {
        ResetStallClock();
        _leftForSlownessAt = null;
        _playlistReload = null;
        _isPreparing = false;
        _isBuffering = false;
        _state = PlaybackSessionState.Playing;
        _currentUrl = _lastGoodUrl;
        _metricsWindow = new StreamMetricsWindow();
        _videoConfirmed = true;
        _videoSeen = true;
        _readyAt = null;
        return new PlaybackEffect(
            PlaybackEffectKind.RevertToLastGood,
            Url: _lastGoodUrl,
            Reason: reason,
            Generation: _attachGeneration);
    }

    /// <summary>
    /// A last good stream that may be reverted to: it showed video (or Ready, when video
    /// confirmation is off) and its feed has not failed this cycle. premium261 was the
    /// "last good" every failed switch went back to on 31 Oct 2026.
    /// </summary>
    private bool HasEligibleLastGood()
        => !string.IsNullOrWhiteSpace(_lastGoodUrl) && !IsFeedFailedInCycle(_lastGoodUrl);

    /// <summary>
    /// Whether <see cref="KeepCdnUnreachableAndMoveOn"/> would advance (rather than
    /// close): another untried row exists and this lap has not skipped them all.
    /// </summary>
    private bool CanSwitchAwayFromCdnUnreachable()
        => _healthyStreamCount > 1
           && _cdnUnreachableSkips + 1 < _healthyStreamCount
           && (HasUntriedStream() || HasNewerAnswer());

    private bool HasUntriedStream() => AskUntried(UntriedStreamAvailableProvider);

    private bool HasUntriedReplacement() => AskUntried(UntriedAfterRemovalProvider ?? UntriedStreamAvailableProvider);

    private static bool AskUntried(Func<bool>? provider)
    {
        if (provider is null)
            return true;
        try
        {
            return provider();
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Records a stream failure for the cycle (pool row, and the feed when
    /// <paramref name="feedFailed"/>), and forgets last good when it is the stream that
    /// failed. Never called for infrastructure failures.
    /// </summary>
    private void NotifyFailedInCycle(string? url, string reason, bool feedFailed)
    {
        if (feedFailed)
        {
            var key = FeedKey(url);
            if (key.Length > 0)
                _failedFeeds[key] = _clock();
        }

        if (!string.IsNullOrWhiteSpace(url)
            && (string.Equals(_lastGoodUrl, url, StringComparison.OrdinalIgnoreCase)
                || (feedFailed && SameFeed(_lastGoodUrl, url))))
        {
            _lastGoodUrl = null;
        }

        try { StreamFailedInCycle?.Invoke(url, reason, feedFailed); }
        catch { /* the pool mark is advisory; the session decision stands */ }
    }

    private static string FeedKey(string? url)
        => string.IsNullOrWhiteSpace(url) ? string.Empty : StreamUrlNormalizer.M3u8IdentityKey(url);

    private static bool SameFeed(string? a, string? b)
    {
        var ka = FeedKey(a);
        return ka.Length > 0 && string.Equals(ka, FeedKey(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The CDN could not be reached (connect refused or timed out, reset, TLS) and
    /// the same-stream retries are used up. Not a dead stream: nothing is reported
    /// and the row stays in the pool (its resolved URL is cleared so the next visit
    /// gets a fresh <c>/play</c>). The session moves on to the next row. With no
    /// other row, or after a full lap with nothing playing, it closes with
    /// <see cref="PlaybackCloseReasons.CdnUnreachable"/>, which the orchestrator
    /// never reports.
    /// </summary>
    private List<PlaybackEffect> KeepCdnUnreachableAndMoveOn(string reason)
    {
        ResetSameStreamRecovery(clearBudget: true);
        _isPreparing = false;
        if (HasNewerAnswer())
        {
            return ReplaceWithNewerAnswer(
                [new(PlaybackEffectKind.ClearResolvedUrl, Url: _currentUrl, Reason: reason)], reason);
        }

        _cdnUnreachableSkips++;
        var message = $"{PlaybackCloseReasons.CdnUnreachable}: {reason}";
        var effects = new List<PlaybackEffect>
        {
            new(PlaybackEffectKind.ClearResolvedUrl, Url: _currentUrl, Reason: message)
        };

        // Not marked failed in the cycle (no verdict), but Next only goes to rows that
        // have not failed this cycle, so a pool of failed rows plus this one closes.
        if (_healthyStreamCount > 1 && _cdnUnreachableSkips < _healthyStreamCount && HasUntriedStream())
        {
            // Only arm when a backup will actually start. The executor re-arms with
            // the row name and last known height before this URL is cleared.
            if (SwitchBackEnabled && !string.IsNullOrWhiteSpace(_currentUrl))
            {
                SwitchBack.Arm(
                    new SwitchBackCandidate(_currentUrl, RowName: null, IdentityKey: _currentUrl, LastHeight: null, null, null),
                    _clock());
            }
            effects.Add(new PlaybackEffect(PlaybackEffectKind.AdvanceToNext, Reason: message));
            _abandonedUrl = _currentUrl;
            return effects;
        }

        _state = PlaybackSessionState.Failed;
        effects.Add(new PlaybackEffect(PlaybackEffectKind.CloseSession, Reason: message));
        return effects;
    }

    /// <summary>
    /// The fresh <c>/play</c> for a stream that was already playing returned nothing
    /// and the extra attempts are used up. The row stays in the pool, unreported.
    /// It is skipped for this cycle so playback moves on, and its URL is cleared
    /// so the next visit scrapes again.
    /// </summary>
    private List<PlaybackEffect> KeepUnresolvedPlayAndMoveOn(string reason)
    {
        ResetSameStreamRecovery(clearBudget: true);
        NotifyFailedInCycle(_currentUrl, reason, feedFailed: false);
        _isPreparing = false;
        var effects = new List<PlaybackEffect>
        {
            new(PlaybackEffectKind.ClearResolvedUrl, Url: _currentUrl, Reason: reason)
        };

        if (HasNewerAnswer())
            return ReplaceWithNewerAnswer(effects, reason);

        if (_healthyStreamCount > 1 && HasUntriedStream())
        {
            effects.Add(new PlaybackEffect(PlaybackEffectKind.AdvanceToNext, Reason: reason));
            return effects;
        }

        effects.AddRange(StopWithNothingUntried(reason));
        return effects;
    }

    private List<PlaybackEffect> FailEstablishedOrAdvance(string reason)
    {
        // CDN unreachable is never dead: keep the row, unreported.
        if (PlaybackPolicy.ClassifyPlaybackError(reason) == PlaybackErrorKind.CdnUnreachable)
            return KeepCdnUnreachableAndMoveOn(reason);

        // Retries are used up or the stream is confirmed dead: report it once and
        // switch. The next stream starts with a fresh budget.
        ResetSameStreamRecovery(clearBudget: true);
        NotifyFailedInCycle(_currentUrl, reason, PlaybackPolicy.FailureMarksFeed(reason));
        var effects = new List<PlaybackEffect>
        {
            new(PlaybackEffectKind.ReportFailed, Reason: reason, Generation: _attachGeneration),
            new(PlaybackEffectKind.ClearResolvedUrl, Url: _currentUrl, Reason: reason),
            new(PlaybackEffectKind.RemoveCurrentFromPool, Reason: reason)
        };

        _healthyStreamCount = CountAfterRemovingCurrent();
        _isPreparing = false;

        if (_healthyStreamCount >= 1 && HasUntriedReplacement())
        {
            effects.Add(new PlaybackEffect(PlaybackEffectKind.AdvanceToNext, Reason: reason));
            // Host will BeginAttach the next URL → Switching/Starting.
        }
        else if (_healthyStreamCount >= 1)
        {
            // Every other stream failed this cycle: stop rather than loop.
            effects.AddRange(StopWithNothingUntried(reason));
        }
        else
        {
            _state = PlaybackSessionState.Failed;
            effects.Add(new PlaybackEffect(PlaybackEffectKind.CloseSession, Reason: reason));
        }

        // Decline reports use ReportDeclined when reason indicates soft decline.
        if (reason.Contains("declined", StringComparison.OrdinalIgnoreCase))
        {
            effects[0] = new PlaybackEffect(PlaybackEffectKind.ReportDeclined, Reason: reason, Generation: _attachGeneration);
        }

        return effects;
    }

    private List<PlaybackEffect> FailStartOrAdvance(string reason)
    {
        // CDN unreachable is never dead: keep the row, unreported.
        if (PlaybackPolicy.ClassifyPlaybackError(reason) == PlaybackErrorKind.CdnUnreachable)
            return KeepCdnUnreachableAndMoveOn(reason);

        ResetSameStreamRecovery(clearBudget: true);
        NotifyFailedInCycle(_currentUrl, reason, PlaybackPolicy.FailureMarksFeed(reason));
        var effects = new List<PlaybackEffect>
        {
            new(PlaybackEffectKind.ReportFailed, Reason: reason, Generation: _attachGeneration),
            new(PlaybackEffectKind.ClearResolvedUrl, Url: _currentUrl, Reason: reason),
            new(PlaybackEffectKind.RemoveCurrentFromPool, Reason: reason)
        };

        _healthyStreamCount = CountAfterRemovingCurrent();
        _isPreparing = false;
        _hasEstablishedPlayback = false;

        if (PlaybackPolicy.ShouldAdvanceAfterFailedStart(Snapshot, _healthyStreamCount) && HasUntriedReplacement())
        {
            effects.Add(new PlaybackEffect(PlaybackEffectKind.AdvanceToNext, Reason: reason));
        }
        else if (PlaybackPolicy.ShouldAdvanceAfterFailedStart(Snapshot, _healthyStreamCount))
        {
            _state = PlaybackSessionState.Failed;
            effects.Add(new PlaybackEffect(PlaybackEffectKind.CloseSession, Reason: PlaybackPolicy.NoWorkingStreamReason));
        }
        else
        {
            _state = PlaybackSessionState.Failed;
            effects.Add(new PlaybackEffect(PlaybackEffectKind.CloseSession, Reason: reason));
        }

        return effects;
    }
}
