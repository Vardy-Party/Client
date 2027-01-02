using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>
/// Client#551 (Jon, 1 Jan 2027): the viewer's Next and Previous visit channels left only for being
/// slow; automatic switching still skips them, and everything skips failed ones.
/// </summary>
public class ViewerNextVisitsSlowRowsBusinessRulesTests
{
    private const string Failed = "Response code: 404";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly StreamSwitchingService _pool = new();

    private EnrichedStream Row(string chip) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, $"https://pages-{chip}.example.test/match")
            .With(s => s.Channel, chip)
            .With(s => s.PlayerStream, chip)
            .With(s => s.Reputation, StreamReputation.None)
            .With(s => s.StreamStatus, string.Empty)
            .Create())
        .With(e => e.ResolvedM3U8Url, $"https://cdn.example.test/{chip}/index.m3u8")
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .Without(e => e.Health)
        .Create();

    private EnrichedStream[] Rows(params string[] chips)
    {
        var rows = chips.Select(Row).ToArray();
        foreach (var row in rows)
            _pool.AddHealthyStream(row);
        return rows;
    }

    private void Slow(EnrichedStream row) => _pool.MarkTriedInCycle(row, null, PlaybackPolicy.TooSlowReason);

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 3)]
    public void TheViewersPress_VisitsTheSlowNeighbour(bool next, int expected)
    {
        // Arrange: both neighbours of the first channel were left as too slow.
        var rows = Rows("one", "two", "three", "four");
        Slow(rows[1]);
        Slow(rows[3]);
        _pool.NoteViewerNavigation(next);

        // Act
        var moved = next ? _pool.SwitchToNextStream() : _pool.SwitchToPreviousStream();

        // Assert
        Assert.True(moved);
        Assert.Same(rows[expected], _pool.GetCurrentStream());
        Assert.False(_pool.IsSkippedInCycle(rows[expected]));
    }

    [Fact]
    public void AnAutomaticSwitch_StillSkipsTheSlowRow()
    {
        // Arrange
        var rows = Rows("one", "two", "three");
        Slow(rows[1]);

        // Act
        _pool.SwitchToNextStream();

        // Assert
        Assert.Same(rows[2], _pool.GetCurrentStream());
    }

    [Fact]
    public void TheViewersPress_StillSkipsAFailedRow()
    {
        // Arrange
        var rows = Rows("one", "two", "three");
        _pool.MarkTriedInCycle(rows[1], null, Failed);
        _pool.NoteViewerNavigation(next: true);

        // Act
        _pool.SwitchToNextStream();

        // Assert
        Assert.Same(rows[2], _pool.GetCurrentStream());
    }

    [Fact]
    public void ARowThatFailedAfterBeingSlow_IsNotVisited()
    {
        // Arrange
        var rows = Rows("one", "two", "three");
        Slow(rows[1]);
        _pool.MarkTriedInCycle(rows[1], null, Failed);
        _pool.NoteViewerNavigation(next: true);

        // Act
        _pool.SwitchToNextStream();

        // Assert
        Assert.Same(rows[2], _pool.GetCurrentStream());
    }

    [Fact]
    public void ASlowRowTheViewerMovedOnFrom_IsSkippedAgain()
    {
        // Arrange: the viewer visits slow channel two, then presses on to channel three.
        var rows = Rows("one", "two", "three");
        Slow(rows[1]);
        _pool.NoteViewerNavigation(next: true);
        _pool.SwitchToNextStream();
        _pool.NoteViewerNavigation(next: true);

        // Act
        _pool.SwitchToNextStream();

        // Assert
        Assert.Same(rows[2], _pool.GetCurrentStream());
        Assert.True(_pool.IsSkippedInCycle(rows[1]));
    }

    [Fact]
    public void AVisitedRowThatIsSlowAgain_IsSkippedAgain()
    {
        // Arrange
        var rows = Rows("one", "two", "three");
        Slow(rows[1]);
        _pool.NoteViewerNavigation(next: true);
        _pool.SwitchToNextStream();

        // Act
        Slow(rows[1]);

        // Assert
        Assert.True(_pool.IsSkippedInCycle(rows[1]));
    }

    [Fact]
    public void AChoiceTheViewerHasLeft_IsSkippedByAutomaticSwitchingAgain()
    {
        // Arrange: slow channel two is visited, then left without a verdict (an unmarked CDN outage).
        var rows = Rows("one", "two", "three");
        Slow(rows[1]);
        _pool.NoteViewerNavigation(next: true);
        _pool.SwitchToNextStream();

        // Act
        _pool.SwitchToNextStream();

        // Assert
        Assert.True(_pool.IsSkippedInCycle(rows[1]));
    }

    [Fact]
    public void AChoiceThatNeverLands_IsDroppedWhenTheStreamOnScreenIsLeft()
    {
        // Arrange: the press is not followed by a move; then the stream on screen stalls out.
        var rows = Rows("one", "two", "three");
        Slow(rows[1]);
        _pool.NoteViewerNavigation(next: true);
        Slow(rows[0]);

        // Act
        _pool.SwitchToNextStream();

        // Assert
        Assert.Same(rows[2], _pool.GetCurrentStream());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASwitchOntoARowHoldingNoLink_AsksForOne(bool answered)
    {
        // Arrange: a row with no playback headers whose link was cleared when it was left.
        var rows = Rows("one", "two", "three");
        var session = new PlaybackSessionController();
        var attached = new List<string>();
        var link = $"https://cdn.example.test/{_fixture.Create<string>()}/index.m3u8";
        var actions = new PlaybackPoolCommandActions(
            session,
            _pool,
            (row, _) => Task.FromResult(ReferenceEquals(row, rows[1]) && !answered ? null : row.ResolvedM3U8Url = link),
            (url, _, _) => attached.Add(url),
            _ => { });
        session.BeginAttach(rows[0].ResolvedM3U8Url!);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        Slow(rows[1]);
        rows[1].ResolvedM3U8Url = null;
        _pool.NoteViewerNavigation(next: true);
        _pool.SwitchToNextStream();

        // Act
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());

        // Assert
        Assert.Equal(answered ? [link] : [], attached);
        Assert.Equal(!answered, _pool.IsSkippedInCycle(rows[1]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WithOnlySlowRowsLeft_TheViewersPressStillMoves(bool next)
    {
        // Arrange: the session is on channel two after channel one was left as too slow.
        var rows = Rows("one", "two");
        var session = new PlaybackSessionController { HealthyStreamCountProvider = () => 2 };
        session.SetHealthyStreamCount(2);
        session.ConfigureCycleTracking((_, _, _) => { }, _ => { }, _pool.HasUntriedOther);
        session.ConfigureViewerNavigation(_pool.NoteViewerNavigation);
        _pool.SwitchToStream(1);
        Slow(rows[0]);
        session.BeginAttach(rows[1].ResolvedM3U8Url!);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));

        // Act
        var effects = session.Handle(next ? MediaEngineEvent.UserNext() : MediaEngineEvent.UserPrevious());

        // Assert
        Assert.Contains(effects, e => e.Kind is PlaybackEffectKind.AdvanceToNext or PlaybackEffectKind.AdvanceToPrevious);
        Assert.Same(rows[0], _pool.GetNextHealthyStream());
    }
}
