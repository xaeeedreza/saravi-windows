using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using SaraviWindows.Models;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.Devices;
using Windows.Media.MediaProperties;
using Windows.Storage;

namespace SaraviWindows.Engine;

/// <summary>
/// Root Windows camera engine built over Windows.Media.Capture.MediaCapture + VideoDeviceController:
///  - Prefers 60fps UVC formats automatically when exposed by hardware
///  - Exposes Powerline Frequency anti-flicker (50Hz/60Hz) and Backlight Compensation
///  - Reusable pixel copy buffer eliminating GC stutter on dual-core notebooks
/// </summary>
public sealed class SaraviMediaEngine : IAsyncDisposable
{
    public event Action<byte[], int, int>? OnFrameReady;
    public event Action<string>? OnError;

    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private byte[] _copyBuffer = Array.Empty<byte>();
    private bool _isRecording;
    private StorageFile? _activeRecordFile;

    public CameraDeviceOption? ActiveDevice { get; private set; }
    public CameraFormatOption? ActiveFormat { get; private set; }
    public bool IsRecording => _isRecording;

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
            .OrderByDescending(f => prefer60Fps && f.Fps >= 50.0 ? 1 : 0)
            .ThenByDescending(f => f.PixelScore)
            .ToList();

        if (formats.Count > 0)
        {
            await ApplyFormatAsync(formats[0]);
        }

        return formats;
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

