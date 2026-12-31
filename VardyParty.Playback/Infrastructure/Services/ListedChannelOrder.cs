using VardyParty.Kernel;

namespace VardyParty.Playback;

/// <summary>
/// The channel order of the last game searched, so that a search of it after an exit change can
/// follow it (docs/STREAM_PLAYBACK_RULES.md "Exit changes", Client#505). A channel is given as its
/// catalog rows (page and chip): the visible one first, then those hidden behind it.
/// Not thread safe: the pool calls it under its own lock.
/// </summary>
internal sealed class ListedChannelOrder
{
    /// <summary>A row in no listed channel: after all of them.</summary>
    private static readonly (int Place, int Rank) Unlisted = (int.MaxValue, int.MaxValue);

    /// <summary>The rank of the row a channel showed; the rows it hid share its place behind it.</summary>
    private const int Shown = 0;

    private const int Hidden = 1;

    private readonly Dictionary<string, (int Place, int Rank)> _places = new(StringComparer.OrdinalIgnoreCase);
    private (string League, string Home, string Away) _game;
    private int _exit;
    private int _nextPlace;
    private bool _replace;

    /// <summary>The search under way follows the listed order.</summary>
    public bool IsFollowing { get; private set; }

    /// <summary>
    /// A search of the game listed last, after the exit changed, follows that list; so does every
    /// later search of it. Any other search numbers its channels as they are found.
    /// </summary>
    public void Begin((string League, string Home, string Away) game, int exit)
    {
        if (game != _game)
        {
            Forget();
            IsFollowing = false;
        }
        else if (exit != _exit)
        {
            IsFollowing = _places.Count > 0;
        }

        _game = game;
        _exit = exit;
        // A search that does not follow the old list replaces it, but only once it has found something.
        _replace = !IsFollowing;
    }

    /// <summary>
    /// The channel's place in the list, and its rank among the channels sharing that place; after
    /// all of them when it was not in it.
    /// </summary>
    public (int Place, int Rank) PlaceOf(IEnumerable<Kernel.Stream> channel)
    {
        var best = Unlisted;
        foreach (var row in channel)
        {
            if (CatalogRowIdentity.Key(row) is { } key
                && _places.TryGetValue(key, out var listed)
                && listed.CompareTo(best) < 0)
            {
                best = listed;
            }
        }

        return best;
    }

    /// <summary>
    /// Records a channel the search lists: every row of it takes its place, the visible one (first)
    /// ahead of the others. A row last seen hidden stays behind while it answers on its own, so
    /// that it does not take the number of the row it hid behind. Channels dropped since keep
    /// their place.
    /// </summary>
    public void Note(IReadOnlyList<Kernel.Stream> channel)
    {
        if (channel.Count == 0)
            return;

        if (_replace)
        {
            Forget();
            _replace = false;
        }

        var keys = channel.Select(CatalogRowIdentity.Key).ToList();
        var known = keys.Select(key => key is not null && _places.TryGetValue(key, out var listed) ? listed : Unlisted)
            .ToList();
        var place = known.Min(row => row.Place);
        if (place == Unlisted.Place)
            place = _nextPlace++;
        var rank = keys.Count > 0 && known[0].Rank == Hidden && !known.Any(row => row.Rank == Shown)
            ? Hidden
            : Shown;

        for (var i = keys.Count - 1; i >= 0; i--)
        {
            if (keys[i] is { } key)
                _places[key] = (place, i == 0 ? rank : Hidden);
        }
    }

    private void Forget()
    {
        _places.Clear();
        _nextPlace = 0;
    }
}
