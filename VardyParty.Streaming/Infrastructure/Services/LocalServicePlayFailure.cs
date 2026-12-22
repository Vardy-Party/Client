using System.Text.Json;
using VardyParty.Kernel;

namespace VardyParty.Streaming;

/// <summary>
/// Reads a failed LocalService <c>GET /play</c> body and decides whether the
/// failure was "the CDN could not be reached" (defer, recheck later) rather
/// than "this page has no stream" (dead).
/// <para>
/// CDN unreachable when any of these hold:
/// <list type="bullet">
/// <item>HTTP 504: the page navigation timed out.</item>
/// <item>The <c>error</c> text carries a Chromium connect, reset, timeout or TLS
/// error (<c>net::ERR_CONNECTION_TIMED_OUT</c>, <c>net::ERR_CONNECTION_REFUSED</c>,
/// <c>net::ERR_SSL_*</c>, ...).</item>
/// <item><c>diagnostics.failedRequestHosts</c> has a media-like host (playlist or
/// segment requests) whose errors are of that class, or whose requests were
/// still pending (a TCP connect hanging) with no DNS failure.</item>
/// </list>
/// <c>net::ERR_NAME_NOT_RESOLVED</c> alone is never CDN unreachable: it stays
/// dead, as does a plain "M3U8 not Found" with no such evidence.
/// </para>
/// </summary>
public static class LocalServicePlayFailure
{
    public static bool IsCdnUnreachable(int statusCode, string? body) =>
        TryDescribeCdnUnreachable(statusCode, body, out _);

    /// <summary>
    /// LocalService refused the call (HTTP 503 with one of its VPN error texts) because this Client
    /// wants VPN and the service has no live, verified exit for it. That is the service's state, not
    /// a verdict on the stream: the row is deferred, never failed, tested or dropped.
    /// </summary>
    public static bool TryDescribeVpnRefusal(int statusCode, string? body, out string reason) =>
        TryParseVpnRefusal(statusCode, body, out _, out reason);

    /// <summary>
    /// As <see cref="TryDescribeVpnRefusal(int, string?, out string)"/>, with the refusal itself: its kind and the
    /// viewer wording (<see cref="VpnRefusalText"/>). The body's <c>reason</c> and <c>detail</c> (the egress guard's
    /// code and line) pick the wording; <paramref name="reason"/> is the raw text for the log.
    /// </summary>
    public static bool TryParseVpnRefusal(int statusCode, string? body, out VpnRefusal refusal, out string reason)
    {
        refusal = null!;
        reason = string.Empty;
        if (statusCode != 503 || string.IsNullOrWhiteSpace(body))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            var error = GetString(doc.RootElement, "error")?.Trim();
            if (error is null)
                return false;

            return TryMatchVpnRefusalError(error, GetString(doc.RootElement, "reason"), GetString(doc.RootElement, "detail"), out refusal, out reason);
        }
        catch (JsonException)
        {
        }

