using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using Windows.Media.Capture;
using Windows.Media.Core;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;

namespace SaraviWindows.Engine;

/// <summary>
/// Saravi Windows v3.0.0 Top-Down NV12 Real-Time Video Writer:
///  - ROOT FIX 1 (Upside-Down Video): Uses MediaEncodingSubtypes.Nv12 (ALWAYS top-down in Media Foundation!)
///    converted via OpenCvSharp BGRA2YUV_I420 + UV interleave instead of bottom-up Bgra8.
///  - ROOT FIX 2 (17x-38x Fast-Forward): Real Stopwatch wall-clock pacer inside HandleSampleRequested!
///    Every output frame k is stamped k / fps AFTER real wall-clock reaches (k / fps) * timeLapseFactor.
///    10.0s recorded at 1x ALWAYS plays back as EXACTLY 10.0s!
///  - ROOT FIX 3 (Leaked .tmp): Disposes IRandomAccessStream cleanly BEFORE File.Move/MediaComposition merge!
///  - Adds synchronized Microphone AAC audio via lightweight parallel MediaCapture + MediaComposition mux!
/// </summary>
public sealed class Saravi2KVideoWriter : IDisposable
{
    private readonly int _inWidth;
    private readonly int _inHeight;
    private readonly int _outWidth;
    private readonly int _outHeight;
    private readonly uint _fps;
    private readonly uint _bitrate;
    private readonly int _timeLapseFactor;
    private readonly bool _recordAudio;

    private readonly object _frameLock = new();
    private byte[]? _latestNv12;
    private byte[]? _prevNv12;
    private long _latestFrameSeq;
    private long _lastServedSeq;
    private readonly ManualResetEventSlim _firstFrameEvent = new(false);
    private readonly Stopwatch _wallClock = new();
    private readonly CancellationTokenSource _cts = new();

    private string _tmpVideoPath = string.Empty;
    private string _tmpAudioPath = string.Empty;
    private string _finalPath = string.Empty;
    private StorageFile? _tmpVideoFile;
    private StorageFile? _tmpAudioFile;
    private IRandomAccessStream? _outStream;
    private MediaCapture? _audioCapture;
    private Task? _transcodeTask;
    private long _frameIndex;
    private volatile bool _stopped;

    public string OutputPath => _finalPath;
    public uint TargetFps => _fps;
    public bool IsRecording => !_stopped;

    public Saravi2KVideoWriter(
        int inWidth,
        int inHeight,
        int outWidth,
        int outHeight,
        uint fps = 30,
        uint bitrate = 40_000_000u,
        int timeLapseFactor = 1,
        bool recordAudio = true)
    {
        _inWidth = (inWidth & 1) == 0 ? inWidth : inWidth - 1;
        _inHeight = (inHeight & 1) == 0 ? inHeight : inHeight - 1;
        _outWidth = (outWidth & 1) == 0 ? outWidth : outWidth + 1;
        _outHeight = (outHeight & 1) == 0 ? outHeight : outHeight + 1;
        _fps = fps >= 50u ? 60u : (fps <= 25u ? 24u : 30u);
        _bitrate = bitrate;
        _timeLapseFactor = Math.Clamp(timeLapseFactor, 1, 10);
        _recordAudio = recordAudio && _timeLapseFactor == 1;
    }

    public async Task<string> StartAsync()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Saravi");
        Directory.CreateDirectory(dir);
        var folder = await StorageFolder.GetFolderFromPathAsync(dir);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string finalName = $"SARAVI_WIN_2K_{_fps}FPS_{stamp}.mp4";
        _finalPath = Path.Combine(dir, finalName);

        _tmpVideoFile = await folder.CreateFileAsync($"_tmp_v_{stamp}.mp4", CreationCollisionOption.GenerateUniqueName);
        _tmpVideoPath = _tmpVideoFile.Path;
        _outStream = await _tmpVideoFile.OpenAsync(FileAccessMode.ReadWrite);

        // Start optional lightweight mic audio capture in parallel (skipped gracefully if mic busy)
        if (_recordAudio)
        {
            try
            {
                var cap = new MediaCapture();
                await cap.InitializeAsync(new MediaCaptureInitializationSettings
                {
                    StreamingCaptureMode = StreamingCaptureMode.Audio
                });
                _tmpAudioFile = await folder.CreateFileAsync($"_tmp_a_{stamp}.m4a", CreationCollisionOption.GenerateUniqueName);
                _tmpAudioPath = _tmpAudioFile.Path;
                var aProfile = MediaEncodingProfile.CreateM4a(AudioEncodingQuality.High);
                await cap.StartRecordToStorageFileAsync(aProfile, _tmpAudioFile);
                _audioCapture = cap;
            }
            catch
            {
                _audioCapture?.Dispose();
                _audioCapture = null;
                _tmpAudioFile = null;
                _tmpAudioPath = string.Empty;
            }
        }

