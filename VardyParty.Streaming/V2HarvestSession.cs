using System.Collections.Concurrent;
using VardyParty.Kernel;

namespace VardyParty.Streaming;

/// <summary>How the unlabeled seed wait of an <see cref="V2HarvestSession"/> answers.</summary>
public enum V2SeedMode
{
    /// <summary>
    /// Rules 5-7: the chip list (or the first chip) releases the seed with every label,
    /// and no waiter holds out more than <see cref="V2HarvestSession.ProbeReadyWait"/>
    /// for probe-ready segments or for a stalled harvest. The LAN resolver queues each
    /// chip as a row.
    /// </summary>
    ChipList,

    /// <summary>
    /// The seed waits for a probe-ready chip and is null when the harvest ends without
    /// one; no deadlines. For callers that read an empty URL as a miss (remote compute).
    /// </summary>
    ProbeReadyOnly
}

/// <summary>
/// Collects streamed <c>/mp</c> chip events so the seed can return as soon as the page
/// lists its chips while later labels wait on the same Chrome session
/// (docs/PROBE_SCHEDULING_RULES.md rules 5-7).
/// </summary>
public sealed class V2HarvestSession
{
    /// <summary>Default for <see cref="ProbeReadyWait"/> (rule 7).</summary>
    public static readonly TimeSpan DefaultProbeReadyWait = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Cap on the unlabeled seed wait, measured from harvest start, even if
    /// <c>captcha-cleared</c> resets the first-chip clock. Progress lines hold the wait open past it:
    /// it is never less than <see cref="ProbeReadyWait"/> from the last one.
    /// </summary>
    public static readonly TimeSpan DefaultHarvestHardCap = TimeSpan.FromSeconds(90);

    /// <summary>
    /// How long a finished, fault-free harvest keeps answering for its page from its
    /// own verdicts (a cached miss, or null for a label it never sent) instead of a new
    /// <c>POST /mp</c>. Long enough for one resolution pass to drain its chip rows;
    /// short enough that a later tap asks LocalService again.
    /// </summary>
    public static readonly TimeSpan VerdictMemory = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<string, M3U8Response> _byLabel = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cachedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _listed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly DateTimeOffset _startedAt;
    private readonly TimeSpan _harvestHardCap;
    private DateTimeOffset _seedClockAt;
    private readonly List<ITimer> _wakeTimers = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private List<string> _streams = [];
    private M3U8Response? _seed;
    private string? _error;
    private string? _reason;
    private V2PendingPhase _phase;
    private Action? _phaseChanged;
    private LocalServiceUnavailableException? _fault;
    private DateTimeOffset _lastProgressAt;
    private DateTimeOffset? _lastAliveAt;
    private DateTimeOffset? _completedAt;
    private ITimer? _stallTimer;
    private volatile bool _done;
    private volatile bool _cancelled;
    private volatile bool _retired;
    private bool _legacy;
    private readonly bool _chipListSeed;
    private readonly Func<bool>? _handOverPlaylistOnlyNow;
    // Rule 7 early-chip retry (Jon, 13 Nov 2026): chips handed over early because no backup
    // existed, the time each retried chip is due, and how each label was last handed over.
    private readonly ConcurrentDictionary<string, bool> _handedEarly = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _retryAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _handover = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ITimer> _retryTimers = [];

    /// <param name="time">The clock.</param>
    /// <param name="mode">How the seed answers.</param>
    /// <param name="probeReadyWait">Overrides <see cref="DefaultProbeReadyWait"/>.</param>
    /// <param name="handOverPlaylistOnlyNow">
    /// True while a playlist-only chip should be handed over at once instead of after
    /// <see cref="ProbeReadyWait"/> (rule 7, Jon 13 Nov 2026: while no backup exists).
    /// </param>
    public V2HarvestSession(
        TimeProvider? time = null,
        V2SeedMode mode = V2SeedMode.ChipList,
        TimeSpan? probeReadyWait = null,
        Func<bool>? handOverPlaylistOnlyNow = null,
        TimeSpan? harvestHardCap = null)
    {
        _handOverPlaylistOnlyNow = handOverPlaylistOnlyNow;
        _time = time ?? TimeProvider.System;
        _startedAt = _time.GetUtcNow();
        _seedClockAt = _startedAt;
        _lastProgressAt = _startedAt;
        _chipListSeed = mode == V2SeedMode.ChipList;
        _legacy = !_chipListSeed;
        ProbeReadyWait = probeReadyWait ?? DefaultProbeReadyWait;
        var cap = harvestHardCap ?? DefaultHarvestHardCap;
        _harvestHardCap = cap < ProbeReadyWait ? ProbeReadyWait : cap;
    }

