using System;
using Windows.Devices.Sensors;

namespace SaraviWindows.Engine;

/// <summary>
/// Autonomous Ambient Light & Exposure Fusion Engine (ISO 3200 / ISO 6400 Equivalence).
/// Zero UI buttons — silently combines hardware LightSensor (if available) with fast strided
/// frame luminance metering to drive smooth shadow push, chroma denoise, highlight shoulder,
/// and organic 35mm fine grain.
/// </summary>
public sealed class SaraviLightSensorEngine
{
    private readonly LightSensor? _lightSensor;
    private float _ambientLux = 140f;
    private float _frameAvgLuma = 128f;
    private float _lowLightGain = 0.14f;
    private int _effectiveIsoEquiv = 400;

    public bool HasHardwareLightSensor => _lightSensor != null;
    public float AmbientLux => _ambientLux;
    public float FrameAvgLuma => _frameAvgLuma;
    public float LowLightGain => _lowLightGain;
    public int EffectiveIsoEquiv => _effectiveIsoEquiv;

    public SaraviLightSensorEngine()
    {
        try
        {
            _lightSensor = LightSensor.GetDefault();
            if (_lightSensor != null)
            {
                _lightSensor.ReportInterval = Math.Max(_lightSensor.MinimumReportInterval, 250u);
                _lightSensor.ReadingChanged += (_, args) =>
                {
                    float raw = Math.Clamp(args.Reading.IlluminanceInLux, 0.1f, 100_000f);
                    _ambientLux = _ambientLux * 0.82f + raw * 0.18f;
                    Recompute();
                };
            }
        }
        catch
        {
            _lightSensor = null;
        }
    }

    public void SampleFrameLuminance(byte[] bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4) return;
        int stride = width * 4;
        int stepY = Math.Max(4, height / 24);
        int stepX = Math.Max(4, width / 32);

        double sum = 0;
        int count = 0;
        for (int y = 0; y < height; y += stepY)
        {
            int row = y * stride;
            for (int x = 0; x < width; x += stepX)
            {
                int i = row + x * 4;
                sum += 0.114 * bgra[i] + 0.587 * bgra[i + 1] + 0.299 * bgra[i + 2];
                count++;
            }
        }
        if (count > 0)
        {
            float rawAvg = (float)(sum / count);
            _frameAvgLuma = _frameAvgLuma * 0.80f + rawAvg * 0.20f;
            Recompute();
        }
    }

    private void Recompute()
    {
        // Map frame average luma: >= 115 -> bright (0.0), ~65 -> ISO 3200 (~0.52), <= 28 -> ISO 6400 (1.0)
        float lumaTarget = Math.Clamp((115f - _frameAvgLuma) / (115f - 28f), 0f, 1f);

        float combined;
        if (_lightSensor != null)
        {
            float logLux = MathF.Log(Math.Max(0.5f, _ambientLux));
            // ln(6)=1.79, ln(200)=5.30
            float luxTarget = Math.Clamp((5.30f - logLux) / (5.30f - 1.79f), 0f, 1f);
            combined = Math.Clamp(luxTarget * 0.45f + lumaTarget * 0.55f, 0f, 1f);
        }
        else
        {
            combined = lumaTarget;
        }

        _lowLightGain = _lowLightGain * 0.85f + combined * 0.15f;
        _effectiveIsoEquiv = Math.Clamp((int)MathF.Round(100f + _lowLightGain * 6300f), 100, 6400);
    }

    public string StatusSummary()
    {
        string luxStr = HasHardwareLightSensor ? $"{_ambientLux:0.1} lux" : "histogram-only";
        return $"Auto ISO ~{_effectiveIsoEquiv} ({luxStr} | luma {_frameAvgLuma:0} | gain {_lowLightGain:0.00})";
    }
}
