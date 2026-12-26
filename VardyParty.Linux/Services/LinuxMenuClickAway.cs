using System;
using Avalonia;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace VardyParty.Linux.Services;

/// <summary>
/// Client#387: a press outside the open player menu closes it and does nothing else. Called from the
/// window's tunnel handler, so a handled press never reaches what is underneath.
/// </summary>
public static class LinuxMenuClickAway
{
    /// <param name="menu">The menu panel. Unknown (not yet drawn) means no press counts as away.</param>
    /// <param name="menuButton">The button that opens and closes the menu: it keeps its own click.</param>
    public static bool Handle(PointerPressedEventArgs press, bool menuOpen, Visual? menu, Visual? menuButton, Action close)
    {
        if (!menuOpen || menu is null || IsOn(press.Source as Visual, menu) || IsOn(press.Source as Visual, menuButton))
        {
            return false;
        }

        press.Handled = true;
        close();
        return true;
    }

    /// <summary>The longest a platform waits for the second press of a double click.</summary>
    private const long DoubleClickMs = 500;

    /// <summary>
    /// Whether a double tap is really the tail of the click that closed the menu: the first press
    /// is handled here, but the gesture underneath still counts the second one with it.
    /// </summary>
    public static bool IsTailOfClickAway(long closedAtMs, long nowMs) =>
        closedAtMs > 0 && nowMs - closedAtMs <= DoubleClickMs;

    private static bool IsOn(Visual? pressed, Visual? control) =>
        pressed is not null && control is not null && (ReferenceEquals(pressed, control) || control.IsVisualAncestorOf(pressed));
}
