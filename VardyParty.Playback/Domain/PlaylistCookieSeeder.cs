using System.Net;

namespace VardyParty.Playback;

/// <summary>
/// The cookie store of an engine that fetches playlists with its own network stack
/// (Windows: <c>HttpBaseProtocolFilter().CookieManager</c>). The adapter stays a one-line
/// wrapper; everything that decides what goes in lives in <see cref="PlaylistCookieSeeder"/>.
/// </summary>
public interface IPlaylistCookieStore
{
    void Set(PlaybackCookieSeed seed);
}

/// <summary>How many cookies reached the engine's store, and how many it refused.</summary>
public readonly record struct PlaylistCookieSeedResult(int Seeded, int Failed)
{
    public int Total => Seeded + Failed;
}

/// <summary>
/// Copies the cookies a manifest host handed the managed client (and any row
/// <c>Cookie</c> header) into the engine's own store, so its variant and audio playlist
/// requests carry them. Best effort per cookie: a store that refuses one (oversize value,
/// bad domain) must not stop the others or the attach, and values are never reported,
/// only counts.
/// </summary>
public static class PlaylistCookieSeeder
{
    public static PlaylistCookieSeedResult Seed(
        Uri manifestUri,
        IReadOnlyDictionary<string, string>? rowHeaders,
        IEnumerable<Cookie>? jarCookies,
        IPlaylistCookieStore store)
    {
        ArgumentNullException.ThrowIfNull(manifestUri);
        ArgumentNullException.ThrowIfNull(store);

        var seeded = 0;
        var failed = 0;
        foreach (var seed in PlaybackCookieSeeds.Collect(manifestUri, rowHeaders, jarCookies))
        {
            try
            {
                store.Set(seed);
                seeded++;
            }
            catch
            {
                failed++;
            }
        }

        return new PlaylistCookieSeedResult(seeded, failed);
    }
}
