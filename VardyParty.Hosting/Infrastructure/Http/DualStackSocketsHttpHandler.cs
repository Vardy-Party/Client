using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// Managed <see cref="SocketsHttpHandler"/> for internet HTTP. Android
/// <see cref="HttpClientHandler"/> is OkHttp, which can hang on a black-holed
/// address family. This factory does not prefer IPv4 or IPv6: connect races
/// both families (RFC 8305 Happy Eyeballs). Callers must not sort or filter
/// addresses. LAN clients should keep the default factory handler.
/// </summary>
public static class DualStackSocketsHttpHandler
{
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan PerAddressTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan HappyEyeballsResolutionDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>A connection still opening after this is logged stage by stage (<see cref="ConnectTrace"/>).</summary>
    public static readonly TimeSpan SlowConnect = TimeSpan.FromSeconds(2);

    private static readonly HttpRequestOptionsKey<ConnectTrace> TraceKey = new("VardyParty.ConnectTrace");

    public readonly record struct ConnectPlan(
        IReadOnlyList<IPAddress> Ipv6,
        IReadOnlyList<IPAddress> Ipv4);

    public delegate Task<Stream> AddressConnect(
        IPAddress address,
        int port,
        CancellationToken cancellationToken);

    public static ConnectPlan PlanConnect(IEnumerable<IPAddress> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);

        var ipv6 = new List<IPAddress>();
        var ipv4 = new List<IPAddress>();
        foreach (var address in addresses)
        {
            switch (address.AddressFamily)
            {
                case AddressFamily.InterNetworkV6:
                    ipv6.Add(address);
                    break;
                case AddressFamily.InterNetwork:
                    ipv4.Add(address);
                    break;
            }
        }

