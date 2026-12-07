using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Manikin.Core.Models;
using Manikin.Core.Templates;

namespace Manikin.Core.Audio;

/// <summary>
/// Canonical 8-profile survivor voice preset archetypes for Manikin's on-demand multi-voice pack pipeline.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum VoicePresetKind
{
    /// <summary>软萌萝莉 — soft, sweet high-pitched voice.</summary>
    SoftLoli = 0,
    /// <summary>元气少女 — bright, energetic anime girl voice.</summary>
    GenkiGirl = 1,
    /// <summary>清冷少女 — calm, crisp, cool female voice.</summary>
    CoolGirl = 2,
    /// <summary>成熟御姐 — warm, rich, composed mature female voice.</summary>
    MatureSister = 3,
    /// <summary>清亮少年 — clear, youthful boyish voice.</summary>
    BrightBoy = 4,
    /// <summary>清爽青年 — clean, agile young male voice.</summary>
    FreshYouth = 5,
    /// <summary>沉稳男声 — deep, steady, grounded male voice.</summary>
    CalmMale = 6,
    /// <summary>中性声线 — balanced androgynous neutral timbre.</summary>
    NeutralVoice = 7
}

public sealed record VoicePresetProfile(
    VoicePresetKind Kind,
    string Id,
    string DisplayNameZh,
    string DisplayNameEn,
    string DescriptionZh,
    float PitchShiftSemitones,
    float FormantShift,
    string DefaultPreviewClipName);

public sealed class VoicePackClipEntry
{
    public required string RelativePath { get; init; }
    public int SampleRate { get; init; } = 44100;
    public double DurationSeconds { get; init; }
    public bool HasVdat { get; init; }
    public int VdatPhonemeCount { get; init; }
    public required string Sha256 { get; init; }
}

/// <summary>
/// On-demand cloud or local survivor voice preset pack manifest schema.
/// Embedded into generated voice VPKs (<c>voice_manifest.json</c>) and indexable by Manikin's preset catalog.
/// </summary>
public sealed class VoicePackManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public required string PackId { get; init; }
    public VoicePresetKind PresetKind { get; init; }
    public required string PresetDisplayName { get; init; }
    public string Version { get; init; } = "1.0.0";
    public SurvivorKind TargetSurvivor { get; init; }
    public required string ActorFolder { get; init; }
    public int TotalClipCount { get; init; }
    public long TotalBytes { get; init; }
    public required string PackSha256 { get; init; }
    public string? PreviewClipRelativePath { get; init; }
    public double PreviewDurationSeconds { get; init; }
    public string? SourceUrl { get; init; }
    public List<VoicePackClipEntry> Clips { get; init; } = [];
}

