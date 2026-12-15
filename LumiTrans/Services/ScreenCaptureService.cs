using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using SkiaSharp;
using WpfColor = System.Windows.Media.Color;

namespace LumiTrans.Services;

public sealed class ScreenCaptureService
{
    public Bitmap CaptureVirtualScreenBitmap(out System.Drawing.Rectangle virtualBounds)
    {
        virtualBounds = System.Windows.Forms.SystemInformation.VirtualScreen;
        var bmp = new Bitmap(virtualBounds.Width, virtualBounds.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(virtualBounds.Left, virtualBounds.Top, 0, 0, virtualBounds.Size, CopyPixelOperation.SourceCopy);
        return bmp;
    }

    public static Bitmap CropScreenBitmap(Bitmap fullScreenBmp, System.Drawing.Rectangle virtualBounds, Int32Rect physicalScreenRect)
    {
        int relX = Math.Max(0, physicalScreenRect.X - virtualBounds.Left);
        int relY = Math.Max(0, physicalScreenRect.Y - virtualBounds.Top);
        int width = Math.Min(physicalScreenRect.Width, fullScreenBmp.Width - relX);
        int height = Math.Min(physicalScreenRect.Height, fullScreenBmp.Height - relY);

        if (width <= 1 || height <= 1)
            throw new ArgumentException("Selected region is too small.");

        var cropRect = new Rectangle(relX, relY, width, height);
        return fullScreenBmp.Clone(cropRect, PixelFormat.Format32bppArgb);
    }

    public static SKBitmap ToSKBitmap(Bitmap bitmap)
    {
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        ms.Position = 0;
        return SKBitmap.Decode(ms);
    }

    public static BitmapSource ToBitmapSource(Bitmap bitmap)
    {
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        ms.Position = 0;

        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.StreamSource = ms;
        bi.EndInit();
        bi.Freeze();
        return bi;
    }

    /// <summary>
    /// Samples border pixels around a text box to estimate the underlying background color
    /// and picks a high-contrast foreground color (white or dark).
    /// </summary>
    public static (WpfColor Background, WpfColor Foreground) SampleBoxColors(SKBitmap bmp, Rect pixelRect)
    {
        int x0 = Math.Clamp((int)pixelRect.Left - 2, 0, bmp.Width - 1);
        int y0 = Math.Clamp((int)pixelRect.Top - 2, 0, bmp.Height - 1);
        int x1 = Math.Clamp((int)pixelRect.Right + 2, 0, bmp.Width - 1);
        int y1 = Math.Clamp((int)pixelRect.Bottom + 2, 0, bmp.Height - 1);

        long rSum = 0, gSum = 0, bSum = 0;
        int count = 0;

        int stepX = Math.Max(1, (x1 - x0) / 10);
        for (int x = x0; x <= x1; x += stepX)
        {
            var cTop = bmp.GetPixel(x, y0);
            var cBot = bmp.GetPixel(x, y1);
            rSum += cTop.Red + cBot.Red;
            gSum += cTop.Green + cBot.Green;
            bSum += cTop.Blue + cBot.Blue;
            count += 2;
        }

        int stepY = Math.Max(1, (y1 - y0) / 4);
        for (int y = y0; y <= y1; y += stepY)
        {
            var cLeft = bmp.GetPixel(x0, y);
            var cRight = bmp.GetPixel(x1, y);
            rSum += cLeft.Red + cRight.Red;
            gSum += cLeft.Green + cRight.Green;
            bSum += cLeft.Blue + cRight.Blue;
            count += 2;
        }

        if (count == 0)
            return (WpfColor.FromRgb(28, 28, 32), System.Windows.Media.Colors.White);

        byte r = (byte)(rSum / count);
        byte g = (byte)(gSum / count);
        byte b = (byte)(bSum / count);

        // Perceived luminance
        double lum = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
        var fg = lum > 0.55
            ? WpfColor.FromRgb(18, 18, 22)
            : WpfColor.FromRgb(248, 249, 252);

        return (WpfColor.FromRgb(r, g, b), fg);
    }
}
