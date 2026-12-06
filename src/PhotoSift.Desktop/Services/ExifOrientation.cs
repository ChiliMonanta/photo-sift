using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace PhotoSift.Desktop.Services;

/// <summary>
/// Turns a decoded photo the way its EXIF orientation says, so previews show it as the camera meant (as File
/// Explorer and Google Drive do). Phones often store a photo sideways and only tag how to turn it.
/// </summary>
public static class ExifOrientation
{
    /// <summary>Whether the orientation turns the photo a quarter, so its width and height swap (5-8).</summary>
    public static bool SwapsSides(int orientation) => orientation is >= 5 and <= 8;

    /// <summary>
    /// The pixels of a <paramref name="width"/> × <paramref name="height"/> image (one value per pixel, row by row)
    /// turned and mirrored for <paramref name="orientation"/>; the result is height × width for 5-8.
    /// </summary>
    public static uint[] Apply(uint[] pixels, int width, int height, int orientation)
    {
        if (orientation is < 2 or > 8)
        {
            return pixels;
        }

        var (outWidth, outHeight) = SwapsSides(orientation) ? (height, width) : (width, height);
        var result = new uint[pixels.Length];
        for (var y = 0; y < outHeight; y++)
        {
            for (var x = 0; x < outWidth; x++)
            {
                var (sx, sy) = orientation switch
                {
                    2 => (width - 1 - x, y), // mirrored left to right
                    3 => (width - 1 - x, height - 1 - y), // upside down
                    4 => (x, height - 1 - y), // mirrored top to bottom
                    5 => (y, x), // mirrored along the top-left to bottom-right diagonal
                    6 => (y, height - 1 - x), // turned a quarter to the right
                    7 => (width - 1 - y, height - 1 - x), // mirrored along the other diagonal
                    _ => (width - 1 - y, x), // 8: turned a quarter to the left
                };
                result[(y * outWidth) + x] = pixels[(sy * width) + sx];
            }
        }

        return result;
    }

    /// <summary>
    /// <paramref name="bitmap"/> turned for <paramref name="orientation"/> (a new bitmap; the given one is disposed),
    /// or the same bitmap when nothing needs turning or its pixel format is not 32 bits per pixel.
    /// </summary>
    public static Bitmap Apply(Bitmap bitmap, int orientation)
    {
        if (orientation is < 2 or > 8 || bitmap.Format is not { } format || format.BitsPerPixel != 32)
        {
            return bitmap;
        }

        var size = bitmap.PixelSize;
        var pixels = new uint[size.Width * size.Height];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            bitmap.CopyPixels(new PixelRect(size), handle.AddrOfPinnedObject(), pixels.Length * 4, size.Width * 4);
        }
        finally
        {
            handle.Free();
        }

        var turned = Apply(pixels, size.Width, size.Height, orientation);
        var turnedSize = SwapsSides(orientation) ? new PixelSize(size.Height, size.Width) : size;
        handle = GCHandle.Alloc(turned, GCHandleType.Pinned);
        try
        {
            var result = new Bitmap(format, bitmap.AlphaFormat ?? AlphaFormat.Premul, handle.AddrOfPinnedObject(), turnedSize,
                bitmap.Dpi, turnedSize.Width * 4);
            bitmap.Dispose();
            return result;
        }
        finally
        {
            handle.Free();
        }
    }
}
