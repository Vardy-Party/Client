using System.Net;

namespace VardyParty.Ports;

/// <summary>
/// The DNS-over-HTTPS resolver address the app already uses for its own
/// lookups. Local LAN play forwards this IP so the resolver browser uses the
/// same authority, and <see cref="Address"/> is the default-defined address
/// the DoH client itself connects to. <see cref="Host"/> is the TLS SNI /
/// Host name for the resolver endpoint.
/// </summary>
public interface IDnsOverHttpsEndpoint
{
    IPAddress Address { get; }

    string Host { get; }
}
