using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace VardyParty.Hosting;

/// <summary>
/// Accepts a Bearer at the LAN exit proxy only when LocalService accepts it
/// as a signed-in stream-viewer (the same Auth0 gate as <c>GET /vpn</c>).
/// The tunnel token is not an accepted credential on this listener.
/// </summary>
public sealed class LocalServiceVpnProxyAuthenticator(IHttpClientFactory http, IVpnDirectory directory)
    : IVpnProxyAuthenticator
{
    public const string HttpName = "VpnProxyAuth";
    internal static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _acceptedUntil = new();

    public async Task<bool> AcceptAsync(string bearer, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(bearer))
        {
            return false;
        }

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bearer)));
        if (_acceptedUntil.TryGetValue(key, out var until) && until > DateTimeOffset.UtcNow)
        {
            return true;
        }

        var baseUrl = directory.ServiceBaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return false;
        }

        try
        {
            var client = http.CreateClient(HttpName);
            using var request = new HttpRequestMessage(HttpMethod.Get, Combine(baseUrl, "/vpn"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return false;
            }

            _acceptedUntil[key] = DateTimeOffset.UtcNow + CacheDuration;
            return true;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested is false)
        {
            return false;
        }
    }

    private static Uri Combine(string baseUrl, string path)
    {
        var root = baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/";
        return new Uri(new Uri(root, UriKind.Absolute), path.TrimStart('/'));
    }
}
