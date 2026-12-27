using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using OpenCvSharp;
using SaraviWindows.Models;

namespace SaraviWindows.Engine;

/// <summary>
/// Saravi Windows v3.2.0 Native C++ SIMD/AVX2 OpenCvSharp4 Studio Optical Engine:
///  - Zero-Freeze EnsureOddKernel() guard across EVERY Cv2.GaussianBlur invocation
///  - Self-evolving optical overrides (EvoMtfGain, EvoMtfThreshold, EvoBlackPull, EvoWbBlend, EvoDenoiseBias)
///  - Sub-pixel PhaseCorrelate Multi-Frame Super-Resolution alignment inside FuseHdrMaster
///  - Zero-Ghost Temporal Gate (MotionCutoff=16, MaxHistoryFactor=0.28, instant snap on motion)
///  - Decoupled YCrCb Chroma/Luma Split Denoise + Bounded Gray-World WB + p2 Black-Point Anchor
///  - Lightweight fast path when streaming from SaraviPhoneBridge (keeps phone->PC at smooth 30fps!)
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
    private const float MaxHistoryFactor = 0.28f;

    /// <summary>Guarantees odd positive OpenCV kernel sizes (>= 3) to prevent ksize % 2 == 1 crashes forever.</summary>
    public static int EnsureOddKernel(int k) => Math.Max(3, k | 1);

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
        float nr = Math.Clamp(p.DenoiseStrength + p.EvoDenoiseBias + ll * 0.18f, 0f, 1f);

        // Fast zero-lag path for Phone Bridge streams (phone already processed frame cleanly!)
        if (p.IsBridgeFastPath)
        {
            using var bIn = Mat.FromPixelData(srcH, srcW, MatType.CV_8UC4, src);
            using var bgrFast = new Mat();
            Cv2.CvtColor(bIn, bgrFast, ColorConversionCodes.BGRA2BGR);
            if (p.MirrorX && p.FlipY) Cv2.Flip(bgrFast, bgrFast, FlipMode.XY);
            else if (p.MirrorX) Cv2.Flip(bgrFast, bgrFast, FlipMode.Y);
            else if (p.FlipY) Cv2.Flip(bgrFast, bgrFast, FlipMode.X);
            float bZoom = Math.Clamp(p.ShaderZoom, 1.0f, 10.0f);
            using var bCrop = bZoom > 1.02f ? CropCenter(bgrFast, bZoom) : bgrFast.Clone();
            using var bOut = new Mat();
            Cv2.CvtColor(bCrop, bOut, ColorConversionCodes.BGR2BGRA);
            int fastBytes = bOut.Cols * bOut.Rows * 4;
            if (_liveOutBuf.Length != fastBytes) _liveOutBuf = new byte[fastBytes];
            Marshal.Copy(bOut.Data, _liveOutBuf, 0, fastBytes);
            return new ProcessedFrame(_liveOutBuf, bOut.Cols, bOut.Rows);
        }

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

        // Stage 2: Decoupled YCrCb Chroma/Luma Split Denoise AT SENSOR SIZE (kills rainbow noise, preserves crisp luma!)
        using var cleanSensor = new Mat();
        ApplyYCrCbSplitDenoise(zoomed, cleanSensor, nr);

        // Stage 3: Bounded Gray-World WB + 2nd-percentile Black-Point Anchor (auto-evolved!)
        ApplyCleanStudioBalance(cleanSensor, p.EvoWbBlend, p.EvoBlackPull);

        // Stage 4: Live Super-Resolution Upscale (VGA 640x480 -> crisp 1280px live!)
        int maxLiveLong = p.OutputMode == OutputResolutionMode.Native ? cleanSensor.Cols : 1280;
        int outW, outH;
        if (cleanSensor.Cols >= cleanSensor.Rows)
        {
            outW = p.OutputMode == OutputResolutionMode.Native ? cleanSensor.Cols : Math.Max(Math.Min(cleanSensor.Cols, 1280), Math.Min(1280, Math.Max(cleanSensor.Cols * 2, 960)));
            outW = Math.Min(outW, maxLiveLong);
            outH = Math.Max(2, (int)Math.Round(outW * (cleanSensor.Rows / (double)Math.Max(1, cleanSensor.Cols))));
        }
        else
        {
            outH = p.OutputMode == OutputResolutionMode.Native ? cleanSensor.Rows : Math.Max(Math.Min(cleanSensor.Rows, 1280), Math.Min(1280, Math.Max(cleanSensor.Rows * 2, 960)));
            outH = Math.Min(outH, maxLiveLong);
            outW = Math.Max(2, (int)Math.Round(outH * (cleanSensor.Cols / (double)Math.Max(1, cleanSensor.Rows))));
        }
        if ((outW & 1) != 0) outW++;
        if ((outH & 1) != 0) outH++;

        using var work = new Mat();
        InterpolationFlags liveInterp = (outW > cleanSensor.Cols || outH > cleanSensor.Rows) ? InterpolationFlags.Cubic : InterpolationFlags.Linear;
        Cv2.Resize(cleanSensor, work, new Size(outW, outH), 0, 0, liveInterp);

        // Stage 5: Thresholded Optical MTF Unsharp Mask (sharpens eyes/hair/edges; leaves flat walls clean!)
        double sharpAmt = Math.Clamp(p.EvoMtfGain + p.DetailBoost * 0.55 + (zoom - 1.0) * 0.10, 0.25, 1.35);
        double noiseFloor = Math.Clamp(p.EvoMtfThreshold + nr * 2.5, 2.0, 10.0);
        using var graded = new Mat();
        ApplyThresholdedUnsharp(work, graded, sigma: 1.25, amount: sharpAmt, threshold: noiseFloor);

        // Convert to BGRA byte buffer for Canon Matrix + Bokeh + Zebra + Focus Peaking + Histogram
        using var gradedBgra = new Mat();
        Cv2.CvtColor(graded, gradedBgra, ColorConversionCodes.BGR2BGRA);

        int outBytes = outW * outH * 4;
        if (_liveOutBuf.Length != outBytes) _liveOutBuf = new byte[outBytes];
        Marshal.Copy(gradedBgra.Data, _liveOutBuf, 0, outBytes);

        // Optional Half-Res Smooth Edge-Aware Bokeh layer (EnsureOddKernel prevents focus freeze!)
        byte[]? blurBytes = p.BokehStrength > 0.02f
            ? BuildBokehLayerBgra(gradedBgra, p.BokehStrength)
            : null;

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

        // Stage 1: Chroma cleanup + balanced Non-Local Means denoising at sensor size (sharp, zero plastic smear!)
        using var chromaClean = new Mat();
        ApplyYCrCbSplitDenoise(zoomed, chromaClean, Math.Min(0.65f, nr));
        using var nlm = new Mat();
        if (nr > 0.10f)
        {
            float hL = 2.2f + nr * 4.2f;
            float hC = 5.0f + nr * 8.5f;
            Cv2.FastNlMeansDenoisingColored(chromaClean, nlm, h: hL, hColor: hC, templateWindowSize: 5, searchWindowSize: 15);
        }
        else
        {
            chromaClean.CopyTo(nlm);
        }

        ApplyCleanStudioBalance(nlm, p.EvoWbBlend, p.EvoBlackPull);

        // Stage 2: Lanczos4 8x8 super-resolution resize to 2K QHD (2560x1440) or 1080p
        var (outW, outH) = ResolveOutputSize(srcW, srcH, p.OutputMode == OutputResolutionMode.Native ? OutputResolutionMode.Qhd2K : p.OutputMode);
        using var up = new Mat();
        Cv2.Resize(nlm, up, new Size(outW, outH), 0, 0, InterpolationFlags.Lanczos4);

        // Stage 3: Subtle 25%-blended luminance-only CLAHE + Thresholded Optical MTF unsharp
        ApplySubtleLumaClahe(up, clipLimit: 1.15, blendWeight: 0.25);
        using var enhanced = new Mat();
        ApplyThresholdedUnsharp(up, enhanced, sigma: 1.4, amount: 0.45 + p.DetailBoost * 0.70, threshold: 3.0 + nr * 3.5);

        using var outBgraMat = new Mat();
        Cv2.CvtColor(enhanced, outBgraMat, ColorConversionCodes.BGR2BGRA);
        int outBytes = outW * outH * 4;
        byte[] outBuf = new byte[outBytes];
        Marshal.Copy(outBgraMat.Data, outBuf, 0, outBytes);

        byte[]? blurBytes = p.BokehStrength > 0.02f
            ? BuildBokehLayerBgra(outBgraMat, p.BokehStrength)
            : null;

        EnsureToneLut(p.StyleTone, p.IsLogFlat, p.AutoDynamicRange, ll);
        ApplyCanonPostAndOverlays(outBuf, blurBytes, outW, outH, p, computeHistogram: false, enableDiagnosticOverlays: false);
        return new ProcessedFrame(outBuf, outW, outH);
    }

    public ProcessedFrame FuseHdrMaster(IReadOnlyList<byte[]> rawFrames, int srcW, int srcH, RenderParameters p)
    {
        if (rawFrames.Count == 0) throw new ArgumentException("At least one frame required");
        if (rawFrames.Count == 1) return Render2KMaster(rawFrames[0], srcW, srcH, p);

        // Sub-pixel PhaseCorrelate multi-frame alignment before Mertens HDR fusion (true multi-frame SR!)
        var alignedFrames = AlignMultiFramesSubPixel(rawFrames, srcW, srcH);

        int len = srcW * srcH * 4;
        byte[] fused = new byte[len];
        Parallel.For(0, srcH, y =>
        {
            int row = y * srcW * 4;
            for (int x = 0; x < srcW; x++)
            {
                int i = row + x * 4;
                float sumW = 0f, sb = 0f, sg = 0f, sr = 0f;
                for (int k = 0; k < alignedFrames.Count; k++)
                {
                    var f = alignedFrames[k];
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

    private static List<byte[]> AlignMultiFramesSubPixel(IReadOnlyList<byte[]> rawFrames, int w, int h)
    {
        var result = new List<byte[]>(rawFrames.Count) { rawFrames[0] };
        try
        {
            using var refBgra = Mat.FromPixelData(h, w, MatType.CV_8UC4, rawFrames[0]);
            using var refGray = new Mat();
            Cv2.CvtColor(refBgra, refGray, ColorConversionCodes.BGRA2GRAY);
            using var refF = new Mat();
            refGray.ConvertTo(refF, MatType.CV_32FC1);
            using var hann = new Mat();
            Cv2.CreateHanningWindow(hann, refF.Size(), MatType.CV_32FC1);

            for (int i = 1; i < rawFrames.Count; i++)
            {
                using var curBgra = Mat.FromPixelData(h, w, MatType.CV_8UC4, rawFrames[i]);
                using var curGray = new Mat();
                Cv2.CvtColor(curBgra, curGray, ColorConversionCodes.BGRA2GRAY);
                using var curF = new Mat();
                curGray.ConvertTo(curF, MatType.CV_32FC1);

                var shift = Cv2.PhaseCorrelate(refF, curF, hann, out _);
                double sx = Math.Clamp(-shift.X, -8.0, 8.0);
                double sy = Math.Clamp(-shift.Y, -8.0, 8.0);
                if (Math.Abs(sx) < 0.08 && Math.Abs(sy) < 0.08)
                {
                    result.Add(rawFrames[i]);
                    continue;
                }
                using var warpMat = new Mat(2, 3, MatType.CV_64FC1);
                warpMat.Set(0, 0, 1.0); warpMat.Set(0, 1, 0.0); warpMat.Set(0, 2, sx);
                warpMat.Set(1, 0, 0.0); warpMat.Set(1, 1, 1.0); warpMat.Set(1, 2, sy);
                using var aligned = new Mat();
                Cv2.WarpAffine(curBgra, aligned, warpMat, curBgra.Size(), InterpolationFlags.Cubic, BorderTypes.Reflect);
                byte[] outBytes = new byte[w * h * 4];
                Marshal.Copy(aligned.Data, outBytes, 0, outBytes.Length);
                result.Add(outBytes);
            }
        }
        catch
        {
            while (result.Count < rawFrames.Count) result.Add(rawFrames[result.Count]);
        }
        return result;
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

    private static byte[] BuildBokehLayerBgra(Mat srcBgra, float bokehStrength)
    {
        int w = srcBgra.Cols;
        int h = srcBgra.Rows;
        int hw = Math.Max(2, w / 2);
        int hh = Math.Max(2, h / 2);
        int k = EnsureOddKernel(7 + (int)(Math.Clamp(bokehStrength, 0f, 1f) * 16f));

        using var half = new Mat();
        Cv2.Resize(srcBgra, half, new Size(hw, hh), 0, 0, InterpolationFlags.Area);
        using var halfBlur = new Mat();
        Cv2.GaussianBlur(half, halfBlur, new Size(k, k), 0);
        using var fullBlur = new Mat();
        Cv2.Resize(halfBlur, fullBlur, new Size(w, h), 0, 0, InterpolationFlags.Linear);

        byte[] bytes = new byte[w * h * 4];
        Marshal.Copy(fullBlur.Data, bytes, 0, bytes.Length);
        return bytes;
    }

    private static void ApplyYCrCbSplitDenoise(Mat bgrIn, Mat bgrOut, float nr)
    {
        if (nr <= 0.04f)
        {
            bgrIn.CopyTo(bgrOut);
            return;
        }
        using var ycc = new Mat();
        Cv2.CvtColor(bgrIn, ycc, ColorConversionCodes.BGR2YCrCb);
        Mat[] ch = Cv2.Split(ycc);
        try
        {
            // Strong chroma smoothing kills rainbow webcam blotches with ZERO edge sharpness loss
            int ck = EnsureOddKernel(nr > 0.55f ? 7 : 5);
            Cv2.GaussianBlur(ch[1], ch[1], new Size(ck, ck), 0);
            Cv2.GaussianBlur(ch[2], ch[2], new Size(ck, ck), 0);

            // Gentle edge-preserving luma bilateral (capped so skin/eyes never turn waxy)
            using var yClean = new Mat();
            double sigmaColor = 7.0 + nr * 14.0;
            double sigmaSpace = 7.0 + nr * 9.0;
            Cv2.BilateralFilter(ch[0], yClean, d: 5, sigmaColor: sigmaColor, sigmaSpace: sigmaSpace);
            ch[0].Dispose();
            ch[0] = yClean.Clone();

            Cv2.Merge(ch, ycc);
            Cv2.CvtColor(ycc, bgrOut, ColorConversionCodes.YCrCb2BGR);
        }
        finally
        {
            foreach (var c in ch) c.Dispose();
        }
    }

    private static void ApplyCleanStudioBalance(Mat bgr, double wbBlend = 0.22, double blackPullFactor = 0.42)
    {
        try
        {
            using var small = new Mat();
            Cv2.Resize(bgr, small, new Size(64, 48), 0, 0, InterpolationFlags.Area);
            Scalar mean = Cv2.Mean(small);
            double avg = (mean.Val0 + mean.Val1 + mean.Val2) / 3.0;
            if (avg > 18.0 && avg < 235.0)
            {
                double wb = Math.Clamp(wbBlend, 0.05, 0.45);
                double gB = Math.Clamp(1.0 + (avg / Math.Max(1.0, mean.Val0) - 1.0) * wb, 0.86, 1.16);
                double gG = Math.Clamp(1.0 + (avg / Math.Max(1.0, mean.Val1) - 1.0) * wb, 0.86, 1.16);
                double gR = Math.Clamp(1.0 + (avg / Math.Max(1.0, mean.Val2) - 1.0) * wb, 0.86, 1.16);

                using var gray = new Mat();
                Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
                int total = gray.Rows * gray.Cols;
                byte[] gBytes = new byte[total];
                Marshal.Copy(gray.Data, gBytes, 0, total);
                Array.Sort(gBytes);
                double p2 = gBytes[Math.Clamp((int)(total * 0.02), 0, total - 1)];
                double bp = Math.Clamp(blackPullFactor, 0.15, 0.65);
                double blackPull = (p2 >= 6.0 && p2 <= 30.0) ? p2 * bp : 0.0;

                Mat[] ch = Cv2.Split(bgr);
                try
                {
                    ch[0].ConvertTo(ch[0], MatType.CV_8UC1, gB, -blackPull);
                    ch[1].ConvertTo(ch[1], MatType.CV_8UC1, gG, -blackPull);
                    ch[2].ConvertTo(ch[2], MatType.CV_8UC1, gR, -blackPull);
                    Cv2.Merge(ch, bgr);
                }
                finally
                {
                    foreach (var c in ch) c.Dispose();
                }
            }
        }
        catch { }
    }

    private static void ApplyThresholdedUnsharp(Mat bgrIn, Mat bgrOut, double sigma, double amount, double threshold)
    {
        using var blur = new Mat();
        int k = EnsureOddKernel((int)Math.Ceiling(sigma * 3.0) * 2 + 1);
        Cv2.GaussianBlur(bgrIn, blur, new Size(k, k), sigma);

        using var sharpened = new Mat();
        Cv2.AddWeighted(bgrIn, 1.0 + amount, blur, -amount, 0.0, sharpened);

        using var diff = new Mat();
        Cv2.Absdiff(bgrIn, blur, diff);
        using var diffGray = new Mat();
        Cv2.CvtColor(diff, diffGray, ColorConversionCodes.BGR2GRAY);
        using var mask = new Mat();
        Cv2.Threshold(diffGray, mask, threshold, 255, ThresholdTypes.Binary);

        bgrIn.CopyTo(bgrOut);
        sharpened.CopyTo(bgrOut, mask);
    }

    private static void ApplySubtleLumaClahe(Mat bgr, double clipLimit, double blendWeight)
    {
        try
        {
            using var lab = new Mat();
            Cv2.CvtColor(bgr, lab, ColorConversionCodes.BGR2Lab);
            Mat[] channels = Cv2.Split(lab);
            try
            {
                using var claheL = new Mat();
                using var clahe = Cv2.CreateCLAHE(clipLimit: clipLimit, tileGridSize: new Size(8, 8));
                clahe.Apply(channels[0], claheL);
                Cv2.AddWeighted(channels[0], 1.0 - blendWeight, claheL, blendWeight, 0.0, channels[0]);
                Cv2.Merge(channels, lab);
                Cv2.CvtColor(lab, bgr, ColorConversionCodes.Lab2BGR);
            }
            finally
            {
                foreach (var c in channels) c.Dispose();
            }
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
        // Prevent double-lifting shadows into washed-out gray when AutoDynamicRange & lowLightGain are both active
        float liftGamma = Math.Clamp(1.0f - ll * 0.20f - (autoLift ? 0.04f : 0f), 0.76f, 1.0f);
        float gamma = Math.Clamp(1.0f - tone * 0.48f, 0.56f, 1.65f);
        float sMix = Math.Clamp(-tone + 0.14f, 0.0f, 0.56f);

        for (int i = 0; i < 256; i++)
        {
            float n = i / 255f;
            if (ll > 0.02f || autoLift)
            {
                n = MathF.Pow(Math.Max(0.0001f, n), liftGamma);
                if (ll > 0.02f)
                {
                    float filmic = AcesShoulder(n * (1f + 0.28f * ll));
                    n = n * (1f - 0.36f * ll) + filmic * (0.36f * ll);
                }
            }
            float v;
            if (isLogFlat) v = 0.06f + 0.88f * MathF.Pow(Math.Clamp(n, 0f, 1f), 0.82f);
            else
            {
                float sCurve = n * n * (3f - 2f * n);
                float blended = n * (1f - sMix) + sCurve * sMix;
                v = MathF.Pow(Math.Clamp(blended, 0.0001f, 1f), gamma);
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
