using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.LocalService.V2;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Client#493: a stream the player dropped is tested again after an exit change while the player stays
/// open. End to end through the real orchestrator and pool.
/// </summary>
public class DroppedStreamRetestTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly LocalServiceConnection _connection = new();
    private readonly List<List<string>> _asked = [];
    private readonly TaskCompletionSource<PlaybackResult> _close = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Queue<TaskCompletionSource<PlaybackResult>> _earlierPlays = new();
    private readonly List<string?> _statuses = [];
    private TaskCompletionSource? _holdAnswers;
    private Task _sweepEnds = new TaskCompletionSource().Task;
    private Task _recheckAfter = Task.CompletedTask;
    private int _recheckWaits;
    private Func<int, StreamDeferReason>? _reasonOf;
    private int _holdFrom;
    private int _answered;
    private int _plays;

    [Theory]
    [InlineData(true)] // dropped, then the exit changed
    [InlineData(false)] // the exit changed, then the old link failed
    public async Task AStreamDroppedOnAnOldLink_IsTestedAgainAndRejoins_WithThePlayerLeftAlone(bool droppedFirst)
    {
        // Arrange
        var (streams, pool, search) = await Watching(_ => StreamResolutionStatus.Healthy);
        var dropped = pool.GetCurrentStream()!.Stream!;

        // Act
        if (!droppedFirst)
            _connection.NoteExitChanged();
        pool.RemoveCurrentStream();
        if (droppedFirst)
            _connection.NoteExitChanged();
        await Until(() => pool.GetHealthyStreams().Count == streams.Length);
        _close.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        await search.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal([dropped.Url], _asked[1]);
        var rows = pool.GetHealthyStreams();
        Assert.Equal(dropped.Url, rows[^1].Stream!.Url);
        Assert.Equal(1, rows[^1].ResolvedUnderExit);
        Assert.Equal(1, _plays);
    }

    [Fact]
    public async Task Rule_WithoutAnExitChange_ADroppedStreamStaysDropped()
    {
        // Arrange
        var (streams, pool, search) = await Watching(_ => StreamResolutionStatus.Healthy);

        // Act
        pool.RemoveCurrentStream();
        _close.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        await search.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Single(_asked);
        Assert.Equal(streams.Length - 1, pool.GetHealthyStreams().Count);
    }

    [Theory]
    [InlineData(StreamDeferReason.CdnUnreachable)]
    [InlineData(StreamDeferReason.LocalService)]
    public async Task Rule_ADroppedStreamWithNoVerdictYet_IsAskedAgain(StreamDeferReason reason)
    {
        // Arrange — the first test through the new exit gets no verdict.
        var (streams, pool, search) = await Watching(ask => ask == 2
            ? StreamResolutionStatus.Deferred
            : StreamResolutionStatus.Healthy, reason);

        // Act
        pool.RemoveCurrentStream();
        _connection.NoteExitChanged();
        await Until(() => pool.GetHealthyStreams().Count == streams.Length);
        _close.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        await search.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal(3, _asked.Count);
        Assert.Equal(1, _plays);
    }

    [Fact]
    public async Task Rule_ADroppedStreamUnreachableAfterTheOtherRechecksEnded_IsRechecked()
    {
        // Arrange: nothing plays in the first pass, so the CDN recheck has ended before a player opens.
        _holdAnswers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _holdFrom = 2;
        var (pool, search) = Search(1, ask => ask switch
        {
            1 => StreamResolutionStatus.Failed,
            3 => StreamResolutionStatus.Deferred,
            _ => StreamResolutionStatus.Healthy,
        }, StreamDeferReason.CdnUnreachable, sweepUntilFound: true);
        await Until(() => _asked.Count == 2);
        await Task.Delay(300);
        _holdAnswers.SetResult();
        await Until(() => pool.GetHealthyStreams().Count == 1 && _plays == 1);

        // Act
        pool.RemoveCurrentStream();
        _connection.NoteExitChanged();
        await Until(() => pool.GetHealthyStreams().Count == 1);
        _close.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        await search.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal(4, _asked.Count);
    }

    [Fact]
    public async Task Rule_ADroppedStreamThatStillFails_IsTestedAgainAtTheNextExitChange()
    {
        // Arrange
        var (streams, pool, search) = await Watching(ask => ask == 2
            ? StreamResolutionStatus.Failed
            : StreamResolutionStatus.Healthy);
        var dropped = pool.GetCurrentStream()!.Stream!;
        pool.RemoveCurrentStream();
        _connection.NoteExitChanged();
        await Until(() => _answered == streams.Length + 1);

        // Act
        _connection.NoteExitChanged();
        await Until(() => pool.GetHealthyStreams().Count == streams.Length);
        _close.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        await search.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal([dropped.Url], _asked[2]);
    }

    [Fact]
    public async Task Rule_AFaultInARetest_DoesNotEndTheSearch_AndTheNextExitChangeTestsAgain()
    {
        // Arrange
        var (streams, pool, search) = await Watching(ask => ask == 2
            ? throw new InvalidOperationException("the service answered nonsense")
            : StreamResolutionStatus.Healthy);
        pool.RemoveCurrentStream();
        _connection.NoteExitChanged();
        await Until(() => _asked.Count == 2);

        // Act
        _connection.NoteExitChanged();
        await Until(() => pool.GetHealthyStreams().Count == streams.Length);
        _close.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        var outcome = await search.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.True(outcome.UserClosed);
    }

    [Fact]
    public async Task Rule_AVpnRefusalStopsTheRetest_AndIsNotShownOverThePicture()
    {
        // Arrange
        var (streams, pool, search) = await Watching(ask => ask == 2
            ? StreamResolutionStatus.Deferred
            : StreamResolutionStatus.Healthy, StreamDeferReason.VpnRefused);
        pool.RemoveCurrentStream();
        pool.RemoveCurrentStream();

        // Act
        _connection.NoteExitChanged();
        await Until(() => _answered > streams.Length);
        _close.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        await search.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal(streams.Length + 1, _answered);
        Assert.DoesNotContain(StreamResolutionOrchestrator.VpnRefusedStatus, _statuses);
    }

    [Fact]
    public async Task Rule_ARetestStillRunningWhenThePlayerGivesUp_LeavesTheGiveUpWatched()
    {
        // Arrange: the retest is still unanswered when the player stops without a verdict on the stream.
        var first = NewPlay();
        var second = NewPlay();
        _sweepEnds = first.Task;
        var (streams, pool, search) = await Watching(_ => StreamResolutionStatus.Healthy);
        _holdAnswers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _holdFrom = 2;
        pool.RemoveCurrentStream();
        _connection.NoteExitChanged();
        await Until(() => _asked.Count == 2);
        first.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.LocalServiceUnavailable });
        await Task.Delay(300);

        // Act: the retested row starts playback again, and that playback gives up as CDN unreachable.
        _holdAnswers.SetResult();
        await Until(() => _plays == 2);
        second.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable));
        await Until(() => _plays == 3);
        _close.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        await search.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal(streams.Length, pool.GetHealthyStreams().Count);
    }

    [Theory]
    [InlineData(true)] // the next round is refused for the VPN
    [InlineData(false)] // the next round faults
    public async Task Rule_ADroppedStreamWaitingForTheCdn_IsStillRechecked_WhenTheNextRoundIsCutShort(bool refused)
    {
        // Arrange: the first retest answers CDN unreachable, and its recheck is waiting.
        var recheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _recheckAfter = recheck.Task;
        _reasonOf = ask => ask == 2 ? StreamDeferReason.CdnUnreachable : StreamDeferReason.VpnRefused;
        var (streams, pool, search) = await Watching(ask => ask switch
        {
            2 => StreamResolutionStatus.Deferred,
            3 when refused => StreamResolutionStatus.Deferred,
            3 => throw new InvalidOperationException("the service answered nonsense"),
            _ => StreamResolutionStatus.Healthy,
        });
        var dropped = pool.GetCurrentStream()!.Stream!;
        pool.RemoveCurrentStream();
        _connection.NoteExitChanged();
        await Until(() => _recheckWaits == 1);

        // Act
        _connection.NoteExitChanged();
        await Until(() => _asked.Count == 3);
        await Task.Delay(300);
        recheck.SetResult();
        await Until(() => pool.GetHealthyStreams().Count == streams.Length);
        _close.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        var outcome = await search.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal([dropped.Url], _asked[3]);
        Assert.Equal(0, outcome.DeferredStreamCount);
        Assert.Equal(1, _plays);
    }

    [Fact]
    public async Task Rule_ADroppedStreamGivenAVerdictByTheNextRound_LeavesTheCdnRecheck()
    {
        // Arrange: the first retest answers CDN unreachable, the next one proves the stream dead.
        var recheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _recheckAfter = recheck.Task;
        var (streams, pool, search) = await Watching(ask => ask switch
        {
            2 => StreamResolutionStatus.Deferred,
            3 => StreamResolutionStatus.Failed,
            _ => StreamResolutionStatus.Healthy,
        }, StreamDeferReason.CdnUnreachable);
        pool.RemoveCurrentStream();
        _connection.NoteExitChanged();
        await Until(() => _recheckWaits == 1);

        // Act
        _connection.NoteExitChanged();
        await Until(() => _answered == streams.Length + 2);
        recheck.SetResult();
        await Task.Delay(300);
        _close.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        await search.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.DoesNotContain(_asked.Skip(3), rows => rows.Count > 0);
        Assert.Equal(streams.Length - 1, pool.GetHealthyStreams().Count);
    }

    [Fact]
    public async Task Rule_TheSearchDoesNotEndWhileARecheckStartedByARetestIsStillProbing()
    {
        // Arrange: the recheck's ask is still out when the viewer closes the player.
        var (_, pool, search) = await Watching(ask => ask == 2
            ? StreamResolutionStatus.Deferred
            : StreamResolutionStatus.Healthy, StreamDeferReason.CdnUnreachable);
        _holdAnswers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _holdFrom = 3;
        pool.RemoveCurrentStream();
        _connection.NoteExitChanged();
        await Until(() => _asked.Count == 3);

        // Act
        _close.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        await Task.Delay(500);
        var endedWhileProbing = search.IsCompleted;
        _holdAnswers.SetResult();
        var outcome = await search.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.False(endedWhileProbing);
        Assert.True(outcome.UserClosed);
    }

    private TaskCompletionSource<PlaybackResult> NewPlay()
    {
        var play = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _earlierPlays.Enqueue(play);
        return play;
    }

    /// <summary>A game with three working streams and an open player.</summary>
    private async Task<(StreamModel[] Streams, StreamSwitchingService Pool, Task<StreamResolutionOutcome> Search)> Watching(
        Func<int, StreamResolutionStatus> verdict,
        StreamDeferReason reason = default)
    {
        var streams = Streams(3);
        var (pool, search) = Search(streams, verdict, reason, sweepUntilFound: false);
        await Until(() => pool.GetHealthyStreams().Count == streams.Length && _plays == 1);
        return (streams, pool, search);
    }

    private StreamModel[] Streams(int count) => Enumerable.Range(1, count)
            .Select(n => _fixture.Build<StreamModel>()
                .With(s => s.Url, $"https://streams.example.test/{n}")
                .With(s => s.Channel, $"lshls {n}")
                .Create())
            .ToArray();

    private (StreamSwitchingService Pool, Task<StreamResolutionOutcome> Search) Search(
        int count,
        Func<int, StreamResolutionStatus> verdict,
        StreamDeferReason reason,
        bool sweepUntilFound) => Search(Streams(count), verdict, reason, sweepUntilFound);

    private (StreamSwitchingService Pool, Task<StreamResolutionOutcome> Search) Search(
        StreamModel[] streams,
        Func<int, StreamResolutionStatus> verdict,
        StreamDeferReason reason,
        bool sweepUntilFound)
    {
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.SetupGet(s => s.UsesRemoteCompute).Returns(false);
        lan.SetupGet(s => s.LastRemoteComputeError).Returns((string?)null);
        lan.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(streams.Select(s => _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, s).Create()).ToList());
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(It.IsAny<List<StreamModel>>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> all, int _, CancellationToken _, Action<int>? _) =>
            {
                lock (_asked)
                {
                    _asked.Add(all.Select(s => s.Url).ToList());
                    var ask = _asked.Count;
                    return Answers(all.ToList(), verdict(ask), _reasonOf?.Invoke(ask) ?? reason,
                        _holdAnswers is { } hold && ask >= _holdFrom ? hold.Task : Task.CompletedTask);
                }
            });
        var pool = new StreamSwitchingService(connection: _connection);
        _fixture.Inject<IStreamSwitchingService>(pool);
        var player = _fixture.GetMock<IPlaybackLauncher>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref _plays);
                lock (_earlierPlays)
                    return _earlierPlays.TryDequeue(out var earlier) ? earlier.Task : _close.Task;
            });
        var inner = _fixture.Create<StreamResolutionOrchestrator>();
        inner.DelayAsync = (_, _) => Task.CompletedTask;
        inner.LiveRefreshDelayAsync = async (_, ct) =>
        {
            if (!sweepUntilFound || pool.GetHealthyStreams().Count > 0 || _plays > 0)
                await Task.WhenAny(_sweepEnds, Task.Delay(Timeout.Infinite, ct));
        };
        _ = inner.ProgressUpdated.Subscribe(new Statuses(_statuses));
        inner.CdnRecheckDelayAsync = (_, ct) =>
        {
            Interlocked.Increment(ref _recheckWaits);
            return _recheckAfter.WaitAsync(ct);
        };
        var game = _fixture.Build<Game>().With(g => g.IsFinished, false).With(g => g.Start, DateTime.UtcNow.AddHours(-1)).Create();
        var sut = new ViewingAwareStreamResolutionOrchestrator(inner, new ViewingActivity(), _connection);
        return (pool, sut.StartAsync(game, player.Object));
    }

    private sealed class Statuses(List<string?> seen) : IObserver<StreamResolutionProgress>
    {
        public void OnNext(StreamResolutionProgress value) => seen.Add(value.Status);

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }

    private async IAsyncEnumerable<EnrichedStream> Answers(
        List<StreamModel> rows,
        StreamResolutionStatus status,
        StreamDeferReason reason,
        Task held)
    {
        await held;
        foreach (var stream in rows)
        {
            await Task.Yield();
            Interlocked.Increment(ref _answered);
            yield return new EnrichedStream
            {
                Stream = stream,
                Status = status,
                DeferReason = status == StreamResolutionStatus.Deferred ? reason : default,
                ResolvedM3U8Url = status == StreamResolutionStatus.Healthy
                    ? $"https://cdn.example.test/{stream.Channel!.Replace(' ', '-')}.m3u8"
                    : null,
                ResolvedUnderExit = _connection.ExitGeneration,
            };
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!condition())
        {
            await Task.Delay(10, limit.Token);
        }
    }
}
