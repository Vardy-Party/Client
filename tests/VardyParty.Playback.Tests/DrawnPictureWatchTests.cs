using System;
using AutoFixture;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Playback.Tests;

/// <summary>Client#383: a decoded size with no drawn frame is recorded.</summary>
public sealed class DrawnPictureWatchTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private static readonly TimeSpan Wait = PlaybackPolicy.NoVideoTimeout;

    [Fact]
    public void ASizeWithNoFrame_IsSnapshotDueOnceAfterTheWait()
    {
        // Arrange
        var sut = new DrawnPictureWatch();
        var seen = _fixture.Create<DateTimeOffset>();
        sut.Note(1, frameSent: false, seen);

        // Act
        var early = sut.IsSnapshotDue(1, seen + Wait - TimeSpan.FromSeconds(1), Wait);
        var due = sut.IsSnapshotDue(1, seen + Wait, Wait);
        var again = sut.IsSnapshotDue(1, seen + Wait + Wait, Wait);

        // Assert
        Assert.False(early);
        Assert.True(due);
        Assert.False(again);
    }

    [Fact]
    public void ADrawnFrame_IsNotedOnce_AndNothingIsSnapshotDue()
    {
        // Arrange
        var sut = new DrawnPictureWatch();
        var seen = _fixture.Create<DateTimeOffset>();
        sut.Note(1, frameSent: false, seen);

        // Act
        var first = sut.Note(1, frameSent: true, seen);
        var second = sut.Note(1, frameSent: true, seen);
        var due = sut.IsSnapshotDue(1, seen + Wait, Wait);

        // Assert
        Assert.True(first);
        Assert.False(second);
        Assert.True(due);
        Assert.True(sut.FrameSent);
    }

    [Fact]
    public void ANewAttachOrAReset_StartsAgain()
    {
        // Arrange
        var sut = new DrawnPictureWatch();
        var seen = _fixture.Create<DateTimeOffset>();
        sut.Note(1, frameSent: true, seen);

        // Act
        var switched = sut.Note(2, frameSent: true, seen);
        sut.Reset();
        var dueAfterReset = sut.IsSnapshotDue(2, seen + Wait, Wait);
        var redrawn = sut.Note(2, frameSent: true, seen);

        // Assert
        Assert.True(switched);
        Assert.False(dueAfterReset);
        Assert.True(redrawn);
    }

    [Fact]
    public void TheWatch_ReportsWhileTheSessionStillCountsTheSizeAsAPicture()
    {
        // Arrange
        var session = new PlaybackSessionController();
        session.EnableVideoConfirmation();
        session.BeginAttach("http://stream.example/live.m3u8", usedCachedUrl: false);
        var attach = session.Snapshot.AttachGeneration;
        var sut = new DrawnPictureWatch();
        var seen = _fixture.Create<DateTimeOffset>();

        // Act
        session.Handle(MediaEngineEvent.Ready(attach));
        session.Handle(MediaEngineEvent.VideoProbe(attach, true));
        sut.Note(attach, frameSent: false, seen);
        var due = sut.IsSnapshotDue(attach, seen + Wait, Wait);

        // Assert
        Assert.True(session.Snapshot.IsVideoConfirmed);
        Assert.True(due);
    }
}
