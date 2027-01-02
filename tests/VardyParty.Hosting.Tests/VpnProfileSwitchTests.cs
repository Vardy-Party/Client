using System;
using System.Collections.Generic;
using System.Linq;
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
public sealed partial class VpnProfileSwitchTests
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
        Assert.Equal("VPN is on. This device is the exit: Famed Toucan.", rig.Sut.Status);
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
        var atTunnelStart = new List<IVpnDialer?>();
        var routes = new List<IVpnDialer?>();
        rig.OnTunnelStart = _ => atTunnelStart.Add(rig.Transport.CurrentDialer);
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));

        // Assert
        Assert.IsType<FailClosedDialer>(Assert.Single(atTunnelStart));
        Assert.DoesNotContain(null, routes);
        Assert.True(rig.Transport.IsActive);
    }

    [Fact]
    public async Task WhenTheNewProfileWillNotStart_ThePreviousOneRestarts_NeverDirect_AndAPollKeepsSayingSo()
    {
        // Arrange
        var rig = NewRig();
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));
        var routes = new List<IVpnDialer?>();
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);
        rig.OnTunnelStart = FailFor("Famed Toucan");

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.DoesNotContain(null, routes);
        Assert.Equal(1, rig.Service.Releases);
        Assert.True(rig.Sut.Enabled);
        Assert.Equal("First Possum", rig.Service.Device);
        Assert.True(rig.Service.ExitReady);
        Assert.Equal(Conf("First Possum"), await rig.Profiles.LoadAsync());
        Assert.Contains("was not applied", rig.Sut.Status, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenNeitherProfileStarts_TrafficStaysBlockedThroughLaterPolls(bool standalone)
    {
        // Arrange
        var rig = NewRig();
        rig.Service.Unreachable = standalone;
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));
        var routes = new List<IVpnDialer?>();
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);
        rig.OnTunnelStart = _ => throw new InvalidOperationException("tunnel failed to start");

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.DoesNotContain(null, routes);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
        Assert.False(rig.Sut.Enabled);
        Assert.True(rig.Sut.WantsVpn);
        Assert.Equal(Conf("First Possum"), await rig.Profiles.LoadAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenAnotherDeviceClaimsDuringThePreviousProfilesRestart_NothingGoesDirect(bool otherIsReady)
    {
        // Arrange
        var rig = NewRig();
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));
        var routes = new List<IVpnDialer?>();
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);
        rig.OnTunnelStart = conf =>
        {
            FailFor("Famed Toucan")(conf);
            rig.Service.RunByAnotherDevice("Lounge TV", "192.0.2.90", Port);
            if (!otherIsReady)
                rig.Service.DropReady();
        };

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));
        var rightAfter = rig.Transport.CurrentDialer;
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.NotNull(rightAfter);
        Assert.DoesNotContain(null, routes);
        Assert.True(rig.Transport.IsActive);
        Assert.True(rig.Sut.WantsVpn);
        Assert.Equal("Lounge TV", rig.Service.Device);
    }

    [Fact]
    public async Task WhenTheFirstSwitchAttemptsClaimIsRefused_NothingGoesDirect()
    {
        // Arrange
        var rig = NewRig();
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));
        var routes = new List<IVpnDialer?>();
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);
        rig.OnTunnelStart = _ =>
        {
            rig.Service.RunByAnotherDevice("Lounge TV", "192.0.2.90", Port);
            rig.Service.RefuseNextStore = true;
        };

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.DoesNotContain(null, routes);
        Assert.True(rig.Transport.IsActive);
        Assert.Equal("Lounge TV", rig.Service.Device);
    }

    [Fact]
    public async Task AfterAFailedSwitch_TurningUseVpnOff_GoesDirectAgain()
    {
        // Arrange
        var rig = NewRig();
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));
        rig.OnTunnelStart = _ => throw new InvalidOperationException("tunnel failed to start");
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));

        // Act
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.False(rig.Transport.IsActive);
    }

    [Fact]
    public async Task WithOurClaimNotReady_AFailedSwitch_KeepsThePreviousProfileSaved()
    {
        // Arrange
        var rig = NewRig();
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));
        rig.Service.DropReady();
        var savedWhenStarting = new List<string?>();
        rig.OnTunnelStart = conf =>
        {
            if (conf != Conf("Famed Toucan"))
                return;
            savedWhenStarting.Add(rig.Profiles.LoadAsync().GetAwaiter().GetResult());
            FailFor("Famed Toucan")(conf);
        };

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));

        // Assert
        Assert.Equal([Conf("First Possum")], savedWhenStarting);
        Assert.Equal(Conf("First Possum"), await rig.Profiles.LoadAsync());
        Assert.Equal("First Possum", rig.Service.Device);
        Assert.True(rig.Sut.Enabled);
    }

    [Fact]
    public async Task WhenAnotherDeviceIsTakingTheClaim_NothingIsChanged()
    {
        // Arrange
        var rig = NewRig();
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));
        rig.Service.RunByAnotherDevice("Lounge TV", "192.0.2.90", Port);
        rig.Service.DropReady();

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));

        // Assert
        Assert.Single(rig.TunnelStarts);
        Assert.Equal(Conf("First Possum"), await rig.Profiles.LoadAsync());
        Assert.Contains("another device", rig.Sut.Status, StringComparison.Ordinal);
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
        rig.Service.Unreachable = false;
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Single(rig.TunnelStarts);
        Assert.Equal("First Possum", rig.Service.Device);
        Assert.Contains("did not answer", rig.Sut.Status, StringComparison.Ordinal);
        Assert.True(rig.Sut.Enabled);
    }

    [Fact]
    public async Task WhenTheSignInIsRefused_TheMessageSaysSo_AndSurvivesAPoll()
    {
        // Arrange
        var rig = NewRig();
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));
        rig.Service.RefuseSignIn = true;
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));
        rig.Service.RefuseSignIn = false;

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Single(rig.TunnelStarts);
        Assert.Contains("signed in", rig.Sut.Status, StringComparison.Ordinal);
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
        Assert.Equal("VPN is on. This device is the exit: Famed Toucan.", rig.Sut.Status);
    }

    // ---- the line under Use VPN names the new exit at once ----

    [Fact]
    public async Task AfterASwitch_TheStatusNamesTheNewProfilesRelay_WithoutTogglingUseVpn()
    {
        // Arrange — both profiles share a device name, as profiles made from one key do.
        var rig = NewRig();
        rig.Service.SelfTestPlace = () => "Gothenburg";
        await rig.Sut.SupplyProfileAsync(RelayConf("192.0.2.71"));

        // Act
        await rig.Sut.SupplyProfileAsync(RelayConf("192.0.2.72"));
        await Until(() => rig.Sut.Status.Contains("192.0.2.72", StringComparison.Ordinal));

        // Assert
        Assert.Contains("Gothenburg", rig.Sut.Status);
        Assert.DoesNotContain("192.0.2.71", rig.Sut.Status);
    }

    [Fact]
    public async Task ASelfTestStartedBeforeTheSwitch_DoesNotPutTheOldExitBack()
    {
        // Arrange — the old exit's self-test is still waiting when the other profile is picked.
        var rig = NewRig();
        await rig.Sut.SupplyProfileAsync(RelayConf("192.0.2.71"));
        var release = new TaskCompletionSource();
        rig.Service.SelfTestGate = release.Task;
        await rig.Sut.RunDiagnosticsAsync();
        await Until(() => rig.Service.SelfTests > 0);
        var lines = new List<string>();
        rig.Sut.Changed += () => { lock (lines) lines.Add(rig.Sut.Status); };
        await rig.Sut.SupplyProfileAsync(RelayConf("192.0.2.72"));

        // Act
        release.SetResult();
        await Until(() => rig.Sut.Status.Contains("192.0.2.72", StringComparison.Ordinal));

        // Assert
        lock (lines)
            Assert.DoesNotContain(lines, line => line.Contains("192.0.2.71", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheVideoInfoExit_IsRereadWhenTheProfileChanges()
    {
        // Arrange
        var rig = NewRig();
        var relayList = _fixture.GetMock<IHttpClientFactory>();
        relayList.Setup(f => f.CreateClient(VpnExitDescriber.HttpName)).Returns(() => new HttpClient(rig.Service, disposeHandler: false));
        using var describer = new VpnExitDescriber(
            relayList.Object,
            rig.Sut,
            rig.Profiles,
            NullLogger<VpnExitDescriber>.Instance);
        await rig.Sut.SupplyProfileAsync(RelayConf("192.0.2.71"));
        await describer.EnsureFreshAsync(); // the panel was opened once

        // Act
        await rig.Sut.SupplyProfileAsync(RelayConf("192.0.2.72"));
        await Until(() => describer.Current?.EndpointHost == "192.0.2.72");

        // Assert
        Assert.Equal("192.0.2.72", describer.Current!.EndpointHost);
    }

    // Jon's two cases: nothing to attach to, and a service that will not take the profile.

    [Fact]
    public async Task WithNoLocalService_PickingAnotherProfile_MovesTheTunnel()
    {
        // Arrange
        var rig = NewRig();
        rig.Service.Unreachable = true;
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));

        // Assert
        Assert.Equal([Conf("First Possum"), Conf("Famed Toucan")], rig.TunnelStarts);
        Assert.Equal(Conf("Famed Toucan"), await rig.Profiles.LoadAsync(CancellationToken.None));
        Assert.Equal("VPN is on (this device).", rig.Sut.Status);
    }

    [Fact]
    public async Task WithAServiceThatRefusesTheProfile_PickingAnotherProfile_StillMovesTheTunnel()
    {
        // Arrange
        var rig = NewRig();
        rig.Service.RefuseProfile = true;
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));

        // Assert
        Assert.Equal([Conf("First Possum"), Conf("Famed Toucan")], rig.TunnelStarts);
        Assert.Equal(Conf("Famed Toucan"), await rig.Profiles.LoadAsync(CancellationToken.None));
        Assert.True(rig.Sut.Enabled);
    }

    private static string RelayConf(string relay) =>
        "# Device: Good Possum\n[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32])
        + "\nAddress = 10.64.0.2/32\nDNS = 10.64.0.1\n\n[Peer]\nPublicKey = " + Convert.ToBase64String(new byte[32])
        + "\nAllowedIPs = 0.0.0.0/0\nEndpoint = " + relay + ":51820\n";

    private static async Task Until(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "the condition was not met");
            await Task.Delay(10);
        }
    }

    private static Action<string> FailFor(string name) => conf =>
    {
        if (conf == Conf(name))
            throw new InvalidOperationException("tunnel failed to start");
    };

    private static string Conf(string name) => "# Device: " + name + "\n[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";

    // ---- Client#333: a failed first attach turns its own claim off ----

    [Fact]
    public async Task AFirstAttachThatFailsAfterEnable_LeavesTheClaimOff_AndThisDevicesVpnOn()
    {
        // Arrange
        var rig = NewRig();
        rig.Service.RefuseReady = true;
        // Its result would replace the status line under test.
        rig.Service.SelfTestGate = new TaskCompletionSource().Task;

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));

        // Assert
        Assert.False(rig.Service.Enabled);
        Assert.Equal(1, rig.Service.Releases);
        Assert.True(rig.Sut.Enabled);
        Assert.StartsWith("VPN is on. This device could not join local-service", rig.Sut.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedAttach_NeverEndsAClaimAnotherDeviceHasTakenSince()
    {
        // Arrange
        var rig = NewRig();
        rig.Service.RefuseReady = true;
        rig.Service.OnReadyRefused = () => rig.Service.RunByAnotherDevice("Famed Toucan", "192.0.2.30", 48800);

        // Act
        await rig.Sut.SupplyProfileAsync(Conf("First Possum"));

        // Assert
        Assert.True(rig.Service.Enabled);
        Assert.Equal("Famed Toucan", rig.Service.Device);
        Assert.Equal("other-token", rig.Service.Token);
        Assert.Equal(0, rig.Service.Releases);
    }

    private readonly LocalServiceConnection _connection = new();

    private Rig NewRig(
        TimeProvider? time = null, IVpnStartServer? startServer = null, IVpnUsePreferencesStore? preferences = null,
        VpnPlatformProfile? platform = null)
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
        exit.Setup(e => e.SelectHost(It.IsAny<string>())).Returns(Host);
        exit.SetupGet(e => e.OwnAddressActive).Returns(false);
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.SetupGet(c => c.RelayedRecently).Returns(false);
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        var transport = new VpnClientTransport(_connection);
        var profiles = new InMemoryVpnProfileStore();
        Rig? rig = null;
        var sut = new VpnCoordinator(
            directory,
            exit.Object,
            carrier.Object,
            tunnel.Object,
            transport,
            platform?.ToSupplyGate() ?? new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            profiles,
            usePreferences: preferences,
            time: time,
            ownRouteDialerFactory: _ => new RunningServerDialer(() => rig!),
            startServer: startServer);
        rig = new Rig(sut, service, transport, profiles);
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((string conf, int _, CancellationToken _) =>
            {
                rig.OnTunnelStart?.Invoke(conf);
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

        public Action<string>? OnTunnelStart { get; set; }

        /// <summary>Whether traffic gets through the server of a profile; null refuses every dial.</summary>
        public Func<string, bool>? Carries { get; set; }
    }

    /// <summary>A dial through the rig's tunnel, on whichever profile it was last started with.</summary>
    private sealed class RunningServerDialer(Func<Rig> rig) : IVpnDialer
    {
        public Task<System.IO.Stream> DialAsync(string host, int port, CancellationToken cancellationToken) =>
            rig().Carries?.Invoke(rig().TunnelStarts[^1]) == true
                ? Task.FromResult<System.IO.Stream>(new System.IO.MemoryStream())
                : Task.FromException<System.IO.Stream>(new System.IO.IOException("the server carries nothing"));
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

        public bool RefuseSignIn { get; set; }

        public bool RefuseNextStore { get; set; }

        public bool RefuseProfile { get; set; }

        /// <summary>The attach fails after <c>/vpn/enable</c>, as when the service cannot connect to the exit.</summary>
        public bool RefuseReady { get; set; }

        public Action? OnReadyRefused { get; set; }

        /// <summary>Another device takes the exit before this one's <c>/vpn/enable</c> arrives.</summary>
        public string? TakenBy { get; set; }

        private bool OwnsClaim(HttpRequestMessage request) =>
            request.Headers.TryGetValues(VpnProtocol.TunnelTokenHeader, out var sent) && sent.Contains(Token);

        public Func<string>? SelfTestPlace { get; set; }

        public Task SelfTestGate { get; set; } = Task.CompletedTask;

        /// <summary>Client#485: the self-test answers from the service's own state, as the real one does.</summary>
        public bool SelfTestReportsState { get; set; }

        /// <summary>Holds <c>/vpn/enable</c>: the profile is stored (VPN off) and the exit not yet attached.</summary>
        public Task EnableGate { get; set; } = Task.CompletedTask;

        public int EnablesAsked { get; private set; }

        public int SelfTests { get; private set; }

        public void DropReady() => ExitReady = false;

        /// <summary>The service turns its VPN off (its profile stays).</summary>
        public void TurnOff() => (Enabled, ExitReady, Token) = (false, false, null);

        /// <summary>The service's profile is deleted.</summary>
        public void ForgetProfile() => StoredConf = null;

        /// <summary>The service already holds a profile, as a household's does before this device starts.</summary>
        public void HoldProfile(string conf) => StoredConf = conf;

        /// <summary>Another device has claimed the exit and is not ready yet.</summary>
        public void ClaimByAnotherDevice(string device) => (Device, _listenHost, _listenPort, Enabled, ExitReady, Token) =
            (device, "192.0.2.50", 4000, true, false, "other-token");

        public void RunByAnotherDevice(string device, string host, int port)
        {
            (Device, _listenHost, _listenPort, Enabled, ExitReady, Token) = (device, host, port, true, true, "other-token");
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Unreachable)
                throw new HttpRequestException("refused", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));

            if (RefuseSignIn)
                return Reply(HttpStatusCode.Unauthorized, new { error = "unauthorized" });

            var path = request.RequestUri!.AbsolutePath;
            if (path == "/vpn/self-test")
            {
                SelfTests++;
                // The answer is about the service as it was asked, however late it arrives.
                var off = SelfTestReportsState && !Enabled;
                await SelfTestGate.WaitAsync(cancellationToken);
                if (off)
                {
                    return Reply(HttpStatusCode.OK, new
                    {
                        ok = false,
                        viaVpn = false,
                        failedHop = "vpn.enabled",
                        error = "vpn is off",
                        hops = new[] { new { id = "vpn.enabled", ok = false, detail = "vpn is off" } },
                    });
                }

                return Reply(HttpStatusCode.OK, new { ok = true, viaVpn = true, ip = "192.0.2.200", city = SelfTestPlace?.Invoke() ?? "Gothenburg", hops = Array.Empty<object>() });
            }

            if (request.Method == HttpMethod.Post && path == "/vpn/enable")
            {
                EnablesAsked++;
                await EnableGate.WaitAsync(cancellationToken);
            }

            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            using var json = string.IsNullOrEmpty(body) ? null : JsonDocument.Parse(body);
            switch (request.Method.Method + " " + path)
            {
                case "GET /vpn/profile" when StoredConf is null:
                    return Reply(HttpStatusCode.NotFound, new { error = "WireGuard profile is not stored" });
                case "GET /vpn/profile":
                    return Reply(HttpStatusCode.OK, new { conf = StoredConf, exitDevice = Device });
                case "PUT /vpn/profile" when RefuseProfile:
                    return Reply(HttpStatusCode.Forbidden, new { error = "VPN profile can only be stored by the local-service account." });
                case "PUT /vpn/profile":
                    var takeover = json!.RootElement.GetProperty("takeover").GetBoolean();
                    if (RefuseNextStore || ((Enabled || ExitReady) && !takeover))
                        return Reply(HttpStatusCode.Conflict, new { error = "exit profile is in use", exitDevice = Device });
                    StoredConf = json.RootElement.GetProperty("conf").GetString();
                    Device = StoredConf!.Split('\n')[0]["# Device: ".Length..].Trim();
                    LastStoreTakeover = takeover;
                    Stores++;
                    (Enabled, ExitReady, Token) = (false, false, null);
                    break;
                case "POST /vpn/enable" when TakenBy is not null:
                    return Reply(HttpStatusCode.Conflict, new { error = "exit profile is in use", exitDevice = TakenBy });
                case "POST /vpn/enable":
                    _listenHost = json!.RootElement.GetProperty("listenHost").GetString();
                    _listenPort = json.RootElement.GetProperty("listenPort").GetInt32();
                    (Enabled, Token) = (true, "token-" + ++_tokens);
                    break;
                case "POST /vpn/ready" when RefuseReady:
                    OnReadyRefused?.Invoke();
                    return Reply(HttpStatusCode.Conflict, new { error = "exit is not reachable" });
                case "POST /vpn/ready":
                    ExitReady = json!.RootElement.GetProperty("ready").GetBoolean();
                    break;
                case "POST /vpn/disable" when Enabled && !OwnsClaim(request) && !json!.RootElement.GetProperty("takeover").GetBoolean():
                    return Reply(HttpStatusCode.Conflict, new { error = "exit profile is in use", exitDevice = Device });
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
