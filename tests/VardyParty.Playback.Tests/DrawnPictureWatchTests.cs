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
    public void ASizeWithNoFrame_IsOverdueOnceAfterTheWait()
    {
        // Arrange
        var sut = new DrawnPictureWatch();
        var seen = _fixture.Create<DateTimeOffset>();
        sut.Note(1, frameDrawn: false, seen);

        // Act
        var early = sut.IsOverdue(1, seen + Wait - TimeSpan.FromSeconds(1), Wait);
        var due = sut.IsOverdue(1, seen + Wait, Wait);
        var again = sut.IsOverdue(1, seen + Wait + Wait, Wait);

        // Assert
        Assert.False(early);
        Assert.True(due);
        Assert.False(again);
    }

    [Fact]
    public void ADrawnFrame_IsNotedOnce_AndNothingIsOverdue()
    {
        // Arrange
        var sut = new DrawnPictureWatch();
        var seen = _fixture.Create<DateTimeOffset>();
        sut.Note(1, frameDrawn: false, seen);

        // Act
        var first = sut.Note(1, frameDrawn: true, seen);
        var second = sut.Note(1, frameDrawn: true, seen);
        var overdue = sut.IsOverdue(1, seen + Wait, Wait);

        // Assert
        Assert.True(first);
        Assert.False(second);
        Assert.False(overdue);
    }

    [Fact]
    public void ANewAttachOrAReset_StartsAgain()
    {
        // Arrange
        var sut = new DrawnPictureWatch();
        var seen = _fixture.Create<DateTimeOffset>();
        sut.Note(1, frameDrawn: true, seen);

        // Act
        var switched = sut.Note(2, frameDrawn: true, seen);
        sut.Reset();
        var overdueAfterReset = sut.IsOverdue(2, seen + Wait, Wait);
        var redrawn = sut.Note(2, frameDrawn: true, seen);

        // Assert
        Assert.True(switched);
        Assert.False(overdueAfterReset);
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
        sut.Note(attach, frameDrawn: false, seen);
        var overdue = sut.IsOverdue(attach, seen + Wait, Wait);

        // Assert
        Assert.True(session.Snapshot.IsVideoConfirmed);
        Assert.True(overdue);
    }
}
