using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Catalog;
using VardyParty.HomeUi;
using VardyParty.Hosting;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.HomeUi.Tests;

/// <summary>Client#210: a search refused while the exit was coming up runs again when it connects.</summary>
public sealed class VpnExitSearchRetryTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    // ---- business rule: the view model ----

    [Fact]
    public void RefusedSearch_WhenTheExitConnects_PicksTheGameAgainOnce()
    {
        // Arrange
        var vpn = Coordinator(VpnConnectionState.Reconnecting);
        using var sut = NewViewModel(vpn.Object);
        var picked = new List<Game>();
        sut.GamePicked += picked.Add;
        var game = _fixture.Create<Game>();
        sut.NoteSearchOutcome(game, new StreamResolutionOutcome { VpnRefused = true });

        // Act
        vpn.SetupGet(v => v.ConnectionState).Returns(VpnConnectionState.Connected);
        vpn.Raise(v => v.Changed += null);
        sut.FlushPendingApply();
        vpn.Raise(v => v.Changed += null);
        sut.FlushPendingApply();

        // Assert
        Assert.Same(game, Assert.Single(picked));
    }

    [Fact]
    public void ASearchThatFailedForAnotherReason_IsNotRunAgain()
    {
        // Arrange
        var vpn = Coordinator(VpnConnectionState.Reconnecting);
        using var sut = NewViewModel(vpn.Object);
        var picked = new List<Game>();
        sut.GamePicked += picked.Add;
        sut.NoteSearchOutcome(_fixture.Create<Game>(), new StreamResolutionOutcome { NoWorkingStreams = true });

        // Act
        vpn.SetupGet(v => v.ConnectionState).Returns(VpnConnectionState.Connected);
        vpn.Raise(v => v.Changed += null);
        sut.FlushPendingApply();

        // Assert
        Assert.Empty(picked);
    }

    // ---- e2e: a real coordinator that wants VPN, then its exit comes up and proves itself ----

    [Fact]
    public async Task RealCoordinator_WaitingForTheExit_WhenItsTunnelComesUp_PicksTheGameAgain()
    {
        // Arrange — Use VPN is on, nothing supplies an exit yet; the search was refused
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("local-service was not found."));
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var dialer = _fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new System.IO.MemoryStream());
        var preferences = new InMemoryVpnUsePreferencesStore();
        preferences.SaveUseVpn(true);
        using var coordinator = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            new VpnClientTransport(),
            usePreferences: preferences,
            ownRouteDialerFactory: _ => dialer.Object);
        using var sut = NewViewModel(coordinator);
        var picked = new List<Game>();
        sut.GamePicked += picked.Add;
        var game = _fixture.Create<Game>();
        var before = coordinator.ConnectionState;
        sut.NoteSearchOutcome(game, new StreamResolutionOutcome { VpnRefused = true, VpnRefusalText = VpnRefusalText.ExitOfflineText });

        // Act
        await coordinator.SupplyProfileAsync("[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n");
        for (var i = 0; i < 200 && picked.Count == 0; i++)
        {
            sut.FlushPendingApply();
            await Task.Delay(25);
        }

        // Assert
        Assert.NotEqual(VpnConnectionState.Connected, before);
        Assert.Equal(VpnConnectionState.Connected, coordinator.ConnectionState);
        Assert.Same(game, Assert.Single(picked));
    }

    private Mock<IVpnCoordinator> Coordinator(VpnConnectionState state)
    {
        var vpn = _fixture.GetMock<IVpnCoordinator>();
        vpn.SetupGet(v => v.ConnectionState).Returns(state);
        vpn.SetupGet(v => v.WantsVpn).Returns(true);
        vpn.SetupGet(v => v.PhaseStatus).Returns(new VpnPhaseStatus(VpnPhase.Connected));
        return vpn;
    }

    private HomeViewModel NewViewModel(IVpnCoordinator vpn)
    {
        var filter = _fixture.GetMock<ILeagueFilterService>();
        var preferences = new InMemorySoundPreferencesStore();
        var sounds = new UiSoundService(new NullUiSoundPlayer(), preferences);
        var notifications = new MatchEventNotificationPolicy(preferences);
        var menu = new MenuViewModel(
            filter.Object,
            sounds,
            notifications,
            new DnsOverHttpsPreference(new InMemoryDnsPreferencesStore()),
            new StreamHealthDataCollectionPreference(new InMemoryStreamHealthDataCollectionPreferencesStore()));
        return new HomeViewModel(
            filter.Object,
            menu,
            _fixture.GetMock<IBadgeImageLoader>().Object,
            _fixture.GetMock<IHomeAssetLocator>().Object,
            sounds,
            notifications,
            new MatchEventBus(),
            new SelectionState(),
            NullLogger<HomeViewModel>.Instance,
            new NullDesktopUpdateService(),
            vpn: vpn);
    }
}
