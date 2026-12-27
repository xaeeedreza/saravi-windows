using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SaraviWindows.Engine;
using SaraviWindows.Models;

namespace SaraviWindows;

public partial class MainWindow : Window
{
    private readonly SaraviMediaEngine _media = new();
    private readonly SaraviFrameProcessor _processor = new();
    private readonly SaraviPhoneBridge _bridge = new();
    private readonly SaraviLightSensorEngine _lightSensor = new();
    private readonly SaraviDurabilityGuard _durability = new();
    private readonly DispatcherTimer _watchdogTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private Saravi2KVideoWriter? _videoWriter;

    private WriteableBitmap? _bitmap;
    private byte[]? _latestRawFrame;
    private int _latestRawW;
    private int _latestRawH;
    private volatile bool _processingFrame;
    private volatile bool _recordingBusy;
    private long _frameCounter;
    private long _fpsCounter;
    private DateTime _fpsWindowStart = DateTime.UtcNow;
    private int _currentFps;

    private OutputResolutionMode _outputMode = OutputResolutionMode.Qhd2K;
    private FocusPlaneMode _focusPlaneMode = FocusPlaneMode.AutoSubject;
    private float _focusDistance = 0.35f;
    private float _currentZoom = 1.0f;
    private float _denoiseStrength = 0.65f;
    private float _detailBoost = 0.55f;
    private bool _autoDynamicRange = true;
    private bool _mirrorX;
    private bool _flipY;
    private bool _prefer60Fps = true;
    private float _bokehStrength;
    private float _focusX = 0.5f;
    private float _focusY = 0.45f;
    private float _tone;
    private float _color;
    private float _warmth;
    private bool _isLogFlat;
    private bool _isMono;

    public MainWindow()
    {
        InitializeComponent();
        _durability.InstallCrashVault();

        // Restore persisted preferences
        _mirrorX = _durability.Settings.MirrorX;
        _flipY = _durability.Settings.FlipY;
        _prefer60Fps = _durability.Settings.Prefer60Fps;
        if (Enum.TryParse<FocusPlaneMode>(_durability.Settings.FocusPlaneMode, out var fm))
        {
            _focusPlaneMode = fm;
        }
        _denoiseStrength = (float)Math.Clamp(_durability.Settings.DenoisePercent / 100.0, 0.0, 1.0);
        _detailBoost = (float)Math.Clamp(_durability.Settings.DetailPercent / 100.0, 0.0, 1.0);
        DenoiseSlider.Value = Math.Round(_denoiseStrength * 100.0);
        DetailSlider.Value = Math.Round(_detailBoost * 100.0);

        OutputResCombo.ItemsSource = ResolutionOption.All;
        OutputResCombo.SelectedIndex = 0;

        StyleCombo.ItemsSource = StylePreset.All;
        StyleCombo.DisplayMemberPath = nameof(StylePreset.Label);
        int presetIdx = 0;
        for (int i = 0; i < StylePreset.All.Count; i++)
        {
            if (StylePreset.All[i].Id == _durability.Settings.StylePresetId) { presetIdx = i; break; }
        }
        StyleCombo.SelectedIndex = presetIdx;

        UpdateToggleVisuals();
        RefreshGalleryCornerThumbnail();

        _media.OnFrameReady += HandleIncomingFrame;
        _media.OnError += msg => Dispatcher.BeginInvoke(() => StatusText.Text = $"ERR: {msg}");
        _bridge.OnFrameReady += HandleIncomingFrame;
        _bridge.OnStatusChanged += s => Dispatcher.BeginInvoke(() => StatusText.Text = s);

        _watchdogTimer.Tick += async (_, _) =>
        {
            if (_media.ActiveDevice != null && !_bridge.IsConnected && _durability.IsPreviewStalled(4500.0))
            {
                _durability.RecoveryCount++;
                _durability.RecordFrameDurationMs(16.0);
                try
                {
                    await _media.OpenDeviceAsync(_media.ActiveDevice, _prefer60Fps);
                    _media.TrySetPowerlineFrequency(_durability.Settings.Powerline50Hz);
                }
                catch (Exception ex)
                {
                    _durability.LogCrash("WatchdogRecover", ex);
                }
            }
        };

        Loaded += async (_, _) =>
        {
            if (_durability.IsStorageLow)
            {
                StatusText.Text = $"WARNING: Low disk space ({_durability.FreeDiskMb} MB free)";
            }
            await RefreshDevicesAsync();
            _watchdogTimer.Start();
        };

        Closing += async (_, _) =>
        {
            _watchdogTimer.Stop();
            _durability.SaveSettings();
            if (_videoWriter != null)
            {
                await _videoWriter.StopAsync();
                _videoWriter.Dispose();
                _videoWriter = null;
            }
            _bridge.Dispose();
            await _media.DisposeAsync();
        };
    }

