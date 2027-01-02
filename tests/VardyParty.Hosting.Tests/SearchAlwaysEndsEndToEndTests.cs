using System;
using System.Collections.Generic;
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
/// Real resolver, pool and orchestrator (Client#557): the game ends while it is watched, the player gives up,
/// and the last background wait ends just as the search is about to sleep. The search still ends.
/// </summary>
public class SearchAlwaysEndsEndToEndTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task AGiveUpAfterTheGameIsOver_EndsTheSearch()
    {
        // Arrange
        var kickOff = new DateTime(2026, 11, 27, 19, 0, 0, DateTimeKind.Utc);
        var game = _fixture.Build<Game>().With(g => g.Start, kickOff).With(g => g.IsFinished, false).Create();
        var page = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://pages.example.test/match")
            .With(s => s.Channel, "Channel North")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.PlayerStreams, [])
            .With(s => s.StreamStatus, string.Empty)
            .Create();
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, page).Create()
            });
        _fixture.Inject<IStreamSwitchingService>(new StreamSwitchingService());
        var answer = _fixture.Build<M3U8Response>()
            .With(r => r.Url, "https://cdn.example.test/a.m3u8")
            .With(r => r.RequestHeaders, (Dictionary<string, string>?)null)
            .With(r => r.RewrittenSegments, (List<string>?)null)
            .Create();
        var play = _fixture.GetMock<ILocalLanPlayService>();
        play.Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        play.SetupGet(x => x.UsesRemoteCompute).Returns(false);
        play.SetupGet(x => x.LastRemoteComputeError).Returns((string?)null);
        play.Setup(x => x.ResolveM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(answer);
        var healthy = _fixture.Build<StreamHealth>().With(h => h.Status, StreamHealthStatus.Healthy).Create();
        var checker = _fixture.GetMock<IStreamHealthChecker>();
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<StreamHealthProbe?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        _fixture.Inject<IStreamResolver>(_fixture.Create<StreamResolver>());
        var playing = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(playing.Task);
        var over = false;
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => Volatile.Read(ref over)
            ? kickOff + CdnReachabilityPolicy.MaxLiveWindow + TimeSpan.FromMinutes(1)
            : kickOff.AddMinutes(50);
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        var sweep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sweeping = new ManualResetEventSlim();
        sut.LiveRefreshDelayAsync = (_, _) =>
        {
            sweeping.Set();
            return sweep.Task;
        };
        var released = false;
        sut.BeforeDroppedWatchSleeps = others =>
        {
            if (!playing.Task.IsCompleted)
            {
                sweeping.Wait(TimeSpan.FromSeconds(20));
                Volatile.Write(ref over, true);
                playing.TrySetResult(PlaybackResult.Completed($"{PlaybackCloseReasons.CdnUnreachable}: refused"));
                return;
            }

            if (released)
                return;
            released = true;
            sweep.TrySetResult();
            others.Wait(TimeSpan.FromSeconds(20));
        };

        // Act
        var run = Task.Run(() => sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object));
        var ended = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(40))) == run;

        // Assert
        Assert.True(ended, "The search never ended");
        Assert.True(released);
        Assert.Equal(1, (await run).CdnUnreachableStreamCount);
    }
}
