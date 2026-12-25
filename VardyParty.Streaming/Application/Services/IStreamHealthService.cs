using VardyParty.Kernel;

namespace VardyParty.Streaming;

public interface IStreamHealthService
{
    Task<RecommendationResponse?> GetRecommendationsAsync(
        string league,
        string homeTeam,
        string awayTeam,
        CancellationToken cancellationToken = default);

    /// <remarks>
    /// Automatic telemetry never throws. A <c>user-report</c> throws when the POST is refused or
    /// fails, so the player does not claim it was sent.
    /// </remarks>
    Task ReportHealthAsync(
        string league,
        string homeTeam,
        string awayTeam,
        StreamHealthReport report,
        CancellationToken cancellationToken = default);

    Task<StreamStatsResponse?> GetStatsAsync(
        string league,
        string homeTeam,
        string awayTeam,
        CancellationToken cancellationToken = default);
}