using VardyParty.Ports;

namespace VardyParty.Streaming;

/// <summary>
/// Protocol CLI-RB-01..03 (VAR-6): "VPN made this stream playable".
/// A stream earns the badge only while Use VPN is on, only once it is healthy now, and only
/// when this device's own history says its host failed the last time it was tried with VPN
/// off. Nothing is ever probed directly to find out (CLI-RB-02): without VPN-off history
/// there is no badge.
/// </summary>
public sealed class StreamVpnRouteJudge(StreamOutcomeHistory? history, LocalServiceConnection? connection)
{
    /// <summary>The overlay line on the VPN info lines.</summary>
    public const string OverlayLine = "VPN made this stream playable";

    /// <summary>The pure rule, for every host to share.</summary>
    public static bool VpnMadePlayable(bool vpnOn, bool healthyNow, bool failedWithoutVpn) =>
        vpnOn && healthyNow && failedWithoutVpn;

    /// <summary>Judges a stream that has just been found healthy.</summary>
    public bool VpnMadePlayable(string? streamUrl) =>
        VpnMadePlayable(
            vpnOn: connection?.WantsVpn == true,
            healthyNow: true,
            failedWithoutVpn: history?.FailedWithoutVpn(streamUrl) == true);
}
