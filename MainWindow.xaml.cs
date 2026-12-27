using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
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
    private readonly SaraviAutoEvolutionEngine _evolution = new();
    private readonly SaraviDurabilityGuard _durability = new();
    private readonly DispatcherTimer _watchdogTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _reticleTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private Saravi2KVideoWriter? _videoWriter;

    private WriteableBitmap? _bitmap;
    private byte[]? _latestRawFrame;
    private int _latestRawW;
    private int _latestRawH;
    private int _lastLiveOutW;
    private int _lastLiveOutH;
    private volatile bool _processingFrame;
    private long _frameCounter;
    private long _fpsCounter;
    private DateTime _fpsWindowStart = DateTime.UtcNow;
    private int _currentFps;

    private OutputResolutionMode _outputMode = OutputResolutionMode.Qhd2K;
    private FocusPlaneMode _focusPlaneMode = FocusPlaneMode.AutoSubject;
    private TargetFpsMode _fpsMode = TargetFpsMode.Fps30;
    private GridOverlayMode _gridMode = GridOverlayMode.Off;
    private TimerMode _timerMode = TimerMode.Off;
    private VideoSpeedMode _speedMode = VideoSpeedMode.Normal1x;
    private float _focusDistance = 0.35f;
    private float _currentZoom = 1.0f;
    private float _denoiseStrength = 0.65f;
    private float _detailBoost = 0.55f;
    private bool _autoDynamicRange = true;
    private bool _mirrorX;
    private bool _flipY;
    private bool _eisEnabled;
    private bool _zebraEnabled;
    private bool _peakEnabled;
    private bool _histEnabled;
    private bool _hdrEnabled;
    private bool _micEnabled = true;
    private float _bokehStrength;
    private float _focusX = 0.5f;
    private float _focusY = 0.45f;
    private float _tapR = 0.5f, _tapG = 0.5f, _tapB = 0.5f;
    private bool _showTapReticle;
    private float _tone, _color, _warmth;
    private bool _isLogFlat, _isMono;

    public MainWindow()
    {
        InitializeComponent();
        _durability.InstallCrashVault();

        _mirrorX = _durability.Settings.MirrorX;
        _flipY = _durability.Settings.FlipY;
        _fpsMode = _durability.Settings.Prefer60Fps ? TargetFpsMode.Fps30 : TargetFpsMode.Fps30;
        if (Enum.TryParse<FocusPlaneMode>(_durability.Settings.FocusPlaneMode, out var fm)) _focusPlaneMode = fm;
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
            if (StylePreset.All[i].Id == _durability.Settings.StylePresetId) { presetIdx = i; break; }
        StyleCombo.SelectedIndex = presetIdx;

        UpdateToggleVisuals();
        RefreshGalleryCornerThumbnail();

        _reticleTimer.Tick += (_, _) =>
        {
            _reticleTimer.Stop();
            _showTapReticle = false;
            TapBlurStrip.Visibility = Visibility.Collapsed;
            RedrawOverlay();
        };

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
                    await _media.OpenDeviceAsync(_media.ActiveDevice, _fpsMode == TargetFpsMode.Fps60);
                    _media.TrySetPowerlineFrequency(_durability.Settings.Powerline50Hz);
                }
                catch (Exception ex) { _durability.LogCrash("WatchdogRecover", ex); }
            }
        };

        Loaded += async (_, _) =>
        {
            if (_durability.IsStorageLow) StatusText.Text = $"WARNING: Low disk space ({_durability.FreeDiskMb} MB free)";
            await RefreshDevicesAsync();
            _watchdogTimer.Start();
        };

        Closing += async (_, _) =>
        {
            _watchdogTimer.Stop();
            _reticleTimer.Stop();
            _durability.SaveSettings();
            if (_videoWriter != null) { await _videoWriter.StopAsync(); _videoWriter.Dispose(); _videoWriter = null; }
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
            var formats = await _media.OpenDeviceAsync(dev, _fpsMode == TargetFpsMode.Fps60);
            _media.TrySetPowerlineFrequency(_durability.Settings.Powerline50Hz);
            // BacklightComp=true washes out indoor Realtek HP Webcam contrast — SiliconIsp disables it!
            FormatCombo.ItemsSource = formats;
            if (formats.Count > 0) FormatCombo.SelectedIndex = 0;
            StatusText.Text = $"SARAVI v3.2 • {dev.Name} • {(_media.UsingNv12Pipeline ? "NV12" : "BGRA")}";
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
        StatusText.Text = $"SARAVI v3.2 • IN {fmt.Label}";
    }

    private void OutputResCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OutputResCombo.SelectedItem is ResolutionOption opt) _outputMode = opt.Mode;
    }

    private RenderParameters BuildRenderParameters(float shaderZoom, OutputResolutionMode modeOverride)
    {
        int equivMm = Math.Clamp((int)MathF.Round(18.0f * _currentZoom), 18, 200);
        var evo = _evolution.ActiveGenome;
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
            TapColorR: _tapR,
            TapColorG: _tapG,
            TapColorB: _tapB,
            LowLightGain: _lightSensor.LowLightGain,
            FocalLengthMm: equivMm,
            EnableEis: _eisEnabled,
            ZebraEnabled: _zebraEnabled,
            FocusPeaking: _peakEnabled,
            FrameIndex: _frameCounter,
            EvoMtfGain: evo.MtfGain,
            EvoMtfThreshold: evo.MtfThreshold,
            EvoBlackPull: evo.BlackPullFactor,
            EvoWbBlend: evo.WbBlend,
            EvoDenoiseBias: evo.DenoiseBias,
            IsBridgeFastPath: _bridge.IsConnected && modeOverride != OutputResolutionMode.Qhd2K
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
            _latestRawW = width; _latestRawH = height;

            _frameCounter++;
            if ((_frameCounter & 7) == 1) _lightSensor.SampleFrameLuminance(bgra, width, height);
            if ((_frameCounter & 31) == 1) _durability.EstimateLensSharpness(bgra, width, height);

            double hwMax = Math.Max(1.0, _media.MaxHardwareZoom);
            float shaderZoom = (float)Math.Max(1.0, _currentZoom / Math.Min(_currentZoom, hwMax));

            ProcessedFrame pf = _processor.ProcessLiveFast(bgra, width, height, BuildRenderParameters(shaderZoom, _bridge.IsConnected ? OutputResolutionMode.Native : _outputMode));
            int outW = pf.Width; int outH = pf.Height;
            _lastLiveOutW = outW; _lastLiveOutH = outH;

            // Submit top-down live processed frame directly to real-time NV12 wall-clock video writer!
            _videoWriter?.SubmitBgraFrame(pf.Pixels, outW, outH);

            _fpsCounter++;
            double elapsed = (DateTime.UtcNow - _fpsWindowStart).TotalSeconds;
            if (elapsed >= 1.0)
            {
                _currentFps = (int)Math.Round(_fpsCounter / elapsed);
                _fpsCounter = 0;
                _fpsWindowStart = DateTime.UtcNow;
            }
            sw.Stop();
            double frameMs = sw.Elapsed.TotalMilliseconds;
            _durability.RecordFrameDurationMs(frameMs);

            // Closed-loop 5-axis Auto-Evolution co-optimizing software DSP + hardware UVC silicon ISP
            if (!_bridge.IsConnected && (_frameCounter % 60 == 0))
            {
                _evolution.ObserveAndEvolve(pf.Pixels, outW, outH, _lightSensor.LowLightGain, frameMs);
                _evolution.ApplyToHardwareIsp(_media.SiliconIsp, _lightSensor.LowLightGain);
            }

            byte[] pixels = pf.Pixels;
            int[] histSnap = _histEnabled && (_frameCounter % 5 == 0) ? (int[])_processor.LastHistogram64.Clone() : Array.Empty<int>();
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (_bitmap == null || _bitmap.PixelWidth != outW || _bitmap.PixelHeight != outH)
                {
                    _bitmap = new WriteableBitmap(outW, outH, 96, 96, PixelFormats.Bgr32, null);
                    PreviewImage.Source = _bitmap;
                }
                if (_bitmap.BackBufferStride == outW * 4)
                {
                    _bitmap.Lock();
                    try
                    {
                        Marshal.Copy(pixels, 0, _bitmap.BackBuffer, outW * outH * 4);
                        _bitmap.AddDirtyRect(new Int32Rect(0, 0, outW, outH));
                    }
                    finally { _bitmap.Unlock(); }
                }
                else
                {
                    _bitmap.WritePixels(new Int32Rect(0, 0, outW, outH), pixels, outW * 4, 0);
                }

                if (histSnap.Length == 64) RenderHistogram(histSnap);

                string recTag = _videoWriter != null || _media.IsRecording ? $" • REC {(int)_fpsMode}fps" : "";
                string bridgeTag = _bridge.IsConnected ? $" • BR {_bridge.BridgeFps}fps (drop {_bridge.DroppedFrames})" : "";
                int equivMm = Math.Clamp((int)MathF.Round(18.0f * _currentZoom), 18, 200);
                StatusText.Text = $"SARAVI v3.2 • {equivMm}mm • {outW}×{outH} • {_currentFps}fps • {(_media.UsingNv12Pipeline ? "NV12" : "BGRA")}{bridgeTag}{recTag}";
            });
        }
        catch (Exception ex) { _durability.LogCrash("HandleIncomingFrame", ex); }
        finally { _processingFrame = false; }
    }

    private void RenderHistogram(int[] bins)
    {
        HistogramCanvas.Children.Clear();
        int maxVal = 1;
        for (int i = 0; i < bins.Length; i++) if (bins[i] > maxVal) maxVal = bins[i];
        double w = HistogramCanvas.Width; double h = HistogramCanvas.Height;
        double bw = w / bins.Length;
        for (int i = 0; i < bins.Length; i++)
        {
            double bh = Math.Max(1.0, (bins[i] / (double)maxVal) * h);
            var rect = new Rectangle
            {
                Width = Math.Max(1.0, bw - 0.5),
                Height = bh,
                Fill = (i >= 62 && bins[i] > maxVal * 0.15) ? Brushes.OrangeRed : new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x0A))
            };
            Canvas.SetLeft(rect, i * bw);
            Canvas.SetTop(rect, h - bh);
            HistogramCanvas.Children.Add(rect);
        }
    }

    private void RedrawOverlay()
    {
        OverlayCanvas.Children.Clear();
        double w = OverlayCanvas.ActualWidth;
        double h = OverlayCanvas.ActualHeight;
        if (w <= 0 || h <= 0) return;

        var gridBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
        void Line(double x1, double y1, double x2, double y2, Brush b, double th = 1.2)
        {
            OverlayCanvas.Children.Add(new System.Windows.Shapes.Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = b, StrokeThickness = th });
        }

        if (_gridMode == GridOverlayMode.Thirds)
        {
            Line(w / 3, 0, w / 3, h, gridBrush); Line(w * 2 / 3, 0, w * 2 / 3, h, gridBrush);
            Line(0, h / 3, w, h / 3, gridBrush); Line(0, h * 2 / 3, w, h * 2 / 3, gridBrush);
        }
        else if (_gridMode == GridOverlayMode.Golden)
        {
            Line(w * 0.382, 0, w * 0.382, h, gridBrush); Line(w * 0.618, 0, w * 0.618, h, gridBrush);
            Line(0, h * 0.382, w, h * 0.382, gridBrush); Line(0, h * 0.618, w, h * 0.618, gridBrush);
        }
        else if (_gridMode == GridOverlayMode.Crosshair)
        {
            Line(w * 0.5, h * 0.42, w * 0.5, h * 0.58, gridBrush, 1.8);
            Line(w * 0.42, h * 0.5, w * 0.58, h * 0.5, gridBrush, 1.8);
        }

        if (_showTapReticle)
        {
            double rx = _focusX * w; double ry = _focusY * h;
            double half = 34; double arm = 12;
            var ab = new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x0A));
            Line(rx - half, ry - half, rx - half + arm, ry - half, ab, 2.4);
            Line(rx - half, ry - half, rx - half, ry - half + arm, ab, 2.4);
            Line(rx + half, ry - half, rx + half - arm, ry - half, ab, 2.4);
            Line(rx + half, ry - half, rx + half, ry - half + arm, ab, 2.4);
            Line(rx - half, ry + half, rx - half + arm, ry + half, ab, 2.4);
            Line(rx - half, ry + half, rx - half, ry + half - arm, ab, 2.4);
            Line(rx + half, ry + half, rx + half - arm, ry + half, ab, 2.4);
            Line(rx + half, ry + half, rx + half, ry + half - arm, ab, 2.4);
        }
    }

    private void PreviewImage_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawOverlay();

    private void UpdateToggleVisuals()
    {
        var amber = new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x0A));
        var teal = new SolidColorBrush(Color.FromRgb(0x1B, 0xC4, 0xB9));
        var red = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30));
        if (BtnMirror != null) BtnMirror.Foreground = _mirrorX ? amber : Brushes.White;
        if (BtnFlipV != null) BtnFlipV.Foreground = _flipY ? amber : Brushes.White;
        if (BtnFpsMode != null) { BtnFpsMode.Content = $"{(int)_fpsMode} FPS"; BtnFpsMode.Foreground = _fpsMode == TargetFpsMode.Fps60 ? teal : amber; }
        if (BtnHist != null) BtnHist.Foreground = _histEnabled ? amber : Brushes.White;
        if (BtnZebra != null) BtnZebra.Foreground = _zebraEnabled ? red : Brushes.White;
        if (BtnPeak != null) BtnPeak.Foreground = _peakEnabled ? teal : Brushes.White;
        if (BtnEis != null) BtnEis.Foreground = _eisEnabled ? amber : Brushes.White;
        if (BtnHdr != null) BtnHdr.Foreground = _hdrEnabled ? amber : Brushes.White;
        if (BtnMic != null) { BtnMic.Content = _micEnabled ? "MIC:ON" : "MIC:OFF"; BtnMic.Foreground = _micEnabled ? teal : Brushes.White; }
        if (BtnGrid != null) { BtnGrid.Content = $"GRID:{_gridMode.ToString().ToUpperInvariant()}"; BtnGrid.Foreground = _gridMode != GridOverlayMode.Off ? amber : Brushes.White; }
        if (BtnTimer != null) { BtnTimer.Content = _timerMode == TimerMode.Off ? "T:OFF" : $"{(int)_timerMode}s"; BtnTimer.Foreground = _timerMode != TimerMode.Off ? amber : Brushes.White; }
        if (BtnSpeed != null) { BtnSpeed.Content = _speedMode == VideoSpeedMode.Normal1x ? "1x" : $"TL:{(int)_speedMode}x"; BtnSpeed.Foreground = _speedMode != VideoSpeedMode.Normal1x ? amber : Brushes.White; }
        if (BtnFocusPlane != null)
        {
            BtnFocusPlane.Content = _focusPlaneMode switch { FocusPlaneMode.NearBgBlur => "FOCUS: NEAR", FocusPlaneMode.FarFgBlur => "FOCUS: FAR", _ => "FOCUS: AF" };
        }
        if (BtnAntiFlicker != null) BtnAntiFlicker.Content = _durability.Settings.Powerline50Hz ? "50Hz" : "60Hz";
        if (FocusDistLabel != null)
            FocusDistLabel.Text = _focusDistance >= 0.94f ? "FOCUS DIST: ∞" : $"FOCUS DIST: {0.25f + _focusDistance * _focusDistance * 9.75f:0.2}m";
        if (HistogramBox != null) HistogramBox.Visibility = _histEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshGalleryCornerThumbnail()
    {
        try
        {
            var latest = GalleryWindow.LoadAllSaraviMedia().FirstOrDefault();
            if (latest == null)
            {
                GalleryThumb.Source = null; GalleryEmptyBadge.Text = "GALLERY"; GalleryEmptyBadge.Visibility = Visibility.Visible; GalleryVideoBadge.Visibility = Visibility.Collapsed; return;
            }
            GalleryEmptyBadge.Visibility = Visibility.Collapsed;
            GalleryVideoBadge.Visibility = latest.IsVideo ? Visibility.Visible : Visibility.Collapsed;
            if (!latest.IsVideo)
            {
                var bi = new BitmapImage(); bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.DecodePixelWidth = 128; bi.UriSource = new Uri(latest.FilePath); bi.EndInit();
                GalleryThumb.Source = bi;
            }
            else { GalleryThumb.Source = null; GalleryEmptyBadge.Text = "MP4"; GalleryEmptyBadge.Visibility = Visibility.Visible; }
        }
        catch { }
    }

    private void BtnGallery_Click(object sender, RoutedEventArgs e)
    {
        new GalleryWindow { Owner = this }.ShowDialog();
        RefreshGalleryCornerThumbnail();
    }
    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();
    private void BtnProbe_Click(object sender, RoutedEventArgs e)
    {
        string report = _media.BuildProbeReport() +
                        "\n--- Auto-Evolution Optical Engine ---\n" + _evolution.StatusSummary() +
                        "\n--- Autonomous Light Sensor ---\n" + _lightSensor.StatusSummary() +
                        "\n--- Durability Guard ---\n" + _durability.BuildHealthReport();
        MessageBox.Show(report, "Saravi Windows v3.2 Silicon ISP & Evolution Probe", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnHist_Click(object sender, RoutedEventArgs e) { _histEnabled = !_histEnabled; UpdateToggleVisuals(); }
    private void BtnZebra_Click(object sender, RoutedEventArgs e) { _zebraEnabled = !_zebraEnabled; UpdateToggleVisuals(); }
    private void BtnPeak_Click(object sender, RoutedEventArgs e) { _peakEnabled = !_peakEnabled; UpdateToggleVisuals(); }
    private void BtnEis_Click(object sender, RoutedEventArgs e) { _eisEnabled = !_eisEnabled; UpdateToggleVisuals(); }
    private void BtnHdr_Click(object sender, RoutedEventArgs e) { _hdrEnabled = !_hdrEnabled; UpdateToggleVisuals(); }
    private void BtnMic_Click(object sender, RoutedEventArgs e) { _micEnabled = !_micEnabled; UpdateToggleVisuals(); }
    private void BtnGrid_Click(object sender, RoutedEventArgs e) { _gridMode = (GridOverlayMode)(((int)_gridMode + 1) % 4); UpdateToggleVisuals(); RedrawOverlay(); }
    private void BtnTimer_Click(object sender, RoutedEventArgs e) { _timerMode = _timerMode switch { TimerMode.Off => TimerMode.Sec3, TimerMode.Sec3 => TimerMode.Sec5, TimerMode.Sec5 => TimerMode.Sec10, _ => TimerMode.Off }; UpdateToggleVisuals(); }
    private void BtnSpeed_Click(object sender, RoutedEventArgs e) { if (_videoWriter != null) return; _speedMode = _speedMode switch { VideoSpeedMode.Normal1x => VideoSpeedMode.TimeLapse2x, VideoSpeedMode.TimeLapse2x => VideoSpeedMode.TimeLapse5x, _ => VideoSpeedMode.Normal1x }; UpdateToggleVisuals(); }
    private void BtnAntiFlicker_Click(object sender, RoutedEventArgs e) { _durability.Settings.Powerline50Hz = !_durability.Settings.Powerline50Hz; _durability.SaveSettings(); _media.TrySetPowerlineFrequency(_durability.Settings.Powerline50Hz); UpdateToggleVisuals(); }

    private void BtnTapSharp_Click(object sender, RoutedEventArgs e) { _focusPlaneMode = FocusPlaneMode.AutoSubject; BokehSlider.Value = 0; UpdateToggleVisuals(); }
    private void BtnTapBlurBg_Click(object sender, RoutedEventArgs e) { _focusPlaneMode = FocusPlaneMode.NearBgBlur; BokehSlider.Value = 0.72; UpdateToggleVisuals(); }
    private void BtnTapBlurFg_Click(object sender, RoutedEventArgs e) { _focusPlaneMode = FocusPlaneMode.FarFgBlur; BokehSlider.Value = 0.72; UpdateToggleVisuals(); }

    private async void BtnBridge_Click(object sender, RoutedEventArgs e)
    {
        if (_bridge.IsConnected) { _bridge.Stop(); BtnBridge.Content = "CONNECT PHONE STREAM"; await RefreshDevicesAsync(); }
        else { await _media.CloseAsync(); BtnBridge.Content = "DISCONNECT BRIDGE"; _ = _bridge.StartAsync(BridgeUrlBox.Text.Trim()); }
    }

    private void ZoomPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && double.TryParse(b.Tag?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double z)) ZoomSlider.Value = z;
    }

    private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _currentZoom = (float)e.NewValue;
        _media.TrySetHardwareZoom(_currentZoom);
        if (ZoomLabel != null) ZoomLabel.Text = $"FOCAL LENGTH: {Math.Clamp((int)MathF.Round(18.0f * _currentZoom), 18, 200)}mm ({_currentZoom:0.0}x)";
    }

    private void DenoiseSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _denoiseStrength = (float)(e.NewValue / 100.0);
        _durability.Settings.DenoisePercent = e.NewValue;
        if (DenoiseLabel != null) DenoiseLabel.Text = $"YCrCb CHROMA + BILATERAL: {(int)Math.Round(e.NewValue)}%";
    }

    private void DetailSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _detailBoost = (float)(e.NewValue / 100.0);
        _durability.Settings.DetailPercent = e.NewValue;
        if (DetailLabel != null) DetailLabel.Text = $"OPTICAL MTF CLARITY: {(int)Math.Round(e.NewValue)}%";
    }

    private void AutoLiftCheck_Changed(object sender, RoutedEventArgs e) { if (AutoLiftCheck != null) _autoDynamicRange = AutoLiftCheck.IsChecked == true; }

    private void BtnFocusPlane_Click(object sender, RoutedEventArgs e)
    {
        _focusPlaneMode = _focusPlaneMode switch { FocusPlaneMode.AutoSubject => FocusPlaneMode.NearBgBlur, FocusPlaneMode.NearBgBlur => FocusPlaneMode.FarFgBlur, _ => FocusPlaneMode.AutoSubject };
        if (_focusPlaneMode != FocusPlaneMode.AutoSubject && _bokehStrength < 0.35f) BokehSlider.Value = 0.70;
        _durability.Settings.FocusPlaneMode = _focusPlaneMode.ToString();
        _durability.SaveSettings();
        UpdateToggleVisuals();
    }

    private void FocusDistSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { _focusDistance = (float)(e.NewValue / 100.0); UpdateToggleVisuals(); }
    private void BokehSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _bokehStrength = (float)e.NewValue;
        if (BokehLabel != null) BokehLabel.Text = _bokehStrength <= 0.02f ? "APERTURE / BOKEH: OFF" : $"APERTURE / BOKEH: f/{16.0 - _bokehStrength * 14.8:0.0}";
    }

    private void StyleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StyleCombo.SelectedItem is not StylePreset preset) return;
        _tone = preset.Tone; _color = preset.Color; _warmth = preset.Warmth; _isLogFlat = preset.IsLogFlat; _isMono = preset.IsMono;
        _durability.Settings.StylePresetId = preset.Id;
        if (ToneSlider != null) ToneSlider.Value = _tone;
        if (ColorSlider != null) ColorSlider.Value = _color;
        if (WarmthSlider != null) WarmthSlider.Value = _warmth;
    }

    private void StyleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ToneSlider == null || ColorSlider == null || WarmthSlider == null) return;
        _tone = (float)ToneSlider.Value; _color = (float)ColorSlider.Value; _warmth = (float)WarmthSlider.Value;
        if (ToneLabel != null) ToneLabel.Text = $"TONE: {_tone:+0.00;-0.00;0.00}";
        if (ColorLabel != null) ColorLabel.Text = $"COLOR: {_color:+0.00;-0.00;0.00}";
        if (WarmthLabel != null) WarmthLabel.Text = $"WARMTH: {_warmth:+0.00;-0.00;0.00}";
    }

    private void BtnMirror_Click(object sender, RoutedEventArgs e) { _mirrorX = !_mirrorX; _durability.Settings.MirrorX = _mirrorX; _durability.SaveSettings(); UpdateToggleVisuals(); }
    private void BtnFlipV_Click(object sender, RoutedEventArgs e) { _flipY = !_flipY; _durability.Settings.FlipY = _flipY; _durability.SaveSettings(); UpdateToggleVisuals(); }
    private void BtnFpsMode_Click(object sender, RoutedEventArgs e)
    {
        if (_videoWriter != null || _media.IsRecording) return;
        _fpsMode = _fpsMode switch { TargetFpsMode.Fps24 => TargetFpsMode.Fps30, TargetFpsMode.Fps30 => TargetFpsMode.Fps60, _ => TargetFpsMode.Fps24 };
        _durability.Settings.Prefer60Fps = (_fpsMode == TargetFpsMode.Fps60);
        _durability.SaveSettings();
        UpdateToggleVisuals();
    }

    private void PreviewImage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var pt = e.GetPosition(PreviewImage);
        if (PreviewImage.ActualWidth <= 0 || PreviewImage.ActualHeight <= 0) return;
        _focusX = (float)Math.Clamp(pt.X / PreviewImage.ActualWidth, 0.04, 0.96);
        _focusY = (float)Math.Clamp(pt.Y / PreviewImage.ActualHeight, 0.04, 0.96);

        // Sample clicked pixel RGB for non-face object bokeh isolation
        if (_latestRawFrame != null && _latestRawW > 0 && _latestRawH > 0)
        {
            int sx = Math.Clamp((int)((_mirrorX ? 1f - _focusX : _focusX) * (_latestRawW - 1)), 0, _latestRawW - 1);
            int sy = Math.Clamp((int)((_flipY ? 1f - _focusY : _focusY) * (_latestRawH - 1)), 0, _latestRawH - 1);
            int idx = (sy * _latestRawW + sx) * 4;
            if (idx + 2 < _latestRawFrame.Length)
            {
                _tapB = _latestRawFrame[idx] / 255f;
                _tapG = _latestRawFrame[idx + 1] / 255f;
                _tapR = _latestRawFrame[idx + 2] / 255f;
            }
        }

        _showTapReticle = true;
        TapBlurStrip.Visibility = Visibility.Visible;
        RedrawOverlay();
        _reticleTimer.Stop();
        _reticleTimer.Start();
    }

    private async void BtnSnap_Click(object sender, RoutedEventArgs e)
    {
        if (_timerMode != TimerMode.Off)
        {
            TimerCountdownText.Visibility = Visibility.Visible;
            for (int t = (int)_timerMode; t > 0; t--)
            {
                TimerCountdownText.Text = t.ToString();
                if (ShutterSoundCheck.IsChecked == true) System.Media.SystemSounds.Beep.Play();
                await Task.Delay(1000);
            }
            TimerCountdownText.Visibility = Visibility.Collapsed;
        }
        await CaptureMasterStillAsync(_hdrEnabled ? 3 : 1);
    }

    private async void BtnRawDng_Click(object sender, RoutedEventArgs e)
    {
        if (_latestRawFrame == null || _latestRawW <= 0 || _latestRawH <= 0)
        {
            StatusText.Text = "No frame ready yet";
            return;
        }
        try
        {
            if (ShutterSoundCheck.IsChecked == true) SaraviSoundEffects.PlayShutterClick();
            ShutterFlash.Visibility = Visibility.Visible;

            var frames = new List<byte[]>();
            for (int i = 0; i < 3; i++)
            {
                byte[] copy = new byte[_latestRawFrame.Length];
                Buffer.BlockCopy(_latestRawFrame, 0, copy, 0, copy.Length);
                frames.Add(copy);
                if (i < 2) await Task.Delay(60);
            }
            int rw = _latestRawW, rh = _latestRawH;
            bool mx = _mirrorX, fy = _flipY;
            float shaderZoom = (float)Math.Max(1.0, _currentZoom / Math.Min(_currentZoom, Math.Max(1.0, _media.MaxHardwareZoom)));
            string model = _media.ActiveDevice?.Name ?? "HP Webcam";
            var snapParams = BuildRenderParameters(shaderZoom, _outputMode == OutputResolutionMode.Native ? OutputResolutionMode.Qhd2K : _outputMode);

            string dngPath = await Task.Run(() =>
            {
                string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Saravi");
                Directory.CreateDirectory(dir);
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
                string outDng = System.IO.Path.Combine(dir, $"SARAVI_WIN_RAW16_{stamp}.dng");
                byte[] dngBytes = SaraviDngWriter.EncodeLinearDng16MultiFrame(frames, rw, rh, mx, fy, shaderZoom, model);
                SaraviDurabilityGuard.WriteBytesAtomic(outDng, dngBytes);

                // Companion 2K preview PNG so Gallery corner thumbnail refreshes immediately
                ProcessedFrame preview = _processor.FuseHdrMaster(frames, rw, rh, snapParams);
                string outPng = System.IO.Path.Combine(dir, $"SARAVI_WIN_RAW16_{stamp}_PREVIEW.png");
                SaraviDurabilityGuard.WriteBytesAtomic(outPng, SaraviFrameProcessor.EncodePngTopDown(preview.Pixels, preview.Width, preview.Height));
                return outDng;
            });

            await Task.Delay(80);
            ShutterFlash.Visibility = Visibility.Collapsed;
            RefreshGalleryCornerThumbnail();
            StatusText.Text = $"RAW DNG 16-BIT SAVED: {System.IO.Path.GetFileName(dngPath)}";
        }
        catch (Exception ex)
        {
            ShutterFlash.Visibility = Visibility.Collapsed;
            _durability.LogCrash("BtnRawDng", ex);
            StatusText.Text = $"DNG error: {ex.Message}";
        }
    }

    private async void BtnBurst_Click(object sender, RoutedEventArgs e)
    {
        for (int i = 0; i < 5; i++)
        {
            await CaptureMasterStillAsync(1);
            await Task.Delay(160);
        }
        StatusText.Text = "BURST x5 SAVED TO PICTURES\\SARAVI";
    }

    private async Task CaptureMasterStillAsync(int hdrFrames)
    {
        if (_latestRawFrame == null || _latestRawW <= 0 || _latestRawH <= 0) { StatusText.Text = "No frame ready yet"; return; }
        try
        {
            if (ShutterSoundCheck.IsChecked == true) SaraviSoundEffects.PlayShutterClick();
            ShutterFlash.Visibility = Visibility.Visible;

            var frames = new List<byte[]>();
            for (int i = 0; i < hdrFrames; i++)
            {
                byte[] copy = new byte[_latestRawFrame.Length];
                Buffer.BlockCopy(_latestRawFrame, 0, copy, 0, copy.Length);
                frames.Add(copy);
                if (i + 1 < hdrFrames) await Task.Delay(120);
            }
            int rw = _latestRawW, rh = _latestRawH;
            float shaderZoom = (float)Math.Max(1.0, _currentZoom / Math.Min(_currentZoom, Math.Max(1.0, _media.MaxHardwareZoom)));
            var snapParams = BuildRenderParameters(shaderZoom, _outputMode == OutputResolutionMode.Native ? OutputResolutionMode.Qhd2K : _outputMode);

            string savedPath = await Task.Run(() =>
            {
                ProcessedFrame master = hdrFrames > 1
                    ? _processor.FuseHdrMaster(frames, rw, rh, snapParams)
                    : _processor.Render2KMaster(frames[0], rw, rh, snapParams);
                string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Saravi");
                Directory.CreateDirectory(dir);
                string tag = hdrFrames > 1 ? "HDR_" : "";
                string path = System.IO.Path.Combine(dir, $"SARAVI_WIN_{tag}{master.Width}x{master.Height}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
                byte[] png = SaraviFrameProcessor.EncodePngTopDown(master.Pixels, master.Width, master.Height);
                SaraviDurabilityGuard.WriteBytesAtomic(path, png);
                return path;
            });

            await Task.Delay(80);
            ShutterFlash.Visibility = Visibility.Collapsed;
            RefreshGalleryCornerThumbnail();
            StatusText.Text = $"MASTER 2K SAVED: {System.IO.Path.GetFileName(savedPath)}";
        }
        catch (Exception ex)
        {
            ShutterFlash.Visibility = Visibility.Collapsed;
            _durability.LogCrash("CaptureMaster", ex);
            StatusText.Text = $"Save error: {ex.Message}";
        }
    }

    private async void BtnRecord_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_videoWriter == null && !_media.IsRecording)
            {
                if (_lastLiveOutW >= 320 && _lastLiveOutH >= 240)
                {
                    try
                    {
                        int outW = _outputMode == OutputResolutionMode.Qhd2K ? 2560 : 1920;
                        int outH = (int)Math.Round(outW * (_lastLiveOutH / (double)Math.Max(1, _lastLiveOutW)));
                        if ((outH & 1) != 0) outH++;
                        uint reqFps = (uint)_fpsMode;
                        var writer = new Saravi2KVideoWriter(
                            inWidth: _lastLiveOutW,
                            inHeight: _lastLiveOutH,
                            outWidth: outW,
                            outHeight: outH,
                            fps: reqFps,
                            bitrate: 40_000_000u,
                            timeLapseFactor: (int)_speedMode,
                            recordAudio: _micEnabled);
                        string outPath = await writer.StartAsync();
                        _videoWriter = writer;
                        BtnRecord.Content = "STOP REC";
                        StatusText.Text = $"REC 2K {reqFps}FPS (TOP-DOWN NV12): {System.IO.Path.GetFileName(outPath)}";
                        return;
                    }
                    catch (Exception ex)
                    {
                        _durability.LogCrash("StartNv12Writer", ex);
                        _videoWriter?.Dispose();
                        _videoWriter = null;
                    }
                }
                string? fallbackPath = await _media.StartDirectRecordingAsync(_outputMode);
                if (fallbackPath != null) { BtnRecord.Content = "STOP REC"; StatusText.Text = $"REC DIRECT: {System.IO.Path.GetFileName(fallbackPath)}"; }
            }
            else if (_videoWriter != null)
            {
                var w = _videoWriter;
                _videoWriter = null;
                string? saved = await w.StopAsync();
                w.Dispose();
                BtnRecord.Content = "REC 2K MP4";
                RefreshGalleryCornerThumbnail();
                StatusText.Text = saved != null ? $"VIDEO SAVED: {System.IO.Path.GetFileName(saved)}" : "Recording stopped (empty)";
            }
            else
            {
                string? saved = await _media.StopDirectRecordingAsync();
                BtnRecord.Content = "REC 2K MP4";
                RefreshGalleryCornerThumbnail();
                StatusText.Text = saved != null ? $"VIDEO SAVED: {System.IO.Path.GetFileName(saved)}" : "Recording stopped";
            }
        }
        catch (Exception ex)
        {
            BtnRecord.Content = "REC 2K MP4";
            _durability.LogCrash("BtnRecord", ex);
            StatusText.Text = $"Rec error: {ex.Message}";
        }
    }

    private void AutoExpCheck_Changed(object sender, RoutedEventArgs e) { if (ExpSlider != null) _media.TrySetExposure(AutoExpCheck.IsChecked == true ? null : ExpSlider.Value); }
    private void ExpSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (AutoExpCheck?.IsChecked == false) _media.TrySetExposure(e.NewValue); }
    private void AutoFocusCheck_Changed(object sender, RoutedEventArgs e) { if (FocusSlider != null) _media.TrySetFocus(AutoFocusCheck.IsChecked == true ? null : FocusSlider.Value); }
    private void FocusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (AutoFocusCheck?.IsChecked == false) _media.TrySetFocus(e.NewValue); }
    private void AutoWbCheck_Changed(object sender, RoutedEventArgs e) { if (WbSlider != null) _media.TrySetWhiteBalance(AutoWbCheck.IsChecked == true ? null : WbSlider.Value); }
    private void WbSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (AutoWbCheck?.IsChecked == false) _media.TrySetWhiteBalance(e.NewValue); }
}
