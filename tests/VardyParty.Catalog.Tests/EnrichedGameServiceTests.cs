using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Net.Http;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using VardyParty.Kernel;
using Xunit;
using VardyParty.Catalog;
using VardyParty.TestSupport;

namespace VardyParty.Catalog.Tests;

/// <summary>
/// The enriched-first initial publish contract: the FIRST board the UI sees
/// has BBC enrichment matched in. API-driven publishes are held while the
/// initial BBC fetch is in flight; an initial BBC failure releases the
/// API-only board immediately, and the enrichment valve (measured from
/// polling start) releases it if BBC hangs. Steady state publishes
/// immediately once the initial BBC fetch has completed.
/// </summary>
public class EnrichedGameServiceTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task RefreshAsync_MergesApiAndBbc()
    {
        // Arrange
        var api = _fixture.GetMock<IGamesCatalogApi>();
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.Start, DateTime.UtcNow)
            .Create();
        const string league = "League Alpha";

        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(new Dictionary<string, List<Game>> { [league] = [game] });
        bbc.Setup(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var svc = CreateService(api, bbc);

        var emissions = new ConcurrentQueue<Dictionary<string, List<Game>>>();
        Exception? streamError = null;
        var subscription = svc.GamesStream.Subscribe(
            g => { if (g != null && g.Count > 0) emissions.Enqueue(g); },
            ex => streamError = ex
        );

        try
        {
            // Act
            svc.StartBackgroundPolling();

            for (int i = 0; i < 50 && emissions.Count == 0; i++)
            {
                await Task.Delay(100);
            }

            if (streamError != null)
                throw new Exception($"Stream error: {streamError.Message}", streamError);

            // Assert
            Assert.NotEmpty(emissions);
            var result = emissions.First();

            Assert.NotEmpty(result);
            Assert.True(result.ContainsKey(league), $"Expected '{league}' key but got: {string.Join(", ", result.Keys)}");
            Assert.Single(result[league]);
        }
        finally
        {
            subscription?.Dispose();
            svc?.Dispose();
        }
    }

    [Fact]
    public async Task ALaterPollThatReturnsAnOlderPage_DoesNotTakeTheMatchBack()
    {
        // Arrange: the real matcher and both pollers; the second BBC answer is an older copy of the page.
        var api = _fixture.GetMock<IGamesCatalogApi>();
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        var kickOff = DateTime.UtcNow.AddMinutes(-30);
        const string league = "League Alpha";
        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(() => new Dictionary<string, List<Game>>
            {
                [league] =
                [
                    _fixture.Build<Game>().OmitAutoProperties()
                        .With(g => g.Home, "North Athletic")
                        .With(g => g.Away, "South Wanderers")
                        .With(g => g.Start, kickOff)
                        .With(g => g.League, league)
                        .Create(),
                ],
            });
        BbcFixture Reading(int minute, int away) => _fixture.Create<BbcFixture>() with
        {
            Home = "North Athletic",
            Away = "South Wanderers",
            KickoffUtc = kickOff,
            Status = "",
            IsFinished = false,
            IsInProgress = true,
            IsHalfTime = false,
            Minute = minute,
            HomeScore = 0,
            AwayScore = away,
            League = league,
            HasProgress = true,
            PenaltyWinner = "",
            PenaltyWinnerGoals = null,
            PenaltyLoserGoals = null,
            PenaltyHomeScore = null,
            PenaltyAwayScore = null,
        };
        var olderPageServed = 0;
        bbc.SetupSequence(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([Reading(28, 1)])
            .Returns(() =>
            {
                Interlocked.Increment(ref olderPageServed);
                return Task.FromResult(new List<BbcFixture> { Reading(25, 0) });
            });

        using var svc = CreateService(api, bbc, bbcRefreshSeconds: 1);
        var shown = new ConcurrentQueue<(int? Minute, int? AwayScore, bool AfterOlderPage)>();
        using var subscription = svc.GamesStream.Subscribe(board =>
        {
            if (board is { Count: > 0 })
            {
                var game = board[league][0];
                shown.Enqueue((game.Minute, game.AwayScore, Volatile.Read(ref olderPageServed) > 0));
            }
        });

        // Act
        svc.StartBackgroundPolling();
        for (var i = 0; i < 100 && !shown.Any(s => s.AfterOlderPage); i++)
        {
            await Task.Delay(100);
        }

        // Assert
        Assert.Contains(shown, s => s.AfterOlderPage);
        Assert.All(shown, s => Assert.Equal((28, 1), (s.Minute, s.AwayScore)));
    }

    [Fact]
    public async Task RefreshAsync_HandlesExceptionsGracefully()
    {
        // Arrange
        var api = _fixture.GetMock<IGamesCatalogApi>();
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>())).ThrowsAsync(_fixture.Create<Exception>());

        var svc = CreateService(api, bbc);

        Dictionary<string, List<Game>>? current = null;
        svc.GamesStream.Subscribe(g => current = g);

        // Act
        await Task.Delay(500);

        // Assert
        Assert.Null(current);
    }

    [Fact]
    public async Task StartBackgroundPolling_HoldsInitialPublishUntilBbcCompletes_SingleEnrichedBoard()
    {
        // Arrange: API answers immediately, BBC is held — the startup burst
        // must reach the UI as ONE initial ENRICHED board (published when BBC
        // completes), never an API-only board followed by a full reset.
        var api = _fixture.GetMock<IGamesCatalogApi>();
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "North Athletic")
            .With(g => g.Away, "South Wanderers")
            .With(g => g.Start, DateTime.UtcNow)
            .Create();
        const string league = "League Beta";
        var bbcHold = new TaskCompletionSource<List<BbcFixture>>(TaskCreationOptions.RunContinuationsAsynchronously);

        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(new Dictionary<string, List<Game>> { [league] = [game] });
        bbc.Setup(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .Returns(bbcHold.Task);

        var svc = CreateService(api, bbc);

        var emissions = new ConcurrentQueue<Dictionary<string, List<Game>>>();
        var subscription = svc.GamesStream.Subscribe(g =>
        {
            if (g != null && g.Count > 0)
                emissions.Enqueue(g);
        });

        try
        {
            // Act
            svc.StartBackgroundPolling();

            // While the initial BBC fetch is in flight (and within the valve),
            // the API-first publish is held: nothing emits.
            await Task.Delay(1000);
            Assert.Empty(emissions);

            bbcHold.TrySetResult([]);

            for (var i = 0; i < 50 && emissions.Count == 0; i++)
            {
                await Task.Delay(100);
            }

            await Task.Delay(300); // settle: catch any spurious second publish

            // Assert: exactly one initial board.
            var emission = Assert.Single(emissions);
            Assert.True(emission.ContainsKey(league));
            Assert.Single(emission[league]);
        }
        finally
        {
            bbcHold.TrySetResult([]);
            subscription.Dispose();
            svc.Dispose();
        }
    }

    [Fact]
    public async Task StartBackgroundPolling_RepeatedApiPollsBeforeBbc_AreAllHeld()
    {
        // Arrange: a 1s API refresh delivers several boards before BBC
        // completes — the old one-shot skip leaked the second API poll as an
        // un-enriched publish; the new contract holds EVERY API publish until
        // the initial BBC fetch lands.
        var api = _fixture.GetMock<IGamesCatalogApi>();
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Harbour FC")
            .With(g => g.Away, "Valley SC")
            .With(g => g.Start, DateTime.UtcNow)
            .Create();
        const string league = "Cup Delta";
        var bbcHold = new TaskCompletionSource<List<BbcFixture>>(TaskCreationOptions.RunContinuationsAsynchronously);

        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(new Dictionary<string, List<Game>> { [league] = [game] });
        bbc.Setup(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .Returns(bbcHold.Task);

        var svc = CreateService(api, bbc, apiRefreshSeconds: 1);

        var emissions = new ConcurrentQueue<Dictionary<string, List<Game>>>();
        var subscription = svc.GamesStream.Subscribe(g =>
        {
            if (g != null && g.Count > 0)
                emissions.Enqueue(g);
        });

        try
        {
            // Act: let at least two API polls complete while BBC is in flight.
            svc.StartBackgroundPolling();
            // Wait for the THIRD API poll: the loop is sequential, so a third call means the second poll's result has been
            // handled (published or held) and the emptiness assertion below can catch a leak from it.
            for (var i = 0; i < 300 && System.Linq.Enumerable.Count(api.Invocations, inv => inv.Method.Name == nameof(IGamesCatalogApi.GetAllGamesAsync)) < 3; i++)
            {
                await Task.Delay(100);
            }

            // Assert: every API publish was held; releasing BBC publishes one
            // enriched board.
            Assert.Empty(emissions);
            api.Verify(x => x.GetAllGamesAsync(It.IsAny<bool>()), Times.AtLeast(2));

            bbcHold.TrySetResult([]);
            for (var i = 0; i < 50 && emissions.Count == 0; i++)
            {
                await Task.Delay(100);
            }

            await Task.Delay(300);
            Assert.Single(emissions);
        }
        finally
        {
            bbcHold.TrySetResult([]);
            subscription.Dispose();
            svc.Dispose();
        }
    }

    [Fact]
    public async Task StartBackgroundPolling_InitialBbcFailure_ReleasesHeldApiBoard()
    {
        // Arrange: the very first BBC fetch fails after the API board was
        // held — the failure must release the API-only board immediately (the
        // homepage must not wait out the valve because fixtures are down).
        var api = _fixture.GetMock<IGamesCatalogApi>();
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "East Rovers")
            .With(g => g.Away, "West Wanderers")
            .With(g => g.Start, DateTime.UtcNow)
            .Create();
        const string league = "League Gamma";
        var bbcHold = new TaskCompletionSource<List<BbcFixture>>(TaskCreationOptions.RunContinuationsAsynchronously);

        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(new Dictionary<string, List<Game>> { [league] = [game] });
        bbc.Setup(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .Returns(bbcHold.Task);

        var svc = CreateService(api, bbc);

        var emissions = new ConcurrentQueue<Dictionary<string, List<Game>>>();
        var subscription = svc.GamesStream.Subscribe(g =>
        {
            if (g != null && g.Count > 0)
                emissions.Enqueue(g);
        });

        try
        {
            // Act: let the API board get held, then fail the BBC fetch.
            svc.StartBackgroundPolling();
            await Task.Delay(500);
            bbcHold.TrySetException(new Exception("BBC fixtures down"));

            for (var i = 0; i < 50 && emissions.Count == 0; i++)
            {
                await Task.Delay(100);
            }

            // Assert
            Assert.NotEmpty(emissions);
            Assert.True(emissions.First().ContainsKey(league));
            Assert.Single(emissions.First()[league]);
        }
        finally
        {
            bbcHold.TrySetException(new Exception("BBC fixtures down"));
            subscription.Dispose();
            svc.Dispose();
        }
    }

    [Fact]
    public async Task StartBackgroundPolling_BbcNeverCompletes_ValveReleasesApiBoard()
    {
        // Arrange: a BBC fetch that hangs forever (no success, no failure)
        // must not hold the homepage hostage — the enrichment valve (armed at
        // polling start; shortened here to keep the test fast) releases the
        // un-enriched API board.
        var api = _fixture.GetMock<IGamesCatalogApi>();
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Old Town")
            .With(g => g.Away, "New Town")
            .With(g => g.Start, DateTime.UtcNow)
            .Create();
        const string league = "League Delta";
        var valve = TimeSpan.FromSeconds(2);
        var bbcHold = new TaskCompletionSource<List<BbcFixture>>(TaskCreationOptions.RunContinuationsAsynchronously);

        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(new Dictionary<string, List<Game>> { [league] = [game] });
        bbc.Setup(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .Returns(bbcHold.Task);

        var svc = CreateService(api, bbc, valve: valve);

        var emissions = new ConcurrentQueue<Dictionary<string, List<Game>>>();
        var subscription = svc.GamesStream.Subscribe(g =>
        {
            if (g != null && g.Count > 0)
                emissions.Enqueue(g);
        });

        try
        {
            // Act: never complete BBC; wait past the valve.
            svc.StartBackgroundPolling();

            var deadline = valve + TimeSpan.FromSeconds(5);
            for (var waited = TimeSpan.Zero; waited < deadline && emissions.Count == 0; waited += TimeSpan.FromMilliseconds(100))
            {
                await Task.Delay(100);
            }

            // Assert
            Assert.NotEmpty(emissions);
            Assert.True(emissions.First().ContainsKey(league));
            Assert.Single(emissions.First()[league]);
        }
        finally
        {
            bbcHold.TrySetResult([]);
            subscription.Dispose();
            svc.Dispose();
        }
    }

    [Fact]
    public async Task StartBackgroundPolling_UnauthorizedCatalog_DoesNotPublishEmptyBoard()
    {
        // Arrange
        var api = _fixture.GetMock<IGamesCatalogApi>();
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .ThrowsAsync(new ApiUnauthorizedException("no token"));
        bbc.Setup(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var svc = CreateService(api, bbc);
        var boards = new ConcurrentQueue<Dictionary<string, List<Game>>?>();
        var unauthorized = 0;
        using var gamesSub = svc.GamesStream.Subscribe(boards.Enqueue);
        using var authSub = svc.CatalogUnauthorized.Subscribe(_ => Interlocked.Increment(ref unauthorized));

        try
        {
            // Act
            svc.StartBackgroundPolling();

            for (var i = 0; i < 50 && unauthorized == 0; i++)
                await Task.Delay(100);

            // Assert
            Assert.True(unauthorized > 0);
            Assert.All(boards, board => Assert.True(board == null || GameCount(board) > 0));
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public async Task StartBackgroundPolling_OverlappingUnauthorizedPolls_SignalsOnceWithoutThrowing()
    {
        // Arrange
        var api = _fixture.GetMock<IGamesCatalogApi>();
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .Returns(async () =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                await release.Task;
                throw new ApiUnauthorizedException("no token");
            });
        bbc.Setup(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var logger = new SkippingPollLogger();
        var svc = CreateService(api, bbc, logger: logger);
        var unauthorized = 0;
        Exception? observerError = null;
        using var authSub = svc.CatalogUnauthorized.Subscribe(
            _ => Interlocked.Increment(ref unauthorized),
            ex => observerError = ex);

        try
        {
            // Act
            svc.StartBackgroundPolling();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            svc.StartBackgroundPolling();
            await logger.Skipped.Task.WaitAsync(TimeSpan.FromSeconds(5));
            release.TrySetResult();

            for (var i = 0; i < 50 && Volatile.Read(ref unauthorized) == 0; i++)
                await Task.Delay(50);

            // Assert
            Assert.Null(observerError);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Equal(1, Volatile.Read(ref unauthorized));
        }
        finally
        {
            release.TrySetResult();
            svc.Dispose();
        }
    }

    [Fact]
    public async Task StartBackgroundPolling_ForbiddenCatalog_PublishesPermissionErrorAndKeepsBoard()
    {
        // Arrange
        var api = _fixture.GetMock<IGamesCatalogApi>();
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .ThrowsAsync(new ApiForbiddenException("missing role"));
        bbc.Setup(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var svc = CreateService(api, bbc);
        var boards = new ConcurrentQueue<Dictionary<string, List<Game>>?>();
        var errors = new ConcurrentQueue<string?>();
        using var gamesSub = svc.GamesStream.Subscribe(boards.Enqueue);
        using var errorSub = svc.ErrorStream.Subscribe(errors.Enqueue);

        try
        {
            // Act
            svc.StartBackgroundPolling();

            for (var i = 0; i < 50 && !errors.Any(static e => e != null); i++)
                await Task.Delay(100);

            // Assert
            Assert.Contains(errors, static e => e != null && e.Contains("permission", StringComparison.OrdinalIgnoreCase));
            Assert.All(boards, board => Assert.True(board == null || GameCount(board) > 0));
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public async Task StartBackgroundPolling_NetworkFailure_PublishesUnreachableBannerAndNoBoard()
    {
        // Arrange: with VPN on and no reachable exit the fail-closed dialer
        // throws an IOException; ordinary connectivity loss looks the same.
        var api = _fixture.GetMock<IGamesCatalogApi>();
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .ThrowsAsync(new IOException("VPN tunnel is not connected."));
        bbc.Setup(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var svc = CreateService(api, bbc);
        var boards = new ConcurrentQueue<Dictionary<string, List<Game>>?>();
        var errors = new ConcurrentQueue<string?>();
        using var gamesSub = svc.GamesStream.Subscribe(boards.Enqueue);
        using var errorSub = svc.ErrorStream.Subscribe(errors.Enqueue);

        try
        {
            // Act
            svc.StartBackgroundPolling();

            for (var i = 0; i < 50 && !errors.Any(static e => e != null); i++)
                await Task.Delay(100);

            // Assert
            Assert.Contains(GamesServiceBanner.Unreachable, errors);
            Assert.All(boards, Assert.Null);
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public async Task StartBackgroundPolling_NetworkFailureAfterABoard_KeepsTheBoardAndClearsTheBannerOnSuccess()
    {
        // Arrange: good board, then the service becomes unreachable, then it recovers.
        var api = _fixture.GetMock<IGamesCatalogApi>();
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.Start, DateTime.UtcNow)
            .Create();
        var board = new Dictionary<string, List<Game>> { ["League Alpha"] = [game] };
        api.SetupSequence(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(board)
            .ThrowsAsync(new HttpRequestException("connection failed"))
            .ReturnsAsync(board);
        bbc.Setup(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var svc = CreateService(api, bbc, apiRefreshSeconds: 1);
        var boards = new ConcurrentQueue<Dictionary<string, List<Game>>?>();
        var errors = new ConcurrentQueue<string?>();
        using var gamesSub = svc.GamesStream.Subscribe(boards.Enqueue);
        using var errorSub = svc.ErrorStream.Subscribe(errors.Enqueue);

        try
        {
            // Act
            svc.StartBackgroundPolling();

            for (var i = 0; i < 150 && !HasClearedAfterBanner(errors.ToList()); i++)
                await Task.Delay(100);

            // Assert
            Assert.True(HasClearedAfterBanner(errors.ToList()), "banner must clear on the next successful fetch");
            Assert.All(boards, b => Assert.True(b == null || GameCount(b) > 0));
            Assert.Contains(boards, static b => b != null);
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public async Task StartBackgroundPolling_WhenALaterBbcFetchFails_KeepsEnrichingFromTheCachedFixtures()
    {
        // Arrange: the first BBC fetch lands a finished score, every later one fails (no live exit, BBC unreachable).
        // Each API poll returns a brand-new game, so a score can only come from the cached fixtures.
        // Everything is signal-driven: the API timer never fires (long TTL) and a re-subscribe triggers the one API poll.
        var api = _fixture.GetMock<IGamesCatalogApi>();
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        var kickoff = DateTime.UtcNow.AddHours(-2);
        var fixture = _fixture.Create<BbcFixture>() with
        {
            Home = "Home United",
            Away = "Away City",
            KickoffUtc = kickoff,
            HomeScore = 2,
            AwayScore = 1,
            IsFinished = true,
            IsInProgress = false,
            IsHalfTime = false,
            Minute = null,
        };
        var bbcCalls = 0;
        bbc.Setup(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .Returns(() => Interlocked.Increment(ref bbcCalls) == 1
                ? Task.FromResult(new List<BbcFixture> { fixture })
                : Task.FromException<List<BbcFixture>>(new BbcFixturesUnavailableException(2)));
        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(() => new Dictionary<string, List<Game>>
            {
                ["League Alpha"] =
                [
                    _fixture.Build<Game>()
                        .With(g => g.Home, "Home United")
                        .With(g => g.Away, "Away City")
                        .With(g => g.Start, kickoff)
                        .Without(g => g.HomeScore)
                        .Without(g => g.AwayScore)
                        .Create()
                ],
            });

        var logger = new BbcFailureLogger();
        var svc = CreateService(api, bbc, apiRefreshSeconds: 3600, bbcRefreshSeconds: 1, logger: logger);
        var boards = new ConcurrentQueue<Dictionary<string, List<Game>>>();
        var firstBoard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterFailureBoard = new TaskCompletionSource<Dictionary<string, List<Game>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failureSeen = false;
        using var sub = svc.GamesStream.Subscribe(b =>
        {
            if (b is not { Count: > 0 })
                return;
            lock (boards)
            {
                boards.Enqueue(b);
                if (failureSeen)
                    afterFailureBoard.TrySetResult(b);
            }

            firstBoard.TrySetResult();
        });
        var timeout = TimeSpan.FromSeconds(30);

        try
        {
            // Act: first board lands, then the failing BBC fetch is logged, then one API poll publishes.
            svc.StartBackgroundPolling();
            await firstBoard.Task.WaitAsync(timeout);
            await logger.BbcFailed.Task.WaitAsync(timeout);
            lock (boards)
            {
                failureSeen = true;
            }

            svc.StartBackgroundPolling();
            var last = await afterFailureBoard.Task.WaitAsync(timeout);

            // Assert
            Assert.True(Volatile.Read(ref bbcCalls) >= 2, "the failing BBC fetch must have run");
            var game = Assert.Single(last["League Alpha"]);
            Assert.Equal(2, game.HomeScore);
            Assert.Equal(1, game.AwayScore);
        }
        finally
        {
            svc.Dispose();
        }
    }

    /// <summary>Signals when the background BBC fetch reports its failure.</summary>
    private sealed class BbcFailureLogger : ILogger<EnrichedGameService>
    {
        public TaskCompletionSource BbcFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("Background BBC fetch failed", StringComparison.Ordinal))
            {
                BbcFailed.TrySetResult();
            }
        }
    }

    private static bool HasClearedAfterBanner(List<string?> errors)
    {
        var banner = errors.IndexOf(GamesServiceBanner.Unreachable);
        return banner >= 0 && errors.FindIndex(banner, static e => e == null) > banner;
    }

    [Fact]
    public void InitialEnrichmentValve_CoversSlowTvBbcParse()
    {
        // Arrange: hung-BBC fallback must outlast a typical TV parse burst
        // without the old 10s leak of scoreless games that then reshuffled.

        // Act
        var valve = EnrichedGameService.InitialEnrichmentValve;

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(30), valve);
    }

    private static int GameCount(Dictionary<string, List<Game>> board)
    {
        var count = 0;
        foreach (var list in board.Values)
            count += list.Count;
        return count;
    }

    private EnrichedGameService CreateService(
        Mock<IGamesCatalogApi> api,
        Mock<IBbcFixturesService> bbc,
        int? apiRefreshSeconds = null,
        TimeSpan? valve = null,
        int? bbcRefreshSeconds = null,
        ILogger<EnrichedGameService>? logger = null)
    {
        var bbcSettings = _fixture.Create<BbcFixturesSettings>();
        if (bbcRefreshSeconds.HasValue)
        {
            bbcSettings.RefreshSchedule = bbcRefreshSeconds.Value;
        }

        var apiSettings = _fixture.Create<GamesApiSettings>();
        if (apiRefreshSeconds.HasValue)
        {
            apiSettings.RefreshSchedule = apiRefreshSeconds.Value;
        }

        return new EnrichedGameService(
            api.Object,
            bbc.Object,
            _fixture.Create<GameMatcher>(),
            Options.Create(bbcSettings),
            Options.Create(apiSettings),
            logger ?? NullLogger<EnrichedGameService>.Instance,
            valve);
    }

    /// <summary>
    /// Signals when a second API poll is skipped because the first is still running.
    /// </summary>
    private sealed class SkippingPollLogger : ILogger<EnrichedGameService>
    {
        public TaskCompletionSource Skipped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("Skipping API poll", StringComparison.Ordinal))
            {
                Skipped.TrySetResult();
            }
        }
    }
}
