using System;
using System.Buffers;

namespace WallArchivist.Services;

public enum UiSoundCue
{
    Tap = 0,
    Confirm = 1,
    SoftBack = 2
}

internal static class UiSoundPackIds
{
    internal const string SoftGlass = "soft_glass";
    internal const string SoftTactile = "soft_tactile";
    internal const string Dewdrop = "dewdrop";
    internal const string SoftWood = "soft_wood";
    internal const string MutedSynth = "muted_synth";
    internal const string Custom = "custom";

    internal static readonly string[] BuiltIn =
    [
        SoftGlass,
        SoftTactile,
        Dewdrop,
        SoftWood,
        MutedSynth
    ];

    internal static readonly string[] All =
    [
        SoftGlass,
        SoftTactile,
        Dewdrop,
        SoftWood,
        MutedSynth,
        Custom
    ];

    internal static string Normalize(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return SoftGlass;
        string trimmed = id.Trim();
        foreach (string candidate in All)
        {
            if (string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase))
                return candidate;
        }
        return SoftGlass;
    }

    internal static string DisplayName(string id) => Normalize(id) switch
    {
        SoftGlass => UiText.Get("柔玻璃"),
        SoftTactile => UiText.Get("轻轴机械"),
        Dewdrop => UiText.Get("露珠水滴"),
        SoftWood => UiText.Get("暖木轻击"),
        MutedSynth => UiText.Get("柔和电子"),
        Custom => UiText.Get("自定义音频文件夹"),
        _ => UiText.Get("柔玻璃")
    };
}

/// <summary>
/// Anti-spam playback throttle (~40 ms minimum interval) and subtle micro-pitch jitter (±2%)
/// so rapid clicks and keyboard navigation sound organic without machine-gunning or clipping.
/// </summary>
internal sealed class UiSoundPlaybackThrottle
{
    internal const int DefaultMinimumIntervalMs = 40;
    internal const double MaxPitchJitter = 0.02;

    private readonly int _minIntervalMs;
    private long _lastPlayTicks;
    private bool _hasPlayed;
    private uint _rngState;

    internal UiSoundPlaybackThrottle(int minIntervalMs = DefaultMinimumIntervalMs, uint seed = 0x9E3779B9u)
    {
        _minIntervalMs = Math.Max(0, minIntervalMs);
        _rngState = seed == 0 ? 0x9E3779B9u : seed;
    }

    internal bool TryAcquire(long nowTicks, long ticksPerSecond, bool bypassThrottle, out double pitchRatio)
    {
        if (!bypassThrottle && _hasPlayed && _minIntervalMs > 0 && ticksPerSecond > 0)
        {
            long elapsedTicks = nowTicks - _lastPlayTicks;
            double elapsedMs = elapsedTicks * 1000.0 / ticksPerSecond;
            if (elapsedMs >= 0 && elapsedMs < _minIntervalMs)
            {
                pitchRatio = 1.0;
                return false;
            }
        }

        _hasPlayed = true;
        _lastPlayTicks = nowTicks;
        pitchRatio = NextPitchRatio();
        return true;
    }

    internal void Reset()
    {
        _hasPlayed = false;
        _lastPlayTicks = 0;
    }

    private double NextPitchRatio()
    {
        // Fast allocation-free XorShift32 mapped to [-MaxPitchJitter, +MaxPitchJitter].
        uint x = _rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _rngState = x;
        double unit = (x / (double)uint.MaxValue) * 2.0 - 1.0;
        return 1.0 + unit * MaxPitchJitter;
    }
}

/// <summary>
/// Pure procedural PCM synthesizer for the 5 built-in WallArchivist UI sound packs.
/// Produces short (15-60 ms), click-free, non-clipping 48 kHz 16-bit mono PCM clips on demand.
/// </summary>
internal static class UiSoundSynthesizer
{
    internal const int SampleRate = 48_000;
    internal const int MinDurationMs = 15;
    internal const int MaxDurationMs = 60;
    private const double TwoPi = Math.PI * 2.0;
    private const double TargetPeak = 0.56;

