using System;
using System.IO;
using System.Text.Json;

namespace SaraviWindows.Engine;

public sealed class SaraviPersistedSettings
{
    public bool MirrorX { get; set; }
    public bool FlipY { get; set; }
    public bool Prefer60Fps { get; set; } = true;
    public bool Powerline50Hz { get; set; } = true;
    public string FocusPlaneMode { get; set; } = "AutoSubject";
    public string StylePresetId { get; set; } = "standard";
    public double DenoisePercent { get; set; } = 65.0;
    public double DetailPercent { get; set; } = 55.0;
}

/// <summary>
/// Full Windows Software Durability & Reliability Guard Suite:
///  - Rolling frame timing telemetry & stall watchdog (>4s)
///  - Free disk space monitor (Pictures/Videos drive < 500 MB warning)
///  - Atomic temp-file writes (.tmp -> File.Move overwrite)
///  - Persistent JSON preferences in %LOCALAPPDATA%\Saravi\settings.json
///  - Crash vault in %LOCALAPPDATA%\Saravi\crash.log
///  - Laplacian variance lens-sharpness clarity probe
/// </summary>
public sealed class SaraviDurabilityGuard
{
    private readonly string _appDir;
    private readonly string _settingsPath;
    private readonly string _crashLogPath;

    public SaraviPersistedSettings Settings { get; private set; } = new();
    public long LastFrameTimestampTicks { get; private set; } = DateTime.UtcNow.Ticks;
    public double RollingFrameMs { get; private set; } = 16.0;
    public long FreeDiskMb { get; private set; } = 4096;
    public int RecoveryCount { get; set; }
    public float LastSharpnessScore { get; private set; } = 100f;

    public bool IsStorageLow => FreeDiskMb < 500;

    public SaraviDurabilityGuard()
    {
        _appDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Saravi");
        Directory.CreateDirectory(_appDir);
        _settingsPath = Path.Combine(_appDir, "settings.json");
        _crashLogPath = Path.Combine(_appDir, "crash.log");
        LoadSettings();
        RefreshDiskStatus();
    }

    public void InstallCrashVault()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogCrash("AppDomain", args.ExceptionObject as Exception);
        };
    }

    public void LogCrash(string source, Exception? ex)
    {
        try
        {
            string entry = $"\n=== {DateTime.UtcNow:O} [{source}] ===\n{ex}\n";
            File.AppendAllText(_crashLogPath, entry);
        }
        catch
        {
        }
    }

    public void RecordFrameDurationMs(double ms)
    {
        LastFrameTimestampTicks = DateTime.UtcNow.Ticks;
        RollingFrameMs = RollingFrameMs * 0.85 + Math.Clamp(ms, 0.5, 1000.0) * 0.15;
    }

    public bool IsPreviewStalled(double thresholdMs = 4000.0)
    {
        double ageMs = (DateTime.UtcNow.Ticks - LastFrameTimestampTicks) / (double)TimeSpan.TicksPerMillisecond;
        return ageMs > thresholdMs;
    }

    public void RefreshDiskStatus()
    {
        try
        {
            string picDir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            string? root = Path.GetPathRoot(picDir);
            if (!string.IsNullOrEmpty(root))
            {
                var di = new DriveInfo(root);
                if (di.IsReady) FreeDiskMb = di.AvailableFreeSpace / (1024L * 1024L);
            }
        }
        catch
        {
        }
    }

    public void LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath);
                Settings = JsonSerializer.Deserialize<SaraviPersistedSettings>(json) ?? new SaraviPersistedSettings();
            }
        }
        catch
        {
            Settings = new SaraviPersistedSettings();
        }
    }

    public void SaveSettings()
    {
        try
        {
            string json = JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true });
            WriteBytesAtomic(_settingsPath, System.Text.Encoding.UTF8.GetBytes(json));
        }
        catch
        {
        }
    }

    public static void WriteBytesAtomic(string targetPath, byte[] bytes)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = targetPath + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, targetPath, overwrite: true);
    }

    public float EstimateLensSharpness(byte[] bgra, int width, int height)
    {
        if (width < 8 || height < 8) return 0f;
        int stride = width * 4;
        int stepX = Math.Max(1, width / 64);
        int stepY = Math.Max(1, height / 48);
        double sum = 0;
        double sumSq = 0;
        int count = 0;
        for (int y = stepY; y < height - stepY; y += stepY)
        {
            for (int x = stepX; x < width - stepX; x += stepX)
            {
                double c = Luma(bgra, y * stride + x * 4);
                double lap = 4.0 * c
                    - Luma(bgra, (y - stepY) * stride + x * 4)
                    - Luma(bgra, (y + stepY) * stride + x * 4)
                    - Luma(bgra, y * stride + (x - stepX) * 4)
                    - Luma(bgra, y * stride + (x + stepX) * 4);
                sum += lap;
                sumSq += lap * lap;
                count++;
            }
        }
        if (count == 0) return 0f;
        double mean = sum / count;
        LastSharpnessScore = (float)Math.Max(0.0, sumSq / count - mean * mean);
        return LastSharpnessScore;
    }

    private static double Luma(byte[] bgra, int i)
        => 0.114 * bgra[i] + 0.587 * bgra[i + 1] + 0.299 * bgra[i + 2];

    public string BuildHealthReport()
    {
        RefreshDiskStatus();
        string diskState = IsStorageLow ? "LOW (<500MB)" : "OK";
        return $"Frame Time: {RollingFrameMs:0.1} ms | Lens Clarity Var: {LastSharpnessScore:0.0}\n" +
               $"Storage Free: {FreeDiskMb} MB [{diskState}] | Watchdog Recoveries: {RecoveryCount}\n" +
               $"Powerline Anti-Flicker: {(Settings.Powerline50Hz ? "50Hz" : "60Hz")} | Crash Log: {_crashLogPath}";
    }
}
