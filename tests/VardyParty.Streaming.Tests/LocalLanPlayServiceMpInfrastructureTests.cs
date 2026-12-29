using System;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Business rules for <c>POST /mp</c> (31 Oct 2026): only "the service answered
/// and found no playlist" is a stream verdict (null). Unreachable, our timeout,
/// connection failure, an LS 5xx / NDJSON error 5xx, 401/403 and "V2/MP scrape
/// disabled" are infrastructure: <see cref="LocalServiceUnavailableException"/>,
/// so the resolver defers the row (never Failed, never reported).
/// </summary>
public class LocalLanPlayServiceV2InfrastructureTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private const string Endpoint = "http://10.0.0.4:5070";
    private const string Page = "https://streams.example.test/mp-match";
    private const string Health = """{"capabilities":["play.stream","mp.chrome"],"version":"9.9.9"}""";
    private const string Disabled = """{"error":"V2/MP scrape disabled on this local service"}""";

    [Fact]
    public async Task Mp503ScrapeDisabled_IsV2Disabled_NotRetryable_AndNotADeadStream()
    {
        var service = CreateService((_, _) => Task.FromResult(Json((HttpStatusCode)503, Disabled)), out _);

        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => ResolveMp(service));

        Assert.Equal(LocalServiceUnavailableReason.V2Disabled, ex.Reason);
        Assert.False(ex.IsRetryable);
        Assert.IsAssignableFrom<InfrastructureUnavailableException>(ex);
    }

    [Fact]
    public async Task V2Disabled_IsRemembered_NoSecondPostWithinWindow_ThenAsksAgainAfterExpiry()
    {
        var now = new DateTimeOffset(2026, 10, 31, 15, 0, 0, TimeSpan.Zero);
        var service = CreateService((_, _) => Task.FromResult(Json((HttpStatusCode)503, Disabled)), out var counts);
        service.Clock = () => now;

        await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => ResolveMp(service));
        Assert.Equal(1, counts.Mp);

        // Every other MP row in the sweep: no POST, same "unavailable" answer.
        now += TimeSpan.FromSeconds(30);
        var again = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => ResolveMp(service, "https://streams.example.test/other"));
        Assert.Equal(LocalServiceUnavailableReason.V2Disabled, again.Reason);
        Assert.Equal(1, counts.Mp);

        // The operator may turn MP back on: ask again once the memory lapses.
        now += LocalLanPlayService.V2DisabledMemory;
        await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => ResolveMp(service));
        Assert.Equal(2, counts.Mp);
    }

    [Fact]
    public async Task Mp500_IsServiceError_Retryable()
    {
        var service = CreateService(
            (_, _) => Task.FromResult(Json(HttpStatusCode.InternalServerError, """{"error":"v2 scrape plugin not registered"}""")),
            out _);

        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => ResolveMp(service));

        Assert.Equal(LocalServiceUnavailableReason.ServiceError, ex.Reason);
        Assert.True(ex.IsRetryable);
    }

    [Theory]
    [InlineData("vpn exit is offline")]
    [InlineData("no vpn profile on this local-service")]
    [InlineData("vpn egress not verified")]
    public async Task Mp503VpnRefusal_IsVpnRefused_NotRetryable_NotAServiceError(string error)
    {
        // Arrange
        var service = CreateService(
            (_, _) => Task.FromResult(Json(HttpStatusCode.ServiceUnavailable, $"{{\"error\":\"{error}\"}}")),
            out _);

        // Act
        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => ResolveMp(service));

        // Assert
        Assert.Equal(LocalServiceUnavailableReason.VpnRefused, ex.Reason);
        Assert.False(ex.IsRetryable);
    }

    [Fact]
    public async Task V2NdjsonErrorEvent500_IsServiceError()
    {
        var service = CreateService(
            (_, _) => Task.FromResult(Ndjson(HttpStatusCode.OK,
                """{"type":"chips","streams":["Chip A"]}""",
                """{"type":"error","statusCode":500,"error":"mp play execution failed"}""")),
            out _);

        // The chip list may release the seed first (rule 5); the chip row then
        // meets the fault.
        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => ResolveMp(service, chip: "Chip A"));

        Assert.Equal(LocalServiceUnavailableReason.ServiceError, ex.Reason);
    }

    [Fact]
    public async Task V2Ndjson404NotCaptured_IsAGenuineMiss_Null()
    {
        var service = CreateService(
            (_, _) => Task.FromResult(Ndjson(HttpStatusCode.OK,
                """{"type":"error","statusCode":404,"error":"M3U8 not captured from MP page."}""")),
            out _);

        var result = await ResolveMp(service);

        Assert.True(result is null || string.IsNullOrWhiteSpace(result.Url));
    }

    [Fact]
    public async Task V2NdjsonNoPlayer_IsAConfirmedEmptyPage_FlaggedOnTheResponse()
    {
        // Arrange - LocalService loaded the page and found no player and no chips.
        var service = CreateService(
            (_, _) => Task.FromResult(Ndjson(HttpStatusCode.OK,
                """{"type":"error","statusCode":404,"error":"MP page has no player.","reason":"no-player"}""")),
            out _);

        // Act
        var result = await ResolveMp(service);

        // Assert - an empty answer the resolver can tell from a transient miss.
        Assert.NotNull(result);
        Assert.True(result.ConfirmedEmpty);
        Assert.True(string.IsNullOrWhiteSpace(result.Url));
    }

    [Theory]
    [InlineData("""{"type":"error","statusCode":503,"error":"MP blocked by captcha: still challenged","reason":"captcha-unsolved"}""")]
    [InlineData("""{"type":"error","statusCode":404,"error":"M3U8 not captured from MP page."}""")]
    public async Task V2NdjsonOtherMisses_AreNotConfirmedEmpty(string errorLine)
    {
        // Arrange - a captcha or a plain not-captured miss can clear on a later ask.
        var service = CreateService((_, _) => Task.FromResult(Ndjson(HttpStatusCode.OK, errorLine)), out _);

        // Act
        var result = await ResolveMp(service);

        // Assert
        Assert.True(result is null || !result.ConfirmedEmpty);
    }

    [Fact]
    public async Task V2Ndjson500_IsStillInfrastructure_NotConfirmedEmpty()
    {
        // Arrange
        var service = CreateService(
            (_, _) => Task.FromResult(Ndjson(HttpStatusCode.OK,
                """{"type":"error","statusCode":500,"error":"mp play execution failed"}""")),
            out _);

        // Act
        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => ResolveMp(service));

        // Assert - transient failures keep their Deferred / retry path.
        Assert.Equal(LocalServiceUnavailableReason.ServiceError, ex.Reason);
    }

    [Fact]
    public async Task Mp404_IsAGenuineMiss_Null()
    {
        var service = CreateService(
            (_, _) => Task.FromResult(Json(HttpStatusCode.NotFound, """{"error":"M3U8 not captured from MP page."}""")),
            out _);

        var result = await ResolveMp(service);

        Assert.True(result is null || string.IsNullOrWhiteSpace(result.Url));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task V2AuthRejected_IsUnauthorized_NotRetryable(HttpStatusCode status)
    {
        var service = CreateService((_, _) => Task.FromResult(Json(status, "{}")), out _);

        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => ResolveMp(service));

        Assert.Equal(LocalServiceUnavailableReason.Unauthorized, ex.Reason);
        Assert.False(ex.IsRetryable);
    }

    [Fact]
    public async Task V2ConnectionRefused_IsConnectionFailed()
    {
        var service = CreateService(
            (_, _) => throw new HttpRequestException("refused", new SocketException(10061)),
            out _,
            healthAnswers: false);

        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => ResolveMp(service));

        Assert.Equal(LocalServiceUnavailableReason.ConnectionFailed, ex.Reason);
        Assert.True(ex.IsRetryable);
    }

    [Fact]
    public async Task V2OurTimeout_ServiceAlive_IsCallTimeout()
    {
        var service = CreateService(
            async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return Json(HttpStatusCode.OK, "{}");
            },
            out _);
        service.V2HarvestTimeout = TimeSpan.FromMilliseconds(100);

        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => ResolveMp(service));

        Assert.Equal(LocalServiceUnavailableReason.CallTimeout, ex.Reason);
    }

    [Fact]
    public async Task V2Post_AsksForProgressLines()
    {
        // Arrange
        string? asked = null;
        var service = CreateService(
            (request, _) =>
            {
                asked = request.Headers.TryGetValues("X-Vardy-V2-Progress", out var values)
                    ? string.Join(",", values)
                    : null;
                return Task.FromResult(Ndjson(HttpStatusCode.OK, """{"type":"done"}"""));
            },
            out _);

        // Act
        await ResolveMp(service);

        // Assert
        Assert.Equal("1", asked);
    }

    [Fact]
    public async Task ProgressLines_AreReportedToWatchers_AsQueuedThenResolving()
    {
        // Arrange
        var body = new Pipe();
        var service = CreateService((_, _) => Task.FromResult(StreamedNdjson(body.Reader)), out var counts);
        var seen = new System.Collections.Concurrent.ConcurrentQueue<V2PendingPhase>();
        using var watch = service.WatchV2Phase(() => seen.Enqueue(service.CurrentV2Phase()));
        var ask = ResolveMp(service);
        await AsyncWait.UntilAsync(() => counts.Mp == 1);

        // Act
        await WriteLineAsync(body.Writer, """{"type":"progress","phase":"queued","elapsedSeconds":10}""");
        await AsyncWait.UntilAsync(() => seen.Count == 1);
        await WriteLineAsync(body.Writer, """{"type":"progress","phase":"resolving","elapsedSeconds":20}""");
        await AsyncWait.UntilAsync(() => seen.Count == 2);
        await WriteLineAsync(body.Writer, """{"type":"done"}""");
        await body.Writer.CompleteAsync();
        await Record.ExceptionAsync(() => ask);

        // Assert
        Assert.Equal([V2PendingPhase.Queued, V2PendingPhase.Resolving, V2PendingPhase.Unknown], seen);
        Assert.Equal(V2PendingPhase.Unknown, service.CurrentV2Phase());
    }

    [Fact]
    public async Task V2TimeLimit_SentAsTheHttpStatus_IsSlow()
    {
        // Arrange
        var service = CreateService(
            (_, _) => Task.FromResult(Ndjson(HttpStatusCode.GatewayTimeout,
                """{"type":"error","statusCode":504,"error":"v2 time limit reached while waiting for another request to finish","reason":"time-limit","correlationId":"abc"}""")),
            out _);

        // Act
        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => ResolveMp(service));

        // Assert
        Assert.Equal(LocalServiceUnavailableReason.CallTimeout, ex.Reason);
    }

    [Theory]
    [InlineData("""{"type":"error","statusCode":504,"error":"v2 time limit reached before the page was finished","reason":"time-limit"}""",
        LocalServiceUnavailableReason.CallTimeout)]
    [InlineData("""{"type":"error","statusCode":500,"error":"mp play execution failed"}""",
        LocalServiceUnavailableReason.ServiceError)]
    public async Task V2FailureAfterProgressLines_IsHandledAsWithItsStatus(
        string errorLine, LocalServiceUnavailableReason expected)
    {
        // Arrange
        var service = CreateService(
            (_, _) => Task.FromResult(Ndjson(HttpStatusCode.OK,
                """{"type":"progress","phase":"queued","elapsedSeconds":10}""",
                """{"type":"progress","phase":"resolving","elapsedSeconds":20}""",
                errorLine)),
            out _);

        // Act
        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => ResolveMp(service));

        // Assert
        Assert.Equal(expected, ex.Reason);
    }

    [Fact]
    public async Task V2Gateway504_WithoutTheTimeLimitReason_IsStillAServiceError()
    {
        // Arrange
        var service = CreateService((_, _) => Task.FromResult(Json(HttpStatusCode.GatewayTimeout, "{}")), out _);

        // Act
        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => ResolveMp(service));

        // Assert
        Assert.Equal(LocalServiceUnavailableReason.ServiceError, ex.Reason);
    }

    [Fact]
    public async Task PendingV2Answer_IsThereWhileTheRequestIsOpen_AndEndsWithItsTimeout()
    {
        // Arrange
        var service = CreateService(
            async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return Json(HttpStatusCode.OK, "{}");
            },
            out var counts);
        service.V2HarvestTimeout = TimeSpan.FromSeconds(2);
        var beforeAsking = service.PendingV2Answer(Page);
        var ask = ResolveMp(service);
        await AsyncWait.UntilAsync(() => counts.Mp == 1 && service.PendingV2Answer(Page) is not null);

        // Act
        var pending = service.PendingV2Answer(Page);
        var otherPage = service.PendingV2Answer("https://streams.example.test/other");
        await pending!.WaitAsync(TimeSpan.FromSeconds(30));
        await Record.ExceptionAsync(() => ask);

        // Assert
        Assert.Null(beforeAsking);
        Assert.Null(otherPage);
        Assert.Null(service.PendingV2Answer(Page));
    }

    [Fact]
    public async Task V2Success_StillResolves()
    {
        var service = CreateService(
            (_, _) => Task.FromResult(Ndjson(HttpStatusCode.OK,
                """{"type":"chips","streams":["Chip A"],"selectedStream":"Chip A"}""",
                """{"type":"chip","label":"Chip A","url":"https://cdn.example.test/mp.m3u8","rewrittenSegments":["https://cdn.example.test/a.exe?_s2=1"]}""",
                """{"type":"done"}""")),
            out _);

        var seed = await ResolveMp(service);
        var chip = await ResolveMp(service, chip: "Chip A");

        // The seed answers with the probe-ready chip or, if the chip list got in
        // first, with the list (rule 5); either way the chip resolves.
        Assert.Equal(["Chip A"], seed?.Streams);
        Assert.Equal("https://cdn.example.test/mp.m3u8", chip?.Url);
    }

    [Fact]
    public async Task Rule_TwoClientInstancesSharingTheHub_JoinOneHarvest_OnlyOnePostMp()
    {
        // Regression, TV log 13 Nov 2026 18:40:32: the typed HttpClient made ApiService,
        // the resolver and the prewarmer separate LocalLanPlayService instances, each with
        // its own harvest. [Prewarm] POSTed /mp for Fubo US while the resolver's harvest of
        // the same page was running; LocalService (one /mp at a time) sent it nothing and
        // it failed "sent nothing for 30s". With one V2HarvestHub the second caller joins.
        var hub = new V2HarvestHub();
        var counts = new Counts();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> work = async (_, _) =>
        {
            posted.TrySetResult();
            await release.Task;
            return Ndjson(HttpStatusCode.OK,
                """{"type":"chips","streams":["VUS","Fubo US"],"selectedStream":"VUS"}""",
                """{"type":"chip","label":"VUS","url":"https://cdn.example.test/vus.m3u8"}""",
                """{"type":"chip","label":"Fubo US","url":"https://cdn.example.test/fubo.m3u8"}""",
                """{"type":"done"}""");
        };
        var resolver = CreateService(work, counts, hub: hub);
        var prewarmer = CreateService(work, counts, hub: hub);

        var seed = ResolveMp(resolver);
        await posted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var fubo = ResolveMp(prewarmer, chip: "Fubo US");
        release.TrySetResult();

        var fuboResult = await fubo.WaitAsync(TimeSpan.FromSeconds(10));
        await seed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("https://cdn.example.test/fubo.m3u8", fuboResult?.Url);
        Assert.Equal(1, counts.Mp);
    }

    [Theory]
    [InlineData("""{"error":"V2/MP scrape disabled on this local service"}""", true)]
    [InlineData("""{"error":"v2 scrape plugin not registered"}""", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsV2ScrapeDisabled_MatchesOnlyTheGateMessage(string? body, bool expected)
        => Assert.Equal(expected, LocalLanPlayService.IsV2ScrapeDisabled(body));

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Play401Or403_IsUnauthorized_NotANullVerdict(HttpStatusCode status)
    {
        var service = CreateService((_, _) => Task.FromResult(Json(status, "{}")), out _);

        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(
            () => service.ResolveM3U8UrlAsync("https://streams.example.test/play-match"));

        Assert.Equal(LocalServiceUnavailableReason.Unauthorized, ex.Reason);
    }

    [Fact]
    public async Task HarvestStartedWithVpnOn_IsNotReused_WhenVpnIsThenOff_AndANewPostHappens()
    {
        // Arrange - the chips' segment tokens are bound to the tunnel IP, so a direct fetch would 471.
        var connection = _fixture.Create<LocalServiceConnection>();
        connection.WantsVpn = true;
        var service = CreateService(
            (_, _) => Task.FromResult(Ndjson(HttpStatusCode.OK,
                """{"type":"chips","streams":["Chip A"],"selectedStream":"Chip A"}""",
                """{"type":"chip","label":"Chip A","url":"https://cdn.example.test/a.m3u8"}""",
                """{"type":"done"}""")),
            out var counts,
            connection: connection);
        await ResolveMp(service);
        Assert.Equal(1, counts.Mp);

        // Act
        connection.WantsVpn = false;
        var listedAfterRouteChange = service.ListedV2Chips(Page);
        await ResolveMp(service, chip: "Chip A");

        // Assert
        Assert.Empty(listedAfterRouteChange);
        Assert.Equal(2, counts.Mp);
    }

    [Fact]
    public async Task HarvestStartedWithVpnOn_IsReused_WhenTheRouteIsUnchanged()
    {
        // Arrange
        var connection = _fixture.Create<LocalServiceConnection>();
        connection.WantsVpn = true;
        var service = CreateService(
            (_, _) => Task.FromResult(Ndjson(HttpStatusCode.OK,
                """{"type":"chips","streams":["Chip A"],"selectedStream":"Chip A"}""",
                """{"type":"chip","label":"Chip A","url":"https://cdn.example.test/a.m3u8"}""",
                """{"type":"done"}""")),
            out var counts,
            connection: connection);
        await ResolveMp(service);

        // Act
        var listed = service.ListedV2Chips(Page);
        var chip = await ResolveMp(service, chip: "Chip A");

        // Assert
        Assert.Equal(["Chip A"], listed);
        Assert.Equal("https://cdn.example.test/a.m3u8", chip?.Url);
        Assert.Equal(1, counts.Mp);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HarvestChip_IsStampedWithTheRouteTheHarvestStartedUnder(bool wantsVpn)
    {
        // Arrange - the row built from this chip must know which route minted its playlist.
        var connection = _fixture.Create<LocalServiceConnection>();
        connection.WantsVpn = wantsVpn;
        var service = CreateService(
            (_, _) => Task.FromResult(Ndjson(HttpStatusCode.OK,
                """{"type":"chips","streams":["Chip A"],"selectedStream":"Chip A"}""",
                """{"type":"chip","label":"Chip A","url":"https://cdn.example.test/a.m3u8"}""",
                """{"type":"done"}""")),
            out _,
            connection: connection);

        // Act
        var chip = await ResolveMp(service, chip: "Chip A");

        // Assert
        Assert.Equal(wantsVpn, chip?.ResolvedUnderVpn);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlayResponse_IsStampedWithTheRouteTheCallWentOutUnder(bool wantsVpn)
    {
        // Arrange
        var connection = _fixture.Create<LocalServiceConnection>();
        connection.WantsVpn = wantsVpn;
        var service = CreateService(
            (_, _) => Task.FromResult(Json(HttpStatusCode.OK, """{"url":"https://cdn.example.test/play.m3u8"}""")),
            out _,
            connection: connection);

        // Act
        var response = await service.ResolveM3U8UrlAsync("https://streams.example.test/play-match");

        // Assert
        Assert.Equal("https://cdn.example.test/play.m3u8", response?.Url);
        Assert.Equal(wantsVpn, response?.ResolvedUnderVpn);
    }

    [Fact]
    public async Task HarvestStartedWithVpnOn_InFlightWaiterIsNotHandedChips_WhenTheRouteFlips()
    {
        // Arrange - the first POST /mp lists its chip and then stalls on the wire. The route flips
        // while a waiter is parked on that harvest; the second POST answers under the new route.
        var connection = _fixture.Create<LocalServiceConnection>();
        connection.WantsVpn = true;
        var stalled = new Pipe();
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var service = CreateService(
            async (_, _) =>
            {
                if (Interlocked.Increment(ref calls) > 1)
                    return Ndjson(HttpStatusCode.OK,
                        """{"type":"chips","streams":["Chip A"],"selectedStream":"Chip A"}""",
                        """{"type":"chip","label":"Chip A","url":"https://cdn.example.test/direct.m3u8"}""",
                        """{"type":"done"}""");

                await WriteLineAsync(stalled.Writer,
                    """{"type":"chips","streams":["Chip A"],"selectedStream":"Chip A"}""");
                posted.TrySetResult();
                return StreamedNdjson(stalled.Reader);
            },
            out var counts,
            connection: connection);
        var waiter = ResolveMp(service, chip: "Chip A");
        await posted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        connection.WantsVpn = false;
        var answer = await waiter.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert - the VPN-route chip is never handed over; the call POSTed again under direct.
        Assert.Equal("https://cdn.example.test/direct.m3u8", answer?.Url);
        Assert.Equal(2, counts.Mp);
    }

    [Fact]
    public async Task WaitForV2HarvestChangeAsync_WakesWhenTheVpnRouteFlips()
    {
        // Arrange - a running harvest that has said nothing yet.
        var connection = _fixture.Create<LocalServiceConnection>();
        connection.WantsVpn = true;
        var stalled = new Pipe();
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = CreateService(
            (_, _) =>
            {
                posted.TrySetResult();
                return Task.FromResult(StreamedNdjson(stalled.Reader));
            },
            out _,
            connection: connection);
        _ = ResolveMp(service);
        await posted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var changed = service.WaitForV2HarvestChangeAsync(CancellationToken.None);

        // Act
        connection.WantsVpn = false;

        // Assert - the change wait wakes on the flip alone; no chip has arrived.
        await changed.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static Task<M3U8Response?> ResolveMp(LocalLanPlayService service, string page = Page, string? chip = null)
        => service.ResolveM3U8UrlAsync(page, playerStreamName: chip, resolutionStrategy: "v2", source: "mp", CancellationToken.None);

    private sealed class Counts
    {
        public int Mp;
    }

    private static LocalLanPlayService CreateService(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> work,
        out Counts counts,
        bool healthAnswers = true,
        LocalServiceConnection? connection = null)
    {
        counts = new Counts();
        return CreateService(work, counts, healthAnswers, connection: connection);
    }

    private static LocalLanPlayService CreateService(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> work,
        Counts c,
        bool healthAnswers = true,
        V2HarvestHub? hub = null,
        LocalServiceConnection? connection = null)
    {
        var service = new LocalLanPlayService(
            new HttpClient(new ScriptHandler((request, ct) =>
            {
                var path = request.RequestUri?.AbsolutePath ?? "";
                if (path.EndsWith("/health", StringComparison.Ordinal))
                {
                    if (!healthAnswers)
                        throw new HttpRequestException("refused", new SocketException(10061));
                    return Task.FromResult(Json(HttpStatusCode.OK, Health));
                }

                if (path.EndsWith("/mp", StringComparison.Ordinal))
                    Interlocked.Increment(ref c.Mp);
                return work(request, ct);
            })),
            Options.Create(new GamesApiSettings
            {
                CallTimeoutSeconds = 5,
                MaxRetries = 0,
                RefreshSchedule = 60,
                M3U8CallTimeoutSeconds = 5
            }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance,
            connection: connection,
            mpHub: hub);
        service.DiscoverOverrideForTests = _ => Task.FromResult<string?>(null);
        service.DelayAsync = (_, _) => Task.CompletedTask;
        service.EndpointsForTests.Remember(Endpoint, DateTimeOffset.UtcNow);
        return service;
    }

    private static async Task WriteLineAsync(PipeWriter writer, string line)
    {
        await writer.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
    }

    private static HttpResponseMessage StreamedNdjson(PipeReader reader) =>
        new(HttpStatusCode.OK)
        {
            Content = new StreamContent(reader.AsStream())
            {
                Headers = { ContentType = MediaTypeHeaderValue.Parse(V2Ndjson.ContentType) },
            },
        };

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Ndjson(HttpStatusCode status, params string[] lines) =>
        new(status) { Content = new StringContent(string.Join("\n", lines) + "\n", Encoding.UTF8, V2Ndjson.ContentType) };

    private sealed class ScriptHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            next(request, cancellationToken);
    }
}