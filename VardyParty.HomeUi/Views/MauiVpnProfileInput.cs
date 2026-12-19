using VardyParty.Ports;

namespace VardyParty.HomeUi.Views;

/// <summary>
/// The system file picker (Windows, Android phone). A picked file may be a WireGuard
/// file or a QR image of one. A head without a picker registers its own
/// <see cref="IVpnProfileInput"/> instead.
/// </summary>
public sealed class MauiVpnProfileInput : IVpnProfileInput
{
    public const string PickerUnavailable = "A file picker is not available on this device.";
    public const string NotAProfile = "That file is not a WireGuard profile or a QR code of one.";

    private readonly Func<CancellationToken, Task<Stream?>> _openPicked;

    public MauiVpnProfileInput()
        : this(OpenWithSystemPickerAsync)
    {
    }

    /// <summary>Tests (and heads with another picker) supply the stream of the chosen file, or null for cancel.</summary>
    public MauiVpnProfileInput(Func<CancellationToken, Task<Stream?>> openPicked)
    {
        _openPicked = openPicked ?? throw new ArgumentNullException(nameof(openPicked));
    }

    public async Task<VpnProfileInputResult> RequestAsync(CancellationToken cancellationToken = default)
    {
        Stream? stream;
        try
        {
            stream = await _openPicked(cancellationToken);
        }
        catch (Exception ex) when (ex is FeatureNotSupportedException or NotImplementedException or PlatformNotSupportedException)
        {
            return VpnProfileInputResult.Failure(PickerUnavailable);
        }

        if (stream is null)
        {
            return VpnProfileInputResult.Cancelled;
        }

        await using (stream)
        {
            string? conf;
            try
            {
                conf = await VpnProfileFile.ReadAsync(stream, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Not text and not a decodable image (or no image decoder here): the file is not usable.
                conf = null;
            }

            return string.IsNullOrWhiteSpace(conf)
                ? VpnProfileInputResult.Failure(NotAProfile)
                : VpnProfileInputResult.FromText(conf);
        }
    }

    private static async Task<Stream?> OpenWithSystemPickerAsync(CancellationToken cancellationToken)
    {
        var file = await FilePicker.Default.PickAsync(new PickOptions
        {
            PickerTitle = "WireGuard configuration"
        });
        return file is null ? null : await file.OpenReadAsync();
    }
}
