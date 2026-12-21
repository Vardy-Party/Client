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

    public static string Format(VpnSelfTestReport report) => Format(report, null, null);

    /// <summary>
    /// <paramref name="profileName"/> is the WireGuard profile's device name and <paramref name="endpoint"/> its
    /// <c>host:port</c>; either may be null. Neither is key material.
    /// </summary>
    public static string Format(VpnSelfTestReport report, string? profileName, string? endpoint)
    {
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
            && (detail.Contains("429", StringComparison.Ordinal)
                || detail.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase)))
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

        return subject is null
            ? "VPN self-test failed at " + hop + ": " + detail + via
            : ForPrefix + subject + " failed at " + hop + ": " + detail + via;
    }

    /// <summary>True for any line this class writes that reports a failure.</summary>
    public static bool IsFailureLine(string status) =>
        status.StartsWith("VPN self-test failed", StringComparison.Ordinal)
        || (status.StartsWith(ForPrefix, StringComparison.Ordinal) && status.Contains(" failed at ", StringComparison.Ordinal));

    /// <summary>True for any line this class writes (pass or fail).</summary>
    public static bool IsResultLine(string status) =>
        status.StartsWith("VPN self-test", StringComparison.Ordinal);

    private static string? Subject(string? profileName, string? endpoint)
    {
        var name = string.IsNullOrWhiteSpace(profileName)
            ? null
            : Regex.Replace(profileName.Trim(), "mullvad", "VPN", RegexOptions.IgnoreCase);
        var host = string.IsNullOrWhiteSpace(endpoint) ? null : endpoint.Trim();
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
