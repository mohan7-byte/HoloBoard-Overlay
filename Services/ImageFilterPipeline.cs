using System;
using System.Runtime.CompilerServices;
using HoloBoardOverlay.Models;

namespace HoloBoardOverlay.Services;

public struct FilterParams
{
    public double MasterOpacity;
    public SmartFilterMode FilterMode;

    // Mode A
    public double DominantRefreshSeconds;
    public bool FreezeDominantColor;
    public int DominantTolerance;
    public int DominantFeather;
    public byte FrozenDomR;
    public byte FrozenDomG;
    public byte FrozenDomB;

    // Mode B
    public int InkThreshold;
    public int InkStrokeRadius;
    public double InkContrastBoost;

    // Mode C
    public bool MotionFadeEnabled;
    public int MotionSensitivity;
    public double MotionFadeOpacity;
    public double MotionRecoverySeconds;

    // Mode D
    public bool AiTeacherEnabled;
    public double AiTeacherOpacity;

    public static FilterParams FromSettings(AppSettings s) => new()
    {
        MasterOpacity = s.MasterOpacity,
        FilterMode = s.FilterMode,
        DominantRefreshSeconds = s.DominantRefreshSeconds,
        FreezeDominantColor = s.FreezeDominantColor,
        DominantTolerance = s.DominantTolerance,
        DominantFeather = s.DominantFeather,
        FrozenDomR = s.FrozenDomR,
        FrozenDomG = s.FrozenDomG,
        FrozenDomB = s.FrozenDomB,
        InkThreshold = s.InkThreshold,
        InkStrokeRadius = s.InkStrokeRadius,
        InkContrastBoost = s.InkContrastBoost,
        MotionFadeEnabled = s.MotionFadeEnabled,
        MotionSensitivity = s.MotionSensitivity,
        MotionFadeOpacity = s.MotionFadeOpacity,
        MotionRecoverySeconds = s.MotionRecoverySeconds,
        AiTeacherEnabled = s.AiTeacherEnabled,
        AiTeacherOpacity = s.AiTeacherOpacity
    };
}

public struct ForceFieldParams
{
    public bool Enabled;
    public int RadiusPx;
    public double HoleOpacity;
    public double Softness;

    public static ForceFieldParams FromSettings(AppSettings s) => new()
    {
        Enabled = s.ForceFieldEnabled,
        RadiusPx = s.ForceFieldRadius,
        HoleOpacity = s.ForceFieldOpacity,
        Softness = s.ForceFieldSoftness
    };

    public readonly bool EqualsParams(in ForceFieldParams other)
        => Enabled == other.Enabled
        && RadiusPx == other.RadiusPx
        && Math.Abs(HoleOpacity - other.HoleOpacity) < 0.001
        && Math.Abs(Softness - other.Softness) < 0.001;
}

/// <summary>
/// Zero-allocation unsafe BGRA32 transparency pipeline:
///   - Bilinear fixed-point crop & scale from PrintWindow DIB straight to internal buffer
///   - Mode A: Auto Dominant-Color Transparency (periodic histogram + sub-bin mean + feathered distance)
///   - Mode B: Pure Ink Mode (O(1) separable sliding-window RGB/Lum Box Blur high-pass)
///   - Mode C: Motion-Fade (160x90 rolling EMA background + slide-change reset + feathered dilation)
///   - Mode D: Optional low-FPS AI teacher mask blending
///   - Decoupled 30 FPS Pen Force-Field LUT composer with dirty-rect patching into Pbgra32 WriteableBitmap
/// </summary>
public sealed class ImageFilterPipeline
{
    private const int MotionW = 160;
    private const int MotionH = 90;
    private const int MotionCount = MotionW * MotionH;
    private const int HistBins = 4096; // 16 x 16 x 16
    private const int ForceLutSize = 512;

    // Resized frame buffers (re-allocated only when overlay dimensions change)
    private int _width;
    private int _height;
    private byte[] _blurH = Array.Empty<byte>();
    private int[] _colSumB = Array.Empty<int>();
    private int[] _colSumG = Array.Empty<int>();
    private int[] _colSumR = Array.Empty<int>();
    private int[] _motionMapX = Array.Empty<int>();
    private int[] _motionMapY = Array.Empty<int>();

    // Mode A histogram buffers
    private readonly int[] _hist = new int[HistBins];
    private byte _domR = 20;
    private byte _domG = 24;
    private byte _domB = 30;
    private double _lastDomAnalysisTime = -1000.0;
    private volatile bool _forceDomRefresh = true;
    private volatile bool _domInitialized;

