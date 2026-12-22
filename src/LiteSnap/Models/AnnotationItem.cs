using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WpfColor = System.Windows.Media.Color;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;
using WpfBrushes = System.Windows.Media.Brushes;

namespace LiteSnap.Models;

public enum AnnotationTool
{
    None,
    Rectangle,
    Ellipse,
    Arrow,
    Brush,
    Mosaic,
    Text
}

public abstract class AnnotationItem
{
    public WpfColor Color { get; set; } = WpfColor.FromRgb(0xFA, 0x51, 0x51);
    public double Thickness { get; set; } = 3.0;
}

public sealed class RectangleAnnotation : AnnotationItem
{
    public WpfPoint Start { get; set; }
    public WpfPoint End { get; set; }

    public Rect GetRect() => new(
        Math.Min(Start.X, End.X),
        Math.Min(Start.Y, End.Y),
        Math.Abs(End.X - Start.X),
        Math.Abs(End.Y - Start.Y));
}

public sealed class EllipseAnnotation : AnnotationItem
{
    public WpfPoint Start { get; set; }
    public WpfPoint End { get; set; }

    public Rect GetRect() => new(
        Math.Min(Start.X, End.X),
        Math.Min(Start.Y, End.Y),
        Math.Abs(End.X - Start.X),
        Math.Abs(End.Y - Start.Y));
}

public sealed class ArrowAnnotation : AnnotationItem
{
    public WpfPoint Start { get; set; }
    public WpfPoint End { get; set; }
}

public sealed class BrushAnnotation : AnnotationItem
{
    public List<WpfPoint> Points { get; } = new();
}

public sealed class MosaicAnnotation : AnnotationItem
{
    public List<WpfPoint> Points { get; } = new();
    public double BrushDiameter { get; set; } = 22.0;
    public int BlockSize { get; set; } = 12;
    public bool IsBlur { get; set; } = false;
}

public sealed class TextAnnotation : AnnotationItem
{
    public WpfPoint Position { get; set; }
    public string Text { get; set; } = string.Empty;
    public double FontSize { get; set; } = 20.0;
}

public sealed class MosaicCache : IDisposable
{
    private readonly Bitmap _sourceVirtualBitmap;
    private readonly Dictionary<(int x, int y, int w, int h, int blockSize, bool isBlur), BitmapSource> _cache = new();

    public MosaicCache(Bitmap sourceVirtualBitmap)
    {
        _sourceVirtualBitmap = sourceVirtualBitmap;
    }

    public BitmapSource GetOrCreate(Int32Rect region, int blockSize, bool isBlur)
    {
        int rx = Math.Clamp(region.X, 0, Math.Max(0, _sourceVirtualBitmap.Width - 1));
        int ry = Math.Clamp(region.Y, 0, Math.Max(0, _sourceVirtualBitmap.Height - 1));
        int rw = Math.Clamp(region.Width, 1, _sourceVirtualBitmap.Width - rx);
        int rh = Math.Clamp(region.Height, 1, _sourceVirtualBitmap.Height - ry);

        var key = (rx, ry, rw, rh, blockSize, isBlur);
        if (_cache.TryGetValue(key, out var existing))
            return existing;

        using var cropped = Services.ScreenCaptureService.CropBitmap(_sourceVirtualBitmap, rx, ry, rw, rh);
        if (isBlur)
        {
            ApplyFastBoxBlur(cropped, Math.Clamp(blockSize / 2, 3, 14));
        }
        else
        {
            ApplyPixelMosaic(cropped, Math.Clamp(blockSize, 4, 32));
        }

        var result = Services.ScreenCaptureService.ToBitmapSource(cropped);
        _cache[key] = result;
        return result;
    }

    private static unsafe void ApplyPixelMosaic(Bitmap bmp, int blockSize)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            byte* ptr = (byte*)data.Scan0;
            int stride = data.Stride;

