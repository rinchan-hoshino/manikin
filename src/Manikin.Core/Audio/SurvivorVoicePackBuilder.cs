using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Manikin.Core.Formats;
using Manikin.Core.Models;

namespace Manikin.Core.Audio;

public sealed record SoundCacheEntry(
    string SoundRelativePath,
    uint FileTimestamp,
    byte Format,
    byte BitsPerSample,
    byte Channels,
    ushort SampleRate,
    uint DataSize,
    uint SampleCount,
    int LoopStartSample,
    uint DataOffset,
    byte[]? VdatPayload);

/// <summary>
/// Pure C# binary reader/writer for Left 4 Dead 2 <c>sound/sound.cache</c> (v5) archive metadata.
/// Stores exact sample rate, PCM data offset/length, loop point, and cached <c>VDAT</c> lip-sync data
/// for every bundled survivor voice clip so L4D2 loads replacement audio cleanly without static or truncation.
/// </summary>
public static class SourceSoundCacheCodec
{
    public const int L4d2SoundCacheVersion = 5;

    public static byte[] Build(IReadOnlyList<SoundCacheEntry> entries)
    {
        using var ms = new MemoryStream(Math.Max(256, entries.Count * 96));
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        bw.Write(L4d2SoundCacheVersion);
        bw.Write(entries.Count);

        foreach (var e in entries.OrderBy(x => x.SoundRelativePath, StringComparer.OrdinalIgnoreCase))
        {
            string normPath = NormalizeSoundCachePath(e.SoundRelativePath);
            byte[] pathBytes = Encoding.ASCII.GetBytes(normPath);
            if (pathBytes.Length > ushort.MaxValue)
                throw new InvalidDataException($"Sound path too long for sound.cache: {normPath}");

            bw.Write((ushort)pathBytes.Length);
            bw.Write(pathBytes);
            bw.Write(e.FileTimestamp);
            bw.Write(e.Format);
            bw.Write(e.BitsPerSample);
            bw.Write(e.Channels);
            bw.Write(e.SampleRate);
            bw.Write(e.DataSize);
            bw.Write(e.SampleCount);
            bw.Write(e.LoopStartSample);
            bw.Write(e.DataOffset);

            int vdatLen = e.VdatPayload?.Length ?? 0;
            if (vdatLen > ushort.MaxValue)
                vdatLen = ushort.MaxValue;
            bw.Write((ushort)vdatLen);
            if (vdatLen > 0)
                bw.Write(e.VdatPayload!, 0, vdatLen);
        }

        bw.Flush();
        return ms.ToArray();
    }

    public static List<SoundCacheEntry> Parse(ReadOnlySpan<byte> cacheBytes)
    {
        if (cacheBytes.Length < 8)
            throw new InvalidDataException("sound.cache buffer is too short.");

        int version = BinaryPrimitives.ReadInt32LittleEndian(cacheBytes[0..4]);
        if (version != L4d2SoundCacheVersion)
            throw new InvalidDataException($"Unsupported sound.cache version: {version} (expected {L4d2SoundCacheVersion}).");

        int count = BinaryPrimitives.ReadInt32LittleEndian(cacheBytes[4..8]);
        if (count < 0)
            throw new InvalidDataException($"Invalid sound.cache entry count: {count}.");

        var entries = new List<SoundCacheEntry>(count);
        int offset = 8;
        for (int i = 0; i < count; i++)
        {
            if (offset + 2 > cacheBytes.Length)
                throw new InvalidDataException($"Truncated sound.cache entry {i}.");

            ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cacheBytes.Slice(offset, 2));
            offset += 2;
            if (offset + nameLen + 27 > cacheBytes.Length)
                throw new InvalidDataException($"Truncated sound.cache entry payload at index {i}.");

            string path = Encoding.ASCII.GetString(cacheBytes.Slice(offset, nameLen));
            offset += nameLen;

            uint fileTime = BinaryPrimitives.ReadUInt32LittleEndian(cacheBytes.Slice(offset, 4)); offset += 4;
            byte fmt = cacheBytes[offset++];
            byte bits = cacheBytes[offset++];
            byte ch = cacheBytes[offset++];
            ushort rate = BinaryPrimitives.ReadUInt16LittleEndian(cacheBytes.Slice(offset, 2)); offset += 2;
            uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(cacheBytes.Slice(offset, 4)); offset += 4;
            uint sampleCount = BinaryPrimitives.ReadUInt32LittleEndian(cacheBytes.Slice(offset, 4)); offset += 4;
            int loopStart = BinaryPrimitives.ReadInt32LittleEndian(cacheBytes.Slice(offset, 4)); offset += 4;
            uint dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(cacheBytes.Slice(offset, 4)); offset += 4;
            ushort vdatLen = BinaryPrimitives.ReadUInt16LittleEndian(cacheBytes.Slice(offset, 2)); offset += 2;

            if (offset + vdatLen > cacheBytes.Length)
                throw new InvalidDataException($"Truncated sound.cache VDAT payload at index {i}.");

            byte[]? vdat = vdatLen > 0 ? cacheBytes.Slice(offset, vdatLen).ToArray() : null;
            offset += vdatLen;

            entries.Add(new SoundCacheEntry(path, fileTime, fmt, bits, ch, rate, dataSize, sampleCount, loopStart, dataOffset, vdat));
        }

