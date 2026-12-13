using System;
using System.Linq;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class TunnelRestartBackoffTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NextDelay_GrowsThenCapsAtThirtySeconds()
    {
        // Arrange
        var sut = new TunnelRestartBackoff();

        // Act
        var delays = Enumerable.Range(0, 8).Select(_ => sut.NextDelay(Start)).ToArray();

        // Assert
        Assert.Equal(
            [1, 2, 4, 8, 16, 30, 30, 30],
            delays.Select(d => (int)d.TotalSeconds).ToArray());
    }

    [Fact]
    public void NextDelay_WhenTheProcessDiesRightAfterStarting_KeepsBackingOff()
    {
        // Arrange
        var sut = new TunnelRestartBackoff();
        _ = sut.NextDelay(Start);
        sut.MarkStarted(Start);

        // Act
        var delay = sut.NextDelay(Start.AddSeconds(2));

        // Assert — it became ready but died again at once: no reset.
        Assert.Equal(TimeSpan.FromSeconds(2), delay);
    }

    [Fact]
    public void NextDelay_AfterTheProcessStayedUp_ResetsTheStreak()
    {
        // Arrange
        var sut = new TunnelRestartBackoff();
        _ = sut.NextDelay(Start);
        _ = sut.NextDelay(Start);
        sut.MarkStarted(Start);

        // Act
        var delay = sut.NextDelay(Start + TunnelRestartBackoff.StableUptime);

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(1), delay);
    }

    [Fact]
    public void NextDelay_AfterFailedStarts_DoesNotTreatAnOldStartAsUptime()
    {
        // Arrange
        var sut = new TunnelRestartBackoff();
        _ = sut.NextDelay(Start);
        sut.MarkStarted(Start);
        _ = sut.NextDelay(Start.AddMinutes(10));

        // Act — the next attempts are failed starts, not a long-lived process.
        var second = sut.NextDelay(Start.AddMinutes(10));
        var third = sut.NextDelay(Start.AddMinutes(10));

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(2), second);
        Assert.Equal(TimeSpan.FromSeconds(4), third);
    }
}
