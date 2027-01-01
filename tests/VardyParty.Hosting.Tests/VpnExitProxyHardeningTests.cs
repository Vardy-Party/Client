using System;
using AutoFixture;
using VardyParty.TestSupport;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Hosting;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class VpnExitProxyHardeningTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task ExitProxy_WhenTheHandshakeStalls_ClosesTheConnectionAfterTheTimeout()
    {
        // Arrange
        await using var proxy = VpnExitProxy.Start(
            IPAddress.Loopback, 0, new FixedVpnProxyAuthenticator("t"), new EchoDialer(),
            new VpnExitProxyLimits(PreAuthTimeout: TimeSpan.FromMilliseconds(300)));
        using var stalled = new TcpClient();
        await stalled.ConnectAsync(IPAddress.Loopback, proxy.LocalEndpoint.Port);

        // Act — send nothing; the server must give up and close.
        var read = await stalled.GetStream().ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task ExitProxy_WhenTheHeaderStalls_ClosesTheConnectionAfterTheTimeout()
    {
        // Arrange — the proxy's clock stands still until its handshake is done, so a slow machine cannot spend the
        // pre-auth budget before the header is being read.
        var clock = new FakeTimeProvider();
        var budget = TimeSpan.FromSeconds(10);
        await using var proxy = VpnExitProxy.Start(
            IPAddress.Loopback, 0, new FixedVpnProxyAuthenticator("t"), new EchoDialer(),
            new VpnExitProxyLimits(PreAuthTimeout: budget) { Clock = clock });
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.LocalEndpoint.Port);
        await using var ssl = new SslStream(client.GetStream());
        await ssl.AuthenticateAsClientAsync(VpnExitTls.ClientOptions(proxy.CertSha256));
        await ssl.WriteAsync(Encoding.ASCII.GetBytes("CONNECT a:443 HTTP/1.1\r\n"));
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (proxy.Handshakes == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.Equal(1, proxy.Handshakes);

        // Act — the proxy gives up on the stalled header; the client sees the connection end. The pre-auth budget has
        // cancelled the proxy's TLS read, so the TLS stream is not closed cleanly: an end of stream and an IOException
        // are both "closed". (Nothing is left unread on this path; why a reset showed up under load was not established.)
        clock.Advance(budget);
        var read = await Record.ExceptionAsync(async () =>
        {
            var n = await ssl.ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(0, n);
        });

        // Assert
        Assert.True(read is null or IOException, read?.ToString());
    }

    [Fact]
    public async Task ExitProxy_WhenTheConnectionCapIsReached_ClosesTheExcessBeforeTheHandshake()
    {
        // Arrange
        await using var proxy = VpnExitProxy.Start(
            IPAddress.Loopback, 0, new FixedVpnProxyAuthenticator("t"), new EchoDialer(),
            new VpnExitProxyLimits(MaxConnections: 2, MaxUnauthenticated: 2, PreAuthTimeout: TimeSpan.FromSeconds(30)));
        using var first = new TcpClient();
        using var second = new TcpClient();
        await first.ConnectAsync(IPAddress.Loopback, proxy.LocalEndpoint.Port);
        await second.ConnectAsync(IPAddress.Loopback, proxy.LocalEndpoint.Port);
        await Task.Delay(300);
        using var third = new TcpClient();
        await third.ConnectAsync(IPAddress.Loopback, proxy.LocalEndpoint.Port);

        // Act
        var read = await third.GetStream().ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task ExitProxy_WhenTheUnauthenticatedCapIsReached_ClosesTheExcessButKeepsTotalHeadroom()
    {
        // Arrange
        await using var proxy = VpnExitProxy.Start(
            IPAddress.Loopback, 0, new FixedVpnProxyAuthenticator("t"), new EchoDialer(),
            new VpnExitProxyLimits(MaxConnections: 10, MaxUnauthenticated: 1, PreAuthTimeout: TimeSpan.FromSeconds(30)));
        using var first = new TcpClient();
        await first.ConnectAsync(IPAddress.Loopback, proxy.LocalEndpoint.Port);
        await Task.Delay(300);
        using var second = new TcpClient();
        await second.ConnectAsync(IPAddress.Loopback, proxy.LocalEndpoint.Port);

        // Act
        var read = await second.GetStream().ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task ExitProxy_WhenTheHeaderIsOversized_Answers431AndNeverCallsTheAuthenticator()
    {
        // Arrange
        var authenticator = new CountingAuthenticator(true);
        await using var proxy = VpnExitProxy.Start(IPAddress.Loopback, 0, authenticator, new EchoDialer());
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.LocalEndpoint.Port);
        await using var ssl = new SslStream(client.GetStream());
        await ssl.AuthenticateAsClientAsync(VpnExitTls.ClientOptions(proxy.CertSha256));
        // Exactly the proxy's 8192-byte header bound with no blank line inside it: oversized.
        const string prefix = "CONNECT a:443 HTTP/1.1\r\nProxy-Authorization: Bearer ";
        var header = prefix + new string('a', 8192 - prefix.Length);
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(header));
        var buffer = new byte[64];

        // Act
        var read = await ssl.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.StartsWith("HTTP/1.1 431", Encoding.ASCII.GetString(buffer, 0, read), StringComparison.Ordinal);
        Assert.Equal(0, authenticator.Calls);
    }

    [Fact]
    public async Task ExitProxy_WhenTheHeaderIsFarBeyondTheBound_StillDeliversThe431_NotAReset()
    {
        // Arrange — 20000 bytes: the proxy stops reading at its bound and the rest is still on the wire when it answers.
        var authenticator = new CountingAuthenticator(true);
        await using var proxy = VpnExitProxy.Start(IPAddress.Loopback, 0, authenticator, new EchoDialer());
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.LocalEndpoint.Port);
        await using var ssl = new SslStream(client.GetStream());
        await ssl.AuthenticateAsClientAsync(VpnExitTls.ClientOptions(proxy.CertSha256));
        const string prefix = "CONNECT a:443 HTTP/1.1\r\nProxy-Authorization: Bearer ";
        var header = prefix + new string('a', 20000 - prefix.Length);
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(header));
        var buffer = new byte[64];

        // Act
        var read = await ssl.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.StartsWith("HTTP/1.1 431", Encoding.ASCII.GetString(buffer, 0, read), StringComparison.Ordinal);
        Assert.Equal(0, authenticator.Calls);
    }

    [Fact]
    public async Task ExitProxy_After431_ReadsAndDiscardsTheRestOfTheHeader_WithoutSwallowingAFailure()
    {
        // Arrange — 20000 bytes: about 11800 are still unread when the proxy stops at its 8192-byte bound
        var authenticator = new CountingAuthenticator(true);
        await using var proxy = VpnExitProxy.Start(IPAddress.Loopback, 0, authenticator, new EchoDialer());
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.LocalEndpoint.Port);
        await using var ssl = new SslStream(client.GetStream());
        await ssl.AuthenticateAsClientAsync(VpnExitTls.ClientOptions(proxy.CertSha256));
        const string prefix = "CONNECT a:443 HTTP/1.1\r\nProxy-Authorization: Bearer ";
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(prefix + new string('a', 20000 - prefix.Length)));

        // Act — read the 431, then wait for the proxy to finish with the connection
        var buffer = new byte[64];
        await ssl.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (proxy.DrainedBytes < 11000 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        // Assert — the bytes after the bound were read and thrown away, and the drain did not fail quietly
        Assert.True(proxy.DrainedBytes >= 11000, $"drained {proxy.DrainedBytes}");
        Assert.Null(proxy.LastDrainFailure);
    }

    [Fact]
    public async Task ExitProxy_Stop_DisposesTheCertificate_AndIsIdempotent()
    {
        // Arrange
        var proxy = VpnExitProxy.Start(IPAddress.Loopback, 0, new FixedVpnProxyAuthenticator("t"), new EchoDialer());
        Assert.False(proxy.CertificateDisposed);

        // Act
        proxy.Stop();
        proxy.Stop();
        await proxy.DisposeAsync();

        // Assert
        Assert.True(proxy.CertificateDisposed);
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-03")]
    public async Task RemoteExitProxyDialer_ResolvesTheAccessTokenOnEveryDial()
    {
        // Arrange
        var authenticator = new CountingAuthenticator(true);
        await using var proxy = VpnExitProxy.Start(IPAddress.Loopback, 0, authenticator, new EchoDialer());
        var issued = 0;
        var dialer = new RemoteExitProxyDialer(
            "127.0.0.1",
            proxy.LocalEndpoint.Port,
            _ => Task.FromResult<string?>("token-" + Interlocked.Increment(ref issued)),
            proxy.CertSha256);

        // Act
        await using (await dialer.DialAsync("a.example", 443, CancellationToken.None))
        {
        }

        await using (await dialer.DialAsync("b.example", 443, CancellationToken.None))
        {
        }

        // Assert
        Assert.Equal(["token-1", "token-2"], authenticator.Bearers.ToArray());
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-03")]
    public async Task RemoteExitProxyDialer_WhenNotSignedIn_ThrowsWithoutConnecting()
    {
        // Arrange
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var dialer = new RemoteExitProxyDialer(
            "127.0.0.1",
            ((IPEndPoint)listener.LocalEndpoint).Port,
            _ => Task.FromResult<string?>(null),
            new string('a', 64));

        // Act
        await Assert.ThrowsAsync<IOException>(() => dialer.DialAsync("a.example", 443, CancellationToken.None));

        // Assert
        Assert.False(listener.Pending());
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-03")]
    public async Task HttpConnectTunnel_WhenACredentialHasNoPin_RefusesWithoutOpeningASocket()
    {
        // Arrange
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // Act
        await Assert.ThrowsAsync<IOException>(() =>
            HttpConnectTunnel.DialAsync("127.0.0.1", port, "a.example", 443, "secret-bearer", CancellationToken.None, pinSha256: null));
        await Assert.ThrowsAsync<IOException>(() =>
            HttpConnectTunnel.DialAsync("127.0.0.1", port, "a.example", 443, "secret-bearer", CancellationToken.None, pinSha256: " "));

        await Task.Delay(100);

        // Assert
        Assert.False(listener.Pending());
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-03")]
    public async Task TunnelCarrier_ResolvesTheAccessTokenForEveryRelayOpen()
    {
        // Arrange — an exit proxy that records the bearer of each CONNECT.
        var authenticator = new CountingAuthenticator(true);
        using var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start();
        var dialer = new EchoDialer(((IPEndPoint)echo.LocalEndpoint).Port);
        await using var exitProxy = VpnExitProxy.Start(IPAddress.Loopback, 0, authenticator, dialer);

        using var wsListener = new HttpListener();
        int wsPort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            wsPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        wsListener.Prefixes.Add($"http://127.0.0.1:{wsPort}/vpn/tunnel/");
        wsListener.Start();
        var serverSocketTcs = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptTask = Task.Run(async () =>
        {
            var ctx = await wsListener.GetContextAsync();
            var wsCtx = await ctx.AcceptWebSocketAsync(null);
            serverSocketTcs.TrySetResult(wsCtx.WebSocket);
        });

        var issued = 0;
        var carrier = new VpnTunnelCarrier();
        await carrier.StartAsync(
            new VpnCarrierRequest(
                new Uri($"ws://127.0.0.1:{wsPort}/vpn/tunnel/"),
                "connect-time-token",
                "conn-1",
                "127.0.0.1",
                exitProxy.LocalEndpoint.Port,
                "",
                ExitCertSha256: exitProxy.CertSha256,
                AccessTokenProvider: _ => Task.FromResult<string?>("relay-token-" + Interlocked.Increment(ref issued))),
            CancellationToken.None);
        var serverSocket = await serverSocketTcs.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        foreach (var id in new[] { 1, 2 })
        {
            var open = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "open", id, host = "h" + id + ".example", port = 443 }));
            await serverSocket.SendAsync(open, WebSocketMessageType.Text, true, CancellationToken.None);
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[1024];
        var opened = 0;
        while (opened < 2)
        {
            var res = await serverSocket.ReceiveAsync(buffer, deadline.Token);
            if (res.MessageType == WebSocketMessageType.Text
                && Encoding.UTF8.GetString(buffer, 0, res.Count).Contains("\"opened\"", StringComparison.Ordinal))
            {
                opened++;
            }
        }

        await carrier.StopAsync();
        await acceptTask;

        // Assert
        Assert.Equal(["relay-token-1", "relay-token-2"], authenticator.Bearers.OrderBy(b => b, StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain("connect-time-token", authenticator.Bearers);
    }

    [Fact]
    public async Task Authenticator_WhenManyCallsPresentTheSameBadBearer_AsksLocalServiceOnce()
    {
        // Arrange
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async _ =>
        {
            await gate.Task;
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });
        var sut = NewAuthenticator(handler, new FakeTimeProvider());

        // Act
        var calls = Enumerable.Range(0, 25).Select(_ => sut.AcceptAsync("bad-bearer", CancellationToken.None)).ToArray();
        await Task.Delay(100);
        gate.SetResult();
        var results = await Task.WhenAll(calls);

        // Assert
        Assert.All(results, Assert.False);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Authenticator_CachesDenialsBrieflyAndThenAsksAgain()
    {
        // Arrange
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        var time = new FakeTimeProvider();
        var sut = NewAuthenticator(handler, time);

        // Act
        Assert.False(await sut.AcceptAsync("bad", CancellationToken.None));
        Assert.False(await sut.AcceptAsync("bad", CancellationToken.None));

        // Assert
        Assert.Equal(1, handler.Calls);

        time.Advance(LocalServiceVpnProxyAuthenticator.DenyCacheDuration + TimeSpan.FromSeconds(1));
        Assert.False(await sut.AcceptAsync("bad", CancellationToken.None));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Authenticator_CachesAcceptedBearersUntilTheyExpire()
    {
        // Arrange
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var time = new FakeTimeProvider();
        var sut = NewAuthenticator(handler, time);

        // Act
        Assert.True(await sut.AcceptAsync("good", CancellationToken.None));
        Assert.True(await sut.AcceptAsync("good", CancellationToken.None));

        // Assert
        Assert.Equal(1, handler.Calls);

        time.Advance(LocalServiceVpnProxyAuthenticator.AcceptCacheDuration + TimeSpan.FromSeconds(1));
        Assert.True(await sut.AcceptAsync("good", CancellationToken.None));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Authenticator_BoundsTheCache_AndPrunesExpiredEntries()
    {
        // Arrange
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        var time = new FakeTimeProvider();
        var sut = NewAuthenticator(handler, time);

        // Act
        for (var i = 0; i < LocalServiceVpnProxyAuthenticator.MaxCacheEntries + 50; i++)
        {
            await sut.AcceptAsync("bearer-" + i, CancellationToken.None);
        }

        // Assert
        Assert.True(sut.CacheCount <= LocalServiceVpnProxyAuthenticator.MaxCacheEntries);

        time.Advance(LocalServiceVpnProxyAuthenticator.DenyCacheDuration + TimeSpan.FromSeconds(1));
        await sut.AcceptAsync("fresh", CancellationToken.None);

        Assert.True(sut.CacheCount < LocalServiceVpnProxyAuthenticator.MaxCacheEntries);
    }

    [Fact]
    public async Task Authenticator_RejectsAnOversizedBearerWithoutAskingLocalService()
    {
        // Arrange
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var sut = NewAuthenticator(handler, new FakeTimeProvider());

        // Act
        var accepted = await sut.AcceptAsync(new string('a', LocalServiceVpnProxyAuthenticator.MaxBearerChars + 1), CancellationToken.None);

        // Assert
        Assert.False(accepted);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Authenticator_WhenLocalServiceIsUnreachable_DeniesAndDoesNotThrow()
    {
        // Arrange
        var handler = new StubHandler(_ => throw new HttpRequestException("down"));
        var sut = NewAuthenticator(handler, new FakeTimeProvider());

        // Act
        var accepted = await sut.AcceptAsync("any", CancellationToken.None);

        // Assert
        Assert.False(accepted);
    }

    private static LocalServiceVpnProxyAuthenticator NewAuthenticator(StubHandler handler, TimeProvider time)
    {
        var fixture = AutoMoqFixture.Create();
        var factory = fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        var directory = fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        return new LocalServiceVpnProxyAuthenticator(factory.Object, directory.Object, time);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return respond(request);
        }
    }

    private sealed class CountingAuthenticator(bool result) : IVpnProxyAuthenticator
    {
        private int _calls;

        public ConcurrentQueue<string> Bearers { get; } = new();

        public int Calls => Volatile.Read(ref _calls);

        public Task<bool> AcceptAsync(string bearer, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Bearers.Enqueue(bearer);
            return Task.FromResult(result);
        }
    }

    private sealed class EchoDialer(int port = 0) : IVpnDialer
    {
        public async Task<Stream> DialAsync(string host, int dialPort, CancellationToken cancellationToken)
        {
            if (port == 0)
            {
                return new MemoryStream();
            }

            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            return client.GetStream();
        }
    }
}
