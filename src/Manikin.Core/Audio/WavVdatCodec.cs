using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Manikin.Core.Audio;

public enum WavAudioFormat : ushort
{
    Pcm = 1,
    IeeeFloat = 3,
    Extensible = 0xFFFE
}

public enum VoiceDurationAlignMode
{
    /// <summary>Keep the replacement audio's natural duration and preserve VDAT verbatim.</summary>
    PreserveExact = 0,

    /// <summary>Keep the replacement audio's natural duration and proportionally scale VDAT timestamps to fit.</summary>
    TimeScaleVdat = 1,

    /// <summary>Pad with silence or safely fade-out/trim the replacement audio to match the vanilla reference duration.</summary>
    PadOrTrimToReference = 2
}

public sealed record WavCuePoint(
    uint Id,
    uint Position,
    uint DataChunkId,
    uint ChunkStart,
    uint BlockStart,
    uint SampleOffset);

public sealed class WavFileData
{
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public int BitsPerSample { get; init; }
    public WavAudioFormat SourceFormat { get; init; }

    /// <summary>Normalized [-1, 1] interleaved floating-point samples (length = FrameCount * Channels).</summary>
    public float[] InterleavedSamples { get; init; } = [];

    /// <summary>Raw Valve VDAT lip-sync chunk bytes (if present in the RIFF container).</summary>
    public byte[]? VdatChunk { get; init; }

    /// <summary>Optional RIFF cue points (loop/sync markers).</summary>
    public List<WavCuePoint> CuePoints { get; init; } = [];

    public int FrameCount => Channels > 0 ? InterleavedSamples.Length / Channels : 0;
    public double DurationSeconds => SampleRate > 0 ? (double)FrameCount / SampleRate : 0.0;
    public bool HasVdat => VdatChunk is { Length: > 0 };
}

public sealed class WavConversionOptions
{
    /// <summary>Target sample rate in Hz. L4D2 survivor voice lines use 44100 Hz (or 22050 Hz for select vanilla lines).</summary>
    public int TargetSampleRate { get; init; } = 44100;

    /// <summary>Target duration alignment strategy relative to a vanilla reference clip.</summary>
    public VoiceDurationAlignMode DurationAlignMode { get; init; } = VoiceDurationAlignMode.TimeScaleVdat;

    /// <summary>Optional target duration in seconds (used by PadOrTrimToReference or VDAT time-scaling).</summary>
    public double? ReferenceDurationSeconds { get; init; }

    /// <summary>Optional donor Valve VDAT chunk bytes (overrides the source WAV's VDAT if provided).</summary>
    public byte[]? DonorVdatChunk { get; init; }

    /// <summary>Optional donor RIFF cue points (overrides the source WAV's cue points if provided).</summary>
    public IReadOnlyList<WavCuePoint>? DonorCuePoints { get; init; }

    /// <summary>Peak normalization ceiling (0..1) if > 0; default 0 disables gain changes.</summary>
    public float NormalizePeak { get; init; }
}

public sealed class WavConversionResult
{
    public required byte[] WavBytes { get; init; }
    public int SampleRate { get; init; }
    public int Channels { get; init; } = 1;
    public int BitsPerSample { get; init; } = 16;
    public int SampleCount { get; init; }
    public int DataChunkOffset { get; init; }
    public int DataChunkSize { get; init; }
    public double DurationSeconds => SampleRate > 0 ? (double)SampleCount / SampleRate : 0.0;
    public byte[]? PreservedVdatChunk { get; init; }
    public bool HasVdat => PreservedVdatChunk is { Length: > 0 };
    public int VdatPhonemeCount { get; init; }
    public int LoopStartSample { get; init; } = -1;
}

/// <summary>
/// Pure C# RIFF/WAVE + Valve <c>VDAT</c> lip-sync chunk codec and resampler for Left 4 Dead 2 survivor voice packs.
/// Supports PCM8/PCM16/PCM24/PCM32/IEEE-Float32/Float64 and <c>WAVE_FORMAT_EXTENSIBLE</c> inputs, downmixes to mono,
/// resamples cleanly to L4D2-compliant 16-bit PCM (44100/22050/11025 Hz), and preserves or time-scales Valve <c>VDAT</c>
/// phoneme choreography chunks so survivor facial lip-sync continues working in-game.
/// </summary>
public static partial class WavVdatCodec
{
    public static readonly int[] SupportedL4d2SampleRates = [11025, 22050, 44100];