        // Uncompressed TOP-DOWN NV12 input descriptor
        var props = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Nv12, (uint)_inWidth, (uint)_inHeight);
        props.FrameRate.Numerator = _fps;
        props.FrameRate.Denominator = 1;

        var descriptor = new VideoStreamDescriptor(props);
        var mss = new MediaStreamSource(descriptor)
        {
            BufferTime = TimeSpan.Zero,
            CanSeek = false
        };
        mss.Starting += (_, args) =>
        {
            _wallClock.Restart();
            args.Request.SetActualStartPosition(TimeSpan.Zero);
        };
        mss.SampleRequested += HandleSampleRequested;

        var targetProfile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
        targetProfile.Video.Width = (uint)_outWidth;
        targetProfile.Video.Height = (uint)_outHeight;
        targetProfile.Video.FrameRate.Numerator = _fps;
        targetProfile.Video.FrameRate.Denominator = 1;
        targetProfile.Video.Bitrate = _bitrate;
        targetProfile.Audio = null; // Audio merged cleanly on finalize via MediaComposition!

        var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
        var prep = await transcoder.PrepareMediaStreamSourceTranscodeAsync(mss, _outStream, targetProfile);
        if (!prep.CanTranscode)
        {
            CleanupHandles();
            throw new InvalidOperationException($"2K transcoder unavailable: {prep.FailureReason}");
        }

        _wallClock.Restart();
        _transcodeTask = prep.TranscodeAsync().AsTask(_cts.Token);
        return _finalPath;
    }

    public void SubmitBgraFrame(byte[] bgraPixels, int width, int height)
    {
        if (_stopped || width != _inWidth || height != _inHeight) return;
        int expected = width * height * 4;
        if (bgraPixels.Length < expected) return;

        try
        {
            byte[] nv12 = ConvertBgraToTopDownNv12(bgraPixels, width, height);
            lock (_frameLock)
            {
                _prevNv12 = _latestNv12;
                _latestNv12 = nv12;
                _latestFrameSeq++;
            }
            _firstFrameEvent.Set();
        }
        catch
        {
        }
    }

    private static byte[] ConvertBgraToTopDownNv12(byte[] bgraPixels, int width, int height)
    {
        using var bgra = Mat.FromPixelData(height, width, MatType.CV_8UC4, bgraPixels);
        using var i420 = new Mat();
        Cv2.CvtColor(bgra, i420, ColorConversionCodes.BGRA2YUV_I420);

        int ySize = width * height;
        int uvSize = ySize / 4;
        byte[] nv12 = new byte[ySize + ySize / 2];

        // Copy Y plane verbatim (top-down row 0..height-1)
        Marshal.Copy(i420.Data, nv12, 0, ySize);

        // Interleave U and V planes into NV12 UV plane
        byte[] uAndV = new byte[uvSize * 2];
        Marshal.Copy(IntPtr.Add(i420.Data, ySize), uAndV, 0, uvSize * 2);
        int dstOff = ySize;
        for (int i = 0; i < uvSize; i++)
        {
            nv12[dstOff + i * 2] = uAndV[i];              // U
            nv12[dstOff + i * 2 + 1] = uAndV[uvSize + i]; // V
        }
        return nv12;
    }

    private void HandleSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        var req = args.Request;
        try
        {
            // Wait up to 2.5s for the very first live frame so recording starts cleanly
            if (_frameIndex == 0 && !_firstFrameEvent.Wait(2500, _cts.Token))
            {
                req.Sample = null;
                return;
            }

            if (_stopped || _cts.IsCancellationRequested)
            {
                req.Sample = null;
                return;
            }

            // REAL WALL-CLOCK PACER: Output frame k waits until real elapsed reaches (k / fps) * timeLapseFactor!
            double targetWallMs = (_frameIndex * 1000.0 / _fps) * _timeLapseFactor;
            while (!_stopped && !_cts.IsCancellationRequested)
            {
                double remainMs = targetWallMs - _wallClock.Elapsed.TotalMilliseconds;
                if (remainMs <= 1.0) break;
                Thread.Sleep((int)Math.Min(remainMs, 12.0));
            }

            if (_stopped || _cts.IsCancellationRequested)
            {
                req.Sample = null;
                return;
            }

            byte[]? frameToSend;
            lock (_frameLock)
            {
                if (_latestNv12 == null)
                {
                    req.Sample = null;
                    return;
                }
                // For 60fps half-step without new camera frame, emit lightweight 50/50 blend
                if (_fps == 60u && _latestFrameSeq == _lastServedSeq && _prevNv12 != null)
                {
                    byte[] blend = new byte[_latestNv12.Length];
                    for (int i = 0; i < blend.Length; i++)
                        blend[i] = (byte)((_prevNv12[i] + _latestNv12[i]) >> 1);
                    frameToSend = blend;
                }
                else
                {
                    frameToSend = _latestNv12;
                    _lastServedSeq = _latestFrameSeq;
                }
            }

            var ts = TimeSpan.FromSeconds(_frameIndex / (double)_fps);
            var dur = TimeSpan.FromSeconds(1.0 / _fps);
            _frameIndex++;
            var sample = MediaStreamSample.CreateFromBuffer(frameToSend.AsBuffer(), ts);
            sample.Duration = dur;
            sample.KeyFrame = (_frameIndex % _fps == 1);
            req.Sample = sample;
        }
        catch
        {
            req.Sample = null;
        }
    }

    public async Task<string?> StopAsync()
    {
        if (_stopped) return File.Exists(_finalPath) ? _finalPath : null;
        _stopped = true;
        _firstFrameEvent.Set();

        // Stop audio capture first so .m4a closes cleanly
        if (_audioCapture != null)
        {
            try { await _audioCapture.StopRecordAsync(); } catch { }
            try { _audioCapture.Dispose(); } catch { }
            _audioCapture = null;
        }

        // Wait for transcoder flush
        try
        {
            if (_transcodeTask != null)
            {
                var finished = await Task.WhenAny(_transcodeTask, Task.Delay(5000));
                if (finished != _transcodeTask) _cts.Cancel();
                else await _transcodeTask;
            }
        }
        catch { }

        // CRITICAL: Dispose output stream BEFORE moving or merging temp MP4!
        try { _outStream?.Dispose(); } catch { }
        _outStream = null;

        bool hasVideo = _frameIndex > 0 && !string.IsNullOrEmpty(_tmpVideoPath) && File.Exists(_tmpVideoPath) && new FileInfo(_tmpVideoPath).Length > 1024;
        bool hasAudio = !string.IsNullOrEmpty(_tmpAudioPath) && File.Exists(_tmpAudioPath) && new FileInfo(_tmpAudioPath).Length > 1024;

        if (!hasVideo)
        {
            TryDelete(_tmpVideoPath);
            TryDelete(_tmpAudioPath);
            return null;
        }

        if (hasAudio && _tmpVideoFile != null && _tmpAudioFile != null)
        {
            try
            {
                var comp = new MediaComposition();
                var clip = await MediaClip.CreateFromFileAsync(_tmpVideoFile);
                comp.Clips.Add(clip);
                var bgAudio = await BackgroundAudioTrack.CreateFromFileAsync(_tmpAudioFile);
                comp.BackgroundAudioTracks.Add(bgAudio);

                string dir = Path.GetDirectoryName(_finalPath) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
                var folder = await StorageFolder.GetFolderFromPathAsync(dir);
                var finalFile = await folder.CreateFileAsync(Path.GetFileName(_finalPath), CreationCollisionOption.GenerateUniqueName);
                _finalPath = finalFile.Path;
                var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
                profile.Video.Width = (uint)_outWidth;
                profile.Video.Height = (uint)_outHeight;
                profile.Video.FrameRate.Numerator = _fps;
                profile.Video.FrameRate.Denominator = 1;
                profile.Video.Bitrate = _bitrate;
                await comp.RenderToFileAsync(finalFile, MediaTrimmingPreference.Fast, profile);

                TryDelete(_tmpVideoPath);
                TryDelete(_tmpAudioPath);
                return _finalPath;
            }
            catch
            {
                // Fall back to video-only MP4 if mux fails on host codec
            }
        }

        try
        {
            File.Move(_tmpVideoPath, _finalPath, overwrite: true);
            TryDelete(_tmpAudioPath);
            return _finalPath;
        }
        catch
        {
            TryDelete(_tmpAudioPath);
            return _tmpVideoPath;
        }
    }

    private void CleanupHandles()
    {
        try { _outStream?.Dispose(); } catch { }
        _outStream = null;
        try { _audioCapture?.Dispose(); } catch { }
        _audioCapture = null;
        TryDelete(_tmpVideoPath);
        TryDelete(_tmpAudioPath);
    }

    private static void TryDelete(string path)
    {
        try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        _stopped = true;
        _firstFrameEvent.Set();
        _cts.Cancel();
        CleanupHandles();
        _cts.Dispose();
        _firstFrameEvent.Dispose();
    }
}
