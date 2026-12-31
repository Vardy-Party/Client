using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Moq;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming.Tests;

/// <summary>The real LocalService client is both of these.</summary>
public interface IProbingPlayService : ILocalLanPlayService, IV2HarvestProbe;

/// <summary>A game whose pages have no stream says so while the asks carry on (rule 15).</summary>
public class NothingFoundBusinessRulesTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly List<string> _statuses = [];
    private readonly Game _game;
    private readonly StreamModel _page;
    private readonly Mock<IProbingPlayService> _play;

    public NothingFoundBusinessRulesTests()
    {
        _game = _fixture.Build<Game>()
            .With(g => g.Start, new DateTime(2026, 11, 27, 21, 0, 0, DateTimeKind.Utc))
            .With(g => g.IsFinished, false)
            .Create();
        _page = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://pages.example.test/match")
            .With(s => s.Channel, "Channel North")
            .With(s => s.Source, "mp")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .Create();
        _play = _fixture.GetMock<IProbingPlayService>();
        _fixture.Inject<ILocalLanPlayService>(_play.Object);
        var play = _play;
        play.Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        play.SetupGet(x => x.UsesRemoteCompute).Returns(false);
        play.SetupGet(x => x.LastRemoteComputeError).Returns((string?)null);
        // Added before anything reads the mock's object; no open request unless a test says so.
        play.Setup(p => p.PendingV2Answer(It.IsAny<string>())).Returns((Task?)null);
        _fixture.Inject<IStreamSwitchingService>(new StreamSwitchingService());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, _page).Create()
            });
    }

    [Theory]
    [InlineData(StreamResolutionStatus.Failed, true, "No working streams found - still checking")]
    // Unanswered rows behind a service that answers are pages with no stream yet.
    [InlineData(StreamResolutionStatus.Deferred, true, "No working streams found - still checking")]
    [InlineData(StreamResolutionStatus.Deferred, false, "Local service unavailable")]
    public async Task NoPageHasAStream_SaysSoWhileItKeepsChecking(
        StreamResolutionStatus verdict, bool serviceAnswers, string expected)
    {
        // Arrange
        var available = true;
        _play
            .Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => available);
        Answers(() =>
        {
            available = serviceAnswers;
            return Yield(Row(verdict, StreamDeferReason.LocalService));
        });
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        using var cancel = new CancellationTokenSource();

        // Act
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        var said = await AsyncWait.UntilAsync(() => _statuses.Contains(expected));
        var stillGoing = !run.IsCompleted;
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(said, string.Join(" | ", _statuses));
        Assert.True(stillGoing);
    }

    [Fact]
    public async Task TheReasonFollowsTheLatestRoundOfAsks()
    {
        // Arrange: the service is still starting for the first pass and its re-queues.
        var starting = true;
        Answers(() => Yield(starting
            ? Row(StreamResolutionStatus.Deferred, StreamDeferReason.ServiceNotReady)
            : Row(StreamResolutionStatus.Failed, StreamDeferReason.None)));
        var nextRound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = Sut(async (_, ct) =>
        {
            await nextRound.Task.WaitAsync(ct);
            await Task.Delay(1, ct);
        });
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        var said = await AsyncWait.UntilAsync(() =>
            _statuses.Count > 0 && _statuses[^1] == StreamResolutionOrchestrator.ServiceStartingStatus);

        // Act: it finishes starting, and the next round gets an answer.
        starting = false;
        nextRound.SetResult();
        var updated = await AsyncWait.UntilAsync(() =>
            _statuses[^1] == StreamResolutionOrchestrator.NothingYetStatus);
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(said, string.Join(" | ", _statuses));
        Assert.True(updated, string.Join(" | ", _statuses));
    }

    [Fact]
    public async Task AStreamFoundWhileTheServiceIsBeingAskedKeepsItsStatus()
    {
        // Arrange: the priority ask is still out when the first pass finds nothing.
        var ask = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewer = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Callback(() => launched.TrySetResult())
            .Returns(viewer.Task);
        var calls = 0;
        Answers(() => Interlocked.Increment(ref calls) == 1
            ? After(ask.Task, Row(StreamResolutionStatus.Healthy, StreamDeferReason.None))
            : Yield(Row(StreamResolutionStatus.Failed, StreamDeferReason.None)));
        var checks = 0;
        _play
            .Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                // The second check is the one behind the "nothing found" message.
                if (Interlocked.Increment(ref checks) == 2)
                {
                    ask.TrySetResult();
                    await launched.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }

                return true;
            });
        // The wait is taken a second at a time: let the priority ask's 30 pass.
        var slices = 0;
        var sut = Sut((_, ct) => Interlocked.Increment(ref slices) <= 30
            ? Task.CompletedTask
            : Task.Delay(Timeout.Infinite, ct));
        using var cancel = new CancellationTokenSource();

        // Act
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        var played = await AsyncWait.UntilAsync(() => launched.Task.IsCompleted && checks >= 2);
        await Task.Delay(200);
        cancel.Cancel();
        viewer.TrySetResult(PlaybackResult.Completed("User closed"));
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(played);
        Assert.DoesNotContain(StreamResolutionOrchestrator.NothingYetStatus, _statuses);
    }

    [Fact]
    public async Task AServiceThatIsUpButSlow_IsNotCalledUnavailable_AndNothingCountsAsTested()
    {
        // Arrange: the game is past the live window, so the search ends once every page has had its turn.
        var row = Row(StreamResolutionStatus.Deferred, StreamDeferReason.LocalService);
        row.MarkServiceSlow(null);
        row.RequestUnanswered = true;
        Answers(() => Yield(row));
        var progress = new List<StreamResolutionProgress>();
        var sut = Sut((_, _) => Task.CompletedTask);
        sut.UtcNow = () => _game.Start.AddDays(1);
        sut.ProgressUpdated.Subscribe(new Updates(progress));

        // Act
        var outcome = await sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object);

        // Assert
        Assert.True(outcome.LocalServiceSlow);
        Assert.False(outcome.LocalServiceUnavailable);
        Assert.All(progress, p => Assert.Equal(0, p.StreamsTested));
        Assert.DoesNotContain("Local service unavailable", _statuses);
    }

    [Fact]
    public async Task ARowAnsweredOnALaterAsk_CountsAsTestedThen()
    {
        // Arrange
        var unanswered = Row(StreamResolutionStatus.Deferred, StreamDeferReason.LocalService);
        unanswered.RequestUnanswered = true;
        var calls = 0;
        Answers(() => Yield(Interlocked.Increment(ref calls) == 1
            ? unanswered
            : Row(StreamResolutionStatus.Failed, StreamDeferReason.None)));
        var progress = new List<StreamResolutionProgress>();
        var sut = Sut((_, _) => Task.CompletedTask);
        sut.UtcNow = () => _game.Start.AddDays(1);
        sut.ProgressUpdated.Subscribe(new Updates(progress));

        // Act
        var outcome = await sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object);

        // Assert
        Assert.True(outcome.NoWorkingStreams);
        Assert.Equal(1, progress[^1].StreamsTested);
    }

    [Fact]
    public async Task WhileWaitingForTheNextAsk_TheCountdownIsPublished()
    {
        // Arrange
        Answers(() => Yield(Row(StreamResolutionStatus.Failed, StreamDeferReason.None)));
        var progress = new List<StreamResolutionProgress>();
        var sut = Sut((_, ct) => Task.Delay(5, ct));
        sut.ProgressUpdated.Subscribe(new Updates(progress));
        using var cancel = new CancellationTokenSource();

        // Act
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        var counted = await AsyncWait.UntilAsync(() =>
            progress.ToArray().Any(p => p is { StillChecking: true, NextCheckInSeconds: 29 }));
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(counted, string.Join(" | ", progress.ToArray().Select(p => p.NextCheckInSeconds)));
    }

    [Fact]
    public async Task WhileAnAnswerIsAwaited_TheDeadEndMessageTheSweepAndTheCdnRechecksStillRun()
    {
        // Arrange: one page's request is still open, another row's CDN cannot be reached.
        var other = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://pages.example.test/other")
            .With(s => s.Channel, "Channel South")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .Create();
        Catalog(_page, other);
        var pending = PendingAnswer(out var want);
        // The sweep and the priority ask take one slot; the passes and rechecks take two.
        var announced = false;
        var sweepAsks = 0;
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int slots, CancellationToken _, Action<int>? _) =>
            {
                if (slots == LivePageRefreshPolicy.SlotsPerSweep && announced)
                    Interlocked.Increment(ref sweepAsks);
                return Each(rows.Select(r => r.Url == _page.Url
                    ? Slow(r)
                    : Row(StreamResolutionStatus.Deferred, StreamDeferReason.CdnUnreachable, r)).ToList());
            });
        var rechecks = 0;
        var sut = Sut(async (_, ct) =>
        {
            announced = _statuses.Contains(StreamResolutionOrchestrator.NothingYetStatus);
            await Task.Delay(announced && sweepAsks == 0 ? TimeSpan.FromMilliseconds(1) : Timeout.InfiniteTimeSpan, ct);
        });
        sut.CdnRecheckDelayAsync = (_, ct) =>
        {
            Interlocked.Increment(ref rechecks);
            return Task.Delay(Timeout.Infinite, ct);
        };
        using var cancel = new CancellationTokenSource();

        // Act
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        var allRunning = await AsyncWait.UntilAsync(() =>
            sweepAsks > 0 && rechecks > 0 && _statuses.Contains(StreamResolutionOrchestrator.NothingYetStatus));
        var stillWaiting = !pending.Task.IsCompleted && !run.IsCompleted;
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(allRunning, $"{sweepAsks} {rechecks} {string.Join(" | ", _statuses)}");
        Assert.True(stillWaiting);
        want.Verify(w => w.Dispose(), Times.Once);
    }

    [Fact]
    public async Task LeavingWhileAnAnswerIsAwaited_LetsGoOfTheOpenRequest()
    {
        // Arrange
        var pending = PendingAnswer(out var want);
        Answers(rows => rows.Select(Slow));
        var sut = Sut((_, _) => Task.CompletedTask);
        sut.UtcNow = () => _game.Start.AddDays(1);
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        var waiting = await AsyncWait.UntilAsync(() =>
            _statuses.Contains(StreamResolutionOrchestrator.WaitingForAnswerStatus));
        var heldWhileWaiting = want.Invocations.Count == 0;

        // Act
        cancel.Cancel();
        var thrown = await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(waiting);
        Assert.True(heldWhileWaiting);
        Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        Assert.False(pending.Task.IsCompleted);
        want.Verify(w => w.Dispose(), Times.Once);
    }

    [Fact]
    public async Task WhileAnAnswerIsAwaited_TheViewerIsToldWhetherTheRequestIsQueuedOrBeingResolved()
    {
        // Arrange: the request starts behind another one.
        var pending = PendingAnswer(out _);
        var phase = V2PendingPhase.Queued;
        Action? changed = null;
        _play.Setup(p => p.CurrentV2Phase()).Returns(() => phase);
        _play.Setup(p => p.WatchV2Phase(It.IsAny<Action>()))
            .Returns((Action onChange) =>
            {
                changed = onChange;
                return _fixture.GetMock<IDisposable>().Object;
            });
        var answered = false;
        Answers(rows => rows.Select(r => answered ? Row(StreamResolutionStatus.Failed, StreamDeferReason.None, r) : Slow(r)));
        var sut = Sut((_, _) => Task.CompletedTask);
        sut.UtcNow = () => _game.Start.AddDays(1);
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        var queued = await AsyncWait.UntilAsync(() =>
            _statuses.Contains(StreamResolutionOrchestrator.QueuedAnswerStatus));

        // Act: its turn comes.
        phase = V2PendingPhase.Resolving;
        changed?.Invoke();
        var resolving = _statuses.Contains(StreamResolutionOrchestrator.ResolvingAnswerStatus);
        answered = true;
        pending.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.True(queued, string.Join(" | ", _statuses));
        Assert.True(resolving, string.Join(" | ", _statuses));
    }

    [Fact]
    public async Task ARequestThatEndsWhileRowsAreStillTested_IsNoLongerSaidToBeQueued()
    {
        // Arrange: the first pass is still testing while the request is queued.
        var phase = V2PendingPhase.Unknown;
        var changed = WatchedPhase(() => phase);
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Answers(() => After(probing.Task, Row(StreamResolutionStatus.Failed, StreamDeferReason.None)));
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => changed() is not null);
        phase = V2PendingPhase.Queued;
        changed()!.Invoke();
        var whileQueued = _statuses[^1];

        // Act: the request ends with a miss.
        phase = V2PendingPhase.Unknown;
        changed()!.Invoke();
        var afterwards = _statuses[^1];
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.Equal(StreamResolutionOrchestrator.QueuedAnswerStatus, whileQueued);
        Assert.Equal("Searching for streams...", afterwards);
    }

    [Theory]
    [InlineData(StreamResolutionStatus.Healthy, StreamDeferReason.None)]
    [InlineData(StreamResolutionStatus.Deferred, StreamDeferReason.ServiceNotReady)]
    public async Task ProgressLines_LeaveAFoundStreamAndOtherMessagesAlone(
        StreamResolutionStatus status, StreamDeferReason reason)
    {
        // Arrange: one row has its verdict and testing carries on.
        var phase = V2PendingPhase.Unknown;
        var changed = WatchedPhase(() => phase);
        var more = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verdict = Row(status, reason);
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Answers(() => ThenWait(verdict, handled, more.Task));
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await handled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var before = _statuses[^1];

        // Act
        phase = V2PendingPhase.Resolving;
        changed()!.Invoke();
        var after = _statuses[^1];
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.Equal(before, after);
        Assert.DoesNotContain(StreamResolutionOrchestrator.ResolvingAnswerStatus, _statuses);
    }

    [Fact]
    public async Task ChipsListedByALateAnswer_AreInTheTotalAndCountedAsTested()
    {
        // Arrange
        var pending = PendingAnswer(out _);
        var answered = false;
        var chips = new[] { _fixture.Create<StreamModel>(), _fixture.Create<StreamModel>() };
        Answers((rows, total) =>
        {
            total?.Invoke(answered ? 3 : rows.Count);
            if (!answered)
                return rows.Select(Slow);
            return rows.Concat(chips).Select(r => Row(StreamResolutionStatus.Failed, StreamDeferReason.None, r));
        });
        var progress = new List<StreamResolutionProgress>();
        var sut = Sut((_, _) => Task.CompletedTask);
        sut.UtcNow = () => _game.Start.AddDays(1);
        sut.ProgressUpdated.Subscribe(new Updates(progress));
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        await AsyncWait.UntilAsync(() =>
            _statuses.Contains(StreamResolutionOrchestrator.WaitingForAnswerStatus));

        // Act
        answered = true;
        pending.SetResult();
        var outcome = await run;

        // Assert
        Assert.True(outcome.NoWorkingStreams);
        Assert.Equal(3, progress[^1].TotalStreams);
        Assert.Equal(3, progress[^1].StreamsTested);
    }

    [Fact]
    public async Task WhenTheAwaitedRequestTimesOutToo_ThePageIsAskedOnceMoreAndCalledSlow()
    {
        // Arrange
        var pending = PendingAnswer(out _);
        var asks = 0;
        Answers(rows =>
        {
            Interlocked.Increment(ref asks);
            return rows.Select(Slow);
        });
        var sut = Sut((_, _) => Task.CompletedTask);
        sut.UtcNow = () => _game.Start.AddDays(1);
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        await AsyncWait.UntilAsync(() =>
            _statuses.Contains(StreamResolutionOrchestrator.WaitingForAnswerStatus));
        var asksBefore = asks;

        // Act
        pending.SetResult();
        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.True(outcome.LocalServiceSlow);
        Assert.False(outcome.LocalServiceUnavailable);
        Assert.Equal(asksBefore + 1, asks);
    }

    [Fact]
    public async Task APageNobodyAnswered_ThatTheSweepFinds_CountsAsTested()
    {
        // Arrange
        var viewer = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(viewer.Task);
        var found = false;
        Answers(rows => rows.Select(r => found
            ? Row(StreamResolutionStatus.Healthy, StreamDeferReason.None, r)
            : Slow(r)));
        var progress = new List<StreamResolutionProgress>();
        var sweep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = Sut(async (_, ct) =>
        {
            await sweep.Task.WaitAsync(ct);
            await Task.Delay(1, ct);
        });
        sut.ProgressUpdated.Subscribe(new Updates(progress));
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => _statuses.Contains(StreamResolutionOrchestrator.NothingYetStatus));

        // Act: only the sweep, on its own copy of the row, gets an answer.
        found = true;
        sweep.SetResult();
        var healthy = await AsyncWait.UntilAsync(() => progress.ToArray().Any(p => p.HealthyStreams == 1));
        cancel.Cancel();
        viewer.TrySetResult(PlaybackResult.Completed("User closed"));
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(healthy, string.Join(" | ", _statuses));
        Assert.All(progress.ToArray().Where(p => p.HealthyStreams == 1), p => Assert.Equal(1, p.StreamsTested));
    }

    [Fact]
    public async Task AStreamFoundWhileAnAnswerIsAwaited_KeepsWaiting_AndThePoolRecheckStillRuns()
    {
        // Arrange: the answer never comes; the sweep finds a stream and the player cannot reach its CDN.
        var pending = PendingAnswer(out var want);
        var viewer = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(viewer.Task);
        var found = false;
        Answers(rows => rows.Select(r => found
            ? Row(StreamResolutionStatus.Healthy, StreamDeferReason.None, r)
            : Slow(r)));
        var sweep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rechecks = 0;
        var sut = Sut(async (_, ct) =>
        {
            await sweep.Task.WaitAsync(ct);
            await Task.Delay(1, ct);
        });
        sut.CdnRecheckDelayAsync = (_, ct) =>
        {
            Interlocked.Increment(ref rechecks);
            return Task.Delay(Timeout.Infinite, ct);
        };
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => _statuses.Contains(StreamResolutionOrchestrator.NothingYetStatus));
        found = true;
        sweep.SetResult();

        // Act
        viewer.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true));
        var rechecked = await AsyncWait.UntilAsync(() => rechecks > 0);
        var keptWhileWatching = want.Invocations.Count == 0;
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(rechecked, string.Join(" | ", _statuses));
        Assert.False(pending.Task.IsCompleted);
        Assert.True(keptWhileWatching);
    }

    [Fact]
    public async Task AStreamFoundMeanwhileThatFailsToOpen_LeavesTheLateAnswerToPlay()
    {
        // Arrange: the sweep finds a stream while the answer is out, and it does not open.
        var pending = PendingAnswer(out _);
        // No fresh link either: the row has failed.
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((M3U8Response?)null);
        var opens = 0;
        var viewer = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(() => Interlocked.Increment(ref opens) == 1
                ? Task.FromResult(PlaybackResult.Completed("Playback error: never established", recoverable: true))
                : viewer.Task);
        var found = false;
        Answers(rows => rows.Select(r => found
            ? Row(StreamResolutionStatus.Healthy, StreamDeferReason.None, r)
            : Slow(r)));
        var sweep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = Sut(async (_, ct) =>
        {
            await sweep.Task.WaitAsync(ct);
            await Task.Delay(1, ct);
        });
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => _statuses.Contains(StreamResolutionOrchestrator.NothingYetStatus));
        found = true;
        sweep.SetResult();
        var failed = await AsyncWait.UntilAsync(() =>
            _statuses.Any(s => s.StartsWith("All available streams failed", StringComparison.Ordinal)));

        // Act
        pending.SetResult();
        var played = await AsyncWait.UntilAsync(() => opens == 2);
        viewer.SetResult(PlaybackResult.Completed("User closed"));
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(failed, string.Join(" | ", _statuses));
        Assert.True(played, string.Join(" | ", _statuses));
    }

    [Fact]
    public async Task ALateAnswerThatCannotReachTheCdn_IsRechecked()
    {
        // Arrange
        var pending = PendingAnswer(out _);
        var answered = false;
        Answers(rows => rows.Select(r => answered
            ? Row(StreamResolutionStatus.Deferred, StreamDeferReason.CdnUnreachable, r)
            : Slow(r)));
        var rechecks = 0;
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        sut.CdnRecheckDelayAsync = (_, ct) =>
        {
            Interlocked.Increment(ref rechecks);
            return Task.Delay(Timeout.Infinite, ct);
        };
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => _statuses.Contains(StreamResolutionOrchestrator.NothingYetStatus));

        // Act
        answered = true;
        pending.SetResult();
        var rechecked = await AsyncWait.UntilAsync(() => rechecks > 0);
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(rechecked, string.Join(" | ", _statuses));
    }

    [Fact]
    public async Task ALateAnswerKeepsAnotherRowsVpnRefusal()
    {
        // Arrange: one page only slow, another refused for want of a VPN exit.
        var other = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://pages.example.test/other")
            .With(s => s.Channel, "Channel South")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .Create();
        Catalog(_page, other);
        var pending = PendingAnswer(out _);
        var answered = false;
        Answers(rows => rows.Select(r => r.Url != _page.Url
            ? Row(StreamResolutionStatus.Deferred, StreamDeferReason.VpnRefused, r)
            : answered ? Row(StreamResolutionStatus.Failed, StreamDeferReason.None, r) : Slow(r)));
        var sut = Sut((_, _) => Task.CompletedTask);
        sut.UtcNow = () => _game.Start.AddDays(1);
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        await AsyncWait.UntilAsync(() =>
            _statuses.Contains(StreamResolutionOrchestrator.WaitingForAnswerStatus));

        // Act
        answered = true;
        pending.SetResult();
        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.True(outcome.VpnRefused);
        Assert.False(outcome.LocalServiceUnavailable);
    }

    [Fact]
    public async Task AnAnswerThatLandsAfterTheLastAsk_IsStillRead()
    {
        // Arrange: the answer lands once the last re-queue ask has had its "slow" verdict.
        var pending = PendingAnswer(out _);
        var asks = 0;
        var lastAsk = 1 + StreamResolutionOrchestrator.DeferredRequeueDelays.Length;
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns(() =>
            {
                var ask = Interlocked.Increment(ref asks);
                return ask > lastAsk
                    ? Yield(Row(StreamResolutionStatus.Failed, StreamDeferReason.None))
                    : ThenRun(Slow(_page), ask == lastAsk ? pending.SetResult : () => { });
            });
        var sut = Sut((_, _) => Task.CompletedTask);
        sut.UtcNow = () => _game.Start.AddDays(1);

        // Act
        var outcome = await sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object)
            .WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.True(outcome.NoWorkingStreams);
        Assert.False(outcome.LocalServiceSlow);
    }

    [Fact]
    public async Task AnAnswerThatLandsDuringAReQueuePass_IsRead()
    {
        // Arrange: during the last pass the answer lands while the pass is still testing another row.
        var other = OtherPage("v2");
        Catalog(_page, other);
        var pending = PendingAnswer(out _);
        var passes = 0;
        var lastPass = 1 + StreamResolutionOrchestrator.DeferredRequeueDelays.Length;
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken _, Action<int>? _) =>
            {
                var pass = Interlocked.Increment(ref passes);
                return pass > lastPass
                    ? Each(rows.Select(r => Row(StreamResolutionStatus.Failed, StreamDeferReason.None, r)).ToList())
                    : SlowThenDeferred(pass == lastPass ? pending.SetResult : () => { });
            });
        var sut = Sut((_, _) => Task.CompletedTask);
        sut.UtcNow = () => _game.Start.AddDays(1);

        // Act
        var outcome = await sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object)
            .WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.True(outcome.NoWorkingStreams);
        Assert.False(outcome.LocalServiceSlow);

        async IAsyncEnumerable<EnrichedStream> SlowThenDeferred(Action between)
        {
            await Task.Yield();
            yield return Slow(_page);
            between();
            yield return Slow(other);
        }
    }

    [Fact]
    public async Task APlayerEndingOnAnUnavailableService_DoesNotSitBehindTheOpenAnswer()
    {
        // Arrange: one page's request is still open; another row plays and then loses the local service.
        var other = OtherPage("v1");
        Catalog(_page, other);
        var pending = PendingAnswer(out var want);
        var viewer = Player();
        Answers(rows => rows.Select(r => r.Url == _page.Url
            ? Slow(r)
            : Row(StreamResolutionStatus.Healthy, StreamDeferReason.None, r)));
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => want.Invocations.Count == 0 && _play.Invocations.Any(i => i.Method.Name == "WantV2Page"));

        // Act
        viewer.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.LocalServiceUnavailable, true));
        var ended = await AsyncWait.UntilAsync(() => run.IsCompleted);
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(ended, string.Join(" | ", _statuses));
        Assert.True((await run).LocalServiceUnavailable);
        Assert.False(pending.Task.IsCompleted);
        want.Verify(w => w.Dispose(), Times.Once);
    }

    [Fact]
    public async Task AnAnswerIsStillAwaited_WhenAnotherStreamPlaysAfterTheServiceWasLost()
    {
        // Arrange: the first stream ends on the service, then the next row plays.
        var other = OtherPage("v1");
        var spare = OtherPage("v1", "https://pages.example.test/spare");
        Catalog(_page, other, spare);
        var pending = PendingAnswer(out _);
        var first = Player();
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = false;
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken _, Action<int>? _) =>
                answered
                    ? Each(rows.Select(r => Row(StreamResolutionStatus.Failed, StreamDeferReason.None, r)).ToList())
                    : rows.Count > 1 ? FirstPass() : Each(rows.Select(Slow).ToList()));
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        var opened = await AsyncWait.UntilAsync(() => Opened() == 1);
        first.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.LocalServiceUnavailable, true));
        var second = Player();
        next.SetResult();
        var openedAgain = await AsyncWait.UntilAsync(() => Opened() == 2);
        var waiting = await AsyncWait.UntilAsync(() => _play.Invocations.Any(i => i.Method.Name == "WantV2Page"));

        // Act
        answered = true;
        pending.SetResult();
        var asked = await AsyncWait.UntilAsync(() => _fixture.GetMock<IStreamResolver>().Invocations.Count
            > 1 + StreamResolutionOrchestrator.DeferredRequeueDelays.Length);
        second.SetResult(PlaybackResult.Completed("User closed"));
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(opened);
        Assert.True(openedAgain, string.Join(" | ", _statuses));
        Assert.True(waiting);
        Assert.True(asked, string.Join(" | ", _statuses));

        async IAsyncEnumerable<EnrichedStream> FirstPass()
        {
            await Task.Yield();
            yield return Row(StreamResolutionStatus.Healthy, StreamDeferReason.None, other);
            yield return Slow(_page);
            await next.Task;
            // The row only starts a player once the first one has parked, which nothing reports:
            // offer it until it does.
            var row = Row(StreamResolutionStatus.Healthy, StreamDeferReason.None, spare);
            for (var offer = 0; offer < 500 && Opened() < 2; offer++)
            {
                yield return row;
                await Task.Delay(10);
            }
        }
    }

    [Fact]
    public async Task ACdnRowFromALateAnswer_IsRecheckedWhileThePoolRecheckRuns()
    {
        // Arrange: the player gives up on the only stream, then the late answer brings a stream and a CDN row.
        var other = OtherPage("v1");
        var chip = OtherPage("v1", "https://pages.example.test/chip");
        Catalog(_page, other);
        var pending = PendingAnswer(out _);
        var viewer = Player();
        var answered = false;
        Answers(rows => rows.SelectMany(r => r.Url != _page.Url
            ? [Row(StreamResolutionStatus.Healthy, StreamDeferReason.None, r)]
            : answered
                ? new[]
                {
                    Row(StreamResolutionStatus.Healthy, StreamDeferReason.None, r),
                    Row(StreamResolutionStatus.Deferred, StreamDeferReason.CdnUnreachable, chip),
                }
                : [Slow(r)]));
        var rechecks = 0;
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        sut.CdnRecheckDelayAsync = (_, ct) =>
        {
            Interlocked.Increment(ref rechecks);
            return Task.Delay(Timeout.Infinite, ct);
        };
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => _play.Invocations.Any(i => i.Method.Name == "WantV2Page"));
        viewer.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true));
        await AsyncWait.UntilAsync(() => rechecks == 1);
        var next = Player();

        // Act
        answered = true;
        pending.SetResult();
        var both = await AsyncWait.UntilAsync(() => rechecks == 2);
        cancel.Cancel();
        next.TrySetResult(PlaybackResult.Completed("User closed"));
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(both, $"{rechecks} {string.Join(" | ", _statuses)}");
    }

    [Fact]
    public async Task AnAnswerThatLandsBetweenTheSlowVerdictAndTheSearchReadingIt_IsStillRead()
    {
        // Arrange: the row carries the answer that was open at its verdict; by the time the search
        // reads the row, that answer has landed and nothing is open any more.
        var pending = PendingAnswer(out _);
        var answered = false;
        var asks = 0;
        Answers(rows => rows.Select(r =>
        {
            if (answered)
                return Row(StreamResolutionStatus.Failed, StreamDeferReason.None, r);
            var slow = Slow(r);
            if (++asks == 1 + StreamResolutionOrchestrator.DeferredRequeueDelays.Length)
            {
                answered = true;
                pending.SetResult();
            }

            return slow;
        }));
        var sut = Sut((_, _) => Task.CompletedTask);
        sut.UtcNow = () => _game.Start.AddDays(1);

        // Act
        var outcome = await sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object)
            .WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.True(outcome.NoWorkingStreams, string.Join(" | ", _statuses));
        Assert.False(outcome.LocalServiceSlow);
    }

    [Fact]
    public async Task BothRechecksWaiting_ShowOneLine_WithEveryRowAndTheNearestNextCheck()
    {
        // Arrange: one page plays, the other's CDN cannot be reached.
        var other = OtherPage("v1");
        Catalog(other, _page);
        var viewer = Player();
        Answers(rows => rows.Select(r => r.Url == other.Url
            ? Row(StreamResolutionStatus.Healthy, StreamDeferReason.None, r)
            : Row(StreamResolutionStatus.Deferred, StreamDeferReason.CdnUnreachable, r)));
        var waits = new List<TimeSpan>();
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        sut.CdnRecheckDelayAsync = (wait, ct) =>
        {
            lock (waits)
                waits.Add(wait);
            return Task.Delay(Timeout.Infinite, ct);
        };
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => Opened() == 1 && Count(waits) == 1);

        // Act: the player gives up, so both rechecks wait.
        viewer.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true));
        var both = await AsyncWait.UntilAsync(() => Count(waits) == 2);
        var line = _statuses[^1];
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(both);
        Assert.Equal($"{CdnReachabilityPolicy.RecheckingMessage}: 2 stream(s), next check in 30s", line);
    }

    [Fact]
    public async Task WhenOneRecheckEnds_TheLineCountsOnlyWhatTheOtherStillWaitsFor()
    {
        // Arrange: both rechecks wait; the CDN row turns out to be dead.
        var other = OtherPage("v1");
        Catalog(other, _page);
        var viewer = Player();
        var dead = false;
        Answers(rows => rows.Select(r => r.Url == other.Url
            ? Row(StreamResolutionStatus.Healthy, StreamDeferReason.None, r)
            : dead
                ? Row(StreamResolutionStatus.Failed, StreamDeferReason.None, r)
                : Row(StreamResolutionStatus.Deferred, StreamDeferReason.CdnUnreachable, r)));
        var cdnWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = new List<TimeSpan>();
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        sut.CdnRecheckDelayAsync = (wait, ct) =>
        {
            lock (waits)
                waits.Add(wait);
            return wait == CdnReachabilityPolicy.FirstRecheckWithoutBackup
                ? cdnWait.Task.WaitAsync(ct)
                : Task.Delay(Timeout.Infinite, ct);
        };
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => Opened() == 1 && Count(waits) == 1);
        viewer.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true));
        await AsyncWait.UntilAsync(() => Count(waits) == 2);
        var expected = $"{CdnReachabilityPolicy.RecheckingMessage}: 1 stream(s), next check in 2 min";

        // Act
        dead = true;
        cdnWait.SetResult();
        var said = await AsyncWait.UntilAsync(() => _statuses[^1] == expected);
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(said, string.Join(" | ", _statuses));
    }

    [Fact]
    public async Task ALinePublishedWhileACdnRoundRuns_CountsARowItHasPutBackOnce()
    {
        // Arrange: the CDN round has its row's verdict (still unreachable) but has not ended.
        var other = OtherPage("v1");
        Catalog(other, _page);
        var viewer = Player();
        var cdnWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var putBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var roundOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cdnAsks = 0;
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken ct, Action<int>? _) =>
            {
                var answers = rows.Select(r => r.Url == other.Url
                    ? Row(StreamResolutionStatus.Healthy, StreamDeferReason.None, r)
                    : Row(StreamResolutionStatus.Deferred, StreamDeferReason.CdnUnreachable, r)).ToList();
                return rows is [{ } only] && only.Url == _page.Url && ++cdnAsks == 1
                    ? ThenWait(answers[0], putBack, roundOpen.Task, ct)
                    : Each(answers);
            });
        var waits = new List<TimeSpan>();
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        sut.CdnRecheckDelayAsync = (wait, ct) =>
        {
            lock (waits)
                waits.Add(wait);
            return wait == CdnReachabilityPolicy.FirstRecheckWithoutBackup
                ? cdnWait.Task.WaitAsync(ct)
                : Task.Delay(Timeout.Infinite, ct);
        };
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => Opened() == 1 && Count(waits) == 1);
        cdnWait.SetResult();
        await putBack.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act: the player gives up, and the pool recheck starts its wait.
        viewer.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true));
        var waiting = await AsyncWait.UntilAsync(() => Count(waits) == 2);
        var line = _statuses[^1];
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(waiting);
        Assert.Equal($"{CdnReachabilityPolicy.RecheckingMessage}: 2 stream(s), next check in 2 min", line);
    }

    [Fact]
    public async Task RowsThatJoinAWaitingPoolRecheck_KeepTheNextCheckOnTheLine()
    {
        // Arrange: two pooled rows; after the first recheck one plays again and the other still waits.
        var other = OtherPage("v1");
        Catalog(other, _page);
        var viewer = Player();
        var recheck = false;
        Answers(rows => rows.Select(r =>
        {
            if (r.Url != other.Url && recheck)
                return Row(StreamResolutionStatus.Deferred, StreamDeferReason.CdnUnreachable, r);
            // Its own playlist, so the two rows are two pool entries.
            var healthy = Row(StreamResolutionStatus.Healthy, StreamDeferReason.None, r);
            healthy.ResolvedM3U8Url = $"{r.Url}/live.m3u8";
            return healthy;
        }));
        var firstWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = new List<TimeSpan>();
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        sut.CdnRecheckDelayAsync = (wait, ct) =>
        {
            int count;
            lock (waits)
            {
                waits.Add(wait);
                count = waits.Count;
            }

            return count == 1 ? firstWait.Task.WaitAsync(ct) : Task.Delay(Timeout.Infinite, ct);
        };
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => Opened() == 1);
        var second = Player();
        viewer.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true));
        await AsyncWait.UntilAsync(() => Count(waits) == 1);
        recheck = true;
        firstWait.SetResult();
        await AsyncWait.UntilAsync(() => Opened() == 2 && Count(waits) == 2);
        var expected = $"{CdnReachabilityPolicy.RecheckingMessage}: 2 stream(s), next check in 5 min";

        // Act
        second.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true));
        var said = await AsyncWait.UntilAsync(() => _statuses[^1] == expected);
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(said, $"{Opened()} {Count(waits)} {string.Join(" | ", _statuses)}");
    }

    private static int Count(List<TimeSpan> waits)
    {
        lock (waits)
            return waits.Count;
    }

    [Fact]
    public async Task ACdnRowFromOneSlowPage_IsRecheckedWhileAnotherPageIsStillAwaited()
    {
        // Arrange: two pages are slow; only the first answers.
        var other = OtherPage("v2");
        Catalog(_page, other);
        var first = PendingAnswer(out _);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _play.Setup(p => p.PendingV2Answer(other.Url)).Returns(() => second.Task);
        var answered = false;
        Answers(rows => rows.Select(r => r.Url == _page.Url && answered
            ? Row(StreamResolutionStatus.Deferred, StreamDeferReason.CdnUnreachable, r)
            : Slow(r)));
        var rechecks = 0;
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        sut.CdnRecheckDelayAsync = (_, ct) =>
        {
            Interlocked.Increment(ref rechecks);
            return Task.Delay(Timeout.Infinite, ct);
        };
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => _statuses.Contains(StreamResolutionOrchestrator.NothingYetStatus));

        // Act
        answered = true;
        first.SetResult();
        var rechecked = await AsyncWait.UntilAsync(() => rechecks > 0);
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(rechecked, string.Join(" | ", _statuses));
        Assert.False(second.Task.IsCompleted);
    }

    [Fact]
    public async Task AStreamTheSweepFindsAfterTheRechecks_GetsAPoolRecheckWhenItsCdnGoes()
    {
        // Arrange: nothing plays and nothing is awaited when the sweep finds a stream.
        var viewer = Player();
        var found = false;
        Answers(rows => rows.Select(r => Row(
            found ? StreamResolutionStatus.Healthy : StreamResolutionStatus.Failed, StreamDeferReason.None, r)));
        var sweep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = Sut(async (_, ct) =>
        {
            await sweep.Task.WaitAsync(ct);
            await Task.Delay(1, ct);
        });
        var rechecks = 0;
        sut.CdnRecheckDelayAsync = (_, ct) =>
        {
            Interlocked.Increment(ref rechecks);
            return Task.Delay(Timeout.Infinite, ct);
        };
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => _statuses.Contains(StreamResolutionOrchestrator.NothingYetStatus));
        found = true;
        sweep.SetResult();

        // Act
        viewer.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true));
        var rechecked = await AsyncWait.UntilAsync(() => rechecks > 0);
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(rechecked, string.Join(" | ", _statuses));
    }

    [Fact]
    public async Task ChipsListedLate_WhenNoTotalWasKnownYet_GiveATotal()
    {
        // Arrange: a page with unknown chips publishes no total until it lists them.
        var pending = PendingAnswer(out _);
        var answered = false;
        var chips = new[] { _fixture.Create<StreamModel>(), _fixture.Create<StreamModel>() };
        Answers((rows, total) =>
        {
            if (!answered)
                return rows.Select(Slow);
            total?.Invoke(rows.Count + chips.Length);
            return rows.Concat(chips).Select(r => Row(StreamResolutionStatus.Failed, StreamDeferReason.None, r));
        });
        var progress = new List<StreamResolutionProgress>();
        var sut = Sut((_, _) => Task.CompletedTask);
        sut.UtcNow = () => _game.Start.AddDays(1);
        sut.ProgressUpdated.Subscribe(new Updates(progress));
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object);
        await AsyncWait.UntilAsync(() =>
            _statuses.Contains(StreamResolutionOrchestrator.WaitingForAnswerStatus));

        // Act
        answered = true;
        pending.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(3, progress[^1].TotalStreams);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AProgressLinePublishedLate_NeverReplacesANewerOne(bool searchEnds)
    {
        // Arrange: a progress line's publish is held after it has started reading the state.
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holdThread = 0;
        var phase = V2PendingPhase.Unknown;
        var changed = WatchedPhase(() =>
        {
            if (Environment.CurrentManagedThreadId != Volatile.Read(ref holdThread))
                return phase;
            Volatile.Write(ref holdThread, 0);
            held.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return V2PendingPhase.Queued;
        });
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Answers(() => After(probing.Task, Row(StreamResolutionStatus.Failed, StreamDeferReason.None)));
        var sut = Sut((_, _) => Task.CompletedTask);
        sut.UtcNow = () => _game.Start.AddDays(1);
        var progress = new List<StreamResolutionProgress>();
        sut.ProgressUpdated.Subscribe(new Updates(progress));
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => changed() is not null);
        var older = Task.Run(() =>
        {
            Volatile.Write(ref holdThread, Environment.CurrentManagedThreadId);
            changed()!.Invoke();
        });
        held.Wait(TimeSpan.FromSeconds(10));

        // Act: something newer is published while the older line is held. A cancelled search
        // leaves the status text as it was, so only the publish order says it ended.
        phase = V2PendingPhase.Resolving;
        Task newer;
        if (searchEnds)
        {
            cancel.Cancel();
            newer = Record.ExceptionAsync(() => run);
        }
        else
        {
            newer = Task.Run(() => changed()!.Invoke());
        }

        await Task.WhenAny(newer, Task.Delay(500));
        release.Set();
        await Task.WhenAll(older, newer).WaitAsync(TimeSpan.FromSeconds(30));
        var last = progress[^1];
        probing.TrySetResult();
        await Record.ExceptionAsync(() => run).WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        if (searchEnds)
            Assert.False(last.IsResolving);
        else
            Assert.Equal(StreamResolutionOrchestrator.ResolvingAnswerStatus, last.Status);
    }

    [Fact]
    public async Task ASecondGiveUp_JoinsThePoolRecheckThatIsStillWaiting()
    {
        // Arrange: the first stream's CDN goes and its recheck is waiting.
        var other = OtherPage("v1");
        Catalog(_page, other);
        var pending = PendingAnswer(out _);
        var viewer = Player();
        var answered = false;
        var rechecked = new System.Collections.Concurrent.ConcurrentBag<string>();
        var recheckingPool = false;
        Answers(rows => rows.Select(r =>
        {
            if (recheckingPool)
            {
                rechecked.Add(r.Url);
                return Row(StreamResolutionStatus.Deferred, StreamDeferReason.CdnUnreachable, r);
            }

            if (r.Url == _page.Url && !answered)
                return Slow(r);

            var healthy = Row(StreamResolutionStatus.Healthy, StreamDeferReason.None, r);
            // Its own link, so the pool keeps the two pages apart.
            healthy.ResolvedM3U8Url = $"https://cdn.example.test/{(r.Url == _page.Url ? "a" : "b")}.m3u8";
            return healthy;
        }));
        var round = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rounds = 0;
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        sut.CdnRecheckDelayAsync = async (_, ct) =>
        {
            if (Interlocked.Increment(ref rounds) == 1)
                await round.Task.WaitAsync(ct);
            else
                await Task.Delay(20, ct);
        };
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => _play.Invocations.Any(i => i.Method.Name == "WantV2Page"));
        viewer.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true));
        await AsyncWait.UntilAsync(() => rounds == 1);

        // Act: the late answer's stream plays and its CDN goes too.
        var next = Player();
        answered = true;
        pending.SetResult();
        var playedAgain = await AsyncWait.UntilAsync(() => Opened() == 2);
        recheckingPool = true;
        next.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true));
        round.SetResult();
        var both = await AsyncWait.UntilAsync(() => rechecked.Distinct().Count() == 2);
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(playedAgain, string.Join(" | ", _statuses));
        Assert.True(both, string.Join(" | ", rechecked));
    }

    [Fact]
    public async Task ARowThatCameBackAndGaveUpAgain_IsRecheckedAgain_WhileItsRoundIsStillRunning()
    {
        // Arrange: both pool rows go; the first comes back while the second is still resolving.
        var other = OtherPage("v1");
        Catalog(_page, other);
        var viewer = Player();
        var secondVerdict = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rounds = new System.Collections.Concurrent.ConcurrentQueue<List<string>>();
        var passed = false;
        // Taken before the search is built, so it is the logger the search writes to.
        var log = _fixture.GetMock<ILogger<StreamResolutionOrchestrator>>();
        _fixture.Inject<ILogger<StreamResolutionOrchestrator>>(log.Object);
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken _, Action<int>? _) =>
            {
                if (!passed)
                {
                    passed = true;
                    return Each(rows.Select(Healthy).ToList());
                }

                rounds.Enqueue(rows.Select(r => r.Url).ToList());
                return rounds.Count == 1
                    ? Round(rows)
                    : Each(rows.Select(r => Row(StreamResolutionStatus.Deferred, StreamDeferReason.CdnUnreachable, r)).ToList());
            });
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        sut.CdnRecheckDelayAsync = (_, ct) => Task.Delay(20, ct);
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => Opened() == 1);
        var next = Player();
        viewer.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true));
        var restarted = await AsyncWait.UntilAsync(() => Opened() == 2);

        // Act: it goes again before the second row has a verdict.
        next.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true));
        var queued = await AsyncWait.UntilAsync(() => GiveUps() == 2);
        secondVerdict.SetResult();
        var again = await AsyncWait.UntilAsync(() =>
            rounds.Skip(1).Any(round => round.Contains(rounds.First()[0])));
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(restarted, string.Join(" | ", _statuses));
        Assert.True(queued, string.Join(" | ", _statuses));
        Assert.True(again, string.Join(" / ", rounds.Select(round => string.Join(" ", round))));

        EnrichedStream Healthy(StreamModel row)
        {
            var healthy = Row(StreamResolutionStatus.Healthy, StreamDeferReason.None, row);
            healthy.ResolvedM3U8Url = $"https://cdn.example.test/{(row.Url == _page.Url ? "a" : "b")}.m3u8";
            return healthy;
        }

        async IAsyncEnumerable<EnrichedStream> Round(List<StreamModel> rows)
        {
            await Task.Yield();
            yield return Healthy(rows[0]);
            await secondVerdict.Task;
            yield return Row(StreamResolutionStatus.Deferred, StreamDeferReason.CdnUnreachable, rows[1]);
        }

        int GiveUps() => log.Invocations
            .Count(i => i.Arguments.Count > 2 && i.Arguments[2].ToString()!.Contains("Player gave up on"));
    }

    [Fact]
    public async Task AResetWhileAProgressLineIsPublishing_IsWhatStays()
    {
        // Arrange: a progress line's publish is held after it has started reading the state.
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holdThread = 0;
        var changed = WatchedPhase(() =>
        {
            if (Environment.CurrentManagedThreadId != Volatile.Read(ref holdThread))
                return V2PendingPhase.Unknown;
            Volatile.Write(ref holdThread, 0);
            held.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return V2PendingPhase.Queued;
        });
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Answers(() => After(probing.Task, Row(StreamResolutionStatus.Failed, StreamDeferReason.None)));
        var sut = Sut((_, ct) => Task.Delay(Timeout.Infinite, ct));
        var progress = new List<StreamResolutionProgress>();
        sut.ProgressUpdated.Subscribe(new Updates(progress));
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(_game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await AsyncWait.UntilAsync(() => changed() is not null);
        var older = Task.Run(() =>
        {
            Volatile.Write(ref holdThread, Environment.CurrentManagedThreadId);
            changed()!.Invoke();
        });
        held.Wait(TimeSpan.FromSeconds(10));

        // Act
        var reset = Task.Run(sut.Reset);
        await Task.WhenAny(reset, Task.Delay(500));
        release.Set();
        await Task.WhenAll(older, reset).WaitAsync(TimeSpan.FromSeconds(30));
        var last = progress[^1];
        cancel.Cancel();
        await Record.ExceptionAsync(() => run).WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(string.Empty, last.Status);
        Assert.False(last.IsResolving);
    }

    /// <summary>The probe reports <paramref name="phase"/>; returns the callback the search registered.</summary>
    private Func<Action?> WatchedPhase(Func<V2PendingPhase> phase)
    {
        Action? changed = null;
        _play.Setup(p => p.CurrentV2Phase()).Returns(phase);
        _play.Setup(p => p.WatchV2Phase(It.IsAny<Action>()))
            .Returns((Action onChange) =>
            {
                changed = onChange;
                return _fixture.GetMock<IDisposable>().Object;
            });
        return () => changed;
    }

    // Completes handled once the search has taken the row and asked for the next one.
    private static async IAsyncEnumerable<EnrichedStream> ThenWait(
        EnrichedStream row, TaskCompletionSource handled, Task more, [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return row;
        handled.TrySetResult();
        await more.WaitAsync(ct);
    }

    private void Catalog(params StreamModel[] rows) =>
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(rows
                .Select(row => _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, row).Create())
                .ToList());

    private TaskCompletionSource PendingAnswer(out Mock<IDisposable> want)
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = _play;
        probe.Setup(p => p.PendingV2Answer(_page.Url))
            .Returns(() => pending.Task.IsCompleted ? null : pending.Task);
        var held = new Mock<IDisposable>();
        probe.Setup(p => p.WantV2Page(_page.Url, It.IsAny<CancellationToken>())).Returns(held.Object);
        want = held;
        return pending;
    }

    private int Opened() =>
        _fixture.GetMock<INativeVideoPlayerService>().Invocations.Count(i => i.Method.Name == "PlayVideoAsync");

    private StreamModel OtherPage(string strategy, string url = "https://pages.example.test/other") =>
        _fixture.Build<StreamModel>()
            .With(s => s.Url, url)
            .With(s => s.Channel, "Channel South")
            .With(s => s.ResolutionStrategy, strategy)
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.StreamStatus, string.Empty)
            .Create();

    /// <summary>The next player the search opens; it ends when the test sets a result.</summary>
    private TaskCompletionSource<PlaybackResult> Player()
    {
        var viewer = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(viewer.Task);
        return viewer;
    }

    // Runs after the search has taken the row.
    private static async IAsyncEnumerable<EnrichedStream> ThenRun(EnrichedStream row, Action taken)
    {
        await Task.Yield();
        yield return row;
        taken();
    }

    private EnrichedStream Slow(StreamModel row)
    {
        var slow = Row(StreamResolutionStatus.Deferred, StreamDeferReason.LocalService, row);
        slow.RequestUnanswered = true;
        // As the resolver does: the answer open at the verdict goes with the row.
        slow.MarkServiceSlow(_play.Object.PendingV2Answer(row.Url));
        return slow;
    }

    private void Answers(Func<List<StreamModel>, IEnumerable<EnrichedStream>> answer) =>
        Answers((rows, _) => answer(rows));

    private void Answers(Func<List<StreamModel>, Action<int>?, IEnumerable<EnrichedStream>> answer) =>
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> rows, int _, CancellationToken _, Action<int>? total) =>
                Each(answer(rows.ToList(), total).ToList()));

    private static async IAsyncEnumerable<EnrichedStream> Each(List<EnrichedStream> rows)
    {
        foreach (var row in rows)
        {
            await Task.Yield();
            yield return row;
        }
    }

    private StreamResolutionOrchestrator Sut(Func<TimeSpan, CancellationToken, Task> betweenAsks)
    {
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => _game.Start.AddMinutes(1);
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = betweenAsks;
        sut.ProgressUpdated.Subscribe(new Statuses(_statuses));
        return sut;
    }

    private void Answers(Func<IAsyncEnumerable<EnrichedStream>> answer) =>
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns(answer);

    private EnrichedStream Row(
        StreamResolutionStatus status, StreamDeferReason reason, StreamModel? stream = null) =>
        _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, stream ?? _page)
            .With(e => e.RequestUnanswered, false)
            .With(e => e.Status, status)
            .With(e => e.DeferReason, reason)
            .With(e => e.ResolvedM3U8Url,
                status == StreamResolutionStatus.Healthy ? "https://cdn.example.test/a.m3u8" : null)
            .With(e => e.Referer, _page.Url)
            .Without(e => e.RequestHeaders)
            .Without(e => e.RewrittenSegments)
            .Create();

    private static async IAsyncEnumerable<EnrichedStream> Yield(EnrichedStream row)
    {
        await Task.Yield();
        yield return row;
    }

    private static async IAsyncEnumerable<EnrichedStream> After(
        Task release, EnrichedStream row, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await release.WaitAsync(ct);
        yield return row;
    }

    private sealed class Updates(List<StreamResolutionProgress> updates) : IObserver<StreamResolutionProgress>
    {
        public void OnNext(StreamResolutionProgress value) => updates.Add(value);

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }

    private sealed class Statuses(List<string> statuses) : IObserver<StreamResolutionProgress>
    {
        public void OnNext(StreamResolutionProgress value) => statuses.Add(value.Status);

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }
}
