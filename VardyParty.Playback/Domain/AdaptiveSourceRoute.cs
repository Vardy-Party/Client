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
/// <para>
/// Accepted window: the route is chosen once, when a create starts, and kept for that source.
/// If the VPN becomes active during the create (at most the 15 s first-attach or 8 s switch
/// budget, see <c>PlaybackPolicy.AdaptiveSourceBudget</c>), the engine of that one source keeps
/// fetching its variant and audio playlists over its own stack until the next attach. The
/// dialer that is installed while the VPN is on, including the fail-closed one, reports
/// <c>IsActive</c>, so every create that starts after that point is managed. Segments, which the
/// player's <c>DownloadRequested</c> handler fetches, are always managed. A re-check after the
/// create was weighed and not built: it would discard a source that is already playable for a
/// window of seconds, on a route flip that is itself rare.
/// </para>
/// </summary>
public static class AdaptiveSourceRoutePolicy
{
    public const string VpnActiveReason = "vpn-active";
    public const string VpnOffReason = "vpn-off";
    public const string NoVpnTransportReason = "no-vpn-transport";
    public const string VpnWantedReason = "vpn-wanted";

    /// <param name="vpnRouteActive">
    /// <c>true</c> when the VPN transport routes playback traffic; <c>false</c> when it is off or not connected;
    /// <c>null</c> when this build has no VPN transport at all.
    /// </param>
    /// <param name="vpnWanted">
    /// The viewer wants VPN. With no route up the engine's own stack would leave direct, so the managed client
    /// (which refuses such a request) carries the source.
    /// </param>
    public static AdaptiveSourceRouteDecision Choose(bool? vpnRouteActive, bool vpnWanted)
        => vpnWanted && vpnRouteActive != true
            ? new AdaptiveSourceRouteDecision(AdaptiveSourceRoute.ManagedClient, VpnWantedReason)
            : Choose(vpnRouteActive);

    public static AdaptiveSourceRouteDecision Choose(bool? vpnRouteActive)
        => vpnRouteActive switch
        {
            true => new AdaptiveSourceRouteDecision(AdaptiveSourceRoute.ManagedClient, VpnActiveReason),
            false => new AdaptiveSourceRouteDecision(AdaptiveSourceRoute.EngineStack, VpnOffReason),
            null => new AdaptiveSourceRouteDecision(AdaptiveSourceRoute.EngineStack, NoVpnTransportReason)
        };
}
