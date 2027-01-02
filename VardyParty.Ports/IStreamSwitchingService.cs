using VardyParty.Kernel;

namespace VardyParty.Ports;

/// <summary>
/// Service that manages stream switching during video playback.
/// Provides a way to notify the video player about new healthy streams discovered during testing.
/// </summary>
/// <remarks>
/// Delivery contract for the four observables: notifications are delivered in the order the pool changed
/// (FIFO, each exactly once), never while the pool lock is held, and a subscriber may read the pool freely.
/// A mutating call returns only after its own notifications were delivered, either on the calling thread or
/// by another thread that was already delivering; hosts rely on this to bracket a change with a flag that the
/// subscriber reads (index-switch suppression). The wait for another thread's delivery is bounded (500 ms,
/// no lock held); after that a warning is logged and the call returns, so the guarantee is best effort
/// past the bound: delivery is still in order and exactly once but may follow the call, and consumers must
/// stay idempotent (for example the existing "already on this URL" guard). A subscriber that itself mutates
/// the pool has its notifications delivered after it returns, not recursively. A subscriber that throws is
/// logged and swallowed: it never surfaces in a caller (which may be delivering another thread's change) and
/// does not stop the remaining notifications.
/// </remarks>
public interface IStreamSwitchingService
{
    /// <summary>
    /// Observable stream of available healthy streams
    /// </summary>
    IObservable<IReadOnlyList<EnrichedStream>> HealthyStreamsUpdated { get; }

    /// <summary>
    /// Observable for current playback stream index. The current row's number can also move without
    /// a publication, when a channel is numbered ahead of it (Client#505).
    /// </summary>
    IObservable<int> CurrentStreamIndexChanged { get; }

    /// <summary>
    /// Observable that emits the currently selected EnrichedStream (or null) when it changes
    /// </summary>
    IObservable<EnrichedStream?> CurrentStreamChanged { get; }

    /// <summary>
    /// Observable that emits richer overlay info for native players (index/total/channel/bitrate)
    /// </summary>
    IObservable<PlayerOverlayInfo?> OverlayInfoChanged { get; }

    /// <summary>
    /// Initializes the service for a new playback session
    /// </summary>
    void Initialize(string league, string homeTeam, string awayTeam);

    /// <summary>The stream on screen is loading or stalling right now.</summary>
    void NotePlaybackStrain() { }

    /// <summary>The stream on screen is playing without stalls (rule 16).</summary>
    void NotePlaybackHealthy() { }

    /// <summary>
    /// Adds a newly discovered healthy stream
    /// </summary>
    void AddHealthyStream(EnrichedStream stream);

    /// <summary>
    /// Switches to the next available stream
    /// </summary>
    bool SwitchToNextStream();

    /// <summary>
    /// Switches to the previous available stream
    /// </summary>
    bool SwitchToPreviousStream();

    /// <summary>
    /// Switches to a specific stream by index
    /// </summary>
    bool SwitchToStream(int index);

    /// <summary>
    /// Switches to <paramref name="row"/> wherever it is now numbered; false when it is not in the pool.
    /// A search can add a channel ahead of it at any time (Client#505), so an index read earlier can
    /// name another row.
    /// </summary>
    bool SwitchToRow(EnrichedStream row);

    /// <summary>A row left the pool, or the exit changed: <see cref="TakeDroppedUnderEarlierExit"/> may now give rows.</summary>
    event Action? DroppedStreamsChanged;

    /// <summary>
    /// Client#493: the catalog rows dropped from the pool whose link was asked under an earlier exit, to be
    /// tested again. Each is given once per exit: one that stays out of the pool is given again at the next
    /// change. The marks that dropped it no longer count. Rows the pool holds again are left out.
    /// </summary>
    IReadOnlyList<Kernel.Stream> TakeDroppedUnderEarlierExit();

    /// <summary>
    /// Gets the current stream being played
    /// </summary>
    EnrichedStream? GetCurrentStream();

    /// <summary>
    /// Gets the next healthy stream without switching to it
    /// </summary>
    EnrichedStream? GetNextHealthyStream();

    /// <summary>
    /// True when the next SwitchToNextStream call would wrap to the first healthy stream.
    /// The pool order IS the channel numbering (docs/STREAM_PLAYBACK_RULES.md "Stable
    /// channel numbering"): append-only, gaps close on drop, never re-sorted.
    /// </summary>
    bool WouldWrapOnNext();


    /// <summary>
    /// Switches to a healthy stream matching catalog URL + optional chip name.
    /// </summary>
    bool SwitchToMatchingStream(string streamUrl, string? streamName);

    /// <summary>
    /// Gets all healthy streams discovered so far
    /// </summary>
    IReadOnlyList<EnrichedStream> GetHealthyStreams();

    /// <summary>
    /// Gets the current stream index (1-based for display). It can move while the same row stays
    /// current (Client#505).
    /// </summary>
    int GetCurrentStreamIndex();

    /// <summary>
    /// Completes the playback session and cleans up
    /// </summary>
    void Cleanup();

    /// <summary>
    /// Removes the current stream from the healthy list (used when playback fails). The row that
    /// took its number becomes current; past the last number that is channel 1. A row tried this cycle
    /// is passed over for the next untried one; with none untried no index is published.
    /// </summary>
    bool RemoveCurrentStream();

    /// <summary>
    /// Removes <paramref name="row"/>. When it is not the current row, the current row stays current
    /// and <see cref="CurrentStreamIndexChanged"/> is not published, so hosts attach nothing
    /// (Client#509). The current row is removed as by <see cref="RemoveCurrentStream"/>. False when
    /// the row is not in the pool.
    /// </summary>
    bool RemoveRow(EnrichedStream row);