    // Mode C fixed-size buffers (160x90)
    private readonly float[] _motionBg = new float[MotionCount];
    private readonly byte[] _motionCur = new byte[MotionCount];
    private readonly float[] _motionHold = new float[MotionCount];
    private readonly byte[] _motionDilated = new byte[MotionCount];
    private readonly byte[] _motionTmp = new byte[MotionCount];
    private readonly byte[] _motionMask = new byte[MotionCount];
    private bool _motionInitialized;
    private double _lastMotionTime = -1.0;

    // Pen Force-Field LUT (indexed by quantized normalized dist^2 in [0..ForceLutSize-1])
    private readonly byte[] _forceLut = new byte[ForceLutSize];
    private ForceFieldParams _cachedForceParams;
    private bool _forceLutInitialized;

    // Observable detected dominant color (lock-free packed 0x00RRGGBB)
    private volatile int _packedDominantColor = (20 << 16) | (24 << 8) | 30;

    public (byte R, byte G, byte B) DetectedDominantColor
    {
        get
        {
            int p = _packedDominantColor;
            return ((byte)((p >> 16) & 0xFF), (byte)((p >> 8) & 0xFF), (byte)(p & 0xFF));
        }
    }

    public void RequestDominantRefresh() => _forceDomRefresh = true;

    public void ResetMotionModel()
    {
        _motionInitialized = false;
        Array.Clear(_motionHold, 0, MotionCount);
        Array.Clear(_motionMask, 0, MotionCount);
    }

    private void EnsureBuffers(int width, int height)
    {
        if (_width == width && _height == height)
        {
            return;
        }

        _width = width;
        _height = height;
        _blurH = new byte[width * height * 3];
        _colSumB = new int[width];
        _colSumG = new int[width];
        _colSumR = new int[width];

        _motionMapX = new int[MotionW];
        _motionMapY = new int[MotionH];
        for (int x = 0; x < MotionW; x++)
        {
            _motionMapX[x] = (int)((x + 0.5) * width / MotionW);
            if (_motionMapX[x] >= width) _motionMapX[x] = width - 1;
        }
        for (int y = 0; y < MotionH; y++)
        {
            _motionMapY[y] = (int)((y + 0.5) * height / MotionH);
            if (_motionMapY[y] >= height) _motionMapY[y] = height - 1;
        }

        ResetMotionModel();
    }

