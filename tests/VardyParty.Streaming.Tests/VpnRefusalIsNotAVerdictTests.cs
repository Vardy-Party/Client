using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
/// Business rule: when this Client wants VPN and LocalService has no live exit it answers every
/// /play, /v2 and /mp with 503 and a JSON error ("vpn exit is offline", "no vpn profile on this
/// local-service", "vpn egress not verified"). That says nothing about the stream. It is never a
/// verdict: the row is Deferred, never Failed, never reported, never counted as tested, and the
/// walk stops after the first refusal instead of asking 74 more times.
/// </summary>
public class VpnRefusalIsNotAVerdictTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    // ---------- unit: classification ----------

    [Theory]
    [InlineData(503, "{\"error\":\"vpn exit is offline\"}", true)]
    [InlineData(503, "{\"error\":\"no vpn profile on this local-service\"}", true)]
    [InlineData(503, "{\"error\":\"vpn egress not verified\",\"detail\":\"timeout\"}", true)]
    [InlineData(503, "{\"error\":\"VPN EXIT IS OFFLINE\"}", true)]
    [InlineData(503, "{\"error\":\"something else broke\"}", false)]
    [InlineData(500, "{\"error\":\"vpn exit is offline\"}", false)]
    [InlineData(404, "{\"error\":\"vpn exit is offline\"}", false)]
    [InlineData(503, "", false)]
    [InlineData(503, "not json", false)]
    public void TryDescribeVpnRefusal_OnlyA503WithTheKnownErrorText(int status, string body, bool expected)
    {
        // Arrange
        // (inline data)

        // Act
        var actual = LocalServicePlayFailure.TryDescribeVpnRefusal(status, body, out var reason);

        // Assert
        Assert.Equal(expected, actual);
        Assert.Equal(expected, !string.IsNullOrEmpty(reason));
    }

    [Theory]
    [InlineData("vpn exit is offline", true)]
    [InlineData("no vpn profile on this local-service", true)]
    [InlineData("vpn egress not verified", true)]
    [InlineData("page.goto failed", false)]
    [InlineData(null, false)]
    public void TryMatchVpnRefusalError_MatchesTheThreeTexts(string? error, bool expected)
    {
        // Arrange
        // (inline data)

        // Act
        var actual = LocalServicePlayFailure.TryMatchVpnRefusalError(error, out _);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void VpnRefused_IsNeverRetryable()
    {
        // Arrange
        var ex = new LocalServiceUnavailableException(LocalServiceUnavailableReason.VpnRefused, "refused");

        // Act
        var retryable = ex.IsRetryable;

        // Assert
        Assert.False(retryable);
    }

    // ---------- LocalLanPlayService ----------

    [Fact]
    public async Task LocalService_Play503VpnExitOffline_ThrowsVpnRefused_NotANullVerdict()
    {
        // Arrange
        var service = CreateLan(Json(HttpStatusCode.ServiceUnavailable, "{\"error\":\"vpn exit is offline\"}"));

        // Act
        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(
            () => service.ResolveM3U8UrlAsync("https://streams.example.test/match"));

        // Assert
        Assert.Equal(LocalServiceUnavailableReason.VpnRefused, ex.Reason);
        Assert.False(ex.IsRetryable);
    }

    [Fact]
    public async Task LocalService_Play503WithAnotherError_IsNotAVpnRefusal()
    {
        // Arrange
        var service = CreateLan(Json(HttpStatusCode.ServiceUnavailable, "{\"error\":\"busy\"}"));

        // Act
        var outcome = await Record.ExceptionAsync(() => service.ResolveM3U8UrlAsync("https://streams.example.test/match"));

        // Assert
        Assert.False(outcome is LocalServiceUnavailableException { Reason: LocalServiceUnavailableReason.VpnRefused });
    }

    [Fact]
    public async Task V2Harvest_ErrorEvent503VpnExitOffline_FailsAsVpnRefused_NotAMiss()
    {
        // Arrange
        var harvest = new V2HarvestSession();

        // Act
        harvest.Apply(new V2PlayEvent { Type = "error", StatusCode = 503, Error = "vpn exit is offline" });

        // Assert
        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => harvest.WaitForAsync("Chip A", CancellationToken.None));
        Assert.Equal(LocalServiceUnavailableReason.VpnRefused, ex.Reason);
        Assert.False(ex.IsRetryable);
    }

    // ---------- resolver ----------

    [Fact]
    public async Task Resolver_VpnRefused_IsDeferredNeverFailed()
    {
        // Arrange
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.SetupGet(s => s.UsesRemoteCompute).Returns(false);
        lan.SetupGet(s => s.LastRemoteComputeError).Returns((string?)null);
        lan.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        var stream = CreateStream(1);
        lan.Setup(s => s.ResolveM3U8UrlAsync(stream.Url, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LocalServiceUnavailableException(LocalServiceUnavailableReason.VpnRefused, "VPN is on but LocalService has no exit"));
        var resolver = _fixture.Create<StreamResolver>();
        resolver.DelayAsync = (_, _) => Task.CompletedTask;

        // Act
        var rows = new List<EnrichedStream>();
        await foreach (var row in resolver.ResolveStreamsIncrementallyAsync([stream]))
            rows.Add(row);

        // Assert
        var only = Assert.Single(rows);
        Assert.Equal(StreamResolutionStatus.Deferred, only.Status);
        Assert.Equal(StreamDeferReason.VpnRefused, only.DeferReason);
    }

    // ---------- scenario: 74 candidates, every one refused ----------

    [Fact]
    public async Task Orchestrator_74CandidatesAllRefusedByAVpnlessService_NoneTested_NoneDead_NothingReported_WalkStopsAtTheFirst()
    {
        // Arrange
        var streams = Enumerable.Range(1, 74).Select(CreateStream).ToArray();
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.SetupGet(s => s.UsesRemoteCompute).Returns(false);
        lan.SetupGet(s => s.LastRemoteComputeError).Returns((string?)null);
        lan.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(streams.Select(s => _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, s).Create()).ToList());
        _fixture.Inject<IStreamSwitchingService>(_fixture.Create<StreamSwitchingService>());
        var pulled = 0;
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(It.IsAny<List<StreamModel>>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> all, int _, CancellationToken _, Action<int>? _) => Refused(all, () => Interlocked.Increment(ref pulled)));
        var reports = new List<StreamHealthReport>();
        _fixture.GetMock<IStreamHealthService>()
            .Setup(s => s.ReportHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<StreamHealthReport>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, StreamHealthReport, CancellationToken>((_, _, _, r, _) => { lock (reports) reports.Add(r); })
            .Returns(Task.CompletedTask);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = async (_, ct) => { ct.ThrowIfCancellationRequested(); await Task.Yield(); };
        sut.CdnRecheckDelayAsync = (_, _) => Task.CompletedTask;
        var progress = new List<StreamResolutionProgress>();
        using var sub = sut.ProgressUpdated.Subscribe(p => { lock (progress) progress.Add(p); });
        var game = _fixture.Build<Game>().With(g => g.IsFinished, true).Create();

        // Act
        var outcome = await sut.StartAsync(game, _fixture.GetMock<IPlaybackLauncher>().Object);

        // Assert
        Assert.True(outcome.VpnRefused);
        Assert.False(outcome.LocalServiceUnavailable);
        Assert.Equal(74, outcome.DeferredStreamCount);
        // the first pass and each of the two re-queue passes stop at their first refused row
        Assert.Equal(1 + StreamResolutionOrchestrator.DeferredRequeueDelays.Length, pulled);
        lock (reports) Assert.Empty(reports);
        lock (progress)
        {
            Assert.All(progress, p => Assert.Equal(0, p.StreamsTested));
            Assert.Contains(progress, p => p.Status == StreamResolutionOrchestrator.VpnRefusedStatus);
        }
    }

    // ---------- Client#303: only the last pass says how the search ended ----------

    [Theory]
    [InlineData(StreamDeferReason.VpnRefused, StreamDeferReason.LocalService, false)]
    [InlineData(StreamDeferReason.LocalService, StreamDeferReason.VpnRefused, true)]
    public async Task Orchestrator_TheOutcomeComesFromTheLastPass_NotAnEarlierRefusal(
        StreamDeferReason firstPass, StreamDeferReason laterPasses, bool vpnRefused)
    {
        // Arrange
        var streams = Enumerable.Range(1, 3).Select(CreateStream).ToArray();
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.SetupGet(s => s.UsesRemoteCompute).Returns(false);
        lan.SetupGet(s => s.LastRemoteComputeError).Returns((string?)null);
        lan.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(streams.Select(s => _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, s).Create()).ToList());
        _fixture.Inject<IStreamSwitchingService>(_fixture.Create<StreamSwitchingService>());
        var passes = 0;
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(It.IsAny<List<StreamModel>>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> all, int _, CancellationToken _, Action<int>? _) =>
                Deferred(all, Interlocked.Increment(ref passes) == 1 ? firstPass : laterPasses));
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = async (_, ct) => { ct.ThrowIfCancellationRequested(); await Task.Yield(); };
        sut.CdnRecheckDelayAsync = (_, _) => Task.CompletedTask;
        var game = _fixture.Build<Game>().With(g => g.IsFinished, true).Create();

        // Act
        var outcome = await sut.StartAsync(game, _fixture.GetMock<IPlaybackLauncher>().Object);

        // Assert
        Assert.Equal(vpnRefused, outcome.VpnRefused);
        Assert.Equal(!vpnRefused, outcome.LocalServiceUnavailable);
    }

    [Fact]
    public async Task Search_RefusedWhileTheExitWasConnecting_ThenTimedOut_SaysTheServiceHasNotAnswered()
    {
        // Arrange: the real resolver and orchestrator; only the local service is scripted.
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.SetupGet(s => s.UsesRemoteCompute).Returns(false);
        lan.SetupGet(s => s.LastRemoteComputeError).Returns((string?)null);
        lan.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        var stream = CreateStream(1);
        var asks = 0;
        lan.Setup(s => s.ResolveM3U8UrlAsync(stream.Url, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns(() => throw new LocalServiceUnavailableException(
                Interlocked.Increment(ref asks) == 1
                    ? LocalServiceUnavailableReason.VpnRefused
                    : LocalServiceUnavailableReason.CallTimeout,
                "no answer"));
        var resolver = _fixture.Create<StreamResolver>();
        resolver.DelayAsync = (_, _) => Task.CompletedTask;
        _fixture.Inject<IStreamResolver>(resolver);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns([_fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, stream).Create()]);
        _fixture.Inject<IStreamSwitchingService>(_fixture.Create<StreamSwitchingService>());
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = async (_, ct) => { ct.ThrowIfCancellationRequested(); await Task.Yield(); };
        sut.CdnRecheckDelayAsync = (_, _) => Task.CompletedTask;
        var game = _fixture.Build<Game>().With(g => g.IsFinished, true).Create();

        // Act
        var outcome = await sut.StartAsync(game, _fixture.GetMock<IPlaybackLauncher>().Object);

        // Assert
        Assert.True(asks > 1);
        Assert.False(outcome.VpnRefused);
        // The service answers its health check, so a timed-out ask is slow, not unavailable (Client#432).
        Assert.True(outcome.LocalServiceSlow);
        Assert.False(outcome.LocalServiceUnavailable);
    }

    // ---------- helpers ----------

    private static async IAsyncEnumerable<EnrichedStream> Deferred(List<StreamModel> all, StreamDeferReason reason)
    {
        foreach (var s in all)
        {
            await Task.Yield();
            yield return new EnrichedStream { Stream = s, Status = StreamResolutionStatus.Deferred, DeferReason = reason };
        }
    }

    private StreamModel CreateStream(int n) =>
        _fixture.Build<StreamModel>().With(s => s.Url, $"https://streams.example.test/{n}").With(s => s.Channel, $"lshls {n}").Create();

    private static async IAsyncEnumerable<EnrichedStream> Refused(List<StreamModel> all, Action pulledOne)
    {
        foreach (var s in all)
        {
            await Task.Yield();
            pulledOne();
            yield return new EnrichedStream
            {
                Stream = s,
                Status = StreamResolutionStatus.Deferred,
                DeferReason = StreamDeferReason.VpnRefused,
                ErrorMessage = "VPN is on but LocalService has no exit (vpn exit is offline)"
            };
        }
    }

    private static LocalLanPlayService CreateLan(HttpResponseMessage playResponse)
    {
        var service = new LocalLanPlayService(
            new HttpClient(new ScriptHandler((request, _) =>
                request.RequestUri?.AbsolutePath.Contains("/play/", StringComparison.Ordinal) == true
                    ? Task.FromResult(playResponse)
                    : Task.FromResult(Json(HttpStatusCode.OK, "{}")))),
            Options.Create(new GamesApiSettings
            {
                CallTimeoutSeconds = 5,
                MaxRetries = 0,
                RefreshSchedule = 60,
                M3U8CallTimeoutSeconds = 5
            }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance);
        service.DiscoverOverrideForTests = _ => Task.FromResult<string?>(null);
        service.DelayAsync = (_, _) => Task.CompletedTask;
        service.EndpointsForTests.Remember("http://10.0.0.4:5070", DateTimeOffset.UtcNow);
        return service;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class ScriptHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            next(request, cancellationToken);
    }
}
