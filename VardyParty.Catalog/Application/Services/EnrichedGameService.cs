using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;

namespace VardyParty.Catalog;

public class EnrichedGameService(
    IGamesCatalogApi api,
    IBbcFixturesService bbc,
    IGameMatcher matcher,
    IOptions<BbcFixturesSettings> bbcFixturesSettings,
    IOptions<GamesApiSettings> gamesApiSettings,
    ILogger<EnrichedGameService> logger,
    TimeSpan? initialEnrichmentValve = null,
    ChangeVersions? versions = null
) : IEnrichedGameService, IDisposable
{
    /// <summary>
    /// The FIRST board the UI sees must be the ENRICHED one: API games with
    /// BBC scores/minutes matched in. On the field TV the BBC parse outlasted
    /// the old 3s grace, so users saw an API-only board (games without
    /// scores) that then reshuffled when enrichment landed. Every API-driven
    /// publish is therefore held until the initial BBC fetch completes; this
    /// valve — measured FROM POLLING START — releases the un-enriched board
    /// as a fallback if BBC hangs (a dead fixtures endpoint must never hold
    /// the homepage hostage). An initial BBC FAILURE releases immediately.
    /// sized at 30s: long enough to cover a typical TV BBC multi-day parse
    /// burst without the old 10s leak of scoreless games that then reshuffled,
    /// short enough that a hung fixtures endpoint does not strand the board.
    /// Per-page HTTP still fails via CallTimeout and releases on exception;
    /// this only covers a stuck-without-throwing fetch.
    /// </summary>
    public static readonly TimeSpan InitialEnrichmentValve = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _initialValve = initialEnrichmentValve ?? InitialEnrichmentValve;
    private readonly int _apiTtl = gamesApiSettings.Value?.RefreshSchedule ?? 300;
    private readonly int _bbcTtl = bbcFixturesSettings.Value?.RefreshSchedule ?? 300;
    private readonly BehaviorSubject<string?> _errorSubject = new(null);
    private readonly Subject<Unit> _catalogUnauthorized = new();
    private readonly Dictionary<string, List<Game>> _latestApiGames = new();
    private readonly object _startLock = new();
    private readonly object _stateLock = new();
    private readonly object _publishLock = new();
    private readonly TodaysApiGames _todaysApiGames = new();
    private readonly LiveReadingGuard _liveReadings = new();
    private readonly BehaviorSubject<Dictionary<string, List<Game>>?> _subject = new(null);
    private Timer? _apiTimer;
    private Timer? _bbcTimer;
    private int _apiFetchInFlight;
    private long _apiFetchesStarted;
    private long _apiFetchApplied; // guarded by _publishLock
    private int _bbcFetchInFlight;
    private long _bbcFetchesStarted;
    private long _bbcFetchApplied; // guarded by _stateLock
    private bool _hasFetchedApi;
    private bool _initialBbcCompleted;
    private bool _initialApiPublishHeld;
    private bool _initialValveExpired;
    private List<BbcFixture> _latestBbcFixtures = new();
    private bool _timersStarted;

    public void Dispose()
    {
        _apiTimer?.Dispose();
        _bbcTimer?.Dispose();
        _subject?.Dispose();
        _errorSubject?.Dispose();
        _catalogUnauthorized.Dispose();
    }

    public IObservable<Dictionary<string, List<Game>>?> GamesStream => _subject.AsObservable();
    public IObservable<string?> ErrorStream => _errorSubject.AsObservable();
    public IObservable<Unit> CatalogUnauthorized => _catalogUnauthorized.AsObservable();

    public Dictionary<string, List<Game>>? GetLatestGames() => _subject.Value;

    public IReadOnlyList<Game> GetFinishedTodayGames() => _todaysApiGames.FinishedWithScore(DateTime.UtcNow);

    public void StartBackgroundPolling()
    {
        Task.Run(async () =>
        {
            try
            {
                lock (_startLock)
                {
                    if (_timersStarted)
                    {
                        // Sign-in after a dead session resubscribes while the
                        // timers are already running. Fetch now so the board
                        // does not wait out the API TTL.
                        _ = FetchApiGames();
                        return;
                    }

                    logger.LogInformation("[Enriched] Starting background pollers. API TTL={Api}s, BBC TTL={Bbc}s",
                        _apiTtl, _bbcTtl);

                    // Initial fetch immediately
                    _ = FetchApiGames();
                    _ = FetchBbcFixtures();

                    _apiTimer = new Timer(_ => _ = FetchApiGames(), null, _apiTtl * 1000, _apiTtl * 1000);
                    _bbcTimer = new Timer(_ => _ = FetchBbcFixtures(), null, _bbcTtl * 1000, _bbcTtl * 1000);

                    _timersStarted = true;
                    ScheduleInitialEnrichmentValve();
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[Enriched] Failed to start background polling");
            }
        });
    }

    public Task FetchNowAsync()
    {
        lock (_startLock)
        {
            if (!_timersStarted) return Task.CompletedTask;
        }

        return Task.Run(() => FetchApiGames(atOnce: true));
    }

    public void RefreshOnReturn()
    {
        lock (_startLock)
        {
            if (!_timersStarted) return;
        }

        // Off the caller's (UI) thread: a head calls this from its foreground callback.
        _ = Task.Run(async () =>
        {
            // A fetch failure recorded while the app was away is not news on return; the fetch below says it again if so.
            lock (_publishLock)
            {
                if (_errorSubject.Value is GamesServiceBanner.Unreachable or GamesServiceBanner.BadAnswer)
                    _errorSubject.OnNext(null);
            }

            _ = FetchBbcFixtures(atOnce: true);
            await FetchApiGames(atOnce: true);
        });
    }

    private async Task FetchApiGames(bool atOnce = false)
    {
        // An earlier fetch may wait a long time for an answer, or predate an announced change; a fetch wanted
        // at once (a return to the app, Client#455) does not queue behind it.
        if (atOnce)
        {
            Interlocked.Increment(ref _apiFetchInFlight);
        }
        else if (Interlocked.CompareExchange(ref _apiFetchInFlight, 1, 0) != 0)
        {
            logger.LogInformation("[Enriched] Skipping API poll; previous fetch still in progress");
            return;
        }

        var fetch = Interlocked.Increment(ref _apiFetchesStarted);
        try
        {
            try
            {
                logger.LogInformation("[Enriched] Polling API games...");
                var games = await api.GetAllGamesAsync(true);

                lock (_publishLock)
                {
                    // An answer older than one already shown is dropped.
                    if (fetch < _apiFetchApplied) return;
                    _apiFetchApplied = fetch;

                    // Clear any previous error on successful fetch
                    _errorSubject.OnNext(null);

                    lock (_stateLock)
                    {
                        _latestApiGames.Clear();
                        foreach (var kvp in games) _latestApiGames[kvp.Key] = kvp.Value;
                        _hasFetchedApi = true;
                    }

                    if (games is GamesCatalogAnswer answer) versions?.Report(answer.Versions);
                }

                RunMatching(fromApiFetch: true);
            }
            catch (Exception ex) when (fetch < Interlocked.Read(ref _apiFetchesStarted))
            {
                // A newer fetch is under way or done, and reports for itself.
                logger.LogInformation(ex, "[Enriched] An earlier games fetch failed after a newer one started");
            }
            catch (ApiUnauthorizedException ex)
            {
                // Keep the last good board. An empty publish is what the homepage
                // renders as "no games", which is how an expired session presented
                // after the process had stayed alive overnight.
                logger.LogWarning(ex, "[Enriched] Catalog unauthorized; leaving the current board in place");
                // Same lock as _subject.OnNext: a Subject has no cross-thread guarantee,
                // and the timer plus "timers already started, fetch now" used to overlap.
                lock (_publishLock)
                {
                    _catalogUnauthorized.OnNext(Unit.Default);
                }
            }
            catch (ApiForbiddenException ex)
            {
                logger.LogWarning(ex, "[Enriched] Catalog forbidden; leaving the current board in place");
                lock (_publishLock)
                {
                    _errorSubject.OnNext("This account does not have permission to view matches.");
                }
            }
            catch (ApiSystemDownException ex)
            {
                logger.LogError(ex, "[Enriched] API system is down");
                lock (_publishLock)
                {
                    _errorSubject.OnNext("The system is down right now. Try again later");
                }
            }
            catch (ApiBadAnswerException ex)
            {
                logger.LogWarning(ex, "[Enriched] No usable games answer; leaving the current board in place");
                lock (_publishLock)
                {
                    _errorSubject.OnNext(GamesServiceBanner.BadAnswer);
                }
            }
            catch (Exception ex) when (NetworkFailure.IsUnreachable(ex))
            {
                // Nothing answered (connect/socket failure, timeout, or a
                // blocked VPN route). Same rule as unauthorized/forbidden:
                // keep the last good board, never publish an empty one, and
                // say so. The next successful fetch clears the banner.
                logger.LogWarning(ex, "[Enriched] Games API unreachable; leaving the current board in place");
                lock (_publishLock)
                {
                    _errorSubject.OnNext(GamesServiceBanner.Unreachable);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[Enriched] Background API fetch failed");
            }
        }
        finally
        {
            Interlocked.Decrement(ref _apiFetchInFlight);
        }
    }

    private async Task FetchBbcFixtures(bool atOnce = false)
    {
        // As for the games: a return to the app does not queue behind an earlier, unanswered fetch (Client#461).
        if (atOnce)
        {
            Interlocked.Increment(ref _bbcFetchInFlight);
        }
        else if (Interlocked.CompareExchange(ref _bbcFetchInFlight, 1, 0) != 0)
        {
            logger.LogInformation("[Enriched] Skipping BBC poll; previous fetch still in progress");
            return;
        }

        var fetch = Interlocked.Increment(ref _bbcFetchesStarted);
        var fetched = false;
        try
        {
            logger.LogInformation("[Enriched] Polling BBC fixtures...");
            var fixtures = await bbc.GetRollingWindowFixturesAsync();
            lock (_stateLock)
            {
                // An answer older than one already applied is dropped before the live-reading guard sees it.
                if (fetch < _bbcFetchApplied) return;
                _bbcFetchApplied = fetch;
                _latestBbcFixtures = _liveReadings.Apply(fixtures);
            }

            fetched = true;
        }
        catch (BbcFixturesUnavailableException ex)
        {
            // An outage (no live exit and BBC refusing this address, or no network), not a bug: keep the cached
            // fixtures, say so once per poll, and skip the stack.
            logger.LogWarning("[Enriched] Background BBC fetch failed: {Reason}; keeping the cached fixtures", ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Enriched] Background BBC fetch failed");
        }
        finally
        {
            var publish = false;
            lock (_stateLock)
            {
                // Nothing to report from an earlier fetch with no answer to use once a newer one has started:
                // the newer one reports for itself.
                if (fetched || fetch == Interlocked.Read(ref _bbcFetchesStarted))
                {
                    var wasInitial = !_initialBbcCompleted;
                    _initialBbcCompleted = true;

                    // Publish on success (new fixtures), or — when the very first
                    // BBC fetch failed — to release an initial API board whose
                    // publish was held for enrichment (the failure valve: a down
                    // fixtures endpoint releases the API-only board immediately).
                    publish = fetched || (wasInitial && _initialApiPublishHeld);
                }
            }

            if (publish) RunMatching(fromApiFetch: false);
            Interlocked.Decrement(ref _bbcFetchInFlight);
        }
    }

    private void RunMatching(bool fromApiFetch)
    {
        Dictionary<string, List<Game>> apiCopy;
        List<BbcFixture> bbcCopy;

        lock (_stateLock)
        {
            if (!_hasFetchedApi) return;

            // Enriched-first initial publish: the first board the UI sees must
            // have BBC enrichment matched in (user decision — an API-only
            // board rendered games without scores that then reshuffled when
            // enrichment landed; it also caused WinUI's 0x800710DD double
            // full-board reset mid-first-materialization). EVERY API-driven
            // publish is held while the initial BBC fetch is still in flight;
            // the initial BBC completion (success OR failure) publishes the
            // single initial board, and the enrichment valve (armed at
            // polling start) releases the un-enriched board if BBC hangs.
            // Steady state is unaffected: once the initial BBC fetch has
            // completed or the valve has expired, publishes are immediate.
            if (fromApiFetch && !_initialBbcCompleted && !_initialValveExpired)
            {
                _initialApiPublishHeld = true;
                logger.LogInformation(
                    "[Enriched] Holding initial publish for BBC enrichment (valve {Valve}s from polling start)",
                    _initialValve.TotalSeconds);
                return;
            }

            // manual deep copy of structure (lists are refs but we replace them in fetch)
            // Actually, Game objects are refs. 
            // Matcher modifies Game objects in-place. 
            // We should ideally clone key structure.
            apiCopy = _latestApiGames.ToDictionary(k => k.Key, v => v.Value.ToList());
            bbcCopy = _latestBbcFixtures.ToList();
        }

        // Serialize match+publish: the API and BBC pollers run concurrently, and
        // an unserialized _subject.OnNext lets GamesStream emit from two threads
        // at once (observers like HomeViewModel.Rebuild are not written for
        // that). BehaviorSubject also makes no cross-thread OnNext guarantees.
        lock (_publishLock)
        {
            try
            {
                var flatGames = apiCopy.Values.SelectMany(x => x).ToList();
                // Games the API listed earlier today but has since dropped stay in the
                // Finished ticker; keep enriching them so a late full time gets its score.
                var dropped = _todaysApiGames.Observe(flatGames, DateTime.UtcNow);
                var toEnrich = dropped.Count == 0 ? flatGames : flatGames.Concat(dropped).ToList();
                if (toEnrich.Count > 0) matcher.EnrichGames(toEnrich, bbcCopy, "(background)");

                // Push raw enriched API data update (do not mutate structure here)
                _subject.OnNext(apiCopy);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[Enriched] Matching failed");
            }
        }
    }

    /// <summary>
    /// Armed once at polling start: if the initial BBC fetch still hasn't
    /// completed after <see cref="InitialEnrichmentValve"/>, release the held
    /// API-only board so the homepage never sits on the loading screen behind
    /// a hung fixtures endpoint. Harmless if BBC completes concurrently
    /// (publishes are serialized; the board content is consistent either way).
    /// </summary>
    private void ScheduleInitialEnrichmentValve()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_initialValve);

                bool release;
                lock (_stateLock)
                {
                    _initialValveExpired = true;
                    release = !_initialBbcCompleted && _hasFetchedApi;
                }

                if (release)
                {
                    logger.LogWarning(
                        "[Enriched] Initial BBC fetch still pending after {Valve}s; releasing the API-only board",
                        _initialValve.TotalSeconds);
                    RunMatching(fromApiFetch: false);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[Enriched] Initial enrichment valve failed");
            }
        });
    }
}