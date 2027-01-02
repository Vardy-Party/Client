using System.Net;
using System.Text;
using AutoFixture;
using VardyParty.TestSupport;
using VardyParty.Linux.Services;
using VardyParty.Streaming.Tests;
using Xunit;

namespace VardyParty.Linux.Tests;

public class LinuxHlsLocalProxyTests
{
    [Fact]
    public void EachWrapOpensItsOwnReloadSession()
    {
        // Arrange
        using var upstream = new System.Net.Http.HttpClient();
        using var proxy = new LinuxHlsLocalProxy(upstream);
        proxy.Wrap("https://cdn.example.test/one.m3u8");
        var first = proxy.CurrentPlaylistSession();

        // Act
        proxy.Wrap("https://cdn.example.test/two.m3u8");

        // Assert: the player hands the current one to the session after each attach.
        Assert.NotSame(first, proxy.CurrentPlaylistSession());
    }

    [Fact]
    public async Task Wrap_ServesRewrittenPlaylistAndSegmentBytes()
    {
        var handler = new ScriptedHandler();
        using var upstream = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using var proxy = new LinuxHlsLocalProxy(upstream);
        Assert.True(proxy.TryStart());
        proxy.SetPlaybackHeaders(
            new Dictionary<string, string> { ["Referer"] = "https://page.example/" },
            "https://page.example/");

        var local = proxy.Wrap("https://cdn.example/live.m3u8");
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var playlist = await client.GetStringAsync(local);

        Assert.StartsWith("#EXTM3U", playlist.TrimStart());
        Assert.DoesNotContain("cdn.example/seg.ts", playlist);
        Assert.Contains(proxy.Prefix, playlist);

        var segmentLine = playlist.Split('\n').First(l => l.StartsWith(proxy.Prefix, StringComparison.Ordinal));
        var segmentBytes = await client.GetByteArrayAsync(segmentLine.Trim());
        Assert.Equal(new byte[] { 0x47, 0x40, 0x11, 0x10 }, segmentBytes);
        Assert.Equal("https://page.example/", handler.LastReferer);
    }

    [Fact]
    public async Task Wrap_AppliesTransformThenSubstitutesRewrittenSegments()
    {
        var handler = new ScriptedHandler();
        using var upstream = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using var proxy = new LinuxHlsLocalProxy(upstream);
        Assert.True(proxy.TryStart());
        proxy.SetPlaylistTransform(text => text.Replace(
            "decoy.json?_ctump=1",
            "https://kdns.fr/from-plugin.flac?_s2=1",
            StringComparison.Ordinal));
        proxy.SetRewrittenSegments(["https://kdns.fr/from-capture.flac?_s2=2"]);

        var local = proxy.Wrap("https://cdn.example/ctu.m3u8");
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var playlist = await client.GetStringAsync(local);

        var lines = playlist.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.StartsWith(proxy.Prefix, StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, lines.Count);
        Assert.True(LinuxHlsPlaylistRewriter.TryDecodeTarget(lines[0][proxy.Prefix.Length..].Trim(), out var first));
        Assert.True(LinuxHlsPlaylistRewriter.TryDecodeTarget(lines[1][proxy.Prefix.Length..].Trim(), out var second));
        Assert.Equal("https://kdns.fr/from-plugin.flac?_s2=1", first);
        Assert.Equal("https://kdns.fr/from-capture.flac?_s2=2", second);
        Assert.DoesNotContain("decoy.json", playlist);
        Assert.DoesNotContain("left.json", playlist);
    }

