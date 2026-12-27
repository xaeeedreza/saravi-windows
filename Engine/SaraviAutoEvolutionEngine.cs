using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace SaraviWindows.Engine;

public enum EvolutionLightBand { Dark, Indoor, Daylight }

public sealed class WindowsOpticalGenome
{
    public float DenoiseBias { get; set; } = 0.0f;          // [-0.15..+0.15]
    public float MtfGain { get; set; } = 0.62f;             // [0.35..1.15]
    public float MtfThreshold { get; set; } = 4.2f;         // [2.0..8.5]
    public float BlackPullFactor { get; set; } = 0.35f;     // repurposed as ShadowLift [0.05..0.65]
    public float WbBlend { get; set; } = 0.20f;             // [0.10..0.38]
    public float IspSharpnessNorm { get; set; } = 0.38f;    // [0.25..0.75]
    public float IspGammaNorm { get; set; } = 0.39f;        // [0.25..0.60] (250 on Realtek [92..500])
    public float IspContrastNorm { get; set; } = 0.50f;     // [0.42..0.62] (32 on Realtek [0..64])
    public int Generation { get; set; }
    public float BestFitness { get; set; }
    public int AcceptedMutations { get; set; }
    public int RolledBackMutations { get; set; }

    public WindowsOpticalGenome Clone() => (WindowsOpticalGenome)MemberwiseClone();
}

/// <summary>
/// Closed-loop 5-Axis Self-Evolving Optical Auto-Calibration Engine (v3.2.0).
/// Co-evolves BOTH UVC hardware silicon ISP registers (Sharpness, Gamma, Contrast) AND
/// OpenCV software DSP parameters (MTF gain/threshold, black-point pull, WB blend, denoise bias)
/// across DARK / INDOOR / DAYLIGHT lighting bands, persisting atomically to
/// %LOCALAPPDATA%\Saravi\optical_genome.json with strict scene-stability &amp; rollback guards.
/// </summary>
public sealed class SaraviAutoEvolutionEngine
{
    private readonly string _genomePath;
    private readonly object _lock = new();
    private Dictionary<string, WindowsOpticalGenome> _genomes = new();

    private EvolutionLightBand _activeBand = EvolutionLightBand.Indoor;
    private float _prevMeanLuma = -1f;
    private float _lastFitness;
    private bool _trialActive;
    private int _trialGeneIdx;
    private float _trialDir = 1f;
    private WindowsOpticalGenome? _trialBackup;
    private float _trialAccum;
    private int _trialSamples;
    private int _geneCursor;
    private DateTime _lastIspApplyUtc = DateTime.MinValue;
    private bool _lastLowLightComp;
    private float _lastAppliedIspSharp = -1f;
    private float _lastAppliedIspGamma = -1f;
    private float _lastAppliedIspContrast = -1f;

    public EvolutionLightBand ActiveBand => _activeBand;
    public float LastFitness => _lastFitness;

    public WindowsOpticalGenome ActiveGenome
    {
        get
        {
            lock (_lock)
            {
                return GetOrCreate(_activeBand).Clone();
            }
        }
    }

