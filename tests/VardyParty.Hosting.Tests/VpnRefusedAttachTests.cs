using System;
using System.Collections.Generic;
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
