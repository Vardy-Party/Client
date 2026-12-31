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

/// <summary>Client#462: the connection-failure count belongs to the app, like the endpoint it forgets.</summary>
public sealed class ConnectionFailureCountTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void AFailureSeenByOneInstance_IsCountedByTheOthers()
    {
        // Arrange
        var hub = new V2HarvestHub();
        var (first, second) = (NewClient(hub), NewClient(hub));

        // Act
        first.ReportTransportFailure(_fixture.Create<Uri>().ToString(), _fixture.Create<HttpRequestException>());

        // Assert
        Assert.Equal(1, second.ConsecutiveConnectionFailuresForTests);
    }

    [Fact]
    public void AResponseSeenByOneInstance_ClearsTheCountForTheOthers()
    {
        // Arrange
        var hub = new V2HarvestHub();
        var (first, second) = (NewClient(hub), NewClient(hub));
        first.ReportTransportFailure(_fixture.Create<Uri>().ToString(), _fixture.Create<HttpRequestException>());

        // Act
        second.ReportServiceResponded();

        // Assert
        Assert.Equal(0, first.ConsecutiveConnectionFailuresForTests);
    }

    private LocalLanPlayService NewClient(V2HarvestHub hub) =>
        new(
            _fixture.Create<HttpClient>(),
            Options.Create(_fixture.Create<GamesApiSettings>()),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance,
            mpHub: hub);
}
