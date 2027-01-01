using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using VardyParty.Ports;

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

/// <summary>One IPv4 address on one of this device's network interfaces.</summary>
public sealed record VpnLanInterface(IPAddress Address, NetworkInterfaceType Type, bool IsUp, bool HasGateway);

public interface IVpnLanInterfaces
{
    IReadOnlyList<VpnLanInterface> Read();
}

/// <summary>This device's IPv4 interface addresses. Empty where the platform does not list them.</summary>
public sealed class SystemLanInterfaces : IVpnLanInterfaces
{
    public IReadOnlyList<VpnLanInterface> Read()
    {
        try
        {
            var found = new List<VpnLanInterface>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var properties = nic.GetIPProperties();
                var hasGateway = properties.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                found.AddRange(properties.UnicastAddresses
                    .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(u => new VpnLanInterface(
                        u.Address,
                        nic.NetworkInterfaceType,
                        nic.OperationalStatus == OperationalStatus.Up,
                        hasGateway)));
            }

            return found;
        }
        catch (Exception ex) when (ex is NetworkInformationException or SocketException or PlatformNotSupportedException)
        {
            return [];
        }
    }
}

/// <summary>
/// Advertises the interface that reaches the local-service. Only 10/8, 172.16/12,
/// and 192.168/16 are accepted. Hostname order is not used. A local-service on this
/// device is found on loopback, which no other device can dial, so the address is then
/// this device's own LAN one: an Ethernet or Wi-Fi interface with a gateway (not a VPN
/// adapter or a virtual switch), preferring the one the default route uses.
/// </summary>
public sealed class RoutedLanAddress(IVpnRouteTable routes, IVpnLanInterfaces? interfaces = null) : IVpnLanAddress
{
    public const string MissingMessage = "This device has no LAN address for the VPN exit.";

    /// <summary>A documentation address (RFC 5737): asking the route toward it follows the default route and sends nothing.</summary>
    private static readonly IPAddress OffLan = IPAddress.Parse("192.0.2.1");

    private readonly IVpnLanInterfaces _interfaces = interfaces ?? new SystemLanInterfaces();

    public string Select(string serviceBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(serviceBaseUrl)
            || !Uri.TryCreate(serviceBaseUrl, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException(MissingMessage);
        }

        if (uri.IsLoopback)
        {
            return OwnLanAddress();
        }

        if (!IPAddress.TryParse(uri.IdnHost, out var remote))
        {
            throw new InvalidOperationException(MissingMessage);
        }

        return Choose(routes.LocalAddressToward(remote));
    }

    private string OwnLanAddress()
    {
        IPAddress? routed = null;
        try
        {
            routed = routes.LocalAddressToward(OffLan);
        }
        catch (SocketException)
        {
            // No default route (a LAN with no internet): the interface list decides.
        }

        var found = _interfaces.Read();
        var lan = found
            .Where(i => i.IsUp && i.HasGateway && IsLanType(i.Type) && IsPrivateV4(i.Address))
            .Select(i => i.Address)
            .ToList();

        // With no candidate (no list, or no gateway reported) the default route is the only
        // evidence left, but not when it is a tunnel or another adapter that is no LAN.
        if (lan.Count == 0 && found.Any(i => i.Address.Equals(routed) && !IsLanType(i.Type)))
        {
            throw new InvalidOperationException(MissingMessage);
        }

        return lan.Count == 0 || (routed is not null && lan.Contains(routed))
            ? Choose(routed)
            : lan[0].ToString();
    }

    private static bool IsLanType(NetworkInterfaceType type) => type is
        NetworkInterfaceType.Ethernet
        or NetworkInterfaceType.Wireless80211
        or NetworkInterfaceType.GigabitEthernet
        or NetworkInterfaceType.FastEthernetT
        or NetworkInterfaceType.FastEthernetFx;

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

/// <summary>Limits that keep an unauthenticated LAN peer from tying up the exit device.</summary>
public sealed record VpnExitProxyLimits(
    int MaxConnections = 256,
    int MaxUnauthenticated = 64,
    TimeSpan? PreAuthTimeout = null)
{
    public static VpnExitProxyLimits Default { get; } = new();

    /// <summary>Clock for <see cref="PreAuthTimeout"/>.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal TimeSpan HandshakeTimeout => PreAuthTimeout ?? TimeSpan.FromSeconds(10);
}

/// <summary>
/// LAN-facing CONNECT proxy. The listener is TLS with a per-session
/// self-signed certificate. Callers must pin <see cref="CertSha256"/> and
/// present an Auth0 access token (or, in tests, a fixed bearer) only after
/// the handshake. The dialer is the Mullvad tunnel.
/// Before a caller is authorised the proxy is deliberately cheap to hold open:
/// connections are capped, the handshake and header read share one short
/// timeout, and over-limit sockets are closed before any TLS work.
/// </summary>
public sealed class VpnExitProxy : IAsyncDisposable
{
    private static readonly TimeSpan DialTimeout = TimeSpan.FromSeconds(15);
    private const int MaxHeaderBytes = 8192;

