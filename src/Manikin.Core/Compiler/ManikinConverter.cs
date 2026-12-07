using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;

namespace Manikin.Core.Compiler;

public sealed record ConversionProgress(string Stage, int Percent, string Message);

public sealed class AvatarPartSummary
{
    public string Name { get; init; } = string.Empty;
    public int TriangleCount { get; init; }
    public int VertexCount { get; init; }
    public bool DefaultActive { get; init; } = true;
    public List<string> MaterialNames { get; } = [];
    public PartExportMode RecommendedMode { get; init; } = PartExportMode.AlwaysVisible;
}

public sealed class AvatarMaterialSummary
{
    public int Index { get; init; }
    public string Name { get; init; } = string.Empty;
    public bool HasTexture { get; init; }
    public string TextureName { get; init; } = string.Empty;
    public bool ForceAlphaTest { get; init; }
}

public sealed class AvatarInspectResult
{
    public string AvatarName { get; init; } = string.Empty;
    public string SourcePath { get; init; } = string.Empty;
    public string SourceFormat { get; init; } = string.Empty;
    public int TotalBones { get; init; }
    public int MatchedHumanoidBones { get; init; }
    public int RequiredCoreHumanoidBones { get; init; }
    public int MatchedCoreHumanoidBones { get; init; }
    public float CoreBoneMatchRate => RequiredCoreHumanoidBones > 0
        ? MatchedCoreHumanoidBones / (float)RequiredCoreHumanoidBones
        : 0f;
    public int SpringBoneCount { get; init; }
    public int TotalTriangles { get; init; }
    public int TotalVertices { get; init; }
    public int EmbeddedTextureCount { get; init; }
    public string? SelectedEntryId { get; init; }
    public List<AvatarPackageEntry> AvailableEntries { get; } = [];
    public List<AvatarPartSummary> Parts { get; } = [];
    public List<AvatarMaterialSummary> Materials { get; } = [];
    public List<string> Diagnostics { get; } = [];
}

[StructLayout(LayoutKind.Sequential)]
public struct PreviewVertex
{
    public Vector3 Position;
    public Vector3 Normal;
    public Vector2 Uv;
}

public sealed class PreviewSubMesh
{
    public int MaterialIndex { get; init; }
    public int StartVertex { get; init; }
    public int VertexCount { get; init; }
}

public sealed class PreviewMeshPart
{
    public string Name { get; init; } = string.Empty;
    public PartExportMode ExportMode { get; set; } = PartExportMode.AlwaysVisible;
    public int BodyPartIndex { get; init; } = -1;
    public string BodyPartName { get; init; } = string.Empty;
    public int SubModelIndex { get; init; }
    public string SubModelName { get; init; } = string.Empty;
    public bool DefaultActive { get; init; } = true;
    public int GeometryVersion { get; set; } = 1;
    public PreviewVertex[] Vertices { get; init; } = [];
    public List<PreviewSubMesh> SubMeshes { get; } = [];
    public int TriangleCount => Vertices.Length / 3;
}

public sealed class PreviewBone
{
    public int Id { get; init; }
    public int ParentId { get; init; }
    public string Name { get; init; } = string.Empty;
    public Vector3 WorldPosition { get; init; }
    public bool IsJiggleBone { get; init; }
    public bool IsCoreValveBone { get; init; }
}

public sealed class PreviewMaterial
{
    public int Index { get; init; }
    public string Name { get; init; } = string.Empty;
    public Vector4 BaseColor { get; init; } = Vector4.One;
    public byte[]? EncodedTextureBytes { get; init; }
    /// <summary>Optional pre-decoded RGBA8888 pixels (width * height * 4) from compiled VTF textures.</summary>
    public byte[]? DecodedRgbaBytes { get; init; }
    public int TextureWidth { get; init; }
    public int TextureHeight { get; init; }
    public bool ForceAlphaTest { get; init; }
    public MaterialAlphaMode AlphaMode { get; init; } = MaterialAlphaMode.Opaque;
    public float AlphaCutoff { get; init; } = 0.5f;
    public int RenderQueue { get; init; } = -1;
    public MaterialCullMode CullMode { get; init; } = MaterialCullMode.Off;
    public bool IsAdditive { get; init; }
    public bool IsSelfIllum { get; init; }
    public bool IsCompiledVmt { get; init; }
    public string? LightwarpTexturePath { get; init; }
    /// <summary>Optional pre-decoded RGBA8888 pixels of the material's $lightwarptexture .vtf.</summary>
    public byte[]? LightwarpRgbaBytes { get; init; }
    public int LightwarpWidth { get; init; }
    public int LightwarpHeight { get; init; }
    public string? BumpMapTexturePath { get; init; }
    public SourceEngine.SourceVmtMaterial? SourceVmt { get; init; }
    public bool HasExplicitUnityMaterial { get; init; }
}

/// <summary>
/// Retargeted preview geometry and skeleton data ready for direct D3D11 viewport rendering.
/// Coordinates are in Source Engine Z-Up Inches (grounded at Z=0, facing +Y).
/// </summary>
public sealed class AvatarPreviewData
{
    public string AvatarName { get; init; } = string.Empty;
    public SurvivorKind TargetSurvivor { get; init; }
    public List<PreviewMeshPart> Parts { get; } = [];
    public PreviewMeshPart? ViewmodelArmsPart { get; set; }
    public List<PreviewBone> Bones { get; } = [];
    public List<PreviewBone> ReferenceBones { get; } = [];
    public List<PreviewMaterial> Materials { get; } = [];
    public Vector3 BoundsMin { get; init; }
    public Vector3 BoundsMax { get; init; }
    public int OriginalBoneCount { get; init; }
    public int FinalBoneCount { get; init; }
    public int TotalTriangles { get; set; }
    public float AutoArmFoldAppliedDeg { get; init; }
    public float AutoGroundOffsetInches { get; init; }
    public float AutoHeightScaleApplied { get; init; } = 1.0f;
    /// <summary>When true (compiled真 MDL mode), viewport skinning uses Source-exact 3-weight LBS instead of DQS.</summary>
    public bool UseLinearBlendSkinning { get; set; }
    public bool IsCompiledMdlPreview { get; init; }
    public string? CompiledVpkPath { get; init; }
    public string? CompiledMdlRelativePath { get; init; }
    public IReadOnlyList<SourceEngine.SourceMdlBone>? CompiledMdlBones { get; init; }
    public IReadOnlyDictionary<string, SourceEngine.SourceBonePose>? ProportionPredeltaMap { get; init; }
    public RetargetedModel? RetargetedModel { get; init; }
    public List<string> Warnings { get; } = [];
}

public sealed class LivePreviewCompileReport
{
    public bool Success { get; set; }
    public string SandboxDirectory { get; set; } = string.Empty;
    public string MainMdlRelativePath { get; set; } = string.Empty;
    public SurvivorKind TargetSurvivor { get; set; }
    public int VtfReencodedCount { get; set; }
    public int VtfCacheHitCount { get; set; }
    public bool VmtOnlyHotReload { get; set; }
    public bool PropRecompiled { get; set; }
    public bool ShimRecompiled { get; set; }
    public bool MainMdlRecompiled { get; set; }
    public bool ViewmodelArmsRecompiled { get; set; }
    public string CompilerUsed { get; set; } = string.Empty;
    public string CompilerLog { get; set; } = string.Empty;
    public List<string> Warnings { get; } = [];
    public List<string> Errors { get; } = [];
}

public sealed class LivePreviewCompileCache
{
    internal sealed record CachedVtfEntry(
        VtfEncodeResult Result,
        bool DecodedRealTexture);

    internal Dictionary<string, CachedVtfEntry> VtfByContentHash { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string> WrittenVtfHashByPath { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal SurvivorKind? LastTargetSurvivor { get; set; }
    internal string? LastGeometrySignature { get; set; }
    internal string? LastPropSignature { get; set; }
    internal string? LastViewmodelArmsSignature { get; set; }
    internal string? LastMainMdlRelativePath { get; set; }
    internal string? LastPropModelRelativePath { get; set; }
    internal string? LastPropShimModelRelativePath { get; set; }
    internal IReadOnlyDictionary<string, string>? LastDerivedMaterialAliases { get; set; }

    public void Clear()
    {
        VtfByContentHash.Clear();
        WrittenVtfHashByPath.Clear();
        LastTargetSurvivor = null;
        LastGeometrySignature = null;
        LastPropSignature = null;
        LastViewmodelArmsSignature = null;
        LastMainMdlRelativePath = null;
        LastPropModelRelativePath = null;
        LastPropShimModelRelativePath = null;
        LastDerivedMaterialAliases = null;
    }
}

/// <summary>
/// High-level facade for inspecting VRChat avatars, preparing real-time D3D11 previews,
/// compiling isolated L4D2 survivor models, packing .vpk add-ons, and installing them.
/// </summary>
public sealed class ManikinConverter
{
    private static readonly HumanoidBone[] CoreHumanoidRoles =
    [
        HumanoidBone.Hips,
        HumanoidBone.Spine,
        HumanoidBone.Chest,
        HumanoidBone.Neck,
        HumanoidBone.Head,
        HumanoidBone.LeftUpperLeg,
        HumanoidBone.LeftLowerLeg,
        HumanoidBone.LeftFoot,
        HumanoidBone.RightUpperLeg,
        HumanoidBone.RightLowerLeg,
        HumanoidBone.RightFoot,
        HumanoidBone.LeftUpperArm,
        HumanoidBone.LeftLowerArm,
        HumanoidBone.LeftHand,
        HumanoidBone.RightUpperArm,
        HumanoidBone.RightLowerArm,
        HumanoidBone.RightHand
    ];

    public static readonly SurvivorKind[] AllSurvivors =
    [
        SurvivorKind.Zoey,
        SurvivorKind.Rochelle,
        SurvivorKind.Nick,
        SurvivorKind.Ellis,
        SurvivorKind.Coach,
        SurvivorKind.Bill,
        SurvivorKind.Francis,
        SurvivorKind.Louis
    ];

    internal sealed record SharedMaterialBundle(
        string SafeNamespace,
        string MaterialSubDir,
        string MaterialsDir,
        Dictionary<int, string> MaterialSafeNames,
        Dictionary<string, string> BaseMaterialVmts,
        int ExportedTextureCount);

    private sealed record SharedVguiPortraits(
        byte[] PanelVtf,
        byte[] IncapVtf,
        byte[] LobbyVtf,
        byte[] SelectVtf,
        byte[] AddonImageJpg);

    public const int MaxAddonVpkFileNameBytes = 60;

    private static readonly Regex LegacyGuidAddonVpkRegex = new(
        @"^manikin_[0-9a-f]{32}_.+\.vpk$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KeyValuesPairRegex = new(
        "^\\s*\"([^\"]+)\"\\s+\"([^\"]*)\"\\s*$",
        RegexOptions.Compiled);

    /// <summary>
    /// Unified VPK filename formatter used by single-survivor, 8-pack, and roster batch export.
    /// Preserves Unicode letters/digits (including CJK), original case, author prefixes (e.g. <c>AuthorName_</c>),
    /// underscores, and hyphens, formats as <c>{CleanOriginalName}_{survivorLower}.vpk</c>, and stays strictly
    /// within Source Engine's 60 UTF-8 byte filename budget (safe inside <c>char[64]</c>) via Rune-safe truncation.
    /// </summary>
    public static string BuildAddonVpkFileName(
        string? rawName,
        SurvivorKind survivor,
        string? fallbackSceneName = null)
    {
        string survivorLower = survivor.ToString().ToLowerInvariant();
        string codenameLower = SurvivorTemplateCatalog.Get(survivor).Codename.ToLowerInvariant();
        string suffix = $"_{survivorLower}.vpk";

        string stem = CleanOriginalVpkStem(rawName, survivorLower, codenameLower);
        if (string.IsNullOrEmpty(stem))
            stem = CleanOriginalVpkStem(fallbackSceneName, survivorLower, codenameLower);
        if (string.IsNullOrEmpty(stem))
            stem = "Manikin";

        int suffixBytes = Encoding.UTF8.GetByteCount(suffix);
        int maxStemBytes = Math.Max(1, MaxAddonVpkFileNameBytes - suffixBytes);
        if (Encoding.UTF8.GetByteCount(stem) > maxStemBytes)
        {
            string hashSource = !string.IsNullOrWhiteSpace(rawName)
                ? rawName.Trim()
                : (!string.IsNullOrWhiteSpace(fallbackSceneName) ? fallbackSceneName.Trim() : stem);
            string hash4 = ComputeDeterministicHexHash(hashSource)[..4];
            int headMaxBytes = Math.Max(0, maxStemBytes - 5); // "_xxxx" = 5 ASCII bytes
            string head = TruncateUtf8ByRune(stem, headMaxBytes).TrimEnd('_', '.', '-');
            stem = string.IsNullOrEmpty(head) ? hash4 : $"{head}_{hash4}";
        }

        return $"{stem}{suffix}";
    }

    private static string TruncateUtf8ByRune(string text, int maxUtf8Bytes)
    {
        if (string.IsNullOrEmpty(text) || maxUtf8Bytes <= 0)
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        int usedBytes = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            int runeBytes = rune.Utf8SequenceLength;
            if (usedBytes + runeBytes > maxUtf8Bytes)
                break;
            sb.Append(rune);
            usedBytes += runeBytes;
        }
        return sb.ToString();
    }

    private static string CleanOriginalVpkStem(string? input, string survivorLower, string codenameLower)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        string s = input.Trim();

        // Strip trailing .vpk / _8pack / -8pack suffixes (case-insensitive)
        bool stripped;
        do
        {
            stripped = false;
            if (s.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase))
            {
                s = s[..^4].TrimEnd();
                stripped = true;
            }
            else if (s.EndsWith("_8pack", StringComparison.OrdinalIgnoreCase) ||
                     s.EndsWith("-8pack", StringComparison.OrdinalIgnoreCase))
            {
                s = s[..^6].TrimEnd();
                stripped = true;
            }
        } while (stripped);

