using VardyParty.Ports;

namespace VardyParty.HomeUi.Views;

/// <summary>A chosen file's contents and, when the picker knows it, its name.</summary>
public sealed record PickedProfileFile(Stream Content, string? Name);

/// <summary>
/// The system file picker (Windows, Android phone). A picked file may be a WireGuard
/// file or a QR image of one. A head without a picker registers its own
/// <see cref="IVpnProfileInput"/> instead. Every failure says which step failed and never
/// contains profile content.
/// </summary>
public sealed class MauiVpnProfileInput : IVpnProfileInput
{
    /// <summary>A WireGuard file is a few hundred bytes; a QR image a few MB at most.</summary>
    public const int MaxFileBytes = 4 * 1024 * 1024;

    public const string PickerUnavailable = "A file picker is not available on this device.";
    public const string NotAProfile = "That file is not a WireGuard profile or a QR code of one.";
    public const string PermissionDenied = "Permission to read that file was denied.";
    public const string FileNotReadable = "That file could not be opened or read.";
    public const string TooLarge = "That file is too large to be a WireGuard profile.";

    private readonly Func<CancellationToken, Task<PickedProfileFile?>> _openPicked;

    public MauiVpnProfileInput()
        : this(OpenWithSystemPickerAsync, named: true)
    {
    }

    /// <summary>Tests (and heads with another picker) supply the stream of the chosen file, or null for cancel.</summary>
    public MauiVpnProfileInput(Func<CancellationToken, Task<Stream?>> openPicked)
    {
        ArgumentNullException.ThrowIfNull(openPicked);
        _openPicked = async cancellationToken =>
            await openPicked(cancellationToken) is { } stream ? new PickedProfileFile(stream, null) : null;
    }

    private MauiVpnProfileInput(Func<CancellationToken, Task<PickedProfileFile?>> openPicked, bool named)
    {
        _ = named;
        _openPicked = openPicked ?? throw new ArgumentNullException(nameof(openPicked));
    }

    /// <summary>A picker that also knows the chosen file's name.</summary>
    public static MauiVpnProfileInput WithFileName(Func<CancellationToken, Task<PickedProfileFile?>> openPicked) =>
        new(openPicked, named: true);

    public async Task<VpnProfileInputResult> RequestAsync(CancellationToken cancellationToken = default)
    {
        PickedProfileFile? picked;
        try
        {
            picked = await _openPicked(cancellationToken);
        }
        catch (Exception ex) when (ex is FeatureNotSupportedException or NotImplementedException or PlatformNotSupportedException)
        {
            return VpnProfileInputResult.Failure(PickerUnavailable);
        }
        catch (UnauthorizedAccessException)
        {
            return VpnProfileInputResult.Failure(PermissionDenied);
        }
        catch (IOException)
        {
            return VpnProfileInputResult.Failure(FileNotReadable);
        }

        if (picked is null)
        {
            return VpnProfileInputResult.Cancelled;
        }

        await using (picked.Content)
        {
            var result = await ReadAsync(picked.Content, cancellationToken);
            return result with { FileName = picked.Name };
        }
    }

    /// <summary>
    /// Reads a chosen file (WireGuard text, or a QR image of it) with a size bound, and maps
    /// each failure to its own content-free message. Shared by every head's chooser.
    /// </summary>
    public static async Task<VpnProfileInputResult> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        byte[] bytes;
        try
        {
            using var copy = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (copy.Length + read > MaxFileBytes)
                {
                    return VpnProfileInputResult.Failure(TooLarge);
                }

                copy.Write(buffer, 0, read);
            }

            bytes = copy.ToArray();
        }
        catch (UnauthorizedAccessException)
        {
            return VpnProfileInputResult.Failure(PermissionDenied);
        }
        catch (IOException)
        {
            return VpnProfileInputResult.Failure(FileNotReadable);
        }

        string? conf;
        try
        {
            using var memory = new MemoryStream(bytes, writable: false);
            conf = await VpnProfileFile.ReadAsync(memory, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not text and not a decodable image (or no image decoder on this head).
            conf = null;
        }

        return string.IsNullOrWhiteSpace(conf)
            ? VpnProfileInputResult.Failure(NotAProfile)
            : VpnProfileInputResult.FromText(conf);
    }

    private static async Task<PickedProfileFile?> OpenWithSystemPickerAsync(CancellationToken cancellationToken)
    {
        var file = await FilePicker.Default.PickAsync(new PickOptions
        {
            PickerTitle = "WireGuard configuration"
        });
        return file is null ? null : new PickedProfileFile(await file.OpenReadAsync(), file.FileName);
    }
}
