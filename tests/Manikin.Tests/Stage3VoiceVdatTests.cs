using System.Buffers.Binary;
using System.Text;
using Manikin.Core.Audio;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Manikin.Core.SourceEngine;
using Xunit;

namespace Manikin.Tests;

/// <summary>
/// Stage 3 unit &amp; integration tests for L4D2 Survivor Voice Resampling, Valve VDAT lip-sync chunk preservation,
/// sound.cache binary serialization, 8-preset VoicePresetCatalog, and standalone/combined VPK bundling.
/// </summary>
public sealed class Stage3VoiceVdatTests
{
    private const string SampleVanillaVdatText = """
        VERSION 1.0
        PLAINTEXT
        {
        Reloading!
        }
        WORDS
        {
        WORD Reloading 0.100 0.900
        {
        114 r 0.100 0.250 1.000
        105 iy 0.250 0.450 1.000
        108 l 0.450 0.650 1.000
        111 ow 0.650 0.900 1.000
        }
        }
        EMPHASIS
        {
        0.400 0.850
        }
        OPTIONS
        {
        voice_duck 0
        }
        """;

    [Fact]
    public void Resample48kHzStereoFloat32_To44100HzPcm16Mono_AccurateDurationAndTone()
    {
        // Synthesize a 1.0s 48kHz stereo IEEE Float32 440Hz sine wave
        byte[] srcWav = BuildSyntheticWav(
            sampleRate: 48000,
            channels: 2,
            format: WavAudioFormat.IeeeFloat,
            bitsPerSample: 32,
            durationSeconds: 1.0,
            freqHz: 440.0,
            vdatBytes: null);

        var parsed = WavVdatCodec.Parse(srcWav);
        Assert.Equal(48000, parsed.SampleRate);
        Assert.Equal(2, parsed.Channels);
        Assert.Equal(WavAudioFormat.IeeeFloat, parsed.SourceFormat);
        Assert.Equal(48000, parsed.FrameCount);

        var result = WavVdatCodec.ConvertForL4d2(parsed, new WavConversionOptions
        {
            TargetSampleRate = 44100,
            DurationAlignMode = VoiceDurationAlignMode.PreserveExact
        });

        Assert.Equal(44100, result.SampleRate);
        Assert.Equal(1, result.Channels);
        Assert.Equal(16, result.BitsPerSample);
        Assert.Equal(44100, result.SampleCount);
        Assert.InRange(result.DurationSeconds, 0.999, 1.001);

        // Round-trip parse and verify non-silent, finite 44.1kHz PCM16 mono output
        var roundTrip = WavVdatCodec.Parse(result.WavBytes);
        Assert.Equal(44100, roundTrip.SampleRate);
        Assert.Equal(1, roundTrip.Channels);
        Assert.Equal(16, roundTrip.BitsPerSample);
        Assert.Equal(WavAudioFormat.Pcm, roundTrip.SourceFormat);
        Assert.Equal(44100, roundTrip.FrameCount);

        float peak = roundTrip.InterleavedSamples.Max(MathF.Abs);
        Assert.InRange(peak, 0.45f, 0.65f); // source amplitude was 0.5f
    }

    [Fact]
    public void Resample24kHzPcm24Mono_To22050HzPcm16Mono_Supported()
    {
        byte[] srcWav = BuildSyntheticWav(
            sampleRate: 24000,
            channels: 1,
            format: WavAudioFormat.Pcm,
            bitsPerSample: 24,
            durationSeconds: 0.5,
            freqHz: 330.0,
            vdatBytes: null);

        var parsed = WavVdatCodec.Parse(srcWav);
        Assert.Equal(24000, parsed.SampleRate);
        Assert.Equal(24, parsed.BitsPerSample);

        var converted = WavVdatCodec.ConvertForL4d2(parsed, new WavConversionOptions
        {
            TargetSampleRate = 22050
        });

        Assert.Equal(22050, converted.SampleRate);
        Assert.Equal(11025, converted.SampleCount);
        var rt = WavVdatCodec.Parse(converted.WavBytes);
        Assert.Equal(22050, rt.SampleRate);
        Assert.Equal(16, rt.BitsPerSample);
    }