    /// <summary>
    /// Longest a waiter holds out (rule 7): the seed counts from the POST; a chip that
    /// only has a playlist counts from its playlist line; a listed chip LocalService has
    /// not sent counts from the harvest's last line (chips event, chip or progress), so a
    /// harvest that says nothing for this long is treated as stalled (infrastructure).
    /// </summary>
    public TimeSpan ProbeReadyWait { get; }

    /// <summary>
    /// The route this harvest POSTs to (<see cref="V2PageUrl.EndpointV2"/> or the legacy
    /// <see cref="V2PageUrl.EndpointLegacyMp"/>), used only so fault messages name the route
    /// that was really called.
    /// </summary>
    public string EndpointPath { get; init; } = V2PageUrl.EndpointLegacyMp;

    public IReadOnlyList<string> Streams
    {
        get
        {
            lock (_gate)
            {
                return _streams.ToList();
            }
        }
    }

    public string? Error => _error;

    /// <summary>
    /// What LocalService's last progress line said. <see cref="V2PendingPhase.Unknown"/> once it has
    /// answered (chips listed, a chip, or the request has ended).
    /// </summary>
    public V2PendingPhase Phase => _listed.Task.IsCompleted ? V2PendingPhase.Unknown : _phase;

    /// <summary>
    /// Calls <paramref name="changed"/> each time <see cref="Phase"/> changes (the answer included),
    /// and now if it is already known, until the returned handle is disposed.
    /// </summary>
    public IDisposable WatchPhase(Action changed)
    {
        lock (_gate)
            _phaseChanged += changed;
        if (Phase != V2PendingPhase.Unknown)
            changed();
        return new PhaseWatch(this, changed);
    }

    private sealed class PhaseWatch(V2HarvestSession harvest, Action changed) : IDisposable
    {
        public void Dispose()
        {
            lock (harvest._gate)
                harvest._phaseChanged -= changed;
        }
    }

    /// <summary>LocalService has answered: the last progress line no longer describes the request.</summary>
    private void Answered()
    {
        Action? changed;
        lock (_gate)
        {
            if (!_listed.TrySetResult() || _phase == V2PendingPhase.Unknown)
                return;
            changed = _phaseChanged;
        }

        changed?.Invoke();
    }

    /// <summary>
    /// A progress line says the service is still working on the request, so the seed wait and the
    /// stall clock both start again, past the harvest's hard cap too (rule 7, Client#553).
    /// </summary>
    private void NotePhase(string? phase)
    {
        lock (_gate)
        {
            _lastAliveAt = _time.GetUtcNow();
            Progress();
        }

        var next = phase switch
        {
            V2PlayEvent.PhaseQueued => V2PendingPhase.Queued,
            V2PlayEvent.PhaseResolving => V2PendingPhase.Resolving,
            _ => _phase
        };

        Action? changed;
        lock (_gate)
        {
            if (next == _phase)
                return;
            _phase = next;
            changed = _phaseChanged;
        }

        changed?.Invoke();
    }

    /// <summary>Machine-readable fail-fast reason from the last error event, when set.</summary>
    public string? Reason => _reason;

    /// <summary>
    /// The harvest ended on LocalService's <see cref="V2PlayEvent.ReasonNoPlayer"/> verdict
    /// with no chips listed and no playlist captured: the page loaded cleanly and has
    /// nothing to play. Scoped to <c>no-player</c> only. Captcha reasons, 5xx, timeouts and
    /// an unreachable service are not confirmed-empty (they are transient or infrastructure)
    /// and a harvest that faulted is never confirmed-empty.
    /// </summary>
    public bool IsConfirmedEmpty =>
        _done
        && _fault is null
        && string.Equals(_reason, V2PlayEvent.ReasonNoPlayer, StringComparison.Ordinal)
        && !HasPlaylist
        && Streams.Count == 0;

    /// <summary>
    /// Set when the harvest ended on infrastructure (service unreachable, our
    /// timeout, a 5xx, MP disabled). Waiters without a playlist throw it
    /// instead of seeing <c>null</c>, which would read as "no playlist".
    /// </summary>
    public LocalServiceUnavailableException? Fault => _fault;