        return entries;
    }

    public static string NormalizeSoundCachePath(string path)
    {
        string norm = path.Replace('\\', '/').Trim().TrimStart('/').ToLowerInvariant();
        if (norm.StartsWith("sound/", StringComparison.Ordinal))
            norm = norm["sound/".Length..];
        return norm;
    }
}

public sealed record VoiceClipInput(
    string ClipName,
    byte[] ReplacementWavBytes,
    byte[]? VanillaReferenceWavBytes = null);

public sealed class VoicePackBuildOptions
{
    public int FallbackSampleRate { get; init; } = 44100;
    public VoiceDurationAlignMode DurationAlignMode { get; init; } = VoiceDurationAlignMode.TimeScaleVdat;
    public float NormalizePeak { get; init; }
    public string PackVersion { get; init; } = "1.0.0";
    public string? SourceUrl { get; init; }
    public bool IncludeSoundCache { get; init; } = true;
    public bool IncludeManifestJson { get; init; } = true;
}

public sealed class VoicePackBuildResult
{
    public required VoicePackManifest Manifest { get; init; }
    public required List<VpkWriter.VpkFileEntry> VpkEntries { get; init; }
    public required byte[] SoundCacheBytes { get; init; }
    public int VdatPreservedClipCount { get; init; }
}

/// <summary>
/// End-to-end L4D2 survivor voice pack builder: resamples replacement audio to match vanilla L4D2 PCM16 Mono
/// format, preserves or time-scales Valve <c>VDAT</c> lip-sync chunks, builds <c>sound/sound.cache</c> and
/// <c>voice_manifest.json</c>, and emits VPK entries ready for either standalone voice VPKs or combined
/// character + voice VPKs.
/// </summary>
public static class SurvivorVoicePackBuilder
{
    /// <summary>
    /// Converts a single replacement voice WAV using an optional vanilla survivor WAV as the reference
    /// for sample rate, duration alignment, loop cues, and Valve <c>VDAT</c> lip-sync preservation.
    /// </summary>
    public static WavConversionResult ProcessVoiceClip(
        byte[] replacementWavBytes,
        byte[]? vanillaReferenceWavBytes = null,
        VoicePackBuildOptions? options = null)
    {
        options ??= new VoicePackBuildOptions();
        WavFileData replacement = WavVdatCodec.Parse(replacementWavBytes);
        WavFileData? vanilla = vanillaReferenceWavBytes is { Length: > 0 }
            ? WavVdatCodec.Parse(vanillaReferenceWavBytes)
            : null;

        int targetRate = vanilla is not null
            ? WavVdatCodec.SnapToValidL4d2SampleRate(vanilla.SampleRate)
            : WavVdatCodec.SnapToValidL4d2SampleRate(options.FallbackSampleRate);

        var convOpts = new WavConversionOptions
        {
            TargetSampleRate = targetRate,
            DurationAlignMode = options.DurationAlignMode,
            ReferenceDurationSeconds = vanilla?.DurationSeconds,
            DonorVdatChunk = vanilla?.HasVdat == true ? vanilla.VdatChunk : replacement.VdatChunk,
            DonorCuePoints = vanilla?.CuePoints.Count > 0 ? vanilla.CuePoints : replacement.CuePoints,
            NormalizePeak = options.NormalizePeak
        };

        return WavVdatCodec.ConvertForL4d2(replacement, convOpts);
    }

