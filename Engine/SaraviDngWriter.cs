using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using OpenCvSharp;

namespace SaraviWindows.Engine;

/// <summary>
/// Spec-compliant Adobe DNG 1.4 LinearRaw (PhotometricInterpretation = 34892) 16-bit RGB writer.
/// Fuses multiple captured webcam BGRA frames in 32-bit float linear light to suppress shot/read
/// noise by sqrt(N) and synthesize genuine 16-bit linear DNG files compatible with Adobe Camera Raw,
/// Lightroom, Photoshop, RawTherapee, darktable, and Windows Photos.
/// </summary>
public static class SaraviDngWriter
{
    private const ushort TiffMagic = 42;
    private const uint IfdOffset = 8;
    private const int TagCount = 25;

    // Strict ascending TIFF 6.0 / DNG 1.4 tag IDs
    private const ushort TagNewSubfileType = 0x00FE;
    private const ushort TagImageWidth = 0x0100;
    private const ushort TagImageLength = 0x0101;
    private const ushort TagBitsPerSample = 0x0102;
    private const ushort TagCompression = 0x0103;
    private const ushort TagPhotometric = 0x0106;
    private const ushort TagMake = 0x010F;
    private const ushort TagModel = 0x0110;
    private const ushort TagStripOffsets = 0x0111;
    private const ushort TagOrientation = 0x0112;
    private const ushort TagSamplesPerPixel = 0x0115;
    private const ushort TagRowsPerStrip = 0x0116;
    private const ushort TagStripByteCounts = 0x0117;
    private const ushort TagPlanarConfig = 0x011C;
    private const ushort TagSoftware = 0x0131;
    private const ushort TagSampleFormat = 0x0153;
    private const ushort TagDngVersion = 0xC612;
    private const ushort TagDngBackwardVersion = 0xC613;
    private const ushort TagUniqueCameraModel = 0xC614;
    private const ushort TagBlackLevel = 0xC61A;
    private const ushort TagWhiteLevel = 0xC61D;
    private const ushort TagColorMatrix1 = 0xC621;
    private const ushort TagAsShotNeutral = 0xC628;
    private const ushort TagBaselineExposure = 0xC62A;
    private const ushort TagCalibrationIlluminant1 = 0xC65A;

    private const ushort TypeByte = 1;
    private const ushort TypeAscii = 2;
    private const ushort TypeShort = 3;
    private const ushort TypeLong = 4;
    private const ushort TypeRational = 5;
    private const ushort TypeSRational = 10;

    // CIE XYZ D50 -> Linear sRGB (scaled by 10000)
    private static readonly int[] ColorMatrix1Numerators =
    {
        31339, -16169, -4906,
        -9788,  19161,   335,
          719,  -2290, 14052
    };
    private const int MatrixDenom = 10000;

    private static readonly float[] SrgbToLinearFloat = BuildSrgbLut();

    private static float[] BuildSrgbLut()
    {
        var lut = new float[256];
        for (int i = 0; i < 256; i++)
        {
            double s = i / 255.0;
            double lin = s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            lut[i] = (float)lin;
        }
        return lut;
    }

