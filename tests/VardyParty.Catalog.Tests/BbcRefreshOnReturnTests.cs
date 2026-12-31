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

/// <summary>Client#461: on return to the app the scores are fetched at once, even while an older fetch is unanswered.</summary>
public sealed class BbcRefreshOnReturnTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly ConcurrentQueue<TaskCompletionSource<List<BbcFixture>>> _calls = new();
    private volatile List<BbcFixture>? _matched;
    private int _boards;

    [Fact]
    public async Task RefreshOnReturn_FetchesScoresAtOnce_EvenWhileAnEarlierFetchIsUnanswered()
    {
        // Arrange
        using var sut = Service();
        sut.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);

        // Act
        sut.RefreshOnReturn();
        await Until(() => _calls.Count == 2);
        _calls.Last().SetResult([Reading(70)]);

        // Assert
        await Until(() => _matched?.SingleOrDefault()?.Minute == 70);
    }

    [Theory]
    [InlineData(true, 10)]
    // Further on than the newer answer, so only its age can keep it off the board.
    [InlineData(false, 80)]
    public async Task BusinessRule_AnOlderAnswerNeverReplacesANewerOne(bool earlierAnswersFirst, int earlierMinute)
    {
        // Arrange
        using var sut = Service();
        sut.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);
        sut.RefreshOnReturn();
        await Until(() => _calls.Count == 2);
        var earlier = _calls.First();
        var later = _calls.Last();
        List<BbcFixture> old = [Reading(earlierMinute, homeScore: 3)];
        List<BbcFixture> fresh = [Reading(70, homeScore: 2)];

        // Act
        if (earlierAnswersFirst)
        {
            earlier.SetResult(old);
            await Until(() => _matched?.SingleOrDefault()?.Minute == earlierMinute);
            later.SetResult(fresh);
        }
        else
        {
            later.SetResult(fresh);
            await Until(() => _matched?.SingleOrDefault()?.Minute == 70);
            earlier.SetResult(old);
        }

        await Task.Delay(100);

        // Assert
        Assert.Equal(70, _matched!.Single().Minute);
        Assert.Equal(2, _matched!.Single().HomeScore);
    }

    [Fact]
    public async Task ADroppedEarlierAnswer_IsNotHeldAgainstTheNextReading()
    {
        // Arrange
        using var sut = Service();
        sut.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);
        sut.RefreshOnReturn();
        await Until(() => _calls.Count == 2);
        _calls.Last().SetResult([Reading(70)]);
        await Until(() => _matched?.SingleOrDefault()?.Minute == 70);
        // An answer from before the return that reads further on than the newer one.
        _calls.First().SetResult([Reading(80)]);
        await Task.Delay(100);
        var minuteAfterTheOldAnswer = _matched!.Single().Minute;

        // Act
        sut.RefreshOnReturn();
        await Until(() => _calls.Count == 3);
        _calls.Last().SetResult([Reading(75)]);

        // Assert
        await Until(() => _matched?.SingleOrDefault()?.Minute == 75);
        Assert.Equal(70, minuteAfterTheOldAnswer);
    }

    [Fact]
    public async Task AnEarlierFailure_DoesNotReleaseTheHeldBoard_WhileTheReturnsFetchIsUnderWay()
    {
        // Arrange
        using var sut = Service();
        sut.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);
        sut.RefreshOnReturn();
        await Until(() => _calls.Count == 2);

        // Act
        _calls.First().SetException(new BbcFixturesUnavailableException(2));
        await Task.Delay(100);
        var boardsBeforeTheAnswer = Volatile.Read(ref _boards);
        _calls.Last().SetResult([Reading(70)]);

        // Assert
        await Until(() => Volatile.Read(ref _boards) > 0);
        Assert.Equal(0, boardsBeforeTheAnswer);
    }

    [Fact]
    public async Task TheReturnsFailure_ReleasesTheHeldBoard_WhileAnEarlierFetchIsStillUnanswered()
    {
        // Arrange
        using var sut = Service();
        sut.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);
        sut.RefreshOnReturn();
        await Until(() => _calls.Count == 2);

        // Act
        _calls.Last().SetException(new BbcFixturesUnavailableException(2));

        // Assert
        await Until(() => Volatile.Read(ref _boards) > 0);
        Assert.False(_calls.First().Task.IsCompleted);
    }

    [Fact]
    public async Task TimerPolling_ResumesOnlyOnceBothOverlappingFetchesHaveFinished()
    {
        // Arrange
        using var sut = Service(bbcRefreshSeconds: 1);
        sut.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);
        sut.RefreshOnReturn();
        await Until(() => _calls.Count == 2);
        var earlier = _calls.First();
        _calls.Last().SetResult([Reading(70)]);
        await Task.Delay(1300);
        var callsWhileOneIsUnanswered = _calls.Count;

        // Act
        earlier.SetResult([Reading(10)]);

        // Assert
        await Until(() => _calls.Count == 3);
        Assert.Equal(2, callsWhileOneIsUnanswered);
    }

    private EnrichedGameService Service(int bbcRefreshSeconds = 3600)
    {
        var api = _fixture.GetMock<IGamesCatalogApi>();
        api.Setup(a => a.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(new Dictionary<string, List<Game>> { ["League Alpha"] = [_fixture.Create<Game>()] });
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        bbc.Setup(b => b.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                var call = new TaskCompletionSource<List<BbcFixture>>(TaskCreationOptions.RunContinuationsAsynchronously);
                _calls.Enqueue(call);
                return call.Task;
            });
        var matcher = _fixture.GetMock<IGameMatcher>();
        matcher.Setup(m => m.EnrichGames(It.IsAny<List<Game>>(), It.IsAny<List<BbcFixture>>(), It.IsAny<string>()))
            .Callback<List<Game>, List<BbcFixture>, string>((_, fixtures, _) => _matched = fixtures);
        var sut = new EnrichedGameService(
            api.Object,
            bbc.Object,
            matcher.Object,
            Options.Create(new BbcFixturesSettings { RefreshSchedule = bbcRefreshSeconds, CallTimeoutSeconds = 5, MaxRetries = 0 }),
            Options.Create(new GamesApiSettings
            {
                RefreshSchedule = 3600,
                CallTimeoutSeconds = 5,
                M3U8CallTimeoutSeconds = 5,
                MaxRetries = 0
            }),
            NullLogger<EnrichedGameService>.Instance);
        sut.GamesStream.Subscribe(board =>
        {
            if (board is not null) Interlocked.Increment(ref _boards);
        });
        return sut;
    }

    private BbcFixture Reading(int minute, int homeScore = 1) => _fixture.Create<BbcFixture>() with
    {
        Home = "Alpha Rovers",
        Away = "Beta Town",
        KickoffUtc = DateTime.MinValue,
        Status = "Live",
        IsFinished = false,
        IsInProgress = true,
        IsHalfTime = false,
        Minute = minute,
        HomeScore = homeScore,
        AwayScore = 0,
        PenaltyHomeScore = null,
        PenaltyAwayScore = null,
        PenaltyWinnerGoals = null
    };

    private static async Task Until(Func<bool> done)
    {
        for (var attempt = 0; attempt < 250 && !done(); attempt++)
        {
            await Task.Delay(20);
        }

        Assert.True(done());
    }
}
