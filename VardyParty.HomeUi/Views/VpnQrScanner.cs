using VardyParty.Ports;

namespace VardyParty.HomeUi.Views;

/// <summary>
/// Scan a profile: permission first (asked only here, when the viewer chooses to scan),
/// then the camera. Every failure says why in plain words and never contains what was
/// scanned. The text goes on to the same validation and storage as a chosen file.
/// </summary>
public sealed class VpnQrScanner : IVpnProfileScanner
{
    public const string PermissionRefused =
        "Camera permission was refused. You can still choose a profile file.";

    public const string CameraFailed = "The camera could not be started. You can still choose a profile file.";
    public const string NotAProfile = "That QR code is not a WireGuard profile.";

    private readonly IQrCamera _camera;

    public VpnQrScanner(IQrCamera camera)
    {
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
    }

    public bool CanScan => _camera.IsAvailable;

    public async Task<VpnProfileInputResult> ScanAsync(CancellationToken cancellationToken = default)
    {
        string? text;
        try
        {
            if (!await _camera.RequestPermissionAsync(cancellationToken))
            {
                return VpnProfileInputResult.Failure(PermissionRefused);
            }

            text = await _camera.ReadCodeAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return VpnProfileInputResult.Failure(CameraFailed);
        }

        if (text is null)
        {
            return VpnProfileInputResult.Cancelled;
        }

        return text.Contains("[Interface]", StringComparison.OrdinalIgnoreCase)
            ? VpnProfileInputResult.FromText(text)
            : VpnProfileInputResult.Failure(NotAProfile);
    }
}
