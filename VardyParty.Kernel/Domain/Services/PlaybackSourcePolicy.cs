namespace VardyParty.Kernel;

/// <summary>
/// Which HTTP stack a player may use for media (Client#210). The managed client follows the VPN route (and its block
/// when the exit drops); a platform's own data source does not, so it is only for a device that does not want the VPN.
/// The test is the viewer's wish (<c>IVpnCoordinator.WantsVpn</c>), not whether an exit is up right now.
/// </summary>
public static class PlaybackSourcePolicy
{
    /// <summary>Media must go through the managed client: the viewer wants VPN, or DNS-over-HTTPS fallback is on.</summary>
    public static bool RequiresManagedHttp(bool wantsVpn, bool dnsOverHttpsFallbackEnabled) =>
        wantsVpn || dnsOverHttpsFallbackEnabled;

    /// <summary>A stream or probe request is refused when the viewer wants VPN and no route (or block) is installed.</summary>
    public static bool MustRefuseDirect(bool wantsVpn, bool routeInstalled) => wantsVpn && !routeInstalled;

    /// <summary>Whether a failed managed attach may fall back to the platform's own data source.</summary>
    public static bool AllowsPlatformFallback(bool wantsVpn) => !wantsVpn;
}
