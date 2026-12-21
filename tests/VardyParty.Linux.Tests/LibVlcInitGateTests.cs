using VardyParty.Linux.Services;
using Xunit;

namespace VardyParty.Linux.Tests;

/// <summary>
/// Vardy-Party/Client#252: the first libvlc start on the Linux snap scans every plugin and can
/// take longer than the old 15 s cut-off, which then disabled playback for the whole run.
/// Time is driven by the test (fake delay + fake clock) and every wait is on a signal (the gate asking
/// for a delay, the native work settling), never on the wall clock, so a loaded runner cannot flip a
/// result (Client#264).
/// </summary>
public class LibVlcInitGateTests
{
    private static readonly TimeSpan SlowAfter = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan HardCap = TimeSpan.FromSeconds(120);

    private sealed class Clock
    {
        public DateTime Now = new(2026, 12, 20, 15, 38, 0, DateTimeKind.Utc);
    }

    /// <summary>Delays that complete only when the test says so, and advance the fake clock.</summary>
    private sealed class FakeDelays
    {
        private readonly Clock _clock;
        public readonly List<(TimeSpan Span, TaskCompletionSource Done)> Pending = [];
        private readonly SemaphoreSlim _added = new(0);

        public FakeDelays(Clock clock) => _clock = clock;

