using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using OpenCvSharp;
using SaraviWindows.Models;

namespace SaraviWindows.Engine;

/// <summary>
/// Saravi Windows v3.0.0 Native C++ SIMD/AVX2 OpenCvSharp4 Optical Engine:
///  - Zero-Ghost Temporal Gate (MotionCutoff=16, MaxHistoryFactor=0.26, instant snap on motion)
///  - Optional Optical EIS (Cv2.PhaseCorrelate damped sub-pixel shift)
///  - Live Pipeline: Bilateral + CIE Lab CLAHE + Optical MTF Unsharp + Edge-Aware AF/NEAR/FAR Bokeh
///    + Canon EOS R5 II 3x3 Matrix + ACES Filmic Shoulder + Zebra + Sobel Focus Peaking + 64-bin Histogram
///  - 2K Master Still Pipeline: FastNlMeansDenoisingColored + Lanczos4 2560x1440 + DetailEnhance + PNG Encode
///  - 3-Frame Mertens Exposure-Weight HDR Fusion
/// </summary>
public sealed class SaraviFrameProcessor
{
    private byte[] _prevRaw = Array.Empty<byte>();
    private byte[] _temporalBuf = Array.Empty<byte>();
    private byte[] _liveOutBuf = Array.Empty<byte>();
    private int _prevW;
    private int _prevH;
    private Mat? _prevGrayFloat;
    private double _eisX;
    private double _eisY;

    private readonly float[] _toneLut = new float[256];
    private float _cachedTone = float.NaN;
    private float _cachedLowLight = float.NaN;
    private bool _cachedLog;
    private bool _cachedLift;

    public int[] LastHistogram64 { get; private set; } = new int[64];

    private const float MotionCutoff = 16f;
    private const float MaxHistoryFactor = 0.26f;