    public bool IsCompleted => _completed.Task.IsCompleted;

    public bool IsCancelled => _cancelled;

    /// <summary>How long ago the harvest ended, or null while it is still running. For the reuse log.</summary>
    public TimeSpan? CompletedAge => _completedAt is { } at ? _time.GetUtcNow() - at : null;

    /// <summary>
    /// The route the Client REQUESTED when the harvest started (the VPN wish, not tunnel state: the
    /// VPN header is only sent when the wish is off, so no connection means "on"). Its segment tokens
    /// are meant to be bound to that route, so the harvest answers only while the wish still matches.
    /// If the stamp and the tokens ever disagree, the <see cref="VerdictMemory"/> age bound is the
    /// backstop.
    /// </summary>
    public bool WantsVpn { get; init; } = true;

    /// <summary>The exit the harvest was asked through; its links can be tied to it (Client#456).</summary>
    public int ExitGeneration { get; init; }

    /// <summary>True once <see cref="Retire"/> has dropped this harvest for a VPN route change.</summary>
    public bool IsRetired => _retired;

    public bool HasPlaylist => _byLabel.Values.Any(r => !string.IsNullOrWhiteSpace(r.Url));

    /// <summary>
    /// Opaque identity of the LocalService this harvest was minted by (endpoint, instance id and the
    /// Client's loss-and-rediscovery epoch, see <c>LocalLanPlayService</c>). Its chips, playlists and
    /// segment tokens are valid only there, so a harvest answers only while the identity still matches.
    /// </summary>
    public string? ServiceIdentity { get; init; }

    /// <summary>
    /// Keep one Chrome harvest for the same page while it is still running, or for
    /// <see cref="VerdictMemory"/> after it finished (its chips are verdicts: no re-POST per chip,
    /// and its playlists and segment tokens are still fresh). Never longer: a fault-free harvest
    /// with a playlist is not reusable forever. An older completed harvest must not block the next
    /// tap. A retired or cancelled harvest is never reused. The age is counted from the END of the
    /// harvest (a playlist captured early in a long harvest is older than this when the window closes).
    /// <para>
    /// <b>Only for callers that have no route or LocalService concept</b> (the remote-compute relay: a
    /// paired host has its own route). This overload checks page and age only and would happily replay
    /// a harvest minted for another route or LocalService. Anything that talks to the LAN LocalService
    /// must use <see cref="CanReuseFor(string?, string, bool, string?)"/>.
    /// </para>
    /// </summary>
    public bool CanReuseFor(string? page, string streamUrl) =>
        !_cancelled
        && !_retired
        && string.Equals(page, streamUrl, StringComparison.OrdinalIgnoreCase)
        && (!IsCompleted || (HasPlaylist && WithinVerdictMemory) || AnswersFromVerdicts);

    /// <summary>
    /// <see cref="CanReuseFor(string?, string)"/> plus the harvest identity: the route (VPN or direct)
    /// and the LocalService instance that minted it. A segment token minted for one route or service is
    /// rejected (HTTP 442) when fetched through another, so a harvest never answers for a different one.
    /// </summary>
    public bool CanReuseFor(string? page, string streamUrl, bool wantsVpn, string? serviceIdentity) =>
        wantsVpn == WantsVpn
        && string.Equals(serviceIdentity, ServiceIdentity, StringComparison.Ordinal)
        && CanReuseFor(page, streamUrl);

    public Task WhenCompleted => _completed.Task;

    /// <summary>
    /// Completes once LocalService has listed the page's chips (or sent a first chip),
    /// or the harvest ended. <c>LocalLanPlayService</c> holds its throttle slot until
    /// then (rule 2).
    /// </summary>
    public Task Listed => _listed.Task;

    /// <summary>Completes on the next chip event, completion, failure, cancel or deadline.</summary>
    public Task Changed
    {
        get
        {
            lock (_gate)
                return _changed.Task;
        }
    }

