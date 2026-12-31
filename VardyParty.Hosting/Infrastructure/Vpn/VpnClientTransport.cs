using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// Routes VardyParty Client internet TCP connections through the active Mullvad
/// tunnel (either local wireproxy or a LAN exit device's authenticated CONNECT
/// proxy). Hostnames are forwarded directly so DNS resolves inside WireGuard.
/// </summary>
public interface IVpnClientTransport
{
    bool IsActive { get; }

    event Action? Changed;

    /// <summary>
    /// Raised when a dial through the active tunnel fails (CONNECT timeout,
    /// proxy closed, fail-closed dialer, etc.). <see cref="VpnCoordinator"/>
    /// debounces it: only repeated failures with no successful dial in between
    /// (or a failed health probe) count as a VPN failure, so one proxy close
    /// that an HTTP retry rides out does not flip the chip to Reconnecting.
    /// </summary>
    event Action<Exception>? ConnectFailed;

    /// <summary>
    /// Raised after a dial through the active tunnel succeeds. Clears a sticky
    /// CONNECT failure so the chip can return to Connected.
    /// </summary>
    event Action? ConnectSucceeded;

    Task<Stream> ConnectAsync(string host, int port, CancellationToken cancellationToken);
}

/// <summary>
/// The control side of the client route: <see cref="VpnCoordinator"/> installs and clears the dialer every
/// Client connection uses. <see cref="IVpnClientTransport"/> is the dialling side of the same object.
/// </summary>
public interface IVpnClientRoute
{
    /// <summary>A dialer (a tunnel, or the blocking one) is installed: nothing goes direct.</summary>
    bool IsActive { get; }

    /// <summary>The installed dialer; null when connections go direct.</summary>
    IVpnDialer? CurrentDialer { get; }

    event Action<Exception>? ConnectFailed;

    event Action? ConnectSucceeded;

    void Use(IVpnDialer dialer);

    void Clear();

    /// <summary>
    /// <see cref="Use"/>, naming where the dialer leads, so that a dialer built again for the same exit
    /// is not a change of exit (Client#456). The name is kept in memory and never logged.
    /// </summary>
    void Use(IVpnDialer dialer, string? exit);

    /// <summary>The way out is the same route but another server at the far end of it.</summary>
    void NoteExitChanged();
}

public sealed class VpnClientTransport : IVpnClientTransport, IVpnClientRoute
{
    private readonly object _gate = new();
    private IVpnDialer? _dialer;
    private readonly LocalServiceConnection? _connection;

    public VpnClientTransport(LocalServiceConnection? connection = null) => _connection = connection;

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return _dialer is not null;
            }
        }
    }

    /// <inheritdoc />
    public IVpnDialer? CurrentDialer
    {
        get
        {
            lock (_gate)
            {
                return _dialer;
            }
        }
    }

    public event Action? Changed;

    public event Action<Exception>? ConnectFailed;

    public event Action? ConnectSucceeded;

    /// <summary>The last way out that carried traffic: null before any, and after <see cref="Clear"/> directs it.</summary>
    private object? _exit;

    public void Use(IVpnDialer dialer) => Use(dialer, null);

    public void Use(IVpnDialer dialer, string? exit)
    {
        ArgumentNullException.ThrowIfNull(dialer);
        var blocks = dialer is FailClosedDialer;
        bool moved;
        lock (_gate)
        {
            _dialer = dialer;
            var next = (object?)exit ?? dialer;
            moved = !blocks && !Equals(_exit, next);
            if (moved)
            {
                _exit = next;
            }
        }

        // Said first: a search must be stopped before dropping the old connections fails its probes.
        if (blocks)
        {
            _connection?.NoteRouteBlocked();
        }

        Changed?.Invoke();
        if (moved)
        {
            _connection?.NoteExitChanged();
        }
    }

    public void NoteExitChanged()
    {
        // The route stays, but cookies, pooled connections and the location belong to the old server.
        Changed?.Invoke();
        _connection?.NoteExitChanged();
    }

    public void Clear()
    {
        var hadDialer = false;
        lock (_gate)
        {
            if (_dialer is not null)
            {
                _dialer = null;
                _exit = null;
                hadDialer = true;
            }
        }

        if (hadDialer)
        {
            Changed?.Invoke();
            _connection?.NoteExitChanged();
        }
    }

    public async Task<Stream> ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        IVpnDialer? dialer;
        lock (_gate)
        {
            dialer = _dialer;
        }

        if (dialer is null)
        {
            var missing = new IOException("VPN tunnel is not connected.");
            NotifyConnectFailed(missing);
            throw missing;
        }

        try
        {
            var stream = await dialer.DialAsync(host, port, cancellationToken).ConfigureAwait(false);
            NotifyConnectSucceeded();
            return stream;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Caller aborted (handler rotate, playlist cancel, dispose). Not a
            // tunnel fault — do not latch Reconnecting / run self-test.
            throw;
        }
        catch (Exception ex) when (
            ex is IOException
                or OperationCanceledException
                or TimeoutException
                or HttpRequestException
                or SocketException)
        {
            // OperationCanceledException here is an unsolicited cancel (e.g.
            // HttpClient timeout without the caller's token firing).
            NotifyConnectFailed(ex);
            throw;
        }
    }

    private void NotifyConnectFailed(Exception ex)
    {
        try
        {
            ConnectFailed?.Invoke(ex);
        }
        catch
        {
            // Subscribers must not break dialers.
        }
    }

    internal void NotifyConnectSucceeded()
    {
        try
        {
            ConnectSucceeded?.Invoke();
        }
        catch
        {
            // Subscribers must not break dialers.
        }
    }

    /// <summary>
    /// Loopback, RFC1918 private LAN, link-local, ULA, and mDNS hosts stay on
    /// the local network so local-service and loopback media proxies never go
    /// into Mullvad. Backed by <see cref="LocalHostClassifier"/> (shared with
    /// the DNS resolver) so the two surfaces cannot drift apart.
    /// </summary>
    public static bool ShouldBypass(string host) => LocalHostClassifier.IsLocal(host);
}

