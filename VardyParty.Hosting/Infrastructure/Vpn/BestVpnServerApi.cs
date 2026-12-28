using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace VardyParty.Hosting;

public interface IBestVpnServerApi
{
    /// <summary>The server name recommended for this account, or null when there is none or it cannot be read.</summary>
    Task<string?> GetAsync(CancellationToken cancellationToken);
}

/// <summary>
/// <c>GET /api/vpn/best-server</c>: <c>{ "server": "&lt;name&gt;", "measuredAt": "&lt;UTC&gt;" }</c>, or 404
/// when none is set. Only the name is read; the API never supplies a key or an endpoint.
/// </summary>
public sealed class BestVpnServerApi(IHttpClientFactory factory, ILogger<BestVpnServerApi> logger) : IBestVpnServerApi
{
    public const string HttpName = "BestVpnServer";

    public const string Path = "api/vpn/best-server";

    public async Task<string?> GetAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var client = factory.CreateClient(HttpName);
            if (client.BaseAddress is null)
            {
                return null;
            }

            using var response = await client.GetAsync(Path, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("No recommended VPN server ({Status})", (int)response.StatusCode);
                return null;
            }

            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("server", out var server)
                && server.ValueKind == JsonValueKind.String
                    ? server.GetString()
                    : null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidOperationException)
        {
            logger.LogDebug(ex, "The recommended VPN server could not be read");
            return null;
        }
    }
}