    /// <summary>
    /// A labeled wait for <paramref name="label"/> would answer now with something to
    /// probe or a verdict: a probe-ready playlist, a miss, a playlist-only chip past its
    /// deadline, or a finished harvest. The resolver starts an MP chip row only when
    /// this is true while its page's harvest runs (rule 7), and may do so in the
    /// priority window (rule 11). A listed chip LocalService has not sent is not ready
    /// even once the harvest has been silent for <see cref="ProbeReadyWait"/>: the row
    /// stays queued (outside the MP lane) and is woken by <see cref="Changed"/> when the
    /// chip arrives or the harvest ends, instead of being Deferred by the stall deadline
    /// and missing a chip that arrives later. The stall deadline still bounds a caller
    /// that waits directly (<see cref="WaitForAsync"/> throws).
    /// </summary>
    public bool IsChipReady(string? label)
    {
        if (_cancelled || string.IsNullOrWhiteSpace(label))
            return false;
        var key = label.Trim();
        if (_byLabel.TryGetValue(key, out var cached) && _retryAt.TryGetValue(key, out var retryAt))
            return IsReadyForWaiter(cached) || _time.GetUtcNow() >= retryAt;
        if (_done)
            return true;
        if (cached is not null)
            return IsReadyForWaiter(cached) || IsHarvestedMiss(cached) || PlaylistWaitOver(key);
        return false;
    }

    /// <summary>
    /// Rule 7 early-chip retry (Jon, 13 Nov 2026: "Give an early playlist chip that fails one
    /// more try before marking it dead"; the delay is configurable, 10s by default). A chip
    /// this harvest handed over early, because no backup existed, failed its health check:
    /// it is handed over once more <paramref name="delay"/> from now, or sooner if its
    /// probe-ready line arrives, even if the harvest has ended meanwhile. True when the retry
    /// is scheduled; false for a chip that was not handed over early or was already retried
    /// (its verdict stands). Nothing is held while the retry waits.
    /// </summary>
    public bool RetryEarlyChip(string? label, TimeSpan delay)
    {
        if (_cancelled || !_chipListSeed || string.IsNullOrWhiteSpace(label))
            return false;
        var key = label.Trim();
        if (!_handedEarly.ContainsKey(key) || !_byLabel.ContainsKey(key))
            return false;
        if (delay < TimeSpan.Zero)
            delay = TimeSpan.Zero;
        if (!_retryAt.TryAdd(key, _time.GetUtcNow() + delay))
            return false;
        lock (_gate)
            _retryTimers.Add(_time.CreateTimer(static s => ((V2HarvestSession)s!).Signal(), this, delay, Timeout.InfiniteTimeSpan));
        Signal();
        return true;
    }

    /// <summary>
    /// How the last labeled wait for <paramref name="label"/> was answered, for the
    /// <c>[probe-timing]</c> log: <c>probe-ready</c>, <c>early</c> (playlist-only, no backup),
    /// <c>playlist-wait</c> (playlist-only after <see cref="ProbeReadyWait"/>),
    /// <c>harvest-end</c>, or <c>retry</c> (the early-chip retry). Null before any answer.
    /// </summary>
    public string? HandoverOf(string? label) =>
        !string.IsNullOrWhiteSpace(label) && _handover.TryGetValue(label.Trim(), out var kind) ? kind : null;

    /// <summary>
    /// The early-chip retry for <paramref name="label"/> is scheduled and not due yet: a
    /// resolve now would only wait, so the row must stay queued (out of the MP lane).
    /// </summary>
    public bool IsRetryWaiting(string? label)
    {
        if (_cancelled || string.IsNullOrWhiteSpace(label))
            return false;
        var key = label.Trim();
        return _retryAt.TryGetValue(key, out var retryAt)
               && _time.GetUtcNow() < retryAt
               && !(_byLabel.TryGetValue(key, out var cached) && (IsReadyForWaiter(cached) || IsHarvestedMiss(cached)));
    }

    private M3U8Response? Handed(string key, string kind, M3U8Response? response)
    {
        _handover[key] = _retryAt.ContainsKey(key) ? "retry" : kind;
        return response;
    }

