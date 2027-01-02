using System.Reactive.Subjects;
using Microsoft.Extensions.Logging;
using VardyParty.Kernel;
using VardyParty.Ports;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming;

public class StreamResolutionOrchestrator(
    IApiService apiService,
    IStreamResolver streamResolver,
    IStreamSelectionCoordinator selectionCoordinator,
    IStreamHealthService streamHealthService,
    IStreamHealthReporter streamHealthReporter,
    ISessionIdProvider sessionIdProvider,
    IStreamHealthClientEnvironment clientEnvironment,
    SelectionState selectionState,
    IStreamSwitchingService streamSwitchingService,
    ILogger<StreamResolutionOrchestrator> logger,
    // Nullable deps stay optional at the type level for hosts that omit them, but they
    // must not use C# default-parameter sugar: AutoFixture skips those and leaves nulls,
    // which silently disables the startup race and one-shot Kick path in unit tests.
    ILocalLanPlayService? localLanPlayService,
    IRemoteComputeKeepAlive? keepAlive,
    WarmPlaybackUrlCache? warmUrls,
    IUpcomingStreamPrewarmer? prewarmer,
    ResolverRaceThrottle? raceThrottle,
    IRacePlaylistProbe? playlistProbe,
    StreamVpnRouteJudge? vpnRouteJudge,
    IVpnCoordinator? vpn,
    ILocalServiceTrust? localServiceTrust) : IStreamResolutionOrchestrator
{
    private static readonly TimeSpan PlaybackHealthInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Waits before each re-queue pass over rows the resolver deferred because
    /// the local service was unavailable. Deferred rows are never reported or
    /// dropped; they get these extra passes after the main sweep.
    /// </summary>
    internal static readonly TimeSpan[] DeferredRequeueDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    /// <summary>Test seam for the re-queue waits.</summary>
    internal Func<TimeSpan, CancellationToken, Task> DelayAsync { get; set; } = Task.Delay;

    /// <summary>Test seam for the CDN-unreachable recheck waits (2 min, 5 min, then 10 min).</summary>
    internal Func<TimeSpan, CancellationToken, Task> CdnRecheckDelayAsync { get; set; } = Task.Delay;

    /// <summary>Test seam: holds back the cancel for a viewer who left, which otherwise arrives from the pool.</summary>
    internal Func<Task<PlaybackResult?>, CancellationTokenSource, Task> WatchViewerLeaves { get; set; } =
        CancelEnumerationWhenViewerLeaves;

    /// <summary>
    /// Test seam for the quiet gap between local-service sweeps: the scan floor
    /// while fewer than two streams work (<see cref="LivePageRefreshPolicy.ScanFloor"/>),
    /// the five-minute rest once a backup is in hand
    /// (<see cref="LivePageRefreshPolicy.RestAfterBackup"/>), and the wait until
    /// kickoff when that is sooner and the viewer is already in the player.
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task> LiveRefreshDelayAsync { get; set; } = Task.Delay;

    /// <summary>
    /// How long a fresh start looks for a second row already in the pool before
    /// racing alone. Production stays at a millisecond; tests replace it with a signal that
    /// ends once their scripted resolver has handed every row to the pool.
    /// </summary>
    internal Func<CancellationToken, Task> PartnerLookoutAsync { get; set; }
        = static ct => Task.Delay(TimeSpan.FromMilliseconds(1), ct);

    /// <summary>Test seam for the clock that decides whether the game is still live for rechecks.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>Clock for the top-tier head start (<see cref="TopTierHeadStart.Duration"/>); tests replace it.</summary>
    internal TimeProvider HeadStartTime { get; set; } = TimeProvider.System;

    /// <summary>Rows whose race <c>/play</c> this orchestrator marked in-flight, so a late leg is ended once.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<EnrichedStream, byte> _raceInFlight =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Rows that just won open-recommended (or partner fallback) with
    /// <see cref="EnrichedStreamM3U8Apply"/> — <see cref="PlayStreamAsync"/> plays that
    /// URL once without a second <c>/play</c>, even when remaining token life is under
    /// <see cref="PlaybackUrlReusePolicy.MinComfortableLife"/>.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<EnrichedStream, byte> _racePlayReady =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Early-Next window: find-phase paused until prewarm depth is warm or
    /// <see cref="FirstPlayOpenStrategy.PlaybackPriorityTimeout"/>.
    /// </summary>
    private IDisposable? _playbackPriorityHold;
    private int _playbackPriorityWindowActive;

    /// <summary>
    /// This session's recommended tiers (rule 1), kept past the head start: the backup
    /// preference (rule 11) reads them. Null when nothing is recommended High or Medium.
    /// </summary>
    private StreamTiers? _tiers;

    private Func<EnrichedStream, StreamTier>? TierOf => _tiers is { } tiers ? tiers.TierOf : null;

    /// <summary>
    /// How long a new StartAsync waits for a previous session that is still
    /// running and was not cancelled. When this runs out the outcome is
    /// StartRefused — surfaced to the user — never a silent empty outcome.
    /// A predecessor whose token is already cancelled is unwinding. Wait up to
    /// <see cref="CancelledUnwindWait"/> for that gate, then refuse. The cap
    /// covers a few seconds of /play unwind and does not hang the next pick.
    /// </summary>
    private static readonly TimeSpan StartGateWait = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan CancelledUnwindWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Shown for the whole paired search. A mobile link can sit on the second
    /// page for minutes before chips appear, and the title "Finding streams"
    /// alone looked like a stall.
    /// </summary>
    public const string PairedFindingStatus =
        "Using the paired computer. A slow link can take several minutes.";

    private readonly BehaviorSubject<StreamResolutionProgress> _progressSubject =
        new(new StreamResolutionProgress());
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly object _publishLock = new();
    private ActiveSession? _activeSession;

    private bool _hasBufferingOccurred;
    private int _healthyStreamCount;
    private readonly SameStreamPages _sameStreamPages = new();
    private bool _isResolving;
    private string _status = string.Empty;

    /// <summary>Said while nothing plays and the background asks carry on (Client#414).</summary>
    internal const string NothingYetStatus = StreamResolutionProgress.NothingYetStatus;
    private string? _announcedDeadEnd;

    /// <summary>Said while the first ask for a page is still open after the other rows are done.</summary>
    internal const string WaitingForAnswerStatus = "Still waiting for the local service to answer";

    /// <summary>Shown instead of the searching or waiting line while LocalService says the request is behind another one.</summary>
    internal const string QueuedAnswerStatus = "Waiting for the local service to finish another search";

    /// <summary>The same, while LocalService says it is working on the page.</summary>
    internal const string ResolvingAnswerStatus = "The local service is still looking at this page";

    /// <summary>The search ended with asks the service (which is up) had not answered.</summary>
    internal const string SlowAnswerStatus = PlaybackCloseReasons.LocalServiceSlow;

    private bool _awaitingAnswer;
    private int? _nextCheckInSeconds;

    /// <summary>Replaces <see cref="NothingYetStatus"/> once a later ask finds a stream. It has to
    /// be a line of its own: the overlay keeps the old one when a status only repeats its title.</summary>
    internal const string StreamFoundStatus = "Stream found";
    private int _streamsTested;

    /// <summary>Status line while LocalService refuses calls for a Client that wants VPN and has no exit.</summary>
    internal const string VpnRefusedStatus = VpnRefusalText.ExitOfflineText;

    /// <summary>The local service is up but still installing its browser (Client#248): not "unavailable", no stream failed.</summary>
    internal const string ServiceStartingStatus = StreamResolutionProgress.ServiceStartingStatus;

    /// <summary>Status line when the video engine cannot run (a player result, not a stream verdict).</summary>
    internal const string PlayerUnavailableStatus = "Video player unavailable";


    private int _totalStreams;

    public IObservable<StreamResolutionProgress> ProgressUpdated => _progressSubject;

    public async Task<StreamResolutionOutcome> StartAsync(
        Game game,
        IPlaybackLauncher launcher,
        CancellationToken cancellationToken = default)
    {
        var acquired = await _startGate.WaitAsync(StartGateWait, cancellationToken).ConfigureAwait(false);
        if (!acquired)
        {
            // Hosts cancel the previous session before calling again. That
            // session can still hold the gate while /play unwinds. Refusing
            // after 2s latches the homepage on "still finishing". Wait it out
            // on the caller token. A session that was NOT cancelled is still
            // active — refuse, so two resolves never run together.
            var active = Volatile.Read(ref _activeSession);
            if (active?.Token.IsCancellationRequested == true)
            {
                acquired = await _startGate.WaitAsync(CancelledUnwindWait, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                acquired = await _startGate.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            }
        }

        if (!acquired)
        {
            logger.LogWarning("[StreamResolution] Refusing StartAsync for {Home} vs {Away} - previous session still active",
                game.DisplayHome, game.DisplayAway);
            return new StreamResolutionOutcome { StartRefused = true };
        }

        var session = new ActiveSession(cancellationToken);
        Volatile.Write(ref _activeSession, session);
        try
        {
            return await StartCoreAsync(game, launcher, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Release first so a waiter whose 2s timeout lands in this gap
            // still observes the cancelled token and takes the unwind wait,
            // instead of a null session and an immediate StartRefused.
            _startGate.Release();
            Interlocked.CompareExchange(ref _activeSession, null, session);
        }
    }

    private async Task<StreamResolutionOutcome> StartCoreAsync(
        Game game,
        IPlaybackLauncher launcher,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ResolveAsync(game, launcher, cancellationToken);
        }
        finally
        {
            EndPlaybackPriorityWindow();
            raceThrottle?.SetBackupWanted(false);
            // Whatever exit fired (user closed, cancelled, failed, completed), the homepage modal is bound
            // to IsResolving, so it must never depend on which return statement ran.
            if (_isResolving)
            {
                _isResolving = false;
                PublishProgress();
            }
        }
    }

    private async Task<StreamResolutionOutcome> ResolveAsync(
        Game game,
        IPlaybackLauncher launcher,
        CancellationToken cancellationToken)
    {
        Reset();
        // [probe-timing]: every line's ms counts from here (docs/PROBE_SCHEDULING_RULES.md).
        raceThrottle?.Timing.BeginSession(HeadStartTime);
        streamSwitchingService.Initialize(game.ApiLeague, game.Home, game.Away);
        _tiers = null;

        _isResolving = true;
        _announcedDeadEnd = null;
        _awaitingAnswer = false;
        _nextCheckInSeconds = null;
        _status = SearchingStatus();
        PublishProgress();

        var outcome = new StreamResolutionOutcome();
        var hasPlayedFirstStream = false;
        var streamCount = 0;
        Task<PlaybackResult?>? playbackTask = null;
        // Completes, and is replaced, when a playback chain starts (after playbackTask is set) or a
        // CDN-unreachable row is queued.
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Signal() => Interlocked.Exchange(ref changed, new(TaskCreationOptions.RunContinuationsAsynchronously))
            .TrySetResult();

        if (localLanPlayService != null
            && !localLanPlayService.UsesRemoteCompute
            && !await localLanPlayService.IsAvailableAsync(cancellationToken))
        {
            logger.LogWarning("[StreamResolution] Local LAN service is unavailable — aborting stream resolution");
            _status = "Local service unavailable";
            outcome.LocalServiceUnavailable = true;
            outcome.LocalServiceRefusal = localServiceTrust?.RefusalBanner();
            _isResolving = false;
            PublishProgress();
            return outcome;
        }

        await selectionCoordinator.InitializeAsync(game, cancellationToken);
        var orderedCandidates = selectionCoordinator.GetOrderedCandidates();
        var orderedStreams = orderedCandidates.Select(c => c.Stream).ToList();
        // First come, first served (rule 9): try-order decides only which rows are
        // probed first. The first row - recommended or not, MP or FB - to get a
        // healthy, playable verdict plays first; no row holds it behind an earlier
        // row that is still probing. Every healthy row joins the pool the moment its
        // verdict lands, so channel numbers follow verdict order and stay stable.

        // Candidate testing must stop the moment the user closes the player. Without this the loop below
        // only noticed the close when the resolver next yielded a stream, so after Back the homepage kept
        // showing the "Finding streams" modal for as long as the remaining candidates took to test.
        using var enumerationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // A first play that fails (an empty /play, a start that never established)
        // moves straight on to the next pool row inside RunPlaybackChainAsync. When
        // the pool is empty it sets this flag, and the next healthy row to join the
        // pool starts playback at once - the "Finding streams... N healthy" dialog
        // no longer waits for the whole sweep to finish. The lock pairs the pool add
        // with the flag check so a row is never added between "pool empty" and
        // "flag set" without starting playback.
        var playbackLock = new object();

        // LocalService's progress lines change only what PublishProgress shows (ShownStatus).
        void OnPhaseChanged()
        {
            if (_isResolving)
                PublishProgress();
        }

        using var phaseWatch = (localLanPlayService as IV2HarvestProbe)?.WatchV2Phase(OnPhaseChanged);
        var awaitingPlayableRow = false;

        // First-play delay diagnostics: wall clock from 1st/2nd healthy → race → Exo open.
        var firstPlayDiag = new FirstPlayDelayDiag();
        using var probeTrace = new ProbeSessionTrace(
            raceThrottle?.Timing ?? ProbeTimingLog.Detached, logger, streamSwitchingService, () => _tiers);
        firstPlayDiag.Trace = probeTrace;
        (raceThrottle?.Timing ?? ProbeTimingLog.Detached).Log(logger, "session-start", ("candidates", orderedStreams.Count));

        void StartPlaybackChain(EnrichedStream first)
        {
            firstPlayDiag.MarkPlaybackChainStarted(first.Stream?.Channel);
            // Rule 11: Next, auto-advance and the prewarmer follow channel order.
            BeginPlaybackPriorityWindow(cancellationToken);
            // Rule 12: a start row whose probed link cannot be reused needs one fresh
            // /play. Pause new finding starts now, before the resolver fills its next
            // place, so that /play takes the next free slot; RaceStartAsync lets go.
            var startHold = NeedsFreshStart(first) ? raceThrottle?.BeginRace() : null;
            playbackTask = RunPlaybackChainAsync(
                game,
                first,
                launcher,
                () => awaitingPlayableRow = true,
                playbackLock,
                cancellationToken,
                firstPlayDiag,
                startHold);
            _ = WatchViewerLeaves(playbackTask, enumerationCts);
            Signal();
        }

        void JoinPool(EnrichedStream readyStream)
        {
            EnrichedStream? startOn = null;
            lock (playbackLock)
            {
                // A later ask found one: the "nothing found" message no longer holds.
                if ((_announcedDeadEnd is not null && _status == _announcedDeadEnd) || _status == WaitingForAnswerStatus)
                    _status = StreamFoundStatus;
                _announcedDeadEnd = null;
                var poolBefore = streamSwitchingService.GetHealthyStreams();
                var poolCountBefore = poolBefore?.Count ?? 0;
                var alreadyPooled = poolBefore?.Any(existing => ReferenceEquals(existing, readyStream)
                    || CatalogRowIdentity.Same(existing.Stream, readyStream.Stream)) == true;
                streamSwitchingService.AddHealthyStream(readyStream);
                // Same stream as a page already in the pool (dedup merged it): count it
                // so the overlay can say "+N same stream" instead of hiding the page.
                if (!alreadyPooled && StreamPoolDedupCount.WasMerged(poolCountBefore, streamSwitchingService.GetHealthyStreams()?.Count ?? 0))
                    _sameStreamPages.Add(readyStream.Stream);
                if (!hasPlayedFirstStream)
                {
                    hasPlayedFirstStream = true;
                    startOn = readyStream;
                }
                else if (awaitingPlayableRow)
                {
                    // Every earlier row failed and the pool ran dry: play the row
                    // that now holds the pool index (the one just added, unless it
                    // merged into an existing entry as a fallback), never one already
                    // tried this cycle.
                    startOn = streamSwitchingService.GetCurrentStream() is null ? readyStream : UntriedCurrentRow();
                    awaitingPlayableRow = startOn is null;
                }
            }

            _healthyStreamCount = streamSwitchingService.GetHealthyStreams().Count;
            // Rule 11 backup push: from first play until a second row is in the pool, the
            // resolver lets Medium rows fill every free slot (no Medium cap) ahead of finding.
            raceThrottle?.SetBackupWanted(hasPlayedFirstStream && _healthyStreamCount < 2);
            probeTrace.PoolChanged();
            firstPlayDiag.MarkHealthyCount(
                _healthyStreamCount,
                readyStream.Stream?.Channel,
                logger);
            PublishProgress();

            // Start playback without awaiting so stream testing can continue.
            if (startOn != null)
                StartPlaybackChain(startOn);
        }

        if (orderedStreams.Count == 0)
        {
            _status = "No streams found";
            outcome.NoWorkingStreams = true;
            _isResolving = false;
            PublishProgress();
            return outcome;
        }

        // LAN discovery stays the fast path. The foreground service is only
        // held while this session is actually resolving through the paired host,
        // and it stays up across every candidate in the loop below.
        var relayed = localLanPlayService?.UsesRemoteCompute == true
            && !await localLanPlayService.IsAvailableAsync(cancellationToken).ConfigureAwait(false);
        using var relayKeepAlive = RelayKeepAliveHold.Start(keepAlive, relayed);

        // One extra sweep at a time shares this with CDN rechecks, so the two
        // never probe together. The sweep itself asks one page at a time.
        var probeGate = new SemaphoreSlim(1, 1);
        var liveScan = Task.CompletedTask;
        var priorityAsk = Task.CompletedTask;
        var lateAnswers = Task.CompletedTask;
        var deferred = new List<StreamModel>();
        var cdnDeferred = new List<StreamModel>();
        var cdnInFlight = new List<StreamModel>();
        // Pages LocalService confirmed empty (/mp reason no-player: page loaded, no player,
        // no chips). A verdict on the page, not a transient miss: neither live ask re-asks
        // them this session (docs/STREAM_PLAYBACK_RULES.md, "Confirmed-empty /mp pages").
        var confirmedEmpty = new List<StreamModel>();
        // Rows whose request was never answered (not yet "tested"), and rows whose service was only slow.
        var unansweredRows = new HashSet<StreamModel>(ReferenceEqualityComparer.Instance);
        // Each slow row with the answer still open when its verdict was taken, if one was.
        var slowRows = new Dictionary<StreamModel, Task?>(ReferenceEqualityComparer.Instance);
        // LocalService refused a row because this Client wants VPN and the service has no live exit.
        var vpnRefusedSeen = false;
        // LocalService is starting (its browser is still installing): rows wait, none is tested or failed.
        var serviceNotReadySeen = false;
        string? vpnRefusalText = null;

        try
        {
            // Returns true when the viewer has left and the outcome is final.
            async Task<bool> ViewerLeftAsync()
            {
                if (playbackTask == null || !playbackTask.IsCompleted)
                    return false;

                var playbackResult = await playbackTask;
                if (playbackResult?.IsPlayerUnavailable == true)
                {
                    ApplyPlayerUnavailable(outcome, playbackResult);
                    return true;
                }

                if (playbackResult?.ViewerLeft != true)
                    return false;

                outcome.UserClosed = true;
                outcome.PlaybackResult = playbackResult;
                return true;
            }

            void CountTested(int rows)
            {
                Interlocked.Add(ref streamCount, rows);
                Interlocked.Add(ref _streamsTested, rows);
                PublishProgress();
            }

            // A page asked again on a copy of its row (priority ask, sweep): an answer for it counts
            // the catalog row that was still unanswered.
            void CountAnsweredPage(EnrichedStream answer)
            {
                if (answer.Stream is null
                    || answer is { Status: StreamResolutionStatus.Deferred, RequestUnanswered: true }
                    || answer is
                    {
                        Status: StreamResolutionStatus.Deferred,
                        DeferReason: StreamDeferReason.VpnRefused or StreamDeferReason.ServiceNotReady,
                    })
                    return;

                var page = StreamHealthIdentity.NormalizeStreamUrl(answer.Stream.Url);
                int rows;
                lock (unansweredRows)
                    rows = unansweredRows.RemoveWhere(row => StreamHealthIdentity.NormalizeStreamUrl(row.Url) == page);
                if (rows > 0)
                    CountTested(rows);
            }

            // True when LocalService refused this row for a Client that wants VPN while it has no
            // live exit: the walk stops at the first one (the rest would only be refused too).
            bool Accept(
                EnrichedStream enrichedStream,
                bool requeued,
                HashSet<StreamModel>? asked = null,
                bool skipPooled = false)
            {
                var vpnRefused = enrichedStream is
                {
                    Status: StreamResolutionStatus.Deferred,
                    DeferReason: StreamDeferReason.VpnRefused,
                };

                var notReady = enrichedStream is
                {
                    Status: StreamResolutionStatus.Deferred,
                    DeferReason: StreamDeferReason.ServiceNotReady,
                };

                var unanswered = enrichedStream is { Status: StreamResolutionStatus.Deferred, RequestUnanswered: true };
                var slow = enrichedStream is { Status: StreamResolutionStatus.Deferred, ServiceSlow: true };
                lock (deferred)
                {
                    if (slow)
                        slowRows[enrichedStream.Stream] = enrichedStream.OpenAnswer;
                    else
                        slowRows.Remove(enrichedStream.Stream);
                }

                // A refusal says nothing about the stream, so it is never "tested"; nor is a request
                // nobody answered. That row counts once a later ask answers it. A row this pass found
                // (a chip listed late) is new, like a first-pass row.
                var newRow = asked is not null && !asked.Contains(enrichedStream.Stream);
                if (unanswered)
                {
                    if (!requeued || newRow)
                    {
                        lock (unansweredRows)
                            unansweredRows.Add(enrichedStream.Stream);
                    }
                }
                else if (!vpnRefused && !notReady)
                {
                    bool wasUnanswered;
                    lock (unansweredRows)
                        wasUnanswered = unansweredRows.Remove(enrichedStream.Stream);
                    if (wasUnanswered || !requeued || newRow)
                        CountTested(1);
                }

                switch (enrichedStream.Status)
                {
                    case StreamResolutionStatus.Failed:
                        NoteConfirmedEmpty(confirmedEmpty, enrichedStream);
                        _ = ReportHealthAsync(game, enrichedStream.Stream, "failed", enrichedStream.ErrorMessage,
                            enrichedStream.Health, cancellationToken);
                        break;
                    case StreamResolutionStatus.Healthy:
                        // The client's own probe passed: report "working". It used to
                        // send "unknown", which looked like no verdict.
                        // Judge the route before this verdict joins the history (CLI-RB-01).
                        JudgeRoute(enrichedStream);
                        _ = ReportHealthAsync(game, enrichedStream.Stream, "working", null, enrichedStream.Health,
                            cancellationToken);
                        // A late answer for a page the sweep has already added is the same row again.
                        if (!skipPooled || !PoolAlreadyHas(playbackLock, enrichedStream.Stream))
                            JoinPool(enrichedStream);
                        break;
                    case StreamResolutionStatus.Deferred:
                        // An infrastructure failure: nothing about the stream is
                        // known. Don't report it and don't drop it; re-queue it.
                        // CDN-unreachable goes to CdnReachabilityPolicy (short floor while
                        // no backup; full 2/5/10 once a backup exists), not the 5s/15s passes.
                        if (enrichedStream.DeferReason == StreamDeferReason.CdnUnreachable)
                        {
                            lock (cdnDeferred)
                                cdnDeferred.Add(enrichedStream.Stream);
                            Signal();
                        }
                        else
                        {
                            lock (deferred)
                                deferred.Add(enrichedStream.Stream);
                        }

                        break;
                }

                if (notReady)
                {
                    serviceNotReadySeen = true;
                    _status = ServiceStartingStatus;
                    PublishProgress();
                }

                if (vpnRefused)
                {
                    vpnRefusedSeen = true;
                    // "No profile yet" after the service refused the one we offered: say why (Client#298).
                    vpnRefusalText = enrichedStream.VpnRefusalText == VpnRefusalText.NoProfileText
                                     && vpn?.ProfileRefusalText is { } profileRefused
                        ? profileRefused
                        : enrichedStream.VpnRefusalText ?? vpnRefusalText;
                    _status = vpnRefusalText ?? VpnRefusedStatus;
                    PublishProgress();
                }

                return vpnRefused;
            }

            // Rows the walk never reached before a VPN refusal stopped it wait in the deferred list
            // (never failed, never dropped) and are asked again on the next re-queue pass.
            void DeferUnwalked(IEnumerable<StreamModel> all, HashSet<StreamModel> walked)
            {
                lock (deferred)
                {
                    foreach (var row in all)
                    {
                        if (!walked.Contains(row) && !deferred.Contains(row))
                            deferred.Add(row);
                    }
                }
            }

            // Asks rows again: the re-queue passes and the late answer. True when the viewer has left.
            async Task<bool> AskAgainAsync(List<StreamModel> rows, bool late)
            {
                // Only the last asks' answers say how the search ended (Client#303): a refusal while the exit
                // was still connecting says nothing once later asks get through. The late answer asks only
                // the slow rows, so another row's refusal still stands.
                if (!late)
                {
                    vpnRefusedSeen = false;
                    vpnRefusalText = null;
                    serviceNotReadySeen = false;
                }

                var asked = new HashSet<StreamModel>(rows, ReferenceEqualityComparer.Instance);
                var walked = new HashSet<StreamModel>(ReferenceEqualityComparer.Instance);
                // Unknown until a page lists its chips: then count from the catalog.
                var totalBefore = _totalStreams > 0 ? _totalStreams : orderedStreams.Count;
                var askedCount = rows.Count;

                void OnTotal(int total)
                {
                    _totalStreams = totalBefore + Math.Max(0, total - askedCount);
                    PublishProgress();
                }

                // The late answer runs beside the sweep and the CDN rechecks, so it takes their turn.
                var answers = late
                    ? ResolveExclusive(rows, 2, probeGate, enumerationCts.Token, OnTotal)
                    : streamResolver.ResolveStreamsIncrementallyAsync(rows, 2, enumerationCts.Token, OnTotal);
                await foreach (var enrichedStream in answers.WithCancellation(enumerationCts.Token))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (await ViewerLeftAsync())
                        return true;

                    walked.Add(enrichedStream.Stream);
                    if (Accept(enrichedStream, requeued: true, asked, skipPooled: late))
                    {
                        DeferUnwalked(rows, walked);
                        break;
                    }
                }

                return false;
            }

            // The seed gave up after its own short wait, but the request is still open. Ask those rows
            // again when LocalService does answer (at most the harvest timeout), whatever plays
            // meanwhile: a stream found first can still fail. Runs beside the dead-end message, the
            // sweep and the CDN rechecks, and holds none of them back.
            async Task WaitForLateAnswersAsync()
            {
                if (localLanPlayService is not IV2HarvestProbe pendingProbe)
                    return;

                var waitedPages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (true)
                {
                    Task? pending = null;
                    var page = string.Empty;
                    List<(StreamModel Row, Task? OpenAnswer)> waiting;
                    lock (deferred)
                        waiting = deferred.Where(slowRows.ContainsKey).Select(row => (row, slowRows[row])).ToList();
                    foreach (var (row, openAnswer) in waiting)
                    {
                        if (waitedPages.Contains(row.Url))
                            continue;
                        // Nothing open now, but one was when the row was asked: it has answered since.
                        pending = pendingProbe.PendingV2Answer(row.Url) ?? openAnswer;
                        if (pending is null)
                            continue;
                        page = row.Url;
                        waitedPages.Add(page);
                        break;
                    }

                    if (pending is null)
                        return;

                    // Wanted while we wait: leaving the match cancels the request.
                    using var wantCts = CancellationTokenSource.CreateLinkedTokenSource(enumerationCts.Token);
                    using var want = pendingProbe.WantV2Page(page, wantCts.Token);
                    lock (playbackLock)
                    {
                        _awaitingAnswer = true;
                        // "Nothing yet" (the live game's message) already says it.
                        if (_announcedDeadEnd is null && _healthyStreamCount == 0)
                            _status = WaitingForAnswerStatus;
                    }

                    PublishProgress();
                    var answered = await AnsweredBeforeTheServiceIsLostAsync(pending).ConfigureAwait(false);
                    _awaitingAnswer = false;
                    if (!answered)
                    {
                        // Nothing left to wait for: let go of the request with the search.
                        wantCts.Cancel();
                        return;
                    }

                    if (await ViewerLeftAsync())
                        return;

                    List<StreamModel> lateRows;
                    lock (deferred)
                    {
                        lateRows = deferred.Where(slowRows.ContainsKey).ToList();
                        deferred.RemoveAll(slowRows.ContainsKey);
                    }

                    if (await AskAgainAsync(lateRows, late: true))
                        return;
                }
            }

            // False when the playback ends because the local service gave no verdict first: the
            // result is not held behind an open answer from that service.
            async Task<bool> AnsweredBeforeTheServiceIsLostAsync(Task pending)
            {
                while (!pending.IsCompleted)
                {
                    var next = Volatile.Read(ref changed).Task;
                    var playing = playbackTask;
                    if (playing is { IsCompletedSuccessfully: true } && playing.Result is { } ended
                        && LostTheLocalService(ended))
                        return false;

                    await Task.WhenAny(pending, playing is { IsCompleted: false } ? playing : next)
                        .WaitAsync(enumerationCts.Token).ConfigureAwait(false);
                }

                return true;
            }

            void OnSweepHealthy(EnrichedStream enriched)
            {
                if (enriched.Stream == null)
                    return;
                JudgeRoute(enriched);
                _ = ReportHealthAsync(game, enriched.Stream, "working", null, enriched.Health, enumerationCts.Token);
                JoinPool(enriched);
            }

            // Viewer-first: ask v2/MP seeds alongside the first pass so a page that comes
            // online at kickoff is not stuck behind dead FB rows. The full catalog sweep
            // still starts after the first pass (and LocalService deferred requeues).
            var firstPassDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            priorityAsk = PriorityAskV2PagesAsync(
                game,
                orderedStreams,
                cdnDeferred,
                cdnInFlight,
                confirmedEmpty,
                () =>
                {
                    lock (playbackLock)
                        return streamSwitchingService.CountSwitchable();
                },
                playbackLock,
                OnSweepHealthy,
                CountAnsweredPage,
                () => playbackTask,
                probeGate,
                firstPassDone.Task,
                enumerationCts.Token);

            // Recommended tiers first (rule 1): High-confidence rows may use both
            // LocalService slots, Medium rows one, and finding fills the rest; the head start
            // (TopTierHeadStart.Duration) covers the first pass only. The tiers become the
            // session's (ResolverRaceThrottle.CurrentTiers), so re-queue passes and rechecks
            // keep Medium to one slot ("Medium limited to one slot always").
            var (topTier, mediumTier) = TopTierHeadStart.Select(selectionCoordinator.LatestRecommendations, orderedStreams);
            if (topTier.Count + mediumTier.Count > 0)
            {
                logger.LogInformation(
                    "[StreamResolution] Head start {Seconds}s: High {High}; Medium {Medium}",
                    TopTierHeadStart.Duration.TotalSeconds,
                    string.Join(", ", topTier.Select(row => row.Channel)),
                    string.Join(", ", mediumTier.Select(row => row.Channel)));
            }

            var headStart = raceThrottle?.BeginTopTierHeadStart(topTier, mediumTier, HeadStartTime);
            _tiers = headStart?.Tiers;
            try
            {
                using (headStart)
                {
                    var walked = new HashSet<StreamModel>(ReferenceEqualityComparer.Instance);
                    await foreach (var enrichedStream in streamResolver.ResolveStreamsIncrementallyAsync(
                                       orderedStreams,
                                       2,
                                       enumerationCts.Token,
                                       totalCount =>
                                       {
                                           _totalStreams = totalCount;
                                           PublishProgress();
                                       }).WithCancellation(enumerationCts.Token))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (await ViewerLeftAsync())
                            return outcome;

                        walked.Add(enrichedStream.Stream);
                        if (Accept(enrichedStream, requeued: false))
                        {
                            DeferUnwalked(orderedStreams, walked);
                            break;
                        }
                    }
                }

                for (var pass = 0; pass < DeferredRequeueDelays.Length && deferred.Count > 0; pass++)
                {
                    var retry = deferred.ToList();
                    deferred.Clear();
                    logger.LogInformation(
                        "[StreamResolution] Re-queueing {Count} stream(s) deferred by local-service unavailability (pass {Pass}/{Max}) in {Delay}s",
                        retry.Count, pass + 1, DeferredRequeueDelays.Length, DeferredRequeueDelays[pass].TotalSeconds);
                    await DelayAsync(DeferredRequeueDelays[pass], enumerationCts.Token).ConfigureAwait(false);
                    if (await ViewerLeftAsync())
                        return outcome;

                    if (await AskAgainAsync(retry, late: false))
                        return outcome;
                }

                outcome.DeferredStreamCount = deferred.Count;
            }
            finally
            {
                firstPassDone.TrySetResult();
            }

            // Every ask refused for the VPN and nothing plays: asking all the other pages again would only keep
            // "Finding streams" up before the same answer (Client#298). The next pick asks afresh.
            var refusedOutright = vpnRefusedSeen && deferred.Count > 0 && _healthyStreamCount == 0 && playbackTask == null;

            // Every page has had its turn and nothing plays. The asks below run until the game
            // ends, so say what was found now instead of "finding streams" until then (Client#414).
            if (!refusedOutright && _healthyStreamCount == 0 && playbackTask == null
                && CdnReachabilityPolicy.ShouldKeepRechecking(game, UtcNow()))
            {
                await AnnounceDeadEndAsync(deferred.Count, serviceNotReadySeen).ConfigureAwait(false);
            }

            // Under playbackLock, after the service has been asked: a priority ask still in
            // flight can find a stream meanwhile, and its status must not be overwritten.
            async Task AnnounceDeadEndAsync(int deferredRows, bool serviceNotReady)
            {
                var message = await DeadEndSoFarAsync(deferredRows, serviceNotReady, cancellationToken)
                    .ConfigureAwait(false);
                lock (playbackLock)
                {
                    if (hasPlayedFirstStream)
                        return;
                    _announcedDeadEnd = message;
                    _status = message;
                }

                PublishProgress();
            }

            // The reason can end (a service that finishes starting): each round of asks says it again.
            Task OnSweepRoundAsync(IReadOnlyList<EnrichedStream> answers) =>
                _announcedDeadEnd is null
                    ? Task.CompletedTask
                    : AnnounceDeadEndAsync(
                        answers.Count(a => a.Status == StreamResolutionStatus.Deferred
                                           && a.DeferReason != StreamDeferReason.CdnUnreachable),
                        answers.Any(a => a.DeferReason == StreamDeferReason.ServiceNotReady));
            liveScan = refusedOutright
                ? Task.CompletedTask
                : SweepNewlyOnlinePagesAsync(
                    game,
                    orderedStreams,
                    cdnDeferred,
                    cdnInFlight,
                    confirmedEmpty,
                    () =>
                    {
                        lock (playbackLock)
                            return streamSwitchingService.CountSwitchable();
                    },
                    playbackLock,
                    OnSweepHealthy,
                    CountAnsweredPage,
                    () => playbackTask,
                    probeGate,
                    enumerationCts.Token,
                    OnSweepRoundAsync);
            lateAnswers = WaitForLateAnswersAsync();

            // Pool rows the player gave up on that are still unreachable, those being rechecked right
            // now, and the pool row each one stands for. All three are guarded by poolPending.
            var poolPending = new List<StreamModel>();
            var poolInFlight = new List<StreamModel>();
            var poolRows = new Dictionary<StreamModel, EnrichedStream>(ReferenceEqualityComparer.Instance);

            // When each recheck next checks, while it waits. Both write one status line. Guarded by recheckLine.
            var recheckLine = new object();
            DateTime? cdnNextCheck = null;
            DateTime? poolNextCheck = null;

            // Incomplete while dropped rows are tested or rechecked (Client#493): an answer can start playback.
            TaskCompletionSource? retesting = null;

            // The two rechecks run side by side, so neither holds back the other's rows.
            var cdnRows = RecheckCdnRowsAsync();
            var giveUps = RecheckAfterGiveUpsAsync(cdnRows);
            var dropped = RetestDroppedAsync(cdnRows, Task.WhenAll(priorityAsk, liveScan, lateAnswers, giveUps));
            var viewerLeftDuringRechecks = await Task.WhenAll(cdnRows, giveUps, dropped).ConfigureAwait(false);
            if (viewerLeftDuringRechecks.Contains(true))
                return outcome;

            // Cancelled while an answer was awaited: the search ends as cancelled.
            if (lateAnswers.IsCanceled)
                await lateAnswers.ConfigureAwait(false);
            outcome.CdnUnreachableStreamCount = cdnDeferred.Count + poolPending.Count;
            outcome.DeferredStreamCount = deferred.Count;
            if (deferred.Count > 0)
            {
                logger.LogWarning(
                    "[StreamResolution] {Count} stream(s) still deferred after re-queue passes; local service unavailable (not reported, not dropped)",
                    deferred.Count);
            }

            // CDN unreachable is never dead (Deferred): while fewer than two streams work,
            // the first NoBackupBurstAttempts rechecks wait FirstRecheckWithoutBackup (30s), then
            // the 2/5/10 min ladder applies (also once a backup exists).
            // A row that comes back Healthy joins the pool through Accept (appended, stable
            // numbering). Playback that is already running carries on meanwhile.
            // A late answer can queue rows at any time, so this goes on until it is done and none are left.
            // True when the viewer has left.
            async Task<bool> RecheckCdnRowsAsync()
            {
                var asked = false;
                while (true)
                {
                    var next = Volatile.Read(ref changed).Task;
                    var noMoreAnswers = lateAnswers.IsCompleted;
                    int waiting;
                    lock (cdnDeferred)
                        waiting = cdnDeferred.Count;
                    if (waiting == 0)
                    {
                        if (noMoreAnswers)
                            return false;
                        await Task.WhenAny(lateAnswers, next).ConfigureAwait(false);
                        continue;
                    }

                    // Once rechecks are no longer wanted, a further round would only leave the rows again.
                    if (asked && !CdnReachabilityPolicy.ShouldKeepRechecking(game, UtcNow()))
                    {
                        // The counts below still wait for the last answer.
                        await Task.WhenAny(lateAnswers).ConfigureAwait(false);
                        return false;
                    }

                    asked = true;
                    if (await RunRecheckAsync(
                            cdnDeferred,
                            cdnInFlight,
                            row => Accept(row, requeued: true),
                            due => cdnNextCheck = due,
                            noBackup: () => _healthyStreamCount < 2).ConfigureAwait(false))
                        return true;

                    cancellationToken.ThrowIfCancellationRequested();
                }
            }

            // Client#493: a row the player dropped was judged through the exit its link was asked under.
            // After a change of exit it is tested again, without touching the open player, and joins the
            // pool if it works. With no player open the whole Find is run again instead
            // (ViewingAwareStreamResolutionOrchestrator). Rows that answer CDN unreachable after the
            // CDN recheck above has returned are rechecked from here. True when the viewer has left.
            async Task<bool> RetestDroppedAsync(Task cdnRecheck, Task others)
            {
                void Wake() => Signal();
                streamSwitchingService.DroppedStreamsChanged += Wake;
                Task<bool>? recheck = null;
                try
                {
                    while (true)
                    {
                        var next = Volatile.Read(ref changed).Task;
                        // Cancelled, or the viewer closed the player: nothing more is asked.
                        if (enumerationCts.IsCancellationRequested)
                            return !cancellationToken.IsCancellationRequested && await ViewerLeftAsync();

                        if (recheck is { IsCompleted: true })
                        {
                            if (await recheck.ConfigureAwait(false))
                                return true;
                            recheck = null;
                        }

                        // Marked busy before playback is read, so the give-up watcher cannot miss a retest.
                        if (Volatile.Read(ref retesting) is null)
                            Volatile.Write(ref retesting, new(TaskCreationOptions.RunContinuationsAsynchronously));

                        var playing = playbackTask;
                        var open = playing is { IsCompleted: false };
                        if (open)
                        {
                            var rows = streamSwitchingService.TakeDroppedUnderEarlierExit();
                            if (rows is { Count: > 0 })
                            {
                                try
                                {
                                    if (await RetestAsync([.. rows]).ConfigureAwait(false))
                                        return true;
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    logger.LogWarning(ex, "[StreamResolution] Testing dropped stream(s) again failed");
                                }

                                continue;
                            }
                        }

                        int unreachable;
                        lock (cdnDeferred)
                            unreachable = cdnDeferred.Count;
                        if (recheck is null && unreachable > 0 && cdnRecheck.IsCompletedSuccessfully
                            && CdnReachabilityPolicy.ShouldKeepRechecking(game, UtcNow()))
                        {
                            // Client#544: the cancel for a viewer who left comes from the pool and may not be here yet.
                            if (await ViewerLeftAsync().ConfigureAwait(false))
                                return true;
                            recheck = RunRecheckAsync(
                                cdnDeferred,
                                cdnInFlight,
                                row => Accept(row, requeued: true),
                                due => cdnNextCheck = due,
                                noBackup: () => _healthyStreamCount < 2);
                        }

                        if (recheck is null)
                        {
                            DoneRetesting();
                            if (!open && others.IsCompleted)
                                return false;
                        }

                        var wake = new List<Task> { next };
                        if (open)
                            wake.Add(playing!);
                        if (recheck is not null)
                            wake.Add(recheck);
                        if (!cdnRecheck.IsCompleted)
                            wake.Add(cdnRecheck);
                        if (!others.IsCompleted)
                            wake.Add(others);
                        await Task.WhenAny(wake).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The viewer closed the player, which ends the search.
                    return await ViewerLeftAsync().ConfigureAwait(false);
                }
                finally
                {
                    streamSwitchingService.DroppedStreamsChanged -= Wake;
                    // A recheck started here is awaited however the watch ends: it probes under probeGate.
                    if (recheck is not null)
                        await Task.WhenAny(recheck).ConfigureAwait(false);
                    DoneRetesting();
                }
            }

            void DoneRetesting() => Interlocked.Exchange(ref retesting, null)?.TrySetResult();

            // One round of dropped rows. True when the viewer has left.
            async Task<bool> RetestAsync(List<StreamModel> rows)
            {
                logger.LogInformation(
                    "[StreamResolution] Exit changed: testing {Count} dropped stream(s) again", rows.Count);
                // Whatever still held them from an earlier round is asked here instead.
                lock (deferred)
                    deferred.RemoveAll(rows.Contains);
                // Rows the CDN recheck was waiting for go back to it unless this round gives them a verdict.
                List<StreamModel> unreachable;
                lock (cdnDeferred)
                {
                    unreachable = cdnDeferred.Where(rows.Contains).ToList();
                    cdnDeferred.RemoveAll(rows.Contains);
                }

                try
                {
                    return await AskDroppedAsync(rows, unreachable).ConfigureAwait(false);
                }
                finally
                {
                    ReturnToCdnRecheck(unreachable);
                }
            }

            void ReturnToCdnRecheck(List<StreamModel> rows)
            {
                if (rows.Count == 0)
                    return;
                lock (deferred)
                    deferred.RemoveAll(rows.Contains);
                lock (cdnDeferred)
                    cdnDeferred.AddRange(rows.Where(row => !cdnDeferred.Contains(row)).ToList());
                Signal();
            }

            // The asks of one round. A row leaves <unreachable> once it has a verdict.
            async Task<bool> AskDroppedAsync(List<StreamModel> rows, List<StreamModel> unreachable)
            {
                for (var pass = 0; rows.Count > 0; pass++)
                {
                    var noVerdict = new List<StreamModel>();
                    await foreach (var answer in ResolveExclusive(rows, 2, probeGate, enumerationCts.Token)
                                       .ConfigureAwait(false))
                    {
                        if (await ViewerLeftAsync())
                            return true;
                        // A refusal says nothing about a stream, and a picture is playing: stop asking,
                        // say nothing, and let the next exit change ask.
                        if (answer is { Status: StreamResolutionStatus.Deferred, DeferReason: StreamDeferReason.VpnRefused })
                            return false;
                        Accept(answer, requeued: true, skipPooled: true);
                        if (answer.Status == StreamResolutionStatus.Deferred
                            && answer.DeferReason != StreamDeferReason.CdnUnreachable)
                            noVerdict.Add(answer.Stream);
                        else
                            unreachable.Remove(answer.Stream);
                    }

                    // The service gave no verdict: ask again as the first pass does.
                    rows = noVerdict;
                    if (rows.Count == 0 || pass >= DeferredRequeueDelays.Length)
                        break;
                    lock (deferred)
                        deferred.RemoveAll(rows.Contains);
                    await DelayAsync(DeferredRequeueDelays[pass], enumerationCts.Token).ConfigureAwait(false);
                }

                return false;
            }

            // The player gave up on its last row(s) as CDN unreachable
            // (PlaybackCloseReasons.CdnUnreachable). Those rows stay in the pool,
            // unreported, and are rechecked in the background on the same back-off.
            // A row that comes back healthy starts playback again on its own pool
            // row (same channel number); one now proven dead is reported and dropped;
            // one still unreachable waits for the next round.
            // Watches until nothing left running can start a playback, queueing each give-up for the one
            // recheck that runs beside it. True when the viewer has left.
            async Task<bool> RecheckAfterGiveUpsAsync(Task cdnRecheck)
            {
                var canStartPlayback = Task.WhenAll(priorityAsk, liveScan, lateAnswers, cdnRecheck);
                Task<PlaybackResult?>? seen = null;
                Task<bool>? recheck = null;
                while (true)
                {
                    var next = Volatile.Read(ref changed).Task;
                    // Read before playbackTask and the queue: whatever these started is then visible.
                    var nothingElseCanStart = canStartPlayback.IsCompleted;
                    if (recheck is { IsCompleted: true })
                    {
                        if (await recheck.ConfigureAwait(false))
                            return true;
                        recheck = null;
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var playing = playbackTask;
                    var running = playing is { IsCompleted: false };
                    var gaveUp = false;
                    if (!running && playing is not null && !ReferenceEquals(playing, seen))
                    {
                        seen = playing;
                        gaveUp = await QueueGiveUpAsync(playing).ConfigureAwait(false);
                    }

                    int queued;
                    lock (poolPending)
                        queued = poolPending.Count;
                    // A new give-up is always handed to the recheck, which says so when the game is no
                    // longer live. Rows left from before are only taken up again while it is.
                    if (recheck is null && queued > 0
                        && (gaveUp || CdnReachabilityPolicy.ShouldKeepRechecking(game, UtcNow())))
                    {
                        recheck = RunRecheckAsync(
                            poolPending,
                            poolInFlight,
                            AcceptPoolRecheck,
                            due => poolNextCheck = due);
                    }

                    // Read after playbackTask: a retest marks itself before it reads it.
                    var retest = Volatile.Read(ref retesting)?.Task;
                    if (recheck is null && !running && nothingElseCanStart && retest is null)
                        return false;

                    var wake = new List<Task> { running ? playing! : next };
                    if (retest is not null)
                        wake.Add(retest);
                    if (recheck is not null)
                        wake.Add(recheck);
                    if (!nothingElseCanStart)
                        wake.Add(canStartPlayback);
                    await Task.WhenAny(wake).ConfigureAwait(false);
                }
            }

            // Adds the pool rows to the recheck when that playback gave up as CDN unreachable.
            async Task<bool> QueueGiveUpAsync(Task<PlaybackResult?> playing)
            {
                var ended = await playing.ConfigureAwait(false);
                if (ended is not { Success: false, ViewerLeft: false, IsCdnUnreachable: true }
                    || cancellationToken.IsCancellationRequested)
                    return false;

                List<EnrichedStream> pooled;
                lock (playbackLock)
                    pooled = streamSwitchingService.GetHealthyStreams().ToList();

                var added = 0;
                lock (poolPending)
                {
                    foreach (var row in pooled)
                    {
                        if (row.Stream is not { } stream)
                            continue;
                        poolRows[stream] = row;
                        if (poolPending.Contains(stream) || poolInFlight.Contains(stream))
                            continue;
                        poolPending.Add(stream);
                        added++;
                    }
                }

                if (pooled.Count == 0)
                    return false;

                logger.LogInformation(
                    "[StreamResolution] Player gave up on {Count} pool row(s) as CDN unreachable ({Added} newly queued); rechecking in the background (not reported, not dropped)",
                    pooled.Count, added);
                // Rows that join a recheck already waiting keep its next check on the line.
                if (!PublishRecheckLine())
                {
                    _status = CdnReachabilityPolicy.RecheckingMessage;
                    PublishProgress();
                }

                return true;
            }

            // One recheck loop over <pending>, its waits shown on the shared line. True when the viewer has left.
            async Task<bool> RunRecheckAsync(
                List<StreamModel> pending,
                List<StreamModel> inFlight,
                Action<EnrichedStream> accept,
                Action<DateTime?> setNextCheck,
                Func<bool>? noBackup = null)
            {
                var viewerLeft = await CdnUnreachableRecheckLoop.RunWhileSessionLiveAsync(
                    pending,
                    (rows, token) => ResolveExclusive(rows, 2, probeGate, token),
                    accept,
                    () => playbackTask,
                    ViewerLeftAsync,
                    () => CdnReachabilityPolicy.ShouldKeepRechecking(game, UtcNow()),
                    async (wait, token) =>
                    {
                        await CdnRecheckDelayAsync(wait, token).ConfigureAwait(false);
                        lock (recheckLine)
                            setNextCheck(null);
                    },
                    (_, wait) =>
                    {
                        lock (recheckLine)
                            setNextCheck(UtcNow() + wait);
                        PublishRecheckLine();
                    },
                    logger,
                    enumerationCts.Token,
                    noBackup,
                    inFlight).ConfigureAwait(false);
                // This one is done: the line counts only what the other still waits for.
                if (!viewerLeft)
                    PublishRecheckLine();
                return viewerLeft;
            }

            // False while something plays or neither recheck is waiting: the line is left as it is.
            bool PublishRecheckLine()
            {
                if (playbackTask is { IsCompleted: false })
                    return false;
                lock (recheckLine)
                {
                    var rows = new List<StreamModel>();
                    lock (cdnDeferred)
                    {
                        rows.AddRange(cdnDeferred);
                        rows.AddRange(cdnInFlight);
                    }

                    lock (poolPending)
                    {
                        rows.AddRange(poolPending);
                        rows.AddRange(poolInFlight);
                    }

                    if (CdnRecheckStatus.Line(rows, UtcNow(), cdnNextCheck, poolNextCheck) is not { } line)
                        return false;
                    _status = line;
                    PublishProgress();
                    return true;
                }
            }

            // A recheck of a row the player gave up on as CDN unreachable.
            void AcceptPoolRecheck(EnrichedStream rechecked)
            {
                if (rechecked.Stream == null)
                    return;

                EnrichedStream? poolRow;
                lock (poolPending)
                {
                    if (!poolRows.TryGetValue(rechecked.Stream, out poolRow))
                        return;
                    // Its verdict is in: if it gives up again, it can be queued while the round runs on.
                    poolInFlight.Remove(rechecked.Stream);
                }

                switch (rechecked.Status)
                {
                    case StreamResolutionStatus.Healthy:
                        {
                            _ = ReportHealthAsync(game, rechecked.Stream, "working", null, rechecked.Health, cancellationToken);
                            EnrichedStream? startOn = null;
                            lock (playbackLock)
                            {
                                if (playbackTask is { IsCompleted: true } && SelectInPool(poolRow))
                                {
                                    awaitingPlayableRow = false;
                                    startOn = poolRow;
                                }
                            }

                            if (startOn != null)
                            {
                                logger.LogInformation(
                                    "[StreamResolution] CDN reachable again for {Channel}: restarting playback on its pool row",
                                    startOn.Stream?.Channel);
                                StartPlaybackChain(startOn);
                            }

                            break;
                        }
                    case StreamResolutionStatus.Failed:
                        // The recheck proved the stream itself dead (404, decoy, DNS).
                        _ = ReportHealthAsync(game, rechecked.Stream, "failed", rechecked.ErrorMessage,
                            rechecked.Health, cancellationToken);
                        lock (playbackLock)
                            RemoveFromPool(poolRow);
                        _healthyStreamCount = streamSwitchingService.GetHealthyStreams().Count;
                        PublishProgress();
                        break;
                    case StreamResolutionStatus.Deferred:
                        lock (poolPending)
                        {
                            if (!poolPending.Contains(rechecked.Stream))
                                poolPending.Add(rechecked.Stream);
                        }
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (playbackTask is { IsCompleted: true })
        {
            // Close cancels the resolve CTS while PlayVideoAsync already completed
            // with a viewer-left result - prefer that outcome over a bare cancel.
            var playbackResult = await playbackTask;
            outcome.PlaybackResult = playbackResult;
            if (playbackResult?.ViewerLeft == true)
            {
                outcome.UserClosed = true;
            }
            else if (playbackResult?.IsPlayerUnavailable == true)
            {
                ApplyPlayerUnavailable(outcome, playbackResult);
            }

            _isResolving = false;
            PublishProgress();
            return outcome;
        }
        catch (OperationCanceledException)
        {
            _isResolving = false;
            PublishProgress();
            throw;
        }
        finally
        {
            // Priority v2 ask overlaps the first pass; the full sweep outlives it.
            // A fault in either must not fail the playback outcome.
            try
            {
                await Task.WhenAll(priorityAsk, liveScan, lateAnswers).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[StreamResolution] Local-service sweep stopped; playback is unchanged");
            }
            finally
            {
                probeGate.Dispose();
            }
        }

        // Wait for playback to complete if it was started
        if (playbackTask != null)
        {
            var playbackResult = await playbackTask;
            outcome.PlaybackResult = playbackResult;

            if (playbackResult?.ViewerLeft == true)
            {
                outcome.UserClosed = true;
            }
            else if (playbackResult?.IsPlayerUnavailable == true)
            {
                // The video engine cannot run: nothing was reported or dropped, testing stopped.
                ApplyPlayerUnavailable(outcome, playbackResult);
            }
            else if (playbackResult is { Success: false, IsLocalServiceUnavailable: true })
            {
                // The local service gave no verdict on the fresh /play even after
                // the infrastructure retries. That says nothing about the stream:
                // no "failed" report, the row stays in the pool, and the outcome
                // says "local service unavailable" (same as deferred rows).
                logger.LogWarning("[StreamResolution] Playback deferred - {Message}", playbackResult.Message);
                // "Slow" only while the service still answers; otherwise it is unavailable.
                var slow = playbackResult.IsLocalServiceSlow
                           && localLanPlayService != null
                           && await localLanPlayService.IsAvailableAsync(cancellationToken);
                _status = playbackResult.IsCdnUnreachable
                    ? PlaybackCloseReasons.CdnUnreachable
                    : slow
                        ? SlowAnswerStatus
                        : PlaybackCloseReasons.LocalServiceUnavailable;
                outcome.LocalServiceSlow = slow;
                outcome.LocalServiceUnavailable = !playbackResult.IsCdnUnreachable && !slow;
                PublishProgress();
            }
            else if (playbackResult != null && !playbackResult.Success)
            {
                // RunPlaybackChainAsync already reported the failed row, removed it and
                // played the next one; it only ends on a failure when the pool has nothing untried.
                selectionCoordinator.ResumeTesting();
                _status = "Testing resumed";
                PublishProgress();
            }
        }

        if (_healthyStreamCount == 0 && !outcome.PlayerUnavailable)
        {
            var remoteError = localLanPlayService?.LastRemoteComputeError;
            if (!string.IsNullOrWhiteSpace(remoteError))
            {
                _status = remoteError;
                outcome.RemoteComputeError = remoteError;
            }
            else if (outcome.CdnUnreachableStreamCount > 0 && outcome.DeferredStreamCount == 0)
            {
                // The CDN could not be reached (IP block, CDN down). The rows were
                // not reported or dropped; the local service itself was fine.
                _status = CdnReachabilityPolicy.RecheckingMessage;
                outcome.NoWorkingStreams = true;
            }
            else if (vpnRefusedSeen && outcome.DeferredStreamCount > 0)
            {
                // LocalService refused every ask because this Client wants VPN and the service has no
                // live exit. Say so (its own outcome, not "local service unavailable": the service is fine);
                // no row was tested, failed or dropped.
                _status = vpnRefusalText ?? VpnRefusedStatus;
                outcome.VpnRefusalText = vpnRefusalText;
                outcome.VpnRefused = true;
            }
            else if (serviceNotReadySeen && outcome.DeferredStreamCount > 0)
            {
                // The service is up but still installing its browser: say so, not "unavailable".
                _status = ServiceStartingStatus;
                outcome.LocalServiceUnavailable = true;
            }
            else if (outcome.DeferredStreamCount > 0
                     && deferred.All(slowRows.ContainsKey)
                     && localLanPlayService is { UsesRemoteCompute: false }
                     && await localLanPlayService.IsAvailableAsync(cancellationToken))
            {
                // Up, and still working on it: slow is not unavailable.
                _status = SlowAnswerStatus;
                outcome.LocalServiceSlow = true;
            }
            else if (outcome.DeferredStreamCount > 0)
            {
                // Rows were never answered: the local service, not the streams.
                _status = "Local service unavailable";
                outcome.LocalServiceUnavailable = true;
                outcome.LocalServiceRefusal = localServiceTrust?.RefusalBanner();
            }
            else if (localLanPlayService?.UsesRemoteCompute == true)
            {
                _status = "No working streams found";
                outcome.NoWorkingStreams = true;
            }
            else if (localLanPlayService != null && !await localLanPlayService.IsAvailableAsync(cancellationToken))
            {
                _status = "Local service unavailable";
                outcome.LocalServiceUnavailable = true;
                outcome.LocalServiceRefusal = localServiceTrust?.RefusalBanner();
            }
            else
            {
                _status = "No working streams found";
                outcome.NoWorkingStreams = true;
            }
            PublishProgress();
        }

        _isResolving = false;
        PublishProgress();
        logger.LogInformation("[StreamResolution] Completed. Total={Total}, Tested={Tested}, Healthy={Healthy}",
            streamCount, _streamsTested, _healthyStreamCount);
        return outcome;
    }

    private string SearchingStatus() =>
        localLanPlayService?.UsesRemoteCompute == true ? PairedFindingStatus : "Searching for streams...";

    // The same reasons as the end of the search, except that rows still unanswered by a service
    // that answers are pages with no stream yet, not an unavailable service. A VPN refusal of
    // every page ends the search instead, so it is not one of them.
    private async Task<string> DeadEndSoFarAsync(
        int deferredRows,
        bool serviceNotReady,
        CancellationToken cancellationToken)
    {
        var remoteError = localLanPlayService?.LastRemoteComputeError;
        if (!string.IsNullOrWhiteSpace(remoteError))
            return remoteError;
        if (deferredRows > 0 && serviceNotReady)
            return ServiceStartingStatus;
        if (localLanPlayService is { UsesRemoteCompute: false }
            && !await localLanPlayService.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
            return "Local service unavailable";
        return NothingYetStatus;
    }

    /// <summary>
    /// The player result says the engine itself cannot run: end the session with a clear message.
    /// </summary>
    private void ApplyPlayerUnavailable(StreamResolutionOutcome outcome, PlaybackResult playbackResult)
    {
        outcome.PlaybackResult = playbackResult;
        outcome.PlayerUnavailable = true;
        _status = PlayerUnavailableStatus;
        _isResolving = false;
        PublishProgress();
    }

    /// <summary>
    /// Stops candidate testing the moment the viewer leaves the player (user close or the player window
    /// going away) or the video player turns out to be unavailable. Returns the continuation so callers
    /// and tests can await it deterministically.
    /// </summary>
    internal static Task CancelEnumerationWhenViewerLeaves(Task<PlaybackResult?> playbackTask, CancellationTokenSource enumerationCts) =>
        playbackTask.ContinueWith(
            t =>
            {
                if (t.Status != TaskStatus.RanToCompletion || t.Result is not { } r || (!r.ViewerLeft && !r.IsPlayerUnavailable)) return;
                try { enumerationCts.Cancel(); }
                catch (ObjectDisposedException) { }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);

    /// <summary>A CDN give-up is not one: the service is fine and a late stream can still play.</summary>
    internal static bool LostTheLocalService(PlaybackResult result) =>
        result is { IsLocalServiceUnavailable: true, IsCdnUnreachable: false };

    public void Reset()
    {
        // Under the publish lock, so a line still being published cannot land after the empty one.
        lock (_publishLock)
        {
            _totalStreams = 0;
            _streamsTested = 0;
            _healthyStreamCount = 0;
            _sameStreamPages.Clear();
            _isResolving = false;
            _status = string.Empty;
            _awaitingAnswer = false;
            _nextCheckInSeconds = null;
            _progressSubject.OnNext(new StreamResolutionProgress());
        }
    }

    public Task ReportCurrentStreamAsBadAsync(string? reason = null, CancellationToken cancellationToken = default)
    {
        var currentStream = streamSwitchingService.GetCurrentStream();
        if (currentStream == null)
        {
            return Task.CompletedTask;
        }

        return streamHealthReporter.ReportBadStreamAsync(
            currentStream.Stream.Url,
            currentStream.Stream.Url,
            StreamHealthIdentity.GetStreamName(currentStream.Stream),
            reason,
            cancellationToken);
    }

    /// <summary>CLI-RB-01: mark a stream just found healthy that only the VPN made playable.</summary>
    private void JudgeRoute(EnrichedStream healthy) =>
        healthy.VpnMadePlayable = vpnRouteJudge?.VpnMadePlayable(healthy.Stream?.Url) == true;

    /// <summary>How long the picture details of a check are waited for.</summary>
    internal TimeSpan SizeProbeReportWait { get; set; } = TimeSpan.FromSeconds(10);

    internal async Task ReportHealthAsync(
        Game game,
        StreamModel stream,
        string status,
        string? error,
        StreamHealth? health = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(stream.Url))
        {
            return;
        }

        // Every "working" report here comes from a check made before (or instead of) playback.
        var preStream = status == "working";
        // The verdict is sent at once. A size still being read follows in a report of its own.
        var sizeToFollow = preStream && health is { WhenBitstreamSizeProbed.IsCompleted: false };

        var report = new StreamHealthReport
        {
            StreamUrl = stream.Url,
            StreamName = StreamHealthIdentity.GetStreamName(stream),
            Status = status,
            Error = error,
            // Only a size read from the video itself: the playlist's RESOLUTION is not a measurement.
            Resolution = health?.GetProbedResolution(),
            Bitrate = health?.Bitrate ?? health?.EstimatedBitrate,
            PreStream = preStream ? true : null,
            Framerate = health?.FrameRate,
            VideoCodec = health?.VideoCodec,
            AudioCodec = health?.AudioCodec,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            SessionId = sessionIdProvider.SessionId,
            ClientOs = clientEnvironment.ClientOs,
            ClientVersion = clientEnvironment.ClientVersion,
            LocalServiceOs = clientEnvironment.LocalServiceOs,
            LocalServiceVersion = clientEnvironment.LocalServiceVersion
        };

        await streamHealthService.ReportHealthAsync(game.ApiLeague, game.Home, game.Away, report, cancellationToken);

        if (sizeToFollow)
            await ReportPictureDetailsAsync(game, report, health!);
    }

    /// <summary>
    /// The picture details of a check whose size probe outlived the verdict. Status "unknown"
    /// is neither a success nor a failure, to the API or to this device's history, so arriving
    /// late changes nothing but the details. Sent even if the search has been cancelled since.
    /// </summary>
    private async Task ReportPictureDetailsAsync(Game game, StreamHealthReport verdict, StreamHealth health)
    {
        using var limit = new CancellationTokenSource(SizeProbeReportWait);
        await Task.WhenAny(health.WhenBitstreamSizeProbed, Task.Delay(Timeout.Infinite, limit.Token))
            .ConfigureAwait(false);

        // Only what the verdict did not carry: the size can be read while the verdict is being built,
        // and a bitrate sent twice would count twice.
        var resolution = health.GetProbedResolution();
        var bitrate = health.Bitrate ?? health.EstimatedBitrate;
        if (bitrate == verdict.Bitrate)
            bitrate = null;
        if (resolution == verdict.Resolution)
            resolution = null;
        if (resolution is null && bitrate is null)
            return;

        await streamHealthService.ReportHealthAsync(game.ApiLeague, game.Home, game.Away, new StreamHealthReport
        {
            StreamUrl = verdict.StreamUrl,
            StreamName = verdict.StreamName,
            Status = "unknown",
            Resolution = resolution,
            Bitrate = bitrate,
            PreStream = true,
            Timestamp = verdict.Timestamp,
            SessionId = verdict.SessionId,
            ClientOs = verdict.ClientOs,
            ClientVersion = verdict.ClientVersion,
            LocalServiceOs = verdict.LocalServiceOs,
            LocalServiceVersion = verdict.LocalServiceVersion
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<PlaybackResult?> PlayStreamAsync(
        Game game,
        EnrichedStream enrichedStream,
        IPlaybackLauncher launcher,
        CancellationToken cancellationToken,
        PlayAttempt? attempt = null,
        FirstPlayDelayDiag? firstPlayDiag = null)
    {
        // FB /play tokens are one-shot: find-phase URLs must not be reused for
        // ExoPlayer. Soak rows always re-/play; others keep the cached fast path
        // with a single fresh retry on failure below.
        // One-shot rows whose token expiry is readable with comfortable life left (and
        // that are not known single-use) play the cached URL; a failed start re-/plays once.
        // A startup-race winner already carries its just-fetched URL via Apply — play it
        // without a second /play even when remaining life is under MinComfortableLife.
        var racePlayReady = _racePlayReady.TryRemove(enrichedStream, out _)
            && !string.IsNullOrEmpty(enrichedStream.ResolvedM3U8Url);
        var oneShot = LocalServiceSoakTrust.RequiresFreshM3u8ForPlayback(enrichedStream)
            && !PlaybackUrlReusePolicy.CanReuseCached(enrichedStream, DateTimeOffset.UtcNow);
        // A URL minted under the other VPN route or an earlier exit can be bound to it: resolve again.
        var otherRoute = PlaybackUrlReusePolicy.ResolvedUnderOtherRoute(
            enrichedStream, streamSwitchingService.CurrentWantsVpn, streamSwitchingService.CurrentExit);
        bool usedCachedUrl = !otherRoute
            && (racePlayReady || (!oneShot && !string.IsNullOrEmpty(enrichedStream.ResolvedM3U8Url)));
        string? m3u8Url;
        if (usedCachedUrl)
        {
            logger.LogInformation(
                racePlayReady
                    ? "[StreamResolution] Using race-won M3U8 for playback: {Channel}"
                    : "[StreamResolution] Using cached M3U8 for playback: {Channel}",
                enrichedStream.Stream.Channel);
            m3u8Url = enrichedStream.ResolvedM3U8Url;
        }
        else
        {
            logger.LogInformation(
                oneShot
                    ? "[StreamResolution] Resolving fresh one-shot M3U8 for playback: {Channel}"
                    : "[StreamResolution] Resolving fresh M3U8 for playback: {Channel}",
                enrichedStream.Stream.Channel);
            try
            {
                m3u8Url = await ResolveFreshPlaybackOntoAsync(enrichedStream, cancellationToken);
            }
            catch (InfrastructureUnavailableException ex)
            {
                return LocalServiceUnavailableResult(enrichedStream, ex);
            }
        }

        if (string.IsNullOrEmpty(m3u8Url))
        {
            logger.LogWarning("[StreamResolution] Failed to resolve m3u8 for {Channel}", enrichedStream.Stream.Channel);
            return PlaybackResult.Completed("Failed to resolve m3u8", true);
        }

        var title = $"{game.DisplayHome} vs {game.DisplayAway}";
        using var playbackCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        selectionState.CurrentStream = enrichedStream.Stream;

        // Reset buffering flag and subscribe to buffering events
        _hasBufferingOccurred = false;
        EventHandler<bool>? bufferingHandler = (sender, isBuffering) =>
        {
            if (isBuffering)
            {
                _hasBufferingOccurred = true;
            }
        };
        launcher.BufferingStateChanged += bufferingHandler;

        var reportingTask = StartPlaybackHealthReportingAsync(game, enrichedStream.Stream, launcher, playbackCts.Token);
        PlaybackResult? result;
        // Client#541: whether the session went to another channel during this attempt, and had tried this
        // one. Noted as it happens, because an emptied pool forgets both.
        var wentElsewhere = false;
        var leftTried = false;
        void NoteWhereTheSessionIs()
        {
            if (streamSwitchingService.GetCurrentStream() is not { } current
                || ReferenceEquals(current, enrichedStream)
                || (CatalogRowIdentity.Key(current.Stream) is { Length: > 0 } key
                    && key == CatalogRowIdentity.Key(enrichedStream.Stream)))
            {
                return;
            }

            wentElsewhere = true;
            leftTried |= streamSwitchingService.IsSkippedInCycle(enrichedStream)
                         || !streamSwitchingService.GetHealthyStreams().Contains(enrichedStream);
        }

        // One-shot V1 rows: keep the next 1-2 warm (single-flight) for the whole session.
        using var prewarmLoop = prewarmer?.Start(playbackCts.Token);
        try
        {
            // Warm the next candidate while this one plays so the first Next click is instant.
            PrefetchUpcomingStreamUrl(game, cancellationToken);

            if (attempt != null)
                attempt.PlayerOpened = true;
            firstPlayDiag?.MarkPlayerOpened(
                enrichedStream.Stream.Channel, usedCachedUrl, racePlayReady, logger);
            firstPlayDiag?.Trace?.Picture(enrichedStream);
            logger.LogInformation(
                "[StreamResolution] Opening player: {Channel} usedCached={UsedCached} raceWon={RaceWon} urlHost={Host}",
                enrichedStream.Stream.Channel,
                usedCachedUrl,
                racePlayReady,
                Uri.TryCreate(m3u8Url, UriKind.Absolute, out var openUri) ? openUri.Host : "(relative)");
            using var moves = usedCachedUrl
                ? streamSwitchingService.CurrentStreamIndexChanged.Subscribe(_ => NoteWhereTheSessionIs())
                : null;
            result = await launcher.PlayVideoAsync(
                m3u8Url,
                string.IsNullOrWhiteSpace(enrichedStream.Referer) ? enrichedStream.Stream.Url : enrichedStream.Referer,
                title,
                () => HandleNextStreamRequestedAsync(game, cancellationToken),
                game.DisplayLeague,
                game.DisplayHome,
                game.DisplayAway,
                enrichedStream.RequestHeaders);
        }
        finally
        {
            launcher.BufferingStateChanged -= bufferingHandler;
            playbackCts.Cancel();
            try
            {
                await reportingTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        // If we used a cached URL and it failed immediately, the token may have been
        // invalidated. Re-resolve fresh and retry this same stream once.
        NoteWhereTheSessionIs();
        if (usedCachedUrl && result != null && !result.Success &&
            !result.ViewerLeft && !result.IsLocalServiceUnavailable && !result.IsPlayerUnavailable &&
            StreamCandidateRules.ShouldRetryCachedLink(wentElsewhere, leftTried))
        {
            logger.LogInformation("[StreamResolution] Cached URL failed for {Channel} — retrying with fresh M3U8", enrichedStream.Stream.Channel);
            string? freshUrl;
            try
            {
                freshUrl = await ResolveFreshPlaybackOntoAsync(enrichedStream, cancellationToken);
            }
            catch (InfrastructureUnavailableException ex)
            {
                // The cached token failed and the service could not mint a new one.
                // Without a fresh verdict the stream is not proven dead: defer.
                return LocalServiceUnavailableResult(enrichedStream, ex);
            }
            if (StreamCandidateRules.ShouldAcceptFreshM3U8(m3u8Url, freshUrl))
            {
                // Retry playback with the fresh URL — usedCachedUrl=false so no further retry loop.
                return await PlayStreamAsync(
                    game, enrichedStream, launcher, cancellationToken, attempt, firstPlayDiag);
            }
            logger.LogWarning("[StreamResolution] Fresh M3U8 unavailable or identical for {Channel} — treating as failed", enrichedStream.Stream.Channel);
        }

        return result;
    }

    /// <summary>
    /// Full <c>/play</c> resolve onto the pool row — URL plus Referer/headers/segments —
    /// so first attach matches chip-switch fresh-resolve behavior.
    /// </summary>
    private async Task<string?> ResolveFreshPlaybackOntoAsync(
        EnrichedStream enrichedStream,
        CancellationToken cancellationToken)
    {
        var stream = enrichedStream.Stream;
        if (stream is null)
            return null;

        // FirstPlayOpenStrategy: TryTake before WaitForInFlight so a partner warm
        // is not blocked by a redundant Kick /play.
        if (warmUrls != null)
        {
            if (warmUrls.TryTake(enrichedStream, DateTimeOffset.UtcNow, out var immediate))
            {
                logger.LogInformation("[StreamResolution] Using warm pre-resolved M3U8 for {Channel}", stream.Channel);
                EnrichedStreamM3U8Apply.Apply(enrichedStream, immediate);
                return immediate.Url;
            }

            await warmUrls.WaitForInFlightAsync(enrichedStream, cancellationToken);
            if (warmUrls.TryTake(enrichedStream, DateTimeOffset.UtcNow, out var afterWait))
            {
                logger.LogInformation("[StreamResolution] Using warm pre-resolved M3U8 for {Channel}", stream.Channel);
                EnrichedStreamM3U8Apply.Apply(enrichedStream, afterWait);
                return afterWait.Url;
            }
        }

        // Pause find-phase Chromium starts (ResolverRaceThrottle) so this
        // one-shot /play or /mp is not queued behind sibling harvest and FB
        // /plays — that left "Finding streams" with a rising healthy count
        // while first attach never opened the player.
        using var raceHold = raceThrottle?.BeginRace();
        using var raceLeg = raceThrottle?.MarkRaceLeg();

        var response = await GetM3U8UrlWithInfrastructureRetriesAsync(enrichedStream, cancellationToken)
            .ConfigureAwait(false);

        if (response is null || string.IsNullOrWhiteSpace(response.Url))
            return null;

        EnrichedStreamM3U8Apply.Apply(enrichedStream, response);
        return response.Url;
    }

    private async Task StartPlaybackHealthReportingAsync(
        Game game,
        StreamModel stream,
        IPlaybackLauncher launcher,
        CancellationToken cancellationToken)
    {
        try
        {
            // Report the row that is playing NOW. The native session can
            // make-before-break onto another pool row, and this loop used to keep
            // reporting the first stream's URL long after it had been switched away.
            StreamModel Playing() => streamSwitchingService.GetCurrentStream()?.Stream ?? stream;
            var softRefreshTicks = 0;

            // Wait for player to initialize and extract metadata
            // Windows MediaPlayer fires NaturalVideoSizeChanged after video decodes (~1-2s)
            await Task.Delay(TimeSpan.FromMilliseconds(2500), cancellationToken);

            // Get real metrics from the player service after playback has started
            var initialMetrics = launcher.GetCurrentMetrics();
            var started = Playing();
            _ = streamHealthReporter.ReportPlaybackStartedAsync(started.Url, null,
                StreamHealthIdentity.GetStreamName(started), initialMetrics, cancellationToken);

            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(PlaybackHealthInterval, cancellationToken);

                var metrics = launcher.GetCurrentMetrics();
                if (metrics != null)
                {
                    metrics.IsBuffering = _hasBufferingOccurred;
                    _hasBufferingOccurred = false;
                }

                // Report periodic metrics without duplicating metadata
                var playing = Playing();
                _ = streamHealthReporter.ReportPlaybackMetricsAsync(playing.Url, null,
                    StreamHealthIdentity.GetStreamName(playing), metrics, cancellationToken);

                // Soft-refresh recommendations about every 60s (every other 30s tick).
                softRefreshTicks++;
                if (softRefreshTicks % 2 == 0)
                {
                    _ = EnsureFreshRecommendationsAsync(game, force: false, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task HandleNextStreamRequestedAsync(Game game, CancellationToken cancellationToken)
    {
        // Stable channel numbering (docs/STREAM_PLAYBACK_RULES.md): Next walks the
        // numbered pool in order and Next on the last channel goes to channel 1.
        // Recommendations never re-sort the pool or hijack Next; on wraparound they
        // are only refreshed (chips and the first pick use them).
        if (streamSwitchingService.WouldWrapOnNext())
        {
            _ = await EnsureFreshRecommendationsAsync(game, force: true, cancellationToken);
        }

        var nextStream = streamSwitchingService.GetNextHealthyStream();
        if (nextStream == null)
        {
            logger.LogInformation("[StreamResolution] No next stream available");
            _status = "No next stream available";
            PublishProgress();
            return;
        }

        // Cross-platform Next prepare (<see cref="FirstPlayOpenStrategy.PlanNextPrepare"/>).
        var now = DateTimeOffset.UtcNow;
        var warmReady = warmUrls is not null
            && warmUrls.Peek(nextStream) is { } peek
            && peek.Expiry - now > PlaybackUrlReusePolicy.MinComfortableLife;
        var nextPlan = FirstPlayOpenStrategy.PlanNextPrepare(
            nextStream, now, warmReady, streamSwitchingService.CurrentWantsVpn, streamSwitchingService.CurrentExit);

        if (nextPlan == FirstPlayOpenStrategy.NextPrepareKind.ApplyWarmUnused
            && warmUrls is not null
            && warmUrls.TryTake(nextStream, now, out var warmResponse))
        {
            EnrichedStreamM3U8Apply.Apply(nextStream, warmResponse);
            nextStream.UnusedResolvedUrl = true;
            logger.LogInformation(
                "[StreamResolution] Next onto warm unused {Channel} (FirstPlayOpenStrategy)",
                nextStream.Stream.Channel);
        }
        else if (nextPlan == FirstPlayOpenStrategy.NextPrepareKind.ClearAndResolveFresh)
        {
            nextStream.ResolvedM3U8Url = null;
            logger.LogInformation("[StreamResolution] Next onto one-shot {Channel} - player resolves on attach",
                nextStream.Stream.Channel);
            // Skip Kick when warm already in-flight — attach joins via TryTake-before-wait.
            if (warmUrls is null || !warmUrls.IsWarmOrInFlight(nextStream))
                prewarmer?.Kick();
        }
        else if (nextPlan == FirstPlayOpenStrategy.NextPrepareKind.ResolveFreshOnAttach)
        {
            logger.LogInformation("[StreamResolution] Next onto {Channel} resolved under the other VPN route - player resolves on attach",
                nextStream.Stream.Channel);
            if (warmUrls is null || !warmUrls.IsWarmOrInFlight(nextStream))
                prewarmer?.Kick();
        }
        else if (string.IsNullOrEmpty(nextStream.ResolvedM3U8Url))
        {
            _status = "Switch requested - resolving stream URL...";
            PublishProgress();

            string? resolved;
            var askedUnderVpn = streamSwitchingService.CurrentWantsVpn;
            var askedUnderExit = streamSwitchingService.CurrentExit;
            try
            {
                resolved = await apiService.ResolveM3U8ForPlaybackAsync(
                    nextStream.Stream,
                    $"/{game.ApiLeague}/{game.Home}/{game.Away}",
                    cancellationToken);
            }
            catch (InfrastructureUnavailableException ex)
            {
                // Keep the current stream and the next row: nothing was proven dead.
                logger.LogWarning("[StreamResolution] Next stream {Channel} deferred - local service unavailable: {Message}",
                    nextStream.Stream.Channel, ex.Message);
                _status = PlaybackCloseReasons.SwitchFailed(ex);
                PublishProgress();
                return;
            }

            if (string.IsNullOrEmpty(resolved))
            {
                logger.LogWarning("[StreamResolution] Failed to resolve m3u8 for next stream {Channel}",
                    nextStream.Stream.Channel);
                _status = "Switch failed - could not resolve stream URL";
                PublishProgress();
                return;
            }

            nextStream.ResolvedM3U8Url = resolved;
            nextStream.ResolvedUnderVpn = askedUnderVpn;
            nextStream.ResolvedUnderExit = askedUnderExit;
            nextStream.UnusedResolvedUrl = true;
            logger.LogInformation("[StreamResolution] Resolved fresh M3U8 for next stream {Channel}",
                nextStream.Stream.Channel);
        }
        else
        {
            logger.LogInformation("[StreamResolution] Using unused playback M3U8 for next stream {Channel}",
                nextStream.Stream.Channel);
        }

        // The prepared row itself: a verdict landing since it was picked can number another one
        // ahead of it (Client#505). Next as usual when it has since left the pool or been skipped.
        if ((!streamSwitchingService.IsSkippedInCycle(nextStream) && streamSwitchingService.SwitchToRow(nextStream))
            || streamSwitchingService.SwitchToNextStream())
        {
            // Only a request: the player attaches (and may fail and stay, or move on);
            // the switch is counted when video shows (ProbeSessionTrace, PlayingConfirmed).
            logger.LogInformation("[StreamResolution] Switch requested: {Channel}", nextStream.Stream.Channel);
            _status = "Switching to next stream";
            PublishProgress();
            PrefetchUpcomingStreamUrl(game, cancellationToken);
        }
    }

    private async Task<RecommendationResponse?> EnsureFreshRecommendationsAsync(
        Game game,
        bool force,
        CancellationToken cancellationToken)
    {
        var cached = selectionCoordinator.LatestRecommendations;
        if (!force
            && !StreamRecommendationPolicy.IsStale(
                cached,
                DateTimeOffset.UtcNow,
                StreamRecommendationPolicy.HardRefreshMaxAge))
        {
            return cached;
        }

        try
        {
            var fresh = await streamHealthService.GetRecommendationsAsync(
                game.ApiLeague,
                game.Home,
                game.Away,
                cancellationToken);
            if (fresh != null)
            {
                selectionCoordinator.RememberRecommendations(fresh);
                logger.LogInformation(
                    "[StreamResolution] Refreshed recommendations (force={Force}, count={Count}, generatedAt={GeneratedAt})",
                    force,
                    fresh.Recommended?.Count ?? 0,
                    fresh.GeneratedAt);
            }

            return fresh ?? cached;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[StreamResolution] Recommendation refresh failed");
            return cached;
        }
    }

    /// <summary>
    /// Warm the next candidate's m3u8 in the background so the following Next click stays
    /// instant without relying on a long-lived health-check URL.
    /// </summary>
    private void PrefetchUpcomingStreamUrl(Game game, CancellationToken cancellationToken)
    {
        var current = streamSwitchingService.GetCurrentStream();
        var upcoming = streamSwitchingService.GetNextHealthyStream();
        // With a single candidate, "next" wraps to current — don't re-resolve the live stream.
        if (upcoming?.Stream == null || ReferenceEquals(upcoming, current)) return;

        // One-shot rows: every attach re-/plays or takes a warm URL, so a bare
        // ResolveM3U8ForPlaybackAsync write-back here was a wasted second /play per
        // switch (Android ignored it). The single-flight pre-resolver owns these rows.
        if (LocalServiceSoakTrust.RequiresFreshM3u8ForPlayback(upcoming))
        {
            prewarmer?.Kick();
            return;
        }

        var channel = upcoming.Stream.Channel;
        var path = $"/{game.ApiLeague}/{game.Home}/{game.Away}";
        var stream = upcoming.Stream;

        _ = Task.Run(async () =>
        {
            try
            {
                var askedUnderVpn = streamSwitchingService.CurrentWantsVpn;
                var askedUnderExit = streamSwitchingService.CurrentExit;
                var resolved = await apiService.ResolveM3U8ForPlaybackAsync(stream, path, cancellationToken);
                if (string.IsNullOrEmpty(resolved))
                {
                    logger.LogDebug(
                        "[StreamResolution] Prefetch skipped — no m3u8 for upcoming {Channel}",
                        channel);
                    return;
                }

                // Only write back if this is still the upcoming candidate (user may have switched).
                var stillUpcoming = streamSwitchingService.GetNextHealthyStream();
                if (stillUpcoming?.Stream == stream)
                {
                    stillUpcoming.ResolvedM3U8Url = resolved;
                    stillUpcoming.ResolvedUnderVpn = askedUnderVpn;
                    stillUpcoming.ResolvedUnderExit = askedUnderExit;
                    logger.LogInformation(
                        "[StreamResolution] Prefetched fresh M3U8 for upcoming stream {Channel}",
                        channel);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex,
                    "[StreamResolution] Prefetch failed for upcoming {Channel}",
                    channel);
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Plays <paramref name="first"/>, and while a start fails on the stream itself
    /// (an empty <c>/play</c>, or a player session that ended without playing) reports
    /// that row once, removes it and plays the row that takes its pool index, passing over rows tried
    /// this cycle. It runs
    /// alongside candidate testing, so a failed first play no longer waits for the
    /// whole sweep before the next healthy row is tried.
    /// <para>
    /// Ends on success, the viewer leaving, or a local-service failure (no report, no
    /// removal: the row stays for a later attempt). With nothing untried in the pool it calls
    /// <paramref name="onPoolEmpty"/> under <paramref name="playbackLock"/>, so the next
    /// row to join the pool starts playback.
    /// </para>
    /// </summary>
    internal async Task<PlaybackResult?> RunPlaybackChainAsync(
        Game game,
        EnrichedStream first,
        IPlaybackLauncher launcher,
        Action onPoolEmpty,
        object playbackLock,
        CancellationToken cancellationToken,
        FirstPlayDelayDiag? firstPlayDiag = null,
        IDisposable? startHold = null)
    {
        using var chain = launcher is IPlaybackChainLauncher chained
            ? await chained.BeginChainAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var stream = first;
        while (true)
        {
            var race = await RaceStartAsync(game, stream, playbackLock, cancellationToken, firstPlayDiag, startHold)
                .ConfigureAwait(false);
            startHold = null;
            if (race.Ran)
            {
                if (race.Terminal != null)
                {
                    if (race.Terminal.IsLocalServiceUnavailable)
                    {
                        // No verdict: the chain parks and a later healthy row starts playback.
                        lock (playbackLock)
                            onPoolEmpty();
                        return race.Terminal;
                    }

                    EnrichedStream? afterRace;
                    lock (playbackLock)
                    {
                        afterRace = UntriedCurrentRow();
                        if (afterRace == null)
                            onPoolEmpty();
                    }

                    _healthyStreamCount = streamSwitchingService.GetHealthyStreams().Count;
                    if (afterRace == null)
                    {
                        _status = "All available streams failed - testing others...";
                        PublishProgress();
                        return race.Terminal;
                    }

                    logger.LogInformation(
                        "[StreamResolution] Race produced no playable URL — playing {Next}",
                        afterRace.Stream?.Channel);
                    stream = afterRace;
                    continue;
                }

                if (race.Play != null)
                    stream = race.Play;
            }

            var attempt = new PlayAttempt();
            var result = await PlayStreamAsync(
                    game, stream, launcher, cancellationToken, attempt, firstPlayDiag)
                .ConfigureAwait(false);
            if (result is null || result.Success || result.ViewerLeft || cancellationToken.IsCancellationRequested)
                return result;

            if (result.IsPlayerUnavailable)
            {
                // The engine, not the stream, failed: no report, nothing removed, no retry, and
                // onPoolEmpty is NOT called, so a later healthy row cannot restart playback.
                logger.LogError(
                    "[StreamResolution] Playback stopped - the video player is unavailable: {Message}",
                    result.Message);
                return result;
            }

            if (result.IsLocalServiceUnavailable)
            {
                // Infrastructure, not the stream: no report, nothing removed. A row that
                // joins the pool later (the service is back) starts playback again.
                lock (playbackLock)
                    onPoolEmpty();
                return result;
            }

            // The player never opened: the row we tried is the one that failed. Once it
            // opened, the native session may have moved through the pool, so the row
            // under the pool index is the one it ended on.
            var failed = attempt.PlayerOpened ? streamSwitchingService.GetCurrentStream() : stream;
            if (failed != null)
            {
                _ = ReportHealthAsync(game, failed.Stream, "failed", result.Message, failed.Health, cancellationToken);
                RemoveFromPool(failed);
            }

            EnrichedStream? next;
            lock (playbackLock)
            {
                // Removing the current row leaves the index on the row that took its
                // place (a merged fallback, or the following row, with wrap), or on the next
                // untried one when that was tried. Play that one:
                // the old TryNextHealthyStreamAsync took GetNextHealthyStream() here,
                // which skipped a row, left the pool index on a row that was not playing,
                // and dropped the result of the next play.
                next = UntriedCurrentRow();
                if (next == null)
                    onPoolEmpty();
            }

            _healthyStreamCount = streamSwitchingService.GetHealthyStreams().Count;
            if (next == null)
            {
                _status = "All available streams failed - testing others...";
                PublishProgress();
                return result;
            }

            logger.LogInformation(
                "[StreamResolution] Start failed on {Failed} ({Message}) - playing next healthy {Next}",
                failed?.Stream?.Channel, result.Message, next.Stream?.Channel);
            PublishProgress();
            stream = next;
        }
    }

    /// <summary>What <see cref="RaceStartAsync"/> decided.</summary>
    internal readonly record struct RaceStart(bool Ran, EnrichedStream? Play, PlaybackResult? Terminal);

    /// <summary>
    /// First picture via <see cref="FirstPlayOpenStrategy"/> (all platforms), for the
    /// start row (the first healthy row, first come first served). The start row plays
    /// the link its probe returned (<see cref="FirstPlayOpenStrategy.StartKind.PlayProbedLink"/>);
    /// only a link that genuinely cannot be reused gets a fresh <c>/play</c>, with the
    /// backup warmed beside it for Next. First play never waits for other probes
    /// (docs/PROBE_SCHEDULING_RULES.md rule 12): no drain, no second <c>/play</c>.
    /// </summary>
    internal async Task<RaceStart> RaceStartAsync(
        Game game,
        EnrichedStream stream,
        object playbackLock,
        CancellationToken cancellationToken,
        FirstPlayDelayDiag? firstPlayDiag = null,
        IDisposable? startHold = null)
    {
        // The finding pause StartPlaybackChain took for a fresh start /play (if any):
        // released when this start is decided.
        using var chainHold = startHold;
        if (warmUrls == null || stream.Stream is null)
            return new RaceStart(false, null, null);

        // Let the enumerator add healthy rows it has already produced before we look
        // for a partner. One millisecond, not a sweep: a solo start is not held for
        // candidates that are still resolving.
        await Task.Yield();
        await PartnerLookoutAsync(cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        IReadOnlyList<EnrichedStream> healthy;
        lock (playbackLock)
            healthy = streamSwitchingService.GetHealthyStreams();

        var plan = FirstPlayOpenStrategy.PlanStart(
            stream, healthy, now, warmUrls.IsWarmOrInFlight, streamSwitchingService.CurrentWantsVpn, streamSwitchingService.CurrentExit,
            streamSwitchingService.IsSkippedInCycle);
        if (plan.Kind == FirstPlayOpenStrategy.StartKind.UseExisting)
            return new RaceStart(false, null, null);

        if (plan.Kind == FirstPlayOpenStrategy.StartKind.PlayProbedLink)
        {
            // The probe's link plays as is; a failed start re-/plays once (PlayStreamAsync).
            _racePlayReady[stream] = 0;
            firstPlayDiag?.MarkRaceStarted(logger);
            firstPlayDiag?.MarkRaceWon(stream.Stream.Channel, logger);
            logger.LogInformation(
                "[StreamResolution] First play on the probed link: {Channel} ({Reason}) (healthyCount={Healthy}, msSince1stHealthy={Ms1})",
                stream.Stream.Channel, plan.Reason, healthy.Count, firstPlayDiag?.MsSinceFirstHealthy);
            return new RaceStart(true, stream, null);
        }

        var partner = plan.PartnerToWarm;
        logger.LogInformation(
            "[StreamResolution] Open-recommended first: {Recommended} partnerWarm={Partner} ({Reason}) " +
            "(healthyCount={Healthy}, msSince1stHealthy={Ms1}, msSince2ndHealthy={Ms2})",
            stream.Stream.Channel,
            partner?.Stream?.Channel ?? "(none)",
            plan.Reason,
            healthy.Count,
            firstPlayDiag?.MsSinceFirstHealthy,
            firstPlayDiag?.MsSinceSecondHealthy);
        firstPlayDiag?.MarkRaceStarted(logger);

        // The fresh leg (and the backup warm) take the next free slots ahead of finding
        // (BeginRace pauses new find-phase starts). No drain: first play never waits for
        // the probes already running (rule 12).
        using var raceHold = startHold is null ? raceThrottle?.BeginRace() : null;

        Task<(M3U8Response? Response, RaceLegState State, InfrastructureUnavailableException? Infrastructure)>? partnerTask = null;
        if (partner?.Stream is not null)
        {
            partnerTask = ResolvePartnerWarmAsync(game, partner, playbackLock, cancellationToken);
        }

        M3U8Response? response = null;
        RaceLegState state;
        InfrastructureUnavailableException? infrastructure = null;
        try
        {
            // Recommended leg shares InfrastructureRetryPolicy with ResolveFreshPlaybackOntoAsync.
            // Partner warm stays single-shot (retryInfrastructure: false).
            response = await ResolveRaceLegAsync(stream, cancellationToken, retryInfrastructure: true)
                .ConfigureAwait(false);
            if (response is null || string.IsNullOrWhiteSpace(response.Url))
                state = RaceLegState.Empty;
            else
                state = await ClassifyRaceLegAsync(response, cancellationToken).ConfigureAwait(false);
        }
        catch (InfrastructureUnavailableException ex)
        {
            state = RaceLegState.Infrastructure;
            infrastructure = ex;
        }
        finally
        {
            if (_raceInFlight.TryRemove(stream, out _))
                warmUrls.EndInFlight(stream);
        }

        var after = FirstPlayOpenStrategy.DecideAfterRecommended(state);
        if (after == FirstPlayOpenStrategy.AfterRecommendedKind.OpenRecommended && response is not null)
        {
            EnrichedStreamM3U8Apply.Apply(stream, response);
            _racePlayReady[stream] = 0;
            lock (playbackLock)
                SelectInPool(stream);
            firstPlayDiag?.MarkRaceWon(stream.Stream.Channel, logger);
            logger.LogInformation(
                "[StreamResolution] Open-recommended ready: {Channel}",
                stream.Stream.Channel);
            // Partner warm continues on the second slot for seamless Next — do not await.
            if (partnerTask is not null)
                _ = ObservePartnerWarmAsync(partnerTask, partner?.Stream?.Channel);
            _healthyStreamCount = streamSwitchingService.GetHealthyStreams().Count;
            return new RaceStart(true, stream, null);
        }

        if (FirstPlayOpenStrategy.IsStreamVerdict(state) && stream.Stream is not null)
        {
            var reason = state == RaceLegState.AudioOnly
                ? "No video (audio only)"
                : "Failed to resolve m3u8";
            logger.LogInformation(
                "[StreamResolution] Open-recommended verdict on {Channel}: {Reason}",
                stream.Stream.Channel, reason);
            _ = ReportHealthAsync(game, stream.Stream, "failed", reason, stream.Health, cancellationToken);
            lock (playbackLock)
                RemoveFromPool(stream);
        }

        // Infrastructure (and other Fail kinds): do not ReadyCachedRow / partner-open —
        // that would advance past LocalServiceUnavailable.
        if (after == FirstPlayOpenStrategy.AfterRecommendedKind.Fail)
        {
            if (partnerTask is not null)
                _ = ObservePartnerWarmAsync(partnerTask, partner?.Stream?.Channel);
            logger.LogWarning(
                "[StreamResolution] Open-recommended terminal ({State}) on {Recommended} partner={Partner}",
                state,
                stream.Stream?.Channel,
                partner?.Stream?.Channel ?? "(none)");
            _healthyStreamCount = streamSwitchingService.GetHealthyStreams().Count;
            return new RaceStart(
                true,
                null,
                infrastructure is not null
                    ? PlaybackResult.Completed(
                        $"{PlaybackCloseReasons.For(infrastructure)}: open-recommended infrastructure", true)
                    : PlaybackResult.Completed("Failed to resolve m3u8", true));
        }

        var ready = ReadyCachedRow(stream, partner ?? stream, playbackLock);
        if (ready != null)
        {
            lock (playbackLock)
                SelectInPool(ready);
            logger.LogInformation(
                "[StreamResolution] Open-recommended had no video URL — playing cached {Channel}",
                ready.Stream?.Channel);
            // Partner warm continues for seamless Next — do not abandon the in-flight task.
            if (partnerTask is not null)
                _ = ObservePartnerWarmAsync(partnerTask, partner?.Stream?.Channel);
            _healthyStreamCount = streamSwitchingService.GetHealthyStreams().Count;
            return new RaceStart(true, ready, null);
        }

        if (partnerTask is not null && partner is not null)
        {
            var (partnerResponse, partnerState, partnerInfra) = await partnerTask.ConfigureAwait(false);
            infrastructure ??= partnerInfra;
            if (FirstPlayOpenStrategy.ShouldWarmPartnerLeg(partnerState)
                && partnerResponse is not null
                && !string.IsNullOrWhiteSpace(partnerResponse.Url))
            {
                EnrichedStreamM3U8Apply.Apply(partner, partnerResponse);
                _racePlayReady[partner] = 0;
                lock (playbackLock)
                    SelectInPool(partner);
                firstPlayDiag?.MarkRaceWon(partner.Stream?.Channel, logger);
                logger.LogInformation(
                    "[StreamResolution] Open-recommended fell back to partner: {Channel}",
                    partner.Stream?.Channel);
                _healthyStreamCount = streamSwitchingService.GetHealthyStreams().Count;
                return new RaceStart(true, partner, null);
            }
        }
        else if (partnerTask is not null)
        {
            _ = ObservePartnerWarmAsync(partnerTask, partner?.Stream?.Channel);
        }

        logger.LogWarning(
            "[StreamResolution] Open-recommended produced no playable URL ({Recommended} partner={Partner})",
            stream.Stream?.Channel, partner?.Stream?.Channel ?? "(none)");
        _healthyStreamCount = streamSwitchingService.GetHealthyStreams().Count;
        return new RaceStart(
            true,
            null,
            infrastructure is not null
                ? PlaybackResult.Completed(
                    $"{PlaybackCloseReasons.For(infrastructure)}: open-recommended infrastructure", true)
                : PlaybackResult.Completed("Failed to resolve m3u8", true));
    }

    /// <summary>
    /// Second-slot partner <c>/play</c> for Next capacity — does not gate first picture
    /// when recommended already opened (<see cref="FirstPlayOpenStrategy"/>).
    /// </summary>
    private async Task<(M3U8Response? Response, RaceLegState State, InfrastructureUnavailableException? Infrastructure)> ResolvePartnerWarmAsync(
        Game game,
        EnrichedStream partner,
        object playbackLock,
        CancellationToken cancellationToken)
    {
        if (warmUrls is null || partner.Stream is null)
            return (null, RaceLegState.Empty, null);

        M3U8Response? response = null;
        var state = RaceLegState.Empty;
        InfrastructureUnavailableException? infrastructure = null;
        try
        {
            response = await ResolveRaceLegAsync(partner, cancellationToken).ConfigureAwait(false);
            if (response is null || string.IsNullOrWhiteSpace(response.Url))
                state = RaceLegState.Empty;
            else
                state = await ClassifyRaceLegAsync(response, cancellationToken).ConfigureAwait(false);

            if (FirstPlayOpenStrategy.ShouldWarmPartnerLeg(state) && response is not null)
            {
                var warmAt = DateTimeOffset.UtcNow;
                warmUrls.PutUntil(
                    partner,
                    response,
                    PlaybackRacePolicy.LoserTakeBy(response.Url, warmAt),
                    warmAt);
                logger.LogInformation(
                    "[StreamResolution] Partner warm ready for Next: {Channel}",
                    partner.Stream.Channel);
            }
            else if (FirstPlayOpenStrategy.IsStreamVerdict(state))
            {
                var reason = state == RaceLegState.AudioOnly
                    ? "No video (audio only)"
                    : "Failed to resolve m3u8";
                logger.LogInformation(
                    "[StreamResolution] Partner warm verdict on {Channel}: {Reason}",
                    partner.Stream.Channel, reason);
                _ = ReportHealthAsync(
                    game, partner.Stream, "failed", reason, partner.Health, cancellationToken);
                lock (playbackLock)
                    RemoveFromPool(partner);
            }
        }
        catch (InfrastructureUnavailableException ex)
        {
            infrastructure = ex;
            state = RaceLegState.Infrastructure;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[StreamResolution] Partner warm failed for {Channel}", partner.Stream.Channel);
            infrastructure = new InfrastructureUnavailableException(ex.Message, ex);
            state = RaceLegState.Infrastructure;
        }
        finally
        {
            if (_raceInFlight.TryRemove(partner, out _))
                warmUrls.EndInFlight(partner);
        }

        return (response, state, infrastructure);
    }

    private static async Task ObservePartnerWarmAsync(
        Task<(M3U8Response? Response, RaceLegState State, InfrastructureUnavailableException? Infrastructure)> partnerTask,
        string? _)
    {
        try
        {
            await partnerTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Logged inside ResolvePartnerWarmAsync; keep first picture unblocked.
        }
    }

    /// <summary>
    /// The playback-priority window (rule 11): for <see cref="FirstPlayOpenStrategy.PlaybackPriorityTimeout"/>
    /// from first play, finding is paused only while a backup exists that the prewarmer
    /// still has to warm (<see cref="FirstPlayOpenStrategy.CountBackupsNeedingWarm"/>).
    /// No backup at first play means finding starts at once.
    /// </summary>
    private bool NeedsFreshStart(EnrichedStream first)
    {
        if (warmUrls is null || first.Stream is null)
            return false;
        return FirstPlayOpenStrategy.PlanStart(
                first,
                streamSwitchingService.GetHealthyStreams(),
                DateTimeOffset.UtcNow,
                warmUrls.IsWarmOrInFlight).Kind
            == FirstPlayOpenStrategy.StartKind.ResolveRecommendedOpenFirst;
    }

    private void BeginPlaybackPriorityWindow(CancellationToken cancellationToken)
    {
        if (raceThrottle is null || Interlocked.Exchange(ref _playbackPriorityWindowActive, 1) == 1)
            return;

        logger.LogInformation(
            "[FirstPlayDelay] playback_priority_window timeoutMs={TimeoutMs} prewarmDepth={Depth}",
            (int)FirstPlayOpenStrategy.PlaybackPriorityTimeout.TotalMilliseconds,
            PlaybackUrlReusePolicy.PrewarmDepth);
        // First look now, so a backup that needs warming is protected before the
        // resolver starts its next probe.
        UpdatePlaybackPriorityHold();
        _ = RunPlaybackPriorityWindowAsync(cancellationToken);
    }

    private bool PlaybackPriorityHoldWanted()
    {
        if (warmUrls is null)
            return false;
        var now = DateTimeOffset.UtcNow;
        return FirstPlayOpenStrategy.PlaybackPriorityHolds(
            FirstPlayOpenStrategy.CountBackupsNeedingWarm(
                streamSwitchingService.GetUpcoming(PlaybackUrlReusePolicy.PrewarmDepth)
                    ?? PlaybackUrlReusePolicy.UpcomingInSwitchOrder(
                        streamSwitchingService.GetHealthyStreams(),
                        streamSwitchingService.GetCurrentStream(),
                        PlaybackUrlReusePolicy.PrewarmDepth),
                now,
                row => warmUrls.Peek(row) is { } entry ? (entry.Expiry, entry.ResolvedAt) : null,
                warmUrls.IsUnwarmable));
    }

    private void UpdatePlaybackPriorityHold()
    {
        if (PlaybackPriorityHoldWanted())
        {
            if (_playbackPriorityHold is null && raceThrottle is not null)
            {
                var hold = raceThrottle.BeginPlaybackPriority();
                if (Interlocked.CompareExchange(ref _playbackPriorityHold, hold, null) is null)
                    logger.LogInformation("[FirstPlayDelay] playback_priority_start (backup needs warming)");
                else
                    hold.Dispose();
            }
        }
        else
        {
            EndPlaybackPriorityWindow();
        }
    }

    private async Task RunPlaybackPriorityWindowAsync(CancellationToken cancellationToken)
    {
        try
        {
            var deadline = DateTime.UtcNow + FirstPlayOpenStrategy.PlaybackPriorityTimeout;
            while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                UpdatePlaybackPriorityHold();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            EndPlaybackPriorityWindow();
            Interlocked.Exchange(ref _playbackPriorityWindowActive, 0);
        }
    }

    private void EndPlaybackPriorityWindow()
    {
        var hold = Interlocked.Exchange(ref _playbackPriorityHold, null);
        if (hold is null)
            return;
        hold.Dispose();
        logger.LogInformation("[FirstPlayDelay] playback_priority_end");
    }

    /// <summary>
    /// Fresh <c>/play</c> with <see cref="InfrastructureRetryPolicy"/> — shared by
    /// <see cref="ResolveFreshPlaybackOntoAsync"/> and the open-recommended recommended leg.
    /// </summary>
    private async Task<M3U8Response?> GetM3U8UrlWithInfrastructureRetriesAsync(
        EnrichedStream enrichedStream,
        CancellationToken cancellationToken)
    {
        var stream = enrichedStream.Stream
            ?? throw new ArgumentException("Row has no Stream.", nameof(enrichedStream));

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await apiService.GetM3U8UrlAsync(
                    stream.Url,
                    EnrichedStreamM3U8Apply.PlayerStreamNameForPlayback(stream),
                    stream.ResolutionStrategy,
                    stream.Source,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (InfrastructureUnavailableException ex)
                when (InfrastructureRetryPolicy.ShouldRetryFreshResolve(ex, attempt))
            {
                // A blip (unreachable, our timeout, LS 5xx): ask again, same as
                // the find phase. MP disabled / auth skip straight to the caller.
                var delay = InfrastructureRetryPolicy.FreshResolveDelays[attempt];
                logger.LogWarning(
                    "[StreamResolution] Fresh resolve for {Channel} hit local service unavailable ({Message}) - retry {Attempt} in {Delay}s",
                    stream.Channel, ex.Message, attempt + 1, delay.TotalSeconds);
                await DelayAsync(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<M3U8Response?> ResolveRaceLegAsync(
        EnrichedStream row,
        CancellationToken cancellationToken,
        bool retryInfrastructure = false)
    {
        using var mark = raceThrottle?.MarkRaceLeg();
        if (row.Stream is null)
            return null;
        if (warmUrls != null && warmUrls.BeginInFlight(row))
            _raceInFlight.TryAdd(row, 0);
        if (retryInfrastructure)
            return await GetM3U8UrlWithInfrastructureRetriesAsync(row, cancellationToken).ConfigureAwait(false);
        return await apiService.GetM3U8UrlAsync(
            row.Stream.Url,
            EnrichedStreamM3U8Apply.PlayerStreamNameForPlayback(row.Stream),
            row.Stream.ResolutionStrategy,
            row.Stream.Source,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<RaceLegState> ClassifyRaceLegAsync(M3U8Response response, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(response.Url))
            return RaceLegState.Empty;
        if (playlistProbe is null)
            return RaceLegState.Unverified;

        try
        {
            var verdict = await playlistProbe.ClassifyAsync(response, cancellationToken).ConfigureAwait(false);
            return verdict switch
            {
                PlaylistVideoVerdict.Video => RaceLegState.Video,
                PlaylistVideoVerdict.AudioOnly => RaceLegState.AudioOnly,
                _ => RaceLegState.Unverified,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[StreamResolution] Race playlist probe failed; URL stays unverified");
            return RaceLegState.Unverified;
        }
    }

    private EnrichedStream? ReadyCachedRow(EnrichedStream recommended, EnrichedStream partner, object playbackLock)
    {
        lock (playbackLock)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var row in streamSwitchingService.GetHealthyStreams())
            {
                if (ReferenceEquals(row, recommended) || ReferenceEquals(row, partner))
                    continue;
                if (!PlaybackRacePolicy.NeedsFreshPlay(row, now) && !streamSwitchingService.IsSkippedInCycle(row))
                    return row;
            }
        }

        return null;
    }

    /// <summary>
    /// The row the chain plays next: the one under the pool index, moved on when that one was tried
    /// this cycle (Client#514). Null when the pool has nothing untried.
    /// </summary>
    private EnrichedStream? UntriedCurrentRow()
    {
        var current = streamSwitchingService.GetCurrentStream();
        if (current is null || !streamSwitchingService.IsSkippedInCycle(current))
            return current;
        return streamSwitchingService.SwitchToNextStream() ? streamSwitchingService.GetCurrentStream() : null;
    }

    /// <summary>Moves the pool index onto <paramref name="row"/>. False when it is no longer in the pool.</summary>
    internal bool SelectInPool(EnrichedStream row) =>
        ReferenceEquals(streamSwitchingService.GetCurrentStream(), row) || streamSwitchingService.SwitchToRow(row);

    // Never selects the row first: hosts attach on a selection (Client#509). A row that is already
    // gone (the native session removed it) is left alone.
    internal void RemoveFromPool(EnrichedStream failed) => streamSwitchingService.RemoveRow(failed);

    /// <summary>Whether a <see cref="PlayStreamAsync"/> call got as far as opening the player.</summary>
    internal sealed class PlayAttempt
    {
        public bool PlayerOpened { get; set; }
    }

    private PlaybackResult LocalServiceUnavailableResult(EnrichedStream enrichedStream, InfrastructureUnavailableException ex)
    {
        logger.LogWarning(
            "[StreamResolution] Fresh resolve for {Channel} deferred - local service unavailable: {Message}",
            enrichedStream.Stream?.Channel, ex.Message);
        return PlaybackResult.Completed($"{PlaybackCloseReasons.For(ex)}: {ex.Message}", true);
    }



    /// <summary>
    /// While the first pass is still grinding FB rows, keep asking v2/MP catalog seeds
    /// (one slot) so a page that comes online at kickoff can join the pool early.
    /// Stops when the first pass finishes or the session ends.
    /// </summary>
    private async Task PriorityAskV2PagesAsync(
        Game game,
        IReadOnlyList<StreamModel> catalogRows,
        List<StreamModel> cdnWaiting,
        List<StreamModel> cdnInFlight,
        List<StreamModel> confirmedEmpty,
        Func<int> workingCount,
        object playbackLock,
        Action<EnrichedStream> onHealthy,
        Action<EnrichedStream> onAnswer,
        Func<Task<PlaybackResult?>?> playback,
        SemaphoreSlim probeGate,
        Task firstPassDone,
        CancellationToken cancellationToken)
    {
        var mpPages = LivePageRefreshPolicy.PagesToAskAgain(
                catalogRows, Snapshot(cdnWaiting, cdnInFlight), Snapshot(confirmedEmpty, []))
            .Where(p => p.RequiresV2StreamSelection)
            .ToList();
        if (mpPages.Count == 0)
            return;

        try
        {
            logger.LogInformation(
                "[StreamResolution] Priority v2/MP ask started ({Pages} page(s)) alongside the first pass",
                mpPages.Count);

            while (!cancellationToken.IsCancellationRequested && !firstPassDone.IsCompleted)
            {
                if (PlaybackSessionEnded(playback()) || !GameStillOpen(game))
                    return;
                if (!LivePageRefreshPolicy.KeepScanning(workingCount()))
                    return;

                var untilKickoff = LivePageRefreshPolicy.UntilKickoff(game, UtcNow());
                var delay = LivePageRefreshPolicy.DelayBeforeNextSweep(
                    workingCount(), untilKickoff, playback() is { IsCompleted: false });
                if (delay > TimeSpan.Zero
                    && !await WaitSweepDelayAsync(
                            delay, workingCount, playback, cancellationToken,
                            abandonWhenScanning: false,
                            sessionOpen: () => GameStillOpen(game),
                            untilKickoff: () => LivePageRefreshPolicy.UntilKickoff(game, UtcNow()),
                            wakeEarly: firstPassDone,
                            stopWhenBackedUp: true)
                        .ConfigureAwait(false))
                    return;

                if (firstPassDone.IsCompleted
                    || PlaybackSessionEnded(playback())
                    || !GameStillOpen(game)
                    || !LivePageRefreshPolicy.KeepScanning(workingCount()))
                    return;

                var cdnOwned = Snapshot(cdnWaiting, cdnInFlight);
                var pages = LivePageRefreshPolicy.PagesToAskAgain(
                        catalogRows, cdnOwned, Snapshot(confirmedEmpty, []))
                    .Where(p => p.RequiresV2StreamSelection)
                    .ToList();
                if (pages.Count == 0)
                {
                    // Every v2 page is confirmed empty and none is with the CDN recheck:
                    // nothing can become askable, so stop instead of idling to the end of
                    // the first pass.
                    if (cdnOwned.Count == 0)
                    {
                        logger.LogInformation(
                            "[StreamResolution] Priority v2/MP ask stopped: every v2/MP page is confirmed empty");
                        return;
                    }

                    // Do not exit the loop when every v2 page is temporarily with the CDN
                    // recheck (or otherwise unaskable): keep waiting until firstPassDone so a
                    // page that leaves cdnWaiting mid-pass can still be asked.
                    continue;
                }

                var roundAnswers = new List<EnrichedStream>();
                var roundIncomplete = false;
                foreach (var page in pages)
                {
                    if (firstPassDone.IsCompleted
                        || PlaybackSessionEnded(playback())
                        || cancellationToken.IsCancellationRequested
                        || !GameStillOpen(game)
                        || !LivePageRefreshPolicy.KeepScanning(workingCount()))
                        return;

                    using var pageCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var acquired = false;
                    var priorityVerdicts = new List<EnrichedStream>();
                    var priorityCompleted = false;
                    try
                    {
                        await probeGate.WaitAsync(pageCts.Token).ConfigureAwait(false);
                        acquired = true;
                        if (IsCdnOwned(page, cdnWaiting, cdnInFlight))
                            continue;
                        await foreach (var enriched in streamResolver
                                           .ResolveStreamsIncrementallyAsync(
                                               [page],
                                               LivePageRefreshPolicy.SlotsPerSweep,
                                               pageCts.Token)
                                           .ConfigureAwait(false))
                        {
                            LivePageRefreshPolicy.RestoreCatalogName(enriched.Stream, catalogRows);
                            priorityVerdicts.Add(enriched);
                            NoteConfirmedEmpty(confirmedEmpty, enriched);
                            onAnswer(enriched);
                            if (enriched.Status != StreamResolutionStatus.Healthy || enriched.Stream == null)
                                continue;
                            if (PoolAlreadyHas(playbackLock, enriched.Stream))
                                continue;
                            logger.LogInformation(
                                "[StreamResolution] Priority v2/MP ask found {Stream}",
                                SweepRowLabel(enriched));
                            onHealthy(enriched);
                        }

                        priorityCompleted = true;
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "[StreamResolution] Priority v2/MP ask failed for {Page}", SweepPageLabel(page));
                    }
                    finally
                    {
                        if (acquired)
                            probeGate.Release();
                    }

                    // Only a page whose answer came in whole counts toward the round; a page that threw
                    // part way is an unknown, so it keeps the asks going.
                    if (priorityCompleted)
                        roundAnswers.AddRange(priorityVerdicts);
                    else
                        roundIncomplete = true;
                }

                // The decision is over the whole round, not the first refused page.
                if (!roundIncomplete
                    && !cancellationToken.IsCancellationRequested
                    && ServiceRefusedAndNothingWorks(roundAnswers, workingCount()))
                {
                    logger.LogWarning(
                        "[StreamResolution] Priority v2/MP ask stopped: the local service refused every page and nothing plays; not asking again");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// A round of answers that all say "the local service refused and asking again cannot change
    /// that": the v2 plugin disabled / not registered, not authorised (<see cref="StreamDeferReason.LocalServiceRefused"/>),
    /// or no VPN exit (<see cref="StreamDeferReason.VpnRefused"/>). A restarting service, a timeout or a 5xx is
    /// <see cref="StreamDeferReason.LocalService"/>: retryable, so it never stops the asks. With nothing playable the
    /// live asks stop and the first pass' own bounded retries give the outcome (the "Finding streams" dialog then
    /// closes with its reason). Stopping is for this run of the search only: the next play session asks again,
    /// which is how a VPN exit that comes back is picked up (VPN-refused is the one case that can clear on its own,
    /// and a new search is the cheap, bounded way to notice).
    /// </summary>
    internal static bool ServiceRefusedAndNothingWorks(IReadOnlyCollection<EnrichedStream> verdicts, int working) =>
        working == 0
        && verdicts.Count > 0
        && verdicts.All(v => v is
        {
            Status: StreamResolutionStatus.Deferred,
            DeferReason: StreamDeferReason.LocalServiceRefused or StreamDeferReason.VpnRefused,
        });

    /// <summary>
    /// One catalog page at a time through the local service. The games API list
    /// is unchanged; a page that had no playlist can have one now, and a page
    /// that was playable can stop being playable. Uses a single slot
    /// (<see cref="LivePageRefreshPolicy.SlotsPerSweep"/>). A page that comes
    /// back not healthy is left on screen if it is the one playing, and skipped
    /// the next time the viewer switches.
    /// </summary>
    private async Task SweepNewlyOnlinePagesAsync(
        Game game,
        IReadOnlyList<StreamModel> catalogRows,
        List<StreamModel> cdnWaiting,
        List<StreamModel> cdnInFlight,
        List<StreamModel> confirmedEmpty,
        Func<int> workingCount,
        object playbackLock,
        Action<EnrichedStream> onHealthy,
        Action<EnrichedStream> onAnswer,
        Func<Task<PlaybackResult?>?> playback,
        SemaphoreSlim probeGate,
        CancellationToken cancellationToken,
        Func<IReadOnlyList<EnrichedStream>, Task> onRoundDone)
    {
        try
        {
            logger.LogInformation(
                "[StreamResolution] Local-service sweep started ({Pages} catalog page(s))",
                catalogRows.Count);

            while (!cancellationToken.IsCancellationRequested)
            {
                if (PlaybackSessionEnded(playback()) || !GameStillOpen(game))
                    return;

                var untilKickoff = LivePageRefreshPolicy.UntilKickoff(game, UtcNow());
                var viewerInPlayer = playback() is { IsCompleted: false };
                var working = workingCount();
                var delay = LivePageRefreshPolicy.DelayBeforeNextSweep(
                    working, untilKickoff, viewerInPlayer);
                if (delay > TimeSpan.Zero)
                {
                    if (LivePageRefreshPolicy.KeepScanning(working))
                    {
                        logger.LogInformation(
                            "[StreamResolution] Next local-service sweep in {Seconds:0.#}s ({Working} playable stream(s))",
                            delay.TotalSeconds,
                            working);
                    }
                    else if (untilKickoff > TimeSpan.Zero && delay == untilKickoff)
                    {
                        logger.LogInformation(
                            "[StreamResolution] Viewer is in the player before kickoff; next local-service sweep in {Minutes:0.#} min",
                            delay.TotalMinutes);
                    }
                    else
                    {
                        logger.LogInformation(
                            "[StreamResolution] Resting the local-service sweep for {Minutes:0.#} min ({Working} playable stream(s))",
                            delay.TotalMinutes,
                            working);
                    }

                    if (!await WaitSweepDelayAsync(
                            delay, workingCount, playback, cancellationToken,
                            abandonWhenScanning: !LivePageRefreshPolicy.KeepScanning(working),
                            sessionOpen: () => GameStillOpen(game),
                            untilKickoff: () => LivePageRefreshPolicy.UntilKickoff(game, UtcNow()),
                            onRemaining: NoteNextCheck)
                        .ConfigureAwait(false))
                        return;
                }

                if (PlaybackSessionEnded(playback()) || cancellationToken.IsCancellationRequested || !GameStillOpen(game))
                    return;

                var waiting = Snapshot(cdnWaiting, cdnInFlight);
                var pages = LivePageRefreshPolicy.PagesToAskAgain(catalogRows, waiting, Snapshot(confirmedEmpty, []));
                if (pages.Count == 0)
                {
                    // Nothing to ask, and no CDN back-off to wait out: stop scanning.
                    // Pages the CDN loop already owns stay out until that loop yields a verdict.
                    // Confirmed-empty pages are never asked again, so a catalog of only those
                    // ends here and StartAsync reports "No working streams found".
                    logger.LogInformation(
                        "[StreamResolution] Sweep has no page to ask ({Waiting} left with the CDN recheck)",
                        waiting.Count);
                    if (waiting.Count == 0 && LivePageRefreshPolicy.KeepScanning(workingCount()))
                        return;

                    var sweepWorking = workingCount();
                    var pause = LivePageRefreshPolicy.DelayBeforeNextSweep(
                        sweepWorking,
                        LivePageRefreshPolicy.UntilKickoff(game, UtcNow()),
                        playback() is { IsCompleted: false });
                    if (!await WaitSweepDelayAsync(
                            pause, workingCount, playback, cancellationToken,
                            abandonWhenScanning: !LivePageRefreshPolicy.KeepScanning(sweepWorking),
                            sessionOpen: () => GameStillOpen(game),
                            untilKickoff: () => LivePageRefreshPolicy.UntilKickoff(game, UtcNow()),
                            onRemaining: NoteNextCheck)
                        .ConfigureAwait(false))
                        return;
                    continue;
                }

                logger.LogInformation(
                    "[StreamResolution] Asking the local service about {Count} page(s), one slot at a time ({Working} playable)",
                    pages.Count,
                    workingCount());

                var roundAnswers = new List<EnrichedStream>();
                var roundIncomplete = false;
                foreach (var page in pages)
                {
                    if (PlaybackSessionEnded(playback()) || cancellationToken.IsCancellationRequested || !GameStillOpen(game))
                        return;

                    using var pageCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var playing = playback();
                    if (playing != null)
                    {
                        _ = playing.ContinueWith(
                            completed =>
                            {
                                if (PlaybackSessionEnded(completed))
                                {
                                    try { pageCts.Cancel(); }
                                    catch (ObjectDisposedException) { }
                                }
                            },
                            CancellationToken.None,
                            TaskContinuationOptions.None,
                            TaskScheduler.Default);
                    }

                    var acquired = false;
                    var completed = false;
                    var verdicts = new List<EnrichedStream>();
                    try
                    {
                        await probeGate.WaitAsync(pageCts.Token).ConfigureAwait(false);
                        acquired = true;
                        if (IsCdnOwned(page, cdnWaiting, cdnInFlight))
                            continue;
                        await foreach (var enriched in streamResolver
                                           .ResolveStreamsIncrementallyAsync(
                                               [page],
                                               LivePageRefreshPolicy.SlotsPerSweep,
                                               pageCts.Token)
                                           .ConfigureAwait(false))
                        {
                            LivePageRefreshPolicy.RestoreCatalogName(enriched.Stream, catalogRows);
                            verdicts.Add(enriched);
                            NoteConfirmedEmpty(confirmedEmpty, enriched);
                            onAnswer(enriched);
                            if (enriched.Status != StreamResolutionStatus.Healthy || enriched.Stream == null)
                                continue;
                            if (PoolAlreadyHas(playbackLock, enriched.Stream))
                                continue;
                            logger.LogInformation(
                                "[StreamResolution] Sweep found a new stream {Stream}",
                                SweepRowLabel(enriched));
                            onHealthy(enriched);
                        }

                        completed = true;
                    }
                    catch (Exception ex)
                    {
                        // A replaced playback chain cancels the page token this probe
                        // captured. The session is still live, so that is one page,
                        // not the end of the sweep. The same for a resolver fault.
                        if (cancellationToken.IsCancellationRequested || PlaybackSessionEnded(playback()))
                            return;

                        logger.LogWarning(
                            ex,
                            "[StreamResolution] Local-service sweep failed for {Page}; the sweep is continuing",
                            SweepPageLabel(page));
                    }
                    finally
                    {
                        if (acquired)
                            probeGate.Release();
                    }

                    if (completed && !cancellationToken.IsCancellationRequested)
                    {
                        logger.LogInformation(
                            "[StreamResolution] Sweep {Page}: {Healthy} healthy, {Failed} failed, {Deferred} deferred",
                            SweepPageLabel(page),
                            verdicts.Count(v => v.Status == StreamResolutionStatus.Healthy),
                            verdicts.Count(v => v.Status == StreamResolutionStatus.Failed),
                            verdicts.Count(v => v.Status == StreamResolutionStatus.Deferred));
                        ApplySweepSwitching(playbackLock, verdicts);
                    }

                    // Only a page whose answer came in whole counts toward the round (see the priority ask).
                    if (completed)
                        roundAnswers.AddRange(verdicts);
                    else
                        roundIncomplete = true;
                }

                if (!roundIncomplete && !cancellationToken.IsCancellationRequested && workingCount() == 0)
                    await onRoundDone(roundAnswers).ConfigureAwait(false);

                // The decision is over the whole round, not the first refused page.
                if (!roundIncomplete
                    && !cancellationToken.IsCancellationRequested
                    && ServiceRefusedAndNothingWorks(roundAnswers, workingCount()))
                {
                    logger.LogWarning(
                        "[StreamResolution] Local-service sweep stopped: the local service refused every page and nothing plays; not asking again");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            logger.LogInformation(
                "[StreamResolution] Local-service sweep stopped ({Reason})",
                SweepStopReason(playback, game, cancellationToken));
        }
    }

    private string SweepStopReason(
        Func<Task<PlaybackResult?>?> playback,
        Game game,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return "cancelled";
        if (PlaybackSessionEnded(playback()))
            return "playback ended";
        if (!GameStillOpen(game))
            return "game no longer open";
        return "nothing left to ask";
    }

    private static string SweepPageLabel(StreamModel page)
    {
        if (!string.IsNullOrWhiteSpace(page.Channel))
            return page.Channel.Trim();
        if (Uri.TryCreate(page.Url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
            return uri.Host;
        return "page";
    }

    private static string SweepRowLabel(EnrichedStream row)
    {
        var stream = row.Stream;
        if (stream == null)
            return "row";
        var chip = StreamHealthIdentity.GetStreamName(stream);
        if (!string.IsNullOrWhiteSpace(chip))
            return chip;
        if (!string.IsNullOrWhiteSpace(stream.Channel))
            return stream.Channel.Trim();
        if (Uri.TryCreate(stream.Url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
            return uri.Host;
        return "row";
    }

    private bool PoolAlreadyHas(object playbackLock, StreamModel probed)
    {
        lock (playbackLock)
        {
            foreach (var row in streamSwitchingService.GetHealthyStreams())
            {
                // A failed row lets the new answer through, so it can take the channel.
                if (row.Stream != null && LivePageRefreshPolicy.SameStream(row.Stream, probed)
                    && !streamSwitchingService.IsSkippedInCycle(row))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A finished page probe updates the switch order. Rows that came back healthy
    /// can be switched to again. Rows that did not are passed over. Playback of
    /// the current picture is not interrupted.
    /// </summary>
    private void ApplySweepSwitching(object playbackLock, IReadOnlyList<EnrichedStream> verdicts)
    {
        lock (playbackLock)
        {
            var update = LivePageRefreshPolicy.SwitchingAfterPageProbe(
                streamSwitchingService.GetHealthyStreams().ToList(), verdicts);
            foreach (var row in update.Restore)
                streamSwitchingService.NoteSweepHealth(row, true);
            foreach (var row in update.Skip)
                streamSwitchingService.NoteSweepHealth(row, false);

            if (update.Skip.Count > 0 || update.Restore.Count > 0)
            {
                logger.LogInformation(
                    "[StreamResolution] Sweep switching: pass over [{Skip}], back in the order [{Restore}]",
                    string.Join(", ", update.Skip.Select(SweepRowLabel)),
                    string.Join(", ", update.Restore.Select(SweepRowLabel)));
            }
        }
    }

    /// <summary>
    /// Remembers a page LocalService confirmed empty (<see cref="EnrichedStream.ConfirmedEmpty"/>
    /// on a Failed row) so neither live ask re-asks it this session. Transient and
    /// infrastructure outcomes never carry the flag and are not recorded.
    /// </summary>
    private void NoteConfirmedEmpty(List<StreamModel> confirmedEmpty, EnrichedStream enriched)
    {
        if (enriched is not { ConfirmedEmpty: true, Status: StreamResolutionStatus.Failed, Stream: { } page })
            return;

        var key = StreamHealthIdentity.NormalizeStreamUrl(page.Url);
        if (key.Length == 0)
            return;

        lock (confirmedEmpty)
        {
            if (ContainsUrl(confirmedEmpty, key))
                return;
            confirmedEmpty.Add(page);
        }

        logger.LogInformation(
            "[StreamResolution] {Page} is confirmed empty (no player, no chips); it will not be asked again this session",
            SweepPageLabel(page));
    }

    private static List<StreamModel> Snapshot(List<StreamModel> rows, List<StreamModel> inFlight)
    {
        lock (rows)
        {
            if (inFlight.Count == 0)
                return rows.ToList();
            var combined = new List<StreamModel>(rows.Count + inFlight.Count);
            combined.AddRange(rows);
            combined.AddRange(inFlight);
            return combined;
        }
    }

    private static bool IsCdnOwned(StreamModel page, List<StreamModel> cdnWaiting, List<StreamModel> cdnInFlight)
    {
        var key = StreamHealthIdentity.NormalizeStreamUrl(page.Url);
        if (key.Length == 0)
            return false;

        lock (cdnWaiting)
            return ContainsUrl(cdnWaiting, key) || ContainsUrl(cdnInFlight, key);
    }

    private static bool ContainsUrl(List<StreamModel> list, string normalizedUrl)
    {
        foreach (var row in list)
        {
            if (!string.IsNullOrWhiteSpace(row.Url)
                && string.Equals(StreamHealthIdentity.NormalizeStreamUrl(row.Url), normalizedUrl, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Waits <paramref name="delay"/>, but stops early when playback ends or the
    /// game is no longer open. A five-minute rest (<paramref name="abandonWhenScanning"/>)
    /// also stops when the playable count drops below two. The scan floor does not:
    /// that wait is how scanning stays off the CDN back-off. Returns false when this
    /// sweep should end.
    /// </summary>
    private async Task<bool> WaitSweepDelayAsync(
        TimeSpan delay,
        Func<int> workingCount,
        Func<Task<PlaybackResult?>?> playback,
        CancellationToken cancellationToken,
        bool abandonWhenScanning,
        Func<bool> sessionOpen,
        Func<TimeSpan>? untilKickoff = null,
        Task? wakeEarly = null,
        bool stopWhenBackedUp = false,
        Action<TimeSpan?>? onRemaining = null)
    {
        try
        {
            return await WaitSweepSlicesAsync(
                    delay, workingCount, playback, cancellationToken, abandonWhenScanning, sessionOpen,
                    untilKickoff, wakeEarly, stopWhenBackedUp, onRemaining)
                .ConfigureAwait(false);
        }
        finally
        {
            onRemaining?.Invoke(null);
        }
    }

    /// <summary>The countdown to the next ask, shown while nothing plays.</summary>
    private void NoteNextCheck(TimeSpan? remaining)
    {
        int? seconds = remaining is { } left ? (int)Math.Ceiling(left.TotalSeconds) : null;
        if (_nextCheckInSeconds == seconds)
            return;

        _nextCheckInSeconds = seconds;
        if (_announcedDeadEnd is not null)
            PublishProgress();
    }

    private async Task<bool> WaitSweepSlicesAsync(
        TimeSpan delay,
        Func<int> workingCount,
        Func<Task<PlaybackResult?>?> playback,
        CancellationToken cancellationToken,
        bool abandonWhenScanning,
        Func<bool> sessionOpen,
        Func<TimeSpan>? untilKickoff,
        Task? wakeEarly,
        bool stopWhenBackedUp,
        Action<TimeSpan?>? onRemaining)
    {
        // If this wait began before kickoff while still hunting, wake as soon as
        // kickoff lands so v2/MP pages can be asked without finishing ScanFloor.
        var kickoffWasAhead = untilKickoff?.Invoke() > TimeSpan.Zero;
        var remaining = delay;
        while (remaining > TimeSpan.Zero)
        {
            if (cancellationToken.IsCancellationRequested || PlaybackSessionEnded(playback()) || !sessionOpen())
                return false;

            if (stopWhenBackedUp && !LivePageRefreshPolicy.KeepScanning(workingCount()))
                return false;

            if (abandonWhenScanning && LivePageRefreshPolicy.KeepScanning(workingCount()))
                return true;

            if (kickoffWasAhead
                && LivePageRefreshPolicy.KeepScanning(workingCount())
                && untilKickoff?.Invoke() == TimeSpan.Zero)
            {
                logger.LogInformation(
                    "[StreamResolution] Kickoff reached while scanning; asking the local service now");
                return true;
            }

            if (wakeEarly is { IsCompleted: true })
                return true;

            onRemaining?.Invoke(remaining);
            var slice = remaining > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : remaining;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var waiting = LiveRefreshDelayAsync(slice, linked.Token);
            var playing = playback();
            var done = await Task.WhenAny(SweepWaitRace(waiting, playing, wakeEarly)).ConfigureAwait(false);
            if (!ReferenceEquals(done, waiting))
            {
                linked.Cancel();
                try
                {
                    await waiting.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }

                if (wakeEarly is { IsCompleted: true })
                    return true;

                return !PlaybackSessionEnded(playing);
            }

            try
            {
                await waiting.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            remaining -= slice;
        }

        return !PlaybackSessionEnded(playback()) && sessionOpen();
    }

    /// <summary>
    /// Same window as the CDN recheck: a finished game, or one past the live
    /// window, is no longer in play, so the extra sweep stops and StartAsync
    /// can return. A game with no kick-off stays open until playback ends.
    /// </summary>
    private bool GameStillOpen(Game game) =>
        CdnReachabilityPolicy.ShouldKeepRechecking(game, UtcNow());

    /// <summary>
    /// What one <see cref="WaitSweepDelayAsync"/> slice waits on. <paramref name="playing"/>
    /// and <paramref name="wakeEarly"/> always race when present, even when they completed
    /// after the slice's checks: either can complete while the delay is starting, and
    /// leaving it out would sleep through it (a slice, or forever with an injected delay).
    /// A completed <paramref name="playing"/> then ends the wait via <see cref="PlaybackSessionEnded"/>.
    /// </summary>
    internal static Task[] SweepWaitRace(Task waiting, Task? playing, Task? wakeEarly)
    {
        var race = new List<Task>(3) { waiting };
        if (playing is not null)
            race.Add(playing);
        if (wakeEarly is not null)
            race.Add(wakeEarly);
        return [.. race];
    }

    /// <summary>
    /// The playback chain has finished, so the extra sweep stops and the outcome can
    /// return. Scanning continues while the player is still open, and before anything
    /// has played. A failure inside the chain does not finish it: the chain keeps
    /// going until it has a result to return.
    /// </summary>
    private static bool PlaybackSessionEnded(Task<PlaybackResult?>? playback) =>
        playback is { IsCompleted: true };

    private async IAsyncEnumerable<EnrichedStream> ResolveExclusive(
        List<StreamModel> rows,
        int batchSize,
        SemaphoreSlim probeGate,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
        Action<int>? onTotalStreamsKnown = null)
    {
        var acquired = false;
        try
        {
            await probeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            await foreach (var row in streamResolver
                               .ResolveStreamsIncrementallyAsync(rows, batchSize, cancellationToken, onTotalStreamsKnown)
                               .ConfigureAwait(false))
            {
                yield return row;
            }
        }
        finally
        {
            if (acquired)
                probeGate.Release();
        }
    }

    private bool StillChecking =>
        _isResolving && _healthyStreamCount == 0 && (_awaitingAnswer || _announcedDeadEnd is not null);

    /// <summary>
    /// The one place progress lines affect: while nothing plays, the searching and waiting lines say
    /// whether the open request is queued or being resolved. Every other status is shown as written.
    /// </summary>
    private string ShownStatus()
    {
        var status = _status;
        if (!_isResolving || _healthyStreamCount > 0
            || (status != WaitingForAnswerStatus && status != SearchingStatus()))
            return status;

        return (localLanPlayService as IV2HarvestProbe)?.CurrentV2Phase() switch
        {
            V2PendingPhase.Queued => QueuedAnswerStatus,
            V2PendingPhase.Resolving => ResolvingAnswerStatus,
            _ => status,
        };
    }

    private void PublishProgress()
    {
        // Published from the search and from LocalService's progress lines: reading the state and
        // handing it out under one lock keeps an older snapshot from landing last.
        lock (_publishLock)
        {
            _progressSubject.OnNext(new StreamResolutionProgress
            {
                IsResolving = _isResolving,
                Status = ShownStatus(),
                TotalStreams = _totalStreams,
                StreamsTested = _streamsTested,
                HealthyStreams = _healthyStreamCount,
                SameStreamPages = _sameStreamPages.Count,
                StillChecking = StillChecking,
                NextCheckInSeconds = StillChecking ? _nextCheckInSeconds : null
            });
        }
    }

    /// <summary>
    /// Token of the session currently inside the start gate. A replacement
    /// start reads it to tell a cancelled unwind from a live overlap.
    /// </summary>
    private sealed class ActiveSession(CancellationToken token)
    {
        public CancellationToken Token { get; } = token;
    }

    /// <summary>
    /// Starts <see cref="IRemoteComputeKeepAlive"/> for one relayed resolve
    /// session and stops it when <see cref="StartCoreAsync"/> returns.
    /// </summary>
    private sealed class RelayKeepAliveHold : IDisposable
    {
        private readonly IRemoteComputeKeepAlive? _keepAlive;

        private RelayKeepAliveHold(IRemoteComputeKeepAlive? keepAlive) => _keepAlive = keepAlive;

        public static RelayKeepAliveHold Start(IRemoteComputeKeepAlive? keepAlive, bool hold)
        {
            if (!hold)
            {
                return new RelayKeepAliveHold(null);
            }

            keepAlive?.Start();
            return new RelayKeepAliveHold(keepAlive);
        }

        public void Dispose() => _keepAlive?.Stop();
    }
}
