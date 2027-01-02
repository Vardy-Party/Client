using System.Reactive.Subjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.Kernel;
using VardyParty.Ports;

namespace VardyParty.Playback;

/// <summary>
/// The healthy pool every platform player shows. Its order is the channel numbering
/// (docs/STREAM_PLAYBACK_RULES.md "Stable channel numbering"): a stream gets the next
/// number when it first becomes healthy (append), keeps it while the user cycles
/// (Next/Prev/wraparound/chips) or recommendations change, and only a drop shifts the
/// later numbers down to close the gap. Merged duplicates never take a number; a
/// promoted fallback takes over its entry's number in place. Nothing re-sorts the list,
/// with one exception: a game searched again after an exit change keeps the order its
/// channels were listed in before, so a stream that answers late takes its old place
/// among the others and the numbers after it move (Client#505).
/// Next, Previous and auto-advance walk this order (with wrap), skipping rows
/// tried or failed this cycle (docs/STREAM_PLAYBACK_RULES.md). A later local-service
/// sweep can skip a pool row until a sweep finds it healthy again, and that skip
/// does not remove the row or stop the picture that is playing. The prewarmer warms
/// the next rows in the same order. Tiers are for LocalService scheduling only
/// (docs/PROBE_SCHEDULING_RULES.md rule 1), not for which channel Next opens.
/// </summary>
public class StreamSwitchingService
    : IStreamSwitchingService, IDisposable
{
    private readonly LocalServiceConnection? connection;
    private readonly IPlaybackStrainSink? strain;

    // Client#493: rows dropped from the pool, with the exit their link was asked (or last tested) under.
    private readonly List<(EnrichedStream Row, int Exit, string Feed)> _dropped = new();

    // Every feed a row's failures marked, which can differ from the one its entry is listed under.
    private readonly Dictionary<EnrichedStream, HashSet<string>> _feedsMarkedBy = new(ReferenceEqualityComparer.Instance);

    /// <inheritdoc />
    public event Action? DroppedStreamsChanged;

    public StreamSwitchingService(
        ILogger<StreamSwitchingService>? logger = null,
        LocalServiceConnection? connection = null,
        IPlaybackStrainSink? strain = null)
    {
        this.connection = connection;
        this.strain = strain;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        if (connection is not null)
            connection.ExitChanged += NoteDroppedStreamsChanged;
    }

    // Said under the VPN's locks: subscribers only signal.
    private void NoteDroppedStreamsChanged() => DroppedStreamsChanged?.Invoke();

    /// <inheritdoc />
    public IReadOnlyList<Kernel.Stream> TakeDroppedUnderEarlierExit()
    {
        lock (_healthyStreams)
        {
            var taken = new List<Kernel.Stream>();
            var exit = connection?.ExitGeneration ?? 0;
            for (var i = 0; i < _dropped.Count; i++)
            {
                var (row, testedExit, feed) = _dropped[i];
                if (testedExit == exit)
                    continue;
                // What failed through the earlier exit is not held against it now.
                _triedRows.Remove(row);
                _failedFeeds.Remove(feed);
                if (_feedsMarkedBy.Remove(row, out var marked))
                {
                    foreach (var key in marked)
                        _failedFeeds.Remove(key);
                }

                if (row.Stream is not { } stream || IndexOfCatalogRow(stream) >= 0)
                {
                    _dropped.RemoveAt(i--);
                    continue;
                }

                // It is tested under this exit now: one that stays out is given again at the next change.
                _dropped[i] = (row, exit, feed);
                if (!taken.Contains(stream))
                    taken.Add(stream);
            }

            return taken;
        }
    }

    /// <summary>Records a row leaving the pool. Called under the pool lock, before it is removed.</summary>
    private void NoteDropped(EnrichedStream row)
    {
        if (connection is null)
            return;
        _identityKeys.TryGetValue(row, out var feed);
        _dropped.RemoveAll(held => CatalogRowIdentity.Same(held.Row.Stream, row.Stream));
        _dropped.Add((row, row.ResolvedUnderExit ?? connection.ExitGeneration, feed ?? string.Empty));
    }

    public void NotePlaybackStrain() => strain?.NotePlaybackStrain(HasUntriedAfterRemovingCurrent());

    public void NotePlaybackHealthy() => strain?.NotePlaybackHealthy();

    /// <inheritdoc />
    public bool? CurrentWantsVpn => connection?.WantsVpn;

    /// <inheritdoc />
    public int? CurrentExit => connection?.ExitGeneration;

    private readonly ILogger _logger;

    private readonly List<EnrichedStream> _healthyStreams = new();
    private int _currentStreamIndex = -1;
    private string _league = string.Empty;
    private string _homeTeam = string.Empty;
    private string _awayTeam = string.Empty;

    // Healthy-pool dedup (docs/STREAM_PLAYBACK_RULES.md "Healthy pool dedup"): one visible
    // entry per m3u8 identity. The key is captured when a stream enters the pool because
    // ResolvedM3U8Url is mutated afterwards (fresh one-shot /play, cleared on failure).
    private readonly Dictionary<EnrichedStream, string> _identityKeys = new(ReferenceEqualityComparer.Instance);

    // Merged duplicates per identity key. Never shown; promoted in place when the visible
    // entry for that key fails (RemoveCurrentStream).
    private readonly Dictionary<string, List<EnrichedStream>> _fallbacks = new(StringComparer.OrdinalIgnoreCase);

    // Proven mirrors (docs "Proven mirrors"): a merged mirror's own identity key points at
    // the visible entry's key, so later rows resolving to that mirror URL merge directly.
    private readonly Dictionary<string, string> _mirrorKeyAliases = new(StringComparer.OrdinalIgnoreCase);

    // Tried-this-cycle marks (docs "No loops"). A row that failed for a stream reason is
    // skipped by Next/Previous/auto-advance until the TTL passes; a feed (m3u8 identity)
    // that failed makes every row resolving to it skipped too. Marks never drop a row or
    // change a number. With no active marks the original index arithmetic is unchanged.
    private readonly Dictionary<EnrichedStream, (DateTimeOffset At, string Reason)> _triedRows = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, (DateTimeOffset At, string Reason)> _failedFeeds = new(StringComparer.OrdinalIgnoreCase);

    // A later finding sweep said this pool row is no longer healthy. Unlike the
    // cycle TTL, this lasts until a sweep finds the row healthy again.
    private readonly HashSet<EnrichedStream> _sweepUnhealthy = new(ReferenceEqualityComparer.Instance);
    // The slow-only row the viewer's Next or Previous is going to: skipped by nothing until another
    // press chooses elsewhere or the row is marked again (Client#551).
    private EnrichedStream? _viewerChosen;
    // The row the player last showed video on. While a switch resolves, or after a failure that
    // left the picture up, the player still holds its address although the index or marks moved.
    private EnrichedStream? _playingRow;

    // Spares that answered a page and chip at an address of their own, later than the entry hiding them.
    private readonly HashSet<EnrichedStream> _newerAnswers = new(ReferenceEqualityComparer.Instance);
    private Func<DateTimeOffset> _clock = static () => DateTimeOffset.UtcNow;

    // Client#505 (docs "Exit changes"). Initialize and Cleanup keep it.
    private readonly ListedChannelOrder _listedOrder = new();

    /// <summary>Test seam: the clock the tried-this-cycle TTL reads (a method so property-filling fixtures leave it alone).</summary>
    public void SetClock(Func<DateTimeOffset> clock) => _clock = clock ?? (static () => DateTimeOffset.UtcNow);

    private static string BuildDedupKey(EnrichedStream stream) =>
        StreamUrlNormalizer.M3u8IdentityKey(stream.ResolvedM3U8Url);

    private static StreamReputation RankOf(EnrichedStream stream) =>
        stream.Stream?.Reputation ?? StreamReputation.None;

    private readonly BehaviorSubject<IReadOnlyList<EnrichedStream>> _healthyStreamsSubject =
        new(new List<EnrichedStream>().AsReadOnly());
    public IObservable<IReadOnlyList<EnrichedStream>> HealthyStreamsUpdated => _healthyStreamsSubject;

    private readonly BehaviorSubject<int> _currentIndexSubject = new(-1);
    public IObservable<int> CurrentStreamIndexChanged => _currentIndexSubject;

    private readonly BehaviorSubject<EnrichedStream?> _currentStreamSubject = new(null);
    public IObservable<EnrichedStream?> CurrentStreamChanged => _currentStreamSubject;

    private readonly Subject<EnrichedStream?> _playingConfirmedSubject = new();
    public IObservable<EnrichedStream?>? PlayingConfirmed => _playingConfirmedSubject;

    // Delivery contract (also on IStreamSwitchingService):
    //  - Notifications are queued while the pool lock is held, so queue order == pool state order, and are
    //    delivered after it is released. Subscribers are never called under the pool lock.
    //  - Why: Rx 6 BehaviorSubject.Subscribe replays the current value inside the subject's gate, and the
    //    replay callback may read the pool (NativeVideoActivity.OnCreate does). OnNext needs that same gate
    //    briefly to store the value. Raising OnNext inside the pool lock therefore took the two locks in the
    //    opposite order to the UI thread: a permanent deadlock (TV ANR, 2026-12-19). Unlocked OnNext calls
    //    could also interleave out of order; the single drainer keeps delivery in FIFO order.
    //  - A mutator returns only after its own notifications were delivered (by itself or by the thread that
    //    was already draining), so a caller can still bracket a change with state a subscriber reads at
    //    delivery time (PlaybackCommandExecutor: Begin/EndIndexSwitchSuppression around RemoveCurrentStream).
    //    That wait is bounded by DeliveryWait and holds no lock; on timeout a warning is logged and the call
    //    returns (best effort: delivery is still in order and exactly once but follows the call).
    //  - A subscriber exception is logged and swallowed per notification; it never reaches a caller.
    //  - A subscriber that mutates the pool is on the drainer, so its own notifications are delivered
    //    after it returns instead of recursively.
    private readonly Queue<(long Sequence, Action Deliver)> _published = new();
    private long _enqueuedSequence;
    private long _deliveredSequence;
    private int _drainerThreadId = -1;
    private TimeSpan _deliveryWait = DefaultDeliveryWait;

    /// <summary>Upper bound a mutator waits for another thread's drain to deliver its notifications. Far below the 5 s Android input limit.</summary>
    internal static readonly TimeSpan DefaultDeliveryWait = TimeSpan.FromMilliseconds(500);

    /// <summary>Test seam: how long a mutator waits for notifications another thread is delivering.</summary>
    internal void SetDeliveryWait(TimeSpan wait) => _deliveryWait = wait;

    private int _waitingMutators;

    /// <summary>Test seam: mutators currently waiting for another thread to deliver their notifications.</summary>
    internal int WaitingMutatorCount => Volatile.Read(ref _waitingMutators);

    private void Publish<T>(
        BehaviorSubject<T> subject,
        T value,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(subject))] string? subjectName = null)
    {
        lock (_published)
        {
            _published.Enqueue((++_enqueuedSequence, () => Deliver(subject, value, subjectName)));
        }
    }

    /// <summary>
    /// One subscriber's failure is not the failure of whichever caller happens to be draining (it may be
    /// another thread's change), and must not hide the remaining notifications: log it and carry on.
    /// </summary>
    private void Deliver<T>(BehaviorSubject<T> subject, T value, string? subjectName)
    {
        try
        {
            subject.OnNext(value);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Pool] A subscriber of {Subject} threw; the remaining notifications are still delivered", subjectName);
        }
    }

    /// <summary>Copy handed to subscribers, so they can enumerate it after the lock is released.</summary>
    private IReadOnlyList<EnrichedStream> SnapshotHealthy() => _healthyStreams.ToArray();

    private void DrainPublished()
    {
        // Still inside an outer call that holds the pool lock: that call drains on its way out.
        if (Monitor.IsEntered(_healthyStreams))
            return;

        var self = Environment.CurrentManagedThreadId;
        var timedOut = false;
        var queuedAtTimeout = 0;
        var becomeDrainer = false;
        lock (_published)
        {
            if (_drainerThreadId == self)
                return; // A subscriber mutating the pool: the running drain delivers it next.

            if (_drainerThreadId != -1)
            {
                // Another thread is delivering. Wait (bounded, no pool lock) until everything queued so
                // far, which includes this caller's notifications, has been delivered.
                var target = _enqueuedSequence;
                var deadline = Environment.TickCount64 + (long)_deliveryWait.TotalMilliseconds;
                Interlocked.Increment(ref _waitingMutators);
                try
                {
                    while (_deliveredSequence < target)
                    {
                        var remaining = deadline - Environment.TickCount64;
                        if (remaining <= 0 || _drainerThreadId == -1)
                            break;
                        Monitor.Wait(_published, (int)remaining);
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _waitingMutators);
                }

                timedOut = _deliveredSequence < target && _drainerThreadId != -1;
                queuedAtTimeout = _published.Count;
                becomeDrainer = _drainerThreadId == -1 && _published.Count > 0;
            }
            else
            {
                becomeDrainer = true;
            }

            if (becomeDrainer)
                _drainerThreadId = self;
        }

        if (timedOut)
        {
            // Best effort after the bound: delivery stays in order and exactly once but follows this call.
            _logger.LogWarning(
                "[Pool] Gave up waiting {WaitMs} ms for another thread to deliver {Queued} queued pool notification(s); a subscriber is slow or blocked",
                (int)_deliveryWait.TotalMilliseconds,
                queuedAtTimeout);
        }

        if (!becomeDrainer)
            return;

        try
        {
            while (true)
            {
                (long Sequence, Action Deliver) next;
                lock (_published)
                {
                    // Give up drainer status in the same critical section as the empty check, so a
                    // concurrent Publish + Drain can never be left with an undelivered item.
                    if (!_published.TryDequeue(out next))
                    {
                        _drainerThreadId = -1;
                        Monitor.PulseAll(_published);
                        return;
                    }
                }

                next.Deliver();

                lock (_published)
                {
                    _deliveredSequence = next.Sequence;
                    Monitor.PulseAll(_published);
                }
            }
        }
        finally
        {
            lock (_published)
            {
                if (_drainerThreadId == self)
                    _drainerThreadId = -1;
                Monitor.PulseAll(_published);
            }
        }
    }

    /// <inheritdoc />
    public EnrichedStream? RowOnScreen
    {
        get
        {
            lock (_healthyStreams)
            {
                return _healthyStreams.Find(row => ReferenceEquals(row, _playingRow));
            }
        }
    }

    public void ConfirmPlaying(EnrichedStream? row)
    {
        if (row is null)
            return;
        lock (_healthyStreams)
        {
            var left = _playingRow;
            _playingRow = row;
            if (left is not null && !ReferenceEquals(left, row))
            {
                ReleaseNewerAnswer(left);
            }
        }

        DrainPublished();

        try
        {
            _playingConfirmedSubject.OnNext(row);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private readonly BehaviorSubject<PlayerOverlayInfo?> _overlayInfoSubject = new(null);
    public IObservable<PlayerOverlayInfo?> OverlayInfoChanged => _overlayInfoSubject;

    public void Initialize(string league, string homeTeam, string awayTeam)
    {
        try
        {
            InitializeCore(league, homeTeam, awayTeam);
        }
        finally
        {
            // Subscribers run after the pool lock is released (see Publish).
            DrainPublished();
        }
    }

    private void InitializeCore(string league, string homeTeam, string awayTeam)
    {
        lock (_healthyStreams)
        {
            _listedOrder.Begin((league, homeTeam, awayTeam), connection?.ExitGeneration ?? 0);
            _league = league;
            _homeTeam = homeTeam;
            _awayTeam = awayTeam;
            _healthyStreams.Clear();
            _identityKeys.Clear();
            _fallbacks.Clear();
            _mirrorKeyAliases.Clear();
            _triedRows.Clear();
            _failedFeeds.Clear();
            _sweepUnhealthy.Clear();
            _playingRow = null;
            _newerAnswers.Clear();
            _dropped.Clear();
            _feedsMarkedBy.Clear();
            _currentStreamIndex = -1;
            Publish(_healthyStreamsSubject, (IReadOnlyList<EnrichedStream>)Array.Empty<EnrichedStream>());
            Publish(_currentIndexSubject, -1);
            Publish(_currentStreamSubject, null);
            Publish(_overlayInfoSubject, null);
        }
    }

    /// <summary>The catalog rows behind one channel: the visible entry and the spares it hides.</summary>
    private IEnumerable<Kernel.Stream> RowsOfChannel(EnrichedStream entry)
    {
        if (entry.Stream is { } visible)
            yield return visible;
        if (!_identityKeys.TryGetValue(entry, out var key) || !_fallbacks.TryGetValue(key, out var alternates))
            yield break;
        foreach (var alternate in alternates)
        {
            if (alternate.Stream is { } spare)
                yield return spare;
        }
    }

    /// <summary>
    /// Moves the pool into the order being followed. The current entry stays current under its new
    /// number, and the index is not published: hosts attach on it, and nothing on screen changes.
    /// </summary>
    private bool FollowListedOrder()
    {
        if (!_listedOrder.IsFollowing)
            return false;

        // OrderBy is stable: channels that were not listed stay in the order they were found.
        var ordered = _healthyStreams.OrderBy(entry => _listedOrder.PlaceOf(RowsOfChannel(entry))).ToList();
        if (ordered.SequenceEqual(_healthyStreams, ReferenceEqualityComparer.Instance))
            return false;

        var current = _currentStreamIndex >= 0 && _currentStreamIndex < _healthyStreams.Count
            ? _healthyStreams[_currentStreamIndex]
            : null;
        _healthyStreams.Clear();
        _healthyStreams.AddRange(ordered);
        if (current is not null)
            _currentStreamIndex = _healthyStreams.FindIndex(row => ReferenceEquals(row, current));
        return true;
    }

    /// <summary>
    /// Records the channel <paramref name="added"/> joined, as its own number or hidden behind another.
    /// Only that channel is read: the pool lock is held.
    /// </summary>
    private void NoteListedOrder(EnrichedStream added)
    {
        var entry = _healthyStreams.Find(row => ReferenceEquals(row, added))
                    ?? _healthyStreams.Find(row => _identityKeys.TryGetValue(row, out var held)
                                                   && _fallbacks.TryGetValue(held, out var alternates)
                                                   && alternates.Contains(added));
        if (entry is not null)
            _listedOrder.Note(RowsOfChannel(entry).ToList());
    }

    public void AddHealthyStream(EnrichedStream stream)
    {
        try
        {
            lock (_healthyStreams)
            {
                var appended = AddHealthyStreamCore(stream);
                // A merge can change which place a channel has, so this follows every add. An
                // appended row is placed before it is published: it is never seen at the end first.
                var moved = FollowListedOrder();
                if (appended || moved)
                    PublishEntryReplaced();
                NoteListedOrder(stream);
            }
        }
        finally
        {
            // Subscribers run after the pool lock is released (see Publish).
            DrainPublished();
        }
    }

    /// <summary>True when the row took a number of its own: the caller places and publishes it.</summary>
    private bool AddHealthyStreamCore(EnrichedStream stream)
    {
        lock (_healthyStreams)
        {
            if (_healthyStreams.Any(existing => ReferenceEquals(existing, stream)))
            {
                return false;
            }

            // Empty key (no resolved URL) is never a dedup match - collapsing every
            // keyless stream into one would hide distinct sources.
            var incomingKey = BuildDedupKey(stream);
            if (incomingKey.Length > 0)
            {
                var existingIndex = IndexOfKey(incomingKey);
                if (existingIndex >= 0)
                {
                    MergeDuplicate(existingIndex, incomingKey, stream);
                    return false;
                }

                // Same URL as an already-proven mirror: merge into the entry it mirrors.
                if (_mirrorKeyAliases.TryGetValue(incomingKey, out var aliasedKey))
                {
                    var aliasedIndex = IndexOfKey(aliasedKey);
                    if (aliasedIndex >= 0)
                    {
                        MergeDuplicate(aliasedIndex, aliasedKey, stream);
                        return false;
                    }

                    _mirrorKeyAliases.Remove(incomingKey);
                }

                // Same page and chip answered at another address (or an address a spare already
                // holds): the same stream, never a second channel number.
                var rowIndex = IndexOfCatalogRow(stream.Stream);
                if (rowIndex < 0)
                {
                    rowIndex = IndexOfSpareAddress(incomingKey);
                }

                if (rowIndex >= 0 && _identityKeys.TryGetValue(_healthyStreams[rowIndex], out var rowKey))
                {
                    _logger.LogInformation(
                        "[Dedup] same page and chip as channel {Channel}: feed={Feed} merged",
                        rowIndex + 1,
                        ToUri(stream.ResolvedM3U8Url) is { } uri ? AttachLogMessages.Feed(uri) : "?");
                    if (!string.Equals(incomingKey, rowKey, StringComparison.OrdinalIgnoreCase))
                    {
                        _newerAnswers.Add(stream);
                    }

                    MergeDuplicate(rowIndex, rowKey, stream);
                    return false;
                }

                // Different URL, same media: only when the health check's segment clocks
                // prove it (MirrorProofPolicy). Host-name similarity is never a reason.
                if (TryFindProvenMirror(stream, out var mirrorIndex, out var mirrorKey, out var proof))
                {
                    _logger.LogInformation(
                        "[Dedup] proven mirror: {Incoming} == {Existing} ({Proof})",
                        Describe(stream), Describe(_healthyStreams[mirrorIndex]), proof.Reason);
                    _mirrorKeyAliases[incomingKey] = mirrorKey;
                    MergeDuplicate(mirrorIndex, mirrorKey, stream);
                    return false;
                }

                _identityKeys[stream] = incomingKey;
            }

            _healthyStreams.Add(stream);

            // If this is the first stream, set it as current
            if (_currentStreamIndex == -1)
            {
                _currentStreamIndex = 0;
                Publish(_currentIndexSubject, 0);
                var cur = _healthyStreams[_currentStreamIndex];
                Publish(_currentStreamSubject, cur);
            }

            return true;
        }
    }

    private bool TryFindProvenMirror(
        EnrichedStream incoming,
        out int index,
        out string key,
        out MirrorProof proof)
    {
        index = -1;
        key = string.Empty;
        proof = MirrorProof.No("missing evidence");
        var incomingEvidence = incoming.Health?.MirrorEvidence;
        if (incomingEvidence is null)
        {
            return false;
        }

        for (var i = 0; i < _healthyStreams.Count; i++)
        {
            var existing = _healthyStreams[i];
            if (!_identityKeys.TryGetValue(existing, out var existingKey)
                || existing.Health?.MirrorEvidence is not { } existingEvidence)
            {
                continue;
            }

            var candidate = MirrorProofPolicy.Evaluate(existingEvidence, incomingEvidence);
            if (candidate.IsProven)
            {
                index = i;
                key = existingKey;
                proof = candidate;
                return true;
            }

            _logger.LogDebug("[Dedup] not a proven mirror: {Incoming} vs {Existing} ({Reason})",
                Describe(incoming), Describe(existing), candidate.Reason);
        }

        return false;
    }

    private static string Describe(EnrichedStream stream)
    {
        var label = stream.Stream?.Channel ?? "?";
        var url = stream.ResolvedM3U8Url ?? string.Empty;
        var cut = url.IndexOfAny(new[] { '?', '#' });
        return $"{label} {(cut >= 0 ? url[..cut] : url)}";
    }

    private int IndexOfKey(string key)
    {
        for (var i = 0; i < _healthyStreams.Count; i++)
        {
            if (_identityKeys.TryGetValue(_healthyStreams[i], out var existingKey)
                && string.Equals(existingKey, key, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static Uri? ToUri(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null;

    /// <inheritdoc />
    public EnrichedStream? ChannelOf(EnrichedStream row)
    {
        lock (_healthyStreams)
        {
            if (_healthyStreams.Any(held => ReferenceEquals(held, row)))
            {
                return row;
            }

            var index = IndexOfCatalogRow(row.Stream);
            return index < 0 ? null : _healthyStreams[index];
        }
    }

    /// <summary>The visible entry that is, or hides, this catalog page and chip; -1 when none.</summary>
    private int IndexOfCatalogRow(Kernel.Stream? row)
    {
        for (var i = 0; i < _healthyStreams.Count; i++)
        {
            var visible = _healthyStreams[i];
            if (CatalogRowIdentity.Same(visible.Stream, row)
                || (_identityKeys.TryGetValue(visible, out var key)
                    && _fallbacks.TryGetValue(key, out var alternates)
                    && alternates.Any(a => CatalogRowIdentity.Same(a.Stream, row))))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The entry hiding a spare whose own address is <paramref name="key"/>; -1 when none.</summary>
    private int IndexOfSpareAddress(string key)
    {
        for (var i = 0; i < _healthyStreams.Count; i++)
        {
            if (_identityKeys.TryGetValue(_healthyStreams[i], out var entryKey)
                && _fallbacks.TryGetValue(entryKey, out var alternates)
                && alternates.Any(a => string.Equals(BuildDedupKey(a), key, StringComparison.OrdinalIgnoreCase)))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// A newer answer takes the channel from an entry whose address the player is not showing. For
    /// the same page and chip that is any such entry, except a current row that has not failed; for a
    /// chip hidden under another page only a skipped one.
    /// </summary>
    private bool ShouldTakeInPlace(int index, EnrichedStream incoming)
    {
        var existing = _healthyStreams[index];
        var key = BuildDedupKey(incoming);
        if (key.Length == 0 || TryGetFailedFeed(key, out _))
        {
            return false;
        }

        var onScreen = ReferenceEquals(existing, _playingRow)
                       || (index == _currentStreamIndex && !HasFailedMark(existing));
        if (CatalogRowIdentity.Same(existing.Stream, incoming.Stream))
        {
            return !onScreen;
        }

        return !onScreen
               && IsRowSkipped(existing)
               && _identityKeys.TryGetValue(existing, out var entryKey)
               && _fallbacks.TryGetValue(entryKey, out var alternates)
               && alternates.Any(a => CatalogRowIdentity.Same(a.Stream, incoming.Stream));
    }

    /// <summary>Gives the channel to <paramref name="incoming"/> under its own address, with no marks.</summary>
    private void TakeInPlace(int index, string key, EnrichedStream incoming)
    {
        var existing = _healthyStreams[index];
        var alternates = _fallbacks.TryGetValue(key, out var held) ? held : new List<EnrichedStream>();
        alternates.RemoveAll(a => CatalogRowIdentity.Same(a.Stream, incoming.Stream));
        _fallbacks.Remove(key);
        _identityKeys.Remove(existing);
        _triedRows.Remove(existing);
        _sweepUnhealthy.Remove(existing);
        _newerAnswers.Remove(incoming);
        _healthyStreams[index] = incoming;
        Rekey(incoming, BuildDedupKey(incoming), alternates);
        if (existing.Stream is { } replaced)
            _listedOrder.Note([.. RowsOfChannel(incoming), replaced]);

        // Hosts attach on the index: with no picture up, nothing else would start this answer.
        if (index == _currentStreamIndex && _playingRow is null)
        {
            Publish(_currentIndexSubject, index);
            Publish(_currentStreamSubject, incoming);
        }

        PublishEntryReplaced();
    }

    /// <summary>The newer answer held for <paramref name="key"/> whose own address has not failed.</summary>
    private EnrichedStream? UntriedNewerAnswer(string key) =>
        _fallbacks.TryGetValue(key, out var alternates)
            ? alternates.LastOrDefault(a => _newerAnswers.Contains(a)
                                            && !string.Equals(BuildDedupKey(a), key, StringComparison.OrdinalIgnoreCase)
                                            && !TryGetFailedFeed(BuildDedupKey(a), out _))
            : null;

    /// <summary>A failed row the picture has left takes the answer that was held for it.</summary>
    private void ReleaseNewerAnswer(EnrichedStream left)
    {
        var index = _healthyStreams.FindIndex(row => ReferenceEquals(row, left));
        if (index < 0 || index == _currentStreamIndex || !HasFailedMark(left)
            || !_identityKeys.TryGetValue(left, out var key)
            || UntriedNewerAnswer(key) is not { } newer)
        {
            return;
        }

        TakeInPlace(index, key, newer);
    }

    private void Rekey(EnrichedStream entry, string key, List<EnrichedStream> alternates)
    {
        _identityKeys[entry] = key;
        if (alternates.Count > 0)
        {
            _fallbacks[key] = alternates;
        }
    }

    private void PublishEntryReplaced()
    {
        Publish(_healthyStreamsSubject, SnapshotHealthy());
        Publish(_overlayInfoSubject, PlayerOverlayFormatter.BuildOverlayInfo(
            GetCurrentStream(),
            GetCurrentStreamIndex(),
            _healthyStreams.Count));
    }

    /// <summary>
    /// Same media as a visible entry: keep the visible one (first healthy, catalog order)
    /// unless the incoming one has a strictly higher reputation and the visible one is not
    /// playing. The loser is kept as a hidden fallback for that key.
    /// </summary>
    private void MergeDuplicate(int existingIndex, string key, EnrichedStream incoming)
    {
        if (_fallbacks.TryGetValue(key, out var held) && held.Any(a => ReferenceEquals(a, incoming)))
        {
            return;
        }

        if (ShouldTakeInPlace(existingIndex, incoming))
        {
            TakeInPlace(existingIndex, key, incoming);
            return;
        }

        if (!_fallbacks.TryGetValue(key, out var alternates))
        {
            alternates = new List<EnrichedStream>();
            _fallbacks[key] = alternates;
        }

        // One spare per page and chip: the newest answer replaces an older one.
        alternates.RemoveAll(a => CatalogRowIdentity.Same(a.Stream, incoming.Stream));

        var existing = _healthyStreams[existingIndex];
        var outranks = existingIndex != _currentStreamIndex
                       && !ReferenceEquals(existing, _playingRow)
                       && RankOf(incoming) > RankOf(existing);
        if (!outranks)
        {
            alternates.Add(incoming);
            return;
        }

        _identityKeys.Remove(existing);
        _identityKeys[incoming] = key;
        _healthyStreams[existingIndex] = incoming;
        alternates.Insert(0, existing);

        PublishEntryReplaced();
    }

    /// <summary>Pops the best merged duplicate for <paramref name="failed"/>'s key, if any.</summary>
    private bool TryTakeFallback(EnrichedStream failed, out EnrichedStream promoted)
    {
        promoted = null!;
        if (!_identityKeys.TryGetValue(failed, out var key))
        {
            return false;
        }

        _identityKeys.Remove(failed);
        if (!_fallbacks.TryGetValue(key, out var alternates) || alternates.Count == 0)
        {
            _fallbacks.Remove(key);
            return false;
        }

        // An untried newer answer first; then a spare whose own address has not failed, then by
        // reputation.
        var preferred = UntriedNewerAnswer(key);
        var best = preferred is null ? 0 : alternates.IndexOf(preferred);
        for (var i = 0; preferred is null && i < alternates.Count; i++)
        {
            var untried = !TryGetFailedFeed(BuildDedupKey(alternates[i]), out _);
            var bestUntried = !TryGetFailedFeed(BuildDedupKey(alternates[best]), out _);
            if ((untried && !bestUntried)
                || (untried == bestUntried && RankOf(alternates[i]) > RankOf(alternates[best])))
            {
                best = i;
            }
        }

        promoted = alternates[best];
        alternates.RemoveAt(best);
        _fallbacks.Remove(key);

        // A newer answer stands on its own address: the failed entry's mark is not its own.
        var ownKey = BuildDedupKey(promoted);
        var newer = _newerAnswers.Remove(promoted) && ownKey.Length > 0;
        Rekey(promoted, newer ? ownKey : key, alternates);
        return true;
    }

    /// <summary>Hidden fallbacks merged into the visible entry (test/diagnostic seam).</summary>
    public IReadOnlyList<EnrichedStream> GetMergedFallbacks(EnrichedStream visible)
    {
        lock (_healthyStreams)
        {
            return _identityKeys.TryGetValue(visible, out var key)
                   && _fallbacks.TryGetValue(key, out var alternates)
                ? alternates.ToList().AsReadOnly()
                : Array.Empty<EnrichedStream>();
        }
    }

    public bool SwitchToNextStream()
    {
        try
        {
            return SwitchToNextStreamCore();
        }
        finally
        {
            // Subscribers run after the pool lock is released (see Publish).
            DrainPublished();
        }
    }

    private bool SwitchToNextStreamCore()
    {
        lock (_healthyStreams)
        {
            if (_healthyStreams.Count == 0) return false;

            if (AnySkippedRow())
            {
                var untried = FindUntried(+1);
                if (untried < 0)
                {
                    _logger.LogInformation("[Cycle] Next: no untried stream (all others failed this cycle)");
                    return false;
                }

                return SwitchToStream(untried);
            }

            int nextIndex = (_currentStreamIndex + 1) % _healthyStreams.Count;
            return SwitchToStream(nextIndex);
        }
    }

    public bool SwitchToPreviousStream()
    {
        try
        {
            return SwitchToPreviousStreamCore();
        }
        finally
        {
            // Subscribers run after the pool lock is released (see Publish).
            DrainPublished();
        }
    }

    private bool SwitchToPreviousStreamCore()
    {
        lock (_healthyStreams)
        {
            if (_healthyStreams.Count == 0) return false;

            if (AnySkippedRow())
            {
                var untried = FindUntried(-1);
                if (untried < 0)
                {
                    _logger.LogInformation("[Cycle] Previous: no untried stream (all others failed this cycle)");
                    return false;
                }

                return SwitchToStream(untried);
            }

            int prevIndex = (_currentStreamIndex - 1 + _healthyStreams.Count) % _healthyStreams.Count;
            return SwitchToStream(prevIndex);
        }
    }

    /// <inheritdoc />
    public bool SwitchToRow(EnrichedStream row)
    {
        try
        {
            lock (_healthyStreams)
            {
                return SwitchToStreamCore(_healthyStreams.FindIndex(held => ReferenceEquals(held, row)));
            }
        }
        finally
        {
            // Subscribers run after the pool lock is released (see Publish).
            DrainPublished();
        }
    }

    public bool SwitchToStream(int index)
    {
        try
        {
            return SwitchToStreamCore(index);
        }
        finally
        {
            // Subscribers run after the pool lock is released (see Publish).
            DrainPublished();
        }
    }

    private bool SwitchToStreamCore(int index)
    {
        lock (_healthyStreams)
        {
            if (index < 0 || index >= _healthyStreams.Count)
                return false;
            DropViewerChoiceLeftBehind(index);
            _currentStreamIndex = index;
            Publish(_currentIndexSubject, index);

            // Publish current stream object as well
            var current = _healthyStreams[_currentStreamIndex];
            Publish(_currentStreamSubject, current);

            // Publish overlay info for UI/platform consumers
            Publish(_overlayInfoSubject, PlayerOverlayFormatter.BuildOverlayInfo(
                current,
                GetCurrentStreamIndex(),
                _healthyStreams.Count));

            // No platform-specific actions here - consumers can subscribe to CurrentStreamIndexChanged
            // and HealthyStreamsUpdated to update UI or platform overlays as needed.
            return true;
        }
    }

    /// <summary>
    /// The index is moving off the row the viewer chose: whatever became of it, it is skipped again by
    /// its mark (caller holds the lock, and has not yet moved the index).
    /// </summary>
    private void DropViewerChoiceLeftBehind(int to)
    {
        if (_viewerChosen is not null
            && _currentStreamIndex >= 0 && _currentStreamIndex < _healthyStreams.Count
            && ReferenceEquals(_healthyStreams[_currentStreamIndex], _viewerChosen)
            && !ReferenceEquals(_healthyStreams[to], _viewerChosen))
        {
            _viewerChosen = null;
        }
    }

    /// <inheritdoc />
    public bool ReturnIndexTo(EnrichedStream row)
    {
        try
        {
            lock (_healthyStreams)
            {
                var index = _healthyStreams.FindIndex(held => ReferenceEquals(held, row));
                if (index < 0)
                    return false;

                DropViewerChoiceLeftBehind(index);
                _currentStreamIndex = index;
                Publish(_currentStreamSubject, row);
                PublishEntryReplaced();
                return true;
            }
        }
        finally
        {
            // Subscribers run after the pool lock is released (see Publish).
            DrainPublished();
        }
    }

    public EnrichedStream? GetCurrentStream()
    {
        lock (_healthyStreams)
        {
            if (_currentStreamIndex < 0 || _currentStreamIndex >= _healthyStreams.Count)
                return null;

            return _healthyStreams[_currentStreamIndex];
        }
    }

    public EnrichedStream? GetNextHealthyStream()
    {
        lock (_healthyStreams)
        {
            if (_healthyStreams.Count == 0)
                return null;

            if (AnySkippedRow())
            {
                var untried = FindUntried(+1);
                return untried >= 0 ? _healthyStreams[untried] : null;
            }

            // Get the next stream without switching to it
            int nextIndex = (_currentStreamIndex + 1) % _healthyStreams.Count;
            return nextIndex < _healthyStreams.Count ? _healthyStreams[nextIndex] : null;
        }
    }

    public bool WouldWrapOnNext()
    {
        lock (_healthyStreams)
        {
            if (_healthyStreams.Count == 0 || _currentStreamIndex < 0)
            {
                return false;
            }

            if (AnySkippedRow())
            {
                var untried = FindUntried(+1);
                return untried >= 0 && untried <= _currentStreamIndex;
            }

            return ((_currentStreamIndex + 1) % _healthyStreams.Count) == 0;
        }
    }

    public bool SwitchToMatchingStream(string streamUrl, string? streamName)
    {
        try
        {
            return SwitchToMatchingStreamCore(streamUrl, streamName);
        }
        finally
        {
            // Subscribers run after the pool lock is released (see Publish).
            DrainPublished();
        }
    }

    private bool SwitchToMatchingStreamCore(string streamUrl, string? streamName)
    {
        lock (_healthyStreams)
        {
            for (var i = 0; i < _healthyStreams.Count; i++)
            {
                if (MatchesCatalogIdentity(_healthyStreams[i].Stream, streamUrl, streamName))
                {
                    return SwitchToStream(i);
                }
            }

            // The chip may name a source merged into another entry (same m3u8).
            foreach (var (key, alternates) in _fallbacks)
            {
                if (alternates.Any(a => MatchesCatalogIdentity(a.Stream, streamUrl, streamName)))
                {
                    var index = IndexOfKey(key);
                    return index >= 0 && SwitchToStream(index);
                }
            }

            return false;
        }
    }

    private static bool MatchesCatalogIdentity(Kernel.Stream stream, string streamUrl, string? streamName)
    {
        if (!string.Equals(stream.Url, streamUrl, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(streamName))
        {
            return true;
        }

        var label = !string.IsNullOrWhiteSpace(stream.PlayerStream)
            ? stream.PlayerStream.Trim()
            : stream.Channel?.Trim();
        return !string.IsNullOrWhiteSpace(label)
               && string.Equals(label, streamName.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public IReadOnlyList<EnrichedStream> GetHealthyStreams()
    {
        lock (_healthyStreams)
        {
            return SnapshotHealthy();
        }
    }

    public int GetCurrentStreamIndex()
    {
        lock (_healthyStreams)
        {
            // Return 1-based index for display (0 means none)
            return _currentStreamIndex >= 0 ? _currentStreamIndex + 1 : 0;
        }
    }

    public void Cleanup()
    {
        try
        {
            CleanupCore();
        }
        finally
        {
            // Subscribers run after the pool lock is released (see Publish).
            DrainPublished();
        }
    }

    private void CleanupCore()
    {
        lock (_healthyStreams)
        {
            _healthyStreams.Clear();
            _identityKeys.Clear();
            _fallbacks.Clear();
            _mirrorKeyAliases.Clear();
            _triedRows.Clear();
            _failedFeeds.Clear();
            _sweepUnhealthy.Clear();
            _playingRow = null;
            _newerAnswers.Clear();
            _dropped.Clear();
            _feedsMarkedBy.Clear();
            _currentStreamIndex = -1;
            Publish(_healthyStreamsSubject, (IReadOnlyList<EnrichedStream>)Array.Empty<EnrichedStream>());
            Publish(_currentIndexSubject, -1);
            Publish(_currentStreamSubject, null);
            // Also publish null overlay so UI/platform consumers know to clear overlays
            Publish(_overlayInfoSubject, null);
        }
    }

    /// <inheritdoc />
    public bool RemoveRow(EnrichedStream row)
    {
        try
        {
            return RemoveRowCore(row);
        }
        finally
        {
            // Subscribers run after the pool lock is released (see Publish).
            DrainPublished();
            NoteDroppedStreamsChanged();
        }
    }

    private bool RemoveRowCore(EnrichedStream row)
    {
        lock (_healthyStreams)
        {
            var index = _healthyStreams.FindIndex(held => ReferenceEquals(held, row));
            if (index < 0)
                return false;
            if (index == _currentStreamIndex)
                return RemoveCurrentStreamCore();

            // Another row is current: it stays current, and the index is not published (hosts attach on it).
            if (ReferenceEquals(row, _playingRow))
            {
                _playingRow = null;
            }

            NoteDropped(row);
            if (!TryReplaceWithFallback(index, out _))
            {
                _healthyStreams.RemoveAt(index);
                if (index < _currentStreamIndex)
                    _currentStreamIndex--;
            }

            PublishEntryReplaced();
            return true;
        }
    }

    /// <summary>Swaps the best merged duplicate of the entry at <paramref name="index"/> in under the same number.</summary>
    private bool TryReplaceWithFallback(int index, out EnrichedStream promoted)
    {
        var failed = _healthyStreams[index];
        if (!TryTakeFallback(failed, out promoted))
            return false;

        _healthyStreams[index] = promoted;
        // The promoted row is now the one the viewer knows by this number.
        if (failed.Stream is { } replaced)
            _listedOrder.Note([.. RowsOfChannel(promoted), replaced]);
        return true;
    }

    public bool RemoveCurrentStream()
    {
        try
        {
            return RemoveCurrentStreamCore();
        }
        finally
        {
            // Subscribers run after the pool lock is released (see Publish).
            DrainPublished();
            NoteDroppedStreamsChanged();
        }
    }

    private bool RemoveCurrentStreamCore()
    {
        lock (_healthyStreams)
        {
            if (_currentStreamIndex < 0 || _currentStreamIndex >= _healthyStreams.Count) return false;

            // Same media from another source page: swap it in at the same index rather
            // than shrinking the pool (each source gets its own fresh /play token).
            if (ReferenceEquals(_healthyStreams[_currentStreamIndex], _playingRow))
            {
                _playingRow = null;
            }

            NoteDropped(_healthyStreams[_currentStreamIndex]);
            if (!TryReplaceWithFallback(_currentStreamIndex, out _))
            {
                _healthyStreams.RemoveAt(_currentStreamIndex);
                // Past the last number: on to channel 1, as Next does.
                if (_currentStreamIndex >= _healthyStreams.Count)
                    _currentStreamIndex = _healthyStreams.Count == 0 ? -1 : 0;
            }

            PublishMoveAfterRemoval();
            return true;
        }
    }

    /// <summary>
    /// Publishes where a removal of the current channel leaves the viewer. A channel tried this cycle
    /// is passed over for the next untried one. With none untried the index is not published: hosts
    /// attach on it, and a tried channel is never opened again (Client#514).
    /// </summary>
    private void PublishMoveAfterRemoval()
    {
        var attach = true;
        if (_currentStreamIndex >= 0 && IsRowSkipped(_healthyStreams[_currentStreamIndex]))
        {
            var untried = FindUntried(+1);
            attach = untried >= 0;
            if (attach)
                _currentStreamIndex = untried;
        }

        var current = GetCurrentStream();
        if (attach)
            Publish(_currentIndexSubject, _currentStreamIndex);
        Publish(_currentStreamSubject, current);
        Publish(_healthyStreamsSubject, SnapshotHealthy());
        Publish(_overlayInfoSubject, PlayerOverlayFormatter.BuildOverlayInfo(
            current,
            GetCurrentStreamIndex(),
            _healthyStreams.Count));
    }

    // Next, Previous, auto-advance and the prewarmer all use channel order
    // (docs/PROBE_SCHEDULING_RULES.md rule 11), passing over rows skipped this
    // cycle. Tiers are for LocalService slot scheduling only (rule 1).

    public IReadOnlyList<EnrichedStream> GetUpcoming(int depth)
    {
        lock (_healthyStreams)
        {
            var current = _currentStreamIndex >= 0 && _currentStreamIndex < _healthyStreams.Count
                ? _healthyStreams[_currentStreamIndex]
                : null;
            return PlaybackUrlReusePolicy.UpcomingInSwitchOrder(
                _healthyStreams.ToList(),
                current,
                depth,
                IsRowSkipped);
        }
    }

    // ---- Tried-this-cycle (docs/STREAM_PLAYBACK_RULES.md "No loops") ----

    /// <inheritdoc />
    public bool IsViewerChoice(EnrichedStream row)
    {
        lock (_healthyStreams)
        {
            return ReferenceEquals(row, _viewerChosen);
        }
    }

    /// <inheritdoc />
    public void NoteViewerNavigation(bool next)
    {
        lock (_healthyStreams)
        {
            _viewerChosen = null;
            var count = _healthyStreams.Count;
            var step = next ? 1 : -1;
            var start = _currentStreamIndex < 0 ? (next ? -1 : count) : _currentStreamIndex;
            for (var k = 1; k <= count; k++)
            {
                var i = ((start + (step * k)) % count + count) % count;
                if (i == _currentStreamIndex)
                    continue;

                var row = _healthyStreams[i];
                if (_sweepUnhealthy.Contains(row) || (HasFailedMark(row) && !IsSlowOnly(row)))
                    continue;

                // A blank row counts too: its 2 minute mark may have expired with its link still cleared.
                if (HasFailedMark(row) || string.IsNullOrWhiteSpace(row.ResolvedM3U8Url))
                    _viewerChosen = row;
                return;
            }
        }
    }

    public void MarkTriedInCycle(EnrichedStream? row, string? feedUrl, string reason)
    {
        lock (_healthyStreams)
        {
            var now = _clock();
            if (row is not null)
            {
                _triedRows[row] = (now, reason);
                // Also when the session moves on from the stream it is on: a choice that never
                // landed does not open the slow row to automatic switching.
                if (ReferenceEquals(row, _viewerChosen)
                    || (_currentStreamIndex >= 0 && _currentStreamIndex < _healthyStreams.Count
                        && ReferenceEquals(row, _healthyStreams[_currentStreamIndex])))
                    _viewerChosen = null;
            }

            var feedKey = StreamUrlNormalizer.M3u8IdentityKey(feedUrl);
            if (feedKey.Length > 0)
            {
                _failedFeeds[feedKey] = (now, reason);
                if (row is not null)
                {
                    if (!_feedsMarkedBy.TryGetValue(row, out var marked))
                        _feedsMarkedBy[row] = marked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    marked.Add(feedKey);
                }

                if (row is not null && _identityKeys.TryGetValue(row, out var rowKey) && rowKey.Length > 0)
                {
                    _failedFeeds[rowKey] = (now, reason);
                }
            }

            _logger.LogInformation("[Cycle] tried+failed: {Row} feed={Feed} ({Reason})",
                row is null ? "?" : Describe(row), feedKey.Length > 0, reason);
        }
    }

    public void NoteSweepHealth(EnrichedStream? row, bool healthy)
    {
        if (row is null)
            return;

        lock (_healthyStreams)
        {
            if (healthy)
                _sweepUnhealthy.Remove(row);
            else
                _sweepUnhealthy.Add(row);

            _logger.LogInformation("[Cycle] sweep {Verdict}: {Row}",
                healthy ? "healthy" : "not healthy", Describe(row));
        }
    }

    public void ClearTriedInCycle(EnrichedStream? row, string? feedUrl)
    {
        lock (_healthyStreams)
        {
            if (row is not null)
            {
                _triedRows.Remove(row);
                if (_identityKeys.TryGetValue(row, out var rowKey))
                {
                    _failedFeeds.Remove(rowKey);
                }
            }

            var feedKey = StreamUrlNormalizer.M3u8IdentityKey(feedUrl);
            if (feedKey.Length > 0)
            {
                _failedFeeds.Remove(feedKey);
            }
        }
    }

    public bool IsSkippedInCycle(EnrichedStream? row)
    {
        lock (_healthyStreams)
        {
            return row is not null && IsRowSkipped(row);
        }
    }

    public int CountSwitchable()
    {
        lock (_healthyStreams)
        {
            var count = 0;
            foreach (var row in _healthyStreams)
            {
                if (!IsRowSkipped(row))
                    count++;
            }

            return count;
        }
    }

    public string? FailedFeedReason(string? feedUrl)
    {
        lock (_healthyStreams)
        {
            return TryGetFailedFeed(StreamUrlNormalizer.M3u8IdentityKey(feedUrl), out var reason) ? reason : null;
        }
    }

    public bool HasUntriedOther()
    {
        lock (_healthyStreams)
        {
            return FindUntried(+1) >= 0;
        }
    }

    /// <inheritdoc />
    public bool HasUntriedAfterRemovingCurrent()
    {
        lock (_healthyStreams)
        {
            if (HasUntriedOther())
            {
                return true;
            }

            // Hidden fallbacks for the current entry (promoted in place on removal) are
            // untried only while that feed has not failed.
            var current = _currentStreamIndex >= 0 && _currentStreamIndex < _healthyStreams.Count
                ? _healthyStreams[_currentStreamIndex]
                : null;
            if (current is not null
                && _identityKeys.TryGetValue(current, out var key)
                && _fallbacks.TryGetValue(key, out var alternates)
                && alternates.Count > 0
                && !TryGetFailedFeed(key, out _))
            {
                return true;
            }

            return HasUntriedNewerAnswerForCurrent();
        }
    }

    /// <inheritdoc />
    public bool HasUntriedNewerAnswerForCurrent()
    {
        lock (_healthyStreams)
        {
            var current = _currentStreamIndex >= 0 && _currentStreamIndex < _healthyStreams.Count
                ? _healthyStreams[_currentStreamIndex]
                : null;
            return current is not null
                   && _identityKeys.TryGetValue(current, out var key)
                   && UntriedNewerAnswer(key) is not null;
        }
    }

    private bool AnySkippedRow()
    {
        if (_triedRows.Count == 0 && _failedFeeds.Count == 0 && _sweepUnhealthy.Count == 0)
        {
            return false;
        }

        foreach (var row in _healthyStreams)
        {
            if (IsRowSkipped(row))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>First unskipped index walking <paramref name="step"/> from current, never current itself; -1 when none.</summary>
    private int FindUntried(int step)
    {
        var count = _healthyStreams.Count;
        var start = _currentStreamIndex < 0 ? (step > 0 ? -1 : count) : _currentStreamIndex;
        for (var k = 1; k <= count; k++)
        {
            var i = ((start + (step * k)) % count + count) % count;
            if (i == _currentStreamIndex)
            {
                continue;
            }

            if (!IsRowSkipped(_healthyStreams[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private bool IsRowSkipped(EnrichedStream row)
        => _sweepUnhealthy.Contains(row)
           || (HasFailedMark(row) && !(ReferenceEquals(row, _viewerChosen) && IsSlowOnly(row)));

    /// <summary>The row's own mark says it was too slow, and no feed of it has failed.</summary>
    private bool IsSlowOnly(EnrichedStream row)
        => _triedRows.TryGetValue(row, out var mark)
           && mark.Reason == PlaybackPolicy.TooSlowReason
           && !HasFailedFeed(row);

    /// <summary>The row or its feed failed this cycle (a sweep verdict is not a failure).</summary>
    private bool HasFailedMark(EnrichedStream row)
    {
        if (_triedRows.TryGetValue(row, out var mark))
        {
            if (_clock() - mark.At < PlaybackPolicy.FailedInCycleTtl)
            {
                return true;
            }

            _triedRows.Remove(row);
        }

        return HasFailedFeed(row);
    }

    private bool HasFailedFeed(EnrichedStream row)
    {
        if (_failedFeeds.Count == 0)
        {
            return false;
        }

        if (_identityKeys.TryGetValue(row, out var key) && TryGetFailedFeed(key, out _))
        {
            return true;
        }

        var resolvedKey = BuildDedupKey(row);
        return resolvedKey.Length > 0 && TryGetFailedFeed(resolvedKey, out _);
    }

    /// <summary>The feed <paramref name="key"/> failed this cycle, directly or through a proven-mirror alias.</summary>
    private bool TryGetFailedFeed(string key, out string reason)
    {
        reason = string.Empty;
        if (key.Length == 0 || _failedFeeds.Count == 0)
        {
            return false;
        }

        if (IsLiveFailedFeed(key, out reason))
        {
            return true;
        }

        if (_mirrorKeyAliases.TryGetValue(key, out var target) && IsLiveFailedFeed(target, out reason))
        {
            return true;
        }

        foreach (var (alias, aliasTarget) in _mirrorKeyAliases)
        {
            if (string.Equals(aliasTarget, key, StringComparison.OrdinalIgnoreCase)
                && IsLiveFailedFeed(alias, out reason))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsLiveFailedFeed(string key, out string reason)
    {
        reason = string.Empty;
        if (!_failedFeeds.TryGetValue(key, out var mark))
        {
            return false;
        }

        if (_clock() - mark.At < PlaybackPolicy.FailedInCycleTtl)
        {
            reason = mark.Reason;
            return true;
        }

        _failedFeeds.Remove(key);
        return false;
    }

    public void Dispose()
    {
        if (connection is not null)
            connection.ExitChanged -= NoteDroppedStreamsChanged;
        _healthyStreamsSubject?.Dispose();
        _currentIndexSubject?.Dispose();
        _currentStreamSubject?.Dispose();
        _playingConfirmedSubject.Dispose();
    }
}
