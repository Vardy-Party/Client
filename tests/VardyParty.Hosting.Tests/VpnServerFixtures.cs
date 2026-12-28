using System;
using System.Linq;
using System.Text.Json;

namespace VardyParty.Hosting.Tests;

/// <summary>Made-up relays and profiles for the best-server tests.</summary>
internal static class VpnServerFixtures
{
    public const string HereName = "zz-aaa-wg-001";
    public const string ThereName = "zz-bbb-wg-002";
    public const string HereAddress = "192.0.2.71";
    public const string ThereAddress = "192.0.2.72";

    public static readonly string PrivateKey = Key(1);
    public static readonly string HereKey = Key(2);
    public static readonly string ThereKey = Key(3);

    public static readonly MullvadRelay Here =
        new(HereName, "Northtown", "Testland") { PublicKey = HereKey, Ipv4 = HereAddress, Ipv6 = "2001:db8::71" };

    public static readonly MullvadRelay There =
        new(ThereName, "Southtown", "Testland") { PublicKey = ThereKey, Ipv4 = ThereAddress, Ipv6 = "2001:db8::72" };

    public static readonly MullvadRelay[] Relays = [Here, There];

    public static string Key(byte fill) => Convert.ToBase64String(Enumerable.Repeat(fill, 32).ToArray());

    public static string Conf(string? publicKey = null, string endpoint = HereAddress + ":51820") =>
        "# Device: Good Possum\n[Interface]\nPrivateKey = " + PrivateKey
        + "\nAddress = 10.64.0.2/32\nDNS = 10.64.0.1\n\n[Peer]\nPublicKey = " + (publicKey ?? HereKey)
        + "\nAllowedIPs = 0.0.0.0/0\nEndpoint = " + endpoint + "\n";

    public static string Moved => Conf(ThereKey, ThereAddress + ":51820");

    public static string RelayListJson => JsonSerializer.Serialize(new
    {
        locations = new { },
        wireguard = new
        {
            relays = Relays.Select(r => new { hostname = r.Hostname, public_key = r.PublicKey, ipv4_addr_in = r.Ipv4, active = true }),
        },
    });
}
