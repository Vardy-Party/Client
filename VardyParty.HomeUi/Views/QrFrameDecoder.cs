using ZXing;
using ZXing.Common;

namespace VardyParty.HomeUi.Views;

/// <summary>Finds a QR code in one camera frame's brightness plane, held in memory only.</summary>
public static class QrFrameDecoder
{
    /// <param name="luminance">The frame's Y plane. Its last row may stop at <paramref name="width"/>.</param>
    /// <param name="rowStride">Bytes from the start of one row to the next; at least the width.</param>
    public static string? Decode(byte[] luminance, int rowStride, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(luminance);
        if (width <= 0 || height <= 0 || rowStride < width ||
            luminance.Length < (long)rowStride * (height - 1) + width)
        {
            return null;
        }

        var packed = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            Array.Copy(luminance, y * rowStride, packed, y * width, width);
        }

        var source = new PlanarYUVLuminanceSource(packed, width, height, 0, 0, width, height, false);
        var reader = new BarcodeReaderGeneric
        {
            Options = new DecodingOptions
            {
                PossibleFormats = new List<BarcodeFormat> { BarcodeFormat.QR_CODE },
                TryHarder = true,
            },
        };
        return reader.Decode(source)?.Text;
    }
}