        return false;
    }

    /// <summary>The one exception every route (GET /play, POST /v2 and /mp, NDJSON error) raises for a VPN refusal.</summary>
    public static LocalServiceUnavailableException VpnRefusedFailure(string refusal) =>
        new(LocalServiceUnavailableReason.VpnRefused, $"VPN is on but LocalService has no exit ({refusal})");

    /// <summary>As <see cref="VpnRefusedFailure(string)"/>, carrying the refusal so the viewer sees its own wording.</summary>
    public static LocalServiceUnavailableException VpnRefusedFailure(VpnRefusal refusal) =>
        new(LocalServiceUnavailableReason.VpnRefused, $"VPN is on but LocalService has no exit ({refusal.Code})")
        {
            VpnRefusal = refusal,
        };

    /// <summary>The same refusal as <see cref="TryDescribeVpnRefusal"/>, from a bare error line (an NDJSON <c>error</c> on <c>/mp</c>).</summary>
    public static bool TryMatchVpnRefusalError(string? error, out string reason) =>
        TryMatchVpnRefusalError(error, null, null, out _, out reason);

    /// <summary>As <see cref="TryMatchVpnRefusalError(string?, out string)"/>, with the refusal and the optional reason / detail the service sent.</summary>
    public static bool TryMatchVpnRefusalError(string? error, string? reasonCode, string? detail, out VpnRefusal refusal, out string reason)
    {
        reason = string.Empty;
        refusal = VpnRefusalText.Describe(error, reasonCode, detail)!;
        if (refusal is null)
            return false;

        reason = refusal.Code;
        return true;
    }

    /// <summary>The wait used when a not-ready answer carries no <c>Retry-After</c>.</summary>
    public static readonly TimeSpan DefaultNotReadyWait = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait honoured from a <c>Retry-After</c> header.</summary>
    public static readonly TimeSpan MaxNotReadyWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// LocalService is starting: HTTP 503 whose body says <c>retryable</c> or <c>browserReady=false</c>, or that carries
    /// a <c>Retry-After</c>. Checked after the VPN refusals (which are never retried in place). The wait is the header
    /// when present, within 1 to 30 seconds, else <see cref="DefaultNotReadyWait"/>.
    /// </summary>
    public static bool TryDescribeNotReady(int statusCode, string? body, TimeSpan? retryAfterHeader, out TimeSpan wait)
    {
        wait = DefaultNotReadyWait;
        if (statusCode != 503)
            return false;

        var flagged = false;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    flagged = (root.TryGetProperty("retryable", out var retryable) && retryable.ValueKind == JsonValueKind.True)
                        || (root.TryGetProperty("browserReady", out var ready) && ready.ValueKind == JsonValueKind.False);
                }
            }
            catch (JsonException)
            {
            }
        }

        if (!flagged && retryAfterHeader is null)
            return false;

        if (retryAfterHeader is { } header)
            wait = header < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : header > MaxNotReadyWait ? MaxNotReadyWait : header;
        return true;
    }

    /// <summary>As <see cref="IsCdnUnreachable"/>, with a short reason for logs and the deferred row.</summary>
    public static bool TryDescribeCdnUnreachable(int statusCode, string? body, out string reason)
    {
        reason = string.Empty;
        if (statusCode == 504)
        {
            reason = "page navigation timed out (504)";
            return true;
        }

        if (string.IsNullOrWhiteSpace(body))
            return false;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            if (CdnReachabilityPolicy.IsChromiumCdnUnreachable(body))
            {
                reason = "network error in response";
                return true;
            }

            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            var error = GetString(root, "error");
            if (CdnReachabilityPolicy.IsChromiumCdnUnreachable(error))
            {
                reason = Safe(error!);
                return true;
            }

            foreach (var host in ReadHosts(root).Where(h => h.MediaLike))
            {
                var connectError = host.Errors.FirstOrDefault(CdnReachabilityPolicy.IsChromiumCdnUnreachable);
                if (connectError != null)
                {
                    reason = Safe($"{host.Host}: {connectError}");
                    return true;
                }

                var dnsFailure = host.Errors.Any(e => e.Contains("ERR_NAME_NOT_RESOLVED", StringComparison.OrdinalIgnoreCase));
                if (host.Pending > 0 && !dnsFailure)
                {
                    reason = Safe($"{host.Host}: {host.Pending} media request(s) never answered");
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// A one-line account of a failed <c>GET /play</c> body for the log: the error, the worst
    /// failed hosts (with their Chromium errors) and how far the scrape got (frames seen, play
    /// controls clicked). The raw body is megabytes of network trace and is cut off before the
    /// part that explains the failure. Logging only: it never decides CDN-unreachable. Any URL
    /// in the text is cut down to scheme and host (<see cref="LogRedaction"/>), because a
    /// playlist or segment URL carries the stream token.
    /// </summary>
    public static string Describe(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "(empty body)";

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return Safe(body);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Safe(body);

            var parts = new List<string> { Safe(GetString(root, "error") ?? "(no error text)") };
            if (!TryGetProperty(root, "diagnostics", out var diagnostics) || diagnostics.ValueKind != JsonValueKind.Object)
                return string.Join("; ", parts);

            if (TryGetProperty(diagnostics, "frameUrls", out var frames) && frames.ValueKind == JsonValueKind.Array)
                parts.Add($"frames={frames.GetArrayLength()}");

            if (TryGetProperty(diagnostics, "selectorClicks", out var clicks) && clicks.ValueKind == JsonValueKind.Array)
            {
                var clicked = clicks.EnumerateArray().Count(c =>
                    c.ValueKind == JsonValueKind.Object
                    && TryGetProperty(c, "clicked", out var ok)
                    && ok.ValueKind == JsonValueKind.True);
                parts.Add($"clicked={clicked}/{clicks.GetArrayLength()}");
            }

            var described = new List<string>();
            foreach (var host in ReadHosts(root).Take(4))
            {
                var media = host.MediaLike ? " media" : "";
                var detail = string.Join(", ", host.Errors.Distinct().Take(2)
                    .Concat(host.Pending > 0 ? [$"{host.Pending} pending"] : []));
                described.Add(detail.Length == 0 ? $"{host.Host}{media}" : $"{host.Host}{media} [{detail}]");
            }

            if (described.Count > 0)
                parts.Add("failed hosts: " + Safe(string.Join(" | ", described)));

            return string.Join("; ", parts);
        }
    }

    /// <summary>One entry of <c>diagnostics.failedRequestHosts</c>, read once for both the verdict and the log.</summary>
    private sealed record FailedHost(string Host, bool MediaLike, IReadOnlyList<string> Errors, int Pending);

    /// <summary>The object entries of <c>diagnostics.failedRequestHosts</c>; none when the body has no such list.</summary>
    private static IReadOnlyList<FailedHost> ReadHosts(JsonElement root)
    {
        if (!TryGetProperty(root, "diagnostics", out var diagnostics)
            || diagnostics.ValueKind != JsonValueKind.Object
            || !TryGetProperty(diagnostics, "failedRequestHosts", out var hosts)
            || hosts.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<FailedHost>();
        foreach (var host in hosts.EnumerateArray())
        {
            if (host.ValueKind != JsonValueKind.Object)
                continue;

            var errors = new List<string>();
            if (TryGetProperty(host, "errors", out var errorList) && errorList.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in errorList.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text)
                        errors.Add(text);
                }
            }

            var pending = TryGetProperty(host, "pending", out var pendingValue)
                          && pendingValue.ValueKind == JsonValueKind.Number
                          && pendingValue.TryGetInt32(out var count)
                ? count
                : 0;
            result.Add(new FailedHost(
                GetString(host, "host") ?? "(unknown host)",
                TryGetProperty(host, "mediaLike", out var mediaLike) && mediaLike.ValueKind == JsonValueKind.True,
                errors,
                pending));
        }

        return result;
    }
    /// <summary>Log-safe text: URLs cut to scheme and host, then cut to 200 characters.</summary>
    private static string Safe(string text) => LogRedaction.RedactUrls(text)!;

    private static string? GetString(JsonElement element, string name) =>
        TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
