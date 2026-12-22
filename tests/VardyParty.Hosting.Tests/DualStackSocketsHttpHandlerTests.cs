using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Hosting;
using Xunit;
using VardyParty.TestSupport;

namespace VardyParty.Hosting.Tests;

public class DualStackSocketsHttpHandlerTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void PlanConnect_KeepsBothFamiliesWithoutPreferringEither()
    {
        // Arrange
        var ipv6First = IPAddress.Parse("2001:db8:85a3::8a2e:370:7334");
        var ipv4 = new IPAddress([192, 0, 2, _fixture.Create<byte>()]);
        var ipv6Second = IPAddress.Parse("2001:db8::1");

        // Act
        var plan = DualStackSocketsHttpHandler.PlanConnect([ipv6First, ipv4, ipv6Second]);

        // Assert
        Assert.Equal([ipv6First, ipv6Second], plan.Ipv6);
        Assert.Equal([ipv4], plan.Ipv4);
    }

    [Fact]
    public void PlanConnect_PreservesRelativeOrderWithinAddressFamily()
    {
        // Arrange
        var ipv4North = new IPAddress([192, 0, 2, 10]);
        var ipv4South = new IPAddress([192, 0, 2, 20]);
        var ipv6East = IPAddress.Parse("2001:db8::10");
        var ipv6West = IPAddress.Parse("2001:db8::20");

        // Act
        var plan = DualStackSocketsHttpHandler.PlanConnect([ipv6East, ipv4North, ipv6West, ipv4South]);

        // Assert
        Assert.Equal([ipv6East, ipv6West], plan.Ipv6);
        Assert.Equal([ipv4North, ipv4South], plan.Ipv4);
    }

    [Fact]
    public void PlanConnect_WhenOnlyIPv6_LeavesIPv4Empty()
    {
        // Arrange
        var addresses = new List<IPAddress>
        {
            IPAddress.Parse("2001:db8::a"),
            IPAddress.Parse("2001:db8::b")
        };

        // Act
        var plan = DualStackSocketsHttpHandler.PlanConnect(addresses);

        // Assert
        Assert.Equal(addresses, plan.Ipv6);
        Assert.Empty(plan.Ipv4);
    }

    [Fact]
    public void WithSupplementalIpv4_FillsEmptyIpv4FromARecords()
    {
        // Arrange
        var ipv6 = IPAddress.Parse("2001:db8::1");
        var ipv4 = new IPAddress([192, 0, 2, 80]);
        var plan = DualStackSocketsHttpHandler.PlanConnect([ipv6]);

        // Act
        var merged = DualStackSocketsHttpHandler.WithSupplementalIpv4(plan, [ipv4]);

        // Assert
        Assert.Equal([ipv6], merged.Ipv6);
        Assert.Equal([ipv4], merged.Ipv4);
    }

    [Fact]
    public void WithSupplementalIpv4_DoesNotReplaceExistingIpv4()
    {
        // Arrange
        var ipv6 = IPAddress.Parse("2001:db8::1");
        var existing = new IPAddress([192, 0, 2, 10]);
        var extra = new IPAddress([192, 0, 2, 20]);
        var plan = DualStackSocketsHttpHandler.PlanConnect([ipv6, existing]);

        // Act
        var merged = DualStackSocketsHttpHandler.WithSupplementalIpv4(plan, [extra]);

        // Assert
        Assert.Equal([existing], merged.Ipv4);
    }

    [Fact]
    public void WithSupplementalIpv4_EmptyOrIpv6Extras_LeavesPlanUnchanged()
    {
        // Arrange
        var ipv6 = IPAddress.Parse("2001:db8::1");
        var plan = DualStackSocketsHttpHandler.PlanConnect([ipv6]);

        // Act
        var empty = DualStackSocketsHttpHandler.WithSupplementalIpv4(plan, []);
        var v6Only = DualStackSocketsHttpHandler.WithSupplementalIpv4(
            plan, [IPAddress.Parse("2001:db8::2")]);

        // Assert
        Assert.Empty(empty.Ipv4);
        Assert.Empty(v6Only.Ipv4);
        Assert.Equal(plan.Ipv6, empty.Ipv6);
    }

    [Fact]
    public void Create_ConfiguresConnectCallbackAndTimeouts()
    {
        // Arrange
        const bool ignoreSsl = false;

        // Act
        using var handler = DualStackSocketsHttpHandler.Create(ignoreSsl);

        // Assert
        Assert.NotNull(handler.ConnectCallback);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.Equal(DualStackSocketsHttpHandler.ConnectTimeout, handler.ConnectTimeout);
        Assert.True(handler.UseCookies);
        Assert.Equal(DecompressionMethods.GZip | DecompressionMethods.Deflate, handler.AutomaticDecompression);
    }

    [Fact]
    public void Create_WhenIgnoreSsl_AcceptsNameMismatch()
    {
        // Arrange
        const bool ignoreSsl = true;

        // Act
        using var handler = DualStackSocketsHttpHandler.Create(ignoreSsl);

        // Assert
        Assert.NotNull(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.True(handler.SslOptions.RemoteCertificateValidationCallback(
            new object(),
            null,
            null,
            SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    [Fact]
    public void Create_WithSharedCookieContainer_UsesIt()
    {
        // Arrange
        var jar = new PlaybackCookieJar();

        // Act
        using var handler = DualStackSocketsHttpHandler.Create(useCookies: true, cookieContainer: jar.Container);

        // Assert
        Assert.True(handler.UseCookies);
        Assert.Same(jar.Container, handler.CookieContainer);
    }

    [Fact]
    public void Create_WithSharedCookieContainerButCookiesOff_StaysCookieless()
    {
        // Arrange
        var jar = new PlaybackCookieJar();

        // Act
        using var handler = DualStackSocketsHttpHandler.Create(useCookies: false, cookieContainer: jar.Container);

        // Assert
        Assert.False(handler.UseCookies);
        Assert.NotSame(jar.Container, handler.CookieContainer);
    }

    [Fact]
    public void PlaybackCookieJar_WhenTheVpnRouteChanges_ForgetsTheSessionCookiesButKeepsTheContainer()
    {
        // Arrange
        var transport = new VpnClientTransport();
        using var jar = new PlaybackCookieJar(transport);
        var container = jar.Container;
        var host = new Uri("https://playlists.fictional-lane.test/room7/index.m3u8");
        container.Add(host, new Cookie("hlsSession", "minted-on-the-old-exit"));

        // Act
        transport.Use(FailClosedDialer.Instance);

        // Assert
        Assert.Empty(container.GetCookies(host));
        Assert.Same(container, jar.Container);
    }

    [Fact]
    public void PlaybackCookieJar_AfterTheRouteChange_AcceptsCookiesFromTheNewRoute()
    {
        // Arrange
        var transport = new VpnClientTransport();
        using var jar = new PlaybackCookieJar(transport);
        var host = new Uri("https://playlists.fictional-lane.test/room7/index.m3u8");
        jar.Container.Add(host, new Cookie("hlsSession", "old"));
        transport.Use(FailClosedDialer.Instance);

        // Act
        jar.Container.Add(host, new Cookie("hlsSession", "new"));

        // Assert
        Assert.Equal("new", Assert.Single(jar.Container.GetCookies(host).Cast<Cookie>()).Value);
    }

    [Fact]
    public void PlaybackCookieJar_AfterDispose_NoLongerReactsToTheTransport()
    {
        // Arrange
        var transport = new VpnClientTransport();
        var jar = new PlaybackCookieJar(transport);
        var host = new Uri("https://playlists.fictional-lane.test/room7/index.m3u8");
        jar.Container.Add(host, new Cookie("hlsSession", "kept"));
        jar.Dispose();

        // Act
        transport.Use(FailClosedDialer.Instance);

        // Assert
        Assert.Single(jar.Container.GetCookies(host));
    }

    [Fact]
    public void CreateSwitchable_AfterTheTransportChanges_TheReplacementHandlerKeepsTheSharedJar()
    {
        // Arrange
        var jar = new PlaybackCookieJar();
        var transport = new VpnClientTransport();
        var sut = Assert.IsType<VpnSwitchableHttpMessageHandler>(
            DualStackSocketsHttpHandler.CreateSwitchable(vpnTransport: transport, cookieContainer: jar.Container));
        using var _ = sut;
        var before = sut.CurrentInner;

        // Act
        transport.Use(FailClosedDialer.Instance);
        var after = sut.CurrentInner;

        // Assert
        Assert.NotSame(before, after);
        Assert.Same(jar.Container, before.CookieContainer);
        Assert.Same(jar.Container, after.CookieContainer);
    }

    [Fact]
    public void Create_WhenUseCookiesDisabled_DoesNotUseCookieContainer()
    {
        // Arrange
        const bool useCookies = false;

        // Act
        using var handler = DualStackSocketsHttpHandler.Create(useCookies: useCookies);

        // Assert
        Assert.False(handler.UseCookies);
    }

    [Fact]
    public async Task ConnectAsync_WhenIpv6Hangs_Ipv4Wins()
    {
        // Arrange
        var ipv6 = IPAddress.Parse("2001:db8::1");
        var ipv4 = new IPAddress([192, 0, 2, _fixture.Create<byte>()]);
        var port = 1024 + _fixture.Create<byte>();
        var plan = DualStackSocketsHttpHandler.PlanConnect([ipv6, ipv4]);
        var attempts = new ConcurrentQueue<IPAddress>();

        // Act
        await using var stream = await DualStackSocketsHttpHandler.ConnectAsync(
            plan,
            port,
            (address, _, cancellationToken) =>
            {
                attempts.Enqueue(address);
                return address.Equals(ipv6)
                    ? HangUntilCanceledAsync(cancellationToken)
                    : Task.FromResult<Stream>(new OakLaneStream(address));
            },
            TimeSpan.FromMilliseconds(20));

        // Assert
        var winner = Assert.IsType<OakLaneStream>(stream);
        Assert.Equal(ipv4, winner.Address);
        Assert.Contains(ipv6, attempts);
        Assert.Contains(ipv4, attempts);
    }

    [Fact]
    public async Task ConnectAsync_WhenIpv4Hangs_Ipv6Wins()
    {
        // Arrange
        var ipv6 = IPAddress.Parse("2001:db8::10");
        var ipv4 = new IPAddress([192, 0, 2, 20]);
        var port = 1024 + _fixture.Create<byte>();
        var plan = DualStackSocketsHttpHandler.PlanConnect([ipv6, ipv4]);
        var attempts = new ConcurrentQueue<IPAddress>();
        var ipv4Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        await using var stream = await DualStackSocketsHttpHandler.ConnectAsync(
            plan,
            port,
            (address, _, cancellationToken) =>
            {
                attempts.Enqueue(address);
                if (address.Equals(ipv4))
                {
                    ipv4Started.TrySetResult();
                    return HangUntilCanceledAsync(cancellationToken);
                }

                // IPv6 may only answer once the staggered IPv4 attempt has started, however late a loaded
                // machine runs the stagger timer; the timer stays a real 20 ms, the ordering is by signal.
                return AnswerOnceAsync(address, ipv4Started.Task, cancellationToken);
            },
            TimeSpan.FromMilliseconds(20));

        // Assert
        var winner = Assert.IsType<OakLaneStream>(stream);
        Assert.Equal(ipv6, winner.Address);
        Assert.Contains(ipv6, attempts);
        Assert.Contains(ipv4, attempts);
    }

    [Fact]
    public async Task ConnectAsync_WhenIpv6SucceedsImmediately_DoesNotWaitOnIpv4()
    {
        // Arrange
        var ipv6 = IPAddress.Parse("2001:db8::a");
        var ipv4 = new IPAddress([192, 0, 2, 10]);
        var port = 1024 + _fixture.Create<byte>();
        var plan = DualStackSocketsHttpHandler.PlanConnect([ipv6, ipv4]);
        var ipv4Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        await using var stream = await DualStackSocketsHttpHandler.ConnectAsync(
            plan,
            port,
            (address, _, cancellationToken) =>
            {
                if (address.Equals(ipv4))
                {
                    ipv4Started.TrySetResult(true);
                    return HangUntilCanceledAsync(cancellationToken);
                }

                return Task.FromResult<Stream>(new OakLaneStream(address));
            },
            TimeSpan.FromSeconds(5));

        // Assert
        var winner = Assert.IsType<OakLaneStream>(stream);
        Assert.Equal(ipv6, winner.Address);
        Assert.False(ipv4Started.Task.IsCompleted);
    }

    [Fact]
    public async Task ConnectAsync_WhenIpv6FailsImmediately_Ipv4Wins()
    {
        // Arrange
        var ipv6 = IPAddress.Parse("2001:db8::3");
        var ipv4 = new IPAddress([192, 0, 2, 50]);
        var port = 1024 + _fixture.Create<byte>();
        var plan = DualStackSocketsHttpHandler.PlanConnect([ipv6, ipv4]);

        // Act
        await using var stream = await DualStackSocketsHttpHandler.ConnectAsync(
            plan,
            port,
            (address, _, _) => address.Equals(ipv6)
                ? Task.FromException<Stream>(new SocketException((int)SocketError.NetworkUnreachable))
                : Task.FromResult<Stream>(new OakLaneStream(address)),
            TimeSpan.FromMilliseconds(20));

        // Assert
        var winner = Assert.IsType<OakLaneStream>(stream);
        Assert.Equal(ipv4, winner.Address);
    }

    [Fact]
    public async Task ConnectAsync_WhenBothFamiliesFail_ThrowsAggregateException()
    {
        // Arrange
        var ipv6 = IPAddress.Parse("2001:db8::2");
        var ipv4 = new IPAddress([192, 0, 2, 30]);
        var port = 1024 + _fixture.Create<byte>();
        var plan = DualStackSocketsHttpHandler.PlanConnect([ipv6, ipv4]);

        // Act
        var thrown = await Assert.ThrowsAsync<AggregateException>(() => DualStackSocketsHttpHandler.ConnectAsync(
            plan,
            port,
            (_, _, _) => Task.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused)),
            TimeSpan.FromMilliseconds(20)));

        // Assert
        Assert.All(thrown.InnerExceptions, ex => Assert.IsType<SocketException>(ex));
        Assert.Equal(2, thrown.InnerExceptions.Count);
    }

    [Fact]
    public async Task ConnectAsync_WhenOnlyIpv4_ConnectsWithoutRacingIpv6()
    {
        // Arrange
        var ipv4 = new IPAddress([192, 0, 2, 40]);
        var port = 1024 + _fixture.Create<byte>();
        var plan = DualStackSocketsHttpHandler.PlanConnect([ipv4]);
        var attempts = new ConcurrentQueue<IPAddress>();

        // Act
        await using var stream = await DualStackSocketsHttpHandler.ConnectAsync(
            plan,
            port,
            (address, _, _) =>
            {
                attempts.Enqueue(address);
                return Task.FromResult<Stream>(new OakLaneStream(address));
            },
            TimeSpan.FromSeconds(5));

        // Assert
        var winner = Assert.IsType<OakLaneStream>(stream);
        Assert.Equal(ipv4, winner.Address);
        Assert.Equal(new[] { ipv4 }, attempts);
    }

    [Fact]
    public async Task ConnectAsync_WhenNoAddresses_ThrowsHostNotFound()
    {
        // Arrange
        var port = 1024 + _fixture.Create<byte>();
        var plan = DualStackSocketsHttpHandler.PlanConnect(Array.Empty<IPAddress>());

        // Act
        var thrown = await Assert.ThrowsAsync<SocketException>(
            () => DualStackSocketsHttpHandler.ConnectAsync(
                plan,
                port,
                (_, _, _) => Task.FromResult<Stream>(new MemoryStream())));

        // Assert
        Assert.Equal(SocketError.HostNotFound, thrown.SocketErrorCode);
    }

    [Fact]
    public async Task Create_WhenVpnActive_RoutesPublicHostsThroughTunnelWithoutDns()
    {
        // Arrange
        var dnsCalled = false;
        var resolver = new StubResolver(_ =>
        {
            dnsCalled = true;
            return [IPAddress.Loopback];
        });
        var dialedHost = "";
        var dialedPort = 0;
        var transport = new VpnClientTransport();
        transport.Use(new StubVpnDialer((host, port) =>
        {
            dialedHost = host;
            dialedPort = port;
            return Task.FromResult<Stream>(new CannedResponseStream(
                System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok")));
        }));
        using var handler = DualStackSocketsHttpHandler.Create(
            hostNameResolver: resolver,
            vpnTransport: transport);
        using var client = new System.Net.Http.HttpClient(handler);

        // Act
        var body = await client.GetStringAsync("http://cdn.example:8080/live.m3u8");

        // Assert
        Assert.Equal("ok", body);
        Assert.False(dnsCalled);
        Assert.Equal("cdn.example", dialedHost);
        Assert.Equal(8080, dialedPort);
    }

    [Fact]
    public async Task Create_WhenVpnActiveAndTunnelFails_FailsClosedWithoutDirectFallback()
    {
        // Arrange
        var dnsCalled = false;
        var resolver = new StubResolver(_ =>
        {
            dnsCalled = true;
            return [IPAddress.Loopback];
        });
        var transport = new VpnClientTransport();
        transport.Use(new StubVpnDialer((_, _) => Task.FromException<Stream>(new IOException("tunnel down"))));
        using var handler = DualStackSocketsHttpHandler.Create(
            hostNameResolver: resolver,
            vpnTransport: transport);
        using var client = new System.Net.Http.HttpClient(handler);

        // Act
        await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(
            () => client.GetStringAsync("http://cdn.example/live.m3u8"));

        // Assert
        Assert.False(dnsCalled);
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("192.168.1.50", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.4.2", true)]
    [InlineData("box.local", true)]
    [InlineData("cdn.example", false)]
    [InlineData("203.0.113.10", false)]
    public void VpnClientTransport_ShouldBypass_MatchesOnlyLocalAndPrivateHosts(string host, bool expected)
    {
        // Arrange
        var input = host;

        // Act
        var bypassed = VpnClientTransport.ShouldBypass(input);

        // Assert
        Assert.Equal(expected, bypassed);
    }

    [Fact]
    public void SwitchableHandler_WhenVpnTransportChanges_RotatesInnerHandler()
    {
        // Arrange
        var transport = new VpnClientTransport();
        using var switchable = (VpnSwitchableHttpMessageHandler)DualStackSocketsHttpHandler.CreateSwitchable(
            vpnTransport: transport);
        var before = switchable.CurrentInner;

        // Act
        transport.Use(new StubVpnDialer((_, _) => Task.FromResult<Stream>(new MemoryStream())));
        var afterEnable = switchable.CurrentInner;
        transport.Clear();
        var afterDisable = switchable.CurrentInner;

        // Assert
        Assert.NotSame(before, afterEnable);
        Assert.NotSame(afterEnable, afterDisable);
    }

    private sealed class StubResolver(Func<string, IPAddress[]> resolve) : IHostNameResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken = default) =>
            Task.FromResult(resolve(host));
    }

    private sealed class StubVpnDialer(Func<string, int, Task<Stream>> dial) : IVpnDialer
    {
        public Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken) =>
            dial(host, port);
    }

    private sealed class CannedResponseStream(byte[] response) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => response.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = Math.Min(count, response.Length - _position);
            if (available <= 0) return 0;
            Array.Copy(response, _position, buffer, offset, available);
            _position += available;
            return available;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    private static async Task<Stream> HangUntilCanceledAsync(CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken)))
        {
            return await tcs.Task.ConfigureAwait(false);
        }
    }

    private static async Task<Stream> AnswerOnceAsync(
        IPAddress address,
        Task gate,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new OakLaneStream(address);
    }

    private static async Task<Stream> SucceedAfterAsync(
        IPAddress address,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        return new OakLaneStream(address);
    }

    private sealed class OakLaneStream : MemoryStream
    {
        public OakLaneStream(IPAddress address)
        {
            Address = address;
        }

        public IPAddress Address { get; }
    }

    [Fact]
    public async Task ConnectAsync_WhenTheOnlyNodeTimesOut_TheFailureNamesTheNodeAddress()
    {
        // Arrange — one A record whose connect never answers: the pool cancels it, the host alone says nothing
        var node = new IPAddress([192, 0, 2, 133]);
        var plan = DualStackSocketsHttpHandler.PlanConnect([node]);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        // Act
        var failure = await Record.ExceptionAsync(() => DualStackSocketsHttpHandler.ConnectAsync(
            plan,
            443,
            (_, _, cancellationToken) => HangUntilCanceledAsync(cancellationToken),
            cancellationToken: cts.Token));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Equal("192.0.2.133", VardyParty.Kernel.CdnReachabilityPolicy.ConnectAddressOf(failure));
        Assert.Equal(VardyParty.Kernel.StreamHealthStatus.CdnUnreachable, VardyParty.Kernel.CdnReachabilityPolicy.ClassifyTransportFailure(failure));
    }

    [Fact]
    public async Task ConnectAsync_WhenEveryNodeFails_TheFailureNamesAnAddressThatWasTried()
    {
        // Arrange
        var ipv6 = IPAddress.Parse("2001:db8::1");
        var ipv4 = new IPAddress([192, 0, 2, 134]);
        var plan = DualStackSocketsHttpHandler.PlanConnect([ipv6, ipv4]);

        // Act
        var failure = await Record.ExceptionAsync(() => DualStackSocketsHttpHandler.ConnectAsync(
            plan,
            443,
            (_, _, _) => Task.FromException<Stream>(new SocketException((int)SocketError.TimedOut)),
            TimeSpan.FromMilliseconds(10)));

        // Assert — a dual-stack failure names both nodes that were tried
        var named = VardyParty.Kernel.CdnReachabilityPolicy.ConnectAddressOf(failure);
        Assert.Contains(ipv6.ToString(), named, StringComparison.Ordinal);
        Assert.Contains(ipv4.ToString(), named, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConnectAsync_WhenTheBudgetEndsBetweenAddresses_TheCancellationNamesTheLastAddressTried()
    {
        // Arrange — three A records; the first two time out and the budget is gone before the third
        var first = new IPAddress([192, 0, 2, 141]);
        var second = new IPAddress([192, 0, 2, 142]);
        var third = new IPAddress([192, 0, 2, 143]);
        var plan = DualStackSocketsHttpHandler.PlanConnect([first, second, third]);
        using var cts = new CancellationTokenSource();
        var tried = new List<IPAddress>();

        // Act
        var failure = await Record.ExceptionAsync(() => DualStackSocketsHttpHandler.ConnectAsync(
            plan,
            443,
            (address, _, _) =>
            {
                tried.Add(address);
                if (address.Equals(second))
                {
                    cts.Cancel();
                }

                return Task.FromException<Stream>(new SocketException((int)SocketError.TimedOut));
            },
            cancellationToken: cts.Token));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Equal([first, second], tried);
        Assert.Equal("192.0.2.142", VardyParty.Kernel.CdnReachabilityPolicy.ConnectAddressOf(failure));
    }
}
