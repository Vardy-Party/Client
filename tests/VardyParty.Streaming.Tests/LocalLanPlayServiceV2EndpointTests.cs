using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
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
/// LocalService 1.2+ advertises <c>v2.chrome</c> and serves <c>POST /v2</c> only;
/// older services advertise <c>mp.chrome</c> and serve <c>POST /mp</c>. The client must
/// pick the V2 route from the capability, never fall back to V1 <c>/play</c> for a V2 page.
/// </summary>
public class LocalLanPlayServiceV2EndpointTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private const string Endpoint = "http://10.0.0.4:5070";
    private const string NotCaptured = """{"type":"error","statusCode":404,"error":"M3U8 not captured from MP page."}""";

    [Fact]
    public async Task V2ChromeOnlyService_PostsToV2_NotMpOrPlay()
    {
        // Arrange
        var paths = new List<string>();
        var service = CreateService("""{"capabilities":["play.stream","v2","v2.chrome"],"version":"1.2.0"}""", paths);
        var page = $"https://streams.example.test/{_fixture.Create<Guid>():N}";

        // Act
        await service.ResolveM3U8UrlAsync(page, playerStreamName: null, resolutionStrategy: "v2", source: "mp", CancellationToken.None);

        // Assert
        Assert.Equal(["/v2"], paths);
    }

    [Fact]
    public async Task LegacyMpChromeService_StillPostsToMp()
    {
        // Arrange
        var paths = new List<string>();
        var service = CreateService("""{"capabilities":["play.stream","mp.chrome"],"version":"1.1.0"}""", paths);
        var page = $"https://streams.example.test/{_fixture.Create<Guid>():N}";

        // Act
        await service.ResolveM3U8UrlAsync(page, playerStreamName: null, resolutionStrategy: "v2", source: "mp", CancellationToken.None);

        // Assert
        Assert.Equal(["/mp"], paths);
    }

    [Fact]
    public async Task ServiceWithoutAnyV2Capability_ResolvesV2PageViaPlay()
    {
        // Arrange
        var paths = new List<string>();
        var service = CreateService("""{"capabilities":["play.stream"],"version":"1.2.0"}""", paths);
        var page = $"https://streams.example.test/{_fixture.Create<Guid>():N}";

        // Act
        await service.ResolveM3U8UrlAsync(page, playerStreamName: null, resolutionStrategy: "v2", source: "mp", CancellationToken.None);

        // Assert
        var requested = Assert.Single(paths);
        Assert.StartsWith("/play", requested, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RouteChosenBeforeCapabilityCacheIsCleared_StillPostsToV2()
    {
        // Arrange - the first harvest holds the V2 lane; the second call has already chosen /v2
        // from its capability snapshot and waits for the lane when the cache is cleared.
        var paths = new List<string>();
        var firstPostSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = CreateService(
            """{"capabilities":["play.stream","v2","v2.chrome"],"version":"1.2.0"}""",
            paths,
            onPost: async (count) =>
            {
                if (count != 1)
                    return;
                firstPostSeen.TrySetResult();
                await releaseFirstPost.Task;
            });
        var first = service.ResolveM3U8UrlAsync(
            $"https://streams.example.test/{_fixture.Create<Guid>():N}", null, "v2", "mp", CancellationToken.None);
        await firstPostSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = service.ResolveM3U8UrlAsync(
            $"https://streams.example.test/{_fixture.Create<Guid>():N}", null, "v2", "mp", CancellationToken.None);
        await Task.Delay(200);

        // Act
        service.SetCapabilitiesForTests();
        releaseFirstPost.SetResult();
        await first;
        await second;

        // Assert
        Assert.Equal(["/v2", "/v2"], paths);
    }

    [Fact]
    public async Task V2ServiceError_NamesTheRouteThatWasCalled()
    {
        // Arrange
        var paths = new List<string>();
        var service = CreateService(
            """{"capabilities":["play.stream","v2.chrome"],"version":"1.2.0"}""",
            paths,
            postStatus: HttpStatusCode.InternalServerError);
        var page = $"https://streams.example.test/{_fixture.Create<Guid>():N}";

        // Act
        var failure = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() =>
            service.ResolveM3U8UrlAsync(page, playerStreamName: null, resolutionStrategy: "v2", source: "mp", CancellationToken.None));

        // Assert
        Assert.Contains("POST /v2 returned 500", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("vpn exit is offline")]
    [InlineData("no vpn profile on this local-service")]
    [InlineData("vpn egress not verified")]
    public async Task V2Post503VpnRefusal_IsVpnRefused_NotAServiceError_NotRetryable(string error)
    {
        // Arrange - LocalService answers a VPN-wanted POST /v2 with a plain 503 JSON body, before any NDJSON
        var paths = new List<string>();
        var service = CreateService(
            """{"capabilities":["play.stream","v2.chrome"],"version":"1.2.0"}""",
            paths,
            postStatus: HttpStatusCode.ServiceUnavailable,
            postBody: $"{{\"error\":\"{error}\"}}");
        var page = $"https://streams.example.test/{_fixture.Create<Guid>():N}";

        // Act
        var failure = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() =>
            service.ResolveM3U8UrlAsync(page, playerStreamName: null, resolutionStrategy: "v2", source: "mp", CancellationToken.None));

        // Assert
        Assert.Equal(LocalServiceUnavailableReason.VpnRefused, failure.Reason);
        Assert.False(failure.IsRetryable);
        Assert.Contains("/v2", paths);
    }

    [Fact]
    public async Task V2Post503WithAnUnrelatedError_IsStillAServiceError()
    {
        // Arrange
        var paths = new List<string>();
        var service = CreateService(
            """{"capabilities":["play.stream","v2.chrome"],"version":"1.2.0"}""",
            paths,
            postStatus: HttpStatusCode.ServiceUnavailable,
            postBody: "{\"error\":\"busy\"}");
        var page = $"https://streams.example.test/{_fixture.Create<Guid>():N}";

        // Act
        var failure = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() =>
            service.ResolveM3U8UrlAsync(page, playerStreamName: null, resolutionStrategy: "v2", source: "mp", CancellationToken.None));

        // Assert
        Assert.Equal(LocalServiceUnavailableReason.ServiceError, failure.Reason);
    }

    private static LocalLanPlayService CreateService(
        string health,
        List<string> paths,
        Func<int, Task>? onPost = null,
        HttpStatusCode postStatus = HttpStatusCode.OK,
        string postBody = "{}")
    {
        var service = new LocalLanPlayService(
            new HttpClient(new ScriptHandler(async request =>
            {
                var path = request.RequestUri?.AbsolutePath ?? "";
                if (path.EndsWith("/health", StringComparison.Ordinal))
                    return Json(HttpStatusCode.OK, health);


                int count;
                lock (paths)
                {
                    paths.Add(path);
                    count = paths.Count;
                }

                if (onPost is not null)
                    await onPost(count);
                if (path.StartsWith("/play", StringComparison.Ordinal))
                    return Json(HttpStatusCode.NotFound, "{}");
                return postStatus == HttpStatusCode.OK
                    ? Ndjson(HttpStatusCode.OK, NotCaptured)
                    : Json(postStatus, postBody);
            })),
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
        service.EndpointsForTests.Remember(Endpoint, DateTimeOffset.UtcNow);
        return service;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Ndjson(HttpStatusCode status, params string[] lines) =>
        new(status) { Content = new StringContent(string.Join("\n", lines) + "\n", Encoding.UTF8, V2Ndjson.ContentType) };

    private sealed class ScriptHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            next(request);
    }
}
