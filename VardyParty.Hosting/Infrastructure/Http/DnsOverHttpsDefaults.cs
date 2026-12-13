using System.Net;

namespace VardyParty.Hosting;

/// <summary>
/// The single definition of the DNS-over-HTTPS resolver the app uses:
/// address and host name. <see cref="CloudflareDnsOverHttpsEndpoint"/> defers
/// here, and the DoH client consumes the endpoint, so swapping the resolver
/// later is a one-place change (today: 1.1.1.1 / cloudflare-dns.com).
/// </summary>
public static class DnsOverHttpsDefaults
{
    public static readonly IPAddress Address = IPAddress.Parse("1.1.1.1");

    public const string ResolverHost = "cloudflare-dns.com";
}
