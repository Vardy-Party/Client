using System;
using System.Threading;
using System.Threading.Tasks;
using VardyParty.Streaming;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>Playback comes first: stream testing gives way while the picture struggles (rule 16).</summary>
public class PlaybackFirstTestingBusinessRulesTests
{
    private readonly ManualTime _time = new();

    [Fact]
    public async Task AHealthyStreamLeavesTestingAtTwoAtOnce()
    {
        // Arrange
        var throttle = new ResolverRaceThrottle(_time);
        using var first = await throttle.EnterAsync(CancellationToken.None);

        // Act
        var second = throttle.EnterAsync(CancellationToken.None);

        // Assert
        Assert.Same(second, await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(5))));
        (await second).Dispose();
    }

    [Fact]
    public async Task AStrainedStreamWithNoBackupTestsOneAtATime()
    {
        // Arrange
        var throttle = new ResolverRaceThrottle(_time);
        throttle.NotePlaybackStrain(backupReady: false);
        var first = await throttle.EnterAsync(CancellationToken.None);
        var second = throttle.EnterAsync(CancellationToken.None);
        var heldBack = !second.IsCompleted;

        // Act: the first test finishes; the next starts at once.
        first.Dispose();
        await _time.AdvanceUntil(second);

        // Assert
        Assert.True(heldBack);
        Assert.True(second.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task AStrainedStreamWithABackupEasesRightOff()
    {
        // Arrange
        var throttle = new ResolverRaceThrottle(_time);
        throttle.NotePlaybackStrain(backupReady: true);
        (await throttle.EnterAsync(CancellationToken.None)).Dispose();

        // Act
        var next = throttle.EnterAsync(CancellationToken.None);
        for (var second = 0; second < 10; second++)
        {
            throttle.NotePlaybackStrain(backupReady: true);
            await _time.Advance(TimeSpan.FromSeconds(1));
        }

        var heldBack = !next.IsCompleted;
        for (var second = 0; second < 6; second++)
        {
            throttle.NotePlaybackStrain(backupReady: true);
            await _time.Advance(TimeSpan.FromSeconds(1));
        }

        // Assert: held for the spacing, but never stopped.
        Assert.True(heldBack);
        await _time.AdvanceUntil(next);
        Assert.True(next.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task StrainThatStopsBeingReportedEndsByItself()
    {
        // Arrange
        var throttle = new ResolverRaceThrottle(_time);
        throttle.NotePlaybackStrain(backupReady: true);

        // Act: the player closed.
        await _time.Advance(ResolverRaceThrottle.StrainHold + TimeSpan.FromSeconds(1));

        // Assert
        Assert.False(throttle.PlaybackStrained);
    }

    [Fact]
    public async Task WaitingTestsAreServedInTheOrderTheyAsked()
    {
        // Arrange
        var throttle = new ResolverRaceThrottle(_time);
        var first = await throttle.EnterAsync(CancellationToken.None);
        var second = await throttle.EnterAsync(CancellationToken.None);
        var third = throttle.EnterAsync(CancellationToken.None);
        first.Dispose();

        // Act: a newcomer asks as the slot comes free.
        var newcomer = throttle.EnterAsync(CancellationToken.None);
        await _time.AdvanceUntil(third);

        // Assert
        Assert.True(third.IsCompletedSuccessfully);
        Assert.False(newcomer.IsCompleted);
        second.Dispose();
        await _time.AdvanceUntil(newcomer);
    }

    [Fact]
    public async Task ACallerThatGivesUpItsPlaceDoesNotHoldTheLine()
    {
        // Arrange
        var throttle = new ResolverRaceThrottle(_time);
        using var race = throttle.BeginRace();
        using var turn = throttle.QueueTurn();
        var heldByRace = turn.TryEnter();

        // Act
        turn.Dispose();
        race.Dispose();
        var next = throttle.EnterAsync(CancellationToken.None);
        await _time.AdvanceUntil(next);

        // Assert
        Assert.Null(heldByRace);
        Assert.True(next.IsCompletedSuccessfully);
    }

    /// <summary>A clock whose timers fire when the test moves it on.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private readonly object _gate = new();
        private readonly System.Collections.Generic.List<Waiter> _waiters = [];
        private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
                return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var waiter = new Waiter(this, callback, state);
            waiter.Change(dueTime, period);
            lock (_gate)
                _waiters.Add(waiter);
            return waiter;
        }

        public async Task Advance(TimeSpan by)
        {
            Waiter[] due;
            lock (_gate)
            {
                _now += by;
                due = _waiters.FindAll(w => w.Due <= _now).ToArray();
                foreach (var waiter in due)
                    _waiters.Remove(waiter);
            }

            foreach (var waiter in due)
                waiter.Fire();
            await Task.Delay(20);
        }

        public async Task AdvanceUntil(Task task)
        {
            for (var step = 0; step < 100 && !task.IsCompleted; step++)
                await Advance(TimeSpan.FromMilliseconds(250));
        }

        private sealed class Waiter(ManualTime time, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset Due { get; private set; } = DateTimeOffset.MaxValue;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : time.GetUtcNow() + dueTime;
                return true;
            }

            public void Fire() => callback(state);

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
