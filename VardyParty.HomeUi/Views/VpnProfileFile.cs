using SkiaSharp;
using ZXing;
using ZXing.Common;

namespace VardyParty.HomeUi.Views;

/// <summary>
/// Reads a Mullvad profile from a WireGuard file or from a QR image of that file.
/// </summary>
public static class VpnProfileFile
{
    public static async Task<string?> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
        return Read(copy.ToArray());
    }

    public static async Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return await ReadAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    private static string? Read(byte[] bytes)
    {
        var asText = System.Text.Encoding.UTF8.GetString(bytes);
        if (asText.Contains("[Interface]", StringComparison.OrdinalIgnoreCase))
        {
            return asText;
        }

        using var bitmap = SKBitmap.Decode(bytes);
        if (bitmap is null)
        {
            return null;
        }

        var rgb = new byte[bitmap.Width * bitmap.Height * 3];
        var index = 0;
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                var color = bitmap.GetPixel(x, y);
                rgb[index++] = color.Red;
                rgb[index++] = color.Green;
                rgb[index++] = color.Blue;
            }
        }

        var source = new RGBLuminanceSource(rgb, bitmap.Width, bitmap.Height, RGBLuminanceSource.BitmapFormat.RGB24);
        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions
            {
                PossibleFormats = new List<BarcodeFormat> { BarcodeFormat.QR_CODE },
                TryHarder = true
            }
        };
        return reader.Decode(source)?.Text;
    }
}
