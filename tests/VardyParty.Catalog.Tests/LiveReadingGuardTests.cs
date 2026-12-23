using System;
using System.Linq;
using AutoFixture;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Catalog.Tests;

/// <summary>Client#296: what a later BBC poll is allowed to change on a live match.</summary>
public class LiveReadingGuardTests
{
    private static readonly DateTime Now = new(2030, 3, 2, 15, 30, 0, DateTimeKind.Utc);

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly LiveReadingGuard _sut = new();

    private BbcFixture Live(int? minute, int away = 0, string home = "North Athletic") =>
        _fixture.Create<BbcFixture>() with
        {
            Home = home,
            Away = "South Wanderers",
            KickoffUtc = Now.Date.AddHours(15),
            Status = "",
            IsFinished = false,
            IsInProgress = true,
            IsHalfTime = false,
            Minute = minute,
            HomeScore = 0,
            AwayScore = away,
            HasProgress = true,
            AfterExtraTime = false,
            PenaltyWinner = "",
            PenaltyWinnerGoals = null,
            PenaltyLoserGoals = null,
            PenaltyHomeScore = null,
            PenaltyAwayScore = null,
        };

    private BbcFixture HalfTime() => Live(null) with { IsHalfTime = true, IsInProgress = false, Status = "HT" };

    private BbcFixture FullTime() => Live(null) with { IsFinished = true, IsInProgress = false, Status = "FT" };

    private BbcFixture NotStarted() => Live(null) with { IsInProgress = false, HasProgress = false, HomeScore = null, AwayScore = null };

    private BbcFixture Shootout(int? home = null, int? away = null) =>
        Live(null, away: 1) with { Status = "Penalties", PenaltyHomeScore = home, PenaltyAwayScore = away };

    private BbcFixture Poll(BbcFixture reading, int minutesLater = 0) =>
        _sut.Apply([reading], Now.AddMinutes(minutesLater)).Single();

    [Fact]
    public void AnOlderCopyOfThePage_ChangesNeitherTheMinuteNorTheScore()
    {
        // Arrange
        var shown = Poll(Live(28, away: 1));

        // Act
        var result = Poll(Live(25), minutesLater: 1);

        // Assert
        Assert.Same(shown, result);
    }

    [Theory]
    [InlineData(45, 4502, 4502)]
    [InlineData(4502, 45, 4502)]
    [InlineData(4503, 4501, 4503)]
    [InlineData(4505, 46, 46)]
    [InlineData(46, 4505, 46)]
    public void StoppageTimeIsOrderedWithTheMinutes(int first, int second, int expected)
    {
        // Arrange
        Poll(Live(first));

        // Act
        var result = Poll(Live(second), minutesLater: 1);

        // Assert
        Assert.Equal(expected, result.Minute);
    }

    [Theory]
    [InlineData(28)]
    [InlineData(29)]
    public void AGoalTakenBack_IsShown_WhenTheClockHasNotGoneBack(int minute)
    {
        // Arrange
        Poll(Live(28, away: 1));

        // Act
        var result = Poll(Live(minute), minutesLater: 1);

        // Assert
        Assert.Equal(0, result.AwayScore);
    }

    [Fact]
    public void HalfTimeAfterTheFirstHalf_AndTheSecondHalfAfterIt_AreShown()
    {
        // Arrange
        Poll(Live(4503));

        // Act
        var interval = Poll(HalfTime(), minutesLater: 1);
        var restart = Poll(Live(46), minutesLater: 16);

        // Assert
        Assert.True(interval.IsHalfTime);
        Assert.Equal(46, restart.Minute);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(9004)]
    public void AnOldHalfTimeCopyDuringTheSecondHalf_IsIgnored(int minute)
    {
        // Arrange
        Poll(Live(minute));

        // Act
        var result = Poll(HalfTime(), minutesLater: 1);

        // Assert
        Assert.False(result.IsHalfTime);
        Assert.Equal(minute, result.Minute);
    }

    [Fact]
    public void AnOldFirstHalfCopyAtHalfTime_IsIgnored()
    {
        // Arrange
        Poll(HalfTime());

        // Act
        var result = Poll(Live(44), minutesLater: 1);

        // Assert
        Assert.True(result.IsHalfTime);
    }

    [Fact]
    public void HalfTimeInExtraTime_IsShown()
    {
        // Arrange
        Poll(Live(105));

        // Act
        var result = Poll(HalfTime(), minutesLater: 1);

        // Assert
        Assert.True(result.IsHalfTime);
    }

