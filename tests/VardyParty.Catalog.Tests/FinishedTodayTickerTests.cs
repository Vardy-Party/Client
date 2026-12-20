using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Catalog.Tests;

/// <summary>
/// End to end through the service and the shared ticker policy. No sleeps: each
/// test waits on a signal raised from the games stream (the timeout only bounds
/// a failing run).
/// </summary>
public class FinishedTodayTickerTests
{
    private static readonly TimeSpan FailSafe = TimeSpan.FromSeconds(30);

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task Finished_GameListedThenDroppedByApi_ScoreArrivingAfterTheDropStillShows()
    {
        // Arrange
        // Poll 1: the API lists the game and BBC has it in play (70'). Later polls: the
        // API list is empty and BBC reports 3-1 full time, so the score can only reach
        // the game through the enrich-dropped-games path.
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.Start, DateTime.UtcNow.AddHours(-2))
            .Create();
        var apiPolls = 0;
        var api = _fixture.GetMock<IGamesCatalogApi>();
        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(() => Interlocked.Increment(ref apiPolls) == 1
                ? new Dictionary<string, List<Game>> { ["League Alpha"] = [game] }
                : new Dictionary<string, List<Game>>());
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bbcPolls = 0;
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        bbc.Setup(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (Interlocked.Increment(ref bbcPolls) == 1)
                    return [Fixture("Home United", "Away City", finished: false, 1, 0)];

                // Full time is only reported once the empty board has been published.
                await dropped.Task;
                return [Fixture("Home United", "Away City", finished: true, 3, 1)];
            });
        var svc = CreateService(api, bbc);
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = svc.GamesStream.Subscribe(_ =>
        {
            if (apiPolls > 1 && ListedCount(svc) == 0)
            {
                dropped.TrySetResult();
                if (svc.GetFinishedTodayGames().Count == 1)
                    shown.TrySetResult();
            }
        });

        try
        {
            // Act
            svc.StartBackgroundPolling();
            await shown.Task.WaitAsync(FailSafe);
            var snapshot = ScoresTickerText.Build(
                ScoresTickerMode.AllFinished,
                ScoresTickerGames.ForTicker(LiveGames(svc), svc),
                null, null, null);

            // Assert
            Assert.Equal(0, ListedCount(svc));
            Assert.Contains("Home United 3-1 Away City", snapshot.Message);
            Assert.Contains("[League Alpha]", snapshot.Message);
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public async Task Finished_BbcFixtureTheApiNeverListed_IsNotShown()
    {
        // Arrange
        var api = _fixture.GetMock<IGamesCatalogApi>();
        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(new Dictionary<string, List<Game>>());
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        bbc.Setup(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([Fixture("North Rovers", "South Wanderers", finished: true, 2, 0)]);
        var svc = CreateService(api, bbc);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = svc.GamesStream.Subscribe(board =>
        {
            if (board != null) published.TrySetResult();
        });

        try
        {
            // Act
            svc.StartBackgroundPolling();
            await published.Task.WaitAsync(FailSafe);
            var snapshot = ScoresTickerText.Build(
                ScoresTickerMode.AllFinished,
                ScoresTickerGames.ForTicker(LiveGames(svc), svc),
                null, null, null);

            // Assert
            Assert.Empty(svc.GetFinishedTodayGames());
            Assert.Contains("No finished games right now.", snapshot.Message);
        }
        finally
        {
            svc.Dispose();
        }
    }

    private static int ListedCount(IEnrichedGameService svc) => LiveGames(svc).Count();

    private static IEnumerable<Game> LiveGames(IEnrichedGameService svc) =>
        svc.GetLatestGames()?.Values.SelectMany(v => v) ?? [];

    private static BbcFixture Fixture(string home, string away, bool finished, int homeScore, int awayScore) =>
        new(home, away, DateTime.UtcNow.AddHours(-2), finished ? "FT" : "70'", finished, !finished, false,
            finished ? null : 70, homeScore, awayScore, "", "", "League Alpha", true);

    private EnrichedGameService CreateService(Mock<IGamesCatalogApi> api, Mock<IBbcFixturesService> bbc)
    {
        var apiSettings = _fixture.Create<GamesApiSettings>();
        apiSettings.RefreshSchedule = 1;
        var bbcSettings = _fixture.Create<BbcFixturesSettings>();
        bbcSettings.RefreshSchedule = 1;
        return new EnrichedGameService(
            api.Object,
            bbc.Object,
            _fixture.Create<GameMatcher>(),
            Options.Create(bbcSettings),
            Options.Create(apiSettings),
            NullLogger<EnrichedGameService>.Instance);
    }
}
