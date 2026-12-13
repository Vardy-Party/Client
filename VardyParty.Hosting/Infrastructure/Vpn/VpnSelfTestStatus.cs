namespace VardyParty.Hosting;

/// <summary>
/// Maps a <see cref="VpnSelfTestReport"/> to the one-line text shown on
/// <c>VpnStatus</c>. Names the failed hop; never a bare "failed".
/// </summary>
public static class VpnSelfTestStatus
{
    public static string Format(VpnSelfTestReport report)
    {
        if (report.Ok)
        {
            var place = FormatPlace(report);
            return string.IsNullOrEmpty(place)
                ? "VPN self-test: local-service egress via VPN is OK."
                : "VPN self-test: local-service egress via VPN is OK (" + place + ").";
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
            return "VPN self-test: local-service egress via VPN is OK.";
        }

        var via = report.ViaVpn ? " (proxy was open)" : "";
        return "VPN self-test failed at " + hop + ": " + detail + via;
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
