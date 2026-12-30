using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Maui.Controls;
using Moq;
using VardyParty.Catalog;
using VardyParty.HomeUi;
using VardyParty.HomeUi.Views;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.HomeUi.Tests;

public sealed class HomeViewModelTests : IDisposable
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly Mock<ILeagueFilterService> _filter;
    private readonly Mock<IBadgeImageLoader> _images;
    private readonly Mock<IHomeAssetLocator> _assets;
    private readonly MatchEventNotificationPolicy _notifications;
    private readonly MatchEventBus _bus = new();
    private readonly SelectionState _selection = new();
    private readonly HomeViewModel _sut;

    public HomeViewModelTests()
    {
        // The fixture would invent a number of other devices for the chip; a coordinator starts with none.
        _fixture.GetMock<IVpnCoordinator>().SetupGet(v => v.ExitClientCount).Returns(0);
        _filter = _fixture.GetMock<ILeagueFilterService>();
        _filter
            .Setup(f => f.FilterGames(It.IsAny<IEnumerable<Game>?>()))
            .Returns((IEnumerable<Game>? games) => games?.ToList() ?? new List<Game>());
        _filter
            .Setup(f => f.GetKnownLeagues(It.IsAny<IDictionary<string, List<Game>>?>()))
            .Returns((IDictionary<string, List<Game>>? dict) =>
                dict?.Keys.ToList() ?? new List<string>());
        _filter.Setup(f => f.IsLeagueVisible(It.IsAny<string?>())).Returns(true);

        _images = _fixture.GetMock<IBadgeImageLoader>();
        _images.Setup(i => i.LoadRemoteAsync(It.IsAny<string?>())).ReturnsAsync((ImageSource?)null);
        _images.Setup(i => i.LoadLocalAsync(It.IsAny<string?>())).ReturnsAsync((ImageSource?)null);

        _assets = _fixture.GetMock<IHomeAssetLocator>();
        _assets.Setup(a => a.ResolveLeagueLogoPathAsync(It.IsAny<Game>()))
            .ReturnsAsync((string?)null);

        var preferences = new InMemorySoundPreferencesStore();
        var sounds = new UiSoundService(new NullUiSoundPlayer(), preferences);
        _notifications = new MatchEventNotificationPolicy(preferences);
        var dns = new DnsOverHttpsPreference(new InMemoryDnsPreferencesStore());
        var health = new StreamHealthDataCollectionPreference(new InMemoryStreamHealthDataCollectionPreferencesStore());
        var menu = new MenuViewModel(_filter.Object, sounds, _notifications, dns, health);
        _sut = new HomeViewModel(
            _filter.Object,
            menu,
            _images.Object,
            _assets.Object,
            sounds,
            _notifications,
            _bus,
            _selection,
            NullLogger<HomeViewModel>.Instance,
            new NullDesktopUpdateService(),
            localServiceUpdates: null,
            remoteCompute: null,
            Microsoft.Extensions.Options.Options.Create(new GamesApiSettings
            {
                CallTimeoutSeconds = 5,
                MaxRetries = 0,
                RefreshSchedule = 60,
                M3U8CallTimeoutSeconds = 5,
                LeagueAcronyms = ["ZFA"],
            }));
    }

    public void Dispose() => _sut.Dispose();

    [Fact]
    public void Starts_AsLoading_NotEmpty()
    {
        Assert.True(_sut.IsContentLoading);
        Assert.False(_sut.HasGames);
        Assert.False(_sut.ShowEmptyState);
        Assert.False(_sut.HasPendingWork);
    }

    [Fact]
    public void UpdateGames_WithoutFlush_QueuesWork_AndKeepsLoading()
    {
        var queued = 0;
        _sut.WorkQueued += () => queued++;

        _sut.UpdateGames(CatalogWithOneGame());

        Assert.True(_sut.HasPendingWork);
        Assert.True(_sut.IsContentLoading);
        Assert.False(_sut.ShowEmptyState);
        Assert.Empty(_sut.Rows);
        Assert.True(queued >= 1);
    }

    [Fact]
    public void FlushPendingApply_CoalescesToLatestQueuedCatalog()
    {
        _sut.UpdateGames(CatalogWithOneGame("Alpha"));
        _sut.UpdateGames(CatalogWithOneGame("Beta"));
        _sut.FlushPendingApply();

        Assert.Equal("Beta", _sut.Rows[0].Cards[0].HomeTeam);
        Assert.False(_sut.HasPendingWork);
    }

    [Fact]
    public void FlushPendingApply_FirstCatalog_StopsLoading_AndRaisesGamesUpdated()
    {
        var updated = 0;
        _sut.GamesUpdated += count => updated = count;

        _sut.UpdateGames(CatalogWithOneGame());
        _sut.FlushPendingApply();

        Assert.False(_sut.IsContentLoading);
        Assert.True(_sut.ShowGameRows);
        Assert.True(_sut.HasGames);
        Assert.False(_sut.ShowEmptyState);
        Assert.False(_sut.HasPendingWork);
        Assert.Equal(1, updated);
        Assert.Equal(1, _sut.GameCount);
        Assert.Single(_sut.Rows);
        Assert.Single(_sut.Rows[0].Cards);
        Assert.True(_sut.Rows[0].Cards[0].RequestsInitialFocus);
    }

    [Fact]
    public void FlushPendingApply_EmptyDeliveredCatalog_IsReady_ShowsEmptyState()
    {
        // Arrange: the enriched service never publishes before its first API
        // fetch, so ANY non-null board is a real delivery — including a
        // legitimately empty one (late night, all matches finished: the API
        // answers 404 and the client delivers an empty board). That must
        // settle the crest and show the empty state, never spin forever.
        var emptyDeliveredBoard = new Dictionary<string, List<Game>>();

        // Act
        _sut.UpdateGames(emptyDeliveredBoard);
        _sut.FlushPendingApply();

        // Assert
        Assert.False(_sut.IsContentLoading);
        Assert.False(_sut.HasGames);
        Assert.True(_sut.ShowEmptyState);
        Assert.Empty(_sut.Rows);
        Assert.Equal(0, _sut.GameCount);
        Assert.NotEqual(HomeViewModel.LoadingSubtitle, _sut.Subtitle);
    }

    [Fact]
    public void FlushPendingApply_AllLeaguesFilteredOut_IsReady_ShowsEmptyState()
    {
        // Arrange: the board HAS API data but the user hid every league — that
        // is a delivered, settled board, so the empty state (not the spinner)
        // must show.
        _filter
            .Setup(f => f.FilterGames(It.IsAny<IEnumerable<Game>?>()))
            .Returns(new List<Game>());
        _sut.UpdateGames(CatalogWithOneGame());

        // Act
        _sut.FlushPendingApply();

        // Assert
        Assert.False(_sut.IsContentLoading);
        Assert.False(_sut.HasGames);
        Assert.True(_sut.ShowEmptyState);
        Assert.Equal("0 games", _sut.Subtitle);
    }

    [Fact]
    public void FlushPendingApply_NullCatalog_IsLoadingAgain()
    {
        _sut.UpdateGames(CatalogWithOneGame());
        _sut.FlushPendingApply();

        _sut.UpdateGames(null);
        _sut.FlushPendingApply();

        Assert.True(_sut.IsContentLoading);
        Assert.False(_sut.HasGames);
        Assert.False(_sut.ShowEmptyState);
        Assert.Empty(_sut.Rows);
    }

    [Fact]
    public void RearmInitialFocus_AfterConsumedFlag_ReArmsFirstCard()
    {
        // Arrange - an earlier HomeView consumed the one-shot flag.
        _sut.UpdateGames(CatalogWithOneGame("Alpha"));
        _sut.FlushPendingApply();
        _sut.Rows[0].Cards[0].TryConsumeInitialFocus();

        // Act
        var armed = _sut.RearmInitialFocus();

        // Assert
        Assert.True(armed);
        Assert.True(_sut.Rows[0].Cards[0].RequestsInitialFocus);
    }

    [Fact]
    public void RearmInitialFocus_NoCatalogYet_ReturnsFalse()
    {
        // Arrange - construction only: the catalog has not arrived.

        // Act
        var armed = _sut.RearmInitialFocus();

        // Assert
        Assert.False(armed);
    }

    [Fact]
    public void RearmInitialFocus_EmptyCatalog_ReturnsFalse()
    {
        // Arrange
        _sut.UpdateGames(new Dictionary<string, List<Game>>());
        _sut.FlushPendingApply();

        // Act
        var armed = _sut.RearmInitialFocus();

        // Assert
        Assert.False(armed);
    }

    [Fact]
    public void FlushPendingApply_SecondCatalog_DoesNotReArmInitialFocus()
    {
        _sut.UpdateGames(CatalogWithOneGame("Alpha"));
        _sut.FlushPendingApply();
        _sut.Rows[0].Cards[0].TryConsumeInitialFocus();

        _sut.UpdateGames(CatalogWithOneGame("Beta"));
        _sut.FlushPendingApply();

        Assert.False(_sut.Rows[0].Cards[0].RequestsInitialFocus);
    }

    [Fact]
    public void Subtitle_StartsAsLoading_NeverZeroGames()
    {
        // Arrange: construction only — no catalog delivered yet.

        // Act
        var subtitle = _sut.Subtitle;

        // Assert
        Assert.Equal(HomeViewModel.LoadingSubtitle, subtitle);
    }

    [Fact]
    public void Subtitle_NullCatalogWhileLoading_StaysLoading()
    {
        // Arrange: the games feed is a BehaviorSubject seeded with null, so
        // subscribing delivers a null board before the first real catalog —
        // this used to render "0 games" under the spinning crest.
        _sut.UpdateGames(null);

        // Act
        _sut.FlushPendingApply();

        // Assert
        Assert.True(_sut.IsContentLoading);
        Assert.Equal(HomeViewModel.LoadingSubtitle, _sut.Subtitle);
    }

    [Fact]
    public void Subtitle_FirstCatalog_ShowsGameCount()
    {
        // Arrange: the startup null emit, then the first real catalog.
        _sut.UpdateGames(null);
        _sut.FlushPendingApply();
        _sut.UpdateGames(CatalogWithUpcomingGames(1));

        // Act
        _sut.FlushPendingApply();

        // Assert
        Assert.False(_sut.IsContentLoading);
        Assert.Equal("1 game", _sut.Subtitle);
    }

    [Fact]
    public void Subtitle_Refresh_ShowsCountsAndLiveGames()
    {
        // Arrange: first catalog applied, then a refresh adds a live game.
        _sut.UpdateGames(CatalogWithUpcomingGames(1));
        _sut.FlushPendingApply();
        _sut.UpdateGames(CatalogWithUpcomingGames(2, liveGames: 1));

        // Act
        _sut.FlushPendingApply();

        // Assert
        Assert.Equal("3 games · 1 live", _sut.Subtitle);
    }

    [Fact]
    public void Subtitle_EmptyDeliveredCatalog_Reads0Games_NotLoading()
    {
        // Arrange: the service never publishes before its first API fetch, so
        // an empty non-null board is a genuine delivery (the API answers 404
        // when its catalog is empty) — the subtitle must read "0 games", and
        // the crest must settle rather than spin forever.
        _sut.UpdateGames(new Dictionary<string, List<Game>>());

        // Act
        _sut.FlushPendingApply();

        // Assert
        Assert.False(_sut.IsContentLoading);
        Assert.NotEqual(HomeViewModel.LoadingSubtitle, _sut.Subtitle);
        Assert.Contains("0 games", _sut.Subtitle);
    }

    [Fact]
    public void Subtitle_SignOutNullCatalog_ReturnsToLoading()
    {
        // Arrange: a real catalog applied, then sign-out clears the feed.
        _sut.UpdateGames(CatalogWithUpcomingGames(1));
        _sut.FlushPendingApply();
        _sut.UpdateGames(null);

        // Act
        _sut.FlushPendingApply();

        // Assert
        Assert.True(_sut.IsContentLoading);
        Assert.Equal(HomeViewModel.LoadingSubtitle, _sut.Subtitle);
    }

    [Fact]
    public void LeagueToggles_FillOnlyWhenMenuIsOpen()
    {
        _sut.UpdateGames(CatalogWithOneGame());
        _sut.FlushPendingApply();
        Assert.Empty(_sut.LeagueToggles);

        _sut.ToggleMenu();

        Assert.True(_sut.IsMenuOpen);
        Assert.Contains(_sut.LeagueToggles, t => t.Name == "League Alpha");
    }

    [Fact]
    public void SetError_WithoutFlush_IsPending_ThenFlushAppliesBanner()
    {
        _sut.SetError("catalog down");
        Assert.True(_sut.HasPendingWork);
        Assert.False(_sut.HasError);

        _sut.FlushPendingApply();

        Assert.True(_sut.HasError);
        Assert.Equal("catalog down", _sut.ErrorMessage);
        Assert.False(_sut.HasPendingWork);
    }

    [Fact]
    public void FlushPendingApply_CatalogBoard_DoesNotBlankExistingBanner()
    {
        _sut.SetLanWarning("Local service unavailable. Ensure VardyParty Local Service is running on your LAN.");
        _sut.FlushPendingApply();
        Assert.True(_sut.HasError);

        _sut.UpdateGames(CatalogWithOneGame());
        _sut.SetServiceError(null);
        _sut.FlushPendingApply();

        Assert.True(_sut.HasError);
        Assert.Contains("Local service unavailable", _sut.ErrorMessage, StringComparison.Ordinal);
        Assert.True(_sut.HasGames);
    }

    [Fact]
    public void OnStreamResolutionEnded_ClearsResolvingOnFlush()
    {
        _sut.UpdateGames(CatalogWithOneGame());
        _sut.FlushPendingApply();
        _sut.Rows[0].Cards[0].Pick();
        Assert.True(_sut.Rows[0].Cards[0].IsResolving);

        _sut.OnStreamResolutionEnded();
        Assert.True(_sut.Rows[0].Cards[0].IsResolving);

        _sut.FlushPendingApply();
        Assert.False(_sut.Rows[0].Cards[0].IsResolving);
        Assert.False(_sut.HasPendingWork);
    }

    [Fact]
    public async Task LoadImagesAsync_StaleEpoch_DoesNotPaintDiscardedCards()
    {
        var gate = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var image = new FileImageSource { File = "stale-badge.png" };
        _images.Setup(i => i.LoadRemoteAsync(It.IsAny<string?>())).Returns(gate.Task);

        _sut.UpdateGames(CatalogWithOneGame("Alpha"));
        _sut.FlushPendingApply();
        var staleCard = _sut.Rows[0].Cards[0];

        await WaitUntilAsync(() =>
            _images.Invocations.Any(c => c.Method.Name == nameof(IBadgeImageLoader.LoadRemoteAsync)));

        _sut.UpdateGames(CatalogWithOneGame("Beta"));
        _sut.FlushPendingApply();
        var liveCard = _sut.Rows[0].Cards[0];

        gate.SetResult(image);
        await WaitUntilAsync(() => _sut.HasPendingWork);
        _sut.FlushPendingApply();

        Assert.Null(staleCard.HomeBadge);
        Assert.NotNull(liveCard.HomeBadge);
    }

    [Fact]
    public void FlushPendingApply_Refresh_UpdatesCardsInPlace_SameInstances()
    {
        // Arrange: same fixture, fresh Game instance with a new score.
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 0, awayScore: 0, minute: 10));
        _sut.FlushPendingApply();
        var row = _sut.Rows[0];
        var card = row.Cards[0];

        // Act
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 1, awayScore: 0, minute: 23));
        _sut.FlushPendingApply();

        // Assert: no re-materialization — the SAME row and card instances,
        // with updated INPC properties.
        Assert.Same(row, _sut.Rows[0]);
        Assert.Same(card, _sut.Rows[0].Cards[0]);
        Assert.Equal("1 - 0", card.ScoreText);
        Assert.Contains("23", card.StatusText);
    }

    [Fact]
    public void FlushPendingApply_Refresh_TitleCasesAllCapsApiLeagueInPlace()
    {
        // Arrange — the shell is built with GamesApi:LeagueAcronyms = ["ZFA"].
        _sut.UpdateGames(CatalogWithNamedLeague("ZFA NORTHERN CUP", bbcLeague: null, resolvedLeague: null));
        _sut.FlushPendingApply();
        var row = Assert.Single(_sut.Rows);
        var card = Assert.Single(row.Cards);
        var firstHeading = row.League;

        // Act
        _sut.UpdateGames(CatalogWithNamedLeague(
            "ZFA NORTHERN CUP",
            bbcLeague: "ZFA Northern Cup",
            resolvedLeague: "ZFA Northern Cup"));
        _sut.FlushPendingApply();

        // Assert
        Assert.Equal("ZFA Northern Cup", firstHeading);
        Assert.Equal("ZFA NORTHERN CUP", card.Game.League);
        Assert.Same(row, Assert.Single(_sut.Rows));
        Assert.Same(card, Assert.Single(_sut.Rows[0].Cards));
        Assert.Equal("ZFA Northern Cup", _sut.Rows[0].League);
        Assert.Equal("ZFA NORTHERN CUP", _sut.Rows[0].Cards[0].Game.ApiLeague);
    }

    [Fact]
    public void FlushPendingApply_Refresh_UpdatesLeagueHeadingSpellingOnExistingRow()
    {
        // Arrange
        _sut.UpdateGames(CatalogWithNamedLeague("sample premier division", bbcLeague: null, resolvedLeague: null));
        _sut.FlushPendingApply();
        var row = Assert.Single(_sut.Rows);
        var firstHeading = row.League;
        string? changed = null;
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LeagueRowViewModel.League))
            {
                changed = e.PropertyName;
            }
        };

        // Act
        _sut.UpdateGames(CatalogWithNamedLeague(
            "sample premier division",
            bbcLeague: "Sample Premier Division",
            resolvedLeague: "Sample Premier Division"));
        _sut.FlushPendingApply();

        // Assert
        Assert.Equal("sample premier division", firstHeading);
        Assert.Same(row, Assert.Single(_sut.Rows));
        Assert.Equal("Sample Premier Division", row.League);
        Assert.Equal(nameof(LeagueRowViewModel.League), changed);
        Assert.Equal("sample premier division", row.Cards[0].Game.ApiLeague);
    }

    [Fact]
    public void FlushPendingApply_Refresh_PreservesLoadedBadgesAndLeagueIcon()
    {
        // Arrange: a badge already loaded on the card, an icon on the row.
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 0, awayScore: 0, minute: 10));
        _sut.FlushPendingApply();
        var badge = new FileImageSource { File = "loaded-badge.png" };
        var icon = new FileImageSource { File = "league-icon.png" };
        _sut.Rows[0].Cards[0].HomeBadge = badge;
        _sut.Rows[0].LeagueIcon = icon;

        // Act: the same fixture refreshes (same badge URLs).
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 2, awayScore: 1, minute: 60));
        _sut.FlushPendingApply();

        // Assert: images survive the poll — nothing re-decodes or re-assigns.
        Assert.Same(badge, _sut.Rows[0].Cards[0].HomeBadge);
        Assert.Same(icon, _sut.Rows[0].LeagueIcon);
    }

    [Fact]
    public void FlushPendingApply_Refresh_RemovesGoneCards_AddsNewOnes()
    {
        // Arrange: two fixtures shown.
        _sut.UpdateGames(CatalogWithFixtures("League Alpha", ("Home United", "Away City"), ("North Rovers", "South Wanderers")));
        _sut.FlushPendingApply();
        var keptCard = _sut.Rows[0].Cards[0];

        // Act: the second fixture is gone; a third appears.
        _sut.UpdateGames(CatalogWithFixtures("League Alpha", ("Home United", "Away City"), ("East Athletic", "West Albion")));
        _sut.FlushPendingApply();

        // Assert
        Assert.Equal(2, _sut.Rows[0].Cards.Count);
        Assert.Same(keptCard, _sut.Rows[0].Cards[0]);
        Assert.Equal("East Athletic", _sut.Rows[0].Cards[1].HomeTeam);
        Assert.Equal("2 matches", _sut.Rows[0].MatchCountText);
    }

    [Fact]
    public void FlushPendingApply_Refresh_FocusedRowNeverMoves()
    {
        // Arrange: two leagues shown, focus lands in the first row; the next
        // poll makes the OTHER league live (a re-tier that would put it on top).
        _sut.UpdateGames(TwoLeagueCatalog(betaLive: false));
        _sut.FlushPendingApply();
        Assert.Equal("League Alpha", _sut.Rows[0].League);
        _sut.Rows[0].Cards[0].FocusMoved();

        // Act
        _sut.UpdateGames(TwoLeagueCatalog(betaLive: true));
        _sut.FlushPendingApply();

        // Assert: the focused row holds its position.
        Assert.Equal("League Alpha", _sut.Rows[0].League);
        Assert.Equal("Cup Beta", _sut.Rows[1].League);
        Assert.True(_sut.Rows[1].HasLiveGames);
    }

    [Fact]
    public void FlushPendingApply_Refresh_UnfocusedReTier_UsesLiveFirstOrder()
    {
        // Arrange: same transition as above but nothing is focused — the
        // live-set change re-tiers to the builder's live-first order.
        _sut.UpdateGames(TwoLeagueCatalog(betaLive: false));
        _sut.FlushPendingApply();

        // Act
        _sut.UpdateGames(TwoLeagueCatalog(betaLive: true));
        _sut.FlushPendingApply();

        // Assert
        Assert.Equal("Cup Beta", _sut.Rows[0].League);
    }

    [Fact]
    public void FlushPendingApply_TvWideStrip_StagesCardsBeyondBudget()
    {
        // Arrange: TV class stages strips (BindableLayout materializes every
        // card in a row at bind time — a wide row must not become one huge
        // layout pass on the weak core).
        _sut.Layout.Apply(HomeLayoutClass.Tv);

        // Act: 12 fixtures in one league, budget is 8.
        _sut.UpdateGames(CatalogWithUpcomingGames(12));
        _sut.FlushPendingApply();

        // Assert: first chunk shown, remainder owed; initial focus is armed
        // on a materialized card.
        Assert.Equal(_sut.Layout.StagedStripCards, _sut.Rows[0].Cards.Count);
        Assert.True(_sut.HasStagedStripWork);
        Assert.True(_sut.Rows[0].Cards[0].RequestsInitialFocus);

        // Act: drain the staged chunks like the view's dispatcher pump does.
        var guard = 0;
        while (_sut.MaterializeNextStagedStripChunk() && ++guard < 10)
        {
        }

        // Assert: the full board materialized exactly once per game.
        Assert.Equal(12, _sut.Rows[0].Cards.Count);
        Assert.Equal(12, _sut.Rows[0].Cards.Select(c => HomeBoardDiffer.GameKey(c.Game)).Distinct().Count());
        Assert.False(_sut.HasStagedStripWork);
    }

    [Fact]
    public void FlushPendingApply_NonTv_MaterializesTheFullStripImmediately()
    {
        // Desktop/phone have no staging budget: the strip is complete at bind.
        _sut.UpdateGames(CatalogWithUpcomingGames(12));
        _sut.FlushPendingApply();

        Assert.Equal(12, _sut.Rows[0].Cards.Count);
        Assert.False(_sut.HasStagedStripWork);
        Assert.False(_sut.MaterializeNextStagedStripChunk());
    }

    [Fact]
    public void MaterializeNextStagedStripChunk_PausedDuringStripScroll_Refuses_ThenResumes()
    {
        // Arrange: staged work owed, then a strip drag starts.
        _sut.Layout.Apply(HomeLayoutClass.Tv);
        _sut.UpdateGames(CatalogWithUpcomingGames(12));
        _sut.FlushPendingApply();
        var shownDuringDrag = _sut.Rows[0].Cards.Count;

        // Act: appends must yield to the interaction.
        _sut.PauseStagedStripAppends();

        // Assert: refused without appending; the work is still owed.
        Assert.False(_sut.MaterializeNextStagedStripChunk());
        Assert.Equal(shownDuringDrag, _sut.Rows[0].Cards.Count);
        Assert.True(_sut.HasStagedStripWork);

        // Act: scroll idle again — the pump resumes and drains fully.
        _sut.ResumeStagedStripAppends();
        var guard = 0;
        while (_sut.MaterializeNextStagedStripChunk() && ++guard < 10)
        {
        }

        // Assert
        Assert.Equal(12, _sut.Rows[0].Cards.Count);
        Assert.False(_sut.HasStagedStripWork);
    }

    [Fact]
    public void FlushPendingApply_NewApplySupersedesStagedWork_NoDuplicates()
    {
        // Arrange: staged work is pending when the next poll lands.
        _sut.Layout.Apply(HomeLayoutClass.Tv);
        _sut.UpdateGames(CatalogWithUpcomingGames(12));
        _sut.FlushPendingApply();
        Assert.True(_sut.HasStagedStripWork);

        // Act: the new apply's diff plans against the FULL board, so it
        // inserts the cards the stale staged entries still owed.
        _sut.UpdateGames(CatalogWithUpcomingGames(12));
        _sut.FlushPendingApply();

        // Assert: complete, no duplicates, stale staged entries dropped.
        Assert.Equal(12, _sut.Rows[0].Cards.Count);
        Assert.Equal(12, _sut.Rows[0].Cards.Select(c => HomeBoardDiffer.GameKey(c.Game)).Distinct().Count());
        Assert.False(_sut.HasStagedStripWork);
        Assert.False(_sut.MaterializeNextStagedStripChunk());
    }

    [Fact]
    public void GoalNotificationsEnabled_DefaultsOn_TogglePersistsToPolicy()
    {
        Assert.True(_sut.GoalNotificationsEnabled);

        _sut.GoalNotificationsEnabled = false;

        Assert.False(_sut.GoalNotificationsEnabled);
        Assert.False(_notifications.NotificationsEnabled);
    }

    [Fact]
    public void FlushPendingApply_Goal_PublishesToastAndBusEvent()
    {
        // Arrange: the fixture observed once, then its score moves.
        var delivered = new List<MatchEvent>();
        _bus.Published += delivered.Add;
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 0, awayScore: 0, minute: 10));
        _sut.FlushPendingApply();

        // Act
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 1, awayScore: 0, minute: 23));
        _sut.FlushPendingApply();

        // Assert: one delivered event on the bus and a showing toast whose
        // headline attributes the sting ("3 notes, no idea what it means").
        var matchEvent = Assert.Single(delivered);
        Assert.Equal(MatchEventKind.Goal, matchEvent.Kind);
        Assert.NotNull(_sut.Toast.Current);
        // The scoring team and the minute the goal was seen at (23), from score change to alert text.
        Assert.Equal("GOAL! Home United scored (23') — Home United 1–0 Away City", _sut.Toast.Current!.Headline);
        Assert.Equal("GOAL 23'", _sut.Toast.Current.KindLabel);
        // The view draws FixtureText: only the team that scored is coloured.
        var spans = _sut.Toast.Current.FixtureText.Spans;
        Assert.Equal("Home United 1–0 Away City", string.Concat(spans.Select(s => s.Text)));
        var coloured = Assert.Single(spans, s => s.TextColor != null);
        Assert.Equal("Home United", coloured.Text);
        Assert.Equal(Microsoft.Maui.Graphics.Color.FromArgb(MatchEventPresenter.ScorerHighlightColor), coloured.TextColor);
        Assert.Equal("League Alpha", _sut.Toast.Current.LeagueName);
    }

    [Fact]
    public void FlushPendingApply_Goal_FlashesTheMaterializedCard()
    {
        // Arrange
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 0, awayScore: 0, minute: 10));
        _sut.FlushPendingApply();
        var flashes = 0;
        _sut.Rows[0].Cards[0].FlashRequested += () => flashes++;

        // Act
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 1, awayScore: 0, minute: 23));
        _sut.FlushPendingApply();

        // Assert: one flash, synchronized with the toast delivery.
        Assert.Equal(1, flashes);
        Assert.NotNull(_sut.Toast.Current);
    }

    [Fact]
    public void FlushPendingApply_Goal_NotificationsOff_DeliversNothing()
    {
        // Arrange
        var delivered = 0;
        _bus.Published += _ => delivered++;
        _notifications.SetNotificationsEnabled(false);
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 0, awayScore: 0, minute: 10));
        _sut.FlushPendingApply();
        var flashes = 0;
        _sut.Rows[0].Cards[0].FlashRequested += () => flashes++;

        // Act
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 1, awayScore: 0, minute: 23));
        _sut.FlushPendingApply();

        // Assert: OFF suppresses sting + toast + card flash entirely.
        Assert.Equal(0, delivered);
        Assert.Equal(0, flashes);
        Assert.Null(_sut.Toast.Current);
    }

    [Fact]
    public void FlushPendingApply_Goal_Backgrounded_DroppedNotQueued()
    {
        // Arrange
        var delivered = 0;
        _bus.Published += _ => delivered++;
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 0, awayScore: 0, minute: 10));
        _sut.FlushPendingApply();
        _notifications.IsAppForegrounded = false;

        // Act: the goal lands while the app is backgrounded, then the app
        // resumes and a scoreless refresh applies.
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 1, awayScore: 0, minute: 23));
        _sut.FlushPendingApply();
        _notifications.IsAppForegrounded = true;
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 1, awayScore: 0, minute: 24));
        _sut.FlushPendingApply();

        // Assert: nothing at all — no catch-up toast on resume.
        Assert.Equal(0, delivered);
        Assert.Null(_sut.Toast.Current);
    }

    [Fact]
    public void FlushPendingApply_GoalOnWatchedGame_WhilePlaying_DeliversNothing()
    {
        var delivered = 0;
        _bus.Published += _ => delivered++;
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 0, awayScore: 0, minute: 10));
        _sut.FlushPendingApply();
        _selection.CurrentGame = _sut.Rows[0].Cards[0].Game;
        _notifications.IsPlaybackActive = true;

        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 1, awayScore: 0, minute: 23));
        _sut.FlushPendingApply();

        Assert.Equal(0, delivered);
        Assert.Null(_sut.Toast.Current);
    }

    [Fact]
    public void FlushPendingApply_GoalOnOtherGame_WhilePlaying_StillToasts()
    {
        var delivered = new List<MatchEvent>();
        _bus.Published += delivered.Add;
        _sut.UpdateGames(TwoLiveCatalog(homeA: 0, homeB: 0));
        _sut.FlushPendingApply();
        _selection.CurrentGame = _sut.Rows[0].Cards[0].Game;
        _notifications.IsPlaybackActive = true;

        _sut.UpdateGames(TwoLiveCatalog(homeA: 0, homeB: 1));
        _sut.FlushPendingApply();

        var matchEvent = Assert.Single(delivered);
        Assert.Equal("River Town", matchEvent.Game.Home);
        Assert.NotNull(_sut.Toast.Current);
        Assert.Contains("River Town", _sut.Toast.Current!.Headline, StringComparison.Ordinal);
    }

    [Fact]
    public void FlushPendingApply_FullTime_PublishesToastAndBusEvent()
    {
        // Arrange
        var delivered = new List<MatchEvent>();
        _bus.Published += delivered.Add;
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 2, awayScore: 1, minute: 90));
        _sut.FlushPendingApply();
        _sut.UpdateGames(CatalogWithFinishedGame(homeScore: 2, awayScore: 1));

        // Act
        _sut.FlushPendingApply();

        // Assert
        var matchEvent = Assert.Single(delivered);
        Assert.Equal(MatchEventKind.FullTime, matchEvent.Kind);
        Assert.NotNull(_sut.Toast.Current);
        Assert.Equal("FULL TIME — Home United 2–1 Away City", _sut.Toast.Current!.Headline);
    }

    [Fact]
    public void FlushPendingApply_FullTimeOnPenalties_ShowsShootoutInToast()
    {
        // Arrange
        var delivered = new List<MatchEvent>();
        _bus.Published += delivered.Add;
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 2, awayScore: 2, minute: 120));
        _sut.FlushPendingApply();
        _sut.UpdateGames(CatalogWithFinishedGame(homeScore: 2, awayScore: 2, penaltyHome: 5, penaltyAway: 4));

        // Act
        _sut.FlushPendingApply();

        // Assert
        Assert.Equal(MatchEventKind.FullTime, Assert.Single(delivered).Kind);
        Assert.Equal("FULL TIME — Home United 2–2 Away City (5–4 pens)", _sut.Toast.Current!.Headline);
    }

    [Fact]
    public void FlushPendingApply_FullTimeOnWatchedGame_WhilePlaying_DeliversNothing()
    {
        // Arrange
        var delivered = 0;
        _bus.Published += _ => delivered++;
        _sut.UpdateGames(CatalogWithScoredGame(homeScore: 1, awayScore: 0, minute: 89));
        _sut.FlushPendingApply();
        _selection.CurrentGame = _sut.Rows[0].Cards[0].Game;
        _notifications.IsPlaybackActive = true;
        _sut.UpdateGames(CatalogWithFinishedGame(homeScore: 1, awayScore: 0));

        // Act
        _sut.FlushPendingApply();

        // Assert
        Assert.Equal(0, delivered);
        Assert.Null(_sut.Toast.Current);
    }

    [Fact]
    public void RemoteSettings_WhileCheckingAnInvite_ChangesTheButtonAndThenSaysPaired()
    {
        var remote = new SettingsRemote { HasRelayUser = true };
        using var sut = NewShell(remote);
        sut.UseOtherLocalService = true;

        Assert.Equal("Use their local-service", sut.RedeemButtonText);
        Assert.True(sut.CanRedeem);
        Assert.True(sut.ShowGuestEntry);

        remote.RedeemBusy = true;
        remote.Status = "Checking that invite code...";
        remote.Notify();
        sut.FlushPendingApply();

        Assert.Equal("Checking…", sut.RedeemButtonText);
        Assert.False(sut.CanRedeem);

        remote.RedeemBusy = false;
        remote.IsGuestPaired = true;
        remote.Status = "Paired. This device uses that computer to find streams.";
        remote.Notify();
        sut.FlushPendingApply();

        Assert.True(sut.CanRedeem);
        Assert.True(sut.RemoteStatusIsPaired);
        Assert.False(sut.RemoteStatusIsFault);
        Assert.False(sut.ShowGuestEntry);
        Assert.True(sut.UseOtherLocalService);
        Assert.False(sut.ShowHostCompute);
    }

    [Fact]
    public void RemoteSettings_WhenTheRelayFails_MarksTheStatusAsAFault()
    {
        var remote = new SettingsRemote { HasRelayUser = true };
        using var sut = NewShell(remote);
        remote.Status = "Relay failed: Invite code is invalid or expired. Correlation id: abc";
        remote.Notify();
        sut.FlushPendingApply();

        Assert.True(sut.RemoteStatusIsFault);
        Assert.False(sut.RemoteStatusIsPaired);
    }

    [Fact]
    public void RemoteSettings_ShareStaysOffUntilALocalServiceIsFound()
    {
        // Arrange
        var remote = new SettingsRemote { HasRelayUser = true };
        using var sut = NewShell(remote);

        // Act
        sut.ShareComputeEnabled = true;
        var beforeFound = remote.ShareSetCount;
        sut.SetLocalServiceFound(true);
        sut.FlushPendingApply();
        sut.ShareComputeEnabled = true;

        // Assert
        Assert.Equal(0, beforeFound);
        Assert.True(sut.CanShareLocalService);
        Assert.False(sut.ShowShareNeedLocalService);
        Assert.Equal(1, remote.ShareSetCount);
        Assert.True(remote.ShareEnabled);
    }

    [Fact]
    public void RemoteSettings_ShareSwitchStaysUsableWhileAlreadySharing()
    {
        // Arrange
        var remote = new SettingsRemote { HasRelayUser = true, ShareEnabled = true };

        // Act
        using var sut = NewShell(remote);

        // Assert
        Assert.True(sut.CanShareLocalService);
        Assert.False(sut.ShowShareNeedLocalService);
    }

    [Fact]
    public void RemoteSettings_GuestUsingOtherLocalService_CannotShare()
    {
        // Arrange
        var remote = new SettingsRemote { HasRelayUser = true, IsGuestPaired = true };
        using var sut = NewShell(remote);

        // Act
        sut.SetLocalServiceFound(true);
        sut.FlushPendingApply();
        sut.ShareComputeEnabled = true;

        // Assert
        Assert.True(sut.UseOtherLocalService);
        Assert.False(sut.ShowHostCompute);
        Assert.False(sut.CanShareLocalService);
        Assert.Equal(0, remote.ShareSetCount);
        Assert.False(remote.ShareEnabled);
    }

    [Fact]
    public async Task UseVpn_WhenTurnedOn_AsksTheCoordinator()
    {
        // Arrange
        var vpn = new SettingsVpn();
        var sut = NewShell(new SettingsRemote(), vpn);

        // Act
        sut.UseVpnEnabled = true;
        await vpn.EnableCompleted.Task;

        // Assert
        Assert.Equal(1, vpn.EnableCalls);
        Assert.True(vpn.LastEnabled);
    }

    [Fact]
    public void UseVpn_WhenTheProfileCannotBeRead_SetsAStatusWithoutTheFile()
    {
        // Arrange
        var sut = NewShell(new SettingsRemote(), new SettingsVpn());

        // Act
        sut.NoteVpnProfileUnreadable();

        // Assert
        Assert.Equal("The WireGuard profile could not be read.", sut.VpnStatus);
        Assert.True(sut.HasVpnStatus);
        Assert.DoesNotContain("PrivateKey", sut.VpnStatus, StringComparison.Ordinal);
    }

    [Fact]
    public void VpnStatus_WhenCoordinatorSurfacesSelfTestHop_ShowsThePreciseFailure()
    {
        // Arrange
        var vpn = new StatusVpn();
        var sut = NewShell(new SettingsRemote(), vpn);

        // Act
        vpn.SetStatus("VPN self-test failed at tunnel.connected: this client's VPN tunnel websocket is not connected");

        // Assert
        Assert.Contains("failed at tunnel.connected", sut.VpnStatus, StringComparison.Ordinal);
        Assert.Contains("tunnel websocket is not connected", sut.VpnStatus, StringComparison.Ordinal);
        Assert.True(sut.HasVpnStatus);
        Assert.DoesNotContain("VPN self-test failed.", sut.VpnStatus, StringComparison.Ordinal);
    }

    [Fact]
    public void VpnStatus_WhenSelfTestSucceedsViaVpn_ShowsOkNotFailed()
    {
        // Arrange
        var vpn = new StatusVpn();
        var sut = NewShell(new SettingsRemote(), vpn);

        // Act
        vpn.SetStatus("VPN self-test: local-service egress via VPN is OK (203.0.113.50, Testville, TX, Testland).");

        // Assert
        Assert.Contains("egress via VPN is OK", sut.VpnStatus, StringComparison.Ordinal);
        Assert.Contains("203.0.113.50", sut.VpnStatus, StringComparison.Ordinal);
        Assert.DoesNotContain("failed", sut.VpnStatus, StringComparison.OrdinalIgnoreCase);
        Assert.True(sut.HasVpnStatus);
    }

    [Fact]
    public async Task UseVpn_ProfileFile_ReadsAConfFromTheStream()
    {
        // Arrange
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(conf));

        // Act
        var text = await VpnProfileFile.ReadAsync(stream);

        // Assert
        Assert.Contains("[Interface]", text, StringComparison.Ordinal);
        Assert.DoesNotContain("FullPath", text, StringComparison.Ordinal);
    }

    [Fact]
    public void UseVpn_WhenTheCoordinatorAsksForAProfile_RaisesTheRequest()
    {
        // Arrange
        var vpn = new SettingsVpn();
        var sut = NewShell(new SettingsRemote(), vpn);
        var raised = 0;
        sut.VpnProfileRequested += () => raised++;

        // Act
        vpn.AskForProfile();
        sut.FlushPendingApply();

        // Assert
        Assert.Equal(1, raised);
    }

    [Fact]
    public void DnsOverHttps_VpnOff_SeesAvailable_ToggleOn()
    {
        // Arrange
        var vpn = new DnsVpnFake { Enabled = false };
        var sut = NewShell(new SettingsRemote(), vpn);

        // Act
        var available = sut.DnsOverHttpsAvailable;
        var note = sut.DnsOverHttpsNote;
        var opacity = sut.DnsOverHttpsOpacity;

        // Assert — VPN off: the toggle applies and stays enabled.
        Assert.True(available);
        Assert.Contains("system DNS", note, StringComparison.Ordinal);
        Assert.Equal(1.0, opacity);
    }

    [Fact]
    public void DnsOverHttps_VpnOn_ShowsUnavailable_ExplanatoryNote()
    {
        // Arrange
        var vpn = new DnsVpnFake { Enabled = true };
        var sut = NewShell(new SettingsRemote(), vpn);

        // Act
        var available = sut.DnsOverHttpsAvailable;
        var note = sut.DnsOverHttpsNote;
        var opacity = sut.DnsOverHttpsOpacity;

        // Assert — VPN on: DoH never runs (tunnel DNS covers internet names).
        // The row is dimmed but still focusable for the TV D-pad chain.
        Assert.False(available);
        Assert.Contains("VPN", note, StringComparison.Ordinal);
        Assert.Equal(0.45, opacity);
    }

    [Fact]
    public void DnsOverHttps_VpnToggle_RaisesAvailability_OnFlush()
    {
        // Arrange
        var vpn = new DnsVpnFake { Enabled = false };
        var sut = NewShell(new SettingsRemote(), vpn);
        var raised = new List<string>();
        sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? "");

        // Act
        vpn.Enabled = true;
        vpn.RaiseChanged();
        sut.FlushPendingApply();

        // Assert — the settings switch re-evaluates with the new VPN state.
        Assert.False(sut.DnsOverHttpsAvailable);
        Assert.Contains(nameof(HomeViewModel.DnsOverHttpsAvailable), raised);
        Assert.Contains(nameof(HomeViewModel.DnsOverHttpsNote), raised);
        Assert.Contains(nameof(HomeViewModel.DnsOverHttpsOpacity), raised);
    }

    [Fact]
    public void DnsOverHttps_VpnToggle_TurnsOff_A_AndRestoresOnFlipOff()
    {
        // Arrange — the stored preference is on before any VPN activity
        var vpn = new DnsVpnFake { Enabled = false };
        var sut = NewShell(new SettingsRemote(), vpn);
        Assert.True(sut.DnsOverHttpsFallbackEnabled);
        var raised = new List<string>();
        sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? "");

        // Act — VPN on
        vpn.Enabled = true;
        vpn.RaiseChanged();
        sut.FlushPendingApply();

        // Assert — switch turns off while disabled; stored pref untouched
        Assert.False(sut.DnsOverHttpsFallbackEnabled);
        Assert.False(sut.DnsOverHttpsAvailable);
        Assert.Contains(nameof(HomeViewModel.DnsOverHttpsAvailable), raised);
        Assert.Contains(nameof(HomeViewModel.DnsOverHttpsFallbackEnabled), raised);
        Assert.Contains(nameof(HomeViewModel.DnsOverHttpsNote), raised);

        // Act — VPN off again
        raised.Clear();
        vpn.Enabled = false;
        vpn.RaiseChanged();
        sut.FlushPendingApply();

        // Assert — toggle re-enables at its original setting
        Assert.True(sut.DnsOverHttpsFallbackEnabled);
        Assert.True(sut.DnsOverHttpsAvailable);
        Assert.Contains(nameof(HomeViewModel.DnsOverHttpsFallbackEnabled), raised);
    }

    [Fact]
    public void DnsOverHttps_WhileVpnIsOn_IgnoresToggles_AndThePreferenceReappearsWhenVpnTurnsOff()
    {
        // Arrange
        var vpn = new DnsVpnFake { Enabled = false };
        var sut = NewShell(new SettingsRemote(), vpn);
        Assert.True(sut.DnsOverHttpsFallbackEnabled);
        vpn.Enabled = true;
        vpn.RaiseChanged();
        sut.FlushPendingApply();
        var raised = new List<string>();
        sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? "");

        // Act — the user flips the dimmed switch while VPN is on
        sut.DnsOverHttpsFallbackEnabled = false;
        var shownWhileOn = sut.DnsOverHttpsFallbackEnabled;
        vpn.Enabled = false;
        vpn.RaiseChanged();
        sut.FlushPendingApply();

        // Assert — the toggle was ignored (the switch is told to snap back),
        // so the stored preference is still on once VPN is off.
        Assert.False(shownWhileOn);
        Assert.Contains(nameof(HomeViewModel.DnsOverHttpsFallbackEnabled), raised);
        Assert.True(sut.DnsOverHttpsFallbackEnabled);
    }

    [Fact]
    public void ServiceError_WhenTheGamesServiceIsUnreachable_AndVpnIsOn_ShowsTheVpnWording()
    {
        // Arrange
        var vpn = new DnsVpnFake { Enabled = true };
        var sut = NewShell(new SettingsRemote(), vpn);

        // Act
        sut.SetServiceError(GamesServiceBanner.Unreachable);
        sut.FlushPendingApply();

        // Assert
        Assert.Equal(HomeViewModel.UnreachableWhileVpnOn, sut.ErrorMessage);
        Assert.True(sut.HasError);
        Assert.Contains("VPN", sut.ErrorMessage);
    }

    [Fact]
    public void ServiceError_WhenTheGamesServiceIsUnreachable_AndVpnIsOff_ShowsTheGenericWording()
    {
        // Arrange
        var vpn = new DnsVpnFake { Enabled = false };
        var sut = NewShell(new SettingsRemote(), vpn);

        // Act
        sut.SetServiceError(GamesServiceBanner.Unreachable);
        sut.FlushPendingApply();

        // Assert
        Assert.Equal(GamesServiceBanner.Unreachable, sut.ErrorMessage);
        Assert.DoesNotContain("VPN", sut.ErrorMessage);
    }

    [Fact]
    public void ServiceError_WhenTheGamesServiceIsUnreachable_AndVpnIsReconnecting_ShowsTheGenericWording()
    {
        // Arrange (games API calls go direct while the exit is down, so the exit is not the cause)
        var vpn = new DnsVpnFake { Enabled = true, ForcedState = VpnConnectionState.Reconnecting };
        var sut = NewShell(new SettingsRemote(), vpn);

        // Act
        sut.SetServiceError(GamesServiceBanner.Unreachable);
        sut.FlushPendingApply();

        // Assert
        Assert.Equal(GamesServiceBanner.Unreachable, sut.ErrorMessage);
    }

    [Fact]
    public void ServiceError_WhenNoVpnCoordinatorExists_ShowsTheGenericWording()
    {
        // Arrange
        var sut = NewShell(new SettingsRemote(), vpn: null);

        // Act
        sut.SetServiceError(GamesServiceBanner.Unreachable);
        sut.FlushPendingApply();

        // Assert
        Assert.Equal(GamesServiceBanner.Unreachable, sut.ErrorMessage);
    }

    [Fact]
    public void ServiceError_WhenVpnTurnsOffWhileTheBannerIsUp_RewordsItInPlace()
    {
        // Arrange
        var vpn = new DnsVpnFake { Enabled = true };
        var sut = NewShell(new SettingsRemote(), vpn);
        sut.SetServiceError(GamesServiceBanner.Unreachable);
        sut.FlushPendingApply();
        Assert.Equal(HomeViewModel.UnreachableWhileVpnOn, sut.ErrorMessage);

        // Act
        vpn.Enabled = false;
        vpn.RaiseChanged();
        sut.FlushPendingApply();

        // Assert
        Assert.Equal(GamesServiceBanner.Unreachable, sut.ErrorMessage);
        Assert.True(sut.HasError);
    }

    [Fact]
    public void ServiceError_WhenVpnTurnsOnWhileTheBannerIsUp_RewordsItInPlace()
    {
        // Arrange
        var vpn = new DnsVpnFake { Enabled = false };
        var sut = NewShell(new SettingsRemote(), vpn);
        sut.SetServiceError(GamesServiceBanner.Unreachable);
        sut.FlushPendingApply();

        // Act
        vpn.Enabled = true;
        vpn.RaiseChanged();
        sut.FlushPendingApply();

        // Assert
        Assert.Equal(HomeViewModel.UnreachableWhileVpnOn, sut.ErrorMessage);
    }

    [Fact]
    public void ServiceError_WhenTheServiceRecovers_ClearsTheBanner_AndAVpnChangeDoesNotBringItBack()
    {
        // Arrange
        var vpn = new DnsVpnFake { Enabled = true };
        var sut = NewShell(new SettingsRemote(), vpn);
        sut.SetServiceError(GamesServiceBanner.Unreachable);
        sut.FlushPendingApply();

        // Act
        sut.SetServiceError(null);
        sut.FlushPendingApply();
        vpn.RaiseChanged();
        sut.FlushPendingApply();

        // Assert
        Assert.Equal(string.Empty, sut.ErrorMessage);
        Assert.False(sut.HasError);
    }

    [Fact]
    public void ServiceError_ForAnyOtherMessage_IsNeverReworded_WhateverTheVpnState()
    {
        // Arrange
        var vpn = new DnsVpnFake { Enabled = true };
        var sut = NewShell(new SettingsRemote(), vpn);
        var message = _fixture.Create<string>();

        // Act
        sut.SetServiceError(message);
        sut.FlushPendingApply();
        vpn.RaiseChanged();
        sut.FlushPendingApply();

        // Assert
        Assert.Equal(message, sut.ErrorMessage);
    }

    [Fact]
    public async Task UseVpn_WhenTheProbeLeavesVpnOff_ReRaisesTheSwitch()
    {
        // Arrange — a device that cannot supply (Android TV): turning the
        // switch on probes the local-service, finds no exit, and Enabled stays
        // false. The two-way-bound switch must be told to snap back.
        var vpn = new ProbingVpn();
        var sut = NewShell(new SettingsRemote(), vpn);
        var raised = new List<string>();
        sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? "");

        // Act
        sut.UseVpnEnabled = true;
        await vpn.ProbeCompleted.Task;
        sut.FlushPendingApply();

        // Assert
        Assert.False(sut.UseVpnEnabled);
        Assert.Contains(nameof(HomeViewModel.UseVpnEnabled), raised);
        Assert.Equal("No WireGuard profile available from the local-service.", sut.VpnStatus);
    }

    private Mock<IVpnCoordinator> CoordinatorIn(VpnConnectionState state, bool enabled)
    {
        var vpn = _fixture.GetMock<IVpnCoordinator>();
        vpn.SetupGet(v => v.ConnectionState).Returns(state);
        vpn.SetupGet(v => v.Enabled).Returns(enabled);
        // Unless a test says otherwise, the viewer wants VPN exactly when it is enabled (the interface default).
        vpn.SetupGet(v => v.WantsVpn).Returns(enabled);
        vpn.SetupGet(v => v.Status).Returns("");
        vpn.SetupGet(v => v.UsesRemoteExit).Returns(false);
        vpn.SetupGet(v => v.StartFailed).Returns(false);
        return vpn;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ShowVpnDiagnostics_FollowsUseVpn(bool enabled, bool expected)
    {
        // Arrange — manual diagnostics must not sit in the menu (or TV focus
        // chain) while Use VPN is off.
        var vpn = CoordinatorIn(
            enabled ? VpnConnectionState.Connected : VpnConnectionState.Off,
            enabled);
        var sut = NewShell(new SettingsRemote(), vpn.Object);

        // Act
        var shown = sut.ShowVpnDiagnostics;

        // Assert
        Assert.Equal(expected, shown);
        Assert.True(sut.ShowVpn);
    }

    [Theory]
    [InlineData(360, 780, 1, 4, -1)]
    [InlineData(780, 360, 0, 1, 1)]
    public void TheVpnWarning_GetsItsOwnRowOnlyOnANarrowPhone(double width, double height, int row, int span, int maxLines)
    {
        // Arrange
        var vpn = CoordinatorIn(VpnConnectionState.Reconnecting, enabled: true);
        var sut = NewShell(new SettingsRemote(), vpn.Object);

        // Act
        sut.SetViewport(width, height, isTelevision: false);

        // Assert
        Assert.True(sut.ShowVpnIndicator);
        Assert.True(sut.VpnIndicatorIsNotConnected);
        Assert.NotEmpty(sut.VpnIndicatorText);
        Assert.Equal((row, span, maxLines), (sut.Layout.VpnChipRow, sut.Layout.VpnChipColumnSpan, sut.Layout.VpnChipMaxLines));
    }

    [Fact]
    public void VpnIndicator_NamesTheOtherDevicesUsingThisDevicesExit()
    {
        // Arrange
        var vpn = CoordinatorIn(VpnConnectionState.Connected, enabled: true);
        vpn.SetupGet(v => v.ExitClientCount).Returns(2);
        var sut = NewShell(new SettingsRemote(), vpn.Object);

        // Act
        var text = sut.VpnIndicatorText;

        // Assert
        Assert.Equal("VPN on · +2", text);
        Assert.Equal("VPN connected · shared with 2 other devices", sut.VpnIndicatorLongText);
        Assert.True(sut.VpnIndicatorIsConnected);
        Assert.False(sut.VpnIndicatorUsesRemoteExit);
    }

    [Fact]
    public void VpnIndicator_WhenThisDeviceUsesAnotherDevicesExit_MarksItWithTheRemoteExitIconNotAName()
    {
        // Arrange
        var vpn = CoordinatorIn(VpnConnectionState.Connected, enabled: true);
        vpn.SetupGet(v => v.UsesRemoteExit).Returns(true);
        var sut = NewShell(new SettingsRemote(), vpn.Object);

        // Act
        var uses = sut.VpnIndicatorUsesRemoteExit;
        var text = sut.VpnIndicatorText;

        // Assert
        Assert.True(uses);
        Assert.Equal("VPN on", text);
        Assert.True(text.Length <= VpnIndicator.ChipMaxLength);
    }

    [Theory]
    [InlineData(VpnConnectionState.Connected, true, true, true, false)]
    [InlineData(VpnConnectionState.Reconnecting, true, true, false, true)]
    [InlineData(VpnConnectionState.Off, false, false, false, false)]
    public void VpnIndicator_FollowsTheCoordinatorStateAndUseVpn(
        VpnConnectionState state, bool enabled, bool visible, bool connected, bool notConnected)
    {
        // Arrange
        var vpn = CoordinatorIn(state, enabled);
        var sut = NewShell(new SettingsRemote(), vpn.Object);

        // Act
        var indicator = sut.VpnIndicatorState;

        // Assert
        Assert.Equal(visible, sut.ShowVpnIndicator);
        Assert.Equal(connected, sut.VpnIndicatorIsConnected);
        Assert.Equal(notConnected, sut.VpnIndicatorIsNotConnected);
        Assert.Equal(VpnIndicator.From(state, vpn.Object.PhaseStatus), indicator);
        Assert.Equal(VpnIndicator.From(state).Kind, indicator.Kind);
        Assert.Equal(indicator.Text, sut.VpnIndicatorText);
        Assert.Equal(indicator.LongText, sut.VpnIndicatorLongText);
        Assert.True(sut.VpnIndicatorText.Length <= VpnIndicator.ChipMaxLength);
        Assert.Equal(indicator.Glyph, sut.VpnIndicatorGlyph);
    }

    [Fact]
    public void VpnIndicator_WhenTheSwitchIsOnButTheTunnelIsBlocked_ReadsNotConnected()
    {
        // Arrange — the user asked for VPN (Enabled), but traffic is blocked
        // while the exit comes back. The switch must not make the chip optimistic.
        var vpn = CoordinatorIn(VpnConnectionState.Reconnecting, enabled: true);
        var sut = NewShell(new SettingsRemote(), vpn.Object);

        // Act
        var switchOn = sut.UseVpnEnabled;
        var connected = sut.VpnIndicatorIsConnected;

        // Assert
        Assert.True(switchOn);
        Assert.True(sut.ShowVpnIndicator);
        Assert.False(connected);
        Assert.True(sut.VpnIndicatorIsNotConnected);
    }

    [Fact]
    public void VpnIndicator_WhenTheViewerWantsVpnButNoExitIsUp_ShowsTheSwitchOnAndTheChipNotConnected()
    {
        // Arrange — a saved On after a restart: no exit yet (Enabled is false), but play calls are
        // refused for a Client that wants VPN. The switch and the chip must say so, not "off".
        var vpn = CoordinatorIn(VpnConnectionState.Reconnecting, enabled: false);
        vpn.SetupGet(v => v.WantsVpn).Returns(true);
        var sut = NewShell(new SettingsRemote(), vpn.Object);

        // Act
        var switchOn = sut.UseVpnEnabled;
        var chipShown = sut.ShowVpnIndicator;
        var connected = sut.VpnIndicatorIsConnected;

        // Assert
        Assert.True(switchOn);
        Assert.True(chipShown);
        Assert.False(connected);
        Assert.True(sut.VpnIndicatorIsNotConnected);
    }

    [Fact]
    public void VpnIndicator_WhenTheViewerDoesNotWantVpn_ShowsTheSwitchOffAndNoChip()
    {
        // Arrange
        var vpn = CoordinatorIn(VpnConnectionState.Off, enabled: false);
        vpn.SetupGet(v => v.WantsVpn).Returns(false);
        var sut = NewShell(new SettingsRemote(), vpn.Object);

        // Act
        var switchOn = sut.UseVpnEnabled;
        var chipShown = sut.ShowVpnIndicator;

        // Assert
        Assert.False(switchOn);
        Assert.False(chipShown);
    }

    [Fact]
    public void VpnIndicator_WhenTheCoordinatorChanges_RaisesTheChipPropertiesOnFlush()
    {
        // Arrange
        var vpn = CoordinatorIn(VpnConnectionState.Reconnecting, enabled: true);
        var sut = NewShell(new SettingsRemote(), vpn.Object);
        var raised = new List<string>();
        sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? "");

        // Act
        vpn.SetupGet(v => v.ConnectionState).Returns(VpnConnectionState.Connected);
        vpn.Raise(v => v.Changed += null);
        sut.FlushPendingApply();

        // Assert
        Assert.Contains(nameof(HomeViewModel.VpnIndicatorState), raised);
        Assert.Contains(nameof(HomeViewModel.VpnIndicatorText), raised);
        Assert.Contains(nameof(HomeViewModel.VpnIndicatorGlyph), raised);
        Assert.Contains(nameof(HomeViewModel.VpnIndicatorIsConnected), raised);
        Assert.Contains(nameof(HomeViewModel.VpnIndicatorIsNotConnected), raised);
        Assert.True(sut.VpnIndicatorIsConnected);
    }

    [Fact]
    public void VpnIndicator_WithoutACoordinator_IsHiddenAndNeverConnected()
    {
        // Arrange
        var sut = NewShell(new SettingsRemote(), vpn: null);

        // Act
        var shown = sut.ShowVpnIndicator;

        // Assert
        Assert.False(shown);
        Assert.False(sut.VpnIndicatorIsConnected);
        Assert.Equal(VpnIndicatorKind.Off, sut.VpnIndicatorState.Kind);
    }

    [Fact]
    public void ShowVpnProfilePicker_WhenCanSupplyOnDesktop_IsTrue()
    {
        // Arrange
        var vpn = CoordinatorIn(VpnConnectionState.Off, enabled: false);
        vpn.SetupGet(v => v.CanSupply).Returns(true);
        var sut = NewShell(new SettingsRemote(), vpn.Object);

        // Act
        var shown = sut.ShowVpnProfilePicker;

        // Assert
        Assert.True(sut.CanSupplyVpn);
        Assert.False(sut.Layout.IsTv);
        Assert.True(shown);
    }

    [Fact]
    public void ShowVpnProfilePicker_WhenCanSupplyOnTelevision_IsFalse()
    {
        // Arrange
        var vpn = CoordinatorIn(VpnConnectionState.Off, enabled: false);
        vpn.SetupGet(v => v.CanSupply).Returns(true);
        var sut = NewShell(new SettingsRemote(), vpn.Object);

        // Act
        sut.SetViewport(1920, 1080, isTelevision: true);

        // Assert
        Assert.True(sut.CanSupplyVpn);
        Assert.True(sut.Layout.IsTv);
        Assert.False(sut.ShowVpnProfilePicker);
    }

    private sealed class ProbingVpn : IVpnCoordinator
    {
        public int ExitClientCount => 0;

        public TaskCompletionSource ProbeCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Enabled => false;

        public bool CanSupply => false;

        public string Status { get; private set; } = "";


        public VpnConnectionState? ForcedState { get; set; }

        public VpnConnectionState ConnectionState =>
            ForcedState ?? (Enabled ? VpnConnectionState.Connected : VpnConnectionState.Off);

        public event Action? Changed;

        public event Action? ProfileRequested { add { } remove { } }

        public void Start()
        {
        }

        public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            Status = "No WireGuard profile available from the local-service.";
            Changed?.Invoke();
            ProbeCompleted.TrySetResult();
            return Task.CompletedTask;
        }

        public Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task RunDiagnosticsAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class DnsVpnFake : IVpnCoordinator
    {
        public int ExitClientCount => 0;

        public bool Enabled { get; set; }

        public bool CanSupply => true;

        public string Status => "";


        public VpnConnectionState? ForcedState { get; set; }

        public VpnConnectionState ConnectionState =>
            ForcedState ?? (Enabled ? VpnConnectionState.Connected : VpnConnectionState.Off);

        private Action? _changed;

        public event Action? Changed
        {
            add => _changed += value;
            remove => _changed -= value;
        }

        public void RaiseChanged() => _changed?.Invoke();

        public event Action? ProfileRequested { add { } remove { } }

        public void Start()
        {
        }

        public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task RunDiagnosticsAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    [Fact]
    public async Task ResetLocalServiceTrust_WhenConfirmationIsCancelled_LeavesThePin()
    {
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        trust.Trust(new string('a', 64), "box");
        using var sut = NewTrustShell(trust);
        sut.ConfirmLocalServiceTrustReset = _ => Task.FromResult(false);

        await sut.ResetLocalServiceTrustAsync();

        Assert.True(trust.IsPinned);
        Assert.True(sut.ShowLocalServiceTrustReset);
    }

    [Fact]
    public async Task ResetLocalServiceTrust_WhenConfirmed_ClearsThePin()
    {
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        trust.Trust(new string('a', 64), "box");
        using var sut = NewTrustShell(trust);
        string? prompted = null;
        sut.ConfirmLocalServiceTrustReset = message =>
        {
            prompted = message;
            return Task.FromResult(true);
        };

        await sut.ResetLocalServiceTrustAsync();

        Assert.False(trust.IsPinned);
        Assert.False(sut.ShowLocalServiceTrustReset);
        Assert.False(sut.ShowLocalServiceTrust);
        Assert.Equal(HomeViewModel.ResetLocalServiceTrustPrompt, prompted);
    }

    [Fact]
    public async Task ResetLocalServiceTrust_WhenConfirmed_LooksForTheLocalServiceOnceAndShowsItWhileSearching()
    {
        // Arrange - discovery trusts on first use, so the answering service is pinned during the search
        // (the real adapter and policy are covered in LocalServiceEndpointPolicyTests; here the mock does what they do).
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        trust.Trust(new string('a', 64), "box");
        var search = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rediscovery = _fixture.GetMock<ILocalServiceRediscovery>();
        rediscovery.Setup(r => r.RediscoverAsync(It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                var answered = await search.Task;
                if (answered)
                {
                    trust.Trust(new string('b', 64), "box");
                }

                return answered;
            });
        using var sut = NewTrustShell(trust, rediscovery.Object);
        sut.ConfirmLocalServiceTrustReset = _ => Task.FromResult(true);

        // Act
        var reset = sut.ResetLocalServiceTrustAsync();
        var noteWhileSearching = sut.LocalServiceTrustNote;
        var shownWhileSearching = sut.ShowLocalServiceTrust;
        var pinnedWhileSearching = trust.IsPinned;
        search.SetResult(true);
        await reset;

        // Assert
        Assert.Equal(HomeViewModel.LocalServiceSearchingNote, noteWhileSearching);
        Assert.True(shownWhileSearching);
        Assert.False(pinnedWhileSearching);
        rediscovery.Verify(r => r.RediscoverAsync(It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(trust.IsPinned);
        Assert.True(sut.ShowLocalServiceTrustReset);
        Assert.NotEqual(HomeViewModel.LocalServiceSearchingNote, sut.LocalServiceTrustNote);
        Assert.NotEqual(HomeViewModel.LocalServiceNotFoundNote, sut.LocalServiceTrustNote);
    }

    [Fact]
    public async Task ResetLocalServiceTrust_WhenNothingAnswers_SaysSoAndKeepsNothingPinned()
    {
        // Arrange
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        trust.Trust(new string('a', 64), "box");
        var rediscovery = _fixture.GetMock<ILocalServiceRediscovery>();
        rediscovery.Setup(r => r.RediscoverAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        using var sut = NewTrustShell(trust, rediscovery.Object);
        sut.ConfirmLocalServiceTrustReset = _ => Task.FromResult(true);

        // Act
        await sut.ResetLocalServiceTrustAsync();

        // Assert
        Assert.Equal(HomeViewModel.LocalServiceNotFoundNote, sut.LocalServiceTrustNote);
        Assert.True(sut.ShowLocalServiceTrust);
        Assert.False(sut.ShowLocalServiceTrustReset);
    }

    [Fact]
    public async Task ResetLocalServiceTrust_WhenRediscoveryThrows_DoesNotEscapeAndSaysNothingWasFound()
    {
        // Arrange
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        trust.Trust(new string('a', 64), "box");
        var rediscovery = _fixture.GetMock<ILocalServiceRediscovery>();
        rediscovery.Setup(r => r.RediscoverAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(_fixture.Create<string>()));
        using var sut = NewTrustShell(trust, rediscovery.Object);
        sut.ConfirmLocalServiceTrustReset = _ => Task.FromResult(true);

        // Act
        var exception = await Record.ExceptionAsync(sut.ResetLocalServiceTrustAsync);

        // Assert
        Assert.Null(exception);
        Assert.Equal(HomeViewModel.LocalServiceNotFoundNote, sut.LocalServiceTrustNote);
        Assert.False(sut.ShowLocalServiceTrustReset);
    }

    [Fact]
    public async Task ResetLocalServiceTrust_WhenViewModelIsDisposedWhileSearching_CancelsTheSearchAndClearsTheSearchingNote()
    {
        // Arrange
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        trust.Trust(new string('a', 64), "box");
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rediscovery = _fixture.GetMock<ILocalServiceRediscovery>();
        rediscovery.Setup(r => r.RediscoverAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async token =>
            {
                started.SetResult(token);
                await Task.Delay(Timeout.Infinite, token);
                return true;
            });
        var sut = NewTrustShell(trust, rediscovery.Object);
        sut.ConfirmLocalServiceTrustReset = _ => Task.FromResult(true);

        // Act
        var reset = sut.ResetLocalServiceTrustAsync();
        var token = await started.Task;
        sut.Dispose();
        await reset;

        // Assert
        Assert.True(token.IsCancellationRequested);
        Assert.NotEqual(HomeViewModel.LocalServiceSearchingNote, sut.LocalServiceTrustNote);
    }

    [Fact]
    public async Task ResetLocalServiceTrust_WhenResetAgainWhileSearching_CancelsTheFirstSearchAndTheSecondOwnsTheNote()
    {
        // Arrange
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        trust.Trust(new string('a', 64), "box");
        var tokens = new List<CancellationToken>();
        var second = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rediscovery = _fixture.GetMock<ILocalServiceRediscovery>();
        rediscovery.Setup(r => r.RediscoverAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(token =>
            {
                tokens.Add(token);
                return tokens.Count == 1 ? Task.Delay(Timeout.Infinite, token).ContinueWith(_ => true, token) : second.Task;
            });
        using var sut = NewTrustShell(trust, rediscovery.Object);
        sut.ConfirmLocalServiceTrustReset = _ => Task.FromResult(true);

        // Act
        var firstReset = sut.ResetLocalServiceTrustAsync();
        var secondReset = sut.ResetLocalServiceTrustAsync();
        await firstReset;
        var noteAfterFirstEnded = sut.LocalServiceTrustNote;
        second.SetResult(false);
        await secondReset;

        // Assert
        Assert.Equal(2, tokens.Count);
        Assert.True(tokens[0].IsCancellationRequested);
        Assert.False(tokens[1].IsCancellationRequested);
        Assert.Equal(HomeViewModel.LocalServiceSearchingNote, noteAfterFirstEnded);
        Assert.Equal(HomeViewModel.LocalServiceNotFoundNote, sut.LocalServiceTrustNote);
    }

    [Fact]
    public async Task ResetLocalServiceTrust_WhenViewModelIsDisposedWhileSearching_StaysQuiet()
    {
        // Arrange
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        trust.Trust(new string('a', 64), "box");
        var rediscovery = _fixture.GetMock<ILocalServiceRediscovery>();
        rediscovery.Setup(r => r.RediscoverAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return true;
            });
        var sut = NewTrustShell(trust, rediscovery.Object);
        sut.ConfirmLocalServiceTrustReset = _ => Task.FromResult(true);

        // Act
        var reset = sut.ResetLocalServiceTrustAsync();
        sut.Dispose();
        var exception = await Record.ExceptionAsync(() => reset);

        // Assert
        Assert.Null(exception);
    }

    [Fact]
    public async Task ResetLocalServiceTrust_WhenCancelledOrUnconfirmed_DoesNotLookForTheLocalService()
    {
        // Arrange
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        trust.Trust(new string('a', 64), "box");
        var rediscovery = _fixture.GetMock<ILocalServiceRediscovery>();
        using var cancelled = NewTrustShell(trust, rediscovery.Object);
        cancelled.ConfirmLocalServiceTrustReset = _ => Task.FromResult(false);
        using var unconfirmed = NewTrustShell(trust, rediscovery.Object);

        // Act
        await cancelled.ResetLocalServiceTrustAsync();
        await unconfirmed.ResetLocalServiceTrustAsync();

        // Assert
        rediscovery.Verify(r => r.RediscoverAsync(It.IsAny<CancellationToken>()), Times.Never);
        Assert.True(trust.IsPinned);
        Assert.Equal(0, trust.ResetCount);
    }

    [Fact]
    public void ShowLocalServiceTrustReset_OnlyWhenPinned_AndAStaleRefusalDoesNotKeepTheButton()
    {
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        trust.NoteRefusal("The local-service certificate is not trusted yet.");
        using var sut = NewTrustShell(trust);

        Assert.True(sut.ShowLocalServiceTrust);
        Assert.False(sut.ShowLocalServiceTrustReset);

        trust.NoteAccepted();
        Assert.False(sut.ShowLocalServiceTrust);
        Assert.False(sut.ShowLocalServiceTrustReset);

        trust.Trust(new string('a', 64), "box");
        trust.NoteRefusal("stale");
        trust.NoteAccepted();
        Assert.True(sut.ShowLocalServiceTrust);
        Assert.True(sut.ShowLocalServiceTrustReset);
        Assert.Equal(
            "This device only talks to the local-service it first connected to over HTTPS.",
            sut.LocalServiceTrustNote);
    }

    [Fact]
    public async Task ResetLocalServiceTrust_HidesItsOwnButton_SoTheOpenMenuMustTakeFocusBack()
    {
        // Arrange - the TV menu is open with focus on Reset trusted local-service.
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        trust.Trust(new string('a', 64), "box");
        using var sut = NewTrustShell(trust);
        sut.ConfirmLocalServiceTrustReset = _ => Task.FromResult(true);
        sut.ToggleMenu();
        string[] Items() => sut.ShowLocalServiceTrustReset
            ? ["use-vpn", "diagnostics", "reset-trust", "share-health"]
            : ["use-vpn", "diagnostics", "share-health"];
        var focused = Array.IndexOf(Items(), "reset-trust");

        // Act
        await sut.ResetLocalServiceTrustAsync();
        var items = Items();
        var recovered = TvMenuFocusMemory.RecoveryIndex(focused, items.Length);

        // Assert
        Assert.True(sut.IsMenuOpen);
        Assert.False(sut.ShowLocalServiceTrustReset);
        Assert.Equal("share-health", items[recovered]);
    }

    private HomeViewModel NewTrustShell(ILocalServiceTrust trust, ILocalServiceRediscovery? rediscovery = null)
    {
        var preferences = new InMemorySoundPreferencesStore();
        var sounds = new UiSoundService(new NullUiSoundPlayer(), preferences);
        var notifications = new MatchEventNotificationPolicy(preferences);
        var dns = new DnsOverHttpsPreference(new InMemoryDnsPreferencesStore());
        var health = new StreamHealthDataCollectionPreference(new InMemoryStreamHealthDataCollectionPreferencesStore());
        var menu = new MenuViewModel(_filter.Object, sounds, notifications, dns, health);
        return new HomeViewModel(
            _filter.Object,
            menu,
            _images.Object,
            _assets.Object,
            sounds,
            notifications,
            _bus,
            _selection,
            NullLogger<HomeViewModel>.Instance,
            new NullDesktopUpdateService(),
            localServiceTrust: trust,
            rediscovery: rediscovery);
    }

    private HomeViewModel NewShell(SettingsRemote remote, IVpnCoordinator? vpn = null)
    {
        var preferences = new InMemorySoundPreferencesStore();
        var sounds = new UiSoundService(new NullUiSoundPlayer(), preferences);
        var notifications = new MatchEventNotificationPolicy(preferences);
        var dns = new DnsOverHttpsPreference(new InMemoryDnsPreferencesStore());
        var health = new StreamHealthDataCollectionPreference(new InMemoryStreamHealthDataCollectionPreferencesStore());
        var menu = new MenuViewModel(_filter.Object, sounds, notifications, dns, health);
        return new HomeViewModel(
            _filter.Object,
            menu,
            _images.Object,
            _assets.Object,
            sounds,
            notifications,
            _bus,
            _selection,
            NullLogger<HomeViewModel>.Instance,
            new NullDesktopUpdateService(),
            localServiceUpdates: null,
            remoteCompute: remote,
            vpn: vpn);
    }

    [Fact]
    public async Task UseVpn_TurnedOn_TheSwitchNeverBouncesOffWhileTheTunnelStarts()
    {
        // Arrange — Jon, 6 Dec 2026 (build 295): pressing on showed ON, OFF, ON. The coordinator
        // keeps Enabled false while it starts the tunnel and raises Changed several times.
        var vpn = new SlowStartVpn();
        var sut = NewShell(new SettingsRemote(), vpn);
        var shown = new List<bool>();
        sut.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HomeViewModel.UseVpnEnabled))
            {
                shown.Add(sut.UseVpnEnabled);
            }
        };

        // Act
        sut.UseVpnEnabled = true;
        vpn.RaiseStarting("loading WireGuard config");
        sut.FlushPendingApply();
        vpn.RaiseStarting("bringing the tunnel up");
        sut.FlushPendingApply();
        vpn.FinishOn();
        await vpn.Finished.Task;
        await WaitUntilAsync(() => { sut.FlushPendingApply(); return vpn.Enabled && sut.UseVpnEnabled; });
        sut.FlushPendingApply();

        // Assert
        Assert.NotEmpty(shown);
        Assert.All(shown, Assert.True);
        Assert.True(sut.UseVpnEnabled);
    }

    [Fact]
    public async Task UseVpn_TurnedOn_ShowsTheChipAsNotConnectedWhileStarting_NeverConnected()
    {
        // Arrange
        var vpn = new SlowStartVpn();
        var sut = NewShell(new SettingsRemote(), vpn);

        // Act
        sut.UseVpnEnabled = true;
        vpn.RaiseStarting("loading WireGuard config");
        sut.FlushPendingApply();

        // Assert
        Assert.True(sut.ShowVpnIndicator);
        Assert.False(sut.VpnIndicatorIsConnected);
        Assert.True(sut.VpnIndicatorIsNotConnected);
        Assert.Equal("VPN setting up", sut.VpnIndicatorText);
        Assert.Contains("loading WireGuard config", sut.VpnIndicatorLongText, StringComparison.Ordinal);
        vpn.FinishOn();
        await vpn.Finished.Task;
    }

    [Fact]
    public async Task UseVpn_TurnedOnButTheCoordinatorStaysOff_SnapsBackOnlyAfterItFinishes()
    {
        // Arrange — the snap-back rule still holds: it happens once, when the request is done.
        var vpn = new SlowStartVpn();
        var sut = NewShell(new SettingsRemote(), vpn);

        // Act
        sut.UseVpnEnabled = true;
        vpn.RaiseStarting("checking the local-service exit");
        sut.FlushPendingApply();
        var whileStarting = sut.UseVpnEnabled;
        vpn.FinishOff();
        await vpn.Finished.Task;
        await WaitUntilAsync(() => { sut.FlushPendingApply(); return !sut.UseVpnEnabled; });

        // Assert
        Assert.True(whileStarting);
        Assert.False(sut.UseVpnEnabled);
        Assert.False(sut.ShowVpnIndicator);
    }

    /// <summary>A coordinator whose start takes a while and raises Changed with Enabled still false.</summary>
    private sealed class SlowStartVpn : IVpnCoordinator
    {
        public int ExitClientCount => 0;

        private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action? _changed;

        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Enabled { get; private set; }

        public bool CanSupply => true;

        public string Status { get; private set; } = "";

        public VpnConnectionState? ForcedState { get; set; }

        public VpnConnectionState ConnectionState =>
            ForcedState ?? (Enabled ? VpnConnectionState.Connected : VpnConnectionState.Off);

        public VpnPhaseStatus PhaseStatus => Enabled ? new(VpnPhase.Connected) : new(VpnPhase.Off);

        public event Action? Changed
        {
            add => _changed += value;
            remove => _changed -= value;
        }

        public event Action? ProfileRequested { add { } remove { } }

        public void RaiseStarting(string status)
        {
            Status = status;
            _changed?.Invoke();
        }

        public void FinishOn() => _result.TrySetResult(true);

        public void FinishOff() => _result.TrySetResult(false);

        public void Start()
        {
        }

        public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            Enabled = await _result.Task;
            _changed?.Invoke();
            Finished.TrySetResult();
        }

        public Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task RunDiagnosticsAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class SettingsVpn : IVpnCoordinator
    {
        public int ExitClientCount => 0;

        public int EnableCalls { get; private set; }

        public bool LastEnabled { get; private set; }

        public TaskCompletionSource EnableCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Enabled => false;

        public bool CanSupply => true;

        public string Status => "";


        public VpnConnectionState? ForcedState { get; set; }

        public VpnConnectionState ConnectionState =>
            ForcedState ?? (Enabled ? VpnConnectionState.Connected : VpnConnectionState.Off);

        public event Action? Changed { add { } remove { } }

        private Action? _profileRequested;

        public event Action? ProfileRequested
        {
            add => _profileRequested += value;
            remove => _profileRequested -= value;
        }

        public void AskForProfile() => _profileRequested?.Invoke();

        public void Start()
        {
        }

        public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            EnableCalls++;
            LastEnabled = enabled;
            EnableCompleted.TrySetResult();
            return Task.CompletedTask;
        }

        public Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task RunDiagnosticsAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class StatusVpn : IVpnCoordinator
    {
        public int ExitClientCount => 0;

        private string _status = "";
        private Action? _changed;

        public bool Enabled => true;

        public bool CanSupply => true;

        public string Status => _status;

        public VpnConnectionState ConnectionState => VpnConnectionState.Reconnecting;

        public event Action? Changed
        {
            add => _changed += value;
            remove => _changed -= value;
        }

        public event Action? ProfileRequested { add { } remove { } }

        public void SetStatus(string status)
        {
            _status = status;
            _changed?.Invoke();
        }

        public void Start()
        {
        }

        public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task RunDiagnosticsAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class SettingsRemote : IRemoteComputeController
    {
        public bool ShareEnabled { get; set; }

        public bool IsGuestPaired { get; set; }

        public bool OffersRemoteCompute { get; set; } = true;

        public bool HasRelayUser { get; set; }

        public string InviteCode { get; set; } = "";

        public string Status { get; set; } = "";

        public bool RedeemBusy { get; set; }

        public int ShareSetCount { get; private set; }

        public event Action? Changed;

        public void Notify() => Changed?.Invoke();

        public Task SetShareEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            ShareSetCount++;
            ShareEnabled = enabled;
            return Task.CompletedTask;
        }

        public Task RedeemAsync(string code, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task StopUsingRemoteAsync(CancellationToken cancellationToken = default)
        {
            IsGuestPaired = false;
            return Task.CompletedTask;
        }

        public Task RefreshAccessAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private Dictionary<string, List<Game>> CatalogWithScoredGame(int homeScore, int awayScore, int minute)
    {
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.BBCHome, "")
            .With(g => g.BBCAway, "")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCLeague, "")
            .With(g => g.StatusText, "")
            .With(g => g.IsFinished, false)
            .With(g => g.IsInProgress, true)
            .With(g => g.IsHalfTime, false)
            .With(g => g.Minute, (int?)minute)
            .With(g => g.HomeScore, (int?)homeScore)
            .With(g => g.AwayScore, (int?)awayScore)
            // AutoFixture otherwise invents random pen totals; MatchEventDetector
            // then emits spurious IsPenaltyGoal events beside regulation goals.
            .With(g => g.PenaltyHomeScore, (int?)null)
            .With(g => g.PenaltyAwayScore, (int?)null)
            // Fixed kickoff: the event detector keys on Home|Away|Start, so
            // refreshes of the same fixture must carry the same Start.
            .With(g => g.Start, DateTime.UtcNow.Date.AddHours(-1))
            .With(g => g.HomeBadgeUrl, "https://example.test/home.svg")
            .With(g => g.AwayBadgeUrl, "https://example.test/away.svg")
            .Create();

        return new Dictionary<string, List<Game>>
        {
            ["League Alpha"] = [game],
        };
    }

    private Dictionary<string, List<Game>> CatalogWithFinishedGame(
        int homeScore,
        int awayScore,
        int? penaltyHome = null,
        int? penaltyAway = null)
    {
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.BBCHome, "")
            .With(g => g.BBCAway, "")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCLeague, "")
            .With(g => g.StatusText, "FT")
            .With(g => g.IsFinished, true)
            .With(g => g.IsInProgress, false)
            .With(g => g.IsHalfTime, false)
            .With(g => g.Minute, (int?)null)
            .With(g => g.HomeScore, (int?)homeScore)
            .With(g => g.AwayScore, (int?)awayScore)
            .With(g => g.PenaltyHomeScore, penaltyHome)
            .With(g => g.PenaltyAwayScore, penaltyAway)
            .With(g => g.Start, DateTime.UtcNow.Date.AddHours(-1))
            .With(g => g.HomeBadgeUrl, "https://example.test/home.svg")
            .With(g => g.AwayBadgeUrl, "https://example.test/away.svg")
            .Create();

        return new Dictionary<string, List<Game>>
        {
            ["League Alpha"] = [game],
        };
    }

    private Dictionary<string, List<Game>> TwoLiveCatalog(int homeA, int homeB)
    {
        var kickoff = DateTime.UtcNow.Date.AddHours(-1);
        Game Live(string home, string away, int homeScore) => _fixture.Build<Game>()
            .With(g => g.Home, home)
            .With(g => g.Away, away)
            .With(g => g.BBCHome, "")
            .With(g => g.BBCAway, "")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCLeague, "")
            .With(g => g.StatusText, "")
            .With(g => g.IsFinished, false)
            .With(g => g.IsInProgress, true)
            .With(g => g.IsHalfTime, false)
            .With(g => g.Minute, (int?)20)
            .With(g => g.HomeScore, (int?)homeScore)
            .With(g => g.AwayScore, (int?)0)
            .With(g => g.PenaltyHomeScore, (int?)null)
            .With(g => g.PenaltyAwayScore, (int?)null)
            .With(g => g.Start, kickoff)
            .With(g => g.HomeBadgeUrl, "https://example.test/home.svg")
            .With(g => g.AwayBadgeUrl, "https://example.test/away.svg")
            .Create();

        return new Dictionary<string, List<Game>>
        {
            ["League Alpha"] = [Live("Home United", "Away City", homeA), Live("River Town", "Lake Borough", homeB)],
        };
    }

    private Dictionary<string, List<Game>> CatalogWithFixtures(string league, params (string Home, string Away)[] fixtures)
    {
        var games = fixtures.Select(f => _fixture.Build<Game>()
            .With(g => g.Home, f.Home)
            .With(g => g.Away, f.Away)
            .With(g => g.BBCHome, "")
            .With(g => g.BBCAway, "")
            .With(g => g.League, league)
            .With(g => g.BBCLeague, "")
            .With(g => g.StatusText, "")
            .With(g => g.IsFinished, false)
            .With(g => g.IsInProgress, false)
            .With(g => g.IsHalfTime, false)
            .With(g => g.Minute, (int?)null)
            .With(g => g.Start, DateTime.UtcNow.AddHours(2))
            .With(g => g.HomeBadgeUrl, "https://example.test/home.svg")
            .With(g => g.AwayBadgeUrl, "https://example.test/away.svg")
            .Create()).ToList();

        return new Dictionary<string, List<Game>>
        {
            [league] = games,
        };
    }

    private Dictionary<string, List<Game>> TwoLeagueCatalog(bool betaLive)
    {
        var alpha = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.BBCHome, "")
            .With(g => g.BBCAway, "")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCLeague, "")
            .With(g => g.StatusText, "")
            .With(g => g.IsFinished, false)
            .With(g => g.IsInProgress, false)
            .With(g => g.IsHalfTime, false)
            .With(g => g.Minute, (int?)null)
            .With(g => g.Start, DateTime.UtcNow.AddHours(1))
            .With(g => g.HomeBadgeUrl, "https://example.test/home.svg")
            .With(g => g.AwayBadgeUrl, "https://example.test/away.svg")
            .Create();

        var beta = _fixture.Build<Game>()
            .With(g => g.Home, "River Town")
            .With(g => g.Away, "Lake Borough")
            .With(g => g.BBCHome, "")
            .With(g => g.BBCAway, "")
            .With(g => g.League, "Cup Beta")
            .With(g => g.BBCLeague, "")
            .With(g => g.StatusText, "")
            .With(g => g.IsFinished, false)
            .With(g => g.IsInProgress, betaLive)
            .With(g => g.IsHalfTime, false)
            .With(g => g.Minute, betaLive ? 12 : (int?)null)
            .With(g => g.Start, betaLive ? DateTime.UtcNow.AddMinutes(-12) : DateTime.UtcNow.AddHours(2))
            .With(g => g.HomeBadgeUrl, "https://example.test/home.svg")
            .With(g => g.AwayBadgeUrl, "https://example.test/away.svg")
            .Create();

        return new Dictionary<string, List<Game>>
        {
            ["League Alpha"] = [alpha],
            ["Cup Beta"] = [beta],
        };
    }

    private Dictionary<string, List<Game>> CatalogWithOneGame(string home = "Home United")
    {
        var game = _fixture.Build<Game>()
            .With(g => g.Home, home)
            .With(g => g.Away, "Away City")
            .With(g => g.BBCHome, "")
            .With(g => g.BBCAway, "")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCLeague, "")
            .With(g => g.IsFinished, false)
            .With(g => g.IsInProgress, false)
            .With(g => g.Start, DateTime.UtcNow.AddHours(2))
            .With(g => g.HomeBadgeUrl, "https://example.test/home.svg")
            .With(g => g.AwayBadgeUrl, "https://example.test/away.svg")
            .Create();

        return new Dictionary<string, List<Game>>
        {
            ["League Alpha"] = [game],
        };
    }

    private Dictionary<string, List<Game>> CatalogWithUpcomingGames(int upcomingGames, int liveGames = 0)
    {
        var games = new List<Game>();
        for (var i = 0; i < upcomingGames; i++)
        {
            games.Add(_fixture.Build<Game>()
                .With(g => g.Home, $"Home United {i}")
                .With(g => g.Away, $"Away City {i}")
                .With(g => g.BBCHome, "")
                .With(g => g.BBCAway, "")
                .With(g => g.League, "League Alpha")
                .With(g => g.BBCLeague, "")
                .With(g => g.StatusText, "")
                .With(g => g.IsFinished, false)
                .With(g => g.IsInProgress, false)
                .With(g => g.IsHalfTime, false)
                .With(g => g.Minute, (int?)null)
                .With(g => g.Start, DateTime.UtcNow.AddHours(2))
                .With(g => g.HomeBadgeUrl, "https://example.test/home.svg")
                .With(g => g.AwayBadgeUrl, "https://example.test/away.svg")
                .Create());
        }

        for (var i = 0; i < liveGames; i++)
        {
            games.Add(_fixture.Build<Game>()
                .With(g => g.Home, $"Live Rovers {i}")
                .With(g => g.Away, $"Live Wanderers {i}")
                .With(g => g.BBCHome, "")
                .With(g => g.BBCAway, "")
                .With(g => g.League, "League Alpha")
                .With(g => g.BBCLeague, "")
                .With(g => g.StatusText, "")
                .With(g => g.IsFinished, false)
                .With(g => g.IsInProgress, true)
                .With(g => g.IsHalfTime, false)
                .With(g => g.Minute, (int?)30)
                .With(g => g.Start, DateTime.UtcNow.AddMinutes(-30))
                .With(g => g.HomeBadgeUrl, "https://example.test/home.svg")
                .With(g => g.AwayBadgeUrl, "https://example.test/away.svg")
                .Create());
        }

        return new Dictionary<string, List<Game>>
        {
            ["League Alpha"] = games,
        };
    }

    private Dictionary<string, List<Game>> CatalogWithNamedLeague(
        string apiLeague,
        string? bbcLeague,
        string? resolvedLeague)
    {
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.BBCHome, "")
            .With(g => g.BBCAway, "")
            .With(g => g.League, apiLeague)
            .With(g => g.ApiLeague, apiLeague)
            .With(g => g.BBCLeague, bbcLeague ?? "")
            .With(g => g.StatusText, "")
            .With(g => g.IsFinished, false)
            .With(g => g.IsInProgress, true)
            .With(g => g.IsHalfTime, false)
            .With(g => g.Minute, (int?)76)
            .With(g => g.HomeScore, (int?)0)
            .With(g => g.AwayScore, (int?)4)
            .With(g => g.PenaltyHomeScore, (int?)null)
            .With(g => g.PenaltyAwayScore, (int?)null)
            .With(g => g.Start, DateTime.UtcNow.Date.AddHours(-1))
            .With(g => g.HomeBadgeUrl, "https://example.test/home.svg")
            .With(g => g.AwayBadgeUrl, "https://example.test/away.svg")
            .Create();
        if (!string.IsNullOrWhiteSpace(resolvedLeague))
        {
            game.ResolveLeague(resolvedLeague);
        }

        return new Dictionary<string, List<Game>>
        {
            [apiLeague] = [game],
        };
    }
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 50; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("Timed out waiting for image load to start.");
    }
}
