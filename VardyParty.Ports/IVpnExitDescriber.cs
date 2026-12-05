namespace VardyParty.Ports;

/// <summary>
/// The WireGuard exit this device's VPN uses, for the video-info panel:
/// the provider device name from the profile (e.g. <c>Good Eel</c>), the
/// relay it connects to and that relay's city and country. Built from the
/// loaded profile first, so the device name and relay address show without
/// any network call; the relay name and place fill in from the provider's
/// public relay list when it can be read.
/// </summary>
public sealed record VpnExitDescription(
    string? DeviceName,
    string? EndpointHost,
    string? RelayHostname = null,
    string? City = null,
    string? Country = null)
{
    /// <summary><c>Marseille, France</c>, or null when the relay list has not matched.</summary>
    public string? Place
    {
        get
        {
            var parts = new[] { City, Country }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()).ToArray();
            return parts.Length == 0 ? null : string.Join(", ", parts);
        }
    }

    /// <summary>
    /// <c>fr-mrs-wg-001 · Marseille, France</c> when the relay is known,
    /// otherwise the relay address from the profile, otherwise null.
    /// </summary>
    public string? ExitLabel
    {
        get
        {
            var relay = string.IsNullOrWhiteSpace(RelayHostname) ? EndpointHost?.Trim() : RelayHostname.Trim();
            var place = Place;
            if (string.IsNullOrWhiteSpace(relay))
            {
                return place;
            }

            return place is null ? relay : relay + " \u00b7 " + place;
        }
    }
}

public interface IVpnExitDescriber
{
    /// <summary>The current exit while Use VPN is on; null when it is off or no profile is loaded.</summary>
    VpnExitDescription? Current { get; }

    event Action? Updated;

    /// <summary>
    /// Reloads the profile identity and, when stale, the relay list. Cheap
    /// enough to call on every video-info open; at most one fetch is in flight.
    /// </summary>
    Task EnsureFreshAsync(CancellationToken cancellationToken = default);
}

public sealed class NullVpnExitDescriber : IVpnExitDescriber
{
    public VpnExitDescription? Current => null;

    public event Action? Updated { add { } remove { } }

    public Task EnsureFreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
