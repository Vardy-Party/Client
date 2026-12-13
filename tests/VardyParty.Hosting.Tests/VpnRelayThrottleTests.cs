using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Relayed downloads share one byte budget so a scraper page cannot starve the stream the
/// exit device is playing (TV, 12 Dec 2026).
/// </summary>
public sealed class VpnRelayThrottleTests
{
    [Fact]
    public async Task ABurstWithinTheBudget_IsNotDelayed()
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z"));
        var sut = new VpnRelayThrottle(bytesPerSecond: 1000, time);

        // Act
        var wait = sut.WaitAsync(200, CancellationToken.None);

        // Assert
        await wait.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(wait.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task BytesBeyondTheBudget_WaitForTheDebtToBeRepaid()
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z"));
        var sut = new VpnRelayThrottle(bytesPerSecond: 1000, time);

        // Act
        var wait = sut.WaitAsync(1250, CancellationToken.None);
        var doneBefore = wait.IsCompleted;
        time.Advance(TimeSpan.FromSeconds(0.9));
        var doneAtNinetyPercent = wait.IsCompleted;
        time.Advance(TimeSpan.FromSeconds(0.2));
        await wait.WaitAsync(TimeSpan.FromSeconds(1));

        // Assert
        Assert.False(doneBefore);
        Assert.False(doneAtNinetyPercent);
        Assert.True(wait.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task SecondCaller_IsDelayedByTheFirstCallersDebt()
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z"));
        var sut = new VpnRelayThrottle(bytesPerSecond: 1000, time);
        _ = sut.WaitAsync(1250, CancellationToken.None);

        // Act
        var second = sut.WaitAsync(100, CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(1));
        var doneAfterFirstDebt = second.IsCompleted;
        time.Advance(TimeSpan.FromSeconds(0.2));
        await second.WaitAsync(TimeSpan.FromSeconds(1));

        // Assert
        Assert.False(doneAfterFirstDebt);
        Assert.True(second.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ACancelledWait_StopsWaiting()
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z"));
        var sut = new VpnRelayThrottle(bytesPerSecond: 1000, time);
        using var cts = new CancellationTokenSource();

        // Act
        var wait = sut.WaitAsync(5000, cts.Token);
        cts.Cancel();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }
}
