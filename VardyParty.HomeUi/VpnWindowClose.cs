using VardyParty.Ports;
using VardyParty.Presentation;

namespace VardyParty.HomeUi;

/// <summary>
/// The desktop heads' close: the main window going away, or the process being asked to end (logout, SIGTERM),
/// releases this device's VPN claim. Not for Android, where the process outlives its windows and
/// backgrounding already releases the claim (<see cref="IVpnCoordinator.SetForegroundAsync"/>).
/// </summary>
public static class VpnWindowClose
{
    public static void ReleaseVpnOnClose(this Window window, IVpnCoordinator? coordinator)
    {
        window.Destroying += (_, _) => Close(coordinator);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Close(coordinator);
    }

    private static void Close(IVpnCoordinator? coordinator) =>
        VpnCloseOnExit.Run(coordinator, failed: ex => Console.WriteLine($"[VPN] close failed: {ex.GetType().Name}"));
}
