using System.IO;
using System.Runtime.InteropServices;

namespace LiteBrowser.Services;

/// <summary>
/// Ultra-lightweight, zero-dependency synthesized UI sound effects (in-memory PCM WAV + Win32 PlaySound).
/// Plays distinct crisp "pop" sounds when opening vs closing tabs (~12 KB total RAM, 0 disk I/O).
/// </summary>
public static class UiSoundService
{
    private const uint SND_ASYNC = 0x0001;
    private const uint SND_NODEFAULT = 0x0002;
    private const uint SND_MEMORY = 0x0004;

    [DllImport("winmm.dll", SetLastError = true)]
    private static extern bool PlaySound(IntPtr pszSound, IntPtr hmod, uint fdwSound);

    private static readonly IntPtr _openPopPtr;
    private static readonly IntPtr _closePopPtr;

    static UiSoundService()
    {
        // Opening tab: crystalline upward water-drop "bloop" (Minnaert bubble resonance: pure sine 520 Hz -> 1480 Hz)
        var openWav = GeneratePopWav(
            startFreqHz: 520.0,
            endFreqHz: 1480.0,
            durationMs: 78,
            sweepExponent: 1.65,
            decayRate: 28.0,
            harmonicMix: 0.0,
            volume: 0.27);

        // Closing tab: crystalline soft downward droplet (pure sine 820 Hz -> 350 Hz)
        var closeWav = GeneratePopWav(
            startFreqHz: 820.0,
            endFreqHz: 350.0,
            durationMs: 72,
            sweepExponent: 1.35,
            decayRate: 32.0,
            harmonicMix: 0.0,
            volume: 0.24);

        _openPopPtr = PinToUnmanaged(openWav);
        _closePopPtr = PinToUnmanaged(closeWav);
    }

    public static void PlayTabOpen(bool enabled)
    {
        if (!enabled || _openPopPtr == IntPtr.Zero) return;
        try
        {
            PlaySound(_openPopPtr, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
        }
        catch { }
    }

    public static void PlayTabClose(bool enabled)
    {
        if (!enabled || _closePopPtr == IntPtr.Zero) return;
        try
        {
            PlaySound(_closePopPtr, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
        }
        catch { }
    }

    private static IntPtr PinToUnmanaged(byte[] data)
    {
        var ptr = Marshal.AllocHGlobal(data.Length);
        Marshal.Copy(data, 0, ptr, data.Length);
        return ptr;
    }

    private static byte[] GeneratePopWav(
        double startFreqHz,
        double endFreqHz,
        int durationMs,
        double sweepExponent,
        double decayRate,
        double harmonicMix,
        double volume)
    {
        const int sampleRate = 44100;
        const short bitsPerSample = 16;
        const short channels = 1;

        int sampleCount = (int)(sampleRate * (durationMs / 1000.0));
        int dataSize = sampleCount * channels * (bitsPerSample / 8);

        using var ms = new MemoryStream(44 + dataSize);
        using var bw = new BinaryWriter(ms);

        // Standard RIFF/WAVE PCM header
        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataSize);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16); // PCM chunk size
        bw.Write((short)1); // AudioFormat = PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write(dataSize);

        double phase = 0.0;
        double attackSamples = sampleRate * 0.004; // 4 ms click-free attack
        double releaseSamples = sampleRate * 0.008; // 8 ms smooth tail fade
        double ratio = endFreqHz / startFreqHz;

        for (int i = 0; i < sampleCount; i++)
        {
            double u = (double)i / sampleCount; // 0..1
            double t = (double)i / sampleRate;

            // Smooth exponential pitch glide
            double freq = startFreqHz * Math.Pow(ratio, Math.Pow(u, sweepExponent));
            phase += 2.0 * Math.PI * freq / sampleRate;

            // Smooth attack + exponential bubble decay + gentle tail fade-out
            double env = Math.Exp(-t * decayRate);
            if (i < attackSamples)
            {
                double a = i / attackSamples;
                env *= 0.5 - 0.5 * Math.Cos(Math.PI * a);
            }
            if (i > sampleCount - releaseSamples)
            {
                double r = (sampleCount - i) / releaseSamples;
                env *= Math.Clamp(r, 0.0, 1.0);
            }

            double wave = Math.Sin(phase) + harmonicMix * Math.Sin(phase * 2.0);
            double normalized = Math.Clamp(wave * env * volume, -0.98, 0.98);
            short sample = (short)(normalized * short.MaxValue);
            bw.Write(sample);
        }

        return ms.ToArray();
    }
}