    internal static short[] Synthesize(string packId, UiSoundCue cue)
    {
        string normalized = UiSoundPackIds.Normalize(packId);
        if (normalized == UiSoundPackIds.Custom) normalized = UiSoundPackIds.SoftGlass;

        return (normalized, cue) switch
        {
            (UiSoundPackIds.SoftGlass, UiSoundCue.Tap) => RenderSoftGlassTap(),
            (UiSoundPackIds.SoftGlass, UiSoundCue.Confirm) => RenderSoftGlassConfirm(),
            (UiSoundPackIds.SoftGlass, UiSoundCue.SoftBack) => RenderSoftGlassBack(),

            (UiSoundPackIds.SoftTactile, UiSoundCue.Tap) => RenderSoftTactileTap(),
            (UiSoundPackIds.SoftTactile, UiSoundCue.Confirm) => RenderSoftTactileConfirm(),
            (UiSoundPackIds.SoftTactile, UiSoundCue.SoftBack) => RenderSoftTactileBack(),

            (UiSoundPackIds.Dewdrop, UiSoundCue.Tap) => RenderDewdropTap(),
            (UiSoundPackIds.Dewdrop, UiSoundCue.Confirm) => RenderDewdropConfirm(),
            (UiSoundPackIds.Dewdrop, UiSoundCue.SoftBack) => RenderDewdropBack(),

            (UiSoundPackIds.SoftWood, UiSoundCue.Tap) => RenderSoftWoodTap(),
            (UiSoundPackIds.SoftWood, UiSoundCue.Confirm) => RenderSoftWoodConfirm(),
            (UiSoundPackIds.SoftWood, UiSoundCue.SoftBack) => RenderSoftWoodBack(),

            (UiSoundPackIds.MutedSynth, UiSoundCue.Tap) => RenderMutedSynthTap(),
            (UiSoundPackIds.MutedSynth, UiSoundCue.Confirm) => RenderMutedSynthConfirm(),
            (UiSoundPackIds.MutedSynth, UiSoundCue.SoftBack) => RenderMutedSynthBack(),

            _ => RenderSoftGlassTap()
        };
    }

    /// <summary>
    /// Converts a linear UI volume [0..1] into a smooth perceptual gain curve (volume * volume).
    /// </summary>
    internal static double PerceptualGain(double volume)
    {
        if (!double.IsFinite(volume) || volume <= 0.0) return 0.0;
        double clamped = Math.Clamp(volume, 0.0, 1.0);
        return clamped * clamped;
    }

