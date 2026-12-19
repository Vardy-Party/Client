using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;

#pragma warning disable xUnit1031 // These tests are about thread blocking; they wait on purpose with a timeout.

namespace VardyParty.Playback.Tests
{
    /// <summary>
    /// Business rules for how the pool tells the player about changes
    /// (docs/STREAM_PLAYBACK_RULES.md: no repeated footage; one attach per switch):
    /// a command that removes or reverts a row brackets the change with "index switch suppressed", and the
    /// index subscriber reads that flag when it is called. So a mutating call must not return before its own
    /// notifications were delivered, even when another thread is the one delivering.
    /// </summary>
    public class StreamSwitchingServiceDeliveryBusinessRulesTests
    {
        private static readonly TimeSpan Hard = TimeSpan.FromSeconds(20);

        private readonly IFixture _fixture = AutoMoqFixture.Create();

        private EnrichedStream MakeStream(string url, string channel)
        {
            var stream = _fixture.Build<Stream>()
                .With(s => s.Url, url)
                .With(s => s.Channel, channel)
                .With(s => s.PlayerStream, string.Empty)
                .With(s => s.BitrateKbps, 0)
                .Create();
            return _fixture.Build<EnrichedStream>()
                .With(e => e.Stream, stream)
                .With(e => e.ResolvedM3U8Url, url)
                .With(e => e.Status, StreamResolutionStatus.Healthy)
                .Without(e => e.Health)
                .Create();
        }

        private StreamSwitchingService NewServiceWith(int streams)
        {
            var service = new StreamSwitchingService();
            for (var i = 0; i < streams; i++)
            {
                service.AddHealthyStream(MakeStream($"https://example.test/{i}.m3u8", $"ch{i}"));
            }

            return service;
        }

        private static void AwaitOrThrow(ManualResetEventSlim gate)
        {
            if (!gate.Wait(Hard))
                throw new TimeoutException("A test gate was never reached.");
        }

        private static void WaitUntilMutatorIsWaiting(StreamSwitchingService service)
        {
            if (!SpinWait.SpinUntil(() => service.WaitingMutatorCount > 0, Hard))
                throw new TimeoutException("No mutator ever waited for the drain.");
        }

        [Fact]
        public void MutatorWaitingOnAnotherThreadsDelivery_ReturnsOnlyAfterItsOwnNotificationWasDelivered()
        {
            // Arrange
            var service = NewServiceWith(3);
            service.SetDeliveryWait(TimeSpan.FromSeconds(10));
            using var firstDeliveryEntered = new ManualResetEventSlim(false);
            using var releaseFirstDelivery = new ManualResetEventSlim(false);
            var delivered = new List<int>();
            var blocked = 0;
            using var sub = service.CurrentStreamIndexChanged.Subscribe(index =>
            {
                if (Interlocked.Exchange(ref blocked, 1) == 0 && index == 1)
                {
                    firstDeliveryEntered.Set();
                    releaseFirstDelivery.Wait(Hard);
                }

                lock (delivered) delivered.Add(index);
            });
            lock (delivered) delivered.Clear();
            blocked = 0;

            var drainer = Task.Run(() => service.SwitchToStream(1));
            AwaitOrThrow(firstDeliveryEntered);
            var deliveredWhenSecondReturned = new List<int>();

            // Act
            var second = Task.Run(() =>
            {
                service.SwitchToStream(2);
                lock (delivered) deliveredWhenSecondReturned.AddRange(delivered);
            });
            WaitUntilMutatorIsWaiting(service); // second is now queued behind the blocked drain
            var returnedEarly = second.IsCompleted;
            releaseFirstDelivery.Set();
            var finished = Task.WaitAll(new[] { drainer, second }, Hard);

            // Assert
            Assert.True(finished);
            Assert.False(returnedEarly, "SwitchToStream returned before its notification was delivered.");
            Assert.Equal(new[] { 1, 2 }, deliveredWhenSecondReturned);
        }

