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

/// <summary>Client#454: on return to the app the games are fetched at once, not at the next timer.</summary>
public sealed class GamesRefreshOnReturnTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly ConcurrentQueue<TaskCompletionSource<Dictionary<string, List<Game>>>> _calls = new();
    private readonly ConcurrentQueue<string?> _errors = new();
    private Dictionary<string, List<Game>>? _board;

    [Fact]
    public async Task RefreshOnReturn_FetchesAtOnce_EvenWhileAnEarlierFetchIsUnanswered()
    {
        // Arrange
        using var sut = Service();
        sut.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);

        // Act
        sut.RefreshOnReturn();
        await Until(() => _calls.Count == 2);
        _calls.Last().SetResult(Board("Northern League"));

        // Assert
        await Until(() => _board?.ContainsKey("Northern League") == true);
    }

    [Fact]
    public async Task AnAnswerFromBeforeTheReturn_DoesNotReplaceTheNewerBoard()
    {
        // Arrange
        using var sut = Service();
        sut.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);
        sut.RefreshOnReturn();
        await Until(() => _calls.Count == 2);
        _calls.Last().SetResult(Board("Northern League"));
        await Until(() => _board?.ContainsKey("Northern League") == true);

        // Act
        _calls.First().SetResult(Board("Southern League"));
        await Task.Delay(100);

        // Assert
        Assert.Equal(["Northern League"], _board!.Keys);
    }

    [Fact]
    public async Task AFailureFromBeforeTheReturn_IsNotShownAfterIt()
    {
        // Arrange
        using var sut = Service();
        sut.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);
        sut.RefreshOnReturn();
        await Until(() => _calls.Count == 2);

        // Act
        _calls.First().SetException(new ApiUnreachableException("nothing answered", new TimeoutException()));
        await Task.Delay(100);

        // Assert
        Assert.DoesNotContain(GamesServiceBanner.Unreachable, _errors);
    }

    [Fact]
    public async Task RefreshOnReturn_ClearsAnUnreachableBannerFromTheBackground()
    {
        // Arrange
        using var sut = Service();
        sut.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);
        _calls.First().SetException(new ApiUnreachableException("nothing answered", new TimeoutException()));
        await Until(() => _errors.LastOrDefault() == GamesServiceBanner.Unreachable);

        // Act
        sut.RefreshOnReturn();

        // Assert
        await Until(() => _errors.LastOrDefault() is null);
    }

    [Fact]
    public async Task RefreshOnReturn_BeforePollingHasStarted_DoesNothing()
    {
        // Arrange
        using var sut = Service();

        // Act
        sut.RefreshOnReturn();
        await Task.Delay(100);

        // Assert
        Assert.Empty(_calls);
    }

    private EnrichedGameService Service()
    {
        var api = _fixture.GetMock<IGamesCatalogApi>();
        api.Setup(a => a.GetAllGamesAsync(It.IsAny<bool>()))
            .Returns(() =>
            {
                var call = new TaskCompletionSource<Dictionary<string, List<Game>>>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                _calls.Enqueue(call);
                return call.Task;
            });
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
        return sut;
    }

    private Dictionary<string, List<Game>> Board(string league) => new() { [league] = [_fixture.Create<Game>()] };

    private static async Task Until(Func<bool> done)
    {
        for (var attempt = 0; attempt < 250 && !done(); attempt++)
        {
            await Task.Delay(20);
        }

        Assert.True(done());
    }
}
