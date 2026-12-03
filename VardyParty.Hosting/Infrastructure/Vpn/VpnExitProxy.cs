using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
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
/// LAN-facing CONNECT proxy. Callers must present the tunnel token from the
/// local-service. The dialer is the Mullvad tunnel.
/// </summary>
public sealed class VpnExitProxy : IAsyncDisposable
{
    private static readonly TimeSpan DialTimeout = TimeSpan.FromSeconds(15);

    private readonly TcpListener _listener;
    private readonly IVpnDialer _dialer;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _tokenReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _token;

    private VpnExitProxy(TcpListener listener, string token, IVpnDialer dialer)
    {
        _listener = listener;
        _token = token;
        _dialer = dialer;
        if (!string.IsNullOrEmpty(token))
        {
            _tokenReady.TrySetResult();
        }
    }

    public void UseToken(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return;
        }

        _token = token;
        _tokenReady.TrySetResult();
    }

    public void Stop()
    {
        _stop.Cancel();
        _listener.Stop();
    }

    public IPEndPoint LocalEndpoint => (IPEndPoint)_listener.LocalEndpoint;

    public static VpnExitProxy Start(IPAddress address, int port, string token, IVpnDialer dialer)
    {
        var listener = new TcpListener(address, port);
        listener.Start();
        var proxy = new VpnExitProxy(listener, token, dialer);
        _ = proxy.AcceptLoopAsync();
        return proxy;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        await Task.CompletedTask;
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            await _tokenReady.Task.WaitAsync(_stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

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
            var stream = client.GetStream();
            string header;
            try
            {
                header = await ReadHeaderAsync(stream, _stop.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }

            if (!TryConnectTarget(header, out var host, out var port) || !Authorized(header, _token))
            {
                await WriteAsync(stream, "HTTP/1.1 407 Proxy Authentication Required\r\n\r\n").ConfigureAwait(false);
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
                await WriteAsync(stream, "HTTP/1.1 502 Bad Gateway\r\n\r\n").ConfigureAwait(false);
                return;
            }

            await using (upstream)
            {
                await WriteAsync(stream, "HTTP/1.1 200 Connection Established\r\n\r\n").ConfigureAwait(false);
                using var copy = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                var inbound = CopyAsync(stream, upstream, copy.Token);
                var outbound = CopyAsync(upstream, stream, copy.Token);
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

    internal static bool Authorized(string header, string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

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
                return false;
            }

            var presented = Encoding.UTF8.GetBytes(value["Bearer ".Length..].Trim());
            var expected = Encoding.UTF8.GetBytes(token);
            return presented.Length == expected.Length
                && CryptographicOperations.FixedTimeEquals(presented, expected);
        }

        return false;
    }

    private static async Task<string> ReadHeaderAsync(NetworkStream stream, CancellationToken cancellationToken)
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

    private static Task WriteAsync(NetworkStream stream, string text)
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
