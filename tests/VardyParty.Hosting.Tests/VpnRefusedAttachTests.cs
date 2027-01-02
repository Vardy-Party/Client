using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Auth;
using VardyParty.LocalService.Abstractions;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#215 end to end: the real coordinator, VPN directory and LAN exit host (on loopback) against a
/// local-service that refuses the profile and later accepts it.
/// </summary>
public sealed class VpnRefusedAttachTests
{
    private const string ServiceUrl = "https://192.0.2.10:8756";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task ARefusedBackgroundAttach_ClosesTheExitPort_AndALaterAcceptAttaches()
    {
        // Arrange
        var refusing = true;
        string? serviceUrl = null;
        var time = new FakeTimeProvider();
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(l => l.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => serviceUrl);
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName))
            .Returns(() => new HttpClient(new FixtureService(request => Answer(request, refusing))));
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync("access-token");
        var directory = new VpnHttpDirectory(factory.Object, lan.Object, tokens.Object, _fixture.Create<LocalServiceConnection>());
        var address = _fixture.GetMock<IVpnLanAddress>();
        address.Setup(a => a.Select(It.IsAny<string>())).Returns("127.0.0.1");
        using var host = new LanVpnExitHost(address.Object, new FixedVpnProxyAuthenticator("t"));
        var exit = new RecordingExitHost(host);
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        tunnel.Setup(t => t.ReadStatsAsync(It.IsAny<CancellationToken>())).ReturnsAsync((WireGuardTunnelStats?)null);
        var key = Convert.ToBase64String(new byte[32]);
        var conf = $"[Interface]\nPrivateKey = {key}\nAddress = 10.64.0.2/32\n\n"
            + $"[Peer]\nPublicKey = {key}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.10:51820\n";
        using var sut = new VpnCoordinator(
            directory,
            exit,
            carrier.Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act — no service yet; then one that refuses on a background poll, then accepts on a later one.
        await sut.SupplyProfileAsync(conf);
        serviceUrl = ServiceUrl;
        await sut.RefreshAsync();
        var refusedPort = Assert.Single(exit.Ports);
        var refusedPortAnswers = await AnswersAsync(refusedPort);
        refusing = false;
        time.Advance(VpnCoordinator.DeferredAttachRetry + TimeSpan.FromSeconds(1));
        await sut.RefreshAsync();

        // Assert
        Assert.False(refusedPortAnswers);
        Assert.Equal(2, exit.Ports.Count);
        Assert.True(await AnswersAsync(exit.Ports[1]));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ALocalServiceThatAnswersAnErrorAtTurnOn_StopsTheTunnel_ThroughTheRealDirectory(HttpStatusCode error)
    {
        // Arrange
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(l => l.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ServiceUrl);
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName))
            .Returns(() => new HttpClient(new FixtureService(_ => Task.FromResult(new HttpResponseMessage(error)))));
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync("access-token");
        var directory = new VpnHttpDirectory(factory.Object, lan.Object, tokens.Object, _fixture.Create<LocalServiceConnection>());
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        tunnel.Setup(t => t.ReadStatsAsync(It.IsAny<CancellationToken>())).ReturnsAsync((WireGuardTunnelStats?)null);
        var running = false;
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() => { running = true; return Task.CompletedTask; });
        tunnel.Setup(t => t.StopAsync()).Returns(() => { running = false; return Task.CompletedTask; });
        var transport = new VpnClientTransport();
        var key = Convert.ToBase64String(new byte[32]);
        var conf = $"[Interface]\nPrivateKey = {key}\nAddress = 10.64.0.2/32\n\n"
            + $"[Peer]\nPublicKey = {key}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.10:51820\n";
        using var sut = new VpnCoordinator(
            directory,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            time: new FakeTimeProvider(),
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert
        Assert.False(running);
        Assert.True(sut.Enabled);
        Assert.Same(FailClosedDialer.Instance, transport.CurrentDialer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithNoTokenAndNothingAnswering_TheTunnelRunsAlone(bool tokenRefreshFails)
    {
        // Arrange — away from home: the last good address is still handed out and no token can be had.
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(l => l.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ServiceUrl);
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName))
            .Returns(() => new HttpClient(new FixtureService(_ => throw new HttpRequestException(HttpRequestError.ConnectionError))));
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        var token = tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()));
        if (tokenRefreshFails)
        {
            token.ThrowsAsync(new HttpRequestException(_fixture.Create<string>()));
        }
        else
        {
            token.ReturnsAsync((string?)null);
        }

        var directory = new VpnHttpDirectory(factory.Object, lan.Object, tokens.Object, _fixture.Create<LocalServiceConnection>());
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        tunnel.Setup(t => t.ReadStatsAsync(It.IsAny<CancellationToken>())).ReturnsAsync((WireGuardTunnelStats?)null);
        var key = Convert.ToBase64String(new byte[32]);
        var conf = $"[Interface]\nPrivateKey = {key}\nAddress = 10.64.0.2/32\n\n"
            + $"[Peer]\nPublicKey = {key}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.10:51820\n";
        using var sut = new VpnCoordinator(
            directory,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            time: new FakeTimeProvider(),
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert
        Assert.Equal("VPN is on (this device).", sut.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoppedDeviceWithNoToken_RunsAlone_OnlyWhenNothingAnswers_ThroughTheRealDirectory(bool somethingAnswers)
    {
        // Arrange: an answered error stops the tunnel; then the token is gone, and the address either still answers
        // or nothing is there.
        var signedIn = true;
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(l => l.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ServiceUrl);
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName))
            .Returns(() => new HttpClient(new FixtureService(_ => signedIn || somethingAnswers
                ? Task.FromResult(new HttpResponseMessage(signedIn ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Unauthorized))
                : throw new HttpRequestException(HttpRequestError.ConnectionError))));
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(() => signedIn ? "access-token" : null);
        var directory = new VpnHttpDirectory(factory.Object, lan.Object, tokens.Object, _fixture.Create<LocalServiceConnection>());
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        tunnel.Setup(t => t.ReadStatsAsync(It.IsAny<CancellationToken>())).ReturnsAsync((WireGuardTunnelStats?)null);
        var running = false;
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() => { running = true; return Task.CompletedTask; });
        tunnel.Setup(t => t.StopAsync()).Returns(() => { running = false; return Task.CompletedTask; });
        var key = Convert.ToBase64String(new byte[32]);
        var conf = $"[Interface]\nPrivateKey = {key}\nAddress = 10.64.0.2/32\n\n"
            + $"[Peer]\nPublicKey = {key}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.10:51820\n";
        var time = new FakeTimeProvider();
        using var sut = new VpnCoordinator(
            directory,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SupplyProfileAsync(conf);
        var stopped = !running;
        signedIn = false;

        // Act
        for (var poll = 0; poll < 2; poll++)
        {
            time.Advance(TimeSpan.FromSeconds(5));
            await sut.RefreshAsync();
        }

        // Assert
        Assert.True(stopped);
        Assert.Equal(!somethingAnswers, running);
    }

    [Fact]
    public async Task AStoppedDevice_RejoinsALocalServiceThatIsAlwaysSlow_ThroughTheRealDirectory()
    {
        // Arrange: stopped by an answered error; from then on every read takes longer than a poll allows it.
        var service = new SlowLocalService();
        var (sut, running) = await StoppedByAnAnsweredError(service);
        using var _ = sut;
        service.Slow = TimeSpan.FromSeconds(7);

        // Act
        for (var poll = 0; poll < 2; poll++)
        {
            await SlowPollAsync(sut, service.Time);
        }

        // Assert
        Assert.True(running());
        Assert.Contains("/vpn/enable", service.Posts);
    }

    [Fact]
    public async Task ALocalServiceSlowToRefuseWithoutASignIn_KeepsTheDeviceBlocked_ThroughTheRealDirectory()
    {
        // Arrange: stopped by an answered error; then no token, and every refusal takes longer than a poll allows.
        var service = new SlowLocalService();
        var signedIn = true;
        var (sut, running) = await StoppedByAnAnsweredError(service, () => signedIn);
        using var _ = sut;
        signedIn = false;
        service.Slow = TimeSpan.FromSeconds(7);

        // Act
        for (var poll = 0; poll < 3; poll++)
        {
            await SlowPollAsync(sut, service.Time);
        }

        // Assert
        Assert.NotEqual(0, service.Gets);
        Assert.False(running());
    }

    [Theory]
    [InlineData(false)] // nothing there
    [InlineData(true)] // something there that refuses the certificate
    public async Task AskingWithoutASignIn_CountsOnlySilenceAgainstTheAddress(bool tlsRefusal)
    {
        // Arrange
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(l => l.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ServiceUrl);
        var error = tlsRefusal ? HttpRequestError.SecureConnectionError : HttpRequestError.ConnectionError;
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName))
            .Returns(() => new HttpClient(new FixtureService(_ => throw new HttpRequestException(error))));
        var sut = new VpnHttpDirectory(factory.Object, lan.Object, _fixture.GetMock<IAuthTokenProvider>().Object,
            _fixture.Create<LocalServiceConnection>());

        // Act
        var answers = await sut.AnswersAsync(CancellationToken.None);

        // Assert
        Assert.Equal(tlsRefusal, answers);
        lan.Verify(l => l.ReportTransportFailure(ServiceUrl, It.IsAny<Exception>()), tlsRefusal ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(false)] // Use VPN off
    [InlineData(true)] // the app goes to the background
    public async Task GivingUp_IsNotHeldUpByAReadThatHangs_ThroughTheRealDirectory(bool background)
    {
        // Arrange: stopped; one poll has been cut short and the next is reading for the second time.
        var service = new SlowLocalService();
        var (sut, running) = await StoppedByAnAnsweredError(service);
        using var _ = sut;
        service.Slow = TimeSpan.FromHours(1);
        await SlowPollAsync(sut, service.Time);
        var gets = service.Gets;
        service.Time.Advance(TimeSpan.FromSeconds(5));
        var poll = sut.RefreshAsync();
        for (var second = 0; second < 60 && service.Gets < gets + 2; second++)
        {
            service.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }

        var readingTwice = service.Gets >= gets + 2 && !poll.IsCompleted;
        service.Slow = null;

        // Act
        await (background ? sut.SetForegroundAsync(false) : sut.SetEnabledAsync(false))
            .WaitAsync(TimeSpan.FromSeconds(30));
        await poll.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert: in the background Use VPN stays on.
        Assert.True(readingTwice);
        Assert.Equal(background, sut.Enabled);
        Assert.False(running());
    }

    private static async Task SlowPollAsync(VpnCoordinator sut, FakeTimeProvider time)
    {
        time.Advance(TimeSpan.FromSeconds(5));
        var poll = sut.RefreshAsync();
        for (var second = 0; second < 60 && !poll.IsCompleted; second++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(poll, Task.Delay(20));
        }

        await poll.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>A coordinator on the real directory whose tunnel an answered error has just stopped.</summary>
    private async Task<(VpnCoordinator Sut, Func<bool> Running)> StoppedByAnAnsweredError(
        SlowLocalService service, Func<bool>? signedIn = null)
    {
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(l => l.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ServiceUrl);
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName))
            .Returns(() => new HttpClient(service, disposeHandler: false));
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync(() => signedIn?.Invoke() == false ? null : "access-token");
        var directory = new VpnHttpDirectory(factory.Object, lan.Object, tokens.Object, _fixture.Create<LocalServiceConnection>());
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        tunnel.Setup(t => t.ReadStatsAsync(It.IsAny<CancellationToken>())).ReturnsAsync((WireGuardTunnelStats?)null);
        var running = false;
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() => { running = true; return Task.CompletedTask; });
        tunnel.Setup(t => t.StopAsync()).Returns(() => { running = false; return Task.CompletedTask; });
        var key = Convert.ToBase64String(new byte[32]);
        var conf = $"[Interface]\nPrivateKey = {key}\nAddress = 10.64.0.2/32\n\n"
            + $"[Peer]\nPublicKey = {key}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.10:51820\n";
        var sut = new VpnCoordinator(
            directory,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            time: service.Time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        service.Refusing = true;
        await sut.SupplyProfileAsync(conf);
        service.Refusing = false;
        Assert.False(running);
        return (sut, () => running);
    }

    /// <summary>A local-service with no claim, whose reads can be made to take time.</summary>
    private sealed class SlowLocalService : HttpMessageHandler
    {
        public FakeTimeProvider Time { get; } = new();

        public bool Refusing { get; set; }

        public TimeSpan? Slow { get; set; }

        public int Gets { get; private set; }

        public System.Collections.Concurrent.ConcurrentQueue<string> Posts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Refusing)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            if (request.Method == HttpMethod.Get)
            {
                Gets++;
                if (Slow is { } slow)
                {
                    await Task.Delay(slow, Time, cancellationToken);
                }
            }
            else if (request.Method == HttpMethod.Post)
            {
                Posts.Enqueue(request.RequestUri!.AbsolutePath);
            }

            var claimed = Posts.Contains("/vpn/enable");
            var json = claimed
                ? "{\"enabled\":true,\"hasProfile\":true,\"exitReady\":true,\"tunnelToken\":\"tunnel-token\"}"
                : "{\"enabled\":false,\"hasProfile\":true,\"exitReady\":false}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }

    private static Task<HttpResponseMessage> Answer(HttpRequestMessage request, bool refusing)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (refusing && request.Method == HttpMethod.Put)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }

        var json = path == "/vpn" && refusing
            ? "{\"enabled\":false,\"hasProfile\":false,\"exitReady\":false}"
            : "{\"enabled\":true,\"hasProfile\":true,\"exitReady\":true,\"tunnelToken\":\"tunnel-token\"}";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    }

    private static async Task<bool> AnswersAsync(int port)
    {
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync(IPAddress.Loopback, port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private sealed class FixtureService(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            answer(request);
    }

    private sealed class RecordingExitHost(LanVpnExitHost inner) : IVpnExitHost
    {
        public List<int> Ports { get; } = new();

        public async Task<VpnExitBinding> StartAsync(IVpnDialer dialer, string serviceBaseUrl, CancellationToken cancellationToken)
        {
            var binding = await inner.StartAsync(dialer, serviceBaseUrl, cancellationToken);
            Ports.Add(binding.Port);
            return binding;
        }

        public int PeerCount => inner.PeerCount;

        public event Action? PeersChanged
        {
            add => inner.PeersChanged += value;
            remove => inner.PeersChanged -= value;
        }

        public void UseToken(string token) => inner.UseToken(token);

        public Task StopAsync() => inner.StopAsync();
    }
}
