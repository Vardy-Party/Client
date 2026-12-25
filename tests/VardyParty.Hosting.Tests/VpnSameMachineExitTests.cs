using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Auth;
using VardyParty.LocalService.Abstractions;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#363: a device that finds local-service on itself (loopback) must still be the exit other devices can
/// dial, so it advertises its own LAN address.
/// </summary>
public sealed class VpnSameMachineExitTests
{
    private const string LoopbackService = "https://127.0.0.1:5020";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData("https://127.0.0.1:5020")]
    [InlineData("https://localhost:5020")]
    [InlineData("https://[::1]:5020")]
    public void Select_WhenTheServiceIsThisDevice_UsesTheDefaultRoutesLanAddress(string serviceUrl)
    {
        // Arrange
        var routes = _fixture.GetMock<IVpnRouteTable>();
        routes.Setup(r => r.LocalAddressToward(It.IsAny<IPAddress>())).Returns(IPAddress.Parse("192.168.55.20"));
        var interfaces = Interfaces(
            Lan("192.168.77.2"),
            Lan("192.168.55.20", NetworkInterfaceType.Wireless80211));
        var sut = new RoutedLanAddress(routes.Object, interfaces);

        // Act
        var selected = sut.Select(serviceUrl);

        // Assert
        Assert.Equal("192.168.55.20", selected);
    }

    [Fact]
    public void Select_WhenTheDefaultRouteIsAVpnAdapter_UsesTheLanInterface()
    {
        // Arrange
        var routes = _fixture.GetMock<IVpnRouteTable>();
        routes.Setup(r => r.LocalAddressToward(It.IsAny<IPAddress>())).Returns(IPAddress.Parse("10.8.0.2"));
        var interfaces = Interfaces(
            Lan("10.8.0.2", NetworkInterfaceType.Tunnel),
            Lan("172.20.0.1") with { HasGateway = false },
            Lan("192.168.99.9") with { IsUp = false },
            Lan("192.168.55.20"));
        var sut = new RoutedLanAddress(routes.Object, interfaces);

        // Act
        var selected = sut.Select(LoopbackService);

        // Assert
        Assert.Equal("192.168.55.20", selected);
    }

    [Fact]
    public void Select_WhenThereIsNoDefaultRoute_UsesTheLanInterface()
    {
        // Arrange
        var routes = _fixture.GetMock<IVpnRouteTable>();
        routes.Setup(r => r.LocalAddressToward(It.IsAny<IPAddress>()))
            .Throws(new SocketException((int)SocketError.NetworkUnreachable));
        var sut = new RoutedLanAddress(routes.Object, Interfaces(Lan("192.168.55.20")));

        // Act
        var selected = sut.Select(LoopbackService);

        // Assert
        Assert.Equal("192.168.55.20", selected);
    }

    [Fact]
    public void Select_WhenNoInterfaceListExists_UsesTheDefaultRoute()
    {
        // Arrange
        var routes = _fixture.GetMock<IVpnRouteTable>();
        routes.Setup(r => r.LocalAddressToward(It.IsAny<IPAddress>())).Returns(IPAddress.Parse("192.168.55.20"));
        var sut = new RoutedLanAddress(routes.Object, Interfaces());

        // Act
        var selected = sut.Select(LoopbackService);

        // Assert
        Assert.Equal("192.168.55.20", selected);
    }

    [Fact]
    public void Select_WhenOnlyAVpnAdapterHoldsTheDefaultRoute_Refuses()
    {
        // Arrange - the LAN has no gateway, so the tunnel is the default route.
        var routes = _fixture.GetMock<IVpnRouteTable>();
        routes.Setup(r => r.LocalAddressToward(It.IsAny<IPAddress>())).Returns(IPAddress.Parse("10.8.0.2"));
        var interfaces = Interfaces(
            Lan("10.8.0.2", NetworkInterfaceType.Tunnel),
            Lan("192.168.55.20") with { HasGateway = false });
        var sut = new RoutedLanAddress(routes.Object, interfaces);

        // Act
        var error = Assert.Throws<InvalidOperationException>(() => sut.Select(LoopbackService));

        // Assert
        Assert.Equal(RoutedLanAddress.MissingMessage, error.Message);
    }

    [Fact]
    public void Select_WhenNoGatewayIsReported_UsesTheDefaultRoutesLanAddress()
    {
        // Arrange
        var routes = _fixture.GetMock<IVpnRouteTable>();
        routes.Setup(r => r.LocalAddressToward(It.IsAny<IPAddress>())).Returns(IPAddress.Parse("192.168.55.20"));
        var sut = new RoutedLanAddress(routes.Object, Interfaces(Lan("192.168.55.20") with { HasGateway = false }));

        // Act
        var selected = sut.Select(LoopbackService);

        // Assert
        Assert.Equal("192.168.55.20", selected);
    }

    [Fact]
    public void Select_WhenThisDeviceHasNoPrivateAddress_Refuses()
    {
        // Arrange
        var routes = _fixture.GetMock<IVpnRouteTable>();
        routes.Setup(r => r.LocalAddressToward(It.IsAny<IPAddress>())).Returns(IPAddress.Parse("203.0.113.8"));
        var sut = new RoutedLanAddress(routes.Object, Interfaces(Lan("203.0.113.8")));

        // Act
        var error = Assert.Throws<InvalidOperationException>(() => sut.Select(LoopbackService));

        // Assert
        Assert.Equal(RoutedLanAddress.MissingMessage, error.Message);
    }

    /// <summary>Business rule: the exit this device announces is one another device can reach, never loopback.</summary>
    [Fact]
    public async Task ADeviceRunningItsOwnLocalService_AnnouncesItsLanAddressAsTheExit()
    {
        // Arrange
        var routes = _fixture.GetMock<IVpnRouteTable>();
        routes.Setup(r => r.LocalAddressToward(It.IsAny<IPAddress>())).Returns(IPAddress.Parse("192.168.55.20"));
        var lan = new RoutedLanAddress(routes.Object, Interfaces(Lan("192.168.55.20")));
        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IVpnDialer _, string url, CancellationToken _) => new VpnExitBinding(lan.Select(url), 48732, new string('a', 64)));
        var service = new FixtureService();
        using var sut = Coordinator(exit.Object, service);

        // Act
        await sut.SupplyProfileAsync(Conf());

        // Assert
        Assert.Equal("192.168.55.20", service.ListenHost);
        Assert.DoesNotContain("(this device)", sut.Status, StringComparison.Ordinal);
    }

    /// <summary>
    /// End to end over this machine's real interfaces: the real coordinator, directory and exit proxy, with a
    /// local-service found on loopback. Needs the machine to hold a private LAN address, as every exit does.
    /// </summary>
    [Fact]
    public async Task ALoopbackLocalService_GetsAnExitThatListensOnThisDevicesLanAddress()
    {
        // Arrange
        using var host = new LanVpnExitHost(new RoutedLanAddress(new UdpRouteTable()), new FixedVpnProxyAuthenticator("t"));
        var service = new FixtureService();
        using var sut = Coordinator(host, service);

        // Act
        await sut.SupplyProfileAsync(Conf());
        var announced = IPAddress.Parse(service.ListenHost!);
        using var otherDevice = new TcpClient();
        await otherDevice.ConnectAsync(announced, service.ListenPort);

        // Assert
        Assert.False(IPAddress.IsLoopback(announced));
        Assert.True(RoutedLanAddress.IsPrivateV4(announced));
        Assert.True(otherDevice.Connected);
    }

    private VpnCoordinator Coordinator(IVpnExitHost exit, FixtureService service)
    {
        var play = _fixture.GetMock<ILocalLanPlayService>();
        play.Setup(l => l.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>())).ReturnsAsync(LoopbackService);
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName)).Returns(() => new HttpClient(service, disposeHandler: false));
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync("access-token");
        var directory = new VpnHttpDirectory(factory.Object, play.Object, tokens.Object, _fixture.Create<LocalServiceConnection>());
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        tunnel.Setup(t => t.ReadStatsAsync(It.IsAny<CancellationToken>())).ReturnsAsync((WireGuardTunnelStats?)null);
        return new VpnCoordinator(
            directory,
            exit,
            carrier.Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
    }

    private static string Conf()
    {
        var key = Convert.ToBase64String(new byte[32]);
        return $"[Interface]\nPrivateKey = {key}\nAddress = 10.64.0.2/32\n\n"
            + $"[Peer]\nPublicKey = {key}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.10:51820\n";
    }

    private static IVpnLanInterfaces Interfaces(params VpnLanInterface[] found) => new FixedInterfaces(found);

    private static VpnLanInterface Lan(string address, NetworkInterfaceType type = NetworkInterfaceType.Ethernet) =>
        new(IPAddress.Parse(address), type, IsUp: true, HasGateway: true);

    private sealed class FixedInterfaces(IReadOnlyList<VpnLanInterface> found) : IVpnLanInterfaces
    {
        public IReadOnlyList<VpnLanInterface> Read() => found;
    }

    /// <summary>A local-service that accepts the profile and records the exit it was told about.</summary>
    private sealed class FixtureService : HttpMessageHandler
    {
        public string? ListenHost { get; private set; }

        public int ListenPort { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/vpn/enable")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                ListenHost = body.RootElement.GetProperty("listenHost").GetString();
                ListenPort = body.RootElement.GetProperty("listenPort").GetInt32();
            }

            // Nothing is claimed until this device enables: a live claim up front would be adopted instead.
            var json = ListenHost is null && request.RequestUri.AbsolutePath == "/vpn"
                ? "{\"enabled\":false,\"hasProfile\":false,\"exitReady\":false}"
                : "{\"enabled\":true,\"hasProfile\":true,\"exitReady\":true,\"tunnelToken\":\"tunnel-token\"}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
}
