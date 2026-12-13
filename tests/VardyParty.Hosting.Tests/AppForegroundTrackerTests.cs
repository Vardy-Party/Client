using System.Collections.Generic;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class AppForegroundTrackerTests
{
    [Fact]
    public void ActivityStopped_WhenTheLastActivityStops_ReportsTheBackgroundOnce()
    {
        // Arrange
        var seen = new List<bool>();
        var sut = new AppForegroundTracker(seen.Add);
        sut.ActivityStarted();

        // Act
        sut.ActivityStopped(isChangingConfigurations: false);

        // Assert
        Assert.Equal([false], seen);
        Assert.False(sut.IsInForeground);
    }

    [Fact]
    public void ActivityStarted_AfterTheBackground_ReportsTheForeground()
    {
        // Arrange
        var seen = new List<bool>();
        var sut = new AppForegroundTracker(seen.Add);
        sut.ActivityStarted();
        sut.ActivityStopped(isChangingConfigurations: false);

        // Act
        sut.ActivityStarted();

        // Assert
        Assert.Equal([false, true], seen);
        Assert.True(sut.IsInForeground);
    }

    [Fact]
    public void MovingBetweenActivities_IsNotTheBackground()
    {
        // Arrange — the main page opens the video player: the player starts
        // before the page stops.
        var seen = new List<bool>();
        var sut = new AppForegroundTracker(seen.Add);
        sut.ActivityStarted();

        // Act
        sut.ActivityStarted();
        sut.ActivityStopped(isChangingConfigurations: false);

        // Assert
        Assert.Empty(seen);
        Assert.True(sut.IsInForeground);
    }

    [Fact]
    public void AConfigurationChange_IsNotTheBackground()
    {
        // Arrange — rotation stops the only instance, then starts the next.
        var seen = new List<bool>();
        var sut = new AppForegroundTracker(seen.Add);
        sut.ActivityStarted();

        // Act
        sut.ActivityStopped(isChangingConfigurations: true);
        sut.ActivityStarted();

        // Assert
        Assert.Empty(seen);
        Assert.True(sut.IsInForeground);
    }

    [Fact]
    public void TheFirstActivityStart_IsNotReportedAsAReturn()
    {
        // Arrange
        var seen = new List<bool>();
        var sut = new AppForegroundTracker(seen.Add);

        // Act
        sut.ActivityStarted();

        // Assert
        Assert.Empty(seen);
    }
}
