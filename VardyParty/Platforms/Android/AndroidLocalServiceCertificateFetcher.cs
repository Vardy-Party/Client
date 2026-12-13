using Javax.Net.Ssl;

namespace VardyParty;

/// <summary>
/// Reads the certificate LocalService presents using Android's own TLS stack. On Android 8.1/9
/// .NET cannot finish a handshake with a validation callback (see
/// <see cref="VardyParty.Ports.LocalServiceTls.UseCallbackFreeTls"/>), so the first look at the
/// self-signed certificate happens here. No application data is sent; the caller pins or checks
/// the returned certificate before any request goes out.
/// </summary>
internal static class AndroidLocalServiceCertificateFetcher
{
    private const int TimeoutMs = 5000;

    public static Task<byte[]?> FetchAsync(string host, int port, CancellationToken cancellationToken) =>
        Task.Run(() => Fetch(host, port, cancellationToken), cancellationToken);

    private static byte[]? Fetch(string host, int port, CancellationToken cancellationToken)
    {
        var capture = new CaptureTrustManager();
        try
        {
            var context = SSLContext.GetInstance("TLS")
                ?? throw new IOException("TLS is not available.");
            context.Init(null, [capture], null);
            using var socket = (SSLSocket)(context.SocketFactory?.CreateSocket()
                ?? throw new IOException("TLS sockets are not available."));
            using var cancel = cancellationToken.Register(() =>
            {
                try
                {
                    socket.Close();
                }
                catch (Java.Lang.Throwable)
                {
                    // Already closed.
                }
            });
            socket.Connect(new Java.Net.InetSocketAddress(host, port), TimeoutMs);
            socket.SoTimeout = TimeoutMs;
            socket.StartHandshake();
            return capture.Leaf;
        }
        catch (Java.Lang.Throwable ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Only reading the certificate: a handshake that got as far as the certificate counts.
            if (capture.Leaf is { } leaf)
            {
                return leaf;
            }

            throw new IOException("Android TLS: " + ex.Message, ex);
        }
    }

    private sealed class CaptureTrustManager : Java.Lang.Object, IX509TrustManager
    {
        public byte[]? Leaf { get; private set; }

        public void CheckClientTrusted(Java.Security.Cert.X509Certificate[]? chain, string? authType) =>
            throw new Java.Security.Cert.CertificateException("Not a server.");

        public void CheckServerTrusted(Java.Security.Cert.X509Certificate[]? chain, string? authType)
        {
            // Accepting here only lets the handshake finish so the certificate can be read; it is
            // never a trust decision (that is the pin, checked by the caller).
            Leaf = chain is { Length: > 0 } ? chain[0].GetEncoded() : null;
            if (Leaf is null)
            {
                throw new Java.Security.Cert.CertificateException("No certificate presented.");
            }
        }

        public Java.Security.Cert.X509Certificate[] GetAcceptedIssuers() => [];
    }
}
