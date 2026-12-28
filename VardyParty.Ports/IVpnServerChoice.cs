namespace VardyParty.Ports;

/// <summary>
/// Whether this device follows the account's best VPN server (Client#424) or keeps a profile the
/// viewer picked by hand. Automatic until a hand pick replaces a profile already in use.
/// </summary>
public interface IVpnServerChoice
{
    bool PickedByHand { get; }

    event Action? Changed;

    /// <summary>Starts following the recommendation. Safe to call more than once.</summary>
    void Start();

    /// <summary>
    /// Call before supplying a profile the viewer chose. Replacing a profile already in use keeps the
    /// new one until <see cref="ChooseAutomaticAsync"/>; the first profile on a device does not.
    /// </summary>
    Task NoteProfilePickedByHandAsync(string conf, CancellationToken cancellationToken = default);

    Task ChooseAutomaticAsync(CancellationToken cancellationToken = default);
}
