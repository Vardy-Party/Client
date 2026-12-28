using System.Text.Json;

namespace VardyParty.Hosting;

/// <summary>
/// One relay from the provider's public WireGuard relay list
/// (<c>api.mullvad.net/public/relays/wireguard/v2</c>).
/// </summary>
public sealed record MullvadRelay(string Hostname, string? City, string? Country)
{
    public string? PublicKey { get; init; }

    public string? Ipv4 { get; init; }

    public string? Ipv6 { get; init; }

    public bool Active { get; init; } = true;
}

/// <summary>
/// Matches the profile's relay against the public relay list: by the [Peer]
/// PublicKey first (unique per relay), then by the Endpoint address, then by
/// a relay hostname used as the Endpoint (<c>fr-mrs-wg-001.relays.mullvad.net</c>).
/// </summary>
public static class WireGuardRelayList
{
    public static IReadOnlyList<MullvadRelay> Parse(JsonElement root)
    {
        var locations = new Dictionary<string, (string? City, string? Country)>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("locations", out var locs) && locs.ValueKind == JsonValueKind.Object)
        {
            foreach (var loc in locs.EnumerateObject())
            {
                locations[loc.Name] = (Str(loc.Value, "city"), Str(loc.Value, "country"));
            }
        }

        var relays = new List<MullvadRelay>();
        if (!root.TryGetProperty("wireguard", out var wg)
            || !wg.TryGetProperty("relays", out var list)
            || list.ValueKind != JsonValueKind.Array)
        {
            return relays;
        }

        foreach (var relay in list.EnumerateArray())
        {
            var hostname = Str(relay, "hostname");
            if (string.IsNullOrWhiteSpace(hostname))
            {
                continue;
            }

            var location = Str(relay, "location");
            var place = location is not null && locations.TryGetValue(location, out var found) ? found : (null, null);
            relays.Add(new MullvadRelay(hostname, place.City, place.Country)
            {
                PublicKey = Str(relay, "public_key"),
                Ipv4 = Str(relay, "ipv4_addr_in"),
                Ipv6 = Str(relay, "ipv6_addr_in"),
                Active = !relay.TryGetProperty("active", out var active) || active.ValueKind != JsonValueKind.False,
            });
        }

        return relays;
    }

    public static MullvadRelay? Find(IReadOnlyList<MullvadRelay> relays, string? peerPublicKey, string? endpointHost)
    {
        if (!string.IsNullOrWhiteSpace(peerPublicKey))
        {
            var byKey = relays.FirstOrDefault(r => string.Equals(r.PublicKey, peerPublicKey, StringComparison.Ordinal));
            if (byKey is not null)
            {
                return byKey;
            }
        }

        if (string.IsNullOrWhiteSpace(endpointHost))
        {
            return null;
        }

        var host = endpointHost.Trim();
        return relays.FirstOrDefault(r =>
                   string.Equals(r.Ipv4, host, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(r.Ipv6, host, StringComparison.OrdinalIgnoreCase))
               ?? relays.FirstOrDefault(r =>
                   host.Equals(r.Hostname, StringComparison.OrdinalIgnoreCase)
                   || host.StartsWith(r.Hostname + ".", StringComparison.OrdinalIgnoreCase));
    }

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