    private async Task RefreshDevicesAsync()
    {
        try
        {
            var devices = await _media.EnumerateDevicesAsync();
            DeviceCombo.ItemsSource = devices;
            if (devices.Count > 0) DeviceCombo.SelectedIndex = 0;
            else StatusText.Text = "No local webcam found — use Phone Bridge stream";
        }
        catch (Exception ex)
        {
            _durability.LogCrash("RefreshDevices", ex);
            StatusText.Text = $"Enum error: {ex.Message}";
        }
    }

    private async void DeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DeviceCombo.SelectedItem is not CameraDeviceOption dev) return;
        _bridge.Stop();
        BtnBridge.Content = "CONNECT PHONE STREAM";
        StatusText.Text = $"Opening {dev.Name}...";
        try
        {
            var formats = await _media.OpenDeviceAsync(dev, _prefer60Fps);
            _media.TrySetPowerlineFrequency(_durability.Settings.Powerline50Hz);
            _media.TrySetBacklightCompensation(true);
            FormatCombo.ItemsSource = formats;
            if (formats.Count > 0) FormatCombo.SelectedIndex = 0;
            StatusText.Text = $"SARAVI v2.0 • {dev.Name} • {formats.Count} formats";
        }
        catch (Exception ex)
        {
            _durability.LogCrash("OpenDevice", ex);
            StatusText.Text = $"Open error: {ex.Message}";
        }
    }

    private async void FormatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FormatCombo.SelectedItem is not CameraFormatOption fmt) return;
        if (_media.ActiveFormat?.Label == fmt.Label) return;
        await _media.ApplyFormatAsync(fmt);
        StatusText.Text = $"SARAVI v2.0 • IN {fmt.Label}";
    }

    private void OutputResCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OutputResCombo.SelectedItem is ResolutionOption opt)
        {
            _outputMode = opt.Mode;
        }
    }

    private RenderParameters BuildRenderParameters(float shaderZoom, OutputResolutionMode modeOverride)
    {
        int equivMm = Math.Clamp((int)MathF.Round(18.0f * _currentZoom), 18, 200);
        return new RenderParameters(
            OutputMode: modeOverride,
            ShaderZoom: shaderZoom,
            DenoiseStrength: _denoiseStrength,
            DetailBoost: _detailBoost,
            AutoDynamicRange: _autoDynamicRange,
            MirrorX: _mirrorX,
            FlipY: _flipY,
            StyleTone: _tone,
            StyleColor: _color,
            StyleWarmth: _warmth,
            IsLogFlat: _isLogFlat,
            IsMono: _isMono,
            BokehStrength: _bokehStrength,
            FocusPlaneMode: _focusPlaneMode,
            FocusDistance: _focusDistance,
            FocusX: _focusX,
            FocusY: _focusY,
            LowLightGain: _lightSensor.LowLightGain,
            FocalLengthMm: equivMm,
            FrameIndex: _frameCounter
        );
    }

    private void HandleIncomingFrame(byte[] bgra, int width, int height)
    {
        if (_processingFrame) return;
        _processingFrame = true;
        var sw = Stopwatch.StartNew();
        try
        {
            int rawLen = width * height * 4;
            if (_latestRawFrame == null || _latestRawFrame.Length != rawLen) _latestRawFrame = new byte[rawLen];
            Buffer.BlockCopy(bgra, 0, _latestRawFrame, 0, rawLen);
            _latestRawW = width;
            _latestRawH = height;

            _frameCounter++;
            if ((_frameCounter & 7) == 1) _lightSensor.SampleFrameLuminance(bgra, width, height);
            if ((_frameCounter & 31) == 1) _durability.EstimateLensSharpness(bgra, width, height);

            double hwMax = Math.Max(1.0, _media.MaxHardwareZoom);
            double hwZoom = Math.Min(_currentZoom, hwMax);
            float shaderZoom = (float)Math.Max(1.0, _currentZoom / hwZoom);

            var liveParams = BuildRenderParameters(shaderZoom, _outputMode);
            ProcessedFrame pf = _processor.ProcessLiveFast(bgra, width, height, liveParams);
            int outW = pf.Width;
            int outH = pf.Height;

            // Off-UI 2K master frame submission during active video recording
            var activeWriter = _videoWriter;
            if (activeWriter != null && !_recordingBusy)
            {
                _recordingBusy = true;
                byte[] recCopy = new byte[rawLen];
                Buffer.BlockCopy(bgra, 0, recCopy, 0, rawLen);
                var recParams = BuildRenderParameters(shaderZoom, _outputMode);
                _ = Task.Run(() =>
                {
                    try
                    {
                        var master = _processor.Render2KMaster(recCopy, width, height, recParams);
                        activeWriter.SubmitFrame(master.Pixels, master.Width, master.Height);
                    }
                    catch { }
                    finally { _recordingBusy = false; }
                });
            }

            _fpsCounter++;
            double elapsed = (DateTime.UtcNow - _fpsWindowStart).TotalSeconds;
            if (elapsed >= 1.0)
            {
                _currentFps = (int)Math.Round(_fpsCounter / elapsed);
                _fpsCounter = 0;
                _fpsWindowStart = DateTime.UtcNow;
            }

            sw.Stop();
            _durability.RecordFrameDurationMs(sw.Elapsed.TotalMilliseconds);

            byte[] pixels = pf.Pixels;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (_bitmap == null || _bitmap.PixelWidth != outW || _bitmap.PixelHeight != outH)
                {
                    _bitmap = new WriteableBitmap(outW, outH, 96, 96, PixelFormats.Bgr32, null);
                    PreviewImage.Source = _bitmap;
                }

                // Zero-copy BackBuffer write (no unsafe blocks, minimal GC pressure!)
                if (_bitmap.BackBufferStride == outW * 4)
                {
                    _bitmap.Lock();
                    try
                    {
                        Marshal.Copy(pixels, 0, _bitmap.BackBuffer, outW * outH * 4);
                        _bitmap.AddDirtyRect(new Int32Rect(0, 0, outW, outH));
                    }
                    finally
                    {
                        _bitmap.Unlock();
                    }
                }
                else
                {
                    _bitmap.WritePixels(new Int32Rect(0, 0, outW, outH), pixels, outW * 4, 0);
                }

                string recTag = _videoWriter != null || _media.IsRecording ? " • REC" : "";
                int equivMm = Math.Clamp((int)MathF.Round(18.0f * _currentZoom), 18, 200);
                StatusText.Text = $"SARAVI v2.0 • {equivMm}mm • {outW}×{outH} • {_currentFps}fps • ZERO-GHOST{recTag}";
            });
        }
        catch (Exception ex)
        {
            _durability.LogCrash("HandleIncomingFrame", ex);
        }
        finally
        {
            _processingFrame = false;
        }
    }

    private void UpdateToggleVisuals()
    {
        if (BtnMirror != null) BtnMirror.Foreground = new SolidColorBrush(_mirrorX ? Color.FromRgb(0xFF, 0xD6, 0x0A) : Colors.White);
        if (BtnFlipV != null) BtnFlipV.Foreground = new SolidColorBrush(_flipY ? Color.FromRgb(0xFF, 0xD6, 0x0A) : Colors.White);
        if (BtnFpsMode != null)
        {
            BtnFpsMode.Content = _prefer60Fps ? "60 FPS" : "30 FPS";
            BtnFpsMode.Foreground = new SolidColorBrush(_prefer60Fps ? Color.FromRgb(0x1B, 0xC4, 0xB9) : Colors.White);
        }
        if (BtnFocusPlane != null)
        {
            BtnFocusPlane.Content = _focusPlaneMode switch
            {
                FocusPlaneMode.NearBgBlur => "FOCUS: NEAR",
                FocusPlaneMode.FarFgBlur => "FOCUS: FAR",
                _ => "FOCUS: AF"
            };
        }
        if (BtnAntiFlicker != null)
        {
            BtnAntiFlicker.Content = _durability.Settings.Powerline50Hz ? "50Hz" : "60Hz";
        }
        if (FocusDistLabel != null)
        {
            FocusDistLabel.Text = _focusDistance >= 0.94f
                ? "FOCUS DIST: ∞"
                : $"FOCUS DIST: {0.25f + _focusDistance * _focusDistance * 9.75f:0.2}m";
        }
    }

    private void RefreshGalleryCornerThumbnail()
    {
        try
        {
            var latest = GalleryWindow.LoadAllSaraviMedia().FirstOrDefault();
            if (latest == null)
            {
                GalleryThumb.Source = null;
                GalleryEmptyBadge.Text = "GALLERY";
                GalleryEmptyBadge.Visibility = Visibility.Visible;
                GalleryVideoBadge.Visibility = Visibility.Collapsed;
                return;
            }
            GalleryEmptyBadge.Visibility = Visibility.Collapsed;
            GalleryVideoBadge.Visibility = latest.IsVideo ? Visibility.Visible : Visibility.Collapsed;
            if (!latest.IsVideo)
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.DecodePixelWidth = 128;
                bi.UriSource = new Uri(latest.FilePath);
                bi.EndInit();
                GalleryThumb.Source = bi;
            }
            else
            {
                GalleryThumb.Source = null;
                GalleryEmptyBadge.Text = "MP4";
                GalleryEmptyBadge.Visibility = Visibility.Visible;
            }
        }
        catch { }
    }

    private void BtnGallery_Click(object sender, RoutedEventArgs e)
    {
        var win = new GalleryWindow { Owner = this };
        win.ShowDialog();
        RefreshGalleryCornerThumbnail();
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();

    private void BtnProbe_Click(object sender, RoutedEventArgs e)
    {
        string report = _media.BuildProbeReport() +
                        "\n--- Autonomous Light Sensor ---\n" + _lightSensor.StatusSummary() +
                        "\n--- Durability Guard ---\n" + _durability.BuildHealthReport();
        MessageBox.Show(report, "Saravi Windows v2.0 Optical & Durability Probe", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnAntiFlicker_Click(object sender, RoutedEventArgs e)
    {
        _durability.Settings.Powerline50Hz = !_durability.Settings.Powerline50Hz;
        _durability.SaveSettings();
        _media.TrySetPowerlineFrequency(_durability.Settings.Powerline50Hz);
        UpdateToggleVisuals();
    }

    private async void BtnBridge_Click(object sender, RoutedEventArgs e)
    {
        if (_bridge.IsConnected)
        {
            _bridge.Stop();
            BtnBridge.Content = "CONNECT PHONE STREAM";
            await RefreshDevicesAsync();
        }
        else
        {
            await _media.CloseAsync();
            BtnBridge.Content = "DISCONNECT BRIDGE";
            _ = _bridge.StartAsync(BridgeUrlBox.Text.Trim());
        }
    }

    private void ZoomPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && double.TryParse(b.Tag?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double z))
        {
            ZoomSlider.Value = z;
        }
    }

    private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _currentZoom = (float)e.NewValue;
        _media.TrySetHardwareZoom(_currentZoom);
        if (ZoomLabel != null)
        {
            int equivMm = Math.Clamp((int)MathF.Round(18.0f * _currentZoom), 18, 200);
            ZoomLabel.Text = $"FOCAL LENGTH: {equivMm}mm ({_currentZoom:0.0}x)";
        }
    }

    private void DenoiseSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _denoiseStrength = (float)(e.NewValue / 100.0);
        _durability.Settings.DenoisePercent = e.NewValue;
        if (DenoiseLabel != null) DenoiseLabel.Text = $"CHROMA + LUMA DENOISE: {(int)Math.Round(e.NewValue)}%";
    }

    private void DetailSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _detailBoost = (float)(e.NewValue / 100.0);
        _durability.Settings.DetailPercent = e.NewValue;
        if (DetailLabel != null) DetailLabel.Text = $"OPTICAL MTF / CLARITY: {(int)Math.Round(e.NewValue)}%";
    }

    private void AutoLiftCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (AutoLiftCheck == null) return;
        _autoDynamicRange = AutoLiftCheck.IsChecked == true;
    }

    private void BtnFocusPlane_Click(object sender, RoutedEventArgs e)
    {
        _focusPlaneMode = _focusPlaneMode switch
        {
            FocusPlaneMode.AutoSubject => FocusPlaneMode.NearBgBlur,
            FocusPlaneMode.NearBgBlur => FocusPlaneMode.FarFgBlur,
            _ => FocusPlaneMode.AutoSubject
        };
        if (_focusPlaneMode != FocusPlaneMode.AutoSubject && _bokehStrength < 0.35f)
        {
            BokehSlider.Value = 0.65;
        }
        _durability.Settings.FocusPlaneMode = _focusPlaneMode.ToString();
        _durability.SaveSettings();
        UpdateToggleVisuals();
    }

    private void FocusDistSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _focusDistance = (float)(e.NewValue / 100.0);
        UpdateToggleVisuals();
    }

    private void BokehSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _bokehStrength = (float)e.NewValue;
        if (BokehLabel != null)
        {
            double fStop = 16.0 - _bokehStrength * (16.0 - 1.2);
            BokehLabel.Text = _bokehStrength <= 0.02f ? "APERTURE / BOKEH: OFF" : $"APERTURE / BOKEH: f/{fStop:0.0}";
        }
    }

    private void StyleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StyleCombo.SelectedItem is not StylePreset preset) return;
        _tone = preset.Tone;
        _color = preset.Color;
        _warmth = preset.Warmth;
        _isLogFlat = preset.IsLogFlat;
        _isMono = preset.IsMono;
        _durability.Settings.StylePresetId = preset.Id;
        if (ToneSlider != null) ToneSlider.Value = _tone;
        if (ColorSlider != null) ColorSlider.Value = _color;
        if (WarmthSlider != null) WarmthSlider.Value = _warmth;
    }

    private void StyleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ToneSlider == null || ColorSlider == null || WarmthSlider == null) return;
        _tone = (float)ToneSlider.Value;
        _color = (float)ColorSlider.Value;
        _warmth = (float)WarmthSlider.Value;
        if (ToneLabel != null) ToneLabel.Text = $"TONE: {_tone:+0.00;-0.00;0.00}";
        if (ColorLabel != null) ColorLabel.Text = $"COLOR: {_color:+0.00;-0.00;0.00}";
        if (WarmthLabel != null) WarmthLabel.Text = $"WARMTH: {_warmth:+0.00;-0.00;0.00}";
    }

    private void BtnMirror_Click(object sender, RoutedEventArgs e)
    {
        _mirrorX = !_mirrorX;
        _durability.Settings.MirrorX = _mirrorX;
        _durability.SaveSettings();
        UpdateToggleVisuals();
    }

    private void BtnFlipV_Click(object sender, RoutedEventArgs e)
    {
        _flipY = !_flipY;
        _durability.Settings.FlipY = _flipY;
        _durability.SaveSettings();
        UpdateToggleVisuals();
    }

    private void BtnFpsMode_Click(object sender, RoutedEventArgs e)
    {
        if (_videoWriter != null || _media.IsRecording) return;
        _prefer60Fps = !_prefer60Fps;
        _durability.Settings.Prefer60Fps = _prefer60Fps;
        _durability.SaveSettings();
        UpdateToggleVisuals();
    }

    private void PreviewImage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var pt = e.GetPosition(PreviewImage);
        if (PreviewImage.ActualWidth > 0 && PreviewImage.ActualHeight > 0)
        {
            _focusX = (float)Math.Clamp(pt.X / PreviewImage.ActualWidth, 0.05, 0.95);
            _focusY = (float)Math.Clamp(pt.Y / PreviewImage.ActualHeight, 0.05, 0.95);
            StatusText.Text = $"Focus Locked ({_focusX:0.00}, {_focusY:0.00})";
        }
    }

    private async void BtnSnap_Click(object sender, RoutedEventArgs e)
    {
        if (_latestRawFrame == null || _latestRawW <= 0 || _latestRawH <= 0)
        {
            StatusText.Text = "No frame ready yet";
            return;
        }
        try
        {
            _durability.RefreshDiskStatus();
            if (ShutterSoundCheck.IsChecked == true) SaraviSoundEffects.PlayShutterClick();
            ShutterFlash.Visibility = Visibility.Visible;

            byte[] rawCopy = new byte[_latestRawFrame.Length];
            Buffer.BlockCopy(_latestRawFrame, 0, rawCopy, 0, rawCopy.Length);
            int rw = _latestRawW, rh = _latestRawH;
            double hwMax = Math.Max(1.0, _media.MaxHardwareZoom);
            float shaderZoom = (float)Math.Max(1.0, _currentZoom / Math.Min(_currentZoom, hwMax));
            var snapParams = BuildRenderParameters(shaderZoom, _outputMode == OutputResolutionMode.Native ? OutputResolutionMode.Qhd2K : _outputMode);

            string savedPath = await Task.Run(() =>
            {
                ProcessedFrame master = _processor.Render2KMaster(rawCopy, rw, rh, snapParams);
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Saravi");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, $"SARAVI_WIN_{master.Width}x{master.Height}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                var src = BitmapSource.Create(master.Width, master.Height, 96, 96, PixelFormats.Bgr32, null, master.Pixels, master.Width * 4);
                src.Freeze();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(src));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                SaraviDurabilityGuard.WriteBytesAtomic(path, ms.ToArray());
                return path;
            });

            await Task.Delay(90);
            ShutterFlash.Visibility = Visibility.Collapsed;
            RefreshGalleryCornerThumbnail();
            StatusText.Text = $"MASTER 2K SAVED: {Path.GetFileName(savedPath)}";
        }
        catch (Exception ex)
        {
            ShutterFlash.Visibility = Visibility.Collapsed;
            _durability.LogCrash("BtnSnap", ex);
            StatusText.Text = $"Save error: {ex.Message}";
        }
    }

    private async void BtnRecord_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_videoWriter == null && !_media.IsRecording)
            {
                if (_latestRawW >= 320 && _latestRawH >= 240)
                {
                    try
                    {
                        int outW = _outputMode == OutputResolutionMode.Qhd2K ? 2560 : 1920;
                        int outH = (int)Math.Round(outW * (_latestRawH / (double)Math.Max(1, _latestRawW)));
                        if ((outH & 1) != 0) outH++;
                        uint reqFps = _prefer60Fps ? 60u : 30u;
                        bool camIsLowFps = (_media.ActiveFormat?.Fps ?? 30.0) < 50.0;
                        var writer = new Saravi2KVideoWriter(outW, outH, fps: reqFps, bitrate: 40_000_000u, interpolateFrom30: camIsLowFps);
                        string outPath = await writer.StartAsync();
                        _videoWriter = writer;
                        BtnRecord.Content = "STOP REC";
                        StatusText.Text = $"REC 2K {reqFps}FPS: {Path.GetFileName(outPath)}";
                        return;
                    }
                    catch (Exception ex)
                    {
                        _durability.LogCrash("Start2KWriter", ex);
                        _videoWriter?.Dispose();
                        _videoWriter = null;
                    }
                }
                string? fallbackPath = await _media.StartDirectRecordingAsync(_outputMode);
                if (fallbackPath != null)
                {
                    BtnRecord.Content = "STOP REC";
                    StatusText.Text = $"REC DIRECT: {Path.GetFileName(fallbackPath)}";
                }
            }
            else if (_videoWriter != null)
            {
                var w = _videoWriter;
                _videoWriter = null;
                string? saved = await w.StopAsync();
                w.Dispose();
                BtnRecord.Content = "REC 2K MP4";
                RefreshGalleryCornerThumbnail();
                StatusText.Text = saved != null ? $"VIDEO SAVED: {Path.GetFileName(saved)}" : "Recording stopped (empty)";
            }
            else
            {
                string? saved = await _media.StopDirectRecordingAsync();
                BtnRecord.Content = "REC 2K MP4";
                RefreshGalleryCornerThumbnail();
                StatusText.Text = saved != null ? $"VIDEO SAVED: {Path.GetFileName(saved)}" : "Recording stopped";
            }
        }
        catch (Exception ex)
        {
            BtnRecord.Content = "REC 2K MP4";
            _durability.LogCrash("BtnRecord", ex);
            StatusText.Text = $"Rec error: {ex.Message}";
        }
    }

    private void AutoExpCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (ExpSlider == null) return;
        _media.TrySetExposure(AutoExpCheck.IsChecked == true ? null : ExpSlider.Value);
    }

    private void ExpSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (AutoExpCheck?.IsChecked == false) _media.TrySetExposure(e.NewValue);
    }

    private void AutoFocusCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (FocusSlider == null) return;
        _media.TrySetFocus(AutoFocusCheck.IsChecked == true ? null : FocusSlider.Value);
    }

    private void FocusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (AutoFocusCheck?.IsChecked == false) _media.TrySetFocus(e.NewValue);
    }

    private void AutoWbCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (WbSlider == null) return;
        _media.TrySetWhiteBalance(AutoWbCheck.IsChecked == true ? null : WbSlider.Value);
    }

    private void WbSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (AutoWbCheck?.IsChecked == false) _media.TrySetWhiteBalance(e.NewValue);
    }
}
