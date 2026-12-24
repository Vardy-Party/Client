using System;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>What the coordinator reports about other devices using this device's exit.</summary>
public sealed class VpnCoordinatorExitPeersTests
{
    private const string Pin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly Mock<IVpnExitHost> _exit;
    private readonly Mock<IVpnDirectory> _directory;
    private readonly VpnCoordinator _sut;

    public VpnCoordinatorExitPeersTests()
    {
        var connectionId = _fixture.Create<string>();
        _exit = _fixture.GetMock<IVpnExitHost>();
        _exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, Pin));
        _directory = _fixture.GetMock<IVpnDirectory>();
        _directory.SetupGet(d => d.ConnectionId).Returns(connectionId);
        _directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        _directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        _directory.Setup(d => d.StoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(enabled: false));
        _directory.Setup(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .ReturnsAsync(Snapshot(enabled: true));
        _directory.Setup(d => d.MarkReadyAsync(It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_fixture.Create<string>());
        _sut = new VpnCoordinator(
            _directory.Object,
            _exit.Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
    }

    [Fact]
    public void ExitClientCount_WhenThisDeviceIsNotTheExit_IsZeroWhateverTheHostSays()
    {
        // Arrange
        _exit.SetupGet(e => e.PeerCount).Returns(_fixture.Create<int>() % 50 + 1);

        // Act
        var count = _sut.ExitClientCount;

        // Assert
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task ExitClientCount_WhenThisDeviceIsTheExit_ForwardsThePeerCount()
    {
        // Arrange
        var peers = _fixture.Create<int>() % 50 + 1;
        _exit.SetupGet(e => e.PeerCount).Returns(peers);
        await _sut.SupplyProfileAsync("[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n");

        // Act
        var count = _sut.ExitClientCount;

        // Assert
        Assert.Equal(peers, count);
    }

    [Fact]
    public void PeersChanged_RaisesChangedSoTheChipRefreshes()
    {
        // Arrange
        var raised = 0;
        _sut.Changed += () => raised++;

        // Act
        _exit.Raise(e => e.PeersChanged += null);

        // Assert
        Assert.Equal(1, raised);
    }

    [Fact]
    public void Dispose_StopsListeningToTheExitHost()
    {
        // Arrange
        var raised = 0;
        _sut.Changed += () => raised++;

        // Act
        _sut.Dispose();
        _exit.Raise(e => e.PeersChanged += null);

        // Assert
        Assert.Equal(0, raised);
    }

    private static VpnSnapshot Snapshot(bool enabled) =>
        new(enabled, true, false, "Blue Heron", "192.0.2.10:51820", enabled ? "192.0.2.20" : null, enabled ? 48732 : null,
            enabled ? "tunnel-token" : null, ExitCertSha256: enabled ? Pin : null);
}
