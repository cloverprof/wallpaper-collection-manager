using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using WallArchivist.Services;

namespace WallArchivist.ClassificationChecks;

internal static class UiSoundChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckSynthesisBoundsAndPacks(check);
        CheckVolumeAndPitchScaling(check);
        CheckThrottleAndPitchJitter(check);
        CheckCustomWavParserAndSafety(check);
        CheckSettingsPersistenceAndNormalization(check);
        CheckServiceLifecycleAndHeadlessSafety(check);
    }

    private static void CheckSynthesisBoundsAndPacks(Action<bool, string> check)
    {
        int minSamples = UiSoundSynthesizer.SampleRate * UiSoundSynthesizer.MinDurationMs / 1000;
        int maxSamples = UiSoundSynthesizer.SampleRate * UiSoundSynthesizer.MaxDurationMs / 1000;
        var cues = new[] { UiSoundCue.Tap, UiSoundCue.Confirm, UiSoundCue.SoftBack };
        var tapHashes = new HashSet<string>(StringComparer.Ordinal);

        foreach (string pack in UiSoundPackIds.BuiltIn)
        {
            foreach (var cue in cues)
            {
                short[] pcm = UiSoundSynthesizer.Synthesize(pack, cue);
                short[] second = UiSoundSynthesizer.Synthesize(pack, cue);

                check(pcm.Length >= minSamples && pcm.Length <= maxSamples,
                    $"Pack {pack}/{cue} duration stays within 15-60 ms ({pcm.Length} samples)");

                int peak = 0;
                double sumSq = 0.0;
                for (int i = 0; i < pcm.Length; i++)
                {
                    int abs = Math.Abs((int)pcm[i]);
                    if (abs > peak) peak = abs;
                    double norm = pcm[i] / (double)short.MaxValue;
                    sumSq += norm * norm;
                }
                double rms = Math.Sqrt(sumSq / pcm.Length);

                check(peak > 3000 && peak <= 26_000,
                    $"Pack {pack}/{cue} peak amplitude is audible and non-clipping (peak={peak})");
                check(rms >= 0.015,
                    $"Pack {pack}/{cue} has non-silent energy (rms={rms:F4})");
                check(pcm[0] == 0 && pcm[^1] == 0,
                    $"Pack {pack}/{cue} starts and ends cleanly at zero to prevent clicks");
                check(pcm.SequenceEqual(second),
                    $"Pack {pack}/{cue} synthesis is deterministic");

                if (cue == UiSoundCue.Tap)
                {
                    string sig = $"{pcm.Length}:{pcm[pcm.Length / 4]}:{pcm[pcm.Length / 2]}";
                    tapHashes.Add(sig);
                }
            }
        }

        check(tapHashes.Count == UiSoundPackIds.BuiltIn.Length,
            "All 5 built-in sound packs produce distinct acoustic waveforms");

        // Unknown / custom pack IDs fall back cleanly to Soft Glass when synthesized directly.
        short[] fallback = UiSoundSynthesizer.Synthesize("unknown_pack", UiSoundCue.Tap);
        short[] softGlass = UiSoundSynthesizer.Synthesize(UiSoundPackIds.SoftGlass, UiSoundCue.Tap);
        check(fallback.SequenceEqual(softGlass), "Unknown pack ID falls back cleanly to soft_glass");
    }

    private static void CheckVolumeAndPitchScaling(Action<bool, string> check)
    {
        check(UiSoundSynthesizer.PerceptualGain(0.0) == 0.0
              && UiSoundSynthesizer.PerceptualGain(-0.5) == 0.0
              && UiSoundSynthesizer.PerceptualGain(double.NaN) == 0.0
              && Math.Abs(UiSoundSynthesizer.PerceptualGain(0.5) - 0.25) < 1e-9
              && Math.Abs(UiSoundSynthesizer.PerceptualGain(1.0) - 1.0) < 1e-9,
            "Perceptual volume curve maps [0..1] smoothly and clamps invalid values");

        short[] source = UiSoundSynthesizer.Synthesize(UiSoundPackIds.SoftGlass, UiSoundCue.Confirm);
        short[] dest = new short[source.Length + 256];

        // Muted volume must render exact silence.
        Array.Fill(dest, (short)1234);
        int silentCount = UiSoundSynthesizer.RenderScaledPcm(source, dest, volume: 0.0, pitchRatio: 1.0);
        check(silentCount == source.Length && dest.AsSpan(0, silentCount).ToArray().All(s => s == 0),
            "RenderScaledPcm produces exact silence when volume is 0");

        // Mid volume + pitch jitter up/down must stay bounded and non-clipping.
        int upCount = UiSoundSynthesizer.RenderScaledPcm(source, dest, volume: 0.55, pitchRatio: 1.02);
        int upPeak = dest.AsSpan(0, upCount).ToArray().Max(s => Math.Abs((int)s));
        int srcPeak = source.Max(s => Math.Abs((int)s));
        int expectedPeak = (int)Math.Round(srcPeak * 0.55 * 0.55);
        check(upCount < source.Length && Math.Abs(upPeak - expectedPeak) <= 450 && upPeak < short.MaxValue,
            $"Scaled +2% pitch buffer is shorter, non-clipping, and follows perceptual gain (peak={upPeak}, expected~{expectedPeak})");

        int downCount = UiSoundSynthesizer.RenderScaledPcm(source, dest, volume: 1.0, pitchRatio: 0.98);
        int downPeak = dest.AsSpan(0, downCount).ToArray().Max(s => Math.Abs((int)s));
        check(downCount > source.Length && downPeak <= 26_500,
            $"Scaled -2% pitch buffer is longer and stays well below clipping (peak={downPeak})");
    }

    private static void CheckThrottleAndPitchJitter(Action<bool, string> check)
    {
        const long ticksPerSecond = 1_000_000;
        var throttle = new UiSoundPlaybackThrottle(minIntervalMs: 40);

        check(throttle.TryAcquire(0, ticksPerSecond, bypassThrottle: false, out double p0)
              && p0 is >= 0.98 and <= 1.02,
            "First playback acquires immediately with pitch ratio within ±2%");

        check(!throttle.TryAcquire(10_000, ticksPerSecond, bypassThrottle: false, out _),
            "Playback 10 ms later is suppressed by 40 ms anti-spam throttle");

        check(!throttle.TryAcquire(39_000, ticksPerSecond, bypassThrottle: false, out _),
            "Playback 39 ms later is still suppressed by 40 ms anti-spam throttle");

        check(throttle.TryAcquire(40_000, ticksPerSecond, bypassThrottle: false, out double p1)
              && p1 is >= 0.98 and <= 1.02,
            "Playback at 40 ms boundary succeeds");

        check(throttle.TryAcquire(41_000, ticksPerSecond, bypassThrottle: true, out double pBypass)
              && pBypass is >= 0.98 and <= 1.02,
            "Audition preview can bypass the 40 ms throttle");

        double minP = double.MaxValue, maxP = double.MinValue;
        long t = 100_000;
        for (int i = 0; i < 500; i++)
        {
            t += 50_000;
            bool ok = throttle.TryAcquire(t, ticksPerSecond, bypassThrottle: false, out double p);
            if (!ok) { check(false, "Spaced acquisition should never throttle"); return; }
            if (p < minP) minP = p;
            if (p > maxP) maxP = p;
        }
        check(minP >= 0.98 && maxP <= 1.02 && (maxP - minP) > 0.02,
            $"Micro-pitch jitter stays strictly within [0.98, 1.02] and varies organically (min={minP:F4}, max={maxP:F4})");
    }

    private static void CheckCustomWavParserAndSafety(Action<bool, string> check)
    {
        // 1. Valid 16-bit mono 48 kHz PCM WAV
        short[] tone = UiSoundSynthesizer.Synthesize(UiSoundPackIds.Dewdrop, UiSoundCue.Tap);
        byte[] wav16Mono = BuildWav16(tone, sampleRate: 48_000, channels: 1);
        short[]? parsed16 = UiSoundWavLoader.TryParseWav(wav16Mono);
        check(parsed16 is not null && parsed16.Length == tone.Length && parsed16.Max(s => Math.Abs((int)s)) > 3000,
            "Valid 16-bit mono 48 kHz WAV parses cleanly");

        // 2. Valid 16-bit stereo 44.1 kHz WAV with odd-sized JUNK metadata chunk
        short[] stereo44 = new short[441 * 2]; // 10 ms stereo at 44.1 kHz
        for (int i = 0; i < 441; i++)
        {
            short v = (short)(Math.Sin(2.0 * Math.PI * 800.0 * i / 44_100.0) * 16_000);
            stereo44[i * 2] = v;
            stereo44[i * 2 + 1] = v;
        }
        byte[] wavStereoJunk = BuildWav16(stereo44, sampleRate: 44_100, channels: 2, insertOddJunkChunk: true);
        short[]? parsedStereo = UiSoundWavLoader.TryParseWav(wavStereoJunk);
        check(parsedStereo is not null && parsedStereo.Length is >= 475 and <= 485 && parsedStereo.Max(s => Math.Abs((int)s)) > 3000,
            $"Stereo 44.1 kHz WAV with odd-padded JUNK chunk downmixes and resamples cleanly to 48 kHz ({parsedStereo?.Length ?? 0} samples)");

        // 3. Valid 32-bit IEEE float WAV
        byte[] wavFloat = BuildWavFloat32(sampleRate: 48_000, frameCount: 960);
        short[]? parsedFloat = UiSoundWavLoader.TryParseWav(wavFloat);
        check(parsedFloat is not null && parsedFloat.Length == 960 && parsedFloat.Max(s => Math.Abs((int)s)) > 3000,
            "Valid 32-bit IEEE float WAV parses cleanly");

        // 4. Long low-rate 8-bit WAV (> 1.5 s) is safely capped to MaxOutputSamples with zero-ending fade-out
        byte[] wavLong8Bit = BuildWav8Bit(sampleRate: 8_000, frameCount: 24_000); // 3.0 seconds, only ~24 KB
        short[]? parsedCapped = UiSoundWavLoader.TryParseWav(wavLong8Bit);
        check(parsedCapped is not null && parsedCapped.Length == UiSoundWavLoader.MaxOutputSamples
              && parsedCapped[0] == 0 && parsedCapped[^1] == 0,
            "Overlong valid WAV is safely duration-capped to 1.5 s with click-free fade-out");

        // 5. Corrupt & hostile inputs must fail closed (return null, zero exceptions)
        check(UiSoundWavLoader.TryParseWav([]) is null, "Empty WAV buffer is rejected");
        check(UiSoundWavLoader.TryParseWav(new byte[43]) is null, "Undersized WAV buffer is rejected");
        check(UiSoundWavLoader.TryParseWav("NOT_A_WAV_FILE_AT_ALL_000000000000000000000000000"u8) is null,
            "Non-RIFF data is rejected");

        byte[] badTag = (byte[])wav16Mono.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badTag.AsSpan(20, 2), 2); // ADPCM
        check(UiSoundWavLoader.TryParseWav(badTag) is null, "Unsupported WAV format tag is rejected");

        byte[] badChannels = (byte[])wav16Mono.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badChannels.AsSpan(22, 2), 6); // 5.1 surround
        check(UiSoundWavLoader.TryParseWav(badChannels) is null, "Unsupported >2 channel WAV is rejected");

        byte[] badChunkLen = (byte[])wav16Mono.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badChunkLen.AsSpan(40, 4), uint.MaxValue);
        check(UiSoundWavLoader.TryParseWav(badChunkLen) is null, "Over-declared data chunk size is rejected");

        byte[] badRate = (byte[])wav16Mono.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badRate.AsSpan(24, 4), 100);
        check(UiSoundWavLoader.TryParseWav(badRate) is null, "Out-of-range sample rate is rejected");

        byte[] badAlign = (byte[])wav16Mono.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badAlign.AsSpan(32, 2), 7);
        check(UiSoundWavLoader.TryParseWav(badAlign) is null, "Mismatched blockAlign is rejected");

        // 6. Folder loading + size cap + missing/corrupt fallback
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-uisound-");
        try
        {
            File.WriteAllBytes(Path.Combine(tempDir.FullName, "tap.wav"), wav16Mono);
            File.WriteAllText(Path.Combine(tempDir.FullName, "back.wav"), "corrupt-not-wav");
            // Oversized > 1 MB confirm.wav must be rejected without allocating/crashing
            using (var fs = File.Create(Path.Combine(tempDir.FullName, "confirm.wav")))
                fs.SetLength(UiSoundWavLoader.MaxWavBytes + 16);

            check(UiSoundWavLoader.TryLoadFromFolder(tempDir.FullName, UiSoundCue.Tap) is { Length: > 0 },
                "Folder loader reads valid tap.wav");
            check(UiSoundWavLoader.TryLoadFromFolder(tempDir.FullName, UiSoundCue.Confirm) is null,
                "Folder loader rejects > 1 MB WAV file cleanly");
            check(UiSoundWavLoader.TryLoadFromFolder(tempDir.FullName, UiSoundCue.SoftBack) is null,
                "Folder loader rejects corrupt back.wav cleanly for soft_glass fallback");
            check(UiSoundWavLoader.TryLoadFromFolder("relative/not-rooted", UiSoundCue.Tap) is null,
                "Folder loader rejects non-rooted relative folder path");
        }
        finally
        {
            Directory.Delete(tempDir.FullName, recursive: true);
        }
    }

    private static void CheckSettingsPersistenceAndNormalization(Action<bool, string> check)
    {
        var tempDir = Directory.CreateTempSubdirectory("wallarchivist-uisound-prefs-");
        try
        {
            var defaults = AppearanceSettings.Read(tempDir.FullName);
            check(!defaults.UiSoundsEnabled
                  && defaults.UiSoundPack == UiSoundPackIds.SoftGlass
                  && Math.Abs(defaults.UiSoundVolume - 0.55) < 1e-6
                  && defaults.UiSoundCustomFolder == ""
                  && !defaults.CanPlayUiSounds,
                "UI sounds default OFF with soft_glass pack and 0.55 volume");

            // Legacy appearance.json without UI sound fields remains backward compatible.
            File.WriteAllText(Path.Combine(tempDir.FullName, AppearanceSettings.FileName), """{"scene":"winter"}""");
            var legacy = AppearanceSettings.Read(tempDir.FullName);
            check(legacy.Scene == "winter" && !legacy.UiSoundsEnabled
                  && legacy.UiSoundPack == UiSoundPackIds.SoftGlass
                  && Math.Abs(legacy.UiSoundVolume - 0.55) < 1e-6,
                "Legacy appearance.json loads cleanly with default UI sound settings");

            // Full round-trip
            var configured = defaults with
            {
                UiSoundsEnabled = true,
                UiSoundPack = UiSoundPackIds.Dewdrop,
                UiSoundVolume = 0.72,
                UiSoundCustomFolder = @"C:\CustomSounds"
            };
            configured.Save(tempDir.FullName);
            var reloaded = AppearanceSettings.Read(tempDir.FullName);
            check(reloaded == configured.Normalize() && reloaded.CanPlayUiSounds,
                "UI sound settings round-trip cleanly through appearance.json");

            // Low-Memory mode suppresses playback without overwriting user toggle.
            var lowMem = reloaded with { LowMemory = true };
            check(lowMem.UiSoundsEnabled && !lowMem.CanPlayUiSounds,
                "Low-Memory mode auto-mutes UI sounds while preserving saved preference");

            // Out-of-range and malformed inputs normalize cleanly.
            var invalid = new AppearanceSettings
            {
                UiSoundsEnabled = true,
                UiSoundPack = "does_not_exist",
                UiSoundVolume = double.NaN,
                UiSoundCustomFolder = "bad\0path"
            }.Normalize();
            check(invalid.UiSoundPack == UiSoundPackIds.SoftGlass
                  && Math.Abs(invalid.UiSoundVolume - 0.55) < 1e-6
                  && invalid.UiSoundCustomFolder == "",
                "Invalid pack, NaN volume, and control-char folder normalize safely");

            var clamped = new AppearanceSettings { UiSoundVolume = 9.9 }.Normalize();
            var clampedLow = new AppearanceSettings { UiSoundVolume = -2.0 }.Normalize();
            check(clamped.UiSoundVolume == 1.0 && clampedLow.UiSoundVolume == 0.0,
                "Volume clamps strictly to [0.0, 1.0]");
        }
        finally
        {
            Directory.Delete(tempDir.FullName, recursive: true);
        }
    }

    private static void CheckServiceLifecycleAndHeadlessSafety(Action<bool, string> check)
    {
        // Verify Win32 interop struct sizes match Windows SDK mmeapi.h exactly on x86/x64.
        int wfxSize = Marshal.SizeOf<UiSoundService.WaveFormatEx>();
        int hdrSize = Marshal.SizeOf<UiSoundService.WaveHdr>();
        check(wfxSize == 18 && hdrSize == (IntPtr.Size == 8 ? 48 : 32),
            $"Win32 waveOut struct layouts match ABI (WaveFormatEx={wfxSize}, WaveHdr={hdrSize})");

        using var service = new UiSoundService();

        // 1. Disabled by default: 0 voices, 0 cached clips, zero throws.
        service.Play(UiSoundCue.Tap);
        service.Play(UiSoundCue.Confirm);
        service.PlayPreviewPair();
        check(!service.IsAudible && service.OpenVoiceCount == 0 && service.CachedClipCount == 0,
            "Disabled UiSoundService allocates 0 audio handles and 0 cached PCM clips");

        // 2. Low-Memory mode: auto-muted, 0 voices, 0 cached clips.
        service.Configure(enabled: true, lowMemory: true, UiSoundPackIds.SoftGlass, 0.55, "");
        service.Play(UiSoundCue.Tap);
        check(!service.IsAudible && service.OpenVoiceCount == 0 && service.CachedClipCount == 0,
            "Low-Memory mode keeps UiSoundService silent with 0 handles and 0 cached clips");

        // 3. Enabled with volume 0: silent, 0 voices, 0 cached clips.
        service.Configure(enabled: true, lowMemory: false, UiSoundPackIds.SoftGlass, 0.0, "");
        service.Play(UiSoundCue.Tap);
        check(!service.IsAudible && service.OpenVoiceCount == 0 && service.CachedClipCount == 0,
            "Zero volume allocates 0 handles and 0 cached clips");

        // 4. Live enable (ultra-quiet 0.005 so test runs stay silent on desktop speakers) -> zero throws even headless,
        //    and explicit ReleaseResourcesImmediate / disable / Dispose releases all handles & cache cleanly.
        service.Configure(enabled: true, lowMemory: false, UiSoundPackIds.SoftWood, 0.005, "");
        check(service.IsAudible, "Enabled service reports IsAudible");
        service.PlayPreviewCue(UiSoundCue.Tap);
        service.PlayPreviewCue(UiSoundCue.SoftBack);
        Thread.Sleep(90); // Allow ThreadPool worker to process without flaking on busy CI
        service.ReleaseResourcesImmediate();
        check(service.OpenVoiceCount == 0 && service.CachedClipCount == 0,
            "ReleaseResourcesImmediate closes all waveOut handles and clears cached PCM buffers");

        // 5. Toggling OFF immediately clears state and prevents new playback.
        service.Configure(enabled: false, lowMemory: false, UiSoundPackIds.SoftWood, 0.55, "");
        service.Play(UiSoundCue.Confirm);
        Thread.Sleep(30);
        check(!service.IsAudible && service.OpenVoiceCount == 0 && service.CachedClipCount == 0,
            "Toggling UI sounds OFF leaves 0 handles and 0 cached clips");

        // 6. Zero-allocation hot-path verification (disabled Play, RenderScaledPcm, TryAcquire).
        service.Configure(enabled: false, lowMemory: false, UiSoundPackIds.SoftGlass, 0.55, "");
        service.Play(UiSoundCue.Tap); // warm-up JIT
        long allocBeforeDisabled = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) service.Play(UiSoundCue.Tap);
        long allocDisabled = GC.GetAllocatedBytesForCurrentThread() - allocBeforeDisabled;
        check(allocDisabled == 0, $"Disabled click hot path allocates 0 bytes over 1000 calls (allocated={allocDisabled})");

        short[] src = UiSoundSynthesizer.Synthesize(UiSoundPackIds.SoftGlass, UiSoundCue.Tap);
        short[] dst = new short[src.Length + 128];
        _ = UiSoundSynthesizer.RenderScaledPcm(src, dst, 0.55, 1.01); // warm-up JIT
        long allocBeforeRender = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) _ = UiSoundSynthesizer.RenderScaledPcm(src, dst, 0.55, 1.01);
        long allocRender = GC.GetAllocatedBytesForCurrentThread() - allocBeforeRender;
        check(allocRender == 0, $"RenderScaledPcm hot path allocates 0 bytes over 100 calls (allocated={allocRender})");

        var fastThrottle = new UiSoundPlaybackThrottle(40);
        fastThrottle.TryAcquire(100_000, 1_000_000, false, out _); // warm-up JIT
        long allocBeforeThrottle = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) fastThrottle.TryAcquire(100_000 + i * 50_000L, 1_000_000, false, out _);
        long allocThrottle = GC.GetAllocatedBytesForCurrentThread() - allocBeforeThrottle;
        check(allocThrottle == 0, $"Throttle + pitch jitter hot path allocates 0 bytes over 1000 calls (allocated={allocThrottle})");

        // 7. Dispose is idempotent and post-dispose Play is a safe no-op.
        service.Dispose();
        service.Dispose();
        service.Play(UiSoundCue.Tap);
        check(!service.IsAudible && service.OpenVoiceCount == 0 && service.CachedClipCount == 0,
            "Disposed UiSoundService safely ignores subsequent calls with 0 leaked resources");
    }

    // ---- Test WAV builders ----

    private static byte[] BuildWav16(short[] interleavedSamples, int sampleRate, ushort channels, bool insertOddJunkChunk = false)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        int dataBytes = interleavedSamples.Length * sizeof(short);
        int junkTotal = insertOddJunkChunk ? (8 + 5 + 1) : 0; // "JUNK" + size(5) + 5 bytes + 1 pad byte
        int riffSize = 4 + (8 + 16) + junkTotal + (8 + dataBytes);

        bw.Write("RIFF"u8);
        bw.Write(riffSize);
        bw.Write("WAVE"u8);

        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((ushort)1); // PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * 2);
        bw.Write((ushort)(channels * 2));
        bw.Write((ushort)16);

        if (insertOddJunkChunk)
        {
            bw.Write("JUNK"u8);
            bw.Write(5);
            bw.Write(new byte[] { 1, 2, 3, 4, 5, 0 }); // 5 payload + 1 padding byte
        }

        bw.Write("data"u8);
        bw.Write(dataBytes);
        foreach (short s in interleavedSamples) bw.Write(s);
        return ms.ToArray();
    }

    private static byte[] BuildWavFloat32(int sampleRate, int frameCount)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        int dataBytes = frameCount * sizeof(float);
        bw.Write("RIFF"u8);
        bw.Write(4 + 24 + 8 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((ushort)3); // IEEE float
        bw.Write((ushort)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 4);
        bw.Write((ushort)4);
        bw.Write((ushort)32);
        bw.Write("data"u8);
        bw.Write(dataBytes);
        for (int i = 0; i < frameCount; i++)
            bw.Write((float)(Math.Sin(2.0 * Math.PI * 600.0 * i / sampleRate) * 0.5));
        return ms.ToArray();
    }

    private static byte[] BuildWav8Bit(int sampleRate, int frameCount)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write("RIFF"u8);
        bw.Write(4 + 24 + 8 + frameCount);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((ushort)1); // PCM
        bw.Write((ushort)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate);
        bw.Write((ushort)1);
        bw.Write((ushort)8);
        bw.Write("data"u8);
        bw.Write(frameCount);
        for (int i = 0; i < frameCount; i++)
        {
            double v = Math.Sin(2.0 * Math.PI * 440.0 * i / sampleRate) * 0.5;
            bw.Write((byte)Math.Clamp((int)Math.Round(128 + v * 127), 0, 255));
        }
        return ms.ToArray();
    }
}
