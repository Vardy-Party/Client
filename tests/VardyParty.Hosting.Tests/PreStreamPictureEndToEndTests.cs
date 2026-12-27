using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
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

namespace VardyParty.Hosting.Tests;

/// <summary>Real checker, resolver, orchestrator and health service: what the API is posted (#418).</summary>
public class PreStreamPictureEndToEndTests
{
    private const string Manifest = "http://cdn.example.test/live.m3u8";
    private const string Segment = "http://cdn.example.test/seg.ts";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task APlayedMatchPostsTheMeasuredSizeAndBitrateBeforePlayback_NotThePlaylistResolution()
    {
        // Arrange: a playlist with no RESOLUTION line and a 720p segment of four seconds.
        var segment = new byte[1_000_000];
        Sps720p().CopyTo(segment, 0);
        var posts = new ConcurrentQueue<string>();
        var web = new HttpClient(new Handler(async request =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Post)
            {
                posts.Enqueue(await request.Content!.ReadAsStringAsync());
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (url == Manifest)
                return Ok(Encoding.UTF8.GetBytes("#EXTM3U\n#EXTINF:4,\nseg.ts\n"), "application/vnd.apple.mpegurl");
            return url == Segment
                ? Ok(segment, "video/mp2t")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var game = _fixture.Build<Game>()
            .With(g => g.Start, DateTime.UtcNow.AddMinutes(-10))
            .With(g => g.IsFinished, true)
            .Create();
        var page = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://pages.example.test/match")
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
            .With(r => r.Url, Manifest)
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
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        _fixture.Inject<IStreamHealthChecker>(new StreamHealthChecker(web,
            NullLogger<StreamHealthChecker>.Instance,
            Options.Create(new StreamHealthSettings
            {
                ManifestTimeoutSeconds = 5,
                SegmentTimeoutSeconds = 5,
                MaxParallelStreams = 2
            })));
        _fixture.GetMock<IStreamHealthDataCollectionPreferencesStore>()
            .Setup(s => s.LoadStreamHealthDataCollectionEnabled())
            .Returns(true);
        _fixture.Inject<IStreamHealthService>(new StreamHealthService(web,
            Options.Create(_fixture.Build<APISettings>().With(a => a.HeadlessBaseUrl, "https://api.example.test").Create()),
            _fixture.GetMock<IStreamHealthDataCollectionPreferencesStore>().Object,
            NullLogger<StreamHealthService>.Instance));
        _fixture.Inject<IStreamResolver>(_fixture.Create<StreamResolver>());
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .ReturnsAsync(PlaybackResult.Completed("User closed"));
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = async (_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
        };

        // Act
        await sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object)
            .WaitAsync(TimeSpan.FromSeconds(20));
        for (var step = 0; step < 500 && !posts.Any(HasSize); step++)
            await Task.Delay(20);

        // Assert: the verdict first; the size with it, or after it in a report that is neither.
        var sent = posts.Select(json => JsonDocument.Parse(json).RootElement).ToList();
        Assert.Equal("working", sent[0].GetProperty("status").GetString());
        var picture = Assert.Single(sent, report => report.TryGetProperty("resolution", out _));
        Assert.Equal("1280x720", picture.GetProperty("resolution").GetString());
        Assert.True(picture.GetProperty("preStream").GetBoolean());
        // The estimate is sent once: with the verdict, or with the size that follows it.
        var estimate = Assert.Single(sent, report => report.TryGetProperty("bitrate", out _));
        Assert.Equal(2000, estimate.GetProperty("bitrate").GetInt32());
        Assert.Single(sent, report => report.GetProperty("status").GetString() == "working");
    }

    private static bool HasSize(string json) => json.Contains("\"resolution\"", StringComparison.Ordinal);

    // Annex B start code and a 1280x720 baseline sequence parameter set.
    private static byte[] Sps720p() => Convert.FromHexString("000000016742001EF402802DC8");

    private static HttpResponseMessage Ok(byte[] body, string type) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(body)
        {
            Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type) }
        }
    };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            next(request);
    }
}
