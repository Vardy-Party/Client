using VardyParty.Ports;

namespace VardyParty.Presentation;

/// <summary>How the homepage VPN chip is drawn. Exactly one of three looks.</summary>
public enum VpnIndicatorKind
{
    /// <summary>
    /// VPN is off. Traffic goes direct. Muted. Kept for the pure mapping, but
    /// the header chip is not rendered while off: it shows only while Use VPN
    /// is on, so this look never reaches the screen.
    /// </summary>
    Off,

    /// <summary>
    /// VPN is on but traffic is blocked while the tunnel or exit comes back.
    /// Reads as NOT connected. Warning colour.
    /// </summary>
    NotConnected,

    /// <summary>
    /// The coordinator reports a real tunnel or exit carrying traffic. The only
    /// look that claims the VPN works. Success colour.
    /// </summary>
    Connected,
}

/// <summary>
/// What the homepage VPN chip shows for one <see cref="VpnConnectionState"/>.
/// One pure mapping shared by every head (Android / Android TV, Windows,
/// Linux all host the same <c>HomeView</c>), so the three cannot drift.
///
/// Honesty rules:
/// - The input is the coordinator's <see cref="IVpnCoordinator.ConnectionState"/>,
///   never the "Use VPN" switch. The switch is the user's request; the state is
///   what the coordinator measured (a tunnel or exit is installed as the route
///   and, when blocked, the fail-closed dialer is not in place).
/// - Only <see cref="VpnConnectionState.Connected"/> is drawn as connected.
///   <see cref="VpnConnectionState.Reconnecting"/> (traffic blocked: exit not
///   ready, waiting for a token, tunnel restarting) and a device that never
///   adopted an exit (the coordinator keeps it <see cref="VpnConnectionState.Off"/>
///   with "VPN exit is not available.") both read as not connected.
/// - It claims no more than the coordinator measures. There is no extra
///   network probe behind "connected".
///
/// Each look also differs by glyph and wording, not colour alone, so it stays
/// legible on a TV across the room and for colour-blind viewers.
/// </summary>
public sealed record VpnIndicator(VpnIndicatorKind Kind, string Glyph, string Text)
{
    /// <summary>Drawn while <see cref="VpnConnectionState.Connected"/>.</summary>
    public static VpnIndicator Connected { get; } =
        new(VpnIndicatorKind.Connected, "✓", "VPN connected");

    /// <summary>Drawn while <see cref="VpnConnectionState.Reconnecting"/>.</summary>
    public static VpnIndicator NotConnected { get; } =
        new(VpnIndicatorKind.NotConnected, "⚠", "VPN not connected · reconnecting");

    /// <summary>Drawn while <see cref="VpnConnectionState.Off"/>.</summary>
    public static VpnIndicator Off { get; } =
        new(VpnIndicatorKind.Off, "○", "VPN off");

    /// <summary>True only for <see cref="VpnIndicatorKind.Connected"/>.</summary>
    public bool IsConnected => Kind == VpnIndicatorKind.Connected;

    /// <summary>True for <see cref="VpnIndicatorKind.NotConnected"/>.</summary>
    public bool IsNotConnected => Kind == VpnIndicatorKind.NotConnected;

    /// <summary>
    /// The indicator for a coordinator state. An undefined state is treated as
    /// not connected: never claim a connection that was not reported.
    /// </summary>
    public static VpnIndicator From(VpnConnectionState state) => state switch
    {
        VpnConnectionState.Connected => Connected,
        VpnConnectionState.Off => Off,
        _ => NotConnected,
    };
}
