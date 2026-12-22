using System;
using VardyParty.Kernel;
using VardyParty.Presentation;
using Xunit;

namespace VardyParty.Presentation.Tests;

public sealed class MatchEventPresenterTests
{
    [Fact]
    public void Headline_Goal_ShowsScoreline()
    {
        var matchEvent = Event(MatchEventKind.Goal, homeScore: 2, awayScore: 1) with { ScoringSide = GoalSide.Home, MinuteLabel = "34'" };

        Assert.Equal("GOAL! Jablonec scored (34') — Jablonec 2–1 Rangers", MatchEventPresenter.Headline(matchEvent));
    }

    [Fact]
    public void Headline_PenaltyGoal_KeepsRegulationAndAppendsPens()
    {
        var matchEvent = PenaltyGoalEvent(regulationHome: 2, regulationAway: 2, penHome: 1, penAway: 1);

        Assert.Equal("PENALTY! Rangers scored — Jablonec 2–2 Rangers (pens 1–1)", MatchEventPresenter.Headline(matchEvent));
    }

    [Fact]
    public void Kind_PenaltyGoal_IsPenaltyNotGoal()
    {
        Assert.Equal("PENALTY", MatchEventPresenter.Kind(
            PenaltyGoalEvent(regulationHome: 2, regulationAway: 2, penHome: 0, penAway: 1)));
    }

    [Fact]
    public void Headline_ExtraTime_NamesTheFixture()
    {
        var matchEvent = Event(MatchEventKind.ExtraTime);

        Assert.Equal("EXTRA TIME — Jablonec v Rangers", MatchEventPresenter.Headline(matchEvent));
    }

    [Fact]
    public void Headline_Penalties_NamesTheFixture()
    {
        var matchEvent = Event(MatchEventKind.Penalties);

        Assert.Equal("PENALTIES — Jablonec v Rangers", MatchEventPresenter.Headline(matchEvent));
    }

    [Fact]
    public void Headline_FullTime_ShowsScoreline()
    {
        var matchEvent = Event(MatchEventKind.FullTime, homeScore: 2, awayScore: 1);

        Assert.Equal("FULL TIME — Jablonec 2–1 Rangers", MatchEventPresenter.Headline(matchEvent));
    }

    [Fact]
    public void Headline_FullTimeOnPenalties_AppendsShootout()
    {
        var matchEvent = Event(
            MatchEventKind.FullTime,
            homeScore: 2,
            awayScore: 2,
            penaltyHome: 5,
            penaltyAway: 4);

        Assert.Equal("FULL TIME — Jablonec 2–2 Rangers (5–4 pens)", MatchEventPresenter.Headline(matchEvent));
    }

    [Theory]
    [InlineData(MatchEventKind.Goal, "GOAL")]
    [InlineData(MatchEventKind.ExtraTime, "EXTRA TIME")]
    [InlineData(MatchEventKind.Penalties, "PENALTIES")]
    [InlineData(MatchEventKind.FullTime, "FULL TIME")]
    public void Kind_NamesTheEvent(MatchEventKind kind, string expected)
    {
        Assert.Equal(expected, MatchEventPresenter.Kind(Event(kind)));
    }

    [Fact]
    public void Fixture_Goal_StartsWithHomeTeamAndEndsWithAwayTeam()
    {
        // Banners put the home badge directly before this text and the away
        // badge directly after it, so nothing may precede the home team.
        var fixture = MatchEventPresenter.Fixture(Event(MatchEventKind.Goal, homeScore: 2, awayScore: 1));

        Assert.Equal("Jablonec 2–1 Rangers", fixture);
    }

    [Theory]
    [InlineData(MatchEventKind.ExtraTime)]
    [InlineData(MatchEventKind.Penalties)]
    public void Fixture_NonGoal_NamesTheTeamsOnly(MatchEventKind kind)
    {
        Assert.Equal("Jablonec v Rangers", MatchEventPresenter.Fixture(Event(kind)));
    }

    [Fact]
    public void Kind_UnknownKind_IsNeutral_NotPenalties()
    {
        Assert.Equal("MATCH", MatchEventPresenter.Kind(Event((MatchEventKind)99)));
    }

    [Fact]
    public void Fixture_UnknownKind_NamesTheTeamsOnly()
    {
        Assert.Equal("Jablonec v Rangers", MatchEventPresenter.Fixture(Event((MatchEventKind)99)));
    }

    [Theory]
    [InlineData(MatchEventKind.Goal)]
    [InlineData(MatchEventKind.ExtraTime)]
    [InlineData(MatchEventKind.Penalties)]
    [InlineData(MatchEventKind.FullTime)]
    [InlineData((MatchEventKind)99)]
    public void Scoreline_ShowsScoreForEveryKind_HomeFirstAwayLast(MatchEventKind kind)
    {
        // In-player banners have always shown the score for ET / penalties.
        var line = MatchEventPresenter.Scoreline(Event(kind, homeScore: 1, awayScore: 1));

        Assert.Equal("Jablonec 1–1 Rangers", line);
    }

    [Fact]
    public void Scoreline_FullTimeWithPens_AppendsShootout()
    {
        var line = MatchEventPresenter.Scoreline(Event(
            MatchEventKind.FullTime,
            homeScore: 1,
            awayScore: 1,
            penaltyHome: 4,
            penaltyAway: 3));

        Assert.Equal("Jablonec 1–1 Rangers (4–3 pens)", line);
    }

    [Fact]
    public void Headline_UnknownKind_UsesNeutralKind()
    {
        Assert.Equal("MATCH — Jablonec v Rangers", MatchEventPresenter.Headline(Event((MatchEventKind)99)));
    }

