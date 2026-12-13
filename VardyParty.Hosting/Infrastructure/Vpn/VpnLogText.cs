using System.Text.RegularExpressions;

namespace VardyParty.Hosting;

/// <summary>Log text for VPN lines: never names the VPN provider.</summary>
internal static class VpnLogText
{
    public static string Clean(string text) =>
        Regex.Replace(text, "mullvad", "VPN", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
