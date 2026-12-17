using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LiveCamHost.Models;

namespace LiveCamHost.Services;

/// <summary>
/// Wraps the native Edge Impulse Garbage Model (v1.0.2 float32 CNN: dry, ewaste, wet),
/// adds full-corner jitter-tolerant foreground localization, and runs multi-scale zoomed
/// ROI + horizontal-flip TTA inference so small items and corner objects are reliably detected.
/// </summary>
public sealed class EdgeImpulseVisionService
{
    public const int ModelInputWidth = 96;
    public const int ModelInputHeight = 96;

    private const int WorkWidth = 160;
    private const int WorkHeight = 120;
    private const int GridCols = 20;
    private const int GridRows = 15;

    private static class NativeMethods
    {
        [DllImport("ei_garbage_model.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ei_model_info(out int width, out int height, out int labelCount);

        [DllImport("ei_garbage_model.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ei_model_classify_rgb(byte[] rgb24, int byteLen, float[] outProbs3, out int outTimingMs);
    }

    private readonly object _lock = new();
    private byte[]? _baselineWorkRgb;
    private byte[]? _baselineJpegBytes;
    private readonly bool _nativeAvailable;

    public bool IsNativeModelAvailable => _nativeAvailable;
    public bool HasBaselineImage { get { lock (_lock) { return _baselineWorkRgb is not null; } } }

    public EdgeImpulseVisionService(string? defaultBaselinePath = null, string? persistentBaselinePath = null)
    {
        try
        {
            int rc = NativeMethods.ei_model_info(out int w, out int h, out int labels);
            _nativeAvailable = rc == 0 && w == ModelInputWidth && h == ModelInputHeight && labels >= 3;
        }
        catch
        {
            _nativeAvailable = false;
        }

        if (!string.IsNullOrEmpty(persistentBaselinePath) && File.Exists(persistentBaselinePath))
        {
            TryLoadBaselineFromFile(persistentBaselinePath);
        }
        else if (!string.IsNullOrEmpty(defaultBaselinePath) && File.Exists(defaultBaselinePath))
        {
            TryLoadBaselineFromFile(defaultBaselinePath);
        }
    }

    public bool TryLoadBaselineFromFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            return SetBaselineJpeg(File.ReadAllBytes(path));
        }
        catch
        {
            return false;
        }
    }

    public bool SetBaselineJpeg(byte[] jpegBytes)
    {
        (byte[]? fullRgb, int srcW, int srcH) = DecodeFullRgb(jpegBytes);
        if (fullRgb is null || srcW <= 0 || srcH <= 0) return false;
        byte[] work = BilinearResizeRgb24(fullRgb, srcW, srcH, WorkWidth, WorkHeight);
        lock (_lock)
        {
            _baselineWorkRgb = work;
            _baselineJpegBytes = jpegBytes;
        }
        return true;
    }

    public byte[]? GetBaselineJpeg()
    {
        lock (_lock)
        {
            return _baselineJpegBytes;
        }
    }

    public VisionPredictionDto AnalyzeFrame(byte[]? jpegBytes)
    {
        if (jpegBytes is null || jpegBytes.Length < 32)
        {
            return EmptyFallback("No camera frame available; relying on hardware sensors");
        }

        (byte[]? fullRgb, int srcW, int srcH) = DecodeFullRgb(jpegBytes);
        if (fullRgb is null || srcW <= 0 || srcH <= 0)
        {
            return EmptyFallback("Frame decode failed");
        }

        byte[]? baselineWork;
        lock (_lock)
        {
            baselineWork = _baselineWorkRgb;
        }

        byte[] live96 = (srcW == ModelInputWidth && srcH == ModelInputHeight)
            ? fullRgb
            : BilinearResizeRgb24(fullRgb, srcW, srcH, ModelInputWidth, ModelInputHeight);
        byte[] liveWork = (srcW == WorkWidth && srcH == WorkHeight)
            ? fullRgb
            : BilinearResizeRgb24(fullRgb, srcW, srcH, WorkWidth, WorkHeight);

        ForegroundAnalysis fg = AnalyzeForeground(liveWork, baselineWork);

        double dryProb = 0.34;
        double ewasteProb = 0.33;
        double wetProb = 0.33;
        int inferMs = 0;
        string note;

        if (_nativeAvailable)
        {
            if (ClassifyRgb96(live96, out double fDry, out double fMetal, out double fWet, out int fMs, out int rc))
            {
                dryProb = fDry;
                ewasteProb = fMetal;
                wetProb = fWet;
                inferMs += fMs;

                if (fg.HasRoi)
                {
                    byte[] roi96 = CropSquareToRgb96(fullRgb, srcW, srcH, fg.RoiX, fg.RoiY, fg.RoiWidth, fg.RoiHeight, 1.22);
                    if (ClassifyRgb96(roi96, out double rDry, out double rMetal, out double rWet, out int rMs, out _))
                    {
                        inferMs += rMs;
                        double areaFrac = fg.RoiWidth * fg.RoiHeight;
                        bool nearEdgeOrTiny = areaFrac < 0.22 ||
                                              fg.RoiX < 0.16 || fg.RoiY < 0.16 ||
                                              (fg.RoiX + fg.RoiWidth) > 0.84 || (fg.RoiY + fg.RoiHeight) > 0.84;

                        // Two-view flip TTA stabilizes asymmetric CNN filters on small or corner items
                        if (nearEdgeOrTiny)
                        {
                            byte[] flipped = FlipHorizontalRgb96(roi96);
                            if (ClassifyRgb96(flipped, out double tDry, out double tMetal, out double tWet, out int tMs, out _))
                            {
                                inferMs += tMs;
                                rDry = 0.5 * (rDry + tDry);
                                rMetal = 0.5 * (rMetal + tMetal);
                                rWet = 0.5 * (rWet + tWet);
                            }
                        }

                        double roiWeight = areaFrac < 0.58
                            ? Math.Clamp(0.84 - areaFrac * 0.42, 0.56, 0.82)
                            : 0.45;
                        double fullWeight = 1.0 - roiWeight;

                        dryProb = roiWeight * rDry + fullWeight * fDry;
                        ewasteProb = roiWeight * rMetal + fullWeight * fMetal;
                        wetProb = roiWeight * rWet + fullWeight * fWet;
                        NormalizeProbs(ref dryProb, ref ewasteProb, ref wetProb);
                        note = $"EdgeImpulse v1.0.2 + ROI[{fg.FocalRegion}] ({inferMs}ms)";
                    }
                    else
                    {
                        note = $"EdgeImpulse v1.0.2 ({inferMs}ms)";
                    }
                }
                else
                {
                    note = $"EdgeImpulse v1.0.2 ({inferMs}ms)";
                }
            }
            else
            {
                note = $"EdgeImpulse error code {rc}";
            }
        }
        else
        {
            note = "Native CNN DLL not loaded; visual diff + heuristic mode";
        }

        return new VisionPredictionDto
        {
            DryProb = Math.Round(dryProb, 4),
            EwasteMetalProb = Math.Round(ewasteProb, 4),
            WetProb = Math.Round(wetProb, 4),
            InferenceMs = inferMs,
            VisualChangeRatio = Math.Round(fg.ChangeRatio, 4),
            WetSpecular = Math.Round(fg.WetSpecular, 4),
            MetallicSheen = Math.Round(fg.MetallicSheen, 4),
            OrganicColor = Math.Round(fg.OrganicColor, 4),
            BrightnessShift = Math.Round(fg.BrightnessShift, 4),
            HasRoi = fg.HasRoi,
            RoiX = Math.Round(fg.RoiX, 4),
            RoiY = Math.Round(fg.RoiY, 4),
            RoiWidth = Math.Round(fg.RoiWidth, 4),
            RoiHeight = Math.Round(fg.RoiHeight, 4),
            PeakLocalOccupancy = Math.Round(fg.PeakLocalOccupancy, 4),
            FocalRegion = fg.FocalRegion,
            BaselineMismatchWarning = fg.BaselineMismatchWarning,
            ModelLoaded = _nativeAvailable,
            HasBaseline = baselineWork is not null,
            Note = note
        };
    }

    private VisionPredictionDto EmptyFallback(string note) => new()
    {
        DryProb = 0.34,
        EwasteMetalProb = 0.33,
        WetProb = 0.33,
        ModelLoaded = _nativeAvailable,
        HasBaseline = HasBaselineImage,
        Note = note
    };

    private static bool ClassifyRgb96(
        byte[] rgb96,
        out double dry,
        out double metal,
        out double wet,
        out int timingMs,
        out int errorCode)
    {
        float[] probs = new float[3];
        errorCode = NativeMethods.ei_model_classify_rgb(rgb96, rgb96.Length, probs, out timingMs);
        if (errorCode != 0)
        {
            dry = 0.34;
            metal = 0.33;
            wet = 0.33;
            return false;
        }

        // Edge Impulse category order: [0]="dry", [1]="ewaste", [2]="wet"
        dry = Math.Clamp(probs[0], 0.0, 1.0);
        metal = Math.Clamp(probs[1], 0.0, 1.0);
        wet = Math.Clamp(probs[2], 0.0, 1.0);
        NormalizeProbs(ref dry, ref metal, ref wet);
        return true;
    }

    private static void NormalizeProbs(ref double a, ref double b, ref double c)
    {
        double sum = a + b + c;
        if (sum > 0.0001)
        {
            a /= sum;
            b /= sum;
            c /= sum;
        }
    }

    private readonly record struct ForegroundAnalysis(
        double ChangeRatio,
        double WetSpecular,
        double MetallicSheen,
        double OrganicColor,
        double BrightnessShift,
        bool HasRoi,
        double RoiX,
        double RoiY,
        double RoiWidth,
        double RoiHeight,
        double PeakLocalOccupancy,
        string FocalRegion,
        bool BaselineMismatchWarning);

    private static ForegroundAnalysis AnalyzeForeground(byte[] liveWork, byte[]? baselineWork)
    {
        if (baselineWork is null)
        {
            bool[] allMask = new bool[WorkWidth * WorkHeight];
            for (int y = 2; y < WorkHeight - 2; y++)
            {
                for (int x = 2; x < WorkWidth - 2; x++)
                {
                    allMask[y * WorkWidth + x] = true;
                }
            }
            var baseCues = ComputeSurfaceCues(liveWork, baselineWork: null, gain: 1.0, allMask, x0: 2, y0: 2, x1: WorkWidth - 2, y1: WorkHeight - 2);
            return new ForegroundAnalysis(0.5, baseCues.wetSpecular, baseCues.metallicSheen, baseCues.organicColor, 0.0, false, 0, 0, 0, 0, 0, "No Baseline", false);
        }

        double gain = EstimateTrimmedExposureGain(liveWork, baselineWork);
        (int bestDx, int bestDy, double alignErr) = EstimateCoarseAlignment(liveWork, baselineWork, gain);

        bool[] fgMask = new bool[WorkWidth * WorkHeight];
        double[] cellFrac = new double[GridCols * GridRows];
        double[] cellStr = new double[GridCols * GridRows];
        int changedCount = 0;
        int totalCount = 0;

        // Scan 97% of frame (margin = 2px) so small items and extreme corners are fully covered
        const int diffThresh = 54;
        for (int gy = 0; gy < GridRows; gy++)
        {
            int cy0 = Math.Max(2, gy * WorkHeight / GridRows);
            int cy1 = Math.Min(WorkHeight - 2, (gy + 1) * WorkHeight / GridRows);
            for (int gx = 0; gx < GridCols; gx++)
            {
                int cx0 = Math.Max(2, gx * WorkWidth / GridCols);
                int cx1 = Math.Min(WorkWidth - 2, (gx + 1) * WorkWidth / GridCols);
                int cellChanged = 0;
                int cellTotal = 0;
                double excessSum = 0;

                for (int y = cy0; y < cy1; y++)
                {
                    for (int x = cx0; x < cx1; x++)
                    {
                        int i1 = (y * WorkWidth + x) * 3;
                        double r1 = Math.Min(255.0, liveWork[i1] * gain);
                        double g1 = Math.Min(255.0, liveWork[i1 + 1] * gain);
                        double b1 = Math.Min(255.0, liveWork[i1 + 2] * gain);

                        // 5x5 min-neighbor match rejects +-2px camera vibration / copper trace jitter
                        int minDiff = int.MaxValue;
                        for (int oy = -2; oy <= 2; oy++)
                        {
                            int by = Math.Clamp(y + bestDy + oy, 0, WorkHeight - 1);
                            for (int ox = -2; ox <= 2; ox++)
                            {
                                int bx = Math.Clamp(x + bestDx + ox, 0, WorkWidth - 1);
                                int i2 = (by * WorkWidth + bx) * 3;
                                int d = (int)(Math.Abs(r1 - baselineWork[i2]) +
                                              Math.Abs(g1 - baselineWork[i2 + 1]) +
                                              Math.Abs(b1 - baselineWork[i2 + 2]));
                                if (d < minDiff)
                                {
                                    minDiff = d;
                                    if (minDiff <= diffThresh) break;
                                }
                            }
                            if (minDiff <= diffThresh) break;
                        }

                        cellTotal++;
                        totalCount++;
                        if (minDiff > diffThresh)
                        {
                            cellChanged++;
                            changedCount++;
                            fgMask[y * WorkWidth + x] = true;
                            excessSum += Math.Min(1.0, (minDiff - diffThresh) / 140.0);
                        }
                    }
                }

                int gi = gy * GridCols + gx;
                cellFrac[gi] = cellTotal > 0 ? (double)cellChanged / cellTotal : 0.0;
                cellStr[gi] = cellTotal > 0 ? excessSum / cellTotal : 0.0;
            }
        }

        double globalChange = (double)changedCount / Math.Max(1, totalCount);
        bool mismatchMode = globalChange > 0.28 || alignErr > 32.0;

        bool[] activeCells = new bool[GridCols * GridRows];
        double activeCellThresh = mismatchMode ? 0.36 : 0.16;
        for (int gy = 0; gy < GridRows; gy++)
        {
            for (int gx = 0; gx < GridCols; gx++)
            {
                if (mismatchMode && (gx == 0 || gx == GridCols - 1 || gy == 0 || gy == GridRows - 1))
                {
                    continue;
                }
                if (cellFrac[gy * GridCols + gx] >= activeCellThresh)
                {
                    activeCells[gy * GridCols + gx] = true;
                }
            }
        }

        var (hasRoi, roiX, roiY, roiW, roiH, peakLocal, focalRegion) =
            FindPrimaryCluster(activeCells, cellFrac, cellStr, mismatchMode);

        double reportedChange = hasRoi && mismatchMode
            ? Math.Max(globalChange, Math.Clamp(peakLocal * (roiW * roiH) * 1.4, 0.05, 0.95))
            : globalChange;

        bool mismatchWarning = mismatchMode && (!hasRoi || globalChange > 0.35 && peakLocal < 0.45);

        (double wetSpecular, double metallicSheen, double organicColor, double brightnessShift) cues;
        if (hasRoi)
        {
            int rx0 = Math.Clamp((int)Math.Floor(roiX * WorkWidth), 2, WorkWidth - 3);
            int ry0 = Math.Clamp((int)Math.Floor(roiY * WorkHeight), 2, WorkHeight - 3);
            int rx1 = Math.Clamp((int)Math.Ceiling((roiX + roiW) * WorkWidth), rx0 + 1, WorkWidth - 2);
            int ry1 = Math.Clamp((int)Math.Ceiling((roiY + roiH) * WorkHeight), ry0 + 1, WorkHeight - 2);
            cues = ComputeSurfaceCues(liveWork, baselineWork, gain, fgMask, rx0, ry0, rx1, ry1);
        }
        else
        {
            bool[] fullMask = new bool[WorkWidth * WorkHeight];
            Array.Fill(fullMask, true);
            cues = ComputeSurfaceCues(liveWork, baselineWork, gain, fullMask, 2, 2, WorkWidth - 2, WorkHeight - 2);
        }

        return new ForegroundAnalysis(
            reportedChange,
            cues.wetSpecular,
            cues.metallicSheen,
            cues.organicColor,
            cues.brightnessShift,
            hasRoi,
            roiX,
            roiY,
            roiW,
            roiH,
            peakLocal,
            focalRegion,
            mismatchWarning);
    }

    private static double EstimateTrimmedExposureGain(byte[] liveWork, byte[] baseWork)
    {
        var ratios = new List<double>(1600);
        for (int y = 12; y < WorkHeight - 12; y += 2)
        {
            for (int x = 12; x < WorkWidth - 12; x += 2)
            {
                int i = (y * WorkWidth + x) * 3;
                double bl = 0.299 * baseWork[i] + 0.587 * baseWork[i + 1] + 0.114 * baseWork[i + 2];
                double ll = 0.299 * liveWork[i] + 0.587 * liveWork[i + 1] + 0.114 * liveWork[i + 2];
                if (bl > 24 && ll > 24)
                {
                    ratios.Add(bl / ll);
                }
            }
        }
        if (ratios.Count < 16) return 1.0;
        ratios.Sort();
        return Math.Clamp(ratios[ratios.Count / 2], 0.80, 1.25);
    }

    private static (int bestDx, int bestDy, double bestErr) EstimateCoarseAlignment(byte[] liveWork, byte[] baseWork, double gain)
    {
        double zeroErr = EvalInteriorErr(liveWork, baseWork, gain, 0, 0);
        if (zeroErr < 15.0)
        {
            return (0, 0, zeroErr);
        }

        int bestDx = 0;
        int bestDy = 0;
        double bestErr = zeroErr;
        for (int dy = -4; dy <= 4; dy += 2)
        {
            for (int dx = -6; dx <= 6; dx += 2)
            {
                if (dx == 0 && dy == 0) continue;
                double err = EvalInteriorErr(liveWork, baseWork, gain, dx, dy);
                if (err < bestErr)
                {
                    bestErr = err;
                    bestDx = dx;
                    bestDy = dy;
                }
            }
        }
        return (bestDx, bestDy, bestErr);
    }

    private static double EvalInteriorErr(byte[] liveWork, byte[] baseWork, double gain, int dx, int dy)
    {
        double err = 0;
        int count = 0;
        for (int y = 14; y < WorkHeight - 14; y += 3)
        {
            for (int x = 14; x < WorkWidth - 14; x += 3)
            {
                int i1 = (y * WorkWidth + x) * 3;
                int i2 = ((y + dy) * WorkWidth + (x + dx)) * 3;
                double d = Math.Abs(liveWork[i1] * gain - baseWork[i2]) +
                           Math.Abs(liveWork[i1 + 1] * gain - baseWork[i2 + 1]) +
                           Math.Abs(liveWork[i1 + 2] * gain - baseWork[i2 + 2]);
                err += Math.Min(d, 100.0);
                count++;
            }
        }
        return count > 0 ? err / count : 0.0;
    }

    private static (bool hasRoi, double rx, double ry, double rw, double rh, double peak, string focalRegion)
        FindPrimaryCluster(bool[] active, double[] cellFrac, double[] cellStr, bool mismatchMode)
    {
        bool[] visited = new bool[GridCols * GridRows];
        var bestCells = new List<(int x, int y, double f, double s)>();
        double bestScore = 0.0;
        double bestPeak = 0.0;

        for (int gy = 0; gy < GridRows; gy++)
        {
            for (int gx = 0; gx < GridCols; gx++)
            {
                int start = gy * GridCols + gx;
                if (!active[start] || visited[start]) continue;

                var q = new Queue<(int x, int y)>();
                var component = new List<(int x, int y, double f, double s)>();
                q.Enqueue((gx, gy));
                visited[start] = true;

                int minX = gx, maxX = gx, minY = gy, maxY = gy;
                double score = 0;
                double peak = 0;

                while (q.Count > 0)
                {
                    var (cx, cy) = q.Dequeue();
                    int ci = cy * GridCols + cx;
                    double f = cellFrac[ci];
                    double s = cellStr[ci];
                    component.Add((cx, cy, f, s));
                    minX = Math.Min(minX, cx);
                    maxX = Math.Max(maxX, cx);
                    minY = Math.Min(minY, cy);
                    maxY = Math.Max(maxY, cy);
                    score += f * (0.45 + s);
                    if (f > peak) peak = f;

                    for (int ny = Math.Max(0, cy - 1); ny <= Math.Min(GridRows - 1, cy + 1); ny++)
                    {
                        for (int nx = Math.Max(0, cx - 1); nx <= Math.Min(GridCols - 1, cx + 1); nx++)
                        {
                            int ni = ny * GridCols + nx;
                            if (active[ni] && !visited[ni])
                            {
                                visited[ni] = true;
                                q.Enqueue((nx, ny));
                            }
                        }
                    }
                }

                // Suppress thin vertical/horizontal rim-arc slivers caused by mismatched crops
                if (mismatchMode)
                {
                    int w = maxX - minX + 1;
                    int h = maxY - minY + 1;
                    bool thinEdgeSliver = (minX <= 1 || maxX >= GridCols - 2) && w <= 2 && h >= 8;
                    if (thinEdgeSliver) score *= 0.25;
                }

                if (component.Count == 1 && peak < 0.42) continue;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestPeak = peak;
                    bestCells = component;
                }
            }
        }

        if (bestCells.Count == 0 || bestPeak < 0.28)
        {
            return (false, 0, 0, 0, 0, 0, "None");
        }

        // Core-trim prevents weak single-cell whiskers from stretching bounding boxes into unrelated background
        double coreFloor = Math.Max(0.28, bestPeak * 0.46);
        var core = bestCells.Where(c => c.f >= coreFloor).ToList();
        if (core.Count == 0) core = bestCells;

        int cMinX = core.Min(c => c.x);
        int cMaxX = core.Max(c => c.x);
        int cMinY = core.Min(c => c.y);
        int cMaxY = core.Max(c => c.y);

        double rx = cMinX / (double)GridCols;
        double ry = cMinY / (double)GridRows;
        double rw = (cMaxX - cMinX + 1) / (double)GridCols;
        double rh = (cMaxY - cMinY + 1) / (double)GridRows;

        double avgTop = bestCells.OrderByDescending(c => c.f).Take(3).Average(c => c.f);
        double peakLocal = Math.Clamp(Math.Max(bestPeak, avgTop), 0.0, 1.0);
        string focal = DescribeRegion(rx + rw * 0.5, ry + rh * 0.5);
        return (true, rx, ry, rw, rh, peakLocal, focal);
    }

