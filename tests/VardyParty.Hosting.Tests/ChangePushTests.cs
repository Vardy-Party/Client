using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#455: when an announced change makes the games be fetched, and how often.</summary>
public sealed class ChangePushTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly ChangeVersions _versions = new();
    private readonly FakeTimeProvider _time = new();
    private readonly Queue<string?> _headers = new();
    private int _fetches;

    [Fact]
    public async Task BusinessRule_AHigherVersion_FetchesAtOnce_AndAnEqualAnswerIsEnough()
    {
        // Arrange
        var sut = Sut("teamAliases=20");

        // Act
        sut.Announced(Changed(ChangeVersions.TeamAliases, 20));
        await Advance(TimeSpan.FromMinutes(1));

        // Assert
        Assert.Equal(1, _fetches);
    }

    [Theory]
    [InlineData(ChangeVersions.TeamAliases)]
    [InlineData(ChangeVersions.LeagueAliases)]
    [InlineData(ChangeVersions.IgnoredLeagues)]
    public async Task BusinessRule_EveryCatalogKind_FetchesTheGames(string kind)
    {
        // Arrange
        var sut = Sut($"{kind}=20");

        // Act
        sut.Announced(Changed(kind, 20));
        await Advance(TimeSpan.FromSeconds(1));

        // Assert
        Assert.Equal(1, _fetches);
    }

    [Theory]
    [InlineData(ChangeVersions.VpnBestServer)]
    [InlineData("somethingNewer")]
    public async Task BusinessRule_AnotherRoutesOrAnUnknownKind_DoesNotFetchTheGames(string kind)
    {
        // Arrange
        var sut = Sut();

        // Act
        sut.Announced(Changed(kind, 20));
        await Advance(TimeSpan.FromMinutes(1));

        // Assert
        Assert.Equal(0, _fetches);
    }

    [Fact]
    public async Task BusinessRule_AVersionAlreadyReported_DoesNotFetch()
    {
        // Arrange
        var sut = Sut();
        _versions.Report(ChangeVersions.Read(ChangeHeader.Response("teamAliases=20")));

        // Act
        sut.Announced(Changed(ChangeVersions.TeamAliases, 20));
        await Advance(TimeSpan.FromMinutes(1));

        // Assert
        Assert.Equal(0, _fetches);
    }

    [Theory]
    [InlineData(null)] // the hub read timed out
    [InlineData("teamAliases=19")] // an older copy
    public async Task BusinessRule_AMissingOrOlderVersion_IsAskedAgainALimitedNumberOfTimes(string? header)
    {
        // Arrange
        var sut = Sut(header, header, header, header, header, header);

        // Act
        sut.Announced(Changed(ChangeVersions.TeamAliases, 20));
        await Advance(TimeSpan.FromMinutes(2));

        // Assert
        Assert.Equal(1 + ChangeVersions.RetryDelays.Count, _fetches);
    }

    [Fact]
    public async Task BusinessRule_AskingAgainStops_OnceTheVersionIsThere()
    {
        // Arrange
        var sut = Sut(null, "teamAliases=21", null, null);

        // Act
        sut.Announced(Changed(ChangeVersions.TeamAliases, 20));
        await Advance(TimeSpan.FromMinutes(2));

        // Assert
        Assert.Equal(2, _fetches);
    }

    [Fact]
    public async Task BusinessRule_TheSameMessageAgain_WhileAsking_DoesNotFetchAgain()
    {
        // Arrange
        var sut = Sut(null, "teamAliases=20");
        sut.Announced(Changed(ChangeVersions.TeamAliases, 20));

        // Act
        sut.Announced(Changed(ChangeVersions.TeamAliases, 20));

        // Assert
        Assert.Equal(1, _fetches);
        await Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2, _fetches);
    }

    [Fact]
    public async Task BusinessRule_ANewerChangeWhileWaiting_IsFetchedAtOnce()
    {
        // Arrange
        var sut = Sut("teamAliases=19", "teamAliases=30");
        sut.Announced(Changed(ChangeVersions.TeamAliases, 20));

        // Act
        sut.Announced(Changed(ChangeVersions.TeamAliases, 30));

        // Assert (no time passes on the fake clock)
        for (var attempt = 0; attempt < 250 && Volatile.Read(ref _fetches) < 2; attempt++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(2, _fetches);
        await Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2, _fetches);
    }

    [Fact]
    public async Task BusinessRule_SavesWhileAFetchIsUnanswered_AreFetchedOnce_WhenItReturns()
    {
        // Arrange
        var sut = Held();
        sut.Announced(Changed(ChangeVersions.TeamAliases, 20));
        sut.Announced(Changed(ChangeVersions.TeamAliases, 30));
        sut.Announced(Changed(ChangeVersions.LeagueAliases, 31));
        var whileUnanswered = _fetches;

        // Act
        _held.Dequeue().SetResult();
        await FetchedAgain();
        await Advance(TimeSpan.FromSeconds(1));

        // Assert
        Assert.Equal(1, whileUnanswered);
        Assert.Equal(2, _fetches);
    }

    [Fact]
    public async Task BusinessRule_ANewerSave_DoesNotWaitForAFetchThatHangs()
    {
        // Arrange
        var sut = Held();
        sut.Announced(Changed(ChangeVersions.TeamAliases, 20));
        await Advance(TimeSpan.FromSeconds(30));
        var beforeTheSave = _fetches;

        // Act
        sut.Announced(Changed(ChangeVersions.TeamAliases, 30));
        await FetchedAgain();
        await Advance(TimeSpan.FromSeconds(1));

        // Assert
        Assert.Equal(1, beforeTheSave);
        Assert.Equal(2, _fetches);
    }

    private readonly Queue<TaskCompletionSource> _held = new();
    private readonly TaskCompletionSource _secondHeldFetch = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The follower resumes on the thread pool, so its next fetch is awaited rather than given a moment.
    private Task FetchedAgain() => _secondHeldFetch.Task.WaitAsync(TimeSpan.FromSeconds(5));

    private CatalogChangeFollower Held()
    {
        var games = _fixture.GetMock<IEnrichedGameService>();
        games.Setup(g => g.FetchNowAsync()).Returns(() =>
        {
            var call = new TaskCompletionSource();
            _held.Enqueue(call);
            if (Interlocked.Increment(ref _fetches) == 2)
            {
                _secondHeldFetch.TrySetResult();
            }

            return call.Task;
        });
        return new CatalogChangeFollower(games.Object, _versions, _time);
    }

    private static Dictionary<string, long> Changed(string kind, long version) => new() { [kind] = version };

    private CatalogChangeFollower Sut(params string?[] headers)
    {
        foreach (var header in headers)
        {
            _headers.Enqueue(header);
        }

        var games = _fixture.GetMock<IEnrichedGameService>();
        games.Setup(g => g.FetchNowAsync()).Returns(() =>
        {
            Interlocked.Increment(ref _fetches);
            _versions.Report(ChangeVersions.Read(ChangeHeader.Response(_headers.Count > 0 ? _headers.Dequeue() : null)));
            return Task.CompletedTask;
        });
        return new CatalogChangeFollower(games.Object, _versions, _time);
    }

    // A second at a time, letting each continuation run.
    private async Task Advance(TimeSpan span)
    {
        for (var passed = TimeSpan.Zero; passed < span; passed += TimeSpan.FromSeconds(1))
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1);
        }
    }
}

internal static class ChangeHeader
{
    public static HttpResponseMessage Response(string? header)
    {
        var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        if (header is not null)
        {
            response.Headers.TryAddWithoutValidation(ChangeVersions.HeaderName, header);
        }

        return response;
    }
}
