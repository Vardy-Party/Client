using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VardyParty.Ports;
using VardyParty.Streaming;

namespace VardyParty.Hosting;

/// <summary>
/// Runs <see cref="ILocalLanPlayService.RediscoverAsync"/> on a short-lived play client,
/// the same way <see cref="LocalLanDnsNotifier"/> borrows one, so a singleton view model
/// never holds the typed <see cref="HttpClient"/>. The play client is transient, but the endpoint
/// it forgets and learns is the app-wide one (<c>V2HarvestHub</c> singleton), so the resolver,
/// <c>ApiService</c> and the prewarmer see the result too. Discovery pins on first use (see
/// <see cref="ILocalServiceRediscovery"/>).
/// </summary>
public sealed class LocalServiceRediscovery(
    IServiceScopeFactory scopes,
    ILogger<LocalServiceRediscovery> logger) : ILocalServiceRediscovery
{
    public async Task<bool> RediscoverAsync(CancellationToken cancellationToken = default)
    {
        using var scope = scopes.CreateScope();
        var play = scope.ServiceProvider.GetRequiredService<ILocalLanPlayService>();
        var url = await play.RediscoverAsync(cancellationToken).ConfigureAwait(false);
        var found = !string.IsNullOrWhiteSpace(url);
        logger.LogInformation("[LocalLanPlay] Rediscovery after a trust reset {Outcome}", found ? "found a local-service" : "found nothing");
        return found;
    }
}
