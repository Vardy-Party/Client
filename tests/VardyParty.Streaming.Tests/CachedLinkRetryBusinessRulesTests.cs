using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming.Tests;

/// <summary>Business rule (Client#541): the one fresh retry of a failed cached link never reopens a tried channel.</summary>
public class CachedLinkRetryBusinessRulesTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private EnrichedStream Row(string name) => new()
    {
        Stream = _fixture.Build<StreamModel>()
            .With(s => s.Url, $"https://streams.example.test/{name}")
            .With(s => s.Channel, name)
            .Create(),
        Status = StreamResolutionStatus.Healthy,
        ResolvedM3U8Url = $"https://cdn.example.test/{name}/index.m3u8",
        Referer = $"https://streams.example.test/{name}"
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedSession_AsksItsFirstChannelAgain_OnlyWhileThatChannelIsUntried(bool tried)
    {
        // Arrange: the session opens north on its cached link, moves to south, then fails.
        var north = Row("north");
        var south = Row("south");
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.SetupGet(s => s.UsesRemoteCompute).Returns(false);
        lan.SetupGet(s => s.LastRemoteComputeError).Returns((string?)null);
        lan.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var renewed = _fixture.Build<M3U8Response>()
            .With(r => r.Url, "https://cdn.example.test/renewed/index.m3u8")
            .With(r => r.RequestHeaders, (Dictionary<string, string>?)null)
            .With(r => r.RewrittenSegments, (List<string>?)null)
            .Create();
        lan.Setup(s => s.ResolveM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(renewed);
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(renewed);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns([
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, north.Stream).Create(),
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, south.Stream).Create()
            ]);
        var pool = new StreamSwitchingService();
        _fixture.Inject<IStreamSwitchingService>(pool);
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(It.IsAny<List<StreamModel>>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns(() => Yield(north, south));
        var first = north.ResolvedM3U8Url;
        var opened = new List<string>();
        _fixture.GetMock<IPlaybackLauncher>()
            .Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<Func<Task>?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(async (string url, string _, string _, Func<Task>? _, string? _, string? _, string? _,
                IReadOnlyDictionary<string, string>? _) =>
            {
                lock (opened)
                    opened.Add(url);
                if (url != first || opened.Count > 1)
                    return PlaybackResult.Completed(PlaybackCloseReasons.UserClosed);
                // Both rows are listed before the session moves.
                for (var step = 0; step < 500 && pool.GetHealthyStreams().Count < 2; step++)
                    await Task.Delay(10);
                pool.SwitchToRow(south);
                if (tried)
                    pool.MarkTriedInCycle(north, null, "Couldn't switch");
                return PlaybackResult.Completed("Playback failed", true);
            });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => new DateTime(2026, 11, 27, 20, 0, 0, DateTimeKind.Utc);
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        var game = _fixture.Build<Game>()
            .With(g => g.Start, new DateTime(2026, 11, 27, 19, 30, 0, DateTimeKind.Utc))
            .With(g => g.IsFinished, false)
            .Create();

        // Act
        await sut.StartAsync(game, _fixture.GetMock<IPlaybackLauncher>().Object).WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(!tried, opened.Skip(1).Contains(renewed.Url));
    }

    private static async IAsyncEnumerable<EnrichedStream> Yield(params EnrichedStream[] rows)
    {
        foreach (var row in rows)
        {
            await Task.Yield();
            yield return row;
        }
    }
}
