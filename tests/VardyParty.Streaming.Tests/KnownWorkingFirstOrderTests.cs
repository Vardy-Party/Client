using AutoFixture;
using VardyParty.TestSupport;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Streaming;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Business rules for find-streams order (Jon, 6 Dec 2026: "should be recommending known
/// working streams first"): 1) pages working for this match (crowd High/Medium or seen
/// working here), 2) hosts that worked on other matches (or crowd Low), 3) the rest,
/// and hosts with repeated recent failures last.
/// </summary>
public class KnownWorkingFirstOrderTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [Trait("Protocol", "CLI-FS-01")]
    [InlineData(null, true, false, true, StreamKnownWorkingTier.WorkingForThisMatch)]
    [InlineData(null, false, false, true, StreamKnownWorkingTier.Demoted)]
    [InlineData(RecommendationConfidence.High, false, false, true, StreamKnownWorkingTier.Demoted)]
    [InlineData(RecommendationConfidence.High, false, false, false, StreamKnownWorkingTier.WorkingForThisMatch)]
    [InlineData(RecommendationConfidence.Medium, false, false, false, StreamKnownWorkingTier.WorkingForThisMatch)]
    [InlineData(RecommendationConfidence.Low, false, false, false, StreamKnownWorkingTier.WorkedBefore)]
    [InlineData(null, false, true, false, StreamKnownWorkingTier.WorkedBefore)]
    [InlineData(RecommendationConfidence.None, false, false, false, StreamKnownWorkingTier.Unknown)]
    [InlineData(null, false, false, false, StreamKnownWorkingTier.Unknown)]
    public void Classify_PutsEachRowInItsTier(
        RecommendationConfidence? crowd,
        bool workedHere,
        bool hostWorked,
        bool demoted,
        StreamKnownWorkingTier expected)
    {
        // Arrange
        // Act
        var tier = StreamTestOrderPolicy.Classify(crowd, workedHere, hostWorked, demoted);

        // Assert
        Assert.Equal(expected, tier);
    }

    [Fact]
    [Trait("Protocol", "CLI-FS-01")]
    public void PrioritiseKnownWorking_IsStableWithinATier()
    {
        // Arrange
        var order = new[] { 5, 4, 3, 2, 1, 0 };
        var tiers = new Dictionary<int, StreamKnownWorkingTier>
        {
            [5] = StreamKnownWorkingTier.Unknown,
            [4] = StreamKnownWorkingTier.Demoted,
            [3] = StreamKnownWorkingTier.WorkedBefore,
            [2] = StreamKnownWorkingTier.Unknown,
            [1] = StreamKnownWorkingTier.WorkingForThisMatch,
            [0] = StreamKnownWorkingTier.WorkedBefore,
        };

        // Act
        var result = StreamTestOrderPolicy.PrioritiseKnownWorking(order, i => tiers[i]);

        // Assert
        Assert.Equal(new[] { 1, 3, 0, 5, 2, 4 }, result);
    }

    [Fact]
    [Trait("Protocol", "CLI-FS-01")]
    public async Task FindStreams_TestsKnownWorkingPagesFirstAndDemotedHostsLast()
    {
        // Arrange: six V1 rows; crowd says "e" is High; this device saw "c" work for this
        // match, "b"'s host work on another match, and "a"'s host fail twice just now.
        var now = new DateTimeOffset(2026, 12, 6, 18, 45, 0, TimeSpan.Zero);
        var history = StreamOutcomeHistory.ForTests(() => now);
        var game = new Game { ApiLeague = "league-alpha", Home = "Home United", Away = "Away City", League = "League Alpha" };
        var match = StreamOutcomeHistory.MatchKey(game.ApiLeague, game.Home, game.Away);
        history.Record(match, "https://c.example/live", null, "working");
        history.Record("league-beta|x|y", "https://b.example/other-match", null, "working");
        history.Record(match, "https://a.example/live", null, "failed");
        history.Record("league-beta|x|y", "https://a.example/old", null, "failed");

        var streams = new[] { "a", "b", "c", "d", "e", "f" }
            .Select(h => new StreamModel { Url = $"https://{h}.example/live", Channel = h, Source = "fb" })
            .ToList();
        var api = _fixture.GetMock<IApiService>();
        api.Setup(a => a.GetStreamsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync(new StreamResponse { Streams = streams });
        var health = _fixture.GetMock<IStreamHealthService>();
        health.Setup(h => h.GetRecommendationsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationResponse
            {
                Confidence = RecommendationConfidence.High,
                HasData = true,
                Recommended = [new RecommendationItem { Url = "https://e.example/live", Confidence = RecommendationConfidence.High }]
            });
        var sut = new StreamSelectionCoordinator(api.Object, health.Object, NullLogger<StreamSelectionCoordinator>.Instance, history);

        // Act
        await sut.InitializeAsync(game);
        var order = sut.GetOrderedCandidates().Select(c => c.Stream.Channel).ToList();

        // Assert
        Assert.Equal(new[] { "e", "c", "b", "d", "f", "a" }, order);
    }

    [Fact]
    [Trait("Protocol", "CLI-FS-01")]
    public async Task FindStreams_WithoutAnyHistory_KeepsTheCrowdOrder()
    {
        // Arrange
        var streams = new[] { "a", "b", "c" }
            .Select(h => new StreamModel { Url = $"https://{h}.example/live", Channel = h, Source = "fb" })
            .ToList();
        var api = _fixture.GetMock<IApiService>();
        api.Setup(a => a.GetStreamsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync(new StreamResponse { Streams = streams });
        var health = _fixture.GetMock<IStreamHealthService>();
        health.Setup(h => h.GetRecommendationsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationResponse
            {
                Confidence = RecommendationConfidence.High,
                HasData = true,
                Recommended = [new RecommendationItem { Url = "https://c.example/live", Confidence = RecommendationConfidence.Medium }]
            });
        var sut = new StreamSelectionCoordinator(api.Object, health.Object, NullLogger<StreamSelectionCoordinator>.Instance, new StreamOutcomeHistory());

        // Act
        await sut.InitializeAsync(new Game { ApiLeague = "l", Home = "h", Away = "a" });

        // Assert
        Assert.Equal(new[] { "c", "a", "b" }, sut.GetOrderedCandidates().Select(c => c.Stream.Channel));
    }

    [Fact]
    [Trait("Protocol", "CLI-FS-01")]
    public async Task ReportHealth_RecordsTheVerdictLocally_EvenWithDataCollectionOff()
    {
        // Arrange: the outcome memory never leaves the device, so the opt-in does not gate it.
        var history = new StreamOutcomeHistory();
        var prefs = new InMemoryStreamHealthDataCollectionPreferencesStore();
        prefs.SaveStreamHealthDataCollectionEnabled(false);
        var sut = new StreamHealthService(
            new HttpClient(new FailHandler()),
            Options.Create(new APISettings { HeadlessBaseUrl = "https://api.example.test" }),
            prefs,
            NullLogger<StreamHealthService>.Instance,
            history);

        // Act
        await sut.ReportHealthAsync("league-alpha", "Home United", "Away City",
            new StreamHealthReport { StreamUrl = "https://donno.example/k47.php", Status = "working" });

        // Assert
        Assert.True(history.WorkedHereRecently(
            StreamOutcomeHistory.MatchKey("league-alpha", "Home United", "Away City"),
            "https://donno.example/k47.php",
            null));
    }

    private sealed class FailHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("no network in this test: data collection is off");
    }
}
