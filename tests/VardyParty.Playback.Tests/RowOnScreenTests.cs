using System;
using AutoFixture;
using Moq;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Playback.Tests;

/// <summary>The pool's record of the row on screen, and the failed-switch paths that read it (Client#471).</summary>
public class RowOnScreenTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private EnrichedStream Row(string name) => _fixture.Build<EnrichedStream>()
        .With(e => e.ResolvedM3U8Url, $"https://cdn.example.test/{name}/index.m3u8")
        .Without(e => e.Health)
        .Create();

    [Fact]
    public void RowOnScreen_IsTheConfirmedRowWhileThePoolHoldsIt()
    {
        // Arrange
        var pool = new StreamSwitchingService();
        var first = Row("first");
        var second = Row("second");
        pool.AddHealthyStream(first);
        pool.AddHealthyStream(second);

        // Act
        var before = pool.RowOnScreen;
        pool.ConfirmPlaying(first);
        pool.SwitchToStream(1);
        var during = pool.RowOnScreen;
        pool.SwitchToStream(0);
        pool.RemoveCurrentStream();
        var removed = pool.RowOnScreen;
        pool.ConfirmPlaying(second);
        pool.Cleanup();
        var closed = pool.RowOnScreen;

        // Assert
        Assert.Null(before);
        Assert.Same(first, during);
        Assert.Null(removed);
        Assert.Null(closed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ASkippedTarget_ReturnsToTheRowOnScreenBeforeMovingOnOrStaying(bool duplicate, bool untriedOther)
    {
        // Arrange: no row holds the address the player was given.
        var onScreen = Row("moved");
        var target = Row("target");
        var switching = _fixture.GetMock<IStreamSwitchingService>();
        switching.Setup(s => s.GetHealthyStreams()).Returns([onScreen, target]);
        switching.Setup(s => s.RowOnScreen).Returns(onScreen);
        switching.Setup(s => s.HasUntriedOther()).Returns(untriedOther);
        var actions = new PlaybackPoolCommandActions(
            new PlaybackSessionController(), switching.Object, resolveFresh: null, (_, _, _) => { }, _ => { });
        const string playing = "https://cdn.example.test/first/index.m3u8";

        // Act
        if (duplicate)
            actions.SkipDuplicateTarget(target, "failed feed", playing, null, action => action());
        else
            actions.SkipFailedSwitchTarget(target, playing, null, action => action());

        // Assert
        switching.Verify(s => s.ReturnIndexTo(onScreen), Times.Once);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void WithNoRowHoldingThePlayingAddress_OnlyAnotherRowDuplicatesTheRowOnScreen(
        bool targetIsOnScreen, bool expectedDuplicate)
    {
        // Arrange: the row on screen no longer holds the address the player was given.
        var onScreen = Row("moved");
        var target = targetIsOnScreen ? onScreen : Row("target");
        var switching = _fixture.GetMock<IStreamSwitchingService>();
        switching.Setup(s => s.GetHealthyStreams()).Returns([onScreen, target]);
        switching.Setup(s => s.RowOnScreen).Returns(onScreen);
        switching.Setup(s => s.FailedFeedReason(It.IsAny<string?>())).Returns((string?)null);
        var actions = new PlaybackPoolCommandActions(
            new PlaybackSessionController(), switching.Object, resolveFresh: null, (_, _, _) => { }, _ => { });
        const string playing = "https://cdn.example.test/first/index.m3u8";

        // Act
        var why = actions.DuplicateFeedReason(target, playing + "?session=2", playing);

        // Assert
        Assert.Equal(expectedDuplicate ? "Same feed as the playing stream" : null, why);
    }

    [Fact]
    public void ReturnIndexTo_MovesTheIndexWithoutPublishingIt()
    {
        // Arrange
        var pool = new StreamSwitchingService();
        var first = Row("first");
        pool.AddHealthyStream(first);
        pool.AddHealthyStream(Row("second"));
        pool.SwitchToStream(1);
        var indexes = 0;
        EnrichedStream? published = null;
        using var index = pool.CurrentStreamIndexChanged.Subscribe(new Watch<int>(_ => indexes++));
        using var current = pool.CurrentStreamChanged.Subscribe(new Watch<EnrichedStream?>(row => published = row));
        indexes = 0;

        // Act
        var returned = pool.ReturnIndexTo(first);
        var unknown = pool.ReturnIndexTo(Row("elsewhere"));

        // Assert
        Assert.True(returned);
        Assert.False(unknown);
        Assert.Same(first, pool.GetCurrentStream());
        Assert.Same(first, published);
        Assert.Equal(0, indexes);
    }

    private sealed class Watch<T>(Action<T> next) : IObserver<T>
    {
        public void OnNext(T value) => next(value);

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }
}
