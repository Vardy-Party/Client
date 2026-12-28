namespace VardyParty.Hosting;

/// <summary>
/// Moves a profile to another relay of the same provider by rewriting the [Peer] PublicKey and
/// Endpoint only (Client#424). The relay comes from the provider's public list, looked up by name,
/// so a name that is not in the list changes nothing. [Interface] is never touched.
/// </summary>
public static class WireGuardPeerSwap
{
    private const string RelayDomain = ".relays.mullvad.net";

    /// <summary>
    /// The profile on <paramref name="serverName"/>, or null when nothing should change: not a
    /// provider profile (another provider, or multihop), an unknown or inactive name, or already there.
    /// </summary>
    public static string? Move(string? conf, IReadOnlyList<MullvadRelay> relays, string? serverName)
    {
        var key = WireGuardConfDiagnostics.DescribePeerPublicKey(conf);
        var endpoint = WireGuardConfDiagnostics.DescribeEndpoint(conf);
        var host = WireGuardConfDiagnostics.HostOfEndpoint(endpoint);
        if (key is null || endpoint is null || host is null || string.IsNullOrWhiteSpace(serverName))
        {
            return null;
        }

        // The key and the address must name the same relay: a multihop profile does not.
        var current = relays.FirstOrDefault(r => string.Equals(r.PublicKey, key, StringComparison.Ordinal));
        if (current is null)
        {
            return null;
        }

        var byName = Is(host, current.Hostname + RelayDomain);
        var byIpv6 = Is(host, current.Ipv6);
        if (!byName && !byIpv6 && !Is(host, current.Ipv4))
        {
            return null;
        }

        var target = relays.FirstOrDefault(r => Is(r.Hostname, serverName.Trim()));
        if (target is null || !target.Active || Is(target.Hostname, current.Hostname)
            || string.IsNullOrWhiteSpace(target.PublicKey))
        {
            return null;
        }

        var address = byName ? target.Hostname + RelayDomain : byIpv6 ? target.Ipv6 : target.Ipv4;
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        var port = endpoint[(endpoint.LastIndexOf(':') + 1)..];
        var moved = Rewrite(conf!, target.PublicKey, (byIpv6 ? "[" + address + "]" : address) + ":" + port);
        return WireGuardConfDiagnostics.Validate(moved) is null ? moved : null;
    }

    private static bool Is(string left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string Rewrite(string conf, string publicKey, string endpoint)
    {
        var lines = conf.Split('\n');
        var inPeer = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith('['))
            {
                inPeer = line.Equals("[Peer]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            var split = line.IndexOf('=');
            if (!inPeer || split <= 0)
            {
                continue;
            }

            var name = line[..split].Trim();
            var value = Is(name, "PublicKey") ? publicKey : Is(name, "Endpoint") ? endpoint : null;
            if (value is not null)
            {
                lines[i] = name + " = " + value + (lines[i].EndsWith('\r') ? "\r" : "");
            }
        }

        return string.Join('\n', lines);
    }
}
