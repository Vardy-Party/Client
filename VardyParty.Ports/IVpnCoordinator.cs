namespace VardyParty.Ports;

/// <summary>
/// Typed VPN connection state. <see cref="IVpnCoordinator.Status"/> stays the
/// human text; this is what code and UI branch on.
/// </summary>
public enum VpnConnectionState
{
    /// <summary>VPN is off. Traffic goes direct.</summary>
    Off,

    /// <summary>VPN is on and traffic flows through a real tunnel or exit.</summary>
    Connected,

    /// <summary>
    /// VPN is on but traffic is blocked while the tunnel or exit comes back
    /// (the fail-closed dialer is installed). Only a device that already
    /// routes through the exit can be reconnecting; a device that never
    /// adopted one is direct and stays <see cref="Off"/>.
    /// </summary>
    Reconnecting,
}

/// <summary>
/// WireGuard stage the VPN has reached. Shown while it is not connected so the user can see
/// how far bringing the tunnel up got; <see cref="Failed"/> carries the stage that failed.
/// </summary>
public enum VpnPhase
{
    Off,
    LoadingConfig,
    BringingTunnelUp,
    HandshakeInitiated,
    HandshakeComplete,
    VerifyingTraffic,
    Connected,
    Failed,
}

/// <summary>
/// The current <see cref="VpnPhase"/>, and for <see cref="VpnPhase.Failed"/> where and why.
/// <see cref="ExitDevice"/> is set when the stage is another device's exit (this device
/// plays through it), so every platform can say whose WireGuard stage it is showing.
/// </summary>
public readonly record struct VpnPhaseStatus(
    VpnPhase Phase,
    VpnPhase FailedAt = VpnPhase.Off,
    string? Reason = null,
    string? ExitDevice = null);

/// <summary>
/// Wire names for <see cref="VpnPhase"/> shared by Android, Windows and LocalService
/// (<c>POST /vpn/stage</c>, <c>GET /vpn</c> <c>exitStage</c>). Keep in step with
/// LocalService's VpnExitStage.
/// </summary>
public static class VpnStageWire
{
    public static string ToWire(VpnPhase phase) => phase switch
    {
        VpnPhase.LoadingConfig => "config",
        VpnPhase.BringingTunnelUp => "tunnel-up",
        VpnPhase.HandshakeInitiated => "handshake-initiated",
        VpnPhase.HandshakeComplete => "handshake-complete",
        VpnPhase.VerifyingTraffic => "verifying-traffic",
        VpnPhase.Connected => "connected",
        VpnPhase.Failed => "failed",
        _ => "off",
    };

    public static VpnPhase? Parse(string? wire) => wire?.Trim().ToLowerInvariant() switch
    {
        "off" => VpnPhase.Off,
        "config" => VpnPhase.LoadingConfig,
        "tunnel-up" => VpnPhase.BringingTunnelUp,
        "handshake-initiated" => VpnPhase.HandshakeInitiated,
        "handshake-complete" => VpnPhase.HandshakeComplete,
        "verifying-traffic" => VpnPhase.VerifyingTraffic,
        "connected" => VpnPhase.Connected,
        "failed" => VpnPhase.Failed,
        _ => null,
    };
}

/// <summary>
/// Use VPN for this device. The device that supplies the Mullvad profile is
/// the exit. Other devices, including Android TV, only carry connections to
/// that exit. Turning off is per-Client: only the exit owner stops the shared
/// exit; any other device detaches itself and persists "off".
/// </summary>
public interface IVpnCoordinator
{
    bool Enabled { get; }

    /// <summary>
    /// The viewer's choice: Use VPN is on for this device, whether or not an exit is up yet. This is
    /// the same fact that decides whether play calls go out without the "VPN off" header, so the switch
    /// and the chip read it instead of <see cref="Enabled"/> (a device that wants VPN but has no exit is
    /// blocked, and must look blocked, not off).
    /// </summary>
    bool WantsVpn => Enabled;

    /// <summary>
    /// This device routes through another device's exit (it adopted one). False when this device is the exit,
    /// and while nothing is adopted. The home chip marks it with a remote-exit icon.
    /// </summary>
    bool UsesRemoteExit => false;

