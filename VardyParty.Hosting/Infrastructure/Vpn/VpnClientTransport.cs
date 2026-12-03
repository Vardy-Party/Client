using System.Net;
using System.Net.Sockets;
using System.Text;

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

    Task<Stream> ConnectAsync(string host, int port, CancellationToken cancellationToken);
}

public sealed class VpnClientTransport : IVpnClientTransport
{
    private readonly object _gate = new();
    private IVpnDialer? _dialer;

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

    public event Action? Changed;

    public void Use(IVpnDialer dialer)
    {
        ArgumentNullException.ThrowIfNull(dialer);
        lock (_gate)
        {
            _dialer = dialer;
        }

        Changed?.Invoke();
    }

    public void Clear()
    {
        var hadDialer = false;
        lock (_gate)
        {
            if (_dialer is not null)
            {
                _dialer = null;
                hadDialer = true;
            }
        }

        if (hadDialer)
        {
            Changed?.Invoke();
        }
    }

    public Task<Stream> ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        IVpnDialer? dialer;
        lock (_gate)
        {
            dialer = _dialer;
        }

        if (dialer is null)
        {
            throw new IOException("VPN tunnel is not connected.");
        }

        return dialer.DialAsync(host, port, cancellationToken);
    }

    /// <summary>
    /// Loopback, RFC1918 private LAN, link-local, ULA, and mDNS hosts stay on
    /// the local network so local-service and loopback media proxies never go
    /// into Mullvad.
    /// </summary>
    public static bool ShouldBypass(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var trimmed = host.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            trimmed = trimmed[1..^1];
        }

        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(trimmed, out var ip))
        {
            return false;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            if (bytes[0] == 10 || bytes[0] == 127)
            {
                return true;
            }

            if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            {
                return true;
            }

            if (bytes[0] == 192 && bytes[1] == 168)
            {
                return true;
            }

            if (bytes[0] == 169 && bytes[1] == 254)
            {
                return true;
            }

            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal)
            {
                return true;
            }

            var bytes = ip.GetAddressBytes();
            // Unique local IPv6 (fc00::/7).
            return (bytes[0] & 0xfe) == 0xfc;
        }

        return false;
    }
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
        CancellationToken cancellationToken)
    {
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

            var stream = client.GetStream();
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

            var statusLine = await ReadStatusLineAndDrainHeadersAsync(stream, cancellationToken).ConfigureAwait(false);
            if (!IsSuccessStatusLine(statusLine))
            {
                throw new IOException("WireGuard tunnel rejected the connection.");
            }

            return new OwnedTcpStream(stream, client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal static async Task<string> ReadStatusLineAndDrainHeadersAsync(Stream stream, CancellationToken cancellationToken)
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

        var text = Encoding.ASCII.GetString(header, 0, length);
        var lineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
        return lineEnd >= 0 ? text[..lineEnd] : text;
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

    private sealed class OwnedTcpStream(Stream inner, TcpClient client) : Stream
    {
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
            if (disposing)
            {
                inner.Dispose();
                client.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            client.Dispose();
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// CONNECT to another LAN device's <see cref="VpnExitProxy"/> using the
/// tunnel token issued by local-service. Used by Android TV and other
/// non-exit clients on the LAN so their internet HTTP and HLS video share the
/// exit device's Mullvad IP.
/// </summary>
public sealed class RemoteExitProxyDialer(string listenHost, int listenPort, string tunnelToken) : IVpnDialer
{
    public string ListenHost { get; } = listenHost;

    public int ListenPort { get; } = listenPort;

    public string TunnelToken { get; } = tunnelToken;

    public Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken) =>
        HttpConnectTunnel.DialAsync(ListenHost, ListenPort, host, port, TunnelToken, cancellationToken);
}
