using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Client#248: while LocalService installs its browser it listens, answers <c>/health</c> with
/// <c>browserReady=false</c> and refuses <c>/play</c> and <c>/v2</c> with a retryable 503 and
/// <c>Retry-After</c>. That is the service's state, never a verdict on a stream: the row is deferred,
/// asked again after the header delay, and never failed, reported or dropped. An older service that
/// does not send the field behaves exactly as before.
/// </summary>
public class ServiceNotReadyTests
{
    private const string Endpoint = "http://10.0.0.4:5070";
    private const string Page = "https://streams.example.test/match";
    private const string RetryableBody = """{"error":"browser is still installing on this local-service; retry shortly","retryable":true,"browserReady":false}""";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    // ---- unit: the parser --------------------------------------------------------------------------

    [Theory]
    [InlineData(503, RetryableBody, 7, true, 7)]
    [InlineData(503, RetryableBody, null, true, 5)]
    [InlineData(503, """{"error":"x","retryable":true}""", null, true, 5)]
    [InlineData(503, """{"error":"x","browserReady":false}""", null, true, 5)]
    [InlineData(503, "not json", 3, true, 3)]
    [InlineData(503, RetryableBody, 600, true, 30)]
    [InlineData(503, RetryableBody, 0, true, 1)]
    [InlineData(503, """{"error":"vpn exit is offline"}""", null, false, 5)]
    [InlineData(503, """{"error":"x","retryable":false}""", null, false, 5)]
    [InlineData(500, RetryableBody, 7, false, 5)]
    [InlineData(200, RetryableBody, 7, false, 5)]
    public void TryDescribeNotReady_RecognisesOnlyARetryable503_AndBoundsTheWait(
        int status, string body, int? retryAfterSeconds, bool expected, int expectedSeconds)
    {
        // Arrange
        TimeSpan? header = retryAfterSeconds is { } s ? TimeSpan.FromSeconds(s) : null;

        // Act
        var result = LocalServicePlayFailure.TryDescribeNotReady(status, body, header, out var wait);

        // Assert
        Assert.Equal(expected, result);
        if (expected)
            Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), wait);
    }

    // ---- business rule: the service answers ---------------------------------------------------------

    [Fact]
    public async Task Play503WithRetryAfter_IsNotReadyWithTheHeaderDelay_NotANullVerdict()
    {
        // Arrange
        var service = CreateService((request, _) => Task.FromResult(IsPlay(request)
            ? NotReadyResponse(retryAfter: 7)
            : Json(HttpStatusCode.OK, """{"capabilities":[]}""")));

        // Act
        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => service.ResolveM3U8UrlAsync(Page));

        // Assert
        Assert.Equal(LocalServiceUnavailableReason.NotReady, ex.Reason);
        Assert.Equal(TimeSpan.FromSeconds(7), ex.RetryAfter);
        Assert.True(ex.IsRetryable);
    }

    [Fact]
    public async Task V2Mp503Retryable_IsNotReady_NotAServiceError()
    {
        // Arrange
        var service = CreateService((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/mp", StringComparison.Ordinal)
                ? NotReadyResponse(retryAfter: 4)
                : Json(HttpStatusCode.OK, """{"capabilities":["mp.chrome"]}""")));

        // Act
        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() =>
            service.ResolveM3U8UrlAsync(Page, playerStreamName: null, resolutionStrategy: "v2", source: "mp", CancellationToken.None));

        // Assert
        Assert.Equal(LocalServiceUnavailableReason.NotReady, ex.Reason);
        Assert.Equal(TimeSpan.FromSeconds(4), ex.RetryAfter);
    }

    [Fact]
    public async Task HealthSaysBrowserNotReady_NoPlayIsSent_UntilItIsReady()
    {
        // Arrange
        var plays = 0;
        var ready = false;
        var service = CreateService((request, _) =>
        {
            if (IsPlay(request))
            {
                Interlocked.Increment(ref plays);
                return Task.FromResult(Json(HttpStatusCode.OK, """{"url":"https://cdn.example.test/live.m3u8"}"""));
            }

            return Task.FromResult(Json(HttpStatusCode.OK, ready
                ? """{"capabilities":[],"browserReady":true}"""
                : """{"capabilities":[],"browserReady":false}"""));
        });
        Assert.True(await service.IsAvailableAsync());
        Assert.False(service.BrowserReady);

        // Act
        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => service.ResolveM3U8UrlAsync(Page));
        var playsWhileStarting = Volatile.Read(ref plays);
        ready = true;
        var resolved = await service.ResolveM3U8UrlAsync(Page);

        // Assert
        Assert.Equal(LocalServiceUnavailableReason.NotReady, ex.Reason);
        Assert.Equal(0, playsWhileStarting);
        Assert.Equal("https://cdn.example.test/live.m3u8", resolved?.Url);
        Assert.True(service.BrowserReady);
    }

    [Theory]
    [InlineData("""{"capabilities":[],"version":"1.2.3"}""")]
    [InlineData("""{"capabilities":[],"browserReady":"yes"}""")]
    public async Task HealthWithoutTheField_BehavesAsToday_PlayIsSent(string health)
    {
        // Arrange
        var plays = 0;
        var service = CreateService((request, _) =>
        {
            if (IsPlay(request))
            {
                Interlocked.Increment(ref plays);
                return Task.FromResult(Json(HttpStatusCode.OK, """{"url":"https://cdn.example.test/live.m3u8"}"""));
            }

            return Task.FromResult(Json(HttpStatusCode.OK, health));
        });
        await service.IsAvailableAsync();

        // Act
        var resolved = await service.ResolveM3U8UrlAsync(Page);

        // Assert
        Assert.Null(service.BrowserReady);
        Assert.Equal(1, plays);
        Assert.NotNull(resolved);
    }

    [Fact]
    public async Task PlainPlay503_WithoutTheRetryableMarkers_IsStillTheOldNullAnswer()
    {
        // Arrange
        var service = CreateService((request, _) => Task.FromResult(IsPlay(request)
            ? Json(HttpStatusCode.ServiceUnavailable, """{"error":"something else"}""")
            : Json(HttpStatusCode.OK, """{"capabilities":[]}""")));

        // Act
        var resolved = await service.ResolveM3U8UrlAsync(Page);

        // Assert
        Assert.Null(resolved);
    }

    // ---- business rule: the resolver and the orchestrator ------------------------------------------

    [Fact]
    public async Task Resolver_NotReady_WaitsTheHeaderDelayThenDefersWithoutFailingTheRow()
    {
        // Arrange
        var stream = CreateStream();
        var delays = new List<TimeSpan>();
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.SetupGet(s => s.UsesRemoteCompute).Returns(false);
        lan.Setup(s => s.ResolveM3U8UrlAsync(stream.Url, It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LocalServiceUnavailableException(LocalServiceUnavailableReason.NotReady, "starting")
            {
                RetryAfter = TimeSpan.FromSeconds(9),
            });
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        var sut = _fixture.Create<StreamResolver>();
        sut.DelayAsync = (d, _) =>
        {
            delays.Add(d);
            return Task.CompletedTask;
        };

        // Act
        var rows = new List<EnrichedStream>();
        await foreach (var row in sut.ResolveStreamsIncrementallyAsync([stream]))
            rows.Add(row);

        // Assert
        var only = Assert.Single(rows);
        Assert.Equal(StreamResolutionStatus.Deferred, only.Status);
        Assert.Equal(StreamDeferReason.ServiceNotReady, only.DeferReason);
        Assert.All(delays, d => Assert.Equal(TimeSpan.FromSeconds(9), d));
        Assert.Equal(StreamResolver.InfrastructureRetryDelays.Length, delays.Count);
    }

    [Fact]
    public async Task Orchestrator_RowsDeferredAsNotReady_SayTheServiceIsStarting_AndNothingIsReportedOrTested()
    {
        // Arrange
        var game = _fixture.Create<Game>();
        var stream = CreateStream();
        _fixture.GetMock<ILocalLanPlayService>().SetupGet(s => s.UsesRemoteCompute).Returns(false);
        _fixture.GetMock<ILocalLanPlayService>().SetupGet(s => s.LastRemoteComputeError).Returns((string?)null);
        _fixture.GetMock<ILocalLanPlayService>().Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns([_fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, stream).Create()]);
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(It.IsAny<List<StreamModel>>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns(() => Yield(new EnrichedStream
            {
                Stream = stream,
                Status = StreamResolutionStatus.Deferred,
                DeferReason = StreamDeferReason.ServiceNotReady,
            }));
        var reports = new List<StreamHealthReport>();
        _fixture.GetMock<IStreamHealthService>()
            .Setup(s => s.ReportHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<StreamHealthReport>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, StreamHealthReport, CancellationToken>((_, _, _, r, _) => reports.Add(r))
            .Returns(Task.CompletedTask);
        var statuses = new List<string>();
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.ProgressUpdated.Subscribe(new StatusCapture(statuses));

        // Act
        var outcome = await sut.StartAsync(game, _fixture.GetMock<IPlaybackLauncher>().Object);

        // Assert
        Assert.Contains(StreamResolutionOrchestrator.ServiceStartingStatus, statuses);
        Assert.Equal(StreamResolutionOrchestrator.ServiceStartingStatus, statuses[^1]);
        Assert.True(outcome.LocalServiceUnavailable);
        Assert.False(outcome.NoWorkingStreams);
        Assert.Equal(1, outcome.DeferredStreamCount);
        Assert.Empty(reports);
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private StreamModel CreateStream() =>
        _fixture.Build<StreamModel>().With(s => s.Url, "https://stream.example.test/1").With(s => s.Channel, "Channel North").Create();

    private static bool IsPlay(HttpRequestMessage request) =>
        request.RequestUri?.AbsolutePath.Contains("/play/", StringComparison.Ordinal) == true;

    private static HttpResponseMessage NotReadyResponse(int retryAfter)
    {
        var response = Json(HttpStatusCode.ServiceUnavailable, RetryableBody);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfter));
        return response;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static LocalLanPlayService CreateService(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> next)
    {
        var service = new LocalLanPlayService(
            new HttpClient(new ScriptHandler(next)),
            Options.Create(new GamesApiSettings
            {
                CallTimeoutSeconds = 5,
                MaxRetries = 0,
                RefreshSchedule = 60,
                M3U8CallTimeoutSeconds = 5,
            }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance);
        service.DiscoverOverrideForTests = _ => Task.FromResult<string?>(null);
        service.DelayAsync = (_, _) => Task.CompletedTask;
        service.EndpointsForTests.Remember(Endpoint, DateTimeOffset.UtcNow);
        return service;
    }

    private static async IAsyncEnumerable<EnrichedStream> Yield(params EnrichedStream[] streams)
    {
        foreach (var s in streams)
        {
            await Task.Yield();
            yield return s;
        }
    }

    private sealed class StatusCapture(List<string> statuses) : IObserver<StreamResolutionProgress>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(StreamResolutionProgress value) => statuses.Add(value.Status);
    }

    private sealed class ScriptHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            next(request, cancellationToken);
    }
}
