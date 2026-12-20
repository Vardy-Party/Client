using VardyParty.Kernel;

namespace VardyParty.Catalog;

/// <summary>
/// The one place that builds the game list every head hands to
/// <see cref="ScoresTickerText"/>: the live API snapshot plus today's
/// remembered finished games. Platforms call this and only render.
/// See "Scores ticker modes" in <c>docs/STREAM_PLAYBACK_RULES.md</c> for what
/// Finished means, the day boundary and the restart caveat.
/// </summary>
public static class ScoresTickerGames
{
    /// <summary>
    /// Keys that identify one match. The raw API pair is always present; once BBC
    /// has enriched the row, the BBC pair is added too, so an API team relabel
    /// between polls still resolves to the same match.
    /// </summary>
    public static IReadOnlyList<string> IdentityKeys(Game game)
    {
        var keys = new List<string>(2) { game.FixtureKey };
        if (!string.IsNullOrWhiteSpace(game.BBCHome) && !string.IsNullOrWhiteSpace(game.BBCAway))
        {
            keys.Add("BBC:" + GameMatcher.BuildFixtureKey(game.BBCHome, game.BBCAway));
        }

        return keys;
    }

    /// <summary>
    /// Live rows win: a remembered game whose match is already in
    /// <paramref name="live"/> (by raw or BBC identity) is not added again. The
    /// games are shared with the matcher, which updates them in place; treat them
    /// as read-only snapshots.
    /// </summary>
    public static List<Game> WithFinishedToday(IEnumerable<Game> live, IEnumerable<Game>? finishedToday)
    {
        var merged = live.ToList();
        if (finishedToday is null)
        {
            return merged;
        }

        var seen = new HashSet<string>(merged.SelectMany(IdentityKeys), StringComparer.Ordinal);
        foreach (var game in finishedToday)
        {
            if (game is null)
            {
                continue;
            }

            var keys = IdentityKeys(game);
            if (keys.Any(seen.Contains))
            {
                continue;
            }

            seen.UnionWith(keys);
            merged.Add(game);
        }

        return merged;
    }

    public static List<Game> ForTicker(IEnumerable<Game> live, IEnrichedGameService? service) =>
        WithFinishedToday(live, service?.GetFinishedTodayGames());
}
