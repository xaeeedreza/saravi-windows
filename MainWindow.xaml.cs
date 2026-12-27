using System;
using System.IO;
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
    private Saravi2KVideoWriter? _videoWriter;

    private WriteableBitmap? _bitmap;
    private byte[]? _lastProcessedFrame;
    private int _lastWidth;
    private int _lastHeight;
    private bool _processingFrame;
    private long _fpsCounter;
    private DateTime _fpsWindowStart = DateTime.UtcNow;
    private int _currentFps;

    private OutputResolutionMode _outputMode = OutputResolutionMode.Qhd2K;
    private float _currentZoom = 1.0f;
    private float _denoiseStrength = 0.75f;
    private float _detailBoost = 0.45f;
    private bool _autoDynamicRange = true;
    private bool _mirrorX;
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

        OutputResCombo.ItemsSource = ResolutionOption.All;
        OutputResCombo.SelectedIndex = 0;

        StyleCombo.ItemsSource = StylePreset.All;
        StyleCombo.DisplayMemberPath = nameof(StylePreset.Label);
        StyleCombo.SelectedIndex = 0;

        _media.OnFrameReady += HandleIncomingFrame;
        _media.OnError += msg => Dispatcher.Invoke(() => StatusText.Text = $"ERR: {msg}");

        _bridge.OnFrameReady += HandleIncomingFrame;
        _bridge.OnStatusChanged += s => Dispatcher.Invoke(() => StatusText.Text = s);

        Loaded += async (_, _) => await RefreshDevicesAsync();
        Closing += async (_, _) =>
        {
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
            var formats = await _media.OpenDeviceAsync(dev);
            FormatCombo.ItemsSource = formats;
            if (formats.Count > 0) FormatCombo.SelectedIndex = 0;
            StatusText.Text = $"SARAVI 2K • {dev.Name} • {formats.Count} formats";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Open error: {ex.Message}";
        }
    }

    private async void FormatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FormatCombo.SelectedItem is not CameraFormatOption fmt) return;
        if (_media.ActiveFormat?.Label == fmt.Label) return;
        await _media.ApplyFormatAsync(fmt);
        StatusText.Text = $"SARAVI 2K • IN {fmt.Label}";
    }

    private void OutputResCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OutputResCombo.SelectedItem is ResolutionOption opt)
        {
            _outputMode = opt.Mode;
        }
    }

    private void HandleIncomingFrame(byte[] bgra, int width, int height)
    {
        if (_processingFrame) return;
        _processingFrame = true;
        try
        {
            double hwMax = Math.Max(1.0, _media.MaxHardwareZoom);
            double hwZoom = Math.Min(_currentZoom, hwMax);
            float shaderZoom = (float)Math.Max(1.0, _currentZoom / hwZoom);

            var rp = new RenderParameters(
                OutputMode: _outputMode,
                ShaderZoom: shaderZoom,
                DenoiseStrength: _denoiseStrength,
                DetailBoost: _detailBoost,
                AutoDynamicRange: _autoDynamicRange,
                MirrorX: _mirrorX,
                StyleTone: _tone,
                StyleColor: _color,
                StyleWarmth: _warmth,
                IsLogFlat: _isLogFlat,
                IsMono: _isMono,
                BokehStrength: _bokehStrength,
                FocusX: _focusX,
                FocusY: _focusY
            );

            ProcessedFrame pf = _processor.ProcessBgra32(bgra, width, height, rp);
            int outW = pf.Width;
            int outH = pf.Height;
            int len = outW * outH * 4;
            if (_lastProcessedFrame == null || _lastProcessedFrame.Length != len)
            {
                _lastProcessedFrame = new byte[len];
            }
            Buffer.BlockCopy(pf.Pixels, 0, _lastProcessedFrame, 0, len);
            _lastWidth = outW;
            _lastHeight = outH;

            _videoWriter?.SubmitFrame(_lastProcessedFrame, outW, outH);

            _fpsCounter++;
            double elapsed = (DateTime.UtcNow - _fpsWindowStart).TotalSeconds;
            if (elapsed >= 1.0)
            {
                _currentFps = (int)Math.Round(_fpsCounter / elapsed);
                _fpsCounter = 0;
                _fpsWindowStart = DateTime.UtcNow;
            }

            byte[] uiBuf = _lastProcessedFrame;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (_bitmap == null || _bitmap.PixelWidth != outW || _bitmap.PixelHeight != outH)
                {
                    _bitmap = new WriteableBitmap(outW, outH, 96, 96, PixelFormats.Bgr32, null);
                    PreviewImage.Source = _bitmap;
                }
                _bitmap.WritePixels(new Int32Rect(0, 0, outW, outH), uiBuf, outW * 4, 0);
                string recTag = _videoWriter != null || _media.IsRecording ? " • REC" : "";
                StatusText.Text = $"SARAVI • {outW}×{outH} • NR {(int)Math.Round(_denoiseStrength * 100)}% • {_currentFps}fps{recTag}";
            });
        }
        finally
        {
            _processingFrame = false;
        }
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();

    private void BtnProbe_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(_media.BuildProbeReport(), "Saravi Windows 2K Hardware Probe", MessageBoxButton.OK, MessageBoxImage.Information);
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
        if (sender is Button b && double.TryParse(b.Tag?.ToString(), out double z))
        {
            ZoomSlider.Value = z;
        }
    }

    private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _currentZoom = (float)e.NewValue;
        _media.TrySetHardwareZoom(_currentZoom);
        if (ZoomLabel != null) ZoomLabel.Text = $"HYBRID ZOOM: {_currentZoom:0.0}x";
    }

    private void DenoiseSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _denoiseStrength = (float)(e.NewValue / 100.0);
        if (DenoiseLabel != null) DenoiseLabel.Text = $"NOISE REDUCTION: {(int)Math.Round(e.NewValue)}%";
    }

    private void DetailSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _detailBoost = (float)(e.NewValue / 100.0);
        if (DetailLabel != null) DetailLabel.Text = $"2K DETAIL / CLARITY: {(int)Math.Round(e.NewValue)}%";
    }

    private void AutoLiftCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (AutoLiftCheck == null) return;
        _autoDynamicRange = AutoLiftCheck.IsChecked == true;
    }

    private void BokehSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _bokehStrength = (float)e.NewValue;
        if (BokehLabel != null)
        {
            double fStop = 16.0 - _bokehStrength * (16.0 - 1.4);
            BokehLabel.Text = _bokehStrength <= 0.02f ? "CINEMATIC BLUR: OFF" : $"CINEMATIC BLUR: f/{fStop:0.0}";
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
        BtnMirror.Foreground = new SolidColorBrush(_mirrorX ? Color.FromRgb(0xFF, 0xD6, 0x0A) : Colors.White);
    }

    private void PreviewImage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var pt = e.GetPosition(PreviewImage);
        if (PreviewImage.ActualWidth > 0 && PreviewImage.ActualHeight > 0)
        {
            _focusX = (float)Math.Clamp(pt.X / PreviewImage.ActualWidth, 0.05, 0.95);
            _focusY = (float)Math.Clamp(pt.Y / PreviewImage.ActualHeight, 0.05, 0.95);
        }
    }

    private async void BtnSnap_Click(object sender, RoutedEventArgs e)
    {
        if (_lastProcessedFrame == null || _lastWidth <= 0 || _lastHeight <= 0)
        {
            StatusText.Text = "No frame ready yet";
            return;
        }
        try
        {
            if (ShutterSoundCheck.IsChecked == true) SaraviSoundEffects.PlayShutterClick();
            ShutterFlash.Visibility = Visibility.Visible;

            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Saravi");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"SARAVI_WIN_{_lastWidth}x{_lastHeight}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            var src = BitmapSource.Create(_lastWidth, _lastHeight, 96, 96, PixelFormats.Bgr32, null, _lastProcessedFrame, _lastWidth * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(src));
            using var fs = File.Create(path);
            encoder.Save(fs);

            await Task.Delay(90);
            ShutterFlash.Visibility = Visibility.Collapsed;
            StatusText.Text = $"SAVED {_lastWidth}×{_lastHeight}: {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            ShutterFlash.Visibility = Visibility.Collapsed;
            StatusText.Text = $"Save error: {ex.Message}";
        }
    }

    private async void BtnRecord_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_videoWriter == null && !_media.IsRecording)
            {
                if (_lastWidth >= 320 && _lastHeight >= 240)
                {
                    try
                    {
                        var writer = new Saravi2KVideoWriter(_lastWidth, _lastHeight, fps: 24, bitrate: 32_000_000u);
                        string outPath = await writer.StartAsync();
                        _videoWriter = writer;
                        BtnRecord.Content = "STOP REC";
                        StatusText.Text = $"REC 2K: {Path.GetFileName(outPath)}";
                        return;
                    }
                    catch
                    {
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
                StatusText.Text = saved != null ? $"VIDEO SAVED: {Path.GetFileName(saved)}" : "Recording stopped (empty)";
            }
            else
            {
                string? saved = await _media.StopDirectRecordingAsync();
                BtnRecord.Content = "REC 2K MP4";
                StatusText.Text = saved != null ? $"VIDEO SAVED: {Path.GetFileName(saved)}" : "Recording stopped";
            }
        }
        catch (Exception ex)
        {
            BtnRecord.Content = "REC 2K MP4";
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
