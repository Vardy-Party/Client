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
using Xunit;
using VardyParty.Streaming;
using VardyParty.TestSupport;

namespace VardyParty.Streaming.Tests;

public class RefererHandlingTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void Apply_CopiesTheRouteTheResponseWasMintedUnder(bool? resolvedUnderVpn)
    {
        // Arrange
        var row = _fixture.Build<EnrichedStream>()
            .With(r => r.ResolvedUnderVpn, resolvedUnderVpn is null ? true : !resolvedUnderVpn)
            .Create();
        var response = _fixture.Build<M3U8Response>()
            .With(r => r.Url, "https://cdn.example.test/playlist.m3u8")
            .With(r => r.ResolvedUnderVpn, resolvedUnderVpn)
            .Create();

        // Act
        EnrichedStreamM3U8Apply.Apply(row, response);

        // Assert
        Assert.Equal(resolvedUnderVpn, row.ResolvedUnderVpn);
    }

    [Fact]
    public async Task ResolveStreams_RefererSoak_ProbesWithSoakAndKeepsPlayReferer()
    {
        // Arrange — Referer soak probes WITH headers (not bare); row still gets play Referer.
        var stream = _fixture.Build<Stream>()
            .With(s => s.Url, "http://source.example/stream1")
            .With(s => s.Channel, "C1")
            .Create();
        var m3u8Resp = _fixture.Build<M3U8Response>()
            .With(r => r.Url, "https://cdn.example.test/playlist.m3u8")
            .With(r => r.RequestHeaders, new Dictionary<string, string>
            {
                ["referer"] = "https://player.example.test/player.html"
            })
            .With(r => r.RewrittenSegments, (List<string>?)null)
            .Create();

        var healthChecker = new CapturingHealthChecker();
        var localLanPlayService = _fixture.GetMock<ILocalLanPlayService>();
        localLanPlayService
            .Setup(s => s.ResolveM3U8UrlAsync(
                stream.Url,
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(m3u8Resp);

        var resolver = new StreamResolver(
            healthChecker,
            localLanPlayService.Object,
            new VardyParty.LocalService.V2.V2PlaybackTransportPlugin(),
            NullLogger<StreamResolver>.Instance);

        // Act
        var list = new List<EnrichedStream>();
        await foreach (var es in resolver.ResolveStreamsIncrementallyAsync([stream]))
        {
            list.Add(es);
        }

        // Assert
        Assert.Single(list);
        Assert.Equal("https://cdn.example.test/playlist.m3u8", healthChecker.CapturedM3U8);
        Assert.NotNull(healthChecker.CapturedProbe);
        Assert.Equal("https://player.example.test/player.html", list[0].Referer);
        Assert.Equal(StreamHealthStatus.Healthy, list[0].Health!.Status);
    }

    [Fact]
    public async Task ResolveStreams_WithoutSoak_PassesFallbackRefererToHealthChecker()
    {
        // Arrange — no Cookie/Referer/Origin soak → Client CDN probe runs with page URL fallback.
        var stream = _fixture.Build<Stream>()
            .With(s => s.Url, "http://source.example/stream1")
            .With(s => s.Channel, "C1")
            .Create();
        var m3u8Resp = _fixture.Build<M3U8Response>()
            .With(r => r.Url, "https://cdn.example.test/playlist.m3u8")
            .With(r => r.RequestHeaders, new Dictionary<string, string>
            {
                ["user-agent"] = "TestAgent/1.0"
            })
            .With(r => r.RewrittenSegments, (List<string>?)null)
            .Create();

        var healthChecker = new CapturingHealthChecker();
        var localLanPlayService = _fixture.GetMock<ILocalLanPlayService>();
        localLanPlayService
            .Setup(s => s.ResolveM3U8UrlAsync(
                stream.Url,
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(m3u8Resp);

        var resolver = new StreamResolver(
            healthChecker,
            localLanPlayService.Object,
            new VardyParty.LocalService.V2.V2PlaybackTransportPlugin(),
            NullLogger<StreamResolver>.Instance);

        // Act
        var list = new List<EnrichedStream>();
        await foreach (var es in resolver.ResolveStreamsIncrementallyAsync([stream]))
        {
            list.Add(es);
        }

        // Assert
        Assert.Single(list);
        Assert.Equal(stream.Url, healthChecker.CapturedReferer);
        Assert.Equal("https://cdn.example.test/playlist.m3u8", healthChecker.CapturedM3U8);
        Assert.Equal(stream.Url, list[0].Referer);
    }

    [Fact]
    public async Task CheckStreamHealth_UsesRefererForManifestAndSegmentRequests()
    {
        // Arrange
        var handler = new FakeHttpHandler();
        var http = new HttpClient(handler);

        // ReSharper disable once InconsistentNaming
        var m3u8Url = "https://cdn.example.test/playlist.m3u8";
        var segmentUrl = "https://cdn.example.test/segment.ts";

        var manifest = "#EXTM3U\n#EXTINF:10,\n" + segmentUrl;

        handler.AddResponse(m3u8Url, new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(manifest, Encoding.UTF8, "application/vnd.apple.mpegurl")
        });

        handler.AddResponse($"HEAD:{segmentUrl}", new HttpResponseMessage(HttpStatusCode.OK));

        var streamHealthSettings = _fixture.Create<StreamHealthSettings>();

        var checker = new StreamHealthChecker(http, NullLogger<StreamHealthChecker>.Instance,
            Options.Create(streamHealthSettings));

        var referer = "https://page.example/play/stream1";

        // Act
        var health = await checker.CheckStreamHealthAsync(m3u8Url, referer);
        // Healthy starts the background bitstream-size probe; wait so its requests are covered too.
        await health.WhenBitstreamSizeProbed.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(StreamHealthStatus.Healthy, health.Status);

        var manifestRequests = handler.Requests
            .Where(r => string.Equals(r.RequestUri?.ToString(), m3u8Url, StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(manifestRequests);
        foreach (var req in manifestRequests)
        {
            Assert.True(req.Headers.Referrer != null && req.Headers.Referrer.ToString() == referer,
                "Manifest request missing referer header");
        }

        var headReq =
            handler.Requests.FirstOrDefault(r => r.Method == HttpMethod.Head && r.RequestUri?.ToString() == segmentUrl);
        Assert.NotNull(headReq);
        Assert.True(headReq.Headers.Referrer != null && headReq.Headers.Referrer.ToString() == referer,
            "Segment HEAD missing referer header");
    }


    [Fact]
    public async Task ResolveStreams_ChromeErrorReferer_FallsBackToPageUrl()
    {
        // Arrange — LocalService forwarded chrome-error:// after a failed scrape frame.
        var stream = _fixture.Build<Stream>()
            .With(s => s.Url, "https://live2.example.test/Home-United-vs-Away-City/80909")
            .With(s => s.Channel, "C1")
            .Create();
        var m3u8Resp = _fixture.Build<M3U8Response>()
            .With(r => r.Url, "https://cdn.example.test/playlist.m3u8")
            .With(r => r.RequestHeaders, new Dictionary<string, string>
            {
                ["referer"] = "chrome-error://chromewebdata/",
                ["origin"] = "chrome-error://chromewebdata"
            })
            .With(r => r.RewrittenSegments, (List<string>?)null)
            .Create();

        var healthChecker = new CapturingHealthChecker();
        var localLanPlayService = _fixture.GetMock<ILocalLanPlayService>();
        localLanPlayService
            .Setup(s => s.ResolveM3U8UrlAsync(
                stream.Url,
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(m3u8Resp);

        var resolver = new StreamResolver(
            healthChecker,
            localLanPlayService.Object,
            new VardyParty.LocalService.V2.V2PlaybackTransportPlugin(),
            NullLogger<StreamResolver>.Instance);

        // Act
        var list = new List<EnrichedStream>();
        await foreach (var es in resolver.ResolveStreamsIncrementallyAsync([stream]))
        {
            list.Add(es);
        }

        // Assert
        Assert.Single(list);
        Assert.Equal(stream.Url, healthChecker.CapturedReferer);
        Assert.Equal(stream.Url, list[0].Referer);
    }

    [Fact]
    public async Task CheckStreamHealth_DropsNonHttpRefererAndOrigin()
    {
        // Arrange
        var handler = new FakeHttpHandler();
        var http = new HttpClient(handler);
        var m3u8Url = "https://cdn.example.test/playlist.m3u8";
        var segmentUrl = "https://cdn.example.test/segment.ts";
        var manifest = "#EXTM3U\n#EXTINF:10,\n" + segmentUrl;
        handler.AddResponse(m3u8Url, new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(manifest, Encoding.UTF8, "application/vnd.apple.mpegurl")
        });
        handler.AddResponse($"HEAD:{segmentUrl}", new HttpResponseMessage(HttpStatusCode.OK));
        var streamHealthSettings = _fixture.Create<StreamHealthSettings>();
        var checker = new StreamHealthChecker(http, NullLogger<StreamHealthChecker>.Instance,
            Options.Create(streamHealthSettings));
        var probe = new StreamHealthProbe
        {
            RequestHeaders = new Dictionary<string, string>
            {
                ["referer"] = "chrome-error://chromewebdata/",
                ["origin"] = "chrome-error://chromewebdata"
            }
        };

        // Act
        var health = await checker.CheckStreamHealthAsync(m3u8Url, "chrome-error://chromewebdata/", probe);
        // Healthy starts the background bitstream-size probe; wait so its requests are covered too.
        await health.WhenBitstreamSizeProbed.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(StreamHealthStatus.Healthy, health.Status);
        Assert.NotEmpty(handler.Requests);
        foreach (var req in handler.Requests)
        {
            Assert.Null(req.Headers.Referrer);
            Assert.False(req.Headers.Contains("Origin"),
                "Non-http Origin must not be forwarded");
        }
    }

    [Fact]
    public void ApplyM3U8_ChromeErrorReferer_LeavesExistingHttpReferer()
    {
        // Arrange
        var current = new EnrichedStream
        {
            Stream = new Stream { Url = "https://page.example.test/match", Channel = "C1" },
            Referer = "https://page.example.test/match"
        };
        var response = new M3U8Response
        {
            Url = "https://cdn.example.test/playlist.m3u8",
            RequestHeaders = new Dictionary<string, string>
            {
                ["referer"] = "chrome-error://chromewebdata/"
            }
        };

        // Act
        EnrichedStreamM3U8Apply.Apply(current, response);

        // Assert
        Assert.Equal("https://page.example.test/match", current.Referer);
    }

    private class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, HttpResponseMessage> _responses = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _requestsLock = new();
        private readonly List<HttpRequestMessage> _requests = new();

        /// <summary>
        /// A snapshot of the requests sent so far. Background probes can still be
        /// sending while a test reads this, so reads never enumerate the live list.
        /// </summary>
        public IReadOnlyList<HttpRequestMessage> Requests
        {
            get
            {
                lock (_requestsLock)
                {
                    return _requests.ToArray();
                }
            }
        }

        public void AddResponse(string url, HttpResponseMessage response)
        {
            _responses[url] = response;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            lock (_requestsLock)
            {
                _requests.Add(request);
            }

            var key = request.RequestUri?.ToString() ?? string.Empty;

            if (request.Method == HttpMethod.Head)
            {
                var headKey = $"HEAD:{key}";
                if (_responses.TryGetValue(headKey, out var hr))
                {
                    return Task.FromResult(hr);
                }
            }

            if (_responses.TryGetValue(key, out var resp))
            {
                return Task.FromResult(resp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private class CapturingHealthChecker : IStreamHealthChecker
    {
        public string? CapturedM3U8;
        public string? CapturedReferer;
        public StreamHealthProbe? CapturedProbe;

        // ReSharper disable once InconsistentNaming
        public Task<StreamHealth> CheckStreamHealthAsync(string m3u8Url, string refererUrl,
            CancellationToken cancellationToken = default)
        {
            CapturedReferer = refererUrl;
            CapturedM3U8 = m3u8Url;
            CapturedProbe = null;
            var h = new StreamHealth { Url = m3u8Url, Status = StreamHealthStatus.Healthy };
            return Task.FromResult(h);
        }

        public Task<StreamHealth> CheckStreamHealthAsync(
            string m3u8Url,
            string refererUrl,
            StreamHealthProbe? probe,
            CancellationToken cancellationToken = default)
        {
            CapturedReferer = refererUrl;
            CapturedM3U8 = m3u8Url;
            CapturedProbe = probe;
            var h = new StreamHealth { Url = m3u8Url, Status = StreamHealthStatus.Healthy };
            return Task.FromResult(h);
        }
    }
}