    /// <summary>
    /// Builds all VPK entries (<c>sound/player/survivor/voice/&lt;actor&gt;/*.wav</c>, <c>sound/sound.cache</c>,
    /// and <c>voice_manifest.json</c>) plus the validated <see cref="VoicePackManifest"/>.
    /// These entries can be merged directly into a character VPK or packed into a standalone voice VPK.
    /// </summary>
    public static VoicePackBuildResult BuildVoiceVpkEntries(
        SurvivorKind survivor,
        VoicePresetKind preset,
        IReadOnlyList<VoiceClipInput> clips,
        VoicePackBuildOptions? options = null)
    {
        if (clips is null || clips.Count == 0)
            throw new ArgumentException("At least one voice clip is required to build a voice pack.", nameof(clips));

        options ??= new VoicePackBuildOptions();
        var profile = VoicePresetCatalog.Get(preset);
        string actorFolder = VoicePresetCatalog.GetSurvivorVoiceActorFolder(survivor);

        var vpkEntries = new List<VpkWriter.VpkFileEntry>(clips.Count + 2);
        var cacheEntries = new List<SoundCacheEntry>(clips.Count);
        var manifestClips = new List<VoicePackClipEntry>(clips.Count);

        long totalBytes = 0;
        int vdatCount = 0;
        string? previewRelPath = null;
        double previewDuration = 0.0;

        foreach (var clip in clips)
        {
            string vpkPath = VoicePresetCatalog.MapClipToVpkPath(survivor, clip.ClipName);
            WavConversionResult converted = ProcessVoiceClip(clip.ReplacementWavBytes, clip.VanillaReferenceWavBytes, options);

            string sha = VoicePresetCatalog.ComputeSha256Hex(converted.WavBytes);
            vpkEntries.Add(new VpkWriter.VpkFileEntry(vpkPath, converted.WavBytes));
            totalBytes += converted.WavBytes.Length;

            if (converted.HasVdat)
                vdatCount++;

            if (previewRelPath is null ||
                vpkPath.EndsWith("/" + profile.DefaultPreviewClipName, StringComparison.OrdinalIgnoreCase))
            {
                previewRelPath = vpkPath;
                previewDuration = converted.DurationSeconds;
            }

            manifestClips.Add(new VoicePackClipEntry
            {
                RelativePath = vpkPath,
                SampleRate = converted.SampleRate,
                DurationSeconds = Math.Round(converted.DurationSeconds, 4),
                HasVdat = converted.HasVdat,
                VdatPhonemeCount = converted.VdatPhonemeCount,
                Sha256 = sha
            });

            cacheEntries.Add(new SoundCacheEntry(
                SoundRelativePath: SourceSoundCacheCodec.NormalizeSoundCachePath(vpkPath),
                FileTimestamp: 0u,
                Format: (byte)WavAudioFormat.Pcm,
                BitsPerSample: 16,
                Channels: 1,
                SampleRate: (ushort)converted.SampleRate,
                DataSize: (uint)converted.DataChunkSize,
                SampleCount: (uint)converted.SampleCount,
                LoopStartSample: converted.LoopStartSample,
                DataOffset: (uint)converted.DataChunkOffset,
                VdatPayload: converted.PreservedVdatChunk));
        }

        byte[] soundCacheBytes = SourceSoundCacheCodec.Build(cacheEntries);
        if (options.IncludeSoundCache)
        {
            vpkEntries.Add(new VpkWriter.VpkFileEntry("sound/sound.cache", soundCacheBytes));
            totalBytes += soundCacheBytes.Length;
        }

        // Compute deterministic pack-level SHA-256 over sorted clip digests + actor/preset identity
        string packSha256 = ComputePackDigest(survivor, preset, manifestClips);
        var manifest = new VoicePackManifest
        {
            PackId = $"manikin_voice_{actorFolder}_{profile.Id}",
            PresetKind = preset,
            PresetDisplayName = profile.DisplayNameZh,
            Version = options.PackVersion,
            TargetSurvivor = survivor,
            ActorFolder = actorFolder,
            TotalClipCount = manifestClips.Count,
            TotalBytes = totalBytes,
            PackSha256 = packSha256,
            PreviewClipRelativePath = previewRelPath,
            PreviewDurationSeconds = Math.Round(previewDuration, 4),
            SourceUrl = options.SourceUrl,
            Clips = manifestClips
        };

        if (options.IncludeManifestJson)
        {
            byte[] manifestBytes = Encoding.UTF8.GetBytes(VoicePresetCatalog.SerializeManifest(manifest));
            vpkEntries.Add(new VpkWriter.VpkFileEntry("voice_manifest.json", manifestBytes));
        }

        return new VoicePackBuildResult
        {
            Manifest = manifest,
            VpkEntries = vpkEntries,
            SoundCacheBytes = soundCacheBytes,
            VdatPreservedClipCount = vdatCount
        };
    }

