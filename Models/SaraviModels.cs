using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Media.Capture.Frames;
using Windows.Media.Devices;

namespace SaraviWindows.Models;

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
        new StylePreset("standard", "Standard", 0.00f, 0.00f, 0.00f),
        new StylePreset("rich",     "Rich",    -0.35f, 0.12f, 0.00f),
        new StylePreset("vibrant",  "Vibrant",  0.05f, 0.45f, 0.04f),
        new StylePreset("dramatic", "Dramatic",-0.55f,-0.15f,-0.05f),
        new StylePreset("warm",     "Gold",     0.08f, 0.22f, 0.35f),
        new StylePreset("rose",     "Rose",     0.10f, 0.10f,-0.25f),
        new StylePreset("log",      "Log Flat", 0.30f,-0.55f, 0.00f, IsLogFlat: true),
        new StylePreset("noir",     "Noir",    -0.40f,-1.00f, 0.00f, IsMono: true)
    };
}

public sealed record RenderParameters(
    float ShaderZoom = 1.0f,
    bool MirrorX = false,
    float StyleTone = 0.0f,
    float StyleColor = 0.0f,
    float StyleWarmth = 0.0f,
    bool IsLogFlat = false,
    bool IsMono = false,
    float BokehStrength = 0.0f,
    float FocusX = 0.5f,
    float FocusY = 0.45f
);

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