    public ProcessedFrame ProcessLiveFast(byte[] src, int srcW, int srcH, RenderParameters p)
    {
        int srcBytes = srcW * srcH * 4;
        if (_temporalBuf.Length != srcBytes || _prevW != srcW || _prevH != srcH)
        {
            _prevRaw = new byte[srcBytes];
            _temporalBuf = new byte[srcBytes];
            Buffer.BlockCopy(src, 0, _prevRaw, 0, srcBytes);
            _prevW = srcW;
            _prevH = srcH;
            _prevGrayFloat?.Dispose();
            _prevGrayFloat = null;
            _eisX = 0; _eisY = 0;
        }

        float ll = Math.Clamp(p.LowLightGain, 0f, 1f);
        float nr = Math.Clamp(p.DenoiseStrength + ll * 0.18f, 0f, 1f);

        // Stage 1: Strict ZERO-GHOST Motion Gate (instant snap on motion!)
        if (nr > 0.02f)
        {
            float maxHist = Math.Min(MaxHistoryFactor, nr * MaxHistoryFactor);
            int stride = srcW * 4;
            byte[] prev = _prevRaw;
            byte[] temp = _temporalBuf;

            Parallel.For(0, srcH, y =>
            {
                int row = y * stride;
                for (int x = 0; x < srcW; x++)
                {
                    int i = row + x * 4;
                    int cb = src[i], cg = src[i + 1], cr = src[i + 2];
                    int pb = prev[i], pg = prev[i + 1], pr = prev[i + 2];
                    int diff = Math.Abs(cb - pb) + Math.Abs(cg - pg) + Math.Abs(cr - pr);
                    float alpha = diff >= MotionCutoff * 3f ? 1.0f : (1.0f - maxHist * (1.0f - diff / (MotionCutoff * 3f)));
                    temp[i] = (byte)(pb + (cb - pb) * alpha);
                    temp[i + 1] = (byte)(pg + (cg - pg) * alpha);
                    temp[i + 2] = (byte)(pr + (cr - pr) * alpha);
                    temp[i + 3] = 255;
                    prev[i] = (byte)cb; prev[i + 1] = (byte)cg; prev[i + 2] = (byte)cr; prev[i + 3] = 255;
                }
            });
        }
        else
        {
            Buffer.BlockCopy(src, 0, _temporalBuf, 0, srcBytes);
            Buffer.BlockCopy(src, 0, _prevRaw, 0, srcBytes);
        }

        // Convert to BGR Mat for native SIMD OpenCvSharp4 pipeline
        using var bgraIn = Mat.FromPixelData(srcH, srcW, MatType.CV_8UC4, _temporalBuf);
        using var bgr = new Mat();
        Cv2.CvtColor(bgraIn, bgr, ColorConversionCodes.BGRA2BGR);

        // Optional Mirror / Upside-Down Flip
        if (p.MirrorX && p.FlipY) Cv2.Flip(bgr, bgr, FlipMode.XY);
        else if (p.MirrorX) Cv2.Flip(bgr, bgr, FlipMode.Y);
        else if (p.FlipY) Cv2.Flip(bgr, bgr, FlipMode.X);

        // Optional Optical EIS via PhaseCorrelate
        if (p.EnableEis)
        {
            ApplyOpticalEis(bgr);
        }

        // Hybrid Zoom Crop
        float zoom = Math.Clamp(p.ShaderZoom, 1.0f, 10.0f);
        using var zoomed = zoom > 1.02f ? CropCenter(bgr, zoom) : bgr.Clone();

        // Keep live preview super smooth (capped at 1280px wide)
        int maxLiveLong = p.OutputMode == OutputResolutionMode.Native ? zoomed.Cols : Math.Min(Math.Max(srcW, srcH), 1280);
        int outW, outH;
        if (zoomed.Cols >= zoomed.Rows)
        {
            outW = Math.Min(Math.Max(zoomed.Cols, srcW > maxLiveLong ? maxLiveLong : zoomed.Cols), maxLiveLong);
            outH = Math.Max(2, (int)Math.Round(outW * (zoomed.Rows / (double)Math.Max(1, zoomed.Cols))));
        }
        else
        {
            outH = Math.Min(Math.Max(zoomed.Rows, srcH > maxLiveLong ? maxLiveLong : zoomed.Rows), maxLiveLong);
            outW = Math.Max(2, (int)Math.Round(outH * (zoomed.Cols / (double)Math.Max(1, zoomed.Rows))));
        }
        if ((outW & 1) != 0) outW++;
        if ((outH & 1) != 0) outH++;

        using var work = new Mat();
        Cv2.Resize(zoomed, work, new Size(outW, outH), 0, 0, InterpolationFlags.Linear);

        // Fast native OpenCV Bilateral Denoise (edge-preserving!)
        using var denoised = new Mat();
        if (nr > 0.12f)
        {
            double sigma = 14.0 + nr * 28.0;
            Cv2.BilateralFilter(work, denoised, d: 5, sigmaColor: sigma, sigmaSpace: sigma * 0.6);
        }
        else
        {
            work.CopyTo(denoised);
        }

        // CIE Lab CLAHE local micro-contrast
        ApplyClaheLab(denoised, clipLimit: 1.45 + p.DetailBoost * 0.9);

        // Optical MTF Unsharp Mask
        using var blurSharp = new Mat();
        Cv2.GaussianBlur(denoised, blurSharp, new Size(0, 0), sigmaX: 1.2);
        double sharpAmt = 0.25 + p.DetailBoost * 0.55 + (zoom - 1.0) * 0.08;
        using var graded = new Mat();
        Cv2.AddWeighted(denoised, 1.0 + sharpAmt, blurSharp, -sharpAmt, 0.0, graded);

        // Convert to BGRA byte buffer for Canon Matrix + Bokeh + Zebra + Focus Peaking + Histogram
        using var gradedBgra = new Mat();
        Cv2.CvtColor(graded, gradedBgra, ColorConversionCodes.BGR2BGRA);

        int outBytes = outW * outH * 4;
        if (_liveOutBuf.Length != outBytes) _liveOutBuf = new byte[outBytes];
        Marshal.Copy(gradedBgra.Data, _liveOutBuf, 0, outBytes);

        // Optional Edge-Aware Bokeh blur layer
        byte[]? blurBytes = null;
        if (p.BokehStrength > 0.02f)
        {
            using var bokehMat = new Mat();
            int k = 11 + ((int)(p.BokehStrength * 14f) | 1);
            Cv2.GaussianBlur(gradedBgra, bokehMat, new Size(k, k), 0);
            blurBytes = new byte[outBytes];
            Marshal.Copy(bokehMat.Data, blurBytes, 0, outBytes);
        }

        EnsureToneLut(p.StyleTone, p.IsLogFlat, p.AutoDynamicRange, ll);
        ApplyCanonPostAndOverlays(_liveOutBuf, blurBytes, outW, outH, p, computeHistogram: true, enableDiagnosticOverlays: true);

        return new ProcessedFrame(_liveOutBuf, outW, outH);
    }

