using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Installing this device's own tunnel route resets the route proof. The coordinator then probes
/// the route it just installed, so the chip does not wait for an unrelated app connection (on an
/// idle TV that was the next minute's fixtures poll, 26 to 54 s). All hosts are documentation-range.
/// </summary>
public sealed class VpnRouteProofTests
{
    private const int Port = 25345;

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private VpnCoordinator CreateSut(Mock<IVpnDialer> dialer, out VpnClientTransport transport)
    {
        transport = new VpnClientTransport();
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(Port);
        var sut = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            logger: NullLogger<VpnCoordinator>.Instance,
            transport: transport)
        {
            OwnRouteDialerFactory = _ => dialer.Object,
        };
        sut._activeLocalTunnelPort = Port;
        sut.SetEnabledFlag(true, "this device's tunnel is up");
        return sut;
    }

    private Mock<IVpnDialer> ReachableDialer()
    {
        var dialer = _fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream());
        return dialer;
    }

    // ---- unit ---------------------------------------------------------------------------

    [Fact]
    public async Task UseOwnTunnelRoute_WhenTheProbeDialSucceeds_MarksTheRouteVerified()
    {
        // Arrange
        var dialer = ReachableDialer();
        var sut = CreateSut(dialer, out _);

        // Act
        await sut.UseOwnTunnelRoute(Port);

        // Assert
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
    }

    [Fact]
    public async Task UseOwnTunnelRoute_DialsTheTrafficCheckAddressThroughTheInstalledDialer()
    {
        // Arrange
        var dialer = ReachableDialer();
        var sut = CreateSut(dialer, out _);

        // Act
        await sut.UseOwnTunnelRoute(Port);

        // Assert
        dialer.Verify(
            d => d.DialAsync(VpnCoordinator.TrafficCheckHost, VpnCoordinator.TrafficCheckPort, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UseOwnTunnelRoute_WhenTheProbeDialFails_LeavesTheRouteUnverified()
    {
        // Arrange
        var dialer = _fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("connection refused"));
        var sut = CreateSut(dialer, out _);

        // Act
        await sut.UseOwnTunnelRoute(Port);

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
    }

    [Fact]
    public async Task UseOwnTunnelRoute_WhenTheProbeDialFails_DoesNotLatchAConnectFault()
    {
        // Arrange
        var dialer = _fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("connection refused"));
        var sut = CreateSut(dialer, out _);

        // Act
        await sut.UseOwnTunnelRoute(Port);
        sut.MarkRouteVerified();

        // Assert
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
    }

    // ---- business rule ------------------------------------------------------------------

    [Fact]
    public async Task ConnectedMeansTrafficWasProvenThroughTheInstalledRoute_WithoutWaitingForAnUnrelatedAppConnection()
    {
        // Arrange
        var dialer = ReachableDialer();
        var sut = CreateSut(dialer, out var transport);
        var appDials = 0;
        transport.ConnectSucceeded += () => appDials++;

        // Act
        await sut.UseOwnTunnelRoute(Port);

        // Assert
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        Assert.Equal(0, appDials);
    }

    [Fact]
    public async Task ConnectedNeverComesFromAProofTakenOnAReplacedRoute()
    {
        // Arrange
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialer = _fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await release.Task;
                return new MemoryStream();
            });
        var sut = CreateSut(dialer, out _);

        // Act
        var probe = sut.UseOwnTunnelRoute(Port);
        sut.UseRoute(FailClosedDialer.Instance);
        release.SetResult();
        await probe;

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
    }

    [Fact]
    public async Task ConnectedNeverComesFromTheProbeWhileVpnIsOff()
    {
        // Arrange
        var dialer = ReachableDialer();
        var sut = CreateSut(dialer, out _);
        sut.SetEnabledFlag(false, "off");

        // Act
        await sut.UseOwnTunnelRoute(Port);

        // Assert
        Assert.Equal(VpnConnectionState.Off, sut.ConnectionState);
    }
}
