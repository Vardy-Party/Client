using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace VardyParty.Hosting;

public interface IVpnDialer
{
    Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken);
}

public interface IVpnLanAddress
{
    string Select(string serviceBaseUrl);
}

public interface IVpnRouteTable
{
    IPAddress? LocalAddressToward(IPAddress remote);
}

/// <summary>
/// The IPv4 address of the interface that would send a datagram to the local-service.
/// Connecting a UDP socket does not transmit a packet.
/// </summary>
public sealed class UdpRouteTable : IVpnRouteTable
{
    public IPAddress? LocalAddressToward(IPAddress remote)
    {
        if (remote.AddressFamily != AddressFamily.InterNetwork)
        {
            return null;
        }

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(remote, 9);
        return (socket.LocalEndPoint as IPEndPoint)?.Address;
    }
}

/// <summary>
/// Advertises the interface that reaches the local-service. Only 10/8, 172.16/12,
/// and 192.168/16 are accepted. Hostname order is not used.
/// </summary>
public sealed class RoutedLanAddress(IVpnRouteTable routes) : IVpnLanAddress
{
    public const string MissingMessage = "This device has no LAN address for the VPN exit.";

    public string Select(string serviceBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(serviceBaseUrl)
            || !Uri.TryCreate(serviceBaseUrl, UriKind.Absolute, out var uri)
            || !IPAddress.TryParse(uri.IdnHost, out var remote))
        {
            throw new InvalidOperationException(MissingMessage);
        }

        return Choose(routes.LocalAddressToward(remote));
    }

    public static string Choose(IPAddress? interfaceTowardService)
    {
        if (!IsPrivateV4(interfaceTowardService))
        {
            throw new InvalidOperationException(MissingMessage);
        }

        return interfaceTowardService!.ToString();
    }

    public static bool IsPrivateV4(IPAddress? address)
    {
        if (address is null
            || address.AddressFamily != AddressFamily.InterNetwork
            || IPAddress.IsLoopback(address))
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        if (bytes[0] == 10)
        {
            return true;
        }

        if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
        {
            return true;
        }

        return bytes[0] == 192 && bytes[1] == 168;
    }
}

/// <summary>
/// LAN-facing CONNECT proxy. The listener is TLS with a per-session
/// self-signed certificate. Callers must pin <see cref="CertSha256"/> and
/// present an Auth0 access token (or, in tests, a fixed bearer) only after
/// the handshake. The dialer is the Mullvad tunnel.
/// </summary>
public sealed class VpnExitProxy : IAsyncDisposable
{
    private static readonly TimeSpan DialTimeout = TimeSpan.FromSeconds(15);

    private readonly TcpListener _listener;
    private readonly IVpnDialer _dialer;
    private readonly IVpnProxyAuthenticator _authenticator;
    private readonly X509Certificate2 _certificate;
    private readonly CancellationTokenSource _stop = new();

    private VpnExitProxy(
        TcpListener listener,
        IVpnProxyAuthenticator authenticator,
        IVpnDialer dialer,
        X509Certificate2 certificate)
    {
        _listener = listener;
        _authenticator = authenticator;
        _dialer = dialer;
        _certificate = certificate;
    }

    public string CertSha256 { get; private init; } = "";

    public void UseToken(string token)
    {
        if (_authenticator is FixedVpnProxyAuthenticator fixedAuth)
        {
            fixedAuth.UseToken(token);
        }
    }

    public void Stop()
    {
        _stop.Cancel();
        _listener.Stop();
    }

    public IPEndPoint LocalEndpoint => (IPEndPoint)_listener.LocalEndpoint;

    public static VpnExitProxy Start(IPAddress address, int port, string token, IVpnDialer dialer) =>
        Start(address, port, new FixedVpnProxyAuthenticator(token), dialer);

    public static VpnExitProxy Start(
        IPAddress address,
        int port,
        IVpnProxyAuthenticator authenticator,
        IVpnDialer dialer)
    {
        var listener = new TcpListener(address, port);
        listener.Start();
        var certificate = VpnExitTls.CreateSessionCertificate();
        var proxy = new VpnExitProxy(listener, authenticator, dialer, certificate)
        {
            CertSha256 = VpnExitTls.Fingerprint(certificate)
        };
        _ = proxy.AcceptLoopAsync();
        return proxy;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        _certificate.Dispose();
        await Task.CompletedTask;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException or SocketException)
            {
                return;
            }

            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            var tcp = client.GetStream();
            await using var ssl = new SslStream(tcp, leaveInnerStreamOpen: false);
            try
            {
                await ssl.AuthenticateAsServerAsync(VpnExitTls.ServerOptions(_certificate), _stop.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }

            string header;
            try
            {
                header = await ReadHeaderAsync(ssl, _stop.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }

            var bearer = ReadBearer(header);
            var authorized = bearer is not null
                && await _authenticator.AcceptAsync(bearer, _stop.Token).ConfigureAwait(false);
            if (!TryConnectTarget(header, out var host, out var port) || !authorized)
            {
                await WriteAsync(ssl, "HTTP/1.1 407 Proxy Authentication Required\r\n\r\n").ConfigureAwait(false);
                return;
            }

            Stream upstream;
            try
            {
                using var dialCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                dialCts.CancelAfter(DialTimeout);
                upstream = await _dialer.DialAsync(host, port, dialCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                await WriteAsync(ssl, "HTTP/1.1 502 Bad Gateway\r\n\r\n").ConfigureAwait(false);
                return;
            }

            await using (upstream)
            {
                await WriteAsync(ssl, "HTTP/1.1 200 Connection Established\r\n\r\n").ConfigureAwait(false);
                using var copy = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                var inbound = CopyAsync(ssl, upstream, copy.Token);
                var outbound = CopyAsync(upstream, ssl, copy.Token);
                await Task.WhenAny(inbound, outbound).ConfigureAwait(false);
                copy.Cancel();
            }
        }
    }

    internal static bool TryConnectTarget(string header, out string host, out int port)
    {
        host = "";
        port = 443;
        var line = header.Split("\r\n", 2)[0];
        var parts = line.Split(' ');
        if (parts.Length < 2 || !parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var target = parts[1];
        var colon = target.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(target[(colon + 1)..], out port))
        {
            host = target;
            port = 443;
            return host.Length > 0;
        }

        host = target[..colon];
        return host.Length > 0 && port is > 0 and <= 65535;
    }

    internal static bool Authorized(string header, string token) =>
        new FixedVpnProxyAuthenticator(token)
            .AcceptAsync(ReadBearer(header) ?? "", CancellationToken.None)
            .GetAwaiter()
            .GetResult();

    internal static string? ReadBearer(string header)
    {
        const string name = "proxy-authorization:";
        foreach (var line in header.Split("\r\n"))
        {
            if (!line.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = line[name.Length..].Trim();
            if (!value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var presented = value["Bearer ".Length..].Trim();
            return string.IsNullOrEmpty(presented) ? null : presented;
        }

        return null;
    }

    private static async Task<string> ReadHeaderAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        var size = 0;
        while (size < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(size), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            size += read;
            if (Encoding.ASCII.GetString(buffer, 0, size).Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                break;
            }
        }

        return Encoding.ASCII.GetString(buffer, 0, size);
    }

    private static Task WriteAsync(Stream stream, string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        return stream.WriteAsync(bytes).AsTask();
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await from.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }

                await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // The other side closed the tunnel.
        }
    }
}
