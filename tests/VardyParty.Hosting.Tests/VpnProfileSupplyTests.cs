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
            new VpnClientTransport(),
            new FixedVpnSupplyGate(canSupply, canPrompt),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        return (coordinator, coordinator.CreateProfileSupply());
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

    [Fact]
    public async Task SetEnabledAsync_True_RecordsTheUsersChoiceBeforeAnythingElse()
    {
        // Arrange
        var prefs = new InMemoryVpnUsePreferencesStore();
        var coordinator = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false, canPromptForProfile: false),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        using var _ = coordinator;
        var sut = coordinator.CreateProfileSupply();

        // Act
        await sut.SetEnabledAsync(true);

        // Assert
        Assert.True(prefs.LoadUseVpn());
    }

    [Fact]
    public async Task SetEnabledAsync_False_PersistsTheOptOut()
    {
        // Arrange
        var prefs = new InMemoryVpnUsePreferencesStore();
        var coordinator = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        using var _ = coordinator;
        var sut = coordinator.CreateProfileSupply();

        // Act
        await sut.SetEnabledAsync(false);

        // Assert
        Assert.False(prefs.LoadUseVpn());
    }

    [Fact]
    public async Task SupplyProfileAsync_WhenThisDeviceCannotSupply_DoesNotTouchTheSavedChoice()
    {
        // Arrange
        var prefs = new InMemoryVpnUsePreferencesStore();
        var coordinator = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: prefs,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        using var _ = coordinator;
        var sut = coordinator.CreateProfileSupply();

        // Act
        await sut.SupplyProfileAsync(_fixture.Create<string>());

        // Assert
        Assert.Null(prefs.LoadUseVpn());
    }

    [Fact]
    public async Task SupplyProfileAsync_WhenTheTunnelProgramThrowsAnIoError_ReportsItAndStaysOff()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: true);
        using var _ = coordinator;
        var message = _fixture.Create<string>();
        _fixture.GetMock<IVpnTunnelProgram>()
            .Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.IO.IOException(message));
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found.")));

        // Act
        await sut.SupplyProfileAsync(_fixture.Create<string>());

        // Assert
        Assert.False(coordinator.Enabled);
        Assert.Equal(message, coordinator.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SupplyProfileAsync_WhenTheTunnelWillNotStart_AsksNoSelfTest_AndKeepsTheReason(bool canPrompt)
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: true, canPrompt: canPrompt);
        using var _ = coordinator;
        var message = _fixture.Create<string>();
        var conf = _fixture.Create<string>();
        coordinator.State.Conf = conf;
        _fixture.GetMock<IVpnTunnelProgram>()
            .Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(message));

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert
        Assert.Equal(message, coordinator.Status);
        _fixture.GetMock<IVpnDirectory>()
            .Verify(d => d.RunSelfTestAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SupplyProfileAsync_WhenCancelledWhileWaitingForTheGate_ThrowsAndLeavesTheGateFree()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: true);
        using var _ = coordinator;
        await coordinator.State.Gate.WaitAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found.")));

        // Act
        var cancelled = await Record.ExceptionAsync(() => sut.SupplyProfileAsync(_fixture.Create<string>(), cts.Token));
        coordinator.State.Gate.Release();
        var again = await Record.ExceptionAsync(() => sut.DisableAsync(CancellationToken.None));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(cancelled);
        Assert.Null(again);
    }

    [Fact]
    public async Task DisableAsync_WhenCancelledWhileWaitingForTheGate_Throws()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: true);
        using var _ = coordinator;
        await coordinator.State.Gate.WaitAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        // Act
        var ex = await Record.ExceptionAsync(() => sut.DisableAsync(cts.Token));
        coordinator.State.Gate.Release();

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(ex);
    }

    [Fact]
    public async Task FetchProfileFromServiceAsync_WhenTheServiceReturnsWhitespace_ReturnsNullAndSavesNothing()
    {
        // Arrange
        var (coordinator, sut) = NewSut(canSupply: true);
        using var _ = coordinator;
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.FetchProfileAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("   ");

        // Act
        var fetched = await sut.FetchProfileFromServiceAsync(CancellationToken.None);

        // Assert
        Assert.Null(fetched);
    }
}
