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

    private static LocalLanPlayService CreateService(string health, List<string> paths)
    {
        var service = new LocalLanPlayService(
            new HttpClient(new ScriptHandler(request =>
            {
                var path = request.RequestUri?.AbsolutePath ?? "";
                if (path.EndsWith("/health", StringComparison.Ordinal))
                    return Json(HttpStatusCode.OK, health);

                lock (paths)
                    paths.Add(path);
                return path.StartsWith("/play", StringComparison.Ordinal)
                    ? Json(HttpStatusCode.NotFound, "{}")
                    : Ndjson(HttpStatusCode.OK, NotCaptured);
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

    private sealed class ScriptHandler(Func<HttpRequestMessage, HttpResponseMessage> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(next(request));
    }
}
