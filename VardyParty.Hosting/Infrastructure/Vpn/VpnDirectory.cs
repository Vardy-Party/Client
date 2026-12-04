using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using VardyParty.Auth;
using VardyParty.Ports;
using VardyParty.Streaming;

namespace VardyParty.Hosting;

public static class VpnProtocol
{
    public const string TunnelTokenHeader = "X-Vardy-Tunnel-Token";
}

public sealed record VpnSnapshot(
    bool Enabled,
    bool HasProfile,
    bool ExitReady,
    string? ExitDevice,
    string? ServerLabel,
    string? ListenHost,
    int? ListenPort,
    string? TunnelToken,
    bool? CarrierConnected = null);

public interface IVpnDirectory
{
    string ConnectionId { get; }

    string? ServiceBaseUrl { get; }

    Task<VpnSnapshot?> GetAsync(CancellationToken cancellationToken);

    Task<VpnSnapshot> StoreAsync(string conf, CancellationToken cancellationToken);

    Task<VpnSnapshot> EnableAsync(string listenHost, int listenPort, CancellationToken cancellationToken);

    Task<bool> MarkReadyAsync(bool ready, string tunnelToken, CancellationToken cancellationToken);

    Task DisableAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The stored WireGuard conf, for a device that is about to run the tunnel
    /// itself (Android TV takes the profile from the local-service rather than
    /// picking a file). Contains the private key: never log the result.
    /// A null result means the local-service holds no profile.
    /// </summary>
    Task<string?> FetchProfileAsync(CancellationToken cancellationToken);

    Task<string?> AccessTokenAsync(CancellationToken cancellationToken);
}

public sealed record VpnProfileResponse(string? Conf, string? ExitDevice, string? ServerLabel);

public interface IVpnSupplyGate
{
    bool CanSupply { get; }

    /// <summary>
    /// Whether the user may be asked to hand over a profile file (picker).
    /// A head that cannot be handed a file (Android TV) supplies from the
    /// local-service profile instead and never prompts.
    /// </summary>
    bool CanPromptForProfile { get; }
}

public sealed class FixedVpnSupplyGate(bool canSupply, bool canPromptForProfile = true) : IVpnSupplyGate
{
    public bool CanSupply { get; } = canSupply;

    public bool CanPromptForProfile { get; } = canPromptForProfile;
}

public sealed class VpnHttpDirectory(
    IHttpClientFactory httpFactory,
    ILocalLanPlayService lan,
    IAuthTokenProvider tokens,
    LocalServiceConnection connection) : IVpnDirectory
{
    public const string HttpName = "VardyParty.Vpn";

    public string ConnectionId => connection.Id;

    public string? ServiceBaseUrl { get; private set; }

    public Task<VpnSnapshot?> GetAsync(CancellationToken cancellationToken) =>
        SendAsync<VpnSnapshot>(HttpMethod.Get, "/vpn", null, cancellationToken);

    public async Task<VpnSnapshot> StoreAsync(string conf, CancellationToken cancellationToken)
    {
        var snapshot = await SendAsync<VpnSnapshot>(HttpMethod.Put, "/vpn/profile", new { conf }, cancellationToken)
            .ConfigureAwait(false);
        return snapshot ?? throw new InvalidOperationException("local-service did not store the VPN profile.");
    }

    public async Task<VpnSnapshot> EnableAsync(string listenHost, int listenPort, CancellationToken cancellationToken)
    {
        var snapshot = await SendAsync<VpnSnapshot>(
            HttpMethod.Post,
            "/vpn/enable",
            new { listenHost, listenPort },
            cancellationToken).ConfigureAwait(false);
        return snapshot ?? throw new InvalidOperationException("local-service did not enable VPN.");
    }

    public async Task<bool> MarkReadyAsync(bool ready, string tunnelToken, CancellationToken cancellationToken)
    {
        var snapshot = await SendAsync<VpnSnapshot>(
            HttpMethod.Post,
            "/vpn/ready",
            new { ready },
            cancellationToken,
            tunnelToken).ConfigureAwait(false);
        return snapshot?.ExitReady == true;
    }

    public async Task DisableAsync(CancellationToken cancellationToken)
    {
        _ = await SendAsync<VpnSnapshot>(HttpMethod.Post, "/vpn/disable", new { }, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<string?> FetchProfileAsync(CancellationToken cancellationToken)
    {
        VpnProfileResponse? body;
        try
        {
            body = await SendAsync<VpnProfileResponse>(HttpMethod.Get, "/vpn/profile", null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
        {
            // The local-service holds no profile, or the hallway failed: the
            // caller falls back to its own profile or the picker, never errors.
            return null;
        }

        return string.IsNullOrWhiteSpace(body?.Conf) ? null : body.Conf;
    }

    public Task<string?> AccessTokenAsync(CancellationToken cancellationToken) =>
        tokens.GetAccessTokenAsync(cancellationToken);

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        string? tunnelToken = null)
    {
        var baseUrl = await lan.GetServiceBaseUrlAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException("local-service was not found.");
        }

        ServiceBaseUrl = baseUrl.TrimEnd('/');
        var accessToken = await tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException("Not signed in.");
        }

        var http = httpFactory.CreateClient(HttpName);
        using var request = new HttpRequestMessage(method, ServiceBaseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation(LocalServiceConnection.HeaderName, connection.Id);
        if (!string.IsNullOrEmpty(tunnelToken))
        {
            request.Headers.TryAddWithoutValidation(VpnProtocol.TunnelTokenHeader, tunnelToken);
        }
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        string text;
        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(ErrorMessage(text, response.StatusCode));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient reports its own timeout as a cancellation. Surface it
            // as a network failure so callers do not mistake it for shutdown.
            throw new HttpRequestException("local-service did not respond in time.");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(text, JsonOptions);
        }
        catch (JsonException)
        {
            // A captive portal or proxy answered with something that is not JSON.
            throw new InvalidOperationException("local-service returned an invalid VPN response.");
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static string ErrorMessage(string body, System.Net.HttpStatusCode status)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(error.GetString()))
            {
                return error.GetString()!;
            }
        }
        catch (JsonException)
        {
            // The body is not a VPN error object.
        }

        return "VPN request failed (" + (int)status + ").";
    }
}
