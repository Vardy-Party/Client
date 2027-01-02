using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using VardyParty.Auth;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Streaming;

namespace VardyParty.Hosting;

public static class VpnProtocol
{
    public const string TunnelTokenHeader = "X-Vardy-Tunnel-Token";
}

/// <summary>
/// <c>GET /vpn</c>. <see cref="ReleaseReason"/> / <see cref="ReleasedAtUtc"/> are
/// optional (newer LocalService only): set while the last claim was ended by
/// LocalService itself (e.g. <c>owner-gone</c>), absent otherwise. Only used for
/// logging; nothing may depend on them being present.
/// <see cref="OwnerKeepsKey"/> is similarly additive: true while the claim's
/// owner is a focused key holder. Missing (older LocalService) is treated as false.
/// </summary>
public sealed record VpnSnapshot(
    bool Enabled,
    bool HasProfile,
    bool ExitReady,
    string? ExitDevice,
    string? ServerLabel,
    string? ListenHost,
    int? ListenPort,
    string? TunnelToken,
    bool? CarrierConnected = null,
    string? ReleaseReason = null,
    DateTimeOffset? ReleasedAtUtc = null,
    bool OwnerKeepsKey = false,
    string? ExitCertSha256 = null,
    VpnExitStageSnapshot? ExitStage = null);

/// <summary>
/// The exit device's WireGuard stage as LocalService last heard it (<c>GET /vpn</c>
/// <c>exitStage</c>); wire names are <see cref="VpnStageWire"/>.
/// </summary>
public sealed record VpnExitStageSnapshot(
    string? Stage,
    string? FailedAt = null,
    string? Reason = null,
    DateTimeOffset? AtUtc = null)
{
    public VpnPhaseStatus? ToPhaseStatus(string? exitDevice)
    {
        if (VpnStageWire.Parse(Stage) is not { } phase)
            return null;
        return new VpnPhaseStatus(
            phase,
            VpnStageWire.Parse(FailedAt) ?? VpnPhase.Off,
            Reason,
            exitDevice);
    }
}

/// <summary>One hop from <c>POST /vpn/self-test</c>.</summary>
public sealed record VpnSelfTestHop(string Id, bool Ok, string? Detail);

/// <summary>
/// Diagnostic from asking the local-service to fetch through this client's
/// VPN tunnel. <see cref="FailedHop"/> names the first break when <see cref="Ok"/>
/// is false.
/// </summary>
public sealed record VpnSelfTestReport(
    bool Ok,
    bool ViaVpn,
    string? FailedHop,
    string? Error,
    string? Ip,
    string? City,
    string? Region,
    string? Country,
    IReadOnlyList<VpnSelfTestHop> Hops);

/// <summary>
/// LocalService would not store the VPN profile (403 on <c>PUT /vpn/profile</c>). <see cref="Exception.Message"/> is
/// the service's own reason, which says what to do, so it is shown to the viewer (Client#298).
/// </summary>
public sealed class VpnProfileRefusedException(string reason) : InvalidOperationException(reason);

/// <summary>
/// LocalService refused store/enable because another Client already holds the live WireGuard exit.
/// </summary>
public sealed class VpnExitInUseException : InvalidOperationException
{
    public string? ExitDevice { get; }

    public VpnExitInUseException(string? exitDevice)
        : base(FormatMessage(exitDevice))
    {
        ExitDevice = exitDevice;
    }

    private static string FormatMessage(string? exitDevice) =>
        string.IsNullOrWhiteSpace(exitDevice)
            ? "VPN exit profile is in use on another device."
            : "VPN exit profile is in use by " + exitDevice + ".";
}

/// <summary>
/// LocalService still answered 401 after the Client refreshed its access token
/// once. This is a sign-in problem on this device, not evidence that the VPN
/// exit is down: callers must not fail closed, recycle the tunnel, or run the
/// tunnel self-test because of it.
/// </summary>
public sealed class VpnAuthException(string message) : InvalidOperationException(message);

