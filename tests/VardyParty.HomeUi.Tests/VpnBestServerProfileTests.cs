using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Catalog;
using VardyParty.Hosting;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.HomeUi.Tests;

/// <summary>Client#424: saved profiles and the menu when the tunnel follows the best server.</summary>
public sealed class VpnBestServerProfileTests
{
    private static readonly string FakeKey = Convert.ToBase64String(Enumerable.Repeat((byte)3, 32).ToArray());

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly InMemoryVpnProfileStore _active = new();
    private readonly InMemoryVpnUsePreferencesStore _preferences = new();
    private string? _vaultText;

    private static string FakeConf(int host) =>
        $"# Name: Fixture {host}\n[Interface]\nPrivateKey = {FakeKey}\nAddress = 10.99.0.2/32\nDNS = 100.64.0.0\n\n[Peer]\nPublicKey = {FakeKey}\nEndpoint = 192.0.2.{host}:51820\n";

    // ---- unit: the saved list ----

    [Fact]
    public async Task AProfileMovedToAnotherServer_IsStillTheSameSavedEntry()
    {
        // Arrange
        var library = Library();
        await library.AddAsync(FakeConf(1));
        await _active.SaveAsync(FakeConf(1));

        // Act
        await library.KeepServerVariantAsync(FakeConf(1), FakeConf(9));
        await _active.SaveAsync(FakeConf(9));
        var saved = await library.ListAsync();

        // Assert
        var entry = Assert.Single(saved);
        Assert.Equal("Fixture 1", entry.Name);
        Assert.True(entry.InUse);
        Assert.True(entry.OnRecommendedServer);
        Assert.Equal(FakeConf(1), await library.GetAsync(entry.Id));
        Assert.Equal([FakeConf(1), FakeConf(9)], await library.GetAllFormsAsync(entry.Id));
    }

    [Fact]
    public async Task MovingAProfileThatWasNeverSaved_SavesNothing()
    {
        // Arrange
        var library = Library();

        // Act
        await library.KeepServerVariantAsync(FakeConf(1), FakeConf(9));

        // Assert
        Assert.Null(_vaultText);
    }

    [Fact]
    public async Task RepeatedMovesThatDoNotTake_NeverForgetTheRunningForm()
    {
        // Arrange — on form 9, three further moves are recorded and none takes.
        var library = Library();
        await library.AddAsync(FakeConf(1));
        await library.KeepServerVariantAsync(FakeConf(1), FakeConf(9));
        await _active.SaveAsync(FakeConf(9));

        // Act
        foreach (var host in new[] { 10, 11, 12 })
        {
            await library.KeepServerVariantAsync(FakeConf(9), FakeConf(host));
        }

        var saved = await library.ListAsync();

        // Assert
        var entry = Assert.Single(saved);
        Assert.True(entry.InUse);
        Assert.Contains(FakeConf(9), await library.GetAllFormsAsync(entry.Id));
    }

    // ---- business rules and e2e: the menu ----

