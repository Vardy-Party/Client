using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.Playback;
using VardyParty.LocalService.V2;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming.Tests;

/// <summary>A long-healthy playing stream lets testing go faster, without a third LocalService session (rule 16).</summary>
public class FasterTestingWhenHealthyBusinessRulesTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly SteppedTime _time = new();

    [Theory]
    [InlineData(59, false)]
    [InlineData(60, true)]
    public void PlaybackIsComfortableOnlyAfterASustainedHealthyMinute(int seconds, bool expected)
    {
        // Arrange
        var throttle = new ResolverRaceThrottle(_time);

        // Act
        PlayHealthy(throttle, seconds);

        // Assert
        Assert.Equal(expected, throttle.PlaybackComfortable);
    }

    [Fact]
    public void TheFirstStrainEndsItAndTheMinuteStartsAgain()
    {
        // Arrange
        var throttle = new ResolverRaceThrottle(_time);
        PlayHealthy(throttle, 90);

        // Act
        throttle.NotePlaybackStrain(backupReady: true);
        var atOnce = throttle.PlaybackComfortable;
        PlayHealthy(throttle, 30);

        // Assert
        Assert.False(atOnce);
        Assert.False(throttle.PlaybackComfortable);
    }

    [Fact]
    public void AfterAGapInReportsTheMinuteStartsAgain()
    {
        // Arrange
        var throttle = new ResolverRaceThrottle(_time);
        PlayHealthy(throttle, 90);

        // Act
        _time.Advance(TimeSpan.FromSeconds(10));
        PlayHealthy(throttle, 30);

        // Assert
        Assert.False(throttle.PlaybackComfortable);
    }

    [Fact]
    public async Task AMpSeedThatAsksLaterIsServedBeforeTheExtraRow()
    {
        // Arrange: both sessions busy and the extra row already waiting.
        var throttle = new ResolverRaceThrottle(_time);
        var first = await throttle.EnterAsync(CancellationToken.None);
        using var second = await throttle.EnterAsync(CancellationToken.None);
        Task<IDisposable> extra;
        using (throttle.MarkSpareRow())
            extra = throttle.EnterAsync(CancellationToken.None);
        using var seed = throttle.QueueTurn();
        var refused = seed.TryEnter();

        // Act
        first.Dispose();
        using var taken = seed.TryEnter();

        // Assert
        Assert.Null(refused);
        Assert.NotNull(taken);
        Assert.False(extra.IsCompleted);
    }

    [Fact]
    public void ReportsThatStopDoNotLeaveTestingSpedUp()
    {
        // Arrange
        var throttle = new ResolverRaceThrottle(_time);
        PlayHealthy(throttle, 90);

        // Act: the player closed.
        _time.Advance(ResolverRaceThrottle.StrainHold + TimeSpan.FromSeconds(1));

        // Assert
        Assert.False(throttle.PlaybackComfortable);
    }

    [Theory]
    [InlineData(0, 0, 2)]
    [InlineData(61, 0, 3)]
    // One MP page in its lane and another waiting: the FB window stays at two.
    [InlineData(61, 2, 3)]
    public async Task RowsInHandWhileHealthChecksRun(int healthySeconds, int mpPages, int expected)
    {
        // Arrange: every row answers /play at once and then sits in its health check.
        var throttle = new ResolverRaceThrottle(_time);
        PlayHealthy(throttle, healthySeconds);
        _fixture.Inject(throttle);
        var asked = 0;
        var answer = _fixture.Build<M3U8Response>().With(r => r.Url, "https://cdn.example.test/a.m3u8").Create();
        var sessions = 0;
        var mostSessions = 0;
        var play = _fixture.GetMock<ILocalLanPlayService>();
        play.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        play.Setup(s => s.ResolveM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                // As LocalLanPlayService does: a /play holds one of the throttle's slots.
                using var slot = await throttle.EnterAsync(CancellationToken.None);
                var open = Interlocked.Increment(ref sessions);
                mostSessions = Math.Max(mostSessions, open);
                await Task.Delay(20);
                Interlocked.Decrement(ref sessions);
                Interlocked.Increment(ref asked);
                return (M3U8Response?)answer;
            });
        var health = new TaskCompletionSource<StreamHealth>();
        var checker = _fixture.GetMock<IStreamHealthChecker>();
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(health.Task);
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<StreamHealthProbe?>(),
                It.IsAny<CancellationToken>()))
            .Returns(health.Task);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        var rows = Enumerable.Range(1, 5)
            .Select(i => _fixture.Build<StreamModel>()
                .With(s => s.Url, $"https://streams.example.test/{i}")
                .With(s => s.Channel, $"Channel {i}")
                .Create())
            .ToList();
        rows.AddRange(Enumerable.Range(1, mpPages).Select(i => _fixture.Build<StreamModel>()
            .With(s => s.Url, $"https://pages.example.test/{i}")
            .With(s => s.Channel, $"Page {i}")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.Source, "mp")
            .Create()));
        using var cancel = new CancellationTokenSource();
        var run = Task.Run(async () =>
        {
            await foreach (var _ in _fixture.Create<StreamResolver>()
                               .ResolveStreamsIncrementallyAsync(rows, 2, cancel.Token))
            {
            }
        });

        // Act
        for (var step = 0; step < 100 && Volatile.Read(ref asked) < expected; step++)
            await Task.Delay(20);
        await Task.Delay(100);
        var inHand = Volatile.Read(ref asked);
        cancel.Cancel();
        health.TrySetCanceled();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.Equal(expected, inHand);
        Assert.InRange(mostSessions, 1, ResolverRaceThrottle.MaxConcurrent);
    }

    [Fact]
    public async Task TheResolversExtraRowGivesWayToASeedThatAsksLater()
    {
        // Arrange: comfortable playback and three rows whose /play waits on the real throttle.
        var throttle = new ResolverRaceThrottle(_time);
        PlayHealthy(throttle, 61);
        _fixture.Inject(throttle);
        var asked = 0;
        var holding = 0;
        var answer = new TaskCompletionSource();
        var play = _fixture.GetMock<ILocalLanPlayService>();
        play.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var cancel = new CancellationTokenSource();
        play.Setup(s => s.ResolveM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                Interlocked.Increment(ref asked);
                using var slot = await throttle.EnterAsync(cancel.Token);
                // The first row to get a session gives it back when told; the others keep theirs.
                if (Interlocked.Increment(ref holding) == 1)
                    await answer.Task;
                else
                    await Task.Delay(Timeout.Infinite, cancel.Token);
                return (M3U8Response?)null;
            });
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        var rows = Enumerable.Range(1, 3)
            .Select(i => _fixture.Build<StreamModel>()
                .With(s => s.Url, $"https://streams.example.test/{i}")
                .With(s => s.Channel, $"Channel {i}")
                .Create())
            .ToList();
        var run = Task.Run(async () =>
        {
            await foreach (var _ in _fixture.Create<StreamResolver>()
                               .ResolveStreamsIncrementallyAsync(rows, 2, cancel.Token))
            {
            }
        });
        for (var step = 0; step < 200 && Volatile.Read(ref asked) < 3; step++)
            await Task.Delay(20);
        using var seed = throttle.QueueTurn();
        var refused = seed.TryEnter();

        // Act: one session comes free.
        answer.SetResult();
        IDisposable? taken = null;
        for (var step = 0; step < 200 && taken is null; step++)
        {
            await Task.Delay(20);
            taken = seed.TryEnter();
        }

        var sessionsGivenToRows = Volatile.Read(ref holding);
        taken?.Dispose();
        cancel.Cancel();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.Null(refused);
        Assert.NotNull(taken);
        Assert.Equal(2, sessionsGivenToRows);
    }

    private void PlayHealthy(ResolverRaceThrottle throttle, int seconds)
    {
        if (seconds == 0)
            return;
        throttle.NotePlaybackHealthy();
        for (var second = 0; second < seconds; second++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            throttle.NotePlaybackHealthy();
        }
    }

    private sealed class SteppedTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
