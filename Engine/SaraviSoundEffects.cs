using System;
using System.IO;
using System.Media;

namespace SaraviWindows.Engine;

/// <summary>
/// Zero-dependency synthesized mechanical camera shutter click (65ms WAV generated in memory).
/// </summary>
public static class SaraviSoundEffects
{
    private static readonly byte[] ShutterWav = BuildShutterWavBytes();

    public static void PlayShutterClick()
    {
        try
        {
            using var ms = new MemoryStream(ShutterWav);
            using var player = new SoundPlayer(ms);
            player.Play();
        }
        catch
        {
            // Ignore silently if no audio output device is present
        }
    }

    private static byte[] BuildShutterWavBytes()
    {
        const int sampleRate = 22050;
        const int numSamples = (int)(sampleRate * 0.065); // 65ms crisp mechanical click
        var pcm = new short[numSamples];
        var rng = new Random(2026);

        for (int i = 0; i < numSamples; i++)
        {
            double t = i / (double)sampleRate;
            // First curtain transient + second curtain echo
            double env1 = Math.Exp(-t * 190.0);
            double env2 = t > 0.028 ? Math.Exp(-(t - 0.028) * 230.0) * 0.65 : 0.0;
            double noise = (rng.NextDouble() * 2.0 - 1.0);
            double body = Math.Sin(2.0 * Math.PI * 1900.0 * t) * 0.35 + Math.Sin(2.0 * Math.PI * 720.0 * t) * 0.25;
            double val = (noise * 0.65 + body) * (env1 + env2) * 0.85;
            pcm[i] = (short)Math.Clamp(val * short.MaxValue, short.MinValue, short.MaxValue);
        }

        int dataBytes = numSamples * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);
        bw.Write(new[] { 'R', 'I', 'F', 'F' });
        bw.Write(36 + dataBytes);
        bw.Write(new[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' });
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(new[] { 'd', 'a', 't', 'a' });
        bw.Write(dataBytes);
        for (int i = 0; i < numSamples; i++) bw.Write(pcm[i]);
        return ms.ToArray();
    }
}
