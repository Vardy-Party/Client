using System.Net;

namespace VardyParty.Hosting;

/// <summary>
/// The one cookie jar behind <see cref="PlaybackHttpClients.Media"/>. A playlist host that
/// gates its variant and audio playlists behind a session cookie (a redirect that sets
/// <c>cookieCheck</c>, then <c>hlsSession</c>) hands that cookie to this client when the
/// manifest is fetched. Windows' AdaptiveMediaSource then downloads the variant playlists
/// with its own network stack, so the player copies these cookies into its cookie store
/// before it opens the source. The jar is shared across handler rotations (a VPN toggle,
/// the factory's handler lifetime) so a session cookie is not lost with an old handler.
/// </summary>
public sealed class PlaybackCookieJar
{
    public CookieContainer Container { get; } = new();
}
