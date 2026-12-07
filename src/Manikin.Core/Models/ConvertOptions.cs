using System.Numerics;

namespace Manikin.Core.Models;

public enum SurvivorKind
{
    Zoey,
    Rochelle,
    Nick,
    Ellis,
    Coach,
    Bill,
    Francis,
    Louis
}

/// <summary>
/// Three-state part visibility mode for UI binding and L4N (Left4Neko) dynamic bodygroup toggles:
/// AlwaysVisible = merged into permanent $Model chunks,
/// Hidden = stripped and excluded from export,
/// BodygroupToggle = exported as an independent $BodyGroup with a blank state (max 31 due to Source 32-bit bodygroup mask).
/// </summary>
public enum PartExportMode
{
    AlwaysVisible = 0,
    Hidden = 1,
    BodygroupToggle = 2
}

public enum CompilerKind
{
    Auto = 0,
    StudioMdl = 1,
    NekoMdl = 2
}

public sealed class ConvertOptions
{
    public const int MaxL4nBodygroups = 31;
    public const int MaxTotalStudioBodyparts = 32;
    public const int StudioMdlSafeTriangleLimit = 42_000;

    public SurvivorKind TargetSurvivor { get; set; } = SurvivorKind.Zoey;

    public string AddonTitle { get; set; } = string.Empty;
    public string AddonAuthor { get; set; } = "Manikin";
    public string AddonDescription { get; set; } = "Converted from VRChat avatar using Manikin.";
    public string ModelNamespace { get; set; } = string.Empty;

