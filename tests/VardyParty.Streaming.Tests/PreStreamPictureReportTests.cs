using System;
using System.Collections.Generic;
using System.Linq;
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

/// <summary>Business rules (#418): what a check before playback tells the API about the picture.</summary>
public class PreStreamPictureReportTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly List<StreamHealthReport> _reports = [];
    private readonly TaskCompletionSource _probe = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task TheVerdictAndPlaybackDoNotWaitForThePictureSize()
    {
        // Arrange
        var health = Health(playlistBitrate: null);
        var sut = Sut(health, PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));

        // Act
        await sut.StartAsync(Game(), _fixture.GetMock<IPlaybackLauncher>().Object).WaitAsync(TimeSpan.FromSeconds(10));
        var sentBeforeTheProbe = Reports().Count;
        health.ProbedVideoWidth = 1280;
        health.ProbedVideoHeight = 720;
        health.EstimatedBitrate = 2500;
        _probe.SetResult();
        var report = await FirstReport();

        // Assert
        Assert.Equal(0, sentBeforeTheProbe);
        Assert.Equal("working", report.Status);
        Assert.Equal("1280x720", report.Resolution);
        Assert.Equal(2500, report.Bitrate);
        Assert.True(report.PreStream);
    }

    [Fact]
    public async Task ThePlaylistResolutionIsNeverReportedAsTheSize_ItsBandwidthStillIs()
    {
        // Arrange: the probe read no size.
        var health = Health(playlistBitrate: 3000);
        health.EstimatedBitrate = 100;
        _probe.SetResult();
        var sut = Sut(health, PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));

        // Act
        await sut.StartAsync(Game(), _fixture.GetMock<IPlaybackLauncher>().Object).WaitAsync(TimeSpan.FromSeconds(10));
        var report = await FirstReport();

        // Assert
        Assert.Null(report.Resolution);
        Assert.Equal(3000, report.Bitrate);
    }

    [Fact]
    public async Task AProbeThatNeverFinishesStillSendsTheVerdict()
    {
        // Arrange
        var sut = Sut(Health(playlistBitrate: null), PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        sut.SizeProbeReportWait = TimeSpan.FromMilliseconds(50);

        // Act
        await sut.StartAsync(Game(), _fixture.GetMock<IPlaybackLauncher>().Object).WaitAsync(TimeSpan.FromSeconds(10));
        var report = await FirstReport();

        // Assert
        Assert.Equal("working", report.Status);
        Assert.Null(report.Resolution);
    }

    [Fact]
    public async Task AFailureForTheSameStreamGoesAfterTheWorkingReportThatWasWaiting()
    {
        // Arrange: a working verdict is still waiting for its size.
        var health = Health(playlistBitrate: null);
        var sut = Sut(health, PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        var game = Game();
        var stream = _fixture.Build<StreamModel>().With(s => s.Url, "https://pages.example.test/match").Create();
        var working = sut.ReportHealthAsync(game, stream, "working", null, health);
        var sentWhileWaiting = Reports().Count;

        // Act
        await sut.ReportHealthAsync(game, stream, "failed", "gone", health);
        await working.WaitAsync(TimeSpan.FromSeconds(5));
        var reports = Reports();

        // Assert
        Assert.Equal(0, sentWhileWaiting);
        Assert.Equal(["working", "failed"], reports.Select(r => r.Status));
        Assert.Null(reports[1].PreStream);
        Assert.True(reports[0].Timestamp <= reports[1].Timestamp);
    }

    private Game Game() => _fixture.Build<Game>()
        .With(g => g.Start, DateTime.UtcNow.AddMinutes(-10))
        .With(g => g.IsFinished, true)
        .Create();

    private StreamHealth Health(int? playlistBitrate) => new()
    {
        Status = StreamHealthStatus.Healthy,
        Resolution = "640x360",
        Bitrate = playlistBitrate,
        WhenBitstreamSizeProbed = _probe.Task
    };

    private StreamResolutionOrchestrator Sut(StreamHealth health, PlaybackResult playback)
    {
        var stream = _fixture.Build<StreamModel>().With(s => s.Url, "https://pages.example.test/match").Create();
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, stream).Create()
            });
        _fixture.Inject<IStreamSwitchingService>(new StreamSwitchingService());
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(It.IsAny<List<StreamModel>>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns(() => Yield(new EnrichedStream
            {
                Stream = stream,
                Status = StreamResolutionStatus.Healthy,
                ResolvedM3U8Url = "https://cdn.example.test/a.m3u8",
                Referer = stream.Url,
                Health = health
            }));
        _fixture.GetMock<IStreamHealthService>()
            .Setup(s => s.ReportHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<StreamHealthReport>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, StreamHealthReport, CancellationToken>((_, _, _, report, _) =>
            {
                lock (_reports)
                    _reports.Add(report);
            })
            .Returns(Task.CompletedTask);
        _fixture.GetMock<IPlaybackLauncher>()
            .Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<Func<Task>?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .ReturnsAsync(playback);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = async (_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
        };
        return sut;
    }

    private List<StreamHealthReport> Reports()
    {
        lock (_reports)
            return _reports.ToList();
    }

    private async Task<StreamHealthReport> FirstReport()
    {
        for (var step = 0; step < 500 && Reports().Count == 0; step++)
            await Task.Delay(10);
        return Reports()[0];
    }

    private static async IAsyncEnumerable<EnrichedStream> Yield(params EnrichedStream[] streams)
    {
        foreach (var s in streams)
        {
            await Task.Yield();
            yield return s;
        }
    }
}
