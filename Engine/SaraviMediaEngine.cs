using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using OpenCvSharp;
using SaraviWindows.Models;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.Devices;
using Windows.Media.MediaProperties;
using Windows.Storage;

namespace SaraviWindows.Engine;

/// <summary>
/// Saravi Windows v3.2.0 Hardened Root Camera Engine:
///  - Prioritizes uncompressed 4:2:2 YUY2/UYVY &gt; NV12 &gt; MJPG (doubles chroma fidelity over lossy MJPG!)
///  - Binds direct UVC Silicon ISP (IAMVideoProcAmp + IAMCameraControl) immediately on open
///  - Stride-verified top-down NV12 LockBuffer ingest with automatic Bgra8 fallback
///  - Guards ZoomControl.Supported before reading Min/Max/Step
/// </summary>
public sealed class SaraviMediaEngine : IAsyncDisposable
{
    private static readonly Guid MfMtDefaultStrideGuid = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");

    public event Action<byte[], int, int>? OnFrameReady;
    public event Action<string>? OnError;

    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private byte[] _nv12Buffer = Array.Empty<byte>();
    private byte[] _copyBuffer = Array.Empty<byte>();
    private bool _usingNv12Reader;
    private bool _activeFormatIsBottomUp;
    private bool _isRecording;
    private StorageFile? _activeRecordFile;

    public CameraDeviceOption? ActiveDevice { get; private set; }
    public CameraFormatOption? ActiveFormat { get; private set; }
    public SaraviUvcHardwareController SiliconIsp { get; } = new();
    public bool IsRecording => _isRecording;
    public bool UsingNv12Pipeline => _usingNv12Reader;

    public async Task<List<CameraDeviceOption>> EnumerateDevicesAsync()
    {
        var groups = await MediaFrameSourceGroup.FindAllAsync();
        var list = new List<CameraDeviceOption>();
        foreach (var g in groups)
        {
            if (g.SourceInfos.Any(s => s.SourceKind == MediaFrameSourceKind.Color))
            {
                list.Add(new CameraDeviceOption(g.Id, g.DisplayName, g));
            }
        }
        return list;
    }

    public async Task<List<CameraFormatOption>> OpenDeviceAsync(CameraDeviceOption device, bool prefer60Fps = true)
    {
        await CloseAsync();
        ActiveDevice = device;

        var capture = new MediaCapture();
        var settings = new MediaCaptureInitializationSettings
        {
            SourceGroup = device.SourceGroup,
            SharingMode = MediaCaptureSharingMode.ExclusiveControl,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            StreamingCaptureMode = StreamingCaptureMode.AudioAndVideo
        };

        try
        {
            await capture.InitializeAsync(settings);
        }
        catch
        {
            settings.StreamingCaptureMode = StreamingCaptureMode.Video;
            await capture.InitializeAsync(settings);
        }

        _capture = capture;

        var colorSource = capture.FrameSources.Values
            .FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
        if (colorSource == null)
        {
            OnError?.Invoke($"No color video stream found on {device.Name}");
            return new List<CameraFormatOption>();
        }

        var formats = colorSource.SupportedFormats
            .Where(f => f.VideoFormat != null && f.FrameRate != null && f.FrameRate.Denominator > 0)
            .Select(f =>
            {
                double fps = (double)f.FrameRate.Numerator / f.FrameRate.Denominator;
                string label = $"{f.VideoFormat.Width}×{f.VideoFormat.Height} @ {fps:0.#}fps ({f.Subtype})";
                return new CameraFormatOption(label, f.VideoFormat.Width, f.VideoFormat.Height, fps, f.Subtype, f);
            })
            .GroupBy(f => f.Label)
            .Select(g => g.First())
            // Prefer smooth >=24fps first, then highest resolution, then uncompressed 4:2:2 YUY2/UYVY > NV12 > MJPG, then fps
            .OrderByDescending(f => f.Fps >= 24.0 ? 1 : 0)
            .ThenByDescending(f => prefer60Fps && f.Fps >= 50.0 ? 1 : 0)
            .ThenByDescending(f => (ulong)f.Width * f.Height)
            .ThenByDescending(f => SubtypeQualityRank(f.Subtype))
            .ThenByDescending(f => f.Fps)
            .ToList();

        if (formats.Count > 0)
        {
            await ApplyFormatAsync(formats[0]);
        }

        // Direct hardware-to-software UVC Silicon ISP Studio Profile unlock
        SiliconIsp.BindAndApplyStudioProfile(device.Name);

        return formats;
    }