    public Dictionary<string, PartExportMode> PartModes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional L4N bodygroup group name per mesh part (e.g. "coat" for merged multi-part toggle,
    /// or "hair" for mutually exclusive multi-hair switching).
    /// Parts sharing the same (GroupName, OptionIndex) are merged into a single .smd studio option.
    /// </summary>
    public Dictionary<string, string> PartBodygroupGroups { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional option slot index (1..8, default 1) per mesh part inside its L4N bodygroup.
    /// Parts sharing the same (GroupName, OptionIndex) toggle on/off together in one .smd file;
    /// parts in the same group with different OptionIndex values become mutually exclusive choices.
    /// </summary>
    public Dictionary<string, int> PartBodygroupOptions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional per-group override controlling whether to append a <c>blank</c> (all-off) state
    /// to a named $BodyGroup. When omitted:
    /// - 1 option slot in group => IncludeBlank = true (so the merged set can be toggled off).
    /// - 2+ distinct option slots in group => IncludeBlank = false (pure A/B swap without blank/bald state).
    /// </summary>
    public Dictionary<string, bool> BodygroupIncludeBlankOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional per-part override controlling whether a mesh part is included in first-person
    /// viewmodel arms (<c>v_arms</c>). When omitted, <c>AvatarRetargetPipeline.RecommendIncludeInFirstPersonArms</c>
    /// selects bare humanoid body/hand parts by default and excludes outer wide sleeves.
    /// </summary>
    public Dictionary<string, bool> FirstPersonArmPartOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional per-PhysBone-chain override keyed by <see cref="PhysBoneChainInfo.RootBoneName"/>.
    /// When omitted, <c>AvatarRetargetPipeline.InspectPhysBoneChains</c> enables all active PhysBone chains by default.
    /// </summary>
    public Dictionary<string, bool> PhysBoneChainOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool MatchReferenceHeight { get; set; } = true;
    public bool UniformMedianSurvivorHeight { get; set; } = false;
    public float HeightScale { get; set; } = 1.0f;
    public float GroundOffsetInches { get; set; } = 0.0f;
    public float ArmFoldAngleDeg { get; set; } = 0.0f;
    public Vector3 WeaponHandOffset { get; set; } = Vector3.Zero;
    public bool EnableProportionTrick { get; set; } = true;
    public bool EnableJiggleBones { get; set; } = true;
    public float JiggleConeAngleDeg { get; set; } = 15.0f;
    public float JiggleStiffness { get; set; } = 85.0f;
    public float JiggleDamping { get; set; } = 10.0f;
    public int MaxJiggleBoneCount { get; set; } = 72;
    public bool SkirtThighBlend { get; set; } = true;
    public bool UnlitSelfIllum { get; set; } = false;
    public bool EnableAnimeLightwarp { get; set; } = true;
    public bool EnableAlphaTestCutout { get; set; } = true;
    public bool EnableOutline { get; set; } = false;
    public float OutlineWidthInches { get; set; } = 0.08f;
    public bool GenerateFirstPersonArms { get; set; } = true;
    public bool GenerateVguiIcons { get; set; } = true;

    public int MaxTextureSize { get; set; } = 1024;
    public bool CompressTextures { get; set; } = true;
    public int MaxBoneCount { get; set; } = 124;

    public CompilerKind PreferredCompiler { get; set; } = CompilerKind.Auto;
    public string? CustomL4d2RootPath { get; set; }
    public string? CustomCompilerPath { get; set; }
    public string? CustomNekoMdlPath { get; set; }
    public string? CustomVguiPortraitPath { get; set; }
    public byte[]? CustomVguiPortraitBytes { get; set; }
    public string? CustomVguiIncapPortraitPath { get; set; }
    public byte[]? CustomVguiIncapPortraitBytes { get; set; }
    public VguiPortraitSettings PortraitSettings { get; set; } = new();
    public bool KeepWorkingDirectory { get; set; } = false;
    public string? WorkingDirectoryOverride { get; set; }

    public ConvertOptions Clone(SurvivorKind? overrideSurvivor = null)
    {
        var copy = new ConvertOptions
        {
            TargetSurvivor = overrideSurvivor ?? TargetSurvivor,
            AddonTitle = AddonTitle,
            AddonAuthor = AddonAuthor,
            AddonDescription = AddonDescription,
            ModelNamespace = ModelNamespace,
            MatchReferenceHeight = MatchReferenceHeight,
            UniformMedianSurvivorHeight = UniformMedianSurvivorHeight,
            HeightScale = HeightScale,
            GroundOffsetInches = GroundOffsetInches,
            ArmFoldAngleDeg = ArmFoldAngleDeg,
            WeaponHandOffset = WeaponHandOffset,
            EnableProportionTrick = EnableProportionTrick,
            EnableJiggleBones = EnableJiggleBones,
            JiggleConeAngleDeg = JiggleConeAngleDeg,
            JiggleStiffness = JiggleStiffness,
            JiggleDamping = JiggleDamping,
            MaxJiggleBoneCount = MaxJiggleBoneCount,
            SkirtThighBlend = SkirtThighBlend,
            UnlitSelfIllum = UnlitSelfIllum,
            EnableAnimeLightwarp = EnableAnimeLightwarp,
            EnableAlphaTestCutout = EnableAlphaTestCutout,
            EnableOutline = EnableOutline,
            OutlineWidthInches = OutlineWidthInches,
            GenerateFirstPersonArms = GenerateFirstPersonArms,
            GenerateVguiIcons = GenerateVguiIcons,
            MaxTextureSize = MaxTextureSize,
            CompressTextures = CompressTextures,
            MaxBoneCount = MaxBoneCount,
            PreferredCompiler = PreferredCompiler,
            CustomL4d2RootPath = CustomL4d2RootPath,
            CustomCompilerPath = CustomCompilerPath,
            CustomNekoMdlPath = CustomNekoMdlPath,
            CustomVguiPortraitPath = CustomVguiPortraitPath,
            CustomVguiPortraitBytes = CustomVguiPortraitBytes,
            CustomVguiIncapPortraitPath = CustomVguiIncapPortraitPath,
            CustomVguiIncapPortraitBytes = CustomVguiIncapPortraitBytes,
            PortraitSettings = (PortraitSettings ?? new VguiPortraitSettings()).Clone(),
            KeepWorkingDirectory = KeepWorkingDirectory,
            WorkingDirectoryOverride = WorkingDirectoryOverride
        };

        foreach (var kv in PartModes)
            copy.PartModes[kv.Key] = kv.Value;
        foreach (var kv in PartBodygroupGroups)
            copy.PartBodygroupGroups[kv.Key] = kv.Value;
        foreach (var kv in PartBodygroupOptions)
            copy.PartBodygroupOptions[kv.Key] = kv.Value;
        foreach (var kv in BodygroupIncludeBlankOverrides)
            copy.BodygroupIncludeBlankOverrides[kv.Key] = kv.Value;
        foreach (var kv in FirstPersonArmPartOverrides)
            copy.FirstPersonArmPartOverrides[kv.Key] = kv.Value;
        foreach (var kv in PhysBoneChainOverrides)
            copy.PhysBoneChainOverrides[kv.Key] = kv.Value;

        return copy;
    }

    /// <summary>
    /// Deterministic cache key covering every option that affects live true-MDL / v_arms compilation,
    /// including per-part 3P visibility modes, per-part 1P arm overrides, and PhysBone chain toggles.
    /// </summary>
    public string BuildLivePreviewCacheSignature()
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var partsKey = string.Join("|", PartModes
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Key}:{(int)kv.Value}"));
        var fpPartsKey = string.Join("|", FirstPersonArmPartOverrides
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Key}:{(kv.Value ? '1' : '0')}"));
        var jiggleKey = string.Join("|", PhysBoneChainOverrides
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Key}:{(kv.Value ? '1' : '0')}"));
        return string.Create(inv,
            $"{TargetSurvivor}|{MatchReferenceHeight}|{UniformMedianSurvivorHeight}|{HeightScale:F3}|{GroundOffsetInches:F2}|" +
            $"{ArmFoldAngleDeg:F1}|{WeaponHandOffset.Y:F2}|{EnableProportionTrick}|" +
            $"{EnableJiggleBones}|{JiggleConeAngleDeg:F1}|{JiggleStiffness:F1}|{JiggleDamping:F1}|" +
            $"{UnlitSelfIllum}|{EnableAnimeLightwarp}|{EnableAlphaTestCutout}|{EnableOutline}|" +
            $"{GenerateFirstPersonArms}|{partsKey}|{fpPartsKey}|{jiggleKey}");
    }
}

public sealed class ConversionReport
{
    public bool Success { get; set; }
    public string OutputVpkPath { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public string CompilerUsed { get; set; } = string.Empty;
    public SurvivorKind TargetSurvivor { get; set; }
    public int OriginalBoneCount { get; set; }
    public int FinalBoneCount { get; set; }
    public int CollapsedBoneCount { get; set; }
    public int JiggleBoneCount { get; set; }
    public int ExportedTriangleCount { get; set; }
    public int ExportedMeshChunks { get; set; }
    public int ExportedBodygroups { get; set; }
    public int ExportedTextureCount { get; set; }
    public float AutoArmFoldAppliedDeg { get; set; }
    public float AutoGroundOffsetInches { get; set; }
    public float AutoHeightScaleApplied { get; set; } = 1.0f;
    public bool GeneratedFirstPersonArms { get; set; }
    public List<string> Warnings { get; } = [];
    public List<string> Errors { get; } = [];
    public string CompilerLog { get; set; } = string.Empty;
}

public sealed class BatchConversionReport
{
    public string OutputDirectory { get; init; } = string.Empty;
    public string BaseFileName { get; init; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public IReadOnlyList<ConversionReport> Reports { get; set; } = [];
    public bool AllSucceeded => Reports.Count > 0 && Reports.All(r => r.Success);
    public int SucceededCount => Reports.Count(r => r.Success);
    public List<string> Warnings { get; } = [];
    public List<string> Errors { get; } = [];
}