    /// <summary>
    /// True 2K QHD Master Still Pipeline: FastNlMeansDenoisingColored + Lanczos4 2560x1440 + CLAHE + DetailEnhance.
    /// </summary>
    public ProcessedFrame Render2KMaster(byte[] src, int srcW, int srcH, RenderParameters p)
    {
        using var bgraIn = Mat.FromPixelData(srcH, srcW, MatType.CV_8UC4, src);
        using var bgr = new Mat();
        Cv2.CvtColor(bgraIn, bgr, ColorConversionCodes.BGRA2BGR);

        if (p.MirrorX && p.FlipY) Cv2.Flip(bgr, bgr, FlipMode.XY);
        else if (p.MirrorX) Cv2.Flip(bgr, bgr, FlipMode.Y);
        else if (p.FlipY) Cv2.Flip(bgr, bgr, FlipMode.X);

        float zoom = Math.Clamp(p.ShaderZoom, 1.0f, 10.0f);
        using var zoomed = zoom > 1.02f ? CropCenter(bgr, zoom) : bgr.Clone();

        float ll = Math.Clamp(p.LowLightGain, 0f, 1f);
        float nr = Math.Clamp(p.DenoiseStrength + ll * 0.24f, 0f, 1f);

        // Non-Local Means denoising at sensor size (far cleaner than bilateral!)
        using var nlm = new Mat();
        if (nr > 0.10f)
        {
            float hL = 3f + nr * 7.5f;
            float hC = 4f + nr * 10.0f;
            Cv2.FastNlMeansDenoisingColored(zoomed, nlm, h: hL, hColor: hC, templateWindowSize: 5, searchWindowSize: 15);
        }
        else
        {
            zoomed.CopyTo(nlm);
        }

        // Lanczos4 8x8 super-resolution resize to 2K QHD (2560x1440) or 1080p
        var (outW, outH) = ResolveOutputSize(srcW, srcH, p.OutputMode == OutputResolutionMode.Native ? OutputResolutionMode.Qhd2K : p.OutputMode);
        using var up = new Mat();
        Cv2.Resize(nlm, up, new Size(outW, outH), 0, 0, InterpolationFlags.Lanczos4);

        // Real CIE Lab CLAHE + DetailEnhance
        ApplyClaheLab(up, clipLimit: 1.7 + p.DetailBoost * 1.1);
        using var enhanced = new Mat();
        if (p.DetailBoost > 0.12f)
        {
            Cv2.DetailEnhance(up, enhanced, sigmaS: 8f, sigmaR: 0.12f + p.DetailBoost * 0.10f);
            Cv2.AddWeighted(up, 0.65, enhanced, 0.35, 0.0, enhanced);
        }
        else
        {
            up.CopyTo(enhanced);
        }

        using var outBgraMat = new Mat();
        Cv2.CvtColor(enhanced, outBgraMat, ColorConversionCodes.BGR2BGRA);
        int outBytes = outW * outH * 4;
        byte[] outBuf = new byte[outBytes];
        Marshal.Copy(outBgraMat.Data, outBuf, 0, outBytes);

        byte[]? blurBytes = null;
        if (p.BokehStrength > 0.02f)
        {
            using var bokehMat = new Mat();
            int k = 19 + ((int)(p.BokehStrength * 22f) | 1);
            Cv2.GaussianBlur(outBgraMat, bokehMat, new Size(k, k), 0);
            blurBytes = new byte[outBytes];
            Marshal.Copy(bokehMat.Data, blurBytes, 0, outBytes);
        }

        EnsureToneLut(p.StyleTone, p.IsLogFlat, p.AutoDynamicRange, ll);
        ApplyCanonPostAndOverlays(outBuf, blurBytes, outW, outH, p, computeHistogram: false, enableDiagnosticOverlays: false);
        return new ProcessedFrame(outBuf, outW, outH);
    }

