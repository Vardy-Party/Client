using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Moq;
using VardyParty.HomeUi;
using VardyParty.Auth;
using VardyParty.Hosting;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.HomeUi.Tests;

/// <summary>
/// Client#314: closing the desktop window releases this device's VPN claim. A real MAUI window, coordinator and
/// HTTP directory, against an in-process local-service. All hosts are documentation-range addresses.
/// </summary>
public sealed class VpnWindowCloseTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task ClosingTheWindow_ReleasesTheClaimAndStopsTheTunnel()
    {
        // Arrange
        var (sut, service, tunnel) = await NewCoordinator();
        await sut.SetEnabledAsync(true);
        var window = new Window();
        window.ReleaseVpnOnClose(sut);
        var claimedWhileOpen = service.Claimed;

        // Act
        ((IWindow)window).Destroying();

        // Assert
        Assert.True(claimedWhileOpen, sut.Status);
        Assert.False(service.Claimed);
        Assert.Equal(1, service.Releases);
        tunnel.Verify(t => t.StopAsync(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task ClosingTheWindow_StopsPlaybackWhileTheClaimIsStillHeld()
    {
        // Arrange - wired as the Linux head is (Client#300): sound must not last through the release.
        var (sut, service, _) = await NewCoordinator();
        await sut.SetEnabledAsync(true);
        var window = new Window();
        var claimedWhenStopped = false;
        window.StopPlaybackOnClose(() => claimedWhenStopped = service.Claimed);
        window.ReleaseVpnOnClose(sut);

        // Act
        ((IWindow)window).Destroying();

        // Assert
        Assert.True(claimedWhenStopped, sut.Status);
        Assert.False(service.Claimed);
    }

    [Fact]
    public async Task ClosingAWindowThatIsNotTheExit_SendsNoRelease()
    {
        // Arrange
        var (sut, service, _) = await NewCoordinator();
        var window = new Window();
        window.ReleaseVpnOnClose(sut);

        // Act
        ((IWindow)window).Destroying();

        // Assert
        Assert.Equal(0, service.Releases);
    }

    private async Task<(VpnCoordinator Sut, FakeLocalService Service, Mock<IVpnTunnelProgram> Tunnel)> NewCoordinator()
    {
        var service = new FakeLocalService();
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(l => l.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>())).ReturnsAsync("https://192.0.2.10:8756");
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName)).Returns(() => new HttpClient(service, disposeHandler: false));
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync("access-token");
        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.SelectHost(It.IsAny<string>())).Returns("192.0.2.20");
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, new string('A', 64)));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var profiles = new InMemoryVpnProfileStore();
        var key = Convert.ToBase64String(new byte[32]);
        await profiles.SaveAsync(
            $"[Interface]\nPrivateKey = {key}\nAddress = 10.64.0.2/32\nDNS = 100.64.0.0\n\n[Peer]\nPublicKey = {key}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.10:51820\n");

        var sut = new VpnCoordinator(
            new VpnHttpDirectory(factory.Object, lan.Object, tokens.Object, new LocalServiceConnection()),
            exit.Object,
            carrier.Object,
            tunnel.Object,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            new VpnClientTransport(),
            profiles,
            usePreferences: new InMemoryVpnUsePreferencesStore(),
            ownRouteDialerFactory: _ => new RefusingDialer());
        return (sut, service, tunnel);
    }

    /// <summary>No test may dial a tunnel that happens to run on this machine.</summary>
    private sealed class RefusingDialer : IVpnDialer
    {
        public Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken) =>
            Task.FromException<Stream>(new IOException("tests never dial a real tunnel"));
    }

    private sealed class FakeLocalService : HttpMessageHandler
    {
        private string? _listenHost;
        private int? _listenPort;
        private string? _token;
        private bool _hasProfile;
        private bool _ready;

        public bool Claimed { get; private set; }

        public int Releases { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            using var json = string.IsNullOrEmpty(body) ? null : JsonDocument.Parse(body);
            switch (request.Method.Method + " " + request.RequestUri!.AbsolutePath)
            {
                case "PUT /vpn/profile":
                    _hasProfile = true;
                    break;
                case "POST /vpn/ready":
                    _ready = json!.RootElement.GetProperty("ready").GetBoolean();
                    break;
                case "POST /vpn/enable":
                    _listenHost = json!.RootElement.GetProperty("listenHost").GetString();
                    _listenPort = json.RootElement.GetProperty("listenPort").GetInt32();
                    (Claimed, _token) = (true, "token");
                    break;
                case "POST /vpn/disable":
                    Releases++;
                    (Claimed, _token) = (false, null);
                    break;
            }

            var reply = JsonSerializer.Serialize(new
            {
                enabled = Claimed,
                hasProfile = _hasProfile,
                exitReady = _ready,
                exitDevice = "Quiet Heron",
                exitCertSha256 = new string('A', 64),
                listenHost = _listenHost,
                listenPort = _listenPort,
                tunnelToken = _token,
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
        }
    }
}