    public static byte[] EncodeLinearDng16MultiFrame(
        IReadOnlyList<byte[]> bgraFrames,
        int width,
        int height,
        bool mirrorX,
        bool flipY,
        float zoom,
        string deviceModel,
        string make = "Saravi Optics")
    {
        if (bgraFrames == null || bgraFrames.Count == 0)
            throw new ArgumentException("At least one BGRA frame is required.", nameof(bgraFrames));

        int frameBytes = width * height * 4;
        float[] accumR = new float[width * height];
        float[] accumG = new float[width * height];
        float[] accumB = new float[width * height];
        int validCount = 0;

        for (int f = 0; f < bgraFrames.Count; f++)
        {
            byte[] src = bgraFrames[f];
            if (src == null || src.Length < frameBytes) continue;
            validCount++;
            int pi = 0;
            for (int bi = 0; bi < frameBytes; bi += 4, pi++)
            {
                accumB[pi] += SrgbToLinearFloat[src[bi]];
                accumG[pi] += SrgbToLinearFloat[src[bi + 1]];
                accumR[pi] += SrgbToLinearFloat[src[bi + 2]];
            }
        }
        if (validCount == 0)
            throw new InvalidOperationException("No valid frames available for DNG synthesis.");

        float invN = 1f / validCount;
        // Build averaged float RGB Mat for clean flip/crop transform
        using var avgRgb = new Mat(height, width, MatType.CV_32FC3);
        var idx = avgRgb.GetGenericIndexer<Vec3f>();
        int p = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++, p++)
            {
                idx[y, x] = new Vec3f(accumR[p] * invN, accumG[p] * invN, accumB[p] * invN);
            }
        }

        if (mirrorX && flipY) Cv2.Flip(avgRgb, avgRgb, FlipMode.XY);
        else if (mirrorX) Cv2.Flip(avgRgb, avgRgb, FlipMode.Y);
        else if (flipY) Cv2.Flip(avgRgb, avgRgb, FlipMode.X);

        float z = Math.Clamp(zoom, 1.0f, 10.0f);
        Mat work = avgRgb;
        bool disposeWork = false;
        if (z > 1.02f)
        {
            int cw = Math.Clamp((int)Math.Round(width / z), 32, width);
            int ch = Math.Clamp((int)Math.Round(height / z), 32, height);
            int sx = (width - cw) / 2;
            int sy = (height - ch) / 2;
            using var roi = new Mat(avgRgb, new Rect(sx, sy, cw, ch));
            work = roi.Clone();
            disposeWork = true;
        }

        try
        {
            int outW = work.Cols;
            int outH = work.Rows;
            uint stripByteCount = (uint)(outW * outH * 6);

            const string softwareStr = "Saravi v3.1.0 Computational 16-bit Linear DNG";
            const string uniqueStr = "Saravi Computational LinearRaw";
            string safeMake = string.IsNullOrWhiteSpace(make) ? "Saravi Optics" : make.Trim();
            string safeModel = string.IsNullOrWhiteSpace(deviceModel) ? "Windows Camera" : deviceModel.Trim();

            uint extBase = IfdOffset + 2 + TagCount * 12 + 4;
            using var ext = new MemoryStream(256);

            uint AlignAndAppend(byte[] data)
            {
                if ((ext.Length & 1) != 0) ext.WriteByte(0);
                uint offset = extBase + (uint)ext.Length;
                ext.Write(data, 0, data.Length);
                return offset;
            }

            uint AppendAscii(string s, out uint asciiLen)
            {
                byte[] raw = Encoding.ASCII.GetBytes(s + "\0");
                asciiLen = (uint)raw.Length;
                return AlignAndAppend(raw);
            }

            uint AppendShorts(ushort[] vals)
            {
                byte[] buf = new byte[vals.Length * 2];
                for (int i = 0; i < vals.Length; i++) WriteU16(buf, i * 2, vals[i]);
                return AlignAndAppend(buf);
            }

            uint AppendLongs(uint[] vals)
            {
                byte[] buf = new byte[vals.Length * 4];
                for (int i = 0; i < vals.Length; i++) WriteU32(buf, i * 4, vals[i]);
                return AlignAndAppend(buf);
            }

            uint AppendRationals(int[] nums, int[] dens)
            {
                byte[] buf = new byte[nums.Length * 8];
                for (int i = 0; i < nums.Length; i++)
                {
                    WriteU32(buf, i * 8, unchecked((uint)nums[i]));
                    WriteU32(buf, i * 8 + 4, unchecked((uint)dens[i]));
                }
                return AlignAndAppend(buf);
            }

            uint offBitsPerSample = AppendShorts(new ushort[] { 16, 16, 16 });
            uint offMake = AppendAscii(safeMake, out uint lenMake);
            uint offModel = AppendAscii(safeModel, out uint lenModel);
            uint offSoftware = AppendAscii(softwareStr, out uint lenSoftware);
            uint offSampleFormat = AppendShorts(new ushort[] { 1, 1, 1 });
            uint offUniqueModel = AppendAscii(uniqueStr, out uint lenUniqueModel);
            uint offBlackLevel = AppendLongs(new uint[] { 0, 0, 0 });
            uint offWhiteLevel = AppendLongs(new uint[] { 65535, 65535, 65535 });
            var matDens = new int[9];
            Array.Fill(matDens, MatrixDenom);
            uint offColorMatrix1 = AppendRationals(ColorMatrix1Numerators, matDens);
            uint offAsShotNeutral = AppendRationals(new[] { 10000, 10000, 10000 }, new[] { 10000, 10000, 10000 });
            uint offBaselineExp = AppendRationals(new[] { 0 }, new[] { 100 });
            if ((ext.Length & 1) != 0) ext.WriteByte(0);

            byte[] extBytes = ext.ToArray();
            uint pixelDataOffset = extBase + (uint)extBytes.Length;

            var entries = new (ushort Tag, ushort Type, uint Count, uint ValueOrOffset)[]
            {
                (TagNewSubfileType, TypeLong, 1, 0),
                (TagImageWidth, TypeLong, 1, (uint)outW),
                (TagImageLength, TypeLong, 1, (uint)outH),
                (TagBitsPerSample, TypeShort, 3, offBitsPerSample),
                (TagCompression, TypeShort, 1, 1),
                (TagPhotometric, TypeShort, 1, 34892),
                (TagMake, TypeAscii, lenMake, offMake),
                (TagModel, TypeAscii, lenModel, offModel),
                (TagStripOffsets, TypeLong, 1, pixelDataOffset),
                (TagOrientation, TypeShort, 1, 1),
                (TagSamplesPerPixel, TypeShort, 1, 3),
                (TagRowsPerStrip, TypeLong, 1, (uint)outH),
                (TagStripByteCounts, TypeLong, 1, stripByteCount),
                (TagPlanarConfig, TypeShort, 1, 1),
                (TagSoftware, TypeAscii, lenSoftware, offSoftware),
                (TagSampleFormat, TypeShort, 3, offSampleFormat),
                (TagDngVersion, TypeByte, 4, 0x00000401u),          // [1, 4, 0, 0] little-endian
                (TagDngBackwardVersion, TypeByte, 4, 0x00000101u),  // [1, 1, 0, 0] little-endian
                (TagUniqueCameraModel, TypeAscii, lenUniqueModel, offUniqueModel),
                (TagBlackLevel, TypeLong, 3, offBlackLevel),
                (TagWhiteLevel, TypeLong, 3, offWhiteLevel),
                (TagColorMatrix1, TypeSRational, 9, offColorMatrix1),
                (TagAsShotNeutral, TypeRational, 3, offAsShotNeutral),
                (TagBaselineExposure, TypeSRational, 1, offBaselineExp),
                (TagCalibrationIlluminant1, TypeShort, 1, 21)       // D65
            };

            if (entries.Length != TagCount)
                throw new InvalidOperationException($"IFD tag count mismatch: {entries.Length}");

            using var output = new MemoryStream((int)(pixelDataOffset + stripByteCount));
            byte[] header = new byte[extBase];
            header[0] = (byte)'I';
            header[1] = (byte)'I';
            WriteU16(header, 2, TiffMagic);
            WriteU32(header, 4, IfdOffset);
            WriteU16(header, 8, (ushort)entries.Length);
            int cur = 10;
            foreach (var e in entries)
            {
                WriteU16(header, cur, e.Tag);
                WriteU16(header, cur + 2, e.Type);
                WriteU32(header, cur + 4, e.Count);
                WriteU32(header, cur + 8, e.ValueOrOffset);
                cur += 12;
            }
            WriteU32(header, cur, 0);

            output.Write(header, 0, header.Length);
            output.Write(extBytes, 0, extBytes.Length);

            var outIdx = work.GetGenericIndexer<Vec3f>();
            byte[] rowBuf = new byte[outW * 6];
            for (int y = 0; y < outH; y++)
            {
                int di = 0;
                for (int x = 0; x < outW; x++)
                {
                    Vec3f rgb = outIdx[y, x];
                    ushort r16 = (ushort)Math.Clamp((int)MathF.Round(rgb.Item0 * 65535f), 0, 65535);
                    ushort g16 = (ushort)Math.Clamp((int)MathF.Round(rgb.Item1 * 65535f), 0, 65535);
                    ushort b16 = (ushort)Math.Clamp((int)MathF.Round(rgb.Item2 * 65535f), 0, 65535);
                    rowBuf[di] = (byte)(r16 & 0xFF);
                    rowBuf[di + 1] = (byte)(r16 >> 8);
                    rowBuf[di + 2] = (byte)(g16 & 0xFF);
                    rowBuf[di + 3] = (byte)(g16 >> 8);
                    rowBuf[di + 4] = (byte)(b16 & 0xFF);
                    rowBuf[di + 5] = (byte)(b16 >> 8);
                    di += 6;
                }
                output.Write(rowBuf, 0, rowBuf.Length);
            }

            return output.ToArray();
        }
        finally
        {
            if (disposeWork) work.Dispose();
        }
    }

    private static void WriteU16(byte[] buf, int offset, ushort v)
    {
        buf[offset] = (byte)(v & 0xFF);
        buf[offset + 1] = (byte)(v >> 8);
    }

    private static void WriteU32(byte[] buf, int offset, uint v)
    {
        buf[offset] = (byte)(v & 0xFF);
        buf[offset + 1] = (byte)((v >> 8) & 0xFF);
        buf[offset + 2] = (byte)((v >> 16) & 0xFF);
        buf[offset + 3] = (byte)((v >> 24) & 0xFF);
    }
}
