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
/// The shared switch to the pool's current row (Windows and Linux): what an automatic advance, a
/// viewer's Next and a refused link each leave running (Client#521).
/// </summary>
public class SwitchBackAfterAutomaticAdvanceTests
{
    private const string Refused = "Source error [network connection failed] ConnectException: Connection refused";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly StreamSwitchingService _pool = new();
    private readonly PlaybackSessionController _session = new();
    private readonly List<string> _attaches = [];

    private EnrichedStream Row(string channel) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://pages-one.example.test/match")
            .With(s => s.Channel, $"English - Channel {channel}")
            .With(s => s.PlayerStream, channel)
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.Reputation, StreamReputation.None)
            .With(s => s.StreamStatus, string.Empty)
            .Create())
        .With(e => e.ResolvedM3U8Url, $"https://cdn.example.test/{channel}/index.m3u8")
        .With(e => e.UnusedResolvedUrl, true)
        .Without(e => e.RewrittenSegments)
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .Without(e => e.Health)
        .Create();

    private PlaybackPoolCommandActions PictureUpOnTheFirst(params EnrichedStream[] rows)
    {
        foreach (var row in rows)
            _pool.AddHealthyStream(row);
        var actions = new PlaybackPoolCommandActions(
            _session,
            _pool,
            (row, _) => Task.FromResult<string?>($"https://cdn.example.test/{row.Stream!.PlayerStream}/fresh.m3u8"),
            (url, cached, force) =>
            {
                _attaches.Add(url);
                _session.BeginAttach(url, cached, force);
            },
            _ => { })
        {
            DelayAsync = _ => Task.CompletedTask,
        };
        _session.BeginAttach(rows[0].ResolvedM3U8Url!, usedCachedUrl: false);
        _session.Handle(MediaEngineEvent.Ready(_session.Snapshot.AttachGeneration));
        _pool.ConfirmPlaying(rows[0]);
        return actions;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAutomaticAdvanceAfterAnOutage_LeavesTheReturnArmed(bool keptLink)
    {
        // Arrange
        var north = Row("north");
        var south = Row("south");
        var actions = PictureUpOnTheFirst(north, south);
        south.UnusedResolvedUrl = keptLink;
        south.ResolvedM3U8Url = keptLink ? south.ResolvedM3U8Url : null;
        // A cookie makes the link one-shot, so a row without one is asked for it again.
        south.RequestHeaders = new Dictionary<string, string> { ["Cookie"] = "fb=1" };
        _session.Handle(MediaEngineEvent.Error(_session.Snapshot.AttachGeneration, Refused));
        _pool.SwitchToNextStream();

        // Act
        var switched = await actions.SwitchToCurrentAsync(force: false, showStatus: null, move => move());

        // Assert
        Assert.True(switched);
        Assert.True(_session.SwitchBack.IsArmed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheViewersNextOrPrevious_CancelsTheReturn(bool next)
    {
        // Arrange
        var actions = PictureUpOnTheFirst(Row("north"), Row("south"));
        _session.Handle(MediaEngineEvent.Error(_session.Snapshot.AttachGeneration, Refused));

        // Act
        actions.NotifyViewerNavigation(next);

        // Assert
        Assert.False(_session.SwitchBack.IsArmed);
    }

    [Fact]
    public async Task ARefusedKeptLink_LeavesTheSameStreamRetryRunning()
    {
        // Arrange: the picture errors and waits on its retry; Next lands on a link to the same feed.
        var north = Row("north");
        var south = Row("south");
        var actions = PictureUpOnTheFirst(north, south);
        south.ResolvedM3U8Url = north.ResolvedM3U8Url + "?token=2";
        var backoff = new TaskCompletionSource();
        actions.DelayAsync = _ => backoff.Task;
        _session.Handle(MediaEngineEvent.Error(_session.Snapshot.AttachGeneration, "Source error"));
        var retry = actions.RetryFreshResolveAsync();
        _pool.SwitchToNextStream();
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, move => move());

        // Act
        backoff.SetResult();
        await retry;

        // Assert
        Assert.Equal(["https://cdn.example.test/north/fresh.m3u8"], _attaches);
    }

    [Fact]
    public async Task AnAttachedKeptLink_ReplacesTheSameStreamRetry()
    {
        // Arrange
        var actions = PictureUpOnTheFirst(Row("north"), Row("south"));
        _session.Handle(MediaEngineEvent.Error(_session.Snapshot.AttachGeneration, "Source error"));
        _pool.SwitchToNextStream();

        // Act
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, move => move());

        // Assert
        Assert.False(_session.Snapshot.IsRecovering);
        Assert.Equal(0, _session.Snapshot.SameStreamRetries);
    }
}