        public Task Delay(TimeSpan span, CancellationToken ct = default)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Pending) Pending.Add((span, tcs));
            _added.Release();
            return tcs.Task;
        }

        public async Task FireAsync(int index)
        {
            (TimeSpan span, TaskCompletionSource done) entry;
            lock (Pending) entry = Pending[index];
            _clock.Now += entry.span;
            entry.done.TrySetResult();
            await Task.Yield();
        }

        /// <summary>
        /// Waits (on a signal, not on the clock) until the gate has asked for <paramref name="count"/> delays.
        /// The 30 s is only a hang guard for a broken test; no assertion depends on it.
        /// </summary>
        public async Task WaitForPendingAsync(int count)
        {
            while (true)
            {
                lock (Pending)
                {
                    if (Pending.Count >= count) return;
                }

                if (!await _added.WaitAsync(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException($"expected {count} pending delays");
            }
        }
    }

    private sealed class Session
    {
        public bool Abandoned { get; set; }
    }

    [Fact]
    public async Task WaitAsync_FastInit_ReturnsReady()
    {
        // Arrange
        var clock = new Clock();
        var delays = new FakeDelays(clock);
        var gate = new LibVlcInitGate<Session>(_ => new Session(), delays.Delay, () => clock.Now);

        // Act
        var result = await gate.WaitAsync(SlowAfter, HardCap);

        // Assert
        Assert.Equal(LibVlcInitStatus.Ready, result.Status);
        Assert.NotNull(result.Value);
    }

    [Fact]
    public async Task WaitAsync_SlowInit_PastTheOldFifteenSecondCutoff_StillSucceeds()
    {
        // Arrange: the create delegate is held until the test releases it ("cold plugin scan").
        var clock = new Clock();
        var delays = new FakeDelays(clock);
        var release = new ManualResetEventSlim();
        var entered = new ManualResetEventSlim();
        var gate = new LibVlcInitGate<Session>(step =>
        {
            step("new LibVLC (plugin scan)");
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return new Session();
        }, delays.Delay, () => clock.Now);
        var slowReports = new List<(string Stage, TimeSpan Elapsed)>();

        // Act
        var wait = gate.WaitAsync(SlowAfter, HardCap, (stage, elapsed) => slowReports.Add((stage, elapsed)));
        entered.Wait(TimeSpan.FromSeconds(30));     // the create delegate has reported its stage
        await delays.WaitForPendingAsync(1);
        await delays.FireAsync(0);                 // 15 s pass, still scanning
        await delays.WaitForPendingAsync(2);
        Assert.False(wait.IsCompleted);            // the wait stays open: no cut-off at 15 s
        release.Set();                             // the scan finishes at, say, 40 s
        var result = await wait;

        // Assert
        Assert.Equal(LibVlcInitStatus.Ready, result.Status);
        var report = Assert.Single(slowReports);
        Assert.Equal("new LibVLC (plugin scan)", report.Stage);
        Assert.Equal(SlowAfter, report.Elapsed);
    }

    [Fact]
    public async Task WaitAsync_PastTheHardCap_TimesOutWithTheStageAndAnswersLaterCallersAtOnce()
    {
        // Arrange
        var clock = new Clock();
        var delays = new FakeDelays(clock);
        var release = new ManualResetEventSlim();
        var entered = new ManualResetEventSlim();
        var starts = 0;
        var gate = new LibVlcInitGate<Session>(step =>
        {
            Interlocked.Increment(ref starts);
            step("new LibVLC (plugin scan)");
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return new Session();
        }, delays.Delay, () => clock.Now);

        // Act
        var first = gate.WaitAsync(SlowAfter, HardCap);
        entered.Wait(TimeSpan.FromSeconds(30));
        await delays.WaitForPendingAsync(1);
        await delays.FireAsync(0);                 // slow threshold
        await delays.WaitForPendingAsync(2);
        await delays.FireAsync(1);                 // remaining time up to the hard cap
        var timedOut = await first;
        var second = await gate.WaitAsync(SlowAfter, HardCap);   // must not wait again

        // Assert
        Assert.Equal(LibVlcInitStatus.TimedOut, timedOut.Status);
        Assert.Equal("new LibVLC (plugin scan)", timedOut.Stage);
        Assert.Equal(LibVlcInitStatus.TimedOut, second.Status);
        Assert.Equal(1, starts);                   // never a second init racing the first

        release.Set();
    }

    [Fact]
    public async Task WaitAsync_InitFinishesAfterTheHardCap_LaterWaitRecovers()
    {
        // Arrange
        var clock = new Clock();
        var delays = new FakeDelays(clock);
        var release = new ManualResetEventSlim();
        var gate = new LibVlcInitGate<Session>(_ =>
        {
            release.Wait(TimeSpan.FromSeconds(30));
            return new Session();
        }, delays.Delay, () => clock.Now);
        var first = gate.WaitAsync(SlowAfter, HardCap);
        await delays.WaitForPendingAsync(1);
        await delays.FireAsync(0);
        await delays.WaitForPendingAsync(2);
        await delays.FireAsync(1);
        Assert.Equal(LibVlcInitStatus.TimedOut, (await first).Status);

        // Act: the native init completes late; the user clicks again.
        release.Set();
        await gate.SettledAsync();                  // wait for the native work itself, not the clock
        var again = await gate.WaitAsync(SlowAfter, HardCap);

        // Assert
        Assert.Equal(LibVlcInitStatus.Ready, again.Status);
        Assert.NotNull(again.Value);
    }

    [Fact]
    public async Task WaitAsync_CreateThrows_ReportsFailedAndStaysFailed()
    {
        // Arrange
        var clock = new Clock();
        var delays = new FakeDelays(clock);
        var starts = 0;
        var gate = new LibVlcInitGate<Session>(step =>
        {
            Interlocked.Increment(ref starts);
            step("Core.Initialize (loading libvlc)");
            throw new DllNotFoundException("libvlc.so.5 not found");
        }, delays.Delay, () => clock.Now);

        // Act
        var first = await gate.WaitAsync(SlowAfter, HardCap);
        var second = await gate.WaitAsync(SlowAfter, HardCap);

        // Assert
        Assert.Equal(LibVlcInitStatus.Failed, first.Status);
        Assert.Contains("libvlc.so.5", first.Detail);
        Assert.Equal("Core.Initialize (loading libvlc)", first.Stage);
        Assert.Equal(LibVlcInitStatus.Failed, second.Status);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task SettledAsync_GateNeverStarted_CompletesAtOnce()
    {
        // Arrange
        var gate = new LibVlcInitGate<Session>(_ => new Session());

        // Act
        var settled = gate.SettledAsync();
        var winner = await Task.WhenAny(settled, Task.Delay(TimeSpan.FromSeconds(30)));

        // Assert
        Assert.Same(settled, winner);
        Assert.True(settled.IsCompletedSuccessfully);
        Assert.False(gate.Started);
    }

    [Fact]
    public async Task SettledAsync_CreateThrows_DoesNotThrow_AndALaterWaitStillReportsFailed()
    {
        // Arrange
        var clock = new Clock();
        var delays = new FakeDelays(clock);
        var gate = new LibVlcInitGate<Session>(
            _ => throw new DllNotFoundException("libvlc.so.5 not found"), delays.Delay, () => clock.Now);
        var first = await gate.WaitAsync(SlowAfter, HardCap);

        // Act
        var settled = gate.SettledAsync();
        await settled;
        var later = await gate.WaitAsync(SlowAfter, HardCap);

        // Assert
        Assert.Equal(LibVlcInitStatus.Failed, first.Status);
        Assert.True(settled.IsCompletedSuccessfully);
        Assert.Equal(LibVlcInitStatus.Failed, later.Status);
        Assert.Contains("libvlc.so.5", later.Detail);
    }

    [Fact]
    public async Task SettledAsync_EmptySlot_CompletesAtOnce()
    {
        // Arrange
        var slot = new LibVlcInitSlot<Session>(() => new LibVlcInitGate<Session>(_ => new Session()), s => s.Abandoned);

        // Act
        var settled = slot.SettledAsync();
        var winner = await Task.WhenAny(settled, Task.Delay(TimeSpan.FromSeconds(30)));

        // Assert
        Assert.Same(settled, winner);
        Assert.True(settled.IsCompletedSuccessfully);
        Assert.Equal(0, slot.GatesCreated);
    }

    [Fact]
    public async Task WaitAsync_ConcurrentCallers_ShareOneInit()
    {
        // Arrange
        var clock = new Clock();
        var delays = new FakeDelays(clock);
        var release = new ManualResetEventSlim();
        var starts = 0;
        var gate = new LibVlcInitGate<Session>(_ =>
        {
            Interlocked.Increment(ref starts);
            release.Wait(TimeSpan.FromSeconds(30));
            return new Session();
        }, delays.Delay, () => clock.Now);

        // Act
        var a = gate.WaitAsync(SlowAfter, HardCap);
        var b = gate.WaitAsync(SlowAfter, HardCap);
        release.Set();
        var results = await Task.WhenAll(a, b);

        // Assert
        Assert.Equal(1, starts);
        Assert.Same(results[0].Value, results[1].Value);
    }

    [Fact]
    public async Task WaitAsync_CancelledWhileWaiting_ReturnsCancelledAndTheInitKeepsRunning()
    {
        // Arrange
        var clock = new Clock();
        var delays = new FakeDelays(clock);
        var release = new ManualResetEventSlim();
        var entered = new ManualResetEventSlim();
        var starts = 0;
        var gate = new LibVlcInitGate<Session>(_ =>
        {
            Interlocked.Increment(ref starts);
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return new Session();
        }, delays.Delay, () => clock.Now);
        using var cts = new CancellationTokenSource();

        // Act
        var cancelledWait = gate.WaitAsync(SlowAfter, HardCap, null, cts.Token);
        entered.Wait(TimeSpan.FromSeconds(30));
        await delays.WaitForPendingAsync(1);
        cts.Cancel();
        var cancelled = await cancelledWait;
        release.Set();
        var later = await gate.WaitAsync(SlowAfter, HardCap);

        // Assert: the viewer leaving is not an engine verdict, and nothing started a second init.
        Assert.Equal(LibVlcInitStatus.Cancelled, cancelled.Status);
        Assert.Null(cancelled.Value);
        Assert.Equal(LibVlcInitStatus.Ready, later.Status);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task Slot_SessionAbandonedAfterReady_NextWaitStartsAFreshInit()
    {
        // Arrange: the P0 from review cycle 1. The abandoned pair must not be handed back.
        var created = new List<Session>();
        var slot = new LibVlcInitSlot<Session>(
            () => new LibVlcInitGate<Session>(_ =>
            {
                var session = new Session();
                lock (created) created.Add(session);
                return session;
            }),
            session => session.Abandoned);
        var first = await slot.WaitAsync(SlowAfter, HardCap);
        first.Value!.Abandoned = true;

        // Act
        var second = await slot.WaitAsync(SlowAfter, HardCap);

        // Assert
        Assert.Equal(LibVlcInitStatus.Ready, second.Status);
        Assert.NotSame(first.Value, second.Value);
        Assert.False(second.Value!.Abandoned);
        Assert.Equal(2, slot.GatesCreated);
    }

    [Fact]
    public async Task Slot_SessionStillAlive_IsReusedWithoutANewInit()
    {
        // Arrange
        var slot = new LibVlcInitSlot<Session>(
            () => new LibVlcInitGate<Session>(_ => new Session()),
            session => session.Abandoned);
        var first = await slot.WaitAsync(SlowAfter, HardCap);

        // Act
        var second = await slot.WaitAsync(SlowAfter, HardCap);

        // Assert
        Assert.Same(first.Value, second.Value);
        Assert.Equal(1, slot.GatesCreated);
    }

    [Fact]
    public async Task Slot_ConcurrentWaitersOnAnAbandonedSession_StartOneFreshInitBetweenThem()
    {
        // Arrange
        var slot = new LibVlcInitSlot<Session>(
            () => new LibVlcInitGate<Session>(_ => new Session()),
            session => session.Abandoned);
        var first = await slot.WaitAsync(SlowAfter, HardCap);
        first.Value!.Abandoned = true;

        // Act
        var results = await Task.WhenAll(
            slot.WaitAsync(SlowAfter, HardCap),
            slot.WaitAsync(SlowAfter, HardCap),
            slot.WaitAsync(SlowAfter, HardCap));

        // Assert
        Assert.All(results, r => Assert.Same(results[0].Value, r.Value));
        Assert.NotSame(first.Value, results[0].Value);
        Assert.Equal(2, slot.GatesCreated);
    }

    [Fact]
    public void TryCancelSafe_SourceAlreadyDisposed_DoesNotThrow()
    {
        // Arrange: Close lands after PlayVideoAsync's finally disposed the source.
        var source = new CancellationTokenSource();
        source.Dispose();

        // Act
        var thrown = Record.Exception(() => source.TryCancelSafe());

        // Assert
        Assert.Null(thrown);
    }

    [Fact]
    public void TryCancelSafe_LiveSource_IsCancelled_AndNullIsANoOp()
    {
        // Arrange
        using var source = new CancellationTokenSource();

        // Act
        var cancelled = source.TryCancelSafe();
        var nothing = ((CancellationTokenSource?)null).TryCancelSafe();

        // Assert
        Assert.True(cancelled);
        Assert.True(source.IsCancellationRequested);
        Assert.True(nothing);
    }

    [Fact]
    public async Task Scenario_SlowFirstStartTimesOut_ThenRecovers_ThenAnAbandonedPairIsReplaced()
    {
        // Arrange: the Client#252 field story end to end, on fake time and signals only. The first
        // start is slower than the hard cap, finishes late, the pair is later abandoned as wedged.
        var clock = new Clock();
        var delays = new FakeDelays(clock);
        var firstEntered = new ManualResetEventSlim();
        var releaseFirst = new ManualResetEventSlim();
        var creates = 0;
        var slot = new LibVlcInitSlot<Session>(
            () => new LibVlcInitGate<Session>(_ =>
            {
                if (Interlocked.Increment(ref creates) == 1)
                {
                    firstEntered.Set();
                    releaseFirst.Wait(TimeSpan.FromSeconds(30));
                }

                return new Session();
            }, delays.Delay, () => clock.Now),
            session => session.Abandoned);

        // Act
        var firstWait = slot.WaitAsync(SlowAfter, HardCap);
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(30)));
        await delays.WaitForPendingAsync(1);
        await delays.FireAsync(0);                   // 15 s: still starting
        await delays.WaitForPendingAsync(2);
        await delays.FireAsync(1);                   // hard cap reached
        var timedOut = await firstWait;
        releaseFirst.Set();
        await slot.SettledAsync();                   // the late start finishes
        var recovered = await slot.WaitAsync(SlowAfter, HardCap);
        recovered.Value!.Abandoned = true;           // a later libvlc op wedges and is abandoned
        var replaced = await slot.WaitAsync(SlowAfter, HardCap);

        // Assert
        Assert.Equal(LibVlcInitStatus.TimedOut, timedOut.Status);
        Assert.Equal(LibVlcInitStatus.Ready, recovered.Status);
        Assert.Equal(LibVlcInitStatus.Ready, replaced.Status);
        Assert.NotSame(recovered.Value, replaced.Value);
        Assert.Equal(2, creates);
        Assert.Equal(2, slot.GatesCreated);
    }
}
