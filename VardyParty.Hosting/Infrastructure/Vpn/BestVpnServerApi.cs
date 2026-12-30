using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using VardyParty.Kernel;

namespace VardyParty.Hosting;

public interface IBestVpnServerApi
{
    /// <summary>The recommended server name, or null when there is none or it cannot be read.</summary>
    Task<string?> GetAsync(CancellationToken cancellationToken);
}

/// <summary>
/// <c>GET /api/vpn/best-server</c>: <c>{ "server": "&lt;name&gt;", "measuredAt": "&lt;UTC&gt;" }</c>, or 404
/// when none is set. Only the name is read; the API never supplies a key or an endpoint.
/// </summary>
public sealed class BestVpnServerApi(
    IHttpClientFactory factory,
    ILogger<BestVpnServerApi> logger,
    ChangeVersions? versions = null) : IBestVpnServerApi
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
                // 404 is an answer (none is set), and carries the version like any other (Client#455).
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    versions?.Report(response);
                }

                logger.LogDebug("No recommended VPN server ({Status})", (int)response.StatusCode);
                return null;
            }

            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("server", out var server)
                || server.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            versions?.Report(response);
            return server.GetString();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidOperationException)
        {
            logger.LogDebug(ex, "The recommended VPN server could not be read");
            return null;
        }
    }
}
