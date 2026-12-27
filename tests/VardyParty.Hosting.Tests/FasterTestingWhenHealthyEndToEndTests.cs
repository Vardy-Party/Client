using System;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Hosting.Tests;

/// <summary>The player's one-second ticks reach stream testing and speed it up (rule 16).</summary>
public class FasterTestingWhenHealthyEndToEndTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AMinuteOfPicture_SpeedsTestingUp_AndAStallEndsIt()
    {
        // Arrange
        var throttle = new ResolverRaceThrottle(new ClockTime(() => _now));
        var session = new PlaybackSessionController(() => _now);
        var pool = new StreamSwitchingService(strain: throttle);
        pool.Initialize(_fixture.Create<string>(), _fixture.Create<string>(), _fixture.Create<string>());
        var stream = _fixture.Create<StreamModel>();
        pool.AddHealthyStream(_fixture.Build<EnrichedStream>()
            .With(e => e.Stream, stream)
            .With(e => e.ResolvedM3U8Url, "https://cdn.example.test/a.m3u8")
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .Without(e => e.Health)
            .Create());
        _ = new PlaybackPoolCommandActions(session, pool, resolveFresh: null, (_, _, _) => { }, _ => { });
        session.BeginAttach("https://cdn.example.test/a.m3u8", usedCachedUrl: false);
        var generation = session.Snapshot.AttachGeneration;
        session.Handle(MediaEngineEvent.Ready(generation));

        // Act
        for (var second = 0; second <= 61; second++)
        {
            session.Handle(MediaEngineEvent.StallCheck(generation));
            _now += TimeSpan.FromSeconds(1);
        }

        var comfortable = throttle.PlaybackComfortable;
        session.Handle(MediaEngineEvent.Buffering(generation, true));
        session.Handle(MediaEngineEvent.StallCheck(generation));

        // Assert
        Assert.True(comfortable);
        Assert.False(throttle.PlaybackComfortable);
        Assert.True(throttle.PlaybackStrained);
    }

    private sealed class ClockTime(Func<DateTimeOffset> now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now();
    }
}