    /// <summary>
    /// Builds and writes a complete standalone Left 4 Dead 2 survivor voice addon <c>.vpk</c>
    /// (including <c>addoninfo.txt</c>, <c>sound/sound.cache</c>, <c>voice_manifest.json</c>, and all converted WAVs).
    /// </summary>
    public static VoicePackBuildResult BuildStandaloneVoiceVpk(
        SurvivorKind survivor,
        VoicePresetKind preset,
        IReadOnlyList<VoiceClipInput> clips,
        string outputVpkPath,
        string? addonTitle = null,
        VoicePackBuildOptions? options = null)
    {
        var result = BuildVoiceVpkEntries(survivor, preset, clips, options);
        var profile = VoicePresetCatalog.Get(preset);
        string title = string.IsNullOrWhiteSpace(addonTitle)
            ? $"Manikin Voice - {profile.DisplayNameZh} ({survivor})"
            : addonTitle.Trim();

        string addonInfo = BuildVoiceAddonInfo(title, survivor, profile);
        var allEntries = new List<VpkWriter.VpkFileEntry>(result.VpkEntries.Count + 1)
        {
            new("addoninfo.txt", Encoding.UTF8.GetBytes(addonInfo))
        };
        allEntries.AddRange(result.VpkEntries);

        VpkWriter.Write(allEntries, outputVpkPath);
        return result;
    }

    /// <summary>
    /// Merges voice pack entries into an existing list of character VPK entries (skipping any duplicate paths)
    /// so a single combined character + voice <c>.vpk</c> can be exported cleanly.
    /// </summary>
    public static List<VpkWriter.VpkFileEntry> MergeIntoCharacterVpkEntries(
        IEnumerable<VpkWriter.VpkFileEntry> characterEntries,
        VoicePackBuildResult voicePack)
    {
        var merged = new List<VpkWriter.VpkFileEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in characterEntries)
        {
            string norm = entry.RelativePath.Replace('\\', '/').TrimStart('/');
            if (seen.Add(norm))
                merged.Add(entry);
        }

        foreach (var entry in voicePack.VpkEntries)
        {
            string norm = entry.RelativePath.Replace('\\', '/').TrimStart('/');
            if (seen.Add(norm))
                merged.Add(entry);
        }

        return merged;
    }

    private static string ComputePackDigest(
        SurvivorKind survivor,
        VoicePresetKind preset,
        IReadOnlyList<VoicePackClipEntry> clips)
    {
        var sb = new StringBuilder(clips.Count * 80);
        sb.Append(survivor).Append('|').Append(preset).Append('\n');
        foreach (var c in clips.OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(c.RelativePath).Append(':').Append(c.Sha256).Append('\n');
        }
        return VoicePresetCatalog.ComputeSha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private static string BuildVoiceAddonInfo(string title, SurvivorKind survivor, VoicePresetProfile profile)
    {
        string safeTitle = title.Replace("\"", "'");
        return $$"""
            "AddonInfo"
            {
                addonSteamAppID "550"
                addontitle "{{safeTitle}}"
                addonversion "1.0"
                addontagline "Manikin {{profile.DisplayNameEn}} Voice Pack for {{survivor}}"
                addonauthor "Manikin"
                addonDescription "L4D2 survivor voice pack with preserved Valve VDAT lip-sync choreography."
                addonContent_Sound 1
            }
            """;
    }
}
