using System;
using System.Collections.Generic;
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
/// End to end: the API lists a game, then drops it; BBC reports full time. The
/// Finished ticker must still show it, through the shared ticker policy.
/// </summary>
public class FinishedTodayTickerTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task Finished_GameListedThenDroppedByApi_StaysInTickerWithBbcScore()
    {
        // Arrange
        var api = _fixture.GetMock<IGamesCatalogApi>();
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.Start, DateTime.UtcNow)
            .Create();
        var listed = new Dictionary<string, List<Game>> { ["League Alpha"] = [game] };
        var polls = 0;
        api.Setup(x => x.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(() => Interlocked.Increment(ref polls) == 1
                ? listed
                : new Dictionary<string, List<Game>>());
        var fullTime = new BbcFixture(
            "Home United", "Away City", DateTime.UtcNow.AddHours(-2), "FT", true, false, false, null,
            3, 1, "", "", "League Alpha", true);
        bbc.Setup(x => x.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([fullTime]);
        var apiSettings = _fixture.Create<GamesApiSettings>();
        apiSettings.RefreshSchedule = 1;
        var svc = new EnrichedGameService(
            api.Object,
            bbc.Object,
            _fixture.Create<GameMatcher>(),
            Options.Create(_fixture.Create<BbcFixturesSettings>()),
            Options.Create(apiSettings),
            NullLogger<EnrichedGameService>.Instance);

        try
        {
            // Act
            svc.StartBackgroundPolling();
            for (var i = 0; i < 100 && svc.GetFinishedTodayGames().Count == 0; i++)
                await Task.Delay(100);
            var snapshot = ScoresTickerText.Build(
                ScoresTickerMode.AllFinished,
                ScoresTickerGames.ForTicker(Array.Empty<Game>(), svc),
                null, null, null);

            // Assert
            Assert.Contains("Home United 3-1 Away City", snapshot.Message);
            Assert.Contains("[League Alpha]", snapshot.Message);
        }
        finally
        {
            svc.Dispose();
        }
    }
}
