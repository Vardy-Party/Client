using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Auth;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#268: picking a different WireGuard profile while this device runs the exit switches the exit
/// straight away, without Use VPN off and on again. The device's own traffic is blocked while the tunnel
/// restarts (never sent direct), and another device's exit is still never taken.
/// </summary>
public sealed class VpnProfileSwitchTests
{
    private const string Host = "192.0.2.20";
    private const int Port = 48732;
    private static readonly string Pin = new('A', 64);

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    // ---- unit: the coordinator ----

    [Fact]
    public async Task SupplyingAnotherProfile_AsTheLiveExit_RestartsTheTunnelAndReclaims()
    {
        // Arrange
        var rig = NewRig();
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));

        // Assert
        Assert.Equal([Conf("First Possum"), Conf("Famed Toucan")], rig.TunnelStarts);
        Assert.Equal(Conf("Famed Toucan"), rig.Service.StoredConf);
        Assert.True(rig.Service.LastStoreTakeover);
        Assert.Equal("Famed Toucan", rig.Service.Device);
        Assert.Equal("VPN is on. Exit is Famed Toucan.", rig.Sut.Status);
        Assert.True(rig.Sut.Enabled);
    }

    [Fact]
    public async Task SupplyingTheSameProfile_WithOtherLineEndings_RestartsNothing()
    {
        // Arrange
        var rig = NewRig();
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("First Possum").Replace("\n", "\r\n"));

        // Assert
        Assert.Single(rig.TunnelStarts);
        Assert.Equal(1, rig.Service.Stores);
    }

    [Fact]
    public async Task SupplyingAProfile_WhileAnotherDeviceRunsTheExit_DoesNotTakeIt()
    {
        // Arrange
        var rig = NewRig();
        rig.Service.RunByAnotherDevice("Lounge TV", "192.0.2.90", Port);

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));

        // Assert
        Assert.Empty(rig.TunnelStarts);
        Assert.Equal(0, rig.Service.Stores);
        Assert.Equal("Lounge TV", rig.Service.Device);
    }

    // ---- business rules ----

    [Fact]
    public async Task WhileSwitching_TrafficIsBlockedOrTunnelled_NeverDirect()
    {
        // Arrange
        var rig = NewRig();
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));
        var routedWhileRestarting = new List<bool>();
        rig.OnTunnelStart = () => routedWhileRestarting.Add(rig.Transport.IsActive);

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));

        // Assert
        Assert.Equal([true], routedWhileRestarting);
        Assert.True(rig.Transport.IsActive);
    }

    [Fact]
    public async Task WhenTheNewProfileWillNotStart_TheOldClaimIsReleased_AndTheOldProfileStaysSaved()
    {
        // Arrange
        var rig = NewRig();
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));
        rig.OnTunnelStart = () => throw new InvalidOperationException("tunnel failed to start");

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));

        // Assert
        Assert.False(rig.Sut.Enabled);
        Assert.False(rig.Service.Enabled);
        Assert.Equal(1, rig.Service.Releases);
        Assert.Equal(Conf("First Possum"), await rig.Profiles.LoadAsync());
    }

    [Fact]
    public async Task WhenTheServiceDoesNotAnswer_TheRunningExitIsKept()
    {
        // Arrange
        var rig = NewRig();
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));
        rig.Service.Unreachable = true;

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));

        // Assert
        Assert.Single(rig.TunnelStarts);
        Assert.Equal("First Possum", rig.Service.Device);
        Assert.Contains("was not applied", rig.Sut.Status, StringComparison.Ordinal);
        Assert.True(rig.Sut.Enabled);
    }

    // ---- e2e: coordinator -> real VpnHttpDirectory -> a local-service that holds the claim ----

    [Fact]
    public async Task PickingAnotherProfile_AgainstALocalServiceHoldingOurClaim_SwitchesTheExit_AndAPollKeepsIt()
    {
        // Arrange
        var rig = NewRig();
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));
        var firstToken = rig.Service.Token;

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.NotEqual(firstToken, rig.Service.Token);
        Assert.True(rig.Service.ExitReady);
        Assert.Equal("Famed Toucan", rig.Service.Device);
        Assert.Equal(2, rig.TunnelStarts.Count);
        Assert.Equal("VPN is on. Exit is Famed Toucan.", rig.Sut.Status);
    }

    private static string Conf(string name) => "# Device: " + name + "\n[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";

    private Rig NewRig()
    {
        var service = new FakeLocalService();
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(l => l.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>())).ReturnsAsync("http://192.0.2.10:8756");
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName)).Returns(() => new HttpClient(service, disposeHandler: false));
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync("access-token");
        var directory = new VpnHttpDirectory(factory.Object, lan.Object, tokens.Object, _fixture.Create<LocalServiceConnection>());

        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding(Host, Port, Pin));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        var transport = new VpnClientTransport();
        var profiles = new InMemoryVpnProfileStore();
        var sut = new VpnCoordinator(
            directory,
            exit.Object,
            carrier.Object,
            tunnel.Object,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            transport,
            profiles,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        var rig = new Rig(sut, service, transport, profiles);
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((string conf, int _, CancellationToken _) =>
            {
                rig.OnTunnelStart?.Invoke();
                rig.TunnelStarts.Add(conf);
                return Task.CompletedTask;
            });
        return rig;
    }

    private sealed class Rig(VpnCoordinator sut, FakeLocalService service, VpnClientTransport transport, InMemoryVpnProfileStore profiles)
    {
        public VpnCoordinator Sut { get; } = sut;

        public FakeLocalService Service { get; } = service;

        public VpnClientTransport Transport { get; } = transport;

        public InMemoryVpnProfileStore Profiles { get; } = profiles;

        public List<string> TunnelStarts { get; } = [];

        public Action? OnTunnelStart { get; set; }
    }

    /// <summary>The claim rules of local-service's VPN API: a live claim is only replaced with takeover.</summary>
    private sealed class FakeLocalService : HttpMessageHandler
    {
        private int _tokens;
        private string? _listenHost;
        private int? _listenPort;

        public string? StoredConf { get; private set; }

        public string? Device { get; private set; }

        public string? Token { get; private set; }

        public bool Enabled { get; private set; }

        public bool ExitReady { get; private set; }

        public bool LastStoreTakeover { get; private set; }

        public int Stores { get; private set; }

        public int Releases { get; private set; }

        public bool Unreachable { get; set; }

        public void RunByAnotherDevice(string device, string host, int port)
        {
            (Device, _listenHost, _listenPort, Enabled, ExitReady, Token) = (device, host, port, true, true, "other-token");
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Unreachable)
                throw new HttpRequestException("refused");

            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            using var json = string.IsNullOrEmpty(body) ? null : JsonDocument.Parse(body);
            switch (request.Method.Method + " " + path)
            {
                case "PUT /vpn/profile":
                    var takeover = json!.RootElement.GetProperty("takeover").GetBoolean();
                    if (ExitReady && !takeover)
                        return Reply(HttpStatusCode.Conflict, new { error = "exit in use", exitDevice = Device });
                    StoredConf = json.RootElement.GetProperty("conf").GetString();
                    Device = StoredConf!.Split('\n')[0]["# Device: ".Length..].Trim();
                    LastStoreTakeover = takeover;
                    Stores++;
                    (Enabled, ExitReady, Token) = (false, false, null);
                    break;
                case "POST /vpn/enable":
                    _listenHost = json!.RootElement.GetProperty("listenHost").GetString();
                    _listenPort = json.RootElement.GetProperty("listenPort").GetInt32();
                    (Enabled, Token) = (true, "token-" + ++_tokens);
                    break;
                case "POST /vpn/ready":
                    ExitReady = json!.RootElement.GetProperty("ready").GetBoolean();
                    break;
                case "POST /vpn/disable":
                    Releases++;
                    (Enabled, ExitReady, Token) = (false, false, null);
                    break;
            }

            return Reply(HttpStatusCode.OK, new
            {
                enabled = Enabled,
                hasProfile = StoredConf is not null,
                exitReady = ExitReady,
                exitDevice = Device,
                listenHost = _listenHost,
                listenPort = _listenPort,
                tunnelToken = Token,
                exitCertSha256 = Pin,
            });
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, object value) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }
}
