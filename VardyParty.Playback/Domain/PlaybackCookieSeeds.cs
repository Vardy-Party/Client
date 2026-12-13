using System.Net;

namespace VardyParty.Playback;

/// <summary>One cookie a player's own network stack should send for a playlist host.</summary>
public sealed record PlaybackCookieSeed(
    string Name,
    string Value,
    string Domain,
    string Path,
    bool Secure,
    bool HttpOnly);

/// <summary>
/// Cookies to hand to an engine that fetches playlists with its own network stack.
/// Windows <c>AdaptiveMediaSource.CreateFromStreamAsync</c> is given the master playlist
/// the managed client already fetched, then downloads the variant and audio playlists
/// itself, outside the managed client's cookie jar and headers. A host that gates those
/// playlists behind a session cookie (a <c>cookieCheck</c> redirect, then
/// <c>hlsSession</c>) answered that request with a 401 JSON body, which AMS reported as
/// <c>ManifestParseFailure</c>. Seeding the cookies first lets the same request through.
/// <para>
/// Sources, later wins by name: the row's <c>Cookie</c> request header (LocalService
/// <c>/play</c> / harvest), then the cookies the managed client's jar holds for the manifest
/// URL (they were just minted by that host, so they are the fresher ones).
/// </para>
/// </summary>
public static class PlaybackCookieSeeds
{
    public static IReadOnlyList<PlaybackCookieSeed> Collect(
        Uri manifestUri,
        IReadOnlyDictionary<string, string>? rowHeaders,
        IEnumerable<Cookie>? jarCookies)
    {
        ArgumentNullException.ThrowIfNull(manifestUri);

        var host = manifestUri.Host;
        var secure = manifestUri.Scheme == Uri.UriSchemeHttps;
        var byName = new Dictionary<string, PlaybackCookieSeed>(StringComparer.Ordinal);

        if (rowHeaders is not null)
        {
            foreach (var pair in rowHeaders)
            {
                if (!pair.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var (name, value) in ParseCookieHeader(pair.Value))
                    byName[name] = new PlaybackCookieSeed(name, value, host, "/", secure, HttpOnly: false);
            }
        }

        if (jarCookies is not null)
        {
            foreach (var cookie in jarCookies)
            {
                if (cookie.Expired || string.IsNullOrEmpty(cookie.Name))
                    continue;
                var domain = string.IsNullOrWhiteSpace(cookie.Domain) ? host : cookie.Domain.TrimStart('.');
                byName[cookie.Name] = new PlaybackCookieSeed(
                    cookie.Name,
                    cookie.Value,
                    domain,
                    string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path,
                    cookie.Secure,
                    cookie.HttpOnly);
            }
        }

        return [.. byName.Values];
    }

    /// <summary>Parses a request <c>Cookie</c> header ("a=b; c=d") into name/value pairs.</summary>
    public static IEnumerable<(string Name, string Value)> ParseCookieHeader(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            yield break;

        foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
                continue;
            var name = part[..eq].Trim();
            if (name.Length == 0)
                continue;
            yield return (name, part[(eq + 1)..].Trim());
        }
    }
}
