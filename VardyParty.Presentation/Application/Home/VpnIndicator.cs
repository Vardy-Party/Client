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
public sealed record VpnIndicator(
    VpnIndicatorKind Kind,
    string Glyph,
    string Text,
    string LongText = "",
    bool UsesRemoteExit = false)
{
    /// <summary>The longest chip label, in characters, so it never squeezes the header title (Client#216).</summary>
    public const int ChipMaxLength = 18;

    /// <summary>Drawn while <see cref="VpnConnectionState.Connected"/>.</summary>
    public static VpnIndicator Connected { get; } =
        new(VpnIndicatorKind.Connected, "✓", "VPN on", "VPN connected");

    /// <summary>Drawn while <see cref="VpnConnectionState.Reconnecting"/>.</summary>
    public static VpnIndicator NotConnected { get; } =
        new(VpnIndicatorKind.NotConnected, "⚠", "VPN waiting", "VPN not connected · reconnecting");

    /// <summary>Off because the VPN that turns itself on could not start (Client#457): a warning, on screen.</summary>
    public static VpnIndicator StartFailed { get; } =
        new(VpnIndicatorKind.NotConnected, "⚠", "VPN off", "VPN off · it could not start, trying again");

    /// <summary>Drawn while <see cref="VpnConnectionState.Off"/>.</summary>
    public static VpnIndicator Off { get; } =
        new(VpnIndicatorKind.Off, "○", "VPN off", "VPN off");

    /// <summary>
    /// The connected chip with how many other devices are using this device's exit
    /// ("VPN on · +1"; the long text says "shared with 1 other device"). Any other look, or no other
    /// device, is returned unchanged: only a connected exit can be shared.
    /// </summary>
    public VpnIndicator WithSharedClients(int otherDevices) =>
        IsConnected && otherDevices > 0
            ? this with
            {
                Text = Text + " · +" + otherDevices,
                LongText = LongText + " · shared with " + (otherDevices == 1 ? "1 other device" : otherDevices + " other devices"),
            }
            : this;

    /// <summary>
    /// The same chip marked as using another device's VPN exit (the view draws a remote-exit icon in its own
    /// column). Never for the off look: nothing is in use then.
    /// </summary>
    public VpnIndicator WithRemoteExit(bool usesRemoteExit) =>
        Kind == VpnIndicatorKind.Off || UsesRemoteExit == usesRemoteExit
            ? this
            : this with
            {
                UsesRemoteExit = usesRemoteExit,
                LongText = usesRemoteExit
                    ? LongText + RemoteExitLongText
                    : LongText.Replace(RemoteExitLongText, string.Empty, StringComparison.Ordinal),
            };

    /// <summary>
    /// Said in the long text (screen reader, tooltip) when the exit is another device: the chip itself only shows
    /// an icon, and the long text is what the chip's accessibility description is bound to.
    /// </summary>
    public const string RemoteExitLongText = " · using another device's VPN exit";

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

    /// <summary>
    /// Like <see cref="From(VpnConnectionState)"/>, with the WireGuard stage in the not-connected
    /// chip ("VPN connecting", "VPN handshake", ...; the long text keeps the stage words). Connected and
    /// off never change: connected is still only drawn for <see cref="VpnConnectionState.Connected"/>.
    /// A stage that is another device's exit sets <see cref="UsesRemoteExit"/>; its name is never shown.
    /// </summary>
    public static VpnIndicator From(VpnConnectionState state, VpnPhaseStatus phase)
    {
        var remote = !string.IsNullOrWhiteSpace(phase.ExitDevice);
        return state switch
        {
            VpnConnectionState.Connected => Connected,
            VpnConnectionState.Off => Off,
            _ => (ChipText(phase), DescribePhase(phase)) is ({ } chip, { } text)
                ? new VpnIndicator(VpnIndicatorKind.NotConnected, "⚠", chip, "VPN not connected · " + text).WithRemoteExit(remote)
                : NotConnected.WithRemoteExit(remote),
        };
    }

    /// <summary>The short chip label for a WireGuard stage; null when there is nothing more specific than waiting.</summary>
    public static string? ChipText(VpnPhaseStatus phase) => phase.Phase switch
    {
        VpnPhase.Failed => "VPN failed",
        VpnPhase.LoadingConfig => "VPN setting up",
        VpnPhase.BringingTunnelUp => "VPN connecting",
        VpnPhase.HandshakeInitiated or VpnPhase.HandshakeComplete => "VPN handshake",
        VpnPhase.VerifyingTraffic => "VPN verifying",
        _ => null,
    };

    /// <summary>
    /// Words for a WireGuard stage, for the long text (accessibility / tooltip); null when there is nothing more
    /// specific than reconnecting. Never names the exit device: that name (a WireGuard key or device label)
    /// means nothing to the viewer.
    /// </summary>
    public static string? DescribePhase(VpnPhaseStatus phase) => phase.Phase switch
    {
        VpnPhase.Failed => "failed at " + (StageText(phase.FailedAt) ?? "verifying traffic")
                           + (ShortReason(phase.Reason) is { } reason ? ": " + reason : ""),
        _ => StageText(phase.Phase),
    };

    private static string? StageText(VpnPhase phase) => phase switch
    {
        VpnPhase.LoadingConfig => "loading WireGuard config",
        VpnPhase.BringingTunnelUp => "bringing the tunnel up",
        VpnPhase.HandshakeInitiated => "handshake initiated",
        VpnPhase.HandshakeComplete => "handshake complete",
        VpnPhase.VerifyingTraffic => "verifying traffic",
        _ => null,
    };

    private const int MaxReasonLength = 60;

    private static string? ShortReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return null;
        }

        // Never name the VPN provider on screen.
        var text = System.Text.RegularExpressions.Regex.Replace(reason.Trim(), "mullvad", "VPN",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return text.Length <= MaxReasonLength ? text : text[..(MaxReasonLength - 1)].TrimEnd() + "…";
    }
}
