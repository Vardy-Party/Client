namespace VardyParty.Ports;

/// <summary>
/// Use VPN for every client of the local-service this device is signed in to.
/// The device that supplies the Mullvad profile is the exit. Other devices,
/// including Android TV, only carry connections to that exit.
/// </summary>
public interface IVpnCoordinator
{
    bool Enabled { get; }

    /// <summary>False on Android TV, which cannot scan or drop a profile.</summary>
    bool CanSupply { get; }

    string Status { get; }

    event Action? Changed;

    /// <summary>The UI should ask for a Mullvad configuration.</summary>
    event Action? ProfileRequested;

    void Start();

    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default);
}

public sealed class NullVpnCoordinator : IVpnCoordinator
{
    public bool Enabled => false;

    public bool CanSupply => false;

    public string Status => "";

    public event Action? Changed { add { } remove { } }

    public event Action? ProfileRequested { add { } remove { } }

    public void Start()
    {
    }

    public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
