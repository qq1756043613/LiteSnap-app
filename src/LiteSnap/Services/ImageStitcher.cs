using System.Drawing;
using System.Drawing.Imaging;

namespace LiteSnap.Services;

public enum StitchStatus
{
    Initialized,
    NoChange,
    Stitched,
    ScrolledUpIgnored,
    MovedTooFast
}

public sealed record StitchResult(StitchStatus Status, int DeltaY, int TotalHeight);

/// <summary>
/// High-speed vertical image stitcher designed for manual mouse-wheel scrolling capture.
/// Handles static scrollbars on the right edge, sticky headers/footers, and fast row-signature matching.
/// </summary>
public sealed class ImageStitcher : IDisposable
{
    private const int MaxTotalHeight = 28000;

    private readonly List<Bitmap> _segments = new();
    private Bitmap? _lastFrame;
    private int _width;
    private int _frameHeight;
    private int _totalHeight;
    private int _staticTopRows;
    private int _staticBottomRows;
    private int _stableBandSamples;

    public int Width => _width;
    public int TotalHeight => _totalHeight;
    public int SegmentCount => _segments.Count;

    public void Reset()
    {
        foreach (var seg in _segments) seg.Dispose();
        _segments.Clear();
        _lastFrame?.Dispose();
        _lastFrame = null;
        _width = 0;
        _frameHeight = 0;
        _totalHeight = 0;
        _staticTopRows = 0;
        _staticBottomRows = 0;
        _stableBandSamples = 0;
    }

    public StitchResult AddFrame(Bitmap frame)
    {
        if (_lastFrame is null)
        {
            _width = frame.Width;
            _frameHeight = frame.Height;
            var first = CloneBitmap(frame);
            _segments.Add(first);
            _lastFrame = CloneBitmap(frame);
            _totalHeight = frame.Height;
            return new StitchResult(StitchStatus.Initialized, 0, _totalHeight);
        }

        if (frame.Width != _width || frame.Height != _frameHeight)
            return new StitchResult(StitchStatus.NoChange, 0, _totalHeight);

        if (_totalHeight >= MaxTotalHeight)
            return new StitchResult(StitchStatus.NoChange, 0, _totalHeight);

        // 1. Check if frame is virtually identical to last frame (fast early exit)
        var (diffRatio, topStatic, bottomStatic) = AnalyzeFrameDifference(_lastFrame, frame);
        if (diffRatio < 0.004)
            return new StitchResult(StitchStatus.NoChange, 0, _totalHeight);

        // Track sticky top/bottom bars conservatively (never exceed 22% of frame height)
        int maxSticky = Math.Min(120, _frameHeight / 5);
        int clampedTop = Math.Min(topStatic, maxSticky);
        int clampedBottom = Math.Min(bottomStatic, maxSticky);
        if (_stableBandSamples < 3)
        {
            _staticTopRows = _stableBandSamples == 0 ? clampedTop : Math.Min(_staticTopRows, clampedTop);
            _staticBottomRows = _stableBandSamples == 0 ? clampedBottom : Math.Min(_staticBottomRows, clampedBottom);
            _stableBandSamples++;
        }
        else
        {
            _staticTopRows = Math.Min(_staticTopRows, clampedTop);
            _staticBottomRows = Math.Min(_staticBottomRows, clampedBottom);
        }

        // 2. Find optimal vertical shift between _lastFrame and new frame
        int activeTop = _staticTopRows;
        int activeBottom = _frameHeight - _staticBottomRows;
        int activeHeight = activeBottom - activeTop;
        if (activeHeight < 40)
        {
            activeTop = 0;
            activeBottom = _frameHeight;
            activeHeight = _frameHeight;
        }

        var (bestShift, bestError) = FindBestVerticalShift(_lastFrame, frame, activeTop, activeBottom);

        if (bestShift == 0)
            return new StitchResult(StitchStatus.NoChange, 0, _totalHeight);

        if (bestShift < 0)
            return new StitchResult(StitchStatus.ScrolledUpIgnored, bestShift, _totalHeight);

        // Confidence threshold (average per-channel absolute diff out of 255)
        if (bestError > 10.0)
            return new StitchResult(StitchStatus.MovedTooFast, 0, _totalHeight);

        // 3. Append the newly revealed bottom band cleanly
        // If there is a static bottom bar, we replace the static bottom rows of the previous segment
        // or append from (activeBottom - bestShift) to _frameHeight.
        int appendStart = activeBottom - bestShift;
        int appendHeight = bestShift;

        if (_staticBottomRows > 0 && _segments.Count > 0)
        {
            // Trim previous static footer from last segment before appending new content + footer
            TrimLastSegmentBottom(_staticBottomRows);
            appendHeight = _frameHeight - appendStart;
        }

        if (appendStart < 0)
        {
            appendHeight += appendStart;
            appendStart = 0;
        }
        if (appendHeight <= 0)
            return new StitchResult(StitchStatus.NoChange, 0, _totalHeight);

        if (_totalHeight + appendHeight > MaxTotalHeight)
            appendHeight = MaxTotalHeight - _totalHeight;

        var strip = ScreenCaptureService.CropBitmap(frame, 0, appendStart, _width, appendHeight);
        _segments.Add(strip);
        _totalHeight += appendHeight;

        _lastFrame.Dispose();
        _lastFrame = CloneBitmap(frame);

        return new StitchResult(StitchStatus.Stitched, bestShift, _totalHeight);
    }

