namespace VardyParty.Streaming;

/// <summary>
/// Lets the resolver see what the running <c>/mp</c> harvest already holds, so the MP
/// lane only starts a row that will answer without waiting on LocalService (rule 7),
/// chips that need nothing more from LocalService can be probed during the
/// post-first-play priority window (rule 11), and a cancelled run lets go of its
/// harvest (docs/PROBE_SCHEDULING_RULES.md). Kept apart from
/// <see cref="ILocalLanPlayService"/> so mocks of that interface are unaffected.
/// </summary>
public interface IV2HarvestProbe
{
    /// <summary>Whether resolving <paramref name="chip"/> on <paramref name="pageUrl"/> would answer from the harvest now, without a <c>POST /mp</c>.</summary>
    bool IsV2ChipReady(string pageUrl, string? chip);

    /// <summary>
    /// Whether an MP row for <paramref name="pageUrl"/> / <paramref name="chip"/> may take
    /// the MP lane now. False while a harvest runs and the row would only wait on it:
    /// a chip that harvest has not answered yet, or any row of a different page (which
    /// would queue behind LocalService's single <c>/mp</c>).
    /// </summary>
    bool CanStartMp(string pageUrl, string? chip);

    /// <summary>
    /// A resolver run wants <paramref name="pageUrl"/> until the returned handle is
    /// disposed. When the last caller or run that wanted the running harvest's page
    /// goes away cancelled (<paramref name="runToken"/>), that harvest is cancelled so
    /// LocalService's single <c>/mp</c> is free for the next page.
    /// </summary>
    IDisposable WantV2Page(string pageUrl, CancellationToken runToken);

    /// <summary>Completes when the harvest changes (a chip event, a deadline, its end) or a new harvest starts.</summary>
    Task WaitForV2HarvestChangeAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Rule 7 early-chip retry (Jon, 13 Nov 2026): <paramref name="chip"/> on
    /// <paramref name="pageUrl"/> was handed over early (no backup yet) and failed its health
    /// check. True when the running harvest schedules its one retry (after the configured
    /// <c>EarlyChipRetryDelaySeconds</c>, 10s by default): the resolver re-queues the row
    /// instead of yielding it dead. False when the verdict stands.
    /// </summary>
    bool RetryEarlyV2Chip(string pageUrl, string? chip) => false;

    /// <summary>
    /// How the harvest last handed <paramref name="chip"/> over (see
    /// <see cref="V2HarvestSession.HandoverOf"/>), for the <c>[probe-timing]</c> log. Null when unknown.
    /// </summary>
    string? V2ChipHandover(string pageUrl, string? chip) => null;

    /// <summary>
    /// When a harvest for <paramref name="pageUrl"/> is still running with nothing listed (the seed
    /// gave up waiting, the request is still open): completes once LocalService answers (a chip
    /// list, a chip or the end of the harvest, which the Client caps at its own harvest timeout).
    /// Null when nothing is pending.
    /// </summary>
    Task? PendingV2Answer(string pageUrl) => null;

    /// <summary>What LocalService last said the running harvest is doing.</summary>
    V2PendingPhase CurrentV2Phase() => V2PendingPhase.Unknown;

    /// <summary>Calls <paramref name="changed"/> when <see cref="CurrentV2Phase"/> changes, until disposed.</summary>
    IDisposable? WatchV2Phase(Action changed) => null;

    /// <summary>
    /// Chip labels the running harvest has listed for <paramref name="pageUrl"/>.
    /// Used to fan out rows when chips arrive after the seed was already deferred.
    /// </summary>
    IReadOnlyList<string> ListedV2Chips(string pageUrl) => [];
}