    [Fact]
    public async Task Segment_PngWrappedTs_IsUnwrappedForLibVlc()
    {
        var ts = WrappedPngBuilder.FakeTs(400);
        var handler = new ScriptedHandler { WrappedSegment = WrappedPngBuilder.Wrap(ts) };
        using var upstream = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using var proxy = new LinuxHlsLocalProxy(upstream);
        Assert.True(proxy.TryStart());

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using var response = await client.GetAsync(SegmentThroughProxy(proxy, "https://p16.tiktokcdn-us.com/a~tplv-x.image"));
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("video/mp2t", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(ts, body);
    }

    [Fact]
    public async Task Segment_WebpExifWrappedTs_IsUnwrappedForLibVlc()
    {
        var ts = WrappedPngBuilder.FakeTs(400);
        var handler = new ScriptedHandler { WrappedSegment = WrappedPngBuilder.Webp(ts) };
        using var upstream = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using var proxy = new LinuxHlsLocalProxy(upstream);
        Assert.True(proxy.TryStart());

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using var response = await client.GetAsync(SegmentThroughProxy(proxy, "https://p16.tiktokcdn-us.com/a~tplv-tiktokx-origin.image"));
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("video/mp2t", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(ts, body);
    }

    [Fact]
    public async Task Segment_PlainPng_PassesThroughUnchanged()
    {
        var png = WrappedPngBuilder.Png(Enumerable.Repeat((byte)0x55, 32 * 32 * 3).ToArray(), 32, 2);
        var handler = new ScriptedHandler { WrappedSegment = png };
        using var upstream = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using var proxy = new LinuxHlsLocalProxy(upstream);
        Assert.True(proxy.TryStart());

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using var response = await client.GetAsync(SegmentThroughProxy(proxy, "https://p16.tiktokcdn-us.com/a~tplv-x.image"));
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(png, body);
    }

    [Fact]
    public async Task MidPlay_503Then200_RetriesSameUrlAndServesPlaylist()
    {
        var handler = new ScriptedHandler
        {
            PlaylistScript = new Queue<HttpResponseMessage>(
            [
                ScriptedHandler.Text(
                    """
                    #EXTM3U
                    #EXTINF:2.0,
                    seg.ts
                    """),
                ScriptedHandler.Text("<html>503</html>", HttpStatusCode.ServiceUnavailable),
                ScriptedHandler.Text(
                    """
                    #EXTM3U
                    #EXTINF:2.0,
                    recovered.ts
                    """)
            ])
        };
        using var upstream = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using var proxy = new LinuxHlsLocalProxy(upstream);
        Assert.True(proxy.TryStart());

        var local = proxy.Wrap("https://cdn.example/live.m3u8");
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        var first = await client.GetStringAsync(local);
        Assert.Contains("#EXTM3U", first, StringComparison.Ordinal);

        var second = await client.GetStringAsync(local);
        Assert.Contains("#EXTM3U", second, StringComparison.Ordinal);
        Assert.Equal(3, handler.PlaylistFetchCount);
    }

    [Fact]
    public async Task FirstAttach_503_IsNotRetried()
    {
        var handler = new ScriptedHandler
        {
            PlaylistScript = new Queue<HttpResponseMessage>(
            [
                ScriptedHandler.Text("<html>503</html>", HttpStatusCode.ServiceUnavailable),
                ScriptedHandler.Text("#EXTM3U\n#EXTINF:2.0,\nseg.ts\n")
            ])
        };
        using var upstream = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using var proxy = new LinuxHlsLocalProxy(upstream);
        Assert.True(proxy.TryStart());

        var local = proxy.Wrap("https://cdn.example/live.m3u8");
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using var response = await client.GetAsync(local);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, handler.PlaylistFetchCount);
    }

    [Fact]
    public async Task MidPlay_Three503s_GivesUpWith503()
    {
        var handler = new ScriptedHandler
        {
            PlaylistScript = new Queue<HttpResponseMessage>(
            [
                ScriptedHandler.Text("#EXTM3U\n#EXTINF:2.0,\nseg.ts\n"),
                ScriptedHandler.Text("bad", HttpStatusCode.ServiceUnavailable),
                ScriptedHandler.Text("bad", HttpStatusCode.ServiceUnavailable),
                ScriptedHandler.Text("bad", HttpStatusCode.ServiceUnavailable)
            ])
        };
        using var upstream = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        using var proxy = new LinuxHlsLocalProxy(upstream);
        Assert.True(proxy.TryStart());

        var local = proxy.Wrap("https://cdn.example/live.m3u8");
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        Assert.StartsWith("#EXTM3U", (await client.GetStringAsync(local)).TrimStart());

        using var failed = await client.GetAsync(local);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal(4, handler.PlaylistFetchCount);
    }

    [Theory]
    [InlineData("https://cdn.example/capture-feed.m3u8")]
    [InlineData("https://cdn.example/capture-feed")]
    public async Task CaptureMode_Reattach_DropsPlayedCapturedSegments_AndKeepsTheUrlMapping(string feedUrl)
    {
        // Arrange: capture mode swaps the n-th decoy line for the n-th captured URL.
        // The .m3u8 URL goes through the shared coordinator; the extensionless one
        // through the content-sniffed playlist branch.
        var captured = new[]
        {
            "https://media.fictional-capture.example/clip/c1.ts",
            "https://media.fictional-capture.example/clip/c2.ts",
            "https://media.fictional-capture.example/clip/c3.ts",
            "https://media.fictional-capture.example/clip/c4.ts"
        };
        var handler = new ScriptedHandler();
        var playedSegments = new VardyParty.Playback.PlayedSegmentMemory();
        using var upstream = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using var proxy = new LinuxHlsLocalProxy(upstream, playedSegments: playedSegments);
        Assert.True(proxy.TryStart());
        proxy.SetRewrittenSegments(captured);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        var firstAttach = await client.GetStringAsync(proxy.Wrap(feedUrl));
        var firstTargets = SegmentTargets(proxy, firstAttach);
        foreach (var segment in firstAttach.Split('\n').Where(l => l.StartsWith(proxy.Prefix, StringComparison.Ordinal)).Take(2))
            Assert.Equal(new byte[] { 0x47, 0x40, 0x11, 0x10 }, await client.GetByteArrayAsync(segment.Trim()));

        // Act: same-URL reattach (new attach session, same played-segment memory).
        var reattach = await client.GetStringAsync(proxy.Wrap(feedUrl));

        // Assert
        Assert.Equal(captured, firstTargets);
        Assert.Equal(new[] { captured[2], captured[3] }, SegmentTargets(proxy, reattach));
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:12", reattach, StringComparison.Ordinal);
        Assert.DoesNotContain("decoy", reattach, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reattach_AfterASkippedSegment_ServesNothingWatchedAgain()
    {
        // Arrange: through the real proxy, the first and third segments are fetched and the second
        // is not (Client#567).
        var captured = Enumerable.Range(1, 4)
            .Select(number => $"https://media.fictional-capture.example/clip/c{number}.ts")
            .ToArray();
        var handler = new ScriptedHandler();
        var playedSegments = new VardyParty.Playback.PlayedSegmentMemory();
        using var upstream = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using var proxy = new LinuxHlsLocalProxy(upstream, playedSegments: playedSegments);
        Assert.True(proxy.TryStart());
        proxy.SetRewrittenSegments(captured);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        const string feed = "https://cdn.example/capture-feed.m3u8";
        var firstAttach = await client.GetStringAsync(proxy.Wrap(feed));
        var lines = firstAttach.Split('\n').Where(l => l.StartsWith(proxy.Prefix, StringComparison.Ordinal)).ToList();
        await client.GetByteArrayAsync(lines[0].Trim());
        await client.GetByteArrayAsync(lines[2].Trim());

        // Act
        var reattach = await client.GetStringAsync(proxy.Wrap(feed));

        // Assert
        Assert.Equal(new[] { captured[3] }, SegmentTargets(proxy, reattach));
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:13", reattach, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("north", new[] { 12, 13 })]
    [InlineData("south", new[] { 10, 11, 12, 13 })]
    public async Task NewLinkOnAnotherHost_DropsWatchedSegmentsOfTheSameStreamOnly(string renewedStream, int[] served)
    {
        // Arrange: Client#523, through the real proxy. Two segments watched on one edge host.
        var fixture = AutoMoqFixture.Create();
        var prefix = fixture.Create<string>();
        using var upstream = new HttpClient(new EdgeHandler()) { Timeout = TimeSpan.FromSeconds(5) };
        using var proxy = new LinuxHlsLocalProxy(upstream);
        Assert.True(proxy.TryStart());
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var first = await client.GetStringAsync(
            proxy.Wrap("https://edge-one.example.test/live/index.m3u8", streamKey: prefix + "north"));
        foreach (var segment in first.Split('\n').Where(l => l.StartsWith(proxy.Prefix, StringComparison.Ordinal)).Take(2))
            await client.GetByteArrayAsync(segment.Trim());

        // Act
        var renewed = await client.GetStringAsync(
            proxy.Wrap("https://edge-two.example.test/live/index.m3u8", streamKey: prefix + renewedStream));

        // Assert
        Assert.Equal(
            served.Select(number => $"https://edge-two.example.test/live/seg{number}.ts"),
            SegmentTargets(proxy, renewed));
    }

    private sealed class EdgeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".m3u8", StringComparison.Ordinal))
            {
                return Task.FromResult(ScriptedHandler.Text(
                    "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:10\n#EXTINF:2.0,\nseg10.ts\n#EXTINF:2.0,\nseg11.ts\n#EXTINF:2.0,\nseg12.ts\n#EXTINF:2.0,\nseg13.ts\n"));
            }

            var segment = new ByteArrayContent([0x47, 0x40, 0x11, 0x10]);
            segment.Headers.TryAddWithoutValidation("Content-Type", "video/MP2T");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = segment });
        }
    }

    private static List<string> SegmentTargets(LinuxHlsLocalProxy proxy, string playlist) =>
        playlist.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.StartsWith(proxy.Prefix, StringComparison.Ordinal))
            .Select(l => LinuxHlsPlaylistRewriter.TryDecodeTarget(l[proxy.Prefix.Length..], out var url) ? url : l)
            .ToList();

    private static string SegmentThroughProxy(LinuxHlsLocalProxy proxy, string target) =>
        LinuxHlsPlaylistRewriter.ToProxyUrl(target, proxy.Prefix);

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public byte[]? WrappedSegment { get; init; }

        public Queue<HttpResponseMessage>? PlaylistScript { get; init; }

        public int PlaylistFetchCount { get; private set; }

        public string? LastReferer { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastReferer = request.Headers.Referrer?.ToString()
                          ?? (request.Headers.TryGetValues("Referer", out var values)
                              ? values.FirstOrDefault()
                              : null);

            var url = request.RequestUri?.AbsoluteUri ?? "";
            if (PlaylistScript is not null && url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                PlaylistFetchCount++;
                return Task.FromResult(PlaylistScript.Dequeue());
            }

            if (url.EndsWith("/capture-feed.m3u8", StringComparison.Ordinal)
                || url.EndsWith("/capture-feed", StringComparison.Ordinal))
            {
                return Task.FromResult(Text(
                    """
                    #EXTM3U
                    #EXT-X-TARGETDURATION:2
                    #EXT-X-MEDIA-SEQUENCE:10
                    #EXTINF:2.0,
                    decoy1.json
                    #EXTINF:2.0,
                    decoy2.json
                    #EXTINF:2.0,
                    decoy3.json
                    #EXTINF:2.0,
                    decoy4.json
                    """));
            }

            if (url.StartsWith("https://media.fictional-capture.example/", StringComparison.Ordinal))
            {
                return Task.FromResult(Bytes([0x47, 0x40, 0x11, 0x10], "video/MP2T"));
            }

            if (url.EndsWith("ctu.m3u8", StringComparison.Ordinal))
            {
                return Task.FromResult(Text(
                    """
                    #EXTM3U
                    #EXTINF:2.0,
                    decoy.json?_ctump=1
                    #EXTINF:2.0,
                    left.json
                    """));
            }

            if (url.EndsWith("live.m3u8", StringComparison.Ordinal))
            {
                return Task.FromResult(Text(
                    """
                    #EXTM3U
                    #EXTINF:2.0,
                    seg.ts
                    """));
            }

            if (WrappedSegment is not null && url.Contains("tiktokcdn", StringComparison.Ordinal))
            {
                return Task.FromResult(Bytes(WrappedSegment, "image/png"));
            }

            if (url.EndsWith("seg.ts", StringComparison.Ordinal))
            {
                return Task.FromResult(Bytes([0x47, 0x40, 0x11, 0x10], "video/MP2T"));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        public static HttpResponseMessage Text(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status)
            {
                Content = new StringContent(body, Encoding.UTF8, status == HttpStatusCode.OK
                    ? "application/vnd.apple.mpegurl"
                    : "text/html")
            };

        private static HttpResponseMessage Bytes(byte[] body, string type)
        {
            var content = new ByteArrayContent(body);
            content.Headers.TryAddWithoutValidation("Content-Type", type);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }
}
