using VardyParty.Kernel;

namespace VardyParty.Presentation;

/// <summary>A piece of a toast's fixture line; <see cref="IsScorer"/> marks the name of a team that has just scored.</summary>
public sealed record FixtureSegment(string Text, bool IsScorer = false);

/// <summary>
/// Display strings for a <see cref="MatchEvent"/>: the toast headline gives
/// the sting its visual attribution (field report: "3 notes, no idea what it
/// means"). Pure and unit-testable.
/// </summary>
public static class MatchEventPresenter
{
    /// <summary>
    /// The scoring team's name on every head: gold, at least 4.5:1 against the banner background even under the
    /// lightest team-colour tint, and clearly not the white of the other name.
    /// </summary>
    public const string ScorerHighlightColor = "#FFD54F";

    /// <summary>
    /// "GOAL — Home United 2–1 Away City" / "EXTRA TIME — Home United v Away
    /// City" / "PENALTIES — Home United v Away City" / "FULL TIME — Home United
    /// 2–2 Away City (5–4 pens)".
    /// </summary>
    public static string Headline(MatchEvent matchEvent) =>
        matchEvent.Kind == MatchEventKind.Goal
            ? GoalHeadline(matchEvent)
            : $"{Kind(matchEvent)} — {Fixture(matchEvent)}";

    private static string GoalHeadline(MatchEvent matchEvent)
    {
        var scoredBy = ScoredBy(matchEvent);
        return scoredBy.Length == 0
            ? $"{Kind(matchEvent)} — {Fixture(matchEvent)}"
            : $"{Kind(matchEvent)}! {scoredBy} — {Fixture(matchEvent)}";
    }

    /// <summary>The longest team name shown in a goal line, counted in text elements; longer names end in an ellipsis.</summary>
    public const int MaxTeamNameLength = 22;

    /// <summary>
    /// The goal attribution, the same text on every head: "GOAL 34'" (the minute at detection), or just "GOAL" when the
    /// minute is unknown or both scores moved in one update (a missed update makes the minute unreliable). The scoring
    /// team is not named again: it is highlighted in the fixture (<see cref="ScorelineSegments"/>), so the toast adds as
    /// little to read as it can. Any other event is just its kind.
    /// </summary>
    public static string AttributionLabel(MatchEvent matchEvent)
    {
        var kind = Kind(matchEvent);
        return matchEvent.Kind != MatchEventKind.Goal
               || matchEvent.ScoringSide == GoalSide.Both
               || string.IsNullOrEmpty(matchEvent.MinuteLabel)
            ? kind
            : $"{kind} {matchEvent.MinuteLabel}";
    }

    /// <summary>
    /// The text in front of the fixture on the in-player banners. A goal is its attribution alone, without the league;
    /// every other event keeps "KIND · league".
    /// </summary>
    public static string BannerPrefix(MatchEvent matchEvent) =>
        matchEvent.Kind == MatchEventKind.Goal
            ? AttributionLabel(matchEvent)
            : $"{Kind(matchEvent)} · {matchEvent.Game.DisplayLeague}";

    /// <summary>"Home United scored (34')", "Home United scored", "Both teams scored", or no text when the side is unknown.</summary>
    private static string ScoredBy(MatchEvent matchEvent)
    {
        if (matchEvent.ScoringSide == GoalSide.Both)
            return "Both teams scored";

        var team = ScoringTeam(matchEvent);
        if (team is null)
            return string.Empty;

        var minute = string.IsNullOrEmpty(matchEvent.MinuteLabel) ? "" : $" ({matchEvent.MinuteLabel})";
        return $"{team} scored{minute}";
    }

    /// <summary>
    /// The team whose score rose (home or away, by which score increased), ellipsized to
    /// <see cref="MaxTeamNameLength"/> text elements; "Home" / "Away" when the name is blank; null when both moved in
    /// one update or the side is unknown.
    /// </summary>
    public static string? ScoringTeam(MatchEvent matchEvent) => matchEvent.ScoringSide switch
    {
        GoalSide.Home => Ellipsize(matchEvent.Game.DisplayHome, "Home"),
        GoalSide.Away => Ellipsize(matchEvent.Game.DisplayAway, "Away"),
        _ => null,
    };

    private static string Ellipsize(string? name, string blankFallback)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return blankFallback;

