using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SaraviWindows.Engine;
using SaraviWindows.Models;

namespace SaraviWindows;

public partial class MainWindow : Window
{
    private readonly SaraviMediaEngine _media = new();
    private readonly SaraviFrameProcessor _processor = new();
    private readonly SaraviPhoneBridge _bridge = new();

    private WriteableBitmap? _bitmap;
    private byte[]? _lastProcessedFrame;
    private int _lastWidth;
    private int _lastHeight;
    private bool _processingFrame;

    private RenderParameters _params = new();
    private float _currentZoom = 1.0f;
    private bool _mirrorX = false;
    private float _bokehStrength = 0.0f;
    private float _focusX = 0.5f;
    private float _focusY = 0.45f;
    private float _tone = 0f;
    private float _color = 0f;
    private float _warmth = 0f;
    private bool _isLogFlat;
    private bool _isMono;

    public MainWindow()
    {
        InitializeComponent();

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
            if (devices.Count > 0)
            {
                DeviceCombo.SelectedIndex = 0;
            }
            else
            {
                StatusText.Text = "No local webcam found — use Phone Bridge stream";
            }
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
            StatusText.Text = $"SARAVI • {dev.Name} • {formats.Count} formats";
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
        StatusText.Text = $"SARAVI • {fmt.Label}";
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
                ShaderZoom: shaderZoom,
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
            _params = rp;

            byte[] processed = _processor.ProcessBgra32(bgra, width, height, rp);
            _lastProcessedFrame = processed;
            _lastWidth = width;
            _lastHeight = height;

            Dispatcher.BeginInvoke(() =>
            {
                if (_bitmap == null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
                {
                    _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
                    PreviewImage.Source = _bitmap;
                }
                _bitmap.WritePixels(new Int32Rect(0, 0, width, height), processed, width * 4, 0);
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
        MessageBox.Show(_media.BuildProbeReport(), "Saravi Windows Hardware Probe", MessageBoxButton.OK, MessageBoxImage.Information);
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
            StatusText.Text = $"FOCUS POINT: ({_focusX:0.00}, {_focusY:0.00})";
        }
    }

    private void BtnSnap_Click(object sender, RoutedEventArgs e)
    {
        if (_lastProcessedFrame == null || _lastWidth <= 0 || _lastHeight <= 0)
        {
            StatusText.Text = "No frame ready yet";
            return;
        }
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Saravi");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"SARAVI_WIN_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            var src = BitmapSource.Create(_lastWidth, _lastHeight, 96, 96, PixelFormats.Bgr32, null, _lastProcessedFrame, _lastWidth * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(src));
            using var fs = File.Create(path);
            encoder.Save(fs);
            StatusText.Text = $"SAVED: {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Save error: {ex.Message}";
        }
    }

    private async void BtnRecord_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!_media.IsRecording)
            {
                string? path = await _media.StartRecordingAsync();
                if (path != null)
                {
                    BtnRecord.Content = "STOP REC";
                    StatusText.Text = $"RECORDING: {Path.GetFileName(path)}";
                }
            }
            else
            {
                string? saved = await _media.StopRecordingAsync();
                BtnRecord.Content = "REC MP4";
                StatusText.Text = saved != null ? $"VIDEO SAVED: {Path.GetFileName(saved)}" : "Recording stopped";
            }
        }
        catch (Exception ex)
        {
            BtnRecord.Content = "REC MP4";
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