    public SaraviAutoEvolutionEngine()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Saravi");
        Directory.CreateDirectory(dir);
        _genomePath = Path.Combine(dir, "optical_genome_v2.json");
        Load();
    }

    public void ObserveAndEvolve(byte[] bgra, int width, int height, float lowLightGain, double frameMs)
    {
        if (width < 32 || height < 24 || bgra.Length < width * height * 4) return;

        var band = lowLightGain >= 0.48f ? EvolutionLightBand.Dark
                 : lowLightGain >= 0.16f ? EvolutionLightBand.Indoor
                 : EvolutionLightBand.Daylight;

        var (fitness, meanLuma) = ComputeOpticalFitness(bgra, width, height, frameMs);
        _lastFitness = fitness;

        lock (_lock)
        {
            if (band != _activeBand)
            {
                if (_trialActive && _trialBackup != null)
                    _genomes[_activeBand.ToString()] = _trialBackup;
                _trialActive = false;
                _trialBackup = null;
                _trialSamples = 0;
                _trialAccum = 0f;
                _activeBand = band;
                _prevMeanLuma = meanLuma;
                return;
            }

            bool stable = _prevMeanLuma < 0f || Math.Abs(meanLuma - _prevMeanLuma) < 6.0f;
            _prevMeanLuma = meanLuma;
            var cur = GetOrCreate(band);

            if (!stable)
            {
                if (_trialActive && _trialBackup != null)
                {
                    _genomes[band.ToString()] = _trialBackup;
                    _trialActive = false;
                    _trialBackup = null;
                    _trialSamples = 0;
                    _trialAccum = 0f;
                }
                return;
            }

            if (cur.BestFitness <= 0.1f)
            {
                cur.BestFitness = fitness;
                Save();
                return;
            }

            if (!_trialActive)
            {
                _trialBackup = cur.Clone();
                _trialGeneIdx = _geneCursor % 8;
                _geneCursor++;
                MutateGene(cur, _trialGeneIdx, _trialDir);
                _trialAccum = 0f;
                _trialSamples = 0;
                _trialActive = true;
            }
            else
            {
                _trialAccum += fitness;
                _trialSamples++;
                if (_trialSamples >= 4)
                {
                    float avg = _trialAccum / _trialSamples;
                    var backup = _trialBackup ?? cur.Clone();
                    if (avg > backup.BestFitness + 0.30f && frameMs <= 42.0)
                    {
                        cur.BestFitness = avg;
                        cur.Generation++;
                        cur.AcceptedMutations++;
                        Save();
                    }
                    else
                    {
                        backup.RolledBackMutations++;
                        if (avg < backup.BestFitness - 8.0f)
                            backup.BestFitness = backup.BestFitness * 0.85f + avg * 0.15f;
                        _genomes[band.ToString()] = backup;
                        _trialDir = -_trialDir;
                        Save();
                    }
                    _trialActive = false;
                    _trialBackup = null;
                    _trialSamples = 0;
                    _trialAccum = 0f;
                }
            }
        }
    }

    public void ApplyToHardwareIsp(SaraviUvcHardwareController isp, float lowLightGain)
    {
        if (!isp.IsBound) return;
        var now = DateTime.UtcNow;
        if ((now - _lastIspApplyUtc).TotalSeconds < 3.0) return;

        var g = ActiveGenome;
        bool wantLowLight = lowLightGain > 0.35f;
        bool changed = wantLowLight != _lastLowLightComp ||
                       Math.Abs(g.IspSharpnessNorm - _lastAppliedIspSharp) >= 0.05f ||
                       Math.Abs(g.IspGammaNorm - _lastAppliedIspGamma) >= 0.03f ||
                       Math.Abs(g.IspContrastNorm - _lastAppliedIspContrast) >= 0.03f;
        if (!changed) return;

        _lastIspApplyUtc = now;
        _lastLowLightComp = wantLowLight;
        _lastAppliedIspSharp = g.IspSharpnessNorm;
        _lastAppliedIspGamma = g.IspGammaNorm;
        _lastAppliedIspContrast = g.IspContrastNorm;

        isp.ApplyStudioSiliconProfile(
            sharpnessNorm: g.IspSharpnessNorm,
            gammaNorm: g.IspGammaNorm,
            contrastNorm: g.IspContrastNorm,
            saturationNorm: 0.68f,
            backlightComp: true,
            lowLightComp: wantLowLight);
    }

    private static (float Fitness, float MeanLuma) ComputeOpticalFitness(byte[] bgra, int w, int h, double frameMs)
    {
        int stepX = Math.Max(1, w / 96);
        int stepY = Math.Max(1, h / 72);
        int stride = w * 4;
        int[] hist = new int[32];
        double sumL = 0, sumR = 0, sumG = 0, sumB = 0;
        double lapSum = 0, lapSumSq = 0, flatDiff = 0;
        int count = 0, lapCount = 0, flatCount = 0;

        for (int y = stepY; y < h - stepY; y += stepY)
        {
            int row = y * stride;
            int rowU = (y - stepY) * stride;
            int rowD = (y + stepY) * stride;
            for (int x = stepX; x < w - stepX; x += stepX)
            {
                int i = row + x * 4;
                double b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
                double lum = 0.299 * r + 0.587 * g + 0.114 * b;
                sumL += lum; sumR += r; sumG += g; sumB += b;
                hist[Math.Clamp((int)lum >> 3, 0, 31)]++;
                count++;

                double lumU = 0.299 * bgra[rowU + x * 4 + 2] + 0.587 * bgra[rowU + x * 4 + 1] + 0.114 * bgra[rowU + x * 4];
                double lumD = 0.299 * bgra[rowD + x * 4 + 2] + 0.587 * bgra[rowD + x * 4 + 1] + 0.114 * bgra[rowD + x * 4];
                double lumL = 0.299 * bgra[row + (x - stepX) * 4 + 2] + 0.587 * bgra[row + (x - stepX) * 4 + 1] + 0.114 * bgra[row + (x - stepX) * 4];
                double lumR = 0.299 * bgra[row + (x + stepX) * 4 + 2] + 0.587 * bgra[row + (x + stepX) * 4 + 1] + 0.114 * bgra[row + (x + stepX) * 4];
                double lap = 4.0 * lum - lumU - lumD - lumL - lumR;
                lapSum += lap;
                lapSumSq += lap * lap;
                lapCount++;

                if (Math.Abs(lumR - lumL) + Math.Abs(lumD - lumU) < 14.0)
                {
                    flatDiff += Math.Abs(lap);
                    flatCount++;
                }
            }
        }

        double denom = Math.Max(1, count);
        double meanL = sumL / denom;
        double lapVar = lapCount > 0 ? Math.Max(0.0, lapSumSq / lapCount - Math.Pow(lapSum / lapCount, 2)) : 0.0;
        double clarity = (Math.Min(lapVar, 950.0) / 950.0 * 30.0) - Math.Max(0.0, lapVar - 1650.0) / 400.0;
        double noiseEst = flatCount > 0 ? flatDiff / flatCount : 6.0;
        double snr = (1.0 - Math.Min(noiseEst, 18.0) / 18.0) * 22.0;

        double entropy = 0.0;
        for (int k = 0; k < 32; k++)
        {
            if (hist[k] > 0)
            {
                double p = hist[k] / denom;
                entropy -= p * Math.Log(p);
            }
        }
        double clipFrac = (hist[0] + hist[31]) / denom;
        double dr = (Math.Min(entropy / 3.3, 1.0) * 22.0) - clipFrac * 18.0;

        double mR = sumR / denom, mG = sumG / denom, mB = sumB / denom;
        double avg = Math.Max(1.0, (mR + mG + mB) / 3.0);
        double cast = (Math.Abs(mR - avg) + Math.Abs(mG - avg) + Math.Abs(mB - avg)) / avg;
        double wb = (1.0 - Math.Min(cast, 0.45) / 0.45) * 14.0;
        double lat = frameMs <= 28.0 ? 12.0 : Math.Max(0.0, 12.0 - (frameMs - 28.0) * 0.4);

        return ((float)Math.Clamp(clarity + snr + dr + wb + lat, 0.0, 100.0), (float)meanL);
    }

    private static void MutateGene(WindowsOpticalGenome g, int idx, float dir)
    {
        switch (idx)
        {
            case 0: g.DenoiseBias = Math.Clamp(g.DenoiseBias + 0.025f * dir, -0.15f, 0.15f); break;
            case 1: g.MtfGain = Math.Clamp(g.MtfGain + 0.06f * dir, 0.35f, 1.15f); break;
            case 2: g.MtfThreshold = Math.Clamp(g.MtfThreshold + 0.5f * dir, 2.0f, 8.5f); break;
            case 3: g.BlackPullFactor = Math.Clamp(g.BlackPullFactor + 0.04f * dir, 0.20f, 0.60f); break;
            case 4: g.WbBlend = Math.Clamp(g.WbBlend + 0.03f * dir, 0.10f, 0.38f); break;
            case 5: g.IspSharpnessNorm = Math.Clamp(g.IspSharpnessNorm + 0.08f * dir, 0.25f, 0.75f); break;
            case 6: g.IspGammaNorm = Math.Clamp(g.IspGammaNorm + 0.03f * dir, 0.20f, 0.55f); break;
            case 7: g.IspContrastNorm = Math.Clamp(g.IspContrastNorm + 0.03f * dir, 0.45f, 0.68f); break;
        }
    }

    private WindowsOpticalGenome GetOrCreate(EvolutionLightBand band)
    {
        string key = band.ToString();
        if (!_genomes.TryGetValue(key, out var g))
        {
            g = new WindowsOpticalGenome();
            _genomes[key] = g;
        }
        return g;
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_genomePath))
            {
                string json = File.ReadAllText(_genomePath);
                _genomes = JsonSerializer.Deserialize<Dictionary<string, WindowsOpticalGenome>>(json) ?? new();
            }
        }
        catch { _genomes = new(); }
    }

    private void Save()
    {
        try
        {
            string json = JsonSerializer.Serialize(_genomes, new JsonSerializerOptions { WriteIndented = true });
            SaraviDurabilityGuard.WriteBytesAtomic(_genomePath, Encoding.UTF8.GetBytes(json));
        }
        catch { }
    }

    public string StatusSummary()
    {
        lock (_lock)
        {
            var g = GetOrCreate(_activeBand);
            return $"Band={_activeBand} Gen={g.Generation} Fit={_lastFitness:0.1}/{g.BestFitness:0.1} (+{g.AcceptedMutations}/-{g.RolledBackMutations})\n" +
                   $"DSP: MTF={g.MtfGain:0.2} Thr={g.MtfThreshold:0.1} BlackPull={g.BlackPullFactor:0.2} WB={g.WbBlend:0.2} NR={g.DenoiseBias:+0.00;-0.00;0.00}\n" +
                   $"ISP: Sharp={g.IspSharpnessNorm:0.2} Gamma={g.IspGammaNorm:0.2} Contrast={g.IspContrastNorm:0.2} LowLightHW={_lastLowLightComp}";
        }
    }
}
