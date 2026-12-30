using System.Text.RegularExpressions;
using VardyParty.Kernel;

namespace VardyParty.Hosting;

/// <summary>
/// Maps a <see cref="VpnSelfTestReport"/> to the one-line text shown on
/// <c>VpnStatus</c>. Names the failed hop; never a bare "failed". When the profile is known the
/// line names it first ("VPN self-test for First Possum (host:51820): ..."), so a report from a
/// second laptop cannot be mistaken for another profile's.
/// </summary>
public static class VpnSelfTestStatus
{
    /// <summary>The line's lead-in when a profile name or endpoint is known.</summary>
    public const string ForPrefix = "VPN self-test for ";

    /// <summary>
    /// The line when no local-service answered, so nothing was tested through it (Client#359).
    /// </summary>
    public const string Incomplete =
        "VPN diagnostics are incomplete. Connect to a local-service for full diagnostics.";

    /// <summary>The detail of a self-test request that never reached local-service.</summary>
    internal const string RequestFailedDetail = "local-service self-test request failed";

    private static bool NoLocalServiceAnswered(VpnSelfTestReport report) =>
        !report.Ok
        && (report.FailedHop is "connection.local-service" or "connection.timeout"
            || (report.FailedHop == "connection.http" && report.Error == RequestFailedDetail));

    public static string Format(VpnSelfTestReport report) => Format(report, null, null);

    /// <summary>
    /// <paramref name="profileName"/> is the WireGuard profile's device name and <paramref name="endpoint"/> its
    /// server and place, or its <c>host:port</c> when the provider's list does not say; either may be null.
    /// Neither is key material.
    /// </summary>
    public static string Format(VpnSelfTestReport report, string? profileName, string? endpoint)
    {
        if (NoLocalServiceAnswered(report))
        {
            return Incomplete;
        }

        var subject = Subject(profileName, endpoint);
        if (report.Ok)
        {
            var place = FormatPlace(report);
            var ok = string.IsNullOrEmpty(place)
                ? "local-service egress via VPN is OK."
                : "local-service egress via VPN is OK (" + place + ").";
            return subject is null ? "VPN self-test: " + ok : ForPrefix + subject + ": " + ok;
        }

        var hop = string.IsNullOrWhiteSpace(report.FailedHop) ? "unknown" : report.FailedHop;
        var detail = string.IsNullOrWhiteSpace(report.Error) ? "check failed" : report.Error.Trim();
        // A geo-IP HTTP 429 through an open proxy still proves egress — do not
        // surface third-party throttling as a VPN fault.
        if (string.Equals(hop, "egress.probe", StringComparison.Ordinal)
            && report.ViaVpn
            && IsRateLimited(detail))
        {
            return subject is null
                ? "VPN self-test: local-service egress via VPN is OK."
                : ForPrefix + subject + ": local-service egress via VPN is OK.";
        }

        var via = report.ViaVpn ? " (proxy was open)" : "";
        if (string.Equals(hop, "egress.probe", StringComparison.Ordinal)
            && VpnRefusalText.DescribeEgressDetail(detail) is { } friendly)
        {
            // The egress guard's own code is for the log; the line says what it means.
            detail = friendly;
            via = "";
        }
        else if (string.Equals(hop, "egress.probe", StringComparison.Ordinal))
        {
            // Raw egress detail can carry an address (the exit's or this host's): the line never shows one.
            detail = VpnRefusalText.RedactAddresses(detail);
        }

        return subject is null
            ? "VPN self-test failed at " + hop + ": " + detail + via
            : ForPrefix + subject + " failed at " + hop + ": " + detail + via;
    }

    /// <summary>
    /// Client#291: true only for a geo-IP host throttling the probe. 429 must appear as an HTTP status, not as any
    /// three digits (an ASN or an address can hold them), and a refusal from the egress guard is never throttling.
    /// </summary>
    internal static bool IsRateLimited(string? error) =>
        !string.IsNullOrWhiteSpace(error)
        && VpnRefusalText.DescribeEgressDetail(error) is null
        && (Http429.IsMatch(error)
            || error.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase));

    private static readonly Regex Http429 = new(
        @"\b(returned|HTTP|status)[\s:]*429\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string? Subject(string? profileName, string? endpoint)
    {
        var name = string.IsNullOrWhiteSpace(profileName)
            ? null
            : Regex.Replace(profileName.Trim(), "mullvad", "VPN", RegexOptions.IgnoreCase);
        // The relay host can name the provider too (*.relays.mullvad.net): same scrub as the name.
        var host = string.IsNullOrWhiteSpace(endpoint)
            ? null
            : Regex.Replace(endpoint.Trim(), "mullvad", "VPN", RegexOptions.IgnoreCase);
        return (name, host) switch
        {
            (null, null) => null,
            (null, _) => host,
            (_, null) => name,
            _ => name + " (" + host + ")",
        };
    }

    private static string FormatPlace(VpnSelfTestReport report)
    {
        if (string.IsNullOrWhiteSpace(report.Ip))
        {
            return "";
        }

        var parts = new[] { report.City, report.Region, report.Country }
            .Where(static p => !string.IsNullOrWhiteSpace(p));
        var place = string.Join(", ", parts);
        return string.IsNullOrEmpty(place) ? report.Ip! : report.Ip + ", " + place;
    }
}
