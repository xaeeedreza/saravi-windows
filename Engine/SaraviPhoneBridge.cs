using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace SaraviWindows.Engine;

/// <summary>
/// Receives live MJPEG stream from Saravi Android (Galaxy A07) over Wi-Fi LAN or adb forward
/// (e.g., http://192.168.1.50:8765/stream or http://127.0.0.1:8765/stream), allowing Windows
/// to process the phone's 50MP sensor inside Saravi Windows with Styles, Bokeh, and Zoom.
/// </summary>
public sealed class SaraviPhoneBridge : IDisposable
{
    public event Action<byte[], int, int>? OnFrameReady;
    public event Action<string>? OnStatusChanged;

    private CancellationTokenSource? _cts;
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public bool IsConnected => _cts != null && !_cts.IsCancellationRequested;

    public Task StartAsync(string url)
    {
        Stop();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        return Task.Run(async () =>
        {
            try
            {
                OnStatusChanged?.Invoke($"Connecting to {url}...");
                using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
                resp.EnsureSuccessStatusCode();
                OnStatusChanged?.Invoke($"Bridge live: {url}");

                await using var stream = await resp.Content.ReadAsStreamAsync(token);
                var buffer = new byte[16384];
                using var frameStream = new MemoryStream();
                bool insideJpeg = false;
                byte prev = 0;

                while (!token.IsCancellationRequested)
                {
                    int read = await stream.ReadAsync(buffer, 0, buffer.Length, token);
                    if (read <= 0) break;

                    for (int i = 0; i < read; i++)
                    {
                        byte cur = buffer[i];
                        if (!insideJpeg)
                        {
                            if (prev == 0xFF && cur == 0xD8)
                            {
                                insideJpeg = true;
                                frameStream.SetLength(0);
                                frameStream.WriteByte(0xFF);
                                frameStream.WriteByte(0xD8);
                            }
                        }
                        else
                        {
                            frameStream.WriteByte(cur);
                            if (prev == 0xFF && cur == 0xD9)
                            {
                                insideJpeg = false;
                                DecodeAndEmit(frameStream.ToArray());
                            }
                        }
                        prev = cur;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                OnStatusChanged?.Invoke("Bridge disconnected");
            }
            catch (Exception ex)
            {
                OnStatusChanged?.Invoke($"Bridge error: {ex.Message}");
            }
        }, token);
    }

    private void DecodeAndEmit(byte[] jpegBytes)
    {
        try
        {
            using var ms = new MemoryStream(jpegBytes);
            var decoder = new JpegBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            var converted = new FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgra32, null, 0);
            int w = converted.PixelWidth;
            int h = converted.PixelHeight;
            int stride = w * 4;
            byte[] pixels = new byte[h * stride];
            converted.CopyPixels(pixels, stride, 0);
            OnFrameReady?.Invoke(pixels, w, h);
        }
        catch
        {
            // Ignore malformed JPEG packet
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose()
    {
        Stop();
        _http.Dispose();
    }
}