        var reader = await _capture.CreateFrameReaderAsync(colorSource, MediaEncodingSubtypes.Bgra8);
        reader.FrameArrived += HandleFrameArrived;
        var status = await reader.StartAsync();
        if (status != MediaFrameReaderStartStatus.Success)
        {
            OnError?.Invoke($"FrameReader failed to start: {status}");
            return;
        }
        _reader = reader;
    }

    private void HandleFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        using var frame = sender.TryAcquireLatestFrame();
        var sb = frame?.VideoMediaFrame?.SoftwareBitmap;
        if (sb == null) return;

        SoftwareBitmap bgra = sb;
        bool disposeConverted = false;
        try
        {
            if (sb.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || sb.BitmapAlphaMode != BitmapAlphaMode.Ignore)
            {
                bgra = SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
                disposeConverted = true;
            }
            int w = bgra.PixelWidth;
            int h = bgra.PixelHeight;
            int need = w * h * 4;
            if (_copyBuffer.Length != need) _copyBuffer = new byte[need];
            bgra.CopyToBuffer(_copyBuffer.AsBuffer());
            OnFrameReady?.Invoke(_copyBuffer, w, h);
        }
        catch
        {
        }
        finally
        {
            if (disposeConverted) bgra.Dispose();
        }
    }

    public double MaxHardwareZoom
    {
        get
        {
            var z = _capture?.VideoDeviceController?.ZoomControl;
            return (z != null && z.Supported) ? z.Max : 1.0;
        }
    }

    public void TrySetHardwareZoom(double zoom)
    {
        var z = _capture?.VideoDeviceController?.ZoomControl;
        if (z != null && z.Supported)
        {
            float clamped = (float)Math.Clamp(zoom, z.Min, z.Max);
            z.Value = clamped;
        }
    }

    public void TrySetPowerlineFrequency(bool fiftyHz)
    {
        try
        {
            var vdc = _capture?.VideoDeviceController;
            if (vdc != null)
            {
                vdc.TrySetPowerlineFrequency(fiftyHz ? PowerlineFrequency.FiftyHertz : PowerlineFrequency.SixtyHertz);
            }
        }
        catch
        {
        }
    }

    public void TrySetBacklightCompensation(bool enable)
    {
        try
        {
            var blc = _capture?.VideoDeviceController?.BacklightCompensation;
            if (blc != null && blc.Capabilities.Supported)
            {
                blc.TrySetValue(enable ? blc.Capabilities.Max : blc.Capabilities.Min);
            }
        }
        catch
        {
        }
    }

    public void TrySetExposure(double? manualValue)
    {
        var exp = _capture?.VideoDeviceController?.Exposure;
        if (exp == null || !exp.Capabilities.Supported) return;
        if (manualValue == null) exp.TrySetAuto(true);
        else
        {
            exp.TrySetAuto(false);
            exp.TrySetValue(Math.Clamp(manualValue.Value, exp.Capabilities.Min, exp.Capabilities.Max));
        }
    }

    public void TrySetFocus(double? manualValue)
    {
        var f = _capture?.VideoDeviceController?.Focus;
        if (f == null || !f.Capabilities.Supported) return;
        if (manualValue == null) f.TrySetAuto(true);
        else
        {
            f.TrySetAuto(false);
            f.TrySetValue(Math.Clamp(manualValue.Value, f.Capabilities.Min, f.Capabilities.Max));
        }
    }

    public void TrySetContrast(double value)
    {
        var c = _capture?.VideoDeviceController?.Contrast;
        if (c != null && c.Capabilities.Supported)
            c.TrySetValue(Math.Clamp(value, c.Capabilities.Min, c.Capabilities.Max));
    }

    public void TrySetBrightness(double value)
    {
        var b = _capture?.VideoDeviceController?.Brightness;
        if (b != null && b.Capabilities.Supported)
            b.TrySetValue(Math.Clamp(value, b.Capabilities.Min, b.Capabilities.Max));
    }

    public void TrySetWhiteBalance(double? kelvin)
    {
        var wb = _capture?.VideoDeviceController?.WhiteBalance;
        if (wb == null || !wb.Capabilities.Supported) return;
        if (kelvin == null) wb.TrySetAuto(true);
        else
        {
            wb.TrySetAuto(false);
            wb.TrySetValue(Math.Clamp(kelvin.Value, wb.Capabilities.Min, wb.Capabilities.Max));
        }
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
            profile.Video.Width = 2560;
            profile.Video.Height = 1440;
            profile.Video.Bitrate = 40_000_000u;
        }
        else if (ActiveFormat != null)
        {
            profile.Video.Width = ActiveFormat.Width;
            profile.Video.Height = ActiveFormat.Height;
            profile.Video.Bitrate = (ActiveFormat.Width >= 2560) ? 40_000_000u : 28_000_000u;
        }
        if (ActiveFormat != null)
        {
            profile.Video.FrameRate.Numerator = (uint)Math.Max(1, Math.Round(ActiveFormat.Fps));
            profile.Video.FrameRate.Denominator = 1;
        }
        profile.Audio.Bitrate = 192_000u;

        try
        {
            await _capture.StartRecordToStorageFileAsync(profile, _activeRecordFile);
        }
        catch
        {
            var fallback = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD720p);
            if (ActiveFormat != null)
            {
                fallback.Video.Width = ActiveFormat.Width;
                fallback.Video.Height = ActiveFormat.Height;
            }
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
        sb.AppendLine("Optics: Canon EOS R5 II + EF-S 18-55mm IS STM");
        sb.AppendLine("Pipeline: Zero-Ghost Gate -> YCbCr Denoise -> Catmull-Rom 2K MTF -> Styles");
        sb.AppendLine("----------------------------------------");
        var vdc = _capture?.VideoDeviceController;
        if (vdc != null)
        {
            AppendRange(sb, "Exposure", vdc.Exposure);
            AppendRange(sb, "Focus", vdc.Focus);
            AppendRange(sb, "WhiteBalance", vdc.WhiteBalance);
            AppendRange(sb, "Brightness", vdc.Brightness);
            AppendRange(sb, "Contrast", vdc.Contrast);
            AppendRange(sb, "BacklightComp", vdc.BacklightCompensation);
            var z = vdc.ZoomControl;
            sb.AppendLine($"ZoomControl: Supported={z.Supported} [{z.Min}..{z.Max}] step={z.Step}");
        }
        return sb.ToString();
    }

    private static void AppendRange(StringBuilder sb, string label, MediaDeviceControl ctrl)
    {
        var c = ctrl.Capabilities;
        sb.AppendLine($"{label}: Supported={c.Supported} Auto={c.AutoModeSupported} [{c.Min}..{c.Max}] step={c.Step}");
    }

    public async Task CloseAsync()
    {
        if (_isRecording)
        {
            try { await StopDirectRecordingAsync(); } catch { }
        }
        if (_reader != null)
        {
            _reader.FrameArrived -= HandleFrameArrived;
            try { await _reader.StopAsync(); } catch { }
            _reader.Dispose();
            _reader = null;
        }
        if (_capture != null)
        {
            _capture.Dispose();
            _capture = null;
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync();
}
