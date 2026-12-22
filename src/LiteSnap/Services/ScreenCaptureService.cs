using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LiteSnap.Models;
using LiteSnap.Native;
using Microsoft.Win32;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace LiteSnap.Services;

public sealed record ScreenSnapshot(Bitmap Bitmap, Win32.RECT VirtualBounds) : IDisposable
{
    public void Dispose() => Bitmap.Dispose();
}

public static class ScreenCaptureService
{
    public static ScreenSnapshot CaptureVirtualScreen()
    {
        var bounds = Win32.GetVirtualScreenRect();
        var bmp = CapturePhysicalRect(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
        return new ScreenSnapshot(bmp, bounds);
    }

    public static Bitmap CapturePhysicalRect(int x, int y, int width, int height)
    {
        if (width <= 0) width = 1;
        if (height <= 0) height = 1;

        IntPtr hdcScreen = Win32.GetDC(IntPtr.Zero);
        IntPtr hdcMem = Win32.CreateCompatibleDC(hdcScreen);
        IntPtr hBitmap = Win32.CreateCompatibleBitmap(hdcScreen, width, height);
        IntPtr hOld = Win32.SelectObject(hdcMem, hBitmap);

        try
        {
            Win32.BitBlt(hdcMem, 0, 0, width, height, hdcScreen, x, y, Win32.SRCCOPY | Win32.CAPTUREBLT);
            using var raw = Image.FromHbitmap(hBitmap);
            var copy = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(copy))
            {
                g.DrawImageUnscaled(raw, 0, 0);
            }
            return copy;
        }
        finally
        {
            Win32.SelectObject(hdcMem, hOld);
            Win32.DeleteObject(hBitmap);
            Win32.DeleteDC(hdcMem);
            Win32.ReleaseDC(IntPtr.Zero, hdcScreen);
        }
    }

    public static BitmapSource ToBitmapSource(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bmpSource = BitmapSource.Create(
                bitmap.Width,
                bitmap.Height,
                96.0,
                96.0,
                PixelFormats.Bgra32,
                null,
                data.Scan0,
                Math.Abs(data.Stride) * bitmap.Height,
                Math.Abs(data.Stride));
            bmpSource.Freeze();
            return bmpSource;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    public static Bitmap CropBitmap(Bitmap source, int x, int y, int width, int height)
    {
        int sx = Math.Clamp(x, 0, Math.Max(0, source.Width - 1));
        int sy = Math.Clamp(y, 0, Math.Max(0, source.Height - 1));
        int sw = Math.Clamp(width, 1, source.Width - sx);
        int sh = Math.Clamp(height, 1, source.Height - sy);

        var dest = new Bitmap(sw, sh, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(dest);
        g.DrawImage(source, new Rectangle(0, 0, sw, sh), new Rectangle(sx, sy, sw, sh), GraphicsUnit.Pixel);
        return dest;
    }

    public static void CopyToClipboard(BitmapSource image)
    {
        try
        {
            var data = new System.Windows.DataObject();
            data.SetImage(image);

            // Also include PNG stream for apps that preserve alpha/crispness from PNG clipboard format
            using var pngStream = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            encoder.Save(pngStream);
            data.SetData("PNG", new MemoryStream(pngStream.ToArray()));

            System.Windows.Clipboard.SetDataObject(data, true);
        }
        catch
        {
            // Retry once if clipboard was transiently locked by another app
            Thread.Sleep(50);
            try
            {
                System.Windows.Clipboard.SetImage(image);
            }
            catch
            {
                // Ignore if still locked
            }
        }
    }

    public static bool SaveImageWithDialog(BitmapSource image, AppSettings settings, Window? owner = null)
    {
        var initialDir = settings.EnsureSaveDirectoryExists();
        var defaultFileName = $"Screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.png";

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存截图",
            InitialDirectory = initialDir,
            FileName = defaultFileName,
            Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg;*.jpeg)|*.jpg;*.jpeg|BMP 图片 (*.bmp)|*.bmp",
            DefaultExt = ".png",
            AddExtension = true,
            OverwritePrompt = true
        };

        bool? result = owner is not null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
        if (result != true || string.IsNullOrWhiteSpace(dlg.FileName))
            return false;

        SaveBitmapSourceToFile(image, dlg.FileName);

        var chosenDir = Path.GetDirectoryName(dlg.FileName);
        if (!string.IsNullOrWhiteSpace(chosenDir))
        {
            settings.LastSaveDirectory = chosenDir;
            settings.Save();
        }
        return true;
    }

    public static void SaveBitmapSourceToFile(BitmapSource image, string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        BitmapEncoder encoder = ext switch
        {
            ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 95 },
            ".bmp" => new BmpBitmapEncoder(),
            _ => new PngBitmapEncoder()
        };

        encoder.Frames.Add(BitmapFrame.Create(image));
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write);
        encoder.Save(fs);
    }
}
