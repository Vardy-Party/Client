using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using VardyParty.Presentation;
using Windows.Graphics;

namespace VardyParty.Platforms.Windows;

/// <summary>
/// Full-screen toggle for the app window that puts the window back exactly where it was.
/// Build 251: double-clicking out of full screen left the window at full-screen dimensions -
/// the old code queued one MoveAndResize right after SetPresenter(Default), which ran before
/// the presenter switch finished and was overwritten by the full-screen rectangle; the saved
/// bounds also lived in a player session, so leaving full screen any other way lost them.
/// <para>
/// One instance per AppWindow (outlives player sessions). It watches AppWindow.Changed and feeds
/// <see cref="FullScreenRestoreTracker"/>, which remembers the restored bounds and maximized
/// state and keeps asking for the restore until the window is really back. Bounds are physical
/// pixels and are fitted into the work area of the nearest display (DPI / monitor changes).
/// </para>
/// <para>
/// Apply must not re-Observe in the same frame as MoveAndResize: AppWindow still reports the
/// full-screen rectangle until the shell settles. Changed events only report facts; the tracker
/// hands the plan out once for them. Spaced timer ticks call <c>Verify</c>, which re-issues the
/// plan within the tracker's retry budget until the window is really back.
/// </para>
/// </summary>
internal sealed class WindowsFullScreenRestorer
{
    private static readonly ConditionalWeakTable<AppWindow, WindowsFullScreenRestorer> Instances = new();

    /// <summary>
    /// Backoff after each MoveAndResize while the shell still reports full-screen size; the last
    /// delay repeats. Only these ticks count against the tracker's retry budget.
    /// </summary>
    private static readonly int[] VerifyDelaysMs = [50, 150, 400, 800, 1500];

    /// <summary>Hard stop for the verify chain (covers a presenter that stays FullScreen).</summary>
    private const int MaxVerifyTicks = FullScreenRestoreTracker.MaxApplyAttempts + 8;

    private readonly AppWindow _window;
    private readonly DispatcherQueue? _queue;
    private readonly Action<string, Exception> _logIgnored;
    private readonly FullScreenRestoreTracker _tracker = new();
    private bool _applying;
    private bool _verifyArmed;
    private int _verifyStep;
    private DispatcherQueueTimer? _verifyTimer;

    private WindowsFullScreenRestorer(AppWindow window, DispatcherQueue? queue, Action<string, Exception> logIgnored)
    {
        _window = window;
        _queue = queue;
        _logIgnored = logIgnored;
        Observe();
        _window.Changed += OnChanged;
    }

    public static WindowsFullScreenRestorer For(AppWindow window, DispatcherQueue? queue, Action<string, Exception> logIgnored)
        => Instances.GetValue(window, w => new WindowsFullScreenRestorer(w, queue ?? DispatcherQueue.GetForCurrentThread(), logIgnored));

    public bool IsFullScreen => _window.Presenter?.Kind == AppWindowPresenterKind.FullScreen;

    /// <summary>Enter full screen, or leave it and restore the previous size, position and maximized state.</summary>
    public void Toggle()
    {
        // Record the state now in case a change event has not arrived yet.
        Observe();
        var leaving = IsFullScreen;
        // Default re-applies the window's own OverlappedPresenter (not a fresh one), so a
        // maximized window can go full screen directly - no Restore() first.
        _window.SetPresenter(leaving
            ? AppWindowPresenterKind.Default
            : AppWindowPresenterKind.FullScreen);

        // Leaving: do not rely only on Changed (it can lag or coalesce). Spaced verifies
        // pick up the Restored+full-screen-sized state and re-apply until bounds stick.
        if (leaving)
            ArmVerify();
    }

