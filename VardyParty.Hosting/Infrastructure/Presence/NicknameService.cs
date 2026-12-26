using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary><c>/viewer/nickname</c> (API docs/presence.md). The base address is the API's.</summary>
public sealed class NicknameService(HttpClient client, ILogger<NicknameService> logger) : INicknameService
{
    private const string Path = "viewer/nickname";

    public Task<NicknameResult> GetAsync(CancellationToken cancellationToken = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, Path), cancellationToken);

    public Task<NicknameResult> SetAsync(string nickname, CancellationToken cancellationToken = default) =>
        SendAsync(
            string.IsNullOrWhiteSpace(nickname)
                ? new HttpRequestMessage(HttpMethod.Delete, Path)
                : new HttpRequestMessage(HttpMethod.Put, Path) { Content = JsonContent.Create(new { nickname }) },
            cancellationToken);

    private async Task<NicknameResult> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        {
            try
            {
                using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Conflict)
                {
                    return new NicknameResult(NicknameOutcome.Taken);
                }

                if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.BadRequest))
                {
                    logger.LogWarning("[Presence] Nickname request answered {Status}", (int)response.StatusCode);
                    return new NicknameResult(NicknameOutcome.Failed);
                }

                var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken)
                    .ConfigureAwait(false);
                return response.StatusCode == HttpStatusCode.BadRequest
                    ? new NicknameResult(NicknameOutcome.Invalid, Error: Text(body, "error"))
                    : new NicknameResult(NicknameOutcome.Ok, Text(body, "nickname"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "[Presence] Nickname request failed");
                return new NicknameResult(NicknameOutcome.Failed);
            }
        }
    }

    private static string? Text(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object
        && body.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