        // Strip only legacy auto-generated "manikin_{survivor}_" prefix (NEVER strip user/author prefixes)
        if (!string.IsNullOrEmpty(survivorLower))
        {
            string legacyPrefix = $"manikin_{survivorLower}_";
            if (s.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase) && s.Length > legacyPrefix.Length)
            {
                s = s[legacyPrefix.Length..].TrimStart('_', '-', ' ');
            }

            // Strip duplicate trailing survivor display name or codename (e.g. "_zoey", "-Zoey", " (Zoey)", "_teenangst")
            string[] duplicateTrailers = string.IsNullOrEmpty(codenameLower)
                ? [
                    $" ({survivorLower})",
                    $"({survivorLower})",
                    $"_{survivorLower}",
                    $"-{survivorLower}"
                ]
                : [
                    $" ({survivorLower})",
                    $"({survivorLower})",
                    $"_{survivorLower}",
                    $"-{survivorLower}",
                    $" ({codenameLower})",
                    $"({codenameLower})",
                    $"_{codenameLower}",
                    $"-{codenameLower}"
                ];
            do
            {
                stripped = false;
                foreach (string trailer in duplicateTrailers)
                {
                    if (s.EndsWith(trailer, StringComparison.OrdinalIgnoreCase) && s.Length > trailer.Length)
                    {
                        s = s[..^trailer.Length].TrimEnd();
                        stripped = true;
                        break;
                    }
                }
            } while (stripped);
        }

        // Preserve Unicode letters/digits (including CJK), '-', and single '_'; map whitespace/./path separators to '_',
        // strip Windows/Source illegal filename characters (< > : " ' / \ | ? * and control chars < 0x20).
        var sb = new StringBuilder(s.Length);
        bool prevUnderscore = false;
        foreach (Rune rune in s.EnumerateRunes())
        {
            if (rune.Value < 0x20)
                continue;

            if (Rune.IsLetterOrDigit(rune))
            {
                sb.Append(rune);
                prevUnderscore = false;
            }
            else if (rune.Value == '-')
            {
                sb.Append('-');
                prevUnderscore = false;
            }
            else if (rune.Value == '_' || Rune.IsWhiteSpace(rune) || rune.Value == '.' || rune.Value == '/' || rune.Value == '\\')
            {
                if (!prevUnderscore && sb.Length > 0)
                {
                    sb.Append('_');
                    prevUnderscore = true;
                }
            }
        }

        string clean = sb.ToString();
        while (clean.Contains("__", StringComparison.Ordinal))
            clean = clean.Replace("__", "_", StringComparison.Ordinal);

        return clean.Trim('_', '.', '-');
    }

    private static string ComputeDeterministicHexHash(string input)
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(input ?? string.Empty));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    private readonly AvatarImporterFactory _importerFactory = new();
    private readonly AvatarRetargetPipeline _retargetPipeline = new();

    public static string SanitizeBaseFileName(string? baseFileName, string fallbackAvatarName)
    {
        string stem = CleanOriginalVpkStem(baseFileName, string.Empty, string.Empty);
        if (string.IsNullOrEmpty(stem))
            stem = CleanOriginalVpkStem(fallbackAvatarName, string.Empty, string.Empty);
        return string.IsNullOrEmpty(stem) ? "Manikin" : stem;
    }

    public L4d2EnvironmentInfo DetectEnvironment(string? customL4d2Root = null, string? customNekoMdlPath = null) =>
        SteamLocator.Locate(customL4d2Root, customNekoMdlPath);

    public Task<IReadOnlyList<UnityProjectAvatarInfo>> ListUnityProjectAvatarsAsync(
        string projectPath,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var service = new UnityAutoBakeService();
        return service.ListAvatarsAsync(projectPath, progress: progress, ct: ct);
    }

    public AvatarScene LoadScene(string inputPath, string? entryId = null, IProgress<string>? progress = null, bool forceRebake = false)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || (!File.Exists(inputPath) && !Directory.Exists(inputPath)))
            throw new FileNotFoundException($"Avatar input path not found: {inputPath}", inputPath);

        return _importerFactory.Import(inputPath, entryId, progress, forceRebake);
    }

    public AvatarInspectResult Inspect(string inputPath, string? entryId = null, IProgress<string>? progress = null)
    {
        var scene = LoadScene(inputPath, entryId, progress);
        return Inspect(scene);
    }

    public AvatarInspectResult Inspect(AvatarScene scene)
    {
        var matchedRoles = new HashSet<HumanoidBone>();
        int springCount = 0;
        foreach (var b in scene.Bones)
        {
            if (b.HumanoidRole != HumanoidBone.None)
                matchedRoles.Add(b.HumanoidRole);
            if (b.IsSpringBone)
                springCount++;
        }

        int matchedCore = CoreHumanoidRoles.Count(r => matchedRoles.Contains(r));
        int totalVerts = scene.MeshParts.Sum(p => p.Vertices.Count);
        int texCount = scene.Materials.Count(m => m.MainTexture is { EncodedBytes.Length: > 0 });

        var result = new AvatarInspectResult
        {
            AvatarName = scene.Name,
            SourcePath = scene.SourcePath,
            SourceFormat = scene.SourceFormat,
            TotalBones = scene.Bones.Count,
            MatchedHumanoidBones = matchedRoles.Count,
            RequiredCoreHumanoidBones = CoreHumanoidRoles.Length,
            MatchedCoreHumanoidBones = matchedCore,
            SpringBoneCount = springCount,
            TotalTriangles = scene.TotalTriangles,
            TotalVertices = totalVerts,
            EmbeddedTextureCount = texCount,
            SelectedEntryId = scene.SelectedEntryId
        };
        result.AvailableEntries.AddRange(scene.AvailableEntries);

        foreach (var part in scene.MeshParts)
        {
            var summary = new AvatarPartSummary
            {
                Name = part.Name,
                TriangleCount = part.TriangleCount,
                VertexCount = part.Vertices.Count,
                DefaultActive = part.DefaultActive,
                RecommendedMode = part.DefaultActive ? PartExportMode.AlwaysVisible : PartExportMode.Hidden
            };

            var seenMats = new HashSet<int>();
            foreach (var sm in part.SubMeshes)
            {
                if (!seenMats.Add(sm.MaterialIndex)) continue;
                if (sm.MaterialIndex >= 0 && sm.MaterialIndex < scene.Materials.Count)
                    summary.MaterialNames.Add(scene.Materials[sm.MaterialIndex].Name);
            }

            result.Parts.Add(summary);
        }

        foreach (var mat in scene.Materials)
        {
            result.Materials.Add(new AvatarMaterialSummary
            {
                Index = mat.Index,
                Name = mat.Name,
                HasTexture = mat.MainTexture is { EncodedBytes.Length: > 0 },
                TextureName = mat.MainTexture?.Name ?? mat.TextureHint,
                ForceAlphaTest = mat.ForceAlphaTest
            });
        }

        result.Diagnostics.AddRange(scene.Diagnostics);
        return result;
    }

    public AvatarPreviewData PreparePreview(string inputPath, ConvertOptions options, string? entryId = null)
    {
        var scene = LoadScene(inputPath, entryId);
        return PreparePreview(scene, options);
    }

    public AvatarPreviewSession CreatePreviewSession(AvatarScene scene) =>
        new(scene, _retargetPipeline);

    public AvatarPreviewData PreparePreview(AvatarScene scene, ConvertOptions options)
    {
        var retargeted = _retargetPipeline.Process(scene, options);
        return BuildPreviewData(scene.Name, retargeted);
    }

    public ConversionReport ConvertToVpk(
        string inputPath,
        string outputVpkPath,
        ConvertOptions options,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? entryId = null)
    {
        progress?.Report(new ConversionProgress("Import", 5, $"Loading avatar: {Path.GetFileName(inputPath)}"));
        var scene = LoadScene(inputPath, entryId);
        return ConvertToVpk(scene, outputVpkPath, options, progress, cancellationToken);
    }

    public ConversionReport ConvertToVpk(
        AvatarScene scene,
        string outputVpkPath,
        ConvertOptions options,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var report = new ConversionReport
        {
            OutputVpkPath = Path.GetFullPath(outputVpkPath),
            TargetSurvivor = options.TargetSurvivor
        };

        string workDir = !string.IsNullOrWhiteSpace(options.WorkingDirectoryOverride)
            ? Path.GetFullPath(options.WorkingDirectoryOverride)
            : Path.Combine(Path.GetTempPath(), $"manikin_{Guid.NewGuid():N}");
        report.WorkingDirectory = workDir;

        bool createdTempWorkDir = string.IsNullOrWhiteSpace(options.WorkingDirectoryOverride);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ConversionProgress("Retarget", 20, "Retargeting skeleton and weights to ValveBiped"));

            var evaluatedScene = scene;

            var env = SteamLocator.Locate(options.CustomL4d2RootPath, options.CustomNekoMdlPath);
            if (!env.HasL4d2 || string.IsNullOrWhiteSpace(env.L4d2RootPath))
            {
                report.Errors.Add("Left 4 Dead 2 installation was not found. Specify CustomL4d2RootPath or install L4D2 via Steam.");
                return report;
            }

            string srcDir = Path.Combine(workDir, "src");
            string sandboxDir = Path.Combine(workDir, "sandbox");
            string stageDir = Path.Combine(workDir, "vpk_stage");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(sandboxDir);
            Directory.CreateDirectory(stageDir);

            string safeNamespace = SmdWriter.MakeSafeIdentifier(
                string.IsNullOrWhiteSpace(options.ModelNamespace) ? scene.Name : options.ModelNamespace,
                "avatar");
            string matOutDir = Path.Combine(stageDir, "materials", "models", "survivors", "manikin", safeNamespace);

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ConversionProgress("Textures", 35, "Encoding VTF textures and anime VMT materials"));

            var materialWarnings = new List<string>();
            var sharedMaterials = ExportMaterialsToDirectory(
                evaluatedScene.Materials,
                options,
                scene.Name,
                matOutDir,
                materialWarnings);

            SharedVguiPortraits? sharedVgui = null;
            if (options.GenerateVguiIcons)
            {
                sharedVgui = PrepareSharedVguiPortraits(scene, options, materialWarnings);
            }

            report = CompileAndPackSurvivor(
                evaluatedScene,
                scene.Name,
                outputVpkPath,
                options,
                env,
                srcDir,
                sandboxDir,
                stageDir,
                sharedMaterials,
                copySharedMaterialsToStage: false,
                sharedVgui,
                workDir,
                materialWarnings,
                (stage, pct, msg) => progress?.Report(new ConversionProgress(stage, pct, msg)),
                cancellationToken);

            return report;
        }
        catch (OperationCanceledException)
        {
            report.Errors.Add("Conversion was canceled.");
            return report;
        }
        catch (Exception ex)
        {
            report.Errors.Add($"Conversion failed: {ex.Message}");
            return report;
        }
        finally
        {
            if (createdTempWorkDir && !options.KeepWorkingDirectory && Directory.Exists(workDir))
            {
                try { Directory.Delete(workDir, recursive: true); } catch { }
            }
        }
    }

    public Task<BatchConversionReport> ConvertAllSurvivorsToVpksAsync(
        string inputPath,
        string outputDir,
        string? baseFileName,
        ConvertOptions options,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? entryId = null)
    {
        return Task.Run(
            () => ConvertAllSurvivorsToVpks(inputPath, outputDir, baseFileName, options, progress, cancellationToken, entryId),
            cancellationToken);
    }

    public Task<BatchConversionReport> ConvertAllSurvivorsToVpksAsync(
        AvatarScene scene,
        string outputDir,
        string? baseFileName,
        ConvertOptions options,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(
            () => ConvertAllSurvivorsToVpks(scene, outputDir, baseFileName, options, progress, cancellationToken),
            cancellationToken);
    }

    public BatchConversionReport ConvertAllSurvivorsToVpks(
        string inputPath,
        string outputDir,
        string? baseFileName,
        ConvertOptions options,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? entryId = null)
    {
        progress?.Report(new ConversionProgress("Import", 2, $"Loading avatar: {Path.GetFileName(inputPath)}"));
        var scene = LoadScene(inputPath, entryId);
        return ConvertAllSurvivorsToVpks(scene, outputDir, baseFileName, options, progress, cancellationToken);
    }

    /// <summary>
    /// Converts the avatar into 8 independent single-survivor VPK add-ons (<c>&lt;baseName&gt;_&lt;survivor&gt;.vpk</c>)
    /// while sharing shape evaluation, texture/VTF encoding, and VGUI portrait encoding across all 8 survivors.
    /// </summary>
    public BatchConversionReport ConvertAllSurvivorsToVpks(
        AvatarScene scene,
        string outputDir,
        string? baseFileName,
        ConvertOptions options,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(outputDir))
            throw new ArgumentException("Output directory cannot be empty.", nameof(outputDir));

        string fullOutputDir = Path.GetFullPath(outputDir);
        string rawBase = !string.IsNullOrWhiteSpace(baseFileName)
            ? baseFileName.Trim()
            : (!string.IsNullOrWhiteSpace(options.AddonTitle) ? options.AddonTitle.Trim() : scene.Name);
        string safeBaseName = SanitizeBaseFileName(rawBase, scene.Name);

        string workDir = !string.IsNullOrWhiteSpace(options.WorkingDirectoryOverride)
            ? Path.GetFullPath(options.WorkingDirectoryOverride)
            : Path.Combine(Path.GetTempPath(), $"manikin_8pack_{Guid.NewGuid():N}");
        bool createdTempWorkDir = string.IsNullOrWhiteSpace(options.WorkingDirectoryOverride);

        var reports = new List<ConversionReport>(AllSurvivors.Length);
        var batch = new BatchConversionReport
        {
            OutputDirectory = fullOutputDir,
            BaseFileName = safeBaseName,
            WorkingDirectory = workDir,
            Reports = reports
        };

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(fullOutputDir);
            Directory.CreateDirectory(workDir);

            var env = SteamLocator.Locate(options.CustomL4d2RootPath, options.CustomNekoMdlPath);
            if (!env.HasL4d2 || string.IsNullOrWhiteSpace(env.L4d2RootPath))
            {
                batch.Errors.Add("Left 4 Dead 2 installation was not found. Specify CustomL4d2RootPath or install L4D2 via Steam.");
                return batch;
            }

            // Shared precompute 1: Scene is already NDMF-baked by Unity
            var evaluatedScene = scene;

            // Shared precompute 2: Composite & encode all VTF/VMT materials once into shared_materials/
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ConversionProgress("Textures", 9, "Encoding shared VTF textures and VMT materials once..."));
            string sharedMatDir = Path.Combine(workDir, "shared_materials");
            var sharedMaterials = ExportMaterialsToDirectory(
                evaluatedScene.Materials,
                options,
                scene.Name,
                sharedMatDir,
                batch.Warnings);

            // Shared precompute 3: Decode, resize & encode 3 VGUI portrait VTF payloads once
            SharedVguiPortraits? sharedVgui = null;
            if (options.GenerateVguiIcons)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new ConversionProgress("VGUI", 12, "Encoding shared VGUI portrait VTF assets once..."));
                sharedVgui = PrepareSharedVguiPortraits(scene, options, batch.Warnings);
            }

            int total = AllSurvivors.Length;
            for (int i = 0; i < total; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var survivor = AllSurvivors[i];
                var survInfo = SurvivorTemplateCatalog.Get(survivor);
                string vpkFileName = BuildAddonVpkFileName(rawBase, survivor, scene.Name);
                string outVpkPath = Path.Combine(fullOutputDir, vpkFileName);

                var survivorOptions = options.Clone(overrideSurvivor: survivor);
                string srcDir = Path.Combine(workDir, $"src_{survInfo.Codename}");
                string sandboxDir = Path.Combine(workDir, $"sandbox_{survInfo.Codename}");
                string stageDir = Path.Combine(workDir, $"stage_{survInfo.Codename}");
                Directory.CreateDirectory(srcDir);
                Directory.CreateDirectory(sandboxDir);
                Directory.CreateDirectory(stageDir);

                int slotStart = 12 + (int)Math.Round(i * (88.0 / total));
                int slotEnd = 12 + (int)Math.Round((i + 1) * (88.0 / total));
                string prefix = $"[{i + 1}/{total}] {survInfo.DisplayName}";

                var singleReport = CompileAndPackSurvivor(
                    evaluatedScene,
                    scene.Name,
                    outVpkPath,
                    survivorOptions,
                    env,
                    srcDir,
                    sandboxDir,
                    stageDir,
                    sharedMaterials,
                    copySharedMaterialsToStage: true,
                    sharedVgui,
                    workDir,
                    precomputedWarnings: null,
                    (stage, localPct, msg) =>
                    {
                        int mappedPct = slotStart + (int)Math.Round((slotEnd - slotStart) * Math.Clamp(localPct, 0, 100) / 100.0);
                        progress?.Report(new ConversionProgress(stage, Math.Clamp(mappedPct, 12, 99), $"{prefix}: {msg}"));
                    },
                    cancellationToken);

                reports.Add(singleReport);
                if (!singleReport.Success)
                {
                    string err = singleReport.Errors.FirstOrDefault() ?? "Unknown compilation failure";
                    batch.Errors.Add($"{survInfo.DisplayName}: {err}");
                }
            }

            string summaryMsg = batch.AllSucceeded
                ? $"Generated {batch.SucceededCount}/{total} survivor VPKs in {fullOutputDir}"
                : $"Completed with errors: {batch.SucceededCount}/{total} survivor VPKs succeeded";
            progress?.Report(new ConversionProgress("Done", 100, summaryMsg));
            return batch;
        }
        catch (OperationCanceledException)
        {
            batch.Errors.Add("Batch conversion was canceled.");
            return batch;
        }
        catch (Exception ex)
        {
            batch.Errors.Add($"Batch conversion failed: {ex.Message}");
            return batch;
        }
        finally
        {
            if (createdTempWorkDir && !options.KeepWorkingDirectory && Directory.Exists(workDir))
            {
                try { Directory.Delete(workDir, recursive: true); } catch { }
            }
        }
    }

    /// <summary>
    /// Compiles a heterogeneous roster of bound survivor items (1..8 different models/presets)
    /// into clean <c>{OriginalName}_{survivor}.vpk</c> archives in <paramref name="outputDirectory"/>,
    /// optionally installing directly to L4D2 <c>addons</c> and enabling each entry in <c>addonlist.txt</c>.
    /// </summary>
    public Task<BatchConversionReport> ConvertRosterBindingsToVpksAsync(
        IReadOnlyList<RosterCompileItem> items,
        string outputDirectory,
        bool installToAddons = false,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(
            () => ConvertRosterBindingsToVpks(items, outputDirectory, installToAddons, progress, cancellationToken),
            cancellationToken);
    }

    public BatchConversionReport ConvertRosterBindingsToVpks(
        IReadOnlyList<RosterCompileItem> items,
        string outputDirectory,
        bool installToAddons = false,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (items is null || items.Count == 0)
            throw new ArgumentException("At least one bound survivor item is required.", nameof(items));

        string resolvedOutputDir = outputDirectory;
        if (installToAddons)
        {
            var env = SteamLocator.Locate(items[0].Options.CustomL4d2RootPath, items[0].Options.CustomNekoMdlPath);
            if (string.IsNullOrWhiteSpace(env.AddonsDir))
                throw new DirectoryNotFoundException("Left 4 Dead 2 addons directory could not be located.");
            resolvedOutputDir = env.AddonsDir;
        }

        if (string.IsNullOrWhiteSpace(resolvedOutputDir))
            throw new ArgumentException("Output directory cannot be empty.", nameof(outputDirectory));

        string fullOutputDir = Path.GetFullPath(resolvedOutputDir);
        Directory.CreateDirectory(fullOutputDir);

        var reports = new List<ConversionReport>(items.Count);
        var batch = new BatchConversionReport
        {
            OutputDirectory = fullOutputDir,
            BaseFileName = "roster",
            Reports = reports
        };

        int total = items.Count;
        for (int i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items[i];
            var survInfo = SurvivorTemplateCatalog.Get(item.Survivor);
            var itemOpts = item.Options.Clone(overrideSurvivor: item.Survivor);

            string rawName = !string.IsNullOrWhiteSpace(itemOpts.AddonTitle)
                ? itemOpts.AddonTitle
                : (!string.IsNullOrWhiteSpace(item.DisplayName) ? item.DisplayName : item.Scene.Name);
            string vpkFileName = BuildAddonVpkFileName(rawName, item.Survivor, item.Scene.Name);
            string outVpkPath = Path.Combine(fullOutputDir, vpkFileName);

            int slotStart = (int)Math.Round(i * (100.0 / total));
            int slotEnd = (int)Math.Round((i + 1) * (100.0 / total));
            string prefix = $"[{i + 1}/{total}] {survInfo.DisplayName}: {vpkFileName}";

            var subProgress = new Progress<ConversionProgress>(p =>
            {
                int mappedPct = slotStart + (int)Math.Round((slotEnd - slotStart) * Math.Clamp(p.Percent, 0, 100) / 100.0);
                progress?.Report(new ConversionProgress(p.Stage, Math.Clamp(mappedPct, 1, 99), $"正在编译 {prefix}..."));
            });

            progress?.Report(new ConversionProgress("Compile", Math.Max(1, slotStart), $"正在编译 {prefix}..."));

            ConversionReport singleReport;
            if (installToAddons)
            {
                string tempDir = Path.Combine(Path.GetTempPath(), "mk_roster_" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(tempDir);
                try
                {
                    string tempVpkPath = Path.Combine(tempDir, vpkFileName);
                    singleReport = ConvertToVpk(item.Scene, tempVpkPath, itemOpts, subProgress, cancellationToken);
                    if (singleReport.Success)
                    {
                        string installedPath = InstallVpkToAddons(tempVpkPath, itemOpts.CustomL4d2RootPath);
                        singleReport.OutputVpkPath = installedPath;
                    }
                }
                finally
                {
                    if (Directory.Exists(tempDir))
                    {
                        try { Directory.Delete(tempDir, recursive: true); } catch { }
                    }
                }
            }
            else
            {
                singleReport = ConvertToVpk(item.Scene, outVpkPath, itemOpts, subProgress, cancellationToken);
                if (singleReport.Success &&
                    string.Equals(Path.GetFileName(fullOutputDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                        "addons", StringComparison.OrdinalIgnoreCase))
                {
                    string? left4dead2Dir = Path.GetDirectoryName(fullOutputDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (!string.IsNullOrWhiteSpace(left4dead2Dir))
                        UpdateAddonListTxt(left4dead2Dir, vpkFileName);
                }
            }

            reports.Add(singleReport);
            if (!singleReport.Success)
            {
                string err = singleReport.Errors.FirstOrDefault() ?? "Unknown compilation failure";
                batch.Errors.Add($"{survInfo.DisplayName}: {err}");
            }
        }

        string summaryMsg = batch.AllSucceeded
            ? $"已成功批量导出 {batch.SucceededCount}/{total} 个已绑角色 .vpk"
            : $"批量导出完成 {batch.SucceededCount}/{total}，部分角色失败";
        progress?.Report(new ConversionProgress("Done", 100, summaryMsg));
        return batch;
    }

    private ConversionReport CompileAndPackSurvivor(
        AvatarScene evaluatedScene,
        string avatarName,
        string outputVpkPath,
        ConvertOptions options,
        L4d2EnvironmentInfo env,
        string srcDir,
        string sandboxDir,
        string stageDir,
        SharedMaterialBundle sharedMaterials,
        bool copySharedMaterialsToStage,
        SharedVguiPortraits? sharedVgui,
        string workDir,
        IReadOnlyList<string>? precomputedWarnings,
        Action<string, int, string>? reportStep,
        CancellationToken cancellationToken)
    {
        var report = new ConversionReport
        {
            OutputVpkPath = Path.GetFullPath(outputVpkPath),
            TargetSurvivor = options.TargetSurvivor,
            WorkingDirectory = workDir,
            ExportedTextureCount = sharedMaterials.ExportedTextureCount
        };

        if (precomputedWarnings is not null)
            report.Warnings.AddRange(precomputedWarnings);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            reportStep?.Invoke("Retarget", 15, "Retargeting skeleton and weights to ValveBiped");

            var retargeted = _retargetPipeline.Process(evaluatedScene, options);
            report.OriginalBoneCount = retargeted.OriginalBoneCount;
            report.FinalBoneCount = retargeted.ProportionSkeleton.Count;
            report.CollapsedBoneCount = retargeted.CollapsedBoneCount;
            report.AutoArmFoldAppliedDeg = retargeted.AutoArmFoldAppliedDeg;
            report.AutoGroundOffsetInches = retargeted.AutoGroundOffsetInches;
            report.AutoHeightScaleApplied = retargeted.AutoHeightScaleApplied;
            report.Warnings.AddRange(retargeted.Warnings);

            int totalRetargetedTris = retargeted.MeshParts.Sum(p => p.Vertices.Count / 3);
            var toggleParts = retargeted.MeshParts.Where(p => p.ExportMode == PartExportMode.BodygroupToggle).ToList();
            int maxBgVerts = toggleParts
                .Where(p => string.IsNullOrWhiteSpace(p.BodygroupGroup))
                .Select(p => p.Vertices.Count)
                .Concat(toggleParts
                    .Where(p => !string.IsNullOrWhiteSpace(p.BodygroupGroup))
                    .GroupBy(p => (Group: p.BodygroupGroup!.Trim().ToLowerInvariant(), Opt: Math.Clamp(p.BodygroupOptionIndex, 1, 8)))
                    .Select(g => g.Sum(x => x.Vertices.Count)))
                .DefaultIfEmpty(0)
                .Max();
            int bgCount = toggleParts.Count(p => string.IsNullOrWhiteSpace(p.BodygroupGroup))
                + toggleParts.Where(p => !string.IsNullOrWhiteSpace(p.BodygroupGroup))
                    .Select(p => p.BodygroupGroup!.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();
            int alwaysTris = retargeted.MeshParts
                .Where(p => p.ExportMode == PartExportMode.AlwaysVisible)
                .Sum(p => p.Vertices.Count / 3);
            int estStudioChunks = Math.Max(1, (int)Math.Ceiling(alwaysTris / (double)(SmdWriter.StudioMdlMaxVerticesPerChunk / 3)));

            var (compilerPath, compilerIsNeko, compilerResolveError) = ResolveCompiler(
                options, env, totalRetargetedTris, maxBgVerts, estStudioChunks + bgCount);

            if (compilerResolveError is not null || string.IsNullOrWhiteSpace(compilerPath))
            {
                report.Errors.Add(compilerResolveError ?? "No valid Source MDL compiler found.");
                return report;
            }

            report.CompilerUsed = compilerPath;

            // 1. Stage shared materials into this survivor's VPK staging tree
            string matOutDir = Path.Combine(stageDir, "materials", "models", "survivors", "manikin", sharedMaterials.SafeNamespace);
            Directory.CreateDirectory(matOutDir);
            if (copySharedMaterialsToStage)
            {
                CopyDirectoryRecursive(sharedMaterials.MaterialsDir, matOutDir);
            }

            // 2. Write survivor-named VGUI portraits from pre-encoded VTF bytes
            if (options.GenerateVguiIcons && sharedVgui is not null)
            {
                WriteVguiPortraits(stageDir, retargeted.Survivor, sharedVgui);
            }

            // 3. Export SMDs and QCs
            cancellationToken.ThrowIfCancellationRequested();
            reportStep?.Invoke("Export", 40, "Writing SMD meshes and QC definitions");

            bool splitForStudio = !compilerIsNeko;
            var manifest = SmdWriter.ExportAll(
                retargeted,
                srcDir,
                sharedMaterials.MaterialSafeNames,
                splitForStudioMdl: splitForStudio,
                generateOutline: options.EnableOutline,
                outlineWidthInches: options.OutlineWidthInches);
            VmtGenerator.WriteDerivedMaterialVmts(matOutDir, manifest.DerivedMaterialAliases, sharedMaterials.BaseMaterialVmts);
            report.Warnings.AddRange(manifest.Warnings);
            report.ExportedTriangleCount = manifest.TotalExportedTriangles;
            report.ExportedMeshChunks = manifest.AlwaysVisibleChunks.Count + (manifest.HeadFlexSmd is not null ? 1 : 0);
            report.ExportedBodygroups = manifest.Bodygroups.Count;

            var (mainQcPath, vmQcPath, propQcPath, propModelRelPath, propShimQcPath, propShimModelRelPath, jiggleCount) = QcGenerator.GenerateWithCompanionAndShim(
                retargeted, manifest, options, srcDir, sharedMaterials.MaterialSubDir);
            report.JiggleBoneCount = jiggleCount;

            // 4. Prepare isolated sandbox gameinfo.txt and compile survivor + proportions companion + shim + v_arms models
            cancellationToken.ThrowIfCancellationRequested();
            reportStep?.Invoke("Compile", 62, $"Compiling survivor MDL via {Path.GetFileName(compilerPath)}");

            var expectedRelPaths = new List<string> { retargeted.Survivor.ModelPath };
            if (!string.IsNullOrWhiteSpace(propModelRelPath))
                expectedRelPaths.Add(propModelRelPath);
            if (!string.IsNullOrWhiteSpace(propShimModelRelPath))
                expectedRelPaths.Add(propShimModelRelPath);
            if (!string.IsNullOrWhiteSpace(vmQcPath))
                expectedRelPaths.Add(retargeted.Survivor.VArmsModelPath);

            ModelCompiler.PrepareSandboxDirectory(sandboxDir, env.L4d2RootPath!, expectedRelPaths);

            var logAggregate = new StringBuilder(8192);
            if (!string.IsNullOrWhiteSpace(propQcPath) && !string.IsNullOrWhiteSpace(propModelRelPath))
            {
                var propCompile = ModelCompiler.CompileQc(
                    compilerPath,
                    propQcPath,
                    sandboxDir,
                    propModelRelPath,
                    requirePhysicsFile: false,
                    cancellationToken: cancellationToken,
                    requireMeshFiles: false);

                logAggregate.AppendLine("=== Proportions Companion MDL Compile ===");
                logAggregate.AppendLine(propCompile.Log);

                if (!propCompile.Success)
                {
                    report.CompilerLog = logAggregate.ToString();
                    report.Errors.Add($"Proportions companion model compilation failed: {propCompile.ErrorMessage}");
                    return report;
                }
            }

            if (!string.IsNullOrWhiteSpace(propShimQcPath) && !string.IsNullOrWhiteSpace(propShimModelRelPath))
            {
                var shimCompile = ModelCompiler.CompileQc(
                    compilerPath,
                    propShimQcPath,
                    sandboxDir,
                    propShimModelRelPath,
                    requirePhysicsFile: false,
                    cancellationToken: cancellationToken,
                    requireMeshFiles: false);

                logAggregate.AppendLine("=== Proportions Depth-1 Shim MDL Compile ===");
                logAggregate.AppendLine(shimCompile.Log);

                if (!shimCompile.Success)
                {
                    report.CompilerLog = logAggregate.ToString();
                    report.Errors.Add($"Proportions shim model compilation failed: {shimCompile.ErrorMessage}");
                    return report;
                }
            }

            var mainCompile = ModelCompiler.CompileQc(
                compilerPath,
                mainQcPath,
                sandboxDir,
                retargeted.Survivor.ModelPath,
                requirePhysicsFile: true,
                cancellationToken: cancellationToken);

            logAggregate.AppendLine("=== Survivor Model Compile ===");
            logAggregate.AppendLine(mainCompile.Log);

            if (!mainCompile.Success)
            {
                report.CompilerLog = logAggregate.ToString();
                report.Errors.Add($"Survivor model compilation failed: {mainCompile.ErrorMessage}");
                return report;
            }

            bool vmCompiled = false;
            if (!string.IsNullOrWhiteSpace(vmQcPath))
            {
                reportStep?.Invoke("Compile", 78, "Compiling first-person v_arms MDL");
                var vmCompile = ModelCompiler.CompileQc(
                    compilerPath,
                    vmQcPath,
                    sandboxDir,
                    retargeted.Survivor.VArmsModelPath,
                    requirePhysicsFile: false,
                    cancellationToken: cancellationToken);

                logAggregate.AppendLine("=== Viewmodel Arms Compile ===");
                logAggregate.AppendLine(vmCompile.Log);

                if (vmCompile.Success)
                {
                    vmCompiled = true;
                }
                else
                {
                    report.Warnings.Add($"First-person arms compilation failed (third-person model succeeded): {vmCompile.ErrorMessage}");
                }
            }

            report.GeneratedFirstPersonArms = vmCompiled;
            report.CompilerLog = logAggregate.ToString();

            // 5. Copy compiled models from sandbox into VPK staging directory
            string sandboxModelsDir = Path.Combine(sandboxDir, "models");
            string stageModelsDir = Path.Combine(stageDir, "models");
            CopyDirectoryRecursive(sandboxModelsDir, stageModelsDir);

            // 6. Write addoninfo.txt, addonimage.jpg and pack .vpk
            cancellationToken.ThrowIfCancellationRequested();
            reportStep?.Invoke("Pack", 92, $"Packing VPK archive to {Path.GetFileName(outputVpkPath)}");

            string addonInfo = VmtGenerator.GenerateAddonInfo(options, avatarName, retargeted.Survivor.DisplayName);
            File.WriteAllText(Path.Combine(stageDir, "addoninfo.txt"), addonInfo, new UTF8Encoding(false));

            byte[] addonImageJpg = sharedVgui?.AddonImageJpg
                ?? VtfWriter.CreateAddonImageJpg(ResolveUsablePortraitBytes(evaluatedScene, options, report.Warnings), 256, 256);
            File.WriteAllBytes(Path.Combine(stageDir, "addonimage.jpg"), addonImageJpg);

            VpkWriter.WriteFromDirectory(stageDir, report.OutputVpkPath);

            report.Success = true;
            reportStep?.Invoke("Done", 100, $"Created {Path.GetFileName(report.OutputVpkPath)}");
            return report;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            report.Errors.Add($"Conversion failed: {ex.Message}");
            return report;
        }
    }

    public Task<LivePreviewCompileReport> CompileForLivePreviewAsync(
        AvatarScene scene,
        ConvertOptions options,
        string sandboxDir,
        LivePreviewCompileCache? cache = null,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(
            () => CompileForLivePreview(scene, options, sandboxDir, cache, progress, cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// Incremental live-preview MDL compilation into a persistent sandbox directory:
    /// caches VTF encoding by content+parameter SHA-256 hash (0 VTF re-encodes when tuning
    /// bones, jigglebones, bodygroups, or lighting/VMT flags), fast-paths VMT-only edits without
    /// invoking studiomdl/nekomdl, reuses unchanged prop/shim MDLs, and recompiles 1P v_arms only
    /// when arm-affecting options change.
    /// </summary>
    public LivePreviewCompileReport CompileForLivePreview(
        AvatarScene scene,
        ConvertOptions options,
        string sandboxDir,
        LivePreviewCompileCache? cache = null,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string fullSandboxDir = Path.GetFullPath(sandboxDir);
        string srcDir = Path.Combine(fullSandboxDir, "_live_src");
        Directory.CreateDirectory(fullSandboxDir);
        Directory.CreateDirectory(srcDir);

        var survInfo = SurvivorTemplateCatalog.Get(options.TargetSurvivor);
        string mainMdlRelPath = survInfo.ModelPath.Replace('\\', '/').TrimStart('/');
        if (!mainMdlRelPath.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            mainMdlRelPath = "models/" + mainMdlRelPath;
        var report = new LivePreviewCompileReport
        {
            SandboxDirectory = fullSandboxDir,
            MainMdlRelativePath = mainMdlRelPath,
            TargetSurvivor = options.TargetSurvivor
        };

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            string safeNamespace = SmdWriter.MakeSafeIdentifier(
                string.IsNullOrWhiteSpace(options.ModelNamespace) ? scene.Name : options.ModelNamespace,
                "avatar");
            string matOutDir = Path.Combine(fullSandboxDir, "materials", "models", "survivors", "manikin", safeNamespace);

            progress?.Report(new ConversionProgress("Textures", 18, "Syncing cached VTF textures and VMT materials"));
            var materialWarnings = new List<string>();
            var sharedMaterials = ExportMaterialsToDirectory(
                scene.Materials,
                options,
                scene.Name,
                matOutDir,
                materialWarnings,
                cache,
                out int vtfReencoded,
                out int vtfCacheHits);
            report.VtfReencodedCount = vtfReencoded;
            report.VtfCacheHitCount = vtfCacheHits;
            report.Warnings.AddRange(materialWarnings);

            string geomSig = BuildLiveGeometrySignature(options);
            string propSig = BuildLivePropSignature(options);
            string vmSig = BuildLiveViewmodelArmsSignature(options);

            string mainMdlDiskPath = Path.Combine(fullSandboxDir, survInfo.ModelPath.Replace('/', Path.DirectorySeparatorChar));
            string mainVvdDiskPath = Path.ChangeExtension(mainMdlDiskPath, ".vvd");
            string mainVtxDiskPath = Path.ChangeExtension(mainMdlDiskPath, ".dx90.vtx");
            bool existingMainValid = File.Exists(mainMdlDiskPath) && File.Exists(mainVvdDiskPath) && File.Exists(mainVtxDiskPath);

            // Fast path 1: VMT-only hot reload (0 VTF re-encodes, 0 SMD exports, 0 compiler invocations)
            if (cache is not null &&
                existingMainValid &&
                cache.LastTargetSurvivor == options.TargetSurvivor &&
                string.Equals(cache.LastGeometrySignature, geomSig, StringComparison.Ordinal) &&
                string.Equals(cache.LastViewmodelArmsSignature, vmSig, StringComparison.Ordinal))
            {
                if (cache.LastDerivedMaterialAliases is { Count: > 0 })
                {
                    VmtGenerator.WriteDerivedMaterialVmts(matOutDir, cache.LastDerivedMaterialAliases, sharedMaterials.BaseMaterialVmts);
                }

                report.VmtOnlyHotReload = true;
                report.Success = true;
                progress?.Report(new ConversionProgress("Done", 100, "VMT hot-reloaded in place"));
                return report;
            }

            var env = SteamLocator.Locate(options.CustomL4d2RootPath, options.CustomNekoMdlPath);
            if (!env.HasL4d2 || string.IsNullOrWhiteSpace(env.L4d2RootPath))
            {
                report.Errors.Add("Left 4 Dead 2 installation was not found. Specify CustomL4d2RootPath or install L4D2 via Steam.");
                return report;
            }

            // If target survivor changed, clean previous survivor's compiled models to avoid ambiguity in LoadFromDirectory
            if (cache is not null &&
                cache.LastTargetSurvivor.HasValue &&
                cache.LastTargetSurvivor.Value != options.TargetSurvivor)
            {
                string oldModelsDir = Path.Combine(fullSandboxDir, "models");
                if (Directory.Exists(oldModelsDir))
                {
                    try { Directory.Delete(oldModelsDir, recursive: true); } catch { }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ConversionProgress("Retarget", 30, "Retargeting skeleton and weights to ValveBiped"));

            var retargeted = _retargetPipeline.Process(scene, options);
            report.Warnings.AddRange(retargeted.Warnings);

            int totalRetargetedTris = retargeted.MeshParts.Sum(p => p.Vertices.Count / 3);
            var toggleParts = retargeted.MeshParts.Where(p => p.ExportMode == PartExportMode.BodygroupToggle).ToList();
            int maxBgVerts = toggleParts
                .Where(p => string.IsNullOrWhiteSpace(p.BodygroupGroup))
                .Select(p => p.Vertices.Count)
                .Concat(toggleParts
                    .Where(p => !string.IsNullOrWhiteSpace(p.BodygroupGroup))
                    .GroupBy(p => (Group: p.BodygroupGroup!.Trim().ToLowerInvariant(), Opt: Math.Clamp(p.BodygroupOptionIndex, 1, 8)))
                    .Select(g => g.Sum(x => x.Vertices.Count)))
                .DefaultIfEmpty(0)
                .Max();
            int bgCount = toggleParts.Count(p => string.IsNullOrWhiteSpace(p.BodygroupGroup))
                + toggleParts.Where(p => !string.IsNullOrWhiteSpace(p.BodygroupGroup))
                    .Select(p => p.BodygroupGroup!.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();
            int alwaysTris = retargeted.MeshParts
                .Where(p => p.ExportMode == PartExportMode.AlwaysVisible)
                .Sum(p => p.Vertices.Count / 3);
            int estStudioChunks = Math.Max(1, (int)Math.Ceiling(alwaysTris / (double)(SmdWriter.StudioMdlMaxVerticesPerChunk / 3)));

            var (compilerPath, compilerIsNeko, compilerResolveError) = ResolveCompiler(
                options, env, totalRetargetedTris, maxBgVerts, estStudioChunks + bgCount);

            if (compilerResolveError is not null || string.IsNullOrWhiteSpace(compilerPath))
            {
                report.Errors.Add(compilerResolveError ?? "No valid Source MDL compiler found.");
                return report;
            }
            report.CompilerUsed = compilerPath;

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ConversionProgress("Export", 45, "Writing SMD meshes and QC definitions"));

            bool splitForStudio = !compilerIsNeko;
            var manifest = SmdWriter.ExportAll(
                retargeted,
                srcDir,
                sharedMaterials.MaterialSafeNames,
                splitForStudioMdl: splitForStudio,
                generateOutline: options.EnableOutline,
                outlineWidthInches: options.OutlineWidthInches);
            VmtGenerator.WriteDerivedMaterialVmts(matOutDir, manifest.DerivedMaterialAliases, sharedMaterials.BaseMaterialVmts);
            report.Warnings.AddRange(manifest.Warnings);

            var (mainQcPath, vmQcPath, propQcPath, propModelRelPath, propShimQcPath, propShimModelRelPath, _) = QcGenerator.GenerateWithCompanionAndShim(
                retargeted, manifest, options, srcDir, sharedMaterials.MaterialSubDir);

            var expectedRelPaths = new List<string> { retargeted.Survivor.ModelPath };
            if (!string.IsNullOrWhiteSpace(propModelRelPath))
                expectedRelPaths.Add(propModelRelPath);
            if (!string.IsNullOrWhiteSpace(propShimModelRelPath))
                expectedRelPaths.Add(propShimModelRelPath);
            if (!string.IsNullOrWhiteSpace(vmQcPath))
                expectedRelPaths.Add(retargeted.Survivor.VArmsModelPath);

            ModelCompiler.PrepareSandboxDirectory(fullSandboxDir, env.L4d2RootPath!, expectedRelPaths);

            var logAggregate = new StringBuilder(4096);

            // Incremental prop / shim compile: reuse if PropSignature unchanged and compiled .mdl already exists
            bool propUnchanged = cache is not null &&
                cache.LastTargetSurvivor == options.TargetSurvivor &&
                string.Equals(cache.LastPropSignature, propSig, StringComparison.Ordinal);

            if (!string.IsNullOrWhiteSpace(propQcPath) && !string.IsNullOrWhiteSpace(propModelRelPath))
            {
                string propDiskPath = Path.Combine(fullSandboxDir, propModelRelPath.Replace('/', Path.DirectorySeparatorChar));
                if (!propUnchanged || !File.Exists(propDiskPath))
                {
                    var propCompile = ModelCompiler.CompileQc(
                        compilerPath,
                        propQcPath,
                        fullSandboxDir,
                        propModelRelPath,
                        requirePhysicsFile: false,
                        cancellationToken: cancellationToken,
                        requireMeshFiles: false);
                    report.PropRecompiled = true;
                    logAggregate.AppendLine("=== Proportions Companion MDL Compile ===");
                    logAggregate.AppendLine(propCompile.Log);
                    if (!propCompile.Success)
                    {
                        report.CompilerLog = logAggregate.ToString();
                        report.Errors.Add($"Proportions companion model compilation failed: {propCompile.ErrorMessage}");
                        return report;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(propShimQcPath) && !string.IsNullOrWhiteSpace(propShimModelRelPath))
            {
                string shimDiskPath = Path.Combine(fullSandboxDir, propShimModelRelPath.Replace('/', Path.DirectorySeparatorChar));
                if (!propUnchanged || !File.Exists(shimDiskPath))
                {
                    var shimCompile = ModelCompiler.CompileQc(
                        compilerPath,
                        propShimQcPath,
                        fullSandboxDir,
                        propShimModelRelPath,
                        requirePhysicsFile: false,
                        cancellationToken: cancellationToken,
                        requireMeshFiles: false);
                    report.ShimRecompiled = true;
                    logAggregate.AppendLine("=== Proportions Depth-1 Shim MDL Compile ===");
                    logAggregate.AppendLine(shimCompile.Log);
                    if (!shimCompile.Success)
                    {
                        report.CompilerLog = logAggregate.ToString();
                        report.Errors.Add($"Proportions shim model compilation failed: {shimCompile.ErrorMessage}");
                        return report;
                    }
                }
            }

            bool needMainCompile = !(cache is not null &&
                existingMainValid &&
                cache.LastTargetSurvivor == options.TargetSurvivor &&
                string.Equals(cache.LastGeometrySignature, geomSig, StringComparison.Ordinal));

            if (needMainCompile)
            {
                progress?.Report(new ConversionProgress("Compile", 68, $"Compiling survivor MDL via {Path.GetFileName(compilerPath)}"));
                var mainCompile = ModelCompiler.CompileQc(
                    compilerPath,
                    mainQcPath,
                    fullSandboxDir,
                    retargeted.Survivor.ModelPath,
                    requirePhysicsFile: true,
                    cancellationToken: cancellationToken);
                report.MainMdlRecompiled = true;
                logAggregate.AppendLine("=== Survivor Model Compile ===");
                logAggregate.AppendLine(mainCompile.Log);
                if (!mainCompile.Success)
                {
                    report.CompilerLog = logAggregate.ToString();
                    report.Errors.Add($"Survivor model compilation failed: {mainCompile.ErrorMessage}");
                    return report;
                }
            }

            // Incremental 1P v_arms compile: only recompile when arm-affecting signature changed or artifact is missing
            string vmDiskPath = Path.Combine(fullSandboxDir, retargeted.Survivor.VArmsModelPath.Replace('/', Path.DirectorySeparatorChar));
            if (!string.IsNullOrWhiteSpace(vmQcPath) && options.GenerateFirstPersonArms)
            {
                bool vmUnchanged = cache is not null &&
                    cache.LastTargetSurvivor == options.TargetSurvivor &&
                    string.Equals(cache.LastViewmodelArmsSignature, vmSig, StringComparison.Ordinal) &&
                    File.Exists(vmDiskPath) &&
                    File.Exists(Path.ChangeExtension(vmDiskPath, ".vvd")) &&
                    File.Exists(Path.ChangeExtension(vmDiskPath, ".dx90.vtx"));

                if (!vmUnchanged)
                {
                    progress?.Report(new ConversionProgress("Compile", 84, "Compiling first-person v_arms MDL"));
                    var vmCompile = ModelCompiler.CompileQc(
                        compilerPath,
                        vmQcPath,
                        fullSandboxDir,
                        retargeted.Survivor.VArmsModelPath,
                        requirePhysicsFile: false,
                        cancellationToken: cancellationToken);
                    report.ViewmodelArmsRecompiled = true;
                    logAggregate.AppendLine("=== Viewmodel Arms Compile ===");
                    logAggregate.AppendLine(vmCompile.Log);
                    if (!vmCompile.Success)
                    {
                        report.Warnings.Add($"First-person arms compilation failed (third-person model succeeded): {vmCompile.ErrorMessage}");
                    }
                }
            }
            else if (!options.GenerateFirstPersonArms && File.Exists(vmDiskPath))
            {
                try { File.Delete(vmDiskPath); } catch { }
            }

            if (cache is not null)
            {
                cache.LastTargetSurvivor = options.TargetSurvivor;
                cache.LastGeometrySignature = geomSig;
                cache.LastPropSignature = propSig;
                cache.LastViewmodelArmsSignature = vmSig;
                cache.LastMainMdlRelativePath = mainMdlRelPath;
                cache.LastPropModelRelativePath = propModelRelPath;
                cache.LastPropShimModelRelativePath = propShimModelRelPath;
                cache.LastDerivedMaterialAliases = manifest.DerivedMaterialAliases;
            }

            report.CompilerLog = logAggregate.ToString();
            report.Success = true;
            progress?.Report(new ConversionProgress("Done", 100, "Compiled live MDL preview"));
            return report;
        }
        catch (OperationCanceledException)
        {
            report.Errors.Add("Live preview compilation was canceled.");
            return report;
        }
        catch (Exception ex)
        {
            report.Errors.Add($"Live preview compilation failed: {ex.Message}");
            return report;
        }
    }

    private static string BuildLivePropSignature(ConvertOptions o)
    {
        var sb = new StringBuilder(256);
        sb.Append(o.TargetSurvivor).Append('|')
          .Append(o.MatchReferenceHeight).Append('|')
          .Append(o.UniformMedianSurvivorHeight).Append('|')
          .Append(MathF.Round(o.HeightScale, 4)).Append('|')
          .Append(MathF.Round(o.GroundOffsetInches, 4)).Append('|')
          .Append(MathF.Round(o.ArmFoldAngleDeg, 3)).Append('|')
          .Append(MathF.Round(o.WeaponHandOffset.X, 4)).Append(',')
          .Append(MathF.Round(o.WeaponHandOffset.Y, 4)).Append(',')
          .Append(MathF.Round(o.WeaponHandOffset.Z, 4)).Append('|')
          .Append(o.MaxBoneCount).Append('|')
          .Append(o.MaxJiggleBoneCount).Append('|')
          .Append(o.EnableJiggleBones).Append('|')
          .Append(MathF.Round(o.JiggleConeAngleDeg, 3)).Append('|');
        foreach (var kv in o.PhysBoneChainOverrides.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append(kv.Key).Append('=').Append(kv.Value ? '1' : '0').Append(';');
        return sb.ToString();
    }

    private static string BuildLiveGeometrySignature(ConvertOptions o)
    {
        var sb = new StringBuilder(512);
        sb.Append(BuildLivePropSignature(o)).Append("||")
          .Append(o.SkirtThighBlend).Append('|')
          .Append(o.EnableOutline).Append('|')
          .Append(MathF.Round(o.OutlineWidthInches, 4)).Append('|')
          .Append(MathF.Round(o.JiggleStiffness, 3)).Append('|')
          .Append(MathF.Round(o.JiggleDamping, 3)).Append('|')
          .Append(o.ModelNamespace ?? string.Empty).Append('|');
        foreach (var kv in o.PartModes.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append(kv.Key).Append(':').Append((int)kv.Value).Append(';');
        sb.Append('|');
        foreach (var kv in o.PartBodygroupGroups.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append(kv.Key).Append(':').Append(kv.Value).Append(';');
        sb.Append('|');
        foreach (var kv in o.PartBodygroupOptions.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append(kv.Key).Append(':').Append(kv.Value).Append(';');
        sb.Append('|');
        foreach (var kv in o.BodygroupIncludeBlankOverrides.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append(kv.Key).Append(':').Append(kv.Value ? '1' : '0').Append(';');
        return sb.ToString();
    }

    private static string BuildLiveViewmodelArmsSignature(ConvertOptions o)
    {
        var sb = new StringBuilder(256);
        sb.Append(o.TargetSurvivor).Append('|')
          .Append(o.GenerateFirstPersonArms).Append('|')
          .Append(o.MatchReferenceHeight).Append('|')
          .Append(o.UniformMedianSurvivorHeight).Append('|')
          .Append(MathF.Round(o.HeightScale, 4)).Append('|')
          .Append(MathF.Round(o.ArmFoldAngleDeg, 3)).Append('|')
          .Append(o.ModelNamespace ?? string.Empty).Append('|');
        foreach (var kv in o.FirstPersonArmPartOverrides.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append(kv.Key).Append('=').Append(kv.Value ? '1' : '0').Append(';');
        sb.Append('|');
        foreach (var kv in o.PartModes.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append(kv.Key).Append(':').Append((int)kv.Value).Append(';');
        return sb.ToString();
    }

    internal static SharedMaterialBundle ExportMaterialsToDirectory(
        IReadOnlyList<AvatarMaterial> materials,
        ConvertOptions options,
        string avatarName,
        string matOutDir,
        List<string> warnings) =>
        ExportMaterialsToDirectory(materials, options, avatarName, matOutDir, warnings, vtfCache: null, out _, out _);

    internal static SharedMaterialBundle ExportMaterialsToDirectory(
        IReadOnlyList<AvatarMaterial> materials,
        ConvertOptions options,
        string avatarName,
        string matOutDir,
        List<string> warnings,
        LivePreviewCompileCache? vtfCache,
        out int vtfReencodedCount,
        out int vtfCacheHitCount)
    {
        vtfReencodedCount = 0;
        vtfCacheHitCount = 0;
        Directory.CreateDirectory(matOutDir);

        string safeNamespace = SmdWriter.MakeSafeIdentifier(
            string.IsNullOrWhiteSpace(options.ModelNamespace) ? avatarName : options.ModelNamespace,
            "avatar");
        string materialSubDir = $"models/survivors/manikin/{safeNamespace}";

        void WriteStaticVtfIfMissing(string fileName, Func<byte[]> producer)
        {
            string fullPath = Path.Combine(matOutDir, fileName);
            if (vtfCache is not null && File.Exists(fullPath))
                return;
            File.WriteAllBytes(fullPath, producer());
        }

        WriteStaticVtfIfMissing("flat_normal.vtf", VtfWriter.CreateFlatNormalVtf);
        if (options.UnlitSelfIllum || options.EnableOutline)
        {
            WriteStaticVtfIfMissing("lightwarp_flat.vtf", VtfWriter.CreateFlatLightwarpVtf);
        }
        if (!options.UnlitSelfIllum && options.EnableAnimeLightwarp)
        {
            WriteStaticVtfIfMissing("lightwarp_anime.vtf", VtfWriter.CreateAnimeLightwarpVtf);
        }

        var baseMaterialVmts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var utf8NoBom = new UTF8Encoding(false);

        if (options.EnableOutline)
        {
            WriteStaticVtfIfMissing("outline_hull.vtf", () => VtfWriter.EncodeSolidColor(24, 20, 28, 255, 8).VtfBytes);
            string outlineVmt = VmtGenerator.GenerateOutlineVmt(materialSubDir);
            baseMaterialVmts["outline_hull"] = outlineVmt;
            File.WriteAllText(Path.Combine(matOutDir, "outline_hull.vmt"), outlineVmt, utf8NoBom);
        }

        var materialSafeNames = new Dictionary<int, string>();
        var usedMatNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int exportedTextures = 0;

        for (int i = 0; i < materials.Count; i++)
        {
            var mat = materials[i];
            string baseName = SmdWriter.MakeSafeIdentifier(mat.Name, $"mat_{i}");
            string safeName = baseName;
            int suffix = 1;
            while (!usedMatNames.Add(safeName))
                safeName = $"{baseName}_{suffix++}";

            materialSafeNames[mat.Index] = safeName;

            bool isExplicitOpaque = mat.HasExplicitUnityMaterial && mat.AlphaMode == MaterialAlphaMode.Opaque;
            float? translucentAlpha = null;
            if (!isExplicitOpaque)
            {
                if (mat.BaseColor.W is > 0.005f and < 0.98f)
                {
                    translucentAlpha = mat.BaseColor.W;
                }
                else if (mat.HasExplicitUnityMaterial && mat.BaseColor.W <= 0.005f)
                {
                    // Explicit Translucent with alpha == 0 (e.g. _Dummy) stays invisible (0);
                    // legacy explicit Unity material without Translucent mode keeps clear-glass fallback (0.08).
                    translucentAlpha = mat.AlphaMode == MaterialAlphaMode.Translucent ? 0f : 0.08f;
                }
            }

            bool isTranslucent =
                !isExplicitOpaque &&
                (mat.AlphaMode == MaterialAlphaMode.Translucent ||
                 translucentAlpha.HasValue ||
                 (!mat.HasExplicitUnityMaterial && mat.RenderQueue >= 2600));

            int maxDim = Math.Clamp(options.MaxTextureSize, 64, 4096);
            bool bakeAlphaIntoFallback = !translucentAlpha.HasValue && !isExplicitOpaque;
            bool requireAlphaChannel = !isExplicitOpaque &&
                                       (mat.AlphaMode == MaterialAlphaMode.Cutout || mat.ForceAlphaTest || isTranslucent);
            string vtfPath = Path.Combine(matOutDir, $"{safeName}.vtf");
            string? contentHash = vtfCache is not null
                ? ComputeMaterialVtfCacheKey(mat, maxDim, options.CompressTextures, isExplicitOpaque, bakeAlphaIntoFallback, requireAlphaChannel)
                : null;

            VtfEncodeResult vtfRes;
            bool decodedRealTexture = false;
            if (vtfCache is not null &&
                contentHash is not null &&
                vtfCache.VtfByContentHash.TryGetValue(contentHash, out var cachedVtf))
            {
                vtfRes = cachedVtf.Result;
                decodedRealTexture = cachedVtf.DecodedRealTexture;
                if (decodedRealTexture)
                    exportedTextures++;
                vtfCacheHitCount++;

                if (!File.Exists(vtfPath) ||
                    !vtfCache.WrittenVtfHashByPath.TryGetValue(vtfPath, out var writtenHash) ||
                    !string.Equals(writtenHash, contentHash, StringComparison.Ordinal))
                {
                    File.WriteAllBytes(vtfPath, vtfRes.VtfBytes);
                    vtfCache.WrittenVtfHashByPath[vtfPath] = contentHash;
                }
            }
            else
            {
                if (mat.MainTexture is { EncodedBytes.Length: > 0 })
                {
                    try
                    {
                        vtfRes = VtfWriter.EncodeFromImageBytes(
                            mat.MainTexture.EncodedBytes,
                            maxDimension: maxDim,
                            compress: options.CompressTextures,
                            forceOpaqueAlpha: isExplicitOpaque,
                            applyHighlightRollOff: true,
                            requireAlphaChannel: requireAlphaChannel);
                        decodedRealTexture = true;
                        exportedTextures++;
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"Failed to decode texture for material '{mat.Name}': {ex.Message}. Falling back to base color.");
                        vtfRes = EncodeBaseColorFallback(mat.BaseColor, mat.HasExplicitUnityMaterial, bakeAlphaIntoVtf: bakeAlphaIntoFallback);
                    }
                }
                else
                {
                    // When VMT emits $alpha (translucentAlpha.HasValue), keep fallback VTF alpha=255
                    // so Source Engine evaluates vtfAlpha(1.0) * $alpha(W) == W without double-multiplying W * W.
                    vtfRes = EncodeBaseColorFallback(mat.BaseColor, mat.HasExplicitUnityMaterial, bakeAlphaIntoVtf: bakeAlphaIntoFallback);
                }

                vtfReencodedCount++;
                File.WriteAllBytes(vtfPath, vtfRes.VtfBytes);
                if (vtfCache is not null && contentHash is not null)
                {
                    vtfCache.VtfByContentHash[contentHash] = new LivePreviewCompileCache.CachedVtfEntry(vtfRes, decodedRealTexture);
                    vtfCache.WrittenVtfHashByPath[vtfPath] = contentHash;
                }
            }

            bool isFalseCutoutTexture = decodedRealTexture &&
                ((mat.AlphaMode == MaterialAlphaMode.Cutout || mat.ForceAlphaTest)
                    ? !vtfRes.HasAnyTransparentPixel
                    : vtfRes.IsEffectivelyOpaque);
            bool isSoftGradient = !isExplicitOpaque && !isFalseCutoutTexture && vtfRes.IsSoftGradientOverlay;
            bool isCutout = !isExplicitOpaque &&
                            !isFalseCutoutTexture &&
                            (mat.AlphaMode == MaterialAlphaMode.Cutout ||
                             mat.ForceAlphaTest ||
                             (!mat.HasExplicitUnityMaterial && vtfRes.HasAlphaCutout));

            // Soft semi-transparent overlays (e.g. upper-eyelid shadow, blush, tear decals) whose painted
            // pixels are predominantly continuous mid-alpha gradients (0.08..0.88) on a sparse canvas would
            // become solid 100% black/colored patches under binary $alphatest (especially at low cutoff 0.15).
            // Promote such alpha-enabled overlays to $translucent "1" while keeping explicit Opaque materials,
            // solid skin cutout masks, and crisp hair/lace/eyelash cutouts untouched.
            if (!isTranslucent && isSoftGradient)
            {
                isTranslucent = true;
            }

            bool alphaTest = !isTranslucent && options.EnableAlphaTestCutout && isCutout;
            // Disable MSAA Alpha-to-Coverage on mostly-opaque skin cutout masks (opaqueRatio >= 0.70)
            // to prevent speckled/dithered skin edges while keeping crisp A2C on sparse hair/lace/eyelashes.
            bool allowAlphaToCoverage = !decodedRealTexture || vtfRes.OpaqueRatio < 0.70f;
            bool enableNoCull = mat.CullMode == MaterialCullMode.Off &&
                                !mat.Name.Contains("outline", StringComparison.OrdinalIgnoreCase);
            float effectiveCutoff = mat.AlphaCutoff <= 0.0005f
                ? 0.5f
                : Math.Clamp(mat.AlphaCutoff, 0.05f, 0.9f);
            string vmtText = VmtGenerator.GenerateAnimeCharacterVmt(
                materialSubDir,
                safeName,
                alphaTest,
                options.EnableAnimeLightwarp,
                translucentAlpha,
                forceTranslucent: isTranslucent,
                unlitSelfIllum: options.UnlitSelfIllum,
                alphaTestReference: effectiveCutoff,
                enableNoCull: enableNoCull,
                allowAlphaToCoverage: allowAlphaToCoverage);
            baseMaterialVmts[safeName] = vmtText;
            File.WriteAllText(Path.Combine(matOutDir, $"{safeName}.vmt"), vmtText, utf8NoBom);
        }

        // Ensure default_mat exists in case any submesh has MaterialIndex == -1
        if (!usedMatNames.Contains("default_mat"))
        {
            WriteStaticVtfIfMissing("default_mat.vtf", () => VtfWriter.EncodeSolidColor(210, 210, 210, 255, 16, applyHighlightRollOff: true).VtfBytes);
            string defVmt = VmtGenerator.GenerateAnimeCharacterVmt(
                materialSubDir,
                "default_mat",
                false,
                options.EnableAnimeLightwarp,
                unlitSelfIllum: options.UnlitSelfIllum);
            baseMaterialVmts["default_mat"] = defVmt;
            File.WriteAllText(Path.Combine(matOutDir, "default_mat.vmt"), defVmt, utf8NoBom);
        }

        return new SharedMaterialBundle(
            safeNamespace,
            materialSubDir,
            matOutDir,
            materialSafeNames,
            baseMaterialVmts,
            exportedTextures);
    }

    private static string ComputeMaterialVtfCacheKey(
        AvatarMaterial mat,
        int maxDimension,
        bool compress,
        bool isExplicitOpaque,
        bool bakeAlphaIntoFallback,
        bool requireAlphaChannel)
    {
        if (mat.MainTexture is { EncodedBytes.Length: > 0 } tex)
        {
            string payloadHash = Convert.ToHexString(SHA256.HashData(tex.EncodedBytes));
            return $"TEX|{payloadHash}|{maxDimension}|{(compress ? 1 : 0)}|{(isExplicitOpaque ? 1 : 0)}|{(requireAlphaChannel ? 1 : 0)}";
        }

        return $"SOLID|{mat.BaseColor.X:F4},{mat.BaseColor.Y:F4},{mat.BaseColor.Z:F4},{mat.BaseColor.W:F4}|{(mat.HasExplicitUnityMaterial ? 1 : 0)}|{(bakeAlphaIntoFallback ? 1 : 0)}";
    }

    public string InstallVpkToAddons(string vpkPath, string? customL4d2Root = null, bool overwrite = true)
    {
        if (string.IsNullOrWhiteSpace(vpkPath) || !File.Exists(vpkPath))
            throw new FileNotFoundException($"VPK file not found: {vpkPath}", vpkPath);

        var env = SteamLocator.Locate(customL4d2Root);
        if (string.IsNullOrWhiteSpace(env.AddonsDir))
            throw new DirectoryNotFoundException("Left 4 Dead 2 addons directory could not be located.");

        Directory.CreateDirectory(env.AddonsDir);
        string fileName = Path.GetFileName(vpkPath);
        string destPath = Path.Combine(env.AddonsDir, fileName);
        try
        {
            File.Copy(vpkPath, destPath, overwrite);
        }
        catch (IOException ex)
        {
            throw new IOException(
                $"Failed to install VPK into L4D2 addons because '{destPath}' is locked or in use " +
                $"(close Left 4 Dead 2 / left4dead2.exe before overwriting, or export to a different filename): {ex.Message}",
                ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(
                $"Failed to install VPK into L4D2 addons because '{destPath}' is not writable (read-only or locked by left4dead2.exe): {ex.Message}",
                ex);
        }

        string? left4dead2Dir = Path.GetDirectoryName(env.AddonsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!string.IsNullOrWhiteSpace(left4dead2Dir))
        {
            UpdateAddonListTxt(left4dead2Dir, fileName);
        }

        return destPath;
    }

    /// <summary>
    /// Updates <c>&lt;L4D2&gt;/left4dead2/addonlist.txt</c> if it already exists and is writable:
    /// pins <paramref name="vpkFileName"/> at the top with <c>"1"</c> and strips obsolete
    /// 32-hex-GUID <c>manikin_&lt;32hex&gt;_*.vpk</c> rows that exceed Source Engine's 64-byte filename buffer.
    /// </summary>
    public static bool UpdateAddonListTxt(string l4d2Left4Dead2Dir, string vpkFileName)
    {
        if (string.IsNullOrWhiteSpace(l4d2Left4Dead2Dir) || string.IsNullOrWhiteSpace(vpkFileName))
            return false;

        string addonListPath = Path.Combine(l4d2Left4Dead2Dir, "addonlist.txt");
        if (!File.Exists(addonListPath))
            return false;

        try
        {
            string[] lines = File.ReadAllLines(addonListPath, Encoding.UTF8);
            var preserved = new List<(string Key, string Value)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string cleanName = Path.GetFileName(vpkFileName).Trim();
            if (string.IsNullOrEmpty(cleanName))
                return false;

            preserved.Add((cleanName, "1"));
            seen.Add(cleanName);

            foreach (string rawLine in lines)
            {
                var match = KeyValuesPairRegex.Match(rawLine);
                if (!match.Success) continue;

                string key = match.Groups[1].Value.Trim();
                string val = match.Groups[2].Value.Trim();
                if (string.IsNullOrEmpty(key)) continue;
                if (string.Equals(key, "AddonList", StringComparison.OrdinalIgnoreCase)) continue;
                if (LegacyGuidAddonVpkRegex.IsMatch(key)) continue;
                if (!seen.Add(key)) continue;

                preserved.Add((key, val));
            }

            var sb = new StringBuilder(preserved.Count * 48 + 32);
            sb.AppendLine("\"AddonList\"");
            sb.AppendLine("{");
            foreach (var (k, v) in preserved)
            {
                sb.Append('\t').Append('"').Append(k).Append("\"\t\t\"").Append(v).AppendLine("\"");
            }
            sb.AppendLine("}");

            File.WriteAllText(addonListPath, sb.ToString(), new UTF8Encoding(false));
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Installs the zero-dependency Unity NDMF baked export bridge script into
    /// &lt;UnityProjectRoot&gt;/Assets/Editor/ManikinBakedExporter.cs.
    /// </summary>
    public static string InstallUnityBakedExporterBridge(string unityProjectOrAssetsDir, bool overwrite = true)
    {
        if (string.IsNullOrWhiteSpace(unityProjectOrAssetsDir) || !Directory.Exists(unityProjectOrAssetsDir))
            throw new DirectoryNotFoundException($"Unity project directory not found: {unityProjectOrAssetsDir}");

        string full = Path.GetFullPath(unityProjectOrAssetsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string assetsDir = Path.GetFileName(full).Equals("Assets", StringComparison.OrdinalIgnoreCase)
            ? full
            : Path.Combine(full, "Assets");

        if (!Directory.Exists(assetsDir))
            throw new DirectoryNotFoundException($"Selected folder does not contain an Assets directory: {unityProjectOrAssetsDir}");

        string editorDir = Path.Combine(assetsDir, "Editor");
        Directory.CreateDirectory(editorDir);
        string destPath = Path.Combine(editorDir, "ManikinBakedExporter.cs");

        // Prefer adjacent tools/ManikinBakedExporter.cs if present; otherwise fall back to embedded script.
        string? externalScript = null;
        string appBase = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(appBase, "tools", "ManikinBakedExporter.cs"),
            Path.Combine(appBase, "ManikinBakedExporter.cs")
        ];
        foreach (string c in candidates)
        {
            if (File.Exists(c))
            {
                externalScript = c;
                break;
            }
        }

        if (externalScript is not null)
        {
            File.Copy(externalScript, destPath, overwrite);
        }
        else
        {
            var asm = typeof(ManikinConverter).Assembly;
            using var stream = asm.GetManifestResourceStream("UnityBridge.ManikinBakedExporter.cs")
                ?? throw new InvalidOperationException("Embedded ManikinBakedExporter.cs resource was not found.");
            using var fs = new FileStream(destPath, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write);
            stream.CopyTo(fs);
        }

        return destPath;
    }

    private static (string? CompilerPath, bool IsNekoMdl, string? Error) ResolveCompiler(
        ConvertOptions options,
        L4d2EnvironmentInfo env,
        int totalTriangles,
        int maxSingleBodygroupVerts,
        int estimatedStudioBodyparts)
    {
        if (!string.IsNullOrWhiteSpace(options.CustomCompilerPath))
        {
            if (!File.Exists(options.CustomCompilerPath))
                return (null, false, $"Custom compiler path does not exist: {options.CustomCompilerPath}");

            bool isNeko = Path.GetFileName(options.CustomCompilerPath)
                .Contains("nekomdl", StringComparison.OrdinalIgnoreCase);
            return (Path.GetFullPath(options.CustomCompilerPath), isNeko, null);
        }

        if (options.PreferredCompiler == CompilerKind.NekoMdl)
        {
            if (env.HasNekoMdl)
                return (env.NekoMdlPath, true, null);
            return (null, false, "nekomdl.exe was requested but not found. Set CustomNekoMdlPath or place nekomdl.exe in tools/.");
        }

        if (options.PreferredCompiler == CompilerKind.StudioMdl)
        {
            if (env.HasStudioMdl)
                return (env.StudioMdlPath, false, null);
            return (null, false, "studiomdl.exe was requested but not found. Install Left 4 Dead 2 Authoring Tools via Steam.");
        }

        // CompilerKind.Auto: upgrade to nekomdl.exe when exceeding stock studiomdl budgets
        bool exceedsStockStudioLimits =
            totalTriangles > ConvertOptions.StudioMdlSafeTriangleLimit ||
            maxSingleBodygroupVerts > SmdWriter.StudioMdlMaxVerticesPerChunk ||
            estimatedStudioBodyparts > ConvertOptions.MaxTotalStudioBodyparts;

        if (exceedsStockStudioLimits && env.HasNekoMdl)
            return (env.NekoMdlPath, true, null);

        if (env.HasStudioMdl)
            return (env.StudioMdlPath, false, null);

        if (env.HasNekoMdl)
            return (env.NekoMdlPath, true, null);

        return (null, false, "Neither studiomdl.exe nor nekomdl.exe was found. Install Left 4 Dead 2 Authoring Tools or provide nekomdl.exe.");
    }

    private static VtfEncodeResult EncodeBaseColorFallback(
        Vector4 baseColor,
        bool hasExplicitUnityMaterial = false,
        bool bakeAlphaIntoVtf = true)
    {
        byte r = (byte)Math.Clamp((int)MathF.Round(baseColor.X * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(baseColor.Y * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(baseColor.Z * 255f), 0, 255);
        byte a;
        if (!bakeAlphaIntoVtf)
        {
            a = 255;
        }
        else if (baseColor.W <= 0.005f)
        {
            // Explicit Unity material with alpha == 0 stays translucent, not opaque 255.
            a = hasExplicitUnityMaterial
                ? (byte)Math.Clamp((int)MathF.Round(MathF.Max(baseColor.W, 0.08f) * 255f), 1, 255)
                : (byte)255;
        }
        else
        {
            a = (byte)Math.Clamp((int)MathF.Round(baseColor.W * 255f), 1, 255);
        }

        if (!hasExplicitUnityMaterial && r == 0 && g == 0 && b == 0) { r = 210; g = 210; b = 210; }
        return VtfWriter.EncodeSolidColor(r, g, b, a, 16, applyHighlightRollOff: true);
    }

    private static byte[]? ResolveUsablePortraitBytes(
        AvatarScene scene,
        ConvertOptions options,
        List<string> warnings)
    {
        byte[]? usableBytes = null;
        var portraitCfg = options.PortraitSettings;
        if (options.CustomVguiPortraitBytes is { Length: > 0 })
        {
            usableBytes = options.CustomVguiPortraitBytes;
        }
        else if (!string.IsNullOrWhiteSpace(options.CustomVguiPortraitPath) && File.Exists(options.CustomVguiPortraitPath))
        {
            usableBytes = File.ReadAllBytes(options.CustomVguiPortraitPath);
        }
        else if (portraitCfg is { SourceMode: PortraitSourceMode.LocalImage } &&
                 !string.IsNullOrWhiteSpace(portraitCfg.LocalImagePath) &&
                 File.Exists(portraitCfg.LocalImagePath))
        {
            usableBytes = File.ReadAllBytes(portraitCfg.LocalImagePath);
        }
        else if (scene.ThumbnailImageBytes is { Length: > 0 })
        {
            usableBytes = scene.ThumbnailImageBytes;
        }

        if (usableBytes is { Length: > 0 })
        {
            try
            {
                _ = VtfWriter.DecodeToRgba(usableBytes);
            }
            catch (Exception ex)
            {
                warnings.Add($"Could not decode portrait image ({ex.Message}); using default Manikin placeholder portrait.");
                usableBytes = null;
            }
        }

        return usableBytes;
    }

    private static byte[]? ResolveUsableIncapPortraitBytes(
        ConvertOptions options,
        List<string> warnings)
    {
        var portraitCfg = options.PortraitSettings;
        byte[]? incapBytes = null;

        if (options.CustomVguiIncapPortraitBytes is { Length: > 0 })
        {
            incapBytes = options.CustomVguiIncapPortraitBytes;
        }
        else if (!string.IsNullOrWhiteSpace(options.CustomVguiIncapPortraitPath) &&
                 File.Exists(options.CustomVguiIncapPortraitPath))
        {
            incapBytes = File.ReadAllBytes(options.CustomVguiIncapPortraitPath);
        }
        else if (portraitCfg is { UseCustomIncapImage: true } &&
                 !string.IsNullOrWhiteSpace(portraitCfg.CustomIncapImagePath) &&
                 File.Exists(portraitCfg.CustomIncapImagePath))
        {
            incapBytes = File.ReadAllBytes(portraitCfg.CustomIncapImagePath);
        }

        if (incapBytes is { Length: > 0 })
        {
            try
            {
                _ = VtfWriter.DecodeToRgba(incapBytes);
            }
            catch (Exception ex)
            {
                warnings.Add($"Could not decode custom incap portrait image ({ex.Message}); falling back to main portrait.");
                incapBytes = null;
            }
        }

        return incapBytes;
    }

    private static SharedVguiPortraits PrepareSharedVguiPortraits(
        AvatarScene scene,
        ConvertOptions options,
        List<string> warnings)
    {
        byte[]? usableBytes = ResolveUsablePortraitBytes(scene, options, warnings);
        byte[]? incapBytes = ResolveUsableIncapPortraitBytes(options, warnings);
        var portraitCfg = options.PortraitSettings ?? new VguiPortraitSettings();

        if (portraitCfg.IsDefault && incapBytes is null)
        {
            byte[] panelVtf = VtfWriter.CreateVguiPanelVtf(usableBytes);
            byte[] incapVtf = VtfWriter.CreateVguiIncapVtf(usableBytes);
            byte[] lobbyVtf = VtfWriter.CreateVguiLobbyOrSelectVtf(usableBytes);
            byte[] selectVtf = VtfWriter.CreateVguiLobbyOrSelectVtf(usableBytes);
            byte[] addonJpg = VtfWriter.CreateAddonImageJpg(usableBytes, 256, 256, quality: 90);
            return new SharedVguiPortraits(panelVtf, incapVtf, lobbyVtf, selectVtf, addonJpg);
        }

        var effectiveCfg = portraitCfg.Clone();
        if (incapBytes is { Length: > 0 })
            effectiveCfg.UseCustomIncapImage = true;

        var encoded = VguiPortraitComposer.ComposeAndEncodeAll(usableBytes, incapBytes, effectiveCfg);
        return new SharedVguiPortraits(
            encoded.PanelVtf,
            encoded.IncapVtf,
            encoded.LobbyVtf,
            encoded.SelectVtf,
            encoded.AddonImageJpg);
    }

    private static void WriteVguiPortraits(string stageDir, SurvivorTemplateInfo surv, SharedVguiPortraits portraits)
    {
        string vguiDir = Path.Combine(stageDir, "materials", "vgui");
        Directory.CreateDirectory(vguiDir);
        var utf8NoBom = new UTF8Encoding(false);

        void WriteIcon(string iconName, byte[] vtfBytes)
        {
            File.WriteAllBytes(Path.Combine(vguiDir, $"{iconName}.vtf"), vtfBytes);
            File.WriteAllText(
                Path.Combine(vguiDir, $"{iconName}.vmt"),
                VmtGenerator.GenerateVguiVmt($"vgui/{iconName}"),
                utf8NoBom);
        }

        WriteIcon(surv.VguiPanelName, portraits.PanelVtf);
        WriteIcon(surv.VguiIncapName, portraits.IncapVtf);
        WriteIcon(surv.VguiLobbyName, portraits.LobbyVtf);
        WriteIcon(surv.VguiSelectName, portraits.SelectVtf);
    }

    internal static PreviewMeshPart BuildPreviewMeshPart(RetargetedMeshPart part, int geometryVersion = 1)
    {
        var verts = new PreviewVertex[part.Vertices.Count];
        for (int i = 0; i < part.Vertices.Count; i++)
        {
            var rv = part.Vertices[i];
            verts[i] = new PreviewVertex
            {
                Position = rv.Position,
                Normal = rv.Normal,
                Uv = rv.Uv
            };
        }

        var pPart = new PreviewMeshPart
        {
            Name = part.Name,
            ExportMode = part.ExportMode,
            BodyPartIndex = part.BodyPartIndex,
            BodyPartName = part.BodyPartName,
            SubModelIndex = part.SubModelIndex,
            SubModelName = part.SubModelName,
            DefaultActive = part.DefaultActive,
            GeometryVersion = geometryVersion,
            Vertices = verts
        };
        foreach (var sm in part.SubMeshes)
        {
            pPart.SubMeshes.Add(new PreviewSubMesh
            {
                MaterialIndex = sm.MaterialIndex,
                StartVertex = sm.StartVertex,
                VertexCount = sm.VertexCount
            });
        }
        return pPart;
    }

    internal static List<PreviewMaterial> BuildPreviewMaterials(IReadOnlyList<AvatarMaterial> materials)
    {
        var result = new List<PreviewMaterial>(materials.Count);
        foreach (var mat in materials)
        {
            result.Add(new PreviewMaterial
            {
                Index = mat.Index,
                Name = mat.Name,
                BaseColor = mat.BaseColor,
                EncodedTextureBytes = mat.MainTexture?.EncodedBytes,
                ForceAlphaTest = mat.ForceAlphaTest,
                AlphaMode = mat.AlphaMode,
                AlphaCutoff = mat.AlphaCutoff,
                RenderQueue = mat.RenderQueue,
                CullMode = mat.CullMode,
                HasExplicitUnityMaterial = mat.HasExplicitUnityMaterial
            });
        }

        return result;
    }

    private static AvatarPreviewData BuildPreviewData(string avatarName, RetargetedModel retargeted)
    {
        var visibleMin = new Vector3(float.PositiveInfinity);
        var visibleMax = new Vector3(float.NegativeInfinity);
        var allMin = new Vector3(float.PositiveInfinity);
        var allMax = new Vector3(float.NegativeInfinity);
        int totalTris = 0;

        var previewParts = new List<PreviewMeshPart>(retargeted.MeshParts.Count);
        foreach (var part in retargeted.MeshParts)
        {
            bool includeInVisibleBounds = part.DefaultActive && part.ExportMode != PartExportMode.Hidden;
            var pPart = BuildPreviewMeshPart(part, geometryVersion: 1);
            for (int i = 0; i < pPart.Vertices.Length; i++)
            {
                var pos = pPart.Vertices[i].Position;
                allMin = Vector3.Min(allMin, pos);
                allMax = Vector3.Max(allMax, pos);
                if (includeInVisibleBounds)
                {
                    visibleMin = Vector3.Min(visibleMin, pos);
                    visibleMax = Vector3.Max(visibleMax, pos);
                }
            }

            totalTris += pPart.TriangleCount;
            previewParts.Add(pPart);
        }

        Vector3 min = !float.IsInfinity(visibleMin.X) ? visibleMin : allMin;
        Vector3 max = !float.IsInfinity(visibleMax.X) ? visibleMax : allMax;
        if (float.IsInfinity(min.X))
        {
            min = Vector3.Zero;
            max = new Vector3(16f, 16f, 64f);
        }

        var preview = new AvatarPreviewData
        {
            AvatarName = avatarName,
            TargetSurvivor = retargeted.Survivor.Kind,
            BoundsMin = min,
            BoundsMax = max,
            OriginalBoneCount = retargeted.OriginalBoneCount,
            FinalBoneCount = retargeted.ProportionSkeleton.Count,
            TotalTriangles = totalTris,
            AutoArmFoldAppliedDeg = retargeted.AutoArmFoldAppliedDeg,
            AutoGroundOffsetInches = retargeted.AutoGroundOffsetInches,
            AutoHeightScaleApplied = retargeted.AutoHeightScaleApplied,
            RetargetedModel = retargeted,
            ViewmodelArmsPart = retargeted.ViewmodelArmsMesh is not null
                ? BuildPreviewMeshPart(retargeted.ViewmodelArmsMesh, geometryVersion: 1)
                : null
        };

        preview.Parts.AddRange(previewParts);

        int refCount = retargeted.ReferenceSkeleton.Count;
        for (int i = 0; i < retargeted.ProportionSkeleton.Count; i++)
        {
            var b = retargeted.ProportionSkeleton[i];
            preview.Bones.Add(new PreviewBone
            {
                Id = b.Id,
                ParentId = b.ParentId,
                Name = b.Name,
                WorldPosition = b.WorldPosition,
                IsJiggleBone = b.IsJiggleBone,
                IsCoreValveBone = i < refCount
            });
        }

        foreach (var rb in retargeted.ReferenceSkeleton)
        {
            preview.ReferenceBones.Add(new PreviewBone
            {
                Id = rb.Id,
                ParentId = rb.ParentId,
                Name = rb.Name,
                WorldPosition = rb.WorldPosition,
                IsJiggleBone = false,
                IsCoreValveBone = true
            });
        }

        preview.Materials.AddRange(BuildPreviewMaterials(retargeted.Materials));
        preview.Warnings.AddRange(retargeted.Warnings);
        return preview;
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        if (!Directory.Exists(sourceDir)) return;
        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(sourceDir, file);
            string dest = Path.Combine(destDir, rel);
            string? parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);
            File.Copy(file, dest, overwrite: true);
        }
    }
}
