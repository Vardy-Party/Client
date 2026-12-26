using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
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

/// <summary>Client#376: watching an install must not disturb what the app knows about the running service.</summary>
public sealed class PeekServiceVersionTests
{
    private const string Endpoint = "http://10.0.0.4:5070";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task Peek_ReadsTheRunningVersionAndKeepsTheCachedEndpoint()
    {
        // Arrange
        var version = _fixture.Create<string>();
        var sut = Service(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { version }), Encoding.UTF8, "application/json"),
        });

        // Act
        var seen = await sut.PeekServiceVersionAsync();

        // Assert
        Assert.Equal(version, seen);
        Assert.Null(sut.DiscoveredServiceVersion);
        Assert.Equal(Endpoint, await sut.GetServiceBaseUrlAsync());
    }

    [Fact]
    public async Task Peek_WhenNothingAnswers_IsNullAndKeepsTheCachedEndpoint()
    {
        // Arrange
        var sut = Service(_ => throw new HttpRequestException(_fixture.Create<string>()));

        // Act
        var seen = await sut.PeekServiceVersionAsync();

        // Assert
        Assert.Null(seen);
        Assert.Equal(Endpoint, await sut.GetServiceBaseUrlAsync());
    }

    private static LocalLanPlayService Service(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var service = new LocalLanPlayService(
            new HttpClient(new Handler(respond)),
            Options.Create(new GamesApiSettings { CallTimeoutSeconds = 5, MaxRetries = 0, RefreshSchedule = 60, M3U8CallTimeoutSeconds = 5 }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance);
        service.DiscoverOverrideForTests = _ => Task.FromResult<string?>(null);
        service.EndpointsForTests.Remember(Endpoint, DateTimeOffset.UtcNow);
        return service;
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
