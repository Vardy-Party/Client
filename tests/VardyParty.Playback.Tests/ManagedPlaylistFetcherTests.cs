using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using VardyParty.Playback;
using Xunit;

namespace VardyParty.Playback.Tests;

/// <summary>
/// The engine's own playlist requests, answered by the managed client. The handler below is the
/// injected seam: it is the only road out, so what it sees is everything that left.
/// </summary>
public class ManagedPlaylistFetcherTests
{
    private static readonly Uri Variant = new("https://edge7.fictional-lane.test:8443/token-AbCdEf0123456789AbCdEf0123456789XyZ/live/oak/video1_stream.m3u8?sig=SECRETSIGNATURE99");
    private static readonly AttachLogContext Context = new(12, "Oak Lane US", string.Empty, 3);

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = [];
        public int Count;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Count);
            lock (Seen) Seen.Add(request);
            return await respond(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Ok(string body = "#EXTM3U\n", string type = "application/vnd.apple.mpegurl")
        => new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, type) };

    private static ManagedFetchRequest Get(Uri? uri = null, params (string, string)[] headers)
        => new("GET", uri ?? Variant, headers.Select(h => new KeyValuePair<string, string>(h.Item1, h.Item2)).ToList());

    [Fact]
    public async Task SendAsync_GetsThePlaylistThroughTheInjectedHandler_AndReturnsStatusTypeAndBody()
    {
        // Arrange
        var handler = new RecordingHandler((_, _) => Task.FromResult(Ok("#EXTM3U\n#EXT-X-ENDLIST\n")));
        var fetcher = new ManagedPlaylistFetcher(new HttpClient(handler), context: Context);

        // Act
        var response = await fetcher.SendAsync(Get(), CancellationToken.None);

        // Assert
        Assert.Equal(200, response.Status);
        Assert.StartsWith("application/vnd.apple.mpegurl", response.ContentType, StringComparison.Ordinal);
        Assert.Equal("#EXTM3U\n#EXT-X-ENDLIST\n", System.Text.Encoding.UTF8.GetString(response.Body));
        Assert.Equal(1, handler.Count);
        Assert.Equal(Variant, handler.Seen[0].RequestUri);
        Assert.Equal(1, fetcher.Served);
        Assert.Equal(0, fetcher.Failed);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task SendAsync_PassesAnHttpErrorStatusToTheEngine_ItDecidesWhatThatMeans(HttpStatusCode status)
    {
        // Arrange
        var handler = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{\"status\":\"error\"}") }));
        var fetcher = new ManagedPlaylistFetcher(new HttpClient(handler));

        // Act
        var response = await fetcher.SendAsync(Get(), CancellationToken.None);

        // Assert
        Assert.Equal((int)status, response.Status);
        Assert.Equal(1, fetcher.Served);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task SendAsync_RowHeadersGoFirst_AndTheEnginesDuplicateIsNotAddedTwice()
    {
        // Arrange
        var handler = new RecordingHandler((_, _) => Task.FromResult(Ok()));
        var fetcher = new ManagedPlaylistFetcher(
            new HttpClient(handler),
            request => request.Headers.TryAddWithoutValidation("Referer", "https://player.fictional-lane.test/"));

        // Act
        await fetcher.SendAsync(Get(null, ("Referer", "https://engine.fictional-lane.test/"), ("Accept", "*/*")), CancellationToken.None);

        // Assert
        var sent = handler.Seen.Single();
        Assert.Equal(new[] { "https://player.fictional-lane.test/" }, sent.Headers.GetValues("Referer").ToArray());
        Assert.Equal("*/*", sent.Headers.GetValues("Accept").Single());
    }

    [Theory]
    [InlineData("Host")]
    [InlineData("Cookie")]
    [InlineData("Content-Length")]
    [InlineData("Connection")]
    [InlineData("Accept-Encoding")]
    public async Task SendAsync_DoesNotForwardHeadersTheManagedClientOwns(string name)
    {
        // Arrange
        var handler = new RecordingHandler((_, _) => Task.FromResult(Ok()));
        var fetcher = new ManagedPlaylistFetcher(new HttpClient(handler));

        // Act
        await fetcher.SendAsync(Get(null, (name, "engine-supplied")), CancellationToken.None);

        // Assert
        Assert.DoesNotContain("engine-supplied", handler.Seen.Single().Headers.SelectMany(h => h.Value));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task SendAsync_RefusesAnythingButGetAndHead_AndNothingLeaves(string method)
    {
        // Arrange
        var handler = new RecordingHandler((_, _) => Task.FromResult(Ok()));
        var fetcher = new ManagedPlaylistFetcher(new HttpClient(handler));

        // Act
        var failure = await Record.ExceptionAsync(() => fetcher.SendAsync(new ManagedFetchRequest(method, Variant, []), CancellationToken.None));

        // Assert
        Assert.IsType<NotSupportedException>(failure);
        Assert.Equal(0, handler.Count);
        Assert.Equal(1, fetcher.Failed);
    }

    [Fact]
    public async Task SendAsync_WhenTheRouteFails_RaisesItOnce_NeverRetriesThroughAnotherRoad()
    {
        // Arrange
        var handler = new RecordingHandler((_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("tunnel closed")));
        var fetcher = new ManagedPlaylistFetcher(new HttpClient(handler));

        // Act
        var failure = await Record.ExceptionAsync(() => fetcher.SendAsync(Get(), CancellationToken.None));

        // Assert
        Assert.IsType<HttpRequestException>(failure);
        Assert.Equal(1, handler.Count);
        Assert.Equal(1, fetcher.Failed);
        Assert.Equal(0, fetcher.Served);
    }

    [Fact]
    public async Task SendAsync_WhenCancelled_StopsTheRequest()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var handler = new RecordingHandler(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return Ok(); });
        var fetcher = new ManagedPlaylistFetcher(new HttpClient(handler));

        // Act
        var pending = fetcher.SendAsync(Get(), cts.Token);
        cts.CancelAfter(30);
        var failure = await Record.ExceptionAsync(() => pending);

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Equal(1, fetcher.Failed);
    }

    [Fact]
    public async Task SendAsync_ManyConcurrentRequests_AllGoThroughTheOneHandler()
    {
        // Arrange
        var handler = new RecordingHandler((_, _) => Task.FromResult(Ok()));
        var fetcher = new ManagedPlaylistFetcher(new HttpClient(handler));

        // Act
        var answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => fetcher.SendAsync(Get(), CancellationToken.None)));

        // Assert
        Assert.All(answers, a => Assert.Equal(200, a.Status));
        Assert.Equal(40, handler.Count);
        Assert.Equal(40, fetcher.Served);
    }

    [Fact]
    public async Task SendAsync_ABodyOverTheLimit_IsRefusedAndNothingIsServed()
    {
        // Arrange — an endless-looking body: the limit is hit while reading, not after buffering it all.
        var handler = new RecordingHandler((_, _) => Task.FromResult(Ok(new string('a', 5_000))));
        var fetcher = new ManagedPlaylistFetcher(new HttpClient(handler), maxBodyBytes: 1_000);

        // Act
        var failure = await Record.ExceptionAsync(() => fetcher.SendAsync(Get(), CancellationToken.None));

        // Assert
        Assert.IsType<InvalidDataException>(failure);
        Assert.Equal(1, fetcher.Failed);
        Assert.Equal(0, fetcher.Served);
    }

    [Fact]
    public async Task SendAsync_ABodyOfUnknownLengthOverTheLimit_IsRefusedWhileReading()
    {
        // Arrange
        var handler = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new EndlessStream())
        }));
        var fetcher = new ManagedPlaylistFetcher(new HttpClient(handler), maxBodyBytes: 100_000);

        // Act
        var failure = await Record.ExceptionAsync(() => fetcher.SendAsync(Get(), CancellationToken.None));

        // Assert
        Assert.IsType<InvalidDataException>(failure);
    }

    [Fact]
    public async Task SendAsync_ABodyExactlyAtTheLimit_IsServed()
    {
        // Arrange
        var handler = new RecordingHandler((_, _) => Task.FromResult(Ok(new string('a', 1_000))));
        var fetcher = new ManagedPlaylistFetcher(new HttpClient(handler), maxBodyBytes: 1_000);

        // Act
        var response = await fetcher.SendAsync(Get(), CancellationToken.None);

        // Assert
        Assert.Equal(1_000, response.Body.Length);
    }

    private sealed class EndlessStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { Array.Fill(buffer, (byte)'a', offset, count); return count; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task SendAsync_NeverLogsAUrlQueryTokenOrCookie()
    {
        // Arrange
        var lines = new List<string>();
        var handler = new RecordingHandler((_, _) => Task.FromResult(Ok()));
        var fetcher = new ManagedPlaylistFetcher(new HttpClient(handler), log: lines.Add, context: Context);
        var failing = new ManagedPlaylistFetcher(
            new HttpClient(new RecordingHandler((_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException($"failed {Variant}")))),
            log: lines.Add,
            context: Context);

        // Act
        await fetcher.SendAsync(Get(null, ("Cookie", "hlsSession=cookie-value-8c1d2e3f")), CancellationToken.None);
        await Record.ExceptionAsync(() => failing.SendAsync(Get(), CancellationToken.None));

        // Assert
        Assert.Equal(2, lines.Count);
        Assert.All(lines, line =>
        {
            foreach (var secret in new[] { "token-AbCdEf", "SECRETSIGNATURE99", "sig=", "hlsSession", "cookie-value", "://", "video1_stream", "?" })
                Assert.DoesNotContain(secret, line, StringComparison.Ordinal);
            Assert.Contains("edge7.fictional-lane.test", line, StringComparison.Ordinal);
        });
        Assert.Contains(lines, l => l.Contains("status=200", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("error=HttpRequestException", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SendAsync_AThrowingLogger_NeverFailsTheFetch()
    {
        // Arrange
        var fetcher = new ManagedPlaylistFetcher(
            new HttpClient(new RecordingHandler((_, _) => Task.FromResult(Ok()))),
            log: _ => throw new InvalidOperationException("sink closed"));

        // Act
        var response = await fetcher.SendAsync(Get(), CancellationToken.None);

        // Assert
        Assert.Equal(200, response.Status);
    }

    [Fact]
    public void Constructor_WithoutAClient_Throws()
    {
        // Arrange

        // Act
        var failure = Record.Exception(() => new ManagedPlaylistFetcher(null!));

        // Assert
        Assert.IsType<ArgumentNullException>(failure);
    }

    // ---------- the managed route inside the bounded attach ----------

    [Fact]
    public async Task Pipeline_WithTheManagedRoute_NoCookiesAreSeeded_AndTheHungRouteStillTimesOutInsideTheBudget()
    {
        // Arrange — the engine's variant fetch rides the managed client; the exit never answers.
        var handler = new RecordingHandler(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return Ok(); });
        var fetcher = new ManagedPlaylistFetcher(new HttpClient(handler), context: Context);
        var pipeline = new PlaylistAttachPipeline<string>(null, null, TimeSpan.FromMilliseconds(250), pollInterval: TimeSpan.FromMilliseconds(10), context: Context);

        // Act
        var outcome = await pipeline.CreateAsync(
            Variant,
            null,
            _ => Task.FromResult(new byte[1]),
            async (_, token) =>
            {
                await fetcher.SendAsync(Get(), token);
                return "source";
            },
            CancellationToken.None);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, outcome.Status);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task Pipeline_WithTheManagedRoute_ANewerSwitchCancelsTheRouteRequest()
    {
        // Arrange
        var requestToken = default(CancellationToken);
        var started = new TaskCompletionSource();
        var handler = new RecordingHandler(async (_, token) => { requestToken = token; started.SetResult(); await Task.Delay(Timeout.Infinite, token); return Ok(); });
        var fetcher = new ManagedPlaylistFetcher(new HttpClient(handler));
        var pipeline = new PlaylistAttachPipeline<string>(null, null, TimeSpan.FromSeconds(30), pollInterval: TimeSpan.FromMilliseconds(10));
        var stale = false;

        // Act
        var pending = pipeline.CreateAsync(Variant, null, _ => Task.FromResult(new byte[1]), async (_, token) => { await fetcher.SendAsync(Get(), token); return "x"; }, CancellationToken.None, () => stale);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stale = true;
        var outcome = await pending;

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Cancelled, outcome.Status);
        Assert.True(requestToken.IsCancellationRequested);
    }
}