/// <summary>
/// Registry of the 8 canonical Manikin voice preset profiles and per-survivor L4D2 voice directory mappings.
/// </summary>
public static class VoicePresetCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly VoicePresetProfile[] Profiles =
    [
        new(VoicePresetKind.SoftLoli, "soft_loli", "软萌萝莉", "Soft Loli",
            "软糯轻甜的高音萝莉声线，适配萌系小体型角色。", +5.0f, +0.18f, "hurrah01.wav"),
        new(VoicePresetKind.GenkiGirl, "genki_girl", "元气少女", "Genki Girl",
            "明亮有活力的日系元气少女声线，通用二次元女主首选。", +3.0f, +0.12f, "hurrah01.wav"),
        new(VoicePresetKind.CoolGirl, "cool_girl", "清冷少女", "Cool Girl",
            "冷静克制、咬字清脆的清冷少女声线。", +1.5f, +0.06f, "hurrah01.wav"),
        new(VoicePresetKind.MatureSister, "mature_sister", "成熟御姐", "Mature Sister",
            "温和磁性、沉着从容的成熟御姐声线。", -0.5f, -0.02f, "hurrah01.wav"),
        new(VoicePresetKind.BrightBoy, "bright_boy", "清亮少年", "Bright Boy",
            "清亮干脆的少年声线，适配正太/少年体型角色。", +1.0f, +0.04f, "hurrah01.wav"),
        new(VoicePresetKind.FreshYouth, "fresh_youth", "清爽青年", "Fresh Youth",
            "干净利落的清爽青年男声。", 0.0f, 0.00f, "hurrah01.wav"),
        new(VoicePresetKind.CalmMale, "calm_male", "沉稳男声", "Calm Male",
            "低沉稳重的成熟男声，适配硬派/大叔角色。", -2.5f, -0.08f, "hurrah01.wav"),
        new(VoicePresetKind.NeutralVoice, "neutral_voice", "中性声线", "Neutral Voice",
            "均衡通透的中性声线，适配无性别倾向或中性气质角色。", +0.5f, +0.02f, "hurrah01.wav")
    ];

    public static IReadOnlyList<VoicePresetProfile> All => Profiles;

    public static VoicePresetProfile Get(VoicePresetKind kind) =>
        Profiles.First(p => p.Kind == kind);

    public static bool TryGetById(string? id, out VoicePresetProfile? profile)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            foreach (var p in Profiles)
            {
                if (string.Equals(p.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    profile = p;
                    return true;
                }
            }
        }
        profile = null;
        return false;
    }

    /// <summary>
    /// Returns the L4D2 voice actor folder name for the given survivor
    /// (e.g., <c>teenangst</c>, <c>producer</c>, <c>gambler</c>, <c>mechanic</c>, <c>coach</c>, <c>namvet</c>, <c>biker</c>, <c>manager</c>).
    /// </summary>
    public static string GetSurvivorVoiceActorFolder(SurvivorKind survivor) =>
        SurvivorTemplateCatalog.Get(survivor).Codename.ToLowerInvariant();

    /// <summary>
    /// Returns the VPK-internal voice directory prefix (<c>sound/player/survivor/voice/&lt;actor&gt;/</c>).
    /// </summary>
    public static string GetSurvivorVoiceDirectory(SurvivorKind survivor) =>
        $"sound/player/survivor/voice/{GetSurvivorVoiceActorFolder(survivor)}/";

    /// <summary>
    /// Maps a clip filename (or relative subpath) into its canonical L4D2 VPK path
    /// (<c>sound/player/survivor/voice/&lt;actor&gt;/&lt;clip&gt;.wav</c>).
    /// </summary>
    public static string MapClipToVpkPath(SurvivorKind survivor, string clipFileNameOrRelative)
    {
        if (string.IsNullOrWhiteSpace(clipFileNameOrRelative))
            throw new ArgumentException("Voice clip filename cannot be empty.", nameof(clipFileNameOrRelative));

        string norm = clipFileNameOrRelative.Replace('\\', '/').Trim().TrimStart('/');
        string voiceDir = GetSurvivorVoiceDirectory(survivor);

        // If already prefixed with sound/player/survivor/voice/<actor>/, normalize casing and preserve subpath
        if (norm.StartsWith("sound/player/survivor/voice/", StringComparison.OrdinalIgnoreCase))
        {
            string afterVoice = norm["sound/player/survivor/voice/".Length..];
            int slash = afterVoice.IndexOf('/');
            string leaf = slash >= 0 ? afterVoice[(slash + 1)..] : afterVoice;
            norm = leaf;
        }
        else if (norm.StartsWith("player/survivor/voice/", StringComparison.OrdinalIgnoreCase))
        {
            string afterVoice = norm["player/survivor/voice/".Length..];
            int slash = afterVoice.IndexOf('/');
            string leaf = slash >= 0 ? afterVoice[(slash + 1)..] : afterVoice;
            norm = leaf;
        }

        if (!norm.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            norm += ".wav";

        return (voiceDir + norm).ToLowerInvariant();
    }

    public static string ComputeSha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string SerializeManifest(VoicePackManifest manifest) =>
        JsonSerializer.Serialize(manifest, JsonOptions);

    public static VoicePackManifest DeserializeManifest(string json) =>
        JsonSerializer.Deserialize<VoicePackManifest>(json, JsonOptions)
        ?? throw new InvalidDataException("VoicePackManifest JSON deserialized to null.");

    public static List<string> ValidateManifest(VoicePackManifest manifest)
    {
        var errors = new List<string>();
        if (manifest.SchemaVersion != VoicePackManifest.CurrentSchemaVersion)
            errors.Add($"Unsupported schemaVersion: {manifest.SchemaVersion}");
        if (string.IsNullOrWhiteSpace(manifest.PackId))
            errors.Add("PackId is empty.");
        if (!Enum.IsDefined(manifest.PresetKind))
            errors.Add($"Invalid PresetKind: {manifest.PresetKind}");
        if (!Enum.IsDefined(manifest.TargetSurvivor))
            errors.Add($"Invalid TargetSurvivor: {manifest.TargetSurvivor}");
        string expectedActor = GetSurvivorVoiceActorFolder(manifest.TargetSurvivor);
        if (!string.Equals(manifest.ActorFolder, expectedActor, StringComparison.OrdinalIgnoreCase))
            errors.Add($"ActorFolder '{manifest.ActorFolder}' does not match {manifest.TargetSurvivor} ('{expectedActor}').");
        if (manifest.TotalClipCount != manifest.Clips.Count)
            errors.Add($"TotalClipCount ({manifest.TotalClipCount}) != Clips.Count ({manifest.Clips.Count}).");
        if (string.IsNullOrWhiteSpace(manifest.PackSha256) || manifest.PackSha256.Length != 64)
            errors.Add("PackSha256 must be a 64-character hex SHA-256 digest.");
        return errors;
    }
}
