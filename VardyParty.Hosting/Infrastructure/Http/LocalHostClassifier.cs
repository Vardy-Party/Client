using System.Net;
using System.Net.Sockets;

namespace VardyParty.Hosting;

/// <summary>
/// Shared "is this host local to this network" test. Used by the VPN
/// transport (hosts that must not go into the tunnel) and by the DNS
/// resolver (names that DoH can never answer and must go straight to system
/// DNS). Single definition so the two never drift apart.
/// </summary>
public static class LocalHostClassifier
{
    /// <summary>
    /// Loopback, RFC1918 private LAN, link-local, unique-local IPv6, and
    /// mDNS / .localhost hostnames.
    /// </summary>
    public static bool IsLocal(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var trimmed = host.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            trimmed = trimmed[1..^1];
        }

        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(trimmed, out var ip))
        {
            return false;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            if (bytes[0] == 10 || bytes[0] == 127)
            {
                return true;
            }

            if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            {
                return true;
            }

            if (bytes[0] == 192 && bytes[1] == 168)
            {
                return true;
            }

            if (bytes[0] == 169 && bytes[1] == 254)
            {
                return true;
            }

            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal)
            {
                return true;
            }

            var bytes = ip.GetAddressBytes();
            // Unique local IPv6 (fc00::/7).
            return (bytes[0] & 0xfe) == 0xfc;
        }

        return false;
    }
}