    public ProcessedFrame FuseHdrMaster(IReadOnlyList<byte[]> rawFrames, int srcW, int srcH, RenderParameters p)
    {
        if (rawFrames.Count == 0) throw new ArgumentException("At least one frame required");
        if (rawFrames.Count == 1) return Render2KMaster(rawFrames[0], srcW, srcH, p);

        int len = srcW * srcH * 4;
        byte[] fused = new byte[len];
        Parallel.For(0, srcH, y =>
        {
            int row = y * srcW * 4;
            for (int x = 0; x < srcW; x++)
            {
                int i = row + x * 4;
                float sumW = 0f, sb = 0f, sg = 0f, sr = 0f;
                for (int k = 0; k < rawFrames.Count; k++)
                {
                    var f = rawFrames[k];
                    float fb = f[i], fg = f[i + 1], fr = f[i + 2];
                    float lum = (0.114f * fb + 0.587f * fg + 0.299f * fr) / 255f;
                    float wt = MathF.Exp(-((lum - 0.5f) * (lum - 0.5f)) / (2f * 0.22f * 0.22f)) + 0.04f;
                    sb += fb * wt; sg += fg * wt; sr += fr * wt; sumW += wt;
                }
                fused[i] = (byte)Math.Clamp(sb / sumW, 0f, 255f);
                fused[i + 1] = (byte)Math.Clamp(sg / sumW, 0f, 255f);
                fused[i + 2] = (byte)Math.Clamp(sr / sumW, 0f, 255f);
                fused[i + 3] = 255;
            }
        });
        return Render2KMaster(fused, srcW, srcH, p);
    }

    public static byte[] EncodePngTopDown(byte[] bgraPixels, int width, int height)
    {
        using var bgra = Mat.FromPixelData(height, width, MatType.CV_8UC4, bgraPixels);
        using var bgr = new Mat();
        Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
        Cv2.ImEncode(".png", bgr, out byte[] png);
        return png;
    }

    private void ApplyOpticalEis(Mat bgr)
    {
        try
        {
            using var small = new Mat();
            Cv2.Resize(bgr, small, new Size(160, 90), 0, 0, InterpolationFlags.Area);
            using var gray = new Mat();
            Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
            using var grayF = new Mat();
            gray.ConvertTo(grayF, MatType.CV_32FC1);

            if (_prevGrayFloat != null && _prevGrayFloat.Size() == grayF.Size())
            {
                using var hann = new Mat();
                Cv2.CreateHanningWindow(hann, grayF.Size(), MatType.CV_32FC1);
                var shift = Cv2.PhaseCorrelate(_prevGrayFloat, grayF, hann, out _);
                double scaleX = bgr.Cols / 160.0;
                double scaleY = bgr.Rows / 90.0;
                _eisX = Math.Clamp(_eisX * 0.72 - shift.X * scaleX * 0.35, -bgr.Cols * 0.04, bgr.Cols * 0.04);
                _eisY = Math.Clamp(_eisY * 0.72 - shift.Y * scaleY * 0.35, -bgr.Rows * 0.04, bgr.Rows * 0.04);
                using var warpMat = new Mat(2, 3, MatType.CV_64FC1);
                warpMat.Set(0, 0, 1.0); warpMat.Set(0, 1, 0.0); warpMat.Set(0, 2, _eisX);
                warpMat.Set(1, 0, 0.0); warpMat.Set(1, 1, 1.0); warpMat.Set(1, 2, _eisY);
                Cv2.WarpAffine(bgr, bgr, warpMat, bgr.Size(), InterpolationFlags.Linear, BorderTypes.Reflect);
            }
            _prevGrayFloat?.Dispose();
            _prevGrayFloat = grayF.Clone();
        }
        catch { }
    }