/// <summary>
/// Tells transport-level unreachability (nothing answered: not discovered, connection refused or reset, no route,
/// timed out) from a service that answered and refused (HTTP status, sign-in, a certificate pin, a bad body).
/// Only the first means "no local service"; the exception types are unchanged, they are only marked.
/// The marker must only be set inside <see cref="VpnHttpDirectory"/>, where it is known that nothing answered.
/// </summary>
public static class VpnLocalServiceReachability
{
    private const string Key = "vpn.local-service-unreachable";

    public static TException MarkUnreachable<TException>(TException exception)
        where TException : Exception
    {
        exception.Data[Key] = true;
        return exception;
    }

    public static bool IsUnreachable(Exception exception) => exception.Data.Contains(Key);

    private const string AnsweredKey = "vpn.local-service-answered";

    /// <summary>
    /// Marks an error that local-service's response caused. Anything raised before a request is sent (no token, a
    /// token refresh that fails) carries no mark: nothing was asked.
    /// </summary>
    public static TException MarkAnswered<TException>(TException exception)
        where TException : Exception
    {
        exception.Data[AnsweredKey] = true;
        return exception;
    }

    public static bool IsAnswered(Exception exception) => exception.Data.Contains(AnsweredKey);
}

public interface IVpnDirectory
{
    string ConnectionId { get; }

    /// <summary>Tells LocalService (on play calls) whether this device wants VPN.</summary>
    void SetUseVpn(bool enabled)
    {
    }

