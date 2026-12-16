using System.Runtime.InteropServices.WindowsRuntime;
using FeasibilityPoc.Core;
using Microsoft.UI.Xaml.Media.Imaging;

namespace FeasibilityPoc.Services;

/// <summary>Creates XAML-ready WriteableBitmaps directly from the BGRA8 buffer produced by PDFium.</summary>
internal static class BitmapFactory
{
    public static WriteableBitmap CreateWriteableBitmap(PooledPageBitmap rendered)
        => CreateWriteableBitmap(rendered.Buffer, rendered.ByteLength, rendered.PixelWidth, rendered.PixelHeight);

    public static WriteableBitmap CreateWriteableBitmap(byte[] pixels, int byteLength, int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        int expected = checked(width * height * 4);
        if (byteLength < expected || pixels.Length < expected)
            throw new ArgumentException("Pixel buffer is smaller than bitmap dimensions.", nameof(pixels));

        var bitmap = new WriteableBitmap(width, height);
        using Stream stream = bitmap.PixelBuffer.AsStream();
        stream.Write(pixels, 0, expected);
        bitmap.Invalidate();
        return bitmap;
    }
}
