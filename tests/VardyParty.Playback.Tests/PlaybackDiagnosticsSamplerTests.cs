using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using System.Diagnostics;
using VardyParty.Kernel;

namespace VardyParty.Playback.Tests;

public sealed class PlaybackDiagnosticsSamplerTests
{
    private readonly List<string> _lines = [];
    private ProcessSnapshot _now;
    private long _ticks;

    private PlaybackDiagnosticsSampler CreateSut() =>
        new(_lines.Add, TimeSpan.FromSeconds(5), () => _now, () => "relay=3", () => _ticks, cores: 4);

    private void Advance(double seconds, ProcessSnapshot snapshot)
    {
        _ticks += (long)(seconds * Stopwatch.Frequency);
        _now = snapshot;
    }

    [Fact]
    public void Sample_reports_cpu_alloc_and_gc_as_rates_over_the_interval()
    {
        // Arrange
        using var sut = CreateSut();
        sut.OnEngineEvent(MediaEngineEvent.Ready(1));

        // Act
        Advance(5, new ProcessSnapshot(TimeSpan.FromSeconds(10), 100L * 1048576, TimeSpan.FromMilliseconds(40), 3, 1, 0, 50L * 1048576, 400L * 1048576, 12, 2));
        sut.Sample();

        // Assert
        var line = _lines.Last();
        Assert.Contains("[PlayDiag] sample", line);
        Assert.Contains("cpu=200%/400%", line);
        Assert.Contains("alloc=20.0MB/s", line);
        Assert.Contains("gc=3/1/0", line);
        Assert.Contains("gcpause=40ms", line);
        Assert.Contains("work=relay=3", line);
    }

    [Fact]
    public void Sample_reports_how_late_the_tick_ran()
    {
        // Arrange
        using var sut = CreateSut();
        sut.OnEngineEvent(MediaEngineEvent.Ready(1));

        // Act
        Advance(5.75, default);
        sut.Sample();

        // Assert
        Assert.Contains("late=750ms", _lines.Last());
    }

    [Fact]
    public void Buffering_writes_a_stall_start_and_a_stall_end_with_the_time_held()
    {
        // Arrange
        using var sut = CreateSut();
        sut.OnEngineEvent(MediaEngineEvent.Ready(1));

        // Act
        Advance(1, default);
        sut.OnEngineEvent(MediaEngineEvent.Buffering(1, true));
        Advance(2, default);
        sut.OnEngineEvent(MediaEngineEvent.Buffering(1, false));
        sut.OnEngineEvent(MediaEngineEvent.Ended(1));

        // Assert
        Assert.Contains(_lines, l => l.Contains("stall-start"));
        Assert.Contains(_lines, l => l.Contains("stall-end held=2000ms"));
        Assert.Contains("stalls=1", _lines.Last());
    }

    [Fact]
    public void Events_before_ready_and_after_stop_write_nothing()
    {
        // Arrange
        using var sut = CreateSut();

        // Act
        sut.OnEngineEvent(MediaEngineEvent.Buffering(1, true));
        sut.OnEngineEvent(MediaEngineEvent.Ended(1));

        // Assert
        Assert.Empty(_lines);
    }

    [Fact]
    public void Bitrate_from_metrics_appears_in_the_next_line()
    {
        // Arrange
        using var sut = CreateSut();
        sut.OnEngineEvent(MediaEngineEvent.Ready(1));
        sut.OnEngineEvent(MediaEngineEvent.Metrics(1, bitrateKbps: 800));

        // Act
        Advance(5, default);
        sut.Sample();

        // Assert
        Assert.Contains("bitrate=800kbps", _lines.Last());
    }
}

public sealed class WorkActivityTests
{
    [Fact]
    public void Snapshot_counts_active_work_and_drops_finished_work()
    {
        // Arrange
        var name = "test-" + Guid.NewGuid().ToString("N");

        // Act
        var first = WorkActivity.Begin(name);
        var second = WorkActivity.Begin(name);
        var whileRunning = WorkActivity.Snapshot();
        first.Dispose();
        first.Dispose();
        var afterOne = WorkActivity.Snapshot();
        second.Dispose();
        var afterAll = WorkActivity.Snapshot();

        // Assert
        Assert.Contains($"{name}=2", whileRunning);
        Assert.Contains($"{name}=1", afterOne);
        Assert.DoesNotContain(name, afterAll);
    }
}
