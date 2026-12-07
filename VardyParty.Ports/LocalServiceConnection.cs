namespace VardyParty.Ports;

/// <summary>
/// Identifies this app process to the local-service. The phone and the PC
/// share an Auth0 subject, so a browser cannot be keyed by that subject.
/// One id is created when the process starts and sent on every local-service call.
/// </summary>
public sealed class LocalServiceConnection
{
    public const string HeaderName = "X-Vardy-Connection";

    /// <summary>
    /// Sent as "0" on play calls while Use VPN is off on this device, so LocalService serves
    /// them directly instead of failing closed for another device's VPN claim. Never sent
    /// while VPN is wanted (absent means "wants VPN", which is also what old clients get).
    /// </summary>
    public const string VpnHeaderName = "X-Vardy-Vpn";

    public string Id { get; } = Guid.NewGuid().ToString("N");

    /// <summary>Whether Use VPN is on for this device. Starts on (fail closed) until the VPN settings load.</summary>
    public bool WantsVpn { get; set; } = true;
}