    private void TrimLastSegmentBottom(int rowsToTrim)
    {
        if (rowsToTrim <= 0 || _segments.Count == 0) return;

        int remaining = rowsToTrim;
        while (remaining > 0 && _segments.Count > 0)
        {
            var last = _segments[^1];
            if (last.Height <= remaining)
            {
                remaining -= last.Height;
                _totalHeight -= last.Height;
                last.Dispose();
                _segments.RemoveAt(_segments.Count - 1);
            }
            else
            {
                int newH = last.Height - remaining;
                var trimmed = ScreenCaptureService.CropBitmap(last, 0, 0, last.Width, newH);
                last.Dispose();
                _segments[^1] = trimmed;
                _totalHeight -= remaining;
                remaining = 0;
            }
        }
    }

    public Bitmap? BuildCompositeBitmap()
    {
        if (_segments.Count == 0 || _width <= 0 || _totalHeight <= 0)
            return null;

        var result = new Bitmap(_width, _totalHeight, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(result);
        int y = 0;
        foreach (var seg in _segments)
        {
            g.DrawImageUnscaled(seg, 0, y);
            y += seg.Height;
        }
        return result;
    }

    public Bitmap? BuildScaledPreview(int maxPreviewWidth)
    {
        if (_segments.Count == 0 || _width <= 0 || _totalHeight <= 0)
            return null;

        double scale = _width > maxPreviewWidth ? (double)maxPreviewWidth / _width : 1.0;
        int outW = Math.Max(1, (int)Math.Round(_width * scale));
        int outH = Math.Max(1, (int)Math.Round(_totalHeight * scale));

        // Cap preview bitmap height to keep UI ultra-responsive even at 25,000px
        const int maxPreviewBitmapHeight = 6000;
        if (outH > maxPreviewBitmapHeight)
        {
            double extraScale = (double)maxPreviewBitmapHeight / outH;
            outW = Math.Max(1, (int)Math.Round(outW * extraScale));
            outH = maxPreviewBitmapHeight;
            scale *= extraScale;
        }

        var preview = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(preview);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
        double y = 0;
        foreach (var seg in _segments)
        {
            float destY = (float)(y * scale);
            float destH = (float)(seg.Height * scale);
            g.DrawImage(seg, new RectangleF(0, destY, outW, Math.Max(1f, destH)));
            y += seg.Height;
        }
        return preview;
    }

    private static unsafe (double diffRatio, int topStatic, int bottomStatic) AnalyzeFrameDifference(Bitmap a, Bitmap b)
    {
        int w = a.Width;
        int h = a.Height;
        int marginLeft = w > 120 ? 8 : 0;
        int marginRight = w > 120 ? 24 : 0; // Exclude right scrollbar
        int xStart = marginLeft;
        int xEnd = Math.Max(xStart + 1, w - marginRight);
        int xStep = Math.Max(1, (xEnd - xStart) / 64);

        var dataA = a.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var dataB = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte* pA = (byte*)dataA.Scan0;
            byte* pB = (byte*)dataB.Scan0;
            int strideA = dataA.Stride;
            int strideB = dataB.Stride;

            bool[] rowChanged = new bool[h];
            int changedSamples = 0;
            int totalSamples = 0;

            for (int y = 0; y < h; y++)
            {
                byte* rowA = pA + y * strideA;
                byte* rowB = pB + y * strideB;
                int rowDiff = 0;
                int rowCount = 0;

                for (int x = xStart; x < xEnd; x += xStep)
                {
                    int idx = x * 4;
                    int d = Math.Abs(rowA[idx] - rowB[idx])
                          + Math.Abs(rowA[idx + 1] - rowB[idx + 1])
                          + Math.Abs(rowA[idx + 2] - rowB[idx + 2]);
                    if (d > 18)
                    {
                        changedSamples++;
                        rowDiff++;
                    }
                    totalSamples++;
                    rowCount++;
                }

                rowChanged[y] = rowCount > 0 && (double)rowDiff / rowCount > 0.04;
            }

            int topStatic = 0;
            while (topStatic < h && !rowChanged[topStatic]) topStatic++;

            int bottomStatic = 0;
            while (bottomStatic < h && !rowChanged[h - 1 - bottomStatic]) bottomStatic++;

            double ratio = totalSamples > 0 ? (double)changedSamples / totalSamples : 0;
            return (ratio, topStatic, bottomStatic);
        }
        finally
        {
            a.UnlockBits(dataA);
            b.UnlockBits(dataB);
        }
    }