    /// <summary>How much of a refused request the proxy reads and discards before closing (see <see cref="CloseGracefullyAsync"/>).</summary>
    private const int MaxDrainBytes = 64 * 1024;

    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(1);

    private long _drainedBytes;
    private int _handshakes;
    private Exception? _lastDrainFailure;

    /// <summary>Bytes read and discarded by <see cref="CloseGracefullyAsync"/> so far (a test hook: proves the drain reads).</summary>
    internal long DrainedBytes => Interlocked.Read(ref _drainedBytes);

    /// <summary>The last failure the drain swallowed, or null (a test hook; this class has no logger).</summary>
    internal Exception? LastDrainFailure => Volatile.Read(ref _lastDrainFailure);

    /// <summary>TLS handshakes completed so far (a test hook: says the proxy is now reading a header).</summary>
    internal int Handshakes => Volatile.Read(ref _handshakes);

    private readonly TcpListener _listener;
    private readonly IVpnDialer _dialer;
    private readonly IVpnProxyAuthenticator _authenticator;
    private readonly X509Certificate2 _certificate;
    private readonly VpnExitProxyLimits _limits;
    private readonly ExitPeerTracker? _peers;
    private readonly SemaphoreSlim _connections;
    private readonly SemaphoreSlim _unauthenticated;
    private readonly CancellationTokenSource _stop = new();
    private int _certificateDisposed;

    private VpnExitProxy(
        TcpListener listener,
        IVpnProxyAuthenticator authenticator,
        IVpnDialer dialer,
        X509Certificate2 certificate,
        VpnExitProxyLimits limits,
        ExitPeerTracker? peers)
    {
        _listener = listener;
        _authenticator = authenticator;
        _dialer = dialer;
        _certificate = certificate;
        _limits = limits;
        _peers = peers;
        _connections = new SemaphoreSlim(limits.MaxConnections, limits.MaxConnections);
        _unauthenticated = new SemaphoreSlim(limits.MaxUnauthenticated, limits.MaxUnauthenticated);
    }

    public string CertSha256 { get; private init; } = "";

    /// <summary>True once <see cref="Stop"/> or disposal has released the certificate and its key.</summary>
    internal bool CertificateDisposed => Volatile.Read(ref _certificateDisposed) == 1;

    public void UseToken(string token)
    {
        if (_authenticator is FixedVpnProxyAuthenticator fixedAuth)
        {
            fixedAuth.UseToken(token);
        }
    }

    /// <summary>Stops listening and disposes the certificate and key. Safe to call more than once.</summary>
    public void Stop()
    {
        _stop.Cancel();
        _listener.Stop();
        DisposeCertificateOnce();
    }

    public IPEndPoint LocalEndpoint => (IPEndPoint)_listener.LocalEndpoint;

    public static VpnExitProxy Start(IPAddress address, int port, string token, IVpnDialer dialer) =>
        Start(address, port, new FixedVpnProxyAuthenticator(token), dialer);

    public static VpnExitProxy Start(
        IPAddress address,
        int port,
        IVpnProxyAuthenticator authenticator,
        IVpnDialer dialer,
        VpnExitProxyLimits? limits = null,
        ExitPeerTracker? peers = null)
    {
        var listener = new TcpListener(address, port);
        listener.Start();
        var certificate = VpnExitTls.CreateSessionCertificate();
        // Callback-free clients in this process (the carrier relay on Android 8.1/9) need the DER.
        LocalServiceTls.RememberCertificate(certificate.RawData);
        var proxy = new VpnExitProxy(listener, authenticator, dialer, certificate, limits ?? VpnExitProxyLimits.Default, peers)
        {
            CertSha256 = VpnExitTls.Fingerprint(certificate)
        };
        _ = proxy.AcceptLoopAsync();
        return proxy;
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        await Task.CompletedTask;
    }

