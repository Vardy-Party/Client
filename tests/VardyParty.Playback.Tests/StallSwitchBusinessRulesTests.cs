using System;
using System.Collections.Generic;
using System.Linq;
using AutoFixture;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Playback.Tests;

/// <summary>
/// A viewer is never left buffering (docs/STREAM_PLAYBACK_RULES.md "Stall limit"): about ten
/// seconds of loading or stalled picture moves on, if there is somewhere to go.
/// </summary>
public class StallSwitchBusinessRulesTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AStreamThatNeverStartsIsLeftAfterTheLimit()
    {
        // Arrange
        var session = Attached(backups: 1);

        // Act
        var effects = TickFor(session, PlaybackPolicy.FirstLoadLimit);

        // Assert
        Assert.Contains(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext);
    }

    [Fact]
    public void JustUnderTheLimitIsStillGivenItsChance()
    {
        // Arrange
        var session = Attached(backups: 1);

        // Act
        var effects = TickFor(session, PlaybackPolicy.FirstLoadLimit - TimeSpan.FromSeconds(1));

        // Assert
        Assert.DoesNotContain(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext);
    }

    [Fact]
    public void AFirstLoadIsGivenLongerThanAStallDuringPlay()
    {
        // Arrange: a server that is slow to connect to, through a VPN exit.
        var session = Attached(backups: 1);

        // Act
        var effects = TickFor(session, PlaybackPolicy.StallSwitchLimit + TimeSpan.FromSeconds(4));

        // Assert
        Assert.DoesNotContain(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext);
    }

    [Fact]
    public void ASlowFirstLoadIsNotCountedAgainstThePictureThatFollows()
    {
        // Arrange
        var session = Attached(backups: 1);
        var effects = TickFor(session, PlaybackPolicy.FirstLoadLimit - TimeSpan.FromSeconds(1));
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, true));

        // Act
        effects.AddRange(TickFor(session, TimeSpan.FromSeconds(2)));

        // Assert
        Assert.DoesNotContain(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext);
    }

    [Fact]
    public void AStallAfterASlowFirstLoadStillGetsOnlyTheStallLimit()
    {
        // Arrange
        var session = Attached(backups: 1);
        TickFor(session, PlaybackPolicy.StallSwitchLimit + TimeSpan.FromSeconds(4));
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, true));

        // Act
        var effects = TickFor(session, PlaybackPolicy.StallSwitchLimit);

        // Assert
        Assert.Contains(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadyWithNoPictureYetIsStillAFirstLoad(bool pictureShown)
    {
        // Arrange: an engine that says Ready before it has drawn anything, then buffers.
        var session = new PlaybackSessionController(() => _now);
        session.EnableVideoConfirmation();
        session.SetHealthyStreamCount(2);
        session.BeginAttach(_fixture.Create<Uri>().ToString());
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        if (pictureShown)
            session.Handle(MediaEngineEvent.VideoProbe(session.Snapshot.AttachGeneration, true));
        session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, true));

        // Act
        var effects = TickFor(session, PlaybackPolicy.StallSwitchLimit);

        // Assert
        Assert.Equal(pictureShown, effects.Any(e => e.Kind == PlaybackEffectKind.AdvanceToNext));
    }

    [Fact]
    public void TheNextStreamGetsItsOwnFirstLoadLimit()
    {
        // Arrange
        var session = Playing(backups: 2);
        session.BeginAttach(_fixture.Create<Uri>().ToString());

        // Act
        var effects = TickFor(session, PlaybackPolicy.StallSwitchLimit);

        // Assert
        Assert.DoesNotContain(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext);
    }

    [Fact]
    public void OneLongStallOnAnEstablishedStreamIsLeft()
    {
        // Arrange
        var session = Playing(backups: 1);
        session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, true));

        // Act
        var effects = TickFor(session, PlaybackPolicy.StallSwitchLimit);

        // Assert
        Assert.Contains(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext);
    }

    [Fact]
    public void ACrawlWithBriefBurstsOfPictureIsLeft()
    {
        // Arrange
        var session = Playing(backups: 1);
        var effects = new List<PlaybackEffect>();

        // Act: four seconds stalled, one second of picture, over and over.
        for (var burst = 0; burst < 3; burst++)
        {
            session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, true));
            effects.AddRange(TickFor(session, TimeSpan.FromSeconds(4)));
            session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, false));
            effects.AddRange(TickFor(session, TimeSpan.FromSeconds(1)));
        }

        // Assert
        Assert.Contains(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext);
    }

    [Fact]
    public void ShortStallsFarApartAreNotAddedUpForEver()
    {
        // Arrange
        var session = Playing(backups: 1);
        var effects = new List<PlaybackEffect>();

        // Act: four seconds stalled, then a full window of good picture; twelve seconds in all.
        for (var round = 0; round < 3; round++)
        {
            session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, true));
            effects.AddRange(TickFor(session, TimeSpan.FromSeconds(4)));
            session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, false));
            effects.AddRange(TickFor(session, PlaybackPolicy.StallWindow));
        }

        // Assert
        Assert.DoesNotContain(effects, e => e.Reason == PlaybackPolicy.TooSlowReason);
    }

    [Fact]
    public void WithNowhereElseToGoTheStreamIsKeptAndSwitchedOnceABackupArrives()
    {
        // Arrange
        var session = Attached(backups: 0);
        var alone = TickFor(session, PlaybackPolicy.FirstLoadLimit * 2);
        session.SetHealthyStreamCount(2);

        // Act
        var effects = TickFor(session, TimeSpan.FromSeconds(1));

        // Assert
        Assert.DoesNotContain(alone, e => e.Kind is PlaybackEffectKind.AdvanceToNext or PlaybackEffectKind.CloseSession);
        Assert.Contains(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext);
    }

    [Fact]
    public void TooSlowIsNeitherReportedNorRemovedNorReloaded()
    {
        // Arrange
        var session = Playing(backups: 1);
        session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, true));

        // Act
        var effects = TickFor(session, PlaybackPolicy.StallSwitchLimit * 2);

        // Assert: one switch, and nothing that marks the row or replays it.
        Assert.Single(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext);
        Assert.DoesNotContain(effects, e => e.Kind is PlaybackEffectKind.ReportFailed
            or PlaybackEffectKind.ReportDeclined
            or PlaybackEffectKind.RemoveCurrentFromPool
            or PlaybackEffectKind.Attach);
    }

    [Fact]
    public void ASuspendedAppIsNotCountedAsStalledTime()
    {
        // Arrange
        var session = Attached(backups: 1);
        TickFor(session, TimeSpan.FromSeconds(1));
        _now += TimeSpan.FromMinutes(5);

        // Act
        var effects = session.Handle(MediaEngineEvent.StallCheck(session.Snapshot.AttachGeneration));

        // Assert
        Assert.DoesNotContain(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext);
    }

    [Fact]
    public void ASwitchThatNeverLandsIsTriedAgain()
    {
        // Arrange
        var session = Playing(backups: 2);
        session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, true));
        TickFor(session, PlaybackPolicy.StallSwitchLimit);

        // Act: nothing attaches.
        var effects = TickFor(session, PlaybackPolicy.SlowSwitchRearmDelay + PlaybackPolicy.StallSwitchLimit);

        // Assert
        Assert.Contains(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext);
    }

    [Fact]
    public void TheLeftStreamsErrorsDoNotReloadOrRemoveAnything()
    {
        // Arrange
        var session = Playing(backups: 1);
        session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, true));
        TickFor(session, PlaybackPolicy.StallSwitchLimit);
        var generation = session.Snapshot.AttachGeneration;

        // Act
        var effects = session.Handle(MediaEngineEvent.Error(generation, "Source error: timeout"))
            .Concat(session.NotifyDownloadFailure("x", 403))
            .Concat(session.NotifyFreshResolveUnavailable())
            .ToList();

        // Assert
        Assert.All(effects, e => Assert.Equal(PlaybackEffectKind.None, e.Kind));
    }

    [Fact]
    public void TheNextStreamStillGetsItsRetry()
    {
        // Arrange
        var session = Playing(backups: 1);
        session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, true));
        TickFor(session, PlaybackPolicy.StallSwitchLimit);
        session.BeginAttach(_fixture.Create<Uri>().ToString());

        // Act
        var effects = session.Handle(MediaEngineEvent.Error(session.Snapshot.AttachGeneration, "Response code: 403"));

        // Assert
        Assert.Contains(effects, e => e.Kind == PlaybackEffectKind.RetryFreshResolve);
        Assert.DoesNotContain(effects, e => e.Kind is PlaybackEffectKind.ReportFailed or PlaybackEffectKind.RemoveCurrentFromPool);
    }

    [Fact]
    public void GoingBackToTheGoodStreamStartsItsClockAfresh()
    {
        // Arrange: a switch target loads for nine seconds, then fails for good.
        var session = Playing(backups: 1);
        session.BeginAttach(_fixture.Create<Uri>().ToString());
        TickFor(session, PlaybackPolicy.FirstLoadLimit - TimeSpan.FromSeconds(1));
        SameStreamRetryDriver.FailUntilSwitch(session, "Response code: 403");
        session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, true));

        // Act
        var effects = TickFor(session, TimeSpan.FromSeconds(2));

        // Assert
        Assert.DoesNotContain(effects, e => e.Reason == PlaybackPolicy.TooSlowReason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyAReloadOutageArrangesAReturn(bool reloadsFailing)
    {
        // Arrange
        var session = Playing(backups: 1);
        var reload = new PlaylistReloadSession();
        if (reloadsFailing)
            reload.NoteFailure(_now);
        session.TrackPlaylistReload(reload);
        session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, true));

        // Act
        TickFor(session, PlaybackPolicy.StallSwitchLimit);

        // Assert
        Assert.Equal(reloadsFailing, session.SwitchBack.IsArmed);
    }

    [Fact]
    public void StrainIsReportedWhileStalledAndNotOnceThePictureHasBeenGoodForAWindow()
    {
        // Arrange
        var session = Playing(backups: 1);
        var reports = 0;
        session.ConfigureStrainReport(() => reports++);
        session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, true));
        TickFor(session, TimeSpan.FromSeconds(3));
        var whileStalled = reports;
        session.Handle(MediaEngineEvent.Buffering(session.Snapshot.AttachGeneration, false));
        TickFor(session, PlaybackPolicy.StallWindow);
        var afterRecovery = reports;

        // Act
        TickFor(session, TimeSpan.FromSeconds(5));

        // Assert
        Assert.True(whileStalled > 0);
        Assert.Equal(afterRecovery, reports);
    }

    private PlaybackSessionController Attached(int backups)
    {
        var session = new PlaybackSessionController(() => _now);
        session.SetHealthyStreamCount(1 + backups);
        session.BeginAttach(_fixture.Create<Uri>().ToString());
        return session;
    }

    private PlaybackSessionController Playing(int backups)
    {
        var session = Attached(backups);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        return session;
    }

    private List<PlaybackEffect> TickFor(PlaybackSessionController session, TimeSpan duration)
    {
        var effects = new List<PlaybackEffect>();
        // The first check of an attach only starts the clock.
        effects.AddRange(session.Handle(MediaEngineEvent.StallCheck(session.Snapshot.AttachGeneration)));
        for (var second = 0; second < (int)duration.TotalSeconds; second++)
        {
            _now += TimeSpan.FromSeconds(1);
            effects.AddRange(session.Handle(MediaEngineEvent.StallCheck(session.Snapshot.AttachGeneration)));
        }

        return effects;
    }
}
