using System;
using System.Linq;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Playback.Tests;

/// <summary>Which streams the session has moved on from with nothing of them left in the player (Client#517).</summary>
public class AbandonedStreamTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private (PlaybackSessionController Session, string Url) Attached()
    {
        var url = $"https://cdn.example.test/{_fixture.Create<string>()}/index.m3u8";
        var session = new PlaybackSessionController { HealthyStreamCountProvider = () => 2 };
        session.BeginAttach(url);
        return (session, url);
    }

    private static void CannotReachTheCdn(PlaybackSessionController session)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var command = PlaybackCommand.FromEffects(session.Handle(
                MediaEngineEvent.Error(session.Snapshot.AttachGeneration, PlaybackCloseReasons.CdnUnreachable)));
            if (command.SwitchPoolToNext || command.CloseSession)
                return;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnforcedAttach_OfTheAddressHeld_IsOnlyTakenOnceItIsAbandoned(bool abandoned)
    {
        // Arrange
        var (session, url) = Attached();
        if (abandoned)
            CannotReachTheCdn(session);
        else
            session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));

        // Act
        var effect = Assert.Single(session.BeginAttach(url));

        // Assert
        Assert.Equal(abandoned ? PlaybackEffectKind.Attach : PlaybackEffectKind.None, effect.Kind);
    }

    [Fact]
    public void AStreamLeftForSlownessInAnOutage_StaysInThePlayerPastTheRearmDelay()
    {
        // Arrange: its playlist is failing to reload, and nothing is attached after it is left.
        var now = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var url = $"https://cdn.example.test/{_fixture.Create<string>()}/index.m3u8";
        var session = new PlaybackSessionController(() => now) { HealthyStreamCountProvider = () => 2 };
        session.SetHealthyStreamCount(2);
        session.BeginAttach(url);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        var reload = new PlaylistReloadSession();
        reload.NoteFailure(now);
        session.TrackPlaylistReload(reload);
        session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, true));
        var left = false;

        // Act
        var wait = (int)(PlaybackPolicy.StallSwitchLimit + PlaybackPolicy.SlowSwitchRearmDelay).TotalSeconds + 1;
        for (var second = 0; second <= wait; second++)
        {
            left |= session.Handle(MediaEngineEvent.StallCheck(session.Snapshot.AttachGeneration))
                .Any(effect => effect.Kind == PlaybackEffectKind.AdvanceToNext);
            now += TimeSpan.FromSeconds(1);
        }

        // Assert
        Assert.True(left);
        Assert.False(session.HasAbandoned(url));
        Assert.True(session.IsInPlayer(url, url));
    }

    [Fact]
    public void NothingLeftToTry_AfterAStreamThatNeverShowedVideoWasLeft_ClosesAsCdnUnreachable()
    {
        // Arrange
        var (session, _) = Attached();
        CannotReachTheCdn(session);

        // Act
        var effect = Assert.Single(session.NotifyNoUntriedStream());

        // Assert
        Assert.Equal(PlaybackEffectKind.CloseSession, effect.Kind);
        Assert.StartsWith(PlaybackCloseReasons.CdnUnreachable, effect.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NothingLeftToTry_OnlyKeepsAStreamThatIsStillInThePlayer(bool abandoned)
    {
        // Arrange: it showed video, then was or was not left as CDN unreachable (Client#538).
        var (session, _) = Attached();
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        if (abandoned)
            CannotReachTheCdn(session);

        // Act
        var effect = Assert.Single(session.NotifyNoUntriedStream());

        // Assert
        Assert.Equal(abandoned ? PlaybackEffectKind.CloseSession : PlaybackEffectKind.None, effect.Kind);
        Assert.Equal(abandoned, effect.Reason!.StartsWith(PlaybackCloseReasons.CdnUnreachable, StringComparison.Ordinal));
    }

    [Fact]
    public void AStreamStillLoading_IsNotAbandoned()
    {
        // Arrange
        var (session, url) = Attached();

        // Act
        var abandoned = session.HasAbandoned(url);

        // Assert
        Assert.False(abandoned);
    }

    [Fact]
    public void AStreamLeftAsCdnUnreachable_IsAbandonedUntilTheNextAttach()
    {
        // Arrange
        var (session, url) = Attached();
        CannotReachTheCdn(session);
        var left = session.HasAbandoned(url);

        // Act
        session.BeginAttach(url, force: true);

        // Assert
        Assert.True(left);
        Assert.False(session.HasAbandoned(url));
    }
}
