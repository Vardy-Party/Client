namespace VardyParty.Hosting;

/// <summary>
/// Client#559: a tunnel start was given up because Use VPN is going off, or the app is going to the background.
/// Not a failed start: what gave it up leaves the VPN as it should be.
/// </summary>
internal sealed class TunnelStartAbandonedException : OperationCanceledException
{
    public TunnelStartAbandonedException()
        : base("The WireGuard tunnel start was given up.")
    {
    }
}
