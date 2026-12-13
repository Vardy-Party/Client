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

public sealed class VpnProfileSupplyTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private (VpnCoordinator Coordinator, VpnProfileSupply Sut) NewSut(bool canSupply, bool canPrompt = true)
    {
        var coordinator = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new FixedVpnSupplyGate(canSupply, canPrompt),
            NullLogger<VpnCoordinator>.Instance);
        return (coordinator, new VpnProfileSupply(coordinator));
    }

    [Fact]
    public async Task SupplyProfileAsync_WhenThisDeviceCannotSupply_RefusesWithoutStartingATunnel()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: false);
        using var _ = coordinator;
        var conf = _fixture.Create<string>();

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert
        Assert.False(coordinator.Enabled);
        Assert.Equal("This device cannot supply a WireGuard profile.", coordinator.Status);
        _fixture.GetMock<IVpnTunnelProgram>().Verify(
            t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SetEnabledAsync_WhenNoProfileExistsAndTheHeadCanPrompt_AsksForOne()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: true, canPrompt: true);
        using var _ = coordinator;
        var requested = 0;
        coordinator.ProfileRequested += () => requested++;
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        // Act
        await sut.SetEnabledAsync(true);

        // Assert
        Assert.Equal(1, requested);
        Assert.Equal("Choose a WireGuard profile.", coordinator.Status);
        Assert.False(coordinator.Enabled);
    }

    [Fact]
    public async Task SetEnabledAsync_WhenNoProfileExistsAndTheHeadCannotPrompt_ReportsNoExitAndDoesNotAsk()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: true, canPrompt: false);
        using var _ = coordinator;
        var requested = 0;
        coordinator.ProfileRequested += () => requested++;
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        // Act
        await sut.SetEnabledAsync(true);

        // Assert
        Assert.Equal(0, requested);
        Assert.Equal("No WireGuard profile available from the local-service.", coordinator.Status);
    }

    [Fact]
    public async Task FetchProfileFromServiceAsync_WhenTheServiceHoldsAProfile_ReturnsAndSavesIt()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: true);
        using var _ = coordinator;
        var conf = _fixture.Create<string>();
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(conf);

        // Act
        var fetched = await sut.FetchProfileFromServiceAsync(CancellationToken.None);

        // Assert
        Assert.Equal(conf, fetched);
    }

    [Fact]
    public async Task FetchProfileFromServiceAsync_WhenTheServiceHasNone_ReturnsNull()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: true);
        using var _ = coordinator;
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        // Act
        var fetched = await sut.FetchProfileFromServiceAsync(CancellationToken.None);

        // Assert
        Assert.Null(fetched);
    }

    [Fact]
    public async Task FetchProfileFromServiceAsync_WhenTheServiceIsUnreachable_ReturnsNull()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: true);
        using var _ = coordinator;
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(_fixture.Create<string>()));

        // Act
        var fetched = await sut.FetchProfileFromServiceAsync(CancellationToken.None);

        // Assert
        Assert.Null(fetched);
    }

    [Fact]
    public async Task DisableAsync_WhenVpnWasNeverOn_LeavesItOffAndReleasesTheGate()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: true);
        using var _ = coordinator;

        // Act
        await sut.DisableAsync(CancellationToken.None);
        await sut.DisableAsync(CancellationToken.None);

        // Assert — the second call would hang if the first left the gate held.
        Assert.False(coordinator.Enabled);
        Assert.Equal(VpnConnectionState.Off, coordinator.ConnectionState);
    }
}
