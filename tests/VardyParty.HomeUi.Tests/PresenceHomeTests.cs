using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Controls;
using Moq;
using VardyParty.Catalog;
using VardyParty.HomeUi;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.HomeUi.Tests;

/// <summary>The menu's nickname box and the watchers line on the cards (Client#378).</summary>
public sealed class PresenceHomeTests : IDisposable
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly Mock<INicknameService> _nicknames;
    private readonly Mock<IPresenceRuntime> _runtime;
    private readonly PresenceSession _presence = new();
    private readonly HomeViewModel _sut;

    public PresenceHomeTests()
    {
        _fixture.GetMock<IVpnCoordinator>().SetupGet(v => v.ExitClientCount).Returns(0);
        var filter = _fixture.GetMock<ILeagueFilterService>();
        filter.Setup(f => f.FilterGames(It.IsAny<IEnumerable<Game>?>()))
            .Returns((IEnumerable<Game>? games) => games?.ToList() ?? new List<Game>());
        filter.Setup(f => f.GetKnownLeagues(It.IsAny<IDictionary<string, List<Game>>?>()))
            .Returns((IDictionary<string, List<Game>>? games) => games?.Keys.ToList() ?? new List<string>());
        filter.Setup(f => f.IsLeagueVisible(It.IsAny<string?>())).Returns(true);
        var images = _fixture.GetMock<IBadgeImageLoader>();
        images.Setup(i => i.LoadRemoteAsync(It.IsAny<string?>())).ReturnsAsync((ImageSource?)null);
        images.Setup(i => i.LoadLocalAsync(It.IsAny<string?>())).ReturnsAsync((ImageSource?)null);
        var assets = _fixture.GetMock<IHomeAssetLocator>();
        assets.Setup(a => a.ResolveLeagueLogoPathAsync(It.IsAny<Game>())).ReturnsAsync((string?)null);

        _nicknames = _fixture.GetMock<INicknameService>();
        _nicknames.Setup(n => n.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NicknameResult(NicknameOutcome.Ok, "Pip"));
        _runtime = _fixture.GetMock<IPresenceRuntime>();

        var preferences = new InMemorySoundPreferencesStore();
        var sounds = new UiSoundService(new NullUiSoundPlayer(), preferences);
        var notifications = new MatchEventNotificationPolicy(preferences);
        var menu = new MenuViewModel(
            filter.Object,
            sounds,
            notifications,
            new DnsOverHttpsPreference(new InMemoryDnsPreferencesStore()),
            new StreamHealthDataCollectionPreference(new InMemoryStreamHealthDataCollectionPreferencesStore()));
        _sut = new HomeViewModel(
            filter.Object,
            menu,
            images.Object,
            assets.Object,
            sounds,
            notifications,
            new MatchEventBus(),
            new SelectionState(),
            _fixture.Create<ILogger<HomeViewModel>>(),
            new NullDesktopUpdateService(),
            presence: _presence,
            nicknames: _nicknames.Object,
            presenceRuntime: _runtime.Object);
        _sut.CanSignOut = true;
    }

    public void Dispose()
    {
        _sut.Dispose();
        _presence.Dispose();
    }

    [Fact]
    public void TheHomePage_StartsPresence_AndTellsItWhoIsSignedIn()
    {
        // Arrange
        var signedIn = _presence.Target.Connect;

        // Act
        _sut.CanSignOut = false;

        // Assert
        _runtime.Verify(r => r.Start(), Times.Once);
        Assert.True(signedIn);
        Assert.False(_presence.Target.Connect);
        Assert.False(_sut.ShowNickname);
    }

    [Fact]
    public void OpeningTheMenu_ShowsTheStoredNickname()
    {
        // Arrange
        var closed = _sut.NicknameText;

        // Act
        _sut.ToggleMenu();

        // Assert
        Assert.Equal(string.Empty, closed);
        Assert.Equal("Pip", _sut.NicknameText);
    }

    [Theory]
    [InlineData(NicknameOutcome.Taken, null, HomeViewModel.NicknameTakenText)]
    [InlineData(NicknameOutcome.Invalid, "A nickname is 2 to 10 characters", "A nickname is 2 to 10 characters")]
    [InlineData(NicknameOutcome.Invalid, null, HomeViewModel.NicknameInvalidText)]
    [InlineData(NicknameOutcome.Failed, null, HomeViewModel.NicknameFailedText)]
    public async Task ARefusedNickname_SaysWhy_AndKeepsTheTypedText(
        NicknameOutcome outcome, string? error, string expected)
    {
        // Arrange
        _nicknames.Setup(n => n.SetAsync("Marlowe", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NicknameResult(outcome, Error: error));
        _sut.NicknameText = "Marlowe";

        // Act
        await _sut.SaveNicknameAsync();

        // Assert
        Assert.Equal(expected, _sut.NicknameStatus);
        Assert.Equal("Marlowe", _sut.NicknameText);
    }

    [Fact]
    public async Task ASavedNickname_ShowsWhatWasStored()
    {
        // Arrange
        _nicknames.Setup(n => n.SetAsync(" Marlowe ", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NicknameResult(NicknameOutcome.Ok, "Marlowe"));
        _sut.NicknameText = " Marlowe ";

        // Act
        await _sut.SaveNicknameAsync();

        // Assert
        Assert.Equal("Marlowe", _sut.NicknameText);
        Assert.Equal(HomeViewModel.NicknameSavedText, _sut.NicknameStatus);
    }

    [Fact]
    public void ARoster_PutsWatchersOnTheirMatchCard_AndOnlyThatOne()
    {
        // Arrange
        var watched = Fixture("Northbridge Rovers", "Eastvale Athletic");
        var other = Fixture("Westmoor Town", "Southgate City");
        _sut.UpdateGames(new Dictionary<string, List<Game>> { ["Harbour League"] = [watched, other] });
        _sut.FlushPendingApply();

        // Act
        _presence.Receive(new PresenceRosterMessage(new Dictionary<string, IReadOnlyList<string?>>
        {
            [PresenceMatchKey.For(watched)!] = ["Pip", null, "Marlowe"],
        }));
        _sut.FlushPendingApply();

        // Assert
        var cards = _sut.Rows[0].Cards;
        var card = cards.Single(c => c.Game.Home == watched.Home);
        Assert.Equal("Pip, another viewer", card.WatcherNames);
        Assert.Equal("+1", card.WatcherExtra);
        Assert.False(cards.Single(c => c.Game.Home == other.Home).HasWatchers);
    }

    [Theory]
    [InlineData(NicknameOutcome.Failed)]
    [InlineData(NicknameOutcome.Ok)]
    public async Task SavingABlankBox_WithNoNameShown_ReleasesNothing(NicknameOutcome read)
    {
        // Arrange
        _nicknames.Setup(n => n.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NicknameResult(read));
        _sut.ToggleMenu();

        // Act
        await _sut.SaveNicknameAsync();

        // Assert
        _nicknames.Verify(n => n.SetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ClearingAShownName_ReleasesIt()
    {
        // Arrange
        _nicknames.Setup(n => n.SetAsync(string.Empty, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NicknameResult(NicknameOutcome.Ok));
        _sut.ToggleMenu();
        _sut.NicknameText = string.Empty;

        // Act
        await _sut.SaveNicknameAsync();

        // Assert
        Assert.Equal(HomeViewModel.NicknameRemovedText, _sut.NicknameStatus);
    }

    private Game Fixture(string home, string away) => _fixture.Build<Game>()
        .With(g => g.Home, home)
        .With(g => g.Away, away)
        .With(g => g.ApiLeague, "Harbour League")
        .With(g => g.League, "Harbour League")
        .With(g => g.BBCHome, string.Empty)
        .With(g => g.BBCAway, string.Empty)
        .With(g => g.BBCLeague, string.Empty)
        .With(g => g.StatusText, string.Empty)
        .With(g => g.IsFinished, false)
        .With(g => g.IsInProgress, false)
        .With(g => g.IsHalfTime, false)
        .Without(g => g.Minute)
        .With(g => g.HomeBadgeUrl, string.Empty)
        .With(g => g.AwayBadgeUrl, string.Empty)
        .With(g => g.Start, DateTime.UtcNow.AddHours(2))
        .Create();
}