            for (int by = 0; by < h; by += blockSize)
            {
                int yEnd = Math.Min(h, by + blockSize);
                for (int bx = 0; bx < w; bx += blockSize)
                {
                    int xEnd = Math.Min(w, bx + blockSize);
                    long sumB = 0, sumG = 0, sumR = 0;
                    int count = 0;

                    for (int y = by; y < yEnd; y++)
                    {
                        byte* row = ptr + y * stride;
                        for (int x = bx; x < xEnd; x++)
                        {
                            int i = x * 4;
                            sumB += row[i];
                            sumG += row[i + 1];
                            sumR += row[i + 2];
                            count++;
                        }
                    }

                    byte avgB = (byte)(sumB / count);
                    byte avgG = (byte)(sumG / count);
                    byte avgR = (byte)(sumR / count);

                    for (int y = by; y < yEnd; y++)
                    {
                        byte* row = ptr + y * stride;
                        for (int x = bx; x < xEnd; x++)
                        {
                            int i = x * 4;
                            row[i] = avgB;
                            row[i + 1] = avgG;
                            row[i + 2] = avgR;
                            row[i + 3] = 255;
                        }
                    }
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private static unsafe void ApplyFastBoxBlur(Bitmap bmp, int radius)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            byte* ptr = (byte*)data.Scan0;
            byte[] src = new byte[stride * h];
            byte[] tmp = new byte[stride * h];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, src, 0, src.Length);

            int window = radius * 2 + 1;

            // Two-pass separable box blur (fast smooth Gaussian-like blur)
            for (int pass = 0; pass < 2; pass++)
            {
                // Horizontal pass: src -> tmp
                for (int y = 0; y < h; y++)
                {
                    int rowOff = y * stride;
                    int sumB = 0, sumG = 0, sumR = 0;
                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        int cx = Math.Clamp(dx, 0, w - 1) * 4 + rowOff;
                        sumB += src[cx];
                        sumG += src[cx + 1];
                        sumR += src[cx + 2];
                    }

                    for (int x = 0; x < w; x++)
                    {
                        int dstIdx = rowOff + x * 4;
                        tmp[dstIdx] = (byte)(sumB / window);
                        tmp[dstIdx + 1] = (byte)(sumG / window);
                        tmp[dstIdx + 2] = (byte)(sumR / window);
                        tmp[dstIdx + 3] = 255;

                        int remX = Math.Clamp(x - radius, 0, w - 1) * 4 + rowOff;
                        int addX = Math.Clamp(x + radius + 1, 0, w - 1) * 4 + rowOff;
                        sumB += src[addX] - src[remX];
                        sumG += src[addX + 1] - src[remX + 1];
                        sumR += src[addX + 2] - src[remX + 2];
                    }
                }

                // Vertical pass: tmp -> src
                for (int x = 0; x < w; x++)
                {
                    int colOff = x * 4;
                    int sumB = 0, sumG = 0, sumR = 0;
                    for (int dy = -radius; dy <= radius; dy++)
                    {
                        int cy = Math.Clamp(dy, 0, h - 1) * stride + colOff;
                        sumB += tmp[cy];
                        sumG += tmp[cy + 1];
                        sumR += tmp[cy + 2];
                    }

                    for (int y = 0; y < h; y++)
                    {
                        int dstIdx = y * stride + colOff;
                        src[dstIdx] = (byte)(sumB / window);
                        src[dstIdx + 1] = (byte)(sumG / window);
                        src[dstIdx + 2] = (byte)(sumR / window);
                        src[dstIdx + 3] = 255;

                        int remY = Math.Clamp(y - radius, 0, h - 1) * stride + colOff;
                        int addY = Math.Clamp(y + radius + 1, 0, h - 1) * stride + colOff;
                        sumB += tmp[addY] - tmp[remY];
                        sumG += tmp[addY + 1] - tmp[remY + 1];
                        sumR += tmp[addY + 2] - tmp[remY + 2];
                    }
                }
            }

            System.Runtime.InteropServices.Marshal.Copy(src, 0, data.Scan0, src.Length);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    public void Dispose()
    {
        _cache.Clear();
    }
}

public static class AnnotationRenderer
{
    public static void DrawAll(
        DrawingContext dc,
        IEnumerable<AnnotationItem> items,
        Int32Rect selectionRect,
        MosaicCache mosaicCache)
    {
        foreach (var item in items)
        {
            DrawItem(dc, item, selectionRect, mosaicCache);
        }
    }

