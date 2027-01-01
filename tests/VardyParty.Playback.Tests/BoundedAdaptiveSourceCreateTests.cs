using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using VardyParty.Playback;
using Xunit;

namespace VardyParty.Playback.Tests;

/// <summary>
/// "No switch can leave the player dead": whatever the engine's source factory does, the attach
/// gets an answer inside its budget so the caller can release its lock and the next switch runs.
/// </summary>
public class BoundedAdaptiveSourceCreateTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(300);
    // Tests that expect a normal answer get a long budget so a loaded CI machine cannot turn them into timeouts.
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(5);

    private static Task<AdaptiveSourceCreateOutcome<T>> Run<T>(
        Func<CancellationToken, Task<T>> create,
        CancellationToken cancellationToken = default,
        Func<bool>? isStale = null,
        Action<T>? disposeLate = null,
        TimeSpan? budget = null)
        => BoundedAdaptiveSourceCreate.RunAsync(create, budget ?? Budget, cancellationToken, isStale, disposeLate, Poll);

    [Fact]
    public async Task Run_WhenTheFactoryCompletes_ReturnsTheSource()
    {
        // Arrange

        // Act
        var outcome = await Run(_ => Task.FromResult("source"), budget: Generous);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Created, outcome.Status);
        Assert.Equal("source", outcome.Value);
        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public async Task Run_WhenTheFactoryThrowsManifestParseFailure_ReturnsFaultedWithThatError()
    {
        // Arrange
        var failure = new InvalidOperationException("Adaptive source failed: ManifestParseFailure");

        // Act
        var outcome = await Run<string>(_ => Task.FromException<string>(failure), budget: Generous);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Faulted, outcome.Status);
        Assert.Same(failure, outcome.Error);
    }

    [Fact]
    public async Task Run_WhenTheFactoryThrowsSynchronously_ReturnsFaulted()
    {
        // Arrange

        // Act
        var outcome = await Run<string>(_ => throw new InvalidOperationException("boom"), budget: Generous);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Faulted, outcome.Status);
        Assert.Equal("boom", outcome.Error!.Message);
    }

    [Fact]
    public async Task Run_WhenTheFactoryNeverCompletes_TimesOutInsideTheBudget()
    {
        // Arrange
        var never = new TaskCompletionSource<string>();
        var clock = Stopwatch.StartNew();

        // Act
        var outcome = await Run(_ => never.Task);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, outcome.Status);
        // The budget cannot end early; late is bounded by Slack so a loaded runner does not fail it.
        Assert.InRange(clock.Elapsed, Budget - TimeSpan.FromMilliseconds(50), Budget + Slack);
    }

    [Fact]
    public async Task Run_WhenTheFactoryBlocksItsThread_StillTimesOut()
    {
        // Arrange — a sync cookie store or sync-over-async that never returns.
        using var release = new ManualResetEventSlim();

        // Act
        var outcome = await Run<string>(_ =>
        {
            release.Wait(Slack);
            return Task.FromResult("late");
        });
        release.Set();

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, outcome.Status);
    }

    [Fact]
    public async Task Run_OnTimeout_CancelsTheTokenTheFactoryWasGiven()
    {
        // Arrange
        var seen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var outcome = await Run<string>(async token =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                seen.TrySetResult(true);
                throw;
            }

            return "never";
        });

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, outcome.Status);
        Assert.True(await seen.Task.WaitAsync(Slack));
    }

    [Fact]
    public async Task Run_WhenTheFactoryCompletesAfterTheBudget_HandsTheLateSourceToDisposeLate()
    {
        // Arrange
        var late = new TaskCompletionSource<string>();
        var disposed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var outcome = await Run(_ => late.Task, disposeLate: disposed.SetResult);
        late.SetResult("straggler");

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, outcome.Status);
        Assert.Equal("straggler", await disposed.Task.WaitAsync(Slack));
    }

    [Fact]
    public async Task Run_WhenTheFactoryFailsAfterTheBudget_DoesNotRaiseAnUnobservedException()
    {
        // Arrange
        // The event is process-wide: only this test's own failure counts, not one another test left behind.
        var failure = new InvalidOperationException("late failure");
        var unobserved = false;
        void Handler(object? s, UnobservedTaskExceptionEventArgs e) =>
            unobserved |= e.Exception.InnerExceptions.Contains(failure);
        TaskScheduler.UnobservedTaskException += Handler;
        var late = new TaskCompletionSource<string>();

        try
        {
            // Act
            var outcome = await Run(_ => late.Task);
            late.SetException(failure);
            await Task.Delay(50);
            GC.Collect();
            GC.WaitForPendingFinalizers();

            // Assert
            Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, outcome.Status);
            Assert.False(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Handler;
        }
    }

    [Fact]
    public async Task Run_WhenTheCallerCancelsDuringAHang_ReturnsCancelledPromptly()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var never = new TaskCompletionSource<string>();
        var clock = Stopwatch.StartNew();

        // Act — a 30 s budget: only the cancel can end this inside a few seconds.
        var pending = Run(_ => never.Task, cts.Token, budget: Generous);
        cts.CancelAfter(50);
        var outcome = await pending;

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Cancelled, outcome.Status);
        Assert.True(clock.Elapsed < Generous / 3, $"cancel took {clock.Elapsed}");
    }

    [Fact]
    public async Task Run_WhenACancelledFactoryThrowsOperationCanceled_ReportsCancelledNotFaulted()
    {
        // Arrange
        using var cts = new CancellationTokenSource();

        // Act
        var outcome = await Run<string>(
            async token =>
            {
                cts.Cancel();
                await Task.Delay(Timeout.Infinite, token);
                return "never";
            },
            cts.Token,
            budget: Generous);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Cancelled, outcome.Status);
    }

    [Fact]
    public async Task Run_WhenALaterSwitchMakesTheAttachStale_ReturnsCancelledAtOnce()
    {
        // Arrange
        var stale = false;
        var never = new TaskCompletionSource<string>();
        var clock = Stopwatch.StartNew();

        // Act
        var pending = Run(_ => never.Task, isStale: () => stale, budget: Generous);
        await Task.Delay(40);
        stale = true;
        var outcome = await pending;

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Cancelled, outcome.Status);
        Assert.True(clock.Elapsed < Generous / 3, $"going stale took {clock.Elapsed}");
    }

    [Fact]
    public async Task Run_WhenAlreadyCancelledOrStale_NeverStartsTheFactory()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var started = 0;

        // Act
        var cancelled = await Run(_ => { started++; return Task.FromResult("x"); }, cts.Token);
        var stale = await Run(_ => { started++; return Task.FromResult("x"); }, isStale: () => true);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Cancelled, cancelled.Status);
        Assert.Equal(AdaptiveSourceCreateStatus.Cancelled, stale.Status);
        Assert.Equal(0, started);
    }

    [Fact]
    public async Task Run_AfterAHungAttach_TheNextAttachStillCompletes()
    {
        // Arrange
        var never = new TaskCompletionSource<string>();

        // Act
        var hung = await Run(_ => never.Task);
        var next = await Run(_ => Task.FromResult("next"), budget: Generous);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, hung.Status);
        Assert.Equal("next", next.Value);
    }

    [Fact]
    public async Task Run_ManyConcurrentAttaches_EachGetsItsOwnOutcome()
    {
        // Arrange
        var never = new TaskCompletionSource<int>();

        // Act
        var outcomes = await Task.WhenAll(
            Run(_ => Task.FromResult(1), budget: Generous),
            Run(_ => never.Task),
            Run<int>(_ => Task.FromException<int>(new InvalidOperationException()), budget: Generous),
            Run(async _ => { await Task.Delay(20); return 4; }, budget: Generous));

        // Assert
        Assert.Equal(
            new[]
            {
                AdaptiveSourceCreateStatus.Created,
                AdaptiveSourceCreateStatus.TimedOut,
                AdaptiveSourceCreateStatus.Faulted,
                AdaptiveSourceCreateStatus.Created
            },
            Array.ConvertAll(outcomes, o => o.Status));
    }

    [Theory]
    [InlineData("Failed to start playback: Adaptive source failed: ManifestCreationTimedOut", true, true)]
    [InlineData("Failed to start playback: Adaptive source failed: ManifestParseFailure", true, false)]
    [InlineData("Playback error", false, false)]
    [InlineData(null, false, false)]
    public void TimeoutMarker_IsAManifestCreationFailureButOnlyTheTimeoutSkipsTheFreshPlay(string? message, bool failure, bool timeout)
    {
        // Arrange

        // Act
        var isFailure = PlaybackPolicy.IsManifestCreationFailure(message);
        var isTimeout = PlaybackPolicy.IsManifestCreationTimeout(message);

        // Assert
        Assert.Equal(failure, isFailure);
        Assert.Equal(timeout, isTimeout);
    }

    [Fact]
    public void AdaptiveSourceCreateTimeout_IsShorterThanTheWindowsStartFailsafe()
    {
        // Arrange

        // Act
        var budget = PlaybackPolicy.AdaptiveSourceCreateTimeout;

        // Assert
        Assert.InRange(budget, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdaptiveSourceBudget_SwitchIsShorterThanTheFirstAttach_AndBothFitUnderTheStartFailsafe(bool anotherStreamIsPlaying)
    {
        // Arrange

        // Act
        var budget = PlaybackPolicy.AdaptiveSourceBudget(anotherStreamIsPlaying);

        // Assert
        Assert.Equal(
            anotherStreamIsPlaying ? PlaybackPolicy.AdaptiveSourceSwitchCreateTimeout : PlaybackPolicy.AdaptiveSourceCreateTimeout,
            budget);
        Assert.InRange(budget, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20));
        Assert.True(PlaybackPolicy.AdaptiveSourceSwitchCreateTimeout < PlaybackPolicy.AdaptiveSourceCreateTimeout);
    }
}