    private static unsafe (int bestShift, double bestError) FindBestVerticalShift(
        Bitmap prev, Bitmap curr, int activeTop, int activeBottom)
    {
        int w = prev.Width;
        int h = prev.Height;
        int activeH = activeBottom - activeTop;

        // Exclude right scrollbar (up to 24px) and tiny left border
        int xStart = w > 120 ? 8 : 0;
        int xEnd = w > 120 ? w - 24 : w;
        int usableW = Math.Max(1, xEnd - xStart);

        // Coarse horizontal sampling (32 columns across usable width)
        const int sigCols = 32;
        int[] sampleX = new int[sigCols];
        for (int i = 0; i < sigCols; i++)
        {
            sampleX[i] = xStart + (int)((long)i * usableW / sigCols);
        }

        var dataPrev = prev.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var dataCurr = curr.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte* pPrev = (byte*)dataPrev.Scan0;
            byte* pCurr = (byte*)dataCurr.Scan0;
            int strideP = dataPrev.Stride;
            int strideC = dataCurr.Stride;

            // Build compact grayscale signatures for all rows in [activeTop, activeBottom)
            byte[] sigPrev = new byte[activeH * sigCols];
            byte[] sigCurr = new byte[activeH * sigCols];

            for (int r = 0; r < activeH; r++)
            {
                byte* rowP = pPrev + (activeTop + r) * strideP;
                byte* rowC = pCurr + (activeTop + r) * strideC;
                int offset = r * sigCols;
                for (int c = 0; c < sigCols; c++)
                {
                    int px = sampleX[c] * 4;
                    sigPrev[offset + c] = (byte)((rowP[px] + rowP[px + 1] * 2 + rowP[px + 2]) >> 2);
                    sigCurr[offset + c] = (byte)((rowC[px] + rowC[px + 1] * 2 + rowC[px + 2]) >> 2);
                }
            }

            // Pick two distinctive anchor template strips:
            // 1) Near the bottom of prev for detecting DOWNWARD scroll (shift >= 0, content moves UP in curr)
            // 2) Near the top of prev for detecting UPWARD scroll (shift < 0, content moves DOWN in curr)
            int stripH = Math.Clamp(activeH / 4, 24, 96);

            int downTemplateRow = Math.Max(0, activeH - stripH - 4);
            double bestDownVar = -1;
            int downSearchMin = Math.Max(0, activeH / 3);
            for (int cand = activeH - stripH; cand >= downSearchMin; cand -= Math.Max(4, stripH / 4))
            {
                double v = ComputeStripVariance(sigPrev, cand, stripH, sigCols);
                if (v > bestDownVar)
                {
                    bestDownVar = v;
                    downTemplateRow = cand;
                }
                if (v > 350.0) break;
            }

            int upTemplateRow = Math.Min(4, Math.Max(0, activeH - stripH));
            double bestUpVar = -1;
            int upSearchMax = Math.Min(activeH - stripH, activeH * 2 / 3);
            for (int cand = 0; cand <= upSearchMax; cand += Math.Max(4, stripH / 4))
            {
                double v = ComputeStripVariance(sigPrev, cand, stripH, sigCols);
                if (v > bestUpVar)
                {
                    bestUpVar = v;
                    upTemplateRow = cand;
                }
                if (v > 350.0) break;
            }

            int maxDownShift = Math.Min(downTemplateRow, (int)(activeH * 0.85));
            int maxUpShift = Math.Min(activeH - stripH - upTemplateRow, (int)(activeH * 0.85));

            int bestShift = 0;
            double bestCoarseErr = double.MaxValue;
            var candidates = new List<(int shift, double err)>();

            // Search downward scrolls (shift >= 0) using bottom template
            for (int shift = 0; shift <= maxDownShift; shift++)
            {
                int currRow = downTemplateRow - shift;
                if (currRow < 0 || currRow + stripH > activeH) continue;

                long sad = 0;
                for (int r = 0; r < stripH; r += 2)
                {
                    int offP = (downTemplateRow + r) * sigCols;
                    int offC = (currRow + r) * sigCols;
                    for (int c = 0; c < sigCols; c++)
                    {
                        sad += Math.Abs(sigPrev[offP + c] - sigCurr[offC + c]);
                    }
                }

                double meanErr = (double)sad / (((stripH + 1) / 2) * sigCols);
                if (meanErr < bestCoarseErr)
                {
                    bestCoarseErr = meanErr;
                    bestShift = shift;
                }
                if (meanErr < 18.0)
                {
                    candidates.Add((shift, meanErr));
                }
            }

            // Search upward scrolls (shift < 0) using top template so accidental upward scroll is accurately ignored
            for (int shift = -1; shift >= -maxUpShift; shift--)
            {
                int currRow = upTemplateRow - shift; // moves downward in curr
                if (currRow < 0 || currRow + stripH > activeH) continue;

                long sad = 0;
                for (int r = 0; r < stripH; r += 2)
                {
                    int offP = (upTemplateRow + r) * sigCols;
                    int offC = (currRow + r) * sigCols;
                    for (int c = 0; c < sigCols; c++)
                    {
                        sad += Math.Abs(sigPrev[offP + c] - sigCurr[offC + c]);
                    }
                }

                double meanErr = (double)sad / (((stripH + 1) / 2) * sigCols);
                if (meanErr < bestCoarseErr)
                {
                    bestCoarseErr = meanErr;
                    bestShift = shift;
                }
                if (meanErr < 18.0)
                {
                    candidates.Add((shift, meanErr));
                }
            }

            // Refine top candidates across the FULL overlapping region using RGB pixels
            if (candidates.Count == 0)
            {
                candidates.Add((bestShift, bestCoarseErr));
            }
            else
            {
                candidates.Sort((a, b) => a.err.CompareTo(b.err));
                if (candidates.Count > 8) candidates.RemoveRange(8, candidates.Count - 8);
            }

            int refinedShift = bestShift;
            double refinedBestErr = double.MaxValue;
            int fineXStep = Math.Max(2, usableW / 96);

            foreach (var (shift, _) in candidates)
            {
                int overlapStartPrev = Math.Max(0, shift);
                int overlapEndPrev = Math.Min(activeH, activeH + shift);
                int overlapH = overlapEndPrev - overlapStartPrev;
                if (overlapH < 20) continue;

                int rowStep = Math.Max(1, overlapH / 40);
                long rgbSad = 0;
                long samples = 0;

                for (int r = overlapStartPrev; r < overlapEndPrev; r += rowStep)
                {
                    byte* rowP = pPrev + (activeTop + r) * strideP;
                    byte* rowC = pCurr + (activeTop + r - shift) * strideC;

                    for (int x = xStart; x < xEnd; x += fineXStep)
                    {
                        int px = x * 4;
                        rgbSad += Math.Abs(rowP[px] - rowC[px])
                                + Math.Abs(rowP[px + 1] - rowC[px + 1])
                                + Math.Abs(rowP[px + 2] - rowC[px + 2]);
                        samples += 3;
                    }
                }

                double err = samples > 0 ? (double)rgbSad / samples : double.MaxValue;
                // Slight preference for smaller positive shifts when error is essentially tied (periodic patterns)
                if (err < refinedBestErr - 0.15 || (Math.Abs(err - refinedBestErr) <= 0.15 && shift > 0 && Math.Abs(shift) < Math.Abs(refinedShift)))
                {
                    refinedBestErr = err;
                    refinedShift = shift;
                }
            }

            return (refinedShift, refinedBestErr);
        }
        finally
        {
            prev.UnlockBits(dataPrev);
            curr.UnlockBits(dataCurr);
        }
    }

    private static double ComputeStripVariance(byte[] sig, int startRow, int stripH, int cols)
    {
        long sum = 0;
        long sumSq = 0;
        int count = 0;
        for (int r = 0; r < stripH; r += 2)
        {
            int off = (startRow + r) * cols;
            for (int c = 0; c < cols; c++)
            {
                int v = sig[off + c];
                sum += v;
                sumSq += v * v;
                count++;
            }
        }
        if (count == 0) return 0;
        double mean = (double)sum / count;
        return (double)sumSq / count - mean * mean;
    }

    private static Bitmap CloneBitmap(Bitmap src)
    {
        var copy = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(copy);
        g.DrawImageUnscaled(src, 0, 0);
        return copy;
    }

    public void Dispose()
    {
        Reset();
    }
}
