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
        var game = ShowOnBoard(sut);
        sut.NoteSearchOutcome(game, new StreamResolutionOutcome { VpnRefused = true });

        // Act
        vpn.SetupGet(v => v.ConnectionState).Returns(VpnConnectionState.Connected);
        vpn.Raise(v => v.Changed += null);
        sut.FlushPendingApply();
        vpn.Raise(v => v.Changed += null);
        sut.FlushPendingApply();

        // Assert
        Assert.Equal(game.Home, Assert.Single(picked).Home);
    }

    [Fact]
    public void ASearchThatFailedForAnotherReason_IsNotRunAgain()
    {
        // Arrange
        var vpn = Coordinator(VpnConnectionState.Reconnecting);
        using var sut = NewViewModel(vpn.Object);
        var picked = new List<Game>();
        sut.GamePicked += picked.Add;
        sut.NoteSearchOutcome(ShowOnBoard(sut), new StreamResolutionOutcome { NoWorkingStreams = true });

        // Act
        vpn.SetupGet(v => v.ConnectionState).Returns(VpnConnectionState.Connected);
        vpn.Raise(v => v.Changed += null);
        sut.FlushPendingApply();

        // Assert
        Assert.Empty(picked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AfterSignOutOrAnExpiredSession_TheExitConnecting_OpensNothing(bool signOut)
    {
        // Arrange
        var vpn = Coordinator(VpnConnectionState.Reconnecting);
        using var sut = NewViewModel(vpn.Object);
        var picked = new List<Game>();
        sut.GamePicked += picked.Add;
        sut.NoteSearchOutcome(ShowOnBoard(sut), new StreamResolutionOutcome { VpnRefused = true });
        if (signOut)
            sut.RequestSignOut();
        else
            sut.UpdateGames(new Dictionary<string, List<Game>>());

        // Act
        vpn.SetupGet(v => v.ConnectionState).Returns(VpnConnectionState.Connected);
        vpn.Raise(v => v.Changed += null);
        sut.FlushPendingApply();

        // Assert
        Assert.Empty(picked);
    }

    [Fact]
    public void AGameThatHasLeftTheBoard_IsNotOpened()
    {
        // Arrange
        var vpn = Coordinator(VpnConnectionState.Reconnecting);
        using var sut = NewViewModel(vpn.Object);
        var picked = new List<Game>();
        sut.GamePicked += picked.Add;
        ShowOnBoard(sut);
        sut.NoteSearchOutcome(_fixture.Create<Game>(), new StreamResolutionOutcome { VpnRefused = true });

        // Act
        vpn.SetupGet(v => v.ConnectionState).Returns(VpnConnectionState.Connected);
        vpn.Raise(v => v.Changed += null);
        sut.FlushPendingApply();

        // Assert
        Assert.Empty(picked);
    }

    [Fact]
    public void WhenTheExitConnectsBeforeTheFinishedSearchReleasesItsCard_TheRetryIsNotLost()
    {
        // Arrange — the first pick holds its card until the head reports the search ended
        var vpn = Coordinator(VpnConnectionState.Reconnecting);
        using var sut = NewViewModel(vpn.Object);
        var picked = new List<Game>();
        sut.GamePicked += picked.Add;
        var game = ShowOnBoard(sut);
        sut.Rows[0].Cards[0].Pick();
        sut.NoteSearchOutcome(game, new StreamResolutionOutcome { VpnRefused = true });
        vpn.SetupGet(v => v.ConnectionState).Returns(VpnConnectionState.Connected);
        vpn.Raise(v => v.Changed += null);
        sut.FlushPendingApply();

        // Act
        sut.OnStreamResolutionEnded();
        sut.FlushPendingApply();

        // Assert
        Assert.Equal(2, picked.Count);
    }

    private Game ShowOnBoard(HomeViewModel sut)
    {
        var game = _fixture.Build<Game>()
            .With(g => g.BBCHome, "")
            .With(g => g.BBCAway, "")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCLeague, "")
            .With(g => g.IsFinished, false)
            .With(g => g.IsInProgress, false)
            .With(g => g.Start, DateTime.UtcNow.AddHours(2))
            .With(g => g.HomeBadgeUrl, "")
            .With(g => g.AwayBadgeUrl, "")
            .Create();
        sut.UpdateGames(new Dictionary<string, List<Game>> { ["League Alpha"] = [game] });
        sut.FlushPendingApply();
        return game;
    }

    // ---- e2e: a real coordinator that wants VPN, then its exit comes up and proves itself ----

    [Fact]
    public async Task RealCoordinator_WaitingForTheExit_WhenItsTunnelComesUp_PicksTheGameAgain()
    {
        // Arrange — Use VPN is on, nothing supplies an exit yet; the search was refused
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found.")));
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
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            usePreferences: preferences,
            ownRouteDialerFactory: _ => dialer.Object);
        using var sut = NewViewModel(coordinator);
        var picked = new List<Game>();
        sut.GamePicked += picked.Add;
        var game = ShowOnBoard(sut);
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
        Assert.Equal(game.Home, Assert.Single(picked).Home);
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
        filter.Setup(f => f.IsLeagueVisible(It.IsAny<string?>())).Returns(true);
        filter.Setup(f => f.FilterGames(It.IsAny<IEnumerable<Game>?>()))
            .Returns((IEnumerable<Game>? games) => System.Linq.Enumerable.ToList(games ?? []));
        filter.Setup(f => f.GetKnownLeagues(It.IsAny<IDictionary<string, List<Game>>?>()))
            .Returns((IDictionary<string, List<Game>>? all) => all is null ? [] : new List<string>(all.Keys));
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