    [GeneratedRegex(@"^(\s*WORD\s+\S+\s+)([+-]?\d+(?:\.\d+)?)(\s+)([+-]?\d+(?:\.\d+)?)(\s*)$", RegexOptions.Compiled)]
    private static partial Regex VdatWordLineRegex();

    [GeneratedRegex(@"^(\s*\d+\s+\S+\s+)([+-]?\d+(?:\.\d+)?)(\s+)([+-]?\d+(?:\.\d+)?)(\s+[+-]?\d+(?:\.\d+)?)(\s*)$", RegexOptions.Compiled)]
    private static partial Regex VdatPhonemeLineRegex();

    [GeneratedRegex(@"^(\s*)([+-]?\d+(?:\.\d+)?)(\s+[+-]?\d+(?:\.\d+)?)(\s*)$", RegexOptions.Compiled)]
    private static partial Regex VdatEmphasisLineRegex();

    /// <summary>
    /// Parses a RIFF/WAVE buffer including its audio samples, optional <c>cue </c> markers,
    /// and optional Valve <c>VDAT</c> lip-sync chunk.
    /// </summary>
    public static WavFileData Parse(ReadOnlySpan<byte> wavBytes)
    {
        if (wavBytes.Length < 12)
            throw new InvalidDataException("WAV buffer is too short to contain a RIFF header.");

        if (!wavBytes[0..4].SequenceEqual("RIFF"u8) || !wavBytes[8..12].SequenceEqual("WAVE"u8))
            throw new InvalidDataException("Invalid RIFF/WAVE header signature.");

        bool foundFmt = false;
        bool foundData = false;
        WavAudioFormat audioFormat = WavAudioFormat.Pcm;
        int channels = 0;
        int sampleRate = 0;
        int bitsPerSample = 0;
        ReadOnlySpan<byte> rawAudio = default;
        byte[]? vdatChunk = null;
        var cuePoints = new List<WavCuePoint>();

        int offset = 12;
        while (offset + 8 <= wavBytes.Length)
        {
            ReadOnlySpan<byte> chunkId = wavBytes.Slice(offset, 4);
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.Slice(offset + 4, 4));
            int payloadStart = offset + 8;
            int available = wavBytes.Length - payloadStart;
            int actualSize = (int)Math.Min(chunkSize, (uint)Math.Max(0, available));
            ReadOnlySpan<byte> payload = wavBytes.Slice(payloadStart, actualSize);

            if (chunkId.SequenceEqual("fmt "u8))
            {
                if (payload.Length < 16)
                    throw new InvalidDataException("WAV fmt chunk is truncated.");

                ushort fmtTag = BinaryPrimitives.ReadUInt16LittleEndian(payload[0..2]);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(payload[2..4]);
                sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload[4..8]);
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(payload[14..16]);

                if (fmtTag == (ushort)WavAudioFormat.Extensible && payload.Length >= 40)
                {
                    ushort subFormatTag = BinaryPrimitives.ReadUInt16LittleEndian(payload[24..26]);
                    audioFormat = (WavAudioFormat)subFormatTag;
                }
                else
                {
                    audioFormat = (WavAudioFormat)fmtTag;
                }

                if (channels <= 0 || sampleRate <= 0 || bitsPerSample <= 0)
                    throw new InvalidDataException($"Invalid WAV fmt parameters: {channels}ch, {sampleRate}Hz, {bitsPerSample}-bit.");

                foundFmt = true;
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                rawAudio = payload;
                foundData = true;
            }
            else if (chunkId.SequenceEqual("VDAT"u8))
            {
                vdatChunk = payload.ToArray();
            }
            else if (chunkId.SequenceEqual("cue "u8) && payload.Length >= 4)
            {
                uint count = BinaryPrimitives.ReadUInt32LittleEndian(payload[0..4]);
                int cueOff = 4;
                for (uint i = 0; i < count && cueOff + 24 <= payload.Length; i++, cueOff += 24)
                {
                    cuePoints.Add(new WavCuePoint(
                        Id: BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(cueOff, 4)),
                        Position: BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(cueOff + 4, 4)),
                        DataChunkId: BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(cueOff + 8, 4)),
                        ChunkStart: BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(cueOff + 12, 4)),
                        BlockStart: BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(cueOff + 16, 4)),
                        SampleOffset: BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(cueOff + 20, 4))));
                }
            }

            // RIFF chunks are word-aligned (padded to even byte boundary)
            long next = (long)payloadStart + chunkSize + (chunkSize & 1u);
            if (next <= offset || next > wavBytes.Length)
                break;
            offset = (int)next;
        }

        if (!foundFmt)
            throw new InvalidDataException("WAV file is missing required 'fmt ' chunk.");
        if (!foundData)
            throw new InvalidDataException("WAV file is missing required 'data' chunk.");

        float[] samples = DecodeSamplesToFloat(rawAudio, audioFormat, bitsPerSample, channels);
        return new WavFileData
        {
            SampleRate = sampleRate,
            Channels = channels,
            BitsPerSample = bitsPerSample,
            SourceFormat = audioFormat,
            InterleavedSamples = samples,
            VdatChunk = vdatChunk,
            CuePoints = cuePoints
        };
    }

    /// <summary>
    /// Converts any parsed WAV into an L4D2-compliant 16-bit PCM Mono WAV at the requested sample rate,
    /// preserving or time-scaling Valve <c>VDAT</c> lip-sync metadata and <c>cue </c> markers.
    /// </summary>
    public static WavConversionResult ConvertForL4d2(WavFileData source, WavConversionOptions? options = null)
    {
        options ??= new WavConversionOptions();
        int targetRate = SnapToValidL4d2SampleRate(options.TargetSampleRate);

        // 1. Downmix to mono
        float[] mono = DownmixToMono(source.InterleavedSamples, source.Channels);

        // 2. Resample to target L4D2 sample rate (44100 / 22050 / 11025 Hz)
        float[] resampled = source.SampleRate == targetRate
            ? mono
            : ResampleLanczos3(mono, source.SampleRate, targetRate);

        // 3. Optional peak normalization
        if (options.NormalizePeak > 0f && options.NormalizePeak <= 1f && resampled.Length > 0)
        {
            float maxAbs = 0f;
            for (int i = 0; i < resampled.Length; i++)
            {
                float a = MathF.Abs(resampled[i]);
                if (a > maxAbs) maxAbs = a;
            }
            if (maxAbs > 1e-5f)
            {
                float gain = options.NormalizePeak / maxAbs;
                for (int i = 0; i < resampled.Length; i++)
                    resampled[i] *= gain;
            }
        }

        // 4. Optional duration alignment to vanilla reference
        double naturalDuration = targetRate > 0 ? (double)resampled.Length / targetRate : 0.0;
        if (options.DurationAlignMode == VoiceDurationAlignMode.PadOrTrimToReference &&
            options.ReferenceDurationSeconds is > 0.0)
        {
            int targetSamples = Math.Max(1, (int)Math.Round(options.ReferenceDurationSeconds.Value * targetRate));
            resampled = PadOrTrimSamples(resampled, targetSamples, targetRate);
        }

        double finalDuration = targetRate > 0 ? (double)resampled.Length / targetRate : 0.0;

        // 5. Preserve or time-scale Valve VDAT lip-sync chunk
        byte[]? rawVdat = options.DonorVdatChunk is { Length: > 0 }
            ? options.DonorVdatChunk
            : source.VdatChunk;

        byte[]? finalVdat = rawVdat;
        if (rawVdat is { Length: > 0 } &&
            options.DurationAlignMode == VoiceDurationAlignMode.TimeScaleVdat)
        {
            double refDur = options.ReferenceDurationSeconds is > 0.0
                ? options.ReferenceDurationSeconds.Value
                : (source.DurationSeconds > 0.0 ? source.DurationSeconds : naturalDuration);

            if (refDur > 1e-5 && finalDuration > 1e-5 && Math.Abs(finalDuration - refDur) > 1e-4)
            {
                finalVdat = ScalePlaintextVdatTimestamps(rawVdat, refDur, finalDuration);
            }
        }

        int phonemeCount = finalVdat is { Length: > 0 } ? CountVdatPhonemes(finalVdat) : 0;

        // 6. Scale cue points to target sample rate
        var sourceCues = options.DonorCuePoints ?? source.CuePoints;
        List<WavCuePoint>? scaledCues = null;
        int loopStartSample = -1;
        if (sourceCues.Count > 0 && source.SampleRate > 0)
        {
            double rateRatio = (double)targetRate / source.SampleRate;
            scaledCues = new List<WavCuePoint>(sourceCues.Count);
            foreach (var c in sourceCues)
            {
                uint scaledOffset = (uint)Math.Clamp(Math.Round(c.SampleOffset * rateRatio), 0, Math.Max(0, resampled.Length - 1));
                uint scaledPos = (uint)Math.Clamp(Math.Round(c.Position * rateRatio), 0, Math.Max(0, resampled.Length - 1));
                scaledCues.Add(c with { Position = scaledPos, SampleOffset = scaledOffset });
                if (loopStartSample < 0)
                    loopStartSample = (int)scaledOffset;
            }
        }

        // 7. Encode PCM16 Mono RIFF/WAVE + optional cue + trailing VDAT
        byte[] encoded = EncodePcm16MonoWav(resampled, targetRate, finalVdat, scaledCues, out int dataOffset, out int dataSize);

        return new WavConversionResult
        {
            WavBytes = encoded,
            SampleRate = targetRate,
            Channels = 1,
            BitsPerSample = 16,
            SampleCount = resampled.Length,
            DataChunkOffset = dataOffset,
            DataChunkSize = dataSize,
            PreservedVdatChunk = finalVdat,
            VdatPhonemeCount = phonemeCount,
            LoopStartSample = loopStartSample
        };
    }

    /// <summary>
    /// Encodes mono floating-point samples into a valid RIFF/WAVE 16-bit PCM Mono file,
    /// optionally embedding <c>cue </c> and Valve <c>VDAT</c> chunks.
    /// </summary>
    public static byte[] EncodePcm16MonoWav(
        ReadOnlySpan<float> monoSamples,
        int sampleRate,
        byte[]? vdatChunk,
        IReadOnlyList<WavCuePoint>? cuePoints,
        out int dataPayloadOffset,
        out int dataPayloadSize)
    {
        int sampleCount = monoSamples.Length;
        dataPayloadSize = sampleCount * 2;
        int dataPad = dataPayloadSize & 1;

        int cueChunkPayloadSize = cuePoints is { Count: > 0 } ? 4 + cuePoints.Count * 24 : 0;
        int cueChunkTotalSize = cueChunkPayloadSize > 0 ? 8 + cueChunkPayloadSize : 0;

        int vdatPayloadSize = vdatChunk is { Length: > 0 } ? vdatChunk.Length : 0;
        int vdatPad = vdatPayloadSize & 1;
        int vdatChunkTotalSize = vdatPayloadSize > 0 ? 8 + vdatPayloadSize + vdatPad : 0;

        // RIFF header (12) + fmt chunk (24) + data header (8) + data + pad + cue + vdat
        int totalSize = 12 + 24 + 8 + dataPayloadSize + dataPad + cueChunkTotalSize + vdatChunkTotalSize;
        byte[] output = new byte[totalSize];
        Span<byte> span = output;

        // RIFF header
        "RIFF"u8.CopyTo(span[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], (uint)(totalSize - 8));
        "WAVE"u8.CopyTo(span[8..12]);

        // fmt chunk (16 bytes, PCM16 Mono)
        "fmt "u8.CopyTo(span[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..20], 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..22], (ushort)WavAudioFormat.Pcm);
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..24], 1); // Mono
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..28], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..32], (uint)(sampleRate * 2)); // ByteRate
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..34], 2); // BlockAlign
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..36], 16); // BitsPerSample

        // data chunk
        "data"u8.CopyTo(span[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..44], (uint)dataPayloadSize);
        dataPayloadOffset = 44;

        int pos = dataPayloadOffset;
        for (int i = 0; i < sampleCount; i++)
        {
            float clamped = Math.Clamp(monoSamples[i], -1f, 1f);
            short pcm = clamped >= 1f
                ? short.MaxValue
                : (short)MathF.Round(clamped * 32767f);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(pos, 2), pcm);
            pos += 2;
        }
        pos += dataPad;

        // Optional cue chunk
        if (cuePoints is { Count: > 0 })
        {
            "cue "u8.CopyTo(span.Slice(pos, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 4, 4), (uint)cueChunkPayloadSize);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 8, 4), (uint)cuePoints.Count);
            pos += 12;
            foreach (var c in cuePoints)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos, 4), c.Id);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 4, 4), c.Position);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 8, 4), c.DataChunkId);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 12, 4), c.ChunkStart);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 16, 4), c.BlockStart);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 20, 4), c.SampleOffset);
                pos += 24;
            }
        }

        // Optional Valve VDAT lip-sync chunk
        if (vdatChunk is { Length: > 0 })
        {
            "VDAT"u8.CopyTo(span.Slice(pos, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos + 4, 4), (uint)vdatChunk.Length);
            vdatChunk.CopyTo(span.Slice(pos + 8, vdatChunk.Length));
        }

        return output;
    }

    /// <summary>
    /// Scales all WORD, phoneme, and EMPHASIS timestamps inside a plaintext Valve <c>VDAT</c> chunk
    /// from <paramref name="oldDurationSeconds"/> to <paramref name="newDurationSeconds"/>.
    /// Non-plaintext/binary VDAT blocks are returned untouched.
    /// </summary>
    public static byte[] ScalePlaintextVdatTimestamps(
        byte[] vdatBytes,
        double oldDurationSeconds,
        double newDurationSeconds)
    {
        if (vdatBytes.Length == 0 || oldDurationSeconds <= 1e-6 || newDurationSeconds <= 1e-6)
            return vdatBytes;

        if (!IsPlaintextVdat(vdatBytes))
            return vdatBytes;

        double scale = newDurationSeconds / oldDurationSeconds;
        bool hadNullTerminator = vdatBytes[^1] == 0;
        string text = Encoding.ASCII.GetString(vdatBytes, 0, hadNullTerminator ? vdatBytes.Length - 1 : vdatBytes.Length);
        string lineEnding = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        var sb = new StringBuilder(text.Length + 64);
        bool inEmphasis = false;
        int emphasisDepth = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            string trimmed = line.Trim();

            if (trimmed.Equals("EMPHASIS", StringComparison.OrdinalIgnoreCase))
            {
                inEmphasis = true;
                emphasisDepth = 0;
            }
            else if (inEmphasis)
            {
                if (trimmed == "{") emphasisDepth++;
                else if (trimmed == "}")
                {
                    emphasisDepth--;
                    if (emphasisDepth <= 0) inEmphasis = false;
                }
            }

            string rewritten = line;
            Match mWord = VdatWordLineRegex().Match(line);
            if (mWord.Success)
            {
                double t0 = ParseDouble(mWord.Groups[2].Value);
                double t1 = ParseDouble(mWord.Groups[4].Value);
                double s0 = Math.Clamp(t0 * scale, 0.0, newDurationSeconds);
                double s1 = Math.Clamp(t1 * scale, s0, newDurationSeconds);
                rewritten = string.Create(CultureInfo.InvariantCulture,
                    $"{mWord.Groups[1].Value}{s0:F3}{mWord.Groups[3].Value}{s1:F3}{mWord.Groups[5].Value}");
            }
            else
            {
                Match mPhon = VdatPhonemeLineRegex().Match(line);
                if (mPhon.Success)
                {
                    double t0 = ParseDouble(mPhon.Groups[2].Value);
                    double t1 = ParseDouble(mPhon.Groups[4].Value);
                    double s0 = Math.Clamp(t0 * scale, 0.0, newDurationSeconds);
                    double s1 = Math.Clamp(t1 * scale, s0, newDurationSeconds);
                    rewritten = string.Create(CultureInfo.InvariantCulture,
                        $"{mPhon.Groups[1].Value}{s0:F3}{mPhon.Groups[3].Value}{s1:F3}{mPhon.Groups[5].Value}{mPhon.Groups[6].Value}");
                }
                else if (inEmphasis && emphasisDepth > 0)
                {
                    Match mEmp = VdatEmphasisLineRegex().Match(line);
                    if (mEmp.Success)
                    {
                        double t = ParseDouble(mEmp.Groups[2].Value);
                        double st = Math.Clamp(t * scale, 0.0, newDurationSeconds);
                        rewritten = string.Create(CultureInfo.InvariantCulture,
                            $"{mEmp.Groups[1].Value}{st:F3}{mEmp.Groups[3].Value}{mEmp.Groups[4].Value}");
                    }
                }
            }

            if (i > 0) sb.Append(lineEnding);
            sb.Append(rewritten);
        }

        byte[] encoded = Encoding.ASCII.GetBytes(sb.ToString());
        if (!hadNullTerminator)
            return encoded;

        byte[] withNull = new byte[encoded.Length + 1];
        encoded.CopyTo(withNull, 0);
        return withNull;
    }

    public static bool IsPlaintextVdat(ReadOnlySpan<byte> vdatBytes)
    {
        if (vdatBytes.Length < 8)
            return false;

        int len = Math.Min(vdatBytes.Length, 128);
        string head = Encoding.ASCII.GetString(vdatBytes[..len]);
        return head.Contains("VERSION", StringComparison.OrdinalIgnoreCase) ||
               head.Contains("WORDS", StringComparison.OrdinalIgnoreCase) ||
               head.Contains("PLAINTEXT", StringComparison.OrdinalIgnoreCase);
    }

    public static int CountVdatPhonemes(ReadOnlySpan<byte> vdatBytes)
    {
        if (!IsPlaintextVdat(vdatBytes))
            return 0;

        string text = Encoding.ASCII.GetString(vdatBytes);
        int count = 0;
        foreach (string rawLine in text.Split('\n'))
        {
            if (VdatPhonemeLineRegex().IsMatch(rawLine.TrimEnd('\r')))
                count++;
        }
        return count;
    }

    public static int SnapToValidL4d2SampleRate(int requestedHz)
    {
        if (requestedHz <= 16537) return 11025;
        if (requestedHz <= 33075) return 22050;
        return 44100;
    }

    private static float[] DecodeSamplesToFloat(
        ReadOnlySpan<byte> raw,
        WavAudioFormat format,
        int bitsPerSample,
        int channels)
    {
        int bytesPerSample = bitsPerSample / 8;
        if (bytesPerSample <= 0 || channels <= 0)
            throw new InvalidDataException($"Unsupported WAV sample width: {bitsPerSample}-bit.");

        int totalSamples = raw.Length / bytesPerSample;
        int frameCount = totalSamples / channels;
        int alignedSamples = frameCount * channels;
        float[] output = new float[alignedSamples];

        switch (format)
        {
            case WavAudioFormat.Pcm when bitsPerSample == 8:
                for (int i = 0; i < alignedSamples; i++)
                    output[i] = (raw[i] - 128) / 128f;
                break;

            case WavAudioFormat.Pcm when bitsPerSample == 16:
                for (int i = 0; i < alignedSamples; i++)
                    output[i] = BinaryPrimitives.ReadInt16LittleEndian(raw.Slice(i * 2, 2)) / 32768f;
                break;

            case WavAudioFormat.Pcm when bitsPerSample == 24:
                for (int i = 0; i < alignedSamples; i++)
                {
                    int b0 = raw[i * 3];
                    int b1 = raw[i * 3 + 1];
                    int b2 = (sbyte)raw[i * 3 + 2];
                    int val = b0 | (b1 << 8) | (b2 << 16);
                    output[i] = val / 8388608f;
                }
                break;

            case WavAudioFormat.Pcm when bitsPerSample == 32:
                for (int i = 0; i < alignedSamples; i++)
                    output[i] = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(i * 4, 4)) / 2147483648f;
                break;

            case WavAudioFormat.IeeeFloat when bitsPerSample == 32:
                for (int i = 0; i < alignedSamples; i++)
                {
                    float v = BinaryPrimitives.ReadSingleLittleEndian(raw.Slice(i * 4, 4));
                    output[i] = float.IsFinite(v) ? Math.Clamp(v, -1f, 1f) : 0f;
                }
                break;

            case WavAudioFormat.IeeeFloat when bitsPerSample == 64:
                for (int i = 0; i < alignedSamples; i++)
                {
                    double v = BinaryPrimitives.ReadDoubleLittleEndian(raw.Slice(i * 8, 8));
                    output[i] = double.IsFinite(v) ? (float)Math.Clamp(v, -1.0, 1.0) : 0f;
                }
                break;

            default:
                throw new NotSupportedException($"Unsupported WAV encoding: {format} ({bitsPerSample}-bit).");
        }

        return output;
    }

    private static float[] DownmixToMono(float[] interleaved, int channels)
    {
        if (channels <= 1)
            return (float[])interleaved.Clone();

        int frames = interleaved.Length / channels;
        float[] mono = new float[frames];
        float inv = 1f / channels;
        for (int f = 0; f < frames; f++)
        {
            float sum = 0f;
            int baseIdx = f * channels;
            for (int c = 0; c < channels; c++)
                sum += interleaved[baseIdx + c];
            mono[f] = sum * inv;
        }
        return mono;
    }

    /// <summary>
    /// Windowed-sinc (Lanczos-3) resampler with anti-aliasing bandwidth scaling when downsampling.
    /// </summary>
    private static float[] ResampleLanczos3(float[] input, int srcRate, int dstRate)
    {
        if (input.Length == 0 || srcRate <= 0 || dstRate <= 0)
            return [];
        if (srcRate == dstRate)
            return (float[])input.Clone();

        double ratio = (double)dstRate / srcRate;
        int outLen = Math.Max(1, (int)Math.Round(input.Length * ratio));
        float[] output = new float[outLen];

        const double a = 3.0;
        double filterScale = ratio < 1.0 ? ratio : 1.0;
        double support = a / filterScale;

        for (int i = 0; i < outLen; i++)
        {
            double srcPos = i / ratio;
            int left = Math.Max(0, (int)Math.Floor(srcPos - support));
            int right = Math.Min(input.Length - 1, (int)Math.Ceiling(srcPos + support));

            double sum = 0.0;
            double weightSum = 0.0;
            for (int j = left; j <= right; j++)
            {
                double x = (srcPos - j) * filterScale;
                double w = LanczosKernel(x, a);
                sum += input[j] * w;
                weightSum += w;
            }

            output[i] = weightSum > 1e-12 ? (float)Math.Clamp(sum / weightSum, -1.0, 1.0) : 0f;
        }

        return output;
    }

    private static double LanczosKernel(double x, double a)
    {
        double ax = Math.Abs(x);
        if (ax < 1e-9) return 1.0;
        if (ax >= a) return 0.0;
        double pix = Math.PI * ax;
        return (Math.Sin(pix) / pix) * (Math.Sin(pix / a) / (pix / a));
    }

    private static float[] PadOrTrimSamples(float[] samples, int targetLength, int sampleRate)
    {
        if (samples.Length == targetLength)
            return samples;

        float[] aligned = new float[targetLength];
        int copyLen = Math.Min(samples.Length, targetLength);
        Array.Copy(samples, aligned, copyLen);

        // Apply a short 2ms cosine fade-out at the trim boundary to avoid audible clicks
        if (samples.Length > targetLength)
        {
            int fadeSamples = Math.Min(targetLength, Math.Max(8, sampleRate / 500));
            int start = targetLength - fadeSamples;
            for (int i = 0; i < fadeSamples; i++)
            {
                float t = (float)(i + 1) / fadeSamples;
                float gain = 0.5f * (1f + MathF.Cos(MathF.PI * t));
                aligned[start + i] *= gain;
            }
        }

        return aligned;
    }

    private static double ParseDouble(string s) =>
        double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
}
