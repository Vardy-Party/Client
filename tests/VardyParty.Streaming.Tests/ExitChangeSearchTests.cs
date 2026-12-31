using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.LocalService.V2;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Client#456: after the exit changes, a search that runs is run again (nothing measured through the old
/// exit counts and no link from it is used), and a player that is open is left alone.
/// </summary>
public class ExitChangeSearchTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly ViewingActivity _activity = new();
    private readonly LocalServiceConnection _connection = new();

    // ---- unit and business rules: the search around the orchestrator ----

    [Fact]
    public async Task AnExitChangeDuringASearch_RunsTheSearchAgain()
    {
        // Arrange
        var runs = Searches(out var first);
        var sut = Sut();
        var search = sut.StartAsync(_fixture.Create<Game>(), _fixture.GetMock<IPlaybackLauncher>().Object);
        await first;

        // Act
        _connection.NoteExitChanged();
        await search.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(2, runs.Count);
        Assert.True(runs[0].IsCancellationRequested);
    }

    [Fact]
    public async Task ASwitchThatBlocksTheRoute_StopsTheSearch_WhichRunsAgainOnlyWhenTheSwitchIsOver()
    {
        // Arrange
        var runs = Searches(out var first);
        var sut = Sut();
        var search = sut.StartAsync(_fixture.Create<Game>(), _fixture.GetMock<IPlaybackLauncher>().Object);
        await first;
        var moving = _activity.TryBeginSwitch()!;

        // Act
        _connection.NoteRouteBlocked();
        var runsDuringSwitch = runs.Count;
        var stopped = runs[0].IsCancellationRequested;
        moving.Dispose();
        await search.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.True(stopped);
        Assert.Equal(1, runsDuringSwitch);
        Assert.Equal(2, runs.Count);
    }

    [Fact]
    public async Task ARouteBlockedWithoutASwitch_LeavesTheSearchToItself()
    {
        // Arrange
        var runs = Searches(out var first);
        var sut = Sut();
        using var leaving = new CancellationTokenSource();
        var search = sut.StartAsync(_fixture.Create<Game>(), _fixture.GetMock<IPlaybackLauncher>().Object, leaving.Token);
        await first;

        // Act
        _connection.NoteRouteBlocked();
        var stopped = runs[0].IsCancellationRequested;
        await leaving.CancelAsync();

        // Assert
        Assert.False(stopped);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
        Assert.Single(runs);
    }

    [Theory]
    [InlineData(true)] // the viewer closed the player
    [InlineData(false)] // the player cannot run
    public async Task AnExitChangeAfterTheViewerHasGone_StartsNothing(bool userClosed)
    {
        // Arrange
        var ended = userClosed
            ? new PlaybackResult { Message = PlaybackCloseReasons.UserClosed }
            : PlaybackResult.PlayerUnavailable("no engine");
        var player = Player(Task.FromResult(ended));
        var runs = 0;
        _fixture.GetMock<IStreamResolutionOrchestrator>()
            .Setup(o => o.StartAsync(It.IsAny<Game>(), It.IsAny<IPlaybackLauncher>(), It.IsAny<CancellationToken>()))
            .Returns(async (Game _, IPlaybackLauncher launcher, CancellationToken _) =>
            {
                runs++;
                var result = await Play(launcher);
                _connection.NoteExitChanged();
                return new StreamResolutionOutcome { PlaybackResult = result };
            });

        // Act
        await Sut().StartAsync(_fixture.Create<Game>(), player);

        // Assert
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task WhileThePlayerIsOpen_AnExitChangeTouchesNothing()
    {
        // Arrange
        var closed = new TaskCompletionSource<PlaybackResult>();
        var player = Player(closed.Task);
        var token = CancellationToken.None;
        _fixture.GetMock<IStreamResolutionOrchestrator>()
            .Setup(o => o.StartAsync(It.IsAny<Game>(), It.IsAny<IPlaybackLauncher>(), It.IsAny<CancellationToken>()))
            .Returns(async (Game _, IPlaybackLauncher launcher, CancellationToken ct) =>
            {
                token = ct;
                return new StreamResolutionOutcome { PlaybackResult = await Play(launcher) };
            });
        var search = Sut().StartAsync(_fixture.Create<Game>(), player);
        var playing = _activity.IsPlaying;

        // Act
        _connection.NoteExitChanged();
        _connection.NoteRouteBlocked();
        var stopped = token.IsCancellationRequested;
        closed.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        await search;

        // Assert
        Assert.True(playing);
        Assert.False(stopped);
        Assert.False(_activity.IsPlaying);
    }

    // ---- end to end: the real orchestrator ----

    [Fact]
    public async Task StreamsFoundDeadThroughTheOldExit_AreTestedAgainThroughTheNewOne()
    {
        // Arrange — the first pass is interrupted after it has failed one row.
        var streams = Enumerable.Range(1, 2)
            .Select(n => _fixture.Build<StreamModel>()
                .With(s => s.Url, $"https://streams.example.test/{n}")
                .With(s => s.Channel, $"lshls {n}")
                .Create())
            .ToArray();
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.SetupGet(s => s.UsesRemoteCompute).Returns(false);
        lan.SetupGet(s => s.LastRemoteComputeError).Returns((string?)null);
        lan.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(streams.Select(s => _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, s).Create()).ToList());
        _fixture.Inject<IStreamSwitchingService>(_fixture.Create<StreamSwitchingService>());
        var passes = new List<List<string>>();
        var failedOnce = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(It.IsAny<List<StreamModel>>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> all, int _, CancellationToken token, Action<int>? _) =>
            {
                passes.Add(all.Select(s => s.Url).ToList());
                return passes.Count == 1 ? Interrupted(all, failedOnce, token) : AllDead(all);
            });
        var inner = _fixture.Create<StreamResolutionOrchestrator>();
        inner.DelayAsync = (_, _) => Task.CompletedTask;
        inner.LiveRefreshDelayAsync = async (_, ct) => { ct.ThrowIfCancellationRequested(); await Task.Yield(); };
        inner.CdnRecheckDelayAsync = (_, _) => Task.CompletedTask;
        var game = _fixture.Build<Game>().With(g => g.IsFinished, false).With(g => g.Start, DateTime.UtcNow.AddDays(-2)).Create();
        var sut = new ViewingAwareStreamResolutionOrchestrator(inner, _activity, _connection);
        var search = sut.StartAsync(game, _fixture.GetMock<IPlaybackLauncher>().Object);
        await failedOnce.Task;

        // Act
        _connection.NoteExitChanged();
        var outcome = await search.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal(streams.Select(s => s.Url), passes[1]);
        Assert.True(outcome.NoWorkingStreams);
    }

    // ---- links held by the local-service client ----

    [Fact]
    public async Task AChipHarvestedThroughTheOldExit_IsHarvestedAgain()
    {
        // Arrange
        var rig = Lan(out var posts);
        await rig.ResolveM3U8UrlAsync(Page, "Chip A", "mp", "mp");
        await rig.ResolveM3U8UrlAsync(Page, "Chip A", "mp", "mp");
        var before = posts();

        // Act
        _connection.NoteExitChanged();
        var listed = rig.ListedV2Chips(Page);
        var again = await rig.ResolveM3U8UrlAsync(Page, "Chip A", "mp", "mp");

        // Assert
        Assert.Equal(1, before);
        Assert.Empty(listed);
        Assert.Equal(2, posts());
        Assert.Equal(_connection.ExitGeneration, again?.ResolvedUnderExit);
    }

    [Fact]
    public async Task ALinkAskedForBeforeTheExitChanged_IsMarkedAsFromTheOldOne()
    {
        // Arrange — the exit changes while /play is being answered.
        var rig = Lan(out _, onPlay: _connection.NoteExitChanged);

        // Act
        var response = await rig.ResolveM3U8UrlAsync(Page);

        // Assert
        Assert.Equal(0, response?.ResolvedUnderExit);
        Assert.Equal(1, _connection.ExitGeneration);
    }

    [Fact]
    public async Task AnExitChange_RunsNothingOfTheSearchOnTheCallersThread()
    {
        // Arrange — the coordinator says so while it holds its route lock.
        var runs = Searches(out var first);
        var search = Sut().StartAsync(_fixture.Create<Game>(), _fixture.GetMock<IPlaybackLauncher>().Object);
        await first;
        using var release = new ManualResetEventSlim();
        using var registered = runs[0].Register(() => release.Wait(TimeSpan.FromSeconds(30)));

        // Act
        var said = Task.Run(_connection.NoteExitChanged);
        var returned = await Task.WhenAny(said, Task.Delay(TimeSpan.FromSeconds(5))) == said;
        release.Set();
        await search.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.True(returned);
        Assert.Equal(2, runs.Count);
    }

    [Fact]
    public async Task AFailedStart_DoesNotLetAMoveInBeforeTheNextRowPlays()
    {
        // Arrange — the real orchestrator: the first row fails to start, the second plays.
        var streams = Rows(2);
        Resolves((all, _) => AllHealthy(all));
        var plays = 0;
        var playedAtIdle = new List<int>();
        _activity.MoveUnblocked += () => playedAtIdle.Add(plays);
        var player = _fixture.GetMock<IPlaybackLauncher>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(() => Task.FromResult(++plays == 1
                ? new PlaybackResult { Message = "no picture" }
                : new PlaybackResult { Message = PlaybackCloseReasons.UserClosed }));
        var sut = new ViewingAwareStreamResolutionOrchestrator(Inner(), _activity, _connection);

        // Act
        await sut.StartAsync(RecentGame(), player.Object).WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal(2, plays);
        Assert.NotEmpty(playedAtIdle);
        Assert.All(playedAtIdle, count => Assert.Equal(2, count));
    }

    [Fact]
    public async Task ASearchRunAgainForANewExit_KeepsTheOrderWhenVerdictsArriveInReverse()
    {
        // Arrange — three rows are listed, the player gives up, and the exit changes while the search goes on.
        var streams = Rows(3);
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listedAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Resolves((all, token) => _connection.ExitGeneration == 0
            ? HealthyThenOpen(all, listed, token)
            : HealthyThenOpen(all.AsEnumerable().Reverse().ToList(), listedAgain, CancellationToken.None, wait: false));
        var switching = (IStreamSwitchingService)new StreamSwitchingService(connection: _connection);
        _fixture.Inject(switching);
        var player = _fixture.GetMock<IPlaybackLauncher>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(async () =>
            {
                if (_connection.ExitGeneration == 0)
                {
                    await listed.Task;
                    return PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true);
                }

                await listedAgain.Task;
                return new PlaybackResult { Message = PlaybackCloseReasons.UserClosed };
            });
        var sut = new ViewingAwareStreamResolutionOrchestrator(Inner(), _activity, _connection);
        var search = sut.StartAsync(RecentGame(), player.Object);
        await listed.Task;
        // An open player is left alone: the change is said once the player has given up.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (_activity.IsPlaying)
        {
            await Task.Delay(10, limit.Token);
        }

        // Act
        _connection.NoteExitChanged();
        await search.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal(streams.Select(s => s.Url), switching.GetHealthyStreams().Select(r => r.Stream.Url));
    }

    [Fact]
    public async Task TheSameGamePickedAgainAfterAServerSwitch_KeepsTheOrderTheViewerKnew()
    {
        // Arrange — watched and closed, then the move happens and the match is picked again.
        var streams = Rows(3);
        var pass = 0;
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Resolves((all, _) => HealthyThenOpen(
            ++pass == 1 ? all : all.AsEnumerable().Reverse().ToList(), answered, CancellationToken.None, wait: false));
        var switching = (IStreamSwitchingService)new StreamSwitchingService(connection: _connection);
        _fixture.Inject(switching);
        var player = _fixture.GetMock<IPlaybackLauncher>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(async () =>
            {
                await answered.Task;
                return new PlaybackResult { Message = PlaybackCloseReasons.UserClosed };
            });
        var game = RecentGame();
        var sut = new ViewingAwareStreamResolutionOrchestrator(Inner(), _activity, _connection);
        await sut.StartAsync(game, player.Object).WaitAsync(TimeSpan.FromSeconds(20));
        switching.Cleanup();
        answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _connection.NoteExitChanged();

        // Act
        await sut.StartAsync(game, player.Object).WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal(streams.Select(s => s.Url), switching.GetHealthyStreams().Select(r => r.Stream.Url));
    }

    [Fact]
    public async Task AStreamThatWasHidden_DoesNotTakeTheNumberOfTheOneThatHadIt()
    {
        // Arrange — the third page first gives the first one's feed, then a feed of its own.
        var streams = Rows(3);
        var pass = 0;
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Resolves((all, _) => ++pass == 1
            ? Healthy([all[0], all[1], all[2]], answered, mirrored: all[2])
            : Healthy([all[2], all[1], all[0]], answered));
        var switching = (IStreamSwitchingService)new StreamSwitchingService(connection: _connection);
        _fixture.Inject(switching);
        var player = _fixture.GetMock<IPlaybackLauncher>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(async () =>
            {
                await answered.Task;
                return new PlaybackResult { Message = PlaybackCloseReasons.UserClosed };
            });
        var game = RecentGame();
        var sut = new ViewingAwareStreamResolutionOrchestrator(Inner(), _activity, _connection);
        await sut.StartAsync(game, player.Object).WaitAsync(TimeSpan.FromSeconds(20));
        switching.Cleanup();
        answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _connection.NoteExitChanged();

        // Act
        await sut.StartAsync(game, player.Object).WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal([streams[0].Url, streams[2].Url, streams[1].Url],
            switching.GetHealthyStreams().Select(r => r.Stream.Url));
    }

    [Fact]
    public async Task ARowThatTookAChannelOver_IsNumberedFirstWhenTheGameIsSearchedAgain()
    {
        // Arrange — the third page hides behind channel 1, which stalls; the third page answers again.
        var streams = Rows(3);
        var pass = 0;
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switching = (IStreamSwitchingService)new StreamSwitchingService(connection: _connection);
        _fixture.Inject(switching);
        Resolves((all, _) => ++pass == 1
            ? Healthy([all[0], all[1], all[2], all[2]], answered, mirrored: all[2],
                beforeRepeat: () => switching.MarkTriedInCycle(switching.GetHealthyStreams()[0], null, "stalled"))
            : Healthy([all[0], all[1], all[2]], answered));
        var player = _fixture.GetMock<IPlaybackLauncher>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(async () =>
            {
                await answered.Task;
                return new PlaybackResult { Message = PlaybackCloseReasons.UserClosed };
            });
        var game = RecentGame();
        var sut = new ViewingAwareStreamResolutionOrchestrator(Inner(), _activity, _connection);
        await sut.StartAsync(game, player.Object).WaitAsync(TimeSpan.FromSeconds(20));
        var takenOver = switching.GetHealthyStreams().Select(r => r.Stream.Url).ToList();
        switching.Cleanup();
        answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _connection.NoteExitChanged();

        // Act
        await sut.StartAsync(game, player.Object).WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal([streams[2].Url, streams[1].Url], takenOver);
        Assert.Equal([streams[2].Url, streams[0].Url, streams[1].Url],
            switching.GetHealthyStreams().Select(r => r.Stream.Url));
    }

    [Fact]
    public async Task APromotedDuplicate_KeepsItsNumberWhenALaterVerdictArrives()
    {
        // Arrange — after the switch the third page hides behind channel 1, which then fails to start.
        var streams = Rows(4);
        var pass = 0;
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var promoted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hidden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Resolves((all, _) => ++pass == 1
            ? Healthy([all[0], all[1], all[2]], answered)
            : Healthy([all[0], all[1], all[2], all[3]], answered, mirrored: all[2], before: (all[3], hidden, promoted.Task)));
        // No fresh link to be had: a start that fails drops its row.
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((M3U8Response?)null);
        var switching = (IStreamSwitchingService)new StreamSwitchingService(connection: _connection);
        _fixture.Inject(switching);
        var plays = 0;
        var secondRun = false;
        var player = _fixture.GetMock<IPlaybackLauncher>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(async () =>
            {
                if (!secondRun)
                {
                    await answered.Task;
                    return new PlaybackResult { Message = PlaybackCloseReasons.UserClosed };
                }

                if (++plays == 1)
                {
                    await hidden.Task;
                    return new PlaybackResult { Message = "no picture" };
                }

                promoted.TrySetResult();
                await answered.Task;
                return new PlaybackResult { Message = PlaybackCloseReasons.UserClosed };
            });
        var game = RecentGame();
        var sut = new ViewingAwareStreamResolutionOrchestrator(Inner(), _activity, _connection);
        await sut.StartAsync(game, player.Object).WaitAsync(TimeSpan.FromSeconds(20));
        switching.Cleanup();
        answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        secondRun = true;
        _connection.NoteExitChanged();

        // Act
        await sut.StartAsync(game, player.Object).WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal([streams[2].Url, streams[1].Url, streams[3].Url],
            switching.GetHealthyStreams().Select(r => r.Stream.Url));
    }

    /// <summary>Healthy verdicts in the order given; <paramref name="mirrored"/> answers with the first row's feed.</summary>
    private async IAsyncEnumerable<EnrichedStream> Healthy(
        StreamModel[] rows,
        TaskCompletionSource answered,
        StreamModel? mirrored = null,
        (StreamModel Row, TaskCompletionSource Reached, Task Gate)? before = null,
        Action? beforeRepeat = null)
    {
        var given = new HashSet<StreamModel>(ReferenceEqualityComparer.Instance);
        foreach (var stream in rows)
        {
            if (!given.Add(stream))
                beforeRepeat?.Invoke();

            if (before is { } held && ReferenceEquals(held.Row, stream))
            {
                held.Reached.TrySetResult();
                await held.Gate;
            }

            await Task.Yield();
            var feed = ReferenceEquals(stream, mirrored) ? rows.MinBy(r => r.Url)! : stream;
            yield return HealthyRow(stream, feed);
        }

        answered.TrySetResult();
    }

    private EnrichedStream HealthyRow(StreamModel stream, StreamModel feed) => _fixture.Build<EnrichedStream>()
        .OmitAutoProperties()
        .With(e => e.Stream, stream)
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .With(e => e.ResolvedM3U8Url, $"https://cdn.example.test/{feed.Channel!.Replace(' ', '-')}.m3u8")
        .Create();

    private async IAsyncEnumerable<EnrichedStream> HealthyThenOpen(
        List<StreamModel> all,
        TaskCompletionSource listed,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token,
        bool wait = true)
    {
        foreach (var stream in all)
        {
            await Task.Yield();
            yield return HealthyRow(stream, stream);
        }

        listed.TrySetResult();
        if (wait)
        {
            await Task.Delay(Timeout.Infinite, token);
        }
    }

    [Fact]
    public async Task ACachedLinkFromAnEarlierExit_IsNotGivenToThePlayer()
    {
        // Arrange — the row arrives with a link asked for before the exit changed.
        Rows(1);
        _connection.NoteExitChanged();
        Resolves((all, _) => AllHealthy(all));
        _fixture.Inject<IStreamSwitchingService>(new StreamSwitchingService(connection: _connection));
        var played = new List<string>();
        var player = _fixture.GetMock<IPlaybackLauncher>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns((string url, string _, string _, Func<Task>? _, string? _, string? _, string? _, IReadOnlyDictionary<string, string>? _) =>
            {
                played.Add(url);
                return Task.FromResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
            });
        var sut = new ViewingAwareStreamResolutionOrchestrator(Inner(), _activity, _connection);

        // Act
        await sut.StartAsync(RecentGame(), player.Object).WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.DoesNotContain(played, url => url.Contains("old-exit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALinkFromThePairedComputeHost_CarriesTheExitItWasAskedUnder()
    {
        // Arrange — the exit changes while the answer is on its way.
        var remote = _fixture.GetMock<IRemoteComputePlay>();
        remote.SetupGet(r => r.IsPaired).Returns(true);
        remote.Setup(r => r.ResolveAsync(It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(_connection.NoteExitChanged)
            .ReturnsAsync(new M3U8Response { Url = "https://cdn.example.test/live.m3u8" });
        var service = new LocalLanPlayService(
            new HttpClient(new ScriptHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))),
            Options.Create(new GamesApiSettings { CallTimeoutSeconds = 5, MaxRetries = 0, RefreshSchedule = 60, M3U8CallTimeoutSeconds = 5 }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance,
            remoteCompute: remote.Object,
            connection: _connection)
        {
            DiscoverOverrideForTests = _ => Task.FromResult<string?>(null),
        };

        // Act
        var response = await service.ResolveM3U8UrlAsync(Page);

        // Assert
        Assert.Equal(0, response?.ResolvedUnderExit);
    }

    private StreamModel[] Rows(int count)
    {
        var streams = Enumerable.Range(1, count)
            .Select(n => _fixture.Build<StreamModel>()
                .With(s => s.Url, $"https://streams.example.test/{n}")
                .With(s => s.Channel, $"lshls {n}")
                .Create())
            .ToArray();
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.SetupGet(s => s.UsesRemoteCompute).Returns(false);
        lan.SetupGet(s => s.LastRemoteComputeError).Returns((string?)null);
        lan.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(streams.Select(s => _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, s).Create()).ToList());
        return streams;
    }

    private void Resolves(Func<List<StreamModel>, CancellationToken, IAsyncEnumerable<EnrichedStream>> answer) =>
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(It.IsAny<List<StreamModel>>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> all, int _, CancellationToken token, Action<int>? _) => answer(all, token));

    private StreamResolutionOrchestrator Inner()
    {
        if (_fixture.Create<IStreamSwitchingService>() is not StreamSwitchingService)
            _fixture.Inject<IStreamSwitchingService>(_fixture.Create<StreamSwitchingService>());
        var inner = _fixture.Create<StreamResolutionOrchestrator>();
        inner.DelayAsync = (_, _) => Task.CompletedTask;
        inner.LiveRefreshDelayAsync = async (_, ct) => { ct.ThrowIfCancellationRequested(); await Task.Yield(); };
        inner.CdnRecheckDelayAsync = (_, _) => Task.CompletedTask;
        return inner;
    }

    private Game RecentGame() =>
        _fixture.Build<Game>().With(g => g.IsFinished, false).With(g => g.Start, DateTime.UtcNow.AddDays(-2)).Create();

    private static async IAsyncEnumerable<EnrichedStream> AllHealthy(List<StreamModel> all)
    {
        foreach (var stream in all)
        {
            await Task.Yield();
            yield return new EnrichedStream
            {
                Stream = stream,
                Status = StreamResolutionStatus.Healthy,
                ResolvedM3U8Url = $"https://cdn.example.test/old-exit-{stream.Channel!.Replace(' ', '-')}.m3u8",
                ResolvedUnderExit = 0
            };
        }
    }

    private const string Page = "https://streams.example.test/match";

    private LocalLanPlayService Lan(out Func<int> posts, Action? onPlay = null)
    {
        var posted = 0;
        posts = () => posted;
        const string harvest = """
            {"type":"chips","streams":["Chip A"],"selectedStream":"Chip A"}
            {"type":"chip","label":"Chip A","url":"https://cdn.example.test/a.m3u8"}
            {"type":"done"}
            """;
        var service = new LocalLanPlayService(
            new HttpClient(new ScriptHandler(request =>
            {
                if (request.Method == HttpMethod.Post)
                {
                    posted++;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(harvest, Encoding.UTF8, "application/x-ndjson")
                    };
                }

                onPlay?.Invoke();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"url":"https://cdn.example.test/live.m3u8"}""", Encoding.UTF8, "application/json")
                };
            })),
            Options.Create(new GamesApiSettings { CallTimeoutSeconds = 5, MaxRetries = 0, RefreshSchedule = 60, M3U8CallTimeoutSeconds = 5 }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance,
            connection: _connection);
        service.EndpointsForTests.Remember("http://10.0.0.4:5070", DateTimeOffset.UtcNow);
        service.SetCapabilitiesForTests("play.stream", "v2", "v2.chrome");
        return service;
    }

    private ViewingAwareStreamResolutionOrchestrator Sut() =>
        new(_fixture.GetMock<IStreamResolutionOrchestrator>().Object, _activity, _connection);

    /// <summary>The first search runs until it is stopped; the next one ends.</summary>
    private List<CancellationToken> Searches(out Task first)
    {
        var runs = new List<CancellationToken>();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first = running.Task;
        _fixture.GetMock<IStreamResolutionOrchestrator>()
            .Setup(o => o.StartAsync(It.IsAny<Game>(), It.IsAny<IPlaybackLauncher>(), It.IsAny<CancellationToken>()))
            .Returns(async (Game _, IPlaybackLauncher _, CancellationToken token) =>
            {
                runs.Add(token);
                if (runs.Count == 1)
                {
                    running.SetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }

                return new StreamResolutionOutcome();
            });
        return runs;
    }

    private IPlaybackLauncher Player(Task<PlaybackResult> closes)
    {
        var player = _fixture.GetMock<IPlaybackLauncher>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(closes);
        return player.Object;
    }

    private static Task<PlaybackResult> Play(IPlaybackLauncher launcher) =>
        launcher.PlayVideoAsync("https://cdn.example.test/live.m3u8", Page, "title");

    private static async IAsyncEnumerable<EnrichedStream> Interrupted(
        List<StreamModel> all,
        TaskCompletionSource failed,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        yield return new EnrichedStream { Stream = all[0], Status = StreamResolutionStatus.Failed };
        failed.SetResult();
        await Task.Delay(Timeout.Infinite, token);
    }

    private static async IAsyncEnumerable<EnrichedStream> AllDead(List<StreamModel> all)
    {
        foreach (var stream in all)
        {
            await Task.Yield();
            yield return new EnrichedStream { Stream = stream, Status = StreamResolutionStatus.Failed };
        }
    }

    private sealed class ScriptHandler(Func<HttpRequestMessage, HttpResponseMessage> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(next(request));
    }
}