/// <summary>
/// Shared HTTP CONNECT framing over a TCP stream. Reads response headers
/// byte-by-byte up to <c>\r\n\r\n</c> so zero bytes of the tunnelled TLS
/// handshake are ever over-read into the header buffer.
/// </summary>
internal static class HttpConnectTunnel
{
    private const int MaxHeaderBytes = 8192;

    public static async Task<Stream> DialAsync(
        string proxyHost,
        int proxyPort,
        string targetHost,
        int targetPort,
        string? bearerToken,
        CancellationToken cancellationToken,
        string? pinSha256 = null)
    {
        // A credential is only ever written inside a pinned TLS session. No pin means
        // no connection, never a clear-text fallback.
        if (!string.IsNullOrEmpty(bearerToken) && string.IsNullOrWhiteSpace(pinSha256))
        {
            throw new IOException("The VPN exit has no certificate pin; refusing to send credentials in clear text.");
        }

        var client = new TcpClient { NoDelay = true };
        try
        {
            if (IPAddress.TryParse(proxyHost, out var proxyIp))
            {
                await client.ConnectAsync(proxyIp, proxyPort, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await client.ConnectAsync(proxyHost, proxyPort, cancellationToken).ConfigureAwait(false);
            }

            Stream stream = client.GetStream();
            if (!string.IsNullOrWhiteSpace(pinSha256) && LocalServiceTls.UseCallbackFreeTls)
            {
                // Android 8.1/9: a validation callback breaks the handshake; trust only the pin as root.
                stream = await LocalServiceTls.AuthenticateCallbackFreeAsync(
                        stream,
                        proxyHost,
                        proxyPort,
                        pinSha256,
                        cancellationToken,
                        VpnExitTls.TlsHostName)
                    .ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(pinSha256))
            {
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                try
                {
                    await ssl.AuthenticateAsClientAsync(VpnExitTls.ClientOptions(pinSha256), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch
                {
                    await ssl.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                stream = ssl;
            }

            var authority = FormatAuthority(targetHost, targetPort);
            var builder = new StringBuilder(160);
            builder.Append("CONNECT ").Append(authority).Append(" HTTP/1.1\r\n");
            builder.Append("Host: ").Append(authority).Append("\r\n");
            if (!string.IsNullOrEmpty(bearerToken))
            {
                builder.Append("Proxy-Authorization: Bearer ").Append(bearerToken).Append("\r\n");
            }

            builder.Append("\r\n");
            var request = Encoding.ASCII.GetBytes(builder.ToString());
            await stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);

            var header = await ReadResponseHeaderAsync(stream, cancellationToken).ConfigureAwait(false);
            var statusLine = StatusLineOf(header);
            if (!IsSuccessStatusLine(statusLine))
            {
                throw new VpnTunnelRefusedException(
                    $"WireGuard tunnel rejected the connection ({statusLine.Trim()}).",
                    VpnOpenFailure.FromResponseHeader(header));
            }

            return new OwnedTcpStream(stream, client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal static async Task<string> ReadStatusLineAndDrainHeadersAsync(Stream stream, CancellationToken cancellationToken) =>
        StatusLineOf(await ReadResponseHeaderAsync(stream, cancellationToken).ConfigureAwait(false));

    private static string StatusLineOf(string header)
    {
        var lineEnd = header.IndexOf("\r\n", StringComparison.Ordinal);
        return lineEnd >= 0 ? header[..lineEnd] : header;
    }

    private static async Task<string> ReadResponseHeaderAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[MaxHeaderBytes];
        var single = new byte[1];
        var length = 0;
        var matched = 0;
        while (length < header.Length)
        {
            var read = await stream.ReadAsync(single, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            var b = single[0];
            header[length++] = b;
            matched = matched switch
            {
                0 => b == (byte)'\r' ? 1 : 0,
                1 => b == (byte)'\n' ? 2 : (b == (byte)'\r' ? 1 : 0),
                2 => b == (byte)'\r' ? 3 : 0,
                3 => b == (byte)'\n' ? 4 : (b == (byte)'\r' ? 1 : 0),
                _ => 0
            };

            if (matched == 4)
            {
                break;
            }
        }

        if (matched != 4)
        {
            throw new IOException("WireGuard tunnel closed before completing CONNECT.");
        }

        return Encoding.ASCII.GetString(header, 0, length);
    }

    private static bool IsSuccessStatusLine(string statusLine)
    {
        if (!statusLine.StartsWith("HTTP/1.1 ", StringComparison.Ordinal)
            && !statusLine.StartsWith("HTTP/1.0 ", StringComparison.Ordinal))
        {
            return false;
        }

        var codeSpan = statusLine.AsSpan(9);
        return codeSpan.Length >= 3 && codeSpan[0] == '2' && char.IsAsciiDigit(codeSpan[1]) && char.IsAsciiDigit(codeSpan[2]);
    }

    private static string FormatAuthority(string host, int port)
    {
        var needsBrackets = host.Contains(':', StringComparison.Ordinal)
            && !(host.StartsWith('[') && host.EndsWith(']'));
        return needsBrackets ? $"[{host}]:{port}" : $"{host}:{port}";
    }

    /// <summary>
    /// A dialled tunnel and its socket, closed once however many threads ask. The relay closes a link from the
    /// side that drops it and from its writer at the same moment, and on Android an SslStream closed twice at
    /// once frees one GC handle twice (dotnet/runtime#137872), which crashes a later finalizer (Client#392).
    /// </summary>
    internal sealed class OwnedTcpStream(Stream inner, TcpClient client) : Stream
    {
        private int _closed;

        private bool ClaimClose() => Interlocked.Exchange(ref _closed, 1) == 0;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.WriteAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing && ClaimClose())
            {
                try
                {
                    inner.Dispose();
                }
                finally
                {
                    client.Dispose();
                }
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (ClaimClose())
            {
                try
                {
                    await inner.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    client.Dispose();
                }
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// CONNECT to another LAN device's <see cref="VpnExitProxy"/> over TLS,
/// pinning the session certificate fingerprint from LocalService, and
/// presenting the caller's Auth0 access token only after the handshake.
/// Used by Android TV and other non-exit clients on the LAN so their
/// internet HTTP and HLS video share the exit device's Mullvad IP.
/// </summary>
public sealed class RemoteExitProxyDialer(
    string listenHost,
    int listenPort,
    Func<CancellationToken, Task<string?>> accessTokenProvider,
    string pinSha256) : IVpnDialer
{
    public string ListenHost { get; } = listenHost;

    public int ListenPort { get; } = listenPort;

    public string PinSha256 { get; } = pinSha256;

    /// <summary>
    /// The access token is resolved on every dial: tokens expire, and a dialer that
    /// kept one would be refused by the exit once it did.
    /// </summary>
    public async Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken)
    {
        var token = await accessTokenProvider(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new IOException("Not signed in; cannot authenticate to the VPN exit.");
        }

        return await HttpConnectTunnel.DialAsync(ListenHost, ListenPort, host, port, token, cancellationToken, PinSha256)
            .ConfigureAwait(false);
    }
}
