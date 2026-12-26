namespace VardyParty.Ports;

/// <summary>
/// Scans a WireGuard profile QR code with this device's camera. Only a head with a
/// camera registers one; without it no scan button is offered.
/// </summary>
public interface IVpnProfileScanner
{
    /// <summary>Whether this device can scan at all (it has a camera and is not a television).</summary>
    bool CanScan { get; }

    Task<VpnProfileInputResult> ScanAsync(CancellationToken cancellationToken = default);
}