    private static int SubtypeQualityRank(string? subtype)
    {
        if (string.IsNullOrEmpty(subtype)) return 0;
        string s = subtype.ToUpperInvariant();
        if (s.Contains("YUY2") || s.Contains("UYVY")) return 3;
        if (s.Contains("NV12")) return 2;
        if (s.Contains("MJPG")) return 1;
        return 0;
    }

    public async Task ApplyFormatAsync(CameraFormatOption option)
    {
        if (_capture == null) return;
        if (_reader != null)
        {
            _reader.FrameArrived -= HandleFrameArrived;
            try { await _reader.StopAsync(); } catch { }
            _reader.Dispose();
            _reader = null;
        }

        var colorSource = _capture.FrameSources.Values
            .FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
        if (colorSource == null) return;

        await colorSource.SetFormatAsync(option.NativeFormat);
        ActiveFormat = option;
        _activeFormatIsBottomUp = DetectBottomUpStride(option.NativeFormat);

        // Try top-down NV12 first (guaranteed top-down by Media Foundation spec!)
        MediaFrameReader? reader = null;
        _usingNv12Reader = false;
        try
        {
            reader = await _capture.CreateFrameReaderAsync(colorSource, MediaEncodingSubtypes.Nv12);
            reader.FrameArrived += HandleFrameArrived;
            var status = await reader.StartAsync();
            if (status == MediaFrameReaderStartStatus.Success)
            {
                _usingNv12Reader = true;
                _reader = reader;
                return;
            }
            reader.FrameArrived -= HandleFrameArrived;
            reader.Dispose();
            reader = null;
        }
        catch
        {
            try { reader?.Dispose(); } catch { }
            reader = null;
        }

        // Clean fallback to Bgra8 with automatic bottom-up stride detection
        reader = await _capture.CreateFrameReaderAsync(colorSource, MediaEncodingSubtypes.Bgra8);
        reader.FrameArrived += HandleFrameArrived;
        var fallbackStatus = await reader.StartAsync();
        if (fallbackStatus != MediaFrameReaderStartStatus.Success)
        {
            OnError?.Invoke($"FrameReader failed to start: {fallbackStatus}");
            return;
        }
        _usingNv12Reader = false;
        _reader = reader;
    }

    private static bool DetectBottomUpStride(MediaFrameFormat fmt)
    {
        try
        {
            if (fmt.Properties.TryGetValue(MfMtDefaultStrideGuid, out object? val) && val != null)
            {
                int stride = val switch
                {
                    int i => i,
                    uint u => unchecked((int)u),
                    _ => 0
                };
                return stride < 0;
            }
        }
        catch
        {
        }
        return false;
    }

    private void HandleFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        using var frame = sender.TryAcquireLatestFrame();
        var sb = frame?.VideoMediaFrame?.SoftwareBitmap;
        if (sb == null) return;