        // Cut on text elements, not UTF-16 units, so a surrogate pair or a letter with its combining marks is never split.
        var info = new System.Globalization.StringInfo(trimmed);
        return info.LengthInTextElements <= MaxTeamNameLength
            ? trimmed
            : info.SubstringByTextElements(0, MaxTeamNameLength - 1).TrimEnd() + "…";
    }
    /// <summary>
    /// "GOAL" / "PENALTY" / "EXTRA TIME" / "PENALTIES" / "FULL TIME"; a neutral
    /// "MATCH" for any kind added later, so a new event can never masquerade as
    /// an existing one.
    /// </summary>
    public static string Kind(MatchEvent matchEvent) => matchEvent.Kind switch
    {
        MatchEventKind.Goal when matchEvent.IsPenaltyGoal => "PENALTY",
        MatchEventKind.Goal => "GOAL",
        MatchEventKind.ExtraTime => "EXTRA TIME",
        MatchEventKind.Penalties => "PENALTIES",
        MatchEventKind.FullTime => "FULL TIME",
        _ => "MATCH",
    };

    /// <summary>
    /// The fixture alone, home team FIRST and away team LAST: "Home United
    /// 2–1 Away City" / "Home United v Away City". Banners sit the home badge
    /// immediately before this text and the away badge immediately after it,
    /// so each badge is next to its own team (the kind label goes elsewhere).
    /// </summary>
    /// <remarks>
    /// Homepage-toast wording: the score for a goal or full time, "v" otherwise.
    /// In-player banners use <see cref="Scoreline"/>.
    /// </remarks>
    public static string Fixture(MatchEvent matchEvent) => Join(FixtureSegments(matchEvent));

    /// <summary><see cref="Fixture"/> in parts, so the homepage toast can colour the scoring team's name.</summary>
    public static IReadOnlyList<FixtureSegment> FixtureSegments(MatchEvent matchEvent) => matchEvent.Kind switch
    {
        MatchEventKind.Goal or MatchEventKind.FullTime => ScorelineSegments(matchEvent),
        _ => [new FixtureSegment(Versus(matchEvent))],
    };

    /// <summary>
    /// "Home United 1–1 Away City" for EVERY kind - the in-player banners
    /// (Android, Windows) have always shown the score for extra time and
    /// penalties too. Home team first, away team last. Penalty-shoot-out
    /// goals keep the regulation score and append <c>(pens H–A)</c>. Full time
    /// appends <c> (H–A pens)</c> when both shoot-out scores are present.
    /// </summary>
    public static string Scoreline(MatchEvent matchEvent) => Join(ScorelineSegments(matchEvent));

    /// <summary>
    /// <see cref="Scoreline"/> in parts: home name, score, away name and any shoot-out suffix. The name of a team whose
    /// score rose is marked (<see cref="FixtureSegment.IsScorer"/>), both names when both moved in one update.
    /// </summary>
    public static IReadOnlyList<FixtureSegment> ScorelineSegments(MatchEvent matchEvent)
    {
        var game = matchEvent.Game;
        var goalBy = matchEvent.Kind == MatchEventKind.Goal ? matchEvent.ScoringSide : null;

        string score;
        var suffix = string.Empty;
        if (matchEvent.IsPenaltyGoal)
        {
            var regulationHome = game.HomeScore?.ToString() ?? "-";
            var regulationAway = game.AwayScore?.ToString() ?? "-";
            score = $" {regulationHome}–{regulationAway} ";
            suffix = $" (pens {matchEvent.HomeScore}–{matchEvent.AwayScore})";
        }
        else
        {
            score = $" {matchEvent.HomeScore}–{matchEvent.AwayScore} ";
            if (matchEvent.Kind == MatchEventKind.FullTime
                && game.PenaltyHomeScore is { } penHome
                && game.PenaltyAwayScore is { } penAway)
            {
                suffix = $" ({penHome}–{penAway} pens)";
            }
        }

        List<FixtureSegment> segments =
        [
            new(game.DisplayHome, goalBy is GoalSide.Home or GoalSide.Both),
            new(score),
            new(game.DisplayAway, goalBy is GoalSide.Away or GoalSide.Both),
        ];
        if (suffix.Length > 0)
            segments.Add(new FixtureSegment(suffix));

        return segments;
    }

    private static string Join(IReadOnlyList<FixtureSegment> segments) =>
        string.Concat(segments.Select(s => s.Text));

    private static string Versus(MatchEvent matchEvent) =>
        $"{matchEvent.Game.DisplayHome} v {matchEvent.Game.DisplayAway}";

    /// <summary>League name for the toast's attribution line.</summary>
    public static string LeagueName(MatchEvent matchEvent) =>
        string.IsNullOrWhiteSpace(matchEvent.Game.DisplayLeague)
            ? HomeRowsBuilder.FallbackLeague
            : matchEvent.Game.DisplayLeague;
}
