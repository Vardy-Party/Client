using System.Net.Sockets;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// HTTPS to LocalService without a certificate validation callback, for devices where a callback
/// breaks the handshake (<see cref="LocalServiceTls.UseCallbackFreeTls"/>). A request to
/// https://{LocalService} is sent to the inner handler as http:// on the same host and port, and
/// the inner handler's connect step wraps every such connection in TLS that trusts only the pinned
/// certificate (<see cref="LocalServiceTls.AuthenticateCallbackFreeAsync"/>). Nothing ever leaves
/// the device in plain text: without a pin the request fails before a connection is opened.
/// </summary>
public sealed class LocalServiceCallbackFreeTlsHandler(Func<string, bool> isLocalService, Func<string?> pin) : DelegatingHandler
{
    private static readonly HttpRequestOptionsKey<string> PinKey = new("VardyParty.LocalServiceTlsPin");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // ClientWebSocket hands wss:// straight to the handler (SocketsHttpHandler speaks ws/wss).
        if (request.RequestUri is not { Scheme: "https" or "wss" } original || !isLocalService(original.Host))
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var sha256 = pin();
        if (!LocalServiceTls.IsFingerprint(sha256))
        {
            throw new HttpRequestException("The local-service certificate is not trusted yet.");
        }

        request.Options.Set(PinKey, sha256!);
        var plainScheme = original.Scheme == "wss" ? "ws" : Uri.UriSchemeHttp;
        request.RequestUri = new UriBuilder(original) { Scheme = plainScheme, Port = original.Port }.Uri;
        try
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            request.RequestUri = original;
        }
    }

    /// <summary>The inner handler: plain HTTP/1.1 framing over a connection this class secures.</summary>
    public static SocketsHttpHandler CreateInner() => new()
    {
        // LocalService is on the LAN: never through a system proxy.
        UseProxy = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = System.Net.DecompressionMethods.None,
        ConnectCallback = ConnectAsync
    };

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        // Only requests this handler rewrote reach the inner handler as http to LocalService;
        // anything else has no pin and is refused rather than sent in plain text.
        if (!context.InitialRequestMessage.Options.TryGetValue(PinKey, out var sha256))
        {
            throw new HttpRequestException(LocalServiceTls.DowngradeMessage);
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(context.DnsEndPoint, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        var network = new NetworkStream(socket, ownsSocket: true);
        try
        {
            return await LocalServiceTls.AuthenticateCallbackFreeAsync(
                network,
                context.DnsEndPoint.Host,
                context.DnsEndPoint.Port,
                sha256,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await network.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
