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

    /// <summary>A game with three working streams and an open player.</summary>
    private async Task<(StreamModel[] Streams, StreamSwitchingService Pool, Task Search)> Watching(
        Func<int, StreamResolutionStatus> verdict,
        StreamDeferReason reason = default)
    {
        var streams = Enumerable.Range(1, 3)
            .Select(n => _fixture.Build<StreamModel>()
                .With(s => s.Url, $"https://streams.example.test/{n}")
                .With(s => s.Channel, $"lshls {n}")
                .Create())
            .ToArray();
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
                    return Answers(all.ToList(), verdict(_asked.Count), reason);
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
                return _close.Task;
            });
        var inner = _fixture.Create<StreamResolutionOrchestrator>();
        inner.DelayAsync = (_, _) => Task.CompletedTask;
        inner.LiveRefreshDelayAsync = async (_, ct) => await Task.Delay(Timeout.Infinite, ct);
        inner.CdnRecheckDelayAsync = (_, _) => Task.CompletedTask;
        var game = _fixture.Build<Game>().With(g => g.IsFinished, false).With(g => g.Start, DateTime.UtcNow.AddHours(-1)).Create();
        var sut = new ViewingAwareStreamResolutionOrchestrator(inner, new ViewingActivity(), _connection);
        var search = sut.StartAsync(game, player.Object);
        await Until(() => pool.GetHealthyStreams().Count == streams.Length && _plays == 1);
        return (streams, pool, search);
    }

    private async IAsyncEnumerable<EnrichedStream> Answers(
        List<StreamModel> rows,
        StreamResolutionStatus status,
        StreamDeferReason reason)
    {
        foreach (var stream in rows)
        {
            await Task.Yield();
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
