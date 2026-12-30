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

/// <summary>Client#455: an announced change fetches the games at once.</summary>
public sealed class GamesFetchNowTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly ConcurrentQueue<TaskCompletionSource<Dictionary<string, List<Game>>>> _calls = new();
    private Dictionary<string, List<Game>>? _board;

    [Fact]
    public async Task FetchNow_WhileAnEarlierFetchIsUnanswered_FetchesAndEndsWithItsBoardShown()
    {
        // Arrange
        using var sut = Service();
        sut.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);

        // Act
        var fetching = sut.FetchNowAsync();
        await Until(() => _calls.Count == 2);
        _calls.Last().SetResult(new Dictionary<string, List<Game>> { ["League Alpha"] = [] });
        await fetching;

        // Assert
        Assert.Equal(["League Alpha"], _board!.Keys);
    }

    [Fact]
    public async Task FetchNow_BeforePollingStarted_DoesNothing()
    {
        // Arrange
        using var sut = Service();

        // Act
        await sut.FetchNowAsync();

        // Assert
        Assert.Empty(_calls);
    }

    private EnrichedGameService Service()
    {
        var api = _fixture.GetMock<IGamesCatalogApi>();
        api.Setup(a => a.GetAllGamesAsync(It.IsAny<bool>())).Returns(() =>
        {
            var call = new TaskCompletionSource<Dictionary<string, List<Game>>>();
            _calls.Enqueue(call);
            return call.Task;
        });
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        bbc.Setup(b => b.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var service = new EnrichedGameService(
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
            NullLogger<EnrichedGameService>.Instance,
            initialEnrichmentValve: TimeSpan.Zero);
        service.GamesStream.Subscribe(board => _board = board);
        return service;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var attempt = 0; attempt < 250 && !done(); attempt++)
        {
            await Task.Delay(20);
        }

        Assert.True(done());
    }
}