    [Fact]
    public void VdatChunk_ExactRoundTripPreservation_AndCuePointScaling()
    {
        byte[] vdatBytes = Encoding.ASCII.GetBytes(SampleVanillaVdatText + "\0");
        var cues = new List<WavCuePoint> { new(1, 24000, 0x61746164, 0, 0, 24000) };

        byte[] wavWithVdat = BuildSyntheticWav(
            sampleRate: 48000,
            channels: 1,
            format: WavAudioFormat.Pcm,
            bitsPerSample: 16,
            durationSeconds: 1.0,
            freqHz: 261.63,
            vdatBytes: vdatBytes,
            cuePoints: cues);

        var parsed = WavVdatCodec.Parse(wavWithVdat);
        Assert.True(parsed.HasVdat);
        Assert.Equal(vdatBytes, parsed.VdatChunk);
        Assert.Single(parsed.CuePoints);

        var converted = WavVdatCodec.ConvertForL4d2(parsed, new WavConversionOptions
        {
            TargetSampleRate = 44100,
            DurationAlignMode = VoiceDurationAlignMode.PreserveExact
        });

        Assert.True(converted.HasVdat);
        Assert.Equal(4, converted.VdatPhonemeCount);
        Assert.Equal(vdatBytes, converted.PreservedVdatChunk);
        // 24000 @ 48kHz (0.5s) -> 22050 @ 44.1kHz (0.5s)
        Assert.Equal(22050, converted.LoopStartSample);

        var rt = WavVdatCodec.Parse(converted.WavBytes);
        Assert.True(rt.HasVdat);
        Assert.Equal(vdatBytes, rt.VdatChunk);
        Assert.Single(rt.CuePoints);
        Assert.Equal(22050u, rt.CuePoints[0].SampleOffset);
    }

    [Fact]
    public void VdatTimestampScaling_ProportionallyScalesWordsPhonemesAndEmphasis()
    {
        // Vanilla clip is 1.0s; replacement clip is 2.0s (2x duration) -> all timestamps double cleanly
        byte[] vanillaWav = BuildSyntheticWav(44100, 1, WavAudioFormat.Pcm, 16, 1.0, 220.0, Encoding.ASCII.GetBytes(SampleVanillaVdatText));
        byte[] replacementWav = BuildSyntheticWav(48000, 2, WavAudioFormat.IeeeFloat, 32, 2.0, 440.0, vdatBytes: null);

        var converted = SurvivorVoicePackBuilder.ProcessVoiceClip(
            replacementWav,
            vanillaWav,
            new VoicePackBuildOptions { DurationAlignMode = VoiceDurationAlignMode.TimeScaleVdat });

        Assert.True(converted.HasVdat);
        Assert.Equal(4, converted.VdatPhonemeCount);
        Assert.InRange(converted.DurationSeconds, 1.999, 2.001);

        string scaledVdat = Encoding.ASCII.GetString(converted.PreservedVdatChunk!);
        Assert.Contains("WORD Reloading 0.200 1.800", scaledVdat);
        Assert.Contains("114 r 0.200 0.500 1.000", scaledVdat);
        Assert.Contains("111 ow 1.300 1.800 1.000", scaledVdat);
        Assert.Contains("0.800 0.850", scaledVdat);
    }

    [Fact]
    public void PadOrTrimToReference_MatchesVanillaDurationSafely()
    {
        byte[] vanillaWav = BuildSyntheticWav(22050, 1, WavAudioFormat.Pcm, 16, 1.0, 220.0, Encoding.ASCII.GetBytes(SampleVanillaVdatText));
        byte[] longerReplacement = BuildSyntheticWav(48000, 1, WavAudioFormat.IeeeFloat, 32, 1.6, 440.0, null);
        byte[] shorterReplacement = BuildSyntheticWav(48000, 1, WavAudioFormat.IeeeFloat, 32, 0.4, 440.0, null);

        var trimmed = SurvivorVoicePackBuilder.ProcessVoiceClip(
            longerReplacement, vanillaWav,
            new VoicePackBuildOptions { DurationAlignMode = VoiceDurationAlignMode.PadOrTrimToReference });
        Assert.Equal(22050, trimmed.SampleRate);
        Assert.Equal(22050, trimmed.SampleCount);
        // Verify fade-out at trim tail avoids hard non-zero discontinuity
        var trimmedParsed = WavVdatCodec.Parse(trimmed.WavBytes);
        Assert.True(MathF.Abs(trimmedParsed.InterleavedSamples[^1]) < 0.02f);

        var padded = SurvivorVoicePackBuilder.ProcessVoiceClip(
            shorterReplacement, vanillaWav,
            new VoicePackBuildOptions { DurationAlignMode = VoiceDurationAlignMode.PadOrTrimToReference });
        Assert.Equal(22050, padded.SampleRate);
        Assert.Equal(22050, padded.SampleCount);
        var paddedParsed = WavVdatCodec.Parse(padded.WavBytes);
        Assert.Equal(0f, paddedParsed.InterleavedSamples[^1]);
    }

