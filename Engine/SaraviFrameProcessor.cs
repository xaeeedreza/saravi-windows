using System;
using SaraviWindows.Models;

namespace SaraviWindows.Engine;

/// <summary>
/// Pure C# real-time BGRA32 computational processor implementing Saravi's flagship look on Windows:
///  - Hybrid smooth software zoom (extends UVC optical/hw zoom smoothly to 10x)
///  - Contrast-Adaptive Sharpening scaled automatically with zoom factor
///  - Apple-style 2D Photographic Styles (Tone x Color + YCbCr Skin-Tone Protection)
///  - Cinematic Mode shallow depth-of-field radial soft bokeh (f/1.4 - f/16)
///  - Horizontal mirror & Saravi Log Flat profile
/// </summary>
public sealed class SaraviFrameProcessor
{
    private byte[] _scratch = Array.Empty<byte>();
    private byte[] _blurBuf = Array.Empty<byte>();

    public byte[] ProcessBgra32(byte[] src, int width, int height, RenderParameters p)
    {
        int totalBytes = width * height * 4;
        if (_scratch.Length != totalBytes)
        {
            _scratch = new byte[totalBytes];
            _blurBuf = new byte[totalBytes];
        }

        // 1. Zoom + Mirror resample into _scratch
        float zoom = Math.Clamp(p.ShaderZoom, 1.0f, 10.0f);
        float invZoom = 1.0f / zoom;
        float cropW = width * invZoom;
        float cropH = height * invZoom;
        float startX = (width - cropW) * 0.5f;
        float startY = (height - cropH) * 0.5f;

        if (zoom <= 1.001f && !p.MirrorX)
        {
            Buffer.BlockCopy(src, 0, _scratch, 0, totalBytes);
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                int sy = (int)Math.Clamp(startY + y * invZoom, 0, height - 1);
                int srcRow = sy * width * 4;
                int dstRow = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    float normX = p.MirrorX ? (width - 1 - x) : x;
                    int sx = (int)Math.Clamp(startX + normX * invZoom, 0, width - 1);
                    int si = srcRow + sx * 4;
                    int di = dstRow + x * 4;
                    _scratch[di] = src[si];
                    _scratch[di + 1] = src[si + 1];
                    _scratch[di + 2] = src[si + 2];
                    _scratch[di + 3] = 255;
                }
            }
        }

        // 2. Fast box-blurred copy only when Cinematic Bokeh is active
        bool doBokeh = p.BokehStrength > 0.02f;
        if (doBokeh)
        {
            ComputeFastBlur(_scratch, _blurBuf, width, height, radius: 4);
        }

        // 3. Apply CAS Sharpening + Cinematic Bokeh Mix + Photographic Styles (Skin-Protected)
        float sharpAmt = Math.Clamp(0.18f + (zoom - 1.0f) * 0.14f, 0.18f, 0.78f);
        float gamma = Math.Clamp(1.0f - p.StyleTone * 0.48f, 0.54f, 1.65f);
        float sMix = Math.Clamp(-p.StyleTone, 0.0f, 0.52f);
        float baseSat = Math.Clamp(1.0f + p.StyleColor * 0.72f, 0.05f, 1.95f);
        float warmShift = p.StyleWarmth * 20.0f;

        byte[] output = new byte[totalBytes];
        int stride = width * 4;

        for (int y = 0; y < height; y++)
        {
            int yUp = Math.Max(0, y - 1) * stride;
            int yMid = y * stride;
            int yDn = Math.Min(height - 1, y + 1) * stride;
            float ny = (float)y / Math.Max(1, height - 1);

            for (int x = 0; x < width; x++)
            {
                int i = yMid + x * 4;
                int xL = Math.Max(0, x - 1) * 4;
                int xR = Math.Min(width - 1, x + 1) * 4;

                float b = _scratch[i];
                float g = _scratch[i + 1];
                float r = _scratch[i + 2];

                // Contrast-Adaptive Sharpening on RGB
                float nb = (_scratch[yUp + x * 4] + _scratch[yDn + x * 4] + _scratch[yMid + xL] + _scratch[yMid + xR]) * 0.25f;
                float ng = (_scratch[yUp + x * 4 + 1] + _scratch[yDn + x * 4 + 1] + _scratch[yMid + xL + 1] + _scratch[yMid + xR + 1]) * 0.25f;
                float nr = (_scratch[yUp + x * 4 + 2] + _scratch[yDn + x * 4 + 2] + _scratch[yMid + xL + 2] + _scratch[yMid + xR + 2]) * 0.25f;

                r = Math.Clamp(r + (r - nr) * sharpAmt, 0f, 255f);
                g = Math.Clamp(g + (g - ng) * sharpAmt, 0f, 255f);
                b = Math.Clamp(b + (b - nb) * sharpAmt, 0f, 255f);

                // Cinematic Bokeh Mix
                if (doBokeh)
                {
                    float nx = (float)x / Math.Max(1, width - 1);
                    float dx = (nx - p.FocusX) / 0.24f;
                    float dy = (ny - p.FocusY) / 0.30f;
                    float dist = MathF.Sqrt(dx * dx + dy * dy);
                    float coc = SmoothStep(0.68f, 1.55f, dist) * p.BokehStrength;
                    if (coc > 0.01f)
                    {
                        b = b * (1f - coc) + _blurBuf[i] * coc;
                        g = g * (1f - coc) + _blurBuf[i + 1] * coc;
                        r = r * (1f - coc) + _blurBuf[i + 2] * coc;
                    }
                }

                // Normalize [0..1]
                float rn = r * (1f / 255f);
                float gn = g * (1f / 255f);
                float bn = b * (1f / 255f);

                if (p.IsLogFlat)
                {
                    rn = 0.06f + 0.88f * MathF.Pow(Math.Clamp(rn, 0f, 1f), 0.82f);
                    gn = 0.06f + 0.88f * MathF.Pow(Math.Clamp(gn, 0f, 1f), 0.82f);
                    bn = 0.06f + 0.88f * MathF.Pow(Math.Clamp(bn, 0f, 1f), 0.82f);
                    float yl = 0.299f * rn + 0.587f * gn + 0.114f * bn;
                    rn = yl + (rn - yl) * 0.58f;
                    gn = yl + (gn - yl) * 0.58f;
                    bn = yl + (bn - yl) * 0.58f;
                }
                else
                {
                    rn = ApplyTone(rn, gamma, sMix);
                    gn = ApplyTone(gn, gamma, sMix);
                    bn = ApplyTone(bn, gamma, sMix);

                    rn = Math.Clamp(rn + warmShift / 255f, 0f, 1f);
                    bn = Math.Clamp(bn - warmShift / 255f, 0f, 1f);

                    float yl = 0.299f * rn + 0.587f * gn + 0.114f * bn;
                    if (p.IsMono)
                    {
                        rn = gn = bn = yl;
                    }
                    else
                    {
                        float skin = ComputeSkinMask(rn, gn, bn);
                        float sat = baseSat * (1f - skin * 0.55f) + 1.0f * (skin * 0.55f);
                        rn = Math.Clamp(yl + (rn - yl) * sat, 0f, 1f);
                        gn = Math.Clamp(yl + (gn - yl) * sat, 0f, 1f);
                        bn = Math.Clamp(yl + (bn - yl) * sat, 0f, 1f);
                    }
                }

                output[i] = (byte)(bn * 255f);
                output[i + 1] = (byte)(gn * 255f);
                output[i + 2] = (byte)(rn * 255f);
                output[i + 3] = 255;
            }
        }
        return output;
    }

    private static float ApplyTone(float v, float gamma, float sMix)
    {
        float clamped = Math.Clamp(v, 0.0001f, 1.0f);
        float sCurve = clamped * clamped * (3f - 2f * clamped);
        float blended = clamped * (1f - sMix) + sCurve * sMix;
        return MathF.Pow(Math.Clamp(blended, 0.0001f, 1.0f), gamma);
    }

    private static float ComputeSkinMask(float r, float g, float b)
    {
        float cb = 0.5f - 0.168736f * r - 0.331264f * g + 0.5f * b;
        float cr = 0.5f + 0.5f * r - 0.418688f * g - 0.081312f * b;
        float dx = (cb - 0.423f) / 0.086f;
        float dy = (cr - 0.588f) / 0.086f;
        float d2 = dx * dx + dy * dy;
        return d2 >= 2.2f ? 0f : Math.Clamp(1f - d2 / 2.2f, 0f, 1f);
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static void ComputeFastBlur(byte[] src, byte[] dst, int width, int height, int radius)
    {
        int stride = width * 4;
        // Subsampled stride-2 neighborhood blur for smooth 30fps performance without native DLLs
        for (int y = 0; y < height; y++)
        {
            int y0 = Math.Max(0, y - radius) * stride;
            int y1 = y * stride;
            int y2 = Math.Min(height - 1, y + radius) * stride;
            for (int x = 0; x < width; x++)
            {
                int x0 = Math.Max(0, x - radius) * 4;
                int x1 = x * 4;
                int x2 = Math.Min(width - 1, x + radius) * 4;
                int di = y1 + x1;
                for (int c = 0; c < 3; c++)
                {
                    int sum =
                        src[y0 + x0 + c] + src[y0 + x1 + c] + src[y0 + x2 + c] +
                        src[y1 + x0 + c] + src[y1 + x1 + c] * 2 + src[y1 + x2 + c] +
                        src[y2 + x0 + c] + src[y2 + x1 + c] + src[y2 + x2 + c];
                    dst[di + c] = (byte)(sum / 10);
                }
                dst[di + 3] = 255;
            }
        }
    }
}
