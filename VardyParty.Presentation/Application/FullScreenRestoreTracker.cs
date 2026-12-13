namespace VardyParty.Presentation;

/// <summary>A window rectangle in screen pixels (the units AppWindow uses).</summary>
public readonly record struct WindowRect(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>Where a desktop window is: restored (normal), maximized, minimized, full screen, or another presenter.</summary>
public enum WindowPlacementMode
{
    Restored,
    Maximized,
    Minimized,
    FullScreen,
    Other,
}

/// <summary>What to do after the window left full screen: move/resize to <see cref="Bounds"/>, then maximize if asked.</summary>
public sealed record FullScreenRestorePlan(WindowRect? Bounds, bool Maximize);

/// <summary>
/// Puts a desktop window back where it was after full screen (Jon, 13 Nov 2026: "restore from
/// full-screen on windows by double click.... window will full screen dimensions").
/// <para>
/// Windows App SDK's FullScreen presenter does not remember the window's size: leaving it keeps
/// the full-screen rectangle, and a MoveAndResize issued while the presenter is still switching
/// is dropped. So this tracker watches every window change: it remembers the last restored
/// (normal) bounds and whether the window was maximized when it went full screen, and once the
/// window is out of full screen it hands out a plan until the window really is back (restored
/// at those bounds, or maximized), re-issued by spaced <see cref="Verify"/> calls at most <see cref="MaxApplyAttempts"/> times. Works for every
/// way out of full screen (double-click, Esc, transport controls) and across repeated toggles.
/// Bounds are fitted into the work area of the display nearest to them, so a window whose
/// monitor was unplugged or changed resolution comes back on screen. Units are physical
/// pixels throughout, as AppWindow reports and takes them, so DPI does not need converting.
/// </para>
/// </summary>
public sealed class FullScreenRestoreTracker
{
    /// <summary>
    /// Caps how many <see cref="Verify"/> retries we hand out. Only the adapter's spaced timer
    /// calls <see cref="Verify"/>; <see cref="Observe"/> (every AppWindow.Changed) hands the plan out
    /// once and never burns the budget. Before this split the Changed events from the presenter
    /// switch and from our own MoveAndResize used all the attempts while the shell still
    /// reported the full-screen rectangle, the tracker gave up, and the window stayed
    /// Restored at full-screen size.
    /// </summary>
    public const int MaxApplyAttempts = 8;

    private WindowRect? _restoredBounds;
    private WindowRect? _fullScreenBounds;
    private bool _maximizedBeforeFullScreen;
    private WindowPlacementMode _mode = WindowPlacementMode.Restored;
    private FullScreenRestorePlan? _pending;
    private bool _planHandedOut;
    private int _attempts;

    /// <summary>Last bounds seen while the window was restored (not maximized or full screen).</summary>
    public WindowRect? RestoredBounds => _restoredBounds;

    /// <summary>The plan still being applied after leaving full screen, if any.</summary>
    public FullScreenRestorePlan? Pending => _pending;

    /// <summary>
    /// Feed the window's state on start and on every presenter/size/position change. Returns the
    /// plan the first time it is needed after leaving full screen, otherwise null (a pending plan
    /// is only re-issued by <see cref="Verify"/>).
    /// </summary>
    /// <param name="workAreaFor">Work area of the display nearest a rectangle; null skips fitting.</param>
    public FullScreenRestorePlan? Observe(
        WindowPlacementMode mode,
        WindowRect bounds,
        Func<WindowRect, WindowRect?>? workAreaFor = null)
        => Step(mode, bounds, workAreaFor, retry: false);

    /// <summary>
    /// Like <see cref="Observe"/> but from the adapter's spaced timer: while the window is still
    /// not back, returns the plan again, at most <see cref="MaxApplyAttempts"/> times.
    /// </summary>
    public FullScreenRestorePlan? Verify(
        WindowPlacementMode mode,
        WindowRect bounds,
        Func<WindowRect, WindowRect?>? workAreaFor = null)
        => Step(mode, bounds, workAreaFor, retry: true);

    private FullScreenRestorePlan? Step(
        WindowPlacementMode mode,
        WindowRect bounds,
        Func<WindowRect, WindowRect?>? workAreaFor,
        bool retry)
    {
        var previous = _mode;
        _mode = mode;

        if (mode == WindowPlacementMode.FullScreen)
        {
            if (previous != WindowPlacementMode.FullScreen)
            {
                // Toggled back in before the last restore landed: the window is Restored only
                // because the restore is unfinished, so keep what that restore was going to do.
                _maximizedBeforeFullScreen = _pending?.Maximize ?? previous == WindowPlacementMode.Maximized;
            }
            if (!bounds.IsEmpty)
                _fullScreenBounds = bounds;
            _pending = null;
            return null;
        }

        if (previous == WindowPlacementMode.FullScreen && mode != WindowPlacementMode.Minimized)
        {
            var target = _restoredBounds is { } saved
                ? Fit(saved, workAreaFor?.Invoke(saved))
                : Centered(workAreaFor?.Invoke(bounds));
            _pending = target is null && !_maximizedBeforeFullScreen
                ? null
                : new FullScreenRestorePlan(target, _maximizedBeforeFullScreen);
            _attempts = 0;
            _planHandedOut = false;
        }

        if (_pending is { } plan)
        {
            if (IsSatisfied(plan, mode, bounds))
            {
                _pending = null;
                Remember(mode, bounds, workAreaFor);
                return null;
            }

            if (mode == WindowPlacementMode.Minimized)
                return null;

            if (!retry)
            {
                if (_planHandedOut)
                    return null;
                _planHandedOut = true;
                return plan;
            }

            if (_attempts >= MaxApplyAttempts)
            {
                // Give up rather than fight the user or the shell. Nothing is remembered from
                // the full-screen-sized rectangle (see Remember).
                _pending = null;
                return null;
            }

            _planHandedOut = true;
            _attempts++;
            return plan;
        }

        Remember(mode, bounds, workAreaFor);
        return null;
    }

    private void Remember(WindowPlacementMode mode, WindowRect bounds, Func<WindowRect, WindowRect?>? workAreaFor)
    {
        if (mode == WindowPlacementMode.Restored && !bounds.IsEmpty && !IsFullScreenSized(bounds, workAreaFor))
            _restoredBounds = bounds;
    }

    /// <summary>
    /// True for a rectangle that is the full-screen rectangle (as last seen in full screen) or
    /// covers its display's whole work area: a window that is Restored at that size is the
    /// leftover of a failed restore, not a size to go back to. Without a work area only the first
    /// test applies.
    /// </summary>
    private bool IsFullScreenSized(WindowRect bounds, Func<WindowRect, WindowRect?>? workAreaFor)
    {
        if (_fullScreenBounds is { } fullScreen && Near(bounds, fullScreen))
            return true;
        return workAreaFor?.Invoke(bounds) is { IsEmpty: false } area
            && bounds.Width >= area.Width
            && bounds.Height >= area.Height;
    }

    /// <summary>Fallback when nothing usable was remembered: three quarters of the work area, centred.</summary>
    public static WindowRect? Centered(WindowRect? workArea)
    {
        if (workArea is not { IsEmpty: false } area)
            return null;
        var width = area.Width * 3 / 4;
        var height = area.Height * 3 / 4;
        return new WindowRect(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height);
    }

    /// <summary>
    /// Fits <paramref name="bounds"/> into <paramref name="workArea"/>: no larger than it, and
    /// moved inside it. Unchanged when it already fits or there is no work area.
    /// </summary>
    public static WindowRect Fit(WindowRect bounds, WindowRect? workArea)
    {
        if (workArea is not { IsEmpty: false } area)
            return bounds;
        var width = Math.Min(bounds.Width, area.Width);
        var height = Math.Min(bounds.Height, area.Height);
        var x = Math.Clamp(bounds.X, area.X, area.X + area.Width - width);
        var y = Math.Clamp(bounds.Y, area.Y, area.Y + area.Height - height);
        return new WindowRect(x, y, width, height);
    }

    private static bool IsSatisfied(FullScreenRestorePlan plan, WindowPlacementMode mode, WindowRect bounds)
    {
        if (plan.Maximize)
            return mode == WindowPlacementMode.Maximized;
        return mode == WindowPlacementMode.Restored && (plan.Bounds is not { } target || Near(bounds, target));
    }

    /// <summary>Within 2px per edge: scaling can round a requested size by a pixel.</summary>
    private static bool Near(WindowRect a, WindowRect b)
    {
        const int tolerance = 2;
        return Math.Abs(a.X - b.X) <= tolerance
            && Math.Abs(a.Y - b.Y) <= tolerance
            && Math.Abs(a.Width - b.Width) <= tolerance
            && Math.Abs(a.Height - b.Height) <= tolerance;
    }
}