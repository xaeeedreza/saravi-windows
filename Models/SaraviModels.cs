using System;
using System.Collections.Generic;
using Windows.Media.Capture.Frames;

namespace SaraviWindows.Models;

public enum OutputResolutionMode
{
    Qhd2K,
    FullHd1080p,
    Native
}

public enum FocusPlaneMode
{
    AutoSubject,
    NearBgBlur,
    FarFgBlur
}

public enum TargetFpsMode
{
    Fps24 = 24,
    Fps30 = 30,
    Fps60 = 60
}

public enum GridOverlayMode
{
    Off,
    Thirds,
    Golden,
    Crosshair
}

public enum TimerMode
{
    Off = 0,
    Sec3 = 3,
    Sec5 = 5,
    Sec10 = 10
}

public enum VideoSpeedMode
{
    Normal1x = 1,
    TimeLapse2x = 2,
    TimeLapse5x = 5
}

public sealed record ResolutionOption(OutputResolutionMode Mode, string Label)
{
    public static readonly IReadOnlyList<ResolutionOption> All = new[]
    {
        new ResolutionOption(OutputResolutionMode.Qhd2K, "2K QHD (2560×1440)"),
        new ResolutionOption(OutputResolutionMode.FullHd1080p, "Full HD (1920×1080)"),
        new ResolutionOption(OutputResolutionMode.Native, "Native Sensor")
    };

    public override string ToString() => Label;
}

public sealed record StylePreset(
    string Id,
    string Label,
    float Tone,
    float Color,
    float Warmth,
    bool IsLogFlat = false,
    bool IsMono = false
)
{
    public static readonly IReadOnlyList<StylePreset> All = new[]
    {
        new StylePreset("standard", "Canon R5 II", 0.00f, 0.00f, 0.00f),
        new StylePreset("rich",     "Rich",       -0.35f, 0.12f, 0.00f),
        new StylePreset("vibrant",  "Vibrant",     0.05f, 0.45f, 0.04f),
        new StylePreset("dramatic", "Dramatic",   -0.55f,-0.15f,-0.05f),
        new StylePreset("warm",     "Gold",        0.08f, 0.22f, 0.35f),
        new StylePreset("rose",     "Rose",        0.10f, 0.10f,-0.25f),
        new StylePreset("log",      "C-Log",       0.30f,-0.55f, 0.00f, IsLogFlat: true),
        new StylePreset("noir",     "Noir",       -0.40f,-1.00f, 0.00f, IsMono: true)
    };
}

public sealed record RenderParameters(
    OutputResolutionMode OutputMode = OutputResolutionMode.Qhd2K,
    float ShaderZoom = 1.0f,
    float DenoiseStrength = 0.65f,
    float DetailBoost = 0.55f,
    bool AutoDynamicRange = true,
    bool MirrorX = false,
    bool FlipY = false,
    float StyleTone = 0.0f,
    float StyleColor = 0.0f,
    float StyleWarmth = 0.0f,
    bool IsLogFlat = false,
    bool IsMono = false,
    float BokehStrength = 0.0f,
    FocusPlaneMode FocusPlaneMode = FocusPlaneMode.AutoSubject,
    float FocusDistance = 0.35f,
    float FocusX = 0.5f,
    float FocusY = 0.45f,
    float TapColorR = 0.5f,
    float TapColorG = 0.5f,
    float TapColorB = 0.5f,
    float LowLightGain = 0.12f,
    int FocalLengthMm = 18,
    bool EnableEis = false,
    bool ZebraEnabled = false,
    bool FocusPeaking = false,
    long FrameIndex = 0,
    float EvoMtfGain = 0.56f,
    float EvoMtfThreshold = 4.2f,
    float EvoBlackPull = 0.42f,
    float EvoWbBlend = 0.22f,
    float EvoDenoiseBias = 0.0f,
    bool IsBridgeFastPath = false
);

public readonly record struct ProcessedFrame(byte[] Pixels, int Width, int Height);

public sealed record MediaGalleryItem(
    string FilePath,
    string FileName,
    bool IsVideo,
    DateTime LastWriteTime,
    long SizeBytes
)
{
    public string SizeLabel => $"{SizeBytes / (1024.0 * 1024.0):0.1} MB";
    public string TypeBadge => IsVideo ? "VIDEO" : "PHOTO";
}

public sealed record CameraFormatOption(
    string Label,
    uint Width,
    uint Height,
    double Fps,
    string Subtype,
    MediaFrameFormat NativeFormat
)
{
    public ulong PixelScore => (ulong)Width * Height * (ulong)Math.Max(1.0, Fps);
    public override string ToString() => Label;
}

public sealed record CameraDeviceOption(
    string Id,
    string Name,
    MediaFrameSourceGroup SourceGroup
)
{
    public override string ToString() => Name;
}

public sealed record ControlRangeInfo(
    string Name,
    bool Supported,
    double Min,
    double Max,
    double Step,
    double Value,
    bool AutoSupported
);
