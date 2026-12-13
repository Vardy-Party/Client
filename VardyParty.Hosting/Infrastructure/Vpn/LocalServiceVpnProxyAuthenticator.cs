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
/// <para>
/// The proxy is reachable by any LAN peer, so this check is bounded: one
/// LocalService request per distinct bearer at a time (single-flight), accepted
/// bearers are cached briefly, denials are cached for a few seconds, and the
/// cache is size-capped and pruned.
/// </para>
/// </summary>
public sealed class LocalServiceVpnProxyAuthenticator : IVpnProxyAuthenticator
{
    public const string HttpName = "VpnProxyAuth";
    internal static readonly TimeSpan AcceptCacheDuration = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan DenyCacheDuration = TimeSpan.FromSeconds(5);
    internal const int MaxCacheEntries = 1024;
    internal const int MaxBearerChars = 4096;

    private readonly IHttpClientFactory _http;
    private readonly IVpnDirectory _directory;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> _inFlight = new();

    public LocalServiceVpnProxyAuthenticator(IHttpClientFactory http, IVpnDirectory directory)
        : this(http, directory, TimeProvider.System)
    {
    }

    internal LocalServiceVpnProxyAuthenticator(IHttpClientFactory http, IVpnDirectory directory, TimeProvider time)
    {
        _http = http;
        _directory = directory;
        _time = time;
    }

    internal int CacheCount => _cache.Count;

    public async Task<bool> AcceptAsync(string bearer, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(bearer) || bearer.Length > MaxBearerChars)
        {
            return false;
        }

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bearer)));
        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(key, out var cached) && cached.Until > now)
        {
            return cached.Accepted;
        }

        // Shared by every concurrent caller with this bearer. The request is not tied to
        // one caller's token, so a caller that gives up does not fail the others.
        var flight = _inFlight.GetOrAdd(key, k => new Lazy<Task<bool>>(() => ValidateAsync(k, bearer)));
        try
        {
            return await flight.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (flight.IsValueCreated && flight.Value.IsCompleted)
            {
                _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<bool>>>(key, flight));
            }
        }
    }

    private async Task<bool> ValidateAsync(string key, string bearer)
    {
        var accepted = await CheckWithLocalServiceAsync(bearer).ConfigureAwait(false);
        Remember(key, accepted);
        return accepted;
    }

    private async Task<bool> CheckWithLocalServiceAsync(string bearer)
    {
        var baseUrl = _directory.ServiceBaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return false;
        }

        try
        {
            var client = _http.CreateClient(HttpName);
            using var request = new HttpRequestMessage(HttpMethod.Get, Combine(baseUrl, "/vpn"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
                .ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.OK;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return false;
        }
    }

    private void Remember(string key, bool accepted)
    {
        var now = _time.GetUtcNow();
        if (_cache.Count >= MaxCacheEntries)
        {
            foreach (var pair in _cache)
            {
                if (pair.Value.Until <= now)
                {
                    _cache.TryRemove(pair.Key, out _);
                }
            }

            if (_cache.Count >= MaxCacheEntries)
            {
                // Still full of live entries: do not grow. The single-flight still bounds the load.
                return;
            }
        }

        _cache[key] = new CacheEntry(accepted, now + (accepted ? AcceptCacheDuration : DenyCacheDuration));
    }

    private static Uri Combine(string baseUrl, string path)
    {
        var root = baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/";
        return new Uri(new Uri(root, UriKind.Absolute), path.TrimStart('/'));
    }

    private readonly record struct CacheEntry(bool Accepted, DateTimeOffset Until);
}