    public unsafe void ProcessFrame(
        IntPtr srcBitsPtr,
        int srcWidth,
        int srcHeight,
        int srcStride,
        CropRegion crop,
        int dstWidth,
        int dstHeight,
        byte[] dstBgra,
        in FilterParams p,
        double nowSeconds,
        byte[]? aiMask,
        int aiMaskW,
        int aiMaskH)
    {
        if (srcBitsPtr == IntPtr.Zero || dstWidth <= 0 || dstHeight <= 0 || srcWidth <= 0 || srcHeight <= 0)
        {
            return;
        }

        EnsureBuffers(dstWidth, dstHeight);

        // Clamp crop region safely inside captured window bounds.
        int cx, cy, cw, ch;
        if (crop.IsValid)
        {
            cx = Math.Clamp(crop.X, 0, srcWidth - 1);
            cy = Math.Clamp(crop.Y, 0, srcHeight - 1);
            cw = Math.Clamp(crop.Width, 1, srcWidth - cx);
            ch = Math.Clamp(crop.Height, 1, srcHeight - cy);
        }
        else
        {
            cx = 0;
            cy = 0;
            cw = srcWidth;
            ch = srcHeight;
        }

        byte* srcBase = (byte*)srcBitsPtr;

        fixed (byte* dstPtr = dstBgra)
        {
            // 1. Crop & scale straight into dstBgra (alpha initialized to 255).
            ScaleCropBgra(srcBase, srcStride, cx, cy, cw, ch, dstPtr, dstWidth, dstHeight);

            bool useDom = p.FilterMode is SmartFilterMode.AutoDominant or SmartFilterMode.DominantAndPureInk;
            bool useInk = p.FilterMode is SmartFilterMode.PureInk or SmartFilterMode.DominantAndPureInk;

            // 2. Mode A: Auto Dominant-Color Transparency
            if (useDom)
            {
                if (p.FreezeDominantColor && !_forceDomRefresh)
                {
                    _domR = p.FrozenDomR;
                    _domG = p.FrozenDomG;
                    _domB = p.FrozenDomB;
                    _packedDominantColor = (_domR << 16) | (_domG << 8) | _domB;
                }
                else if (!_domInitialized || _forceDomRefresh || (nowSeconds - _lastDomAnalysisTime) >= p.DominantRefreshSeconds)
                {
                    AnalyzeDominantColor(dstPtr, dstWidth, dstHeight);
                    _lastDomAnalysisTime = nowSeconds;
                    _domInitialized = true;
                    _forceDomRefresh = false;
                }

                ApplyDominantColorAlpha(dstPtr, dstWidth * dstHeight, p.DominantTolerance, p.DominantFeather);
            }

            // 3. Mode B: Pure Ink Mode (O(1) sliding-window separable RGB/Lum high-pass)
            if (useInk)
            {
                bool combineWithExisting = (p.FilterMode == SmartFilterMode.DominantAndPureInk);
                ApplyPureInkAlpha(dstPtr, dstWidth, dstHeight, p.InkThreshold, p.InkStrokeRadius, p.InkContrastBoost, combineWithExisting);
            }

            // 4. Mode C: Motion-Fade (160x90 EMA background)
            if (p.MotionFadeEnabled)
            {
                UpdateMotionMask(dstPtr, dstWidth, dstHeight, p.MotionSensitivity, p.MotionRecoverySeconds, nowSeconds);
                ApplyGridMaskFade(dstPtr, dstWidth, dstHeight, _motionMask, MotionW, MotionH, p.MotionFadeOpacity);
            }
            else if (_motionInitialized)
            {
                ResetMotionModel();
            }

            // 5. Mode D: Optional AI teacher mask (already soft-feathered on its own grid)
            if (p.AiTeacherEnabled && aiMask is not null && aiMaskW > 0 && aiMaskH > 0)
            {
                ApplyGridMaskFade(dstPtr, dstWidth, dstHeight, aiMask, aiMaskW, aiMaskH, p.AiTeacherOpacity);
            }

            // 6. Master Opacity
            int masterByte = Math.Clamp((int)Math.Round(p.MasterOpacity * 255.0), 0, 255);
            if (masterByte < 255)
            {
                int count = dstWidth * dstHeight;
                for (int i = 0; i < count; i++)
                {
                    int idx = (i << 2) + 3;
                    dstPtr[idx] = (byte)Mul255(dstPtr[idx], masterByte);
                }
            }
        }
    }

    private static unsafe void ScaleCropBgra(
        byte* srcBase,
        int srcStride,
        int cropX,
        int cropY,
        int cropW,
        int cropH,
        byte* dstBase,
        int dstW,
        int dstH)
    {
        if (cropW == dstW && cropH == dstH)
        {
            int rowBytes = dstW * 4;
            for (int y = 0; y < dstH; y++)
            {
                byte* sRow = srcBase + (cropY + y) * srcStride + cropX * 4;
                byte* dRow = dstBase + y * rowBytes;
                Buffer.MemoryCopy(sRow, dRow, rowBytes, rowBytes);
                // Force opaque alpha; PrintWindow on Chromium surfaces may output 0 alpha.
                for (int x = 3; x < rowBytes; x += 4)
                {
                    dRow[x] = 255;
                }
            }
            return;
        }

        // Fixed-point 16.16 bilinear scaling for crisp handwritten strokes.
        long stepX = (dstW > 1) ? (((long)(cropW - 1) << 16) / (dstW - 1)) : 0;
        long stepY = (dstH > 1) ? (((long)(cropH - 1) << 16) / (dstH - 1)) : 0;
        int maxX = cropX + cropW - 1;
        int maxY = cropY + cropH - 1;

        long syFixed = 0;
        for (int y = 0; y < dstH; y++)
        {
            int sy = cropY + (int)(syFixed >> 16);
            int fy = (int)(syFixed & 0xFFFF);
            int ify = 65536 - fy;
            int sy1 = sy < maxY ? sy + 1 : maxY;

            byte* row0 = srcBase + sy * srcStride;
            byte* row1 = srcBase + sy1 * srcStride;
            byte* dRow = dstBase + y * dstW * 4;

            long sxFixed = 0;
            for (int x = 0; x < dstW; x++)
            {
                int sx = cropX + (int)(sxFixed >> 16);
                int fx = (int)(sxFixed & 0xFFFF);
                int ifx = 65536 - fx;
                int sx1 = sx < maxX ? sx + 1 : maxX;

                int o0 = sx << 2;
                int o1 = sx1 << 2;

                // 8-bit weights summing to 256 for overflow-free integer blend.
                int wx0 = ifx >> 8;
                int wx1 = 256 - wx0;
                int wy0 = ify >> 8;
                int wy1 = 256 - wy0;

                int w00 = wx0 * wy0;
                int w10 = wx1 * wy0;
                int w01 = wx0 * wy1;
                int w11 = wx1 * wy1;

                int b = (row0[o0] * w00 + row0[o1] * w10 + row1[o0] * w01 + row1[o1] * w11 + 32768) >> 16;
                int g = (row0[o0 + 1] * w00 + row0[o1 + 1] * w10 + row1[o0 + 1] * w01 + row1[o1 + 1] * w11 + 32768) >> 16;
                int r = (row0[o0 + 2] * w00 + row0[o1 + 2] * w10 + row1[o0 + 2] * w01 + row1[o1 + 2] * w11 + 32768) >> 16;

                int dIdx = x << 2;
                dRow[dIdx] = (byte)b;
                dRow[dIdx + 1] = (byte)g;
                dRow[dIdx + 2] = (byte)r;
                dRow[dIdx + 3] = 255;

                sxFixed += stepX;
            }
            syFixed += stepY;
        }
    }

