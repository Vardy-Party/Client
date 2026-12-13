namespace VardyParty.Playback;

/// <summary>Which network stack carries the engine's own playlist fetches while it builds a source.</summary>
public enum AdaptiveSourceRoute
{
    /// <summary>The engine's own stack (WinRT networking). Needs cookie seeding; never used while the VPN routes playback.</summary>
    EngineStack,

    /// <summary>Every engine request is answered by the managed Media client (VPN-aware, shared cookie jar).</summary>
    ManagedClient
}

public readonly record struct AdaptiveSourceRouteDecision(AdaptiveSourceRoute Route, string Reason)
{
    public bool IsManaged => Route == AdaptiveSourceRoute.ManagedClient;
}

/// <summary>
/// The rule: while the VPN carries playback traffic, nothing for a stream may leave through
/// another stack. Master, variant and audio playlists (and segments, after the source exists)
/// all go through the managed client, exactly like Android and Linux. With the VPN off the
/// engine keeps its own stack (cookies seeded from the shared jar).
/// </summary>
public static class AdaptiveSourceRoutePolicy
{
    public const string VpnActiveReason = "vpn-active";
    public const string VpnOffReason = "vpn-off";
    public const string NoVpnTransportReason = "no-vpn-transport";

    /// <param name="vpnRouteActive">
    /// <c>true</c> when the VPN transport routes playback traffic; <c>false</c> when it is off or not connected;
    /// <c>null</c> when this build has no VPN transport at all.
    /// </param>
    public static AdaptiveSourceRouteDecision Choose(bool? vpnRouteActive)
        => vpnRouteActive switch
        {
            true => new AdaptiveSourceRouteDecision(AdaptiveSourceRoute.ManagedClient, VpnActiveReason),
            false => new AdaptiveSourceRouteDecision(AdaptiveSourceRoute.EngineStack, VpnOffReason),
            null => new AdaptiveSourceRouteDecision(AdaptiveSourceRoute.EngineStack, NoVpnTransportReason)
        };
}
