using System.Linq;
using AutoFixture;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Catalog.Tests;

public class ScoresTickerGamesTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void WithFinishedToday_AddsRememberedFinishedGameTheApiNoLongerLists()
    {
        // Arrange
        var live = Game("Home United", "Away City", finished: false);
        var remembered = Game("North Rovers", "South Wanderers", finished: true);

        // Act
        var merged = ScoresTickerGames.WithFinishedToday([live], [remembered]);

        // Assert
        Assert.Equal(2, merged.Count);
        Assert.Contains(remembered, merged);
    }

    [Fact]
    public void WithFinishedToday_FixtureInBothLists_AppearsOnceAndLiveRowWins()
    {
        // Arrange
        var live = Game("Home United", "Away City", finished: true);
        var remembered = Game("home united", "away city", finished: true);

        // Act
        var merged = ScoresTickerGames.WithFinishedToday([live], [remembered]);

        // Assert
        Assert.Same(live, Assert.Single(merged));
    }

    [Fact]
    public void WithFinishedToday_SameMatchUnderRelabelledApiTeam_AppearsOnce()
    {
        // Arrange
        var live = Game("Home Utd", "Away City", finished: true);
        live.BBCHome = "Home United FC";
        live.BBCAway = "Away City";
        var remembered = Game("Home United", "Away City", finished: true);
        remembered.BBCHome = "Home United FC";
        remembered.BBCAway = "Away City";

        // Act
        var merged = ScoresTickerGames.WithFinishedToday([live], [remembered]);

        // Assert
        Assert.Same(live, Assert.Single(merged));
    }

    [Fact]
    public void WithFinishedToday_NullRemembered_ReturnsLiveGamesOnly()
    {
        // Arrange
        var live = Game("Home United", "Away City", finished: false);

        // Act
        var merged = ScoresTickerGames.WithFinishedToday([live], null);

        // Assert
        Assert.Same(live, Assert.Single(merged));
    }

    [Fact]
    public void ForTicker_ServiceWithoutRememberedGames_ReturnsLiveGamesOnly()
    {
        // Arrange
        var live = Game("Home United", "Away City", finished: false);
        var service = _fixture.GetMock<IEnrichedGameService>();
        service.Setup(s => s.GetFinishedTodayGames()).Returns([]);

        // Act
        var merged = ScoresTickerGames.ForTicker([live], service.Object);

        // Assert
        Assert.Same(live, Assert.Single(merged));
    }

    [Fact]
    public void Build_Finished_ShowsRememberedGameButNeverOtherModes()
    {
        // Arrange
        var remembered = Game("North Rovers", "South Wanderers", finished: true);
        var service = _fixture.GetMock<IEnrichedGameService>();
        service.Setup(s => s.GetFinishedTodayGames()).Returns([remembered]);
        var games = ScoresTickerGames.ForTicker([], service.Object);

        // Act
        var finished = ScoresTickerText.Build(ScoresTickerMode.AllFinished, games, null, null, null);
        var inPlay = ScoresTickerText.Build(ScoresTickerMode.AllLeaguesInPlay, games, null, null, null);

        // Assert
        Assert.Contains("North Rovers 2-1 South Wanderers", finished.Message);
        Assert.Contains("No in-play games right now.", inPlay.Message);
    }

    private Game Game(string home, string away, bool finished) =>
        _fixture.Build<Game>()
            .With(g => g.Home, home)
            .With(g => g.Away, away)
            .With(g => g.BBCHome, "")
            .With(g => g.BBCAway, "")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCLeague, "League Alpha")
            .With(g => g.IsFinished, finished)
            .With(g => g.IsInProgress, !finished)
            .With(g => g.IsHalfTime, false)
            .With(g => g.Minute, finished ? (int?)null : 70)
            .With(g => g.HomeScore, 2)
            .With(g => g.AwayScore, 1)
            .With(g => g.AggregateHomeScore, (int?)null)
            .With(g => g.AggregateAwayScore, (int?)null)
            .With(g => g.PenaltyHomeScore, (int?)null)
            .With(g => g.PenaltyAwayScore, (int?)null)
            .With(g => g.StatusText, finished ? "FT" : "70'")
            .Create();
}
