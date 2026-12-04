using System.Net;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// The DoH endpoint used by <see cref="CloudflareDnsOverHttpsClient"/>,
/// sourced from <see cref="DnsOverHttpsDefaults"/> so the resolver address
/// and host are defined in one place (bindable settings can replace them
/// later). Also feeds the local-service resolver header.
/// </summary>
public sealed class CloudflareDnsOverHttpsEndpoint : IDnsOverHttpsEndpoint
{
    public IPAddress Address => DnsOverHttpsDefaults.Address;

    public string Host => DnsOverHttpsDefaults.ResolverHost;
}