    private static string DescribeRegion(double cx, double cy)
    {
        string horiz = cx < 0.34 ? "Left" : (cx > 0.66 ? "Right" : "");
        string vert = cy < 0.34 ? "Top" : (cy > 0.66 ? "Bottom" : "");
        if (horiz.Length > 0 && vert.Length > 0) return $"{vert}-{horiz} Corner";
        if (vert.Length > 0) return $"{vert} Edge";
        if (horiz.Length > 0) return $"{horiz} Edge";
        return "Center";
    }

    private static (double wetSpecular, double metallicSheen, double organicColor, double brightnessShift)
        ComputeSurfaceCues(byte[] liveWork, byte[]? baselineWork, double gain, bool[] fgMask, int x0, int y0, int x1, int y1)
    {
        int sampleCount = 0;
        int specularCount = 0;
        int metallicCount = 0;
        int organicCount = 0;
        double lumaDiffSum = 0;

        for (int pass = 0; pass < 2; pass++)
        {
            sampleCount = 0;
            specularCount = 0;
            metallicCount = 0;
            organicCount = 0;
            lumaDiffSum = 0;
            bool requireFg = pass == 0;

            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    int px = y * WorkWidth + x;
                    if (requireFg && !fgMask[px]) continue;

                    sampleCount++;
                    int idx = px * 3;
                    int r = liveWork[idx];
                    int g = liveWork[idx + 1];
                    int b = liveWork[idx + 2];

                    int maxC = Math.Max(r, Math.Max(g, b));
                    int minC = Math.Min(r, Math.Min(g, b));
                    int chroma = maxC - minC;
                    double luma = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;

                    if (baselineWork is not null)
                    {
                        double bLuma = (0.299 * baselineWork[idx] + 0.587 * baselineWork[idx + 1] + 0.114 * baselineWork[idx + 2]) / 255.0;
                        lumaDiffSum += Math.Clamp(luma * gain - bLuma, -1.0, 1.0);
                    }

                    if (luma > 0.84 && chroma < 28)
                    {
                        specularCount++;
                    }

                    if (x + 1 < WorkWidth)
                    {
                        int edge = Math.Abs(r - liveWork[idx + 3]) +
                                   Math.Abs(g - liveWork[idx + 4]) +
                                   Math.Abs(b - liveWork[idx + 5]);
                        if (edge > 75 && chroma < 38)
                        {
                            metallicCount++;
                        }
                    }

                    if (chroma > 48 && luma > 0.12)
                    {
                        organicCount++;
                    }
                }
            }