    public void Apply(V2PlayEvent ev)
    {
        switch (ev.Type)
        {
            case V2PlayEvent.TypeCaptchaCleared:
                lock (_gate)
                {
                    _seedClockAt = _time.GetUtcNow();
                }

                Signal();
                break;

            case V2PlayEvent.TypeProgress:
                NotePhase(ev.Phase);
                break;

            case "chips":
                lock (_gate)
                {
                    if (ev.Streams is { Count: > 0 })
                    {
                        _streams = ev.Streams.ToList();
                        // Rule 5: the chip list releases the seed; every listed chip
                        // becomes its own row while the harvest carries on.
                        if (!_legacy)
                            _seed ??= ChipList(null);
                        Progress();
                    }
                }

                if (ev.Streams is { Count: > 0 })
                    Answered();
                Signal();
                break;

            case "chip":
                var response = V2Ndjson.ToResponse(ev, Streams);
                if (response is null)
                {
                    return;
                }

                var label = response.SelectedStream ?? ev.Label ?? "";
                if (!string.IsNullOrWhiteSpace(label))
                {
                    var key = label.Trim();
                    _byLabel[key] = response;
                    if (!string.IsNullOrWhiteSpace(response.Url) && !_cachedAt.ContainsKey(key))
                    {
                        _cachedAt[key] = _time.GetUtcNow();
                        // A captured playlist is probe-ready at once. Only a chip that
                        // is still soaking (no URL yet) needs a later wake.
                        if (!IsReadyForWaiter(response))
                            ScheduleWake(ProbeReadyWait);
                    }
                }

                lock (_gate)
                {
                    // A probe-ready chip can seed directly. Otherwise the first chip
                    // releases the seed as a chip list (rule 5) - an empty-URL miss
                    // or a playlist still soaking is never the seed's verdict.
                    if (V2RewrittenSegment.HasProbeReady(response.RewrittenSegments))
                        _seed ??= response;
                    else if (!_legacy && !string.IsNullOrWhiteSpace(label))
                        _seed ??= ChipList(label.Trim());
                    Progress();
                }

                if (!string.IsNullOrWhiteSpace(label) || !string.IsNullOrWhiteSpace(response.Url))
                    Answered();
                Signal();
                break;

            case "error":
                _error = ev.Error;
                _reason = ev.Reason;
                if (IsV2PageFailFast(ev))
                {
                    // Captcha or no-player: MP is done for this game. Do not
                    // treat 503 as "LocalService down" (which defers and retries);
                    // the seed answers with a miss so V1/FB can continue.
                    Complete(failed: true);
                }
                else if (ev.IsTimeLimit)
                {
                    // LocalService gave up at its own limit: the same as our wait running out.
                    Fail(new LocalServiceUnavailableException(
                        LocalServiceUnavailableReason.CallTimeout,
                        $"POST {EndpointPath} ran out of LocalService's time limit: {ev.Error}"));
                }
                else if (ev.StatusCode == 503 && LocalServicePlayFailure.TryMatchVpnRefusalError(ev.Error, ev.Reason, null, out var vpnRefusalInfo, out _))
                {
                    // LocalService refused for a Client that wants VPN while it has no live exit:
                    // the service's state, not a verdict on the page.
                    Fail(LocalServicePlayFailure.VpnRefusedFailure(vpnRefusalInfo));
                }
                else if (ev.StatusCode is >= 500)
                {
                    // LocalService's own failure (V2StreamResponse writes 500
                    // "mp play execution failed"). Only a 4xx, e.g. 404 "M3U8 not
                    // captured from MP page.", is the stream's verdict.
                    Fail(new LocalServiceUnavailableException(
                        LocalServiceUnavailableReason.ServiceError,
                        $"POST {EndpointPath} error {ev.StatusCode}: {ev.Error}"));
                }
                else
                {
                    Complete(failed: true);
                }

                break;

            case "done":
                Complete(failed: false);
                break;
        }
    }

    public void ApplyLegacy(M3U8Response result)
    {
        lock (_gate)
            _legacy = true;

        if (result.Streams is { Count: > 0 })
        {
            Apply(new V2PlayEvent { Type = "chips", Streams = result.Streams, SelectedStream = result.SelectedStream });
        }

        if (!string.IsNullOrWhiteSpace(result.Url) || !string.IsNullOrWhiteSpace(result.SelectedStream))
        {
            Apply(new V2PlayEvent
            {
                Type = "chip",
                Label = result.SelectedStream,
                Url = result.Url,
                RequestHeaders = result.RequestHeaders,
                RewrittenSegments = result.RewrittenSegments,
                Streams = result.Streams
            });
        }

        Complete(failed: string.IsNullOrWhiteSpace(result.Url));
    }

