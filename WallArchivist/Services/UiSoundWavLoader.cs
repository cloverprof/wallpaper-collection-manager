using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;

namespace WallArchivist.Services;

/// <summary>
/// Safely loads and validates optional user-supplied PCM WAV clips (tap.wav, confirm.wav, back.wav)
/// from a custom folder, converting valid audio into canonical 48 kHz 16-bit mono PCM.
/// Any missing, oversized, unsupported, or corrupt file returns null so the caller falls back cleanly.
/// </summary>
internal static class UiSoundWavLoader
{
    internal const int MaxWavBytes = 1 * 1024 * 1024;
    internal const int MaxOutputSamples = UiSoundSynthesizer.SampleRate * 3 / 2; // 1.5 s hard cap
    private const ushort FormatPcm = 1;
    private const ushort FormatIeeeFloat = 3;
    private const ushort FormatExtensible = 0xFFFE;

    internal static string FileNameFor(UiSoundCue cue) => cue switch
    {
        UiSoundCue.Tap => "tap.wav",
        UiSoundCue.Confirm => "confirm.wav",
        UiSoundCue.SoftBack => "back.wav",
        _ => "tap.wav"
    };

    internal static short[]? TryLoadFromFolder(string? folder, UiSoundCue cue)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            string trimmed = folder.Trim();
            if (!Path.IsPathRooted(trimmed) || !Directory.Exists(trimmed)) return null;
            string path = Path.Combine(trimmed, FileNameFor(cue));
            if (!File.Exists(path)) return null;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length < 44 || stream.Length > MaxWavBytes) return null;

            int length = (int)stream.Length;
            byte[] rented = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                int totalRead = 0;
                while (totalRead < length)
                {
                    int read = stream.Read(rented, totalRead, length - totalRead);
                    if (read <= 0) return null;
                    totalRead += read;
                }
                return TryParseWav(rented.AsSpan(0, length));
            }
            finally { ArrayPool<byte>.Shared.Return(rented); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Custom UI sound load skipped: {ex.Message}");
            return null;
        }
    }

    internal static short[]? TryParseWav(ReadOnlySpan<byte> data)
    {
        if (data.Length < 44 || data.Length > MaxWavBytes) return null;

        // Verify RIFF / WAVE magic header.
        if (data[0] != (byte)'R' || data[1] != (byte)'I' || data[2] != (byte)'F' || data[3] != (byte)'F') return null;
        if (data[8] != (byte)'W' || data[9] != (byte)'A' || data[10] != (byte)'V' || data[11] != (byte)'E') return null;

        bool hasFmt = false;
        ushort formatTag = 0;
        ushort channels = 0;
        int sampleRate = 0;
        ushort blockAlign = 0;
        ushort bitsPerSample = 0;

        int dataOffset = -1;
        int dataSize = 0;

        int offset = 12;
        while (offset + 8 <= data.Length)
        {
            uint chunkId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
            uint rawChunkSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4));
            offset += 8;

            long available = data.Length - offset;
            if (rawChunkSize > (uint)available)
            {
                // Reject truncated fmt chunk; for a slightly over-declared trailing data chunk, reject strictly for safety.
                return null;
            }

            int chunkSize = (int)rawChunkSize;
            const uint FmtChunkId = 0x20746D66u;  // "fmt "
            const uint DataChunkId = 0x61746164u; // "data"

            if (chunkId == FmtChunkId)
            {
                if (chunkSize < 16) return null;
                var fmt = data.Slice(offset, chunkSize);
                formatTag = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(0, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(2, 2));
                uint rate = BinaryPrimitives.ReadUInt32LittleEndian(fmt.Slice(4, 4));
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(12, 2));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(14, 2));

                if (formatTag == FormatExtensible)
                {
                    if (chunkSize < 40) return null;
                    ushort subFormat = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(24, 2));
                    // Verify standard KSDATAFORMAT_SUBTYPE_PCM / IEEE_FLOAT GUID tail.
                    if (!HasStandardSubFormatGuidTail(fmt.Slice(26, 14))) return null;
                    formatTag = subFormat;
                }

                if (rate < 8_000 || rate > 192_000) return null;
                sampleRate = (int)rate;
                hasFmt = true;
            }
            else if (chunkId == DataChunkId)
            {
                dataOffset = offset;
                dataSize = chunkSize;
                if (hasFmt) break;
            }

            // RIFF chunks are word-aligned (odd chunk sizes have 1 padding byte).
            long nextOffset = (long)offset + chunkSize + (chunkSize & 1);
            if (nextOffset > data.Length) break;
            offset = (int)nextOffset;
        }

        if (!hasFmt || dataOffset < 0 || dataSize <= 0) return null;
        if (channels is < 1 or > 2) return null;

        bool isPcm = formatTag == FormatPcm && bitsPerSample is 8 or 16 or 24 or 32;
        bool isFloat = formatTag == FormatIeeeFloat && bitsPerSample == 32;
        if (!isPcm && !isFloat) return null;

        int bytesPerSample = bitsPerSample / 8;
        int expectedBlockAlign = channels * bytesPerSample;
        if (blockAlign != expectedBlockAlign || blockAlign <= 0) return null;

        int frameCount = dataSize / blockAlign;
        if (frameCount <= 0) return null;

        var pcmData = data.Slice(dataOffset, frameCount * blockAlign);
        return DecodeAndResampleToMono48k(pcmData, frameCount, channels, sampleRate, bytesPerSample, isFloat);
    }

    private static bool HasStandardSubFormatGuidTail(ReadOnlySpan<byte> tail14)
    {
        // Standard WAVE_FORMAT_EXTENSIBLE tail after 2-byte format tag:
        // 00 00  00 00  10 00  80 00  00 AA  00 38  9B 71
        ReadOnlySpan<byte> expected = [0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71];
        return tail14.SequenceEqual(expected);
    }

    private static short[]? DecodeAndResampleToMono48k(
        ReadOnlySpan<byte> pcmData, int frameCount, int channels, int sampleRate, int bytesPerSample, bool isFloat)
    {
        double ratio = sampleRate / (double)UiSoundSynthesizer.SampleRate;
        long estimatedOut = (long)Math.Round(frameCount / ratio);
        if (estimatedOut <= 0) return null;

        bool truncated = estimatedOut > MaxOutputSamples;
        int outCount = (int)Math.Min(estimatedOut, MaxOutputSamples);
        int maxNeededSourceFrames = Math.Min(frameCount, (int)Math.Ceiling(outCount * ratio) + 2);

        short[] output = new short[outCount];
        int stride = channels * bytesPerSample;
        if (sampleRate == UiSoundSynthesizer.SampleRate)
        {
            // Fast path: 48 kHz WAV writes directly into output with zero intermediate float[] buffer.
            for (int f = 0; f < outCount; f++)
            {
                int frameOffset = f * stride;
                float sum = 0f;
                for (int c = 0; c < channels; c++)
                    sum += ReadNormalizedSample(pcmData.Slice(frameOffset + c * bytesPerSample, bytesPerSample), bytesPerSample, isFloat);
                output[f] = FloatToInt16(sum / channels);
            }
        }
        else
        {
            float[] rentedMono = ArrayPool<float>.Shared.Rent(maxNeededSourceFrames);
            try
            {
                for (int f = 0; f < maxNeededSourceFrames; f++)
                {
                    int frameOffset = f * stride;
                    float sum = 0f;
                    for (int c = 0; c < channels; c++)
                        sum += ReadNormalizedSample(pcmData.Slice(frameOffset + c * bytesPerSample, bytesPerSample), bytesPerSample, isFloat);
                    rentedMono[f] = sum / channels;
                }

                int lastSrc = maxNeededSourceFrames - 1;
                for (int i = 0; i < outCount; i++)
                {
                    double srcPos = i * ratio;
                    int idx = (int)srcPos;
                    float sample;
                    if (idx >= lastSrc)
                    {
                        sample = rentedMono[lastSrc];
                    }
                    else
                    {
                        float frac = (float)(srcPos - idx);
                        sample = rentedMono[idx] + (rentedMono[idx + 1] - rentedMono[idx]) * frac;
                    }
                    output[i] = FloatToInt16(sample);
                }
            }
            finally { ArrayPool<float>.Shared.Return(rentedMono); }
        }

        // Apply subtle 1 ms de-click edge ramps (and 10 ms fade-out if duration was capped).
        int fadeIn = Math.Min(outCount / 4, UiSoundSynthesizer.SampleRate / 1000);
        for (int i = 0; i < fadeIn; i++)
        {
            double w = i / (double)Math.Max(1, fadeIn);
            output[i] = (short)Math.Round(output[i] * w);
        }

        int fadeOut = Math.Min(outCount / 3, truncated ? UiSoundSynthesizer.SampleRate / 100 : UiSoundSynthesizer.SampleRate / 1000);
        for (int i = 0; i < fadeOut; i++)
        {
            int idx = outCount - fadeOut + i;
            double w = 1.0 - (i + 1) / (double)fadeOut;
            output[idx] = (short)Math.Round(output[idx] * w);
        }
        output[0] = 0;
        output[outCount - 1] = 0;
        return output;
    }

    private static float ReadNormalizedSample(ReadOnlySpan<byte> sample, int bytesPerSample, bool isFloat)
    {
        if (isFloat)
        {
            float value = BinaryPrimitives.ReadSingleLittleEndian(sample);
            return float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0f;
        }

        return bytesPerSample switch
        {
            1 => (sample[0] - 128) / 128f,
            2 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f,
            3 => ReadInt24(sample) / 8388608f,
            4 => (float)(BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648.0),
            _ => 0f
        };
    }

    private static int ReadInt24(ReadOnlySpan<byte> s)
    {
        int raw = s[0] | (s[1] << 8) | (s[2] << 16);
        if ((raw & 0x800000) != 0) raw |= unchecked((int)0xFF000000);
        return raw;
    }

    private static short FloatToInt16(float value)
    {
        float clamped = float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0f;
        return (short)Math.Round(clamped * short.MaxValue);
    }
}
