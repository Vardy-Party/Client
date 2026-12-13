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
/// <para>
/// A session cookie minted through one egress can be bound to that egress address, so the jar
/// is emptied whenever <see cref="IVpnClientTransport.Changed"/> fires (the VPN turned on or
/// off, or its exit changed): the new route starts a fresh session instead of replaying the
/// old one.
/// </para>
/// </summary>
public sealed class PlaybackCookieJar : IDisposable
{
    private readonly IVpnClientTransport? _transport;

    public PlaybackCookieJar(IVpnClientTransport? transport = null)
    {
        _transport = transport;
        if (_transport is not null)
            _transport.Changed += Clear;
    }

    public CookieContainer Container { get; } = new();

    /// <summary>Forgets every cookie. The container itself stays the same instance (handlers hold it).</summary>
    public void Clear()
    {
        foreach (Cookie cookie in Container.GetAllCookies())
            cookie.Expired = true;
    }

    public void Dispose()
    {
        if (_transport is not null)
            _transport.Changed -= Clear;
    }
}
