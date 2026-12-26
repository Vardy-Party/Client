using System.Net;
using System.Text;

namespace VardyParty.Hosting;

/// <summary>
/// Validates a WireGuard conf the Client is about to (or did) feed to wireproxy.
/// Same single-peer rules as LocalService; messages never include key material.
/// </summary>
public static class WireGuardConfDiagnostics
{
    public const int MaxBytes = 16 * 1024;

    /// <summary>
    /// Returns null when <paramref name="conf"/> is a valid single-peer WireGuard
    /// file; otherwise a precise reason (field missing/invalid). Never returns
    /// the PrivateKey or PublicKey values.
    /// </summary>
    public static string? Validate(string? conf)
    {
        if (string.IsNullOrWhiteSpace(conf))
        {
            return "WireGuard profile is empty";
        }

        if (Encoding.UTF8.GetByteCount(conf) > MaxBytes)
        {
            return "WireGuard profile is too large";
        }

        string? section = null;
        string? privateKey = null;
        string? address = null;
        string? dns = null;
        string? publicKey = null;
        string? endpoint = null;
        var peers = 0;

        foreach (var rawLine in conf.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                if (section.Equals("Peer", StringComparison.OrdinalIgnoreCase))
                {
                    peers++;
                }

                continue;
            }

            var split = line.IndexOf('=');
            if (split <= 0 || section is null)
            {
                continue;
            }

            var key = line[..split].Trim();
            var value = line[(split + 1)..].Trim();
            if (section.Equals("Interface", StringComparison.OrdinalIgnoreCase))
            {
                if (key.Equals("PrivateKey", StringComparison.OrdinalIgnoreCase))
                {
                    privateKey = value;
                }
                else if (key.Equals("Address", StringComparison.OrdinalIgnoreCase))
                {
                    address = value;
                }
                else if (key.Equals("DNS", StringComparison.OrdinalIgnoreCase))
                {
                    dns = value;
                }
            }
            else if (section.Equals("Peer", StringComparison.OrdinalIgnoreCase))
            {
                if (key.Equals("PublicKey", StringComparison.OrdinalIgnoreCase))
                {
                    publicKey = value;
                }
                else if (key.Equals("Endpoint", StringComparison.OrdinalIgnoreCase))
                {
                    endpoint = value;
                }
            }
        }

        if (peers != 1)
        {
            return peers == 0
                ? "WireGuard profile has no [Peer] section"
                : "WireGuard profile has " + peers + " [Peer] sections; need exactly one";
        }

        if (!IsKey(privateKey))
        {
            return string.IsNullOrWhiteSpace(privateKey)
                ? "WireGuard profile is missing Interface PrivateKey"
                : "WireGuard profile Interface PrivateKey is not a 32-byte key";
        }

        if (string.IsNullOrWhiteSpace(address))
        {
            return "WireGuard profile is missing Interface Address";
        }

        if (string.IsNullOrWhiteSpace(dns))
        {
            return "WireGuard profile is missing Interface DNS";
        }

        if (!IsKey(publicKey))
        {
            return string.IsNullOrWhiteSpace(publicKey)
                ? "WireGuard profile is missing Peer PublicKey"
                : "WireGuard profile Peer PublicKey is not a 32-byte key";
        }

        if (!IsEndpoint(endpoint))
        {
            return string.IsNullOrWhiteSpace(endpoint)
                ? "WireGuard profile is missing Peer Endpoint"
                : "WireGuard profile Peer Endpoint is not host:port";
        }

        return null;
    }

    /// <summary>
    /// True when Peer Endpoint is a Mullvad relay host — Client may use that
    /// provider's exit-assert geo URL. Other WireGuard endpoints use a generic probe.
    /// </summary>
    public static bool LooksLikeMullvadRelay(string? conf)
    {
        var endpoint = DescribeEndpoint(conf);
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return false;
        }

        var host = endpoint;
        var colon = host.LastIndexOf(':');
        if (colon > 0)
        {
            host = host[..colon];
        }

        if (host.StartsWith('[') && host.EndsWith(']'))
        {
            host = host[1..^1];
        }

        return host.Contains("mullvad.net", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Provider device name from the conf comment (<c># Device: Good Eel</c>),
    /// or null. Mullvad writes it into every downloaded profile.
    /// </summary>
    public static string? DescribeDeviceName(string? conf)
    {
        if (string.IsNullOrWhiteSpace(conf))
        {
            return null;
        }

        foreach (var rawLine in conf.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('#'))
            {
                continue;
            }

            var body = line.TrimStart('#').Trim();
            if (body.StartsWith("Device:", StringComparison.OrdinalIgnoreCase))
            {
                var name = body["Device:".Length..].Trim();
                return name.Length == 0 ? null : name;
            }
        }

        return null;
    }

    /// <summary>The [Peer] PublicKey (the relay's public key), or null when the conf is invalid.</summary>
    public static string? DescribePeerPublicKey(string? conf)
    {
        if (Validate(conf) is not null || string.IsNullOrWhiteSpace(conf))
        {
            return null;
        }

        var inPeer = false;
        foreach (var rawLine in conf.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('['))
            {
                inPeer = line.Equals("[Peer]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (inPeer && line.StartsWith("PublicKey", StringComparison.OrdinalIgnoreCase))
            {
                var split = line.IndexOf('=');
                if (split > 0)
                {
                    var key = line[(split + 1)..].Trim();
                    return IsKey(key) ? key : null;
                }
            }
        }

        return null;
    }

    /// <summary>Endpoint host without the port (and without IPv6 brackets), or null.</summary>
    public static string? DescribeEndpointHost(string? conf) => HostOfEndpoint(DescribeEndpoint(conf));

    /// <summary>The host part of <c>host:port</c> or <c>[v6]:port</c>.</summary>
    internal static string? HostOfEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return null;
        }

        var host = endpoint;
        if (host.StartsWith('['))
        {
            var close = host.IndexOf(']');
            return close > 1 ? host[1..close] : null;
        }

        var colon = host.LastIndexOf(':');
        if (colon > 0 && host.IndexOf(':') == colon)
        {
            host = host[..colon];
        }

        return host.Length == 0 ? null : host;
    }

    /// <summary>Endpoint host:port for status text, or null when the conf is invalid.</summary>
    public static string? DescribeEndpoint(string? conf)
    {
        if (Validate(conf) is not null || string.IsNullOrWhiteSpace(conf))
        {
            return null;
        }

        foreach (var rawLine in conf.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("Endpoint", StringComparison.OrdinalIgnoreCase))
            {
                var split = line.IndexOf('=');
                if (split > 0)
                {
                    return line[(split + 1)..].Trim();
                }
            }
        }

        return null;
    }

    private static bool IsKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            return Convert.FromBase64String(value).Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsEndpoint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var colon = value.LastIndexOf(':');
        if (colon <= 0 || colon == value.Length - 1)
        {
            return false;
        }

        var host = value[..colon];
        if (host.StartsWith('[') && host.EndsWith(']'))
        {
            host = host[1..^1];
        }

        return int.TryParse(value[(colon + 1)..], out var port)
            && port is > 0 and <= 65535
            && (IPAddress.TryParse(host, out _) || Uri.CheckHostName(host) == UriHostNameType.Dns);
    }
}
