using System;
using System.Linq;
using AutoFixture;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Catalog.Tests;

public class TodaysApiGamesTests
{
    private static readonly DateTime Noon = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void Observe_GameDroppedByApi_IsReturnedForContinuedEnrichment()
    {
        // Arrange
        var store = new TodaysApiGames();
        var kept = Scored("Home United", "Away City", finished: false);
        var gone = Scored("North Rovers", "South Wanderers", finished: false);
        store.Observe([kept, gone], Noon);

        // Act
        var dropped = store.Observe([kept], Noon.AddMinutes(5));

        // Assert
        Assert.Same(gone, Assert.Single(dropped));
    }

    [Fact]
    public void Observe_NewInstanceOfSameFixture_ReplacesTheOldOne()
    {
        // Arrange
        var store = new TodaysApiGames();
        var first = Scored("Home United", "Away City", finished: false);
        var second = Scored("Home United", "Away City", finished: true);
        store.Observe([first], Noon);

        // Act
        var dropped = store.Observe([second], Noon.AddMinutes(5));
        var finished = store.FinishedWithScore(Noon.AddMinutes(5));

        // Assert
        Assert.Empty(dropped);
        Assert.Same(second, Assert.Single(finished));
    }

    [Fact]
    public void FinishedWithScore_ListedGameThatFinished_IsReturned()
    {
        // Arrange
        var store = new TodaysApiGames();
        var live = Scored("Home United", "Away City", finished: false);
        var done = Scored("North Rovers", "South Wanderers", finished: true);
        store.Observe([live, done], Noon);

        // Act
        var finished = store.FinishedWithScore(Noon);

        // Assert
        Assert.Same(done, Assert.Single(finished));
    }

    [Fact]
    public void FinishedWithScore_GameFinishesAfterApiDroppedIt_IsReturnedOnceEnriched()
    {
        // Arrange
        var store = new TodaysApiGames();
        var game = Scored("Home United", "Away City", finished: false);
        store.Observe([game], Noon);
        store.Observe([], Noon.AddMinutes(10));

        // Act
        game.IsFinished = true;
        var finished = store.FinishedWithScore(Noon.AddMinutes(20));

        // Assert
        Assert.Same(game, Assert.Single(finished));
    }

    [Fact]
    public void FinishedWithScore_AfterWindowDayRollover_IsEmpty()
    {
        // Arrange
        var store = new TodaysApiGames();
        store.Observe([Scored("Home United", "Away City", finished: true)], Noon);

        // Act
        var nextDay = store.FinishedWithScore(Noon.AddDays(1));

        // Assert
        Assert.Empty(nextDay);
    }

    [Fact]
    public void Observe_AfterWindowDayRollover_ForgetsYesterdaysGames()
    {
        // Arrange
        var store = new TodaysApiGames();
        store.Observe([Scored("Home United", "Away City", finished: true)], Noon);

        // Act
        var dropped = store.Observe([], Noon.AddDays(1));

        // Assert
        Assert.Empty(dropped);
        Assert.Empty(store.FinishedWithScore(Noon.AddDays(1)));
    }

    [Fact]
    public void FinishedWithScore_Before2AmUk_StillBelongsToThePreviousWindowDay()
    {
        // Arrange
        var store = new TodaysApiGames();
        store.Observe([Scored("Home United", "Away City", finished: true)], Noon);
        var lateNight = new DateTime(2026, 12, 20, 1, 30, 0, DateTimeKind.Utc);

        // Act
        var finished = store.FinishedWithScore(lateNight);

        // Assert
        Assert.Single(finished);
    }

    [Fact]
    public void FinishedWithScore_ScorelessPostponedOrShootoutInProgress_AreExcluded()
    {
        // Arrange
        var store = new TodaysApiGames();
        var scoreless = Scored("Home United", "Away City", finished: true);
        scoreless.HomeScore = null;
        var shootout = Scored("North Rovers", "South Wanderers", finished: true);
        shootout.StatusText = "Pens";
        var postponed = Scored("Old Park", "New Park", finished: true);
        postponed.StatusText = "Postponed";
        var ok = Scored("East Athletic", "West Town", finished: true);
        store.Observe([scoreless, shootout, postponed, ok], Noon);

        // Act
        var finished = store.FinishedWithScore(Noon);

        // Assert
        Assert.Same(ok, Assert.Single(finished));
    }

    [Fact]
    public void FinishedWithScore_ExactlyAt2AmUkInWinter_IsANewDay()
    {
        // Arrange
        var store = new TodaysApiGames();
        store.Observe([Scored("Home United", "Away City", finished: true)], Noon);

        // Act
        var justBefore = store.FinishedWithScore(new DateTime(2026, 12, 20, 1, 59, 0, DateTimeKind.Utc));
        var atBoundary = store.FinishedWithScore(new DateTime(2026, 12, 20, 2, 0, 0, DateTimeKind.Utc));

        // Assert
        Assert.Single(justBefore);
        Assert.Empty(atBoundary);
    }

    [Fact]
    public void FinishedWithScore_At2AmUkInSummer_RollsOverAt0100Utc()
    {
        // Arrange
        var store = new TodaysApiGames();
        var summerNoon = new DateTime(2026, 6, 19, 12, 0, 0, DateTimeKind.Utc);
        store.Observe([Scored("Home United", "Away City", finished: true)], summerNoon);

        // Act
        var justBefore = store.FinishedWithScore(new DateTime(2026, 6, 20, 0, 59, 0, DateTimeKind.Utc));
        var atBoundary = store.FinishedWithScore(new DateTime(2026, 6, 20, 1, 0, 0, DateTimeKind.Utc));

        // Assert
        Assert.Single(justBefore);
        Assert.Empty(atBoundary);
    }

    [Fact]
    public void FinishedWithScore_ApiRelabelledATeamBetweenPolls_ListsTheMatchOnce()
    {
        // Arrange
        var store = new TodaysApiGames();
        var before = Scored("Home United", "Away City", finished: true);
        before.BBCHome = "Home United FC";
        before.BBCAway = "Away City";
        var after = Scored("Home Utd", "Away City", finished: true);
        after.BBCHome = "Home United FC";
        after.BBCAway = "Away City";
        store.Observe([before], Noon);
        store.Observe([after], Noon.AddMinutes(5));

        // Act
        var finished = store.FinishedWithScore(Noon.AddMinutes(5));

        // Assert
        Assert.Same(after, Assert.Single(finished));
    }

    private Game Scored(string home, string away, bool finished) =>
        _fixture.Build<Game>()
            .With(g => g.Home, home)
            .With(g => g.Away, away)
            .With(g => g.BBCHome, "")
            .With(g => g.BBCAway, "")
            .With(g => g.IsFinished, finished)
            .With(g => g.IsInProgress, !finished)
            .With(g => g.HomeScore, 2)
            .With(g => g.AwayScore, 1)
            .With(g => g.StatusText, finished ? "FT" : "70'")
            .Create();
}