    /// <summary>
    /// <paramref name="label"/> null is the seed: it answers with the first probe-ready
    /// chip, or with a chip list (no URL) once LocalService lists chips or sends its
    /// first chip, or with whatever the harvest has after <see cref="ProbeReadyWait"/>.
    /// A finished harvest with no playlist at all answers the seed with null: every
    /// chip already has its verdict, so queueing them would only re-ask (rule 6).
    /// A label answers with its captured playlist at once (probe-ready), with a miss
    /// if the harvest sent an empty URL, or once the harvest ends. A label
    /// LocalService has not sent throws a retryable <see cref="LocalServiceUnavailableException"/>
    /// once the harvest has made no progress for <see cref="ProbeReadyWait"/> (rule 7:
    /// Deferred, never Failed).
    /// </summary>
    public async Task<M3U8Response?> WaitForAsync(string? label, CancellationToken cancellationToken)
    {
        ThrowIfCancelled(cancellationToken);
        var key = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        // A waiter that joins a running harvest gets its own ProbeReadyWait before the
        // stall deadline can fail it: "sent nothing for ProbeReadyWait" must be true for
        // this waiter, never an instant replay of a silence that happened before it asked
        // (TV log 13 Nov 2026, 18:41:08: NW IT and TD Arabic failed within 1ms).
        var joinedAt = _time.GetUtcNow();
        while (true)
        {
            // A retired harvest answers nobody: the caller sees no playlist (never a verdict)
            // and asks again under the current route.
            if (_retired)
                return null;
            var changed = Changed;
            ThrowIfCancelled(cancellationToken);

            TimeSpan wait;
            if (key is null)
            {
                // A probe-ready chip beats a bare chip list when both are in by now,
                // and a harvest that already failed is the seed's answer, not a list
                // of chips that would each hit the same fault.
                if (FirstProbeReady() is { } ready)
                    return ready;
                if (_done && _fault is not null)
                    throw FaultForWaiter();
                if (_done && _chipListSeed && !HasPlaylist)
                    return null;

                lock (_gate)
                {
                    if (_seed is not null)
                        return _seed;
                }

                if (_done)
                    return _chipListSeed ? SeedFallback() : null;

                wait = _chipListSeed ? SeedWaitRemaining() : Timeout.InfiniteTimeSpan;
                if (_chipListSeed && wait <= TimeSpan.Zero)
                    return SeedFallback() ?? throw SeedTimedOut();
            }
            else
            {
                _byLabel.TryGetValue(key, out var cached);
                if (cached is not null && IsReadyForWaiter(cached))
                    return Handed(key, "probe-ready", cached);
                if (cached is not null && IsHarvestedMiss(cached))
                    return Handed(key, "miss", cached);
                if (cached is not null && _retryAt.TryGetValue(key, out var retryAt))
                {
                    // The early-chip retry waits for its own time, even after the harvest ended.
                    wait = retryAt - _time.GetUtcNow();
                    if (wait <= TimeSpan.Zero)
                        return Handed(key, "retry", cached);
                }
                else if (_done)
                {
                    if (cached is not null)
                        return Handed(key, "harvest-end", cached);
                    if (_fault is not null)
                        throw FaultForWaiter();
                    return null;
                }
                else
                {
                    wait = Timeout.InfiniteTimeSpan;
                    if (_chipListSeed && cached is not null && _cachedAt.TryGetValue(key, out var at))
                    {
                        wait = ProbeReadyWait - (_time.GetUtcNow() - at);
                        if (wait <= TimeSpan.Zero)
                            return Handed(key, "playlist-wait", cached);
                        if (HandOverPlaylistOnlyNow)
                        {
                            // Handed over early (no backup): a failed check gets one retry.
                            _handedEarly[key] = true;
                            return Handed(key, "early", cached);
                        }
                    }
                    else if (_chipListSeed && cached is null)
                    {
                        var lastProgress = LastProgressAt;
                        var silentSince = lastProgress > joinedAt ? lastProgress : joinedAt;
                        wait = ProbeReadyWait - (_time.GetUtcNow() - silentSince);
                        if (wait <= TimeSpan.Zero)
                            throw ChipTimedOut(key);
                    }
                }
            }

            try
            {
                await changed.WaitAsync(wait, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Deadline reached: the loop answers with what the harvest has.
            }
        }
    }

    /// <summary>
    /// The VPN route changed under this harvest: it no longer answers anyone. Its waiters wake
    /// and get <c>null</c> (not <see cref="IsConfirmedEmpty"/>), and the next call POSTs afresh.
    /// Nothing is marked dead.
    /// </summary>
    public void Retire()
    {
        _retired = true;
        Signal();
    }

    /// <summary>
    /// The harvest was cancelled (every caller that wanted it went away). Waiters throw
    /// instead of observing a failed playlist, so the caller does not invalidate discovery.
    /// </summary>
    public void Cancel()
    {
        _cancelled = true;
        _done = true;
        List<ITimer> retryTimers;
        lock (_gate)
        {
            retryTimers = _retryTimers.ToList();
            _retryTimers.Clear();
        }

        foreach (var timer in retryTimers)
            timer.Dispose();
        MarkCompleted();
    }

    private void ThrowIfCancelled(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_cancelled)
            throw new OperationCanceledException(cancellationToken);
    }