    // ---- Tried-this-cycle marks (docs/STREAM_PLAYBACK_RULES.md "No loops") ----
    // A row that failed for a stream reason (including "No video (audio only)") is
    // skipped by Next/Previous/auto-advance for a short TTL. Rows keep their numbers;
    // marks never remove anything. Defaults keep other implementations unchanged.

    /// <summary>
    /// The current entry holds a newer, untried answer for its page and chip: removing it puts that
    /// answer on the same channel.
    /// </summary>
    bool HasUntriedNewerAnswerForCurrent() => false;

    /// <summary>
    /// The viewer pressed Next (or Previous): a channel left only for being too slow is one they
    /// can go to, though automatic switching still skips it. Call before moving.
    /// </summary>
    void NoteViewerNavigation(bool next) { }

    /// <summary>Whether <paramref name="row"/> is the channel left as too slow that the viewer's press is on.</summary>
    bool IsViewerChoice(EnrichedStream row) => false;

    /// <summary>Marks <paramref name="row"/> as tried-and-failed this cycle; when <paramref name="feedUrl"/> is set its feed (m3u8 identity) is marked failed too.</summary>
    void MarkTriedInCycle(EnrichedStream? row, string? feedUrl, string reason) { }

    /// <summary>
    /// A later local-service sweep's verdict for a pool row. An unhealthy row stays
    /// in the pool, so the picture already on screen keeps playing, but Next,
    /// Previous and auto-advance pass over it until a sweep finds it healthy again.
    /// </summary>
    void NoteSweepHealth(EnrichedStream? row, bool healthy) { }

    /// <summary>Clears the tried mark of <paramref name="row"/> and the failed mark of <paramref name="feedUrl"/>'s feed (it showed video).</summary>
    void ClearTriedInCycle(EnrichedStream? row, string? feedUrl) { }

    /// <summary>
    /// The player showed video on <paramref name="row"/>: the switch onto it really happened.
    /// A pool index change is only a request; a switch that fails and stays on the playing
    /// stream never reaches this (TV log 13 Nov 2026: three "switches" that never played).
    /// </summary>
    void ConfirmPlaying(EnrichedStream? row) { }

    /// <summary>
    /// Moves the index back onto <paramref name="row"/>, which the player already holds. It does not
    /// publish <see cref="CurrentStreamIndexChanged"/>, which hosts attach on: a publication made from
    /// inside a subscriber is delivered after the host has cleared its suppression. False when the
    /// row is not in the pool.
    /// </summary>
    bool ReturnIndexTo(EnrichedStream row);

    /// <summary>The pool row the player last showed video on; null when there is none or it has left the pool.</summary>
    EnrichedStream? RowOnScreen => null;

    /// <summary>Rows the player confirmed video on (<see cref="ConfirmPlaying"/>); null when not tracked.</summary>
    IObservable<EnrichedStream?>? PlayingConfirmed => null;

    /// <summary>True when <paramref name="row"/> is skipped this cycle (marked, a sweep found it not healthy, or its feed failed).</summary>
    bool IsSkippedInCycle(EnrichedStream? row) => false;

    /// <summary>
    /// Pool rows Next, Previous, or auto-advance can still open. A row a later
    /// sweep marked not healthy stays in the pool but is not counted.
    /// </summary>
    int CountSwitchable()
    {
        var count = 0;
        foreach (var row in GetHealthyStreams())
        {
            if (!IsSkippedInCycle(row))
                count++;
        }

        return count;
    }

    /// <summary>The reason <paramref name="feedUrl"/>'s feed failed this cycle, or null.</summary>
    string? FailedFeedReason(string? feedUrl) => null;

    /// <summary>
    /// True when Next has somewhere untried to go: another unskipped row. A duplicate or newer answer
    /// hidden behind the current row is not one: Next cannot reach it.
    /// </summary>
    bool HasUntriedOther() => true;

    /// <summary>
    /// True when something untried is left once the current row is removed: another unskipped row, or
    /// a duplicate or newer answer that takes the current row's number.
    /// </summary>
    bool HasUntriedAfterRemovingCurrent() => HasUntriedOther();

    /// <summary>The channel that is, or now stands for, <paramref name="row"/>; null when it has left the pool.</summary>
    EnrichedStream? ChannelOf(EnrichedStream row) => GetHealthyStreams().FirstOrDefault(held => ReferenceEquals(held, row));

    /// <summary>
    /// The VPN route LocalService calls go out under right now (<c>true</c> through the VPN,
    /// <c>false</c> direct), or <c>null</c> when this host has no route source. Hosts pass it to
    /// <see cref="PlaybackUrlReusePolicy.PlanSwitch"/> so a URL minted under the other route is
    /// not reused (it can be bound to the exit IP).
    /// </summary>
    bool? CurrentWantsVpn { get; }

    /// <summary>The exit this device's traffic leaves by now (<c>LocalServiceConnection.ExitGeneration</c>).</summary>
    int? CurrentExit { get; }

    // Next, Previous, auto-advance and GetUpcoming walk channel numbers in order
    // (docs/PROBE_SCHEDULING_RULES.md rule 11). Tiers do not change that order.

    /// <summary>
    /// Up to <paramref name="depth"/> rows Next would reach first, in channel order
    /// (with wrap), skipping the current row and rows skipped this cycle
    /// (<see cref="PlaybackUrlReusePolicy.UpcomingInSwitchOrder"/>).
    /// </summary>
    IReadOnlyList<EnrichedStream> GetUpcoming(int depth) =>
        PlaybackUrlReusePolicy.UpcomingInSwitchOrder(GetHealthyStreams(), GetCurrentStream(), depth, row => IsSkippedInCycle(row));
}
