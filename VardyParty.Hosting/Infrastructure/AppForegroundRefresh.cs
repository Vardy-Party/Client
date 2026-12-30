using VardyParty.Catalog;
using VardyParty.Streaming;

namespace VardyParty.Hosting;

/// <summary>
/// What a head calls when the app leaves the foreground and when it comes back. On return the games are fetched
/// and the LAN local-service is checked at once. Neither waits for the VPN (Client#454): the games API goes direct
/// while there is no verified exit, and the local-service is on the LAN.
/// </summary>
public sealed class AppForegroundRefresh(
    ILocalLanServiceAvailabilityMonitor localService,
    IEnrichedGameService games)
{
    private int _background;

    public void SetForeground(bool foreground)
    {
        var was = Interlocked.Exchange(ref _background, foreground ? 0 : 1);
        localService.SetForeground(foreground);
        if (foreground && was == 1)
        {
            games.RefreshOnReturn();
        }
    }
}
