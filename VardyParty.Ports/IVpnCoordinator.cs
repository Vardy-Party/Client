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
/// Use VPN for this device. The device that supplies the Mullvad profile is
/// the exit. Other devices, including Android TV, only carry connections to
/// that exit. Turning off is per-Client: only the exit owner stops the shared
/// exit; any other device detaches itself and persists "off".
/// </summary>
public interface IVpnCoordinator
{
    bool Enabled { get; }

    /// <summary>False on Android TV, which cannot scan or drop a profile.</summary>
    bool CanSupply { get; }

    string Status { get; }

    /// <summary>
    /// <see cref="VpnConnectionState.Off"/> when VPN is off,
    /// <see cref="VpnConnectionState.Reconnecting"/> while traffic is blocked
    /// waiting for the tunnel or exit, otherwise <see cref="VpnConnectionState.Connected"/>.
    /// <see cref="Changed"/> is raised on every transition.
    /// </summary>
    VpnConnectionState ConnectionState { get; }

    event Action? Changed;

    /// <summary>The UI should ask for a Mullvad configuration.</summary>
    event Action? ProfileRequested;

    void Start();

    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default);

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

public sealed class NullVpnCoordinator : IVpnCoordinator
{
    public bool Enabled => false;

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