    /// <summary>
    /// Resamples <paramref name="source"/> with subtle pitch jitter and applies perceptual volume scaling
    /// directly into <paramref name="destination"/> with zero heap allocations.
    /// </summary>
    internal static int RenderScaledPcm(ReadOnlySpan<short> source, Span<short> destination, double volume, double pitchRatio)
    {
        if (source.IsEmpty || destination.IsEmpty) return 0;
        double gain = PerceptualGain(volume);
        double clampedPitch = double.IsFinite(pitchRatio) ? Math.Clamp(pitchRatio, 0.90, 1.10) : 1.0;

        int outLength = (int)Math.Round(source.Length / clampedPitch);
        if (outLength < 1) outLength = 1;
        if (outLength > destination.Length) outLength = destination.Length;

        if (gain <= 0.0)
        {
            destination[..outLength].Clear();
            return outLength;
        }

        int lastIndex = source.Length - 1;
        for (int i = 0; i < outLength; i++)
        {
            double pos = i * clampedPitch;
            int idx = (int)pos;
            double sample;
            if (idx >= lastIndex)
            {
                sample = source[lastIndex];
            }
            else
            {
                double frac = pos - idx;
                sample = source[idx] + (source[idx + 1] - source[idx]) * frac;
            }

            int scaled = (int)Math.Round(sample * gain);
            destination[i] = (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
        }

        return outLength;
    }

    // ---- Pack 1: Soft Glass (warm liquid-glass harmonics) ----

    private static short[] RenderSoftGlassTap()
    {
        int count = SamplesForMs(28);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            for (int i = 0; i < count; i++)
            {
                double t = i / (double)SampleRate;
                double env = SmoothAttack(t, 0.0014) * Math.Exp(-t / 0.0068);
                double shimmer = Math.Exp(-t / 0.0036);
                double body = Math.Exp(-t / 0.0042);
                span[i] = env * (0.72 * Math.Sin(TwoPi * 1180.0 * t)
                              + 0.24 * shimmer * Math.Sin(TwoPi * 2395.0 * t)
                              + 0.16 * body * Math.Sin(TwoPi * 520.0 * t));
            }
            return FinalizePcm(span, TargetPeak * 0.90);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    private static short[] RenderSoftGlassConfirm()
    {
        int count = SamplesForMs(56);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            const double secondStart = 0.016;
            for (int i = 0; i < count; i++)
            {
                double t = i / (double)SampleRate;
                double v1 = SmoothAttack(t, 0.0018) * Math.Exp(-t / 0.0125)
                    * (0.75 * Math.Sin(TwoPi * 880.0 * t) + 0.20 * Math.Sin(TwoPi * 1775.0 * t));
                double v2 = 0.0;
                if (t >= secondStart)
                {
                    double t2 = t - secondStart;
                    v2 = SmoothAttack(t2, 0.0018) * Math.Exp(-t2 / 0.0145)
                        * (0.76 * Math.Sin(TwoPi * 1318.5 * t2) + 0.22 * Math.Exp(-t2 / 0.0065) * Math.Sin(TwoPi * 2660.0 * t2));
                }
                span[i] = v1 * 0.65 + v2 * 0.85;
            }
            return FinalizePcm(span, TargetPeak);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    private static short[] RenderSoftGlassBack()
    {
        int count = SamplesForMs(42);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            double phase = 0.0;
            double phase2 = 0.0;
            for (int i = 0; i < count; i++)
            {
                double t = i / (double)SampleRate;
                double progress = i / (double)Math.Max(1, count - 1);
                double freq = 760.0 - 250.0 * Math.Sqrt(progress);
                phase += TwoPi * freq / SampleRate;
                phase2 += TwoPi * (freq * 2.02) / SampleRate;
                double env = SmoothAttack(t, 0.0020) * Math.Exp(-t / 0.0115);
                span[i] = env * (0.82 * Math.Sin(phase) + 0.14 * Math.Exp(-t / 0.005) * Math.Sin(phase2));
            }
            return FinalizePcm(span, TargetPeak * 0.85);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    // ---- Pack 2: Soft Tactile (damped low-frequency lubed mechanical switch) ----

    private static short[] RenderSoftTactileTap()
    {
        int count = SamplesForMs(22);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            span.Clear();
            AddTactileStroke(span, 0, 295.0, 155.0, 0.0046, 0.34, 0x13579BDFu);
            return FinalizePcm(span, TargetPeak * 0.92);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    private static short[] RenderSoftTactileConfirm()
    {
        int count = SamplesForMs(48);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            span.Clear();
            AddTactileStroke(span, 0, 265.0, 145.0, 0.0052, 0.30, 0x2468ACE1u, scale: 0.78);
            AddTactileStroke(span, SamplesForMs(17), 390.0, 220.0, 0.0068, 0.24, 0x55AA33CCu, scale: 0.95);
            return FinalizePcm(span, TargetPeak);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    private static short[] RenderSoftTactileBack()
    {
        int count = SamplesForMs(34);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            span.Clear();
            AddTactileStroke(span, 0, 220.0, 118.0, 0.0075, 0.18, 0x771199EEu);
            return FinalizePcm(span, TargetPeak * 0.86);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    private static void AddTactileStroke(Span<double> buf, int startIndex, double startHz, double endHz,
        double bodyDecaySec, double clickAmount, uint noiseSeed, double scale = 1.0)
    {
        double phase = 0.0;
        double lp1 = 0.0;
        double hp1 = 0.0;
        double prevNoise = 0.0;
        uint rng = noiseSeed;
        int remain = buf.Length - startIndex;
        for (int i = 0; i < remain; i++)
        {
            double t = i / (double)SampleRate;
            double freq = endHz + (startHz - endHz) * Math.Exp(-t / 0.0030);
            phase += TwoPi * freq / SampleRate;
            double body = SmoothAttack(t, 0.0008) * Math.Exp(-t / bodyDecaySec) * Math.Sin(phase);

            // Deterministic band-limited tactile transient click (~1.4-3.2 kHz).
            rng ^= rng << 13;
            rng ^= rng >> 17;
            rng ^= rng << 5;
            double raw = (rng / (double)uint.MaxValue) * 2.0 - 1.0;
            hp1 = 0.76 * (hp1 + raw - prevNoise);
            prevNoise = raw;
            lp1 += 0.28 * (hp1 - lp1);
            double clickEnv = SmoothAttack(t, 0.0004) * Math.Exp(-t / 0.0014);

            buf[startIndex + i] += scale * (body * 0.85 + lp1 * clickEnv * clickAmount * 2.2);
        }
    }

    // ---- Pack 3: Dewdrop (liquid rising/falling droplet pitch envelope) ----

    private static short[] RenderDewdropTap()
    {
        int count = SamplesForMs(32);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            span.Clear();
            AddDroplet(span, 0, 540.0, 1080.0, 0.0085, 0.0022, 1.0);
            return FinalizePcm(span, TargetPeak * 0.88);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    private static short[] RenderDewdropConfirm()
    {
        int count = SamplesForMs(58);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            span.Clear();
            AddDroplet(span, 0, 520.0, 960.0, 0.0095, 0.0022, 0.72);
            AddDroplet(span, SamplesForMs(19), 740.0, 1380.0, 0.0115, 0.0022, 0.95);
            return FinalizePcm(span, TargetPeak);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    private static short[] RenderDewdropBack()
    {
        int count = SamplesForMs(44);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            span.Clear();
            AddDroplet(span, 0, 720.0, 410.0, 0.0115, 0.0025, 1.0);
            return FinalizePcm(span, TargetPeak * 0.85);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    private static void AddDroplet(Span<double> buf, int startIndex, double startHz, double endHz,
        double decaySec, double attackSec, double scale)
    {
        double phase = 0.0;
        int remain = buf.Length - startIndex;
        for (int i = 0; i < remain; i++)
        {
            double t = i / (double)SampleRate;
            double sweep = 1.0 - Math.Exp(-t / 0.0085);
            double freq = startHz + (endHz - startHz) * sweep;
            phase += TwoPi * freq / SampleRate;
            double env = SmoothAttack(t, attackSec) * Math.Exp(-t / decaySec);
            buf[startIndex + i] += scale * env * (0.92 * Math.Sin(phase) + 0.08 * Math.Sin(phase * 2.0));
        }
    }

    // ---- Pack 4: Soft Wood (warm dark marimba/woodblock for night comfort) ----

    private static short[] RenderSoftWoodTap()
    {
        int count = SamplesForMs(34);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            span.Clear();
            AddWoodNote(span, 0, 440.0, 0.0090, 1.0);
            return FinalizePcm(span, TargetPeak * 0.90);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    private static short[] RenderSoftWoodConfirm()
    {
        int count = SamplesForMs(58);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            span.Clear();
            AddWoodNote(span, 0, 392.0, 0.0115, 0.75);
            AddWoodNote(span, SamplesForMs(16), 587.33, 0.0140, 0.96);
            return FinalizePcm(span, TargetPeak);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    private static short[] RenderSoftWoodBack()
    {
        int count = SamplesForMs(44);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            span.Clear();
            AddWoodNote(span, 0, 349.23, 0.0090, 0.72);
            AddWoodNote(span, SamplesForMs(13), 261.63, 0.0125, 0.90);
            return FinalizePcm(span, TargetPeak * 0.86);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    private static void AddWoodNote(Span<double> buf, int startIndex, double baseHz, double decaySec, double scale)
    {
        int remain = buf.Length - startIndex;
        for (int i = 0; i < remain; i++)
        {
            double t = i / (double)SampleRate;
            double env = SmoothAttack(t, 0.0018) * Math.Exp(-t / decaySec);
            double overtone = Math.Exp(-t / 0.0032);
            // Marimba/woodblock characteristic ~3.98x first overtone decaying rapidly.
            double sample = 0.80 * Math.Sin(TwoPi * baseHz * t)
                          + 0.14 * overtone * Math.Sin(TwoPi * (baseHz * 2.0) * t)
                          + 0.18 * overtone * Math.Sin(TwoPi * (baseHz * 3.98) * t);
            buf[startIndex + i] += scale * env * sample;
        }
    }

    // ---- Pack 5: Muted Synth (subtle muted futuristic chime) ----

    private static short[] RenderMutedSynthTap()
    {
        int count = SamplesForMs(28);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            span.Clear();
            AddSynthTone(span, 0, 660.0, 650.0, 0.0072, 1.0);
            return FinalizePcm(span, TargetPeak * 0.88);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    private static short[] RenderMutedSynthConfirm()
    {
        int count = SamplesForMs(58);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            span.Clear();
            AddSynthTone(span, 0, 587.33, 587.33, 0.0120, 0.72);
            AddSynthTone(span, SamplesForMs(16), 880.0, 886.0, 0.0155, 0.94);
            return FinalizePcm(span, TargetPeak);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    private static short[] RenderMutedSynthBack()
    {
        int count = SamplesForMs(42);
        double[] buf = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var span = buf.AsSpan(0, count);
            span.Clear();
            AddSynthTone(span, 0, 523.25, 392.0, 0.0115, 1.0);
            return FinalizePcm(span, TargetPeak * 0.85);
        }
        finally { ArrayPool<double>.Shared.Return(buf); }
    }

    private static void AddSynthTone(Span<double> buf, int startIndex, double startHz, double endHz, double decaySec, double scale)
    {
        double phaseA = 0.0;
        double phaseB = 0.0;
        int remain = buf.Length - startIndex;
        for (int i = 0; i < remain; i++)
        {
            double t = i / (double)SampleRate;
            double progress = i / (double)Math.Max(1, remain - 1);
            double freq = startHz + (endHz - startHz) * progress;
            phaseA += TwoPi * freq / SampleRate;
            phaseB += TwoPi * (freq + 3.5) / SampleRate;
            double env = SmoothAttack(t, 0.0020) * Math.Exp(-t / decaySec);
            double harm = Math.Exp(-t / (decaySec * 0.55));
            // Muted soft triangle approximation (fundamental + gentle 2nd/3rd harmonics).
            double sample = 0.50 * Math.Sin(phaseA)
                          + 0.36 * Math.Sin(phaseB)
                          + 0.12 * harm * Math.Sin(phaseA * 2.0)
                          - 0.05 * harm * Math.Sin(phaseA * 3.0);
            buf[startIndex + i] += scale * env * sample;
        }
    }

    // ---- Shared DSP helpers ----

    private static int SamplesForMs(int durationMs)
    {
        int clamped = Math.Clamp(durationMs, MinDurationMs, MaxDurationMs);
        return SampleRate * clamped / 1000;
    }

    private static double SmoothAttack(double t, double attackSec)
    {
        if (t <= 0.0) return 0.0;
        if (t >= attackSec) return 1.0;
        return 0.5 - 0.5 * Math.Cos(Math.PI * t / attackSec);
    }

    private static short[] FinalizePcm(Span<double> samples, double targetPeak)
    {
        int n = samples.Length;
        // Apply a smooth 3 ms cosine fade-out tail so every clip ends cleanly at 0 without clicks.
        int fadeOut = Math.Min(n / 3, SampleRate * 3 / 1000);
        for (int i = 0; i < fadeOut; i++)
        {
            int idx = n - fadeOut + i;
            double w = 0.5 + 0.5 * Math.Cos(Math.PI * (i + 1) / fadeOut);
            samples[idx] *= w;
        }

        double maxAbs = 0.0;
        for (int i = 0; i < n; i++)
        {
            double a = Math.Abs(samples[i]);
            if (a > maxAbs) maxAbs = a;
        }

        var pcm = new short[n];
        if (maxAbs <= 1e-9) return pcm;

        double norm = Math.Clamp(targetPeak, 0.05, 0.85) / maxAbs;
        for (int i = 0; i < n; i++)
        {
            double v = Math.Clamp(samples[i] * norm, -1.0, 1.0);
            pcm[i] = (short)Math.Round(v * short.MaxValue);
        }
        pcm[0] = 0;
        pcm[n - 1] = 0;
        return pcm;
    }
}
