using System;
using System.Linq;
using System.Threading;
using AutoFixture;
using Moq;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.HomeUi.Tests;

/// <summary>Client#457: the menu says what is held back, and the home screen says the VPN is off.</summary>
public sealed class VpnHeldAndFailedTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(true, "Recommended VPN server zz-bbb-wg-002 is not in use yet: something is playing or a search is running.")]
    [InlineData(false, "")]
    public void TheMenu_SaysWhatIsWaiting_WhileUseVpnIsOn(bool useVpn, string expected)
    {
        // Arrange
        var choice = _fixture.GetMock<IVpnServerChoice>();
        choice.SetupGet(c => c.Waiting).Returns(
            "Recommended VPN server zz-bbb-wg-002 is not in use yet: something is playing or a search is running.");
        var vpn = Vpn(useVpn);

        // Act
        using var sut = NewSut(vpn.Object, choice.Object);

        // Assert
        Assert.Equal(expected, sut.VpnServerWaitingText);
        Assert.Equal(useVpn, sut.ShowVpnServerWaiting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheHomeChip_SaysTheVpnIsOff_WhenItCouldNotStart(bool startFailed)
    {
        // Arrange — off, and not by the viewer's choice when the start failed.
        var vpn = Vpn(useVpn: false);
        vpn.SetupGet(v => v.StartFailed).Returns(startFailed);

        // Act
        using var sut = NewSut(vpn.Object, _fixture.GetMock<IVpnServerChoice>().Object);

        // Assert
        Assert.Equal(startFailed, sut.ShowVpnIndicator);
        Assert.Equal("VPN off", sut.VpnIndicatorText);
        Assert.Equal(startFailed, sut.VpnIndicatorIsNotConnected);
        Assert.Equal(startFailed ? "VPN off · it could not start, trying again" : "VPN off", sut.VpnIndicatorLongText);
    }

    [Fact]
    public void AStageStepPendingWhenTheStartFailed_IsDropped()
    {
        // Arrange — the chip is still catching up through the stages of the start that fails.
        var vpn = Vpn(useVpn: true);
        var phase = new VpnPhaseStatus(VpnPhase.BringingTunnelUp);
        var on = true;
        vpn.SetupGet(v => v.WantsVpn).Returns(() => on);
        vpn.SetupGet(v => v.ConnectionState).Returns(() => on ? VpnConnectionState.Reconnecting : VpnConnectionState.Off);
        vpn.SetupGet(v => v.PhaseStatus).Returns(() => phase);
        using var sut = NewSut(vpn.Object, _fixture.GetMock<IVpnServerChoice>().Object);
        sut.VpnStageDisplay = new VpnStageDisplay(new StoppedClock());
        _ = sut.VpnIndicatorState;
        phase = new VpnPhaseStatus(VpnPhase.VerifyingTraffic);
        _ = sut.VpnIndicatorState;
        var pending = sut.VpnStageDisplay.NextStepIn;
        on = false;
        phase = new VpnPhaseStatus(VpnPhase.Off);
        vpn.SetupGet(v => v.StartFailed).Returns(true);

        // Act
        var chip = sut.VpnIndicatorState;

        // Assert
        Assert.NotNull(pending);
        Assert.Equal(VpnIndicator.StartFailed, chip);
        Assert.Null(sut.VpnStageDisplay.NextStepIn);
        Assert.Equal(VpnPhase.Off, sut.VpnStageDisplay.Shown.Phase);
    }

    /// <summary>No stage is ever due, so a queued step stays queued.</summary>
    private sealed class StoppedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    }

    private Mock<IVpnCoordinator> Vpn(bool useVpn)
    {
        var vpn = _fixture.GetMock<IVpnCoordinator>();
        vpn.SetupGet(v => v.WantsVpn).Returns(useVpn);
        vpn.SetupGet(v => v.ConnectionState).Returns(useVpn ? VpnConnectionState.Connected : VpnConnectionState.Off);
        vpn.SetupGet(v => v.PhaseStatus).Returns(new VpnPhaseStatus(useVpn ? VpnPhase.Connected : VpnPhase.Off));
        vpn.SetupGet(v => v.Status).Returns("");
        return vpn;
    }

    private HomeViewModel NewSut(IVpnCoordinator vpn, IVpnServerChoice choice)
    {
        var filter = _fixture.GetMock<ILeagueFilterService>();
        var preferences = new InMemorySoundPreferencesStore();
        var sounds = new UiSoundService(new NullUiSoundPlayer(), preferences);
        var notifications = new MatchEventNotificationPolicy(preferences);
        var dns = new DnsOverHttpsPreference(new InMemoryDnsPreferencesStore());
        var health = new StreamHealthDataCollectionPreference(new InMemoryStreamHealthDataCollectionPreferencesStore());
        return new HomeViewModel(
            filter.Object,
            new MenuViewModel(filter.Object, sounds, notifications, dns, health),
            _fixture.GetMock<IBadgeImageLoader>().Object,
            _fixture.GetMock<IHomeAssetLocator>().Object,
            sounds,
            notifications,
            new MatchEventBus(),
            new SelectionState(),
            _fixture.GetMock<Microsoft.Extensions.Logging.ILogger<HomeViewModel>>().Object,
            new NullDesktopUpdateService(),
            vpn: vpn,
            vpnServerChoice: choice);
    }
}
