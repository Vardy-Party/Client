using System.Threading.Tasks;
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
    [InlineData(false, false, 1)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 0)]
    [InlineData(true, true, 0)]
    public void ASkippedTarget_ReturnsToTheRowOnScreenOnlyWithNothingUntried(
        bool duplicate, bool untriedOther, int returns)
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
        switching.Verify(s => s.SwitchToStream(0), Times.Exactly(returns));
    }
}
