namespace VardyParty.Ports;

/// <summary>
/// Public-IP geolocation for the video-info overlay. The probe itself rides the
/// VPN-aware HTTP transport, so the result reports the real exit — the WireGuard
/// exit city when the VPN is on, the ISP city when it is off.
/// </summary>
public sealed record GeoLocation(string? Ip, string Label);

public interface IGeoLocationProbe
{
    /// <summary>Most recent successful probe; null until the first one lands.</summary>
    GeoLocation? Current { get; }

    event Action? Updated;

    /// <summary>
    /// Probe when the cached value is stale (or missing); otherwise no-op.
    /// Safe to call on every overlay refresh — at most one request is in flight
    /// and successes are cached for minutes.
    /// </summary>
    Task EnsureFreshAsync(CancellationToken cancellationToken = default);
}

public sealed class NullGeoLocationProbe : IGeoLocationProbe
{
    public GeoLocation? Current => null;

    public event Action? Updated { add { } remove { } }

    public Task EnsureFreshAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
