using VardyParty.Kernel;

namespace VardyParty.Catalog;

/// <summary>
/// The one place that builds the game list every head hands to
/// <see cref="ScoresTickerText"/>: the live API snapshot plus today's
/// remembered finished games. Platforms call this and only render.
/// </summary>
public static class ScoresTickerGames
{
    /// <summary>
    /// Live rows win: a remembered game whose fixture is already in
    /// <paramref name="live"/> is not added again.
    /// </summary>
    public static List<Game> WithFinishedToday(IEnumerable<Game> live, IEnumerable<Game>? finishedToday)
    {
        var merged = live.ToList();
        if (finishedToday is null)
        {
            return merged;
        }

        var keys = new HashSet<string>(merged.Select(g => g.FixtureKey), StringComparer.Ordinal);
        foreach (var game in finishedToday)
        {
            if (game is not null && keys.Add(game.FixtureKey))
            {
                merged.Add(game);
            }
        }

        return merged;
    }

    public static List<Game> ForTicker(IEnumerable<Game> live, IEnrichedGameService? service) =>
        WithFinishedToday(live, service?.GetFinishedTodayGames());
}