        [Fact]
        public void MutatorWait_IsBoundedSoAUiThreadCanNeverBeHeldForLong()
        {
            // Arrange
            var log = new CapturingLogger();
            var service = new StreamSwitchingService(log);
            for (var n = 0; n < 3; n++) service.AddHealthyStream(MakeStream($"https://example.test/{n}.m3u8", $"ch{n}"));
            var budget = TimeSpan.FromMilliseconds(250);
            service.SetDeliveryWait(budget);
            using var firstDeliveryEntered = new ManualResetEventSlim(false);
            using var releaseFirstDelivery = new ManualResetEventSlim(false);
            var delivered = new List<int>();
            var blocked = 0;
            using var sub = service.CurrentStreamIndexChanged.Subscribe(index =>
            {
                if (Interlocked.Exchange(ref blocked, 1) == 0 && index == 1)
                {
                    firstDeliveryEntered.Set();
                    releaseFirstDelivery.Wait(Hard);
                }

                lock (delivered) delivered.Add(index);
            });
            lock (delivered) delivered.Clear();
            blocked = 0;
            var drainer = Task.Run(() => service.SwitchToStream(1));
            AwaitOrThrow(firstDeliveryEntered);

            // Act
            var watch = Stopwatch.StartNew();
            var second = Task.Run(() => service.SwitchToStream(2));
            var secondFinished = second.Wait(TimeSpan.FromSeconds(4));
            watch.Stop();
            releaseFirstDelivery.Set();
            var allFinished = Task.WaitAll(new[] { drainer, second }, Hard);

            // Assert
            Assert.True(secondFinished, "The mutator waited past the bound.");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"Waited {watch.Elapsed}");
            Assert.True(StreamSwitchingService.DefaultDeliveryWait < TimeSpan.FromSeconds(1),
                "The default wait must stay far below the 5 s Android input-dispatch limit.");
            Assert.True(allFinished);
            lock (delivered) Assert.Equal(new[] { 1, 2 }, delivered);
            Assert.Contains(log.Warnings, w => w.Contains("Gave up waiting", StringComparison.Ordinal));
        }

        [Fact]
        public void RemoveCommandBracketedBySuppression_NeverSeesItsIndexEventAfterSuppressionEnds()
        {
            // Arrange: another thread is mid-delivery of a find-phase change (blocked in a subscriber).
            var service = NewServiceWith(3);
            service.SetDeliveryWait(TimeSpan.FromSeconds(10));
            var host = new ServiceBackedHost(service);
            using var findPhaseDeliveryEntered = new ManualResetEventSlim(false);
            using var releaseFindPhase = new ManualResetEventSlim(false);
            var firstHealthyUpdate = 0;
            using var slowSubscriber = service.HealthyStreamsUpdated.Subscribe(_ =>
            {
                if (Interlocked.Exchange(ref firstHealthyUpdate, 1) == 1 && !findPhaseDeliveryEntered.IsSet)
                {
                    findPhaseDeliveryEntered.Set();
                    releaseFindPhase.Wait(Hard);
                }
            });
            using var indexSubscriber = service.CurrentStreamIndexChanged.Subscribe(_ => host.OnIndexChanged());
            host.ResetCounters();
            var findPhase = Task.Run(() => service.AddHealthyStream(MakeStream("https://example.test/joined.m3u8", "joined")));
            AwaitOrThrow(findPhaseDeliveryEntered);
            var releaser = Task.Run(() =>
            {
                WaitUntilMutatorIsWaiting(service); // the removal is queued behind the find-phase delivery
                releaseFindPhase.Set();
            });

            // Act: the same call the platforms make when a stream fails (RemoveCurrentFromPool).
            var closed = PlaybackCommandExecutor.Apply(new PlaybackCommand(RemoveCurrentFromPool: true), host);
            var finished = Task.WaitAll(new[] { findPhase, releaser }, Hard);

            // Assert
            Assert.True(finished);
            Assert.False(closed);
            Assert.Equal(0, host.IndexEventsOutsideSuppression);
            Assert.True(host.IndexEventsWhileSuppressed >= 1, "The removal's index event was never delivered inside the bracket.");
        }