    /// <summary>
    /// The profile the exit in use runs, when another device runs it (Client#391): this device's own saved
    /// profile must not name it. Null when this device runs its own tunnel, or uses no exit.
    /// </summary>
    VpnProfileInUse? RemoteProfileInUse => null;

    /// <summary>
    /// The profile this device's own tunnel is started on (Client#550). It can differ from the saved one: a
    /// server not yet proven is running but not saved. Null when this device runs no tunnel. Holds the
    /// private key: never log it.
    /// </summary>
    string? RunningProfile => null;

    /// <summary>
    /// How many other devices are relaying through this device's VPN exit right now. Zero when
    /// this device is not the exit. Raised with <see cref="Changed"/>.
    /// </summary>
    int ExitClientCount { get; }

    /// <summary>
    /// False while nothing answers from local-service. Written by the exit owner's polls and probes only; adopting devices and devices with VPN off leave it true. Playing a resolved row and this device's own tunnel do not
    /// need it, so this never changes <see cref="ConnectionState"/>; it only limits resolving new rows and sharing the exit.
    /// </summary>
    bool LocalServiceReachable => true;

    /// <summary>
    /// The VPN that turns itself on could not start, so this device is off it until a retry works
    /// (Client#457). Raised with <see cref="Changed"/>.
    /// </summary>
    bool StartFailed => false;

    /// <summary>False on Android TV, which cannot scan or drop a profile.</summary>
    bool CanSupply { get; }

    string Status { get; }

    /// <summary>
    /// Why the local service would not take this device's VPN profile, worded for the viewer, or null. A search it
    /// refuses then says this instead of asking for a profile that was already chosen.
    /// </summary>
    string? ProfileRefusalText => null;

    /// <summary>
    /// <see cref="VpnConnectionState.Off"/> when VPN is off,
    /// <see cref="VpnConnectionState.Reconnecting"/> while traffic is blocked
    /// waiting for the tunnel or exit, otherwise <see cref="VpnConnectionState.Connected"/>.
    /// <see cref="Changed"/> is raised on every transition.
    /// </summary>
    VpnConnectionState ConnectionState { get; }

    /// <summary>The WireGuard stage behind <see cref="ConnectionState"/>; raised with <see cref="Changed"/>.</summary>
    VpnPhaseStatus PhaseStatus => ConnectionState switch
    {
        VpnConnectionState.Connected => new(VpnPhase.Connected),
        VpnConnectionState.Off => new(VpnPhase.Off),
        _ => new(VpnPhase.VerifyingTraffic),
    };

    event Action? Changed;

    /// <summary>The UI should ask for a Mullvad configuration.</summary>
    event Action? ProfileRequested;

    void Start();

    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default);

    /// <summary>
    /// The viewer removed this profile: stop holding it in memory, so turning the VPN on
    /// again does not bring it back.
    /// </summary>
    Task ForgetProfileAsync(string conf, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// Runs hop diagnostics now and writes the result onto <see cref="Status"/>.
    /// Also used when a tunnel CONNECT fails so a later HTTP retry cannot hide
    /// the VPN failure.
    /// </summary>
    Task RunDiagnosticsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The app came to the foreground or went to the background (Android: no
    /// activity started). In the background this is a lifecycle pause: the
    /// exit claim is released, this device's own tunnel process is stopped,
    /// and Use VPN stays on (never a user switch-off). Back in front, if Use
    /// VPN is on, the tunnel restarts and this device re-attaches only if the
    /// exit is free. Heads that are always in front ignore it.
    /// </summary>
    Task SetForegroundAsync(bool foreground, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>What the service reports about another device's profile: its name and relay address.</summary>
public sealed record VpnProfileInUse(string? DeviceName, string? Endpoint = null, string? EndpointHost = null);

public sealed class NullVpnCoordinator : IVpnCoordinator
{
    public bool Enabled => false;

    public int ExitClientCount => 0;

    public bool CanSupply => false;

    public string Status => "";

    public VpnConnectionState ConnectionState => VpnConnectionState.Off;

    public event Action? Changed { add { } remove { } }

    public event Action? ProfileRequested { add { } remove { } }

    public void Start()
    {
    }

    public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task RunDiagnosticsAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
