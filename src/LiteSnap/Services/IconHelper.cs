using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;

namespace LiteSnap.Services;

public static class IconHelper
{
    private static BitmapSource? _cachedWpfIcon;
    private static readonly Uri IconResourceUri = new("pack://application:,,,/Assets/LiteSnap.ico", UriKind.Absolute);

    public static BitmapSource GetAppIconSource()
    {
        if (_cachedWpfIcon is not null)
            return _cachedWpfIcon;

        try
        {
            var decoder = new IconBitmapDecoder(
                IconResourceUri,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);

            // Pick crisp 64px or largest available frame for WPF window/taskbar icons
            var best = decoder.Frames
                .OrderByDescending(f => f.PixelWidth)
                .FirstOrDefault(f => f.PixelWidth <= 64)
                ?? decoder.Frames[0];

            best.Freeze();
            _cachedWpfIcon = best;
            return _cachedWpfIcon;
        }
        catch
        {
            using var bmp = CreateFallbackBitmap(64);
            _cachedWpfIcon = ScreenCaptureService.ToBitmapSource(bmp);
            return _cachedWpfIcon;
        }
    }

    public static Icon CreateTrayIcon()
    {
        try
        {
            // Prefer extracting directly from the exe's embedded Win32 icon resource (Windows picks exact DPI tray size)
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                var associated = Icon.ExtractAssociatedIcon(exePath);
                if (associated is not null)
                    return associated;
            }
        }
        catch
        {
            // Fallback to embedded WPF resource stream below
        }

        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(IconResourceUri);
            if (streamInfo?.Stream is not null)
            {
                using var s = streamInfo.Stream;
                return new Icon(s, new Size(32, 32));
            }
        }
        catch
        {
            // Fallback to procedural icon
        }

        using var bmp = CreateFallbackBitmap(32);
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static Bitmap CreateFallbackBitmap(int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        float s = size / 32f;

        using (var bgBrush = new SolidBrush(Color.FromArgb(0x3A, 0x3F, 0x47)))
        using (var path = CreateRoundedRect(new RectangleF(2 * s, 2 * s, 28 * s, 28 * s), 7 * s))
        {
            g.FillPath(bgBrush, path);
        }

        using var pen = new Pen(Color.White, 2.6f * s)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        g.DrawLines(pen, new[] { new PointF(8 * s, 13 * s), new PointF(8 * s, 8 * s), new PointF(13 * s, 8 * s) });
        g.DrawLines(pen, new[] { new PointF(19 * s, 8 * s), new PointF(24 * s, 8 * s), new PointF(24 * s, 13 * s) });
        g.DrawLines(pen, new[] { new PointF(8 * s, 19 * s), new PointF(8 * s, 24 * s), new PointF(13 * s, 24 * s) });
        g.DrawLines(pen, new[] { new PointF(19 * s, 24 * s), new PointF(24 * s, 24 * s), new PointF(24 * s, 19 * s) });

        using var whiteBrush = new SolidBrush(Color.White);
        g.FillEllipse(whiteBrush, 13.5f * s, 13.5f * s, 5f * s, 5f * s);

        return bmp;
    }

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        float d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
