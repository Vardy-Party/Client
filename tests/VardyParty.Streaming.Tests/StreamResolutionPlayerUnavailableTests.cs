using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Vardy-Party/Client#252: with the Linux snap in WSL the video engine never started, and the
/// stream flow kept re-fetching a fresh M3U8, re-opening the player and re-trying every healthy
/// row for ever (about 240% CPU, "Finding streams" never closing). An unavailable player says
/// nothing about any stream: the flow must stop at once and surface one clear message.
/// </summary>
public class StreamResolutionPlayerUnavailableTests
{
    private const string UnavailableDetail = "libvlc could not be initialized (test)";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    public StreamResolutionPlayerUnavailableTests()
    {
        _fixture.GetMock<ILocalLanPlayService>()
            .Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _fixture.GetMock<ILocalLanPlayService>().SetupGet(x => x.UsesRemoteCompute).Returns(false);
        _fixture.GetMock<ILocalLanPlayService>().SetupGet(x => x.LastRemoteComputeError).Returns((string?)null);
    }

    [Fact]
    public async Task StartAsync_PlayerUnavailable_StopsAfterOnePlayAttempt()
    {
        // Arrange: two healthy rows, both with a cached URL. A player that cannot start fails the
        // first open; nothing may be retried or moved on to afterwards.
        var game = NewGame();
        var first = HealthyRow("Channel North", "https://north.example.test/live/a.m3u8?token=1");
        var second = HealthyRow("Channel South", "https://south.example.test/live/b.m3u8?token=2");
        ArrangeCandidates(game, first, second);
        var player = ArrangePlayerAlwaysUnavailable();
        var reported = ArrangeHealthReports();
        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        var _ = await sut.StartAsync(game, player.Object);

        // Assert
        player.Verify(PlayAnything, Times.Once);
        _fixture.GetMock<IApiService>().Verify(
            a => a.GetM3U8UrlAsync(
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Empty(reported);
    }

    [Fact]
    public async Task StartAsync_PlayerUnavailable_SurfacesTheMessageAndEndsTheSession()
    {
        // Arrange
        var game = NewGame();
        ArrangeCandidates(game,
            HealthyRow("Channel North", "https://north.example.test/live/a.m3u8?token=1"));
        var player = ArrangePlayerAlwaysUnavailable();
        var statuses = new List<StreamResolutionProgress>();
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        using var subscription = sut.ProgressUpdated.Subscribe(new Capture(statuses));

        // Act
        var outcome = await sut.StartAsync(game, player.Object);

        // Assert
        Assert.True(outcome.PlayerUnavailable);
        Assert.False(outcome.NoWorkingStreams);
        Assert.False(outcome.UserClosed);
        Assert.True(outcome.PlaybackResult?.IsPlayerUnavailable);
        Assert.Contains(UnavailableDetail, outcome.PlaybackResult!.Message);
        var last = statuses[^1];
        Assert.False(last.IsResolving);
        Assert.Equal(StreamResolutionOrchestrator.PlayerUnavailableStatus, last.Status);
    }

    [Fact]
    public async Task StartAsync_OrdinaryPlayFailure_StillRetriesWithFreshUrl()
    {
        // Arrange: the guard must not swallow the normal "cached token expired" retry.
        const string cachedUrl = "https://north.example.test/live/cached.m3u8?token=old";
        const string freshUrl = "https://north.example.test/live/fresh.m3u8?token=new";
        var game = NewGame();
        var row = HealthyRow("Channel North", cachedUrl);
        ArrangeCandidates(game, row);
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(
                row.Stream.Url, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(_fixture.Build<M3U8Response>()
                .With(r => r.Url, freshUrl)
                .With(r => r.RequestHeaders, (Dictionary<string, string>?)null)
                .With(r => r.RewrittenSegments, (List<string>?)null)
                .Create());
        var player = _fixture.GetMock<INativeVideoPlayerService>();
        player.SetupSequence(PlayAnything)
            .ReturnsAsync(PlaybackResult.Completed("CDN token expired", recoverable: true))
            .ReturnsAsync(PlaybackResult.SuccessResult("Playing"));
        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        var outcome = await sut.StartAsync(game, player.Object);

        // Assert
        Assert.True(outcome.PlaybackResult?.Success);
        Assert.False(outcome.PlayerUnavailable);
        player.Verify(PlayAnything, Times.Exactly(2));
    }

    [Fact]
    public async Task CancelEnumerationWhenViewerLeaves_CancelsWhenThePlayerIsUnavailable()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var playback = Task.FromResult<PlaybackResult?>(PlaybackResult.PlayerUnavailable(UnavailableDetail));

        // Act
        await StreamResolutionOrchestrator.CancelEnumerationWhenViewerLeaves(playback, cts);

        // Assert: candidate testing stops, it does not keep burning CPU behind the dialog.
        Assert.True(cts.IsCancellationRequested);
    }

    [Fact]
    public void PlayerUnavailable_IsNotAStreamVerdict()
    {
        // Arrange
        const string detail = UnavailableDetail;

        // Act
        var result = PlaybackResult.PlayerUnavailable(detail);

        // Assert: not a local-service or CDN problem, not the viewer leaving, not recoverable.
        Assert.False(result.Success);
        Assert.True(result.IsPlayerUnavailable);
        Assert.False(result.IsRecoverable);
        Assert.False(result.IsLocalServiceUnavailable);
        Assert.False(result.ViewerLeft);
        Assert.StartsWith(PlaybackCloseReasons.PlayerUnavailable, result.Message);
    }

    private static readonly System.Linq.Expressions.Expression<Func<INativeVideoPlayerService, Task<PlaybackResult>>> PlayAnything =
        p => p.PlayVideoAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<IReadOnlyDictionary<string, string>?>());

    private Mock<INativeVideoPlayerService> ArrangePlayerAlwaysUnavailable()
    {
        var player = _fixture.GetMock<INativeVideoPlayerService>();
        player.Setup(PlayAnything)
            .ReturnsAsync(PlaybackResult.PlayerUnavailable(UnavailableDetail));
        return player;
    }

    /// <summary>Records every "failed" health report; none is expected for an engine failure.</summary>
    private List<string> ArrangeHealthReports()
    {
        var failed = new List<string>();
        _fixture.GetMock<IStreamHealthService>()
            .Setup(h => h.ReportHealthAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<StreamHealthReport>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, StreamHealthReport, CancellationToken>((_, _, _, r, _) =>
            {
                if (r.Status == "failed")
                    lock (failed) failed.Add(r.StreamUrl);
            })
            .Returns(Task.CompletedTask);
        return failed;
    }

    private Game NewGame() => _fixture.Build<Game>()
        .With(g => g.Home, "Home United")
        .With(g => g.Away, "Away City")
        .With(g => g.ApiLeague, "league-alpha")
        .With(g => g.League, "League Alpha")
        .With(g => g.BBCHome, string.Empty)
        .With(g => g.BBCAway, string.Empty)
        .With(g => g.BBCLeague, string.Empty)
        .Create();

    private EnrichedStream HealthyRow(string channel, string cachedUrl)
    {
        var pageUrl = $"https://{channel.Replace(' ', '-').ToLowerInvariant()}.example.test/match.html";
        var stream = _fixture.Build<StreamModel>()
            .With(s => s.Url, pageUrl)
            .With(s => s.Channel, channel)
            .Create();
        return _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, stream)
            .With(e => e.ResolvedM3U8Url, cachedUrl)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, pageUrl)
            .Without(e => e.RequestHeaders)
            .Without(e => e.RewrittenSegments)
            .Create();
    }

    private void ArrangeCandidates(Game game, params EnrichedStream[] rows)
    {
        _fixture.Inject<IStreamSwitchingService>(_fixture.Create<StreamSwitchingService>());
        var coordinator = _fixture.GetMock<IStreamSelectionCoordinator>();
        coordinator.Setup(c => c.InitializeAsync(game, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var candidates = new List<StreamSelectionCandidate>();
        foreach (var row in rows)
            candidates.Add(_fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, row.Stream).Create());
        coordinator.Setup(c => c.GetOrderedCandidates()).Returns(candidates);
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns(() => YieldRows(rows));
    }

    private static async IAsyncEnumerable<EnrichedStream> YieldRows(EnrichedStream[] rows)
    {
        foreach (var row in rows)
        {
            await Task.Yield();
            yield return row;
        }
    }

    private sealed class Capture(List<StreamResolutionProgress> sink) : IObserver<StreamResolutionProgress>
    {
        public void OnNext(StreamResolutionProgress value) => sink.Add(value);
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }
}