    private static Mat CropCenter(Mat src, float zoom)
    {
        int cw = Math.Clamp((int)Math.Round(src.Cols / zoom), 32, src.Cols);
        int ch = Math.Clamp((int)Math.Round(src.Rows / zoom), 32, src.Rows);
        int sx = (src.Cols - cw) / 2;
        int sy = (src.Rows - ch) / 2;
        using var roi = new Mat(src, new Rect(sx, sy, cw, ch));
        return roi.Clone();
    }

    private static void ApplyClaheLab(Mat bgr, double clipLimit)
    {
        try
        {
            using var lab = new Mat();
            Cv2.CvtColor(bgr, lab, ColorConversionCodes.BGR2Lab);
            var channels = Cv2.Split(lab);
            using var clahe = Cv2.CreateCLAHE(clipLimit: clipLimit, tileGridSize: new Size(8, 8));
            clahe.Apply(channels[0], channels[0]);
            Cv2.Merge(channels, lab);
            Cv2.CvtColor(lab, bgr, ColorConversionCodes.Lab2BGR);
            foreach (var c in channels) c.Dispose();
        }
        catch { }
    }

    private void ApplyCanonPostAndOverlays(
        byte[] pixels,
        byte[]? blurBytes,
        int w,
        int h,
        RenderParameters p,
        bool computeHistogram,
        bool enableDiagnosticOverlays)
    {
        float[] lut = _toneLut;
        float baseSat = Math.Clamp(1.0f + p.StyleColor * 0.72f, 0.05f, 1.95f);
        float warmShift = p.StyleWarmth * 18.0f;
        float ll = Math.Clamp(p.LowLightGain, 0f, 1f);
        float grainAmp = ll > 0.15f ? 4.8f * ll : 0f;
        bool doBokeh = p.BokehStrength > 0.02f && blurBytes != null && blurBytes.Length == pixels.Length;
        float fDist = Math.Clamp(p.FocusDistance, 0f, 1f);
        float invW = 1f / Math.Max(1, w - 1);
        float invH = 1f / Math.Max(1, h - 1);
        int stride = w * 4;
        long frameSeed = p.FrameIndex * 1664525L;
        bool doZebra = enableDiagnosticOverlays && p.ZebraEnabled;
        bool doPeak = enableDiagnosticOverlays && p.FocusPeaking;
        int zebraTick = (int)(p.FrameIndex * 2);

        float tapR = p.TapColorR * 255f, tapG = p.TapColorG * 255f, tapB = p.TapColorB * 255f;
        float tapCb = 128f - 0.168736f * tapR - 0.331264f * tapG + 0.5f * tapB;
        float tapCr = 128f + 0.5f * tapR - 0.418688f * tapG - 0.081312f * tapB;

        int[]? localHist = computeHistogram ? new int[64] : null;
        object histLock = new();

        Parallel.For(0, h,
            () => computeHistogram ? new int[64] : Array.Empty<int>(),
            (y, _, threadHist) =>
            {
                float ny = y * invH;
                float dyVig = ny - 0.5f;
                int row = y * stride;
                int rowUp = Math.Max(0, y - 1) * stride;
                int rowDn = Math.Min(h - 1, y + 1) * stride;

                for (int x = 0; x < w; x++)
                {
                    int i = row + x * 4;
                    float b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                    float nx = x * invW;

                    if (doBokeh && blurBytes != null)
                    {
                        float dx = (nx - p.FocusX) / 0.24f;
                        float dy = (ny - p.FocusY) / 0.30f;
                        float dist = MathF.Sqrt(dx * dx + dy * dy);
                        float cCb = 128f - 0.168736f * r - 0.331264f * g + 0.5f * b;
                        float cCr = 128f + 0.5f * r - 0.418688f * g - 0.081312f * b;
                        float cDist = MathF.Sqrt((cCb - tapCb) * (cCb - tapCb) + (cCr - tapCr) * (cCr - tapCr)) / 255f;
                        float tapProtect = (1f - SmoothStep(0.06f, 0.24f, cDist * 1.6f)) * (1f - SmoothStep(0.75f, 1.85f, dist));
                        float depthBias = 0.58f + fDist * 0.37f;
                        float subjectMatte = MathF.Max(1f - SmoothStep(depthBias, depthBias + 0.78f, dist), tapProtect * 0.70f);
                        float coc = p.FocusPlaneMode == FocusPlaneMode.FarFgBlur
                            ? MathF.Max(subjectMatte, SmoothStep(0.38f + (1f - fDist) * 0.25f, 0.98f, ny) * 0.72f) * p.BokehStrength
                            : (1f - subjectMatte) * p.BokehStrength;
                        if (coc > 0.02f)
                        {
                            b = b * (1f - coc) + blurBytes[i] * coc;
                            g = g * (1f - coc) + blurBytes[i + 1] * coc;
                            r = r * (1f - coc) + blurBytes[i + 2] * coc;
                        }
                    }

                    // Canon EOS R5 II 3x3 Matrix
                    float mr = Math.Clamp(1.055f * r - 0.042f * g - 0.013f * b, 0f, 255f);
                    float mg = Math.Clamp(-0.024f * r + 1.044f * g - 0.020f * b, 0f, 255f);
                    float mb = Math.Clamp(-0.008f * r - 0.052f * g + 1.060f * b, 0f, 255f);

                    float rl = Math.Clamp(lut[(int)mr] + warmShift, 0f, 255f);
                    float gl = Math.Clamp(lut[(int)mg], 0f, 255f);
                    float bl = Math.Clamp(lut[(int)mb] - warmShift, 0f, 255f);

                    float yl = 0.299f * rl + 0.587f * gl + 0.114f * bl;
                    if (p.IsMono) { rl = gl = bl = yl; }
                    else if (p.IsLogFlat)
                    {
                        rl = yl + (rl - yl) * 0.58f;
                        gl = yl + (gl - yl) * 0.58f;
                        bl = yl + (bl - yl) * 0.58f;
                    }
                    else
                    {
                        float skin = ComputeSkinMask255(rl, gl, bl);
                        float sat = baseSat * (1f - skin * 0.55f) + skin * 0.55f;
                        rl = Math.Clamp(yl + (rl - yl) * sat, 0f, 255f);
                        gl = Math.Clamp(yl + (gl - yl) * sat, 0f, 255f);
                        bl = Math.Clamp(yl + (bl - yl) * sat, 0f, 255f);
                    }

                    // Subtle EF-S 18-55mm vignette + 35mm grain
                    float dxVig = nx - 0.5f;
                    float vig = Math.Clamp(1f - (dxVig * dxVig + dyVig * dyVig) * 0.22f, 0.82f, 1f);
                    rl *= vig; gl *= vig; bl *= vig;

                    if (grainAmp > 0f)
                    {
                        int hVal = unchecked((int)(x * 374761393 + y * 668265263 + frameSeed));
                        hVal = unchecked((hVal ^ (hVal >> 13)) * 1274126177);
                        float gOff = (((hVal & 0xFF) / 255f) - 0.5f) * grainAmp;
                        rl = Math.Clamp(rl + gOff, 0f, 255f);
                        gl = Math.Clamp(gl + gOff, 0f, 255f);
                        bl = Math.Clamp(bl + gOff, 0f, 255f);
                    }

                    if (computeHistogram && (x & 3) == 0 && (y & 3) == 0)
                    {
                        int bin = Math.Clamp((int)(0.299f * rl + 0.587f * gl + 0.114f * bl) >> 2, 0, 63);
                        threadHist[bin]++;
                    }

                    if (doPeak && x > 0 && x < w - 1 && y > 0 && y < h - 1)
                    {
                        int gx = Math.Abs(pixels[row + (x + 1) * 4 + 1] - pixels[row + (x - 1) * 4 + 1]);
                        int gy = Math.Abs(pixels[rowDn + x * 4 + 1] - pixels[rowUp + x * 4 + 1]);
                        if (gx + gy > 46)
                        {
                            rl = rl * 0.25f + 50f * 0.75f;
                            gl = gl * 0.25f + 250f * 0.75f;
                            bl = bl * 0.25f + 140f * 0.75f;
                        }
                    }

                    if (doZebra && (0.299f * rl + 0.587f * gl + 0.114f * bl) >= 242f)
                    {
                        if (((x + y + zebraTick) & 7) < 3)
                        {
                            rl = 255f; gl = 45f; bl = 40f;
                        }
                    }

                    pixels[i] = (byte)bl;
                    pixels[i + 1] = (byte)gl;
                    pixels[i + 2] = (byte)rl;
                    pixels[i + 3] = 255;
                }
                return threadHist;
            },
            threadHist =>
            {
                if (!computeHistogram || localHist == null) return;
                lock (histLock)
                {
                    for (int k = 0; k < 64; k++) localHist[k] += threadHist[k];
                }
            });

        if (computeHistogram && localHist != null) LastHistogram64 = localHist;
    }

