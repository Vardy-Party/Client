using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using Stream = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming;

public class StreamResolver(
    IStreamHealthChecker healthChecker,
    ILocalLanPlayService localLanPlayService,
    IDiscoveredChipNormalizer chipNormalizer,
    ILogger<StreamResolver> logger,
    ResolverRaceThrottle? raceThrottle = null) : IStreamResolver
{
    /// <summary>
    /// Waits before re-asking an unavailable local service about the same row.
    /// After these the row is <see cref="StreamResolutionStatus.Deferred"/>, never Failed.
    /// </summary>
    internal static readonly TimeSpan[] InfrastructureRetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];

    /// <summary>Test seam for the infrastructure retry waits.</summary>
    internal Func<TimeSpan, CancellationToken, Task> DelayAsync { get; set; } = Task.Delay;

    /// <summary>The session's <c>[probe-timing]</c> log (docs/PROBE_SCHEDULING_RULES.md).</summary>
    private ProbeTimingLog Timing => raceThrottle?.Timing ?? ProbeTimingLog.Detached;

    public async IAsyncEnumerable<EnrichedStream> ResolveStreamsIncrementallyAsync(
        List<Stream> streams,
        int batchSize = 3,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        Action<int>? onTotalStreamsKnown = null)
    {
        if (streams == null || streams.Count == 0)
        {
            logger.LogInformation("[StreamResolver] No streams to resolve");
            yield break;
        }

        var pending = streams.ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var stream in pending)
        {
            seen.Add(CandidateKey(stream));
        }

        // Catalog MP rows often have no chip labels yet — LocalService discovers them
        // on the first /mp. Keep overlay total unknown (indeterminate) until then.
        if (!pending.Any(HasUnknownV2ChipFanOut))
        {
            onTotalStreamsKnown?.Invoke(pending.Count);
        }

        var concurrency = Math.Max(1, batchSize);
        logger.LogInformation(
            "[StreamResolver] Starting incremental resolution of {Count} streams (concurrency {Concurrency}; yield-as-ready; MP single-flight)",
            pending.Count, concurrency);

        // Yield each finished resolve immediately. FB rows run up to `concurrency`
        // at once (one more when playback is comfortable, FbWindow). MP rows have their own lane of one (docs/PROBE_SCHEDULING_RULES.md
        // rules 3-4): LocalService is single-threaded for POST /mp, and an in-flight
        // /mp never takes an FB place. A seed that only lists chips is re-queued as
        // its first chip with the rest beside it (rules 5-6). First play is first
        // come, first served (StreamResolutionOrchestrator, rule 9). Chip siblings
        // from /mp are inserted into `pending` and picked up by FillWindow. With High
        // or Medium recommendations (rule 1) the slots are shared out by tier
        // (StreamTiers, TopTierHeadStart): High up to two, Medium one, finding the rest.
        var gate = new SemaphoreSlim(concurrency + 1, concurrency + 1);
        var inFlight = new List<(Task<ResolveOutcome> Task, bool IsMp)>();
        var started = new HashSet<int>();
        var nextIndex = 0;
        var activeMp = 0;
        var activeFb = 0;
        var pauseLogged = false;
        var harvestProbe = localLanPlayService as IV2HarvestProbe;
        // MP pages this run has touched: while the run lives it wants their harvest; a
        // cancelled run lets go, so LocalService's single /mp is not held for nobody.
        var wantedPages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pageWants = new List<IDisposable>();
        // Rule 1: the head start running when this run began (the first pass only).
        var headStart = raceThrottle?.CurrentHeadStart;
        // The session's tiers: from the head start, and after it from the throttle, so the
        // Medium cap holds in every pass (Deferred re-queues, CDN rechecks).
        var tiers = headStart?.Tiers ?? raceThrottle?.CurrentTiers;
        var yielded = new HashSet<Stream>(ReferenceEqualityComparer.Instance);
        // High rows this run found healthy: with the High rows running they are the "first
        // two Highs" of rule 1; a dead High does not count, so its slot still goes to the
        // next High row.
        var highHealthy = 0;
        // [probe-timing]: when each in-flight resolve took its place (ms since session start).
        var grantedAt = new Dictionary<Task<ResolveOutcome>, long>();
        string TierName(Stream row) => ProbeTimingLog.Tier(tiers, row);

        // Rule 1 (Jon, 13 Nov 2026: "high can occupy 2 slots on local-service, medium only
        // one, then fit in v1 and v2 into gaps"; then "Let a second Medium use a slot only
        // when nothing else is queued"). A free LocalService slot goes to a waiting High row
        // first (High may use both), else to the first Medium row, else to finding (FB /play
        // or MP /mp), else to a second Medium row: a second Medium row waits only while a
        // finding row could take the same place now, so no slot sits idle while a Medium
        // waits. A running Medium probe is never pre-empted. This holds in every pass (the
        // session's tiers). During the head start a Medium row also waits while a High FB row
        // is queued, and finding waits while a tier FB row that may start is queued. After it,
        // only MP rows need that check (the FB window takes rows in try-order: High, Medium,
        // then finding, passing over a Medium row the cap holds).
        // Jon, 13 Nov 2026: "Let finding go before a third High". The first two High rows
        // (running or found healthy this run) keep both slots and the head start; a third or
        // later High row waits while a finding row that answers in one probe (an FB row, or a
        // chip the harvest holds) could take the same place now, and takes it when none could.
        // Rule 11 backup push: while a stream plays with no backup in the pool
        // (ResolverRaceThrottle.BackupWanted), the Medium cap is off, so Medium rows fill the
        // free slots ahead of finding until a second row is playable.
        // Chips of a High (Medium) MP page are High (Medium) rows too (StreamTiers.Inherit).
        bool HoldsFinding(int index)
        {
            var candidate = pending[index];
            if (tiers is null)
                return false;
            var highFbQueued = false;
            var mediumFbQueued = false;
            var mediumRunning = 0;
            var highRunning = 0;
            for (var i = 0; i < pending.Count; i++)
            {
                var row = pending[i];
                var high = tiers.IsHigh(row);
                var medium = !high && tiers.IsMedium(row);
                if ((!high && !medium) || yielded.Contains(row))
                    continue;
                var queued = !started.Contains(i);
                if (queued && !V2PageUrl.IsV2Stream(row))
                {
                    highFbQueued |= high;
                    mediumFbQueued |= medium;
                }

                if (medium && !queued)
                    mediumRunning++;
                if (high && !queued)
                    highRunning++;
            }

            var inHeadStart = headStart is { IsElapsed: false };
            var backupWanted = raceThrottle?.BackupWanted == true;
            var isMp = V2PageUrl.IsV2Stream(candidate);
            // The first two High rows are taken: a queued High row is a third (or later) one.
            var leadHighsTaken = highRunning + highHealthy >= 2;
            if (tiers.IsHigh(candidate))
                return leadHighsTaken && FindingCanTakePlace(isMp, index, forLaterHigh: true);

            // Only a High row that still counts among the first two holds the other tiers.
            var laterHighFbQueued = highFbQueued && leadHighsTaken;
            highFbQueued &= !leadHighsTaken;

            // A later High row yields only to finding that answers in one probe (an FB row,
            // or an MP chip the harvest holds), not to a new /mp page, which holds a slot
            // while the page loads and then needs chip probes: such an MP row waits while a
            // later High FB row is queued.
            if (laterHighFbQueued && isMp && !tiers.IsMedium(candidate)
                && harvestProbe?.IsV2ChipReady(candidate.Url, GetPlayerStreamName(candidate)) != true)
                return true;
            if (tiers.IsMedium(candidate))
            {
                if (mediumRunning >= 1 && !backupWanted && FindingCanTakePlace(isMp, index))
                    return true;
                return highFbQueued && (inHeadStart || isMp);
            }

            // A tier FB row that may start now: any High row, or a Medium row while no
            // Medium row runs (or while a backup is wanted: no Medium cap then).
            var tierFbCanStart = highFbQueued || (mediumFbQueued && (mediumRunning == 0 || backupWanted));
            return tierFbCanStart && (inHeadStart || isMp);
        }

        // A finding row could take the place a second Medium row asks for, now: for the FB
        // window, a queued FB finding row, an MP finding row that would POST /mp now, or a
        // finding /mp seed in flight that, with the running FB rows, fills both LocalService
        // slots; for the MP lane, an MP finding row the lane could start
        // (a chip the harvest holds, or one it can start). A finding row that is only waiting
        // (a chip not sent yet, a page behind another page's harvest) does not count, so it
        // never leaves a slot idle.
        bool FindingCanTakePlace(bool mpLane, int except, bool forLaterHigh = false)
        {
            // A finding /mp seed in flight holds (or is waiting for) a LocalService slot until
            // its chips are listed. With the FB rows in flight it fills both slots: an FB
            // second Medium then waits, so it cannot take the slot ahead of the seed.
            if (!mpLane)
            {
                var seeds = 0;
                for (var i = 0; i < pending.Count; i++)
                {
                    var row = pending[i];
                    if (started.Contains(i) && !yielded.Contains(row) && V2PageUrl.IsV2Stream(row)
                        && GetPlayerStreamName(row) is null && !tiers!.IsHigh(row) && !tiers.IsMedium(row))
                        seeds++;
                }

                if (seeds > 0 && activeFb + seeds >= concurrency)
                    return true;
            }

            for (var i = 0; i < pending.Count; i++)
            {
                if (i == except || started.Contains(i))
                    continue;
                var row = pending[i];

                if (tiers!.IsHigh(row) || tiers.IsMedium(row) || HoldsFinding(i))
                    continue;
                var rowIsMp = V2PageUrl.IsV2Stream(row);
                if (!rowIsMp)
                {
                    if (!mpLane)
                        return true;
                    continue;
                }

                if (activeMp > 0)
                    continue;
                var chip = GetPlayerStreamName(row);
                var ready = harvestProbe?.IsV2ChipReady(row.Url, chip) == true;
                if (forLaterHigh)
                {
                    // A later High row yields only to a chip the harvest holds (MP lane).
                    if (mpLane && ready)
                        return true;
                    continue;
                }

                var canStart = harvestProbe is null || harvestProbe.CanStartMp(row.Url, chip);
                if (mpLane ? ready || canStart : !ready && canStart)
                    return true;
            }

            return false;
        }

        // Records whether a queued row waits on a tier rule (the harness's A3 seam), and
        // whether the loop must wake when the head start elapses.
        bool WaitingOnHeadStart()
        {
            if (tiers is null)
                return false;
            var held = false;
            for (var i = 0; i < pending.Count && !held; i++)
            {
                if (!started.Contains(i) && HoldsFinding(i))
                    held = true;
            }

            tiers.RowsHeld = held;
            if (headStart is null)
                return false;
            headStart.FindingHeld = held && !headStart.IsElapsed;
            return held && !headStart.IsElapsed;
        }

        async Task<ResolveOutcome> StartFbAsync(Stream stream)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await ResolveAndTestStreamAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        // Rule 16: a row holds its place while its health check runs, which needs no
        // LocalService session. With playback long healthy, one more row is in hand, so the
        // next /play starts as soon as a session is free. The throttle still allows two. Not
        // while an MP page or chip waits here; a /mp seed from another run (the priority ask)
        // goes ahead of the extra row in the throttle's queue.
        int FbWindow()
        {
            if (raceThrottle?.PlaybackComfortable != true)
                return concurrency;
            for (var i = 0; i < pending.Count; i++)
            {
                if (!started.Contains(i) && V2PageUrl.IsV2Stream(pending[i]))
                    return concurrency;
            }

            return concurrency + 1;
        }

        bool HasUnstarted()
        {
            for (var i = 0; i < pending.Count; i++)
            {
                if (!started.Contains(i))
                    return true;
            }

            return false;
        }

        void Start(int index, bool isMp)
        {
            started.Add(index);
            nextIndex = FirstUnstarted(pending, started);

            var stream = pending[index];
            if (isMp)
            {
                activeMp++;
                if (harvestProbe is not null && wantedPages.Add(stream.Url))
                    pageWants.Add(harvestProbe.WantV2Page(stream.Url, cancellationToken));
            }
            else
            {
                activeFb++;
            }

            logger.LogInformation(
                "[StreamResolver] Starting resolve {Index}/{Count} for {Channel} ({Kind})",
                index + 1, pending.Count, stream.Channel, isMp ? "MP" : "FB");
            // Logged before the resolve starts: it runs synchronously up to its first wait.
            var grantMs = Timing.Ms;
            Timing.Log(logger, "slot-grant",
                ("lane", isMp ? "mp" : "fb"),
                ("tier", TierName(stream)),
                ("row", stream.Channel),
                ("chip", GetPlayerStreamName(stream)),
                ("page", ProbeTimingLog.Host(stream.Url)),
                ("fb_active", activeFb),
                ("mp_active", activeMp));
            // TrackAsync releases the count even when the start throws before a task exists.
            // The row beyond the usual window gives way to a /mp seed, from this run or another.
            Task<ResolveOutcome> task;
            using (!isMp && activeFb > concurrency ? raceThrottle?.MarkSpareRow() : null)
            {
                task = WorkActivity.TrackAsync(
                    isMp ? "resolve-mp" : "resolve-fb",
                    () => isMp ? ResolveAndTestStreamAsync(stream, cancellationToken) : StartFbAsync(stream));
            }

            grantedAt[task] = grantMs;
            inFlight.Add((task, isMp));
        }

        void FanOutLateV2Chips()
        {
            if (harvestProbe is null)
                return;

            // Snapshot first: InsertUnstarted mutates `pending`, and a deferred
            // LINQ walk over that List throws InvalidOperationException.
            var pages = pending
                .Where(V2PageUrl.IsV2Stream)
                .Select(st => st.Url)
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var pageUrl in pages)
            {
                var labels = harvestProbe.ListedV2Chips(pageUrl);
                if (labels.Count == 0)
                    continue;

                bool SamePage(Stream st) =>
                    V2PageUrl.IsV2Stream(st)
                    && string.Equals(st.Url, pageUrl, StringComparison.OrdinalIgnoreCase);
                var seed = pending.FirstOrDefault(st => SamePage(st) && string.IsNullOrWhiteSpace(st.PlayerStream))
                    ?? pending.First(SamePage);
                var rows = V2StreamExpander.RemainingFromLocalService(seed, labels, selectedChip: null, chipNormalizer);
                var added = rows.Where(st => seen.Add(CandidateKey(st))).ToList();
                if (added.Count == 0)
                    continue;

                tiers?.Inherit(seed, added);
                InsertUnstarted(pending, started, added);
                nextIndex = FirstUnstarted(pending, started);
                onTotalStreamsKnown?.Invoke(pending.Count);
                logger.LogInformation(
                    "[StreamResolver] Late MP chips for {Url}: queued {Extra} ({Chips}); total now {Total}",
                    pageUrl,
                    added.Count,
                    string.Join(", ", added.Select(st => st.PlayerStream)),
                    pending.Count);
            }
        }

        void FillWindow()
        {
            FanOutLateV2Chips();

            // A startup race or the post-first-play priority window holds the
            // LocalService cap: finish what is in flight, start no new browser
            // probe. MP chips the harvest already holds need nothing from
            // LocalService, so they may still be probed (rule 11).
            var raceInFlight = raceThrottle?.RaceInFlight == true;

            // Rule 1: during the head start High and Medium FB rows go before the MP lane,
            // so a finding /mp never takes a slot ahead of them; the MP lane then goes
            // before finding FB rows (MP lane first among finding).
            if (!raceInFlight && headStart is { IsElapsed: false })
                FillFb(tiersOnly: true);

            if (activeMp == 0 && NextMp(raceInFlight) is int mpIndex)
                Start(mpIndex, isMp: true);

            if (raceInFlight)
                return;

            FillFb(tiersOnly: false);
        }

        void FillFb(bool tiersOnly)
        {
            while (activeFb < FbWindow())
            {
                int? pick = null;
                for (var i = nextIndex; i < pending.Count; i++)
                {
                    if (started.Contains(i) || V2PageUrl.IsV2Stream(pending[i]))
                        continue;
                    if (tiersOnly && !tiers!.IsHigh(pending[i]) && !tiers.IsMedium(pending[i]))
                        continue;
                    if (!HoldsFinding(i))
                    {
                        pick = i;
                        break;
                    }
                }

                if (pick is not int index)
                    break;

                Start(index, isMp: false);
            }
        }

        // The MP lane takes a chip the harvest already holds first, so one chip
        // still soaking (up to V2HarvestSession.ProbeReadyWait) does not hold up
        // the ready ones; otherwise the next MP row in queue order that will not just
        // wait on a running harvest (rule 7: a chip the harvest has not answered yet,
        // or another page's row, stays queued and is woken by the harvest). During a
        // race only ready chips may start. A finding row held by the top-tier head
        // start (rule 1) does not start at all.
        int? NextMp(bool readyOnly)
        {
            int? firstMp = null;
            for (var i = nextIndex; i < pending.Count; i++)
            {
                if (started.Contains(i) || !V2PageUrl.IsV2Stream(pending[i]))
                    continue;
                if (HoldsFinding(i))
                    continue;
                var chip = GetPlayerStreamName(pending[i]);
                if (harvestProbe?.IsV2ChipReady(pending[i].Url, chip) == true)
                    return i;
                if (firstMp is null && (harvestProbe is null || harvestProbe.CanStartMp(pending[i].Url, chip)))
                    firstMp = i;
            }

            return readyOnly ? null : firstMp;
        }

        // The MP lane is empty but MP rows are queued: they wait on the running harvest.
        bool V2WaitingOnHarvest()
        {
            if (harvestProbe is null || activeMp > 0)
                return false;
            for (var i = 0; i < pending.Count; i++)
            {
                if (!started.Contains(i) && V2PageUrl.IsV2Stream(pending[i]))
                    return true;
            }

            return false;
        }

        async Task WakeAsync(bool onRace, bool onHarvest, bool onHeadStart, CancellationToken token)
        {
            // Race end, or a harvest change that may have made a chip ready. Only what
            // the loop is actually waiting on: a race wait with no race in flight
            // completes at once and would spin this loop.
            try
            {
                var waits = new List<Task>();
                if (onRace && raceThrottle is not null)
                    waits.Add(raceThrottle.WaitUntilRaceEndsAsync(token));
                if (onHarvest && harvestProbe is not null)
                    waits.Add(harvestProbe.WaitForV2HarvestChangeAsync(token));
                // Rule 7: while no backup exists playlist-only chips are handed over at once,
                // so a change of BackupWanted can make a queued chip ready.
                if (onHarvest && raceThrottle is not null)
                    waits.Add(raceThrottle.WaitForBackupWantedChangeAsync(token));
                if (onHeadStart && headStart is not null)
                    waits.Add(headStart.Elapsed.WaitAsync(token));
                if (waits.Count > 0)
                    await Task.WhenAny(waits).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        try
        {
            FillWindow();

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var waitingOnRace = raceThrottle?.RaceInFlight == true && HasUnstarted();
                if (!waitingOnRace)
                    pauseLogged = false;
                var waitingOnHarvest = V2WaitingOnHarvest();
                var waitingOnHeadStart = WaitingOnHeadStart();

                if (inFlight.Count == 0 && !waitingOnRace && !waitingOnHarvest && !waitingOnHeadStart)
                    break;

                Task<ResolveOutcome>? completedTask;
                if (waitingOnRace || waitingOnHarvest || waitingOnHeadStart)
                {
                    if (waitingOnRace && inFlight.Count == 0 && !pauseLogged)
                    {
                        pauseLogged = true;
                        logger.LogInformation(
                            "[StreamResolver] Pausing candidate testing while a playback race holds the local-service cap");
                    }

                    using var wakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    // Arm the wake first, then look again: a chip that turned ready (or a
                    // race that ended) after the last FillWindow cannot be missed.
                    var wake = WakeAsync(waitingOnRace, waitingOnHarvest, waitingOnHeadStart, wakeCts.Token);
                    FillWindow();
                    var first = await Task.WhenAny(inFlight.Select(x => (Task)x.Task).Append(wake)).ConfigureAwait(false);
                    wakeCts.Cancel();
                    await wake.ConfigureAwait(false);
                    if (ReferenceEquals(first, wake))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        FillWindow();
                        continue;
                    }

                    completedTask = (Task<ResolveOutcome>)first;
                }
                else
                {
                    completedTask = await Task.WhenAny(inFlight.Select(x => x.Task)).ConfigureAwait(false);
                }

                var index = inFlight.FindIndex(x => ReferenceEquals(x.Task, completedTask));
                var entry = inFlight[index];
                inFlight.RemoveAt(index);
                if (entry.IsMp)
                    activeMp--;
                else
                    activeFb--;

                var outcome = await entry.Task.ConfigureAwait(false);
                var done = outcome.Enriched.Stream;
                var doneChip = GetPlayerStreamName(done);
                // Rule 7 early-chip retry (Jon, 13 Nov 2026): a playlist-only chip handed over
                // early (no backup yet) that failed its health check is not dead yet; the
                // harvest hands it over once more after the configured delay (10s by default).
                var retryEarly = entry.IsMp && !outcome.RequeueAsChip
                    && outcome.Enriched.Status == StreamResolutionStatus.Failed
                    && outcome.Enriched.Health is not null
                    && harvestProbe?.RetryEarlyV2Chip(done.Url, doneChip) == true;
                grantedAt.Remove(entry.Task, out var grantedMs);
                Timing.Log(logger, "slot-release",
                    ("lane", entry.IsMp ? "mp" : "fb"),
                    ("tier", TierName(done)),
                    ("row", done.Channel),
                    ("chip", doneChip),
                    ("held_ms", Timing.Ms - grantedMs),
                    ("result", outcome.RequeueAsChip ? "chips-listed" : retryEarly ? "retry-queued" : outcome.Enriched.Status.ToString()));

                if (outcome.RequeueAsChip)
                {
                    // Rules 5-6: the seed only listed chips. It goes back in the queue as
                    // its first chip (same object, so the orchestrator keeps its catalog
                    // place) with every other chip beside it; the harvest carries on.
                    var seed = outcome.Enriched.Stream;
                    var seedIndex = pending.FindIndex(s => ReferenceEquals(s, seed));
                    if (seedIndex >= 0)
                    {
                        pending.RemoveAt(seedIndex);
                        started.Remove(seedIndex);
                        ShiftStarted(started, seedIndex + 1, -1);
                    }

                    seen.Add(CandidateKey(seed));
                    var rows = new List<Stream> { seed };
                    rows.AddRange(outcome.Siblings.Where(s => seen.Add(CandidateKey(s))));
                    // Rule 1: the chips of a High (Medium) page are High (Medium) rows.
                    tiers?.Inherit(seed, rows);
                    InsertUnstarted(pending, started, rows);
                    nextIndex = FirstUnstarted(pending, started);
                    onTotalStreamsKnown?.Invoke(pending.Count);
                    logger.LogInformation(
                        "[StreamResolver] MP page {Url} listed {Extra} chips ({Chips}); queued as rows; total now {Total}",
                        seed.Url,
                        rows.Count,
                        string.Join(", ", rows.Select(s => s.PlayerStream)),
                        pending.Count);

                    cancellationToken.ThrowIfCancellationRequested();
                    FillWindow();
                    continue;
                }

                seen.Add(CandidateKey(outcome.Enriched.Stream));

                var added = outcome.Siblings.Count > 0
                    ? EnqueueV2SiblingsNext(pending, started, ref nextIndex, seen, outcome.Siblings)
                    : [];
                if (added.Count > 0)
                    tiers?.Inherit(outcome.Enriched.Stream, added);

                // Publish total once MP chip inventory is known (siblings and/or sole chip).
                if (entry.IsMp || outcome.Siblings.Count > 0)
                {
                    onTotalStreamsKnown?.Invoke(pending.Count);
                }

                if (added.Count > 0)
                {
                    logger.LogInformation(
                        "[StreamResolver] LocalService listed {Extra} more MP chips ({Chips}) for {Url}; total now {Total}",
                        added.Count,
                        string.Join(", ", added.Select(s => s.PlayerStream)),
                        outcome.Enriched.Stream.Url,
                        pending.Count);
                }

                if (retryEarly)
                {
                    // Back in the queue, unstarted: it holds no lane and no LocalService slot
                    // while it waits, and starts again when the harvest wakes the loop. Not
                    // yielded, so the pool (and channel numbers) see one verdict only.
                    var retryIndex = pending.FindIndex(s => ReferenceEquals(s, done));
                    if (retryIndex >= 0)
                    {
                        started.Remove(retryIndex);
                        nextIndex = FirstUnstarted(pending, started);
                    }

                    logger.LogInformation(
                        "[StreamResolver] MP chip {Chip} on {Url} failed its early check ({Status}); one retry queued",
                        doneChip, done.Url, outcome.Enriched.Health!.Status);
                    Timing.Log(logger, "chip-retry-queued",
                        ("row", done.Channel),
                        ("chip", doneChip),
                        ("tier", TierName(done)),
                        ("page", ProbeTimingLog.Host(done.Url)),
                        ("first_result", outcome.Enriched.Health.Status));
                    cancellationToken.ThrowIfCancellationRequested();
                    FillWindow();
                    continue;
                }

                logger.LogInformation("[StreamResolver] Yielding resolved stream: {Channel} ({Status})",
                    outcome.Enriched.Stream.Channel, outcome.Enriched.Status);
                var handover = entry.IsMp ? harvestProbe?.V2ChipHandover(done.Url, doneChip) : null;
                Timing.Log(logger, "verdict",
                    ("row", done.Channel),
                    ("chip", doneChip),
                    ("tier", TierName(done)),
                    ("lane", entry.IsMp ? "mp" : "fb"),
                    ("status", outcome.Enriched.Status),
                    ("reason", VerdictReason(outcome.Enriched)),
                    ("handover", handover),
                    ("after_retry", handover == "retry" ? true : null),
                    ("cdn", ProbeTimingLog.Host(outcome.Enriched.ResolvedM3U8Url)));
                yielded.Add(outcome.Enriched.Stream);
                if (outcome.Enriched.Status == StreamResolutionStatus.Healthy && tiers?.IsHigh(outcome.Enriched.Stream) == true)
                    highHealthy++;
                yield return outcome.Enriched;

                cancellationToken.ThrowIfCancellationRequested();
                FillWindow();
            }
        }
        finally
        {
            foreach (var want in pageWants)
                want.Dispose();
            if (headStart is not null)
                headStart.FindingHeld = false;
            if (tiers is not null)
                tiers.RowsHeld = false;
        }

        logger.LogInformation("[StreamResolver] Completed incremental resolution of all streams");
    }

    public async Task<string?> ResolveM3U8UrlAsync(
        Stream stream,
        string refererUrl,
        CancellationToken cancellationToken = default)
    {
        try
        {
            logger.LogInformation("[StreamResolver] Resolving m3u8 URL for single stream: {Channel}", stream.Channel);

            var m3u8Url = await GetM3U8UrlInternalAsync(stream, cancellationToken);

            if (!string.IsNullOrEmpty(m3u8Url))
            {
                logger.LogInformation("[StreamResolver] Successfully resolved m3u8 URL for {Channel}", stream.Channel);
                return m3u8Url;
            }

            logger.LogWarning("[StreamResolver] No m3u8 URL returned for {Channel}", stream.Channel);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[StreamResolver] Failed to resolve m3u8 URL for {Channel} with {url}", stream.Channel,
                stream.Url);
            return null;
        }
    }

    private readonly record struct ResolveOutcome(EnrichedStream Enriched, IReadOnlyList<Stream> Siblings, bool RequeueAsChip = false);

    /// <summary>Why a row is not healthy, for the <c>[probe-timing]</c> verdict line (null when healthy).</summary>
    private static string? VerdictReason(EnrichedStream enriched)
    {
        if (enriched.Status == StreamResolutionStatus.Healthy)
            return null;
        if (enriched.DeferReason != StreamDeferReason.None)
            return enriched.DeferReason.ToString();
        if (enriched.Health is { } health)
            return health.Status.ToString();
        return string.IsNullOrEmpty(enriched.ResolvedM3U8Url) ? "no-playlist" : "error";
    }

    private static string CandidateKey(Stream stream) =>
        $"{stream.Url}\n{stream.PlayerStream?.Trim() ?? ""}";

    private Task<ResolveOutcome> ResolveAndTestStreamAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        return ResolveAndTestStreamInternalAsync(stream, cancellationToken);
    }

    private async Task<ResolveOutcome> ResolveAndTestStreamInternalAsync(Stream stream,
        CancellationToken cancellationToken)
    {
        var enriched = new EnrichedStream { Stream = stream, Status = StreamResolutionStatus.Pending };

        if (StreamCandidateRules.ShouldSkipCountdown(stream.IsCountdown))
        {
            enriched.Status = StreamResolutionStatus.Failed;
            enriched.ErrorMessage = "Stream page is in countdown (not started yet)";
            logger.LogInformation("[StreamResolver] Skipping {Channel}: countdown active on stream page", stream.Channel);
            return new ResolveOutcome(enriched, []);
        }

        try
        {
            // Step 1: Resolve m3u8 URL
            logger.LogInformation("[StreamResolver] Resolving m3u8 for {Channel}", stream.Channel);
            M3U8Response? m3u8Response;
            try
            {
                m3u8Response = await ResolveWithInfrastructureRetryAsync(stream, cancellationToken);
            }
            catch (LocalServiceUnavailableException ex) when (ex.Reason == LocalServiceUnavailableReason.CdnUnreachable)
            {
                // The service ran but could not reach the CDN. Not dead: the
                // orchestrator rechecks it after a back-off (2 min, 5 min, 10 min).
                enriched.Status = StreamResolutionStatus.Deferred;
                enriched.DeferReason = StreamDeferReason.CdnUnreachable;
                enriched.ErrorMessage = ex.Message;
                logger.LogWarning("[StreamResolver] Deferring {Channel}: {Error}", stream.Channel, enriched.ErrorMessage);
                return new ResolveOutcome(enriched, []);
            }
            catch (LocalServiceUnavailableException ex) when (ex.Reason == LocalServiceUnavailableReason.VpnRefused)
            {
                // LocalService refused because this Client wants VPN and the service has no live
                // exit. Nothing is known about the stream: never Failed, never reported, never
                // counted as tested. The orchestrator stops the walk at the first one.
                enriched.Status = StreamResolutionStatus.Deferred;
                enriched.DeferReason = StreamDeferReason.VpnRefused;
                enriched.VpnRefusalText = ex.VpnRefusal?.Text;
                enriched.ErrorMessage = ex.Message;
                logger.LogWarning("[StreamResolver] Deferring {Channel}: {Error}", stream.Channel, enriched.ErrorMessage);
                return new ResolveOutcome(enriched, []);
            }
            catch (LocalServiceUnavailableException ex) when (ex.Reason == LocalServiceUnavailableReason.NotReady)
            {
                // The service is starting (browser installing). Nothing is known about the stream: never
                // Failed, never reported; the orchestrator says so and asks again.
                enriched.Status = StreamResolutionStatus.Deferred;
                enriched.DeferReason = StreamDeferReason.ServiceNotReady;
                enriched.ErrorMessage = ex.Message;
                logger.LogInformation("[StreamResolver] Deferring {Channel}: {Error}", stream.Channel, enriched.ErrorMessage);
                return new ResolveOutcome(enriched, []);
            }
            catch (LocalServiceUnavailableException ex) when (ex.Reason is LocalServiceUnavailableReason.V2Disabled or LocalServiceUnavailableReason.Unauthorized)
            {
                // The service answered and refused for a reason that asking again cannot change.
                // Nothing is known about the stream: never Failed, never reported.
                enriched.Status = StreamResolutionStatus.Deferred;
                enriched.DeferReason = StreamDeferReason.LocalServiceRefused;
                enriched.ErrorMessage = $"Local service unavailable ({ex.Reason}): {ex.Message}";
                logger.LogWarning("[StreamResolver] Deferring {Channel}: {Error}", stream.Channel, enriched.ErrorMessage);
                return new ResolveOutcome(enriched, []);
            }
            catch (LocalServiceUnavailableException ex)
            {
                // The service didn't answer, so we know nothing about this
                // stream. Never Failed, never reported; the orchestrator re-queues it.
                enriched.Status = StreamResolutionStatus.Deferred;
                enriched.DeferReason = StreamDeferReason.LocalService;
                enriched.RequestUnanswered = ex.Reason is LocalServiceUnavailableReason.CallTimeout
                    or LocalServiceUnavailableReason.ConnectionFailed
                    or LocalServiceUnavailableReason.EndpointUnknown;
                enriched.ErrorMessage = $"Local service unavailable ({ex.Reason}): {ex.Message}";
                enriched.SearchRanOut = ex.SearchRanOut;
                // Taken with the verdict: an answer landing before the search reads the row is still read.
                if (ex.Reason == LocalServiceUnavailableReason.CallTimeout)
                    enriched.MarkServiceSlow((localLanPlayService as IV2HarvestProbe)?.PendingV2Answer(stream.Url));
                logger.LogWarning("[StreamResolver] Deferring {Channel}: {Error}", stream.Channel, enriched.ErrorMessage);
                return new ResolveOutcome(enriched, []);
            }

            var m3u8Url = m3u8Response?.Url;

            if (ChipListSeed(stream, m3u8Response) is { } chips)
            {
                // Rules 5-6: an unlabeled MP seed answered with the page's chips
                // (the chip list arrived, a first chip arrived, or the 45s seed
                // deadline passed, capped at 90s from harvest start unless progress lines hold it open). Not a verdict: this row becomes its first chip and
                // every listed chip is queued now, not after this row's health check.
                // The re-queued row reads its chip from the running harvest.
                V2StreamExpander.ApplySelectedChip(stream, chips.First);
                logger.LogInformation(
                    "[StreamResolver] MP seed for {Url} listed {Count} chips; queueing each as a row",
                    stream.Url, chips.Others.Count + 1);
                return new ResolveOutcome(enriched, chips.Others, RequeueAsChip: true);
            }

            if (string.IsNullOrEmpty(m3u8Url))
            {
                V2StreamExpander.ApplySelectedChip(stream, m3u8Response?.SelectedStream);
                enriched.Status = StreamResolutionStatus.Failed;
                // A page LocalService loaded cleanly and found empty (no player, no
                // chips) is a verdict on the page. Only that is flagged: a plain miss,
                // a captcha, a 5xx or a timeout stays an ordinary Failed/Deferred row.
                if (m3u8Response?.ConfirmedEmpty == true)
                    enriched.MarkConfirmedEmpty();
                enriched.ErrorMessage = localLanPlayService.UsesRemoteCompute
                    ? localLanPlayService.LastRemoteComputeError ?? "No playlist from the paired computer"
                    : enriched.ConfirmedEmpty
                        ? "Stream page has no player (confirmed empty)"
                        : "No m3u8 URL returned from local LAN play service";
                logger.LogWarning("[StreamResolver] Failed to get m3u8 URL for {Channel}: {Error}",
                    stream.Channel, enriched.ErrorMessage);
                return new ResolveOutcome(enriched, SiblingsFrom(stream, m3u8Response));
            }

            V2StreamExpander.ApplySelectedChip(stream, m3u8Response?.SelectedStream);
            enriched.ResolvedM3U8Url = m3u8Url;
            enriched.ResolvedUnderVpn = m3u8Response?.ResolvedUnderVpn;
            enriched.ResolvedUnderExit = m3u8Response?.ResolvedUnderExit;
            enriched.Status = StreamResolutionStatus.Resolved;
            enriched.RequestHeaders = m3u8Response?.RequestHeaders;
            enriched.RewrittenSegments = m3u8Response?.RewrittenSegments?
                .Where(url => !string.IsNullOrWhiteSpace(url))
                .ToList();
            enriched.Referer = ResolveReferer(m3u8Response, stream.Url);
            logger.LogInformation("[StreamResolver] Resolved m3u8 for {Channel}: {Url}", stream.Channel, m3u8Url);

            // Step 2: Health — when LocalService left soak headers, probe WITH those
            // headers (never bare CDN). That still rejects TikTok/.image/image/*
            // decoy segments. Blind soak-trust used to mark those Healthy.
            // One-shot burn on this GET is OK: RequiresFreshM3u8ForPlayback re-/plays
            // on attach.
            logger.LogInformation("[StreamResolver] Testing health and extracting metadata for {Channel}",
                stream.Channel);
            logger.LogInformation("[StreamResolver] Using referer for health check: {Referer}", enriched.Referer);
            var probe = TryLocalServiceHealthProbe(m3u8Response);
            if (LocalServiceSoakTrust.ShouldSkipClientCdnProbe(m3u8Response) && probe is null)
            {
                // Soak evidence without filterable headers — still build a probe from
                // raw RequestHeaders so we never fall through to a bare CDN GET.
                probe = new StreamHealthProbe
                {
                    RequestHeaders = FilterPlaybackHeaders(m3u8Response?.RequestHeaders)
                };
            }

            var chip = V2PageUrl.IsV2Stream(stream) ? GetPlayerStreamName(stream) : null;
            var handover = chip is null ? null : (localLanPlayService as IV2HarvestProbe)?.V2ChipHandover(stream.Url, chip);
            var healthStartMs = Timing.Ms;
            Timing.Log(logger, "health-start",
                ("row", stream.Channel),
                ("chip", chip),
                ("cdn", ProbeTimingLog.Host(m3u8Url)),
                ("handover", handover),
                ("early", chip is null ? null : handover == "early"),
                ("retry", chip is null ? null : handover == "retry"));
            StreamHealth health = probe is null
                ? await healthChecker.CheckStreamHealthAsync(m3u8Url, enriched.Referer, cancellationToken)
                : await healthChecker.CheckStreamHealthAsync(m3u8Url, enriched.Referer, probe, cancellationToken);
            Timing.Log(logger, "health-end",
                ("row", stream.Channel),
                ("chip", chip),
                ("cdn", ProbeTimingLog.Host(m3u8Url)),
                ("handover", handover),
                ("result", health.Status),
                ("duration_ms", Timing.Ms - healthStartMs));

            enriched.Health = health;
            if (health.Status == StreamHealthStatus.Healthy)
            {
                enriched.Status = StreamResolutionStatus.Healthy;
                logger.LogInformation("[StreamResolver] Stream {Channel} is healthy: {Quality}",
                    stream.Channel, health.GetQualityLabel());
            }
            else if (CdnReachabilityPolicy.IsCdnUnreachable(health.Status))
            {
                // Could not reach the CDN (connect timeout / refused / reset / TLS,
                // or a manifest 403/5xx). Never dead: deferred, never reported,
                // rechecked after a back-off while the game is live.
                enriched.Status = StreamResolutionStatus.Deferred;
                enriched.DeferReason = StreamDeferReason.CdnUnreachable;
                enriched.ErrorMessage = $"{CdnReachabilityPolicy.RecheckingMessage} ({health.Status})";
                logger.LogWarning("[StreamResolver] Stream {Channel}: {Error}", stream.Channel, enriched.ErrorMessage);
            }
            else
            {
                // Dead: manifest 404/410, host not resolved, empty/invalid
                // manifest, or a segment HTTP error / decoy bytes.
                enriched.Status = StreamResolutionStatus.Failed;
                enriched.ErrorMessage = $"Health check failed: {health.Status}";
                logger.LogWarning("[StreamResolver] Stream {Channel} failed health check: {Status}",
                    stream.Channel, health.Status);
            }

            return new ResolveOutcome(enriched, SiblingsFrom(stream, m3u8Response));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            enriched.Status = StreamResolutionStatus.Failed;
            enriched.ErrorMessage = ex.Message;
            logger.LogError(ex, "[StreamResolver] Failed to resolve m3u8 URL for testing for {Channel} with {url}",
                stream.Channel, stream.Url);
            return new ResolveOutcome(enriched, []);
        }
    }

    private static readonly HashSet<string> LocalServicePlaybackHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "user-agent",
        "referer",
        "origin",
        "cookie",
        "authorization"
    };

    /// <summary>
    /// Build a health probe from LocalService soak data: rewritten MP segments
    /// and/or captured request headers (Cookie) from V1/FB <c>/play</c>.
    /// </summary>
    private static StreamHealthProbe? TryLocalServiceHealthProbe(M3U8Response? response)
    {
        if (response is null)
            return null;

        var rewritten = response.RewrittenSegments?
            .Where(V2RewrittenSegment.LooksLike)
            .ToList();
        var headers = FilterPlaybackHeaders(response.RequestHeaders);
        var hasRewritten = rewritten is { Count: > 0 };
        var hasHeaders = headers is { Count: > 0 };
        if (!hasRewritten && !hasHeaders)
            return null;

        return new StreamHealthProbe
        {
            RewrittenSegmentUrls = hasRewritten ? rewritten : null,
            RequestHeaders = hasHeaders ? headers : null
        };
    }

    private static Dictionary<string, string>? FilterPlaybackHeaders(
        IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null || headers.Count == 0)
            return null;

        Dictionary<string, string>? filtered = null;
        foreach (var pair in headers)
        {
            if (string.IsNullOrWhiteSpace(pair.Value)
                || !LocalServicePlaybackHeaderNames.Contains(pair.Key))
            {
                continue;
            }

            filtered ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            filtered[pair.Key] = pair.Value;
        }

        return filtered;
    }

    /// <summary>
    /// Insert newly discovered MP chip siblings ahead of remaining catalog work
    /// so harvested labels resolve before later FB rows. Returns the rows added
    /// (duplicates of rows already queued are skipped).
    /// </summary>
    private static List<Stream> EnqueueV2SiblingsNext(
        List<Stream> pending,
        HashSet<int> started,
        ref int nextIndex,
        HashSet<string> seen,
        IReadOnlyList<Stream> siblings)
    {
        var added = siblings.Where(s => seen.Add(CandidateKey(s))).ToList();
        if (added.Count == 0)
            return added;

        InsertUnstarted(pending, started, added);
        nextIndex = FirstUnstarted(pending, started);
        return added;
    }

    /// <summary>Insert <paramref name="rows"/> at the first unstarted place, keeping <paramref name="started"/> aligned.</summary>
    private static void InsertUnstarted(List<Stream> pending, HashSet<int> started, IReadOnlyList<Stream> rows)
    {
        var insertAt = FirstUnstarted(pending, started);
        pending.InsertRange(insertAt, rows);
        ShiftStarted(started, insertAt, rows.Count);
    }

    private static void ShiftStarted(HashSet<int> started, int from, int by)
    {
        var shifted = started.Select(i => i >= from ? i + by : i).ToList();
        started.Clear();
        foreach (var i in shifted)
            started.Add(i);
    }

    private static int FirstUnstarted(List<Stream> pending, HashSet<int> started)
    {
        var i = 0;
        while (i < pending.Count && started.Contains(i))
            i++;
        return i;
    }

    /// <summary>
    /// An unlabeled MP seed's answer as chips: the label this row takes, and the other
    /// chips as new rows. Null for a labeled row, a non-MP row, no labels, or a
    /// playlist not tied to a listed label.
    /// </summary>
    private (string First, IReadOnlyList<Stream> Others)? ChipListSeed(Stream stream, M3U8Response? response)
    {
        if (response?.Streams is not { Count: > 0 }
            || !V2PageUrl.IsV2Stream(stream)
            || GetPlayerStreamName(stream) is not null)
        {
            return null;
        }

        var labels = chipNormalizer.Normalize(response.Streams).ToList();
        if (labels.Count == 0)
            return null;

        var selected = response.SelectedStream?.Trim();
        var match = labels.FirstOrDefault(l => string.Equals(l, selected, StringComparison.OrdinalIgnoreCase));

        // A playlist we cannot tie to a listed label (old LocalService, no selected
        // chip) is used as is: re-asking by label could miss it.
        if (!string.IsNullOrEmpty(response.Url) && match is null)
            return null;

        var first = match ?? labels[0];
        var rest = V2StreamExpander.RemainingFromLocalService(stream, labels, first, chipNormalizer);
        return (first, rest);
    }

    private static bool HasUnknownV2ChipFanOut(Stream stream) =>
        V2PageUrl.IsV2Stream(stream)
        && string.IsNullOrWhiteSpace(stream.PlayerStream)
        && (stream.PlayerStreams is null || stream.PlayerStreams.Count == 0)
        && string.IsNullOrWhiteSpace(stream.Channel);

    private IReadOnlyList<Stream> SiblingsFrom(Stream source, M3U8Response? response)
    {
        if (response is null || !V2PageUrl.IsV2Stream(source))
        {
            return [];
        }

        return V2StreamExpander.RemainingFromLocalService(
            source,
            response.Streams,
            response.SelectedStream,
            chipNormalizer);
    }

    private static string? GetPlayerStreamName(Stream stream)
    {
        if (StreamCandidateRules.ShouldSkipCountdown(stream.IsCountdown))
        {
            return null;
        }

        // MP/v2: pass chip label when known. Catalog often has source=mp without resolutionStrategy=v2.
        if (!stream.RequiresV2StreamSelection
            && !string.Equals(stream.Source, "mp", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(stream.ResolveCatalogSource(), "mp", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(stream.PlayerStream))
        {
            return stream.PlayerStream.Trim();
        }

        if (!string.IsNullOrWhiteSpace(stream.Channel)
            && !string.Equals(stream.Channel, "V2", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(stream.Channel, "V1", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(stream.Channel, "MP", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(stream.Channel, "FB", StringComparison.OrdinalIgnoreCase))
        {
            return stream.Channel.Trim();
        }

        return null;
    }

    /// <summary>
    /// Asks the local service again (with backoff) while it is unavailable. A
    /// <c>null</c> answer is the stream's verdict and is returned at once.
    /// </summary>
    private async Task<M3U8Response?> ResolveWithInfrastructureRetryAsync(Stream stream, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await ResolveM3U8ResponseInternalAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            // MP disabled / auth rejected won't clear in seconds: defer at once.
            catch (LocalServiceUnavailableException ex) when (attempt < InfrastructureRetryDelays.Length && ex.IsRetryable)
            {
                // The service's own Retry-After wins over the fixed step; log the wait that is actually made.
                var delay = ex.RetryAfter ?? InfrastructureRetryDelays[attempt];
                logger.LogInformation(
                    "[StreamResolver] Local service unavailable for {Channel} ({Reason}); retry {Attempt}/{Max} in {Delay}s",
                    stream.Channel, ex.Reason, attempt + 1, InfrastructureRetryDelays.Length, delay.TotalSeconds);
                await DelayAsync(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<string?> GetM3U8UrlInternalAsync(Stream stream, CancellationToken cancellationToken)
    {
        var response = await ResolveM3U8ResponseInternalAsync(stream, cancellationToken);
        return response?.Url;
    }

    private async Task<M3U8Response?> ResolveM3U8ResponseInternalAsync(Stream stream, CancellationToken cancellationToken)
    {
        try
        {
            var playerStreamName = GetPlayerStreamName(stream);
            logger.LogInformation(
                "[StreamResolver] Fetching M3U8 from local LAN service for source {Url}{StreamSuffix}",
                stream.Url,
                playerStreamName is null ? "" : $" (stream={playerStreamName})");
            var result = await localLanPlayService.ResolveM3U8UrlAsync(
                stream.Url,
                playerStreamName,
                stream.ResolutionStrategy,
                stream.Source,
                cancellationToken);
            logger.LogInformation("[StreamResolver] M3U8 resolve completed for source {Url}", stream.Url);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            // Not our cancel (e.g. a shared /mp harvest cancelled under another caller):
            // that says nothing about the stream. Infrastructure, so retried/Deferred,
            // never Failed (rule 13).
            throw new LocalServiceUnavailableException(
                LocalServiceUnavailableReason.CallTimeout,
                $"Resolve for {stream.Url} was cancelled by another caller", ex);
        }
        catch (LocalServiceUnavailableException)
        {
            // Infrastructure, not the stream: the caller decides (retry / defer).
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[StreamResolver] Failed to fetch M3U8 for {Url}", stream.Url);
            return null;
        }
    }

    private static string ResolveReferer(M3U8Response? response, string fallbackUrl)
    {
        var capturedReferer = GetHeaderValue(response?.RequestHeaders, "referer");
        return HttpReferer.Sanitize(capturedReferer, fallbackUrl) ?? string.Empty;
    }

    private static string? GetHeaderValue(IReadOnlyDictionary<string, string>? headers, string headerName)
    {
        if (headers is null || headers.Count == 0)
        {
            return null;
        }

        foreach (var pair in headers)
        {
            if (pair.Key.Equals(headerName, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(pair.Value))
            {
                return pair.Value;
            }
        }

        return null;
    }
}
