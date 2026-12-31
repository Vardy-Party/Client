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
/// Client#294 / Client#293: a saved "Use VPN: On" with its own profile starts this device's tunnel although no
/// local-service answers, and until that tunnel is up nothing goes direct, in the retry pause included.
/// </summary>
[Collection(nameof(StarvedThreadPoolCollection))]
public sealed class VpnSavedOnWithoutServiceTests
{
    private const string Host = "192.0.2.20";
    private static readonly string Pin = new('A', 64);

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    // ---- unit ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedOn_WithNoServiceOrARefusedCertificate_StartsThisDevicesTunnel(bool refused)
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: true);
        rig.Service.Absent = !refused;
        rig.Service.RefusedCertificate = refused;

        // Act
        await rig.Sut.RefreshAsyncIgnoringUnreachable();
        await rig.Sut.RefreshAsyncIgnoringUnreachable();

        // Assert
        Assert.Single(rig.TunnelStarts);
        Assert.True(rig.Sut.Enabled);
        Assert.Equal("VPN is on (this device).", rig.Sut.Status);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WithoutASavedOnAndAProfile_NothingIsStarted(bool savedOn, bool profile)
    {
        // Arrange
        var rig = await NewRig(savedOn, profile);
        rig.Service.Absent = true;

        // Act
        await rig.Sut.RefreshAsyncIgnoringUnreachable();
        await rig.Sut.RefreshAsyncIgnoringUnreachable();

        // Assert
        Assert.Empty(rig.TunnelStarts);
    }

    [Fact]
    public async Task SavedOn_WhenTheTunnelWillNotStart_TheReasonStaysOnTheStatus()
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: true);
        rig.Service.Absent = true;
        rig.FailTunnel = true;
        rig.TunnelFailure = _fixture.Create<string>();

        // Act
        await rig.Sut.RefreshAsyncIgnoringUnreachable();
        await rig.Sut.RefreshAsyncIgnoringUnreachable();

        // Assert
        Assert.Equal(rig.TunnelFailure, rig.Sut.Status);
    }

    // ---- business rules ----

    [Fact]
    public async Task OneMissedPoll_IsNotEnoughToStartASecondSessionOnTheKey()
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: true);
        rig.Service.Absent = true;

        // Act
        await rig.Sut.RefreshAsyncIgnoringUnreachable();

        // Assert
        Assert.Empty(rig.TunnelStarts);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task TwoMissesWithAnAnswerBetweenThem_DoNotStartTheTunnel(HttpStatusCode answer)
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: true);
        rig.Service.Absent = true;
        await rig.Sut.RefreshAsyncIgnoringUnreachable();
        rig.Service.Absent = false;
        rig.Service.FailsWith = answer;
        await rig.Sut.RefreshAsyncIgnoringUnreachable();
        rig.Service.Absent = true;

        // Act
        await rig.Sut.RefreshAsyncIgnoringUnreachable();

        // Assert
        Assert.Empty(rig.TunnelStarts);
    }

    [Fact]
    public async Task TwoMissesInARow_AfterAnAnswer_StillStartTheTunnel()
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: true);
        rig.Service.FailsWith = HttpStatusCode.InternalServerError;
        await rig.Sut.RefreshAsyncIgnoringUnreachable();
        rig.Service.Absent = true;

        // Act
        await rig.Sut.RefreshAsyncIgnoringUnreachable();
        await rig.Sut.RefreshAsyncIgnoringUnreachable();

        // Assert
        Assert.Single(rig.TunnelStarts);
    }

    [Fact]
    public async Task WhenTheStartFails_PollsInTheRetryPause_NeverGoDirect()
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: true);
        rig.Service.Absent = true;
        rig.FailTunnel = true;
        var routes = new List<IVpnDialer?>();
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);

        // Act
        for (var i = 0; i < 4; i++)
            await rig.Sut.RefreshAsyncIgnoringUnreachable();

        // Assert
        Assert.NotEmpty(routes);
        Assert.DoesNotContain(null, routes);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task WhenTheStartFails_AndTheServiceAnswersAgain_TheRetryPauseStaysBlocked()
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: true);
        rig.Service.StoredProfile = true;
        rig.FailTunnel = true;
        var routes = new List<IVpnDialer?>();
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.DoesNotContain(null, routes);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task WhenTheProgramCannotBeStarted_SavedOnLeavesConnecting_AndKeepsSayingWhy()
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: true);
        rig.Service.Absent = true;
        rig.FailTunnel = true;
        rig.TunnelFailure = WireProxyHost.CouldNotBeStarted;

        // Act
        for (var i = 0; i < 4; i++)
            await rig.Sut.RefreshAsyncIgnoringUnreachable();

        // Assert
        Assert.Equal(VpnPhase.Off, rig.Sut.PhaseStatus.Phase);
        Assert.Equal(WireProxyHost.CouldNotBeStarted, rig.Sut.Status);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task AfterAFailedStart_TurningUseVpnOff_GoesDirect()
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: true);
        rig.Service.Absent = true;
        rig.FailTunnel = true;
        await rig.Sut.RefreshAsyncIgnoringUnreachable();
        await rig.Sut.RefreshAsyncIgnoringUnreachable();

        // Act
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.False(rig.Transport.IsActive);
    }

    [Fact]
    public async Task ThisDevicesOwnClaimLeftByARestart_IsTakenBackAtOnce()
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: true);
        rig.Service.StoredProfile = true;
        rig.Service.ClaimedButNotReady(Host);

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Single(rig.TunnelStarts);
        Assert.True(rig.Service.ExitReady);
    }

    [Fact]
    public async Task AnotherDevicesUnreadyClaim_StillWaitsOutTheGrace()
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: true);
        rig.Service.StoredProfile = true;
        rig.Service.ClaimedButNotReady("192.0.2.90");

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Empty(rig.TunnelStarts);
    }

    // ---- e2e: coordinator -> real VpnHttpDirectory, service away and then back ----

    [Fact]
    public async Task StartedWithoutTheService_WhenItComesBack_TheExitIsAttached()
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: true);
        rig.Service.Absent = true;
        await rig.Sut.RefreshAsyncIgnoringUnreachable();
        await rig.Sut.RefreshAsyncIgnoringUnreachable();
        Assert.Single(rig.TunnelStarts);
        rig.Service.Absent = false;

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.True(rig.Service.ExitReady);
        Assert.Single(rig.TunnelStarts);
        Assert.True(rig.Sut.Enabled);
    }

    // ---- Client#309: a failed switch-on stays On and blocked ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchingOn_WhenTheTunnelFails_StaysOnBlockedAndSaysWhy(bool serviceAway)
    {
        // Arrange
        var rig = await NewRig(savedOn: false, profile: true);
        rig.Service.Absent = serviceAway;
        rig.FailTunnel = true;

        // Act
        await rig.Sut.SetEnabledAsync(true);

        // Assert
        Assert.True(rig.Sut.WantsVpn);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
        // The error, or the self-test line that names the failed hop; never a plain "off".
        Assert.DoesNotContain("VPN is off", rig.Sut.Status);
        Assert.Contains("fail", rig.Sut.Status);
    }

    [Fact]
    public async Task AfterAFailedSwitchOn_WithNoProfileAnywhere_PollsNeverGoDirect()
    {
        // Arrange
        var rig = await NewRig(savedOn: false, profile: false);
        var routes = new List<IVpnDialer?>();
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);
        await rig.Sut.SetEnabledAsync(true);

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.NotEmpty(routes);
        Assert.DoesNotContain(null, routes);
        Assert.True(rig.Sut.WantsVpn);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task ASavedOn_FoundWithNoProfileAtTheService_IsBlockedOnADeviceThatCanSupply()
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: false);

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task SwitchingOn_OnADeviceThatCannotSupply_WithNoExit_IsBlockedThroughThePolls()
    {
        // Arrange
        var rig = await NewRig(savedOn: false, profile: false, canSupply: false);
        await rig.Sut.SetEnabledAsync(true);

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.True(rig.Sut.WantsVpn);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task AfterAFailedSwitchOn_SwitchingOff_GoesDirect()
    {
        // Arrange
        var rig = await NewRig(savedOn: false, profile: true);
        rig.FailTunnel = true;
        await rig.Sut.SetEnabledAsync(true);

        // Act
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.False(rig.Sut.WantsVpn);
        Assert.False(rig.Transport.IsActive);
    }

    [Fact]
    public async Task AfterAFailedSwitchOn_WhenTheTunnelLaterStarts_TheBlockIsReplacedByTheRoute()
    {
        // Arrange
        var rig = await NewRig(savedOn: false, profile: true);
        rig.FailTunnel = true;
        await rig.Sut.SetEnabledAsync(true);
        rig.FailTunnel = false;

        // Act
        await rig.Sut.SetEnabledAsync(true);

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.True(rig.Transport.IsActive);
        Assert.IsNotType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }

    // ---- Client#309: after a restart, a saved On is blocked ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterARestart_ASavedOn_IsBlockedBeforeTheFirstPoll(bool canSupply)
    {
        // Arrange
        // Act
        var rig = await NewRig(savedOn: true, profile: false, canSupply: canSupply);

        // Assert
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task AfterARestart_WithoutASavedOn_TrafficStaysDirect(bool? savedOn)
    {
        // Arrange
        var rig = await NewRig(savedOn, profile: false);
        rig.Service.Absent = true;

        // Act
        await rig.Sut.RefreshAsyncIgnoringUnreachable();
        await rig.Sut.RefreshAsyncIgnoringUnreachable();

        // Assert
        Assert.False(rig.Transport.IsActive);
    }

    [Theory]
    [InlineData("no service and no profile")]
    [InlineData("another device's unready claim")]
    [InlineData("the service answers with an error")]
    public async Task AfterARestart_ASavedOn_StaysBlockedThroughThePolls(string found)
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: false);
        rig.Service.Absent = found == "no service and no profile";
        if (found == "another device's unready claim")
            rig.Service.ClaimedButNotReady("192.0.2.90");
        if (found == "the service answers with an error")
            rig.Service.FailsWith = HttpStatusCode.InternalServerError;

        // Act
        await rig.Sut.RefreshAsyncIgnoringUnreachable();
        await rig.Sut.RefreshAsyncIgnoringUnreachable();

        // Assert
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task PickingAProfileWhileUseVpnIsOff_WhenTheTunnelFails_IsBlocked()
    {
        // Arrange
        var rig = await NewRig(savedOn: false, profile: false);
        rig.FailTunnel = true;

        // Act
        await rig.Sut.SupplyProfileAsync("[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n");

        // Assert
        Assert.True(rig.Sut.WantsVpn);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task OnceAnotherDevicesExitIsAdopted_TheStartupBlockIsReleased()
    {
        // Arrange
        var rig = await NewRig(savedOn: true, profile: false);
        rig.Service.LiveExitAt("192.0.2.90");
        await rig.Sut.SupplyProfileAsync("[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n");

        // Act: the next teardown follows the ordinary rules again.
        rig.Sut.ClearRemoteTransport();

        // Assert
        Assert.False(rig.Transport.IsActive);
    }

    // ---- e2e: a request through the app's HTTP handler after a failed switch-on ----

    [Fact]
    public async Task AfterAFailedSwitchOn_ARequestIsRefused_AndNeverResolvedForADirectDial()
    {
        // Arrange
        var rig = await NewRig(savedOn: false, profile: false);
        var resolver = _fixture.GetMock<IHostNameResolver>();
        resolver.Setup(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("would have dialled direct"));
        using var http = new HttpClient(DualStackSocketsHttpHandler.CreateSwitchable(
            hostNameResolver: resolver.Object, vpnTransport: rig.Transport));
        await rig.Sut.SetEnabledAsync(true);
        await rig.Sut.RefreshAsync();

        // Act
        var failure = await Record.ExceptionAsync(() => http.GetAsync("http://blue-heron.example/live.m3u8"));

        // Assert
        Assert.NotNull(failure);
        resolver.Verify(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- Client#298: the service refuses the profile ----

    [Fact]
    public async Task ARefusedProfile_KeepsTheOwnTunnelAndSaysWhy()
    {
        // Arrange
        var rig = await NewRig(savedOn: false, profile: true);
        rig.Service.RefusesProfile = true;

        // Act
        await rig.Sut.SetEnabledAsync(true);

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.Contains("can only be stored by the local-service account", rig.Sut.ProfileRefusalText);
        Assert.Contains("refused the VPN profile", rig.Sut.Status);
    }

    [Fact]
    public async Task ARefusalReason_IsForgottenWhenUseVpnGoesOff()
    {
        // Arrange
        var rig = await NewRig(savedOn: false, profile: true);
        rig.Service.RefusesProfile = true;
        await rig.Sut.SetEnabledAsync(true);

        // Act
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.Null(rig.Sut.ProfileRefusalText);
    }

    // ---- Client#312: closing on a loaded device ----

    [Fact]
    public async Task Closing_WhenNoPoolThreadIsFree_ReleasesTheClaimAtTheService()
    {
        // Arrange
        var rig = await NewRig(savedOn: false, profile: true);
        await rig.Sut.SetEnabledAsync(true);
        var claimedBeforeClose = rig.Service.Claimed;
        var closing = new Thread(rig.Sut.Dispose);

        // Act
        using (new StarvedThreadPool())
        {
            closing.Start();
            closing.Join();
        }

        // Assert
        Assert.True(claimedBeforeClose);
        Assert.False(rig.Service.Claimed);
    }

    private async Task<Rig> NewRig(bool? savedOn, bool profile, bool canSupply = true)
    {
        var service = new FakeService();
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(l => l.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => service.Absent ? null : "https://192.0.2.10:8756");
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName)).Returns(() => new HttpClient(service, disposeHandler: false));
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync("access-token");
        var directory = new VpnHttpDirectory(factory.Object, lan.Object, tokens.Object, _fixture.Create<LocalServiceConnection>());

        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.SelectHost(It.IsAny<string>())).Returns(Host);
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding(Host, 48732, Pin));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        var transport = new VpnClientTransport();
        var profiles = new InMemoryVpnProfileStore();
        if (profile)
            await profiles.SaveAsync("[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n");
        var preferences = new InMemoryVpnUsePreferencesStore();
        if (savedOn is { } choice)
            preferences.SaveUseVpn(choice);
        var sut = new VpnCoordinator(
            directory,
            exit.Object,
            carrier.Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(canSupply),
            NullLogger<VpnCoordinator>.Instance,
            profiles,
            usePreferences: preferences,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        var rig = new Rig(sut, service, transport);
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((string conf, int _, CancellationToken _) =>
            {
                if (rig.FailTunnel)
                    throw new InvalidOperationException(rig.TunnelFailure);
                rig.TunnelStarts.Add(conf);
                return Task.CompletedTask;
            });
        return rig;
    }

    private sealed class Rig(VpnCoordinator sut, FakeService service, VpnClientTransport transport)
    {
        public VpnCoordinator Sut { get; } = sut;

        public FakeService Service { get; } = service;

        public VpnClientTransport Transport { get; } = transport;

        public List<string> TunnelStarts { get; } = [];

        public bool FailTunnel { get; set; }
        public string TunnelFailure { get; set; } = "tunnel failed to start";
    }

    private sealed class FakeService : HttpMessageHandler
    {
        private string? _listenHost;
        private int? _listenPort;
        private string? _token;
        private bool _enabled;

        public bool Absent { get; set; }

        public bool Claimed => _enabled;

        public bool RefusedCertificate { get; set; }

        public bool StoredProfile { get; set; }

        public bool RefusesProfile { get; set; }

        public HttpStatusCode? FailsWith { get; set; }

        public bool ExitReady { get; private set; }

        public void LiveExitAt(string host) =>
            (_enabled, ExitReady, _listenHost, _listenPort, _token) = (true, true, host, 48732, "token");

        public void ClaimedButNotReady(string host) =>
            (_enabled, ExitReady, _listenHost, _listenPort) = (true, false, host, 48732);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (RefusedCertificate)
                throw new HttpRequestException(HttpRequestError.SecureConnectionError, "certificate refused");

            if (FailsWith is { } status)
                return new HttpResponseMessage(status);

            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            using var json = string.IsNullOrEmpty(body) ? null : JsonDocument.Parse(body);
            if (RefusesProfile && request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath == "/vpn/profile")
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent(
                        "{\"error\":\"VPN profile can only be stored by the local-service account.\"}", Encoding.UTF8, "application/json"),
                };
            }

            switch (request.Method.Method + " " + request.RequestUri!.AbsolutePath)
            {
                case "PUT /vpn/profile":
                    StoredProfile = true;
                    (_enabled, ExitReady, _token) = (false, false, null);
                    break;
                case "POST /vpn/enable":
                    _listenHost = json!.RootElement.GetProperty("listenHost").GetString();
                    _listenPort = json.RootElement.GetProperty("listenPort").GetInt32();
                    (_enabled, _token) = (true, "token");
                    break;
                case "POST /vpn/disable":
                    (_enabled, ExitReady, _token) = (false, false, null);
                    break;
                case "POST /vpn/ready":
                    ExitReady = json!.RootElement.GetProperty("ready").GetBoolean();
                    break;
            }

            var reply = JsonSerializer.Serialize(new
            {
                enabled = _enabled,
                hasProfile = StoredProfile,
                exitReady = ExitReady,
                exitDevice = "Quiet Heron",
                listenHost = _listenHost,
                listenPort = _listenPort,
                tunnelToken = _token,
                exitCertSha256 = Pin,
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
        }
    }
}

file static class Polls
{
    /// <summary>The poll loop swallows a failed poll and tries again; a test does the same.</summary>
    public static async Task RefreshAsyncIgnoringUnreachable(this VpnCoordinator coordinator)
    {
        try
        {
            await coordinator.RefreshAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
        }
    }
}
