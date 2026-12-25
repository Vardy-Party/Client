using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;
using VardyParty.Ports;

namespace VardyParty.Streaming;

public class StreamHealthService(
    HttpClient httpClient,
    IOptions<APISettings> apiSettings,
    IStreamHealthDataCollectionPreferencesStore dataCollectionPreferences,
    ILogger<StreamHealthService> logger,
    StreamOutcomeHistory? outcomeHistory = null,
    LocalServiceConnection? connection = null) : IStreamHealthService
{
    private readonly string? _baseUrl = apiSettings.Value.HeadlessBaseUrl?.TrimEnd('/') ?? string.Empty;
    private readonly TimeSpan _recommendationsTimeout = TimeSpan.FromSeconds(10);

    public async Task<RecommendationResponse?> GetRecommendationsAsync(
        string league,
        string homeTeam,
        string awayTeam,
        CancellationToken cancellationToken = default)
    {
        var url = $"{_baseUrl}/{Uri.EscapeDataString(league)}/{BuildMatchSegment(homeTeam, awayTeam)}/recommendations";

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(_recommendationsTimeout);
            var response = await httpClient.GetAsync(url, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    logger.LogWarning("[StreamHealth] Unauthorized (401) fetching recommendations for {League} {Home} vs {Away}. User authentication required.", league, homeTeam, awayTeam);
                }
                else if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    logger.LogWarning("[StreamHealth] Forbidden (403) fetching recommendations for {League} {Home} vs {Away}. Stream viewer permission required.", league, homeTeam, awayTeam);
                }
                else
                {
                    logger.LogWarning("[StreamHealth] HTTP {StatusCode} fetching recommendations for {League} {Home} vs {Away}", response.StatusCode, league, homeTeam, awayTeam);
                }
                return null;
            }

            var recommendations = response.Content != null
                ? await response.Content.ReadFromJsonAsync<RecommendationResponse>(cts.Token)
                : null;
            logger.LogInformation(
                "[StreamHealth] Recommendations for {League} {Home} vs {Away}: {Summary}",
                league,
                homeTeam,
                awayTeam,
                RecommendationLogFormatter.Format(recommendations));
            return recommendations;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[StreamHealth] Failed to fetch recommendations for {League} {Home} vs {Away}",
                league, homeTeam, awayTeam);
            return null;
        }
    }

    public async Task ReportHealthAsync(
        string league,
        string homeTeam,
        string awayTeam,
        StreamHealthReport report,
        CancellationToken cancellationToken = default)
    {
        // Explicit in-player "Report bad stream" must still POST when privacy is OFF.
        // Only anonymous/automatic working/failed/buffering telemetry is gated.
        // This device's own find-streams memory (known working first). Local only,
        // so it is kept whatever the data-collection opt-in says.
        outcomeHistory?.Record(
            StreamOutcomeHistory.MatchKey(league, homeTeam, awayTeam),
            report.StreamUrl,
            report.StreamName,
            report.Status,
            // CLI-RB-02: the route the verdict was taken on. With Use VPN on, play is via the
            // exit or fails closed, so a verdict then is a VPN verdict.
            connection?.WantsVpn);

        var isUserReport = string.Equals(report.Status, "user-report", StringComparison.Ordinal);
        if (!isUserReport && !dataCollectionPreferences.LoadStreamHealthDataCollectionEnabled())
        {
            logger.LogDebug("[StreamHealth] Skipping health report — data collection opt-in is off");
            return;
        }

        var url = $"{_baseUrl}/{Uri.EscapeDataString(league)}/{BuildMatchSegment(homeTeam, awayTeam)}/health";

        try
        {
            var options = new JsonSerializerOptions
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                WriteIndented = false
            };

            var json = JsonSerializer.Serialize(report, options);

            logger.LogInformation("[StreamHealth] POSTing to {Url}", url);
            logger.LogInformation("[StreamHealth] Request body: {Json}", json);
            logger.LogInformation("[StreamHealth] Request body length: {Length} bytes",
                Encoding.UTF8.GetByteCount(json));

            var content = new StringContent(json, Encoding.UTF8, "application/json");

            logger.LogInformation("[StreamHealth] Content-Type: {ContentType}",
                content.Headers.ContentType?.ToString());

            var response = await httpClient.PostAsync(url, content, cancellationToken);

            logger.LogInformation("[StreamHealth] Response status: {StatusCode}", response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                var responseContent = response.Content != null
                    ? await response.Content.ReadAsStringAsync(cancellationToken)
                    : string.Empty;
                logger.LogWarning(
                    "[StreamHealth] Health report FAILED. Status: {StatusCode}, Response: {ResponseContent}",
                    response.StatusCode,
                    responseContent);
                // The viewer asked for this report, so the caller must hear that it was refused.
                if (isUserReport)
                    throw new HttpRequestException(
                        $"Stream report refused: {(int)response.StatusCode}", null, response.StatusCode);
            }
            else
            {
                logger.LogInformation("[StreamHealth] Health report SUCCESS");
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[StreamHealth] Failed to report stream health");
            // Automatic telemetry stays quiet; a viewer's report does not.
            if (isUserReport)
                throw;
        }
    }

    public async Task<StreamStatsResponse?> GetStatsAsync(
        string league,
        string homeTeam,
        string awayTeam,
        CancellationToken cancellationToken = default)
    {
        var url = $"{_baseUrl}/{Uri.EscapeDataString(league)}/{BuildMatchSegment(homeTeam, awayTeam)}/stats";

        try
        {
            var response = await httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    logger.LogWarning("[StreamHealth] Unauthorized (401) fetching stats for {League} {Home} vs {Away}. User authentication required.", league, homeTeam, awayTeam);
                }
                else if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    logger.LogWarning("[StreamHealth] Forbidden (403) fetching stats for {League} {Home} vs {Away}. Stream viewer permission required.", league, homeTeam, awayTeam);
                }
                else
                {
                    logger.LogWarning("[StreamHealth] HTTP {StatusCode} fetching stats for {League} {Home} vs {Away}", response.StatusCode, league, homeTeam, awayTeam);
                }
                return null;
            }

            return response.Content != null
                ? await response.Content.ReadFromJsonAsync<StreamStatsResponse>(cancellationToken)
                : null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[StreamHealth] Failed to fetch stats for {League} {Home} vs {Away}", league,
                homeTeam, awayTeam);
            return null;
        }
    }

    private static string BuildMatchSegment(string homeTeam, string awayTeam)
    {
        return $"{Uri.EscapeDataString(homeTeam)}{Uri.EscapeDataString(" v ")}{Uri.EscapeDataString(awayTeam)}";
    }
}