        [Fact]
        public void SuppressedSwitchesWhileAnotherThreadChangesThePool_NeverLeakAnIndexEventOutOfTheBracket()
        {
            // Arrange: thread X brackets SwitchToStream(0) with a flag; thread Y only ever produces index 1 or 2.
            var service = NewServiceWith(3);
            service.SetDeliveryWait(TimeSpan.FromSeconds(10));
            var suppressed = false;
            var leaked = 0;
            using var sub = service.CurrentStreamIndexChanged.Subscribe(index =>
            {
                if (index == 0 && !Volatile.Read(ref suppressed))
                    Interlocked.Increment(ref leaked);
            });
            using var slow = service.HealthyStreamsUpdated.Subscribe(_ => Thread.SpinWait(2000));
            Interlocked.Exchange(ref leaked, 0); // the replay of the current value on Subscribe is not a change
            using var start = new Barrier(2);

            // Act
            var x = Task.Run(() =>
            {
                start.SignalAndWait();
                for (var i = 0; i < 300; i++)
                {
                    Volatile.Write(ref suppressed, true);
                    service.SwitchToStream(0);
                    Volatile.Write(ref suppressed, false);
                }
            });
            var y = Task.Run(() =>
            {
                start.SignalAndWait();
                for (var i = 0; i < 300; i++)
                {
                    service.SwitchToStream(1 + (i % 2));
                    service.AddHealthyStream(MakeStream($"https://example.test/y{i}.m3u8", $"y{i}"));
                }
            });
            var finished = Task.WaitAll(new[] { x, y }, Hard);

            // Assert
            Assert.True(finished, "Contended switches stalled.");
            Assert.Equal(0, leaked);
        }

        private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<StreamSwitchingService>
        {
            private readonly List<string> _warnings = new();

            public List<string> Warnings { get { lock (_warnings) return _warnings.ToList(); } }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

            public void Log<TState>(
                Microsoft.Extensions.Logging.LogLevel logLevel,
                Microsoft.Extensions.Logging.EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning)
                    lock (_warnings) _warnings.Add(formatter(state, exception));
            }
        }

        /// <summary>A host like the platforms': suppression flag, pool-backed remove, subscriber checks the flag at delivery.</summary>
        private sealed class ServiceBackedHost(StreamSwitchingService service) : IPlaybackCommandHost
        {
            private int _suppressed;
            private int _outside;
            private int _inside;

            public int IndexEventsOutsideSuppression => Volatile.Read(ref _outside);
            public int IndexEventsWhileSuppressed => Volatile.Read(ref _inside);

            public void ResetCounters()
            {
                Interlocked.Exchange(ref _outside, 0);
                Interlocked.Exchange(ref _inside, 0);
            }

            public void OnIndexChanged()
            {
                if (Volatile.Read(ref _suppressed) == 1) Interlocked.Increment(ref _inside);
                else Interlocked.Increment(ref _outside);
            }

            public void BeginIndexSwitchSuppression() => Volatile.Write(ref _suppressed, 1);
            public void EndIndexSwitchSuppression() => Volatile.Write(ref _suppressed, 0);
            public void RemoveCurrentFromPool() => service.RemoveCurrentStream();
            public void ClearCurrentResolvedUrl() { }
            public void SyncHealthyStreamCount() { }
            public void ReportFailed(string? reason) { }
            public void ReportDeclined(string? reason) { }
            public void ReportWorking() { }
            public void MarkEstablished() { }
            public void RaiseBuffering(bool isBuffering) { }
            public void Attach(string url, bool isRevert) { }
            public void RevertPoolIndexTo(string url) { }
            public void AttachCurrentAfterRemove() { }
            public void RetryFreshResolve() { }
            public void StopEngine() { }
            public void CloseSession(string reason) { }
            public void SwitchPoolToNext() { }
            public void SwitchPoolToPrevious() { }
            public void NotifyApplyFailed(Exception exception) { }
        }
    }
}