    public static void DrawItem(
        DrawingContext dc,
        AnnotationItem item,
        Int32Rect selectionRect,
        MosaicCache mosaicCache)
    {
        switch (item)
        {
            case RectangleAnnotation rectAnn:
            {
                var r = rectAnn.GetRect();
                if (r.Width < 1 && r.Height < 1) return;
                var pen = CreatePen(rectAnn.Color, rectAnn.Thickness);
                dc.DrawRectangle(null, pen, r);
                break;
            }
            case EllipseAnnotation ellAnn:
            {
                var r = ellAnn.GetRect();
                if (r.Width < 1 && r.Height < 1) return;
                var pen = CreatePen(ellAnn.Color, ellAnn.Thickness);
                var center = new WpfPoint(r.X + r.Width / 2.0, r.Y + r.Height / 2.0);
                dc.DrawEllipse(null, pen, center, r.Width / 2.0, r.Height / 2.0);
                break;
            }
            case ArrowAnnotation arrowAnn:
            {
                DrawWeChatArrow(dc, arrowAnn.Start, arrowAnn.End, arrowAnn.Color, arrowAnn.Thickness);
                break;
            }
            case BrushAnnotation brushAnn:
            {
                if (brushAnn.Points.Count == 0) return;
                var brush = new SolidColorBrush(brushAnn.Color);
                brush.Freeze();
                if (brushAnn.Points.Count == 1)
                {
                    dc.DrawEllipse(brush, null, brushAnn.Points[0], brushAnn.Thickness / 2.0, brushAnn.Thickness / 2.0);
                    return;
                }
                var geom = BuildPolylineGeometry(brushAnn.Points);
                var pen = CreatePen(brushAnn.Color, brushAnn.Thickness);
                dc.DrawGeometry(null, pen, geom);
                break;
            }
            case MosaicAnnotation mosaicAnn:
            {
                if (mosaicAnn.Points.Count == 0 || selectionRect.Width <= 0 || selectionRect.Height <= 0)
                    return;

                var mosaicSource = mosaicCache.GetOrCreate(selectionRect, mosaicAnn.BlockSize, mosaicAnn.IsBlur);
                Geometry clipGeom;
                if (mosaicAnn.Points.Count == 1)
                {
                    clipGeom = new EllipseGeometry(mosaicAnn.Points[0], mosaicAnn.BrushDiameter / 2.0, mosaicAnn.BrushDiameter / 2.0);
                }
                else
                {
                    var lineGeom = BuildPolylineGeometry(mosaicAnn.Points);
                    var widenPen = new WpfPen(WpfBrushes.Black, mosaicAnn.BrushDiameter)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                        LineJoin = PenLineJoin.Round
                    };
                    clipGeom = lineGeom.GetWidenedPathGeometry(widenPen);
                }

                dc.PushClip(clipGeom);
                dc.DrawImage(mosaicSource, new Rect(selectionRect.X, selectionRect.Y, selectionRect.Width, selectionRect.Height));
                dc.Pop();
                break;
            }
            case TextAnnotation textAnn:
            {
                if (string.IsNullOrEmpty(textAnn.Text)) return;
                var brush = new SolidColorBrush(textAnn.Color);
                brush.Freeze();
                var ft = new FormattedText(
                    textAnn.Text,
                    CultureInfo.CurrentUICulture,
                    System.Windows.FlowDirection.LeftToRight,
                    new Typeface(new System.Windows.Media.FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal),
                    textAnn.FontSize,
                    brush,
                    1.0);
                dc.DrawText(ft, textAnn.Position);
                break;
            }
        }
    }

    private static WpfPen CreatePen(WpfColor color, double thickness)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new WpfPen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }

    private static PathGeometry BuildPolylineGeometry(List<WpfPoint> points)
    {
        var fig = new PathFigure { StartPoint = points[0], IsClosed = false, IsFilled = false };
        var seg = new PolyLineSegment(points.Skip(1), true);
        fig.Segments.Add(seg);
        var geom = new PathGeometry();
        geom.Figures.Add(fig);
        return geom;
    }

    private static void DrawWeChatArrow(DrawingContext dc, WpfPoint start, WpfPoint end, WpfColor color, double thickness)
    {
        var vec = end - start;
        double len = vec.Length;
        if (len < 3.0) return;

        var dir = vec / len;
        var perp = new Vector(-dir.Y, dir.X);

        double headLen = Math.Clamp(thickness * 4.8 + len * 0.08, 12.0, Math.Min(36.0, len * 0.65));
        double headHalfW = headLen * 0.42;
        double tailHalfW = Math.Max(1.0, thickness * 0.28);
        double neckHalfW = Math.Max(2.2, thickness * 0.85);

        var neckCenter = end - dir * (headLen * 0.78);

        var fig = new PathFigure { StartPoint = start + perp * tailHalfW, IsClosed = true, IsFilled = true };
        fig.Segments.Add(new LineSegment(neckCenter + perp * neckHalfW, true));
        fig.Segments.Add(new LineSegment(end - dir * headLen + perp * headHalfW, true));
        fig.Segments.Add(new LineSegment(end, true));
        fig.Segments.Add(new LineSegment(end - dir * headLen - perp * headHalfW, true));
        fig.Segments.Add(new LineSegment(neckCenter - perp * neckHalfW, true));
        fig.Segments.Add(new LineSegment(start - perp * tailHalfW, true));

        var geom = new PathGeometry();
        geom.Figures.Add(fig);
        geom.Freeze();

        var brush = new SolidColorBrush(color);
        brush.Freeze();
        dc.DrawGeometry(brush, null, geom);
    }
}
