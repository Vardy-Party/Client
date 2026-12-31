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

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Real resolver, orchestrator and pool: a later ask that answers the same page and chip with a
/// new playlist address does not list that chip a second time (Client#459), and never puts an
/// unattached answer on the channel shown while another picture is up (Client#471).
/// </summary>
public class SameRowTwiceEndToEndTests
{
    private const string FirstPage = "https://pages-one.example.test/match";
    private const string SecondPage = "https://pages-two.example.test/match";
    private const string Chip = "English - Channel North";
    private const string OtherChip = "English - Channel South";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(2, false, "fb")]
    [InlineData(1, true, "fb")]
    [InlineData(1, false, "mp")]
    public async Task ALaterSweepWithNewPlaylistAddresses_NeverListsTheChipTwice(int pageCount, bool failed, string source)
    {
        // Arrange: the pages carry one stream, so the pool lists it once.
        var game = _fixture.Build<Game>()
            .With(g => g.Start, new DateTime(2026, 11, 27, 21, 0, 0, DateTimeKind.Utc))
            .With(g => g.IsFinished, false)
            .Create();
        var candidates = new[] { FirstPage, SecondPage }.Take(pageCount)
            .Select(url => _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, Page(url, source)).Create())
            .ToList();
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(candidates);
        var pool = new StreamSwitchingService();
        _fixture.Inject<IStreamSwitchingService>(pool);
        var freshAddresses = false;
        var asksSinceFresh = 0;
        var play = _fixture.GetMock<ILocalLanPlayService>();
        play.Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        play.SetupGet(x => x.UsesRemoteCompute).Returns(false);
        play.SetupGet(x => x.LastRemoteComputeError).Returns((string?)null);
        play.Setup(x => x.ResolveM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, string? _, string? _, string? _, CancellationToken _) =>
            {
                if (!freshAddresses)
                    return Answer("https://cdn.example.test/north/index.m3u8");
                Interlocked.Increment(ref asksSinceFresh);
                return Answer($"https://cdn.example.test/{new Uri(url).Host}/index.m3u8");
            });
        var healthy = _fixture.Build<StreamHealth>().With(h => h.Status, StreamHealthStatus.Healthy)
            .Without(h => h.MirrorEvidence)
            .Create();
        var checker = _fixture.GetMock<IStreamHealthChecker>();
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<StreamHealthProbe?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        _fixture.Inject<IStreamResolver>(_fixture.Create<StreamResolver>());
        var viewer = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(viewer.Task);
        var sweep = new SemaphoreSlim(0);
        var sweepWaits = 0;
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddMinutes(1);
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = async (_, ct) =>
        {
            Interlocked.Increment(ref sweepWaits);
            await sweep.WaitAsync(ct);
        };
        using var cancel = new CancellationTokenSource();
        var samePages = 0;
        sut.ProgressUpdated.Subscribe(new Watch(progress => samePages = progress.SameStreamPages));
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        var waiting = await UntilAsync(() => Volatile.Read(ref sweepWaits) > 0);
        var before = pool.GetHealthyStreams().Count;

        // Act: the channel may have failed; the sweep asks again and gets new addresses.
        if (failed)
            pool.MarkTriedInCycle(pool.GetCurrentStream(), pool.GetCurrentStream()!.ResolvedM3U8Url, "failed");
        freshAddresses = true;
        var waitsBefore = Volatile.Read(ref sweepWaits);
        var asked = await UntilAsync(() =>
        {
            // Asked is not answered: a failed channel is read only once the new answer has taken it.
            if (Volatile.Read(ref sweepWaits) > waitsBefore && Volatile.Read(ref asksSinceFresh) >= pageCount
                && (!failed || Holds(pool, pool.GetCurrentStream()!, "pages-one")))
                return true;
            if (sweep.CurrentCount == 0)
                sweep.Release();
            return false;
        });
        var after = pool.GetHealthyStreams().Count;
        var current = pool.GetCurrentStream()!;
        var newAddress = current.ResolvedM3U8Url!.Contains("pages-one", StringComparison.Ordinal);
        var skipped = pool.IsSkippedInCycle(current);
        cancel.Cancel();
        viewer.TrySetResult(PlaybackResult.Completed("User closed"));
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(waiting);
        Assert.True(asked);
        Assert.Equal(1, before);
        Assert.Equal(1, after);
        Assert.Equal(pageCount - 1, samePages);
        Assert.Equal(failed, newAddress);
        Assert.False(skipped);
    }

    [Fact]
    public async Task ALaterAnswerForAFailedSwitchTarget_LeavesTheChannelOnThePictureThatIsUp()
    {
        // Arrange: two channels from a real search; the first one's picture is up.
        var game = _fixture.Build<Game>()
            .With(g => g.Start, new DateTime(2026, 11, 27, 21, 0, 0, DateTimeKind.Utc))
            .With(g => g.IsFinished, false)
            .Create();
        var candidates = new[] { Page(FirstPage, "fb"), Page(SecondPage, "fb", OtherChip) }
            .Select(page => _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, page).Create())
            .ToList();
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(candidates);
        var pool = new StreamSwitchingService();
        _fixture.Inject<IStreamSwitchingService>(pool);
        var freshAddresses = false;
        var asksSinceFresh = 0;
        var play = _fixture.GetMock<ILocalLanPlayService>();
        play.Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        play.SetupGet(x => x.UsesRemoteCompute).Returns(false);
        play.SetupGet(x => x.LastRemoteComputeError).Returns((string?)null);
        play.Setup(x => x.ResolveM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, string? _, string? _, string? _, CancellationToken _) =>
            {
                if (!freshAddresses)
                    return Answer($"https://cdn.example.test/{new Uri(url).Host}/index.m3u8");
                Interlocked.Increment(ref asksSinceFresh);
                return Answer($"https://cdn.example.test/{new Uri(url).Host}-later/index.m3u8");
            });
        var healthy = _fixture.Build<StreamHealth>().With(h => h.Status, StreamHealthStatus.Healthy)
            .Without(h => h.MirrorEvidence)
            .Create();
        var checker = _fixture.GetMock<IStreamHealthChecker>();
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<StreamHealthProbe?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        _fixture.Inject<IStreamResolver>(_fixture.Create<StreamResolver>());
        var viewer = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(viewer.Task);
        // Every address here comes from the pages' answers: the player's look-ahead for the next
        // channel, asked in the background, gets none (an unset mock would invent one).
        _fixture.GetMock<IApiService>()
            .Setup(a => a.ResolveM3U8ForPlaybackAsync(It.IsAny<StreamModel>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        var sweep = new SemaphoreSlim(0);
        var sweepWaits = 0;
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddMinutes(1);
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = async (_, ct) =>
        {
            Interlocked.Increment(ref sweepWaits);
            await sweep.WaitAsync(ct);
        };
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        var waiting = await UntilAsync(() =>
            Volatile.Read(ref sweepWaits) > 0 && pool.GetHealthyStreams().Count == 2);
        var onScreen = pool.GetCurrentStream()!;
        var other = pool.GetHealthyStreams()[1];
        var address = onScreen.ResolvedM3U8Url!;
        var attaches = new List<string>();
        var session = new PlaybackSessionController();
        var actions = new PlaybackPoolCommandActions(
            session,
            pool,
            (row, _) => Task.FromResult(ReferenceEquals(row, onScreen) ? "https://cdn.example.test/again/index.m3u8" : null),
            (url, _, _) => attaches.Add(url),
            _ => { });
        session.BeginAttach(address, usedCachedUrl: false);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        pool.ConfirmPlaying(onScreen);

        // Act: its feed fails and its address is dropped, the switch to the other channel finds
        // nothing, then the sweep answers both pages at new addresses.
        pool.MarkTriedInCycle(onScreen, address, "failed");
        actions.ClearCurrentResolvedUrl();
        other.ResolvedM3U8Url = null;
        other.RequestHeaders = new Dictionary<string, string> { ["Cookie"] = "fb=1" };
        onScreen.RequestHeaders = new Dictionary<string, string> { ["Cookie"] = "fb=1" };
        // As a host does: attach on each index change, unless the change is suppressed.
        var armed = false;
        var suppressed = false;
        using var host = pool.CurrentStreamIndexChanged.Subscribe(new Indexes(() =>
        {
            if (!armed || suppressed)
                return;
            _ = actions.SwitchToCurrentAsync(force: false, showStatus: null, action =>
            {
                suppressed = true;
                try { action(); }
                finally { suppressed = false; }
            });
        }));
        armed = true;
        pool.SwitchToStream(1);
        armed = false;
        freshAddresses = true;
        var waitsBefore = Volatile.Read(ref sweepWaits);
        var asked = await UntilAsync(() =>
        {
            // Asked is not answered: read only once both new addresses are in the pool, the one
            // for the channel on screen as its spare.
            if (Volatile.Read(ref sweepWaits) > waitsBefore && Volatile.Read(ref asksSinceFresh) >= 2
                && pool.GetHealthyStreams()[1].ResolvedM3U8Url?.Contains("-later", StringComparison.Ordinal) == true
                && Holds(pool, onScreen, "-later"))
                return true;
            if (sweep.CurrentCount == 0)
                sweep.Release();
            return false;
        });
        var current = pool.GetCurrentStream();
        var second = pool.GetHealthyStreams()[1];
        cancel.Cancel();
        viewer.TrySetResult(PlaybackResult.Completed("User closed"));
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(waiting);
        Assert.True(asked);
        Assert.Contains("-later", second.ResolvedM3U8Url, StringComparison.Ordinal);
        Assert.Same(onScreen, current);
        Assert.Empty(attaches);
    }

    /// <summary>The channel, or a spare merged into it, has an address containing <paramref name="part"/>.</summary>
    private static bool Holds(StreamSwitchingService pool, EnrichedStream channel, string part) =>
        pool.GetMergedFallbacks(channel).Prepend(channel)
            .Any(row => row.ResolvedM3U8Url?.Contains(part, StringComparison.Ordinal) == true);

    private sealed class Indexes(Action changed) : IObserver<int>
    {
        public void OnNext(int value) => changed();

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }

    private sealed class Watch(Action<StreamResolutionProgress> next) : IObserver<StreamResolutionProgress>
    {
        public void OnNext(StreamResolutionProgress value) => next(value);

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }

    private M3U8Response Answer(string url) => _fixture.Build<M3U8Response>()
        .With(r => r.Url, url)
        .With(r => r.SelectedStream, (string?)null)
        .With(r => r.Streams, (List<string>?)null)
        .With(r => r.RequestHeaders, (Dictionary<string, string>?)null)
        .With(r => r.RewrittenSegments, (List<string>?)null)
        .Create();

    private StreamModel Page(string url, string source, string chip = Chip) => _fixture.Build<StreamModel>()
        .With(s => s.Url, url)
        .With(s => s.Channel, chip)
        .With(s => s.Source, source)
        .With(s => s.ResolutionStrategy, source == "mp" ? "v2" : "v1")
        .With(s => s.PlayerStream, string.Empty)
        .With(s => s.PlayerStreams, [])
        .With(s => s.StreamStatus, string.Empty)
        .Create();

    private static async Task<bool> UntilAsync(Func<bool> condition)
    {
        for (var step = 0; step < 500 && !condition(); step++)
            await Task.Delay(20);
        return condition();
    }
}
