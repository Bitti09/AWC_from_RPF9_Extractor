using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Awc.Plugin.Rage.Textures;

namespace Awc.UI.Common.Services;

/// <summary>
/// Converts decoded TTPF station logos (<see cref="DecodedLogo"/>) or cached PNG files into Avalonia
/// <see cref="Bitmap"/> instances and extracts a dominant banner accent color.
/// </summary>
public static class LogoBitmapHelper
{
    public static Bitmap? FromDecodedLogo(DecodedLogo? logo)
    {
        if (logo is null || logo.Width <= 0 || logo.Height <= 0 || logo.RgbaPixels.Length < logo.Width * logo.Height * 4)
        {
            return null;
        }

        var wb = new WriteableBitmap(
            new PixelSize(logo.Width, logo.Height),
            new Vector(96, 96),
            PixelFormat.Rgba8888,
            AlphaFormat.Unpremul);

        using var fb = wb.Lock();
        Marshal.Copy(logo.RgbaPixels, 0, fb.Address, logo.Width * logo.Height * 4);
        return wb;
    }

    public static Bitmap? LoadFromFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var fs = File.OpenRead(path);
            return new Bitmap(fs);
        }
        catch
        {
            return null;
        }
    }

    public static Color ExtractDominantColor(DecodedLogo? logo, Color fallback)
    {
        if (logo is null || logo.RgbaPixels.Length < 4)
        {
            return fallback;
        }

        return ExtractDominantFromRgba(logo.RgbaPixels, fallback);
    }

    public static Color ExtractDominantColorFromBitmap(Bitmap? bitmap, Color fallback)
    {
        if (bitmap is null || bitmap.PixelSize.Width <= 0 || bitmap.PixelSize.Height <= 0)
        {
            return fallback;
        }

        try
        {
            int w = bitmap.PixelSize.Width;
            int h = bitmap.PixelSize.Height;
            int stride = w * 4;
            var pixels = new byte[stride * h];
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                bitmap.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), pixels.Length, stride);
            }
            finally
            {
                handle.Free();
            }

            // Avalonia Bitmap CopyPixels outputs BGRA8888 on most platforms; swap B/R when sampling
            long rSum = 0, gSum = 0, bSum = 0, count = 0;
            for (int i = 0; i + 3 < pixels.Length; i += 16)
            {
                byte a = pixels[i + 3];
                if (a < 128) continue;
                byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                int max = Math.Max(r, Math.Max(g, b));
                int min = Math.Min(r, Math.Min(g, b));
                if (max - min < 22 && max < 45) continue;
                rSum += r;
                gSum += g;
                bSum += b;
                count++;
            }

            if (count == 0) return fallback;
            // Slightly darken for crisp white text contrast on the hero banner
            byte mr = (byte)(rSum / count * 0.72);
            byte mg = (byte)(gSum / count * 0.72);
            byte mb = (byte)(bSum / count * 0.72);
            return Color.FromRgb(mr, mg, mb);
        }
        catch
        {
            return fallback;
        }
    }

    private static Color ExtractDominantFromRgba(byte[] px, Color fallback)
    {
        long rSum = 0, gSum = 0, bSum = 0, count = 0;
        for (int i = 0; i + 3 < px.Length; i += 16)
        {
            byte a = px[i + 3];
            if (a < 128) continue;
            byte r = px[i], g = px[i + 1], b = px[i + 2];
            int max = Math.Max(r, Math.Max(g, b));
            int min = Math.Min(r, Math.Min(g, b));
            if (max - min < 20 && max < 40) continue;
            rSum += r;
            gSum += g;
            bSum += b;
            count++;
        }

        return count == 0
            ? fallback
            : Color.FromRgb((byte)(rSum / count), (byte)(gSum / count), (byte)(bSum / count));
    }
}
