namespace VardyParty.Ports;

/// <summary>
/// The platform facts behind QR scanning. It shows a camera preview and hands back the
/// text of the first QR code it reads. Frames stay in memory: nothing is saved, and the
/// text (a profile holds a private key) is never logged.
/// </summary>
public interface IQrCamera
{
    bool IsAvailable { get; }

    /// <summary>Asks for the camera permission if it is not granted yet; false when refused.</summary>
    Task<bool> RequestPermissionAsync(CancellationToken cancellationToken);

    /// <summary>The text of the first QR code seen, or null when the viewer closed the camera.</summary>
    Task<string?> ReadCodeAsync(CancellationToken cancellationToken);
}
