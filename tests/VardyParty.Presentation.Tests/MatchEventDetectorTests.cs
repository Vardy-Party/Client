using System;
using System.Linq;
using VardyParty.Kernel;
using VardyParty.Presentation;
using Xunit;

namespace VardyParty.Presentation.Tests;

public class MatchEventDetectorTests
{
    private static Game LiveGame(string home, string away, int homeScore, int awayScore) => new()
    {
        Home = home,
        Away = away,
        Start = new DateTime(2026, 8, 26, 15, 0, 0, DateTimeKind.Utc),
        HomeScore = homeScore,
        AwayScore = awayScore,
        IsInProgress = true,
    };

    private static Game FinishedGame(string home, string away, int homeScore, int awayScore)
    {
        var game = LiveGame(home, away, homeScore, awayScore);
        game.IsInProgress = false;
        game.IsFinished = true;
        return game;
    }

    private static Game ExtraTimeGame(string home, string away, int homeScore, int awayScore)
    {
        var game = LiveGame(home, away, homeScore, awayScore);
        game.StatusText = "Extra time 98'";
        return game;
    }

    private static Game PenaltiesGame(string home, string away, int homeScore, int awayScore)
    {
        var game = LiveGame(home, away, homeScore, awayScore);
        game.StatusText = "Penalties";
        return game;
    }

    /// <summary>
    /// BBC-style shoot-out: FT chip / finished flag with a separate Penalties N-N line.
    /// </summary>
    private static Game FinishedWithPens(
        string home, string away, int homeScore, int awayScore, int penHome, int penAway)
    {
        var game = FinishedGame(home, away, homeScore, awayScore);
        game.StatusText = "FT";
        game.PenaltyHomeScore = penHome;
        game.PenaltyAwayScore = penAway;
        return game;
    }

