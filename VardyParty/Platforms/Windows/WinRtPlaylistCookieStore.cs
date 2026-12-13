using VardyParty.Playback;
using Windows.Web.Http;
using Windows.Web.Http.Filters;

namespace VardyParty.Platforms.Windows
{
    /// <summary>
    /// The WinRT cookie store <c>AdaptiveMediaSource</c> reads when it downloads variant and
    /// audio playlists. A one-line wrapper: what to seed is decided by <see cref="PlaylistCookieSeeder"/>.
    /// </summary>
    internal sealed class WinRtPlaylistCookieStore : IPlaylistCookieStore
    {
        // The cookie manager is process-wide and persists, so a seeded value must not outlive the
        // attach it was seeded for: it expires after this long (a source is built in seconds).
        internal static readonly TimeSpan SeedLifetime = TimeSpan.FromMinutes(10);

        // The cookie manager is process-wide; one filter is enough.
        private static readonly Lazy<HttpCookieManager> Manager = new(() => new HttpBaseProtocolFilter().CookieManager);

        public void Set(PlaybackCookieSeed seed)
            => Manager.Value.SetCookie(new HttpCookie(seed.Name, seed.Domain, seed.Path)
            {
                Value = seed.Value,
                Secure = seed.Secure,
                HttpOnly = seed.HttpOnly,
                Expires = DateTimeOffset.UtcNow + SeedLifetime
            });
    }
}