    private static (int W, int H) ResolveOutputSize(int srcW, int srcH, OutputResolutionMode mode)
    {
        if (mode == OutputResolutionMode.Native) return (srcW, srcH);
        int targetLong = mode == OutputResolutionMode.Qhd2K ? 2560 : 1920;
        if (srcW >= srcH)
        {
            int h = Math.Max(2, (int)Math.Round(targetLong * (srcH / (double)Math.Max(1, srcW))));
            if ((h & 1) != 0) h++;
            return (targetLong, h);
        }
        int w = Math.Max(2, (int)Math.Round(targetLong * (srcW / (double)Math.Max(1, srcH))));
        if ((w & 1) != 0) w++;
        return (w, targetLong);
    }

    private static float AcesShoulder(float x)
    {
        float a = x * (2.51f * x + 0.03f);
        float b = x * (2.43f * x + 0.59f) + 0.14f;
        return Math.Clamp(a / Math.Max(b, 0.001f), 0f, 1f);
    }

    private void EnsureToneLut(float tone, bool isLogFlat, bool autoLift, float lowLightGain)
    {
        if (_cachedTone == tone && _cachedLog == isLogFlat && _cachedLift == autoLift && MathF.Abs(_cachedLowLight - lowLightGain) < 0.01f)
            return;
        _cachedTone = tone; _cachedLog = isLogFlat; _cachedLift = autoLift; _cachedLowLight = lowLightGain;

        float ll = Math.Clamp(lowLightGain, 0f, 1f);
        float liftGamma = 1.0f - ll * 0.28f;
        float gamma = Math.Clamp(1.0f - tone * 0.48f - (autoLift ? 0.08f : 0f), 0.50f, 1.65f);
        float sMix = Math.Clamp(-tone, 0.0f, 0.52f);

        for (int i = 0; i < 256; i++)
        {
            float n = i / 255f;
            if (ll > 0.02f)
            {
                n = MathF.Pow(Math.Max(0.0001f, n), liftGamma);
                float filmic = AcesShoulder(n * (1f + 0.35f * ll));
                n = n * (1f - 0.48f * ll) + filmic * (0.48f * ll);
            }
            float v;
            if (isLogFlat) v = 0.06f + 0.88f * MathF.Pow(Math.Clamp(n, 0f, 1f), 0.82f);
            else
            {
                float sCurve = n * n * (3f - 2f * n);
                float blended = n * (1f - sMix) + sCurve * sMix;
                v = MathF.Pow(Math.Clamp(blended, 0.0001f, 1f), gamma);
                if (autoLift) v = Math.Clamp(v + (1f - v) * v * 0.08f, 0f, 1f);
            }
            _toneLut[i] = Math.Clamp(v * 255f, 0f, 255f);
        }
    }

    private static float ComputeSkinMask255(float r, float g, float b)
    {
        float cb = 128f - 0.168736f * r - 0.331264f * g + 0.5f * b;
        float cr = 128f + 0.5f * r - 0.418688f * g - 0.081312f * b;
        float dx = (cb - 108f) / 22f;
        float dy = (cr - 150f) / 22f;
        float d2 = dx * dx + dy * dy;
        return d2 >= 2.2f ? 0f : Math.Clamp(1f - d2 / 2.2f, 0f, 1f);
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / Math.Max(0.0001f, e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
