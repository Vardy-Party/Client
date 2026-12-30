namespace VardyParty.Ports;

/// <summary>
/// Whether this device follows the best VPN server (Client#424) or keeps a profile the
/// viewer picked by hand. Automatic until a hand pick replaces a profile already in use.
/// </summary>
public interface IVpnServerChoice
{
    bool PickedByHand { get; }

    /// <summary>
    /// The recommended server that is not in use yet and why (Client#457), worded for the viewer;
    /// null when nothing is held back. Raised with <see cref="Changed"/>.
    /// </summary>
    string? Waiting => null;

    event Action? Changed;

    /// <summary>Starts following the recommendation. Safe to call more than once.</summary>
    void Start();

    /// <summary>
    /// Supplies a profile the viewer chose, through <paramref name="apply"/>. Replacing a profile
    /// already in use keeps the new one until <see cref="ChooseAutomaticAsync"/>, but only once it
    /// has been applied; the first profile on a device does not.
    /// </summary>
    Task SupplyHandPickedAsync(string conf, Func<Task> apply, CancellationToken cancellationToken = default);

    Task ChooseAutomaticAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The presence socket announced a best server of this version (Client#455): ask for it now
    /// rather than at the next poll. When the tunnel may move does not change.
    /// </summary>
    void Announced(long version) { }
}