    /// <summary>Releases this device's own claim; the tunnel token proves the claim is ours.</summary>
    /// <summary>
    /// The exit owner tells LocalService its WireGuard stage so every other device can show
    /// it (<c>POST /vpn/stage</c>, tunnel token in the header). Older LocalService: no-op.
    /// </summary>
    Task ReportExitStageAsync(string tunnelToken, VpnPhaseStatus status, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    Task DisableOwnClaimAsync(string tunnelToken, CancellationToken cancellationToken) =>
        DisableAsync(cancellationToken);

    string? ServiceBaseUrl { get; }

    Task<VpnSnapshot?> GetAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Client#458: whether anything answers at local-service's address, asked without a sign-in, so that it can be
    /// told when no token can be had.
    /// </summary>
    Task<bool> AnswersAsync(CancellationToken cancellationToken) => Task.FromResult(true);

    Task<VpnSnapshot> StoreAsync(string conf, CancellationToken cancellationToken, bool takeover = false);

    /// <param name="tunnelToken">
    /// The token of the claim this device already holds. local-service refuses to rotate an enabled claim, without
    /// takeover, for anyone who does not present it.
    /// </param>
    Task<VpnSnapshot> EnableAsync(string listenHost, int listenPort, CancellationToken cancellationToken, bool takeover = false, bool ownerKeepsKey = false, string? exitCertSha256 = null, string? tunnelToken = null);

    Task<bool> MarkReadyAsync(bool ready, string tunnelToken, CancellationToken cancellationToken);

    Task DisableAsync(CancellationToken cancellationToken, bool takeover = false);

    /// <summary>
    /// The stored WireGuard conf, for a device that is about to run the tunnel
    /// itself (Android TV takes the profile from the local-service rather than
    /// picking a file). Contains the private key: never log the result.
    /// A null result means the local-service holds no profile.
    /// </summary>
    Task<string?> FetchProfileAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Asks the local-service to walk each hop of the VPN egress path and
    /// probe a public IP through this client's tunnel. Always returns a
    /// report (including failed hops); never throws for a diagnostic HTTP
    /// status from the service.
    /// </summary>
    Task<VpnSelfTestReport> RunSelfTestAsync(CancellationToken cancellationToken);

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

    /// <summary>
    /// Whether this head keeps the shared Mullvad key while it is in front and
    /// running its own tunnel (Android: it reports focus through
    /// <c>SetForegroundAsync</c>). Such a device takes LocalService's exit
    /// claim back from any other device and never stands down for one, so no
    /// other device is the exit while it is focused. It gives the key up when
    /// it goes to the background.
    /// </summary>
    bool KeepsKeyWhileFocused => false;
}

public sealed class FixedVpnSupplyGate(
    bool canSupply,
    bool canPromptForProfile = true,
    bool keepsKeyWhileFocused = false) : IVpnSupplyGate
{
    public bool CanSupply { get; } = canSupply;

    public bool CanPromptForProfile { get; } = canPromptForProfile;

    public bool KeepsKeyWhileFocused { get; } = keepsKeyWhileFocused;
}

public sealed class VpnHttpDirectory(
    IHttpClientFactory httpFactory,
    ILocalLanPlayService lan,
    IAuthTokenProvider tokens,
    LocalServiceConnection connection) : IVpnDirectory
{
    public const string HttpName = "VardyParty.Vpn";

    /// <summary>
    /// Every call to local-service's VPN API ends within this instead of the
    /// 100 s HttpClient default. It is longer than the coordinator's
    /// <see cref="VpnCoordinator.SelfTestBudget"/>, so a hung self-test is
    /// ended by that budget, which names the outcome on the status row.
    /// </summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    public string ConnectionId => connection.Id;

    public string? ServiceBaseUrl { get; private set; }

    public Task<VpnSnapshot?> GetAsync(CancellationToken cancellationToken) =>
        SendAsync<VpnSnapshot>(HttpMethod.Get, "/vpn", null, cancellationToken);

    public async Task<VpnSnapshot> StoreAsync(string conf, CancellationToken cancellationToken, bool takeover = false)
    {
        // takeover=false: LocalService refuses while another Client holds the
        // live exit. takeover=true reclaim a dead Enabled claim (or steal).
        var snapshot = await SendAsync<VpnSnapshot>(
                HttpMethod.Put,
                "/vpn/profile",
                new { conf, takeover },
                cancellationToken)
            .ConfigureAwait(false);
        return snapshot ?? throw new InvalidOperationException("local-service did not store the VPN profile.");
    }

    public async Task<VpnSnapshot> EnableAsync(
        string listenHost,
        int listenPort,
        CancellationToken cancellationToken,
        bool takeover = false,
        bool ownerKeepsKey = false,
        string? exitCertSha256 = null,
        string? tunnelToken = null)
    {
        var snapshot = await SendAsync<VpnSnapshot>(
            HttpMethod.Post,
            "/vpn/enable",
            new { listenHost, listenPort, takeover, ownerKeepsKey, exitCertSha256 },
            cancellationToken,
            tunnelToken).ConfigureAwait(false);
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

    public void SetUseVpn(bool enabled) => connection.WantsVpn = enabled;

    public async Task ReportExitStageAsync(string tunnelToken, VpnPhaseStatus status, CancellationToken cancellationToken)
    {
        _ = await SendAsync<VpnSnapshot>(
                HttpMethod.Post,
                "/vpn/stage",
                new
                {
                    stage = VpnStageWire.ToWire(status.Phase),
                    failedAt = status.Phase == VpnPhase.Failed ? VpnStageWire.ToWire(status.FailedAt) : null,
                    reason = status.Reason
                },
                cancellationToken,
                tunnelToken)
            .ConfigureAwait(false);
    }

    public async Task DisableOwnClaimAsync(string tunnelToken, CancellationToken cancellationToken)
    {
        _ = await SendAsync<VpnSnapshot>(
                HttpMethod.Post,
                "/vpn/disable",
                new { takeover = false },
                cancellationToken,
                tunnelToken)
            .ConfigureAwait(false);
    }

    public async Task DisableAsync(CancellationToken cancellationToken, bool takeover = false)
    {
        _ = await SendAsync<VpnSnapshot>(
                HttpMethod.Post,
                "/vpn/disable",
                new { takeover },
                cancellationToken)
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

    public async Task<VpnSelfTestReport> RunSelfTestAsync(CancellationToken cancellationToken)
    {
        var baseUrl = await lan.GetServiceBaseUrlAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return ClientSideFailure("connection.local-service", "local-service was not found");
        }

        ServiceBaseUrl = baseUrl.TrimEnd('/');
        string text = "";
        var statusCode = System.Net.HttpStatusCode.Unauthorized;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            // A 401 usually means the cached access token expired mid-session:
            // refresh it once and retry before reporting auth.token.
            var accessToken = await tokens.GetAccessTokenAsync(cancellationToken, forceRefresh: attempt > 0)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return ClientSideFailure("auth.token", "Not signed in.");
            }

            var http = httpFactory.CreateClient(HttpName);
            using var request = new HttpRequestMessage(HttpMethod.Post, ServiceBaseUrl + "/vpn/self-test");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.TryAddWithoutValidation(LocalServiceConnection.HeaderName, connection.Id);

            try
            {
                using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                statusCode = response.StatusCode;
                text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return ClientSideFailure("connection.timeout", "local-service did not respond in time.");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                return ClientSideFailure("connection.http", VpnSelfTestStatus.RequestFailedDetail);
            }

            if (statusCode != System.Net.HttpStatusCode.Unauthorized)
            {
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return (int)statusCode is >= 200 and < 300
                ? ClientSideFailure("response.empty", "local-service returned an empty self-test body")
                : ClientSideFailureForStatus(statusCode);
        }

        // LocalService returns hop JSON on 4xx/5xx as well as 200 — prefer that
        // over a opaque connection.http line so the UI names exit.ready / etc.
        if (TryParseSelfTestReport(text, out var parsed))
        {
            return parsed;
        }

        return (int)statusCode is >= 200 and < 300
            ? ClientSideFailure("response.invalid", "local-service returned an invalid self-test response")
            : ClientSideFailureForStatus(statusCode);
    }

    /// <summary>A non-2xx self-test reply with no hop JSON, as a client-side failure.</summary>
    private static VpnSelfTestReport ClientSideFailureForStatus(System.Net.HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        if (statusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            return ClientSideFailure("auth.token", "local-service self-test returned " + code);
        }

        if (statusCode == System.Net.HttpStatusCode.NotFound)
        {
            return ClientSideFailure(
                "connection.http",
                "local-service self-test endpoint missing (" + code + ")");
        }

        return ClientSideFailure("connection.http", "local-service self-test returned " + code);
    }

    private static bool TryParseSelfTestReport(string text, out VpnSelfTestReport report)
    {
        report = null!;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("hops", out var hopsEl) || hopsEl.ValueKind != JsonValueKind.Array)
            {
                // A hop list is required to trust this as a self-test body.
                if (!root.TryGetProperty("failedHop", out _))
                {
                    return false;
                }
            }

            var hops = new List<VpnSelfTestHop>();
            if (root.TryGetProperty("hops", out hopsEl) && hopsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var hop in hopsEl.EnumerateArray())
                {
                    hops.Add(new VpnSelfTestHop(
                        hop.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                        hop.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True,
                        hop.TryGetProperty("detail", out var detail) ? detail.GetString() : null));
                }
            }