    private unsafe void AnalyzeDominantColor(byte* bgra, int width, int height)
    {
        Array.Clear(_hist, 0, HistBins);

        const int sampleW = 64;
        const int sampleH = 36;
        int stepX = Math.Max(1, width / sampleW);
        int stepY = Math.Max(1, height / sampleH);

        for (int y = stepY / 2; y < height; y += stepY)
        {
            byte* row = bgra + y * width * 4;
            for (int x = stepX / 2; x < width; x += stepX)
            {
                int i = x << 2;
                int qr = row[i + 2] >> 4;
                int qg = row[i + 1] >> 4;
                int qb = row[i] >> 4;
                _hist[(qr << 8) | (qg << 4) | qb]++;
            }
        }

        int bestBin = 0;
        int bestCount = -1;
        for (int b = 0; b < HistBins; b++)
        {
            if (_hist[b] > bestCount)
            {
                bestCount = _hist[b];
                bestBin = b;
            }
        }

        int wr = (bestBin >> 8) & 0xF;
        int wg = (bestBin >> 4) & 0xF;
        int wb = bestBin & 0xF;

        // Refine exact mean across winning bin and ±1 neighboring bins.
        long sumR = 0, sumG = 0, sumB = 0, count = 0;
        for (int y = stepY / 2; y < height; y += stepY)
        {
            byte* row = bgra + y * width * 4;
            for (int x = stepX / 2; x < width; x += stepX)
            {
                int i = x << 2;
                int r = row[i + 2];
                int g = row[i + 1];
                int b = row[i];
                if (Math.Abs((r >> 4) - wr) <= 1 &&
                    Math.Abs((g >> 4) - wg) <= 1 &&
                    Math.Abs((b >> 4) - wb) <= 1)
                {
                    sumR += r;
                    sumG += g;
                    sumB += b;
                    count++;
                }
            }
        }

        if (count > 0)
        {
            _domR = (byte)(sumR / count);
            _domG = (byte)(sumG / count);
            _domB = (byte)(sumB / count);
            _packedDominantColor = (_domR << 16) | (_domG << 8) | _domB;
        }
    }

    private unsafe void ApplyDominantColorAlpha(byte* bgra, int pixelCount, int tolerance, int feather)
    {
        int domR = _domR;
        int domG = _domG;
        int domB = _domB;

        float tol = Math.Max(0, tolerance);
        float fth = Math.Max(1, feather);
        float outer = tol + fth;

        // Weighted distance squared: wDistSq = 2*dr^2 + 4*dg^2 + 3*db^2 (~ 3 * Euclidean^2).
        int tolSq = (int)(tol * tol * 3.0f);
        int outerSq = (int)(outer * outer * 3.0f);
        float invSpan255 = 255.0f / fth;

        for (int i = 0; i < pixelCount; i++)
        {
            int idx = i << 2;
            int db = bgra[idx] - domB;
            int dg = bgra[idx + 1] - domG;
            int dr = bgra[idx + 2] - domR;
            int wDistSq = 2 * dr * dr + 4 * dg * dg + 3 * db * db;

            if (wDistSq <= tolSq)
            {
                bgra[idx + 3] = 0;
            }
            else if (wDistSq < outerSq)
            {
                float dist = MathF.Sqrt(wDistSq * 0.33333334f);
                int a = (int)((dist - tol) * invSpan255);
                if (a < 0) a = 0;
                else if (a > 255) a = 255;
                bgra[idx + 3] = (byte)a;
            }
            // else leave at 255
        }
    }