    public void Complete(bool failed, string? error = null)
    {
        if (!string.IsNullOrWhiteSpace(error))
        {
            _error = error;
        }

        _done = true;
        MarkCompleted();
    }

    /// <summary>
    /// The harvest ended on infrastructure, not on the stream. Labels that
    /// already have a playlist still get it; every other waiter throws
    /// <paramref name="fault"/> so the resolver defers the row instead of
    /// marking it Failed.
    /// </summary>
    public void Fail(LocalServiceUnavailableException fault)
    {
        ArgumentNullException.ThrowIfNull(fault);
        if (_done)
            return;

        bool reported;
        lock (_gate)
        {
            reported = _lastAliveAt is not null;
        }

        if (reported && fault.Reason == LocalServiceUnavailableReason.CallTimeout)
            fault = new LocalServiceUnavailableException(fault.Reason, fault.Message, fault) { SearchRanOut = true };

        _fault = fault;
        _error = fault.Message;
        _done = true;
        MarkCompleted();
    }

    private void MarkCompleted()
    {
        List<ITimer> timers;
        lock (_gate)
        {
            _completedAt ??= _time.GetUtcNow();
            timers = _wakeTimers.ToList();
            _wakeTimers.Clear();
            if (_stallTimer is not null)
                timers.Add(_stallTimer);
            _stallTimer = null;
        }

        foreach (var timer in timers)
            timer.Dispose();
        _completed.TrySetResult();
        Answered();
        Signal();
    }

