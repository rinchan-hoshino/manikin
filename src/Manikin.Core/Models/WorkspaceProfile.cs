using System.Numerics;
using System.Text.Json.Serialization;

namespace Manikin.Core.Models;

/// <summary>
/// Serializable snapshot of all user-tunable <see cref="ConvertOptions"/> fields
/// persisted per-avatar and per-survivor slot in <c>workspace-profile.json</c>.
/// </summary>
public sealed class SavedConvertPreset
{
    public string AddonTitle { get; set; } = string.Empty;
    public Dictionary<string, PartExportMode> PartModes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PartBodygroupGroups { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> PartBodygroupOptions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, bool> BodygroupIncludeBlankOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, bool> FirstPersonArmPartOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, bool> PhysBoneChainOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool EnableJiggleBones { get; set; } = true;
    public float JiggleConeAngleDeg { get; set; } = 15.0f;
    public float JiggleStiffness { get; set; } = 85.0f;
    public float JiggleDamping { get; set; } = 10.0f;
    public int MaxJiggleBoneCount { get; set; } = 72;

    public bool MatchReferenceHeight { get; set; } = true;
    public bool UniformMedianSurvivorHeight { get; set; } = false;
    public bool EnableProportionTrick { get; set; } = true;
    public float HeightScale { get; set; } = 1.0f;
    public float GroundOffsetInches { get; set; } = 0.0f;
    public float ArmFoldAngleDeg { get; set; } = 0.0f;
    public float WeaponHandOffsetX { get; set; }
    public float WeaponHandOffsetY { get; set; }
    public float WeaponHandOffsetZ { get; set; }

    public bool UnlitSelfIllum { get; set; } = false;
    public bool EnableAnimeLightwarp { get; set; } = true;
    public bool EnableAlphaTestCutout { get; set; } = true;
    public bool EnableOutline { get; set; } = false;
    public bool GenerateFirstPersonArms { get; set; } = true;
    public bool GenerateVguiIcons { get; set; } = true;
    public VguiPortraitSettings PortraitSettings { get; set; } = new();

    public static SavedConvertPreset FromConvertOptions(ConvertOptions options)
    {
        var preset = new SavedConvertPreset
        {
            AddonTitle = options.AddonTitle ?? string.Empty,
            EnableJiggleBones = options.EnableJiggleBones,
            JiggleConeAngleDeg = options.JiggleConeAngleDeg,
            JiggleStiffness = options.JiggleStiffness,
            JiggleDamping = options.JiggleDamping,
            MaxJiggleBoneCount = options.MaxJiggleBoneCount,
            MatchReferenceHeight = options.MatchReferenceHeight,
            UniformMedianSurvivorHeight = options.UniformMedianSurvivorHeight,
            EnableProportionTrick = options.EnableProportionTrick,
            HeightScale = options.HeightScale,
            GroundOffsetInches = options.GroundOffsetInches,
            ArmFoldAngleDeg = options.ArmFoldAngleDeg,
            WeaponHandOffsetX = options.WeaponHandOffset.X,
            WeaponHandOffsetY = options.WeaponHandOffset.Y,
            WeaponHandOffsetZ = options.WeaponHandOffset.Z,
            UnlitSelfIllum = options.UnlitSelfIllum,
            EnableAnimeLightwarp = options.EnableAnimeLightwarp,
            EnableAlphaTestCutout = options.EnableAlphaTestCutout,
            EnableOutline = options.EnableOutline,
            GenerateFirstPersonArms = options.GenerateFirstPersonArms,
            GenerateVguiIcons = options.GenerateVguiIcons,
            PortraitSettings = (options.PortraitSettings ?? new VguiPortraitSettings()).Clone()
        };

        foreach (var kv in options.PartModes)
            preset.PartModes[kv.Key] = kv.Value;
        foreach (var kv in options.PartBodygroupGroups)
            preset.PartBodygroupGroups[kv.Key] = kv.Value;
        foreach (var kv in options.PartBodygroupOptions)
            preset.PartBodygroupOptions[kv.Key] = kv.Value;
        foreach (var kv in options.BodygroupIncludeBlankOverrides)
            preset.BodygroupIncludeBlankOverrides[kv.Key] = kv.Value;
        foreach (var kv in options.FirstPersonArmPartOverrides)
            preset.FirstPersonArmPartOverrides[kv.Key] = kv.Value;
        foreach (var kv in options.PhysBoneChainOverrides)
            preset.PhysBoneChainOverrides[kv.Key] = kv.Value;

        return preset;
    }

    public SavedConvertPreset Clone()
    {
        var copy = new SavedConvertPreset
        {
            AddonTitle = AddonTitle,
            EnableJiggleBones = EnableJiggleBones,
            JiggleConeAngleDeg = JiggleConeAngleDeg,
            JiggleStiffness = JiggleStiffness,
            JiggleDamping = JiggleDamping,
            MaxJiggleBoneCount = MaxJiggleBoneCount,
            MatchReferenceHeight = MatchReferenceHeight,
            UniformMedianSurvivorHeight = UniformMedianSurvivorHeight,
            EnableProportionTrick = EnableProportionTrick,
            HeightScale = HeightScale,
            GroundOffsetInches = GroundOffsetInches,
            ArmFoldAngleDeg = ArmFoldAngleDeg,
            WeaponHandOffsetX = WeaponHandOffsetX,
            WeaponHandOffsetY = WeaponHandOffsetY,
            WeaponHandOffsetZ = WeaponHandOffsetZ,
            UnlitSelfIllum = UnlitSelfIllum,
            EnableAnimeLightwarp = EnableAnimeLightwarp,
            EnableAlphaTestCutout = EnableAlphaTestCutout,
            EnableOutline = EnableOutline,
            GenerateFirstPersonArms = GenerateFirstPersonArms,
            GenerateVguiIcons = GenerateVguiIcons,
            PortraitSettings = (PortraitSettings ?? new VguiPortraitSettings()).Clone()
        };

        foreach (var kv in PartModes) copy.PartModes[kv.Key] = kv.Value;
        foreach (var kv in PartBodygroupGroups) copy.PartBodygroupGroups[kv.Key] = kv.Value;
        foreach (var kv in PartBodygroupOptions) copy.PartBodygroupOptions[kv.Key] = kv.Value;
        foreach (var kv in BodygroupIncludeBlankOverrides) copy.BodygroupIncludeBlankOverrides[kv.Key] = kv.Value;
        foreach (var kv in FirstPersonArmPartOverrides) copy.FirstPersonArmPartOverrides[kv.Key] = kv.Value;
        foreach (var kv in PhysBoneChainOverrides) copy.PhysBoneChainOverrides[kv.Key] = kv.Value;
        return copy;
    }

    public ConvertOptions ToConvertOptions(
        SurvivorKind survivor,
        byte[]? portraitBytes = null,
        byte[]? incapPortraitBytes = null)
    {
        var opts = new ConvertOptions { TargetSurvivor = survivor };
        ApplyToConvertOptions(opts, replacePartDictionaries: true);
        opts.CustomVguiPortraitBytes = portraitBytes;
        opts.CustomVguiIncapPortraitBytes = incapPortraitBytes;
        return opts;
    }

    public void ApplyToConvertOptions(ConvertOptions options, bool replacePartDictionaries = true)
    {
        if (!string.IsNullOrWhiteSpace(AddonTitle))
            options.AddonTitle = AddonTitle;

        options.EnableJiggleBones = EnableJiggleBones;
        options.JiggleConeAngleDeg = JiggleConeAngleDeg;
        options.JiggleStiffness = JiggleStiffness;
        options.JiggleDamping = JiggleDamping;
        options.MaxJiggleBoneCount = MaxJiggleBoneCount > 0 ? MaxJiggleBoneCount : 56;
        options.MatchReferenceHeight = MatchReferenceHeight;
        options.UniformMedianSurvivorHeight = UniformMedianSurvivorHeight;
        options.EnableProportionTrick = EnableProportionTrick;
        options.HeightScale = HeightScale is > 0.1f and < 10f ? HeightScale : 1.0f;
        options.GroundOffsetInches = GroundOffsetInches;
        options.ArmFoldAngleDeg = ArmFoldAngleDeg;
        options.WeaponHandOffset = new Vector3(WeaponHandOffsetX, WeaponHandOffsetY, WeaponHandOffsetZ);
        options.UnlitSelfIllum = UnlitSelfIllum;
        options.EnableAnimeLightwarp = EnableAnimeLightwarp;
        options.EnableAlphaTestCutout = EnableAlphaTestCutout;
        options.EnableOutline = EnableOutline;
        options.GenerateFirstPersonArms = GenerateFirstPersonArms;
        options.GenerateVguiIcons = GenerateVguiIcons;
        options.PortraitSettings = (PortraitSettings ?? new VguiPortraitSettings()).Clone();

        if (replacePartDictionaries)
        {
            options.PartModes.Clear();
            options.PartBodygroupGroups.Clear();
            options.PartBodygroupOptions.Clear();
            options.BodygroupIncludeBlankOverrides.Clear();
            options.FirstPersonArmPartOverrides.Clear();
            options.PhysBoneChainOverrides.Clear();
        }

        foreach (var kv in PartModes)
            options.PartModes[kv.Key] = kv.Value;
        foreach (var kv in PartBodygroupGroups)
            options.PartBodygroupGroups[kv.Key] = kv.Value;
        foreach (var kv in PartBodygroupOptions)
            options.PartBodygroupOptions[kv.Key] = kv.Value;
        foreach (var kv in BodygroupIncludeBlankOverrides)
            options.BodygroupIncludeBlankOverrides[kv.Key] = kv.Value;
        foreach (var kv in FirstPersonArmPartOverrides)
            options.FirstPersonArmPartOverrides[kv.Key] = kv.Value;
        foreach (var kv in PhysBoneChainOverrides)
            options.PhysBoneChainOverrides[kv.Key] = kv.Value;
    }

    public bool ContentEquals(SavedConvertPreset? other)
    {
        if (other is null)
            return false;

        static bool FloatEq(float a, float b) => MathF.Abs(a - b) <= 1e-4f;

        if (!string.Equals((AddonTitle ?? string.Empty).Trim(), (other.AddonTitle ?? string.Empty).Trim(), StringComparison.Ordinal))
            return false;
        if (EnableJiggleBones != other.EnableJiggleBones ||
            !FloatEq(JiggleConeAngleDeg, other.JiggleConeAngleDeg) ||
            !FloatEq(JiggleStiffness, other.JiggleStiffness) ||
            !FloatEq(JiggleDamping, other.JiggleDamping) ||
            MaxJiggleBoneCount != other.MaxJiggleBoneCount ||
            MatchReferenceHeight != other.MatchReferenceHeight ||
            UniformMedianSurvivorHeight != other.UniformMedianSurvivorHeight ||
            EnableProportionTrick != other.EnableProportionTrick ||
            !FloatEq(HeightScale, other.HeightScale) ||
            !FloatEq(GroundOffsetInches, other.GroundOffsetInches) ||
            !FloatEq(ArmFoldAngleDeg, other.ArmFoldAngleDeg) ||
            !FloatEq(WeaponHandOffsetX, other.WeaponHandOffsetX) ||
            !FloatEq(WeaponHandOffsetY, other.WeaponHandOffsetY) ||
            !FloatEq(WeaponHandOffsetZ, other.WeaponHandOffsetZ) ||
            UnlitSelfIllum != other.UnlitSelfIllum ||
            EnableAnimeLightwarp != other.EnableAnimeLightwarp ||
            EnableAlphaTestCutout != other.EnableAlphaTestCutout ||
            EnableOutline != other.EnableOutline ||
            GenerateFirstPersonArms != other.GenerateFirstPersonArms ||
            GenerateVguiIcons != other.GenerateVguiIcons)
        {
            return false;
        }

        return (PortraitSettings ?? new VguiPortraitSettings()).ContentEquals(other.PortraitSettings) &&
               DictEquals(PartModes, other.PartModes) &&
               StringDictEquals(PartBodygroupGroups, other.PartBodygroupGroups) &&
               DictEquals(PartBodygroupOptions, other.PartBodygroupOptions) &&
               DictEquals(BodygroupIncludeBlankOverrides, other.BodygroupIncludeBlankOverrides) &&
               DictEquals(FirstPersonArmPartOverrides, other.FirstPersonArmPartOverrides) &&
               DictEquals(PhysBoneChainOverrides, other.PhysBoneChainOverrides);
    }

    private static bool DictEquals<TValue>(Dictionary<string, TValue> a, Dictionary<string, TValue> b)
        where TValue : notnull
    {
        if (a.Count != b.Count)
            return false;

        foreach (var kv in a)
        {
            if (!b.TryGetValue(kv.Key, out var otherVal) || !EqualityComparer<TValue>.Default.Equals(kv.Value, otherVal))
                return false;
        }
        return true;
    }

    private static bool StringDictEquals(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        if (a.Count != b.Count)
            return false;

        foreach (var kv in a)
        {
            if (!b.TryGetValue(kv.Key, out var otherVal) ||
                !string.Equals((kv.Value ?? string.Empty).Trim(), (otherVal ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}

public sealed class SurvivorSlotBinding
{
    public SurvivorKind Survivor { get; set; }
    public string SourcePath { get; set; } = string.Empty;
    public string? AvatarEntryId { get; set; }
    public string AvatarDisplayName { get; set; } = string.Empty;
    public SavedConvertPreset OptionsPreset { get; set; } = new();
    public string? CachedPortraitPath { get; set; }
    public string? CachedIncapPortraitPath { get; set; }

    public SurvivorSlotBinding Clone() => new()
    {
        Survivor = Survivor,
        SourcePath = SourcePath,
        AvatarEntryId = AvatarEntryId,
        AvatarDisplayName = AvatarDisplayName,
        OptionsPreset = OptionsPreset.Clone(),
        CachedPortraitPath = CachedPortraitPath,
        CachedIncapPortraitPath = CachedIncapPortraitPath
    };
}

public sealed class NamedRosterPreset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = WorkspaceProfile.DefaultPresetName;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public Dictionary<SurvivorKind, SurvivorSlotBinding> Bindings { get; set; } = new();

    public NamedRosterPreset Clone(string? newId = null, string? newName = null)
    {
        var copy = new NamedRosterPreset
        {
            Id = string.IsNullOrWhiteSpace(newId) ? Guid.NewGuid().ToString("N")[..12] : newId.Trim(),
            Name = string.IsNullOrWhiteSpace(newName) ? Name : newName.Trim(),
            UpdatedAtUtc = DateTime.UtcNow,
            Bindings = new Dictionary<SurvivorKind, SurvivorSlotBinding>(Bindings.Count)
        };

        foreach (var kv in Bindings)
        {
            if (kv.Value is not null)
                copy.Bindings[kv.Key] = kv.Value.Clone();
        }

        return copy;
    }
}

public sealed class WorkspaceProfile
{
    public const string DefaultPresetName = "默认方案";

    public string? LastOutputDirectory { get; set; }
    public string? LastUnityProjectPath { get; set; }
    public SurvivorKind LastSelectedSurvivor { get; set; } = SurvivorKind.Zoey;

    public Dictionary<string, SavedConvertPreset> AvatarPresets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<NamedRosterPreset> Presets { get; set; } = new();
    public string ActivePresetId { get; set; } = string.Empty;

    /// <summary>
    /// Legacy v0.11/v0.12 top-level bindings kept in sync with the active preset for
    /// lossless backward migration and compatibility.
    /// </summary>
    [JsonPropertyName("SurvivorBindings")]
    public Dictionary<SurvivorKind, SurvivorSlotBinding> SurvivorBindings { get; set; } = new();

    public static WorkspaceProfile CreateDefault()
    {
        var profile = new WorkspaceProfile();
        profile.EnsurePresetsInitialized();
        return profile;
    }

    public NamedRosterPreset EnsurePresetsInitialized()
    {
        Presets ??= new List<NamedRosterPreset>();
        SurvivorBindings ??= new Dictionary<SurvivorKind, SurvivorSlotBinding>();

        if (Presets.Count == 0)
        {
            var migratedBindings = new Dictionary<SurvivorKind, SurvivorSlotBinding>();
            foreach (var kv in SurvivorBindings)
            {
                if (kv.Value is null) continue;
                var cloned = kv.Value.Clone();
                cloned.Survivor = kv.Key;
                migratedBindings[kv.Key] = cloned;
            }

            var initial = new NamedRosterPreset
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Name = DefaultPresetName,
                UpdatedAtUtc = DateTime.UtcNow,
                Bindings = migratedBindings
            };
            Presets.Add(initial);
            ActivePresetId = initial.Id;
            SurvivorBindings = initial.Bindings;
            return initial;
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Presets.Count; i++)
        {
            var preset = Presets[i];
            if (preset is null)
            {
                preset = new NamedRosterPreset
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    Name = i == 0 ? DefaultPresetName : $"方案 {i + 1}",
                    UpdatedAtUtc = DateTime.UtcNow
                };
                Presets[i] = preset;
            }

            if (string.IsNullOrWhiteSpace(preset.Id) || !seenIds.Add(preset.Id))
            {
                string nextId;
                do
                {
                    nextId = Guid.NewGuid().ToString("N")[..12];
                } while (!seenIds.Add(nextId));
                preset.Id = nextId;
            }

            if (string.IsNullOrWhiteSpace(preset.Name))
                preset.Name = i == 0 ? DefaultPresetName : $"方案 {i + 1}";
            else
                preset.Name = preset.Name.Trim();

            preset.Bindings ??= new Dictionary<SurvivorKind, SurvivorSlotBinding>();
        }

        var active = Presets.FirstOrDefault(p => string.Equals(p.Id, ActivePresetId, StringComparison.OrdinalIgnoreCase))
                     ?? Presets[0];
        ActivePresetId = active.Id;
        SurvivorBindings = active.Bindings;
        return active;
    }

    public NamedRosterPreset GetActivePreset() => EnsurePresetsInitialized();

    public bool SelectPreset(string? presetId)
    {
        EnsurePresetsInitialized();
        if (string.IsNullOrWhiteSpace(presetId))
            return false;

        var target = Presets.FirstOrDefault(p => string.Equals(p.Id, presetId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (target is null)
            return false;

        ActivePresetId = target.Id;
        SurvivorBindings = target.Bindings;
        return true;
    }

    public NamedRosterPreset CreatePreset(string? name = null)
    {
        EnsurePresetsInitialized();
        string resolvedName = string.IsNullOrWhiteSpace(name)
            ? GenerateNextPresetName()
            : name.Trim();

        var created = new NamedRosterPreset
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = resolvedName,
            UpdatedAtUtc = DateTime.UtcNow,
            Bindings = new Dictionary<SurvivorKind, SurvivorSlotBinding>()
        };
        Presets.Add(created);
        ActivePresetId = created.Id;
        SurvivorBindings = created.Bindings;
        return created;
    }

    public NamedRosterPreset DuplicateActivePreset(string? name = null)
    {
        var active = EnsurePresetsInitialized();
        string resolvedName = string.IsNullOrWhiteSpace(name)
            ? GenerateDuplicatePresetName(active.Name)
            : name.Trim();

        var copy = active.Clone(newName: resolvedName);
        Presets.Add(copy);
        ActivePresetId = copy.Id;
        SurvivorBindings = copy.Bindings;
        return copy;
    }

    public bool RenameActivePreset(string? newName)
    {
        var active = EnsurePresetsInitialized();
        string trimmed = (newName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;

        active.Name = trimmed;
        active.UpdatedAtUtc = DateTime.UtcNow;
        return true;
    }

    public NamedRosterPreset DeleteActivePreset()
    {
        var active = EnsurePresetsInitialized();
        if (Presets.Count <= 1)
        {
            active.Name = DefaultPresetName;
            active.Bindings.Clear();
            active.UpdatedAtUtc = DateTime.UtcNow;
            ActivePresetId = active.Id;
            SurvivorBindings = active.Bindings;
            return active;
        }

        int idx = Presets.FindIndex(p => string.Equals(p.Id, active.Id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
            Presets.RemoveAt(idx);

        int nextIdx = Math.Clamp(idx, 0, Presets.Count - 1);
        var nextActive = Presets[nextIdx];
        ActivePresetId = nextActive.Id;
        SurvivorBindings = nextActive.Bindings;
        return nextActive;
    }

    private string GenerateNextPresetName()
    {
        var existingNames = new HashSet<string>(Presets.Select(p => p.Name.Trim()), StringComparer.OrdinalIgnoreCase);
        int n = Math.Max(2, Presets.Count + 1);
        while (existingNames.Contains($"方案 {n}"))
            n++;
        return $"方案 {n}";
    }

    private string GenerateDuplicatePresetName(string sourceName)
    {
        var existingNames = new HashSet<string>(Presets.Select(p => p.Name.Trim()), StringComparer.OrdinalIgnoreCase);
        string baseName = string.IsNullOrWhiteSpace(sourceName) ? DefaultPresetName : sourceName.Trim();
        string candidate = $"{baseName} 副本";
        if (!existingNames.Contains(candidate))
            return candidate;

        int n = 2;
        while (existingNames.Contains($"{baseName} 副本 {n}"))
            n++;
        return $"{baseName} 副本 {n}";
    }

    public static string MakeAvatarKey(string? sourcePath, string? avatarEntryId)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return $"::{(avatarEntryId ?? string.Empty).Trim()}";

        string full;
        try
        {
            full = Path.GetFullPath(sourcePath.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            full = sourcePath.Trim();
        }

        return $"{full}::{(avatarEntryId ?? string.Empty).Trim()}";
    }
}

/// <summary>
/// Single survivor entry for heterogeneous multi-survivor roster batch compilation.
/// </summary>
public sealed class RosterCompileItem
{
    public required SurvivorKind Survivor { get; init; }
    public required AvatarScene Scene { get; init; }
    public required ConvertOptions Options { get; init; }
    public string? DisplayName { get; init; }
}