            if (sampleCount >= 12 || !requireFg) break;
        }

        double denom = Math.Max(1, sampleCount);
        double wetSpecular = Math.Clamp((specularCount / denom) * 4.5, 0.0, 1.0);
        double metallicSheen = Math.Clamp((metallicCount / denom) * 5.0, 0.0, 1.0);
        double organicColor = Math.Clamp((organicCount / denom) * 2.5, 0.0, 1.0);
        double brightnessShift = baselineWork is not null ? Math.Clamp(lumaDiffSum / denom, -1.0, 1.0) : 0.0;
        return (wetSpecular, metallicSheen, organicColor, brightnessShift);
    }

    internal static byte[] CropSquareToRgb96(byte[] fullRgb, int srcW, int srcH, double rx, double ry, double rw, double rh, double padScale)
    {
        double cx = (rx + rw * 0.5) * srcW;
        double cy = (ry + rh * 0.5) * srcH;
        int minDim = Math.Min(srcW, srcH);
        double side = Math.Max(rw * srcW, rh * srcH) * padScale;
        side = Math.Clamp(Math.Max(side, minDim * 0.25), 24, minDim);
        int sideInt = (int)Math.Round(side);
        int x0 = Math.Clamp((int)Math.Round(cx - sideInt * 0.5), 0, Math.Max(0, srcW - sideInt));
        int y0 = Math.Clamp((int)Math.Round(cy - sideInt * 0.5), 0, Math.Max(0, srcH - sideInt));

        byte[] crop = new byte[sideInt * sideInt * 3];
        for (int y = 0; y < sideInt; y++)
        {
            Buffer.BlockCopy(fullRgb, ((y0 + y) * srcW + x0) * 3, crop, y * sideInt * 3, sideInt * 3);
        }

        return (sideInt == ModelInputWidth)
            ? crop
            : BilinearResizeRgb24(crop, sideInt, sideInt, ModelInputWidth, ModelInputHeight);
    }

    internal static byte[] FlipHorizontalRgb96(byte[] rgb96)
    {
        byte[] flipped = new byte[rgb96.Length];
        for (int y = 0; y < ModelInputHeight; y++)
        {
            int rowBase = y * ModelInputWidth * 3;
            for (int x = 0; x < ModelInputWidth; x++)
            {
                int srcIdx = rowBase + (ModelInputWidth - 1 - x) * 3;
                int dstIdx = rowBase + x * 3;
                flipped[dstIdx] = rgb96[srcIdx];
                flipped[dstIdx + 1] = rgb96[srcIdx + 1];
                flipped[dstIdx + 2] = rgb96[srcIdx + 2];
            }
        }
        return flipped;
    }

    public static string? BuildBase64Thumbnail(byte[]? jpegBytes, int maxWidth = 180)
    {
        if (jpegBytes is null || jpegBytes.Length < 32) return null;
        try
        {
            using var ms = new MemoryStream(jpegBytes, writable: false);
            BitmapDecoder dec = BitmapDecoder.Create(ms, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            if (dec.Frames.Count == 0) return null;
            BitmapFrame frame = dec.Frames[0];
            if (frame.PixelWidth <= maxWidth)
            {
                return Convert.ToBase64String(jpegBytes);
            }

            double scale = (double)maxWidth / frame.PixelWidth;
            var transformed = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
            var enc = new JpegBitmapEncoder { QualityLevel = 70 };
            enc.Frames.Add(BitmapFrame.Create(transformed));
            using var outMs = new MemoryStream();
            enc.Save(outMs);
            return Convert.ToBase64String(outMs.ToArray());
        }
        catch
        {
            return null;
        }
    }

    internal static byte[]? DecodeToRgb96(byte[] imageBytes)
    {
        (byte[]? full, int w, int h) = DecodeFullRgb(imageBytes);
        if (full is null || w <= 0 || h <= 0) return null;
        if (w == ModelInputWidth && h == ModelInputHeight) return full;
        return BilinearResizeRgb24(full, w, h, ModelInputWidth, ModelInputHeight);
    }

    internal static (byte[]? rgb, int width, int height) DecodeFullRgb(byte[] imageBytes)
    {
        try
        {
            using var ms = new MemoryStream(imageBytes, writable: false);
            BitmapDecoder decoder = BitmapDecoder.Create(
                ms,
                BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return (null, 0, 0);

            BitmapSource src = decoder.Frames[0];
            if (src.Format != PixelFormats.Rgb24)
            {
                var conv = new FormatConvertedBitmap();
                conv.BeginInit();
                conv.Source = src;
                conv.DestinationFormat = PixelFormats.Rgb24;
                conv.EndInit();
                src = conv;
            }

            int srcW = src.PixelWidth;
            int srcH = src.PixelHeight;
            if (srcW <= 0 || srcH <= 0) return (null, 0, 0);

            int stride = srcW * 3;
            byte[] fullRgb = new byte[stride * srcH];
            src.CopyPixels(fullRgb, stride, 0);
            return (fullRgb, srcW, srcH);
        }
        catch
        {
            return (null, 0, 0);
        }
    }

    internal static byte[] BilinearResizeRgb24(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        byte[] dst = new byte[dstW * dstH * 3];
        for (int y = 0; y < dstH; y++)
        {
            double gy = ((y + 0.5) * srcH / dstH) - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(gy), 0, srcH - 1);
            int y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
            double wy = Math.Clamp(gy - y0, 0.0, 1.0);

            for (int x = 0; x < dstW; x++)
            {
                double gx = ((x + 0.5) * srcW / dstW) - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(gx), 0, srcW - 1);
                int x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                double wx = Math.Clamp(gx - x0, 0.0, 1.0);

                int p00 = (y0 * srcW + x0) * 3;
                int p10 = (y0 * srcW + x1) * 3;
                int p01 = (y1 * srcW + x0) * 3;
                int p11 = (y1 * srcW + x1) * 3;
                int outIdx = (y * dstW + x) * 3;

                double w00 = (1.0 - wx) * (1.0 - wy);
                double w10 = wx * (1.0 - wy);
                double w01 = (1.0 - wx) * wy;
                double w11 = wx * wy;

                for (int c = 0; c < 3; c++)
                {
                    double val = src[p00 + c] * w00 +
                                 src[p10 + c] * w10 +
                                 src[p01 + c] * w01 +
                                 src[p11 + c] * w11;
                    dst[outIdx + c] = (byte)Math.Clamp((int)Math.Round(val), 0, 255);
                }
            }
        }
        return dst;
    }
}