    [Fact]
    public async Task RemovingAMovedEntry_ForgetsEveryForm_AndEndsTheHandPick()
    {
        // Arrange — Use VPN is off, so the profile in use can be removed.
        var library = Library();
        await library.AddAsync(FakeConf(1));
        await library.KeepServerVariantAsync(FakeConf(1), FakeConf(9));
        await _active.SaveAsync(FakeConf(9));
        _preferences.SaveServerPickedByHand(true);
        var vpn = Vpn();
        vpn.SetupGet(v => v.WantsVpn).Returns(false);
        using var follower = Follower(library);
        var sut = NewSut(library, vpn.Object, follower);
        await sut.RefreshSavedVpnProfilesAsync();

        // Act
        await sut.RemoveSavedVpnProfileAsync(sut.SavedVpnProfiles.Single().Id);

        // Assert
        vpn.Verify(v => v.ForgetProfileAsync(FakeConf(1), It.IsAny<CancellationToken>()), Times.Once);
        vpn.Verify(v => v.ForgetProfileAsync(FakeConf(9), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Null(await _active.LoadAsync());
        Assert.False(follower.PickedByHand);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APickIsKeptByHand_OnlyWhenItTook(bool took)
    {
        // Arrange — a pick that fails leaves the previous profile saved.
        var library = Library();
        await library.AddAsync(FakeConf(1));
        await library.AddAsync(FakeConf(2));
        await _active.SaveAsync(FakeConf(1));
        var vpn = Vpn();
        vpn.Setup(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string conf, CancellationToken _) => took ? _active.SaveAsync(conf) : Task.CompletedTask);
        using var follower = Follower(library);
        var sut = NewSut(library, vpn.Object, follower);
        await sut.RefreshSavedVpnProfilesAsync();

        // Act
        await sut.UseSavedVpnProfileAsync(sut.SavedVpnProfiles.Single(p => !p.InUse).Id);

        // Assert
        Assert.Equal(took, follower.PickedByHand);
    }

    [Fact]
    public async Task PickingTheProfileInUse_AfterTheTunnelMovedSinceTheListWasRead_GoesBackToItsOwnServer()
    {
        // Arrange
        var library = Library();
        await library.AddAsync(FakeConf(1));
        await _active.SaveAsync(FakeConf(1));
        var vpn = Vpn();
        using var follower = Follower(library);
        var sut = NewSut(library, vpn.Object, follower);
        await sut.RefreshSavedVpnProfilesAsync();
        await library.KeepServerVariantAsync(FakeConf(1), FakeConf(9));
        await _active.SaveAsync(FakeConf(9));

        // Act
        await sut.UseSavedVpnProfileAsync(sut.SavedVpnProfiles.Single().Id);

        // Assert
        vpn.Verify(v => v.SupplyProfileAsync(FakeConf(1), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TurningOnTheMovedProfileInUse_IsNotAHandPick()
    {
        // Arrange — Use VPN is off and the entry in use was moved to another server.
        var library = Library();
        await library.AddAsync(FakeConf(1));
        await library.KeepServerVariantAsync(FakeConf(1), FakeConf(9));
        await _active.SaveAsync(FakeConf(9));
        var vpn = Vpn();
        vpn.SetupGet(v => v.WantsVpn).Returns(false);
        vpn.Setup(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string conf, CancellationToken _) => _active.SaveAsync(conf));
        using var follower = Follower(library);
        var sut = NewSut(library, vpn.Object, follower);
        await sut.RefreshSavedVpnProfilesAsync();

        // Act
        await sut.UseSavedVpnProfileAsync(sut.SavedVpnProfiles.Single().Id);

        // Assert
        vpn.Verify(v => v.SupplyProfileAsync(FakeConf(1), It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(follower.PickedByHand);
    }

    [Fact]
    public void ADisposedViewModel_NoLongerListensForTheServer()
    {
        // Arrange
        var choice = _fixture.GetMock<IVpnServerChoice>();
        var exit = _fixture.GetMock<IVpnExitDescriber>();
        var sut = NewSut(Library(), Vpn().Object, choice.Object, exit.Object);

        // Act
        sut.Dispose();

        // Assert
        choice.VerifyRemove(c => c.Changed -= It.IsAny<Action>(), Times.Once);
        exit.VerifyRemove(e => e.Updated -= It.IsAny<Action>(), Times.Once);
    }

    [Fact]
    public async Task PickingTheProfileInUse_OnARecommendedServer_GoesBackToItsOwnServer_AndStays()
    {
        // Arrange
        var library = Library();
        await library.AddAsync(FakeConf(1));
        await library.KeepServerVariantAsync(FakeConf(1), FakeConf(9));
        await _active.SaveAsync(FakeConf(9));
        var vpn = Vpn();
        vpn.Setup(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string conf, CancellationToken _) => _active.SaveAsync(conf));
        using var follower = Follower(library);
        var sut = NewSut(library, vpn.Object, follower);
        await sut.RefreshSavedVpnProfilesAsync();

        // Act
        await sut.UseSavedVpnProfileAsync(sut.SavedVpnProfiles.Single().Id);

        // Assert
        vpn.Verify(v => v.SupplyProfileAsync(FakeConf(1), It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(follower.PickedByHand);
        Assert.True(sut.ShowAutomaticVpnServer);
    }

    [Fact]
    public async Task ChoosingAutomaticAgain_HidesTheButton()
    {
        // Arrange
        var library = Library();
        _preferences.SaveServerPickedByHand(true);
        using var follower = Follower(library);
        var sut = NewSut(library, Vpn().Object, follower);

        // Act
        await sut.UseAutomaticVpnServerAsync();

        // Assert
        Assert.False(follower.PickedByHand);
        Assert.False(sut.ShowAutomaticVpnServer);
    }

    [Fact]
    public void TheMenu_NamesTheServerInUse_AndSaysWhenItWasPickedByHand()
    {
        // Arrange
        var exit = _fixture.GetMock<IVpnExitDescriber>();
        exit.SetupGet(e => e.Current).Returns(new VpnExitDescription("Good Possum", "192.0.2.1", "zz-bbb-wg-002"));
        _preferences.SaveServerPickedByHand(true);
        using var follower = Follower(Library());

        // Act
        var sut = NewSut(Library(), Vpn().Object, follower, exit.Object);

        // Assert
        Assert.Equal("VPN server: zz-bbb-wg-002 (picked by hand)", sut.VpnServerText);
        Assert.True(sut.ShowVpnServer);
    }

    private VpnProfileLibrary Library()
    {
        var vault = _fixture.GetMock<IVpnProfileVault>();
        vault.Setup(v => v.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _vaultText);
        vault.Setup(v => v.WriteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string text, CancellationToken _) =>
            {
                _vaultText = text;
                return Task.CompletedTask;
            });
        return new VpnProfileLibrary(vault.Object, _active);
    }

    private VpnServerFollower Follower(IVpnProfileLibrary library) =>
        new(
            _fixture.GetMock<IBestVpnServerApi>().Object,
            _fixture.GetMock<IVpnRelayList>().Object,
            null,
            _active,
            _preferences,
            new ViewingActivity(),
            NullLogger<VpnServerFollower>.Instance,
            library);

    private Mock<IVpnCoordinator> Vpn()
    {
        var vpn = _fixture.GetMock<IVpnCoordinator>();
        vpn.SetupGet(v => v.ExitClientCount).Returns(0);
        vpn.SetupGet(v => v.CanSupply).Returns(true);
        vpn.SetupGet(v => v.WantsVpn).Returns(true);
        vpn.SetupGet(v => v.UsesRemoteExit).Returns(false);
        vpn.SetupGet(v => v.Status).Returns("");
        return vpn;
    }

    private HomeViewModel NewSut(
        IVpnProfileLibrary library,
        IVpnCoordinator vpn,
        IVpnServerChoice choice,
        IVpnExitDescriber? exit = null)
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
            vpnProfileLibrary: library,
            vpnServerChoice: choice,
            vpnExit: exit);
    }
}
