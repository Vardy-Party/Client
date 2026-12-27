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
    public async Task TheVerdictGoesAtOnce_AndTheSizeFollowsAsNeitherSuccessNorFailure()
    {
        // Arrange
        var health = Health(playlistBitrate: null);
        var sut = Sut(health, PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));

        // Act
        await sut.StartAsync(Game(), _fixture.GetMock<IPlaybackLauncher>().Object).WaitAsync(TimeSpan.FromSeconds(10));
        var beforeTheProbe = Reports();
        health.ProbedVideoWidth = 1280;
        health.ProbedVideoHeight = 720;
        health.EstimatedBitrate = 2500;
        _probe.SetResult();
        var reports = await Reports(2);

        // Assert
        var verdict = Assert.Single(beforeTheProbe);
        Assert.Equal("working", verdict.Status);
        Assert.Null(verdict.Resolution);
        Assert.Equal("unknown", reports[1].Status);
        Assert.Equal("1280x720", reports[1].Resolution);
        Assert.Equal(2500, reports[1].Bitrate);
        Assert.True(reports[1].PreStream);
        Assert.Equal(verdict.Timestamp, reports[1].Timestamp);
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
        var report = (await Reports(1))[0];

        // Assert
        Assert.Null(report.Resolution);
        Assert.Equal(3000, report.Bitrate);
    }

    [Fact]
    public async Task AProbeThatNeverFinishesSendsTheVerdictOnly()
    {
        // Arrange
        var sut = Sut(Health(playlistBitrate: 3000), PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        sut.SizeProbeReportWait = TimeSpan.FromMilliseconds(50);
        var stream = _fixture.Create<StreamModel>();

        // Act
        await sut.ReportHealthAsync(Game(), stream, "working", null, Health(playlistBitrate: 3000))
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal("working", Assert.Single(Reports()).Status);
    }

    [Fact]
    public async Task ASizeAlreadyInTheVerdictIsNotSentAgain()
    {
        // Arrange: the size is read, but the probe has not yet finished when the report is built.
        var health = Health(playlistBitrate: 3000);
        health.ProbedVideoWidth = 1280;
        health.ProbedVideoHeight = 720;
        var sut = Sut(health, PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        var reporting = sut.ReportHealthAsync(Game(), _fixture.Create<StreamModel>(), "working", null, health);

        // Act
        _probe.SetResult();
        await reporting.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        var sent = Assert.Single(Reports());
        Assert.Equal("1280x720", sent.Resolution);
        Assert.Equal(3000, sent.Bitrate);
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

    private async Task<List<StreamHealthReport>> Reports(int atLeast)
    {
        for (var step = 0; step < 500 && Reports().Count < atLeast; step++)
            await Task.Delay(10);
        return Reports();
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
