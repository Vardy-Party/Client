using System;
using System.Linq;
using AutoFixture;
using VardyParty.TestSupport;
using VardyParty.Kernel;
using VardyParty.Presentation;
using Xunit;

namespace VardyParty.Presentation.Tests;

public sealed class MatchEventPresenterTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void Headline_Goal_ShowsScoreline()
    {
        // Arrange
        var matchEvent = Event(MatchEventKind.Goal, homeScore: 2, awayScore: 1) with { ScoringSide = GoalSide.Home, MinuteLabel = "34'" };

        // Act
        var headline = MatchEventPresenter.Headline(matchEvent);

        // Assert
        Assert.Equal("GOAL! Northvale scored (34') — Northvale 2–1 Eastmere", headline);
    }

    [Fact]
    public void Headline_PenaltyGoal_KeepsRegulationAndAppendsPens()
    {
        // Arrange
        var matchEvent = PenaltyGoalEvent(regulationHome: 2, regulationAway: 2, penHome: 1, penAway: 1);

        // Act
        var headline = MatchEventPresenter.Headline(matchEvent);

        // Assert
        Assert.Equal("PENALTY! Eastmere scored — Northvale 2–2 Eastmere (pens 1–1)", headline);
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

        Assert.Equal("EXTRA TIME — Northvale v Eastmere", MatchEventPresenter.Headline(matchEvent));
    }

    [Fact]
    public void Headline_Penalties_NamesTheFixture()
    {
        var matchEvent = Event(MatchEventKind.Penalties);

        Assert.Equal("PENALTIES — Northvale v Eastmere", MatchEventPresenter.Headline(matchEvent));
    }

    [Fact]
    public void Headline_FullTime_ShowsScoreline()
    {
        var matchEvent = Event(MatchEventKind.FullTime, homeScore: 2, awayScore: 1);

        Assert.Equal("FULL TIME — Northvale 2–1 Eastmere", MatchEventPresenter.Headline(matchEvent));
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

        Assert.Equal("FULL TIME — Northvale 2–2 Eastmere (5–4 pens)", MatchEventPresenter.Headline(matchEvent));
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

        Assert.Equal("Northvale 2–1 Eastmere", fixture);
    }

    [Theory]
    [InlineData(MatchEventKind.ExtraTime)]
    [InlineData(MatchEventKind.Penalties)]
    public void Fixture_NonGoal_NamesTheTeamsOnly(MatchEventKind kind)
    {
        Assert.Equal("Northvale v Eastmere", MatchEventPresenter.Fixture(Event(kind)));
    }

    [Fact]
    public void Kind_UnknownKind_IsNeutral_NotPenalties()
    {
        Assert.Equal("MATCH", MatchEventPresenter.Kind(Event((MatchEventKind)99)));
    }

    [Fact]
    public void Fixture_UnknownKind_NamesTheTeamsOnly()
    {
        Assert.Equal("Northvale v Eastmere", MatchEventPresenter.Fixture(Event((MatchEventKind)99)));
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

        Assert.Equal("Northvale 1–1 Eastmere", line);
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

        Assert.Equal("Northvale 1–1 Eastmere (4–3 pens)", line);
    }

    [Fact]
    public void Headline_UnknownKind_UsesNeutralKind()
    {
        Assert.Equal("MATCH — Northvale v Eastmere", MatchEventPresenter.Headline(Event((MatchEventKind)99)));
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
            Home = "Northvale",
            Away = "Eastmere",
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

    private MatchEvent GoalBy(GoalSide? side, string? minute = null, string home = "Northvale", string away = "Eastmere")
    {
        var game = _fixture.Build<Game>()
            .With(g => g.Home, home)
            .With(g => g.Away, away)
            .With(g => g.BBCHome, string.Empty)
            .With(g => g.BBCAway, string.Empty)
            .With(g => g.HomeScore, 1)
            .With(g => g.AwayScore, 0)
            .Create();
        return new MatchEvent(MatchEventKind.Goal, game, 1, 0, side, MinuteLabel: minute);
    }

    [Theory]
    [InlineData(GoalSide.Home, "34'", "GOAL 34'")]
    [InlineData(GoalSide.Away, "45+2'", "GOAL 45+2'")]
    [InlineData(GoalSide.Home, "90+3'", "GOAL 90+3'")]
    [InlineData(GoalSide.Away, null, "GOAL")]
    [InlineData(GoalSide.Home, "", "GOAL")]
    [InlineData(GoalSide.Both, "60'", "GOAL")]
    public void AttributionLabel_Goal_IsTheKindAndTheMinuteOnly(GoalSide? side, string? minute, string expected)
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
        // Arrange
        var matchEvent = Event(kind);

        // Act
        var label = MatchEventPresenter.AttributionLabel(matchEvent);

        // Assert
        Assert.Equal(expected, label);
    }

    [Fact]
    public void AttributionLabel_ShootoutGoal_IsJustPenalty()
    {
        // Arrange
        var matchEvent = PenaltyGoalEvent(regulationHome: 2, regulationAway: 2, penHome: 0, penAway: 1);

        // Act
        var label = MatchEventPresenter.AttributionLabel(matchEvent);

        // Assert
        Assert.Equal("PENALTY", label);
    }

    [Fact]
    public void Headline_ALongTeamName_IsEllipsized()
    {
        // Arrange
        var matchEvent = GoalBy(GoalSide.Home, "12'", home: "Fictional Athletic Association of the Northern Valley");

        // Act
        var headline = MatchEventPresenter.Headline(matchEvent);

        // Assert
        Assert.StartsWith("GOAL! Fictional Athletic As… scored (12')", headline, StringComparison.Ordinal);
        Assert.Equal(MatchEventPresenter.MaxTeamNameLength, MatchEventPresenter.ScoringTeam(matchEvent)!.Length);
    }

    [Fact]
    public void ScoringTeam_CutsOnTextElements_NeverSplittingASurrogatePairOrACombiningMark()
    {
        // Arrange — 30 emoji (surrogate pairs) and 30 "e" + combining acute accents
        var emoji = string.Concat(Enumerable.Repeat("\U0001F600", 30));
        var combining = string.Concat(Enumerable.Repeat("e\u0301", 30));

        // Act
        var cutEmoji = MatchEventPresenter.ScoringTeam(GoalBy(GoalSide.Home, home: emoji))!;
        var cutCombining = MatchEventPresenter.ScoringTeam(GoalBy(GoalSide.Home, home: combining))!;

        // Assert
        Assert.Equal(string.Concat(Enumerable.Repeat("\U0001F600", MatchEventPresenter.MaxTeamNameLength - 1)) + "…", cutEmoji);
        Assert.Equal(string.Concat(Enumerable.Repeat("e\u0301", MatchEventPresenter.MaxTeamNameLength - 1)) + "…", cutCombining);
    }

    [Theory]
    [InlineData(GoalSide.Home, "   ", "Home")]
    [InlineData(GoalSide.Away, "", "Away")]
    public void ScoringTeam_ABlankTeamName_FallsBack(GoalSide side, string blankName, string expected)
    {
        // Arrange
        var matchEvent = GoalBy(side, "34'", home: blankName, away: blankName);

        // Act
        var team = MatchEventPresenter.ScoringTeam(matchEvent);

        // Assert
        Assert.Equal(expected, team);
    }

    [Theory]
    [InlineData(GoalSide.Home, "34'", "GOAL! Northvale scored (34') — Northvale 1–0 Eastmere")]
    [InlineData(GoalSide.Away, null, "GOAL! Eastmere scored — Northvale 1–0 Eastmere")]
    [InlineData(GoalSide.Both, "60'", "GOAL! Both teams scored — Northvale 1–0 Eastmere")]
    [InlineData(null, "60'", "GOAL — Northvale 1–0 Eastmere")]
    public void Headline_Goal_AgreesWithTheAttributionLabelAboutTeamAndMinute(GoalSide? side, string? minute, string expected)
    {
        // Arrange
        var matchEvent = GoalBy(side, minute);

        // Act
        var headline = MatchEventPresenter.Headline(matchEvent);

        // Assert — both teams / unknown side carry no minute in the headline, as in the label
        Assert.Equal(expected, headline);
    }

    [Fact]
    public void BannerPrefix_Goal_IsTheAttributionAlone_OtherEventsKeepTheLeague()
    {
        // Arrange
        var goal = GoalBy(GoalSide.Home, "34'");
        goal.Game.League = "Cup Alpha";
        var extraTime = Event(MatchEventKind.ExtraTime);

        // Act
        var goalPrefix = MatchEventPresenter.BannerPrefix(goal);
        var extraTimePrefix = MatchEventPresenter.BannerPrefix(extraTime);

        // Assert
        Assert.Equal("GOAL 34'", goalPrefix);
        Assert.Equal("EXTRA TIME · Cup Alpha", extraTimePrefix);
    }

    [Theory]
    [InlineData(GoalSide.Home, "Northvale")]
    [InlineData(GoalSide.Away, "Eastmere")]
    [InlineData(GoalSide.Both, "Northvale|Eastmere")]
    [InlineData(null, "")]
    public void ScorelineSegments_Goal_MarksOnlyTheScoringNames(GoalSide? side, string expected)
    {
        // Arrange
        var matchEvent = GoalBy(side);

        // Act
        var segments = MatchEventPresenter.ScorelineSegments(matchEvent);

        // Assert
        Assert.Equal(expected, string.Join("|", segments.Where(s => s.IsScorer).Select(s => s.Text)));
        Assert.Equal("Northvale 1–0 Eastmere", string.Concat(segments.Select(s => s.Text)));
    }

    [Fact]
    public void ScorelineSegments_ShootoutGoal_MarksTheSideAndKeepsThePensSuffixPlain()
    {
        // Arrange
        var matchEvent = PenaltyGoalEvent(regulationHome: 2, regulationAway: 2, penHome: 0, penAway: 1);

        // Act
        var segments = MatchEventPresenter.ScorelineSegments(matchEvent);

        // Assert
        Assert.Equal("Eastmere", Assert.Single(segments, s => s.IsScorer).Text);
        Assert.Equal("Northvale 2–2 Eastmere (pens 0–1)", MatchEventPresenter.Scoreline(matchEvent));
    }

    [Theory]
    [InlineData(MatchEventKind.ExtraTime)]
    [InlineData(MatchEventKind.Penalties)]
    [InlineData(MatchEventKind.FullTime)]
    public void FixtureSegments_OtherEvents_MarkNothingAndMatchTheFixture(MatchEventKind kind)
    {
        // Arrange
        var matchEvent = Event(kind);

        // Act
        var segments = MatchEventPresenter.FixtureSegments(matchEvent);

        // Assert
        Assert.DoesNotContain(segments, s => s.IsScorer);
        Assert.Equal(MatchEventPresenter.Fixture(matchEvent), string.Concat(segments.Select(s => s.Text)));
    }

    [Theory]
    [InlineData(0x12, 0x18, 0x2A, 0x42)] // homepage toast, under a white team tint (the lightest a team colour can make it)
    [InlineData(0x10, 0x15, 0x21, 0x00)] // Android and Windows banners
    public void ScorerHighlight_IsReadableOnTheBanner_AndIsNotTheWhiteOfTheOtherName(int r, int g, int b, int whiteTint)
    {
        // Arrange
        var background = Luminance(Blend(r, whiteTint), Blend(g, whiteTint), Blend(b, whiteTint));
        var rgb = Convert.FromHexString(MatchEventPresenter.ScorerHighlightColor.AsSpan(1));

        // Act
        var highlight = Luminance(rgb[0], rgb[1], rgb[2]);

        // Assert — 4.5:1 is the WCAG floor for text; the blue channel is what tells gold from white
        Assert.True((highlight + 0.05) / (background + 0.05) >= 4.5);
        Assert.True(rgb[2] < 0x80);

        static double Blend(int channel, int alpha) => channel + (255 - channel) * (alpha / 255.0);

        static double Luminance(double red, double green, double blue)
        {
            static double Linear(double c) =>
                c / 255 <= 0.04045 ? c / 255 / 12.92 : Math.Pow((c / 255 + 0.055) / 1.055, 2.4);
            return 0.2126 * Linear(red) + 0.7152 * Linear(green) + 0.0722 * Linear(blue);
        }
    }

    private static MatchEvent PenaltyGoalEvent(
        int regulationHome,
        int regulationAway,
        int penHome,
        int penAway)
    {
        var game = new Game
        {
            Home = "Northvale",
            Away = "Eastmere",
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