    private unsafe void ApplyPureInkAlpha(
        byte* bgra,
        int width,
        int height,
        int threshold,
        int radius,
        double contrastBoost,
        bool combineWithExisting)
    {
        if (width < 4 || height < 4) return;
        int r = Math.Clamp(radius, 1, Math.Min(35, Math.Min(width, height) - 1));
        int winW = (r << 1) + 1;
        int invWin = (1 << 20) / winW;
        const int halfShift = 1 << 19;

        fixed (byte* blurH = _blurH)
        fixed (int* colSumB = _colSumB)
        fixed (int* colSumG = _colSumG)
        fixed (int* colSumR = _colSumR)
        {
            // Horizontal O(1) sliding-window pass into _blurH (packed B, G, R)
            for (int y = 0; y < height; y++)
            {
                byte* sRow = bgra + y * width * 4;
                byte* hRow = blurH + y * width * 3;

                int sumB = sRow[0] * (r + 1);
                int sumG = sRow[1] * (r + 1);
                int sumR = sRow[2] * (r + 1);

                for (int k = 1; k <= r; k++)
                {
                    int kx = k < width ? k : width - 1;
                    int ki = kx << 2;
                    sumB += sRow[ki];
                    sumG += sRow[ki + 1];
                    sumR += sRow[ki + 2];
                }

                for (int x = 0; x < width; x++)
                {
                    int hi = x * 3;
                    hRow[hi] = (byte)((sumB * invWin + halfShift) >> 20);
                    hRow[hi + 1] = (byte)((sumG * invWin + halfShift) >> 20);
                    hRow[hi + 2] = (byte)((sumR * invWin + halfShift) >> 20);

                    int xAdd = x + r + 1;
                    if (xAdd >= width) xAdd = width - 1;
                    int xRem = x - r;
                    if (xRem < 0) xRem = 0;

                    int iAdd = xAdd << 2;
                    int iRem = xRem << 2;
                    sumB += sRow[iAdd] - sRow[iRem];
                    sumG += sRow[iAdd + 1] - sRow[iRem + 1];
                    sumR += sRow[iAdd + 2] - sRow[iRem + 2];
                }
            }

            // Initialize vertical sliding-window column accumulators for y = 0
            int rowStrideH = width * 3;
            for (int x = 0; x < width; x++)
            {
                int hi = x * 3;
                colSumB[x] = blurH[hi] * (r + 1);
                colSumG[x] = blurH[hi + 1] * (r + 1);
                colSumR[x] = blurH[hi + 2] * (r + 1);
            }

            for (int k = 1; k <= r; k++)
            {
                int ky = k < height ? k : height - 1;
                byte* hRow = blurH + ky * rowStrideH;
                for (int x = 0; x < width; x++)
                {
                    int hi = x * 3;
                    colSumB[x] += hRow[hi];
                    colSumG[x] += hRow[hi + 1];
                    colSumR[x] += hRow[hi + 2];
                }
            }

            float boost = (float)contrastBoost;
            int thresh = threshold;

            // Vertical pass (row-by-row for cache locality) + high-pass ink alpha calculation
            for (int y = 0; y < height; y++)
            {
                byte* sRow = bgra + y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int bBlur = (colSumB[x] * invWin + halfShift) >> 20;
                    int gBlur = (colSumG[x] * invWin + halfShift) >> 20;
                    int rBlur = (colSumR[x] * invWin + halfShift) >> 20;

                    int i = x << 2;
                    int b = sRow[i];
                    int g = sRow[i + 1];
                    int red = sRow[i + 2];

                    int db = b - bBlur; if (db < 0) db = -db;
                    int dg = g - gBlur; if (dg < 0) dg = -dg;
                    int dr = red - rBlur; if (dr < 0) dr = -dr;

                    int lum = (77 * red + 150 * g + 29 * b) >> 8;
                    int lumBlur = (77 * rBlur + 150 * gBlur + 29 * bBlur) >> 8;
                    int dl = lum - lumBlur; if (dl < 0) dl = -dl;

                    int edge = dl;
                    if (dr > edge) edge = dr;
                    if (dg > edge) edge = dg;
                    if (db > edge) edge = db;

                    byte inkAlpha;
                    if (edge <= thresh)
                    {
                        inkAlpha = 0;
                    }
                    else
                    {
                        int a = (int)((edge - thresh) * boost);
                        inkAlpha = a >= 255 ? (byte)255 : (byte)a;
                    }

                    if (combineWithExisting)
                    {
                        // Mode A + B: suppress both slide background and flat uniform clothing.
                        if (inkAlpha < sRow[i + 3])
                        {
                            sRow[i + 3] = inkAlpha;
                        }
                    }
                    else
                    {
                        sRow[i + 3] = inkAlpha;
                    }
                }

                // Advance vertical sliding window to next row
                int yAdd = y + r + 1;
                if (yAdd >= height) yAdd = height - 1;
                int yRem = y - r;
                if (yRem < 0) yRem = 0;

                byte* addRow = blurH + yAdd * rowStrideH;
                byte* remRow = blurH + yRem * rowStrideH;
                for (int x = 0; x < width; x++)
                {
                    int hi = x * 3;
                    colSumB[x] += addRow[hi] - remRow[hi];
                    colSumG[x] += addRow[hi + 1] - remRow[hi + 1];
                    colSumR[x] += addRow[hi + 2] - remRow[hi + 2];
                }
            }
        }
    }

    private unsafe void UpdateMotionMask(
        byte* bgra,
        int width,
        int height,
        int sensitivity,
        double recoverySeconds,
        double nowSeconds)
    {
        // Downsample luminance into tiny 160x90 grid.
        for (int my = 0; my < MotionH; my++)
        {
            byte* row = bgra + _motionMapY[my] * width * 4;
            int outRow = my * MotionW;
            for (int mx = 0; mx < MotionW; mx++)
            {
                int i = _motionMapX[mx] << 2;
                int lum = (77 * row[i + 2] + 150 * row[i + 1] + 29 * row[i]) >> 8;
                _motionCur[outRow + mx] = (byte)lum;
            }
        }

        if (!_motionInitialized)
        {
            for (int i = 0; i < MotionCount; i++)
            {
                _motionBg[i] = _motionCur[i];
                _motionHold[i] = 0f;
                _motionMask[i] = 0;
            }
            _lastMotionTime = nowSeconds;
            _motionInitialized = true;
            return;
        }

        float dt = (float)Math.Clamp(nowSeconds - _lastMotionTime, 0.01, 0.5);
        _lastMotionTime = nowSeconds;

        // Higher sensitivity (1..100) => lower pixel intensity threshold.
        float motionThresh = Math.Clamp(55.0f - sensitivity * 0.48f, 6.0f, 54.0f);
        float recovery = (float)Math.Clamp(recoverySeconds, 0.3, 10.0);
        float decay = MathF.Exp(-dt / recovery);
        float bgNormalRate = 1.0f - MathF.Exp(-dt / 4.0f);
        float bgSlowRate = 1.0f - MathF.Exp(-dt / Math.Max(15.0f, recovery * 8.0f));

        // Detect wholesale slide change (> 60% of pixels changed) and reset background cleanly.
        int changedCount = 0;
        for (int i = 0; i < MotionCount; i++)
        {
            if (MathF.Abs(_motionCur[i] - _motionBg[i]) > motionThresh)
            {
                changedCount++;
            }
        }

        if (changedCount > (MotionCount * 3) / 5)
        {
            for (int i = 0; i < MotionCount; i++)
            {
                _motionBg[i] = _motionCur[i];
                _motionHold[i] = 0f;
                _motionMask[i] = 0;
            }
            return;
        }

        for (int i = 0; i < MotionCount; i++)
        {
            float cur = _motionCur[i];
            float bg = _motionBg[i];
            float diff = MathF.Abs(cur - bg);

            if (diff > motionThresh)
            {
                _motionHold[i] += (1.0f - _motionHold[i]) * 0.65f;
                _motionBg[i] = bg + (cur - bg) * bgSlowRate;
            }
            else
            {
                _motionHold[i] *= decay;
                _motionBg[i] = bg + (cur - bg) * bgNormalRate;
            }

            int v = (int)(_motionHold[i] * 255.0f);
            _motionTmp[i] = v >= 255 ? (byte)255 : (v <= 0 ? (byte)0 : (byte)v);
        }

        // 3x3 dilation so edges of moving hands/arms dim smoothly with body.
        for (int y = 0; y < MotionH; y++)
        {
            int y0 = y > 0 ? y - 1 : 0;
            int y1 = y < MotionH - 1 ? y + 1 : MotionH - 1;
            int rOff = y * MotionW;
            for (int x = 0; x < MotionW; x++)
            {
                int x0 = x > 0 ? x - 1 : 0;
                int x1 = x < MotionW - 1 ? x + 1 : MotionW - 1;
                byte maxVal = 0;
                for (int ny = y0; ny <= y1; ny++)
                {
                    int nr = ny * MotionW;
                    for (int nx = x0; nx <= x1; nx++)
                    {
                        byte c = _motionTmp[nr + nx];
                        if (c > maxVal) maxVal = c;
                    }
                }
                _motionDilated[rOff + x] = maxVal;
            }
        }

        // Fast separable feather blur (radius 2) on 160x90 -> ~10 px soft feather at display size.
        SoftBlurMask(_motionDilated, _motionTmp, _motionMask, MotionW, MotionH);
    }

    public static void SoftBlurMask(byte[] src, byte[] tmp, byte[] dst, int w, int h)
    {
        // Horizontal 5-tap box blur (radius 2)
        for (int y = 0; y < h; y++)
        {
            int rOff = y * w;
            for (int x = 0; x < w; x++)
            {
                int xm2 = x - 2; if (xm2 < 0) xm2 = 0;
                int xm1 = x - 1; if (xm1 < 0) xm1 = 0;
                int xp1 = x + 1; if (xp1 >= w) xp1 = w - 1;
                int xp2 = x + 2; if (xp2 >= w) xp2 = w - 1;
                int sum = src[rOff + xm2] + src[rOff + xm1] + src[rOff + x] + src[rOff + xp1] + src[rOff + xp2];
                tmp[rOff + x] = (byte)(sum / 5);
            }
        }

        // Vertical 5-tap box blur (radius 2)
        for (int y = 0; y < h; y++)
        {
            int ym2 = y - 2; if (ym2 < 0) ym2 = 0;
            int ym1 = y - 1; if (ym1 < 0) ym1 = 0;
            int yp1 = y + 1; if (yp1 >= h) yp1 = h - 1;
            int yp2 = y + 2; if (yp2 >= h) yp2 = h - 1;
            int o0 = ym2 * w;
            int o1 = ym1 * w;
            int o2 = y * w;
            int o3 = yp1 * w;
            int o4 = yp2 * w;
            for (int x = 0; x < w; x++)
            {
                int sum = tmp[o0 + x] + tmp[o1 + x] + tmp[o2 + x] + tmp[o3 + x] + tmp[o4 + x];
                dst[o2 + x] = (byte)(sum / 5);
            }
        }
    }

    private static unsafe void ApplyGridMaskFade(
        byte* bgra,
        int dstW,
        int dstH,
        byte[] mask,
        int maskW,
        int maskH,
        double fadeOpacity)
    {
        int fadeByte = Math.Clamp((int)Math.Round(fadeOpacity * 255.0), 0, 255);
        int attenuateSpan = 255 - fadeByte; // max drop when mask == 255
        if (attenuateSpan <= 0 || maskW < 2 || maskH < 2 || dstW < 1 || dstH < 1) return;

        long stepX = dstW > 1 ? (((long)(maskW - 1) << 8) / (dstW - 1)) : 0;
        long stepY = dstH > 1 ? (((long)(maskH - 1) << 8) / (dstH - 1)) : 0;

        fixed (byte* mPtr = mask)
        {
            long syFixed = 0;
            for (int y = 0; y < dstH; y++)
            {
                int my0 = (int)(syFixed >> 8);
                int my1 = my0 < maskH - 1 ? my0 + 1 : my0;
                int wy1 = (int)(syFixed & 0xFF);
                int wy0 = 256 - wy1;

                byte* mr0 = mPtr + my0 * maskW;
                byte* mr1 = mPtr + my1 * maskW;
                byte* dRow = bgra + y * dstW * 4;

                long sxFixed = 0;
                for (int x = 0; x < dstW; x++)
                {
                    int aIdx = (x << 2) + 3;
                    byte curA = dRow[aIdx];
                    if (curA != 0)
                    {
                        int mx0 = (int)(sxFixed >> 8);
                        int mx1 = mx0 < maskW - 1 ? mx0 + 1 : mx0;
                        int wx1 = (int)(sxFixed & 0xFF);
                        int wx0 = 256 - wx1;

                        int top = mr0[mx0] * wx0 + mr0[mx1] * wx1;
                        int bot = mr1[mx0] * wx0 + mr1[mx1] * wx1;
                        int m = (top * wy0 + bot * wy1 + 32768) >> 16;

                        if (m > 0)
                        {
                            int mult = 255 - Mul255(m, attenuateSpan);
                            dRow[aIdx] = (byte)Mul255(curA, mult);
                        }
                    }
                    sxFixed += stepX;
                }
                syFixed += stepY;
            }
        }
    }

    private void EnsureForceFieldLut(in ForceFieldParams fp)
    {
        if (_forceLutInitialized && _cachedForceParams.EqualsParams(fp))
        {
            return;
        }

        _cachedForceParams = fp;
        _forceLutInitialized = true;

        float holeOp = (float)Math.Clamp(fp.HoleOpacity, 0.0, 0.5);
        float softness = (float)Math.Clamp(fp.Softness, 0.0, 1.0);
        float rInner = Math.Clamp(1.0f - softness, 0.0f, 0.99f);

        for (int i = 0; i < ForceLutSize; i++)
        {
            float dNorm = MathF.Sqrt(i / (float)(ForceLutSize - 1));
            float mult;
            if (dNorm <= rInner)
            {
                mult = holeOp;
            }
            else if (dNorm >= 1.0f)
            {
                mult = 1.0f;
            }
            else
            {
                float t = (dNorm - rInner) / (1.0f - rInner);
                float smooth = t * t * (3.0f - 2.0f * t);
                mult = holeOp + (1.0f - holeOp) * smooth;
            }
            _forceLut[i] = (byte)Math.Clamp((int)MathF.Round(mult * 255.0f), 0, 255);
        }
    }

    /// <summary>
    /// Writes a rectangular patch from straight BGRA base buffer into Pbgra32 WriteableBitmap back-buffer,
    /// applying the Pen Force-Field radial LUT and exact premultiplication in a single pass.
    /// </summary>
    public unsafe void ComposePatchToPbgra32(
        byte[] baseBgra,
        int width,
        int height,
        IntPtr backBufferPtr,
        int backStride,
        int patchX,
        int patchY,
        int patchW,
        int patchH,
        in ForceFieldParams fp,
        int cursorX,
        int cursorY,
        int radiusBmp)
    {
        if (backBufferPtr == IntPtr.Zero || width <= 0 || height <= 0) return;

        int x0 = Math.Clamp(patchX, 0, width);
        int y0 = Math.Clamp(patchY, 0, height);
        int x1 = Math.Clamp(patchX + patchW, 0, width);
        int y1 = Math.Clamp(patchY + patchH, 0, height);
        if (x1 <= x0 || y1 <= y0) return;

        bool applyForce = fp.Enabled && radiusBmp > 4;
        int rSq = radiusBmp * radiusBmp;
        float lutScale = applyForce ? (ForceLutSize - 1) / (float)rSq : 0f;

        if (applyForce)
        {
            EnsureForceFieldLut(fp);
        }

        byte* dstBase = (byte*)backBufferPtr;

        fixed (byte* srcBase = baseBgra)
        fixed (byte* lut = _forceLut)
        {
            for (int y = y0; y < y1; y++)
            {
                byte* sRow = srcBase + y * width * 4;
                byte* dRow = dstBase + y * backStride;

                int dy = y - cursorY;
                int dySq = dy * dy;
                bool rowInCircle = applyForce && dySq < rSq;

                for (int x = x0; x < x1; x++)
                {
                    int i = x << 2;
                    int b = sRow[i];
                    int g = sRow[i + 1];
                    int r = sRow[i + 2];
                    int a = sRow[i + 3];

                    if (rowInCircle && a != 0)
                    {
                        int dx = x - cursorX;
                        int dSq = dx * dx + dySq;
                        if (dSq < rSq)
                        {
                            int lutIdx = (int)(dSq * lutScale);
                            if (lutIdx >= ForceLutSize) lutIdx = ForceLutSize - 1;
                            a = Mul255(a, lut[lutIdx]);
                        }
                    }

                    if (a == 0)
                    {
                        dRow[i] = 0;
                        dRow[i + 1] = 0;
                        dRow[i + 2] = 0;
                        dRow[i + 3] = 0;
                    }
                    else if (a == 255)
                    {
                        dRow[i] = (byte)b;
                        dRow[i + 1] = (byte)g;
                        dRow[i + 2] = (byte)r;
                        dRow[i + 3] = 255;
                    }
                    else
                    {
                        dRow[i] = (byte)Mul255(b, a);
                        dRow[i + 1] = (byte)Mul255(g, a);
                        dRow[i + 2] = (byte)Mul255(r, a);
                        dRow[i + 3] = (byte)a;
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Mul255(int a, int b)
    {
        int t = a * b + 128;
        return (t + (t >> 8)) >> 8;
    }
}
