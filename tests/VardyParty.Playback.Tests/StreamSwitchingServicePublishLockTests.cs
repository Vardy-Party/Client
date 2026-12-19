using System;
using System.Collections.Generic;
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
    /// The Android TV froze for ~100 s in <c>NativeVideoActivity.OnCreate</c> (ANR, 2026-12-19): the UI thread
    /// subscribed to a BehaviorSubject (which replays under its own gate) and read the pool in the callback,
    /// while the find-phase thread raised OnNext under the pool lock. Two locks, opposite order. The pool must
    /// never call subscribers while it holds its lock.
    /// </summary>
    public class StreamSwitchingServicePublishLockTests
    {
        private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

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

        /// <summary>True when another thread can take the pool lock right now (this thread does not hold it).</summary>
        private static bool PoolLockIsFreeForOtherThreads(StreamSwitchingService service)
            => Task.Run(() => service.GetCurrentStreamIndex()).Wait(TimeSpan.FromSeconds(2));

        [Fact]
        public void UiThreadSubscribingWhileFindThreadAddsStreams_DoesNotDeadlock()
        {
            // Arrange
            var service = new StreamSwitchingService();
            var stream = MakeStream("https://example.test/a.m3u8", "ch-a");
            using var findThreadStarted = new ManualResetEventSlim(false);
            using var replayEntered = new ManualResetEventSlim(false);
            var replaySeen = 0;

            // Act
            var findThread = Task.Run(() =>
            {
                // Waits until the subscriber is inside the subject's replay, then adds the first stream
                // (which publishes the index) - the interleaving that locked the TV.
                replayEntered.Wait(Budget);
                findThreadStarted.Set();
                service.AddHealthyStream(stream);
            });

            var uiThread = Task.Run(() =>
            {
                using var subscription = service.CurrentStreamIndexChanged.Subscribe(_ =>
                {
                    if (Interlocked.Increment(ref replaySeen) != 1)
                    {
                        return; // only the replay on Subscribe is of interest
                    }

                    replayEntered.Set();
                    findThreadStarted.Wait(Budget);
                    // Give the find thread time to take the pool lock and reach its publish.
                    Thread.Sleep(300);
                    // What NativeVideoActivity does in the replayed callback.
                    service.GetCurrentStream();
                });
            });

            var finished = Task.WaitAll(new[] { findThread, uiThread }, Budget);

            // Assert
            Assert.True(finished, "Subscribe replay and AddHealthyStream deadlocked (lock-order inversion).");
        }

        [Fact]
        public void SubscribingFromManyThreadsWhileStreamsChange_NeverStalls()
        {
            // Arrange
            var service = new StreamSwitchingService();
            using var stop = new CancellationTokenSource();
            var mutator = Task.Run(() =>
            {
                var n = 0;
                while (!stop.IsCancellationRequested && n < 400)
                {
                    service.AddHealthyStream(MakeStream($"https://example.test/{n}.m3u8", $"ch{n}"));
                    service.SwitchToNextStream();
                    if (n % 7 == 0) service.RemoveCurrentStream();
                    n++;
                }
            });

            // Act
            var subscribers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                for (var i = 0; i < 100; i++)
                {
                    using var a = service.HealthyStreamsUpdated.Subscribe(list => _ = list.Count);
                    using var b = service.CurrentStreamIndexChanged.Subscribe(_ => service.GetCurrentStream());
                    using var c = service.CurrentStreamChanged.Subscribe(_ => service.GetHealthyStreams());
                }
            })).ToArray();
            var finished = Task.WaitAll(subscribers.Append(mutator).ToArray(), TimeSpan.FromSeconds(30));
            stop.Cancel();

            // Assert
            Assert.True(finished, "Concurrent subscribe and pool changes stalled.");
        }

        public static IEnumerable<object[]> PoolChanges()
        {
            yield return new object[] { "AddHealthyStream", (Action<StreamSwitchingService, EnrichedStream>)((s, e) => s.AddHealthyStream(e)) };
            yield return new object[] { "SwitchToNextStream", (Action<StreamSwitchingService, EnrichedStream>)((s, _) => s.SwitchToNextStream()) };
            yield return new object[] { "SwitchToPreviousStream", (Action<StreamSwitchingService, EnrichedStream>)((s, _) => s.SwitchToPreviousStream()) };
            yield return new object[] { "SwitchToStream", (Action<StreamSwitchingService, EnrichedStream>)((s, _) => s.SwitchToStream(0)) };
            yield return new object[] { "RemoveCurrentStream", (Action<StreamSwitchingService, EnrichedStream>)((s, _) => s.RemoveCurrentStream()) };
            yield return new object[] { "Cleanup", (Action<StreamSwitchingService, EnrichedStream>)((s, _) => s.Cleanup()) };
            yield return new object[] { "Initialize", (Action<StreamSwitchingService, EnrichedStream>)((s, _) => s.Initialize("l", "h", "a")) };
        }

        [Theory]
        [MemberData(nameof(PoolChanges))]
        public void EveryPoolChange_CallsSubscribersWithoutHoldingThePoolLock(
            string operation,
            Action<StreamSwitchingService, EnrichedStream> change)
        {
            // Arrange
            var service = NewServiceWith(3);
            var incoming = MakeStream("https://example.test/new.m3u8", "ch-new");
            var calls = 0;
            var lockHeldDuringCallback = false;
            var live = false;

            void Check()
            {
                if (!live) return;
                Interlocked.Increment(ref calls);
                if (!PoolLockIsFreeForOtherThreads(service)) lockHeldDuringCallback = true;
            }

            using var s1 = service.HealthyStreamsUpdated.Subscribe(_ => Check());
            using var s2 = service.CurrentStreamIndexChanged.Subscribe(_ => Check());
            using var s3 = service.CurrentStreamChanged.Subscribe(_ => Check());
            using var s4 = service.OverlayInfoChanged.Subscribe(_ => Check());
            live = true;

            // Act
            change(service, incoming);

            // Assert
            Assert.True(calls > 0, $"{operation} published nothing");
            Assert.False(lockHeldDuringCallback, $"{operation} called a subscriber while holding the pool lock");
        }

        [Fact]
        public void PublishedHealthyList_IsASnapshotThatLaterChangesDoNotMutate()
        {
            // Arrange
            var service = NewServiceWith(2);
            IReadOnlyList<EnrichedStream>? seen = null;
            using var sub = service.HealthyStreamsUpdated.Subscribe(list => seen = list);
            var before = seen!.Count;

            // Act
            service.AddHealthyStream(MakeStream("https://example.test/extra.m3u8", "extra"));

            // Assert
            Assert.Equal(2, before);
            Assert.Equal(3, service.GetHealthyStreams().Count);
            Assert.Equal(3, seen!.Count);
            var held = service.GetHealthyStreams();
            service.RemoveCurrentStream();
            Assert.Equal(3, held.Count);
        }

        [Fact]
        public void IndexNotifications_ArriveInTheOrderTheChangesHappened()
        {
            // Arrange
            var service = NewServiceWith(3);
            var indexes = new List<int>();
            using var sub = service.CurrentStreamIndexChanged.Subscribe(indexes.Add);
            indexes.Clear();

            // Act
            service.SwitchToStream(2);
            service.SwitchToStream(0);
            service.SwitchToStream(1);

            // Assert
            Assert.Equal(new[] { 2, 0, 1 }, indexes);
        }

        [Fact]
        public void SubscriberThatSwitchesStreamsInsideItsCallback_IsDeliveredAfterwardsInOrderWithoutRecursion()
        {
            // Arrange
            var service = NewServiceWith(3);
            var indexes = new List<int>();
            var depth = 0;
            var maxDepth = 0;
            var live = false;
            using var sub = service.CurrentStreamIndexChanged.Subscribe(index =>
            {
                indexes.Add(index);
                if (!live) return;
                maxDepth = Math.Max(maxDepth, ++depth);
                if (index == 1) service.SwitchToStream(2);
                depth--;
            });
            indexes.Clear();
            live = true;

            // Act
            service.SwitchToStream(1);

            // Assert
            Assert.Equal(new[] { 1, 2 }, indexes);
            Assert.Equal(1, maxDepth);
        }
    }
}
