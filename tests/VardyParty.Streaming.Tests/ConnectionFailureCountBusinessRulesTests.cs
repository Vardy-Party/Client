using System;
using System.Net.Http;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Business rules: local-service's endpoint is forgotten after three connection failures in a row, counted across
/// the whole app (Client#462).
/// </summary>
public sealed class ConnectionFailureCountBusinessRulesTests
{
    private const string Endpoint = "https://192.0.2.10:8756";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void AnOldFailure_DoesNotForgetAGoodEndpoint_OnceAnotherInstanceHasHadAnAnswer()
    {
        // Arrange
        var hub = new V2HarvestHub();
        var (first, second) = (NewClient(hub), NewClient(hub));
        first.EndpointsForTests.Remember(Endpoint, DateTimeOffset.UtcNow);
        for (var i = 1; i < LocalLanPlayService.ConnectionFailuresBeforeInvalidate; i++)
            first.ReportTransportFailure(Endpoint, _fixture.Create<HttpRequestException>());
        second.ReportServiceResponded();

        // Act
        first.ReportTransportFailure(Endpoint, _fixture.Create<HttpRequestException>());

        // Assert
        Assert.Equal(Endpoint, second.EndpointsForTests.LastGood);
    }

    [Fact]
    public void FailuresInARow_ForgetTheEndpoint_WhicheverInstancesSawThem()
    {
        // Arrange
        var hub = new V2HarvestHub();
        var first = NewClient(hub);
        first.EndpointsForTests.Remember(Endpoint, DateTimeOffset.UtcNow);

        // Act
        for (var i = 0; i < LocalLanPlayService.ConnectionFailuresBeforeInvalidate; i++)
            NewClient(hub).ReportTransportFailure(Endpoint, _fixture.Create<HttpRequestException>());

        // Assert
        Assert.Null(first.EndpointsForTests.LastGood);
    }

    private LocalLanPlayService NewClient(V2HarvestHub hub) =>
        new(
            _fixture.Create<HttpClient>(),
            Options.Create(_fixture.Create<GamesApiSettings>()),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance,
            mpHub: hub);
}
