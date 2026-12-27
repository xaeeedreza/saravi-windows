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
/// Records Saravi's PROCESSED 2K (2560x1440) denoised/styled/zoomed BGRA frames directly to H.264 MP4
/// using WinRT MediaStreamSource + MediaTranscoder (works even on an HP ProBook 640 720p webcam!).
/// </summary>
public sealed class Saravi2KVideoWriter : IDisposable
{
    private readonly int _width;
    private readonly int _height;
    private readonly uint _fps;
    private readonly uint _bitrate;

    private readonly BlockingCollection<byte[]> _queue = new(boundedCapacity: 6);
    private readonly CancellationTokenSource _cts = new();
    private StorageFile? _outFile;
    private Task? _transcodeTask;
    private long _frameIndex;
    private volatile bool _stopped;

    public string OutputPath { get; private set; } = string.Empty;
    public bool IsRecording => !_stopped;

    public Saravi2KVideoWriter(int width, int height, uint fps = 24, uint bitrate = 32_000_000u)
    {
        _width = (width & 1) == 0 ? width : width + 1;
        _height = (height & 1) == 0 ? height : height + 1;
        _fps = Math.Clamp(fps, 10u, 30u);
        _bitrate = bitrate;
    }

    public async Task<string> StartAsync()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Saravi");
        Directory.CreateDirectory(dir);
        var folder = await StorageFolder.GetFolderFromPathAsync(dir);
        string name = $"SARAVI_WIN_2K_{DateTime.Now:yyyyMMdd_HHmmss}.mp4";
        _outFile = await folder.CreateFileAsync(name, CreationCollisionOption.GenerateUniqueName);
        OutputPath = _outFile.Path;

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
        targetProfile.Audio = null; // Processed video-only stream; avoids deadlocking on silent audio track

        var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
        var prep = await transcoder.PrepareMediaStreamSourceTranscodeAsync(mss, await _outFile.OpenAsync(FileAccessMode.ReadWrite), targetProfile);
        if (!prep.CanTranscode)
        {
            throw new InvalidOperationException($"2K transcoder unavailable: {prep.FailureReason}");
        }

        _transcodeTask = prep.TranscodeAsync().AsTask(_cts.Token);
        return OutputPath;
    }

    public void SubmitFrame(byte[] bgraPixels, int width, int height)
    {
        if (_stopped || width != _width || height != _height) return;
        // Copy only if queue has room so recording never stalls live camera preview
        if (_queue.Count < _queue.BoundedCapacity)
        {
            byte[] copy = new byte[bgraPixels.Length];
            Buffer.BlockCopy(bgraPixels, 0, copy, 0, bgraPixels.Length);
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
                    sample.KeyFrame = true;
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
        if (_stopped) return OutputPath;
        _stopped = true;
        _queue.CompleteAdding();
        try
        {
            if (_transcodeTask != null)
            {
                var finished = await Task.WhenAny(_transcodeTask, Task.Delay(4000));
                if (finished != _transcodeTask) _cts.Cancel();
                else await _transcodeTask;
            }
        }
        catch
        {
            // Swallow cancellation cleanly
        }
        return _frameIndex > 0 ? OutputPath : null;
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