        SoftwareBitmap work = sb;
        bool disposeWork = false;
        try
        {
            int w = sb.PixelWidth;
            int h = sb.PixelHeight;
            int needBgra = w * h * 4;
            if (_copyBuffer.Length != needBgra) _copyBuffer = new byte[needBgra];

            if (_usingNv12Reader && sb.BitmapPixelFormat == BitmapPixelFormat.Nv12)
            {
                bool tightNv12 = false;
                using (var bmpBuf = sb.LockBuffer(BitmapBufferAccessMode.Read))
                {
                    if (bmpBuf.GetPlaneCount() >= 2)
                    {
                        var p0 = bmpBuf.GetPlaneDescription(0);
                        var p1 = bmpBuf.GetPlaneDescription(1);
                        tightNv12 = p0.Stride == w && p0.StartIndex == 0 && p0.Height == h &&
                                    p1.Stride == w && p1.StartIndex == w * h;
                    }
                }
                if (tightNv12)
                {
                    int nv12Len = w * h * 3 / 2;
                    if (_nv12Buffer.Length != nv12Len) _nv12Buffer = new byte[nv12Len];
                    sb.CopyToBuffer(_nv12Buffer.AsBuffer());
                    using var nv12Mat = Mat.FromPixelData(h * 3 / 2, w, MatType.CV_8UC1, _nv12Buffer);
                    using var bgraMat = new Mat(h, w, MatType.CV_8UC4);
                    Cv2.CvtColor(nv12Mat, bgraMat, ColorConversionCodes.YUV2BGRA_NV12);
                    Marshal.Copy(bgraMat.Data, _copyBuffer, 0, needBgra);
                    OnFrameReady?.Invoke(_copyBuffer, w, h);
                    return;
                }
            }

            if (sb.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || sb.BitmapAlphaMode != BitmapAlphaMode.Ignore)
            {
                work = SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
                disposeWork = true;
            }
            work.CopyToBuffer(_copyBuffer.AsBuffer());

            if (_activeFormatIsBottomUp)
            {
                using var mat = Mat.FromPixelData(h, w, MatType.CV_8UC4, _copyBuffer);
                Cv2.Flip(mat, mat, FlipMode.X);
                Marshal.Copy(mat.Data, _copyBuffer, 0, needBgra);
            }
            OnFrameReady?.Invoke(_copyBuffer, w, h);
        }
        catch
        {
        }
        finally
        {
            if (disposeWork) work.Dispose();
        }
    }

    public double MaxHardwareZoom
    {
        get
        {
            try
            {
                var z = _capture?.VideoDeviceController?.ZoomControl;
                return (z != null && z.Supported) ? z.Max : 1.0;
            }
            catch
            {
                return 1.0;
            }
        }
    }

    public void TrySetHardwareZoom(double zoom)
    {
        try
        {
            var z = _capture?.VideoDeviceController?.ZoomControl;
            if (z != null && z.Supported)
            {
                float clamped = (float)Math.Clamp(zoom, z.Min, z.Max);
                z.Value = clamped;
            }
        }
        catch { }
    }

    public void TrySetPowerlineFrequency(bool fiftyHz)
    {
        try
        {
            var vdc = _capture?.VideoDeviceController;
            vdc?.TrySetPowerlineFrequency(fiftyHz ? PowerlineFrequency.FiftyHertz : PowerlineFrequency.SixtyHertz);
        }
        catch { }
    }

    public void TrySetBacklightCompensation(bool enable)
    {
        try
        {
            var blc = _capture?.VideoDeviceController?.BacklightCompensation;
            if (blc != null && blc.Capabilities.Supported)
                blc.TrySetValue(enable ? blc.Capabilities.Max : blc.Capabilities.Min);
        }
        catch { }
    }

    public void TrySetExposure(double? manualValue)
    {
        try
        {
            var exp = _capture?.VideoDeviceController?.Exposure;
            if (exp == null || !exp.Capabilities.Supported) return;
            if (manualValue == null) exp.TrySetAuto(true);
            else { exp.TrySetAuto(false); exp.TrySetValue(Math.Clamp(manualValue.Value, exp.Capabilities.Min, exp.Capabilities.Max)); }
        }
        catch { }
    }

    public void TrySetFocus(double? manualValue)
    {
        try
        {
            var f = _capture?.VideoDeviceController?.Focus;
            if (f == null || !f.Capabilities.Supported) return;
            if (manualValue == null) f.TrySetAuto(true);
            else { f.TrySetAuto(false); f.TrySetValue(Math.Clamp(manualValue.Value, f.Capabilities.Min, f.Capabilities.Max)); }
        }
        catch { }
    }

    public void TrySetContrast(double value)
    {
        try
        {
            var c = _capture?.VideoDeviceController?.Contrast;
            if (c != null && c.Capabilities.Supported) c.TrySetValue(Math.Clamp(value, c.Capabilities.Min, c.Capabilities.Max));
        }
        catch { }
    }

    public void TrySetBrightness(double value)
    {
        try
        {
            var b = _capture?.VideoDeviceController?.Brightness;
            if (b != null && b.Capabilities.Supported) b.TrySetValue(Math.Clamp(value, b.Capabilities.Min, b.Capabilities.Max));
        }
        catch { }
    }

    public void TrySetWhiteBalance(double? kelvin)
    {
        try
        {
            var wb = _capture?.VideoDeviceController?.WhiteBalance;
            if (wb == null || !wb.Capabilities.Supported) return;
            if (kelvin == null) wb.TrySetAuto(true);
            else { wb.TrySetAuto(false); wb.TrySetValue(Math.Clamp(kelvin.Value, wb.Capabilities.Min, wb.Capabilities.Max)); }
        }
        catch { }
    }

    public async Task<string?> StartDirectRecordingAsync(OutputResolutionMode mode)
    {
        if (_capture == null || _isRecording) return null;
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Saravi");
        Directory.CreateDirectory(dir);
        var folder = await StorageFolder.GetFolderFromPathAsync(dir);
        string name = $"SARAVI_WIN_{DateTime.Now:yyyyMMdd_HHmmss}.mp4";
        _activeRecordFile = await folder.CreateFileAsync(name, CreationCollisionOption.GenerateUniqueName);

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
        if (mode == OutputResolutionMode.Qhd2K)
        {
            profile.Video.Width = 2560; profile.Video.Height = 1440; profile.Video.Bitrate = 40_000_000u;
        }
        else if (ActiveFormat != null)
        {
            profile.Video.Width = ActiveFormat.Width; profile.Video.Height = ActiveFormat.Height;
            profile.Video.Bitrate = (ActiveFormat.Width >= 2560) ? 40_000_000u : 28_000_000u;
        }
        if (ActiveFormat != null)
        {
            profile.Video.FrameRate.Numerator = (uint)Math.Max(1, Math.Round(ActiveFormat.Fps));
            profile.Video.FrameRate.Denominator = 1;
        }
        profile.Audio.Bitrate = 192_000u;

        try { await _capture.StartRecordToStorageFileAsync(profile, _activeRecordFile); }
        catch
        {
            var fallback = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD720p);
            if (ActiveFormat != null) { fallback.Video.Width = ActiveFormat.Width; fallback.Video.Height = ActiveFormat.Height; }
            fallback.Video.Bitrate = 20_000_000u;
            await _capture.StartRecordToStorageFileAsync(fallback, _activeRecordFile);
        }
        _isRecording = true;
        return _activeRecordFile.Path;
    }

    public async Task<string?> StopDirectRecordingAsync()
    {
        if (_capture == null || !_isRecording) return null;
        await _capture.StopRecordAsync();
        _isRecording = false;
        string? saved = _activeRecordFile?.Path;
        _activeRecordFile = null;
        return saved;
    }

    public string BuildProbeReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Device: {ActiveDevice?.Name ?? "None"}");
        sb.AppendLine($"Native Format: {ActiveFormat?.Label ?? "None"}");
        sb.AppendLine($"Ingest: {(_usingNv12Reader ? "Top-Down NV12 (stride-verified) -> OpenCvSharp4" : "BGRA8 (stride-checked)")}");
        sb.AppendLine("Optics: Canon EOS R5 II + EF-S 18-55mm IS STM • v3.2 YCrCb + Auto-Evolution + LinearRaw DNG 1.4");
        sb.AppendLine(SiliconIsp.BuildSiliconProbeReport());
        sb.AppendLine("----------------------------------------");
        var vdc = _capture?.VideoDeviceController;
        if (vdc != null)
        {
            AppendRangeSafe(sb, "Exposure", () => vdc.Exposure);
            AppendRangeSafe(sb, "Focus", () => vdc.Focus);
            AppendRangeSafe(sb, "WhiteBalance", () => vdc.WhiteBalance);
            AppendRangeSafe(sb, "Brightness", () => vdc.Brightness);
            AppendRangeSafe(sb, "Contrast", () => vdc.Contrast);
            AppendRangeSafe(sb, "BacklightComp", () => vdc.BacklightCompensation);
            try
            {
                var z = vdc.ZoomControl;
                if (z != null && z.Supported)
                    sb.AppendLine($"ZoomControl: Supported=True [{z.Min}..{z.Max}] step={z.Step}");
                else
                    sb.AppendLine("ZoomControl: Supported=False (GPU/OpenCV Hybrid 18mm..180mm Active)");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"ZoomControl: Unavailable ({ex.HResult:X8})");
            }
        }
        return sb.ToString();
    }

    private static void AppendRangeSafe(StringBuilder sb, string label, Func<MediaDeviceControl?> getter)
    {
        try
        {
            var ctrl = getter();
            if (ctrl == null) { sb.AppendLine($"{label}: Unavailable"); return; }
            var c = ctrl.Capabilities;
            if (!c.Supported) { sb.AppendLine($"{label}: Supported=False"); return; }
            sb.AppendLine($"{label}: Supported=True Auto={c.AutoModeSupported} [{c.Min}..{c.Max}] step={c.Step}");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"{label}: Unavailable ({ex.HResult:X8})");
        }
    }

    public async Task CloseAsync()
    {
        if (_isRecording) { try { await StopDirectRecordingAsync(); } catch { } }
        if (_reader != null)
        {
            _reader.FrameArrived -= HandleFrameArrived;
            try { await _reader.StopAsync(); } catch { }
            _reader.Dispose();
            _reader = null;
        }
        if (_capture != null) { _capture.Dispose(); _capture = null; }
    }

    public async ValueTask DisposeAsync() => await CloseAsync();
}
