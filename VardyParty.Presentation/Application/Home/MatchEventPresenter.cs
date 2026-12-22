using VardyParty.Kernel;

namespace VardyParty.Presentation;

/// <summary>
/// Display strings for a <see cref="MatchEvent"/>: the toast headline gives
/// the sting its visual attribution (field report: "3 notes, no idea what it
/// means"). Pure and unit-testable.
/// </summary>
public static class MatchEventPresenter
{
    /// <summary>
    /// "GOAL — Home United 2–1 Away City" / "EXTRA TIME — Home United v Away
    /// City" / "PENALTIES — Home United v Away City" / "FULL TIME — Home United
    /// 2–2 Away City (5–4 pens)".
    /// </summary>
    public static string Headline(MatchEvent matchEvent) =>
        matchEvent.Kind == MatchEventKind.Goal
            ? $"{Kind(matchEvent)}! {ScoredBy(matchEvent)} — {Fixture(matchEvent)}"
            : $"{Kind(matchEvent)} — {Fixture(matchEvent)}";

    /// <summary>The longest team name shown in a goal line; longer names end in an ellipsis.</summary>
    public const int MaxTeamNameLength = 22;

    /// <summary>
    /// The goal toast's attribution: "GOAL · Home United 34'" (the side whose score rose, then the minute
    /// when known); "GOAL · both teams" when both scores moved in one update; just the kind for any other
    /// event. The same text on every head.
    /// </summary>
    public static string AttributionLabel(MatchEvent matchEvent) =>
        matchEvent.Kind == MatchEventKind.Goal
            ? $"{Kind(matchEvent)} · {GoalDetail(matchEvent)}"
            : Kind(matchEvent);

    /// <summary>"Home United 34'", "Home United" when the minute is unknown, "both teams" when both moved.</summary>
    public static string GoalDetail(MatchEvent matchEvent)
    {
        var team = ScoringTeam(matchEvent);
        if (team is null)
            return "both teams";

        return string.IsNullOrEmpty(matchEvent.MinuteLabel) ? team : $"{team} {matchEvent.MinuteLabel}";
    }

    /// <summary>"Home United scored (34')" / "Home United scored" / "both teams scored".</summary>
    private static string ScoredBy(MatchEvent matchEvent)
    {
        var team = ScoringTeam(matchEvent) ?? "Both teams";
        var minute = string.IsNullOrEmpty(matchEvent.MinuteLabel) ? "" : $" ({matchEvent.MinuteLabel})";
        return $"{team} scored{minute}";
    }

    /// <summary>
    /// The team whose score rose (home or away, by which score increased), ellipsized to
    /// <see cref="MaxTeamNameLength"/>; null when both moved in one update or the side is unknown.
    /// </summary>
    public static string? ScoringTeam(MatchEvent matchEvent) => matchEvent.ScoringSide switch
    {
        GoalSide.Home => Ellipsize(matchEvent.Game.DisplayHome),
        GoalSide.Away => Ellipsize(matchEvent.Game.DisplayAway),
        _ => null,
    };

    /// <summary>
    /// The match minute of a goal as the chip shows it: "34'", "45+2'"; null when the game carries no minute
    /// (never "0'" or "null"). Reads <see cref="Game.Minute"/> (4502 = 45+2) then a "34'" / "90+3'" status text.
    /// </summary>
    public static string? GoalMinute(Game game)
    {
        if (game.Minute is { } minute and > 0)
        {
            if (minute >= 1000)
            {
                var extra = minute % 100;
                return extra > 0 ? $"{minute / 100}+{extra}'" : $"{minute / 100}'";
            }

            return $"{minute}'";
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            game.StatusText ?? string.Empty, @"^\s*(?<base>[1-9]\d{0,2})(?:\s*\+\s*(?<extra>[1-9]\d?))?\s*'?\s*$");
        if (!match.Success)
            return null;

        return match.Groups["extra"].Success
            ? $"{match.Groups["base"].Value}+{match.Groups["extra"].Value}'"
            : $"{match.Groups["base"].Value}'";
    }

    private static string Ellipsize(string name)
    {
        var trimmed = name.Trim();
        return trimmed.Length <= MaxTeamNameLength ? trimmed : trimmed[..(MaxTeamNameLength - 1)].TrimEnd() + "…";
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
    public static string Fixture(MatchEvent matchEvent) => matchEvent.Kind switch
    {
        MatchEventKind.Goal or MatchEventKind.FullTime => Scoreline(matchEvent),
        MatchEventKind.ExtraTime or MatchEventKind.Penalties => Versus(matchEvent),
        _ => Versus(matchEvent),
    };

    /// <summary>
    /// "Home United 1–1 Away City" for EVERY kind - the in-player banners
    /// (Android, Windows) have always shown the score for extra time and
    /// penalties too. Home team first, away team last. Penalty-shoot-out
    /// goals keep the regulation score and append <c>(pens H–A)</c>. Full time
    /// appends <c> (H–A pens)</c> when both shoot-out scores are present.
    /// </summary>
    public static string Scoreline(MatchEvent matchEvent)
    {
        var game = matchEvent.Game;
        if (matchEvent.IsPenaltyGoal)
        {
            var regulationHome = game.HomeScore?.ToString() ?? "-";
            var regulationAway = game.AwayScore?.ToString() ?? "-";
            return $"{game.DisplayHome} {regulationHome}–{regulationAway} {game.DisplayAway} (pens {matchEvent.HomeScore}–{matchEvent.AwayScore})";
        }

        var line = $"{game.DisplayHome} {matchEvent.HomeScore}–{matchEvent.AwayScore} {game.DisplayAway}";
        if (matchEvent.Kind == MatchEventKind.FullTime
            && game.PenaltyHomeScore is { } penHome
            && game.PenaltyAwayScore is { } penAway)
        {
            line += $" ({penHome}–{penAway} pens)";
        }

        return line;
    }

    private static string Versus(MatchEvent matchEvent) =>
        $"{matchEvent.Game.DisplayHome} v {matchEvent.Game.DisplayAway}";

    /// <summary>League name for the toast's attribution line.</summary>
    public static string LeagueName(MatchEvent matchEvent) =>
        string.IsNullOrWhiteSpace(matchEvent.Game.DisplayLeague)
            ? HomeRowsBuilder.FallbackLeague
            : matchEvent.Game.DisplayLeague;
}
