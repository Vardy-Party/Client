using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Catalog;
using VardyParty.HomeUi.Views;
using VardyParty.Hosting;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;
using Stream = System.IO.Stream;

namespace VardyParty.HomeUi.Tests;

/// <summary>Client#379: every scanned or chosen profile is kept, named, pickable and removable.</summary>
public sealed class VpnSavedProfilesTests
{
    private static readonly string FakeKey = Convert.ToBase64String(Enumerable.Repeat((byte)3, 32).ToArray());

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly InMemoryVpnProfileStore _active = new();
    private string? _vaultText;

    private static string FakeConf(int host, string comment = "") =>
        $"{comment}[Interface]\nPrivateKey = {FakeKey}\nAddress = 10.99.0.{host}/32\nDNS = 100.64.0.0\n\n[Peer]\nPublicKey = {FakeKey}\nEndpoint = 192.0.2.{host}:51820\n";

    private Mock<IVpnProfileVault> Vault()
    {
        var vault = _fixture.GetMock<IVpnProfileVault>();
        vault.Setup(v => v.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _vaultText);
        vault.Setup(v => v.WriteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string text, CancellationToken _) =>
            {
                _vaultText = text;
                return Task.CompletedTask;
            });
        return vault;
    }

    private VpnProfileLibrary Library() => new(Vault().Object, _active);

    private Mock<IVpnProfileNamePrompt> Prompt(string? answer)
    {
        var prompt = _fixture.GetMock<IVpnProfileNamePrompt>();
        prompt.Setup(p => p.AskAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(answer);
        return prompt;
    }

    private Mock<IVpnCoordinator> NewVpn(bool useVpn = false)
    {
        var vpn = _fixture.GetMock<IVpnCoordinator>();
        vpn.SetupGet(v => v.ExitClientCount).Returns(0);
        vpn.SetupGet(v => v.CanSupply).Returns(true);
        vpn.SetupGet(v => v.Status).Returns("");
        vpn.SetupGet(v => v.WantsVpn).Returns(useVpn);
        vpn.Setup(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string conf, CancellationToken token) => _active.SaveAsync(conf, token));
        vpn.Setup(v => v.ForgetProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        return vpn;
    }

    private HomeViewModel NewSut(IVpnProfileLibrary library, IVpnCoordinator vpn, IVpnProfileInput? input = null)
    {
        var filter = _fixture.GetMock<ILeagueFilterService>();
        var preferences = new InMemorySoundPreferencesStore();
        var sounds = new UiSoundService(new NullUiSoundPlayer(), preferences);
        var notifications = new MatchEventNotificationPolicy(preferences);
        var dns = new DnsOverHttpsPreference(new InMemoryDnsPreferencesStore());
        var health = new StreamHealthDataCollectionPreference(new InMemoryStreamHealthDataCollectionPreferencesStore());
        var menu = new MenuViewModel(filter.Object, sounds, notifications, dns, health);
        return new HomeViewModel(
            filter.Object,
            menu,
            _fixture.GetMock<IBadgeImageLoader>().Object,
            _fixture.GetMock<IHomeAssetLocator>().Object,
            sounds,
            notifications,
            new MatchEventBus(),
            new SelectionState(),
            _fixture.GetMock<Microsoft.Extensions.Logging.ILogger<HomeViewModel>>().Object,
            new NullDesktopUpdateService(),
            vpn: vpn,
            vpnProfileInput: input,
            vpnProfileValidator: new WireGuardConfValidator(),
            vpnProfileLibrary: library);
    }

    private static MauiVpnProfileInput FileInput(string conf, string name) =>
        MauiVpnProfileInput.WithFileName(_ => Task.FromResult<PickedProfileFile?>(
            new PickedProfileFile(new MemoryStream(Encoding.UTF8.GetBytes(conf)), name)));

    // ---- unit: names and duplicates ----

    [Theory]
    [InlineData("# Name: Fixture North\n# Device: Quiet Otter\n", "north.conf", "Typed", "Fixture North")]
    [InlineData("# Device: Quiet Otter\n", "north.conf", "Typed", "Quiet Otter")]
    [InlineData("", "north.conf", "Typed", "north")]
    [InlineData("", null, "Typed", "Typed")]
    [InlineData("", null, null, "Profile 1")]
    [InlineData("", null, "  ", "Profile 1")]
    public async Task AProfileIsNamed_FromItself_ThenItsFile_ThenTheViewer(
        string comment, string? fileName, string? typed, string expected)
    {
        // Arrange
        var sut = Library();

        // Act
        await sut.AddAsync(FakeConf(1, comment), fileName, Prompt(typed).Object);

        // Assert
        Assert.Equal(expected, Assert.Single(await sut.ListAsync()).Name);
    }

    [Fact]
    public async Task TheSameProfileAgain_IsNotDuplicated()
    {
        // Arrange
        var sut = Library();
        await sut.AddAsync(FakeConf(1), "first.conf");

        // Act
        await sut.AddAsync(FakeConf(1, "# Device: Other\n").Replace("\n", "\r\n"), "second.conf");

        // Assert
        Assert.Equal("first", Assert.Single(await sut.ListAsync()).Name);
    }

    [Fact]
    public async Task TwoProfilesWithOneName_StayTellableApart()
    {
        // Arrange
        var sut = Library();
        await sut.AddAsync(FakeConf(1), "home.conf");

        // Act
        await sut.AddAsync(FakeConf(2), "home.conf");

        // Assert
        Assert.Equal(["home", "home (2)"], (await sut.ListAsync()).Select(p => p.Name));
    }

    // ---- business rules ----

    [Fact]
    public async Task AfterAnUpgrade_TheProfileAlreadySaved_IsOnTheList_AndInUse()
    {
        // Arrange
        await _active.SaveAsync(FakeConf(1, "# Device: Quiet Otter\n"));
        var sut = Library();

        // Act
        var list = await sut.ListAsync();

        // Assert
        var only = Assert.Single(list);
        Assert.Equal("Quiet Otter (in use)", only.Label);
        Assert.NotNull(await sut.GetAsync(only.Id));
    }

    [Fact]
    public async Task WhatTheListShows_NeverHoldsAKeyOrAddress()
    {
        // Arrange
        var sut = Library();
        await sut.AddAsync(FakeConf(1), "north.conf");

        // Act
        var shown = string.Join(' ', (await sut.ListAsync()).Select(p => p.ToString() + p.Label));

        // Assert
        Assert.DoesNotContain(FakeKey, shown);
        Assert.DoesNotContain("192.0.2", shown);
        Assert.DoesNotContain("10.99.0", shown);
    }

    [Fact]
    public async Task AListThatCannotBeRead_IsNeverWrittenOver()
    {
        // Arrange
        _vaultText = "not the list " + FakeKey;
        var sut = Library();

        // Act
        var failure = await Assert.ThrowsAsync<IOException>(() => sut.AddAsync(FakeConf(1), "north.conf"));

        // Assert
        Assert.DoesNotContain(FakeKey, failure.ToString());
        Assert.Equal("not the list " + FakeKey, _vaultText);
    }

    [Fact]
    public async Task TheProfileInUse_IsNotRemovedWhileUseVpnIsOn()
    {
        // Arrange
        await _active.SaveAsync(FakeConf(1));
        var library = Library();
        var sut = NewSut(library, NewVpn(useVpn: true).Object);
        await sut.RefreshSavedVpnProfilesAsync();

        // Act
        await sut.RemoveSavedVpnProfileAsync(sut.SavedVpnProfiles[0].Id);

        // Assert
        Assert.Equal(HomeViewModel.RemoveInUseRefused, sut.VpnStatus);
        Assert.Single(await library.ListAsync());
    }

    [Fact]
    public async Task RemovingTheProfileInUse_ForgetsIt_SoItDoesNotComeBack()
    {
        // Arrange
        var conf = FakeConf(1);
        await _active.SaveAsync(conf);
        var library = Library();
        var vpn = NewVpn();
        var sut = NewSut(library, vpn.Object);
        await sut.RefreshSavedVpnProfilesAsync();

        // Act
        await sut.RemoveSavedVpnProfileAsync(sut.SavedVpnProfiles[0].Id);

        // Assert
        Assert.Empty(await library.ListAsync());
        Assert.Null(await _active.LoadAsync());
        vpn.Verify(v => v.ForgetProfileAsync(conf, It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(sut.ShowSavedVpnProfiles);
    }

    [Fact]
    public async Task OnATelevision_TheSavedProfileIsNotCopiedIntoAList()
    {
        // Arrange
        await _active.SaveAsync(FakeConf(1));
        var sut = NewSut(Library(), NewVpn().Object);
        sut.Layout.Apply(HomeLayoutClassifier.ClassifyInitial(true, 1920, 1080, 1));

        // Act
        await sut.RefreshSavedVpnProfilesAsync();

        // Assert
        Assert.Null(_vaultText);
        Assert.False(sut.ShowSavedVpnProfiles);
    }

    [Fact]
    public async Task AddingAProfile_KeepsTheOneAlreadyInUse()
    {
        // Arrange
        await _active.SaveAsync(FakeConf(1, "# Device: Quiet Otter\n"));
        var sut = Library();

        // Act
        await sut.AddAsync(FakeConf(2), "south.conf");

        // Assert
        Assert.Equal(["Quiet Otter", "south"], (await sut.ListAsync()).Select(p => p.Name));
    }

    [Fact]
    public async Task PickingTheProfileAlreadyInUse_DoesNotRestartTheTunnel()
    {
        // Arrange
        await _active.SaveAsync(FakeConf(1));
        var vpn = NewVpn(useVpn: true);
        var sut = NewSut(Library(), vpn.Object);
        await sut.RefreshSavedVpnProfilesAsync();

        // Act
        await sut.UseSavedVpnProfileAsync(sut.SavedVpnProfiles[0].Id);

        // Assert
        vpn.Verify(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- end to end: files through the chooser and view model, then pick from the list ----

    [Fact]
    public async Task EndToEnd_TwoChosenFiles_AreListed_AndPickingTheFirstMakesItActive()
    {
        // Arrange
        var library = Library();
        var vpn = NewVpn();
        var first = FakeConf(1);
        await NewSut(library, vpn.Object, FileInput(first, "north.conf")).ChooseVpnProfileAsync();
        var sut = NewSut(library, vpn.Object, FileInput(FakeConf(2), "south.conf"));
        await sut.ChooseVpnProfileAsync();

        // Act
        await sut.UseSavedVpnProfileAsync(sut.SavedVpnProfiles.Single(p => p.Name == "north").Id);

        // Assert
        Assert.Equal(first, await _active.LoadAsync());
        Assert.Equal(["north (in use)", "south"], sut.SavedVpnProfiles.Select(p => p.Label));
        Assert.True(sut.ShowSavedVpnProfiles);
    }
}