    [Fact]
    public void VoicePresetCatalog_AllEightPresetsAndAllEightSurvivorPathMappingsValid()
    {
        Assert.Equal(8, VoicePresetCatalog.All.Count);
        Assert.Equal(8, Enum.GetValues<VoicePresetKind>().Length);
        Assert.Equal(8, VoicePresetCatalog.All.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        Assert.True(VoicePresetCatalog.TryGetById("soft_loli", out var loli));
        Assert.Equal("软萌萝莉", loli!.DisplayNameZh);
        Assert.True(VoicePresetCatalog.TryGetById("neutral_voice", out var neutral));
        Assert.Equal("中性声线", neutral!.DisplayNameZh);

        var expectedActors = new Dictionary<SurvivorKind, string>
        {
            [SurvivorKind.Zoey] = "teenangst",
            [SurvivorKind.Rochelle] = "producer",
            [SurvivorKind.Nick] = "gambler",
            [SurvivorKind.Ellis] = "mechanic",
            [SurvivorKind.Coach] = "coach",
            [SurvivorKind.Bill] = "namvet",
            [SurvivorKind.Francis] = "biker",
            [SurvivorKind.Louis] = "manager"
        };

        foreach (var (survivor, actor) in expectedActors)
        {
            Assert.Equal(actor, VoicePresetCatalog.GetSurvivorVoiceActorFolder(survivor));
            Assert.Equal(
                $"sound/player/survivor/voice/{actor}/hurrah01.wav",
                VoicePresetCatalog.MapClipToVpkPath(survivor, "Hurrah01.WAV"));
            Assert.Equal(
                $"sound/player/survivor/voice/{actor}/reloading01.wav",
                VoicePresetCatalog.MapClipToVpkPath(survivor, "sound/player/survivor/voice/producer/reloading01"));
        }
    }

    [Fact]
    public void StandaloneAndCombinedVoiceVpk_SoundCacheManifestAndVdatRoundTrip()
    {
        byte[] vanillaReload = BuildSyntheticWav(44100, 1, WavAudioFormat.Pcm, 16, 1.0, 220.0, Encoding.ASCII.GetBytes(SampleVanillaVdatText));
        byte[] replReload = BuildSyntheticWav(48000, 2, WavAudioFormat.IeeeFloat, 32, 1.25, 523.25, null);
        byte[] replHurrah = BuildSyntheticWav(24000, 1, WavAudioFormat.Pcm, 16, 0.75, 659.25, null);

        var clips = new List<VoiceClipInput>
        {
            new("reloading01.wav", replReload, vanillaReload),
            new("hurrah01.wav", replHurrah, null)
        };

        string tempVpk = Path.Combine(Path.GetTempPath(), $"ManikinStage3Voice_{Guid.NewGuid():N}.vpk");
        try
        {
            var build = SurvivorVoicePackBuilder.BuildStandaloneVoiceVpk(
                SurvivorKind.Zoey,
                VoicePresetKind.GenkiGirl,
                clips,
                tempVpk);

            Assert.True(File.Exists(tempVpk));
            Assert.Equal(1, build.VdatPreservedClipCount);
            Assert.Empty(VoicePresetCatalog.ValidateManifest(build.Manifest));
            Assert.Equal("sound/player/survivor/voice/teenangst/hurrah01.wav", build.Manifest.PreviewClipRelativePath);

            // Verify VPK structure via SourceVpkReader
            var entries = SourceVpkReader.ListEntries(tempVpk);
            Assert.Contains("addoninfo.txt", entries);
            Assert.Contains("voice_manifest.json", entries);
            Assert.Contains("sound/sound.cache", entries);
            Assert.Contains("sound/player/survivor/voice/teenangst/reloading01.wav", entries);
            Assert.Contains("sound/player/survivor/voice/teenangst/hurrah01.wav", entries);

            // Verify sound.cache binary round-trip
            Assert.True(SourceVpkReader.TryReadFromVpk(tempVpk, "sound/sound.cache", out byte[] cacheBytes));
            var cacheEntries = SourceSoundCacheCodec.Parse(cacheBytes);
            Assert.Equal(2, cacheEntries.Count);

            var reloadCache = cacheEntries.Single(e => e.SoundRelativePath.EndsWith("reloading01.wav"));
            Assert.Equal(44100, reloadCache.SampleRate);
            Assert.Equal(16, reloadCache.BitsPerSample);
            Assert.Equal(1, reloadCache.Channels);
            Assert.NotNull(reloadCache.VdatPayload);
            Assert.Contains("WORD Reloading 0.125 1.125", Encoding.ASCII.GetString(reloadCache.VdatPayload!));

            // Verify embedded manifest JSON round-trip
            Assert.True(SourceVpkReader.TryReadFromVpk(tempVpk, "voice_manifest.json", out byte[] manifestBytes));
            var parsedManifest = VoicePresetCatalog.DeserializeManifest(Encoding.UTF8.GetString(manifestBytes));
            Assert.Empty(VoicePresetCatalog.ValidateManifest(parsedManifest));
            Assert.Equal(VoicePresetKind.GenkiGirl, parsedManifest.PresetKind);
            Assert.Equal(2, parsedManifest.TotalClipCount);

            // Verify combined character + voice VPK merge preserves both character files and voice entries
            var charEntries = new List<VpkWriter.VpkFileEntry>
            {
                new("models/survivors/survivor_teenangst.mdl", "IDST"u8.ToArray()),
                new("addoninfo.txt", "char addon"u8.ToArray())
            };
            var merged = SurvivorVoicePackBuilder.MergeIntoCharacterVpkEntries(charEntries, build);
            Assert.Contains(merged, e => e.RelativePath == "models/survivors/survivor_teenangst.mdl");
            Assert.Contains(merged, e => e.RelativePath == "sound/sound.cache");
            Assert.Contains(merged, e => e.RelativePath == "sound/player/survivor/voice/teenangst/reloading01.wav");
        }
        finally
        {
            if (File.Exists(tempVpk))
                File.Delete(tempVpk);
        }
    }

    private static byte[] BuildSyntheticWav(
        int sampleRate,
        int channels,
        WavAudioFormat format,
        int bitsPerSample,
        double durationSeconds,
        double freqHz,
        byte[]? vdatBytes,
        IReadOnlyList<WavCuePoint>? cuePoints = null)
    {
        int frameCount = (int)Math.Round(sampleRate * durationSeconds);
        int bytesPerSample = bitsPerSample / 8;
        int dataSize = frameCount * channels * bytesPerSample;
        int dataPad = dataSize & 1;

        int cuePayload = cuePoints is { Count: > 0 } ? 4 + cuePoints.Count * 24 : 0;
        int cueTotal = cuePayload > 0 ? 8 + cuePayload : 0;
        int vdatLen = vdatBytes?.Length ?? 0;
        int vdatPad = vdatLen & 1;
        int vdatTotal = vdatLen > 0 ? 8 + vdatLen + vdatPad : 0;

        int totalSize = 12 + 24 + 8 + dataSize + dataPad + cueTotal + vdatTotal;
        byte[] buf = new byte[totalSize];
        Span<byte> s = buf;

        "RIFF"u8.CopyTo(s[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..8], (uint)(totalSize - 8));
        "WAVE"u8.CopyTo(s[8..12]);

        "fmt "u8.CopyTo(s[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..20], 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(s[20..22], (ushort)format);
        BinaryPrimitives.WriteUInt16LittleEndian(s[22..24], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(s[24..28], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(s[28..32], (uint)(sampleRate * channels * bytesPerSample));
        BinaryPrimitives.WriteUInt16LittleEndian(s[32..34], (ushort)(channels * bytesPerSample));
        BinaryPrimitives.WriteUInt16LittleEndian(s[34..36], (ushort)bitsPerSample);

        "data"u8.CopyTo(s[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[40..44], (uint)dataSize);

        int pos = 44;
        for (int f = 0; f < frameCount; f++)
        {
            double sample = 0.5 * Math.Sin(2.0 * Math.PI * freqHz * f / sampleRate);
            for (int c = 0; c < channels; c++)
            {
                if (format == WavAudioFormat.IeeeFloat && bitsPerSample == 32)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(s.Slice(pos, 4), (float)sample);
                }
                else if (format == WavAudioFormat.Pcm && bitsPerSample == 16)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(s.Slice(pos, 2), (short)Math.Round(sample * 32767.0));
                }
                else if (format == WavAudioFormat.Pcm && bitsPerSample == 24)
                {
                    int val = (int)Math.Round(sample * 8388607.0);
                    s[pos] = (byte)(val & 0xFF);
                    s[pos + 1] = (byte)((val >> 8) & 0xFF);
                    s[pos + 2] = (byte)((val >> 16) & 0xFF);
                }
                pos += bytesPerSample;
            }
        }
        pos += dataPad;

        if (cuePoints is { Count: > 0 })
        {
            "cue "u8.CopyTo(s.Slice(pos, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(pos + 4, 4), (uint)cuePayload);
            BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(pos + 8, 4), (uint)cuePoints.Count);
            pos += 12;
            foreach (var c in cuePoints)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(pos, 4), c.Id);
                BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(pos + 4, 4), c.Position);
                BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(pos + 8, 4), c.DataChunkId);
                BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(pos + 12, 4), c.ChunkStart);
                BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(pos + 16, 4), c.BlockStart);
                BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(pos + 20, 4), c.SampleOffset);
                pos += 24;
            }
        }

        if (vdatBytes is { Length: > 0 })
        {
            "VDAT"u8.CopyTo(s.Slice(pos, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(pos + 4, 4), (uint)vdatBytes.Length);
            vdatBytes.CopyTo(s.Slice(pos + 8, vdatBytes.Length));
        }

        return buf;
    }
}
