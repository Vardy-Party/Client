using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Catalog.Tests;

/// <summary>Client#465: a games fetch with no usable answer leaves the board on screen and says so.</summary>
public sealed class GamesBoardKeptOnBadAnswerTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly ConcurrentQueue<string?> _errors = new();
    private volatile Dictionary<string, List<Game>>? _board;

    [Fact]
    public async Task ABadAnswer_KeepsTheBoardAndSaysSo()
    {
        // Arrange
        var api = _fixture.GetMock<IGamesCatalogApi>();
        api.SetupSequence(a => a.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(Board("League Alpha"))
            .ThrowsAsync(new ApiBadAnswerException("429"));
        using var sut = await PollingService(api);

        // Act
        await sut.FetchNowAsync();

        // Assert
        Assert.Equal(["League Alpha"], _board!.Keys);
        Assert.Equal(GamesServiceBanner.BadAnswer, _errors.Last());
    }

    [Fact]
    public async Task TheNextGoodAnswer_ClearsTheMessage()
    {
        // Arrange
        var api = _fixture.GetMock<IGamesCatalogApi>();
        api.SetupSequence(a => a.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(Board("League Alpha"))
            .ThrowsAsync(new ApiBadAnswerException("429"))
            .ReturnsAsync(Board("League Beta"));
        using var sut = await PollingService(api);
        await sut.FetchNowAsync();
        Assert.Contains(GamesServiceBanner.BadAnswer, _errors);

        // Act
        await sut.FetchNowAsync();

        // Assert
        Assert.Equal(["League Beta"], _board!.Keys);
        Assert.Null(_errors.Last());
    }

    private async Task<EnrichedGameService> PollingService(Mock<IGamesCatalogApi> api)
    {
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        bbc.Setup(b => b.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var sut = new EnrichedGameService(
            api.Object,
            bbc.Object,
            _fixture.GetMock<IGameMatcher>().Object,
            Options.Create(new BbcFixturesSettings { RefreshSchedule = 3600, CallTimeoutSeconds = 5, MaxRetries = 0 }),
            Options.Create(new GamesApiSettings
            {
                RefreshSchedule = 3600,
                CallTimeoutSeconds = 5,
                M3U8CallTimeoutSeconds = 5,
                MaxRetries = 0
            }),
            NullLogger<EnrichedGameService>.Instance);
        sut.GamesStream.Subscribe(board => _board = board);
        sut.ErrorStream.Subscribe(error => _errors.Enqueue(error));
        sut.StartBackgroundPolling();
        for (var attempt = 0; attempt < 250 && _board is null; attempt++)
        {
            await Task.Delay(20);
        }

        Assert.NotNull(_board);
        return sut;
    }

    private Dictionary<string, List<Game>> Board(string league) => new() { [league] = [_fixture.Create<Game>()] };
}