    private void DisposeCertificateOnce()
    {
        if (Interlocked.Exchange(ref _certificateDisposed, 1) == 0)
        {
            _certificate.Dispose();
        }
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

            // Over-limit peers are closed before any TLS work (an RSA/ECDSA
            // private-key operation is cheap for a client to trigger).
            if (!_connections.Wait(0))
            {
                client.Dispose();
                continue;
            }

            if (!_unauthenticated.Wait(0))
            {
                _connections.Release();
                client.Dispose();
                continue;
            }

            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        string? remote = null;
        var unauthenticatedHeld = true;
        void ReleaseUnauthenticated()
        {
            if (unauthenticatedHeld)
            {
                unauthenticatedHeld = false;
                _unauthenticated.Release();
            }
        }

        try
        {
            // Inside the try so a socket reset between accept and here still releases both permits.
            remote = TryGetRemoteAddress(client);
            using (client)
            {
                client.NoDelay = true;
                var tcp = client.GetStream();
                await using var ssl = new SslStream(tcp, leaveInnerStreamOpen: false);
                string header;
                bool headerTooLarge;
                try
                {
                    // One short budget covers the handshake and the request header.
                    using var budget = new CancellationTokenSource(_limits.HandshakeTimeout, _limits.Clock);
                    using var preAuth = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, budget.Token);
                    await ssl.AuthenticateAsServerAsync(VpnExitTls.ServerOptions(_certificate), preAuth.Token)
                        .ConfigureAwait(false);
                    Interlocked.Increment(ref _handshakes);
                    (header, headerTooLarge) = await ReadHeaderAsync(ssl, preAuth.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    return;
                }

                if (headerTooLarge)
                {
                    await WriteAsync(ssl, "HTTP/1.1 431 Request Header Fields Too Large\r\n\r\n").ConfigureAwait(false);
                    // Nothing more is asked of the unauthenticated budget: free the permit before the drain holds the socket.
                    ReleaseUnauthenticated();
                    await CloseGracefullyAsync(ssl).ConfigureAwait(false);
                    return;
                }

                var bearer = ReadBearer(header);
                var authorized = bearer is not null
                    && await _authenticator.AcceptAsync(bearer, _stop.Token).ConfigureAwait(false);
                ReleaseUnauthenticated();
                if (!TryConnectTarget(header, out var host, out var port) || !authorized)
                {
                    await WriteAsync(ssl, "HTTP/1.1 407 Proxy Authentication Required\r\n\r\n").ConfigureAwait(false);
                    await CloseGracefullyAsync(ssl).ConfigureAwait(false);
                    return;
                }

                Stream upstream;
                using var dialTimeout = new CancellationTokenSource(DialTimeout);
                try
                {
                    using var dialCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, dialTimeout.Token);
                    upstream = await _dialer.DialAsync(host, port, dialCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Pass the reason on, so the adopting device can report it (local-service#49).
                    var reason = VpnOpenFailure.From(ex, dialTimeout.IsCancellationRequested);
                    var named = reason is null ? "" : $"{VpnOpenFailure.HeaderName}: {reason}\r\n";
                    await WriteAsync(ssl, $"HTTP/1.1 502 Bad Gateway\r\n{named}\r\n").ConfigureAwait(false);
                    await CloseGracefullyAsync(ssl).ConfigureAwait(false);
                    return;
                }

                await using (upstream)
                {
                    await WriteAsync(ssl, "HTTP/1.1 200 Connection Established\r\n\r\n").ConfigureAwait(false);
                    _peers?.Opened(remote);
                    try
                    {
                        using var copy = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                        var inbound = CopyAsync(ssl, upstream, copy.Token);
                        var outbound = CopyAsync(upstream, ssl, copy.Token);
                        await Task.WhenAny(inbound, outbound).ConfigureAwait(false);
                        copy.Cancel();
                    }
                    finally
                    {
                        _peers?.Closed(remote);
                    }
                }
            }
        }
        finally
        {
            ReleaseUnauthenticated();
            _connections.Release();
        }
    }

    /// <summary>The caller's address, or null when the socket cannot say (reset or disposed).</summary>
    internal static string? TryGetRemoteAddress(TcpClient client)
    {
        try
        {
            return (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString();
        }
        catch (Exception)
        {
            return null;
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

    /// <summary>
    /// Reads up to <see cref="MaxHeaderBytes"/> looking for the blank line.
    /// A header that does not end inside that bound is reported as too large
    /// so an oversized bearer never reaches the authenticator.
    /// </summary>
    private static async Task<(string Header, bool TooLarge)> ReadHeaderAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxHeaderBytes];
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
                return (Encoding.ASCII.GetString(buffer, 0, size), false);
            }
        }

        var text = Encoding.ASCII.GetString(buffer, 0, size);
        return (text, size >= buffer.Length);
    }

    /// <summary>
    /// Answers are written and the connection closed with the rest of a long request header possibly still unread. A plain
    /// close then resets the connection and can take the answer (the 431) with it (#255). So: send the TLS close, then read
    /// and throw away what the client still sends for a moment (bounded in bytes and time), then close.
    /// </summary>
    private async Task CloseGracefullyAsync(SslStream ssl)
    {
        try
        {
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            drain.CancelAfter(DrainTimeout);
            await ssl.ShutdownAsync().ConfigureAwait(false);
            var buffer = new byte[4096];
            var drained = 0;
            while (drained < MaxDrainBytes)
            {
                var read = await ssl.ReadAsync(buffer, drain.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                drained += read;
                Interlocked.Add(ref _drainedBytes, read);
            }
        }
        catch (OperationCanceledException)
        {
            // The drain budget ran out (or the proxy is stopping): expected.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or System.Security.Authentication.AuthenticationException)
        {
            // Best effort: the client may already be gone. Kept for tests; there is no logger in this class.
            Volatile.Write(ref _lastDrainFailure, ex);
        }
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
