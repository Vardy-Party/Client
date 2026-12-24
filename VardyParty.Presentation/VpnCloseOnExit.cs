using VardyParty.Ports;

namespace VardyParty.Presentation;

/// <summary>
/// Closes the VPN coordinator when a desktop app closes, so an exit owner releases its claim at once
/// (Client#314). No head disposes the service provider, so nothing else calls it.
/// </summary>
public static class VpnCloseOnExit
{
    /// <summary>Longest a closing window waits. Each step of the close is bounded on its own.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Disposes the coordinator on its own thread and waits for it, up to the budget. Its own thread, because the
    /// caller is usually the UI thread (a close that captured it would deadlock) and a loaded device may have no
    /// free pool thread. Safe to call again: the coordinator closes once.
    /// </summary>
    /// <returns>Whether the close finished in time.</returns>
    public static bool Run(IVpnCoordinator? coordinator, TimeSpan? budget = null, Action<Exception>? failed = null)
    {
        if (coordinator is not IDisposable closing)
        {
            return true;
        }

        var thread = new Thread(() =>
        {
            try
            {
                closing.Dispose();
            }
            catch (Exception ex)
            {
                // The app is closing: a failed release must not turn that into a crash.
                failed?.Invoke(ex);
            }
        })
        {
            IsBackground = true,
            Name = "vpn-close",
        };

        try
        {
            thread.Start();
        }
        catch (OutOfMemoryException ex)
        {
            // No thread to be had: local-service's owner-gone grace frees the claim.
            failed?.Invoke(ex);
            return false;
        }

        return thread.Join(budget ?? Budget);
    }
}
