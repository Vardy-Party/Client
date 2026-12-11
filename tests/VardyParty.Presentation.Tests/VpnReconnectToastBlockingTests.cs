using System;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Presentation.Tests;

/// <summary>
/// While the "VPN reconnecting" toast is up, every other toast is cancelled
/// and blocked: match-event toasts (dropped at the source), the stream toast
/// (presenter) and nothing here may touch the stream.
/// </summary>
public class VpnReconnectToastBlockingTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private VpnReconnectToastPolicy CreatePolicy(VpnConnectionState state)
    {
        var vpn = _fixture.GetMock<IVpnCoordinator>();
        vpn.SetupGet(v => v.ConnectionState).Returns(state);
        return new VpnReconnectToastPolicy(vpn.Object);
    }

    private MatchEventNotificationPolicy CreateMatchPolicy(VpnReconnectToastPolicy toast)
    {
        var prefs = _fixture.GetMock<ISoundPreferencesStore>();
        prefs.Setup(p => p.LoadGoalNotificationsEnabled()).Returns(true);
        var sut = new MatchEventNotificationPolicy(prefs.Object, toast);
        sut.IsAppForegrounded = true;
        return sut;
    }

    private PlayerOverlayInfo CreateOverlay(int index = 2, int total = 4) =>
        _fixture.Build<PlayerOverlayInfo>()
            .With(i => i.Index, index)
            .With(i => i.Total, total)
            .With(i => i.Resolution, "1280x720")
            .Create();

    // ---- MatchEventNotificationPolicy ----

    [Fact]
    public void MatchPolicy_IsPlaybackActive_FeedsTheSharedToastPolicy()
    {
        // Arrange
        using var toast = CreatePolicy(VpnConnectionState.Reconnecting);
        var sut = CreateMatchPolicy(toast);

        // Act
        sut.IsPlaybackActive = true;

        // Assert
        Assert.True(sut.IsPlaybackActive);
        Assert.True(toast.IsPlaybackActive);
        Assert.True(toast.IsVisible);
    }

    [Fact]
    public void MatchPolicy_WhileTheToastIsVisible_PresentsNothingAndPlaysNoAudio()
    {
        // Arrange
        using var toast = CreatePolicy(VpnConnectionState.Reconnecting);
        var sut = CreateMatchPolicy(toast);
        sut.IsPlaybackActive = true;
        var matchEvent = _fixture.Create<MatchEvent>();
        var otherGame = _fixture.Create<Game>();

        // Act
        var present = sut.ShouldPresent;
        var audio = sut.ShouldPlayAudio;
        var presentEvent = sut.ShouldPresentEvent(matchEvent, otherGame);

        // Assert
        Assert.True(sut.IsReconnectToastBlockingToasts);
        Assert.False(present);
        Assert.False(audio);
        Assert.False(presentEvent);
    }

    [Fact]
    public void MatchPolicy_WhenTheVpnIsConnected_PresentsAsBefore()
    {
        // Arrange
        using var toast = CreatePolicy(VpnConnectionState.Connected);
        var sut = CreateMatchPolicy(toast);
        sut.IsPlaybackActive = true;
        var matchEvent = _fixture.Create<MatchEvent>();
        var otherGame = _fixture.Create<Game>();

        // Act
        var present = sut.ShouldPresent;
        var presentEvent = sut.ShouldPresentEvent(matchEvent, otherGame);

        // Assert
        Assert.False(sut.IsReconnectToastBlockingToasts);
        Assert.True(present);
        Assert.True(presentEvent);
    }

    [Fact]
    public void MatchPolicy_OnTheHomeBoardWhileReconnecting_StillPresents()
    {
        // Arrange (nothing playing: the games-API banner owns this case)
        using var toast = CreatePolicy(VpnConnectionState.Reconnecting);
        var sut = CreateMatchPolicy(toast);
        sut.IsPlaybackActive = false;

        // Act
        var present = sut.ShouldPresent;

        // Assert
        Assert.False(sut.IsReconnectToastBlockingToasts);
        Assert.True(present);
    }

    [Fact]
    public void MatchPolicy_ResumesPresentingAfterTheToastGoes_WithoutReplayingDroppedEvents()
    {
        // Arrange
        using var toast = CreatePolicy(VpnConnectionState.Reconnecting);
        var sut = CreateMatchPolicy(toast);
        sut.IsPlaybackActive = true;
        var matchEvent = _fixture.Create<MatchEvent>();
        var otherGame = _fixture.Create<Game>();
        var duringReconnect = sut.ShouldPresentEvent(matchEvent, otherGame);

        // Act
        toast.SetVpnState(VpnConnectionState.Connected);
        var afterConnected = sut.ShouldPresentEvent(matchEvent, otherGame);

        // Assert (a pure gate: it holds no queue, so the dropped event is never re-offered)
        Assert.False(duringReconnect);
        Assert.True(afterConnected);
    }

    [Fact]
    public void MatchPolicy_WithoutAToastPolicy_KeepsItsOwnPlaybackFlag()
    {
        // Arrange
        var prefs = _fixture.GetMock<ISoundPreferencesStore>();
        prefs.Setup(p => p.LoadGoalNotificationsEnabled()).Returns(true);
        var sut = new MatchEventNotificationPolicy(prefs.Object);
        sut.IsAppForegrounded = true;

        // Act
        sut.IsPlaybackActive = true;

        // Assert
        Assert.True(sut.IsPlaybackActive);
        Assert.False(sut.IsReconnectToastBlockingToasts);
        Assert.True(sut.ShouldPresent);
    }

    // ---- PlaybackChromePresenter (stream toast) ----

    [Fact]
    public void Presenter_WhileBlocked_DoesNotRequestTheStreamToast()
    {
        // Arrange
        using var toast = CreatePolicy(VpnConnectionState.Reconnecting);
        toast.IsPlaybackActive = true;
        var sut = new PlaybackChromePresenter(toastBlock: toast);
        var requested = false;
        sut.StreamToastRequested += (_, _) => requested = true;

        // Act
        sut.ApplyOverlayInfo(CreateOverlay());

        // Assert
        Assert.True(sut.IsStreamToastBlocked);
        Assert.False(requested);
        Assert.False(sut.IsStreamToastVisible);
    }

    [Fact]
    public void Presenter_WhileBlocked_DoesNotHoldTheToastForAnAwaitingStream()
    {
        // Arrange
        using var toast = CreatePolicy(VpnConnectionState.Reconnecting);
        toast.IsPlaybackActive = true;
        var sut = new PlaybackChromePresenter(toastBlock: toast);
        sut.ApplyOverlayInfo(CreateOverlay());

        // Act
        sut.SetContentState(PlaybackChromeContentState.Switching);

        // Assert
        Assert.False(sut.ShouldHoldStreamToast);
        Assert.False(sut.IsStreamToastVisible);
        Assert.Equal(PlaybackChromeContentState.Switching, sut.ContentState);
    }

    [Fact]
    public void ApplyToastBlock_CancelsAToastThatIsOnScreen()
    {
        // Arrange
        using var toast = CreatePolicy(VpnConnectionState.Connected);
        toast.IsPlaybackActive = true;
        var sut = new PlaybackChromePresenter(toastBlock: toast);
        sut.ApplyOverlayInfo(CreateOverlay());
        Assert.True(sut.IsStreamToastVisible);
        var dismissed = 0;
        sut.StreamToastDismissed += (_, _) => dismissed++;

        // Act
        toast.SetVpnState(VpnConnectionState.Reconnecting);
        sut.ApplyToastBlock();

        // Assert
        Assert.False(sut.IsStreamToastVisible);
        Assert.Equal(1, dismissed);
    }

    [Fact]
    public void ApplyToastBlock_WhenUnblocked_RestoresAToastTheStreamStillOwes()
    {
        // Arrange
        using var toast = CreatePolicy(VpnConnectionState.Connected);
        toast.IsPlaybackActive = true;
        var sut = new PlaybackChromePresenter(toastBlock: toast);
        sut.ApplyOverlayInfo(CreateOverlay());
        sut.SetContentState(PlaybackChromeContentState.Switching);
        Assert.True(sut.IsStreamToastVisible);
        toast.SetVpnState(VpnConnectionState.Reconnecting);
        sut.ApplyToastBlock();
        Assert.False(sut.IsStreamToastVisible);
        var requested = 0;
        sut.StreamToastRequested += (_, _) => requested++;

        // Act
        toast.SetVpnState(VpnConnectionState.Connected);
        sut.ApplyToastBlock();

        // Assert
        Assert.True(sut.IsStreamToastVisible);
        Assert.Equal(1, requested);
    }

    [Fact]
    public void ApplyToastBlock_WhenUnblocked_DoesNotResurrectAToastThatAlreadyAutoHid()
    {
        // Arrange
        using var toast = CreatePolicy(VpnConnectionState.Connected);
        toast.IsPlaybackActive = true;
        var sut = new PlaybackChromePresenter(toastBlock: toast);
        sut.ApplyOverlayInfo(CreateOverlay());
        sut.DismissStreamToast();
        var requested = false;
        sut.StreamToastRequested += (_, _) => requested = true;

        // Act
        toast.SetVpnState(VpnConnectionState.Reconnecting);
        sut.ApplyToastBlock();
        toast.SetVpnState(VpnConnectionState.Connected);
        sut.ApplyToastBlock();

        // Assert
        Assert.False(requested);
        Assert.False(sut.IsStreamToastVisible);
    }

    [Fact]
    public async Task ApplyToastBlock_NeverSwitchesMarksDeadOrReloads_AndKeepsTheContentState()
    {
        // Arrange (every playback callback the presenter owns must stay untouched)
        using var toast = CreatePolicy(VpnConnectionState.Connected);
        toast.IsPlaybackActive = true;
        var reported = 0;
        var nextCalls = 0;
        var previousCalls = 0;
        var cleaned = 0;
        var sut = new PlaybackChromePresenter(
            reportBadStream: (_, _) => { reported++; return Task.CompletedTask; },
            requestNext: () => { nextCalls++; return Task.CompletedTask; },
            requestPrevious: () => { previousCalls++; return Task.CompletedTask; },
            cleanupPool: () => cleaned++,
            toastBlock: toast);
        var nextRaised = 0;
        var previousRaised = 0;
        var exitRaised = 0;
        sut.NextStreamRequested += (_, _) => nextRaised++;
        sut.PreviousStreamRequested += (_, _) => previousRaised++;
        sut.ExitRequested += (_, _) => exitRaised++;
        sut.ApplyOverlayInfo(CreateOverlay());
        sut.SetContentState(PlaybackChromeContentState.Playing);

        // Act
        toast.SetVpnState(VpnConnectionState.Reconnecting);
        sut.ApplyToastBlock();
        sut.ApplyOverlayInfo(CreateOverlay(index: 3));
        toast.SetVpnState(VpnConnectionState.Connected);
        sut.ApplyToastBlock();
        await Task.Yield();

        // Assert
        Assert.Equal(0, reported);
        Assert.Equal(0, nextCalls);
        Assert.Equal(0, previousCalls);
        Assert.Equal(0, cleaned);
        Assert.Equal(0, nextRaised);
        Assert.Equal(0, previousRaised);
        Assert.Equal(0, exitRaised);
        Assert.Equal(PlaybackChromeContentState.Playing, sut.ContentState);
    }

    [Fact]
    public void Presenter_WithoutAToastPolicy_IsNeverBlocked()
    {
        // Arrange
        var sut = new PlaybackChromePresenter();

        // Act
        sut.ApplyOverlayInfo(CreateOverlay());

        // Assert
        Assert.False(sut.IsStreamToastBlocked);
        Assert.True(sut.IsStreamToastVisible);
    }
}
