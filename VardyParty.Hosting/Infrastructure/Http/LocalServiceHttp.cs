using System.Net;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// Primary handler for every HttpClient that talks to the LAN LocalService. A connection to a
/// LAN address literal is accepted only for the certificate this device pinned, and once a pin
/// exists nothing is sent to LocalService over plain HTTP (<see cref="LocalServiceTlsGuardHandler"/>).
/// </summary>
public static class LocalServiceHttp
{
    public static HttpMessageHandler CreateHandler(ILocalServiceTrust trust) =>
        new LocalServiceTlsGuardHandler(trust)
        {
            InnerHandler = CreateSockets(trust)
        };

    /// <summary>Wraps an existing primary handler (e.g. the VPN-switchable one) with the downgrade guard.</summary>
    public static HttpMessageHandler Guard(ILocalServiceTrust trust, HttpMessageHandler inner) =>
        new LocalServiceTlsGuardHandler(trust) { InnerHandler = inner };

    private static SocketsHttpHandler CreateSockets(ILocalServiceTrust trust)
    {
        var handler = new SocketsHttpHandler
        {
            // LocalService is on the LAN: never through a system proxy.
            UseProxy = false,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.None
        };
        handler.SslOptions.RemoteCertificateValidationCallback = LocalServiceTls.ValidationCallback(trust);
        return handler;
    }
}
