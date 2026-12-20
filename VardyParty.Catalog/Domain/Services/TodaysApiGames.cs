using VardyParty.Kernel;

namespace VardyParty.Catalog;

/// <summary>
/// Remembers every game the API listed during the current BBC-window day, keyed
/// by <see cref="Game.FixtureKey"/> (the same identity as
/// <see cref="FinishedGameGrace"/>). The API drops a match once it finishes, so
/// the Finished ticker needs this memory to keep a game seen today. Games the
/// API never listed are never added. The set clears when the BBC-window day
/// rolls over. In memory only: a restart forgets earlier finishes.
/// </summary>
/// <remarks>
/// A game from last night that the API still lists just after a rollover is
/// remembered as today's until the next rollover (the API drops finished games,
/// so this is rare). The stored games are the same instances the matcher updates
/// in place, so readers must treat what they get as read-only snapshots; the
/// live rows have the same exposure.
/// </remarks>
public sealed class TodaysApiGames
{
    private readonly Dictionary<string, Game> _games = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private DateOnly _day;

    /// <summary>
    /// Record the games the API lists now (the newest instance wins) and return
    /// the remembered games the API no longer lists. The caller keeps enriching
    /// those with BBC so a late full time still gets its score and status.
    /// </summary>
    public IReadOnlyList<Game> Observe(IEnumerable<Game> listed, DateTime utcNow)
    {
        lock (_gate)
        {
            var day = BbcFixtureSchedule.GetWindowDay(utcNow);
            if (day != _day)
            {
                _games.Clear();
                _day = day;
            }

            var listedKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var game in listed)
            {
                if (game is null)
                {
                    continue;
                }

                var key = game.FixtureKey;
                listedKeys.Add(key);
                _games[key] = game;
            }

            return _games
                .Where(pair => !listedKeys.Contains(pair.Key))
                .Select(pair => pair.Value)
                .ToList();
        }
    }

    /// <summary>
    /// Remembered games that are finished with a score now, whether or not the
    /// API still lists them. Empty once the day has rolled over.
    /// </summary>
    public IReadOnlyList<Game> FinishedWithScore(DateTime utcNow)
    {
        lock (_gate)
        {
            if (BbcFixtureSchedule.GetWindowDay(utcNow) != _day)
            {
                return [];
            }

            // Newest first, so when the API relabelled a team between polls the newer
            // row wins and the match is not listed twice.
            return ScoresTickerGames.WithFinishedToday(
                [],
                _games.Values.Reverse().Where(ScoresTickerPolicy.IsFinishedWithScore));
        }
    }
}
