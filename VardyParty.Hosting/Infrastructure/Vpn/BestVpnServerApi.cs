using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using VardyParty.Kernel;

namespace VardyParty.Hosting;

/// <summary>
/// One answer: the recommended server name (null when there is none or it cannot be read) and the
/// change version the answer carried (0 when it carried none, Client#455). <see cref="Unread"/> marks a
/// request that got no answer at all, as opposed to one that names no server.
/// </summary>
public readonly record struct BestVpnServerAnswer(string? Server, long Version = 0, bool Unread = false)
{
    public static BestVpnServerAnswer NotRead => new(null, Unread: true);
}

public interface IBestVpnServerApi
{
    Task<BestVpnServerAnswer> GetAsync(CancellationToken cancellationToken);
}

/// <summary>
/// <c>GET /api/vpn/best-server</c>: <c>{ "server": "&lt;name&gt;", "measuredAt": "&lt;UTC&gt;" }</c>, or 404
/// when none is set. Only the name is read; the API never supplies a key or an endpoint.
/// </summary>
public sealed class BestVpnServerApi(IHttpClientFactory factory, ILogger<BestVpnServerApi> logger) : IBestVpnServerApi
{
    public const string HttpName = "BestVpnServer";

    public const string Path = "api/vpn/best-server";

    public async Task<BestVpnServerAnswer> GetAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var client = factory.CreateClient(HttpName);
            if (client.BaseAddress is null)
            {
                return BestVpnServerAnswer.NotRead;
            }

            using var response = await client.GetAsync(Path, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // 404 is an answer (none is set), and carries the version like any other (Client#455).
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return new BestVpnServerAnswer(null, VersionOf(response));
                }

                logger.LogDebug("No recommended VPN server ({Status})", (int)response.StatusCode);
                return BestVpnServerAnswer.NotRead;
            }

            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("server", out var server)
                || server.ValueKind != JsonValueKind.String)
            {
                return BestVpnServerAnswer.NotRead;
            }

            return new BestVpnServerAnswer(server.GetString(), VersionOf(response));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidOperationException)
        {
            logger.LogDebug(ex, "The recommended VPN server could not be read");
            return BestVpnServerAnswer.NotRead;
        }
    }

    private static long VersionOf(HttpResponseMessage response) =>
        ChangeVersions.Read(response).GetValueOrDefault(ChangeVersions.VpnBestServer);
}
