using VardyParty.Presentation;
using Xunit;

namespace VardyParty.Presentation.Tests;

/// <summary>
/// Jon, 13 Nov 2026 (Windows 251): "restore from full-screen on windows by double click....
/// window will full screen dimensions". Leaving full screen must put the window back where it was.
/// </summary>
public class FullScreenRestoreTrackerTests
{
    private static readonly WindowRect Normal = new(200, 150, 1280, 720);
    private static readonly WindowRect Monitor = new(0, 0, 2560, 1440);
    private static readonly WindowRect WorkArea = new(0, 0, 2560, 1392);

    private static WindowRect? Work(WindowRect _) => WorkArea;

    [Fact]
    public void Rule_LeavingFullScreen_RestoresThePreviousSizeAndPosition()
    {
        // Arrange
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, Normal, Work);
        tracker.Observe(WindowPlacementMode.FullScreen, Monitor, Work);

        // Act - the presenter is back to overlapped but still full-screen sized (the bug).
        var plan = tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);

        // Assert
        Assert.Equal(new FullScreenRestorePlan(Normal, Maximize: false), plan);
    }

    [Fact]
    public void Rule_PlanRepeats_UntilTheWindowIsReallyBack_ThenStops()
    {
        // Arrange - the first MoveAndResize lands while the presenter is still switching and is dropped.
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, Normal, Work);
        tracker.Observe(WindowPlacementMode.FullScreen, Monitor, Work);
        tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);

        // Act
        var again = tracker.Verify(WindowPlacementMode.Restored, Monitor, Work);
        var done = tracker.Observe(WindowPlacementMode.Restored, Normal with { Width = Normal.Width + 1 }, Work);

        // Assert
        Assert.NotNull(again);
        Assert.Null(done);
        Assert.Null(tracker.Pending);
    }

    [Fact]
    public void Rule_RepeatedToggles_KeepTheNormalBounds_NotTheFullScreenSize()
    {
        // Arrange
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, Normal, Work);

        for (var i = 0; i < 3; i++)
        {
            // Act
            tracker.Observe(WindowPlacementMode.FullScreen, Monitor, Work);
            var plan = tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);
            tracker.Observe(WindowPlacementMode.Restored, Normal, Work);

            // Assert
            Assert.Equal(Normal, plan?.Bounds);
            Assert.Equal(Normal, tracker.RestoredBounds);
        }
    }

    [Fact]
    public void Rule_MaximizedBeforeFullScreen_ComesBackMaximized_OverItsNormalBounds()
    {
        // Arrange
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, Normal, Work);
        tracker.Observe(WindowPlacementMode.Maximized, WorkArea, Work);
        tracker.Observe(WindowPlacementMode.FullScreen, Monitor, Work);

        // Act
        var plan = tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);
        var midway = tracker.Verify(WindowPlacementMode.Restored, Normal, Work);
        var done = tracker.Observe(WindowPlacementMode.Maximized, WorkArea, Work);

        // Assert - normal bounds first, so un-maximizing later returns to them.
        Assert.Equal(new FullScreenRestorePlan(Normal, Maximize: true), plan);
        Assert.NotNull(midway);
        Assert.Null(done);
        Assert.Equal(Normal, tracker.RestoredBounds);
    }

    [Fact]
    public void Rule_GivesUpAfterMaxAttempts_AndNeverRemembersTheFullScreenSize()
    {
        // Arrange
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, Normal, Work);
        tracker.Observe(WindowPlacementMode.FullScreen, Monitor, Work);

        // Act
        var plans = 0;
        for (var i = 0; i < FullScreenRestoreTracker.MaxApplyAttempts + 3; i++)
        {
            if (tracker.Verify(WindowPlacementMode.Restored, Monitor, Work) is not null)
                plans++;
        }

        // Assert
        Assert.Equal(FullScreenRestoreTracker.MaxApplyAttempts, plans);
        Assert.Null(tracker.Pending);
        Assert.Equal(Normal, tracker.RestoredBounds);
    }

    [Fact]
    public void Rule_NoUsableBounds_FallsBackToACentredWindowOnTheWorkArea()
    {
        // Arrange - started full screen, so there are no remembered normal bounds.
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.FullScreen, Monitor, Work);

        // Act
        var plan = tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);

        // Assert
        Assert.Equal(new FullScreenRestorePlan(new WindowRect(320, 174, 1920, 1044), Maximize: false), plan);
    }

    [Fact]
    public void Rule_NoUsableBounds_AndNoWorkArea_LeavesTheWindowAlone()
    {
        // Arrange
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.FullScreen, Monitor);

        // Act
        var plan = tracker.Observe(WindowPlacementMode.Restored, Monitor);

        // Assert
        Assert.Null(plan);
    }

    [Fact]
    public void Rule_NoUsableBounds_MaximizedBefore_ComesBackMaximizedOverACentredWindow()
    {
        // Arrange
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Maximized, WorkArea, Work);
        tracker.Observe(WindowPlacementMode.FullScreen, Monitor, Work);

        // Act
        var plan = tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);

        // Assert
        Assert.Equal(new FullScreenRestorePlan(new WindowRect(320, 174, 1920, 1044), Maximize: true), plan);
    }

    [Fact]
    public void Rule_SavedBoundsOffTheCurrentDisplay_AreFittedIntoItsWorkArea()
    {
        // Arrange - the window was on a second monitor that is gone (or the resolution dropped).
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, new WindowRect(3000, 100, 1280, 720), _ => null);
        tracker.Observe(WindowPlacementMode.FullScreen, Monitor, Work);

        // Act
        var plan = tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);

        // Assert
        Assert.Equal(new WindowRect(1280, 100, 1280, 720), plan?.Bounds);
    }

    [Fact]
    public void Bug_LaggingChangedEvents_DoNotUseUpTheRestoreAttempts()
    {
        // Arrange - the shell keeps reporting the full-screen rectangle for a burst of Changed events.
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, Normal, Work);
        tracker.Observe(WindowPlacementMode.FullScreen, Monitor, Work);
        var firstPlan = tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);
        var plansFromEvents = 0;
        for (var i = 0; i < FullScreenRestoreTracker.MaxApplyAttempts * 3; i++)
        {
            if (tracker.Observe(WindowPlacementMode.Restored, Monitor, Work) is not null)
                plansFromEvents++;
        }

        // Act - the spaced verify still gets its full budget afterwards.
        var verifyPlan = tracker.Verify(WindowPlacementMode.Restored, Monitor, Work);

        // Assert
        Assert.NotNull(firstPlan);
        Assert.Equal(0, plansFromEvents);
        Assert.Equal(firstPlan, verifyPlan);
    }

    [Fact]
    public void Bug_AfterGivingUp_TheFullScreenSizeIsNeverRememberedAsNormal()
    {
        // Arrange
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, Normal, Work);
        tracker.Observe(WindowPlacementMode.FullScreen, Monitor, Work);
        tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);
        for (var i = 0; i < FullScreenRestoreTracker.MaxApplyAttempts + 1; i++)
            tracker.Verify(WindowPlacementMode.Restored, Monitor, Work);

        // Act - more Changed events while the window is still Restored-but-huge.
        tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);
        tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);

        // Assert
        Assert.Equal(Normal, tracker.RestoredBounds);
    }

    [Fact]
    public void Rule_FullScreenSizedBoundsAtRecordTime_AreNotRemembered_EvenWithoutAWorkArea()
    {
        // Arrange - Toggle() records the window just before entering full screen; a previous
        // failed restore left it Restored at the full-screen rectangle.
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, Normal);
        tracker.Observe(WindowPlacementMode.FullScreen, Monitor);
        tracker.Observe(WindowPlacementMode.Restored, Normal);

        // Act
        tracker.Observe(WindowPlacementMode.Restored, Monitor);

        // Assert
        Assert.Equal(Normal, tracker.RestoredBounds);
    }

    [Fact]
    public void Rule_BoundsCoveringTheWholeWorkArea_AreNotRemembered()
    {
        // Arrange
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, Normal, Work);

        // Act
        tracker.Observe(WindowPlacementMode.Restored, WorkArea, Work);

        // Assert
        Assert.Equal(Normal, tracker.RestoredBounds);
    }

    [Fact]
    public void Rule_OnASecondMonitor_RestoresThereAndNotOnThePrimary()
    {
        // Arrange - second monitor to the right of the primary.
        var second = new WindowRect(2560, 0, 1920, 1080);
        var secondWork = new WindowRect(2560, 0, 1920, 1040);
        WindowRect? WorkFor(WindowRect r) => r.X >= 2560 ? secondWork : WorkArea;
        var onSecond = new WindowRect(2900, 200, 1000, 600);
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, onSecond, WorkFor);
        tracker.Observe(WindowPlacementMode.FullScreen, second, WorkFor);

        // Act
        var plan = tracker.Observe(WindowPlacementMode.Restored, second, WorkFor);

        // Assert
        Assert.Equal(onSecond, plan?.Bounds);
    }

    [Fact]
    public void Rule_OnASecondMonitor_NoRememberedBounds_CentresOnThatMonitor()
    {
        // Arrange
        var second = new WindowRect(2560, 0, 1920, 1080);
        var secondWork = new WindowRect(2560, 0, 1920, 1040);
        WindowRect? WorkFor(WindowRect r) => r.X >= 2560 ? secondWork : WorkArea;
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.FullScreen, second, WorkFor);

        // Act
        var plan = tracker.Observe(WindowPlacementMode.Restored, second, WorkFor);

        // Assert
        Assert.Equal(new WindowRect(2560 + 240, 130, 1440, 780), plan?.Bounds);
    }

    [Fact]
    public void Rule_ReEnteringFullScreenBeforeTheRestoreLands_StillComesBackMaximized()
    {
        // Arrange - maximized, full screen, out (still huge, restore pending), straight back in.
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, Normal, Work);
        tracker.Observe(WindowPlacementMode.Maximized, WorkArea, Work);
        tracker.Observe(WindowPlacementMode.FullScreen, Monitor, Work);
        tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);
        tracker.Observe(WindowPlacementMode.FullScreen, Monitor, Work);

        // Act
        var plan = tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);

        // Assert
        Assert.Equal(new FullScreenRestorePlan(Normal, Maximize: true), plan);
    }

    [Fact]
    public void Rule_RepeatedTogglesFromMaximized_AlwaysComeBackMaximized_WithTheSameNormalBounds()
    {
        // Arrange
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, Normal, Work);
        tracker.Observe(WindowPlacementMode.Maximized, WorkArea, Work);

        for (var i = 0; i < 3; i++)
        {
            // Act
            tracker.Observe(WindowPlacementMode.FullScreen, Monitor, Work);
            var plan = tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);
            tracker.Verify(WindowPlacementMode.Restored, Monitor, Work);
            tracker.Observe(WindowPlacementMode.Maximized, WorkArea, Work);

            // Assert
            Assert.Equal(new FullScreenRestorePlan(Normal, Maximize: true), plan);
            Assert.Equal(Normal, tracker.RestoredBounds);
            Assert.Null(tracker.Pending);
        }
    }

    [Fact]
    public void Rule_LaggingEvents_ThenTheWindowLands_ClearsThePlanWithoutMoreWork()
    {
        // Arrange
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, Normal, Work);
        tracker.Observe(WindowPlacementMode.FullScreen, Monitor, Work);
        tracker.Observe(WindowPlacementMode.Restored, Monitor, Work);
        tracker.Observe(WindowPlacementMode.Restored, new WindowRect(0, 0, 1280, 720), Work);

        // Act - half-applied (size right, position still the full-screen origin), then landed.
        var landed = tracker.Observe(WindowPlacementMode.Restored, Normal, Work);

        // Assert
        Assert.Null(landed);
        Assert.Null(tracker.Pending);
        Assert.Equal(Normal, tracker.RestoredBounds);
    }

    [Theory]
    [InlineData(100, 100, 800, 600, 100, 100, 800, 600)]
    [InlineData(-50, -20, 800, 600, 0, 0, 800, 600)]
    [InlineData(0, 0, 4000, 3000, 0, 0, 2560, 1392)]
    public void Fit_KeepsTheWindowInsideTheWorkArea(int x, int y, int w, int h, int ex, int ey, int ew, int eh)
    {
        // Arrange
        var window = new WindowRect(x, y, w, h);
        var expected = new WindowRect(ex, ey, ew, eh);

        // Act
        var fitted = FullScreenRestoreTracker.Fit(window, WorkArea);

        // Assert
        Assert.Equal(expected, fitted);
    }

    [Fact]
    public void Minimized_IsNeitherRememberedNorFought()
    {
        // Arrange
        var tracker = new FullScreenRestoreTracker();
        tracker.Observe(WindowPlacementMode.Restored, Normal, Work);

        // Act
        var plan = tracker.Observe(WindowPlacementMode.Minimized, new WindowRect(-32000, -32000, 160, 28), Work);

        // Assert
        Assert.Null(plan);
        Assert.Equal(Normal, tracker.RestoredBounds);
    }
}