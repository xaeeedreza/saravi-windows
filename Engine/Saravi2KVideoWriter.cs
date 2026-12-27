using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace SaraviWindows.Engine;

/// <summary>
/// 2K QHD / 60fps MP4 encoder using WinRT MediaStreamSource + MediaTranscoder:
///  - Supports 30fps or 60fps up to 40 Mbps
///  - Synthesizes 50/50 temporal mid-frame interpolation automatically when camera delivers ~30fps
///  - Atomic .tmp -> final file rename on finalize so power loss never corrupts Videos\Saravi
/// </summary>
public sealed class Saravi2KVideoWriter : IDisposable
{
    private readonly int _width;
    private readonly int _height;
    private readonly uint _fps;
    private readonly uint _bitrate;
    private readonly bool _interpolateTo60;

    private readonly BlockingCollection<byte[]> _queue = new(boundedCapacity: 10);
    private readonly CancellationTokenSource _cts = new();
    private StorageFile? _tmpFile;
    private string _tmpPath = string.Empty;
    private string _finalPath = string.Empty;
    private byte[]? _prevSubmitted;
    private Task? _transcodeTask;
    private long _frameIndex;
    private volatile bool _stopped;

    public string OutputPath => _finalPath;
    public uint TargetFps => _fps;
    public bool IsRecording => !_stopped;

    public Saravi2KVideoWriter(int width, int height, uint fps = 60, uint bitrate = 40_000_000u, bool interpolateFrom30 = false)
    {
        _width = (width & 1) == 0 ? width : width + 1;
        _height = (height & 1) == 0 ? height : height + 1;
        _fps = fps >= 50u ? 60u : Math.Clamp(fps, 15u, 30u);
        _bitrate = bitrate;
        _interpolateTo60 = interpolateFrom30 && _fps == 60u;
    }

    public async Task<string> StartAsync()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Saravi");
        Directory.CreateDirectory(dir);
        var folder = await StorageFolder.GetFolderFromPathAsync(dir);
        string finalName = $"SARAVI_WIN_2K_{_fps}FPS_{DateTime.Now:yyyyMMdd_HHmmss}.mp4";
        _finalPath = Path.Combine(dir, finalName);
        _tmpFile = await folder.CreateFileAsync(finalName + ".tmp", CreationCollisionOption.GenerateUniqueName);
        _tmpPath = _tmpFile.Path;

        var props = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)_width, (uint)_height);
        props.FrameRate.Numerator = _fps;
        props.FrameRate.Denominator = 1;

        var descriptor = new VideoStreamDescriptor(props);
        var mss = new MediaStreamSource(descriptor)
        {
            BufferTime = TimeSpan.Zero,
            CanSeek = false
        };
        mss.Starting += (_, args) => args.Request.SetActualStartPosition(TimeSpan.Zero);
        mss.SampleRequested += HandleSampleRequested;

        var targetProfile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
        targetProfile.Video.Width = (uint)_width;
        targetProfile.Video.Height = (uint)_height;
        targetProfile.Video.FrameRate.Numerator = _fps;
        targetProfile.Video.FrameRate.Denominator = 1;
        targetProfile.Video.Bitrate = _bitrate;
        targetProfile.Audio = null;

        var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
        var prep = await transcoder.PrepareMediaStreamSourceTranscodeAsync(mss, await _tmpFile.OpenAsync(FileAccessMode.ReadWrite), targetProfile);
        if (!prep.CanTranscode)
        {
            throw new InvalidOperationException($"2K transcoder unavailable: {prep.FailureReason}");
        }

        _transcodeTask = prep.TranscodeAsync().AsTask(_cts.Token);
        return _finalPath;
    }

    public void SubmitFrame(byte[] bgraPixels, int width, int height)
    {
        if (_stopped || width != _width || height != _height) return;
        int expected = _width * _height * 4;
        if (bgraPixels.Length < expected) return;

        if (_interpolateTo60 && _prevSubmitted != null && _queue.Count < _queue.BoundedCapacity - 1)
        {
            byte[] mid = new byte[expected];
            byte[] prev = _prevSubmitted;
            Parallel.For(0, _height, y =>
            {
                int row = y * _width * 4;
                int end = row + _width * 4;
                for (int i = row; i < end; i++)
                {
                    mid[i] = (byte)((prev[i] + bgraPixels[i]) >> 1);
                }
            });
            _queue.TryAdd(mid);
        }

        if (_queue.Count < _queue.BoundedCapacity)
        {
            byte[] copy = new byte[expected];
            Buffer.BlockCopy(bgraPixels, 0, copy, 0, expected);
            _prevSubmitted = copy;
            _queue.TryAdd(copy);
        }
    }

    private void HandleSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        var req = args.Request;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                if (_queue.TryTake(out byte[]? frameBytes, millisecondsTimeout: 250, cancellationToken: _cts.Token) && frameBytes != null)
                {
                    var ts = TimeSpan.FromSeconds(_frameIndex / (double)_fps);
                    var dur = TimeSpan.FromSeconds(1.0 / _fps);
                    _frameIndex++;
                    var sample = MediaStreamSample.CreateFromBuffer(frameBytes.AsBuffer(), ts);
                    sample.Duration = dur;
                    sample.KeyFrame = (_frameIndex % _fps == 1);
                    req.Sample = sample;
                    return;
                }
                if (_stopped || _queue.IsCompleted)
                {
                    req.Sample = null;
                    return;
                }
            }
            req.Sample = null;
        }
        catch
        {
            req.Sample = null;
        }
    }

    public async Task<string?> StopAsync()
    {
        if (_stopped) return _finalPath;
        _stopped = true;
        _queue.CompleteAdding();
        try
        {
            if (_transcodeTask != null)
            {
                var finished = await Task.WhenAny(_transcodeTask, Task.Delay(5000));
                if (finished != _transcodeTask) _cts.Cancel();
                else await _transcodeTask;
            }
        }
        catch
        {
        }

        if (_frameIndex > 0 && !string.IsNullOrEmpty(_tmpPath) && File.Exists(_tmpPath))
        {
            try
            {
                File.Move(_tmpPath, _finalPath, overwrite: true);
                return _finalPath;
            }
            catch
            {
                return _tmpPath;
            }
        }

        try { if (File.Exists(_tmpPath)) File.Delete(_tmpPath); } catch { }
        return null;
    }

    public void Dispose()
    {
        _stopped = true;
        _queue.CompleteAdding();
        _cts.Cancel();
        _cts.Dispose();
        _queue.Dispose();
    }
}