    private void OnChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_applying) return;
        if (args.DidPresenterChange || args.DidSizeChange || args.DidPositionChange)
            Observe();
    }

    private void Observe(bool verify = false)
    {
        try
        {
            var mode = CurrentMode();
            var bounds = CurrentBounds();
            var plan = verify
                ? _tracker.Verify(mode, bounds, WorkAreaFor)
                : _tracker.Observe(mode, bounds, WorkAreaFor);
            if (plan is null)
            {
                if (_tracker.Pending is null)
                    _verifyArmed = false;
                return;
            }

            // Never apply inside the Changed callback / presenter switch - it gets dropped.
            if (_queue is null || !_queue.TryEnqueue(DispatcherQueuePriority.Low, ApplyPending))
                ApplyPending();
        }
        catch (Exception ex)
        {
            _logIgnored("FullScreenRestore.Observe", ex);
        }
    }

    private void ApplyPending()
    {
        if (_tracker.Pending is not { } plan || IsFullScreen) return;
        _applying = true;
        try
        {
            if (_window.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized } maximized)
                maximized.Restore();
            if (plan.Bounds is { } b)
                _window.MoveAndResize(new RectInt32(b.X, b.Y, b.Width, b.Height));
            if (plan.Maximize && _window.Presenter is OverlappedPresenter overlapped)
                overlapped.Maximize();
        }
        catch (Exception ex)
        {
            _logIgnored("FullScreenRestore.Apply", ex);
        }
        finally
        {
            _applying = false;
        }

        // Do not Observe() here: size has not updated yet. Same-frame Observes all see the
        // full-screen rectangle, burn MaxApplyAttempts, and give up while the window stays
        // Restored-but-huge (draggable "maximized" look).
        ArmVerify();
    }

    private void ArmVerify()
    {
        if (_queue is null) return;
        if (_verifyArmed) return;
        _verifyArmed = true;
        _verifyStep = 0;
        ScheduleNextVerify();
    }

    private void ScheduleNextVerify()
    {
        if (_queue is null) return;

        if (_verifyStep >= MaxVerifyTicks)
        {
            _verifyArmed = false;
            return;
        }

        try
        {
            _verifyTimer ??= CreateVerifyTimer(_queue);
            _verifyTimer.Interval = TimeSpan.FromMilliseconds(VerifyDelaysMs[Math.Min(_verifyStep++, VerifyDelaysMs.Length - 1)]);
            _verifyTimer.Stop();
            _verifyTimer.Start();
        }
        catch (Exception ex)
        {
            _verifyArmed = false;
            _logIgnored("FullScreenRestore.Verify", ex);
        }
    }

    private DispatcherQueueTimer CreateVerifyTimer(DispatcherQueue queue)
    {
        var timer = queue.CreateTimer();
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            try
            {
                Observe(verify: true);
                // Pending cleared → restored, or the tracker gave up. Still FullScreen →
                // presenter lag; keep the backoff chain going.
                if (_tracker.Pending is null && !IsFullScreen)
                {
                    _verifyArmed = false;
                    return;
                }

                ScheduleNextVerify();
            }
            catch (Exception ex)
            {
                _verifyArmed = false;
                _logIgnored("FullScreenRestore.VerifyTick", ex);
            }
        };
        return timer;
    }

    private WindowPlacementMode CurrentMode() => _window.Presenter switch
    {
        { Kind: AppWindowPresenterKind.FullScreen } => WindowPlacementMode.FullScreen,
        OverlappedPresenter { State: OverlappedPresenterState.Maximized } => WindowPlacementMode.Maximized,
        OverlappedPresenter { State: OverlappedPresenterState.Minimized } => WindowPlacementMode.Minimized,
        OverlappedPresenter => WindowPlacementMode.Restored,
        _ => WindowPlacementMode.Other,
    };

    private WindowRect CurrentBounds()
    {
        var position = _window.Position;
        var size = _window.Size;
        return new WindowRect(position.X, position.Y, size.Width, size.Height);
    }

    private static WindowRect? WorkAreaFor(WindowRect bounds)
    {
        var display = DisplayArea.GetFromRect(
            new RectInt32(bounds.X, bounds.Y, Math.Max(1, bounds.Width), Math.Max(1, bounds.Height)),
            DisplayAreaFallback.Nearest);
        if (display is null) return null;
        var area = display.WorkArea;
        return new WindowRect(area.X, area.Y, area.Width, area.Height);
    }
}
