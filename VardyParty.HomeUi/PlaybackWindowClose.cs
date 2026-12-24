namespace VardyParty.HomeUi;

/// <summary>
/// A closing desktop window stops playback at once (Client#300). The process can outlive its window by several
/// seconds (the VPN release waits for local-service), and the player carries on playing sound until told to stop.
/// Call this before <see cref="VpnWindowClose.ReleaseVpnOnClose"/>: close handlers run in the order added.
/// </summary>
public static class PlaybackWindowClose
{
    public static void StopPlaybackOnClose(this Window window, Action stopPlayback)
    {
        // Once: a close is followed by the process ending, when the UI the player reports to is gone.
        var stopOnce = Once(() => Stop(stopPlayback));
        window.Destroying += (_, _) => stopOnce();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => stopOnce();
    }

    /// <summary>The action, run by the first call only: the window and the process both report the same close.</summary>
    public static Action Once(Action action)
    {
        var done = 0;
        return () =>
        {
            if (Interlocked.Exchange(ref done, 1) == 0)
                action();
        };
    }

    private static void Stop(Action stopPlayback)
    {
        try
        {
            stopPlayback();
        }
        catch (Exception ex)
        {
            // The app is closing: a player that cannot stop must not keep the VPN claim from being released.
            Console.WriteLine($"[Playback] stop on close failed: {ex.GetType().Name}");
        }
    }
}