    [Fact]
    public void Observe_FirstLoad_NeverRaises()
    {
        // Arrange: a live game already 2-1 when the app starts.
        var sut = new MatchEventDetector();

        // Act
        var events = sut.Observe(new[] { LiveGame("Home United", "Away City", 2, 1) });

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Observe_LiveScoreIncrease_RaisesGoalWithScoringContext()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 0, 0) });

        // Act
        var events = sut.Observe(new[] { LiveGame("Home United", "Away City", 1, 0) });

        // Assert
        var goal = Assert.Single(events);
        Assert.Equal(MatchEventKind.Goal, goal.Kind);
        Assert.False(goal.IsPenaltyGoal);
        Assert.Equal("Home United", goal.Game.Home);
        Assert.Equal(1, goal.HomeScore);
        Assert.Equal(0, goal.AwayScore);
        Assert.Equal(GoalSide.Home, goal.ScoringSide);
    }

    [Fact]
    public void Observe_AwayGoal_ReportsAwaySide()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 1, 0) });

        // Act
        var events = sut.Observe(new[] { LiveGame("Home United", "Away City", 1, 1) });

        // Assert
        var goal = Assert.Single(events);
        Assert.Equal(GoalSide.Away, goal.ScoringSide);
    }

    [Fact]
    public void Observe_BothScoresMoveInOneGap_ReportsBothSides()
    {
        // Arrange: a missed poll can carry two goals at once.
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 0, 0) });

        // Act
        var events = sut.Observe(new[] { LiveGame("Home United", "Away City", 1, 1) });

        // Assert
        var goal = Assert.Single(events);
        Assert.Equal(GoalSide.Both, goal.ScoringSide);
    }

    [Fact]
    public void Observe_UnchangedScore_DoesNotRaise()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 1, 1) });

        // Act
        var events = sut.Observe(new[] { LiveGame("Home United", "Away City", 1, 1) });

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Observe_GameAppearingMidUpdate_DoesNotRaise()
    {
        // Arrange: one game tracked, a second appears already 3-0.
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 0, 0) });

        // Act
        var events = sut.Observe(new[]
        {
            LiveGame("Home United", "Away City", 0, 0),
            LiveGame("Rovers", "Wanderers", 3, 0),
        });

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Observe_ScoreIncreaseOnFinishedGame_DoesNotRaise()
    {
        // Arrange: FT corrections must not fire the sting.
        var sut = new MatchEventDetector();
        sut.Observe(new[] { FinishedGame("Home United", "Away City", 1, 0) });

        // Act
        var events = sut.Observe(new[] { FinishedGame("Home United", "Away City", 2, 0) });

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Observe_ScoreCorrectionDownwards_DoesNotRaise()
    {
        // Arrange: VAR chalked one off.
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 2, 0) });

        // Act
        var events = sut.Observe(new[] { LiveGame("Home United", "Away City", 1, 0) });

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Observe_MultipleGoalsAcrossGames_RaisesForEach()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe(new[]
        {
            LiveGame("Home United", "Away City", 0, 0),
            LiveGame("Rovers", "Wanderers", 1, 1),
        });

        // Act
        var events = sut.Observe(new[]
        {
            LiveGame("Home United", "Away City", 1, 0),
            LiveGame("Rovers", "Wanderers", 1, 2),
        });

        // Assert
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(MatchEventKind.Goal, e.Kind));
    }

    [Fact]
    public void Observe_NullUpdate_ReturnsEmpty()
    {
        // Arrange
        var sut = new MatchEventDetector();

        // Act
        var events = sut.Observe(null);

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Reset_ForgetsObservations_SoReappearanceIsSilent()
    {
        // Arrange: track, reset (sign-out), then the game returns with more goals.
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 0, 0) });

        // Act
        sut.Reset();
        var events = sut.Observe(new[] { LiveGame("Home United", "Away City", 2, 0) });

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Observe_NullScoresTreatedAsZero_NoRaiseUntilRealGoal()
    {
        // Arrange: pre-enrichment games carry null scores.
        var sut = new MatchEventDetector();
        var pending = LiveGame("Home United", "Away City", 0, 0);
        pending.HomeScore = null;
        pending.AwayScore = null;
        sut.Observe(new[] { pending });

        // Act
        var events = sut.Observe(new[] { LiveGame("Home United", "Away City", 1, 0) });

        // Assert: null -> 1 is a genuine transition.
        Assert.Single(events);
    }

    [Fact]
    public void Observe_TransitionIntoExtraTime_RaisesExtraTimeEvent()
    {
        // Arrange: the game was observed live at 90'.
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 1, 1) });

        // Act
        var events = sut.Observe(new[] { ExtraTimeGame("Home United", "Away City", 1, 1) });

        // Assert
        var extraTime = Assert.Single(events);
        Assert.Equal(MatchEventKind.ExtraTime, extraTime.Kind);
        Assert.Null(extraTime.ScoringSide);
    }

    [Fact]
    public void Observe_FirstSightAlreadyInExtraTime_DoesNotRaise()
    {
        // Arrange & Act: a game appearing mid-extra-time must stay silent.
        var sut = new MatchEventDetector();
        var events = sut.Observe(new[] { ExtraTimeGame("Home United", "Away City", 1, 1) });

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Observe_StayingInExtraTime_RaisesOnlyOnce()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 1, 1) });
        sut.Observe(new[] { ExtraTimeGame("Home United", "Away City", 1, 1) });

        // Act: still in extra time on the next poll.
        var events = sut.Observe(new[] { ExtraTimeGame("Home United", "Away City", 1, 1) });

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Observe_TransitionIntoPenalties_RaisesPenaltiesEvent()
    {
        // Arrange: extra time finished level.
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 1, 1) });
        sut.Observe(new[] { ExtraTimeGame("Home United", "Away City", 1, 1) });

        // Act
        var events = sut.Observe(new[] { PenaltiesGame("Home United", "Away City", 1, 1) });

        // Assert
        var penalties = Assert.Single(events);
        Assert.Equal(MatchEventKind.Penalties, penalties.Kind);
    }

    [Fact]
    public void Observe_GoalDuringTransitionIntoExtraTime_RaisesBoth()
    {
        // Arrange: one poll gap carries a goal AND the phase transition.
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 1, 1) });

        // Act
        var events = sut.Observe(new[] { ExtraTimeGame("Home United", "Away City", 2, 1) });

        // Assert
        Assert.Equal(2, events.Count);
        Assert.Contains(events, e => e.Kind == MatchEventKind.Goal);
        Assert.Contains(events, e => e.Kind == MatchEventKind.ExtraTime);
    }

    [Fact]
    public void Observe_ExtraTimeGoal_RaisesGoalOnly()
    {
        // Arrange: already tracked in extra time.
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 1, 1) });
        sut.Observe(new[] { ExtraTimeGame("Home United", "Away City", 1, 1) });

        // Act
        var events = sut.Observe(new[] { ExtraTimeGame("Home United", "Away City", 2, 1) });

        // Assert
        var goal = Assert.Single(events);
        Assert.Equal(MatchEventKind.Goal, goal.Kind);
    }

    [Fact]
    public void Observe_PenaltyShootoutScoreChanges_DoNotRaiseExtraEvents()
    {
        // Arrange: shoot-out "scores" arriving as score updates must not
        // machine-gun goal stings once the Penalties transition fired — the
        // BBC feed keeps the 90/120-minute score during the shoot-out, so an
        // unchanged score with the Penalties status stays silent.
        var sut = new MatchEventDetector();
        sut.Observe(new[] { ExtraTimeGame("Home United", "Away City", 2, 2) });
        sut.Observe(new[] { PenaltiesGame("Home United", "Away City", 2, 2) });

        // Act
        var events = sut.Observe(new[] { PenaltiesGame("Home United", "Away City", 2, 2) });

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Observe_LiveToFullTime_RaisesFullTime()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 2, 1) });

        // Act
        var events = sut.Observe(new[] { FinishedGame("Home United", "Away City", 2, 1) });

        // Assert
        var fullTime = Assert.Single(events);
        Assert.Equal(MatchEventKind.FullTime, fullTime.Kind);
        Assert.Equal(2, fullTime.HomeScore);
        Assert.Equal(1, fullTime.AwayScore);
    }

    [Fact]
    public void Observe_PenaltiesToFullTime_RaisesFullTime()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe(new[] { PenaltiesGame("Home United", "Away City", 2, 2) });
        var finished = FinishedGame("Home United", "Away City", 2, 2);
        finished.PenaltyHomeScore = 5;
        finished.PenaltyAwayScore = 4;

        // Act
        var events = sut.Observe(new[] { finished });

        // Assert
        var fullTime = Assert.Single(events);
        Assert.Equal(MatchEventKind.FullTime, fullTime.Kind);
        Assert.Equal(5, fullTime.Game.PenaltyHomeScore);
        Assert.Equal(4, fullTime.Game.PenaltyAwayScore);
    }

    [Fact]
    public void Observe_ExtraTimeToFullTime_RaisesFullTime()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe(new[] { ExtraTimeGame("Home United", "Away City", 3, 2) });

        // Act
        var events = sut.Observe(new[] { FinishedGame("Home United", "Away City", 3, 2) });

        // Assert
        Assert.Equal(MatchEventKind.FullTime, Assert.Single(events).Kind);
    }

    [Fact]
    public void Observe_FirstSightAlreadyFullTime_DoesNotRaise()
    {
        // Arrange
        var sut = new MatchEventDetector();

        // Act
        var events = sut.Observe(new[] { FinishedGame("Home United", "Away City", 1, 0) });

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Observe_ScorelessFinished_DoesNotRaiseFullTime()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 0, 0) });
        var finished = FinishedGame("Home United", "Away City", 0, 0);
        finished.HomeScore = null;
        finished.AwayScore = null;

        // Act
        var events = sut.Observe(new[] { finished });

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Observe_StayingFullTime_RaisesOnlyOnce()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe(new[] { LiveGame("Home United", "Away City", 1, 0) });
        sut.Observe(new[] { FinishedGame("Home United", "Away City", 1, 0) });

        // Act
        var events = sut.Observe(new[] { FinishedGame("Home United", "Away City", 1, 0) });

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Observe_PenaltyScoreIncreaseOnFinishedGame_RaisesGoalHome()
    {
        // Arrange: FT 2-2 with Penalties 0-0 already seen; home converts.
        var sut = new MatchEventDetector();
        sut.Observe(new[] { FinishedWithPens("Home United", "Away City", 2, 2, 0, 0) });

        // Act
        var events = sut.Observe(new[] { FinishedWithPens("Home United", "Away City", 2, 2, 1, 0) });

        // Assert
        var goal = Assert.Single(events);
        Assert.Equal(MatchEventKind.Goal, goal.Kind);
        Assert.True(goal.IsPenaltyGoal);
        Assert.Equal(GoalSide.Home, goal.ScoringSide);
        Assert.Equal(1, goal.HomeScore);
        Assert.Equal(0, goal.AwayScore);
    }

    [Fact]
    public void Observe_PenaltyScoreIncreaseOnFinishedGame_RaisesGoalAway()
    {
        // Arrange: home already scored from the spot; away equalises.
        var sut = new MatchEventDetector();
        sut.Observe(new[] { FinishedWithPens("Home United", "Away City", 2, 2, 1, 0) });

        // Act
        var events = sut.Observe(new[] { FinishedWithPens("Home United", "Away City", 2, 2, 1, 1) });

        // Assert
        var goal = Assert.Single(events);
        Assert.Equal(MatchEventKind.Goal, goal.Kind);
        Assert.True(goal.IsPenaltyGoal);
        Assert.Equal(GoalSide.Away, goal.ScoringSide);
        Assert.Equal(1, goal.HomeScore);
        Assert.Equal(1, goal.AwayScore);
    }

    [Fact]
    public void Observe_FirstSightAlreadyInPenalties_DoesNotRaise()
    {
        // Arrange & Act: app opens mid-shoot-out at Penalties 2-1.
        var sut = new MatchEventDetector();
        var events = sut.Observe(new[] { FinishedWithPens("Home United", "Away City", 1, 1, 2, 1) });

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Observe_PenaltyScoreCorrectionDownwards_DoesNotRaise()
    {
        // Arrange: a retake or board correction drops a pen.
        var sut = new MatchEventDetector();
        sut.Observe(new[] { FinishedWithPens("Home United", "Away City", 2, 2, 2, 1) });

        // Act
        var events = sut.Observe(new[] { FinishedWithPens("Home United", "Away City", 2, 2, 1, 1) });

        // Assert
        Assert.Empty(events);
    }

    [Fact]
    public void Observe_FirstAppearanceOfPenScoreline_DoesNotRaise()
    {
        // Arrange: game was tracked through ET; first pen scoreline arrives already 1-0.
        var sut = new MatchEventDetector();
        sut.Observe(new[] { ExtraTimeGame("Home United", "Away City", 2, 2) });

        // Act
        var events = sut.Observe(new[] { FinishedWithPens("Home United", "Away City", 2, 2, 1, 0) });

        // Assert: establish baseline only — no goal until a later increase.
        Assert.DoesNotContain(events, e => e.Kind == MatchEventKind.Goal);
    }

    [Fact]
    public void Observe_BothPenaltyScoresMoveInOneGap_ReportsBothSides()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe(new[] { FinishedWithPens("Home United", "Away City", 1, 1, 0, 0) });

        // Act
        var events = sut.Observe(new[] { FinishedWithPens("Home United", "Away City", 1, 1, 1, 1) });

        // Assert
        var goal = Assert.Single(events);
        Assert.Equal(MatchEventKind.Goal, goal.Kind);
        Assert.Equal(GoalSide.Both, goal.ScoringSide);
    }

    // ---- Client#233: which team scored, and the minute ------------------------------------------------

    [Fact]
    public void Observe_HomeGoal_NamesTheHomeTeamAndTheMinute_FromScoreChangeToAlertText()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe([LiveGame("Northvale", "Eastmere", 0, 0)]);
        var next = LiveGame("Northvale", "Eastmere", 1, 0);
        next.Minute = 34;

        // Act
        var goal = Assert.Single(sut.Observe([next]));

        // Assert
        Assert.Equal(GoalSide.Home, goal.ScoringSide);
        Assert.Equal("34'", goal.MinuteLabel);
        Assert.Equal("GOAL 34'", MatchEventPresenter.AttributionLabel(goal));
        Assert.Equal("GOAL! Northvale scored (34') — Northvale 1–0 Eastmere", MatchEventPresenter.Headline(goal));
        Assert.Equal(["Northvale"], Highlighted(goal));
    }

    [Fact]
    public void Observe_AwayGoalInStoppageTime_NamesTheAwayTeamAndTheStoppageMinute()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe([LiveGame("Northvale", "Eastmere", 1, 1)]);
        var next = LiveGame("Northvale", "Eastmere", 1, 2);
        next.Minute = 4502;

        // Act
        var goal = Assert.Single(sut.Observe([next]));

        // Assert
        Assert.Equal("GOAL 45+2'", MatchEventPresenter.AttributionLabel(goal));
        Assert.Equal("GOAL! Eastmere scored (45+2') — Northvale 1–2 Eastmere", MatchEventPresenter.Headline(goal));
        Assert.Equal(["Eastmere"], Highlighted(goal));
    }

    [Fact]
    public void Observe_GoalWithNoMinuteKnown_OmitsTheMinuteCleanly()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe([LiveGame("Northvale", "Eastmere", 0, 0)]);

        // Act
        var goal = Assert.Single(sut.Observe([LiveGame("Northvale", "Eastmere", 0, 1)]));

        // Assert
        Assert.Null(goal.MinuteLabel);
        Assert.Equal("GOAL", MatchEventPresenter.AttributionLabel(goal));
        Assert.DoesNotContain("null", MatchEventPresenter.Headline(goal), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("0'", MatchEventPresenter.Headline(goal), StringComparison.Ordinal);
    }

    [Fact]
    public void Observe_TwoGoalsByOneSideInOnePoll_IsOneLineForThatTeam_NoDuplicates()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe([LiveGame("Northvale", "Eastmere", 0, 0)]);
        var next = LiveGame("Northvale", "Eastmere", 2, 0);
        next.Minute = 61;

        // Act
        var events = sut.Observe([next]);

        // Assert
        var goal = Assert.Single(events);
        Assert.Equal("GOAL 61'", MatchEventPresenter.AttributionLabel(goal));
        Assert.Equal("GOAL! Northvale scored (61') — Northvale 2–0 Eastmere", MatchEventPresenter.Headline(goal));
    }

    [Fact]
    public void Observe_BothSidesScoreInOnePoll_HighlightsBothNames()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe([LiveGame("Northvale", "Eastmere", 0, 0)]);

        // Act
        var goal = Assert.Single(sut.Observe([LiveGame("Northvale", "Eastmere", 1, 1)]));

        // Assert
        Assert.Equal("GOAL", MatchEventPresenter.AttributionLabel(goal));
        Assert.StartsWith("GOAL! Both teams scored", MatchEventPresenter.Headline(goal), StringComparison.Ordinal);
        Assert.Equal(["Northvale", "Eastmere"], Highlighted(goal));
    }

    [Fact]
    public void Observe_ADisallowedGoal_ScoreGoingDown_AnnouncesNoTeam()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe([LiveGame("Northvale", "Eastmere", 1, 0)]);

        // Act
        var afterVar = sut.Observe([LiveGame("Northvale", "Eastmere", 0, 0)]);

        // Assert
        Assert.Empty(afterVar);
    }

    [Fact]
    public void Observe_AGoalAfterADisallowedOne_IsAnnouncedForTheTeamThatScoredThen()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe([LiveGame("Northvale", "Eastmere", 1, 0)]);
        sut.Observe([LiveGame("Northvale", "Eastmere", 0, 0)]);
        var next = LiveGame("Northvale", "Eastmere", 0, 1);
        next.Minute = 70;

        // Act
        var goal = Assert.Single(sut.Observe([next]));

        // Assert
        Assert.Equal("GOAL 70'", MatchEventPresenter.AttributionLabel(goal));
    }

    [Fact]
    public void Observe_TheMinuteIsFixedAtDetection_NotReadAgainWhenTheAlertIsDrawn()
    {
        // Arrange
        var sut = new MatchEventDetector();
        sut.Observe([LiveGame("Northvale", "Eastmere", 0, 0)]);
        var scored = LiveGame("Northvale", "Eastmere", 1, 0);
        scored.Minute = 34;
        var goal = Assert.Single(sut.Observe([scored]));

        // Act — the same game object moves on before the toast is rendered
        scored.Minute = 70;
        scored.StatusText = "70'";

        // Assert
        Assert.Equal("34'", goal.MinuteLabel);
        Assert.Equal("GOAL 34'", MatchEventPresenter.AttributionLabel(goal));
    }

    private static System.Collections.Generic.IEnumerable<string> Highlighted(MatchEvent goal) =>
        MatchEventPresenter.ScorelineSegments(goal).Where(s => s.IsScorer).Select(s => s.Text);
}
