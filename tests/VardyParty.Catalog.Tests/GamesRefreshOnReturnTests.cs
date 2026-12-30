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
        _calls.Last().SetResult(Board("League Alpha"));

        // Assert
        await Until(() => _board?.ContainsKey("League Alpha") == true);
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
        _calls.Last().SetResult(Board("League Alpha"));
        await Until(() => _board?.ContainsKey("League Alpha") == true);

        // Act
        _calls.First().SetResult(Board("League Beta"));
        await Task.Delay(100);

        // Assert
        Assert.Equal(["League Alpha"], _board!.Keys);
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

    [Theory]
    [InlineData(typeof(ApiUnreachableException), GamesServiceBanner.Unreachable)]
    [InlineData(typeof(ApiBadAnswerException), GamesServiceBanner.BadAnswer)]
    public async Task RefreshOnReturn_ClearsAFetchBannerFromTheBackground(Type failure, string banner)
    {
        // Arrange
        using var sut = Service();
        sut.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);
        _calls.First().SetException((Exception)Activator.CreateInstance(failure)!);
        await Until(() => _errors.LastOrDefault() == banner);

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

    [Fact]
    public async Task TheSystemDownMessage_IsNotOverlappedByAnEarlierFetchsAnswer()
    {
        // Arrange
        using var sut = Service();
        sut.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);
        sut.RefreshOnReturn();
        await Until(() => _calls.Count == 2);
        var earlier = _calls.First();
        var overlapped = false;
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishing = false;
        sut.ErrorStream.Subscribe(error =>
        {
            if (error is null)
            {
                overlapped |= Volatile.Read(ref publishing);
                return;
            }

            Volatile.Write(ref publishing, true);
            // The earlier fetch answers while this message is still being published.
            earlier.SetResult(Board("League Beta"));
            Thread.Sleep(300);
            Volatile.Write(ref publishing, false);
            shown.TrySetResult();
        });

        // Act
        _calls.Last().SetException(new ApiSystemDownException("down"));
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Until(() => _board?.ContainsKey("League Beta") == true);

        // Assert
        Assert.False(overlapped);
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
