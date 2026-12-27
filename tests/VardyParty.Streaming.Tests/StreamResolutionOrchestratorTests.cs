using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Kernel;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;

namespace VardyParty.Streaming.Tests;

public class StreamResolutionOrchestratorTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    public StreamResolutionOrchestratorTests()
    {
        _fixture.GetMock<ILocalLanPlayService>()
            .Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _fixture.GetMock<ILocalLanPlayService>()
            .SetupGet(x => x.UsesRemoteCompute)
            .Returns(false);
        _fixture.GetMock<ILocalLanPlayService>()
            .SetupGet(x => x.LastRemoteComputeError)
            .Returns((string?)null);
    }

    [Fact]
    public async Task StartAsync_LocalServiceUnavailable_AbortsFastWithLocalServiceUnavailable()
    {
        // Arrange
        var game = _fixture.Create<Game>();
        var launcher = _fixture.GetMock<IPlaybackLauncher>();
        _fixture.GetMock<ILocalLanPlayService>()
            .Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        var outcome = await sut.StartAsync(game, launcher.Object);

        // Assert
        Assert.True(outcome.LocalServiceUnavailable);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Verify(c => c.InitializeAsync(It.IsAny<Game>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task StartAsync_CachedM3U8Fails_RetriesWithFreshUrl()
    {
        // Arrange
        const string cachedUrl = "https://cdn.example.com/live/cached.m3u8?token=old";
        const string freshUrl = "https://cdn.example.com/live/fresh.m3u8?token=new";
        const string pageUrl = "https://streams.example.com/match.html";

        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCHome, string.Empty)
            .With(g => g.BBCAway, string.Empty)
            .With(g => g.BBCLeague, string.Empty)
            .Create();

        var stream = _fixture.Build<StreamModel>()
            .With(s => s.Url, pageUrl)
            .With(s => s.Channel, "Channel North")
            .Create();

        var enriched = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, stream)
            .With(e => e.ResolvedM3U8Url, cachedUrl)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, pageUrl)
            .Without(e => e.RequestHeaders)
            .Without(e => e.RewrittenSegments)
            .Create();

        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);

        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, stream).Create()
            });

        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns(() => Yield(enriched));

        var freshResponse = _fixture.Build<M3U8Response>()
            .With(r => r.Url, freshUrl)
            .With(r => r.RequestHeaders, (Dictionary<string, string>?)null)
            .With(r => r.RewrittenSegments, (List<string>?)null)
            .Create();
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(
                stream.Url,
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(freshResponse);

        var player = _fixture.GetMock<INativeVideoPlayerService>();
        player.SetupSequence(p => p.PlayVideoAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .ReturnsAsync(PlaybackResult.Completed("CDN token expired", recoverable: true))
            .ReturnsAsync(PlaybackResult.SuccessResult("Playing"));

        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        var outcome = await sut.StartAsync(game, player.Object);

        // Assert
        Assert.True(outcome.PlaybackResult?.Success);
        player.Verify(p => p.PlayVideoAsync(
            cachedUrl,
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<Func<Task>?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<IReadOnlyDictionary<string, string>?>()), Times.Once);
        player.Verify(p => p.PlayVideoAsync(
            freshUrl,
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<Func<Task>?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<IReadOnlyDictionary<string, string>?>()), Times.Once);
    }

    [Fact]
    public async Task StartAsync_NoCandidates_SetsNoWorkingStreamsAndDoesNotPlay()
    {
        // Arrange
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCHome, string.Empty)
            .With(g => g.BBCAway, string.Empty)
            .With(g => g.BBCLeague, string.Empty)
            .Create();

        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);

        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>());

        var player = _fixture.GetMock<INativeVideoPlayerService>();
        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        var outcome = await sut.StartAsync(game, player.Object);

        // Assert
        Assert.True(outcome.NoWorkingStreams);
        player.Verify(
            p => p.PlayVideoAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()),
            Times.Never);
    }

    [Fact]
    public async Task StartAsync_WhenPlaybackReportsUserClosed_SetsUserClosed()
    {
        // Arrange
        const string m3u8Url = "https://cdn.example.com/live/north.m3u8";
        const string pageUrl = "https://streams.example.com/match.html";

        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCHome, string.Empty)
            .With(g => g.BBCAway, string.Empty)
            .With(g => g.BBCLeague, string.Empty)
            .Create();

        var stream = _fixture.Build<StreamModel>()
            .With(s => s.Url, pageUrl)
            .With(s => s.Channel, "Channel North")
            .Create();

        var enriched = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, stream)
            .With(e => e.ResolvedM3U8Url, m3u8Url)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, pageUrl)
            .Create();

        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);

        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, stream).Create()
            });

        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns(() => Yield(enriched));

        var player = _fixture.GetMock<INativeVideoPlayerService>();
        player.Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .ReturnsAsync(PlaybackResult.Completed("User closed"));

        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        var outcome = await sut.StartAsync(game, player.Object);

        // Assert
        Assert.True(outcome.UserClosed);
        Assert.False(outcome.PlaybackResult?.Success);
    }

    [Fact]
    public async Task StartAsync_OverlappingCall_RefusesWithStartRefused()
    {
        // Arrange
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCHome, string.Empty)
            .With(g => g.BBCAway, string.Empty)
            .With(g => g.BBCLeague, string.Empty)
            .Create();

        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);

        var initEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(async (Game _, CancellationToken ct) =>
            {
                initEntered.TrySetResult();
                await releaseInit.Task.WaitAsync(ct);
            });
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>());

        var player = _fixture.GetMock<INativeVideoPlayerService>();
        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        var first = sut.StartAsync(game, player.Object);
        await initEntered.Task;
        var overlapping = await sut.StartAsync(game, player.Object);
        releaseInit.TrySetResult();
        var firstOutcome = await first;

        // Assert: the refused call must say so — a silent empty outcome left
        // hosts with a latched selection and no banner (WSL field dead-end).
        Assert.True(overlapping.StartRefused);
        Assert.False(overlapping.NoWorkingStreams);
        Assert.Null(overlapping.PlaybackResult);
        Assert.True(firstOutcome.NoWorkingStreams);
        Assert.False(firstOutcome.StartRefused);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Verify(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StartAsync_CancelledDuringResolve_ReleasesStartGateForNextStart()
    {
        // Arrange — Cancel while resolve is blocked must free the start-gate so
        // the next pick is not StartRefused.
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCHome, string.Empty)
            .With(g => g.BBCAway, string.Empty)
            .With(g => g.BBCLeague, string.Empty)
            .Create();

        var stream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/match.html")
            .With(s => s.Channel, "Channel North")
            .Create();

        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);

        var resolveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, stream).Create()
            });

        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> _, int _, CancellationToken ct, Action<int>? _) =>
                BlockedYield(resolveEntered, ct));

        using var cts = new CancellationTokenSource();
        var player = _fixture.GetMock<INativeVideoPlayerService>();
        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        var first = sut.StartAsync(game, player.Object, cts.Token);
        await resolveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>());
        var second = await sut.StartAsync(game, player.Object);

        Assert.False(second.StartRefused);
        Assert.True(second.NoWorkingStreams);
    }

    [Fact]
    public async Task StartAsync_CancelledPredecessorStillUnwinding_WaitsInsteadOfStartRefused()
    {
        // The previous session's token is cancelled, but it keeps the gate while
        // the abort unwinds (longer than the 2s overlap refusal). The replacement
        // start must wait on its own token and run, not return StartRefused.
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCHome, string.Empty)
            .With(g => g.BBCAway, string.Empty)
            .With(g => g.BBCLeague, string.Empty)
            .Create();

        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unwindStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(async (Game _, CancellationToken ct) =>
            {
                if (Interlocked.Increment(ref calls) > 1)
                    return;

                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    unwindStarted.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(3));
                    throw;
                }
            });
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>());

        using var cts = new CancellationTokenSource();
        var player = _fixture.GetMock<INativeVideoPlayerService>();
        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        var first = sut.StartAsync(game, player.Object, cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await unwindStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = sut.StartAsync(game, player.Object);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var secondOutcome = await second.WaitAsync(TimeSpan.FromSeconds(8));

        Assert.False(secondOutcome.StartRefused);
        Assert.True(secondOutcome.NoWorkingStreams);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Verify(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task StartAsync_V2ChipSiblings_JoinPoolBeforeRemainingCatalogFinishes()
    {
        // Arrange — seed MP plays; sibling chips must reach the healthy pool while
        // a later catalog row is still unresolved (not wait for full catalog).
        const string seedUrl = "https://cdn.example.com/live/chip-a.m3u8";
        const string siblingUrl = "https://cdn.example.com/live/chip-b.m3u8";
        const string laterUrl = "https://cdn.example.com/live/later.m3u8";
        const string pageUrl = "https://streams.example.com/mp-match.html";

        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCHome, string.Empty)
            .With(g => g.BBCAway, string.Empty)
            .With(g => g.BBCLeague, string.Empty)
            .Create();

        var seedStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, pageUrl)
            .With(s => s.Channel, "Chip A")
            .With(s => s.PlayerStream, "Chip A")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.Source, "mp")
            .Create();
        var laterStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, pageUrl + "#later")
            .With(s => s.Channel, "Channel South")
            .Create();
        var siblingStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, pageUrl)
            .With(s => s.Channel, "Chip B")
            .With(s => s.PlayerStream, "Chip B")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.Source, "mp")
            .Create();

        var seed = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, seedStream)
            .With(e => e.ResolvedM3U8Url, seedUrl)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, pageUrl)
            .Create();
        var sibling = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, siblingStream)
            .With(e => e.ResolvedM3U8Url, siblingUrl)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, pageUrl)
            .Create();
        var later = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, laterStream)
            .With(e => e.ResolvedM3U8Url, laterUrl)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, pageUrl)
            .Create();

        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);

        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, seedStream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, laterStream).Create()
            });

        var siblingsYielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLater = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns(() => YieldSeedSiblingThenLater(seed, sibling, later, siblingsYielded, releaseLater.Task));

        var playbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = _fixture.GetMock<INativeVideoPlayerService>();
        player.Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(() =>
            {
                playbackStarted.TrySetResult();
                return playbackGate.Task;
            });

        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        var startTask = sut.StartAsync(game, player.Object);

        // Act
        await playbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await siblingsYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var poolCountBeforeLaterCatalog = 0;
        for (var i = 0; i < 50 && poolCountBeforeLaterCatalog < 2; i++)
        {
            poolCountBeforeLaterCatalog = switching.GetHealthyStreams().Count;
            if (poolCountBeforeLaterCatalog < 2)
                await Task.Delay(20);
        }

        releaseLater.TrySetResult();
        playbackGate.SetResult(PlaybackResult.SuccessResult("Playing"));
        var outcome = await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(2, poolCountBeforeLaterCatalog);
        Assert.True(outcome.PlaybackResult?.Success);
        player.Verify(
            p => p.PlayVideoAsync(
                seedUrl,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()),
            Times.Once);
    }

    [Fact]
    public async Task StartAsync_FirstHealthyInvokesPlayer_LaterHealthyJoinPoolOnly()
    {
        // Arrange
        const string firstUrl = "https://cdn.example.com/live/north.m3u8";
        const string secondUrl = "https://cdn.example.com/live/south.m3u8";
        const string pageUrl = "https://streams.example.com/match.html";

        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCHome, string.Empty)
            .With(g => g.BBCAway, string.Empty)
            .With(g => g.BBCLeague, string.Empty)
            .Create();

        var firstStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, pageUrl + "#north")
            .With(s => s.Channel, "Channel North")
            .Create();
        var secondStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, pageUrl + "#south")
            .With(s => s.Channel, "Channel South")
            .Create();

        var first = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, firstStream)
            .With(e => e.ResolvedM3U8Url, firstUrl)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, pageUrl)
            .Create();
        var second = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, secondStream)
            .With(e => e.ResolvedM3U8Url, secondUrl)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, pageUrl)
            .Create();

        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);

        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, firstStream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, secondStream).Create()
            });

        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns(() => Yield(first, second));

        var playbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = _fixture.GetMock<INativeVideoPlayerService>();
        player.Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(() =>
            {
                playbackStarted.TrySetResult();
                return playbackGate.Task;
            });

        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        var startTask = sut.StartAsync(game, player.Object);

        // Act
        await playbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var poolCountBeforePlaybackEnds = 0;
        for (var i = 0; i < 50 && poolCountBeforePlaybackEnds < 2; i++)
        {
            poolCountBeforePlaybackEnds = switching.GetHealthyStreams().Count;
            if (poolCountBeforePlaybackEnds < 2)
                await Task.Delay(20);
        }

        playbackGate.SetResult(PlaybackResult.SuccessResult("Playing"));
        var outcome = await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(2, poolCountBeforePlaybackEnds);
        Assert.True(outcome.PlaybackResult?.Success);
        player.Verify(
            p => p.PlayVideoAsync(
                firstUrl,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()),
            Times.Once);
        player.Verify(
            p => p.PlayVideoAsync(
                secondUrl,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()),
            Times.Never);
    }

    [Fact]
    public async Task StartAsync_SlowV2AtIndexZero_DoesNotHoldHealthyFbFirstPlay()
    {
        // Arrange - no recs: MP is tried first, but /mp is slow; a healthy FB
        // at index 1 must open without waiting, and the MP joins the pool after.
        const string fbUrl = "https://cdn.example.com/live/south.m3u8";
        const string mpUrl = "https://cdn.example.com/live/chip-a.m3u8";
        const string fbPage = "https://streams.example.com/match.html#south";
        const string mpPage = "https://streams.example.com/mp-match.html";

        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCHome, string.Empty)
            .With(g => g.BBCAway, string.Empty)
            .With(g => g.BBCLeague, string.Empty)
            .Create();

        var mpStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, mpPage)
            .With(s => s.Channel, "Chip A")
            .With(s => s.PlayerStream, "Chip A")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.Source, "mp")
            .Create();
        var fbStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, fbPage)
            .With(s => s.Channel, "Channel South")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.Source, "fb")
            .Create();

        var fb = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, fbStream)
            .With(e => e.ResolvedM3U8Url, fbUrl)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, fbPage)
            .Create();
        var mp = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, mpStream)
            .With(e => e.ResolvedM3U8Url, mpUrl)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, mpPage)
            .Create();

        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);

        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, mpStream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, fbStream).Create()
            });

        var fbYielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> _, int _, CancellationToken ct, Action<int>? _) =>
                YieldThenWait(fb, mp, fbYielded, releaseMp.Task, ct));

        var playbackStarted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = _fixture.GetMock<INativeVideoPlayerService>();
        player.Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns((string url, string _, string _, Func<Task>? _, string? _, string? _, string? _,
                IReadOnlyDictionary<string, string>? _) =>
            {
                playbackStarted.TrySetResult(url);
                return playbackGate.Task;
            });

        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        var startTask = sut.StartAsync(game, player.Object);

        // Act - /mp is still in flight (releaseMp not set) when first play opens
        var firstPlayedUrl = await playbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseMp.TrySetResult();
        var poolCount = 0;
        for (var i = 0; i < 50 && poolCount < 2; i++)
        {
            poolCount = switching.GetHealthyStreams().Count;
            if (poolCount < 2)
                await Task.Delay(20);
        }

        var pool = switching.GetHealthyStreams().Select(e => e.ResolvedM3U8Url).ToList();
        playbackGate.SetResult(PlaybackResult.SuccessResult("Playing"));
        var outcome = await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert - FB opened first; MP appended after it (stable channel numbers)
        Assert.Equal(fbUrl, firstPlayedUrl);
        Assert.Equal([fbUrl, mpUrl], pool);
        Assert.True(outcome.PlaybackResult?.Success);
        player.Verify(
            p => p.PlayVideoAsync(
                mpUrl,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()),
            Times.Never);
    }

    [Fact]
    public async Task StartAsync_FasterLaterCandidate_PlaysFirst_FirstComeFirstServed()
    {
        // Arrange - rule 9 (Jon, 13 Nov 2026: "first come first served on playable
        // streams"): the later catalog row turns healthy first, so it plays first and
        // the earlier row never opens.
        const string earlierUrl = "https://cdn.example.com/live/north.m3u8";
        const string laterUrl = "https://cdn.example.com/live/south.m3u8";
        const string pageUrl = "https://streams.example.com/match.html";

        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCHome, string.Empty)
            .With(g => g.BBCAway, string.Empty)
            .With(g => g.BBCLeague, string.Empty)
            .Create();

        var earlierStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, pageUrl + "#north")
            .With(s => s.Channel, "Channel North")
            .Create();
        var laterStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, pageUrl + "#south")
            .With(s => s.Channel, "Channel South")
            .Create();

        var earlier = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, earlierStream)
            .With(e => e.ResolvedM3U8Url, earlierUrl)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, pageUrl)
            .Create();
        var later = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, laterStream)
            .With(e => e.ResolvedM3U8Url, laterUrl)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, pageUrl)
            .Create();

        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);

        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, earlierStream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, laterStream).Create()
            });

        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns(() => Yield(later, earlier));

        var player = _fixture.GetMock<INativeVideoPlayerService>();
        player.Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .ReturnsAsync(PlaybackResult.SuccessResult("Playing"));

        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        var outcome = await sut.StartAsync(game, player.Object);

        // Assert
        Assert.True(outcome.PlaybackResult?.Success);
        Assert.Equal(laterUrl, switching.GetCurrentStream()?.ResolvedM3U8Url);
        player.Verify(
            p => p.PlayVideoAsync(
                laterUrl,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()),
            Times.Once);
        player.Verify(
            p => p.PlayVideoAsync(
                earlierUrl,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()),
            Times.Never);
    }

    [Fact]
    public async Task StartAsync_RelayedResolve_HoldsKeepAliveAcrossCandidates()
    {
        // Arrange
        var game = RemoteGame();
        var first = FailedStream("https://streams.example.com/match.html#north", "Channel North");
        var second = FailedStream("https://streams.example.com/match.html#south", "Channel South");
        var events = new List<string>();
        using var stopExtraSweep = new CancellationTokenSource();
        _fixture.Inject<IStreamSwitchingService>(new StreamSwitchingService());
        var keepAlive = _fixture.GetMock<IRemoteComputeKeepAlive>();
        keepAlive.Setup(k => k.Start()).Callback(() => events.Add("start"));
        keepAlive.Setup(k => k.Stop()).Callback(() => events.Add("stop"));
        _fixture.GetMock<ILocalLanPlayService>()
            .SetupGet(x => x.UsesRemoteCompute)
            .Returns(true);
        _fixture.GetMock<ILocalLanPlayService>()
            .SetupGet(x => x.LastRemoteComputeError)
            .Returns((string?)null);
        _fixture.GetMock<ILocalLanPlayService>()
            .Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, first.Stream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, second.Stream).Create()
            });
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns(() =>
            {
                events.Add("resolve");
                // The first pass found nothing playable, so the session keeps asking
                // the local service. Stop that extra sweep so this test can return.
                if (events.Count(item => item == "resolve") >= 2)
                    stopExtraSweep.Cancel();
                return Yield(first, second);
            });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.LiveRefreshDelayAsync = (_, _) => Task.CompletedTask;

        // Act
        var outcome = await sut.StartAsync(game, _fixture.GetMock<IPlaybackLauncher>().Object, stopExtraSweep.Token);

        // Assert — keep-alive wraps every resolve, including the extra sweep, and stops once.
        Assert.Equal("start", events[0]);
        Assert.Equal("stop", events[^1]);
        Assert.Contains("resolve", events);
        Assert.All(events[1..^1], item => Assert.Equal("resolve", item));
        keepAlive.Verify(k => k.Start(), Times.Once);
        keepAlive.Verify(k => k.Stop(), Times.Once);
        Assert.False(outcome.LocalServiceUnavailable);
        Assert.True(outcome.NoWorkingStreams);
    }

    [Fact]
    public async Task StartAsync_WhenLanIsUp_DoesNotStartRelayKeepAlive()
    {
        // Arrange
        var game = RemoteGame();
        var stream = FailedStream("https://streams.example.com/match.html", "Channel North");
        using var stopExtraSweep = new CancellationTokenSource();
        _fixture.Inject<IStreamSwitchingService>(new StreamSwitchingService());
        var resolves = 0;
        var keepAlive = _fixture.GetMock<IRemoteComputeKeepAlive>();
        _fixture.GetMock<ILocalLanPlayService>()
            .SetupGet(x => x.UsesRemoteCompute)
            .Returns(true);
        _fixture.GetMock<ILocalLanPlayService>()
            .Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, stream.Stream).Create()
            });
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns(() =>
            {
                if (++resolves >= 2)
                    stopExtraSweep.Cancel();
                return Yield(stream);
            });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.LiveRefreshDelayAsync = (_, _) => Task.CompletedTask;

        // Act
        await sut.StartAsync(game, _fixture.GetMock<IPlaybackLauncher>().Object, stopExtraSweep.Token);

        // Assert
        keepAlive.Verify(k => k.Start(), Times.Never);
        keepAlive.Verify(k => k.Stop(), Times.Never);
    }

    [Fact]
    public async Task StartAsync_WhenPairedAndTheComputerIsBusy_DoesNotPutTheLanBannerBack()
    {
        var game = RemoteGame();
        var stream = FailedStream("https://streams.example.test/match.html", "Channel North");
        const string fault = "Local service failed: This computer is still finding a stream. Tap the game again to start a new search. Correlation id: abc";
        var statuses = new List<string>();
        using var stopExtraSweep = new CancellationTokenSource();
        _fixture.Inject<IStreamSwitchingService>(new StreamSwitchingService());
        var resolves = 0;
        _fixture.GetMock<ILocalLanPlayService>()
            .SetupGet(x => x.UsesRemoteCompute)
            .Returns(true);
        _fixture.GetMock<ILocalLanPlayService>()
            .SetupGet(x => x.LastRemoteComputeError)
            .Returns(fault);
        _fixture.GetMock<ILocalLanPlayService>()
            .Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, stream.Stream).Create()
            });
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns(() =>
            {
                if (++resolves >= 2)
                    stopExtraSweep.Cancel();
                return Yield(stream);
            });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.LiveRefreshDelayAsync = (_, _) => Task.CompletedTask;
        sut.ProgressUpdated.Subscribe(new StatusCapture(statuses));

        var outcome = await sut.StartAsync(game, _fixture.GetMock<IPlaybackLauncher>().Object, stopExtraSweep.Token);

        Assert.Contains(StreamResolutionOrchestrator.PairedFindingStatus, statuses);
        Assert.False(outcome.LocalServiceUnavailable);
        Assert.False(outcome.NoWorkingStreams);
        Assert.Equal(fault, outcome.RemoteComputeError);
    }

    [Theory]
    [InlineData(StreamResolutionStatus.Failed, true, "No working streams found - still checking")]
    // Unanswered rows behind a service that answers are pages with no stream yet.
    [InlineData(StreamResolutionStatus.Deferred, true, "No working streams found - still checking")]
    [InlineData(StreamResolutionStatus.Deferred, false, "Local service unavailable")]
    public async Task NoPageHasAStream_SaysSoWhileItKeepsChecking(
        StreamResolutionStatus verdict, bool serviceAnswers, string expected)
    {
        // Arrange: an open game whose only page never has a stream, so the asks never stop.
        var (game, north) = BuildGameAndHealthyStream();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 21, 0, 0, DateTimeKind.Utc);
        ArrangeCommon(game, north.Stream);
        _fixture.Inject<IStreamSwitchingService>(new StreamSwitchingService());
        var available = true;
        _fixture.GetMock<ILocalLanPlayService>()
            .Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => available);
        var dead = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, north.Stream)
            .With(e => e.Status, verdict)
            .With(e => e.DeferReason, StreamDeferReason.LocalService)
            .Without(e => e.ResolvedM3U8Url)
            .Create();
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns(() =>
            {
                available = serviceAnswers;
                return Yield(dead);
            });
        var statuses = new List<string>();
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddMinutes(1);
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        using var subscription = sut.ProgressUpdated.Subscribe(new StatusCapture(statuses));
        using var cancel = new CancellationTokenSource();

        // Act
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        var said = await AsyncWait.UntilAsync(() => statuses.Contains(expected));
        var stillGoing = !run.IsCompleted;
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(said, string.Join(" | ", statuses));
        Assert.True(stillGoing);
    }

    [Fact]
    public async Task APageThatGetsAStreamLater_PlaysAfterNothingWasFound()
    {
        // Arrange: the real resolver; the page has no playlist until the second ask.
        var (game, north) = BuildGameAndHealthyStream();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 21, 0, 0, DateTimeKind.Utc);
        north.Stream.Source = "fb";
        north.Stream.ResolutionStrategy = "v1";
        north.Stream.PlayerStream = string.Empty;
        north.Stream.PlayerStreams = [];
        north.Stream.StreamStatus = string.Empty;
        ArrangeCommon(game, north.Stream);
        _fixture.Inject<IStreamSwitchingService>(new StreamSwitchingService());
        var online = false;
        var play = _fixture.GetMock<ILocalLanPlayService>();
        var answer = _fixture.Build<M3U8Response>()
            .With(r => r.Url, "https://cdn.example.test/live/north.m3u8")
            .With(r => r.RequestHeaders, (Dictionary<string, string>?)null)
            .With(r => r.RewrittenSegments, (List<string>?)null)
            .Create();
        play.Setup(x => x.ResolveM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => online ? answer : null);
        var healthy = _fixture.Build<StreamHealth>().With(h => h.Status, StreamHealthStatus.Healthy).Create();
        var checker = _fixture.GetMock<IStreamHealthChecker>();
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<StreamHealthProbe?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        _fixture.Inject<VardyParty.LocalService.Abstractions.IDiscoveredChipNormalizer>(
            new VardyParty.LocalService.V2.V2PlaybackTransportPlugin());
        _fixture.Inject<IStreamResolver>(_fixture.Create<StreamResolver>());
        var viewer = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangePlayer(viewer.Task);
        var nextAsk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var statuses = new List<string>();
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddMinutes(1);
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = (_, ct) => nextAsk.Task.WaitAsync(ct);
        using var subscription = sut.ProgressUpdated.Subscribe(new StatusCapture(statuses));
        using var cancel = new CancellationTokenSource();

        // Act
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        var said = await AsyncWait.UntilAsync(() => statuses.Contains(StreamResolutionOrchestrator.NothingYetStatus));
        online = true;
        nextAsk.SetResult();
        var found = await AsyncWait.UntilAsync(() =>
            statuses.Count > 0 && statuses[^1] != StreamResolutionOrchestrator.NothingYetStatus);
        cancel.Cancel();
        viewer.TrySetResult(PlaybackResult.Completed("User closed"));
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(said, string.Join(" | ", statuses));
        Assert.True(found, string.Join(" | ", statuses));
    }

    [Fact]
    public async Task Sweep_PreviouslyHealthyStreamThatFails_IsSkippedWhenSwitching()
    {
        // Arrange — two playable streams, then a later sweep finds the one on screen is no longer healthy.
        var (game, north) = BuildGameAndHealthyStream();
        north.Stream.Source = "fb";
        north.Stream.ResolutionStrategy = "v1";
        north.Stream.PlayerStream = string.Empty;
        north.Stream.StreamStatus = string.Empty;
        north.Stream.Url = "https://streams.example.com/north.html";
        north.Stream.Channel = "Channel North";
        var southStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.com/south.html")
            .With(s => s.Channel, "Channel South")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .Create();
        var south = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, southStream)
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.com/live/south.m3u8")
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, southStream.Url)
            .Create();
        var northFailed = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, _fixture.Build<StreamModel>()
                .With(s => s.Url, north.Stream.Url)
                .With(s => s.Channel, "Channel North")
                .With(s => s.Source, "fb")
                .With(s => s.ResolutionStrategy, "v1")
                .With(s => s.PlayerStream, string.Empty)
                .With(s => s.StreamStatus, string.Empty)
                .Create())
            .With(e => e.Status, StreamResolutionStatus.Failed)
            .With(e => e.Referer, north.Stream.Url)
            .Create();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 21, 0, 0, DateTimeKind.Utc);

        ArrangeCommon(game, north.Stream);
        var switching = new StreamSwitchingService();
        _fixture.Inject<IStreamSwitchingService>(switching);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, north.Stream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, south.Stream).Create()
            });
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken _, Action<int>? _) =>
                rows.Count != 1
                    ? YieldRelease(north, south)
                    : rows[0].Url.Contains("south", StringComparison.OrdinalIgnoreCase)
                        ? YieldRelease(south)
                        : YieldRelease(northFailed));
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangePlayer(playbackGate.Task);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddMilliseconds(-5);
        sut.LiveRefreshDelayAsync = (_, ct) => Task.Delay(1, ct);

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        try
        {
            var skipped = await AsyncWait.UntilAsync(() =>
            {
                var pool = switching.GetHealthyStreams();
                var playing = pool.FirstOrDefault(row => row.Stream?.Url?.Contains("north", StringComparison.OrdinalIgnoreCase) == true);
                return playing != null && switching.IsSkippedInCycle(playing);
            });

            // Assert — still showing North, and the next switch goes to South and does not come back.
            Assert.True(skipped, "the later sweep did not take the failed stream out of the switch order");
            var poolNow = switching.GetHealthyStreams();
            var northRow = poolNow.Single(row => row.Stream!.Url.Contains("north", StringComparison.OrdinalIgnoreCase));
            var southRow = poolNow.Single(row => row.Stream!.Url.Contains("south", StringComparison.OrdinalIgnoreCase));
            Assert.False(switching.IsSkippedInCycle(southRow));
            Assert.Same(northRow, switching.GetCurrentStream());
            Assert.True(switching.SwitchToNextStream());
            Assert.Same(southRow, switching.GetCurrentStream());
            Assert.False(switching.SwitchToNextStream());
        }
        finally
        {
            playbackGate.TrySetResult(PlaybackResult.SuccessResult("done"));
        }

        await startTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Sweep_FailedRowDropsThePlayableCount_NextPassIsNotTheFiveMinuteRest()
    {
        // Arrange — two healthy rows. The sweep then fails the one on screen, so only one is switchable.
        var (game, north) = BuildGameAndHealthyStream();
        north.Stream.Source = "fb";
        north.Stream.ResolutionStrategy = "v1";
        north.Stream.PlayerStream = string.Empty;
        north.Stream.StreamStatus = string.Empty;
        north.Stream.Url = "https://streams.example.com/north.html";
        north.Stream.Channel = "Channel North";
        var southStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.com/south.html")
            .With(s => s.Channel, "Channel South")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .Create();
        var south = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, southStream)
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.com/live/south.m3u8")
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, southStream.Url)
            .Create();
        var northFailed = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, _fixture.Build<StreamModel>()
                .With(s => s.Url, north.Stream.Url)
                .With(s => s.Channel, "Channel North")
                .With(s => s.Source, "fb")
                .With(s => s.ResolutionStrategy, "v1")
                .With(s => s.PlayerStream, string.Empty)
                .With(s => s.StreamStatus, string.Empty)
                .Create())
            .With(e => e.Status, StreamResolutionStatus.Failed)
            .With(e => e.Referer, north.Stream.Url)
            .Create();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 18, 0, 0, DateTimeKind.Utc);
        ArrangeCommon(game, north.Stream);
        var switching = new StreamSwitchingService();
        _fixture.Inject<IStreamSwitchingService>(switching);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, north.Stream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, south.Stream).Create()
            });
        var events = new List<string>();
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken _, Action<int>? _) =>
            {
                if (rows.Count == 1)
                {
                    lock (events)
                        events.Add(rows[0].Url.Contains("north", StringComparison.OrdinalIgnoreCase) ? "north" : "south");
                }

                return rows.Count != 1
                    ? YieldRelease(north, south)
                    : rows[0].Url.Contains("south", StringComparison.OrdinalIgnoreCase)
                        ? YieldRelease(south)
                        : YieldRelease(northFailed);
            });
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangePlayer(playbackGate.Task);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddHours(1);
        sut.LiveRefreshDelayAsync = (span, _) =>
        {
            lock (events)
                events.Add($"delay:{span.TotalSeconds}");
            return Task.CompletedTask;
        };

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        try
        {
            var sawNextPass = await AsyncWait.UntilAsync(() => DelaysBetweenNorthPasses(events) >= 0);

            // Assert — after one of the two rows is no longer switchable, the next pass
            // waits the scan floor, not the five-minute rest.
            Assert.True(sawNextPass, "the sweep did not ask the failed page a second time");
            var slices = DelaysBetweenNorthPasses(events);
            Assert.Equal((int)LivePageRefreshPolicy.ScanFloor.TotalSeconds, slices);
            Assert.NotEqual((int)LivePageRefreshPolicy.RestAfterBackup.TotalSeconds, slices);
            Assert.Equal(1, switching.CountSwitchable());
        }
        finally
        {
            playbackGate.TrySetResult(PlaybackResult.SuccessResult("done"));
        }

        await startTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Sweep_CdnUnreachablePage_IsProbedOnceUntilTheCdnDelayElapses()
    {
        // Arrange — one playable row and one CDN-unreachable row. The CDN loop is holding its back-off.
        var (game, north) = BuildGameAndHealthyStream();
        north.Stream.Source = "fb";
        north.Stream.ResolutionStrategy = "v1";
        north.Stream.PlayerStream = string.Empty;
        north.Stream.StreamStatus = string.Empty;
        north.Stream.Url = "https://streams.example.com/north.html";
        north.Stream.Channel = "Channel North";
        var southStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.com/south.html")
            .With(s => s.Channel, "Channel South")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .Create();
        var southDeferred = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, southStream)
            .With(e => e.Status, StreamResolutionStatus.Deferred)
            .With(e => e.DeferReason, StreamDeferReason.CdnUnreachable)
            .With(e => e.Referer, southStream.Url)
            .Create();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 18, 0, 0, DateTimeKind.Utc);
        ArrangeCommon(game, north.Stream);
        _fixture.Inject<IStreamSwitchingService>(new StreamSwitchingService());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, north.Stream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, southStream).Create()
            });
        var counts = new int[3];
        var cdnDelayMs = new int[1];
        cdnDelayMs[0] = -1;
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken _, Action<int>? _) =>
            {
                if (rows.Count != 1)
                {
                    if (rows.Any(row => row.Url.Contains("south", StringComparison.OrdinalIgnoreCase)))
                        Interlocked.Increment(ref counts[0]);
                    return YieldRelease(north, southDeferred);
                }

                if (rows[0].Url.Contains("south", StringComparison.OrdinalIgnoreCase))
                    Interlocked.Increment(ref counts[1]);
                else
                    Interlocked.Increment(ref counts[2]);
                return YieldRelease(rows[0].Url.Contains("south", StringComparison.OrdinalIgnoreCase) ? southDeferred : north);
            });
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangePlayer(playbackGate.Task);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddHours(1);
        sut.LiveRefreshDelayAsync = (_, _) => Task.CompletedTask;
        sut.CdnRecheckDelayAsync = (delay, ct) =>
        {
            Interlocked.Exchange(ref cdnDelayMs[0], (int)delay.TotalMilliseconds);
            return Task.Delay(Timeout.Infinite, ct);
        };

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        try
        {
            var scanning = await AsyncWait.UntilAsync(() =>
                Volatile.Read(ref counts[2]) >= 2 && Volatile.Read(ref cdnDelayMs[0]) >= 0);

            // Assert — the sweep keeps asking the playable page. The CDN page is probed
            // once, by the opening resolve, and not again while its recheck delay is running.
            Assert.True(scanning, "the sweep did not keep asking the playable page");
            Assert.Equal((int)CdnReachabilityPolicy.FirstRecheckWithoutBackup.TotalMilliseconds, Volatile.Read(ref cdnDelayMs[0]));
            Assert.Equal(1, Volatile.Read(ref counts[0]));
            Assert.Equal(0, Volatile.Read(ref counts[1]));
        }
        finally
        {
            playbackGate.TrySetResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        }

        await startTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Sweep_PageProbeFailsOrIsCancelled_SweepContinuesAndStartAsyncSucceeds()
    {
        // Arrange — the first two single-page probes fail. Playback is still up.
        var (game, north) = BuildGameAndHealthyStream();
        north.Stream.Source = "fb";
        north.Stream.ResolutionStrategy = "v1";
        north.Stream.PlayerStream = string.Empty;
        north.Stream.StreamStatus = string.Empty;
        north.Stream.Url = "https://streams.example.com/north.html";
        north.Stream.Channel = "Channel North";
        var southStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.com/south.html")
            .With(s => s.Channel, "Channel South")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .Create();
        var south = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, southStream)
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.com/live/south.m3u8")
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, southStream.Url)
            .Create();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 18, 0, 0, DateTimeKind.Utc);
        ArrangeCommon(game, north.Stream);
        _fixture.Inject<IStreamSwitchingService>(new StreamSwitchingService());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, north.Stream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, south.Stream).Create()
            });
        var calls = new int[1];
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken _, Action<int>? _) =>
            {
                if (rows.Count != 1)
                    return YieldRelease(north, south);

                var n = Interlocked.Increment(ref calls[0]);
                if (n == 1)
                    throw new OperationCanceledException("replaced playback chain");
                if (n == 2)
                    throw new InvalidOperationException("page probe failed");
                return YieldRelease(rows[0].Url.Contains("south", StringComparison.OrdinalIgnoreCase) ? south : north);
            });
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangePlayer(playbackGate.Task);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddHours(1);
        sut.LiveRefreshDelayAsync = (_, _) => Task.CompletedTask;

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        try
        {
            var continued = await AsyncWait.UntilAsync(() => Volatile.Read(ref calls[0]) >= 3);

            // Assert — a cancelled page and a failed page do not end the sweep or fail playback.
            Assert.True(continued, "the sweep stopped after a page probe failed");
            Assert.False(startTask.IsFaulted);
        }
        finally
        {
            playbackGate.TrySetResult(PlaybackResult.SuccessResult("done"));
        }

        var outcome = await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcome.PlaybackResult?.Success);
    }

    [Fact]
    public async Task PriorityAsk_ChipAlreadyInPoolFromFirstPass_IsNotReportedOrJoinedAgain()
    {
        // Arrange — pass 1 already joined chip Alpha on a v2 page while an FB row stays blocked.
        // The priority ask resolves that v2 page again and sees Alpha with a fresh mirror URL;
        // PoolAlreadyHas must skip it without adding a duplicate or sending a second working report.
        var (game, _) = BuildGameAndHealthyStream();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 20, 0, 0, DateTimeKind.Utc);
        var mpStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/mp-alpha")
            .With(s => s.Source, "mp")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, string.Empty)
            .Create();
        var fbStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/fb-slow")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, "Channel Slow")
            .Create();
        var firstAlphaStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, mpStream.Url)
            .With(s => s.Source, "mp")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.PlayerStream, "Alpha")
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, "Alpha")
            .Create();
        var duplicateAlphaStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, mpStream.Url)
            .With(s => s.Source, "mp")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.PlayerStream, "Alpha")
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, "Alpha")
            .Create();
        var firstAlpha = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, firstAlphaStream)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.ResolvedM3U8Url, "https://cdn-alpha.example.test/live/index.m3u8")
            .With(e => e.Referer, mpStream.Url)
            .Without(e => e.RequestHeaders)
            .Without(e => e.RewrittenSegments)
            .Create();
        var duplicateAlpha = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, duplicateAlphaStream)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.ResolvedM3U8Url, "https://cdn-beta.example.test/other/index.m3u8")
            .With(e => e.Referer, mpStream.Url)
            .Without(e => e.RequestHeaders)
            .Without(e => e.RewrittenSegments)
            .Create();
        var fbFailed = FailedStream(fbStream.Url, "Channel Slow");
        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns([
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, mpStream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, fbStream).Create()
            ]);
        var workingReports = 0;
        _fixture.GetMock<IStreamHealthService>()
            .Setup(h => h.ReportHealthAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<StreamHealthReport>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, StreamHealthReport, CancellationToken>((_, _, _, r, _) =>
            {
                if (r.Status == "working" && string.Equals(r.StreamUrl, mpStream.Url, StringComparison.Ordinal))
                    Interlocked.Increment(ref workingReports);
            })
            .Returns(Task.CompletedTask);

        var releaseFirstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var priorityAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var priorityProbeCount = 0;
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken ct, Action<int>? _) =>
            {
                if (rows.Count > 1)
                    return YieldThenWait(firstAlpha, fbFailed, new TaskCompletionSource(), releaseFirstPass.Task, ct);

                Interlocked.Increment(ref priorityProbeCount);
                priorityAsked.TrySetResult();
                return YieldRelease(duplicateAlpha);
            });

        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangePlayer(playbackGate.Task);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddMinutes(5);
        sut.LiveRefreshDelayAsync = async (_, ct) =>
        {
            if (Volatile.Read(ref priorityProbeCount) >= 1)
            {
                await Task.Delay(Timeout.Infinite, ct);
                return;
            }

            await AsyncWait.UntilAsync(() => switching.GetHealthyStreams().Count >= 1);
            await Task.Yield();
        };

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        try
        {
            await priorityAsked.Task.WaitAsync(AsyncWait.HangGuard);
            await Task.Delay(AsyncWait.NegativeWindow);
        }
        finally
        {
            releaseFirstPass.TrySetResult();
            playbackGate.TrySetResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        }

        await startTask.WaitAsync(AsyncWait.HangGuard);

        // Assert — chip Alpha stayed a single pool row and was reported working once.
        Assert.True(Volatile.Read(ref priorityProbeCount) >= 1);
        Assert.Single(switching.GetHealthyStreams());
        Assert.Same(firstAlpha, switching.GetHealthyStreams()[0]);
        Assert.Equal(1, Volatile.Read(ref workingReports));
    }

    [Fact]
    public async Task PriorityAsk_DarkV2PageComesOnlineDuringFirstPass_JoinsBeforeFirstPassEnds()
    {
        // Arrange — v2 page is dark on pass 1 while an FB row stays blocked; priority ask probes
        // the v2 page again and finds HD healthy before pass 1 completes.
        var (game, _) = BuildGameAndHealthyStream();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 20, 0, 0, DateTimeKind.Utc);
        var mpStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/mp-kickoff")
            .With(s => s.Source, "mp")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, string.Empty)
            .Create();
        var fbStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/fb-slow")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, "Channel Slow")
            .Create();
        var mpDark = FailedStream(mpStream.Url, string.Empty);
        var mpHealthy = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, _fixture.Build<StreamModel>()
                .With(s => s.Url, mpStream.Url)
                .With(s => s.Source, "mp")
                .With(s => s.ResolutionStrategy, "v2")
                .With(s => s.PlayerStream, "HD")
                .With(s => s.StreamStatus, string.Empty)
                .With(s => s.Channel, "HD")
                .Create())
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.test/hd/index.m3u8")
            .With(e => e.Referer, mpStream.Url)
            .Without(e => e.RequestHeaders)
            .Without(e => e.RewrittenSegments)
            .Create();
        var fbFailed = FailedStream(fbStream.Url, "Channel Slow");
        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns([
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, mpStream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, fbStream).Create()
            ]);

        var yieldedDark = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playerOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken ct, Action<int>? _) =>
                rows.Count > 1
                    ? YieldThenWait(mpDark, fbFailed, yieldedDark, releaseFirstPass.Task, ct)
                    : YieldRelease(mpHealthy));
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Callback(() => playerOpened.TrySetResult())
            .Returns(playbackGate.Task);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddMinutes(1);
        sut.LiveRefreshDelayAsync = async (_, ct) =>
        {
            await yieldedDark.Task.WaitAsync(ct);
            await Task.Yield();
        };

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        bool joinedWhileFirstPassRunning;
        try
        {
            await playerOpened.Task.WaitAsync(AsyncWait.HangGuard);
            joinedWhileFirstPassRunning = !releaseFirstPass.Task.IsCompleted;
        }
        finally
        {
            releaseFirstPass.TrySetResult();
            playbackGate.TrySetResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        }

        var outcome = await startTask.WaitAsync(AsyncWait.HangGuard);

        // Assert
        Assert.True(joinedWhileFirstPassRunning);
        Assert.True(outcome.UserClosed);
        var only = Assert.Single(switching.GetHealthyStreams());
        Assert.Equal("HD", only.Stream?.PlayerStream);
    }

    [Fact]
    public async Task PriorityAsk_StopsWhenFirstPassDoneCompletes()
    {
        // Arrange — priority ask enters WaitSweepDelayAsync while pass 1 is blocked; when pass 1
        // finishes and completes firstPassDone, wakeEarly must cancel the ask wait without probing v2.
        // Deterministic: no clock is read and no real time passes. Pass 1 is released from inside
        // the injected delay, before WaitSweepDelayAsync builds its race, which is the ordering
        // that used to hang on slow CI runners (firstPassDone already complete, so it was left
        // out of the race and the injected never-ending delay was the only task awaited).
        var (game, _) = BuildGameAndHealthyStream();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 20, 0, 0, DateTimeKind.Utc);
        var mpStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/mp-alpha")
            .With(s => s.Source, "mp")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, string.Empty)
            .Create();
        var fbStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/fb-north")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, "Channel North")
            .Create();
        var mpFailed = FailedStream(mpStream.Url, string.Empty);
        var fbHealthy = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, fbStream)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.test/north/index.m3u8")
            .With(e => e.Referer, fbStream.Url)
            .Without(e => e.RequestHeaders)
            .Without(e => e.RewrittenSegments)
            .Create();
        _fixture.Inject<IStreamSwitchingService>(_fixture.Create<StreamSwitchingService>());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns([
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, mpStream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, fbStream).Create()
            ]);

        var releaseFirstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var singlePageProbes = 0;
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken ct, Action<int>? _) =>
            {
                if (rows.Count > 1)
                    return YieldThenWait(mpFailed, fbHealthy, new TaskCompletionSource(), releaseFirstPass.Task, ct);

                Interlocked.Increment(ref singlePageProbes);
                return YieldRelease(mpFailed);
            });
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangePlayer(playbackGate.Task);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddMinutes(10);
        var delayCalls = 0;
        var priorityWaitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var priorityWaitCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.LiveRefreshDelayAsync = (_, ct) =>
        {
            if (Interlocked.Increment(ref delayCalls) == 1)
            {
                var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                ct.Register(() =>
                {
                    priorityWaitCancelled.TrySetResult();
                    wait.TrySetCanceled(ct);
                });
                priorityWaitStarted.TrySetResult();
                releaseFirstPass.TrySetResult();
                return wait.Task;
            }

            return Task.Delay(Timeout.Infinite, ct);
        };

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        bool wokenWhilePlaybackOpen;
        try
        {
            await priorityWaitStarted.Task.WaitAsync(AsyncWait.HangGuard);
            await priorityWaitCancelled.Task.WaitAsync(AsyncWait.HangGuard);
            wokenWhilePlaybackOpen = !playbackGate.Task.IsCompleted;
        }
        finally
        {
            releaseFirstPass.TrySetResult();
            playbackGate.TrySetResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        }

        await startTask.WaitAsync(AsyncWait.HangGuard);

        // Assert — firstPassDone woke the priority wait and ended the ask without probing v2.
        Assert.True(wokenWhilePlaybackOpen);
        Assert.Equal(0, Volatile.Read(ref singlePageProbes));
    }

    [Fact]
    public async Task SweepWaitRace_WhenPlaybackEndedWhileTheSliceStarted_EndsTheWait()
    {
        // Arrange — the player closed between the slice's checks and the race
        // being built: the playback task is already complete and the injected
        // delay never ends. Leaving the completed task out used to sleep for good.
        var neverEndingDelay = new TaskCompletionSource().Task;
        var ended = Task.FromResult<PlaybackResult?>(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));

        // Act
        var race = StreamResolutionOrchestrator.SweepWaitRace(neverEndingDelay, ended, wakeEarly: null);
        var done = await Task.WhenAny(race).WaitAsync(AsyncWait.HangGuard);

        // Assert
        Assert.Same(ended, done);
    }

    [Fact]
    public void SweepWaitRace_RacesEveryTaskThatIsPresent()
    {
        // Arrange
        var waiting = new TaskCompletionSource().Task;
        var playing = new TaskCompletionSource<PlaybackResult?>().Task;
        var wake = Task.CompletedTask;

        // Act
        var all = StreamResolutionOrchestrator.SweepWaitRace(waiting, playing, wake);
        var onlyWaiting = StreamResolutionOrchestrator.SweepWaitRace(waiting, null, null);

        // Assert
        Assert.Equal(new Task[] { waiting, playing, wake }, all);
        Assert.Equal(new Task[] { waiting }, onlyWaiting);
    }

    [Fact]
    public async Task PriorityAsk_StopsWhenTwoStreamsWork()
    {
        // Arrange — priority ask starts while only one stream works, then a second healthy stream
        // joins during pass 1; once two streams work, the ask stops without probing v2.
        var (game, _) = BuildGameAndHealthyStream();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 20, 0, 0, DateTimeKind.Utc);
        var mpStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/mp-alpha")
            .With(s => s.Source, "mp")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, string.Empty)
            .Create();
        var fbNorth = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/fb-north")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, "Channel North")
            .Create();
        var fbSouth = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/fb-south")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, "Channel South")
            .Create();
        var northHealthy = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, fbNorth)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.test/north/index.m3u8")
            .With(e => e.Referer, fbNorth.Url)
            .Without(e => e.RequestHeaders)
            .Without(e => e.RewrittenSegments)
            .Create();
        var southHealthy = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, fbSouth)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.test/south/index.m3u8")
            .With(e => e.Referer, fbSouth.Url)
            .Without(e => e.RequestHeaders)
            .Without(e => e.RewrittenSegments)
            .Create();
        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns([
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, mpStream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, fbNorth).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, fbSouth).Create()
            ]);

        var askInDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var twoJoined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var priorityProbes = 0;

        async IAsyncEnumerable<EnrichedStream> Pass1ThenHold(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            yield return northHealthy;
            await askInDelay.Task.WaitAsync(ct);
            yield return southHealthy;
            await releaseFirstPass.Task.WaitAsync(ct);
        }

        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken ct, Action<int>? _) =>
            {
                if (rows.Count > 1)
                    return Pass1ThenHold(ct);

                Interlocked.Increment(ref priorityProbes);
                return YieldRelease(FailedStream(mpStream.Url, string.Empty));
            });
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangePlayer(playbackGate.Task);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddMinutes(10);
        var delaySlices = 0;
        sut.LiveRefreshDelayAsync = async (_, ct) =>
        {
            if (Interlocked.Increment(ref delaySlices) == 1)
            {
                askInDelay.TrySetResult();
                await twoJoined.Task.WaitAsync(ct);
                return;
            }

            await Task.Delay(Timeout.Infinite, ct);
        };

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        int slicesBeforeRelease;
        try
        {
            await askInDelay.Task.WaitAsync(AsyncWait.HangGuard);
            Assert.True(await AsyncWait.UntilAsync(() => switching.GetHealthyStreams().Count == 2));
            twoJoined.TrySetResult();
            await Task.Delay(AsyncWait.NegativeWindow);
            slicesBeforeRelease = Volatile.Read(ref delaySlices);
        }
        finally
        {
            twoJoined.TrySetResult();
            releaseFirstPass.TrySetResult();
            playbackGate.TrySetResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        }

        await startTask.WaitAsync(AsyncWait.HangGuard);

        // Assert — priority ask exited on the next check once two streams worked, without probing v2.
        Assert.Equal(1, slicesBeforeRelease);
        Assert.Equal(0, Volatile.Read(ref priorityProbes));
    }

    [Fact]
    public async Task PriorityAsk_StopsWhenGameIsNoLongerOpen()
    {
        // Arrange — game starts inside the live window while pass 1 is blocked; once UtcNow passes
        // MaxLiveWindow during the ask wait, GameStillOpen becomes false and the ask exits cleanly.
        var (game, _) = BuildGameAndHealthyStream();
        var kickOff = new DateTime(2026, 11, 27, 20, 0, 0, DateTimeKind.Utc);
        game.IsFinished = false;
        game.Start = kickOff;
        var currentNow = kickOff.AddHours(1);
        var mpStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/mp-alpha")
            .With(s => s.Source, "mp")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, string.Empty)
            .Create();
        var fbStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/fb-slow")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, "Channel Slow")
            .Create();
        var mpFailed = FailedStream(mpStream.Url, string.Empty);
        var fbFailed = FailedStream(fbStream.Url, "Channel Slow");
        _fixture.Inject<IStreamSwitchingService>(_fixture.Create<StreamSwitchingService>());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns([
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, mpStream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, fbStream).Create()
            ]);

        var askInDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var singlePageProbes = 0;
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken ct, Action<int>? _) =>
            {
                if (rows.Count > 1)
                    return YieldThenWait(mpFailed, fbFailed, new TaskCompletionSource(), releaseFirstPass.Task, ct);

                Interlocked.Increment(ref singlePageProbes);
                return YieldRelease(mpFailed);
            });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => currentNow;
        var delaySlices = 0;
        sut.LiveRefreshDelayAsync = async (_, ct) =>
        {
            Interlocked.Increment(ref delaySlices);
            askInDelay.TrySetResult();
            await releaseDelay.Task.WaitAsync(ct);
        };

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        try
        {
            await askInDelay.Task.WaitAsync(AsyncWait.HangGuard);
            currentNow = kickOff + CdnReachabilityPolicy.MaxLiveWindow + TimeSpan.FromMinutes(1);
            releaseDelay.TrySetResult();
            await Task.Delay(AsyncWait.NegativeWindow);
        }
        finally
        {
            releaseDelay.TrySetResult();
            releaseFirstPass.TrySetResult();
        }

        var outcome = await startTask.WaitAsync(AsyncWait.HangGuard);

        // Assert
        Assert.Equal(1, Volatile.Read(ref delaySlices));
        Assert.Equal(0, Volatile.Read(ref singlePageProbes));
        Assert.True(outcome.NoWorkingStreams);
    }

    [Fact]
    public async Task PriorityAsk_WaitStartedBeforeKickoff_WakesImmediatelyAtKickoff()
    {
        // Arrange — scan wait begins 5 minutes before kickoff (kickoffWasAhead=true, ScanFloor=30s).
        // After the first 1s slice advances UtcNow to kickoff, WaitSweepDelayAsync must wake
        // immediately without consuming all 30 slices and ask the v2 page before pass 1 ends.
        var (game, _) = BuildGameAndHealthyStream();
        var kickOff = new DateTime(2026, 11, 27, 20, 0, 0, DateTimeKind.Utc);
        game.IsFinished = false;
        game.Start = kickOff;
        var currentNow = kickOff.AddMinutes(-5);
        var mpStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/mp-kickoff")
            .With(s => s.Source, "mp")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, string.Empty)
            .Create();
        var fbStream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/fb-slow")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, "Channel Slow")
            .Create();
        var mpDark = FailedStream(mpStream.Url, string.Empty);
        var mpHealthy = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, _fixture.Build<StreamModel>()
                .With(s => s.Url, mpStream.Url)
                .With(s => s.Source, "mp")
                .With(s => s.ResolutionStrategy, "v2")
                .With(s => s.PlayerStream, "Kickoff HD")
                .With(s => s.StreamStatus, string.Empty)
                .With(s => s.Channel, "Kickoff HD")
                .Create())
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.test/kickoff/index.m3u8")
            .With(e => e.Referer, mpStream.Url)
            .Without(e => e.RequestHeaders)
            .Without(e => e.RewrittenSegments)
            .Create();
        var fbFailed = FailedStream(fbStream.Url, "Channel Slow");
        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns([
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, mpStream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, fbStream).Create()
            ]);

        var pass1DarkYielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var priorityAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken ct, Action<int>? _) =>
            {
                if (rows.Count > 1)
                    return YieldThenWait(mpDark, fbFailed, pass1DarkYielded, releaseFirstPass.Task, ct);

                priorityAsked.TrySetResult();
                return YieldRelease(mpHealthy);
            });
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangePlayer(playbackGate.Task);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => currentNow;
        var slicesBeforePriorityAsk = 0;
        sut.LiveRefreshDelayAsync = async (_, ct) =>
        {
            await pass1DarkYielded.Task.WaitAsync(ct);
            if (!priorityAsked.Task.IsCompleted)
            {
                Interlocked.Increment(ref slicesBeforePriorityAsk);
                currentNow = kickOff;
                await Task.Yield();
                return;
            }

            await Task.Delay(Timeout.Infinite, ct);
        };

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        bool joinedBeforeFirstPassEnded;
        try
        {
            await priorityAsked.Task.WaitAsync(AsyncWait.HangGuard);
            Assert.True(await AsyncWait.UntilAsync(() => switching.GetHealthyStreams().Count == 1));
            joinedBeforeFirstPassEnded = !releaseFirstPass.Task.IsCompleted;
        }
        finally
        {
            releaseFirstPass.TrySetResult();
            playbackGate.TrySetResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        }

        await startTask.WaitAsync(AsyncWait.HangGuard);

        // Assert — woke after 1 slice when kickoff landed rather than sitting through all 30 slices.
        Assert.Equal(1, Volatile.Read(ref slicesBeforePriorityAsk));
        Assert.True(joinedBeforeFirstPassEnded);
    }

    [Fact]
    public async Task PriorityAsk_SkipsV2PageOwnedByCdnRecheckLoop()
    {
        // Arrange — pass 1 defers mp-cdn as CdnUnreachable (owned by cdnDeferred) and fails mp-online.
        // The priority ask must ask mp-online and skip mp-cdn.
        var (game, _) = BuildGameAndHealthyStream();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 20, 0, 0, DateTimeKind.Utc);
        var mpCdn = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/mp-cdn")
            .With(s => s.Source, "mp")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, string.Empty)
            .Create();
        var mpOnline = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/mp-online")
            .With(s => s.Source, "mp")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, string.Empty)
            .Create();
        var fbSlow = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/fb-slow")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, "Channel Slow")
            .Create();
        var mpCdnDeferred = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, mpCdn)
            .With(e => e.Status, StreamResolutionStatus.Deferred)
            .With(e => e.DeferReason, StreamDeferReason.CdnUnreachable)
            .With(e => e.Referer, mpCdn.Url)
            .Create();
        var mpOnlineDark = FailedStream(mpOnline.Url, string.Empty);
        var mpOnlineHealthy = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, _fixture.Build<StreamModel>()
                .With(s => s.Url, mpOnline.Url)
                .With(s => s.Source, "mp")
                .With(s => s.ResolutionStrategy, "v2")
                .With(s => s.PlayerStream, "Backup HD")
                .With(s => s.StreamStatus, string.Empty)
                .With(s => s.Channel, "Backup HD")
                .Create())
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.test/backup-hd/index.m3u8")
            .With(e => e.Referer, mpOnline.Url)
            .Without(e => e.RequestHeaders)
            .Without(e => e.RewrittenSegments)
            .Create();
        var fbFailed = FailedStream(fbSlow.Url, "Channel Slow");
        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns([
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, mpCdn).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, mpOnline).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, fbSlow).Create()
            ]);

        var pass1DeferredMpCdn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var askedOnline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var askedUrls = new List<string>();

        async IAsyncEnumerable<EnrichedStream> Pass1ThenHold(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            yield return mpCdnDeferred;
            yield return mpOnlineDark;
            pass1DeferredMpCdn.TrySetResult();
            await releaseFirstPass.Task.WaitAsync(ct);
            yield return fbFailed;
        }

        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken ct, Action<int>? _) =>
            {
                if (rows.Count > 1)
                    return Pass1ThenHold(ct);

                lock (askedUrls)
                    askedUrls.Add(rows[0].Url);
                if (string.Equals(rows[0].Url, mpOnline.Url, StringComparison.Ordinal))
                {
                    askedOnline.TrySetResult();
                    return YieldRelease(mpOnlineHealthy);
                }

                return YieldRelease(mpCdnDeferred);
            });
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangePlayer(playbackGate.Task);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddMinutes(5);
        sut.CdnRecheckDelayAsync = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        sut.LiveRefreshDelayAsync = async (_, ct) =>
        {
            if (askedOnline.Task.IsCompleted)
            {
                await Task.Delay(Timeout.Infinite, ct);
                return;
            }

            await pass1DeferredMpCdn.Task.WaitAsync(ct);
            await Task.Yield();
        };

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        try
        {
            await askedOnline.Task.WaitAsync(AsyncWait.HangGuard);
            Assert.True(await AsyncWait.UntilAsync(() => switching.GetHealthyStreams().Count == 1));
        }
        finally
        {
            releaseFirstPass.TrySetResult();
            playbackGate.TrySetResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        }

        await startTask.WaitAsync(AsyncWait.HangGuard);

        // Assert — mp-online was asked and joined; mp-cdn stayed out of the priority ask.
        string[] snapshot;
        lock (askedUrls) snapshot = askedUrls.ToArray();
        Assert.Contains(mpOnline.Url, snapshot);
        Assert.DoesNotContain(mpCdn.Url, snapshot);
    }

    private static int DelaysBetweenNorthPasses(List<string> events)
    {
        lock (events)
        {
            var first = events.IndexOf("north");
            if (first < 0)
                return -1;
            var next = events.IndexOf("north", first + 1);
            if (next < 0)
                return -1;
            var slices = 0;
            for (var i = first + 1; i < next; i++)
            {
                if (events[i].StartsWith("delay:", StringComparison.Ordinal))
                    slices++;
            }

            return slices;
        }
    }

    private Game RemoteGame() =>
        _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCHome, string.Empty)
            .With(g => g.BBCAway, string.Empty)
            .With(g => g.BBCLeague, string.Empty)
            .Create();

    [Fact]
    public void ServiceRefusedAndNothingWorks_StopsOnlyForRefusalsThatAskingAgainCannotChange()
    {
        // Arrange
        var refused = new[] { DeferredStream(StreamDeferReason.LocalServiceRefused), DeferredStream(StreamDeferReason.VpnRefused) };

        // Act
        var stops = StreamResolutionOrchestrator.ServiceRefusedAndNothingWorks(refused, 0);

        // Assert
        Assert.True(stops);
    }

    [Theory]
    [InlineData(StreamDeferReason.LocalService, 0)]      // restarting / timed out / 5xx: retryable, keep asking
    [InlineData(StreamDeferReason.CdnUnreachable, 0)]    // the CDN recheck owns it
    [InlineData(StreamDeferReason.None, 0)]
    [InlineData(StreamDeferReason.LocalServiceRefused, 1)] // something plays
    [InlineData(StreamDeferReason.VpnRefused, 2)]
    public void ServiceRefusedAndNothingWorks_KeepsAsking_WhenTheAnswerCanChangeOrSomethingPlays(StreamDeferReason reason, int working)
    {
        // Arrange
        var answers = new[] { DeferredStream(reason) };

        // Act
        var stops = StreamResolutionOrchestrator.ServiceRefusedAndNothingWorks(answers, working);

        // Assert
        Assert.False(stops);
    }

    [Fact]
    public void ServiceRefusedAndNothingWorks_KeepsAsking_WhenOneAnswerInTheRoundIsNotARefusal()
    {
        // Arrange — one page refused, another page failed a stream (so the service does answer)
        var answers = new[]
        {
            DeferredStream(StreamDeferReason.LocalServiceRefused),
            FailedStream("https://streams.example.test/a.html", "Channel A"),
        };

        // Act
        var stops = StreamResolutionOrchestrator.ServiceRefusedAndNothingWorks(answers, 0);

        // Assert
        Assert.False(stops);
        Assert.False(StreamResolutionOrchestrator.ServiceRefusedAndNothingWorks([], 0));
    }

    [Theory]
    [InlineData(StreamDeferReason.LocalServiceRefused, false, true)]
    [InlineData(StreamDeferReason.VpnRefused, false, true)]
    [InlineData(StreamDeferReason.LocalServiceRefused, true, true)]
    [InlineData(StreamDeferReason.LocalService, false, false)]
    public async Task StartAsync_WhenTheServiceAnswers_StopsAskingOnlyForNonRetryableRefusals(
        StreamDeferReason reason, bool v2Page, bool stops)
    {
        // Arrange — every ask gets the same answer; the first pass makes a bounded number of asks.
        var game = RemoteGame();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 18, 0, 0, DateTimeKind.Utc);
        var answer = DeferredStream(reason);
        if (v2Page)
            answer.Stream.ResolutionStrategy = "v2"; // the priority v2/MP ask runs for these pages
        var asks = 0;
        using var safety = new CancellationTokenSource();
        _fixture.Inject<IStreamSwitchingService>(new StreamSwitchingService());
        _fixture.GetMock<ILocalLanPlayService>().SetupGet(x => x.UsesRemoteCompute).Returns(false);
        _fixture.GetMock<ILocalLanPlayService>()
            .Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, answer.Stream).Create()
            });
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref asks) >= 30)
                    safety.Cancel(); // only if the search would poll without end
                return Yield(answer);
            });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddHours(1);
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = (_, _) => Task.CompletedTask;

        // Act
        var outcome = await sut.StartAsync(game, _fixture.GetMock<IPlaybackLauncher>().Object, safety.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        // Assert — a refusal ends with a small bounded number of asks and LocalServiceUnavailable;
        // a retryable answer keeps asking (the safety token is what ends it).
        Assert.Equal(!stops, safety.IsCancellationRequested);
        if (stops)
        {
            Assert.InRange(asks, 1, 8);
            Assert.True(reason == StreamDeferReason.VpnRefused ? outcome.VpnRefused : outcome.LocalServiceUnavailable);
        }
        else
        {
            Assert.True(asks >= 30);
        }
    }
    private EnrichedStream DeferredStream(StreamDeferReason reason)
    {
        var stream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/" + reason + ".html")
            .With(s => s.Channel, "Channel " + reason)
            .Create();
        return _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, stream)
            .With(e => e.Status, StreamResolutionStatus.Deferred)
            .With(e => e.DeferReason, reason)
            .With(e => e.Referer, stream.Url)
            .Create();
    }

    private EnrichedStream FailedStream(string pageUrl, string channel)
    {
        var stream = _fixture.Build<StreamModel>()
            .With(s => s.Url, pageUrl)
            .With(s => s.Channel, channel)
            .Create();
        return _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, stream)
            .With(e => e.Status, StreamResolutionStatus.Failed)
            .With(e => e.Referer, pageUrl)
            .Create();
    }

    [Fact]
    public async Task StartAsync_UserClosesPlayerWhileCandidatesStillTesting_ReturnsPromptlyAndStopsTesting()
    {
        // Regression: Back from the player left the homepage "Finding streams" modal up until the resolver
        // yielded another candidate, because the close was only noticed on the next yielded stream.
        var (game, enriched) = BuildGameAndHealthyStream();
        var resolverToken = default(CancellationToken);
        var resolverBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangeCommon(game, enriched.Stream);
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> _, int _, CancellationToken ct, Action<int>? _) =>
            {
                resolverToken = ct;
                return YieldThenBlock(enriched, resolverBlocked, ct);
            });

        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangePlayer(playbackGate.Task);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        var progress = new List<StreamResolutionProgress>();
        sut.ProgressUpdated.Subscribe(new ProgressCapture(progress));

        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        await resolverBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(startTask.IsCompleted); // still testing candidates while the stream plays

        playbackGate.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        var outcome = await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(outcome.UserClosed);
        Assert.True(resolverToken.IsCancellationRequested);
        AssertModalDismissed(progress);
    }

    [Theory]
    [InlineData(PlaybackCloseReasons.UserClosed)]
    [InlineData(PlaybackCloseReasons.PlayerClosed)]
    [InlineData("User closed video player")]
    public async Task StartAsync_ViewerLeavesAsResolverYieldsAnotherStream_DoesNotRelaunchAndDismissesModal(string closeMessage)
    {
        // The race behind the stuck modal: the player closes at the same moment the resolver yields another
        // healthy candidate. The viewer has left, so no second player may launch and IsResolving must end false.
        var (game, enriched) = BuildGameAndHealthyStream();
        var second = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, _fixture.Build<StreamModel>()
                .With(s => s.Url, "https://streams.example.com/other.html")
                .With(s => s.Channel, "Channel South")
                .Create())
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.com/live/south.m3u8")
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, "https://streams.example.com/other.html")
            .Create();
        var firstYielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangeCommon(game, enriched.Stream);
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> _, int _, CancellationToken ct, Action<int>? _) =>
                YieldThenWait(enriched, second, firstYielded, releaseSecond.Task, ct));

        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangePlayer(playbackGate.Task);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        var progress = new List<StreamResolutionProgress>();
        sut.ProgressUpdated.Subscribe(new ProgressCapture(progress));

        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        await firstYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        playbackGate.SetResult(PlaybackResult.Completed(closeMessage));
        releaseSecond.SetResult();
        var outcome = await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(outcome.UserClosed);
        _fixture.GetMock<INativeVideoPlayerService>().Verify(
            p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()),
            Times.Once);
        AssertModalDismissed(progress);
    }

    [Fact]
    public async Task StartAsync_PlayerEndsWithoutUserClose_DoesNotCancelCandidateTesting()
    {
        var (game, enriched) = BuildGameAndHealthyStream();
        var resolverToken = default(CancellationToken);
        var firstYielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResolver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangeCommon(game, enriched.Stream);
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> _, int _, CancellationToken ct, Action<int>? _) =>
            {
                resolverToken = ct;
                return YieldThenWait(enriched, null, firstYielded, releaseResolver.Task, ct);
            });

        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangePlayer(playbackGate.Task);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        await firstYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        playbackGate.SetResult(PlaybackResult.Completed("Stream ended.", recoverable: false));
        releaseResolver.SetResult();
        await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        // The player finishing is not the viewer leaving: nothing may have cancelled candidate testing.
        Assert.False(resolverToken.IsCancellationRequested);
    }

    [Theory]
    [InlineData(PlaybackCloseReasons.UserClosed, true)]
    [InlineData(PlaybackCloseReasons.PlayerClosed, true)]
    [InlineData("User closed video player", true)]
    [InlineData("User closed MPV player", true)]
    [InlineData(PlaybackCloseReasons.PlayerRecreated, false)]   // a system recreate must not end candidate testing
    [InlineData("Stream ended.", false)]
    [InlineData("Playback error", false)]
    [InlineData("", false)]
    public async Task CancelEnumerationWhenViewerLeaves_CancelsOnlyWhenTheViewerLeft(string message, bool cancels)
    {
        // Deterministic: awaits the continuation itself instead of sleeping and hoping.
        using var cts = new CancellationTokenSource();
        var playback = Task.FromResult<PlaybackResult?>(PlaybackResult.Completed(message));

        await StreamResolutionOrchestrator.CancelEnumerationWhenViewerLeaves(playback, cts);

        Assert.Equal(cancels, cts.IsCancellationRequested);
    }

    [Fact]
    public async Task CancelEnumerationWhenViewerLeaves_DoesNothingWhenPlaybackFaultsOrIsNull()
    {
        using var cts = new CancellationTokenSource();
        var faulted = Task.FromException<PlaybackResult?>(new InvalidOperationException("boom"));
        var nothing = Task.FromResult<PlaybackResult?>(null);

        await StreamResolutionOrchestrator.CancelEnumerationWhenViewerLeaves(faulted, cts);
        await StreamResolutionOrchestrator.CancelEnumerationWhenViewerLeaves(nothing, cts);

        Assert.False(cts.IsCancellationRequested);
    }

    private static void AssertModalDismissed(List<StreamResolutionProgress> progress)
    {
        Assert.NotEmpty(progress);
        Assert.False(progress[^1].IsResolving);
    }


    [Fact]
    public async Task Rule_NextOntoOneShotRow_DoesNotIssueBarePrefetchPlay()
    {
        // Arrange — the start row is cookie-bound (single-use), so first play takes a
        // fresh /play and warms the backup beside it; Next must ApplyWarmUnused
        // (no bare ResolveM3U8ForPlaybackAsync prefetch).
        const string warmUrl = "https://cdn.example.com/live/fresh.m3u8";
        var (game, first) = BuildGameAndHealthyStream();
        first.RequestHeaders = new Dictionary<string, string>
        {
            ["Referer"] = "https://player.example.test/north",
            ["Cookie"] = "session=north",
        };
        var second = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, _fixture.Build<StreamModel>()
                .With(s => s.Url, "https://streams.example.com/south.html")
                .With(s => s.Channel, "Channel South")
                .Create())
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.com/live/south.m3u8")
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, "https://streams.example.com/south.html")
            .With(e => e.RequestHeaders, new Dictionary<string, string> { ["Referer"] = "https://player.example.test/south" })
            // Neither row holds an unused /play link (pinned: AutoFixture's alternating
            // bools shift whenever EnrichedStream gains a bool, e.g. VpnMadePlayable).
            .With(e => e.UnusedResolvedUrl, false)
            .Create();
        first.UnusedResolvedUrl = false;
        var bothYielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangeCommon(game, first.Stream);
        var warm = new WarmPlaybackUrlCache();
        _fixture.Inject(warm);
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> _, int _, CancellationToken ct, Action<int>? _) =>
                YieldSeedSiblingThenLater(first, second, second, bothYielded, Task.Delay(Timeout.Infinite, ct), ct));
        var onNextCaptured = new TaskCompletionSource<Func<Task>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Callback<string, string, string, Func<Task>?, string?, string?, string?, IReadOnlyDictionary<string, string>?>(
                (_, _, _, next, _, _, _, _) => onNextCaptured.TrySetResult(next))
            .Returns(playbackGate.Task);
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new M3U8Response
            {
                Url = warmUrl,
                RequestHeaders = new Dictionary<string, string> { ["Referer"] = "https://player.example.test/" },
            });
        var startCount = 0;
        var prewarmer = _fixture.GetMock<IUpcomingStreamPrewarmer>();
        prewarmer.Setup(p => p.Start(It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref startCount))
            .Returns(Mock.Of<IDisposable>());
        prewarmer.Setup(p => p.Kick());
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        // The fresh start picks its warm partner from the pool once the lookout ends.
        // Production looks for 1 ms; if the resolver loop is descheduled for longer
        // (busy CI runner) the second row is not in the pool yet, no partner is warmed
        // and warm.Peek(second) stays null. End the lookout when the resolver has
        // handed over both rows instead, so the partner is always there.
        sut.PartnerLookoutAsync = ct => bothYielded.Task.WaitAsync(ct);
        var statuses = new List<string>();
        sut.ProgressUpdated.Subscribe(new StatusCapture(statuses));

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        await bothYielded.Task.WaitAsync(AsyncWait.HangGuard);
        var onNext = await onNextCaptured.Task.WaitAsync(AsyncWait.HangGuard);
        Assert.NotNull(onNext);
        Assert.True(startCount >= 1, $"prewarmer was not wired (Start count={startCount})");
        Assert.True(
            await AsyncWait.UntilAsync(() => warm.Peek(second) is not null),
            "partner warm for the second row never reached the warm cache");
        second.ResolvedM3U8Url = "https://cdn.example.com/live/south-find-burned.m3u8";
        second.UnusedResolvedUrl = false;
        second.RequestHeaders = new Dictionary<string, string>
        {
            ["Referer"] = "https://player.example.test/south",
        };
        await onNext();
        // Give a regressed fire-and-forget prefetch time to show before Times.Never below.
        await Task.Delay(AsyncWait.NegativeWindow);
        playbackGate.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert — ApplyWarmUnused; never bare ResolveM3U8ForPlaybackAsync prefetch.
        _fixture.GetMock<IApiService>().Verify(
            a => a.ResolveM3U8ForPlaybackAsync(It.IsAny<StreamModel>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.True(statuses.Contains("Switching to next stream"), string.Join(" | ", statuses));
        Assert.True(second.UnusedResolvedUrl, "Next must mark warm URL unused for AttachCached");
        Assert.Equal(warmUrl, second.ResolvedM3U8Url);
    }

    [Fact]
    public async Task Rule_NextOntoOneShotRow_NoWarm_ClearsAndKicks()
    {
        // Arrange — second joins after open-recommended (no partner warm); Next clears + Kick.
        var (game, first) = BuildGameAndHealthyStream();
        first.RequestHeaders = new Dictionary<string, string> { ["Referer"] = "https://player.example.test/north" };
        var second = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, _fixture.Build<StreamModel>()
                .With(s => s.Url, "https://streams.example.com/south.html")
                .With(s => s.Channel, "Channel South")
                .Create())
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.com/live/south-find-burned.m3u8")
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, "https://streams.example.com/south.html")
            .With(e => e.RequestHeaders, new Dictionary<string, string> { ["Referer"] = "https://player.example.test/south", ["Cookie"] = "s=1" }) // cookie-bound: still fresh in round 12
            .With(e => e.UnusedResolvedUrl, false)
            .Create();
        var firstYielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);
        _fixture.Inject(new WarmPlaybackUrlCache());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, first.Stream).Create()
            });
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> _, int _, CancellationToken ct, Action<int>? _) =>
                YieldThenWait(first, second, firstYielded, releaseSecond.Task, ct));
        var onNextCaptured = new TaskCompletionSource<Func<Task>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Callback<string, string, string, Func<Task>?, string?, string?, string?, IReadOnlyDictionary<string, string>?>(
                (_, _, _, next, _, _, _, _) => onNextCaptured.TrySetResult(next))
            .Returns(playbackGate.Task);
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new M3U8Response
            {
                Url = "https://cdn.example.com/live/north-fresh.m3u8",
                RequestHeaders = new Dictionary<string, string> { ["Referer"] = "https://player.example.test/" },
            });
        var kickCount = 0;
        var prewarmer = _fixture.GetMock<IUpcomingStreamPrewarmer>();
        prewarmer.Setup(p => p.Start(It.IsAny<CancellationToken>())).Returns(Mock.Of<IDisposable>());
        prewarmer.Setup(p => p.Kick()).Callback(() => Interlocked.Increment(ref kickCount));
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        var statuses = new List<string>();
        sut.ProgressUpdated.Subscribe(new StatusCapture(statuses));

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        await firstYielded.Task.WaitAsync(AsyncWait.HangGuard);
        var onNext = await onNextCaptured.Task.WaitAsync(AsyncWait.HangGuard);
        Assert.NotNull(onNext);
        releaseSecond.TrySetResult();
        Assert.True(
            await AsyncWait.UntilAsync(() => switching.GetHealthyStreams().Any(s => ReferenceEquals(s, second))),
            "second row never joined the pool");
        second.UnusedResolvedUrl = false;
        var kicksBeforeNext = kickCount;
        await onNext();
        // Give a regressed fire-and-forget prefetch time to show before Times.Never below.
        await Task.Delay(AsyncWait.NegativeWindow);
        playbackGate.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert — ClearAndResolveFresh + Kick; never bare prefetch.
        _fixture.GetMock<IApiService>().Verify(
            a => a.ResolveM3U8ForPlaybackAsync(It.IsAny<StreamModel>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.True(statuses.Contains("Switching to next stream"), string.Join(" | ", statuses));
        Assert.True(
            kickCount > kicksBeforeNext,
            $"Next did not Kick prewarmer (before={kicksBeforeNext}, after={kickCount})");
        Assert.Null(second.ResolvedM3U8Url);
    }

    [Fact]
    public async Task Next_OntoAOneShotRow_HandsItOverWithNoUrl_AndThePlayerAttachesAFreshOne()
    {
        // Arrange — the real Next hands a one-shot row over with no URL; the player then
        // switches through the shared pool actions, as each host's index handler does.
        var (game, first) = BuildGameAndHealthyStream();
        first.RequestHeaders = new Dictionary<string, string> { ["Referer"] = "https://player.example.test/north" };
        var second = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, _fixture.Build<StreamModel>()
                .With(s => s.Url, "https://streams.example.com/south.html")
                .With(s => s.Channel, "Channel South")
                .Create())
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.com/live/south-find-burned.m3u8")
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, "https://streams.example.com/south.html")
            .With(e => e.RequestHeaders, new Dictionary<string, string> { ["Referer"] = "https://player.example.test/south", ["Cookie"] = "s=1" }) // cookie-bound: still fresh in round 12
            .With(e => e.UnusedResolvedUrl, false)
            .Create();
        var firstYielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(switching);
        _fixture.Inject(new WarmPlaybackUrlCache());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, first.Stream).Create()
            });
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> _, int _, CancellationToken ct, Action<int>? _) =>
                YieldThenWait(first, second, firstYielded, releaseSecond.Task, ct));
        var onNextCaptured = new TaskCompletionSource<Func<Task>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Callback<string, string, string, Func<Task>?, string?, string?, string?, IReadOnlyDictionary<string, string>?>(
                (_, _, _, next, _, _, _, _) => onNextCaptured.TrySetResult(next))
            .Returns(playbackGate.Task);
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new M3U8Response
            {
                Url = "https://cdn.example.com/live/north-fresh.m3u8",
                RequestHeaders = new Dictionary<string, string> { ["Referer"] = "https://player.example.test/" },
            });
        var prewarmer = _fixture.GetMock<IUpcomingStreamPrewarmer>();
        prewarmer.Setup(p => p.Start(It.IsAny<CancellationToken>())).Returns(Mock.Of<IDisposable>());
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        var statuses = new List<string>();
        sut.ProgressUpdated.Subscribe(new StatusCapture(statuses));

        var session = new PlaybackSessionController();
        var attaches = new List<string>();
        var player = new PlaybackPoolCommandActions(
            session,
            switching,
            (_, _) => Task.FromResult<string?>("https://cdn.example.com/live/south-fresh.m3u8"),
            attachViaSession: (url, _, _) => attaches.Add(url),
            applyCommand: _ => { });

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        await firstYielded.Task.WaitAsync(AsyncWait.HangGuard);
        var onNext = await onNextCaptured.Task.WaitAsync(AsyncWait.HangGuard);
        Assert.NotNull(onNext);
        releaseSecond.TrySetResult();
        Assert.True(
            await AsyncWait.UntilAsync(() => switching.GetHealthyStreams().Any(s => ReferenceEquals(s, second))),
            "second row never joined the pool");
        second.UnusedResolvedUrl = false;
        await onNext();
        var handedOverUrl = switching.GetCurrentStream()?.ResolvedM3U8Url;
        var plan = PlaybackUrlReusePolicy.PlanSwitch(switching.GetCurrentStream(), DateTimeOffset.UtcNow);
        var switched = await player.SwitchToCurrentAsync(false, null, run => run());
        playbackGate.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Null(handedOverUrl);
        Assert.Equal(PlaybackSwitchKind.ResolveFresh, plan.Kind);
        Assert.True(switched);
        Assert.Equal(["https://cdn.example.com/live/south-fresh.m3u8"], attaches);
    }

    [Fact]
    public async Task Rule_NextAfterAVpnFlip_KeepsTheRowsUrl_AndTheUpcomingAnswerIsStampedWithTheRouteAskedUnder()
    {
        // Arrange - two rows that are not one-shot; the second was resolved with the VPN on, and it is now off.
        var (game, first) = BuildGameAndHealthyStream();
        first.RequestHeaders = null;
        var second = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, _fixture.Build<StreamModel>()
                .With(s => s.Url, "https://streams.example.com/south.html")
                .With(s => s.Channel, "Channel South")
                .Create())
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.com/live/south-old-route.m3u8")
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.UnusedResolvedUrl, false)
            .Without(e => e.Referer)
            .Without(e => e.RequestHeaders)
            .Without(e => e.RewrittenSegments)
            .Without(e => e.Health)
            .Create();
        second.ResolvedUnderVpn = true;
        var firstYielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switching = new StreamSwitchingService(connection: new VardyParty.Ports.LocalServiceConnection { WantsVpn = false });
        _fixture.Inject<IStreamSwitchingService>(switching);
        _fixture.Inject(new WarmPlaybackUrlCache());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, first.Stream).Create()
            });
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> _, int _, CancellationToken ct, Action<int>? _) =>
                YieldThenWait(first, second, firstYielded, releaseSecond.Task, ct));
        var onNextCaptured = new TaskCompletionSource<Func<Task>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var playbackGate = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Callback<string, string, string, Func<Task>?, string?, string?, string?, IReadOnlyDictionary<string, string>?>(
                (_, _, _, next, _, _, _, _) => onNextCaptured.TrySetResult(next))
            .Returns(playbackGate.Task);
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new M3U8Response { Url = "https://cdn.example.com/live/north-fresh.m3u8" });
        _fixture.GetMock<IApiService>()
            .Setup(a => a.ResolveM3U8ForPlaybackAsync(It.IsAny<StreamModel>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://cdn.example.com/live/prefetched.m3u8");
        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        await firstYielded.Task.WaitAsync(AsyncWait.HangGuard);
        var onNext = await onNextCaptured.Task.WaitAsync(AsyncWait.HangGuard);
        releaseSecond.TrySetResult();
        Assert.True(await AsyncWait.UntilAsync(() => switching.GetHealthyStreams().Count == 2), "second row never joined the pool");
        await onNext!();
        var prefetched = await AsyncWait.UntilAsync(() => first.ResolvedUnderVpn is not null
            && first.ResolvedM3U8Url == "https://cdn.example.com/live/prefetched.m3u8");
        playbackGate.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal("https://cdn.example.com/live/south-old-route.m3u8", second.ResolvedM3U8Url);
        Assert.Same(second, switching.GetCurrentStream());
        Assert.True(prefetched, "the upcoming row was never prefetched");
        Assert.False(first.ResolvedUnderVpn);
    }

    [Fact]
    public async Task Sweep_ConfirmedEmptyV2Page_IsAskedOnce_AndStartAsyncEndsWithNoWorkingStreams()
    {
        // Arrange — one v2/MP page. LocalService loaded it cleanly and found no player and no chips.
        var (game, _) = BuildGameAndHealthyStream();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 18, 0, 0, DateTimeKind.Utc);
        var mpPage = BuildMpPage("https://streams.example.test/mp-alpha");
        var confirmedEmpty = FailedStream(mpPage.Url, string.Empty);
        confirmedEmpty.MarkConfirmedEmpty();
        ArrangeCommon(game, mpPage);
        var firstRowAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolverCalls = 0;
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> _, int _, CancellationToken ct, Action<int>? _) =>
            {
                Interlocked.Increment(ref resolverCalls);
                return YieldThenWait(confirmedEmpty, null, firstRowAccepted, releaseFirstPass.Task, ct);
            });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddHours(1);
        // Every live-ask wait holds until the first pass has accepted the verdict, so the
        // priority ask cannot race it; the sweeps then run with no wait at all.
        sut.LiveRefreshDelayAsync = async (_, ct) =>
        {
            await firstRowAccepted.Task.WaitAsync(ct);
            releaseFirstPass.TrySetResult();
        };

        // Act — no cancel token: the session must end by itself.
        var outcome = await sut
            .StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object)
            .WaitAsync(AsyncWait.HangGuard);

        // Assert — the page was asked once (the first pass), never re-asked by either live ask.
        Assert.True(outcome.NoWorkingStreams);
        Assert.Equal(1, Volatile.Read(ref resolverCalls));
    }

    [Fact]
    public async Task Sweep_PlainFailedV2Page_StaysOnTheScanPathAndIsAskedAgain()
    {
        // Arrange — the same v2/MP page, but the miss is not a confirmed-empty verdict
        // (a transient or unexplained miss). The sweep must keep asking it.
        var (game, _) = BuildGameAndHealthyStream();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 18, 0, 0, DateTimeKind.Utc);
        var mpPage = BuildMpPage("https://streams.example.test/mp-alpha");
        var plainMiss = FailedStream(mpPage.Url, string.Empty);
        ArrangeCommon(game, mpPage);
        var resolverCalls = 0;
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref resolverCalls);
                return YieldRelease(plainMiss);
            });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddHours(1);
        sut.LiveRefreshDelayAsync = (_, _) => Task.CompletedTask;
        using var stop = new CancellationTokenSource();

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, stop.Token);
        var askedAgain = await AsyncWait.UntilAsync(() => Volatile.Read(ref resolverCalls) >= 3);
        stop.Cancel();
        // Cancelling can land while the first pass is still enumerating, which surfaces as a cancel.
        await Record.ExceptionAsync(() => startTask.WaitAsync(AsyncWait.HangGuard));

        // Assert
        Assert.True(askedAgain, "an unflagged miss must keep being re-asked");
    }

    [Fact]
    public async Task PriorityAsk_ConfirmedEmptyV2Page_IsNotAskedAgain_WhileOtherPagesKeepScanning()
    {
        // Arrange — the first pass is held on an FB row. The priority ask probes the v2/MP page once,
        // and LocalService answers "no player, no chips".
        var (game, _) = BuildGameAndHealthyStream();
        game.IsFinished = false;
        game.Start = new DateTime(2026, 11, 27, 18, 0, 0, DateTimeKind.Utc);
        var mpPage = BuildMpPage("https://streams.example.test/mp-alpha");
        var fbPage = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.test/fb-north")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, "Channel North")
            .Create();
        var mpConfirmedEmpty = FailedStream(mpPage.Url, string.Empty);
        mpConfirmedEmpty.MarkConfirmedEmpty();
        var fbFailed = FailedStream(fbPage.Url, "Channel North");
        _fixture.Inject<IStreamSwitchingService>(_fixture.Create<StreamSwitchingService>());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns([
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, mpPage).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, fbPage).Create()
            ]);
        var mpAsks = 0;
        var fbAsks = 0;
        var releaseFirstPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mpVerdictConsumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken ct, Action<int>? _) =>
            {
                if (rows.Count > 1)
                    return YieldThenWait(fbFailed, null, new TaskCompletionSource(), releaseFirstPass.Task, ct);

                if (rows[0].Url == mpPage.Url)
                {
                    Interlocked.Increment(ref mpAsks);
                    // Signals once the orchestrator has consumed (and recorded) the verdict.
                    return YieldThenWait(mpConfirmedEmpty, null, mpVerdictConsumed, Task.CompletedTask, ct);
                }

                Interlocked.Increment(ref fbAsks);
                return YieldRelease(fbFailed);
            });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddHours(1);
        sut.LiveRefreshDelayAsync = (_, _) => Task.CompletedTask;
        using var stop = new CancellationTokenSource();

        // Act
        var startTask = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, stop.Token);
        await mpVerdictConsumed.Task.WaitAsync(AsyncWait.HangGuard);
        releaseFirstPass.TrySetResult();
        var sweepKeptScanning = await AsyncWait.UntilAsync(() => Volatile.Read(ref fbAsks) >= 3);
        stop.Cancel();
        await Record.ExceptionAsync(() => startTask.WaitAsync(AsyncWait.HangGuard));

        // Assert — the confirmed-empty page was asked once, by the priority ask. The sweeps went on asking the
        // other page, so only the verdict stopped the v2/MP page.
        Assert.True(sweepKeptScanning, "the sweep stopped asking the other page");
        Assert.Equal(1, Volatile.Read(ref mpAsks));
    }

    private StreamModel BuildMpPage(string url) =>
        _fixture.Build<StreamModel>()
            .With(s => s.Url, url)
            .With(s => s.Source, "mp")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .With(s => s.Channel, string.Empty)
            .Create();

    private (Game Game, EnrichedStream Enriched) BuildGameAndHealthyStream()
    {
        var game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCHome, string.Empty)
            .With(g => g.BBCAway, string.Empty)
            .With(g => g.BBCLeague, string.Empty)
            .Create();
        var stream = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://streams.example.com/match.html")
            .With(s => s.Channel, "Channel North")
            .Create();
        var enriched = _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, stream)
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.com/live/north.m3u8")
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, stream.Url)
            .Create();
        return (game, enriched);
    }

    private void ArrangeCommon(Game game, StreamModel stream)
    {
        _fixture.Inject<IStreamSwitchingService>(_fixture.Create<StreamSwitchingService>());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, stream).Create()
            });
    }

    private void ArrangePlayer(Task<PlaybackResult> result)
        => _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(result);

    private static async IAsyncEnumerable<EnrichedStream> YieldSeedSiblingThenLater(
        EnrichedStream seed,
        EnrichedStream sibling,
        EnrichedStream later,
        TaskCompletionSource siblingsYielded,
        Task releaseLater,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return seed;
        yield return sibling;
        siblingsYielded.TrySetResult();
        await releaseLater.WaitAsync(ct);
        yield return later;
    }

    private static async IAsyncEnumerable<EnrichedStream> YieldThenBlock(
        EnrichedStream first,
        TaskCompletionSource blocked,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        yield return first;
        blocked.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct); // models candidates still being health-tested
    }

    private static async IAsyncEnumerable<EnrichedStream> YieldThenWait(
        EnrichedStream first,
        EnrichedStream? second,
        TaskCompletionSource firstYielded,
        Task release,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        yield return first;
        firstYielded.TrySetResult();
        await release.WaitAsync(ct);
        if (second is not null)
            yield return second;
    }
    private static async IAsyncEnumerable<EnrichedStream> Yield(params EnrichedStream[] streams)
    {
        foreach (var stream in streams)
            yield return stream;
        await Task.CompletedTask;
    }

    /// <summary>Like <see cref="Yield"/>, but lets the caller run between rows so an extra sweep cannot spin on this thread.</summary>
    private static async IAsyncEnumerable<EnrichedStream> YieldRelease(params EnrichedStream[] streams)
    {
        foreach (var stream in streams)
        {
            await Task.Yield();
            yield return stream;
        }
    }

    private static async IAsyncEnumerable<EnrichedStream> BlockedYield(
        TaskCompletionSource entered,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        entered.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken);
        yield break;
    }

    private sealed class ProgressCapture(List<StreamResolutionProgress> progress) : IObserver<StreamResolutionProgress>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(StreamResolutionProgress value) => progress.Add(value);
    }

    private sealed class StatusCapture(List<string> statuses) : IObserver<StreamResolutionProgress>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(StreamResolutionProgress value) => statuses.Add(value.Status);
    }
}
