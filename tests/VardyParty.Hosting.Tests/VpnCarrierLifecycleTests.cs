using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class VpnCarrierLifecycleTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private (VpnCoordinator Coordinator, VpnCarrierLifecycle Sut) NewSut(bool canSupply = false)
    {
        var coordinator = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new FixedVpnSupplyGate(canSupply, canPromptForProfile: false),
            NullLogger<VpnCoordinator>.Instance);
        return (coordinator, new VpnCarrierLifecycle(coordinator));
    }

    private static VpnSnapshot EmptySnapshot() => new(false, false, false, null, null, null, null, null);

    [Fact]
    public async Task TryProbeLocalServiceAsync_WhenTheDirectoryAnswersAndHasABaseUrl_ReturnsTrue()
    {
        // Arrange
        var (coordinator, sut) = NewSut();
        using var _ = coordinator;
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(EmptySnapshot());

        // Act
        var found = await sut.TryProbeLocalServiceAsync(CancellationToken.None);

        // Assert
        Assert.True(found);
    }

    [Fact]
    public async Task TryProbeLocalServiceAsync_WhenThereIsNoBaseUrl_ReturnsFalse()
    {
        // Arrange
        var (coordinator, sut) = NewSut();
        using var _ = coordinator;
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ServiceBaseUrl).Returns(string.Empty);
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(EmptySnapshot());

        // Act
        var found = await sut.TryProbeLocalServiceAsync(CancellationToken.None);

        // Assert
        Assert.False(found);
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(IOException))]
    public async Task TryProbeLocalServiceAsync_WhenTheDirectoryFails_ReturnsFalse(Type failure)
    {
        // Arrange
        var (coordinator, sut) = NewSut();
        using var _ = coordinator;
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync((Exception)Activator.CreateInstance(failure)!);

        // Act
        var found = await sut.TryProbeLocalServiceAsync(CancellationToken.None);

        // Assert
        Assert.False(found);
    }

    [Fact]
    public async Task RefreshAsync_WhenTheAppIsInTheBackground_DoesNothingAndReleasesTheGate()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: true);
        using var _ = coordinator;
        coordinator._exitRoleSuspended = true;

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
}