    private void Signal()
    {
        TaskCompletionSource old;
        lock (_gate)
        {
            old = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        old.TrySetResult();
    }

    /// <summary>A harvest line arrived: restart the stall clock (caller holds <see cref="_gate"/>).</summary>
    private void Progress()
    {
        _lastProgressAt = _time.GetUtcNow();
        if (!_chipListSeed || _done)
            return;
        _stallTimer?.Dispose();
        _stallTimer = _time.CreateTimer(static s => ((V2HarvestSession)s!).Signal(), this, ProbeReadyWait, Timeout.InfiniteTimeSpan);
    }

    private void ScheduleWake(TimeSpan due)
    {
        if (!_chipListSeed)
            return;
        lock (_gate)
        {
            if (_done)
                return;
            _wakeTimers.Add(_time.CreateTimer(static s => ((V2HarvestSession)s!).Signal(), this, due, Timeout.InfiniteTimeSpan));
        }
    }

    private DateTimeOffset LastProgressAt
    {
        get
        {
            lock (_gate)
                return _lastProgressAt;
        }
    }

    private bool AnswersFromVerdicts => _chipListSeed && _fault is null && WithinVerdictMemory;

    private bool WithinVerdictMemory => _completedAt is { } at && _time.GetUtcNow() - at < VerdictMemory;

    /// <summary>
    /// The fault for a waiter on a finished harvest. While the harvest is reused for
    /// its page (it has a playlist), asking again at once would only replay this
    /// fault, so the row goes straight to Deferred and the orchestrator's re-queue asks
    /// again later; with no playlist the harvest is not reused and a retry re-POSTs.
    /// </summary>
    private LocalServiceUnavailableException FaultForWaiter()
    {
        var fault = _fault!;
        return HasPlaylist
            ? new LocalServiceUnavailableException(fault.Reason, fault.Message, fault)
            {
                FromFinishedHarvest = true,
                SearchRanOut = fault.SearchRanOut,
            }
            : fault;
    }

    private M3U8Response? FirstProbeReady()
    {
        lock (_gate)
        {
            if (_seed is not null && V2RewrittenSegment.HasProbeReady(_seed.RewrittenSegments))
                return _seed;
        }

        foreach (var label in Streams)
        {
            if (_byLabel.TryGetValue(label, out var r) && V2RewrittenSegment.HasProbeReady(r.RewrittenSegments))
                return r;
        }

        return _byLabel.Values.FirstOrDefault(r => V2RewrittenSegment.HasProbeReady(r.RewrittenSegments));
    }

    private bool PlaylistWaitOver(string key) =>
        _chipListSeed
        && _cachedAt.TryGetValue(key, out var at)
        && (HandOverPlaylistOnlyNow || _time.GetUtcNow() - at >= ProbeReadyWait);

    /// <summary>Rule 7: while no backup exists a playlist-only chip is handed over at once.</summary>
    private bool HandOverPlaylistOnlyNow => _handOverPlaylistOnlyNow?.Invoke() == true;

    /// <summary>
    /// Seed deadline passed with nothing listed while the harvest still runs: we know
    /// nothing about the page yet, so it is infrastructure (the row is retried, then
    /// Deferred and re-queued, and the next ask picks up the chip list), never a miss.
    /// </summary>
    private LocalServiceUnavailableException SeedTimedOut() =>
        new(LocalServiceUnavailableReason.CallTimeout,
            $"POST {EndpointPath} listed no chip within {ProbeReadyWait.TotalSeconds:F0}s");

    /// <summary>
    /// A label LocalService has not sent while the harvest made no progress for
    /// <see cref="ProbeReadyWait"/>: the harvest is stalled, which says nothing about
    /// the chip, so the row is retried, then Deferred (rule 7, rule 13).
    /// </summary>
    private LocalServiceUnavailableException ChipTimedOut(string label) =>
        new(LocalServiceUnavailableReason.CallTimeout,
            $"POST {EndpointPath} sent nothing for {ProbeReadyWait.TotalSeconds:F0}s; chip {label} not harvested yet");

    /// <summary>Seed answer once the harvest is over or the seed deadline passed (rule 6).</summary>
    private M3U8Response? SeedFallback()
    {
        lock (_gate)
        {
            if (_seed is not null)
                return _seed;
        }

        if (Streams.Count == 0)
            return null;

        // Prefer a chip that already has a playlist as the first row.
        var withPlaylist = Streams.FirstOrDefault(s =>
            _byLabel.TryGetValue(s, out var r) && !string.IsNullOrWhiteSpace(r.Url));
        lock (_gate)
            return ChipList(withPlaylist);
    }

    /// <summary>A seed answer with no URL: the page's chips, each to be queued as its own row.</summary>
    private M3U8Response ChipList(string? first)
    {
        var streams = _streams.Count > 0 ? _streams.ToList() : first is null ? [] : [first];
        return new M3U8Response
        {
            Url = "",
            Streams = streams,
            SelectedStream = first
        };
    }

    /// <summary>
    /// True when this chip has something the MP health probe can fetch now:
    /// a captured playlist URL, or probe-shaped rewritten segments. A harvested
    /// miss (no URL) is not probe-ready; waiters treat that as a miss separately.
    /// </summary>
    private static bool IsReadyForWaiter(M3U8Response response) =>
        !string.IsNullOrWhiteSpace(response.Url)
        || V2RewrittenSegment.HasProbeReady(response.RewrittenSegments);

    private static bool IsHarvestedMiss(M3U8Response response) =>
        string.IsNullOrWhiteSpace(response.Url);

    /// <summary>
    /// Remaining unlabeled seed wait: 45s from the current clock, capped from harvest start, and never
    /// less than 45s from the last progress line.
    /// </summary>
    private TimeSpan SeedWaitRemaining()
    {
        var now = _time.GetUtcNow();
        var clockLeft = ProbeReadyWait - (now - _seedClockAt);
        var capLeft = _harvestHardCap - (now - _startedAt);
        var left = clockLeft < capLeft ? clockLeft : capLeft;
        DateTimeOffset? lastAlive;
        lock (_gate)
        {
            lastAlive = _lastAliveAt;
        }

        if (lastAlive is not { } aliveAt)
            return left;

        var aliveLeft = ProbeReadyWait - (now - aliveAt);
        return aliveLeft > left ? aliveLeft : left;
    }

    private static bool IsV2PageFailFast(V2PlayEvent ev) =>
        ev.Reason is V2PlayEvent.ReasonCaptchaUnsolved
            or V2PlayEvent.ReasonCaptchaRunCap
            or V2PlayEvent.ReasonNoPlayer;
}
