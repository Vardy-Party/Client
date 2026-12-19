using System;
using AutoFixture;
using VardyParty.Kernel;
using Xunit;
using VardyParty.Catalog;
using VardyParty.TestSupport;

namespace VardyParty.Catalog.Tests;

public class ScoresTickerPolicyTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void Next_CyclesThroughAllModes()
    {
        // Arrange
        var mode = ScoresTickerMode.SameLeagueInPlay;

        // Act
        var allLeagues = ScoresTickerPolicy.Next(mode);
        var finished = ScoresTickerPolicy.Next(allLeagues);
        var upcoming = ScoresTickerPolicy.Next(finished);
        var back = ScoresTickerPolicy.Next(upcoming);

        // Assert
        Assert.Equal(ScoresTickerMode.AllLeaguesInPlay, allLeagues);
        Assert.Equal(ScoresTickerMode.AllFinished, finished);
        Assert.Equal(ScoresTickerMode.AllUpcoming, upcoming);
        Assert.Equal(ScoresTickerMode.SameLeagueInPlay, back);
    }

    [Fact]
    public void IsFinishedWithScore_PostponedRowWithStaleScore_IsFalse()
    {
        // Arrange
        var postponed = _fixture.Build<Game>()
            .With(g => g.IsFinished, true)
            .With(g => g.HomeScore, 2)
            .With(g => g.AwayScore, 1)
            .With(g => g.StatusText, "Postponed")
            .Create();

        // Act
        var result = ScoresTickerPolicy.IsFinishedWithScore(postponed);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void IsInPlay_ExcludesFinishedAndPostponed()
    {
        // Arrange
        var live = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.IsInProgress, true)
            .With(g => g.IsFinished, false)
            .With(g => g.StatusText, "45")
            .Create();
        var finished = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.IsFinished, true)
            .With(g => g.IsInProgress, false)
            .With(g => g.StatusText, "FT")
            .Create();

        // Act
        var liveResult = ScoresTickerPolicy.IsInPlay(live);
        var finishedResult = ScoresTickerPolicy.IsInPlay(finished);

        // Assert
        Assert.True(liveResult);
        Assert.False(finishedResult);
    }

    [Fact]
    public void IsInPlay_IncludesPenaltyShootoutEvenWhenFinishedFlagSet()
    {
        // Arrange — BBC often marks FT while pens are still live
        var pens = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.IsFinished, true)
            .With(g => g.IsInProgress, false)
            .With(g => g.HomeScore, 2)
            .With(g => g.AwayScore, 2)
            .With(g => g.PenaltyHomeScore, 1)
            .With(g => g.PenaltyAwayScore, 1)
            .With(g => g.StatusText, "Penalties")
            .Create();

        // Act
        var inPlay = ScoresTickerPolicy.IsInPlay(pens);
        var finished = ScoresTickerPolicy.IsFinishedWithScore(pens);

        // Assert
        Assert.True(inPlay);
        Assert.False(finished);
    }

    [Fact]
    public void IsInPlay_CompletedPensWithFtStayFinished()
    {
        // Arrange — shootout over; BBC status is FT with pen scores retained
        var afterPens = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.IsFinished, true)
            .With(g => g.IsInProgress, false)
            .With(g => g.HomeScore, 2)
            .With(g => g.AwayScore, 2)
            .With(g => g.PenaltyHomeScore, 4)
            .With(g => g.PenaltyAwayScore, 3)
            .With(g => g.StatusText, "FT")
            .Create();

        // Act
        var inPlay = ScoresTickerPolicy.IsInPlay(afterPens);
        var finished = ScoresTickerPolicy.IsFinishedWithScore(afterPens);

        // Assert
        Assert.False(inPlay);
        Assert.True(finished);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("Open")]
    [InlineData("FT")]
    public void IsPenaltyShootoutInProgress_FalsePositives_NotInProgress(string statusText)
    {
        // Arrange — substring "pen" must not force pens (pending / Open).
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.IsFinished, true)
            .With(g => g.IsInProgress, false)
            .With(g => g.HomeScore, 1)
            .With(g => g.AwayScore, 0)
            .With(g => g.StatusText, statusText)
            .Create();

        // Act
        var shootout = ScoresTickerPolicy.IsPenaltyShootoutInProgress(game);
        var inPlay = ScoresTickerPolicy.IsInPlay(game);
        var finished = ScoresTickerPolicy.IsFinishedWithScore(game);

        // Assert
        Assert.False(shootout);
        Assert.False(inPlay);
        Assert.True(finished);
    }

    [Theory]
    [InlineData("Penalties")]
    [InlineData("pens")]
    [InlineData("2-2 pens")]
    public void IsPenaltyShootoutInProgress_WholeTokens_StillMatch(string statusText)
    {
        // Arrange
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.IsFinished, true)
            .With(g => g.IsInProgress, false)
            .With(g => g.HomeScore, 2)
            .With(g => g.AwayScore, 2)
            .With(g => g.StatusText, statusText)
            .Create();

        // Act
        var shootout = ScoresTickerPolicy.IsPenaltyShootoutInProgress(game);

        // Assert
        Assert.True(shootout);
    }

    [Fact]
    public void IsSameLeague_TreatsBlankLeagueAsMatchAll()
    {
        // Arrange
        var game = _fixture.Build<Game>()
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCLeague, "League Alpha")
            .Create();

        // Act
        var blank = ScoresTickerPolicy.IsSameLeague(game, null);
        var match = ScoresTickerPolicy.IsSameLeague(game, "League Alpha");
        var other = ScoresTickerPolicy.IsSameLeague(game, "League Beta");

        // Assert
        Assert.True(blank);
        Assert.True(match);
        Assert.False(other);
    }

    [Fact]
    public void IsFinishedWithScore_RequiresBothScores()
    {
        var scored = _fixture.Build<Game>()
            .With(g => g.IsFinished, true)
            .With(g => g.HomeScore, 2)
            .With(g => g.AwayScore, 0)
            .With(g => g.Start, DateTime.UtcNow.AddHours(-2))
            .Create();
        var scoreless = _fixture.Build<Game>()
            .With(g => g.IsFinished, true)
            .With(g => g.HomeScore, (int?)null)
            .With(g => g.AwayScore, (int?)null)
            .With(g => g.Start, DateTime.UtcNow.AddHours(-2))
            .Create();

        Assert.True(ScoresTickerPolicy.IsFinishedWithScore(scored));
        Assert.False(ScoresTickerPolicy.IsFinishedWithScore(scoreless));
    }

    [Fact]
    public void IsUpcoming_ExcludesLiveAndFinished()
    {
        var upcoming = _fixture.Build<Game>()
            .With(g => g.IsFinished, false)
            .With(g => g.IsInProgress, false)
            .With(g => g.IsHalfTime, false)
            .With(g => g.Minute, (int?)null)
            .With(g => g.StatusText, string.Empty)
            .Create();
        var live = _fixture.Build<Game>()
            .With(g => g.IsFinished, false)
            .With(g => g.IsInProgress, true)
            .With(g => g.Minute, 12)
            .With(g => g.StatusText, "12'")
            .Create();

        Assert.True(ScoresTickerPolicy.IsUpcoming(upcoming));
        Assert.False(ScoresTickerPolicy.IsUpcoming(live));
    }
}