    [Fact]
    public void FullTime_IsShown_AndALiveCopyAfterItIsIgnored()
    {
        // Arrange
        Poll(Live(88));

        // Act
        var finished = Poll(FullTime(), minutesLater: 2);
        var after = Poll(Live(88), minutesLater: 3);

        // Assert
        Assert.True(finished.IsFinished);
        Assert.True(after.IsFinished);
    }

    [Fact]
    public void ACopyFromBeforeKickOff_DoesNotRemoveALiveScore()
    {
        // Arrange
        Poll(Live(12, away: 1));

        // Act
        var result = Poll(NotStarted(), minutesLater: 1);

        // Assert
        Assert.Equal(12, result.Minute);
        Assert.Equal(1, result.AwayScore);
    }

    [Fact]
    public void APostponedMatch_IsShown()
    {
        // Arrange
        Poll(Live(30));

        // Act
        var result = Poll(NotStarted() with { Status = "Postponed" }, minutesLater: 1);

        // Assert
        Assert.Equal("Postponed", result.Status);
    }

    [Theory]
    [InlineData("Penalties")]
    [InlineData("ET")]
    public void AStatedStatusWithNoClockOrShootoutScore_IsShownAtOnce(string status)
    {
        // Arrange
        Poll(Live(120, away: 1));

        // Act
        var result = Poll(Live(null, away: 1) with { Status = status }, minutesLater: 1);

        // Assert
        Assert.Equal(status, result.Status);
        Assert.Null(result.Minute);
    }

    [Theory]
    [InlineData("Penalties")]
    [InlineData("ET")]
    public void AnOlderCopyAfterAReadingWithNoClock_IsStillIgnored(string status)
    {
        // Arrange
        Poll(Live(105));
        Poll(Live(null) with { Status = status }, minutesLater: 1);

        // Act
        var result = Poll(Live(88), minutesLater: 2);

        // Assert
        Assert.Equal(status, result.Status);
    }

    [Fact]
    public void ALowerShootoutScore_IsAnOlderCopy()
    {
        // Arrange
        Poll(Shootout(3, 2));

        // Act
        var result = Poll(Shootout(2, 2), minutesLater: 1);

        // Assert
        Assert.Equal(3, result.PenaltyHomeScore);
    }

    [Fact]
    public void AStaleSecondHalfCopyAfterHalfTimeInExtraTime_IsIgnored()
    {
        // Arrange
        Poll(Live(105));
        Poll(HalfTime(), minutesLater: 1);

        // Act
        var result = Poll(Live(70), minutesLater: 2);

        // Assert
        Assert.True(result.IsHalfTime);
    }

    [Fact]
    public void AnOrdinaryHalfTimeCopyEarlyInExtraTime_IsIgnored()
    {
        // Arrange
        Poll(Live(95));

        // Act
        var result = Poll(HalfTime(), minutesLater: 1);

        // Assert
        Assert.Equal(95, result.Minute);
    }

    [Fact]
    public void ACopyReadWithoutItsKickOffTime_IsStillCompared()
    {
        // Arrange
        Poll(Live(60));

        // Act
        var result = Poll(Live(20) with { KickoffUtc = DateTime.MinValue }, minutesLater: 1);

        // Assert
        Assert.Equal(60, result.Minute);
    }

    [Fact]
    public void TheSameTeamsOnAnotherDay_AreAnotherMatch()
    {
        // Arrange
        Poll(Live(90));

        // Act
        var result = Poll(Live(3) with { KickoffUtc = Now.Date.AddDays(1) }, minutesLater: 1);

        // Assert
        Assert.Equal(3, result.Minute);
    }

    [Fact]
    public void ASourceThatGoesOnReportingTheEarlierMinute_IsBelievedAfterTheHoldLimit()
    {
        // Arrange
        Poll(Live(90));
        Poll(Live(25), minutesLater: 1);

        // Act
        var held = Poll(Live(33), minutesLater: 9);
        var believed = Poll(Live(35), minutesLater: 11);

        // Assert
        Assert.Equal(90, held.Minute);
        Assert.Equal(35, believed.Minute);
    }

    [Fact]
    public void OneOlderCopyAfterALongGapWithNoPolls_IsNotBelieved()
    {
        // Arrange
        Poll(Live(60));

        // Act
        var result = Poll(Live(25), minutesLater: 30);

        // Assert
        Assert.Equal(60, result.Minute);
    }

    [Fact]
    public void EachMatchIsHeldOnItsOwn()
    {
        // Arrange
        var other = _fixture.Create<string>();
        Poll(Live(70));

        // Act
        var result = Poll(Live(5, home: other), minutesLater: 1);

        // Assert
        Assert.Equal(5, result.Minute);
    }
}