            report = new VpnSelfTestReport(
                root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True,
                root.TryGetProperty("viaVpn", out var viaEl) && viaEl.ValueKind == JsonValueKind.True,
                root.TryGetProperty("failedHop", out var failed) ? failed.GetString() : null,
                root.TryGetProperty("error", out var error) ? error.GetString() : null,
                root.TryGetProperty("ip", out var ip) ? ip.GetString() : null,
                root.TryGetProperty("city", out var city) ? city.GetString() : null,
                root.TryGetProperty("region", out var region) ? region.GetString() : null,
                root.TryGetProperty("country", out var country) ? country.GetString() : null,
                hops);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static VpnSelfTestReport ClientSideFailure(string hop, string detail) =>
        new(
            false,
            false,
            hop,
            detail,
            null,
            null,
            null,
            null,
            [new VpnSelfTestHop(hop, false, detail)]);

    public async Task<bool> AnswersAsync(CancellationToken cancellationToken)
    {
        var baseUrl = await lan.GetServiceBaseUrlAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return false;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/vpn");
            // Any status is an answer: without a sign-in it is a refusal.
            using var response = await httpFactory.CreateClient(HttpName).SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
            lan.ReportServiceResponded();
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException
            && !cancellationToken.IsCancellationRequested)
        {
            if (!LocalServiceNoAnswer.IsNoAnswer(ex, cancellationToken))
            {
                return true; // a TLS or pin refusal
            }

            lan.ReportTransportFailure(baseUrl, ex);
            return false;
        }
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
            throw VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found."));
        }

        ServiceBaseUrl = baseUrl.TrimEnd('/');
        string text = "";
        for (var attempt = 0; ; attempt++)
        {
            // GET /vpn 401s were seen mid-session (expired cached token). A 401
            // is an auth refresh, not an exit outage: refresh the token once and
            // retry; only a second 401 surfaces, as VpnAuthException.
            var accessToken = await tokens.GetAccessTokenAsync(cancellationToken, forceRefresh: attempt > 0)
                .ConfigureAwait(false);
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

            try
            {
                using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                lan.ReportServiceResponded();
                text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    if (attempt == 0)
                    {
                        continue;
                    }

                    throw VpnLocalServiceReachability.MarkAnswered(new VpnAuthException("local-service rejected this device's sign-in (401)."));
                }

                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == System.Net.HttpStatusCode.Conflict
                        && TryReadExitInUse(text, out var exitDevice))
                    {
                        throw VpnLocalServiceReachability.MarkAnswered(new VpnExitInUseException(exitDevice));
                    }

                    if (response.StatusCode == System.Net.HttpStatusCode.Forbidden
                        && method == HttpMethod.Put
                        && path == "/vpn/profile")
                    {
                        throw VpnLocalServiceReachability.MarkAnswered(new VpnProfileRefusedException(ErrorMessage(text, response.StatusCode)));
                    }

                    throw VpnLocalServiceReachability.MarkAnswered(new InvalidOperationException(ErrorMessage(text, response.StatusCode)));
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // HttpClient reports its own timeout as a cancellation. Surface it
                // as a network failure so callers do not mistake it for shutdown.
                var timedOut = VpnLocalServiceReachability.MarkUnreachable(new HttpRequestException("local-service did not respond in time."));
                lan.ReportTransportFailure(baseUrl, timedOut);
                throw timedOut;
            }
            catch (Exception ex) when (LocalServiceNoAnswer.IsNoAnswer(ex, cancellationToken))
            {
                // Nothing answered (refused, reset, no route). A TLS or pin refusal is not marked: that is an answer.
                VpnLocalServiceReachability.MarkUnreachable(ex);
                // Same failure count the play calls use: a few in a row and the endpoint is rediscovered (the service may have moved).
                lan.ReportTransportFailure(baseUrl, ex);
                throw;
            }

            break;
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
            throw VpnLocalServiceReachability.MarkAnswered(new InvalidOperationException("local-service returned an invalid VPN response."));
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

    private static bool TryReadExitInUse(string body, out string? exitDevice)
    {
        exitDevice = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.String
                || !string.Equals(error.GetString(), "exit profile is in use", StringComparison.Ordinal))
            {
                return false;
            }

            if (doc.RootElement.TryGetProperty("exitDevice", out var device)
                && device.ValueKind == JsonValueKind.String)
            {
                exitDevice = device.GetString();
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
