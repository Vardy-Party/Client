using System;
using System.Linq;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class VpnCarrierLifecycleTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private (VpnCoordinator Coordinator, VpnCarrierLifecycle Sut) NewSut(bool canSupply = false, TimeProvider? time = null)
    {
        var coordinator = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(canSupply, canPromptForProfile: false),
            NullLogger<VpnCoordinator>.Instance,
            time: time,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        return (coordinator, coordinator.CreateCarrierLifecycle());
    }

    private static VpnSnapshot EmptySnapshot() => new(false, false, false, null, null, null, null, null);

    [Fact]
    public async Task ProbeLocalServiceAsync_WhenTheDirectoryAnswersAndHasABaseUrl_ReturnsTrue()
    {
        // Arrange
        var (coordinator, sut) = NewSut();
        using var _ = coordinator;
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(EmptySnapshot());

        // Act
        var (found, _) = await sut.ProbeLocalServiceAsync(CancellationToken.None);

        // Assert
        Assert.True(found);
    }

    [Fact]
    public async Task ProbeLocalServiceAsync_WhenThereIsNoBaseUrl_ReturnsFalse()
    {
        // Arrange
        var (coordinator, sut) = NewSut();
        using var _ = coordinator;
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ServiceBaseUrl).Returns(string.Empty);
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(EmptySnapshot());

        // Act
        var (found, _) = await sut.ProbeLocalServiceAsync(CancellationToken.None);

        // Assert
        Assert.False(found);
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(IOException))]
    public async Task ProbeLocalServiceAsync_WhenTheDirectoryFails_ReturnsFalse(Type failure)
    {
        // Arrange
        var (coordinator, sut) = NewSut();
        using var _ = coordinator;
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync((Exception)Activator.CreateInstance(failure)!);

        // Act
        var (found, _) = await sut.ProbeLocalServiceAsync(CancellationToken.None);

        // Assert
        Assert.False(found);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task RefreshAsync_WithNoSavedChoiceAndAnUnverifiedTunnel_KeepsVpnOnOnlyWhileAServerMoveHoldsIt(
        bool heldThroughMove,
        bool expectedOn)
    {
        // Arrange
        var time = new FakeTimeProvider();
        var (coordinator, sut) = NewSut(canSupply: true, time);
        using var _ = coordinator;
        coordinator.State.BecomeOwner();
        coordinator.State.UseVpn = true;
        coordinator.State.HeldThroughMove = heldThroughMove;
        await sut.RefreshAsync(CancellationToken.None);
        time.Advance(VpnCoordinator.StageMonitorBudget);

        // Act
        await sut.RefreshAsync(CancellationToken.None);

        // Assert
        Assert.Equal(expectedOn, coordinator.WantsVpn);
    }

    [Fact]
    public async Task RefreshAsync_WhenTheAppIsInTheBackground_DoesNothingAndReleasesTheGate()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: true);
        using var _ = coordinator;
        coordinator.State.ExitRoleSuspended = true;

        // Act
        await sut.RefreshAsync(CancellationToken.None);
        await sut.RefreshAsync(CancellationToken.None);

        // Assert — the second call would hang if the first left the gate held.
        Assert.False(coordinator.Enabled);
        _fixture.GetMock<IVpnDirectory>().Verify(d => d.GetAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RefreshAsync_WhenThisDeviceCannotSupplyAndThereIsNoLiveExit_StaysOff()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: false);
        using var _ = coordinator;
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptySnapshot());

        // Act
        await sut.RefreshAsync(CancellationToken.None);

        // Assert
        Assert.False(coordinator.Enabled);
        Assert.Equal(VpnConnectionState.Off, coordinator.ConnectionState);
    }

    [Fact]
    public async Task ProbeForExitAsync_WhenTheProbeSettlesWithoutAChange_StillRaisesChanged()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: false);
        using var _ = coordinator;
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptySnapshot());
        var raised = 0;
        coordinator.Changed += () => raised++;

        // Act
        await sut.ProbeForExitAsync(CancellationToken.None);

        // Assert
        Assert.True(raised >= 1);
    }

    [Fact]
    public async Task ProbeLocalServiceAsync_WhenCancelled_Propagates()
    {
        // Arrange
        var (coordinator, sut) = NewSut();
        using var _ = coordinator;
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        // Act
        var ex = await Record.ExceptionAsync(() => sut.ProbeLocalServiceAsync(CancellationToken.None));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(ex);
    }

    [Fact]
    public async Task RefreshAsync_WhenTheDirectoryHasNoSnapshotAtAll_StaysOffAndQuiet()
    {
        // Arrange
        var (coordinator, sut) = NewSut();
        using var _ = coordinator;
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((VpnSnapshot?)null);

        // Act
        var ex = await Record.ExceptionAsync(() => sut.RefreshAsync(CancellationToken.None));

        // Assert
        Assert.Null(ex);
        Assert.False(coordinator.Enabled);
    }

    [Fact]
    public async Task RefreshAsync_WhenCancelledWhileWaitingForTheGate_Throws()
    {
        // Arrange
        var (coordinator, sut) = NewSut();
        using var _ = coordinator;
        await coordinator.State.Gate.WaitAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        // Act
        var ex = await Record.ExceptionAsync(() => sut.RefreshAsync(cts.Token));
        coordinator.State.Gate.Release();

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(ex);
    }

    [Fact]
    public async Task RefreshAsync_RunConcurrently_SerialisesOnTheGateAndAllFinish()
    {
        // Arrange
        var (coordinator, sut) = NewSut();
        using var _ = coordinator;
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptySnapshot());

        // Act
        var all = Task.WhenAll(Enumerable.Range(0, 8).Select(_ => sut.RefreshAsync(CancellationToken.None)));
        var finished = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(20)));

        // Assert
        Assert.Same(all, finished);
        await all;
    }

    [Fact]
    public async Task AdoptLiveExitAsync_RoutesThroughTheOtherDevicesExitAndTurnsTheSwitchOn()
    {
        // Arrange
        var transport = new VpnClientTransport();
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        _fixture.GetMock<IVpnCarrierHost>().SetupGet(c => c.IsConnected).Returns(true);
        _fixture.GetMock<IVpnCarrierHost>()
            .Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        using var coordinator = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(false, canPromptForProfile: false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        var sut = coordinator.CreateCarrierLifecycle();
        var live = new VpnSnapshot(
            true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, "their-token",
            ExitCertSha256: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");

        // Act
        await sut.AdoptLiveExitAsync(live, CancellationToken.None);

        // Assert
        Assert.True(coordinator.Enabled);
        Assert.IsType<RemoteExitProxyDialer>(transport.CurrentDialer);
        Assert.Equal("VPN is on. Using another device's exit: Red Kite.", coordinator.Status);
    }

    [Fact]
    public async Task StandDownForLiveExitAsync_StopsTheOwnTunnelAndRoutesThroughTheOtherExit()
    {
        // Arrange
        var transport = new VpnClientTransport();
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        _fixture.GetMock<IVpnCarrierHost>().SetupGet(c => c.IsConnected).Returns(true);
        _fixture.GetMock<IVpnCarrierHost>()
            .Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        using var coordinator = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        var sut = coordinator.CreateCarrierLifecycle();
        var live = new VpnSnapshot(
            true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, "their-token",
            ExitCertSha256: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");

        // Act
        await sut.StandDownForLiveExitAsync(live, CancellationToken.None);

        // Assert
        Assert.IsType<RemoteExitProxyDialer>(transport.CurrentDialer);
        Assert.True(coordinator.Enabled);
        _fixture.GetMock<IVpnTunnelProgram>().Verify(t => t.StopAsync(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task RefreshAsync_WhenBecomingTheExitOfAReleasedClaimFails_KeepsTheReason_AndRunsNoSelfTest()
    {
        // Arrange — Use VPN is on, and local-service no longer holds a claim.
        var (coordinator, sut) = NewSut(canSupply: true);
        using var _ = coordinator;
        var failure = _fixture.Create<string>();
        coordinator.State.UseVpn = true;
        coordinator.State.UseVpnChoice = true;
        coordinator.State.Conf = _fixture.Create<string>();
        coordinator.SetEnabledFlag(true, "on");
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptySnapshot());
        _fixture.GetMock<IVpnTunnelProgram>()
            .Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(failure));

        // Act
        await sut.RefreshAsync(CancellationToken.None);

        // Assert
        Assert.Equal(failure, coordinator.Status);
        _fixture.GetMock<IVpnDirectory>().Verify(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RefreshAsync_WhenBecomingTheExitOfAReleasedClaimFails_StartsTheRetryPause()
    {
        // Arrange — Use VPN is on, and local-service no longer holds a claim.
        var (coordinator, sut) = NewSut(canSupply: true);
        using var _ = coordinator;
        coordinator.State.UseVpn = true;
        coordinator.State.UseVpnChoice = true;
        coordinator.State.Conf = _fixture.Create<string>();
        coordinator.SetEnabledFlag(true, "on");
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptySnapshot());
        _fixture.GetMock<IVpnTunnelProgram>()
            .Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(_fixture.Create<string>()));
        var before = DateTimeOffset.UtcNow;

        // Act
        await sut.RefreshAsync(CancellationToken.None);

        // Assert
        Assert.True(coordinator.State.NextAutoStartUtc >= before + VpnCoordinator.AutoStartRetry);
    }

    [Fact]
    public async Task BecomeExitWhileHoldingGateAsync_WithUseVpnSavedOn_NeverLeavesTrafficDirect()
    {
        // Arrange — routed through another device's exit, and this device's tunnel will not start.
        var transport = new VpnClientTransport();
        using var coordinator = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            transport,
            new FixedVpnSupplyGate(true, canPromptForProfile: false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        var sut = coordinator.CreateCarrierLifecycle();
        coordinator.State.UseVpn = true;
        coordinator.State.UseVpnChoice = true;
        coordinator.State.Conf = _fixture.Create<string>();
        coordinator.UseRoute(_fixture.Create<IVpnDialer>());
        IVpnDialer? whileStarting = null;
        _fixture.GetMock<IVpnTunnelProgram>()
            .Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                whileStarting = transport.CurrentDialer;
                return Task.FromException(new InvalidOperationException(_fixture.Create<string>()));
            });

        // Act
        var failure = await Record.ExceptionAsync(() => sut.BecomeExitWhileHoldingGateAsync(CancellationToken.None));

        // Assert
        Assert.IsType<InvalidOperationException>(failure);
        Assert.IsType<FailClosedDialer>(whileStarting);
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
    }
}
