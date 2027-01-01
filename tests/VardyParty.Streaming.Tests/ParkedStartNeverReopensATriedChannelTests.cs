using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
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
/// Client#514: with only tried channels left, neither a start waiting for a row nor a start that got no
/// link opens one of them (docs/STREAM_PLAYBACK_RULES.md "Channel numbers" rule 3).
/// </summary>
public class ParkedStartNeverReopensATriedChannelTests
{
    private const string Parked = "All available streams failed - testing others...";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly StreamSwitchingService _pool = new();
    private readonly Channel<EnrichedStream> _found = Channel.CreateUnbounded<EnrichedStream>();
    private readonly TaskCompletionSource<PlaybackResult> _session = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<PlaybackResult> _close = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string> _opened = [];
    private volatile bool _parked;
    private int _taken;

    // ---- end to end ----

    [Fact]
    public async Task Rule_AWaitingStart_OpensTheNewChannel_NotTheTriedOne()
    {
        // Arrange
        var (tried, search) = await ParkedBesideATriedChannel();
        var found = Row("three");

        // Act
        await Found(found);
        await Until(() => Opened().Length == 2);
        await Close(search);

        // Assert
        Assert.Equal(found.ResolvedM3U8Url, Opened()[1]);
        Assert.DoesNotContain(tried.ResolvedM3U8Url!, Opened());
    }

    [Fact]
    public async Task Rule_ARowMergingIntoTheTriedChannel_OpensNothing_AndTheStartKeepsWaiting()
    {
        // Arrange: another page's row for the tried channel's feed.
        var (tried, search) = await ParkedBesideATriedChannel();
        var duplicate = Row("two again", feed: "two");

        // Act
        await Found(duplicate);
        var openedOnTheDuplicate = Opened().Length;
        var found = Row("three");
        await Found(found);
        await Until(() => Opened().Length == 2);
        await Close(search);

        // Assert
        Assert.Equal(1, openedOnTheDuplicate);
        Assert.Equal(found.ResolvedM3U8Url, Opened()[1]);
        Assert.DoesNotContain(tried.ResolvedM3U8Url!, Opened());
    }

    [Fact]
    public async Task Rule_AStartThatGetsNoLink_DoesNotAskForATriedChannel()
    {
        // Arrange: one page, two chips. The tried one has no link, and neither gets a new one.
        var one = Add(Row("one", page: "match"));
        var two = Add(Row("two", page: "match"));
        one.ResolvedM3U8Url = null;
        two.ResolvedM3U8Url = null;
        _pool.MarkTriedInCycle(one, null, "Couldn't switch");
        _pool.SwitchToStream(1);
        var api = _fixture.GetMock<IApiService>();
        var asked = new List<string?>();
        api.Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback((string _, string? _, string? chip, string? _, CancellationToken _) => asked.Add(chip))
            .ReturnsAsync((M3U8Response?)null);
        _fixture.Inject<IStreamSwitchingService>(_pool);
        var player = _fixture.GetMock<IPlaybackLauncher>();
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        var parked = false;

        // Act
        await sut.RunPlaybackChainAsync(
                _fixture.Create<Game>(), two, player.Object, () => parked = true, new object(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.True(parked);
        Assert.Same(one, Assert.Single(_pool.GetHealthyStreams()));
        Assert.DoesNotContain(one.Stream.PlayerStream, asked);
    }

    /// <summary>
    /// A search whose first channel's session ends without playing after a switch to channel two failed,
    /// so the start waits for a row with only the tried channel left.
    /// </summary>
    private async Task<(EnrichedStream Tried, Task Search)> ParkedBesideATriedChannel()
    {
        var one = Row("one");
        var two = Row("two");
        var search = Search(one, two);
        await Found(one);
        await Found(two);
        await Until(() => Opened().Length == 1);
        _pool.MarkTriedInCycle(two, null, "Couldn't switch");
        _session.SetResult(new PlaybackResult { Message = "Playback failed" });
        await Until(() => _parked);
        return (two, search);
    }

    private Task Search(params EnrichedStream[] listed)
    {
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.SetupGet(s => s.UsesRemoteCompute).Returns(false);
        lan.SetupGet(s => s.LastRemoteComputeError).Returns((string?)null);
        lan.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _fixture.GetMock<IApiService>().Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((M3U8Response?)null);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(listed.Select(row => _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, row.Stream).Create())
                .ToList());
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(It.IsAny<List<StreamModel>>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> _, int _, CancellationToken token, Action<int>? _) => Answers(token));
        _fixture.Inject<IStreamSwitchingService>(_pool);
        var player = _fixture.GetMock<IPlaybackLauncher>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns((string url, string _, string _, Func<Task>? _, string? _, string? _, string? _,
                IReadOnlyDictionary<string, string>? _) =>
            {
                lock (_opened)
                {
                    _opened.Add(url);
                    return _opened.Count == 1 ? _session.Task : _close.Task;
                }
            });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        _ = sut.ProgressUpdated.Subscribe(new Statuses(status => _parked |= status == Parked));
        var game = _fixture.Build<Game>().With(g => g.IsFinished, false).With(g => g.Start, DateTime.UtcNow.AddHours(-1)).Create();
        return sut.StartAsync(game, player.Object);
    }

    private async IAsyncEnumerable<EnrichedStream> Answers(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var row in _found.Reader.ReadAllAsync(cancellationToken))
        {
            yield return row;
            Interlocked.Increment(ref _taken);
        }
    }

    /// <summary>The search has finished with the row when this returns.</summary>
    private async Task Found(EnrichedStream row)
    {
        var before = Volatile.Read(ref _taken);
        await _found.Writer.WriteAsync(row);
        await Until(() => Volatile.Read(ref _taken) > before);
    }

    private async Task Close(Task search)
    {
        _found.Writer.Complete();
        _close.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        await search.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private string[] Opened()
    {
        lock (_opened)
            return [.. _opened];
    }

    private EnrichedStream Add(EnrichedStream row)
    {
        _pool.AddHealthyStream(row);
        return row;
    }

    private EnrichedStream Row(string channel, string? feed = null, string? page = null) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, $"https://streams.example.test/{page ?? channel.Replace(' ', '-')}")
            .With(s => s.Channel, channel)
            .With(s => s.PlayerStream, channel)
            .With(s => s.Reputation, StreamReputation.None)
            .With(s => s.StreamStatus, string.Empty)
            .Create())
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .With(e => e.ResolvedM3U8Url, $"https://cdn.example.test/{feed ?? channel}/index.m3u8")
        .With(e => e.UnusedResolvedUrl, true)
        .Without(e => e.RewrittenSegments)
        .Without(e => e.ResolvedUnderVpn)
        .Without(e => e.ResolvedUnderExit)
        .Without(e => e.Health)
        .Create();

    private static async Task Until(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!condition())
        {
            await Task.Delay(10, limit.Token);
        }
    }

    private sealed class Statuses(Action<string?> seen) : IObserver<StreamResolutionProgress>
    {
        public void OnNext(StreamResolutionProgress value) => seen(value.Status);

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }
}
