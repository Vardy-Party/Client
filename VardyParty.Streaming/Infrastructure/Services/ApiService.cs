using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VardyParty.Catalog;
using VardyParty.Kernel;
using Stream = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming;

public class ApiService(
    HttpClient httpClient,
    ILogger<ApiService> logger,
    ILocalLanPlayService localLanPlayService,
    IOptions<GamesApiSettings> gamesApiSettings,
    IOptions<APISettings> apiSettings,
    ChangeVersions? changeVersions = null) : IApiService, IGamesCatalogApi
{
    private readonly string _baseUrl = apiSettings.Value.HeadlessBaseUrl?.TrimEnd('/') ?? string.Empty;
    private readonly TimeSpan _callTimeout = TimeSpan.FromSeconds(gamesApiSettings.Value?.CallTimeoutSeconds ?? 45);

    private readonly int _maxRetries = gamesApiSettings.Value?.MaxRetries ?? 2;

    public async Task<StreamResponse?> GetStreamsAsync(string league, string homeTeam, string awayTeam,
        bool forceRefresh = false)
    {
        try
        {
            var url =
                $"{_baseUrl}/{Uri.EscapeDataString(league)}/{Uri.EscapeDataString(homeTeam)}{Uri.EscapeDataString(" v ")}{Uri.EscapeDataString(awayTeam)}";
            var response = await FetchWithRetriesAsync<StreamResponse>(url);
            return response;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error fetching streams for {Home} vs {Away}", homeTeam, awayTeam);
            return null;
        }
    }

    public Task<M3U8Response?> GetM3U8UrlAsync(string streamUrl, CancellationToken cancellationToken = default) =>
        GetM3U8UrlAsync(streamUrl, playerStreamName: null, cancellationToken);

    public Task<M3U8Response?> GetM3U8UrlAsync(
        string streamUrl,
        string? playerStreamName,
        CancellationToken cancellationToken = default) =>
        GetM3U8UrlAsync(streamUrl, playerStreamName, resolutionStrategy: null, source: null, cancellationToken);

    public async Task<M3U8Response?> GetM3U8UrlAsync(
        string streamUrl,
        string? playerStreamName,
        string? resolutionStrategy,
        string? source,
        CancellationToken cancellationToken = default)
    {
        try
        {
            logger.LogInformation("[Api] Fetching M3U8 from local LAN service for source {Url}{StreamSuffix}",
                streamUrl,
                string.IsNullOrWhiteSpace(playerStreamName) ? "" : $" (stream={playerStreamName})");
            var result = await localLanPlayService.ResolveM3U8UrlAsync(
                streamUrl,
                playerStreamName,
                resolutionStrategy,
                source,
                cancellationToken);
            if (!string.IsNullOrEmpty(result?.Url))
            {
                logger.LogInformation("[Api] M3U8 fetched for {Url}", streamUrl);
            }
            else
            {
                logger.LogWarning("[Api] Local LAN service returned no m3u8 URL for {Url}", streamUrl);
            }
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (LocalServiceUnavailableException ex)
        {
            // The service gave no verdict (unreachable, our timeout, its own
            // error, MP disabled, auth). Returning null here used to read as
            // "no playlist", so a blip failed the first start and reported the
            // stream. Callers retry or defer on this instead.
            logger.LogWarning("[Api] Local service unavailable ({Reason}) fetching M3U8 for {Url}: {Message}",
                ex.Reason, streamUrl, ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Api] Failed to fetch M3U8 for {Url}", streamUrl);
            return null;
        }
    }

    public async Task<string?> ResolveM3U8ForPlaybackAsync(
        Stream stream,
        string refererUrl,
        CancellationToken cancellationToken = default)
    {
        try
        {
            logger.LogInformation("[Api] Resolving m3u8 for playback: {Channel}", stream.Channel);
            var playerStreamName = EnrichedStreamM3U8Apply.PlayerStreamNameForPlayback(stream);
            var m3u8Response = await GetM3U8UrlAsync(
                stream.Url,
                playerStreamName,
                stream.ResolutionStrategy,
                stream.Source,
                cancellationToken);

            if (m3u8Response != null && !string.IsNullOrEmpty(m3u8Response.Url))
            {
                logger.LogInformation("[Api] Successfully resolved m3u8 for playback: {Channel}", stream.Channel);
                return m3u8Response.Url;
            }

            logger.LogWarning("[Api] No m3u8 URL returned for playback resolution: {Channel}", stream.Channel);
            return null;
        }
        catch (LocalServiceUnavailableException)
        {
            // Infrastructure, not the stream: let the caller decide.
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Api] Failed to resolve m3u8 for playback: {Channel}", stream.Channel);
            return null;
        }
    }

    public async Task<Dictionary<string, List<Game>>> GetAllGamesAsync(bool forceRefresh = false)
    {
        try
        {
            var url = $"{_baseUrl}/new";
            logger.LogInformation("[Api] GetAllGamesAsync fetching from {Url}", url);
            var attempt = 0;
            var delay = TimeSpan.FromSeconds(1);
            Exception? lastException = null;

            while (true)
            {
                attempt++;
                try
                {
                    using var cts = new CancellationTokenSource(_callTimeout);
                    var response = await httpClient.GetAsync(url, cts.Token);

                    if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        // The API answers 404 when its catalog is empty (e.g. late
                        // night, all matches finished) — a semantic "no games",
                        // not a failure. Deliver an empty board, never retry.
                        logger.LogInformation("[Api] Games catalog is empty (404) — returning an empty board");
                        changeVersions?.Report(response);
                        return new Dictionary<string, List<Game>>();
                    }

                    if (response.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        // 401 is a dead session, not an empty catalog. An empty
                        // dictionary is what a genuine 404 night looks like, and
                        // the homepage renders that as "no games".
                        logger.LogWarning("[Api] Received 401 Unauthorized for {Url} - user not authenticated or token expired, aborting without retry", url);
                        throw new ApiUnauthorizedException(
                            $"Games catalog returned 401 Unauthorized for {url}");
                    }

                    if (response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        // 403 is a missing role, not an empty catalog. An empty
                        // dictionary is what a genuine 404 night looks like.
                        logger.LogWarning("[Api] Received 403 Forbidden for {Url} - user lacks stream-viewer role or permissions, aborting without retry", url);
                        throw new ApiForbiddenException(
                            $"Games catalog returned 403 Forbidden for {url}");
                    }

                    response.EnsureSuccessStatusCode();
                    var json = response.Content != null
                        ? await response.Content.ReadAsStringAsync(cts.Token)
                        : string.Empty;
                    if (string.IsNullOrWhiteSpace(json))
                    {
                        logger.LogWarning("[Api] GetAllGamesAsync received empty response body from {Url}", url);
                        return new Dictionary<string, List<Game>>();
                    }

                    var parsed = JsonSerializer.Deserialize<Dictionary<string, List<Game>>>(json,
                        new JsonSerializerOptions
                        {
                            PropertyNameCaseInsensitive = true
                        }) ?? new Dictionary<string, List<Game>>();

                    NormalizeGames(parsed);
                    // Only an answer the app can use counts as seen (Client#455).
                    changeVersions?.Report(response);

                    var total = parsed.Values.Sum(list => list?.Count ?? 0);
                    logger.LogInformation("[Api] Fetched {Count} games", total);
                    return parsed;
                }
                catch (ApiUnauthorizedException)
                {
                    throw;
                }
                catch (ApiForbiddenException)
                {
                    throw;
                }
                catch (HttpRequestException ex) when (attempt <= _maxRetries &&
                                                      IsSystemDownStatus(ex.StatusCode))
                {
                    logger.LogWarning(ex, "[Api] Attempt {Attempt} failed with HTTP {StatusCode}, retrying...", attempt, (int)ex.StatusCode!.Value);
                    lastException = ex;
                    await Task.Delay(delay);
                    delay = TimeSpan.FromSeconds(delay.TotalSeconds * 2);
                }
                catch (HttpRequestException ex) when (IsSystemDownStatus(ex.StatusCode))
                {
                    var code = (int)ex.StatusCode!.Value;
                    logger.LogError(ex, "[Api] Failed to fetch games after {Attempt} attempts - HTTP {StatusCode}", attempt, code);
                    throw new ApiSystemDownException($"Games API returned HTTP {code} after all retries", ex);
                }
                catch (Exception ex) when (attempt <= _maxRetries)
                {
                    logger.LogWarning(ex, "[Api] Attempt {Attempt} failed, retrying...", attempt);
                    lastException = ex;
                    await Task.Delay(delay);
                    delay = TimeSpan.FromSeconds(delay.TotalSeconds * 2);
                }
                catch (Exception ex) when (NetworkFailure.IsUnreachable(ex))
                {
                    // Not an empty night: nothing answered. An empty board here
                    // is what the homepage renders as "no games" while the
                    // service is simply unreachable (for example a blocked
                    // VPN route). Surface it so the caller keeps its board
                    // and shows a banner.
                    logger.LogError(ex, "[Api] Games API unreachable after {Attempt} attempts", attempt);
                    throw new ApiUnreachableException("Games API could not be reached after all retries", ex);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "[Api] Failed to fetch games");
                    return new Dictionary<string, List<Game>>();
                }
            }
        }
        catch (ApiSystemDownException)
        {
            // Re-throw to allow caller to handle
            throw;
        }
        catch (ApiUnreachableException)
        {
            throw;
        }
        catch (ApiUnauthorizedException)
        {
            throw;
        }
        catch (ApiForbiddenException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Api] GetAllGamesAsync error");
            return new Dictionary<string, List<Game>>();
        }
    }

    private async Task<T?> FetchWithRetriesAsync<T>(string url) where T : class
    {
        var attempt = 0;
        var delay = TimeSpan.FromSeconds(1);

        while (true)
        {
            attempt++;
            try
            {
                using var cts = new CancellationTokenSource(_callTimeout);
                var response = await httpClient.GetAsync(url, cts.Token);

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    // Do not retry on 401 - credentials/authorization issue needs user action
                    logger.LogWarning("[Api] Received 401 Unauthorized for {Url} - aborting without retry", url);
                    return null;
                }

                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    // Do not retry on 403 - permissions issue needs user action
                    logger.LogWarning("[Api] Received 403 Forbidden for {Url} - aborting without retry", url);
                    return null;
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    // 404 is a semantic answer from this API (no streams / no games
                    // for the request), never transient — retrying cannot change it.
                    logger.LogInformation("[Api] 404 Not Found for {Url} - not retrying", url);
                    return null;
                }

                if (response.IsSuccessStatusCode)
                {
                    if (response.Content == null) return null;
                    return await response.Content.ReadFromJsonAsync<T>(cts.Token);
                }

                // For non-success status codes, throw to be handled by retry logic below
                throw new HttpRequestException($"Request failed with status code {response.StatusCode}", null,
                    response.StatusCode);
            }
            catch (JsonException ex)
            {
                // A malformed payload is deterministic — retrying the same bytes cannot succeed.
                logger.LogError(ex, "[Api] Non-retryable JSON parse failure for {Url} on attempt {Attempt}", url,
                    attempt);
                return null;
            }
            catch (Exception ex) when (attempt <= _maxRetries)
            {
                // If exception was due to 401, do not retry (HttpRequestException may carry StatusCode)
                if (ex is HttpRequestException httpEx && httpEx.StatusCode == HttpStatusCode.Unauthorized)
                {
                    logger.LogWarning(ex, "[Api] Received 401 Unauthorized for {Url} - aborting without retry", url);
                    return null;
                }

                logger.LogWarning(ex, "[Api] Attempt {Attempt} failed for {Url}, retrying...", attempt, url);
                await Task.Delay(delay);
                delay = TimeSpan.FromSeconds(delay.TotalSeconds * 2);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[Api] Failed to fetch {Url} after {Attempt} attempts", url, attempt);
                return null;
            }
        }
    }

    private static bool IsSystemDownStatus(HttpStatusCode? statusCode) =>
        statusCode is HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    /// <summary>
    /// The games API emits Z-suffixed UTC timestamps, so <see cref="Game.Start"/>
    /// normally arrives as <see cref="DateTimeKind.Utc"/> already. Insurance for
    /// the other kinds: Unspecified is stamped as UTC (the wire value IS UTC —
    /// running it through ToUniversalTime would wrongly apply the device offset),
    /// and Local is converted. Public static so tests can pin this contract.
    /// </summary>
    public static void NormalizeGames(Dictionary<string, List<Game>> dict)
    {
        foreach (var kvp in dict)
        {
            var leagueKey = kvp.Key;
            if (kvp.Value == null) continue;
            foreach (var g in kvp.Value)
            {
                if (string.IsNullOrEmpty(g.ApiLeague)) g.ApiLeague = leagueKey;
                if (string.IsNullOrEmpty(g.League)) g.League = leagueKey;
                if (g.Start.Kind == DateTimeKind.Unspecified)
                {
                    g.Start = DateTime.SpecifyKind(g.Start, DateTimeKind.Utc);
                }
                else if (g.Start.Kind == DateTimeKind.Local)
                {
                    g.Start = g.Start.ToUniversalTime();
                }
            }
        }
    }
}