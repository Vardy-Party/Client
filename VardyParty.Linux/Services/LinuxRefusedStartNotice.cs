using System;
using System.Diagnostics;

namespace VardyParty.Linux.Services;

/// <summary>
/// The visible half of a refused second start (Client#281). The message on stderr is all a terminal user needs, but a start from
/// a desktop launcher or a double click has no terminal: nobody sees it and it looks as if nothing happened. So when stderr is not
/// a terminal and there is a desktop session, a desktop notification ("Vardy Party is already running") is shown with
/// <c>notify-send</c>. Best effort and never fatal: no <c>notify-send</c>, no desktop, or a confined snap that may not post
/// notifications all end in silence, not a crash, and the stderr message and exit code 3 stay as they were.
/// Not done: handing focus to the running window (the running instance would need to listen on a socket or D-Bus name).
/// </summary>
public static class LinuxRefusedStartNotice
{
    /// <summary>Title of the notification.</summary>
    public const string Title = "Vardy Party";

    /// <summary>The short text shown in the notification (the full explanation stays on stderr).</summary>
    public const string Text = "Vardy Party is already running. Switch to the open window, or close it first.";

    /// <summary>How long the launcher is waited for before it is left alone.</summary>
    public static readonly TimeSpan LaunchTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// True when a notification is worth showing: stderr goes nowhere a person looks (not a terminal) and a desktop session
    /// exists (X11 <c>DISPLAY</c> or <c>WAYLAND_DISPLAY</c>).
    /// </summary>
    public static bool ShouldNotify(bool errorIsTerminal, string? display, string? waylandDisplay) =>
        !errorIsTerminal
        && (!string.IsNullOrWhiteSpace(display) || !string.IsNullOrWhiteSpace(waylandDisplay));

    /// <summary>The <c>notify-send</c> call: arguments are passed as a list, never through a shell.</summary>
    public static ProcessStartInfo BuildStartInfo()
    {
        var info = new ProcessStartInfo("notify-send")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("--app-name=Vardy Party");
        info.ArgumentList.Add("--urgency=normal");
        info.ArgumentList.Add(Title);
        info.ArgumentList.Add(Text);
        return info;
    }

    /// <summary>
    /// Shows the notice when <see cref="ShouldNotify"/> says so. <paramref name="launch"/> starts the process (a seam for tests);
    /// any failure to start it is swallowed. Returns true when a launcher was started.
    /// </summary>
    public static bool TryShow(bool errorIsTerminal, string? display, string? waylandDisplay, Func<ProcessStartInfo, bool>? launch = null)
    {
        if (!ShouldNotify(errorIsTerminal, display, waylandDisplay))
        {
            return false;
        }

        try
        {
            return (launch ?? Launch)(BuildStartInfo());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static bool Launch(ProcessStartInfo info)
    {
        using var process = Process.Start(info);
        if (process is null)
        {
            return false;
        }

        if (!process.WaitForExit(LaunchTimeout))
        {
            // Left running: a stuck notification daemon must not hold up the exit.
            return true;
        }

        return process.ExitCode == 0;
    }
}