    [Fact]
    public void LeagueName_UsesDisplayLeague()
    {
        Assert.Equal("Cup Alpha", MatchEventPresenter.LeagueName(Event(MatchEventKind.Goal)));
    }

    [Fact]
    public void LeagueName_BlankLeague_FallsBackLikeTheRowsBuilder()
    {
        var matchEvent = Event(MatchEventKind.Goal, league: "");

        Assert.Equal(HomeRowsBuilder.FallbackLeague, MatchEventPresenter.LeagueName(matchEvent));
    }

    private static MatchEvent Event(
        MatchEventKind kind,
        int homeScore = 1,
        int awayScore = 1,
        string league = "Cup Alpha",
        int? penaltyHome = null,
        int? penaltyAway = null)
    {
        var game = new Game
        {
            Home = "Jablonec",
            Away = "Rangers",
            League = league,
            Start = new DateTime(2026, 8, 27, 19, 0, 0, DateTimeKind.Utc),
            HomeScore = homeScore,
            AwayScore = awayScore,
            PenaltyHomeScore = penaltyHome,
            PenaltyAwayScore = penaltyAway,
            IsInProgress = true,
        };
        return new MatchEvent(kind, game, homeScore, awayScore);
    }

    private static MatchEvent GoalBy(GoalSide side, string? minute = null, string home = "Jablonec", string away = "Rangers") =>
        new(
            MatchEventKind.Goal,
            new Game { Home = home, Away = away, HomeScore = 1, AwayScore = 0, IsInProgress = true },
            1,
            0,
            side,
            MinuteLabel: minute);

    [Theory]
    [InlineData(GoalSide.Home, "34'", "GOAL · Jablonec 34'")]
    [InlineData(GoalSide.Away, "45+2'", "GOAL · Rangers 45+2'")]
    [InlineData(GoalSide.Home, "90+3'", "GOAL · Jablonec 90+3'")]
    [InlineData(GoalSide.Away, null, "GOAL · Rangers")]
    [InlineData(GoalSide.Home, "", "GOAL · Jablonec")]
    [InlineData(GoalSide.Both, "60'", "GOAL · both teams")]
    public void AttributionLabel_Goal_NamesTheScoringSideAndTheMinuteWhenKnown(GoalSide side, string? minute, string expected)
    {
        // Arrange
        var matchEvent = GoalBy(side, minute);

        // Act
        var label = MatchEventPresenter.AttributionLabel(matchEvent);

        // Assert
        Assert.Equal(expected, label);
        Assert.DoesNotContain("null", label, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("0'", label, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MatchEventKind.ExtraTime, "EXTRA TIME")]
    [InlineData(MatchEventKind.Penalties, "PENALTIES")]
    [InlineData(MatchEventKind.FullTime, "FULL TIME")]
    public void AttributionLabel_OtherEvents_AreJustTheKind(MatchEventKind kind, string expected)
    {
        Assert.Equal(expected, MatchEventPresenter.AttributionLabel(Event(kind)));
    }

    [Fact]
    public void AttributionLabel_ALongTeamName_IsEllipsizedSoItFitsTheBanner()
    {
        // Arrange
        var matchEvent = GoalBy(GoalSide.Home, "12'", home: "Fictional Athletic Association of the Northern Valley");

        // Act
        var label = MatchEventPresenter.AttributionLabel(matchEvent);

        // Assert
        Assert.Equal("GOAL · Fictional Athletic As… 12'", label);
        Assert.Equal(MatchEventPresenter.MaxTeamNameLength, MatchEventPresenter.ScoringTeam(matchEvent)!.Length);
    }

    [Fact]
    public void Headline_AwayGoalWithoutAMinute_NamesTheAwayTeamAndOmitsTheMinuteCleanly()
    {
        var headline = MatchEventPresenter.Headline(GoalBy(GoalSide.Away));

        Assert.Equal("GOAL! Rangers scored — Jablonec 1–0 Rangers", headline);
    }

    [Theory]
    [InlineData(34, null, "34'")]
    [InlineData(4502, null, "45+2'")]
    [InlineData(9003, null, "90+3'")]
    [InlineData(4500, null, "45'")]
    [InlineData(null, "34'", "34'")]
    [InlineData(null, "45+2'", "45+2'")]
    [InlineData(null, "90+3", "90+3'")]
    [InlineData(0, null, null)]
    [InlineData(null, null, null)]
    [InlineData(null, "HT", null)]
    [InlineData(null, "Live", null)]
    [InlineData(null, "0'", null)]
    [InlineData(-3, "FT", null)]
    public void GoalMinute_IsTheChipMinute_OrNullWhenUnknown(int? minute, string? status, string? expected)
    {
        // Arrange
        var game = new Game { Minute = minute, StatusText = status ?? string.Empty };

        // Act
        var label = MatchEventPresenter.GoalMinute(game);

        // Assert
        Assert.Equal(expected, label);
    }

    private static MatchEvent PenaltyGoalEvent(
        int regulationHome,
        int regulationAway,
        int penHome,
        int penAway)
    {
        var game = new Game
        {
            Home = "Jablonec",
            Away = "Rangers",
            League = "Cup Alpha",
            Start = new DateTime(2026, 8, 27, 19, 0, 0, DateTimeKind.Utc),
            HomeScore = regulationHome,
            AwayScore = regulationAway,
            PenaltyHomeScore = penHome,
            PenaltyAwayScore = penAway,
            IsFinished = true,
            StatusText = "Penalties",
        };
        // Detector stores shoot-out totals on the event score fields and sets IsPenaltyGoal.
        return new MatchEvent(MatchEventKind.Goal, game, penHome, penAway, GoalSide.Away, IsPenaltyGoal: true);
    }
}