        return new ConnectPlan(ipv6, ipv4);
    }

    /// <summary>
    /// WSL and some resolvers return AAAA only while A records exist. Happy
    /// Eyeballs never starts, then IPv6 black-holes for <see cref="PerAddressTimeout"/>.
    /// Merge A records when the first lookup had no IPv4.
    /// </summary>
    public static ConnectPlan WithSupplementalIpv4(ConnectPlan plan, IEnumerable<IPAddress> extraIpv4)
    {
        ArgumentNullException.ThrowIfNull(extraIpv4);

        if (plan.Ipv4.Count > 0)
            return plan;

        var ipv4 = extraIpv4
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork)
            .ToList();
        return ipv4.Count == 0 ? plan : new ConnectPlan(plan.Ipv6, ipv4);
    }

    public static SocketsHttpHandler Create(
        bool ignoreSslCertificateErrors = false,
        bool useCookies = true,
        IHostNameResolver? hostNameResolver = null,
        IVpnClientTransport? vpnTransport = null,
        ILocalServiceTrust? localServiceTrust = null,
        CookieContainer? cookieContainer = null,
        ILogger? connectLogger = null,
        TimeSpan? slowConnect = null,
        TimeProvider? connectTime = null)
    {
        var resolver = hostNameResolver ?? SystemDnsHostNameResolver.Instance;
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = ConnectTimeout,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseCookies = useCookies,
            ConnectCallback = (context, cancellationToken) =>
                ConnectViaDnsAsync(
                    context, resolver, vpnTransport, connectLogger, slowConnect ?? SlowConnect, connectTime, cancellationToken)
        };

        if (connectLogger is not null)
        {
            // Runs once TLS (if any) is done: the last stage of opening a connection.
            handler.PlaintextStreamFilter = static (context, _) =>
            {
                if (context.InitialRequestMessage.Options.TryGetValue(TraceKey, out var trace))
                    trace.Succeeded();
                return ValueTask.FromResult(context.PlaintextStream);
            };
        }

        if (useCookies && cookieContainer is not null)
        {
            // A caller-owned jar (shared across handler rotations) replaces the handler's own.
            // With cookies off the jar is ignored: a caller that asked for none gets none.
            handler.CookieContainer = cookieContainer;
        }

        if (localServiceTrust is not null)
        {
            // A LAN address literal is LocalService: only its pinned certificate is accepted,
            // even when ignoreSslCertificateErrors is set. Other hosts keep the existing rule.
            handler.SslOptions.RemoteCertificateValidationCallback = LocalServiceTls.ValidationCallback(
                localServiceTrust,
                ignoreSslCertificateErrors ? static (_, _, _, _) => true : null);
        }
        else if (ignoreSslCertificateErrors)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        }

        return handler;
    }

    public static HttpMessageHandler CreateSwitchable(
        bool ignoreSslCertificateErrors = false,
        bool useCookies = true,
        IHostNameResolver? hostNameResolver = null,
        IVpnClientTransport? vpnTransport = null,
        ILocalServiceTrust? localServiceTrust = null,
        CookieContainer? cookieContainer = null,
        ILogger? connectLogger = null)
    {
        if (vpnTransport is null)
        {
            return Create(ignoreSslCertificateErrors, useCookies, hostNameResolver, null, localServiceTrust, cookieContainer, connectLogger);
        }

        return new VpnSwitchableHttpMessageHandler(
            () => Create(ignoreSslCertificateErrors, useCookies, hostNameResolver, vpnTransport, localServiceTrust, cookieContainer, connectLogger),
            vpnTransport);
    }

    /// <summary>
    /// Races or sequences the planned addresses using <paramref name="connect"/>.
    /// Production uses sockets; tests inject connect so IPv6 hang vs IPv4 win
    /// can be asserted without opening a real TCP socket.
    /// </summary>
    public static Task<Stream> ConnectAsync(
        ConnectPlan plan,
        int port,
        AddressConnect connect,
        TimeSpan? resolutionDelay = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connect);

        if (plan.Ipv6.Count == 0 && plan.Ipv4.Count == 0)
            return Task.FromException<Stream>(new SocketException((int)SocketError.HostNotFound));

        if (plan.Ipv4.Count == 0)
            return ConnectSequentialAsync(plan.Ipv6, port, connect, cancellationToken);

        if (plan.Ipv6.Count == 0)
            return ConnectSequentialAsync(plan.Ipv4, port, connect, cancellationToken);

        return ConnectHappyEyeballsAsync(
            plan,
            port,
            connect,
            resolutionDelay ?? HappyEyeballsResolutionDelay,
            cancellationToken);
    }

    private static async ValueTask<Stream> ConnectViaDnsAsync(
        SocketsHttpConnectionContext context,
        IHostNameResolver hostNameResolver,
        IVpnClientTransport? vpnTransport,
        ILogger? logger,
        TimeSpan slowConnect,
        TimeProvider? time,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        if (logger is null)
            return await OpenAsync(host, port, hostNameResolver, vpnTransport, null, cancellationToken).ConfigureAwait(false);

        var trace = new ConnectTrace(logger, host, port, slowConnect, time);
        context.InitialRequestMessage.Options.Set(TraceKey, trace);
        try
        {
            var stream = await OpenAsync(host, port, hostNameResolver, vpnTransport, trace, cancellationToken).ConfigureAwait(false);
            trace.Enter("tls");
            var secured = string.Equals(context.InitialRequestMessage.RequestUri?.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            return secured ? new ConnectTraceStream(stream, trace) : stream;
        }
        catch (Exception ex)
        {
            trace.Failed(ex);
            throw;
        }
    }

    private static async ValueTask<Stream> OpenAsync(
        string host,
        int port,
        IHostNameResolver hostNameResolver,
        IVpnClientTransport? vpnTransport,
        ConnectTrace? trace,
        CancellationToken cancellationToken)
    {
        if (vpnTransport is { IsActive: true } && !VpnClientTransport.ShouldBypass(host))
        {
            trace?.Enter("tunnel");
            return await vpnTransport.ConnectAsync(host, port, cancellationToken)
                .ConfigureAwait(false);
        }

        trace?.Enter("dns");
        var resolved = await hostNameResolver.ResolveAsync(host, cancellationToken)
            .ConfigureAwait(false);
        var plan = PlanConnect(resolved);
        if (plan.Ipv4.Count == 0)
        {
            try
            {
                var ipv4Only = await Dns.GetHostAddressesAsync(
                        host,
                        AddressFamily.InterNetwork,
                        cancellationToken)
                    .ConfigureAwait(false);
                plan = WithSupplementalIpv4(plan, ipv4Only);
            }
            catch (SocketException)
            {
                // No A records; keep the AAAA-only plan.
            }
        }

        AddressConnect connect = trace is null
            ? ConnectSocketAsync
            : (address, addressPort, token) => TracedAsync(trace, address, addressPort, token);
        return await ConnectAsync(plan, port, connect, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<Stream> TracedAsync(
        ConnectTrace trace,
        IPAddress address,
        int port,
        CancellationToken cancellationToken)
    {
        trace.Attempt(address);
        try
        {
            var stream = await ConnectSocketAsync(address, port, cancellationToken).ConfigureAwait(false);
            trace.AttemptEnded(address, null);
            return stream;
        }
        catch (Exception ex)
        {
            trace.AttemptEnded(address, ex);
            throw;
        }
    }

    /// <summary>System DNS only — used when no DoH resolver is registered.</summary>
    private sealed class SystemDnsHostNameResolver : IHostNameResolver
    {
        public static readonly SystemDnsHostNameResolver Instance = new();

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken = default) =>
            Dns.GetHostAddressesAsync(host, cancellationToken);
    }

    private static async Task<Stream> ConnectSocketAsync(
        IPAddress address,
        int port,
        CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(PerAddressTimeout);
            await socket.ConnectAsync(new IPEndPoint(address, port), cts.Token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<Stream> ConnectHappyEyeballsAsync(
        ConnectPlan plan,
        int port,
        AddressConnect connect,
        TimeSpan resolutionDelay,
        CancellationToken cancellationToken)
    {
        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ipv6Task = ConnectSequentialAsync(plan.Ipv6, port, connect, raceCts.Token);
        var ipv4Task = ConnectSequentialAfterDelayAsync(
            plan.Ipv4,
            port,
            connect,
            resolutionDelay,
            raceCts.Token);

        var first = await Task.WhenAny(ipv6Task, ipv4Task).ConfigureAwait(false);
        if (first.IsCompletedSuccessfully)
        {
            raceCts.Cancel();
            var loser = first == ipv6Task ? ipv4Task : ipv6Task;
            _ = DisposeLoserAsync(loser);
            return first.Result;
        }

        var remaining = first == ipv6Task ? ipv4Task : ipv6Task;
        try
        {
            return await remaining.ConfigureAwait(false);
        }
        catch (Exception remainingException)
        {
            if (first.Exception is not null)
                throw new AggregateException(first.Exception.InnerExceptions.Append(remainingException));

            throw;
        }
    }

    private static async Task<Stream> ConnectSequentialAfterDelayAsync(
        IReadOnlyList<IPAddress> addresses,
        int port,
        AddressConnect connect,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        return await ConnectSequentialAsync(addresses, port, connect, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Stream> ConnectSequentialAsync(
        IReadOnlyList<IPAddress> addresses,
        int port,
        AddressConnect connect,
        CancellationToken cancellationToken)
    {
        Exception? last = null;
        IPAddress? lastAttempted = null;
        foreach (var address in addresses)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                // The budget ran out between two addresses: what leaves here is the failure of the last one tried, so it
                // names that node rather than "unknown" (Client#217).
                var cancelled = new OperationCanceledException(cancellationToken);
                if (lastAttempted is not null)
                {
                    cancelled.Data[VardyParty.Kernel.CdnReachabilityPolicy.ConnectAddressDataKey] = lastAttempted.ToString();
                }

                throw cancelled;
            }

            lastAttempted = address;
            try
            {
                return await connect(address, port, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Name the node the attempt was for: a connect that times out says only the host otherwise (Client#217).
                ex.Data[VardyParty.Kernel.CdnReachabilityPolicy.ConnectAddressDataKey] = address.ToString();
                last = ex;
            }
        }

        throw last ?? new SocketException((int)SocketError.HostUnreachable);
    }

    private static async Task DisposeLoserAsync(Task<Stream> loser)
    {
        try
        {
            var stream = await loser.ConfigureAwait(false);
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Canceled or failed; the winning connection is already in use.
        }
    }
}
