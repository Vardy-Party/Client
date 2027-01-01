using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using AutoFixture;
using AutoFixture.AutoMoq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Hosting;
using LocalServiceNoAnswer = VardyParty.Kernel.LocalServiceNoAnswer;
using VardyParty.Ports;
using VardyParty.TestSupport;

namespace VardyParty.Hosting.Tests;

public sealed class VpnCoordinatorTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    [Trait("Protocol", "CLI-SEC-04")]
    public async Task SupplyProfile_StoresBeforeEnable_AndDoesNotEchoTheKey()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var order = new List<string>();
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        directory.Setup(d => d.StoreAsync(conf, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("store"))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        directory.Setup(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Callback(() => order.Add("enable"))
            .ReturnsAsync(Snapshot(enabled: true, token: "tunnel-token"));
        directory.Setup(d => d.MarkReadyAsync(true, "tunnel-token", It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("ready"))
            .ReturnsAsync(true);
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), "http://192.0.2.10:8756", It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("listen"))
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, TestPin));
        exit.Setup(e => e.UseToken("tunnel-token")).Callback(() => order.Add("token"));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("carrier"))
            .Returns(Task.CompletedTask);
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(conf, 25345, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("wireproxy"))
            .Returns(Task.CompletedTask);
        var sut = new VpnCoordinator(
            directory.Object,
            exit.Object,
            carrier.Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert
        Assert.Equal(["wireproxy", "listen", "store", "enable", "token", "carrier", "ready"], order);
        Assert.True(order.IndexOf("carrier") < order.IndexOf("ready"));
        Assert.True(sut.Enabled);
        Assert.DoesNotContain(secret, sut.Status, StringComparison.Ordinal);
        directory.Verify(d => d.MarkReadyAsync(true, "tunnel-token", It.IsAny<CancellationToken>()), Times.Once);
        exit.Verify(e => e.UseToken("tunnel-token"), Times.Once);
        carrier.Verify(c => c.StartAsync(It.Is<VpnCarrierRequest>(r => r.TunnelToken == "tunnel-token" && r.ListenHost == "192.0.2.20"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task SupplyProfile_AsTheExit_HandsTheCarrierTheTunnelDialer()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        directory.Setup(d => d.StoreAsync(conf, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        directory.Setup(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(Snapshot(enabled: true, token: "tunnel-token"));
        directory.Setup(d => d.MarkReadyAsync(true, "tunnel-token", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), "http://192.0.2.10:8756", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, TestPin));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(conf, 25345, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var sut = new VpnCoordinator(
            directory.Object,
            exit.Object,
            carrier.Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert
        carrier.Verify(
            c => c.StartAsync(
                It.Is<VpnCarrierRequest>(r => ((VpnCoordinator.OwnTunnelExitDialer)r.LocalExit!).Inner is TestOwnRoute.RefusingDialer),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task SupplyProfile_WhenExitReadyIsFalse_StopsTheTunnelAndStaysOn()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        directory.Setup(d => d.StoreAsync(conf, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        directory.Setup(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(Snapshot(enabled: true, token: "tunnel-token"));
        directory.Setup(d => d.MarkReadyAsync(true, "tunnel-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        // Keep the async self-test from overwriting the startup error status.
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => HangSelfTestAsync(ct));
        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, TestPin));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        var sut = new VpnCoordinator(
            directory.Object,
            exit.Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert — local-service could not use this device as its exit, so
        // its own claim is released with its token (Client#333) after the
        // tunnel is stopped (Client#444). Use VPN stays on; the poll retries.
        Assert.True(sut.Enabled);
        Assert.StartsWith("VPN is on. This device could not join local-service", sut.Status, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, sut.Status, StringComparison.Ordinal);
        directory.Verify(d => d.DisableOwnClaimAsync("tunnel-token", It.IsAny<CancellationToken>()), Times.Once);
        directory.Verify(d => d.DisableAsync(It.IsAny<CancellationToken>()), Times.Never);
        carrier.Verify(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SupplyProfile_WhenTheTunnelProgramIsMissing_DoesNotStoreOrEnable()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(conf, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The WireGuard tunnel program was not found."));
        var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert
        Assert.False(sut.Enabled);
        Assert.Equal("The WireGuard tunnel program was not found.", sut.Status);
        Assert.DoesNotContain(secret, sut.Status, StringComparison.Ordinal);
        directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        directory.Verify(d => d.MarkReadyAsync(It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        directory.Verify(d => d.DisableAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SupplyProfile_WhenAnotherClientHoldsTheLiveExit_AdoptsWithoutStartingWireGuard()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var live = new VpnSnapshot(
            true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin);
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-2");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(live);
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var transport = new VpnClientTransport();
        var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert
        Assert.True(sut.Enabled);
        Assert.Contains("Blue Heron", sut.Status, StringComparison.Ordinal);
        Assert.IsType<RemoteExitProxyDialer>(transport.CurrentDialer);
        tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        directory.Verify(d => d.DisableAsync(It.IsAny<CancellationToken>()), Times.Never);
        carrier.Verify(
            c => c.StartAsync(
                It.Is<VpnCarrierRequest>(r => r.TunnelToken == "tunnel-token" && r.ListenHost == "192.0.2.20"),
                It.IsAny<CancellationToken>()),
            Times.Once);
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-FC-01")]
    [Trait("Protocol", "CLI-KEY-02")]
    public async Task AdoptingTheSameLiveExitAgain_KeepsTheRouteThroughIt_NeverDirect()
    {
        // Arrange: a device that can supply is routed through another device's
        // live exit, then hands over its profile and turns VPN on. Every
        // re-adoption stops this device's own tunnel, which clears the route, so
        // the same exit's dialer must be installed again each time.
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";
        var live = new VpnSnapshot(
            true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin);
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-2");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(live);
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act: the poll routes through the exit first, then the profile
        // supply re-adopts the same exit; the route survives every re-adoption.
        await sut.RefreshAsync();

        // Assert
        Assert.IsType<RemoteExitProxyDialer>(transport.CurrentDialer);

        await sut.SupplyProfileAsync(conf);
        Assert.True(transport.IsActive);
        Assert.IsType<RemoteExitProxyDialer>(transport.CurrentDialer);

        await sut.SetEnabledAsync(true);
        Assert.IsType<RemoteExitProxyDialer>(transport.CurrentDialer);

        await sut.RefreshAsync();
        Assert.IsType<RemoteExitProxyDialer>(transport.CurrentDialer);
    }

    [Fact]
    public async Task Refresh_AfterStartupFailure_PreservesErrorStatusUntilDisabled()
    {
        // Arrange
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(conf, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The WireGuard tunnel program stopped."));
        var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);
        await sut.RefreshAsync();

        // Assert
        Assert.False(sut.Enabled);
        Assert.Equal("The WireGuard tunnel program stopped.", sut.Status);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_WhenLocalServiceReleasesTheOwnersClaim_StopsTheTunnelBeforeJoiningAgain()
    {
        // Arrange — this device owns the exit and plays through its own
        // WireGuard tunnel. local-service restarts / releases our claim and
        // reports VPN disabled (the 5 Dec 2026 TV drop).
        var ctx = await SupplyExitAsync();
        var ownRoute = ctx.Transport.CurrentDialer;
        ctx.Exit.Invocations.Clear();
        ctx.Tunnel.Invocations.Clear();
        ctx.Carrier.Invocations.Clear();
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));

        // Act
        await ctx.Sut.RefreshAsync();

        // Assert — Client#444: another device can take a released claim at once, so this one stops before it asks.
        Assert.True(ctx.Sut.Enabled);
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.Once);
        ctx.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(ctx.Sut.State.AttachedToLocalService);
        Assert.False(ctx.Sut.State.TunnelStoppedUntilAttached);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_AfterLocalServiceReleasedTheClaim_DoesNotJoinAgainOnTheNextPoll()
    {
        // Arrange
        var time = new ManualTimeProvider();
        var ctx = await SupplyExitAsync(time);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        await ctx.Sut.RefreshAsync();
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        ctx.Directory.Invocations.Clear();

        // Act — the next poll tick sees the claim that the join made.
        time.Advance(TimeSpan.FromSeconds(5));
        await ctx.Sut.RefreshAsync();

        // Assert
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        ctx.Directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
        Assert.True(ctx.Sut.Enabled);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_WhenLocalServiceIsMissing_KeepsTheOwnersTunnelAndTheSwitchOn()
    {
        // Arrange — local-service is no longer discovered (null snapshot).
        var ctx = await SupplyExitAsync();
        ctx.Tunnel.Invocations.Clear();
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((VpnSnapshot?)null);

        // Act
        await ctx.Sut.RefreshAsync();
        await ctx.Sut.RefreshAsync();

        // Assert
        Assert.True(ctx.Sut.Enabled);
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.Never);
        Assert.IsType<TestOwnRoute.RefusingDialer>(ctx.Transport.CurrentDialer);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_WhenLocalServiceIsDown_KeepsTheOwnersTunnelAndTheSwitchOn()
    {
        // Arrange — local-service unreachable for several minutes (reboot).
        var time = new ManualTimeProvider();
        var ctx = await SupplyExitAsync(time);
        ctx.Tunnel.Invocations.Clear();
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection refused"));

        // Act
        for (var tick = 0; tick < 60; tick++)
        {
            await ctx.Sut.RefreshAsync();
            time.Advance(TimeSpan.FromSeconds(5));
        }

        // Assert
        Assert.True(ctx.Sut.Enabled);
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.Never);
        Assert.IsType<TestOwnRoute.RefusingDialer>(ctx.Transport.CurrentDialer);
    }

    private static T Gone<T>(T exception)
        where T : Exception => VpnLocalServiceReachability.MarkUnreachable(exception);

    [Theory]
    [Trait("Protocol", "CLI-IND-01")]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(IOException))]
    public async Task Refresh_WhenNothingAnswersFromLocalServiceTwiceAndTheCarrierIsDown_StopsTheTunnelWhenTheStopIsDue(Type failure)
    {
        // Arrange — attached owner, own tunnel proven, the service then disappears (the 19 Dec 2026 TV chip).
        var time = new FakeTimeProvider();
        var ctx = await SupplyExitAsync(time);
        ctx.Sut.MarkRouteVerified();
        ctx.Tunnel.Invocations.Clear();
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(Gone((Exception)Activator.CreateInstance(failure, "nothing answered")!));

        // Act
        await Record.ExceptionAsync(() => ctx.Sut.RefreshAsync());
        var reachable = ctx.Sut.LocalServiceReachable;
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.Never);
        time.Advance(VpnCarrierLifecycle.ReattachStopAfter);

        // Assert
        Assert.False(reachable);
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.AtLeastOnce);
        Assert.Same(FailClosedDialer.Instance, ctx.Transport.CurrentDialer);
        Assert.True(ctx.Sut.Enabled);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_WhenAnAttachedOwnersLocalServiceFailsButItsCarrierIsStillUp_DoesNotDetach()
    {
        // Arrange — one flaky poll while the carrier is up is not a gone service.
        var ctx = await SupplyExitAsync();
        ctx.Sut.MarkRouteVerified();
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(Gone(new HttpRequestException("timeout")));

        // Act
        await ctx.Sut.RefreshAsync();
        await ctx.Sut.RefreshAsync();

        // Assert — the outer handler only reports the failure; the attach is kept.
        Assert.Contains("(retrying)", ctx.Sut.Status, StringComparison.Ordinal);
        Assert.True(ctx.Sut.State.AttachedToLocalService);
        Assert.True(ctx.Sut.LocalServiceReachable);
        Assert.Equal(VpnConnectionState.Connected, ctx.Sut.ConnectionState);
    }

    public static TheoryData<Exception> ServiceAnsweredButRefused() => new()
    {
        new InvalidOperationException("local-service returned 503"),
        new InvalidOperationException("403 not running as its service account"),
        new InvalidOperationException("local-service returned an invalid VPN response."),
        new InvalidOperationException("Not signed in."),
        new VpnAuthException("local-service rejected this device's sign-in (401)."),
        new HttpRequestException("pin mismatch", new AuthenticationException("The remote certificate is invalid.")),
        new HttpRequestException(HttpRequestError.SecureConnectionError, "tls"),
        new JsonException("bad body"),
    };

    [Theory]
    [Trait("Protocol", "CLI-IND-01")]
    [MemberData(nameof(ServiceAnsweredButRefused))]
    public async Task Refresh_WhenLocalServiceAnswersButRefusesAndTheCarrierIsDown_DoesNotClaimNoLocalService(Exception refusal)
    {
        // Arrange — a service that is up but answers 403/503, a bad body, a sign-in problem or another certificate.
        var ctx = await SupplyExitAsync();
        ctx.Sut.MarkRouteVerified();
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromException<VpnSnapshot?>(refusal));
        ctx.Exit.Invocations.Clear();

        // Act
        var first = await Record.ExceptionAsync(() => ctx.Sut.RefreshAsync());
        var second = await Record.ExceptionAsync(() => ctx.Sut.RefreshAsync());

        // Assert — still attached, still the 6 Dec rule (reachable service, carrier down = Reconnecting).
        Assert.True(ctx.Sut.State.AttachedToLocalService);
        Assert.True(ctx.Sut.LocalServiceReachable);
        Assert.Equal(VpnConnectionState.Reconnecting, ctx.Sut.ConnectionState);
        ctx.Exit.Verify(e => e.StopAsync(), Times.Never);
        Assert.True(first is null || first is JsonException);
        Assert.True(second is null || second is JsonException);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_WhenAMissIsFollowedByARefusalAndAnotherMiss_DoesNotDetachBecauseTheMissesAreNotConsecutive()
    {
        // Arrange
        var ctx = await SupplyExitAsync();
        ctx.Sut.MarkRouteVerified();
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        var calls = 0;
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromException<VpnSnapshot?>(++calls == 2
                ? new InvalidOperationException("local-service returned 503")
                : Gone(new HttpRequestException("connection refused"))));
        ctx.Exit.Invocations.Clear();

        // Act
        await ctx.Sut.RefreshAsync();
        await ctx.Sut.RefreshAsync();
        await ctx.Sut.RefreshAsync();

        // Assert
        Assert.True(ctx.Sut.State.AttachedToLocalService);
        ctx.Exit.Verify(e => e.StopAsync(), Times.Never);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_WhenTheCallIsCancelledWhileLocalServiceIsGone_PropagatesAndDoesNotDetach()
    {
        // Arrange
        var ctx = await SupplyExitAsync();
        ctx.Sut.MarkRouteVerified();
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        // Act
        var first = await Record.ExceptionAsync(() => ctx.Sut.RefreshAsync(cts.Token));
        var second = await Record.ExceptionAsync(() => ctx.Sut.RefreshAsync(cts.Token));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(first);
        Assert.IsAssignableFrom<OperationCanceledException>(second);
        Assert.True(ctx.Sut.State.AttachedToLocalService);
        Assert.True(ctx.Sut.LocalServiceReachable);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_WhenTheOwnTunnelIsNotProvenAndLocalServiceIsGone_StillSaysReconnecting()
    {
        // Arrange — LocalService down and this device's own tunnel never proved traffic: genuinely not connected.
        var ctx = await SupplyExitAsync();
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(Gone(new HttpRequestException("connection refused")));

        // Act
        await ctx.Sut.RefreshAsync();
        await ctx.Sut.RefreshAsync();

        // Assert
        Assert.False(ctx.Sut.IsRouteVerified);
        Assert.False(ctx.Sut.LocalServiceReachable);
        Assert.Equal(VpnConnectionState.Reconnecting, ctx.Sut.ConnectionState);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_WhenLocalServiceIsReachableButTheCarrierIsDown_StillSaysReconnecting()
    {
        // Arrange — the 6 Dec 2026 rule: a reachable service that cannot relay through this exit is not connected.
        var ctx = await SupplyExitAsync();
        ctx.Sut.MarkRouteVerified();
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);

        // Act
        await ctx.Sut.RefreshAsync();

        // Assert
        Assert.True(ctx.Sut.State.AttachedToLocalService);
        Assert.True(ctx.Sut.LocalServiceReachable);
        Assert.Equal(VpnConnectionState.Reconnecting, ctx.Sut.ConnectionState);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_WhenLocalServiceStaysGoneForManyTicks_StopsTheTunnelOnceAndReadsOncePerPoll()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var logger = new CapturingLogger();
        var ctx = await SupplyExitAsync(time, logger);
        ctx.Sut.MarkRouteVerified();
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(Gone(new HttpRequestException("connection refused")));
        ctx.Exit.Invocations.Clear();
        ctx.Carrier.Invocations.Clear();
        ctx.Directory.Invocations.Clear();

        // Act
        for (var tick = 0; tick < 20; tick++)
        {
            await ctx.Sut.RefreshAsync();
            time.Advance(TimeSpan.FromSeconds(5));
        }

        // Assert — stopped once, no attach reaching the store, and the 5 s poll is the backoff: one read per tick.
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.AtLeastOnce);
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        ctx.Directory.Verify(d => d.GetAsync(It.IsAny<CancellationToken>()), Times.Exactly(20));
        Assert.Same(FailClosedDialer.Instance, ctx.Transport.CurrentDialer);
        Assert.False(ctx.Sut.LocalServiceReachable);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_WhenLocalServiceGoesAndComesBackRefusingTwice_RecoversByItselfWithoutAnOffOn()
    {
        // Arrange — service gone, then a new one that first answers 403 ("not running as its service account").
        var time = new FakeTimeProvider();
        var logger = new CapturingLogger();
        var ctx = await SupplyExitAsync(time, logger);
        ctx.Sut.MarkRouteVerified();
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(Gone(new HttpRequestException("connection refused")));
        await ctx.Sut.RefreshAsync();
        await ctx.Sut.RefreshAsync();
        var refusals = 0;
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        ctx.Directory.Setup(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Returns(() => ++refusals <= 2
                ? throw new InvalidOperationException("403 not running as its service account")
                : Task.FromResult(Snapshot(enabled: false, token: null)));
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(true);
        ctx.Carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>())).Returns(true);
        var statuses = new List<string>();
        var reachable = new List<bool>();

        // Act — one tick per poll until it accepts.
        for (var tick = 0; tick < 3; tick++)
        {
            await ctx.Sut.RefreshAsync();
            statuses.Add(ctx.Sut.Status);
            reachable.Add(ctx.Sut.LocalServiceReachable);
            time.Advance(TimeSpan.FromSeconds(5));
        }

        // Assert — a refused attach says it is blocked and retrying, is logged once, and is retried by itself.
        Assert.Equal(3, refusals);
        Assert.All(statuses.Take(2), status => Assert.StartsWith("VPN is on. This device could not join local-service", status, StringComparison.Ordinal));
        Assert.All(reachable, Assert.True);
        Assert.Equal(1, logger.Warnings.Count(w => w.Contains("could not be attached again", StringComparison.Ordinal)));
        Assert.True(ctx.Sut.State.AttachedToLocalService);
        Assert.False(ctx.Sut.State.TunnelStoppedUntilAttached);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_WhenAnAdoptedExitsLocalServiceIsGone_ChangesNothingAboutTheChipOrTheFlag()
    {
        // Arrange — a device that adopted another device's exit has no own tunnel and no attached flag to clear.
        var (sut, transport, directory, carrier) = NewAdoptedWatcher(OnPrefs());
        await sut.RefreshAsync();
        sut.MarkRouteVerified();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(Gone(new HttpRequestException("connection refused")));

        // Act
        await sut.RefreshAsync();
        await sut.RefreshAsync();

        // Assert — unchanged: the adopted route stays, the chip follows its own proof, the owner-only flag stays true.
        Assert.IsType<RemoteExitProxyDialer>(transport.CurrentDialer);
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        Assert.True(sut.LocalServiceReachable);
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_WhenAnAdoptedRouteIsNotProvenAndLocalServiceIsGone_StillSaysReconnecting()
    {
        // Arrange
        var (sut, _, directory, _) = NewAdoptedWatcher(OnPrefs());
        await sut.RefreshAsync();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(Gone(new HttpRequestException("connection refused")));

        // Act
        await sut.RefreshAsync();

        // Assert — the adopted route has not carried traffic yet, so it is not Connected.
        Assert.False(sut.IsRouteVerified);
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
        sut.Dispose();
    }

    public static TheoryData<Exception, bool> TransportFailures() => new()
    {
        { new HttpRequestException(HttpRequestError.ConnectionError, "refused", new System.Net.Sockets.SocketException()), true },
        { new HttpRequestException(HttpRequestError.NameResolutionError, "no host"), true },
        { new IOException("reset", new System.Net.Sockets.SocketException()), true },
        { new HttpRequestException(HttpRequestError.SecureConnectionError, "pin refused"), false },
        { new HttpRequestException("pin mismatch", new AuthenticationException("The remote certificate is invalid.")), false },
        { new IOException("disk"), false },
        { new InvalidOperationException("local-service returned 503"), false },
    };

    [Theory]
    [Trait("Protocol", "CLI-IND-01")]
    [MemberData(nameof(TransportFailures))]
    public void IsTransportFailure_TellsNothingAnsweredFromAnAnswer(Exception failure, bool nothingAnswered)
    {
        // Arrange
        var expected = nothingAnswered;

        // Act
        var transport = LocalServiceNoAnswer.IsNoAnswer(failure);

        // Assert
        Assert.Equal(expected, transport);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_WhenTheReattachFails_StaysBlockedAndRetriesAtEveryPoll()
    {
        // Arrange — claim released, then local-service rejects the re-attach.
        var time = new ManualTimeProvider();
        var ctx = await SupplyExitAsync(time);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        ctx.Directory.Setup(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ThrowsAsync(new HttpRequestException("503"));
        ctx.Tunnel.Invocations.Clear();
        ctx.Directory.Invocations.Clear();

        // Act
        await ctx.Sut.RefreshAsync();
        time.Advance(TimeSpan.FromSeconds(5));
        await ctx.Sut.RefreshAsync();

        // Assert
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Exactly(2));
        Assert.True(ctx.Sut.Enabled);
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.AtLeastOnce);
        Assert.Same(FailClosedDialer.Instance, ctx.Transport.CurrentDialer);

        // Act — local-service accepts again.
        ctx.Directory.Setup(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        time.Advance(TimeSpan.FromSeconds(5));
        await ctx.Sut.RefreshAsync();

        // Assert
        ctx.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(ctx.Sut.State.TunnelStoppedUntilAttached);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task Refresh_WhenTheReattachIsRefused_LeavesNoExitListenerRunning()
    {
        // Arrange — claim released, then local-service refuses the profile on the re-attach.
        var time = new ManualTimeProvider();
        var ctx = await SupplyExitAsync(time);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        await ctx.Sut.RefreshAsync();
        ctx.Directory.Setup(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ThrowsAsync(new InvalidOperationException("403 not running as its service account"));
        var running = 0;
        ctx.Exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => running = 1)
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, TestPin));
        ctx.Exit.Setup(e => e.StopAsync()).Callback(() => running = 0).Returns(Task.CompletedTask);

        // Act
        await ctx.Sut.RefreshAsync();

        // Assert
        Assert.True(ctx.Sut.State.TunnelStoppedUntilAttached);
        ctx.Exit.Verify(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        Assert.Equal(0, running);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task SupplyProfile_WhenTheLocalServiceAttachFails_StopsTheTunnelAndStaysOn()
    {
        // Arrange — this device's tunnel starts; local-service rejects enable.
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        directory.Setup(d => d.StoreAsync(conf, It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        directory.Setup(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ThrowsAsync(new IOException("local-service went away"));
        // Keep the follow-up self-test from replacing the status under test.
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => HangSelfTestAsync(ct));
        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), "http://192.0.2.10:8756", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, TestPin));
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            exit.Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            time: new ManualTimeProvider(),
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert
        Assert.True(sut.Enabled);
        Assert.StartsWith("VPN is on. This device could not join local-service", sut.Status, StringComparison.Ordinal);
        tunnel.Verify(t => t.StopAsync(), Times.AtLeastOnce);
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
    }

    [Fact]
    public async Task Refresh_WhenAWatcherThatCanSupplySeesTheExitDisappear_BecomesTheExitAndStaysOn()
    {
        // Arrange — this device (can supply) watches another device's exit,
        // then local-service reports the exit gone. Use VPN is per device.
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("tv-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Good Eel", "192.0.2.10:51820", "192.0.2.30", 40000, "their-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.StoreAsync(conf, It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        directory.Setup(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(Snapshot(enabled: true, token: "tunnel-token"));
        directory.Setup(d => d.MarkReadyAsync(true, "tunnel-token", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        carrier.Setup(c => c.Serves("192.0.2.30", 40000, It.IsAny<string>())).Returns(true);
        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), "http://192.0.2.10:8756", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, TestPin));
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        var profileStore = new InMemoryVpnProfileStore();
        await profileStore.SaveAsync(conf);
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            exit.Object,
            carrier.Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            profileStore,
            time: new ManualTimeProvider(),
            usePreferences: OnPrefs(),
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.RefreshAsync();
        Assert.True(sut.Enabled);
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.True(sut.Enabled);
        tunnel.Verify(t => t.StartAsync(conf, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        directory.Verify(d => d.StoreAsync(conf, It.IsAny<CancellationToken>(), false), Times.Once);
        Assert.IsType<TestOwnRoute.RefusingDialer>(transport.CurrentDialer);
    }

    [Fact]
    public async Task Enabled_EveryChangeIsLoggedAtWarningWithItsReason()
    {
        // Arrange
        var logger = new CapturingLogger();
        var ctx = await SupplyExitAsync(logger: logger);

        // Act
        await ctx.Sut.SetEnabledAsync(false);

        // Assert
        Assert.Contains(logger.Warnings, w => w.StartsWith("VPN switched on:", StringComparison.Ordinal));
        Assert.Contains(logger.Warnings, w => w.StartsWith("VPN switched off: turned off on this device", StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Protocol", "CLI-IND-01")]
    [InlineData(true, "10.1.2.3", 4000, null)]
    [InlineData(false, "10.1.2.3", 4000, "their-token")]
    public async Task Refresh_WhenTheOwnerSeesAnEnabledClaimThatIsNotLive_StopsItsTunnelAndWaits(
        bool exitReady,
        string? listenHost,
        int? listenPort,
        string? tunnelToken)
    {
        // Arrange — this device is the attached exit; local-service now shows
        // an enabled claim that is not this device's and is not a live exit
        // (not ready, or no listen address / token yet). The claim is not
        // this device's to hold, so its tunnel stops.
        var ctx = await SupplyExitAsync();
        ctx.Exit.Invocations.Clear();
        ctx.Tunnel.Invocations.Clear();
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, exitReady, "Blue Heron", "192.0.2.10:51820", listenHost, listenPort, tunnelToken, ExitCertSha256: tunnelToken is null ? null : TestPin));

        // Act
        await ctx.Sut.RefreshAsync();

        // Assert — Client#444: the claim is another device's now, so this tunnel stops and it waits, blocked.
        Assert.True(ctx.Sut.Enabled);
        Assert.Same(FailClosedDialer.Instance, ctx.Transport.CurrentDialer);
        Assert.False(ctx.Sut.State.IsOwner);
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.Once);
        ctx.Exit.Verify(e => e.StopAsync(), Times.Once);
        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-02")]
    public async Task Refresh_WhenAnotherDeviceHoldsALiveExitOnADifferentPort_StandsDownAndRoutesThroughIt()
    {
        // Arrange — another device runs the live exit now (ready, listen
        // address and token). One key, one session: this device must stop
        // its own tunnel and use that exit.
        var ctx = await SupplyExitAsync();
        ctx.Tunnel.Invocations.Clear();
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.20", 48800, "their-token", ExitCertSha256: TestPin));

        // Act
        await ctx.Sut.RefreshAsync();

        // Assert
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.Once);
        Assert.IsType<RemoteExitProxyDialer>(ctx.Transport.CurrentDialer);
        Assert.True(ctx.Sut.Enabled);
        ctx.Sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, ctx.Sut.ConnectionState);
        Assert.Equal("VPN is on. Using another device's exit: Red Kite.", ctx.Sut.Status);
        ctx.Carrier.Verify(
            c => c.StartAsync(
                It.Is<VpnCarrierRequest>(r => r.ListenHost == "192.0.2.20" && r.ListenPort == 48800 && r.TunnelToken == "their-token"),
                It.IsAny<CancellationToken>()),
            Times.Once);
        ctx.Sut.Dispose();
    }

    [Fact]
    public async Task Refresh_WhenTheOwnerIsDisplacedByALiveExitItCannotReach_StaysBlockedNeverDirect()
    {
        // Arrange
        var ctx = await SupplyExitAsync();
        ctx.Exit.Invocations.Clear();
        ctx.Tunnel.Invocations.Clear();
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        ctx.Carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("exit unreachable"));
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Red Kite", "192.0.2.12:51820", "10.1.2.3", 4000, "their-token", ExitCertSha256: TestPin));

        // Act
        await ctx.Sut.RefreshAsync();
        await ctx.Sut.RefreshAsync();

        // Assert — this device's tunnel is stopped (one key, one session) and
        // traffic stays blocked until the new exit can be reached.
        Assert.True(ctx.Sut.Enabled);
        Assert.Equal(VpnConnectionState.Reconnecting, ctx.Sut.ConnectionState);
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.Once);
        ctx.Exit.Verify(e => e.StopAsync(), Times.Once);
        Assert.IsType<FailClosedDialer>(ctx.Transport.CurrentDialer);
        await Assert.ThrowsAsync<IOException>(() => ctx.Transport.ConnectAsync("streams.example.com", 443, CancellationToken.None));
        ctx.Sut.Dispose();
    }



    [Fact]
    public async Task Refresh_WhenTheExitDeviceDirectoryBlips_KeepsTheTunnelDialer()
    {
        // Arrange
        var ctx = await SupplyExitAsync();
        var before = ctx.Transport.CurrentDialer;
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network unreachable"));

        // Act
        await ctx.Sut.RefreshAsync();

        // Assert — the exit's own tunnel keeps serving; only the status changes.
        Assert.IsType<TestOwnRoute.RefusingDialer>(ctx.Transport.CurrentDialer);
        Assert.Same(before, ctx.Transport.CurrentDialer);
        Assert.True(ctx.Sut.Enabled);
        Assert.Contains("(retrying)", ctx.Sut.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refresh_WhenTheExitSocketIsHealthy_DoesNotOpenItAgain()
    {
        // Arrange
        var ctx = await SupplyExitAsync();
        ctx.Carrier.Invocations.Clear();
        ctx.Directory.Invocations.Clear();
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(true);
        ctx.Carrier.Setup(c => c.Serves("192.0.2.20", 48732, It.IsAny<string>())).Returns(true);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, null));

        // Act
        await ctx.Sut.RefreshAsync();

        // Assert
        Assert.True(ctx.Sut.Enabled);
        ctx.Carrier.Verify(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        ctx.Directory.Verify(d => d.MarkReadyAsync(It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Refresh_WhenTheExitIsNotReady_ConnectsAgainBeforeReady()
    {
        // Arrange
        var ctx = await SupplyExitAsync();
        ctx.Carrier.Invocations.Clear();
        ctx.Directory.Invocations.Clear();
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, null));
        ctx.Directory.Setup(d => d.MarkReadyAsync(true, "tunnel-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Act
        await ctx.Sut.RefreshAsync();

        // Assert
        Assert.True(ctx.Sut.Enabled);
        ctx.Carrier.Verify(c => c.StartAsync(It.Is<VpnCarrierRequest>(r => r.TunnelToken == "tunnel-token"), It.IsAny<CancellationToken>()), Times.Once);
        ctx.Directory.Verify(d => d.MarkReadyAsync(true, "tunnel-token", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-02")]
    public async Task Refresh_WhenThisDeviceIsNotTheExit_OpensTheCarrierOnce()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        var starts = 0;
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => starts++)
            .Returns(Task.CompletedTask);
        carrier.SetupGet(c => c.IsConnected).Returns(() => starts > 0);
        carrier.Setup(c => c.Serves("192.0.2.20", 48732, It.IsAny<string>())).Returns(() => starts > 0);
        var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();
        await sut.RefreshAsync();

        // Assert
        Assert.Equal(1, starts);
        Assert.True(sut.Enabled);
        Assert.Equal("VPN is on. Using another device's exit: Blue Heron.", sut.Status);
    }

    [Fact]
    public async Task Refresh_WhenTheTunnelTokenIsMissing_AndOnIsSaved_StaysBlocked()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, null));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: OnPrefs(),
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();

        // Assert — the saved On is blocked, though this device never routed through the exit (Client#309).
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
        Assert.False(sut.Enabled);
        Assert.Equal("VPN exit is not available.", sut.Status);
        carrier.Verify(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Refresh_WhenTheExitStopsBeingReadyAfterAdoption_AndThisDeviceCannotTakeOver_SaysItIsWaitingForTheExit()
    {
        // Arrange
        var (sut, transport, directory, _) = NewAdoptedWatcher();
        await sut.RefreshAsync();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));

        // Act
        await sut.RefreshAsync();

        // Assert — plain progress wording, still blocked, never direct
        Assert.Equal("VPN is on. Waiting for the exit to be ready; traffic is blocked.", sut.Status);
        Assert.DoesNotContain("not ready yet", sut.Status, StringComparison.Ordinal);
        Assert.True(sut.Enabled);
        Assert.True(transport.IsActive);
        await Assert.ThrowsAsync<IOException>(() => transport.ConnectAsync("streams.example.com", 443, CancellationToken.None));
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-FC-01")]
    public async Task Refresh_WhenTheTokenDisappearsAfterAdoption_FailsClosed()
    {
        // Arrange
        var (sut, transport, directory, carrier) = NewAdoptedWatcher();
        await sut.RefreshAsync();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, null));

        // Act
        await sut.RefreshAsync();

        // Assert — the device routed through the exit, so it is blocked, not direct.
        Assert.True(transport.IsActive);
        Assert.True(sut.Enabled);
        Assert.Equal("VPN is on. Waiting for a tunnel token; traffic is blocked.", sut.Status);
        await Assert.ThrowsAsync<IOException>(() => transport.ConnectAsync("streams.example.com", 443, CancellationToken.None));
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-FC-01")]
    public async Task Refresh_AfterFailClosed_RestoresRouteOnNextCompleteSnapshot()
    {
        // Arrange
        var (sut, transport, directory, carrier) = NewAdoptedWatcher();
        await sut.RefreshAsync();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, null));
        await sut.RefreshAsync();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.IsType<RemoteExitProxyDialer>(transport.CurrentDialer);
        Assert.True(sut.Enabled);
        Assert.Equal("VPN is on. Using another device's exit: Blue Heron.", sut.Status);
        sut.Dispose();
    }

    [Fact]
    public async Task Refresh_WhenNeverAdoptedAndTheDirectoryThrows_StaysDirect()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network unreachable"));
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();

        // Assert — a never-adopted device is neither blocked nor marked on. With no saved
        // choice and no profile known, "Use VPN" is off, so the status is the plain off line.
        Assert.False(transport.IsActive);
        Assert.False(sut.Enabled);
        Assert.Equal("VPN is off.", sut.Status);
    }

    [Fact]
    public async Task Refresh_WhenNoChoiceWasMadeAndThereIsNoProfile_KeepsUseVpnOff()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        var prefs = new InMemoryVpnUsePreferencesStore();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();

        // Assert — a device on an account with no VPN profile is never routed through a VPN.
        Assert.False(sut.Enabled);
        Assert.Null(prefs.LoadUseVpn());
        directory.Verify(d => d.SetUseVpn(true), Times.Never);
    }

    [Fact]
    public async Task Refresh_WhenNoChoiceWasMadeAndTheProfileHasNoReadyExit_KeepsUseVpnOff()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        var prefs = new InMemoryVpnUsePreferencesStore();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, true, false, null, null, null, null, null));

        // Act
        await sut.RefreshAsync();

        // Assert — a profile that is stored but not known to work leaves the app direct.
        Assert.False(sut.Enabled);
        Assert.Null(prefs.LoadUseVpn());
        directory.Verify(d => d.SetUseVpn(true), Times.Never);
    }

    [Fact]
    public async Task Refresh_WhenNoChoiceWasMadeAndTheProfileHasAReadyExit_TurnsUseVpnOnWithoutSavingIt()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        var prefs = new InMemoryVpnUsePreferencesStore();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));

        // Act
        await sut.RefreshAsync();

        // Assert — on by default only while the exit is known to work; the default is not a saved choice.
        directory.Verify(d => d.SetUseVpn(true), Times.AtLeastOnce);
        Assert.Null(prefs.LoadUseVpn());
    }

    [Fact]
    public async Task Refresh_WhenTheExitIsLostAfterTheDefaultTurnedOn_GoesDirectWithoutSavingAChoice()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        var prefs = new InMemoryVpnUsePreferencesStore();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        var snapshot = new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin);
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => snapshot);
        await sut.RefreshAsync();
        snapshot = new VpnSnapshot(false, true, false, null, null, null, null, null);

        // Act
        await sut.RefreshAsync();

        // Assert — back to direct, and still no saved choice, so a returning exit turns it on again.
        Assert.False(sut.Enabled);
        Assert.Null(prefs.LoadUseVpn());
        directory.Verify(d => d.SetUseVpn(false), Times.AtLeastOnce);
    }

    [Fact]
    public async Task Refresh_WhenNoChoiceAndASupplierHasAProfileButNoLiveExit_StartsTheExitWithoutSavingIt()
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z"));
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, true, false, null, null, null, null, null));
        directory.Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n");
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var prefs = new InMemoryVpnUsePreferencesStore();

        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();

        // Assert — known to work because the start succeeded; the default is not a saved choice.
        Assert.True(sut.Enabled);
        Assert.Null(prefs.LoadUseVpn());
        tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Refresh_WhenNoChoiceAndTheSuppliersStartFails_GoesDirectAndRetriesLaterWithoutSaving()
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z"));
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, true, false, null, null, null, null, null));
        directory.Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n");
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("tunnel failed"));
        var prefs = new InMemoryVpnUsePreferencesStore();

        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();
        await sut.RefreshAsync();
        var startsBeforeThePause = StartCount(tunnel);
        time.Advance(VpnCoordinator.AutoStartRetry + TimeSpan.FromSeconds(1));
        await sut.RefreshAsync();

        // Assert — direct, nothing saved, not a tight loop, tried again after the pause.
        Assert.False(sut.Enabled);
        Assert.Null(prefs.LoadUseVpn());
        Assert.Equal(1, startsBeforeThePause);
        Assert.Equal(2, StartCount(tunnel));
    }

    [Fact]
    public async Task Refresh_WhenASavedOnStartFailed_KeepsTheReasonThroughTheRetryPause()
    {
        // Arrange
        var (sut, tunnel, _, _, _) = SupplierWithAStoredProfile(savedChoice: true);
        using var coordinator = sut;
        var reason = _fixture.Create<string>();
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(reason));
        await sut.RefreshAsync();

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.Equal(reason, sut.Status);
        Assert.Equal(1, StartCount(tunnel));
    }

    private static int StartCount(Mock<IVpnTunnelProgram> tunnel) =>
        tunnel.Invocations.Count(i => i.Method.Name == nameof(IVpnTunnelProgram.StartAsync));

    private (VpnCoordinator Sut, Mock<IVpnTunnelProgram> Tunnel, Mock<IVpnDirectory> Directory, InMemoryVpnUsePreferencesStore Prefs, FakeTimeProvider Time)
        SupplierWithAStoredProfile(bool? savedChoice = null)
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z"));
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, true, false, null, null, null, null, null));
        directory.Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n");
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var prefs = new InMemoryVpnUsePreferencesStore();
        if (savedChoice is { } choice)
        {
            prefs.SaveUseVpn(choice);
        }

        var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        return (sut, tunnel, directory, prefs, time);
    }

    [Fact]
    public async Task Refresh_WhenNoChoiceAndTheStartSucceedsButTrafficNeverVerifies_GoesDirectAndRetriesAfterThePause()
    {
        // Arrange
        var (sut, tunnel, _, prefs, time) = SupplierWithAStoredProfile();
        using var coordinator = sut;

        // Act
        await sut.RefreshAsync();
        var enabledAfterStart = sut.Enabled;
        time.Advance(VpnCoordinator.StageMonitorBudget + TimeSpan.FromSeconds(1));
        await sut.RefreshAsync();
        var enabledAfterTheBudget = sut.Enabled;
        var startsBeforeThePause = StartCount(tunnel);
        time.Advance(VpnCoordinator.AutoStartRetry + TimeSpan.FromSeconds(1));
        await sut.RefreshAsync();

        // Assert — a stored but dead profile is direct, nothing is saved, and it is tried again later.
        Assert.True(enabledAfterStart);
        Assert.False(enabledAfterTheBudget);
        Assert.Null(prefs.LoadUseVpn());
        Assert.Equal(1, startsBeforeThePause);
        Assert.Equal(2, StartCount(tunnel));
    }

    [Fact]
    public async Task Refresh_WhenNoChoiceAndTheStartedTunnelVerifiesTraffic_StaysOnPastTheGraceWindow()
    {
        // Arrange
        var (sut, tunnel, _, prefs, time) = SupplierWithAStoredProfile();
        using var coordinator = sut;
        await sut.RefreshAsync();

        // Act
        sut.MarkRouteVerified();
        time.Advance(VpnCoordinator.StageMonitorBudget + TimeSpan.FromSeconds(1));
        await sut.RefreshAsync();

        // Assert
        Assert.True(sut.Enabled);
        Assert.Null(prefs.LoadUseVpn());
        Assert.Equal(1, StartCount(tunnel));
    }

    [Fact]
    public async Task Refresh_WhenNoChoiceAndTheGraceWindowHasNotPassed_StaysOnWhileTrafficIsStillBeingVerified()
    {
        // Arrange
        var (sut, tunnel, _, _, time) = SupplierWithAStoredProfile();
        using var coordinator = sut;
        await sut.RefreshAsync();

        // Act
        time.Advance(VpnCoordinator.StageMonitorBudget - TimeSpan.FromSeconds(5));
        await sut.RefreshAsync();

        // Assert
        Assert.True(sut.Enabled);
        Assert.Equal(1, StartCount(tunnel));
    }

    [Fact]
    public async Task Refresh_WhenTheUserSavedOnAndTrafficNeverVerifies_StaysOnFailingClosed()
    {
        // Arrange
        var (sut, _, _, prefs, time) = SupplierWithAStoredProfile();
        using var coordinator = sut;
        await sut.SetEnabledAsync(true);

        // Act
        time.Advance(VpnCoordinator.StageMonitorBudget + TimeSpan.FromSeconds(1));
        await sut.RefreshAsync();

        // Assert — an explicit On is never turned back to direct by the automatic default.
        Assert.True(sut.Enabled);
        Assert.True(prefs.LoadUseVpn());
    }

    [Fact]
    public async Task Refresh_WhenTheUserSavedOffOnASupplierWithALiveExit_StaysDirect()
    {
        // Arrange
        var (sut, tunnel, directory, prefs, _) = SupplierWithAStoredProfile(savedChoice: false);
        using var coordinator = sut;
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));

        // Act
        await sut.RefreshAsync();

        // Assert — the saved choice wins over the live exit.
        Assert.False(sut.Enabled);
        Assert.False(prefs.LoadUseVpn());
        Assert.Equal(0, StartCount(tunnel));
        directory.Verify(d => d.SetUseVpn(true), Times.Never);
    }

    [Fact]
    public async Task Refresh_WhenTheUserSavedOnOnASupplierWithALiveExit_UsesItWithoutStartingItsOwn()
    {
        // Arrange
        var (sut, tunnel, directory, prefs, _) = SupplierWithAStoredProfile(savedChoice: true);
        using var coordinator = sut;
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.True(prefs.LoadUseVpn());
        Assert.Equal(0, StartCount(tunnel));
    }

    [Fact]
    public void Constructor_WhenNoChoiceWasSaved_DoesNotClaimTheVpnBeforeTheFirstSnapshot()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();

        // Act
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: new InMemoryVpnUsePreferencesStore(),
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Assert — default ON needs a profile known to work, so nothing is claimed until a snapshot says so.
        directory.Verify(d => d.SetUseVpn(false), Times.Once);
        directory.Verify(d => d.SetUseVpn(true), Times.Never);
    }

    [Fact]
    public void Constructor_WhenOnWasSaved_StaysFailClosedFromTheStart()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        var prefs = new InMemoryVpnUsePreferencesStore();
        prefs.SaveUseVpn(true);

        // Act
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Assert
        directory.Verify(d => d.SetUseVpn(true), Times.Once);
        directory.Verify(d => d.SetUseVpn(false), Times.Never);
    }

    [Fact]
    public async Task Refresh_WhenNoChoiceOnAWindowsStyleHeadWithAProfileAndNoExit_StartsTheTunnelWithoutSavingIt()
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z"));
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, true, false, null, null, null, null, null));
        directory.Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n");
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var prefs = new InMemoryVpnUsePreferencesStore();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(canSupply: true, canPromptForProfile: true, keepsKeyWhileFocused: false),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();

        // Assert — a head that can supply starts the tunnel itself; nothing is saved.
        Assert.True(sut.Enabled);
        Assert.Null(prefs.LoadUseVpn());
        tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetForeground_True_AfterTheDefaultStartedTheExit_ReestablishesItWithoutATap()
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z"));
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, true, false, null, null, null, null, null));
        directory.Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n");
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var prefs = new InMemoryVpnUsePreferencesStore();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(canSupply: true, canPromptForProfile: false, keepsKeyWhileFocused: true),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();
        await sut.SetForegroundAsync(false);
        await sut.SetForegroundAsync(true);

        // Assert — Use VPN stayed on through the pause and the tunnel is back, still with no saved choice.
        Assert.True(sut.Enabled);
        Assert.Null(prefs.LoadUseVpn());
        tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Refresh_WhenNoChoiceAndADeviceCannotSupply_StaysOffWithAProfileButNoLiveExit()
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z"));
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, true, false, null, null, null, null, null));
        directory.Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n");
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var prefs = new InMemoryVpnUsePreferencesStore();

        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.False(sut.Enabled);
        Assert.Null(prefs.LoadUseVpn());
        tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Refresh_WhenTheUserChoseOffOnASupplier_NeverAutoStartsTheExit()
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z"));
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, true, false, null, null, null, null, null));
        directory.Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n");
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var prefs = new InMemoryVpnUsePreferencesStore();
        prefs.SaveUseVpn(false);
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.False(sut.Enabled);
        tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Refresh_WhenTheUserChoseOff_StaysOffEvenThoughAProfileExists()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, true, false, null, null, null, null, null));
        var prefs = new InMemoryVpnUsePreferencesStore();
        prefs.SaveUseVpn(false);
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.False(sut.Enabled);
        directory.Verify(d => d.SetUseVpn(true), Times.Never);
        Assert.False(prefs.LoadUseVpn());
    }

    [Fact]
    [Trait("Protocol", "CLI-OFF-02")]
    public async Task Refresh_WhenAWatchingClientTurnsOff_MovesTheSwitch()
    {
        // Arrange
        var enabled = true;
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => enabled
                ? new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin)
                : Snapshot(enabled: false, token: null));
        var starts = 0;
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => starts++)
            .Returns(Task.CompletedTask);
        carrier.SetupGet(c => c.IsConnected).Returns(() => starts > 0);
        carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>())).Returns(() => starts > 0);
        var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: OnPrefs(),
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();
        enabled = false;
        await sut.RefreshAsync();

        // Assert
        Assert.False(sut.Enabled);
        // Saved On: it must not say "VPN is off" while play calls still ask for VPN.
        Assert.Equal("A profile is stored but no device is supplying the exit.", sut.Status);
    }

    [Fact]
    public async Task Refresh_WhenVpnIsOff_AndNoProfileIsStored_SaysJustOff()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.False(sut.Enabled);
        Assert.Equal("VPN is off.", sut.Status);
    }

    [Fact]
    public void Dispose_StopsTheTunnelAndTheExit()
    {
        // Arrange
        var exit = _fixture.GetMock<IVpnExitHost>();
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        var sut = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            exit.Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        sut.Dispose();

        // Assert
        tunnel.Verify(t => t.StopAsync(), Times.Once);
        exit.Verify(e => e.StopAsync(), Times.Once);
    }

    [Fact]
    public async Task SetEnabled_WhenThisDeviceCannotSupply_ProbesTheDirectory()
    {
        // Arrange
        var (sut, transport, directory, carrier) = NewAdoptedWatcher();

        // Act
        await sut.SetEnabledAsync(true);

        // Assert — adopts the exit another device runs; never supplies.
        Assert.True(sut.Enabled);
        Assert.True(transport.IsActive);
        Assert.IsType<RemoteExitProxyDialer>(transport.CurrentDialer);
        directory.Verify(d => d.GetAsync(It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        carrier.Verify(c => c.StartAsync(It.Is<VpnCarrierRequest>(r => r.TunnelToken == "tunnel-token"), It.IsAny<CancellationToken>()), Times.Once);
        directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        sut.Dispose();
    }

    [Fact]
    public async Task SetEnabled_WhenThisDeviceCannotSupply_AndNoProfileExists_ReportsNoProfileAvailable()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        var changed = 0;
        sut.Changed += () => changed++;

        // Act
        await sut.SetEnabledAsync(true);

        // Assert — Changed is raised even though Enabled stayed false. The switch
        // stays on and traffic is blocked (Client#309).
        Assert.False(sut.Enabled);
        Assert.True(sut.WantsVpn);
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
        Assert.Equal("No WireGuard profile available from the local-service.", sut.Status);
        Assert.True(changed > 0);
    }

    [Fact]
    public async Task SetEnabled_WhenThisDeviceCannotSupply_AndNothingChanges_StillRaisesChanged()
    {
        // Arrange — the same outcome twice: the second probe moves neither
        // Enabled nor Status, yet the switch must still be told.
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SetEnabledAsync(true);
        var changed = 0;
        sut.Changed += () => changed++;

        // Act
        await sut.SetEnabledAsync(true);

        // Assert
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task SetEnabled_WhenThisDeviceCannotSupply_AndAProfileIsStored_SaysNoDeviceIsSupplying()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, true, false, null, null, null, null, null));
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SetEnabledAsync(true);

        // Assert
        Assert.False(sut.Enabled);
        Assert.Equal("A profile is stored but no device is supplying the exit.", sut.Status);
    }

    [Fact]
    public async Task SetEnabled_WhenThisDeviceCannotSupply_AndTheDirectoryErrors_ShowsTheDirectoryMessage()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found.")));
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SetEnabledAsync(true);

        // Assert
        Assert.False(sut.Enabled);
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
        Assert.Equal("local-service was not found.", sut.Status);
    }

    [Fact]
    public async Task SupplyProfile_WhenThisDeviceCannotSupply_StillRefuses()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync("[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n");

        // Assert
        Assert.False(sut.Enabled);
        Assert.Equal("This device cannot supply a WireGuard profile.", sut.Status);
        tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Protocol", "CLI-OFF-02")]
    public async Task SetEnabled_WhenAWatcherTurnsOff_DoesNotDisableTheSharedExit()
    {
        // Arrange — per-Client semantics: a watcher detaches only itself; the
        // shared exit stays up for every other device.
        var (sut, transport, directory, carrier) = NewAdoptedWatcher();
        await sut.RefreshAsync();
        Assert.True(transport.IsActive);

        // Act
        await sut.SetEnabledAsync(false);

        // Assert
        directory.Verify(d => d.DisableAsync(It.IsAny<CancellationToken>()), Times.Never);
        Assert.False(transport.IsActive);
        Assert.False(sut.Enabled);
        Assert.Equal("VPN is off.", sut.Status);
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-OFF-02")]
    [Trait("Protocol", "CLI-ST-05")]
    public async Task SetEnabled_WhenAWatcherTurnsOff_PersistsTheOptOut()
    {
        // Arrange
        var prefs = new InMemoryVpnUsePreferencesStore();
        var (sut, _, _, _) = NewAdoptedWatcher(prefs);
        await sut.RefreshAsync();

        // Act
        await sut.SetEnabledAsync(false);

        // Assert
        Assert.False(prefs.LoadUseVpn());
        sut.Dispose();
    }

    [Fact]
    public async Task Refresh_AfterOptOut_DoesNotReAdoptWhileTheExitIsUp()
    {
        // Arrange — the watcher opted out, but the exit is still advertising a
        // complete enabled snapshot. Multiple polls must not re-adopt it.
        var (sut, transport, directory, carrier) = NewAdoptedWatcher();
        await sut.RefreshAsync();
        await sut.SetEnabledAsync(false);
        directory.Invocations.Clear();
        carrier.Invocations.Clear();

        // Act
        await sut.RefreshAsync();
        await sut.RefreshAsync();
        await sut.RefreshAsync();

        // Assert
        Assert.False(sut.Enabled);
        Assert.False(transport.IsActive);
        Assert.Equal("VPN is off. A profile is available to use.", sut.Status);
        directory.Verify(d => d.GetAsync(It.IsAny<CancellationToken>()), Times.Exactly(3));
        carrier.Verify(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        sut.Dispose();
    }

    [Fact]
    public async Task SetEnabled_True_WithSupplierAndStoredProfile_ReAdoptsLiveExitInsteadOfTakingOver()
    {
        // Arrange — a device that can supply (and already has its own stored
        // profile) adopted another device's live exit, turned VPN off, then
        // turned VPN back on. It must re-adopt rather than take over the exit.
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";
        var profileStore = new InMemoryVpnProfileStore();
        await profileStore.SaveAsync(conf);
        var prefs = new InMemoryVpnUsePreferencesStore();
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("pc-2");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        var opened = 0;
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => opened++)
            .Returns(Task.CompletedTask);
        carrier.SetupGet(c => c.IsConnected).Returns(() => opened > 0);
        carrier.Setup(c => c.Serves("192.0.2.20", 48732, It.IsAny<string>())).Returns(() => opened > 0);
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            profileStore,
            usePreferences: prefs,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        await sut.RefreshAsync();
        await sut.SetEnabledAsync(false);
        directory.Invocations.Clear();
        tunnel.Invocations.Clear();

        // Act
        await sut.SetEnabledAsync(true);

        // Assert — re-adopted the other device's exit; never supplied or took over.
        Assert.True(sut.Enabled);
        Assert.Equal("VPN is on. Using another device's exit: Blue Heron.", sut.Status);
        Assert.IsType<RemoteExitProxyDialer>(transport.CurrentDialer);
        directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SetEnabled_True_AfterOptOut_ReAdoptsAndClearsIt()
    {
        // Arrange
        var prefs = new InMemoryVpnUsePreferencesStore();
        var (sut, transport, _, _) = NewAdoptedWatcher(prefs);
        await sut.RefreshAsync();
        await sut.SetEnabledAsync(false);
        Assert.False(prefs.LoadUseVpn());

        // Act
        await sut.SetEnabledAsync(true);

        // Assert — explicit ON re-adopts the still-live exit and clears the opt-out.
        Assert.True(sut.Enabled);
        Assert.True(transport.IsActive);
        Assert.Equal("VPN is on. Using another device's exit: Blue Heron.", sut.Status);
        Assert.True(prefs.LoadUseVpn());
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-OFF-02")]
    [Trait("Protocol", "CLI-ST-05")]
    public async Task Refresh_WhenTheDevicePersistedOptOut_StaysOffAcrossRestart()
    {
        // Arrange — new process, remembered "off".
        var prefs = new InMemoryVpnUsePreferencesStore();
        prefs.SaveUseVpn(false);
        var (sut, transport, _, carrier) = NewAdoptedWatcher(prefs);

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.False(sut.Enabled);
        Assert.False(transport.IsActive);
        Assert.Equal("VPN is off. A profile is available to use.", sut.Status);
        carrier.Verify(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-OFF-02")]
    public async Task SetEnabled_WhenTheExitOwnerTurnsOff_DisablesTheSharedExit()
    {
        // Arrange
        var ctx = await SupplyExitAsync();
        ctx.Directory.Invocations.Clear();

        // Act
        await ctx.Sut.SetEnabledAsync(false);

        // Assert — only the owner stops the shared exit, proving the claim with its token.
        ctx.Directory.Verify(d => d.DisableOwnClaimAsync(It.Is<string>(s => !string.IsNullOrEmpty(s)), It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(ctx.Sut.Enabled);
        Assert.Equal("VPN is off.", ctx.Sut.Status);
        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-OFF-02")]
    public async Task Disable_WhenTheServerDisableIsSlow_PublishesOffFirst()
    {
        // Arrange — the DoH row reads Enabled via Changed; it must flip before
        // the slow local-service disable above completes.
        var ctx = await SupplyExitAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.Directory.Setup(d => d.DisableOwnClaimAsync(It.Is<string>(s => !string.IsNullOrEmpty(s)), It.IsAny<CancellationToken>()))
            .Returns(() => gate.Task);

        // Act — start (do not await) the off: capture the held state, then finish.
        var task = ctx.Sut.SetEnabledAsync(false);
        var enabledWhileHeld = ctx.Sut.Enabled;
        var statusWhileHeld = ctx.Sut.Status;
        var completedWhileHeld = task.IsCompleted;
        gate.SetResult();
        await task;

        // Assert
        Assert.False(enabledWhileHeld);
        Assert.Equal("VPN is off.", statusWhileHeld);
        Assert.False(completedWhileHeld);
        ctx.Directory.Verify(d => d.DisableOwnClaimAsync(It.Is<string>(s => !string.IsNullOrEmpty(s)), It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(ctx.Sut.Enabled);
        ctx.Sut.Dispose();
    }

    [Fact]
    public void WireProxyConfig_AppendsALoopbackHttpProxy()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\nDNS = 100.64.0.0\n";

        // Act
        var ini = WireProxyConfig.Build(conf, 25345);

        // Assert
        Assert.Contains("BindAddress = 127.0.0.1:25345", ini, StringComparison.Ordinal);
        Assert.Contains("DNS = 100.64.0.0", ini, StringComparison.Ordinal);
        Assert.Contains(secret, ini, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WireProxyHost_WhenTheProgramIsMissing_DoesNotEchoTheProfile()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var sut = new WireProxyHost(Path.Combine(Path.GetTempPath(), "missing-wireproxy-" + Guid.NewGuid().ToString("N")));

        // Act
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.StartAsync(conf, 25345, CancellationToken.None));

        // Assert
        Assert.Equal("The WireGuard tunnel program was not found.", error.Message);
        Assert.DoesNotContain(secret, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WireProxyHost_BuildArguments_PassesTheConfigAndKeepsHandshakeLogging()
    {
        // Arrange
        var configPath = Path.Combine(Path.GetTempPath(), "wireproxy.conf");

        // Act
        var args = WireProxyHost.BuildArguments(configPath);

        // Assert
        Assert.Equal(["-c", configPath], args);
    }

    [Theory]
    [Trait("Protocol", "CLI-ST-01")]
    [InlineData("DEBUG: 2026/12/06 18:30:01 peer(Ab12…Cd34) - Sending handshake initiation", VpnPhase.HandshakeInitiated)]
    [InlineData("DEBUG: 2026/12/06 18:30:01 peer(Ab12…Cd34) - Received handshake response", VpnPhase.HandshakeComplete)]
    [InlineData("DEBUG: 2026/12/06 18:30:01 peer(Ab12…Cd34) - Sending keepalive packet", null)]
    [InlineData(null, null)]
    public void WireProxyHost_ReadStage_MapsWireGuardLogLinesToStages(string? line, VpnPhase? expected)
    {
        // Arrange
        // Act
        var stage = WireProxyHost.ReadStage(line);

        // Assert
        Assert.Equal(expected, stage);
    }

    [Fact]
    [Trait("Protocol", "CLI-OFF-02")]
    public async Task SetEnabled_WhenTheExitOwnerTurnsOff_StopsFailingPlayClosedForThisDevice()
    {
        // Arrange — Jon, 6 Dec 2026: VPN off on the TV left LocalService in VPN mode,
        // so every play call came back "vpn exit is offline" in about 3 seconds.
        var ctx = await SupplyExitAsync();
        ctx.Directory.Invocations.Clear();

        // Act
        await ctx.Sut.SetEnabledAsync(false);

        // Assert — the claim is released with its token, and play calls carry the VPN-off flag.
        ctx.Directory.Verify(d => d.DisableOwnClaimAsync(It.Is<string>(s => !string.IsNullOrEmpty(s)), It.IsAny<CancellationToken>()), Times.Once);
        ctx.Directory.Verify(d => d.SetUseVpn(false), Times.AtLeastOnce);
        ctx.Sut.Dispose();
    }

    [Fact]
    public async Task PhaseStatus_ForTheExitOwner_IsVerifyingTrafficUntilADialGetsThrough()
    {
        // Arrange
        var ctx = await SupplyExitAsync();
        ctx.Sut.OnTunnelStageReached(VpnPhase.HandshakeInitiated);
        var initiated = ctx.Sut.PhaseStatus;
        ctx.Sut.OnTunnelStageReached(VpnPhase.HandshakeComplete);
        var before = ctx.Sut.PhaseStatus;

        // Act
        ctx.Sut.MarkRouteVerified();

        // Assert
        Assert.Equal(VpnPhase.HandshakeInitiated, initiated.Phase);
        Assert.Equal(VpnPhase.VerifyingTraffic, before.Phase);
        Assert.Equal(VpnConnectionState.Connected, ctx.Sut.ConnectionState);
        Assert.Equal(VpnPhase.Connected, ctx.Sut.PhaseStatus.Phase);
        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-02")]
    public async Task ExitWhoseCarrierIsDown_IsNeverConnected_EvenWithItsOwnTunnelVerified()
    {
        // Arrange — Jon, 6 Dec 2026 (TV 296): the chip said connected while LocalService could
        // not relay through this device. Connected = tunnel verified AND carrier up.
        var ctx = await SupplyExitAsync();
        ctx.Sut.OnTunnelStageReached(VpnPhase.HandshakeComplete);
        ctx.Sut.MarkRouteVerified();
        var withCarrier = ctx.Sut.ConnectionState;

        // Act
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        var carrierDown = ctx.Sut.ConnectionState;
        var phaseDown = ctx.Sut.PhaseStatus.Phase;
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(true);
        var carrierBack = ctx.Sut.ConnectionState;

        // Assert
        Assert.Equal(VpnConnectionState.Connected, withCarrier);
        Assert.Equal(VpnConnectionState.Reconnecting, carrierDown);
        Assert.NotEqual(VpnPhase.Connected, phaseDown);
        Assert.Equal(VpnConnectionState.Connected, carrierBack);
        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-01")]
    public async Task TunnelStats_DriveEveryStageInOrder_AndConnectedOnlyAfterTrafficIsVerified()
    {
        // Arrange — Jon, 6 Dec 2026 (build 295): the chip went from "bringing tunnel up" straight
        // to connected. Stages now come from WireGuard's own stats (tx bytes, latest handshake).
        var ctx = await SupplyExitAsync();
        var phases = new List<VpnPhase>();
        ctx.Sut.Changed += () =>
        {
            lock (phases)
            {
                var phase = ctx.Sut.PhaseStatus.Phase;
                if (phases.Count == 0 || phases[^1] != phase)
                {
                    phases.Add(phase);
                }
            }
        };
        ctx.Sut.OnTunnelStageReached(VpnPhase.BringingTunnelUp);

        // Act
        ctx.Sut.ApplyTunnelStats(new WireGuardTunnelStats(0, 148, 0));   // initiation sent
        var beforeHandshake = ctx.Sut.ConnectionState;
        ctx.Sut.ApplyTunnelStats(new WireGuardTunnelStats(1_765_000_000, 148, 92)); // response received
        var beforeTraffic = ctx.Sut.ConnectionState;
        ctx.Sut.MarkRouteVerified();                                      // a TCP connect got through

        // Assert
        lock (phases)
        {
            var from = phases.IndexOf(VpnPhase.HandshakeInitiated);
            Assert.True(from >= 0, string.Join(",", phases));
            Assert.Equal(
                [VpnPhase.HandshakeInitiated, VpnPhase.HandshakeComplete, VpnPhase.VerifyingTraffic, VpnPhase.Connected],
                phases.Skip(from));
        }

        Assert.NotEqual(VpnConnectionState.Connected, beforeHandshake);
        Assert.NotEqual(VpnConnectionState.Connected, beforeTraffic);
        Assert.Equal(VpnConnectionState.Connected, ctx.Sut.ConnectionState);
        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-UI-01")]
    public async Task EachStageTransition_IsLoggedOnceAtInfo_InOrder_WithoutTheProviderName()
    {
        // Arrange
        var logger = new CapturingLogger();
        var ctx = await SupplyExitAsync(logger: logger);
        lock (logger.All)
        {
            logger.All.Clear();
        }

        // Act
        ctx.Sut.ApplyTunnelStats(new WireGuardTunnelStats(0, 148, 0));
        ctx.Sut.ApplyTunnelStats(new WireGuardTunnelStats(0, 296, 0));   // same stage again: no new line
        ctx.Sut.ApplyTunnelStats(new WireGuardTunnelStats(1_765_000_000, 296, 92));
        ctx.Sut.MarkRouteVerified();

        // Assert
        List<string> stages;
        lock (logger.All)
        {
            stages = logger.All.Where(l => l.StartsWith("VPN stage:", StringComparison.Ordinal)).ToList();
            Assert.All(logger.All, l => Assert.DoesNotContain("mullvad", l, StringComparison.OrdinalIgnoreCase));
        }

        Assert.Equal(
            [
                "VPN stage: handshake-initiated (this device)",
                "VPN stage: handshake-complete (this device)",
                "VPN stage: verifying-traffic (this device)",
                "VPN stage: connected (this device)",
            ],
            stages);
        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-01")]
    public async Task StageMonitor_ReadsTheTunnelsRealStats_AndMovesTheStage()
    {
        // Arrange — the monitor polls the tunnel program's stats while the tunnel comes up.
        var ctx = await SupplyExitAsync();
        var reads = new Queue<WireGuardTunnelStats?>(
        [
            new WireGuardTunnelStats(0, 0, 0),
            new WireGuardTunnelStats(0, 148, 0),
            new WireGuardTunnelStats(1_765_000_000, 148, 92),
        ]);
        ctx.Tunnel.Setup(t => t.ReadStatsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => reads.Count > 1 ? reads.Dequeue() : reads.Peek());
        using var stop = new CancellationTokenSource();

        // Act
        var monitor = ctx.Sut.MonitorTunnelStagesAsync(stop.Token);
        await WaitForAsync(() => ctx.Sut.PhaseStatus.Phase == VpnPhase.VerifyingTraffic, DefaultCap);
        await stop.CancelAsync();
        await monitor;

        // Assert
        Assert.Equal(VpnPhase.VerifyingTraffic, ctx.Sut.PhaseStatus.Phase);
        ctx.Sut.Dispose();
    }

    [Fact]
    public void WireGuardTunnelStats_Parse_ReadsHandshakeAndBytes_FromTheIpcText()
    {
        // Arrange — wireproxy /metrics: WireGuard IPC "get", keys redacted.
        const string ipc = "private_key=REDACTED\nlisten_port=51820\npublic_key=abcd\nendpoint=192.0.2.10:51820\n"
            + "last_handshake_time_sec=1765049000\nlast_handshake_time_nsec=5\ntx_bytes=1480\nrx_bytes=920\n";

        // Act
        var stats = WireGuardTunnelStats.Parse(ipc);

        // Assert
        Assert.Equal(new WireGuardTunnelStats(1765049000, 1480, 920), stats);
        Assert.True(stats!.Value.HasHandshake);
        Assert.Null(WireGuardTunnelStats.Parse("private_key=REDACTED\nlisten_port=1\n"));
        Assert.False(WireGuardTunnelStats.Parse("public_key=x\nlast_handshake_time_sec=0\ntx_bytes=148\n")!.Value.HasHandshake);
    }

    [Fact]
    public async Task WireProxyHost_ReadMetrics_ReadsTheBodyOverALoopbackSocket()
    {
        // Arrange — a stand-in for wireproxy's health endpoint.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var buffer = new byte[1024];
            _ = await stream.ReadAsync(buffer);
            var body = "public_key=abcd\nlast_handshake_time_sec=1765049000\ntx_bytes=10\nrx_bytes=20\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.0 200 OK\r\nContent-Type: text/plain\r\n\r\n" + body));
        });

        // Act
        var text = await WireProxyHost.ReadMetricsAsync(port, CancellationToken.None);
        await serve;

        // Assert
        Assert.Equal(new WireGuardTunnelStats(1765049000, 10, 20), WireGuardTunnelStats.Parse(text));
    }

    [Fact]
    public void WireProxyHost_BuildArguments_WithAnInfoPort_ExposesStatsOnLoopbackOnly()
    {
        // Arrange
        // Act
        var args = WireProxyHost.BuildArguments("/tmp/w.conf", 41234);

        // Assert
        Assert.Equal(["-c", "/tmp/w.conf", "-i", "127.0.0.1:41234"], args);
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-03")]
    public async Task ExitOwner_ReportsEachNewWireGuardStageToLocalServiceWithItsToken()
    {
        // Arrange — shared stage model: the exit device tells LocalService its stage so
        // every other device can show it.
        var ctx = await SupplyExitAsync();
        var reported = new List<VpnPhaseStatus>();
        string? reportedToken = null;
        ctx.Directory.Setup(d => d.ReportExitStageAsync(It.IsAny<string>(), It.IsAny<VpnPhaseStatus>(), It.IsAny<CancellationToken>()))
            .Callback((string token, VpnPhaseStatus status, CancellationToken _) =>
            {
                lock (reported)
                {
                    reportedToken = token;
                    reported.Add(status);
                }
            })
            .Returns(Task.CompletedTask);

        // Act
        ctx.Sut.OnTunnelStageReached(VpnPhase.HandshakeInitiated);
        await WaitForAsync(() => { lock (reported) return reported.Any(r => r.Phase == VpnPhase.HandshakeInitiated); }, DefaultCap);
        ctx.Sut.MarkRouteVerified();
        await WaitForAsync(() => { lock (reported) return reported.Any(r => r.Phase == VpnPhase.Connected); }, DefaultCap);

        // Assert
        lock (reported)
        {
            Assert.False(string.IsNullOrEmpty(reportedToken));
            Assert.Contains(reported, r => r.Phase == VpnPhase.HandshakeInitiated);
            Assert.Contains(reported, r => r.Phase == VpnPhase.Connected);
            Assert.All(reported, r => Assert.Null(r.ExitDevice));
        }

        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-03")]
    public async Task Watcher_ShowsTheRemoteExitsStageAndName_AndIsConnectedOnlyOnceItsOwnRouteIsProven()
    {
        // Arrange — this device (e.g. Windows) plays through another device's exit (the TV).
        var stage = "handshake-complete";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("windows-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new VpnSnapshot(
                true, true, true, "Good Eel", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token",
                ExitCertSha256: TestPin,
                ExitStage: new VpnExitStageSnapshot(stage)));
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();
        var stateBefore = sut.ConnectionState;
        var phaseBefore = sut.PhaseStatus;
        stage = "connected";
        await sut.RefreshAsync();
        var phaseRemoteConnected = sut.PhaseStatus;
        var stateRemoteConnected = sut.ConnectionState;
        sut.MarkRouteVerified();

        // Assert
        Assert.NotEqual(VpnConnectionState.Connected, stateBefore);
        Assert.Equal(VpnPhase.HandshakeComplete, phaseBefore.Phase);
        Assert.Equal("Good Eel", phaseBefore.ExitDevice);
        // The exit says connected, but this device has not proven its own route yet.
        Assert.NotEqual(VpnConnectionState.Connected, stateRemoteConnected);
        Assert.Equal(VpnPhase.VerifyingTraffic, phaseRemoteConnected.Phase);
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        Assert.Equal(VpnPhase.Connected, sut.PhaseStatus.Phase);
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-03")]
    public async Task Watcher_WhenTheExitReportsAFailure_ShowsWhereItFailedAndNeverConnected()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("windows-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(
                true, true, true, "Good Eel", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token",
                ExitCertSha256: TestPin,
                ExitStage: new VpnExitStageSnapshot("failed", "handshake-initiated", "no handshake reply")));
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.NotEqual(VpnConnectionState.Connected, sut.ConnectionState);
        Assert.Equal(new VpnPhaseStatus(VpnPhase.Failed, VpnPhase.HandshakeInitiated, "no handshake reply", "Good Eel"), sut.PhaseStatus);
    }

    [Theory]
    [Trait("Protocol", "CLI-ST-01")]
    [InlineData(VpnPhase.Off, "off")]
    [InlineData(VpnPhase.LoadingConfig, "config")]
    [InlineData(VpnPhase.BringingTunnelUp, "tunnel-up")]
    [InlineData(VpnPhase.HandshakeInitiated, "handshake-initiated")]
    [InlineData(VpnPhase.HandshakeComplete, "handshake-complete")]
    [InlineData(VpnPhase.VerifyingTraffic, "verifying-traffic")]
    [InlineData(VpnPhase.Connected, "connected")]
    [InlineData(VpnPhase.Failed, "failed")]
    public void VpnStageWire_RoundTripsEveryStage(VpnPhase phase, string wire)
    {
        // Arrange
        // Act
        var toWire = VpnStageWire.ToWire(phase);
        var parsed = VpnStageWire.Parse(wire);
        var unknown = VpnStageWire.Parse("mullvad-connected");

        // Assert
        Assert.Equal(wire, toWire);
        Assert.Equal(phase, parsed);
        Assert.Null(unknown);
    }

    [Fact]
    public void RelayFrames_RoundTripAPayload()
    {
        // Arrange
        var payload = Encoding.UTF8.GetBytes("playlist");

        // Act
        var frame = VpnRelayFrames.EncodeData(7, payload);
        var decoded = VpnRelayFrames.TryDecodeData(frame, out var streamId, out var body);

        // Assert
        Assert.True(decoded);
        Assert.Equal(7, streamId);
        Assert.Equal(payload, body);
    }

    [Fact]
    public async Task ExitProxy_RejectsABadToken_AndRelaysAnAuthorizedConnect()
    {
        // Arrange
        var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        var dialer = new OriginDialer(((IPEndPoint)origin.LocalEndpoint).Port);
        await using var proxy = VpnExitProxy.Start(IPAddress.Loopback, 0, "tunnel-token", dialer);
        var endpoint = (IPEndPoint)proxy.LocalEndpoint;

        // Act
        var denied = await ConnectAsync(endpoint, "nope", "cdn.example", 443, proxy.CertSha256);
        var allowed = await ConnectAsync(endpoint, "tunnel-token", "cdn.example", 443, proxy.CertSha256);
        using var client = allowed.Client;
        await allowed.Stream.WriteAsync(Encoding.ASCII.GetBytes("GET /live HTTP/1.1\r\n\r\n"));
        using var accepted = await origin.AcceptTcpClientAsync();
        var buffer = new byte[32];
        var read = await accepted.GetStream().ReadAsync(buffer);

        // Assert
        Assert.StartsWith("HTTP/1.1 407", denied.Text, StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 200", allowed.Text, StringComparison.Ordinal);
        Assert.Equal("cdn.example", dialer.Host);
        Assert.Equal(443, dialer.Port);
        Assert.Contains("GET /live", Encoding.ASCII.GetString(buffer, 0, read), StringComparison.Ordinal);
        origin.Stop();
    }

    [Fact]
    public void ExitProxy_RejectsAnEmptyToken()
    {
        // Arrange
        var header = "CONNECT cdn.example:443 HTTP/1.1\r\nProxy-Authorization: Bearer \r\n\r\n";

        // Act
        var allowed = VpnExitProxy.Authorized(header, "");

        // Assert
        Assert.False(allowed);
    }

    [Fact]
    public async Task ExitProxy_RejectsUntilUseTokenThenAcceptsOnTheNextConnect()
    {
        // Arrange
        var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        var dialer = new OriginDialer(((IPEndPoint)origin.LocalEndpoint).Port);
        await using var proxy = VpnExitProxy.Start(IPAddress.Loopback, 0, "", dialer);
        var endpoint = (IPEndPoint)proxy.LocalEndpoint;

        // Act
        var denied = await ConnectAsync(endpoint, "tunnel-token", "cdn.example", 443, proxy.CertSha256);
        proxy.UseToken("tunnel-token");
        var allowed = await ConnectAsync(endpoint, "tunnel-token", "cdn.example", 443, proxy.CertSha256);

        // Assert
        Assert.StartsWith("HTTP/1.1 407", denied.Text, StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 200", allowed.Text, StringComparison.Ordinal);
        origin.Stop();
    }

    [Fact]
    public void LanAddress_SelectsTheInterfaceTowardTheLocalService()
    {
        // Arrange
        var firstDnsAnswer = IPAddress.Parse("172.16.5.5");
        var towardService = IPAddress.Parse("192.168.10.20");
        var routes = new StubRoute(towardService);
        var sut = new RoutedLanAddress(routes);

        // Act
        var selected = sut.Select("http://192.0.2.10:8756");

        // Assert
        Assert.Equal("192.168.10.20", selected);
        Assert.NotEqual(firstDnsAnswer.ToString(), selected);
        Assert.Equal(IPAddress.Parse("192.0.2.10"), routes.Remote);
    }

    [Fact]
    public void LanAddress_WhenTheRouteItselfIsPrivate_UsesThatAddress()
    {
        // Arrange
        var sut = new RoutedLanAddress(new StubRoute(IPAddress.Parse("172.16.5.5")));

        // Act
        var selected = sut.Select("http://192.0.2.10:8756");

        // Assert
        Assert.Equal("172.16.5.5", selected);
    }

    [Fact]
    public void LanAddress_WhenTheRouteIsNotPrivate_FailsBeforeEnable()
    {
        // Arrange
        var sut = new RoutedLanAddress(new StubRoute(IPAddress.Parse("203.0.113.8")));

        // Act
        var error = Assert.Throws<InvalidOperationException>(() => sut.Select("http://192.0.2.10:8756"));

        // Assert
        Assert.Equal(RoutedLanAddress.MissingMessage, error.Message);
    }

    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.5.5", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.15.5.5", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.10.20", true)]
    [InlineData("192.169.1.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("203.0.113.8", false)]
    [InlineData("127.0.0.1", false)]
    public void LanAddress_AcceptsOnlyTheRangesTheExitMayAdvertise(string text, bool accepted)
    {
        // Arrange
        var address = IPAddress.Parse(text);

        // Act
        var result = RoutedLanAddress.IsPrivateV4(address);

        // Assert
        Assert.Equal(accepted, result);
    }

    [Fact]
    public async Task SendGate_SerializesOverlappingSends()
    {
        // Arrange
        using var gate = new VpnSocketSendGate();
        var current = 0;
        var max = 0;

        async Task Send()
        {
            await gate.RunAsync(async () =>
            {
                var now = Interlocked.Increment(ref current);
                max = Math.Max(max, now);
                await Task.Delay(30);
                Interlocked.Decrement(ref current);
            }, CancellationToken.None);
        }

        // Act
        await Task.WhenAll(Send(), Send());

        // Assert
        Assert.Equal(1, max);
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    public async Task SupplyProfile_WithoutLocalService_RunsStandaloneAndActivatesClientTransport()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found.")));
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        var transport = new VpnClientTransport();
        var profileStore = new InMemoryVpnProfileStore();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            profileStore,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);
        await sut.RefreshAsync();

        // Assert
        Assert.True(sut.Enabled);
        Assert.True(transport.IsActive);
        Assert.Equal("VPN is on (this device).", sut.Status);
        Assert.Equal(conf, await profileStore.LoadAsync());
        tunnel.Verify(t => t.StopAsync(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task Refresh_WhenDirectoryRefreshThrows_KeepsLastRemoteRoute()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("tv-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        carrier.Setup(c => c.Serves("192.0.2.20", 48732, It.IsAny<string>())).Returns(true);
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network unreachable"));
        await sut.RefreshAsync();

        // Assert — a transient directory error keeps the last route and keeps
        // traffic tunneling; it never drops to a direct connection.
        Assert.True(sut.Enabled);
        Assert.True(transport.IsActive);
        Assert.Contains("(retrying)", sut.Status, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-02")]
    public async Task Refresh_StandaloneDevice_DoesNotTakeOverLiveExitAndStandsDownForIt()
    {
        // Arrange — the device supplied standalone when no service was up,
        // then a service appears whose directory already has a live exit.
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found.")));
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SupplyProfileAsync(conf);
        Assert.Equal("VPN is on (this device).", sut.Status);

        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        tunnel.Invocations.Clear();

        // Act
        await sut.RefreshAsync();

        // Assert — no takeover of the existing exit, and (one key, one
        // session) a device that does not keep the key stops its own tunnel
        // and routes through the live exit instead.
        directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        tunnel.Verify(t => t.StopAsync(), Times.Once);
        Assert.NotEqual("VPN is on (this device).", sut.Status);
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-03")]
    [Trait("Protocol", "CLI-FC-01")]
    public async Task SupplyProfile_WhenClaimedNotReady_WaitsFailClosedWithoutTakeover()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Good Eel", "192.0.2.10:51820", "192.0.2.20", 48732, "old-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        var time = new ManualTimeProvider();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert — within grace: watcher only, no store/enable takeover.
        Assert.True(sut.Enabled);
        Assert.Equal("VPN is on. Waiting for the exit: 0 s of 30 s; traffic is blocked.", sut.Status);
        directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-03")]
    public async Task Refresh_WhenStaleClaimPastGrace_TakeoverEnablesAsExit()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Good Eel", "192.0.2.10:51820", "192.0.2.20", 48732, "old-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>())).ReturnsAsync(conf);
        directory.Setup(d => d.StoreAsync(conf, It.IsAny<CancellationToken>(), true))
            .ReturnsAsync(new VpnSnapshot(false, true, false, "Good Eel", "192.0.2.10:51820", null, null, null));
        directory.Setup(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), true, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "new-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.MarkReadyAsync(true, "new-token", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, TestPin));
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        var time = new ManualTimeProvider();
        using var sut = new VpnCoordinator(
            directory.Object,
            exit.Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            profileStore: new InMemoryVpnProfileStore(),
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SupplyProfileAsync(conf);
        time.Advance(VpnCoordinator.StaleClaimGrace + TimeSpan.FromSeconds(1));

        // Act
        await sut.RefreshAsync();

        // Assert
        directory.Verify(d => d.StoreAsync(conf, It.IsAny<CancellationToken>(), true), Times.Once);
        directory.Verify(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), true, It.IsAny<bool>(), It.IsAny<string?>()), Times.Once);
        Assert.True(sut.Enabled);
        Assert.Contains("Blue Heron", sut.Status, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-02")]
    [Trait("Protocol", "CLI-KEY-03")]
    public async Task Refresh_WhenLiveExitReady_DoesNotTakeover()
    {
        // Arrange — enabled + ready must never be stolen by a CanSupply poll.
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("tv-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        carrier.Setup(c => c.Serves("192.0.2.20", 48732, It.IsAny<string>())).Returns(true);
        var time = new ManualTimeProvider();
        time.Advance(VpnCoordinator.StaleClaimGrace + TimeSpan.FromMinutes(5));
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();

        // Assert
        directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        Assert.True(sut.Enabled);
    }

    [Fact]
    [Trait("Protocol", "CLI-FC-01")]
    public async Task FailClosedDialer_RefusesConnectionsButIsActive()
    {
        // Arrange
        var transport = new VpnClientTransport();

        // Act
        transport.Use(FailClosedDialer.Instance);

        // Assert
        Assert.True(transport.IsActive);
        await Assert.ThrowsAsync<IOException>(() => transport.ConnectAsync("streams.example.com", 443, CancellationToken.None));
        transport.Clear();
        Assert.False(transport.IsActive);
    }

    [Fact]
    public async Task Refresh_AfterFailClosed_RestoresRouteOnNextSuccess()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("tv-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        carrier.Setup(c => c.Serves("192.0.2.20", 48732, It.IsAny<string>())).Returns(true);
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network unreachable"));
        await sut.RefreshAsync();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        await sut.RefreshAsync();

        // Assert — the transient error must not permanently replace the
        // working route with the blocking dialer.
        Assert.True(sut.Enabled);
        Assert.True(transport.IsActive);
        Assert.Equal("VPN is on. Using another device's exit: Blue Heron.", sut.Status);
    }

    [Fact]
    public async Task Refresh_AfterDisable_DirectoryErrorStaysDirect()
    {
        // Arrange — user turned VPN off after having been a watcher;
        // the directory then errors. The fail-closed branch must not
        // reinstall itself and block a device that wants VPN off.
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("tv-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.RefreshAsync();
        Assert.True(sut.Enabled);
        Assert.True(transport.IsActive);
        await sut.SetEnabledAsync(false);
        Assert.False(transport.IsActive);

        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network unreachable"));

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.False(sut.Enabled);
        Assert.False(transport.IsActive);
    }

    [Fact]
    public async Task Start_WhenTheFirstPollTimesOut_PollsAgain()
    {
        // Arrange — an HttpClient timeout surfaces as TaskCanceledException
        // while the app is not closing; it must not end the poll loop.
        var calls = 0;
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .Returns(() => Interlocked.Increment(ref calls) == 1
                ? Task.FromException<VpnSnapshot?>(new TaskCanceledException("timed out"))
                : Task.FromResult<VpnSnapshot?>(Snapshot(enabled: false, token: null)));
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            pollInterval: TimeSpan.FromMilliseconds(20),
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        sut.Start();
        for (var i = 0; i < 250 && Volatile.Read(ref calls) < 3; i++)
        {
            await Task.Delay(20);
        }

        // Assert — the loop survived the first tick and kept polling.
        Assert.True(Volatile.Read(ref calls) >= 3);
    }

    [Fact]
    public async Task SupplyProfile_WhenTunnelExitsUnexpectedly_RestartsIt()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found.")));
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        var starts = 0;
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref starts))
            .Returns(Task.CompletedTask);
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SupplyProfileAsync(conf);
        Assert.Equal(1, starts);

        // Act
        tunnel.Raise(t => t.ExitedUnexpectedly += null);
        // The restart is done once the tunnel started again and the status left "reconnecting"; the start call
        // alone is announced earlier, so waiting on it only would read the status mid-restart.
        await WaitForAsync(
            () => Volatile.Read(ref starts) >= 2 && sut.Status == "VPN is on (this device).",
            DefaultCap);

        // Assert — the coordinator restarted the dead tunnel program.
        Assert.Equal(2, starts);
        Assert.True(sut.Enabled);
        Assert.Equal("VPN is on (this device).", sut.Status);
    }

    [Fact]
    public async Task SetEnabled_WhenProfileIsStored_ReconnectsWithoutPrompting()
    {
        // Arrange
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";
        var profileStore = new InMemoryVpnProfileStore();
        await profileStore.SaveAsync(conf); var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found.")));
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        var transport = new VpnClientTransport();
        var prompted = false;
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            profileStore,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        sut.ProfileRequested += () => prompted = true;

        // Act
        await sut.SetEnabledAsync(true);

        // Assert
        Assert.False(prompted);
        Assert.True(sut.Enabled);
        Assert.True(transport.IsActive);
        tunnel.Verify(t => t.StartAsync(conf, 25345, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetEnabled_WhenDeviceStoreIsEmpty_FetchesServiceProfileAndSupplies()
    {
        // Arrange
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";
        var profileStore = new InMemoryVpnProfileStore();
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found.")));
        directory.Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(conf);
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            profileStore: profileStore,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SetEnabledAsync(true);

        // Assert
        Assert.True(sut.Enabled);
        tunnel.Verify(t => t.StartAsync(conf, 25345, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(conf, await profileStore.LoadAsync());
        directory.Verify(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetEnabled_WhenPromptIsDisabledAndNoProfileExists_DoesNotAskForAProfile()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        directory.Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        var profileStore = new InMemoryVpnProfileStore();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true, false),
            NullLogger<VpnCoordinator>.Instance,
            profileStore: profileStore,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        var prompted = false;
        sut.ProfileRequested += () => prompted = true;

        // Act
        await sut.SetEnabledAsync(true);

        // Assert
        Assert.False(prompted);
        Assert.Equal("No WireGuard profile available from the local-service.", sut.Status);
        Assert.False(sut.Enabled);
        Assert.Null(await profileStore.LoadAsync());
    }

    [Fact]
    public async Task Refresh_WhenExitNotReady_RunsSelfTestAndSurfacesFailedHop()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("viewer-self-test");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(_fixture.Build<VpnSelfTestReport>()
                .With(r => r.Ok, false)
                .With(r => r.ViaVpn, false)
                .With(r => r.FailedHop, "exit.ready")
                .With(r => r.Error, "exit owner has not marked the tunnel ready (or the owner tunnel dropped)")
                .With(r => r.Ip, (string?)null)
                .With(r => r.Hops, (IReadOnlyList<VpnSelfTestHop>)
                [
                    new VpnSelfTestHop("vpn.enabled", true, null),
                    new VpnSelfTestHop("exit.ready", false, "exit owner has not marked the tunnel ready (or the owner tunnel dropped)")
                ])
                .Create());
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            // TV-style: no picker, so self-test is allowed without a local conf.
            new FixedVpnSupplyGate(false, canPromptForProfile: false),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: OnPrefs(),
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();
        await WaitForAsync(() => sut.Status.Contains(" failed at exit.ready", StringComparison.Ordinal), DefaultCap);

        // Assert
        Assert.Contains(" failed at exit.ready", sut.Status, StringComparison.Ordinal);
        Assert.Contains("exit owner has not marked the tunnel ready", sut.Status, StringComparison.Ordinal);
        directory.Verify(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SupplyProfile_WhenStartupFails_RunsSelfTestWithViaVpnMapping()
    {
        // Arrange — full Mullvad conf so conf.local passes and the service hop is shown.
        var privateKey = Convert.ToBase64String(new byte[32]);
        var publicKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());
        var conf = $"""
            [Interface]
            # Device: Blue Heron
            PrivateKey = {privateKey}
            Address = 10.64.0.2/32
            DNS = 100.64.0.0

            [Peer]
            PublicKey = {publicKey}
            AllowedIPs = 0.0.0.0/0,::0/0
            Endpoint = 192.0.2.10:51820
            """;
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        directory.Setup(d => d.StoreAsync(conf, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("local-service rejected the profile."));
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(_fixture.Build<VpnSelfTestReport>()
                .With(r => r.Ok, false)
                .With(r => r.ViaVpn, true)
                .With(r => r.FailedHop, "egress.probe")
                .With(r => r.Error, "tunnel CONNECT to probe.example failed (proxy 502)")
                .With(r => r.Ip, (string?)null)
                .With(r => r.Hops, (IReadOnlyList<VpnSelfTestHop>)
                [
                    new VpnSelfTestHop("conf.valid", true, "Blue Heron 192.0.2.10:51820"),
                    new VpnSelfTestHop("proxy.open", true, "http://127.0.0.1:9"),
                    new VpnSelfTestHop("egress.probe", false, "tunnel CONNECT to probe.example failed (proxy 502)")
                ])
                .Create());
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(conf, 25345, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, TestPin));
        using var sut = new VpnCoordinator(
            directory.Object,
            exit.Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);
        await WaitForAsync(() => sut.Status.Contains(" failed at egress.probe", StringComparison.Ordinal), DefaultCap);

        // Assert
        Assert.Contains(" failed at egress.probe", sut.Status, StringComparison.Ordinal);
        Assert.Contains("proxy was open", sut.Status, StringComparison.Ordinal);
        Assert.DoesNotContain("PrivateKey", sut.Status, StringComparison.Ordinal);
        Assert.DoesNotContain(privateKey, sut.Status, StringComparison.Ordinal);
        directory.Verify(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SupplyProfile_WhenLocalConfIsIncomplete_SelfTestNamesConfLocal()
    {
        // Arrange — only a PrivateKey line: conf.local must fail before trusting the service.
        var privateKey = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + privateKey + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        directory.Setup(d => d.StoreAsync(conf, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("local-service rejected the profile."));
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(_fixture.Build<VpnSelfTestReport>()
                .With(r => r.Ok, true)
                .With(r => r.ViaVpn, true)
                .With(r => r.FailedHop, (string?)null)
                .With(r => r.Error, (string?)null)
                .With(r => r.Ip, "203.0.113.50")
                .With(r => r.Hops, (IReadOnlyList<VpnSelfTestHop>)[new VpnSelfTestHop("egress.probe", true, null)])
                .Create());
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(conf, 25345, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, TestPin));
        using var sut = new VpnCoordinator(
            directory.Object,
            exit.Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);
        await WaitForAsync(() => sut.Status.Contains(" failed at conf.local", StringComparison.Ordinal), DefaultCap);

        // Assert
        Assert.Contains(" failed at conf.local", sut.Status, StringComparison.Ordinal);
        Assert.Contains("no [Peer] section", sut.Status, StringComparison.Ordinal);
        Assert.DoesNotContain(privateKey, sut.Status, StringComparison.Ordinal);
        Assert.DoesNotContain("PrivateKey = " + privateKey, sut.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetEnabled_WhenNoConfAndPickerAllowed_KeepsChooseProfileStatusNotSelfTestHop()
    {
        // Arrange — #187: empty conf must not become tunnel.connected from self-test.
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        directory.Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(_fixture.Build<VpnSelfTestReport>()
                .With(r => r.Ok, false)
                .With(r => r.ViaVpn, false)
                .With(r => r.FailedHop, "tunnel.connected")
                .With(r => r.Error, "this client's VPN tunnel websocket is not connected")
                .With(r => r.Ip, (string?)null)
                .With(r => r.Hops, (IReadOnlyList<VpnSelfTestHop>)
                [
                    new VpnSelfTestHop("tunnel.connected", false, "this client's VPN tunnel websocket is not connected")
                ])
                .Create());
        var profileStore = new InMemoryVpnProfileStore();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true, canPromptForProfile: true),
            NullLogger<VpnCoordinator>.Instance,
            profileStore: profileStore,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        var prompted = false;
        sut.ProfileRequested += () => prompted = true;

        // Act
        await sut.SetEnabledAsync(true);
        await Task.Delay(200);

        // Assert
        Assert.True(prompted);
        Assert.Equal("Choose a WireGuard profile.", sut.Status);
        Assert.DoesNotContain("tunnel.connected", sut.Status, StringComparison.Ordinal);
        Assert.DoesNotContain("self-test", sut.Status, StringComparison.OrdinalIgnoreCase);
        directory.Verify(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TransportConnectFailed_WhileVpnWanted_SurfacesFailureAndRunsSelfTest()
    {
        // Arrange — CONNECT timeout must not stay hidden behind a later HTTP retry.
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("access-token");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.30:5080/");
        directory.SetupGet(d => d.ConnectionId).Returns("conn-1");
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(_fixture.Build<VpnSelfTestReport>()
                .With(r => r.Ok, false)
                .With(r => r.ViaVpn, false)
                .With(r => r.FailedHop, "egress.probe")
                .With(r => r.Error, "tunnel CONNECT to probe.example failed (proxy 502)")
                .With(r => r.Ip, (string?)null)
                .With(r => r.Hops, (IReadOnlyList<VpnSelfTestHop>)
                [
                    new VpnSelfTestHop("egress.probe", false, "tunnel CONNECT to probe.example failed (proxy 502)")
                ])
                .Create());
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>())).Returns(true);
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false, canPromptForProfile: false),
            NullLogger<VpnCoordinator>.Instance,
            profileStore: new InMemoryVpnProfileStore(),
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SetEnabledAsync(true);
        // Adopt installed a real dialer — swap in a throwing one for the CONNECT fault.
        transport.Use(new ThrowingDialer(new TimeoutException("CONNECT timed out")));

        // Act — repeated failed dials while Use VPN is wanted (HTTP may still
        // retry later). The debounce needs ConnectFailureThreshold in a row.
        for (var i = 0; i < VpnCoordinator.ConnectFailureThreshold; i++)
        {
            try
            {
                await transport.ConnectAsync("api.example", 443, CancellationToken.None);
            }
            catch (TimeoutException)
            {
                // Expected — the failure path under test.
            }
        }

        // Assert — chip leaves Connected; status may already be the self-test
        // result (async race with the interim "VPN CONNECT failed … diagnosing…" line).
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
        await WaitForAsync(
            () => sut.Status.Contains(" failed at egress.probe", StringComparison.Ordinal)
                || sut.Status.Contains("VPN CONNECT failed", StringComparison.Ordinal),
            DefaultCap);
        await WaitForAsync(
            () => sut.Status.Contains(" failed at egress.probe", StringComparison.Ordinal),
            DefaultCap);
        directory.Verify(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()), Times.AtLeastOnce);

        // Healthy directory poll must not paint the exit line over the fault.
        await sut.RefreshAsync();
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
        Assert.DoesNotContain("exit: Blue Heron", sut.Status, StringComparison.Ordinal);
        Assert.Contains(" failed at egress.probe", sut.Status, StringComparison.Ordinal);

        // A second healthy poll still leaves the diagnostic readable.
        await sut.RefreshAsync();
        Assert.Contains(" failed at egress.probe", sut.Status, StringComparison.Ordinal);
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);

        // A later successful dial clears the sticky fault and releases held Status.
        transport.Use(new SucceedingDialer());
        await using var _ = await transport.ConnectAsync("api.example", 443, CancellationToken.None);
        sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        Assert.DoesNotContain("self-test failed", sut.Status, StringComparison.Ordinal);
        Assert.DoesNotContain("VPN CONNECT failed", sut.Status, StringComparison.Ordinal);
        Assert.StartsWith("VPN is on", sut.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UsesRemoteExit_IsTrueForAWatcherThatAdoptedAnotherDevicesExit_AndFalseBeforeThat()
    {
        // Arrange — Client#216: the home chip marks a remote exit with an icon instead of naming it.
        var time = new ManualTimeProvider();

        // Act
        var (sut, _, _) = await NewConnectedWatcherAsync(time, OkSelfTest());

        // Assert
        Assert.True(sut.UsesRemoteExit);
        sut.Dispose();
    }

    [Fact]
    public async Task UsesRemoteExit_IsFalseWhenNothingWasAdopted_WhenThisDeviceIsTheExit_AndAfterClearExit()
    {
        // Arrange
        var time = new ManualTimeProvider();
        var (adopter, _, _) = await NewConnectedWatcherAsync(time, OkSelfTest());
        var (owner, _, _) = await NewConnectedWatcherAsync(time, OkSelfTest());
        var (cleared, _, _) = await NewConnectedWatcherAsync(time, OkSelfTest());
        var (idle, _) = await NewHangingWatcherAsync(time, new CapturingLogger(), new VpnSnapshot(false, false, false, null, null, null, null, null));

        // Act
        adopter.State.ResetExit();
        owner.State.BecomeOwner();
        cleared.State.ResetExit();

        // Assert
        Assert.False(adopter.UsesRemoteExit);
        Assert.False(owner.UsesRemoteExit);
        Assert.False(cleared.UsesRemoteExit);
        Assert.False(idle.UsesRemoteExit);
        adopter.Dispose();
        owner.Dispose();
        cleared.Dispose();
        idle.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-04")]
    public async Task TransportConnectFailed_Once_StaysConnectedAndKeepsStatus()
    {
        // Arrange — 5 Dec 20:21: one "tunnel closed before completing CONNECT"
        // flipped the TV to Reconnecting although the HTTP retry was fine.
        var time = new ManualTimeProvider();
        var (sut, transport, directory) = await NewConnectedWatcherAsync(time, OkSelfTest());
        var statusBefore = sut.Status;

        // Act
        await FailDialsAsync(transport, 1);
        await WaitForSelfTestToSettleAsync(directory);

        // Assert
        sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        Assert.Equal(statusBefore, sut.Status);
        Assert.DoesNotContain("VPN CONNECT failed", sut.Status, StringComparison.Ordinal);
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-04")]
    public async Task TransportConnectFailed_ThresholdWithinWindow_LatchesReconnecting()
    {
        // Arrange
        var time = new ManualTimeProvider();
        var (sut, transport, directory) = await NewConnectedWatcherAsync(time, OkSelfTest());

        // Act — threshold failures, each just inside the window of the first.
        var step = TimeSpan.FromTicks(VpnCoordinator.ConnectFailureWindow.Ticks / VpnCoordinator.ConnectFailureThreshold);
        for (var i = 0; i < VpnCoordinator.ConnectFailureThreshold; i++)
        {
            await FailDialsAsync(transport, 1);
            time.Advance(step);
        }

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
        await WaitForSelfTestToSettleAsync(directory);
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-04")]
    public async Task TransportConnectFailed_SpreadBeyondWindow_StaysConnected()
    {
        // Arrange
        var time = new ManualTimeProvider();
        var (sut, transport, directory) = await NewConnectedWatcherAsync(time, OkSelfTest());

        // Act — threshold-1 failures, window expires, then one more.
        await FailDialsAsync(transport, VpnCoordinator.ConnectFailureThreshold - 1);
        time.Advance(VpnCoordinator.ConnectFailureWindow + TimeSpan.FromSeconds(1));
        await FailDialsAsync(transport, 1);
        await WaitForSelfTestToSettleAsync(directory);

        // Assert — the old failures aged out, so the count restarted at 1.
        sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-04")]
    public async Task TransportConnectFailed_SuccessfulDialInBetween_ResetsTheCount()
    {
        // Arrange
        var time = new ManualTimeProvider();
        var (sut, transport, directory) = await NewConnectedWatcherAsync(time, OkSelfTest());

        // Act — threshold-1 failures, a successful retry, threshold-1 failures.
        await FailDialsAsync(transport, VpnCoordinator.ConnectFailureThreshold - 1);
        transport.Use(new SucceedingDialer());
        await using (await transport.ConnectAsync("api.example", 443, CancellationToken.None))
        {
        }

        await FailDialsAsync(transport, VpnCoordinator.ConnectFailureThreshold - 1);
        await WaitForSelfTestToSettleAsync(directory);

        // Assert
        sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-04")]
    public async Task TransportConnectFailed_OnceWithFailedHealthProbe_LatchesReconnecting()
    {
        // Arrange — the quiet probe proves the tunnel path is broken.
        var time = new ManualTimeProvider();
        var broken = new VpnSelfTestReport(
            false,
            false,
            "egress.probe",
            "tunnel CONNECT to probe.example failed (proxy 502)",
            null,
            null,
            null,
            null,
            [new VpnSelfTestHop("egress.probe", false, "tunnel CONNECT to probe.example failed (proxy 502)")]);
        var (sut, transport, _) = await NewConnectedWatcherAsync(time, broken);

        // Act
        await FailDialsAsync(transport, 1);

        // Assert
        await WaitForAsync(() => sut.ConnectionState == VpnConnectionState.Reconnecting, DefaultCap);
        await WaitForAsync(
            () => sut.Status.Contains(" failed at egress.probe", StringComparison.Ordinal),
            DefaultCap);
        sut.Dispose();
    }

    private static VpnSelfTestReport OkSelfTest() =>
        new(true, true, null, null, "203.0.113.50", null, null, null, [new VpnSelfTestHop("egress.probe", true, "203.0.113.50")]);

    private async Task<(VpnCoordinator Sut, VpnClientTransport Transport, Mock<IVpnDirectory> Directory)> NewConnectedWatcherAsync(
        TimeProvider time,
        VpnSelfTestReport selfTest)
    {
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.30:5080/");
        directory.SetupGet(d => d.ConnectionId).Returns("conn-1");
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>())).ReturnsAsync(selfTest);
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>())).Returns(true);
        var transport = new VpnClientTransport();
        var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false, canPromptForProfile: false),
            NullLogger<VpnCoordinator>.Instance,
            profileStore: new InMemoryVpnProfileStore(),
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SetEnabledAsync(true);
        sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        transport.Use(new ThrowingDialer(new IOException("WireGuard tunnel closed before completing CONNECT.")));
        return (sut, transport, directory);
    }

    private static async Task FailDialsAsync(VpnClientTransport transport, int count)
    {
        transport.Use(new ThrowingDialer(new IOException("WireGuard tunnel closed before completing CONNECT.")));
        for (var i = 0; i < count; i++)
        {
            await Assert.ThrowsAsync<IOException>(() => transport.ConnectAsync("api.example", 443, CancellationToken.None));
        }
    }

    private static async Task WaitForSelfTestToSettleAsync(Mock<IVpnDirectory> directory)
    {
        // The quiet probe runs fire-and-forget; give it a moment to finish so
        // the assertions see its (lack of) effect.
        await WaitForAsync(
            () => directory.Invocations.Any(i => i.Method.Name == nameof(IVpnDirectory.RunSelfTestAsync)),
            DefaultCap);
        await Task.Delay(100);
    }

    [Fact]
    public async Task Refresh_WhenDirectoryStaysUnauthorised_KeepsRouteAndSkipsSelfTest()
    {
        // Arrange — GET /vpn 401s (18:08–19:49) must read as an auth refresh,
        // not as the exit going down.
        var time = new ManualTimeProvider();
        var (sut, transport, directory) = await NewConnectedWatcherAsync(time, OkSelfTest());
        transport.Use(new SucceedingDialer());
        await using (await transport.ConnectAsync("api.example", 443, CancellationToken.None))
        {
        }

        var dialerBefore = transport.CurrentDialer;
        directory.Invocations.Clear();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new VpnAuthException("local-service rejected this device's sign-in (401)."));

        // Act
        await sut.RefreshAsync();
        await Task.Delay(100);

        // Assert
        Assert.True(sut.Enabled);
        sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        Assert.Same(dialerBefore, transport.CurrentDialer);
        Assert.Contains("Refreshing sign-in", sut.Status, StringComparison.Ordinal);
        directory.Verify(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()), Times.Never);
        sut.Dispose();
    }

    [Fact]
    public async Task TransportConnectCancelled_ByCaller_DoesNotLatchReconnecting()
    {
        // Arrange — dialer rotate / request abort cancels CONNECT; that is not a tunnel fault.
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.30:5080/");
        directory.SetupGet(d => d.ConnectionId).Returns("conn-1");
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>())).Returns(true);
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false, canPromptForProfile: false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SetEnabledAsync(true);
        sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        transport.Use(new ThrowingDialer(new OperationCanceledException(cts.Token)));

        // Act
        try
        {
            await transport.ConnectAsync("api.example", 443, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Expected.
        }

        // Assert — stay Connected; no sticky reconnect toast.
        sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        directory.Verify(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SupplyProfile_WhenProfileEnabledButExitNotReady_DoesNotStartWireGuard()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var claimed = new VpnSnapshot(
            true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin);
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-2");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(claimed);
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        var transport = new VpnClientTransport();
        var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert
        Assert.True(sut.Enabled);
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
        Assert.Equal("VPN is on. Waiting for the exit: 0 s of 30 s; traffic is blocked.", sut.Status);
        tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-03")]
    [Trait("Protocol", "CLI-FC-01")]
    public async Task SupplyProfile_WhenEnableConflictsAndClaimedNotReady_WaitsFailClosed()
    {
        // Arrange — race: WireGuard started, then 409; GET shows enabled but not live.
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var claimedNotReady = new VpnSnapshot(
            true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin);
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-race");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.SetupSequence(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null))
            .ReturnsAsync(claimedNotReady);
        directory.Setup(d => d.StoreAsync(conf, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new VpnExitInUseException("Blue Heron"));
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(conf, 25345, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, TestPin));
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            exit.Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert — stay on VPN fail-closed; do not force Enabled=false.
        Assert.True(sut.Enabled);
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
        Assert.Equal("VPN is on. Waiting for the exit: 0 s of 30 s; traffic is blocked.", sut.Status);
        Assert.DoesNotContain("in use", sut.Status, StringComparison.OrdinalIgnoreCase);
        directory.Verify(d => d.DisableAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-04")]
    public async Task FailClosedDialer_ConnectRefusal_DoesNotLatchStickyOrRunSelfTest()
    {
        // Arrange — intentional block while waiting for a claimed exit.
        var claimed = new VpnSnapshot(
            true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin);
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-wait");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(claimed);
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            profileStore: new InMemoryVpnProfileStore(),
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        var secret = Convert.ToBase64String(new byte[32]);
        await sut.SupplyProfileAsync("[Interface]\nPrivateKey = " + secret + "\n");
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
        var waitStatus = sut.Status;

        // Act — HTTP dial hits FailClosedDialer.
        try
        {
            await transport.ConnectAsync("api.example", 443, CancellationToken.None);
        }
        catch (IOException)
        {
            // Expected refusal.
        }

        // Assert — wait/blocked status preserved; no sticky CONNECT / self-test.
        Assert.Equal(waitStatus, sut.Status);
        Assert.DoesNotContain("VPN CONNECT failed", sut.Status, StringComparison.Ordinal);
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
        directory.Verify(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_FailedSelfTest_SurvivesHealthyDirectoryPoll()
    {
        // Arrange — manual diagnostics must stay on VpnStatus (not wiped in ~5s).
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("access-token");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.30:5080/");
        directory.SetupGet(d => d.ConnectionId).Returns("conn-1");
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(_fixture.Build<VpnSelfTestReport>()
                .With(r => r.Ok, false)
                .With(r => r.ViaVpn, false)
                .With(r => r.FailedHop, "egress.probe")
                .With(r => r.Error, "tunnel CONNECT to probe.example failed (proxy 502)")
                .With(r => r.Ip, (string?)null)
                .With(r => r.Hops, (IReadOnlyList<VpnSelfTestHop>)
                [
                    new VpnSelfTestHop("egress.probe", false, "tunnel CONNECT to probe.example failed (proxy 502)")
                ])
                .Create());
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>())).Returns(true);
        var profileStore = new InMemoryVpnProfileStore();
        await profileStore.SaveAsync(
            """
            [Interface]
            PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEE=
            Address = 10.64.0.1/32
            DNS = 10.64.0.1

            [Peer]
            PublicKey = BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBEE=
            AllowedIPs = 0.0.0.0/0
            Endpoint = 192.0.2.10:51820
            """,
            CancellationToken.None);
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false, canPromptForProfile: false),
            NullLogger<VpnCoordinator>.Instance,
            profileStore: profileStore,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SetEnabledAsync(true);

        // Act
        await sut.RunDiagnosticsAsync();
        await WaitForAsync(
            () => sut.Status.Contains(" failed at egress.probe", StringComparison.Ordinal),
            DefaultCap);
        await sut.RefreshAsync();

        // Assert — CONNECT/proxy path failure keeps Reconnecting + held status.
        Assert.Contains(" failed at egress.probe", sut.Status, StringComparison.Ordinal);
        Assert.DoesNotContain("exit: Blue Heron", sut.Status, StringComparison.Ordinal);
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_RateLimitedEgressProbe_HoldsStatusWithoutReconnecting()
    {
        // Arrange — ipapi.co 429 after proxy.open is not a tunnel fault.
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("access-token");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.30:5080/");
        directory.SetupGet(d => d.ConnectionId).Returns("conn-1");
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(_fixture.Build<VpnSelfTestReport>()
                .With(r => r.Ok, false)
                .With(r => r.ViaVpn, true)
                .With(r => r.FailedHop, "egress.probe")
                .With(r => r.Error, "probe returned 429 from ipapi.co")
                .With(r => r.Ip, (string?)null)
                .With(r => r.Hops, (IReadOnlyList<VpnSelfTestHop>)
                [
                    new VpnSelfTestHop("proxy.open", true, "http://127.0.0.1:50478"),
                    new VpnSelfTestHop("egress.probe", false, "probe returned 429 from ipapi.co")
                ])
                .Create());
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>())).Returns(true);
        var profileStore = new InMemoryVpnProfileStore();
        await profileStore.SaveAsync(
            """
            [Interface]
            PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEE=
            Address = 10.64.0.1/32
            DNS = 10.64.0.1

            [Peer]
            PublicKey = BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBEE=
            AllowedIPs = 0.0.0.0/0
            Endpoint = 192.0.2.10:51820
            """,
            CancellationToken.None);
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false, canPromptForProfile: false),
            NullLogger<VpnCoordinator>.Instance,
            profileStore: profileStore,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SetEnabledAsync(true);

        // Act
        await sut.RunDiagnosticsAsync();
        await WaitForAsync(
            () => sut.Status.Contains("egress via VPN is OK", StringComparison.Ordinal),
            DefaultCap);
        await sut.RefreshAsync();

        // Assert — Client#261: the OK diagnostic stays readable against the Exit poll (it used to be wiped within 5 s);
        // chip stays Connected; no throttle wording.
        Assert.Contains("egress via VPN is OK", sut.Status, StringComparison.Ordinal);
        Assert.DoesNotContain("failed", sut.Status, StringComparison.OrdinalIgnoreCase);
        sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_ARefusalThatMerelyContains429_IsAVpnFault()
    {
        // Arrange — Client#291: a fictional ASN holding 429 is not a throttled probe.
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("access-token");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.30:5080/");
        directory.SetupGet(d => d.ConnectionId).Returns("conn-1");
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(_fixture.Build<VpnSelfTestReport>()
                .With(r => r.Ok, false)
                .With(r => r.ViaVpn, true)
                .With(r => r.FailedHop, "egress.probe")
                .With(r => r.Error, "egress-same-network: exit AS429 is in this host's own country and network")
                .With(r => r.Ip, (string?)null)
                .With(r => r.Hops, (IReadOnlyList<VpnSelfTestHop>)
                [
                    new VpnSelfTestHop("proxy.open", true, "http://127.0.0.1:50478"),
                    new VpnSelfTestHop("egress.probe", false, "egress-same-network: exit AS429 is in this host's own country and network")
                ])
                .Create());
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>())).Returns(true);
        var profileStore = new InMemoryVpnProfileStore();
        await profileStore.SaveAsync(
            """
            [Interface]
            PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEE=
            Address = 10.64.0.1/32
            DNS = 10.64.0.1

            [Peer]
            PublicKey = BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBEE=
            AllowedIPs = 0.0.0.0/0
            Endpoint = 192.0.2.10:51820
            """,
            CancellationToken.None);
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false, canPromptForProfile: false),
            NullLogger<VpnCoordinator>.Instance,
            profileStore: profileStore,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SetEnabledAsync(true);

        // Act
        await sut.RunDiagnosticsAsync();
        await WaitForAsync(
            () => sut.Status.Contains("failed at egress.probe", StringComparison.Ordinal),
            DefaultCap);

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_WhenVpnWanted_RunsSelfTestOntoStatus()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", null, null, null));
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(_fixture.Build<VpnSelfTestReport>()
                .With(r => r.Ok, true)
                .With(r => r.ViaVpn, true)
                .With(r => r.FailedHop, (string?)null)
                .With(r => r.Error, (string?)null)
                .With(r => r.Ip, "203.0.113.9")
                .With(r => r.Hops, (IReadOnlyList<VpnSelfTestHop>)
                [
                    new VpnSelfTestHop("egress.probe", true, null)
                ])
                .Create());
        var profileStore = new InMemoryVpnProfileStore();
        await profileStore.SaveAsync(
            """
            [Interface]
            PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEE=
            Address = 10.64.0.1/32
            DNS = 10.64.0.1

            [Peer]
            PublicKey = BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBEE=
            AllowedIPs = 0.0.0.0/0
            Endpoint = 192.0.2.10:51820
            """,
            CancellationToken.None);
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            profileStore: profileStore,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SetEnabledAsync(true);

        // Act
        await sut.RunDiagnosticsAsync();
        await WaitForAsync(
            () => sut.Status.Contains("VPN self-test", StringComparison.OrdinalIgnoreCase)
                || sut.Status.Contains("203.0.113.9", StringComparison.Ordinal),
            DefaultCap);

        // Assert
        directory.Verify(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        Assert.DoesNotContain("Turn Use VPN on", sut.Status, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-03")]
    public async Task SupplyProfile_WhenTheEnabledClaimIsThisDevicesOwnEarlierOne_ReclaimsItWithoutTheGrace()
    {
        // Arrange — local-service still shows this device's claim from before
        // an app restart (its listen host is this device's LAN address) but
        // not ready. Nobody else runs the exit: re-claim it now.
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";
        var (sut, directory, tunnel, transport) = NewSupplier(
            conf,
            new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, null),
            ourLanHost: "192.0.2.20");

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert
        directory.Verify(d => d.StoreAsync(conf, It.IsAny<CancellationToken>(), true), Times.Once);
        directory.Verify(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), true, It.IsAny<bool>(), It.IsAny<string?>()), Times.Once);
        tunnel.Verify(t => t.StartAsync(conf, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.IsType<TestOwnRoute.RefusingDialer>(transport.CurrentDialer);
        sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        sut.Dispose();
    }

    [Fact]
    public async Task SupplyProfile_WhenTheEnabledClaimIsAnotherDevices_WaitsInsteadOfClaiming()
    {
        // Arrange — same not-ready claim, but its listen host is not this
        // device's address: wait for the grace as before.
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";
        var (sut, directory, tunnel, _) = NewSupplier(
            conf,
            new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.40", 48732, null),
            ourLanHost: "192.0.2.20");

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert
        directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        sut.Dispose();
    }

    [Fact]
    public async Task SupplyProfile_WhenTheAttachFailsAndLocalServiceReportsItsExitNotReady_StaysOnAndBlocked()
    {
        // Arrange — this device runs its own tunnel and is not attached; the
        // self-test fails at local-service's own exit state. That is not this
        // device's traffic path, so it must not latch Reconnecting. (A full
        // conf, so the conf.local check — this device's own fault — passes.)
        var conf = $"""
            [Interface]
            PrivateKey = {Convert.ToBase64String(new byte[32])}
            Address = 10.64.0.2/32
            DNS = 100.64.0.0

            [Peer]
            PublicKey = {Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray())}
            AllowedIPs = 0.0.0.0/0,::0/0
            Endpoint = 192.0.2.10:51820
            """;
        var (sut, directory, _, transport) = NewSupplier(
            conf,
            new VpnSnapshot(false, false, false, null, null, null, null, null),
            ourLanHost: "192.0.2.20",
            markReady: false);
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(FailedAt("exit.ready", "local-service exit is not ready"));

        // Act
        await sut.SupplyProfileAsync(conf);
        await WaitForAsync(
            () => sut.Status.Contains("local-service reports", StringComparison.Ordinal),
            DefaultCap);

        // Assert
        Assert.True(sut.Enabled);
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
        Assert.Same(FailClosedDialer.Instance, transport.CurrentDialer);
        sut.Dispose();
    }

    [Fact]
    public async Task TransportConnectFailed_OnTheAttachedExit_WhenLocalServiceReportsItsOwnExitState_DoesNotLatch()
    {
        // Arrange
        var ctx = await SupplyExitAsync();
        ctx.Directory.Invocations.Clear();
        ctx.Directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(FailedAt("exit.ready", "local-service exit is not ready"));

        // Act
        await FailDialsAsync(ctx.Transport, 1);
        await WaitForSelfTestToSettleAsync(ctx.Directory);

        // Assert
        ctx.Sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, ctx.Sut.ConnectionState);
        ctx.Sut.Dispose();
    }

    [Fact]
    public async Task TransportConnectFailed_OnTheAttachedExit_WhenItsOwnProxyHopFails_Latches()
    {
        // Arrange — proxy.* goes through this device's tunnel: a real fault.
        var ctx = await SupplyExitAsync();
        ctx.Directory.Invocations.Clear();
        ctx.Directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(FailedAt("proxy.open", "tunnel proxy refused the connection"));

        // Act
        await FailDialsAsync(ctx.Transport, 1);

        // Assert
        await WaitForAsync(() => ctx.Sut.ConnectionState == VpnConnectionState.Reconnecting, DefaultCap);
        ctx.Sut.Dispose();
    }

    [Fact]
    public async Task RunDiagnostics_WhenTheClaimedExitNeverAnswers_EndsOnInUseNotRespondingAtTheBudget()
    {
        // Arrange — 5 Dec: Windows sat on "Running VPN diagnostics…" because
        // the self-test never returned and the timeout was swallowed.
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.Zero));
        var logger = new CapturingLogger();
        var (sut, _) = await NewHangingWatcherAsync(
            time,
            logger,
            new VpnSnapshot(true, true, false, "Good Eel", "192.0.2.10:51820", null, null, null));

        // Act
        await sut.RunDiagnosticsAsync();
        Assert.Equal("Running VPN diagnostics…", sut.Status);
        time.Advance(VpnCoordinator.SelfTestBudget);

        // Assert
        await WaitForAsync(
            () => sut.Status == "VPN exit is in use by Good Eel and is not responding.",
            DefaultCap);
        lock (logger.Warnings)
        {
            Assert.Contains(logger.Warnings, w => w.Contains("did not finish within 25s", StringComparison.Ordinal));
        }

        sut.Dispose();
    }

    [Fact]
    public async Task RunDiagnostics_WithNoLocalService_EndsSayingTheResultsAreIncomplete()
    {
        // Arrange
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 20, 20, 0, TimeSpan.Zero));
        var (sut, directory) = await NewHangingWatcherAsync(
            time,
            new CapturingLogger(),
            new VpnSnapshot(true, true, true, null, "192.0.2.10:51820", "192.0.2.30", 48800, "their-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(FailedAt("connection.local-service", "local-service was not found"));

        // Act
        await sut.RunDiagnosticsAsync();

        // Assert
        await WaitForAsync(() => sut.Status == VpnSelfTestStatus.Incomplete, DefaultCap);
        sut.Dispose();
    }

    [Fact]
    public async Task RunDiagnostics_WhenTheExitIsUnnamed_EndsOnTimedOutAndYieldsToPollsAfterTheHold()
    {
        // Arrange
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.Zero));
        // A watcher that adopted an exit, which then lost its token: the
        // nominal poll line is "VPN is on. Waiting for a tunnel token; …".
        var (sut, directory) = await NewHangingWatcherAsync(
            time,
            new CapturingLogger(),
            new VpnSnapshot(true, true, true, null, "192.0.2.10:51820", "192.0.2.30", 48800, "their-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, null, "192.0.2.10:51820", null, null, null));
        await sut.RefreshAsync();
        Assert.Equal("VPN is on. Waiting for a tunnel token; traffic is blocked.", sut.Status);

        // Act
        await sut.RunDiagnosticsAsync();
        time.Advance(VpnCoordinator.SelfTestBudget);
        await WaitForAsync(() => sut.Status == VpnSelfTestStatus.Incomplete, DefaultCap);
        await sut.RefreshAsync();
        var duringHold = sut.Status;
        time.Advance(VpnCoordinator.DiagnosticResultHold);
        await sut.RefreshAsync();

        // Assert — readable for the hold, then a nominal poll takes the row
        // back; never "Running VPN diagnostics…" again.
        Assert.Equal(VpnSelfTestStatus.Incomplete, duringHold);
        Assert.Equal("VPN is on. Waiting for a tunnel token; traffic is blocked.", sut.Status);
        Assert.DoesNotContain("Running VPN diagnostics", sut.Status, StringComparison.Ordinal);
        sut.Dispose();
    }

    [Fact]
    public async Task RunDiagnostics_WhileAResultIsHeld_APollDoesNotStartAnotherRun_AndAfterTheHoldItDoes()
    {
        // Arrange
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.Zero));
        var (sut, directory) = await NewHangingWatcherAsync(
            time,
            new CapturingLogger(),
            new VpnSnapshot(true, true, true, null, "192.0.2.10:51820", "192.0.2.30", 48800, "their-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, null, "192.0.2.10:51820", null, null, null));
        await sut.RefreshAsync();
        await sut.RunDiagnosticsAsync();
        time.Advance(VpnCoordinator.SelfTestBudget);
        await WaitForAsync(() => sut.Status == VpnSelfTestStatus.Incomplete, DefaultCap);
        var runsBeforeHold = directory.Invocations.Count(i => i.Method.Name == nameof(IVpnDirectory.RunSelfTestAsync));

        // Act — a started run reaches RunSelfTestAsync within a few awaits; give it a bounded moment before counting
        await sut.RefreshAsync();
        await sut.RefreshAsync();
        await Task.Delay(300);
        var runsDuringHold = directory.Invocations.Count(i => i.Method.Name == nameof(IVpnDirectory.RunSelfTestAsync));
        var statusDuringHold = sut.Status;
        time.Advance(VpnCoordinator.DiagnosticResultHold);
        await sut.RefreshAsync();
        var startedAfterHold = false;
        try
        {
            await WaitForAsync(
                () => directory.Invocations.Count(i => i.Method.Name == nameof(IVpnDirectory.RunSelfTestAsync)) > runsBeforeHold,
                DefaultCap);
            startedAfterHold = true;
        }
        catch (Exception)
        {
            startedAfterHold = false;
        }

        // Assert — the held line is not replaced, and no extra run starts, while the hold lasts; after it, one does
        Assert.Equal(runsBeforeHold, runsDuringHold);
        Assert.Equal(VpnSelfTestStatus.Incomplete, statusDuringHold);
        Assert.True(startedAfterHold);
        sut.Dispose();
    }

    [Fact]
    public async Task RunDiagnostics_WhileAResultIsHeld_AQuietConnectFailureProbeStillRuns()
    {
        // Arrange
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.Zero));
        var (sut, directory) = await NewHangingWatcherAsync(
            time,
            new CapturingLogger(),
            new VpnSnapshot(true, true, true, null, "192.0.2.10:51820", "192.0.2.30", 48800, "their-token", ExitCertSha256: TestPin));
        await sut.RefreshAsync();
        await sut.RunDiagnosticsAsync();
        time.Advance(VpnCoordinator.SelfTestBudget);
        await WaitForAsync(() => sut.Status == VpnSelfTestStatus.Incomplete, DefaultCap);
        var runsBefore = directory.Invocations.Count(i => i.Method.Name == nameof(IVpnDirectory.RunSelfTestAsync));

        // Act
        sut.ScheduleSelfTestDiagnostics(quiet: true);
        await WaitForAsync(
            () => directory.Invocations.Count(i => i.Method.Name == nameof(IVpnDirectory.RunSelfTestAsync)) > runsBefore,
            DefaultCap);

        // Assert
        Assert.True(directory.Invocations.Count(i => i.Method.Name == nameof(IVpnDirectory.RunSelfTestAsync)) > runsBefore);
        sut.Dispose();
    }

    [Fact]
    public async Task RunDiagnostics_WhenTheReportComesBack_NamesTheProfileAndHoldsTheResultAgainstThePollUntilTheHoldEnds()
    {
        // Arrange — Client#261: the result names the profile, and the 5 s "VPN is on" poll must not wipe it.
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.Zero));
        var (sut, directory) = await NewHangingWatcherAsync(
            time,
            new CapturingLogger(),
            new VpnSnapshot(true, true, true, "First Possum", "192.0.2.10:51820", "192.0.2.30", 48800, "their-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSelfTestReport(true, true, null, null, "203.0.113.50", "Testville", null, null,
                [new VpnSelfTestHop("egress.probe", true, "203.0.113.50")]));

        // Act
        await sut.RunDiagnosticsAsync();
        await WaitForAsync(() => sut.Status.StartsWith("VPN self-test for First Possum", StringComparison.Ordinal), DefaultCap);
        var result = sut.Status;
        await sut.RefreshAsync();
        time.Advance(TimeSpan.FromMinutes(5));
        await sut.RefreshAsync();
        var afterFiveMinutes = sut.Status;
        time.Advance(VpnCoordinator.DiagnosticResultHold);
        await sut.RefreshAsync();

        // Assert — held for minutes (not the old 5 s), then a nominal poll takes the row back.
        Assert.Contains("egress via VPN is OK", result, StringComparison.Ordinal);
        Assert.Equal(result, afterFiveMinutes);
        Assert.DoesNotContain("VPN self-test", sut.Status, StringComparison.Ordinal);
        sut.Dispose();
    }

    [Fact]
    public async Task RunDiagnostics_WhenTheEgressGuardRefusesTheExit_SaysTheExitIsUpButUnverified_AndNeverBlamesUseVpn()
    {
        // Arrange
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.Zero));
        var (sut, directory) = await NewHangingWatcherAsync(
            time,
            new CapturingLogger(),
            new VpnSnapshot(true, true, true, "First Possum", "192.0.2.10:51820", "192.0.2.30", 48800, "their-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSelfTestReport(false, true, "egress.probe",
                "egress-unverified: no IP echo came back through the VPN proxy: timeout", null, null, null, null,
                [new VpnSelfTestHop("egress.probe", false, "egress-unverified: no IP echo came back")]));

        // Act
        await sut.RunDiagnosticsAsync();
        await WaitForAsync(() => sut.Status.StartsWith("VPN self-test for First Possum", StringComparison.Ordinal), DefaultCap);

        // Assert
        Assert.Contains(VardyParty.Kernel.VpnRefusalText.EgressUnverifiedText, sut.Status, StringComparison.Ordinal);
        Assert.DoesNotContain("egress-unverified", sut.Status, StringComparison.Ordinal);
        Assert.DoesNotContain("turn Use VPN off", sut.Status, StringComparison.OrdinalIgnoreCase);
        sut.Dispose();
    }

    // ---------- Client#261 review: the diagnostics hold ends on the viewer's next action or a real state change ----------

    private static readonly VpnSnapshot HoldReadySnapshot =
        new(true, true, true, "First Possum", "192.0.2.10:51820", "192.0.2.30", 48800, "their-token", ExitCertSha256: TestPin);

    private static VpnSelfTestReport HoldPass() =>
        new(true, true, null, null, "203.0.113.50", "Testville", null, null, [new VpnSelfTestHop("egress.probe", true, "203.0.113.50")]);

    private static VpnSelfTestReport HoldFailure() =>
        new(false, true, "egress.probe", "egress-unverified: no IP echo came back", null, null, null, null,
            [new VpnSelfTestHop("egress.probe", false, "egress-unverified: no IP echo came back")]);

    private async Task<(VpnCoordinator Sut, Mock<IVpnDirectory> Directory, FakeTimeProvider Time)> HeldResultAsync(VpnSelfTestReport report)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.Zero));
        var (sut, directory) = await NewHangingWatcherAsync(time, new CapturingLogger(), HoldReadySnapshot);
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>())).ReturnsAsync(report);
        await sut.RunDiagnosticsAsync();
        await WaitForAsync(() => sut.Status.StartsWith("VPN self-test for First Possum", StringComparison.Ordinal), DefaultCap);
        await sut.RefreshAsync();
        Assert.StartsWith("VPN self-test for First Possum", sut.Status, StringComparison.Ordinal); // held against the poll
        return (sut, directory, time);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HeldDiagnosticsLine_EndsWhenUseVpnIsToggled_PassOrFail(bool pass)
    {
        // Arrange
        var (sut, _, _) = await HeldResultAsync(pass ? HoldPass() : HoldFailure());

        // Act
        await sut.SetEnabledAsync(true);
        await sut.RefreshAsync();

        // Assert — well inside the 10 minutes, the next poll paints the nominal line.
        Assert.DoesNotContain("VPN self-test", sut.Status, StringComparison.Ordinal);
        sut.Dispose();
    }

    [Fact]
    public async Task HeldDiagnosticsLine_IsReplacedByANewRun()
    {
        // Arrange
        var (sut, directory, _) = await HeldResultAsync(HoldPass());
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HoldFailure());

        // Act
        await sut.RunDiagnosticsAsync();
        await WaitForAsync(() => sut.Status.Contains(" failed at egress.probe", StringComparison.Ordinal), DefaultCap);

        // Assert
        Assert.DoesNotContain("egress via VPN is OK", sut.Status, StringComparison.Ordinal);
        sut.Dispose();
    }

    [Fact]
    public async Task HeldDiagnosticsLine_EndsOnARealStateChange_AndTheReturnIsPaintedNotStale()
    {
        // Arrange
        var (sut, directory, _) = await HeldResultAsync(HoldPass());

        // Act — the exit loses its token (a real state change), then comes back, all inside the 10 minutes.
        sut.SetEnabledState(false, "VPN exit is not available.");
        var duringDrop = sut.Status;
        sut.SetEnabledState(true, "VPN is on. Exit is First Possum.");
        var afterReturn = sut.Status;

        // Assert
        Assert.Equal("VPN exit is not available.", duringDrop);
        Assert.Equal("VPN is on. Exit is First Possum.", afterReturn);
        sut.Dispose();
    }

    [Fact]
    public async Task QuietHealthProbe_ThatFindsNothingWrong_NeverArmsTheHold()
    {
        // Arrange
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.Zero));
        var (sut, directory) = await NewHangingWatcherAsync(time, new CapturingLogger(), HoldReadySnapshot);
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>())).ReturnsAsync(HoldPass());

        // Act
        sut.ScheduleSelfTestDiagnostics(quiet: true);
        await WaitForSelfTestToSettleAsync(directory);
        var afterProbe = sut.Status;
        sut.SetEnabledState(true, "VPN is on. Exit is First Possum.");

        // Assert — the quiet probe left the row alone and the next poll text is painted at once.
        Assert.DoesNotContain("VPN self-test", afterProbe, StringComparison.Ordinal);
        Assert.Equal("VPN is on. Exit is First Possum.", sut.Status);
        sut.Dispose();
    }
    [Fact]
    public async Task RunDiagnostics_WhenDiagnoseIsPressedWhileARunIsFinishing_StartsAnotherRunAndNeverSaysItDidNotFinish()
    {
        // Arrange — first self-test hangs until the 25s budget; a second
        // Diagnose arrives while that run is still in flight. The follow-up
        // must not be dropped, and must never paint "did not finish".
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.Zero));
        var (sut, directory) = await NewHangingWatcherAsync(
            time,
            new CapturingLogger(),
            new VpnSnapshot(true, true, true, null, "192.0.2.10:51820", "192.0.2.30", 48800, "their-token", ExitCertSha256: TestPin));
        var calls = 0;
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    return HangSelfTestAsync(ct);
                }

                return Task.FromResult(OkSelfTest());
            });
        var ending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.DiagnosticsRunEnding = () =>
        {
            // Second press in the finally window, after this run has served
            // the first press and before the in-flight slot is released.
            if (ending.TrySetResult())
            {
                _ = sut.RunDiagnosticsAsync();
            }
        };

        // Act
        await sut.RunDiagnosticsAsync();
        await WaitForAsync(() => sut.Status == "Running VPN diagnostics…", DefaultCap);
        time.Advance(VpnCoordinator.SelfTestBudget);
        await WaitForAsync(
            () => sut.Status.Contains("203.0.113.50", StringComparison.Ordinal),
            DefaultCap);

        // Assert
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.DoesNotContain("did not finish", sut.Status, StringComparison.Ordinal);
        Assert.DoesNotContain("Running VPN diagnostics", sut.Status, StringComparison.Ordinal);
        sut.Dispose();
    }

    [Fact]
    public async Task RunDiagnostics_WhenLocalServiceGivesNoReport_EndsOnATerminalLine()
    {
        // Arrange
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.Zero));
        var (sut, directory) = await NewHangingWatcherAsync(
            time,
            new CapturingLogger(),
            new VpnSnapshot(false, true, false, null, null, null, null, null));
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((VpnSelfTestReport)null!);

        // Act
        await sut.RunDiagnosticsAsync();

        // Assert
        await WaitForAsync(
            () => sut.Status == VpnSelfTestStatus.Incomplete,
            DefaultCap);
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-LIFE-01")]
    public async Task SetForeground_False_WhenThisDeviceIsTheAttachedExit_StopsTheOwnTunnelReleasesTheClaimAndKeepsTheSwitch()
    {
        // Arrange — Jon, 6 Dec 2026: when the Android client goes to the
        // background the tunnel process is ended and the stream is stopped.
        // Use VPN stays on (lifecycle pause, not a user switch-off).
        var ctx = await SupplyExitAsync();
        ctx.Directory.Invocations.Clear();
        ctx.Exit.Invocations.Clear();
        ctx.Tunnel.Invocations.Clear();

        // Act
        await ctx.Sut.SetForegroundAsync(false);

        // Assert
        ctx.Directory.Verify(d => d.DisableOwnClaimAsync(It.Is<string>(s => !string.IsNullOrEmpty(s)), It.IsAny<CancellationToken>()), Times.Once);
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.Once);
        ctx.Exit.Verify(e => e.StopAsync(), Times.Once);
        Assert.IsType<FailClosedDialer>(ctx.Transport.CurrentDialer);
        Assert.True(ctx.Sut.Enabled);
        Assert.Equal(VpnConnectionState.Reconnecting, ctx.Sut.ConnectionState);
        Assert.Equal("VPN is on. Paused while the app is in the background.", ctx.Sut.Status);
        ctx.Sut.Dispose();
    }

    [Fact]
    public async Task SetForeground_False_PollsNeverReattachTheExit()
    {
        // Arrange
        var ctx = await SupplyExitAsync();
        await ctx.Sut.SetForegroundAsync(false);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, true, false, null, null, null, null, null, ReleaseReason: "owner-released"));
        ctx.Directory.Invocations.Clear();
        ctx.Exit.Invocations.Clear();
        ctx.Tunnel.Invocations.Clear();

        // Act
        await ctx.Sut.RefreshAsync();
        await ctx.Sut.RefreshAsync();

        // Assert
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        ctx.Directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        ctx.Exit.Verify(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        ctx.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.True(ctx.Sut.Enabled);
        Assert.Equal(VpnConnectionState.Reconnecting, ctx.Sut.ConnectionState);
        Assert.Equal("VPN is on. Paused while the app is in the background.", ctx.Sut.Status);
        ctx.Sut.Dispose();
    }

    [Fact]
    public async Task SetForeground_True_WhenTheExitIsFree_ReattachesWithoutTakingOver()
    {
        // Arrange
        var ctx = await SupplyExitAsync();
        await ctx.Sut.SetForegroundAsync(false);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, true, false, null, null, null, null, null));
        ctx.Directory.Invocations.Clear();

        // Act
        ctx.Tunnel.Invocations.Clear();

        // Act — resume itself restarts the tunnel and re-attaches.
        await ctx.Sut.SetForegroundAsync(true);

        // Assert
        ctx.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), false), Times.Once);
        ctx.Directory.Verify(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), false, It.IsAny<bool>(), It.IsAny<string?>()), Times.Once);
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), true), Times.Never);
        ctx.Directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), true, It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        Assert.IsType<TestOwnRoute.RefusingDialer>(ctx.Transport.CurrentDialer);
        ctx.Sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, ctx.Sut.ConnectionState);
        ctx.Sut.Dispose();
    }

    [Fact]
    public async Task SetForeground_True_WhenAnotherDeviceHoldsTheLiveExit_NeverTakesItOver()
    {
        // Arrange
        var ctx = await SupplyExitAsync();
        await ctx.Sut.SetForegroundAsync(false);
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, "their-token", ExitCertSha256: TestPin));
        ctx.Directory.Invocations.Clear();

        // Act
        await ctx.Sut.SetForegroundAsync(true);
        await ctx.Sut.RefreshAsync();

        ctx.Tunnel.Invocations.Clear();

        // Act
        await ctx.Sut.SetForegroundAsync(true);

        // Assert — adopt the live exit (one key, one session), never claim
        // it, and do not start a second tunnel on the same Mullvad key.
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        ctx.Directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        ctx.Directory.Verify(d => d.DisableAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        ctx.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.IsType<RemoteExitProxyDialer>(ctx.Transport.CurrentDialer);
        Assert.Equal("VPN is on. Using another device's exit: Red Kite.", ctx.Sut.Status);
        Assert.True(ctx.Sut.Enabled);
        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-LIFE-01")]
    public async Task SetForeground_False_WhenStandalone_StopsTheOwnTunnelAndKeepsTheSwitch()
    {
        // Arrange — this device was on its own tunnel with no local-service.
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found.")));
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SupplyProfileAsync(conf);
        Assert.Equal("VPN is on (this device).", sut.Status);
        Assert.IsType<TestOwnRoute.RefusingDialer>(transport.CurrentDialer);
        tunnel.Invocations.Clear();

        // Act
        await sut.SetForegroundAsync(false);

        // Assert
        tunnel.Verify(t => t.StopAsync(), Times.Once);
        directory.Verify(d => d.DisableAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
        Assert.True(sut.Enabled);
        Assert.Equal("VPN is on. Paused while the app is in the background.", sut.Status);
    }

    [Fact]
    [Trait("Protocol", "CLI-LIFE-02")]
    public async Task SetForeground_True_WhenTheBackgroundReleaseNeverReachedLocalService_ReclaimsItsOwnClaimAtOnce()
    {
        // Arrange — DisableAsync failed on the way to the background, so
        // local-service still shows this device's own claim (its listen host
        // is this device's LAN address), not live, no token.
        var ctx = await SupplyExitAsync();
        ctx.Directory.Setup(d => d.DisableAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ThrowsAsync(new HttpRequestException("network unreachable"));
        ctx.Exit.Setup(e => e.SelectHost("http://192.0.2.10:8756")).Returns("192.0.2.20");
        await ctx.Sut.SetForegroundAsync(false);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, null));
        ctx.Directory.Setup(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), true))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        ctx.Directory.Setup(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), true, It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(Snapshot(enabled: true, token: "tunnel-token"));
        ctx.Directory.Invocations.Clear();
        ctx.Tunnel.Invocations.Clear();

        // Act
        await ctx.Sut.SetForegroundAsync(true);

        // Assert — re-claimed with takeover, tunnel started once, no
        // "in use on another device" fail-closed row.
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), true), Times.Once);
        ctx.Directory.Verify(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), true, It.IsAny<bool>(), It.IsAny<string?>()), Times.Once);
        ctx.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.IsType<TestOwnRoute.RefusingDialer>(ctx.Transport.CurrentDialer);
        ctx.Sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, ctx.Sut.ConnectionState);
        Assert.DoesNotContain("in use on another device", ctx.Sut.Status, StringComparison.Ordinal);
        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-LIFE-01")]
    public async Task SupplyProfile_WhenTheAppIsInTheBackground_NeverStartsTheTunnelOrClaimsTheExit()
    {
        // Arrange — Use VPN on, then Home: SetForegroundAsync(false) wins the
        // race and SupplyProfileAsync only gets the gate afterwards.
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";
        var (sut, directory, tunnel, transport) = NewSupplier(
            conf,
            new VpnSnapshot(false, false, false, null, null, null, null, null),
            ourLanHost: "192.0.2.20");
        await sut.SetForegroundAsync(false);

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert
        tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        Assert.True(sut.Enabled);
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
        Assert.Equal("VPN is on. Paused while the app is in the background.", sut.Status);
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-LIFE-01")]
    public async Task SetForeground_False_AWatcherWhoseExitIsReleased_DoesNotBecomeTheExit()
    {
        // Arrange — a device that could supply is watching another device's
        // exit; the app goes to the background; then that exit is released.
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("tv-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.30", 48800, "their-token", ExitCertSha256: TestPin));
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => HangSelfTestAsync(ct));
        var opened = 0;
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => opened++)
            .Returns(Task.CompletedTask);
        carrier.SetupGet(c => c.IsConnected).Returns(() => opened > 0);
        carrier.Setup(c => c.Serves("192.0.2.30", 48800, It.IsAny<string>())).Returns(() => opened > 0);
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        var profileStore = new InMemoryVpnProfileStore();
        await profileStore.SaveAsync(conf);
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            profileStore: profileStore,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SetEnabledAsync(true);
        Assert.IsType<RemoteExitProxyDialer>(transport.CurrentDialer);
        await sut.SetForegroundAsync(false);
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(
                false, true, false, null, null, null, null, null,
                ReleaseReason: "owner-gone",
                ReleasedAtUtc: new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.Zero)));

        // Act
        await sut.RefreshAsync();

        // Assert — Use VPN stays on, traffic is blocked, nothing is claimed.
        directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.True(sut.Enabled);
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
        Assert.Equal("VPN is on. Paused while the app is in the background.", sut.Status);
    }

    private static VpnSelfTestReport FailedAt(string hop, string error) =>
        new(false, false, hop, error, null, null, null, null, [new VpnSelfTestHop(hop, false, error)]);

    /// <summary>
    /// A device that can supply, with local-service at 192.0.2.10:8756 showing
    /// <paramref name="existing"/>, whose LAN address for it is
    /// <paramref name="ourLanHost"/>. Store / Enable answer with or without takeover.
    /// </summary>
    private static (VpnCoordinator Sut, Mock<IVpnDirectory> Directory, Mock<IVpnTunnelProgram> Tunnel, VpnClientTransport Transport) NewSupplier(
        string conf,
        VpnSnapshot existing,
        string ourLanHost,
        bool markReady = true)
    {
        var fixture = AutoMoqFixture.Create();
        var directory = fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        directory.Setup(d => d.StoreAsync(conf, It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        directory.Setup(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(Snapshot(enabled: true, token: "tunnel-token"));
        directory.Setup(d => d.MarkReadyAsync(true, "tunnel-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(markReady);
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => HangSelfTestAsync(ct));
        var exit = fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), "http://192.0.2.10:8756", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, TestPin));
        exit.Setup(e => e.SelectHost("http://192.0.2.10:8756")).Returns(ourLanHost);
        var carrier = fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        carrier.SetupGet(c => c.IsConnected).Returns(true); // LocalService's carrier comes up
        var tunnel = fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var transport = new VpnClientTransport();
        var sut = new VpnCoordinator(
            directory.Object,
            exit.Object,
            carrier.Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        return (sut, directory, tunnel, transport);
    }

    /// <summary>
    /// A watcher (cannot supply) on <paramref name="time"/> whose local-service
    /// shows <paramref name="snapshot"/> and whose self-test never returns.
    /// </summary>
    private static async Task<(VpnCoordinator Sut, Mock<IVpnDirectory> Directory)> NewHangingWatcherAsync(
        TimeProvider time,
        ILogger<VpnCoordinator> logger,
        VpnSnapshot snapshot)
    {
        var fixture = AutoMoqFixture.Create();
        var directory = fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("tv-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(snapshot);
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => HangSelfTestAsync(ct));
        var sut = new VpnCoordinator(
            directory.Object,
            fixture.GetMock<IVpnExitHost>().Object,
            fixture.GetMock<IVpnCarrierHost>().Object,
            fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false, canPromptForProfile: false),
            logger,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SetEnabledAsync(true);
        await sut.RefreshAsync();
        return (sut, directory);
    }

    private sealed class ThrowingDialer(Exception failure) : IVpnDialer
    {
        public Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken) =>
            Task.FromException<Stream>(failure);
    }

    private sealed class SucceedingDialer : IVpnDialer
    {
        public Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new MemoryStream());
    }

    /// <summary>The cap for every wait on a condition that must become true. A pass returns the moment the condition holds; only a failing test waits this long.</summary>
    private static readonly TimeSpan DefaultCap = TimeSpan.FromSeconds(30);

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.True(condition(), "condition was not met before timeout");
    }

    [Fact]
    public async Task Refresh_WhenWatchingClientSeesRemoteExit_ActivatesAndClearsClientTransport()
    {
        // Arrange
        var enabled = true;
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("tv-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => enabled
                ? new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin)
                : Snapshot(enabled: false, token: null));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();
        var activeWhenOn = transport.IsActive;
        enabled = false;
        await sut.RefreshAsync();
        var activeWhenOff = transport.IsActive;

        // Assert
        Assert.True(activeWhenOn);
        Assert.False(activeWhenOff);
    }

    [Fact]
    public async Task RemoteExitProxyDialer_AuthenticatesAndRelaysPayloadWithoutOverReading()
    {
        // Arrange
        var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        var dialer = new OriginDialer(((IPEndPoint)origin.LocalEndpoint).Port);
        await using var proxy = VpnExitProxy.Start(IPAddress.Loopback, 0, "tunnel-token", dialer);
        var endpoint = proxy.LocalEndpoint;
        var remoteDialer = new RemoteExitProxyDialer(endpoint.Address.ToString(), endpoint.Port, Token("tunnel-token"), proxy.CertSha256);

        // Act
        await using var tunnelStream = await remoteDialer.DialAsync("stream.example", 443, CancellationToken.None);
        using var accepted = await origin.AcceptTcpClientAsync();
        await accepted.GetStream().WriteAsync(Encoding.ASCII.GetBytes("TLS-SERVER-HELLO"));
        var reply = new byte[16];
        var read = await tunnelStream.ReadAsync(reply);

        // Assert
        Assert.Equal("stream.example", dialer.Host);
        Assert.Equal(443, dialer.Port);
        Assert.Equal("TLS-SERVER-HELLO", Encoding.ASCII.GetString(reply, 0, read));
        origin.Stop();
    }

    [Fact]
    public async Task ExitProxy_DoesNotPutTheBearerOnTheWireInClearText()
    {
        // Arrange
        var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        var dialer = new OriginDialer(((IPEndPoint)origin.LocalEndpoint).Port);
        await using var proxy = VpnExitProxy.Start(IPAddress.Loopback, 0, "the-secret-bearer", dialer);
        var captured = new MemoryStream();
        var relay = new TcpListener(IPAddress.Loopback, 0);
        relay.Start();
        var relayPort = ((IPEndPoint)relay.LocalEndpoint).Port;
        var relayTask = Task.Run(async () =>
        {
            using var incoming = await relay.AcceptTcpClientAsync();
            using var outgoing = new TcpClient();
            await outgoing.ConnectAsync(IPAddress.Loopback, proxy.LocalEndpoint.Port);
            var a = incoming.GetStream();
            var b = outgoing.GetStream();
            async Task CopyRecordAsync(Stream from, Stream to)
            {
                var buffer = new byte[4096];
                while (true)
                {
                    var read = await from.ReadAsync(buffer);
                    if (read <= 0)
                    {
                        return;
                    }

                    lock (captured)
                    {
                        captured.Write(buffer, 0, read);
                    }

                    await to.WriteAsync(buffer.AsMemory(0, read));
                    await to.FlushAsync();
                }
            }

            await Task.WhenAny(CopyRecordAsync(a, b), CopyRecordAsync(b, a));
        });

        // Act
        var remote = new RemoteExitProxyDialer("127.0.0.1", relayPort, Token("the-secret-bearer"), proxy.CertSha256);
        await using var tunnel = await remote.DialAsync("stream.example", 443, CancellationToken.None);
        await Task.Delay(300);
        byte[] copy;
        lock (captured)
        {
            copy = captured.ToArray();
        }

        // Assert
        var wire = Encoding.ASCII.GetString(copy);
        Assert.DoesNotContain("the-secret-bearer", wire, StringComparison.Ordinal);
        Assert.DoesNotContain("Proxy-Authorization", wire, StringComparison.Ordinal);
        origin.Stop();
        relay.Stop();
    }

    [Fact]
    public async Task RemoteExitProxyDialer_WhenTheFingerprintDoesNotMatch_RefusesToSendCredentials()
    {
        // Arrange
        var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        var dialer = new OriginDialer(((IPEndPoint)origin.LocalEndpoint).Port);
        await using var proxy = VpnExitProxy.Start(IPAddress.Loopback, 0, "the-secret-bearer", dialer);
        var wrong = new string('0', 64);
        var remote = new RemoteExitProxyDialer(
            proxy.LocalEndpoint.Address.ToString(),
            proxy.LocalEndpoint.Port,
            Token("the-secret-bearer"),
            wrong);

        // Act
        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => remote.DialAsync("stream.example", 443, CancellationToken.None));

        // Assert
        Assert.True(error is AuthenticationException or IOException, error.GetType().Name + ": " + error.Message);
        origin.Stop();
    }

    [Fact]
    public async Task HttpConnectTunnel_ReadsHeadersExactlyAndLeavesPayloadIntact()
    {
        // Arrange
        var raw = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\nX-Extra: yes\r\n\r\nPAYLOAD-BYTES");
        using var stream = new MemoryStream(raw);

        // Act
        var status = await HttpConnectTunnel.ReadStatusLineAndDrainHeadersAsync(stream, CancellationToken.None);
        var rest = new byte[13];
        var read = await stream.ReadAsync(rest);

        // Assert
        Assert.Equal("HTTP/1.1 200 Connection Established", status);
        Assert.Equal("PAYLOAD-BYTES", Encoding.ASCII.GetString(rest, 0, read));
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-02")]
    public async Task ConnectionState_ForAWatcher_GoesConnectedReconnectingConnectedOff_RaisingChangedEachTime()
    {
        // Arrange
        var (sut, transport, directory, _) = NewAdoptedWatcher();
        var log = new StateLog(sut);
        // Use VPN is saved On but no exit is adopted yet: wants VPN, so not Off (blocked, and it says so).
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);

        // Act — complete snapshot, then the exit loses its token, then it returns, then the user turns VPN off.
        await sut.RefreshAsync();
        var beforeProof = sut.ConnectionState;
        sut.MarkRouteVerified();
        var afterAdopt = sut.ConnectionState;
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, null));
        await sut.RefreshAsync();
        var afterDrop = sut.ConnectionState;
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        await sut.RefreshAsync();
        sut.MarkRouteVerified();
        var afterReturn = sut.ConnectionState;
        await sut.SetEnabledAsync(false);

        // Assert — every transition was announced, in order.
        Assert.Equal(VpnConnectionState.Reconnecting, beforeProof);
        Assert.Equal(VpnConnectionState.Connected, afterAdopt);
        Assert.Equal(VpnConnectionState.Reconnecting, afterDrop);
        Assert.Equal(VpnConnectionState.Connected, afterReturn);
        Assert.Equal(VpnConnectionState.Off, sut.ConnectionState);
        Assert.Equal(
            [VpnConnectionState.Reconnecting, VpnConnectionState.Connected, VpnConnectionState.Reconnecting, VpnConnectionState.Connected, VpnConnectionState.Off],
            log.Transitions());
        Assert.False(transport.IsActive);
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-FC-01")]
    [Trait("Protocol", "CLI-ST-02")]
    public async Task ConnectionState_WhenTheFailClosedDialerIsInstalled_IsReconnectingAlready()
    {
        // Arrange — the event must never precede the block: when a subscriber
        // sees Reconnecting, traffic is already refused.
        var (sut, transport, directory, _) = NewAdoptedWatcher();
        await sut.RefreshAsync();
        var dialerWhenAnnounced = new List<(VpnConnectionState State, bool Blocked)>();
        sut.Changed += () => dialerWhenAnnounced.Add((sut.ConnectionState, transport.CurrentDialer is FailClosedDialer));
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, null));

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.NotEmpty(dialerWhenAnnounced);
        Assert.All(dialerWhenAnnounced, entry =>
        {
            Assert.Equal(VpnConnectionState.Reconnecting, entry.State);
            Assert.True(entry.Blocked);
        });
        sut.Dispose();
    }

    [Fact]
    public async Task ConnectionState_WhenAnAdoptedDevicesDirectoryErrorsAfterItsRouteWasDropped_StaysReconnecting()
    {
        // Arrange — adopted, then the exit loses its token (route dropped, blocked)...
        var (sut, _, directory, _) = NewAdoptedWatcher();
        await sut.RefreshAsync();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, null));
        await sut.RefreshAsync();
        var log = new StateLog(sut);

        // Act — ...and then the directory itself cannot be read.
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network unreachable"));
        await sut.RefreshAsync();

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
        Assert.Equal("VPN is on. Exit check failed; traffic is blocked.", sut.Status);
        Assert.DoesNotContain(VpnConnectionState.Connected, log.Transitions());
        Assert.DoesNotContain(VpnConnectionState.Off, log.Transitions());
        sut.Dispose();
    }

    [Fact]
    public async Task ConnectionState_ForANeverAdoptedDevice_IsNeverReconnecting()
    {
        // Arrange — direct by definition: no incomplete snapshot or directory
        // error may make it "reconnecting".
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, null));
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        var log = new StateLog(sut);

        // Act
        await sut.RefreshAsync();
        var afterIncomplete = sut.ConnectionState;
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network unreachable"));
        await sut.RefreshAsync();

        // Assert
        Assert.Equal(VpnConnectionState.Off, afterIncomplete);
        Assert.Equal(VpnConnectionState.Off, sut.ConnectionState);
        Assert.False(transport.IsActive);
        Assert.DoesNotContain(VpnConnectionState.Reconnecting, log.Transitions());
    }

    [Fact]
    public async Task ConnectionState_WhenTheExitDeviceDirectoryBlips_StaysConnected()
    {
        // Arrange — the exit's own tunnel keeps serving, so nothing is reconnecting.
        var ctx = await SupplyExitAsync();
        ctx.Sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, ctx.Sut.ConnectionState);
        var log = new StateLog(ctx.Sut);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network unreachable"));

        // Act
        await ctx.Sut.RefreshAsync();

        // Assert
        ctx.Sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, ctx.Sut.ConnectionState);
        Assert.DoesNotContain(VpnConnectionState.Reconnecting, log.Transitions());
        ctx.Sut.Dispose();
    }

    [Fact]
    public async Task ConnectionState_WhenTheExitOwnerIsDisplaced_IsReconnectingWithTheBlockInstalled()
    {
        // Arrange
        // Another device's live exit that this device cannot reach yet.
        var ctx = await SupplyExitAsync();
        var log = new StateLog(ctx.Sut);
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        ctx.Carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("exit unreachable"));
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Red Kite", "192.0.2.12:51820", "10.1.2.3", 4000, "their-token", ExitCertSha256: TestPin));

        // Act
        await ctx.Sut.RefreshAsync();

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, ctx.Sut.ConnectionState);
        Assert.IsType<FailClosedDialer>(ctx.Transport.CurrentDialer);
        Assert.Equal([VpnConnectionState.Reconnecting], log.Transitions());
        ctx.Sut.Dispose();
    }

    [Fact]
    public async Task ConnectionState_WhenTheTunnelCrashes_IsReconnectingWhileBlockedAndConnectedAfterTheRestart()
    {
        // Arrange
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found.")));
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        var starts = 0;
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref starts))
            .Returns(Task.CompletedTask);
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SupplyProfileAsync(conf);
        sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        var blockedWhenReconnecting = new List<bool>();
        sut.Changed += () =>
        {
            if (sut.ConnectionState == VpnConnectionState.Reconnecting)
            {
                lock (blockedWhenReconnecting)
                {
                    blockedWhenReconnecting.Add(transport.CurrentDialer is FailClosedDialer);
                }
            }
        };
        var log = new StateLog(sut);

        // Act
        log.Mark(); // anything announced before this belongs to the supply work, not to the crash
        tunnel.Raise(t => t.ExitedUnexpectedly += null);
        // The restart is finished once the tunnel has started again and the real route replaced the
        // fail-closed one. Only a dial that gets through after that may mark the route verified; an
        // earlier mark would race the restart and announce an extra Connected. Waits are on those
        // conditions with a generous cap, never on elapsed time.
        await WaitForAsync(
            () => Volatile.Read(ref starts) >= 2 && transport.CurrentDialer is TestOwnRoute.RefusingDialer,
            DefaultCap);
        await WaitForAsync(
            () =>
            {
                sut.MarkRouteVerified(); // a dial got through once the route is back
                return sut.ConnectionState == VpnConnectionState.Connected;
            },
            DefaultCap);

        // The tunnel stage monitor (started while the profile was supplied) announces stage moves on its own
        // thread, so a Connected announcement can still arrive just after Mark() and before the crash is handled
        // (found by tracing the stack of the extra Connected: MonitorTunnelStagesAsync -> SetTunnelStage; not the
        // crash path, so not a production ordering fault, #255 item 4). The crash itself starts at the first
        // Reconnecting: from there on, exactly Reconnecting then Connected is announced and nothing else.
        var afterTheCrash = log.TransitionsSinceMark().SkipWhile(s => s != VpnConnectionState.Reconnecting).ToList();

        // Assert
        Assert.Equal(2, starts);
        Assert.Equal([VpnConnectionState.Reconnecting, VpnConnectionState.Connected], afterTheCrash);
        // Traffic is blocked as soon as the crash is seen. Once the restart installs the
        // real route the chip still reads reconnecting (verifying traffic) until a dial
        // proves it, so only the first reconnecting notifications must be blocked.
        Assert.NotEmpty(blockedWhenReconnecting);
        Assert.True(blockedWhenReconnecting[0]);
        Assert.IsType<TestOwnRoute.RefusingDialer>(transport.CurrentDialer);
    }

    [Fact]
    public async Task ConnectionState_WhenAnExitOwnerTurnsVpnOff_IsOff()
    {
        // Arrange
        var ctx = await SupplyExitAsync();
        var log = new StateLog(ctx.Sut);

        // Act
        await ctx.Sut.SetEnabledAsync(false);

        // Assert
        Assert.Equal(VpnConnectionState.Off, ctx.Sut.ConnectionState);
        Assert.Equal([VpnConnectionState.Off], log.Transitions());
        ctx.Sut.Dispose();
    }

    [Fact]
    public async Task Refresh_WhenTheExitsTokenChanges_TheWatcherReAdoptsItOnTheNextPoll()
    {
        // Arrange — a watcher is routed through exit A; the household swaps the profile,
        // so the directory now advertises exit B with a new token.
        var (sut, transport, directory, carrier) = NewAdoptedWatcher();
        await sut.RefreshAsync();
        var before = transport.CurrentDialer;
        carrier.Setup(c => c.Serves("192.0.2.30", 48800, It.IsAny<string>())).Returns(false);
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, "new-token", ExitCertSha256: TestPin));

        // Act
        await sut.RefreshAsync();

        // Assert — the carrier reconnects to the new exit and the route is replaced.
        carrier.Verify(
            c => c.StartAsync(
                It.Is<VpnCarrierRequest>(r => r.TunnelToken == "new-token" && r.ListenPort == 48800),
                It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.IsType<RemoteExitProxyDialer>(transport.CurrentDialer);
        Assert.NotSame(before, transport.CurrentDialer);
        sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        Assert.Equal("VPN is on. Using another device's exit: Red Kite.", sut.Status);
        sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-02")]
    public async Task Refresh_WhenAClaimGoesLiveAfterTheOwnerStopped_ADeviceThatDoesNotKeepTheKeyStandsDown()
    {
        // Arrange — this device owned the exit, then another device claimed
        // it without a token yet (not live: this device keeps its own tunnel
        // and drops only the exit role), then that claim completes.
        var ctx = await SupplyExitAsync();
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, null));
        ctx.Tunnel.Invocations.Clear();
        await ctx.Sut.RefreshAsync();
        Assert.Same(FailClosedDialer.Instance, ctx.Transport.CurrentDialer);
        ctx.Directory.Invocations.Clear();
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, "new-token", ExitCertSha256: TestPin));

        // Act
        await ctx.Sut.RefreshAsync();

        // Assert — a device that does not keep the key (not a focused
        // Android) never takes the live exit over and, one key one session,
        // stops its own tunnel and routes through that exit.
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.Once);
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        ctx.Directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        Assert.NotSame(FailClosedDialer.Instance, ctx.Transport.CurrentDialer);
        Assert.IsNotType<TestOwnRoute.RefusingDialer>(ctx.Transport.CurrentDialer);
        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-04")]
    public async Task Refresh_WhenAClaimGoesLiveAfterTheOwnerDetached_AFocusedKeyHolderKeepsItsTunnelAndTakesTheClaimBack()
    {
        // Arrange — a focused Android on its own tunnel keeps the shared key.
        // Another device claims the exit (not live yet: this device detaches
        // and keeps its tunnel), then that claim goes live.
        var ctx = await SupplyExitAsync(supply: new FixedVpnSupplyGate(true, false, keepsKeyWhileFocused: true));
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, null));
        await ctx.Sut.RefreshAsync();
        var ownRoute = ctx.Transport.CurrentDialer;
        Assert.IsType<TestOwnRoute.RefusingDialer>(ownRoute);
        ctx.Tunnel.Invocations.Clear();
        ctx.Directory.Invocations.Clear();
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, "new-token", ExitCertSha256: TestPin));
        ctx.Directory.Setup(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), true))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        ctx.Directory.Setup(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), true, true, It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(Snapshot(enabled: true, token: "tunnel-token"));

        // Act
        await ctx.Sut.RefreshAsync();

        // Assert — the tunnel is never stopped for local-service state, and
        // the claim is taken back so the other device is no longer the exit.
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.Never);
        ctx.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), true), Times.Once);
        ctx.Directory.Verify(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), true, true, It.IsAny<string?>()), Times.Once);
        Assert.Same(ownRoute, ctx.Transport.CurrentDialer);
        ctx.Sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Reconnecting, ctx.Sut.ConnectionState); // exit again, carrier not up yet
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(true);
        Assert.Equal(VpnConnectionState.Connected, ctx.Sut.ConnectionState);
        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-04")]
    public async Task Refresh_AFocusedKeyHolderDisplacedAsTheAttachedExit_KeepsItsTunnelAndTakesTheClaimBack()
    {
        // Arrange — a focused Android is the attached exit; another device
        // takes the claim over and its exit goes live.
        var ctx = await SupplyExitAsync(supply: new FixedVpnSupplyGate(true, false, keepsKeyWhileFocused: true));
        var ownRoute = ctx.Transport.CurrentDialer;
        Assert.IsType<TestOwnRoute.RefusingDialer>(ownRoute);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, "their-token", ExitCertSha256: TestPin));
        ctx.Directory.Setup(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), true))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        ctx.Directory.Setup(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), true, true, It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(Snapshot(enabled: true, token: "tunnel-token"));
        ctx.Tunnel.Invocations.Clear();
        ctx.Directory.Invocations.Clear();

        // Act — the tick that sees the claim gone takes it back.
        await ctx.Sut.RefreshAsync();

        // Assert
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.Never);
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), true), Times.Once);
        ctx.Directory.Verify(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), true, true, It.IsAny<string?>()), Times.Once);
        ctx.Carrier.Verify(
            c => c.StartAsync(It.Is<VpnCarrierRequest>(r => r.TunnelToken == "their-token"), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Same(ownRoute, ctx.Transport.CurrentDialer);
        ctx.Sut.MarkRouteVerified(); // a dial got through the route
        Assert.Equal(VpnConnectionState.Connected, ctx.Sut.ConnectionState);
        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-02")]
    public async Task Refresh_AnotherDeviceWhileTheKeyHolderIsFocused_StandsDownThenTakesTheExitOnceItIsReleased()
    {
        // Arrange — this is the other device (Windows: does not keep the key).
        // It was the exit; the focused TV took the claim back and is live.
        var ctx = await SupplyExitAsync();
        ctx.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, "tv-token", ExitCertSha256: TestPin));
        ctx.Directory.Setup(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        ctx.Directory.Setup(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(Snapshot(enabled: true, token: "tunnel-token"));
        ctx.Tunnel.Invocations.Clear();
        ctx.Directory.Invocations.Clear();

        // Act 1 — the TV is focused and holds the claim.
        await ctx.Sut.RefreshAsync();
        await ctx.Sut.RefreshAsync();

        // Assert 1 — it stops its own tunnel, never claims, routes via the TV.
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.Once);
        ctx.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        ctx.Directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        Assert.IsNotType<TestOwnRoute.RefusingDialer>(ctx.Transport.CurrentDialer);
        Assert.True(ctx.Sut.Enabled);

        // Act 2 — the TV goes to the background and releases the claim.
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, true, false, null, null, null, null, null));
        await ctx.Sut.RefreshAsync();

        // Assert 2 — now it becomes the exit, without takeover.
        ctx.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), false), Times.Once);
        ctx.Directory.Verify(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), false, It.IsAny<bool>(), It.IsAny<string?>()), Times.Once);
        ctx.Directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), true, It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        Assert.IsType<TestOwnRoute.RefusingDialer>(ctx.Transport.CurrentDialer);
        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-IND-01")]
    [Trait("Protocol", "CLI-ST-05")]
    public async Task Refresh_WhenServiceReportsCarrierNotConnected_RestartsCarrierWithoutToggle()
    {
        // Arrange — client thinks its websocket is still connected, but the
        // local-service restarted and reports carrierConnected = false.
        var order = new List<string>();
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("tv-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(
                true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token",
                CarrierConnected: false, ExitCertSha256: TestPin));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        carrier.Setup(c => c.Serves("192.0.2.20", 48732, It.IsAny<string>())).Returns(true);
        carrier.Setup(c => c.StopAsync())
            .Callback(() => order.Add("stop"))
            .Returns(Task.CompletedTask);
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("start"))
            .Returns(Task.CompletedTask);
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.Equal(["stop", "start"], order);
        carrier.Verify(c => c.StopAsync(), Times.Once);
        carrier.Verify(
            c => c.StartAsync(
                It.Is<VpnCarrierRequest>(r => r.ConnectionId == "tv-1" && r.TunnelToken == "tunnel-token"),
                It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.True(sut.Enabled);
        Assert.IsType<RemoteExitProxyDialer>(transport.CurrentDialer);
    }

    [Fact]
    public async Task Refresh_WhenExitIsNotReadyDespiteToken_DoesNotAdoptExit()
    {
        // Arrange — local-service returns host/port/token after enable, but
        // ExitReady is still false (e.g. blocked firewall port on the exit).
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: OnPrefs(),
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.False(sut.Enabled);
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
        // Saved On with no usable exit: not Off. Traffic is blocked while this holds.
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
        Assert.Equal("VPN exit is not available.", sut.Status);
        carrier.Verify(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Refresh_WhenTheSnapshotHasATokenButNoCertificatePin_IsNotLiveAndSendsNothing()
    {
        // Arrange — a credential must never go to an exit whose certificate is unknown.
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token"));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.False(sut.Enabled);
        Assert.False(transport.IsActive);
        Assert.IsNotType<RemoteExitProxyDialer>(transport.CurrentDialer);
        carrier.Verify(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void TunnelCarrier_ConfigureSocket_SetsKeepAliveIntervalAndTimeout()
    {
        // Arrange
        using var socket = new ClientWebSocket();
        var request = new VpnCarrierRequest(
            new Uri("ws://192.0.2.10:8756/vpn/tunnel"),
            "access-token",
            "tv-1",
            "192.0.2.20",
            48732,
            "tunnel-token");

        // Act
        VpnTunnelCarrier.ConfigureSocket(socket, request);

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(15), socket.Options.KeepAliveInterval);
        Assert.Equal(TimeSpan.FromSeconds(15), socket.Options.KeepAliveTimeout);
    }

    private sealed class StateLog
    {
        private readonly object _gate = new();
        private readonly List<VpnConnectionState> _seen = [];

        private int _mark;

        public StateLog(IVpnCoordinator coordinator)
        {
            coordinator.Changed += () =>
            {
                lock (_gate)
                {
                    _seen.Add(coordinator.ConnectionState);
                }
            };
        }

        /// <summary>Notes the announcements so far; <see cref="TransitionsSinceMark"/> reports only what comes after.</summary>
        public void Mark()
        {
            lock (_gate)
            {
                _mark = _seen.Count;
            }
        }

        /// <summary>
        /// The states announced after <see cref="Mark"/>, consecutive repeats collapsed. Nothing is dropped or
        /// seeded: an announcement of the old state after the mark is part of the result.
        /// </summary>
        public IReadOnlyList<VpnConnectionState> TransitionsSinceMark()
        {
            lock (_gate)
            {
                var result = new List<VpnConnectionState>();
                foreach (var state in _seen.Skip(_mark))
                {
                    if (result.Count == 0 || result[^1] != state)
                    {
                        result.Add(state);
                    }
                }

                return result;
            }
        }

        /// <summary>The states announced, with consecutive repeats collapsed.</summary>
        public IReadOnlyList<VpnConnectionState> Transitions()
        {
            lock (_gate)
            {
                var result = new List<VpnConnectionState>();
                foreach (var state in _seen)
                {
                    if (result.Count == 0 || result[^1] != state)
                    {
                        result.Add(state);
                    }
                }

                return result;
            }
        }
    }
    private async Task<ExitHarness> SupplyExitAsync(
        TimeProvider? time = null,
        ILogger<VpnCoordinator>? logger = null,
        IVpnSupplyGate? supply = null)
    {
        var privateKey = Convert.ToBase64String(new byte[32]);
        var publicKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());
        var conf = $"""
            [Interface]
            # Device: Blue Heron
            PrivateKey = {privateKey}
            Address = 10.64.0.2/32
            DNS = 100.64.0.0

            [Peer]
            PublicKey = {publicKey}
            AllowedIPs = 0.0.0.0/0,::0/0
            Endpoint = 192.0.2.10:51820
            """;
        var keepsKey = supply?.KeepsKeyWhileFocused == true;
        var owned = new VpnSnapshot(
            true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token",
            OwnerKeepsKey: keepsKey, ExitCertSha256: TestPin);
        VpnSnapshot? directorySnapshot = new VpnSnapshot(false, false, false, null, null, null, null, null);
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult<VpnSnapshot?>(directorySnapshot));
        directory.Setup(d => d.StoreAsync(conf, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        directory.Setup(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(Snapshot(enabled: true, token: "tunnel-token"));
        directory.Setup(d => d.MarkReadyAsync(true, "tunnel-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        // Hang until dispose cancels: a fast Ok report would overwrite "(retrying)".
        directory.Setup(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => HangSelfTestAsync(ct));
        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), "http://192.0.2.10:8756", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, TestPin));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        // The exit's carrier to LocalService is up unless a test drops it.
        carrier.SetupGet(c => c.IsConnected).Returns(true);
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        // No WireGuard stats unless a test feeds them: AutoFixture would otherwise invent random
        // handshake/byte counts and the background stage monitor would race the test's own stages.
        tunnel.Setup(t => t.ReadStatsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((WireGuardTunnelStats?)null);
        var transport = new VpnClientTransport();
        var sut = new VpnCoordinator(
            directory.Object,
            exit.Object,
            carrier.Object,
            tunnel.Object,
            transport,
            supply ?? new FixedVpnSupplyGate(true),
            logger ?? NullLogger<VpnCoordinator>.Instance,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await sut.SupplyProfileAsync(conf);
        // Later Refresh polls must see this device as the live exit owner.
        directorySnapshot = owned;
        return new ExitHarness(directory, exit, carrier, tunnel, sut, transport);
    }

    /// <summary>
    /// A device that cannot supply and that sees a complete, enabled snapshot
    /// from another device's exit. Dispose the coordinator at the end of the test.
    /// </summary>
    [Fact]
    public async Task Refresh_WhenTheWatchedExitMovesServer_EmptiesTheCookiesThoughTheRouteStays()
    {
        // Arrange — Client#456, end to end: the poll, the coordinator, the route and the cookie jar.
        var (sut, transport, directory, _) = NewAdoptedWatcher(OnPrefs());
        using var jar = new PlaybackCookieJar(transport);
        var snapshot = new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin);
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot with { ServerLabel = "zz-aaa-wg-001" });
        await sut.RefreshAsync();
        var page = new Uri("https://streams.example.test/");
        jar.Container.Add(page, new System.Net.Cookie("session", "a"));
        var route = transport.CurrentDialer;
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot with { ServerLabel = "zz-bbb-wg-002" });

        // Act
        await sut.RefreshAsync();

        // Assert
        Assert.Same(route, transport.CurrentDialer);
        Assert.Empty(jar.Container.GetCookies(page));
        sut.Dispose();
    }

    [Theory]
    [InlineData("zz-bbb-wg-002", true)] // the owner moved while this device was away
    [InlineData("zz-aaa-wg-001", false)]
    public async Task SetForeground_WhenAWatcherReturns_TheOwnersNewServerIsANewExit(string onReturn, bool moved)
    {
        // Arrange — the same proxy host, port and certificate throughout (Client#456).
        var connection = new LocalServiceConnection();
        var (sut, _, directory, _) = NewAdoptedWatcher(OnPrefs(), connection);
        var snapshot = new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin);
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot with { ServerLabel = "zz-aaa-wg-001" });
        await sut.RefreshAsync();
        var before = connection.ExitGeneration;
        await sut.SetForegroundAsync(false);
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot with { ServerLabel = onReturn });

        // Act
        await sut.SetForegroundAsync(true);
        await sut.RefreshAsync();

        // Assert
        Assert.Equal(moved ? before + 1 : before, connection.ExitGeneration);
        sut.Dispose();
    }

    private static (VpnCoordinator Sut, VpnClientTransport Transport, Mock<IVpnDirectory> Directory, Mock<IVpnCarrierHost> Carrier) NewAdoptedWatcher(
        IVpnUsePreferencesStore? usePreferences = null,
        LocalServiceConnection? connection = null)
    {
        var fixture = AutoMoqFixture.Create();
        var directory = fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("tv-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(true, true, true, "Blue Heron", "192.0.2.10:51820", "192.0.2.20", 48732, "tunnel-token", ExitCertSha256: TestPin));
        var opened = 0;
        var carrier = fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => opened++)
            .Returns(Task.CompletedTask);
        carrier.SetupGet(c => c.IsConnected).Returns(() => opened > 0);
        carrier.Setup(c => c.Serves("192.0.2.20", 48732, It.IsAny<string>())).Returns(() => opened > 0);
        var transport = new VpnClientTransport(connection);
        var sut = new VpnCoordinator(
            directory.Object,
            fixture.GetMock<IVpnExitHost>().Object,
            carrier.Object,
            fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: usePreferences ?? OnPrefs(),
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        return (sut, transport, directory, carrier);
    }

    private static async Task<ConnectResult> ConnectAsync(IPEndPoint endpoint, string token, string host, int port, string pinSha256)
    {
        var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(endpoint.Address, endpoint.Port);
        var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
        await ssl.AuthenticateAsClientAsync(VpnExitTls.ClientOptions(pinSha256));
        var request = "CONNECT " + host + ":" + port + " HTTP/1.1\r\nHost: " + host + ":" + port
            + "\r\nProxy-Authorization: Bearer " + token + "\r\n\r\n";
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(request));
        var buffer = new byte[128];
        var read = await ssl.ReadAsync(buffer);
        return new ConnectResult(client, Encoding.ASCII.GetString(buffer, 0, read), ssl);
    }

    /// <summary>An explicit "Use VPN on" choice, as when the user turned the switch on.</summary>
    private static InMemoryVpnUsePreferencesStore OnPrefs()
    {
        var prefs = new InMemoryVpnUsePreferencesStore();
        prefs.SaveUseVpn(true);
        return prefs;
    }

    private static VpnSnapshot Snapshot(bool enabled, string? token) =>
        new(enabled, true, false, "Blue Heron", "192.0.2.10:51820", enabled ? "192.0.2.20" : null, enabled ? 48732 : null, token, ExitCertSha256: token is null ? null : TestPin);

    private static async Task<VpnSelfTestReport> HangSelfTestAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return new VpnSelfTestReport(
            true, true, null, null, "203.0.113.50", null, null, null, Array.Empty<VpnSelfTestHop>());
    }

    private sealed record ConnectResult(TcpClient Client, string Text, Stream Stream);

    private sealed class ExitHarness(
        Mock<IVpnDirectory> directory,
        Mock<IVpnExitHost> exit,
        Mock<IVpnCarrierHost> carrier,
        Mock<IVpnTunnelProgram> tunnel,
        VpnCoordinator sut,
        VpnClientTransport transport)
    {
        public Mock<IVpnDirectory> Directory { get; } = directory;

        public Mock<IVpnExitHost> Exit { get; } = exit;

        public Mock<IVpnCarrierHost> Carrier { get; } = carrier;

        public Mock<IVpnTunnelProgram> Tunnel { get; } = tunnel;

        public VpnCoordinator Sut { get; } = sut;

        public VpnClientTransport Transport { get; } = transport;
    }

    [Fact]
    [Trait("Protocol", "CLI-RLY-02")]
    public async Task VpnTunnelCarrier_SlowOpen_DoesNotBlockParallelStream()
    {
        // Arrange
        using var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start();
        var echoPort = ((IPEndPoint)echo.LocalEndpoint).Port;
        var echoTask = Task.Run(async () =>
        {
            using var client = await echo.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buf = new byte[64];
            var read = await stream.ReadAsync(buf);
            await stream.WriteAsync(buf.AsMemory(0, read));
        });

        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialer = new SplitDialer(echoPort, slowGate.Task);
        await using var exitProxy = VpnExitProxy.Start(IPAddress.Loopback, 0, "access-token", dialer);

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

        var carrier = new VpnTunnelCarrier();
        await carrier.StartAsync(
            new VpnCarrierRequest(
                new Uri($"ws://127.0.0.1:{wsPort}/vpn/tunnel/"),
                "access-token",
                "conn-1",
                "127.0.0.1",
                exitProxy.LocalEndpoint.Port,
                "tok-123",
                ExitCertSha256: exitProxy.CertSha256),
            CancellationToken.None);

        var serverSocket = await serverSocketTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act: open a stalled host first (id=1), then immediately open a fast host (id=2) and echo data.
        var openSlow = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "open", id = 1, host = "slow.invalid", port = 443 }));
        var openFast = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "open", id = 2, host = "fast.invalid", port = 443 }));
        await serverSocket.SendAsync(openSlow, WebSocketMessageType.Text, true, CancellationToken.None);
        await serverSocket.SendAsync(openFast, WebSocketMessageType.Text, true, CancellationToken.None);

        var receiveBuf = new byte[1024];
        var openedFast = false;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!openedFast)
        {
            var res = await serverSocket.ReceiveAsync(receiveBuf, deadline.Token);
            if (res.MessageType == WebSocketMessageType.Text)
            {
                var json = Encoding.UTF8.GetString(receiveBuf, 0, res.Count);
                if (json.Contains("\"opened\"", StringComparison.Ordinal) && json.Contains("\"id\":2", StringComparison.Ordinal))
                {
                    openedFast = true;
                }
            }
        }

        var payload = Encoding.UTF8.GetBytes("ping-vpn");
        var dataFrame = VpnRelayFrames.EncodeData(2, payload);
        await serverSocket.SendAsync(dataFrame, WebSocketMessageType.Binary, true, deadline.Token);

        byte[]? echoed = null;
        while (echoed is null)
        {
            var res = await serverSocket.ReceiveAsync(receiveBuf, deadline.Token);
            if (res.MessageType == WebSocketMessageType.Binary
                && VpnRelayFrames.TryDecodeData(receiveBuf.AsSpan(0, res.Count), out var streamId, out var body)
                && streamId == 2)
            {
                echoed = body;
            }
        }

        slowGate.TrySetResult();
        await carrier.StopAsync();
        await acceptTask;
        await echoTask;

        // Assert
        Assert.True(openedFast);
        Assert.Equal("ping-vpn", Encoding.UTF8.GetString(echoed));
    }

    private sealed class SplitDialer(int fastPort, Task slowGate) : IVpnDialer
    {
        public async Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken)
        {
            if (string.Equals(host, "slow.invalid", StringComparison.Ordinal))
            {
                await slowGate.WaitAsync(cancellationToken);
                throw new IOException("stalled");
            }

            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, fastPort, cancellationToken);
            return client.GetStream();
        }
    }

    private sealed class StubRoute(IPAddress local) : IVpnRouteTable
    {
        public IPAddress? Remote { get; private set; }

        public IPAddress? LocalAddressToward(IPAddress remote)
        {
            Remote = remote;
            return local;
        }
    }

    private sealed class OriginDialer(int port) : IVpnDialer
    {
        public string? Host { get; private set; }

        public int Port { get; private set; }

        public async Task<Stream> DialAsync(string host, int dialPort, CancellationToken cancellationToken)
        {
            Host = host;
            Port = dialPort;
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            return new Owned(client.GetStream(), client);
        }

        private sealed class Owned(Stream inner, TcpClient client) : Stream
        {
            public override bool CanRead => inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => inner.CanWrite;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                inner.ReadAsync(buffer, offset, count, cancellationToken);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                inner.ReadAsync(buffer, cancellationToken);
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                inner.WriteAsync(buffer, offset, count, cancellationToken);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                inner.WriteAsync(buffer, cancellationToken);
            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    inner.Dispose();
                    client.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }

    private sealed class CapturingLogger : ILogger<VpnCoordinator>
    {
        public List<string> Warnings { get; } = [];

        public List<string> All { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception);
            lock (All)
            {
                All.Add(text);
            }

            if (logLevel == LogLevel.Warning)
            {
                lock (Warnings)
                {
                    Warnings.Add(text);
                }
            }
        }
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-03")]
    public async Task Refresh_WhenAnotherKeyHoldersClaimIsNotLive_WaitsStaleGraceThenTakesOver()
    {
        // Arrange — LocalService restored a flagged claim with no owner after
        // a restart; the first holder is gone. This focused Android is already
        // on its own tunnel (standalone).
        var time = new ManualTimeProvider();
        var ctx = await SupplyExitAsync(time, supply: new FixedVpnSupplyGate(true, false, keepsKeyWhileFocused: true));
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        await ctx.Sut.RefreshAsync();
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(
                true, true, false, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, null,
                OwnerKeepsKey: true));
        ctx.Directory.Setup(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), true))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        ctx.Directory.Setup(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), true, true, It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(Snapshot(enabled: true, token: "tunnel-token"));
        ctx.Tunnel.Invocations.Clear();
        ctx.Directory.Invocations.Clear();

        // Act — inside the stale grace: do not attempt a doomed no-takeover attach.
        await ctx.Sut.RefreshAsync();
        time.Advance(VpnCoordinator.StaleClaimGrace - TimeSpan.FromSeconds(1));
        await ctx.Sut.RefreshAsync();

        // Assert
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        ctx.Directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.Once);
        Assert.Same(FailClosedDialer.Instance, ctx.Transport.CurrentDialer);
        Assert.True(ctx.Sut.Enabled);

        // Act — past grace: one takeover.
        time.Advance(TimeSpan.FromSeconds(2));
        await ctx.Sut.RefreshAsync();

        // Assert
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), true), Times.Once);
        ctx.Directory.Verify(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>(), true, true, It.IsAny<string?>()), Times.Once);
        ctx.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-04")]
    public async Task Refresh_WhenAFocusedKeyHoldersReattachFails_RetriesOnTheNextPollBeforeStaleGrace()
    {
        // Arrange — LocalService just came back; the first attach fails (still
        // warming up). A focused key holder must retry on the 5s poll, not
        // after the 1-minute back-off, so a Windows watcher never reaches the
        // 30s stale-claim grace first.
        var time = new ManualTimeProvider();
        var ctx = await SupplyExitAsync(time, supply: new FixedVpnSupplyGate(true, false, keepsKeyWhileFocused: true));
        ctx.Directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        await ctx.Sut.RefreshAsync();
        ctx.Directory.Setup(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ThrowsAsync(new HttpRequestException("503"));
        ctx.Tunnel.Invocations.Clear();
        ctx.Directory.Invocations.Clear();

        // Act — first attach fails, then one 5s poll later.
        await ctx.Sut.RefreshAsync();
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
        time.Advance(TimeSpan.FromSeconds(5));
        await ctx.Sut.RefreshAsync();

        // Assert — retried well before StaleClaimGrace (30s) and well before
        // DeferredAttachRetry (1 minute). Client#444: the released claim could not be taken back, so
        // the tunnel is stopped.
        Assert.True(TimeSpan.FromSeconds(5) < VpnCoordinator.StaleClaimGrace);
        Assert.True(TimeSpan.FromSeconds(5) < VpnCoordinator.DeferredAttachRetry);
        ctx.Directory.Verify(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Exactly(2));
        Assert.True(ctx.Sut.Enabled);
        ctx.Tunnel.Verify(t => t.StopAsync(), Times.AtLeastOnce);
        Assert.Same(FailClosedDialer.Instance, ctx.Transport.CurrentDialer);
        ctx.Sut.Dispose();
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-01")]
    public async Task Refresh_TwoFocusedKeyHolders_FirstHolderKeepsTheKeyAndTheSecondStandsDown()
    {
        // Arrange — A is already the attached exit and keeps the key. B is a
        // second focused Android that started on its own tunnel while
        // LocalService was away, then sees A's live ownerKeepsKey claim.
        var time = new ManualTimeProvider();
        var state = new SharedExitState();
        var keyGate = new FixedVpnSupplyGate(true, false, keepsKeyWhileFocused: true);
        var first = NewSharedSupplier(state, "tv-1", "192.0.2.20", keyGate, time);
        await first.Sut.SupplyProfileAsync(first.Conf);
        Assert.IsType<TestOwnRoute.RefusingDialer>(first.Transport.CurrentDialer);
        Assert.True(state.Current is { OwnerKeepsKey: true, Enabled: true });
        var firstEnable = state.EnableCalls;
        var firstTakeover = state.EnableTakeoverCalls;

        state.GetThrows = true;
        var second = NewSharedSupplier(state, "phone-1", "192.0.2.30", keyGate, time);
        await second.Sut.SupplyProfileAsync(second.Conf);
        Assert.IsType<TestOwnRoute.RefusingDialer>(second.Transport.CurrentDialer);
        state.GetThrows = false;
        first.Tunnel.Invocations.Clear();
        second.Tunnel.Invocations.Clear();

        // Act — several polls on both; the first holder must not be swapped.
        for (var i = 0; i < 5; i++)
        {
            await second.Sut.RefreshAsync();
            await first.Sut.RefreshAsync();
        }

        // Assert
        Assert.Equal(firstEnable, state.EnableCalls);
        Assert.Equal(firstTakeover, state.EnableTakeoverCalls);
        first.Tunnel.Verify(t => t.StopAsync(), Times.Never);
        second.Tunnel.Verify(t => t.StopAsync(), Times.Once);
        Assert.IsType<TestOwnRoute.RefusingDialer>(first.Transport.CurrentDialer);
        Assert.IsNotType<TestOwnRoute.RefusingDialer>(second.Transport.CurrentDialer);
        Assert.True(state.Current is { ListenHost: "192.0.2.20", OwnerKeepsKey: true });
        first.Sut.Dispose();
        second.Sut.Dispose();
    }

    private static Func<CancellationToken, Task<string?>> Token(string value) => _ => Task.FromResult<string?>(value);

    private const string TestPin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _utc = new(2026, 12, 5, 18, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utc;

        public void Advance(TimeSpan delta) => _utc += delta;
    }

    private sealed class SharedExitState
    {
        public VpnSnapshot? Current { get; set; }

        public bool GetThrows { get; set; }

        public int EnableCalls { get; set; }

        public int EnableTakeoverCalls { get; set; }
    }

    private sealed class SharedExitDirectory(SharedExitState state, string connectionId) : IVpnDirectory
    {
        public string ConnectionId { get; } = connectionId;

        public string? ServiceBaseUrl => "http://192.0.2.10:8756";

        public Task<VpnSnapshot?> GetAsync(CancellationToken cancellationToken)
        {
            if (state.GetThrows)
            {
                throw VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found."));
            }

            return Task.FromResult(state.Current);
        }

        public Task<VpnSnapshot> StoreAsync(string conf, CancellationToken cancellationToken, bool takeover = false)
        {
            state.Current = new VpnSnapshot(false, true, false, "Blue Heron", "192.0.2.10:51820", null, null, null);
            return Task.FromResult(state.Current);
        }

        public Task<VpnSnapshot> EnableAsync(
            string listenHost,
            int listenPort,
            CancellationToken cancellationToken,
            bool takeover = false,
            bool ownerKeepsKey = false,
            string? exitCertSha256 = null,
            string? tunnelToken = null)
        {
            state.EnableCalls++;
            if (takeover)
            {
                state.EnableTakeoverCalls++;
            }

            state.Current = new VpnSnapshot(
                true, true, true, "Blue Heron", "192.0.2.10:51820", listenHost, listenPort,
                "token-" + state.EnableCalls, OwnerKeepsKey: ownerKeepsKey, ExitCertSha256: exitCertSha256);
            return Task.FromResult(state.Current);
        }

        public Task<bool> MarkReadyAsync(bool ready, string tunnelToken, CancellationToken cancellationToken)
        {
            if (state.Current is { } current)
            {
                state.Current = current with { ExitReady = ready };
            }

            return Task.FromResult(true);
        }

        public Task DisableAsync(CancellationToken cancellationToken, bool takeover = false)
        {
            state.Current = new VpnSnapshot(false, true, false, "Blue Heron", "192.0.2.10:51820", null, null, null);
            return Task.CompletedTask;
        }

        public Task<string?> FetchProfileAsync(CancellationToken cancellationToken) =>
            Task.FromResult<string?>(null);

        public Task<VpnSelfTestReport> RunSelfTestAsync(CancellationToken cancellationToken) =>
            HangSelfTestAsync(cancellationToken);

        public Task<string?> AccessTokenAsync(CancellationToken cancellationToken) =>
            Task.FromResult<string?>("access-token");
    }

    private static (VpnCoordinator Sut, VpnClientTransport Transport, Mock<IVpnTunnelProgram> Tunnel, string Conf) NewSharedSupplier(
        SharedExitState state,
        string connectionId,
        string lanHost,
        IVpnSupplyGate supply,
        TimeProvider time)
    {
        var fixture = AutoMoqFixture.Create();
        var privateKey = Convert.ToBase64String(new byte[32]);
        var publicKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());
        var conf = $"""
            [Interface]
            # Device: Blue Heron
            PrivateKey = {privateKey}
            Address = 10.64.0.2/32
            DNS = 100.64.0.0

            [Peer]
            PublicKey = {publicKey}
            AllowedIPs = 0.0.0.0/0,::0/0
            Endpoint = 192.0.2.10:51820
            """;
        var directory = new SharedExitDirectory(state, connectionId);
        var exit = fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.SelectHost("http://192.0.2.10:8756")).Returns(lanHost);
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), "http://192.0.2.10:8756", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding(lanHost, 48732, TestPin));
        var carrier = fixture.GetMock<IVpnCarrierHost>();
        carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var tunnel = fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(25345);
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var transport = new VpnClientTransport();
        var sut = new VpnCoordinator(
            directory,
            exit.Object,
            carrier.Object,
            tunnel.Object,
            transport,
            supply,
            NullLogger<VpnCoordinator>.Instance,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        return (sut, transport, tunnel, conf);
    }
}
