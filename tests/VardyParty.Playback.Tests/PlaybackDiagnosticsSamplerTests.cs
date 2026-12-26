using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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

public sealed class PlaybackDiagnosticsSamplerSessionTests
{
    private readonly List<string> _lines = [];
    private readonly ProcessSnapshot _now = default;
    private long _ticks;

    private PlaybackDiagnosticsSampler CreateSut(Func<bool>? isEnabled = null) =>
        new(_lines.Add, TimeSpan.FromSeconds(5), () => _now, () => "relay=3", () => _ticks, cores: 4, isEnabled: isEnabled);

    private void Advance(double seconds)
    {
        _ticks += (long)(seconds * Stopwatch.Frequency);
    }

    [Fact]
    public void A_second_ready_for_a_new_generation_closes_the_old_stream_and_starts_a_clean_one()
    {
        // Arrange
        using var sut = CreateSut();
        sut.OnEngineEvent(MediaEngineEvent.Ready(1));
        sut.OnEngineEvent(MediaEngineEvent.Metrics(1, bitrateKbps: 800));
        sut.OnEngineEvent(MediaEngineEvent.Buffering(1, true));

        // Act
        sut.OnEngineEvent(MediaEngineEvent.Ready(2));
        sut.OnEngineEvent(MediaEngineEvent.Buffering(2, true));
        Advance(1);
        sut.Sample();
        sut.OnEngineEvent(MediaEngineEvent.Ended(2));

        // Assert
        Assert.Equal(2, _lines.Count(l => l.Contains("[PlayDiag] start")));
        Assert.Equal(2, _lines.Count(l => l.Contains("[PlayDiag] stall-start")));
        var stops = _lines.Where(l => l.Contains("[PlayDiag] stop")).ToList();
        Assert.Equal(2, stops.Count);
        Assert.All(stops, l => Assert.Contains("stalls=1", l));
        Assert.Contains("bitrate=n/a", _lines.Last(l => l.Contains("[PlayDiag] sample")));
    }

    [Fact]
    public void A_repeated_ready_for_the_same_generation_keeps_the_running_session()
    {
        // Arrange
        using var sut = CreateSut();
        sut.OnEngineEvent(MediaEngineEvent.Ready(1));
        sut.OnEngineEvent(MediaEngineEvent.Buffering(1, true));

        // Act
        sut.OnEngineEvent(MediaEngineEvent.Ready(1));
        sut.OnEngineEvent(MediaEngineEvent.Ended(1));

        // Assert
        Assert.Single(_lines, l => l.Contains("[PlayDiag] start"));
        Assert.Contains("stalls=1", _lines.Last());
    }

    [Fact]
    public void Facts_from_an_old_generation_do_not_touch_the_current_stream()
    {
        // Arrange
        using var sut = CreateSut();
        sut.OnEngineEvent(MediaEngineEvent.Ready(1));
        sut.OnEngineEvent(MediaEngineEvent.Ready(2));
        var before = _lines.Count;

        // Act
        sut.OnEngineEvent(MediaEngineEvent.Buffering(1, true));
        sut.OnEngineEvent(MediaEngineEvent.Ended(1));
        sut.OnEngineEvent(MediaEngineEvent.Error(1, "old stream failed"));
        sut.Sample();

        // Assert
        Assert.Equal(before + 1, _lines.Count);
        Assert.Contains("[PlayDiag] sample", _lines.Last());
    }

    [Fact]
    public void Sample_before_ready_and_after_stop_writes_nothing()
    {
        // Arrange
        using var sut = CreateSut();

        // Act
        sut.Sample();
        sut.OnEngineEvent(MediaEngineEvent.Ready(1));
        sut.OnEngineEvent(MediaEngineEvent.UserClose());
        var afterStop = _lines.Count;
        sut.Sample();

        // Assert
        Assert.Equal(afterStop, _lines.Count);
        Assert.Equal(2, _lines.Count);
    }

    [Fact]
    public void An_error_message_that_quotes_a_tokenised_url_is_logged_without_the_token()
    {
        // Arrange
        using var sut = CreateSut();
        sut.OnEngineEvent(MediaEngineEvent.Ready(1));

        // Act
        sut.OnEngineEvent(MediaEngineEvent.Error(1, "Segment refused https://cdn.example/live/seg1.ts?token=SECRETVALUE (403)"));

        // Assert
        var line = Assert.Single(_lines, l => l.Contains("[PlayDiag] error"));
        Assert.DoesNotContain("SECRETVALUE", line);
        Assert.Contains("https://cdn.example/...", line);
    }

    [Fact]
    public void When_diagnostics_are_off_nothing_is_measured_or_written()
    {
        // Arrange
        using var sut = CreateSut(isEnabled: () => false);

        // Act
        sut.OnEngineEvent(MediaEngineEvent.Ready(1));
        sut.OnEngineEvent(MediaEngineEvent.Buffering(1, true));
        sut.Sample();
        sut.OnEngineEvent(MediaEngineEvent.Ended(1));

        // Assert
        Assert.Empty(_lines);
    }
}

public sealed class WorkActivityTrackTests
{
    [Fact]
    public async Task TrackAsync_WhenTheStartThrowsBeforeReturningATask_LeavesTheCountAtZero()
    {
        // Arrange
        var name = "test-" + Guid.NewGuid().ToString("N");

        // Act
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WorkActivity.TrackAsync<int>(name, () => throw new InvalidOperationException("start failed")));

        // Assert
        Assert.Equal("start failed", thrown.Message);
        Assert.DoesNotContain(name, WorkActivity.Snapshot());
    }

    [Fact]
    public async Task TrackAsync_WhileTheTaskRuns_CountsItAndReleasesWhenItFaults()
    {
        // Arrange
        var name = "test-" + Guid.NewGuid().ToString("N");
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var tracked = WorkActivity.TrackAsync(name, () => release.Task);
        var whileRunning = WorkActivity.Snapshot();
        release.SetException(new InvalidOperationException("resolve failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => tracked);

        // Assert
        Assert.Contains($"{name}=1", whileRunning);
        Assert.DoesNotContain(name, WorkActivity.Snapshot());
    }
}
