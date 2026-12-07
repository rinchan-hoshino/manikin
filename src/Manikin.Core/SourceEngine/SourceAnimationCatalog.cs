using System.Collections.Concurrent;
using System.Numerics;
using Manikin.Core.Compiler;
using Manikin.Core.Models;
using Manikin.Core.Templates;

namespace Manikin.Core.SourceEngine;

public enum SourceRecommendedWeapon
{
    None = 0,
    Rifle = 1,
    Pistol = 2,
    Shotgun = 3,
    Axe = 4,
    Medkit = 5
}

public sealed class SourceAnimationSequenceEntry
{
    public string Name { get; init; } = string.Empty;
    public string ActivityName { get; init; } = string.Empty;
    public string Category { get; init; } = "其他序列";
    public int FrameCount { get; init; } = 1;
    public float Fps { get; init; } = 30f;
    public bool IsLooping { get; init; }
    public bool IsDelta { get; init; }
    public bool HasMoveYawBlend { get; init; }
    public bool HasAimPitchBlend { get; init; }
    public SourceRecommendedWeapon RecommendedWeapon { get; init; } = SourceRecommendedWeapon.None;
    public string SourceFile { get; init; } = string.Empty;
    public string SearchIndex { get; init; } = string.Empty;

    public float DurationSeconds => FrameCount <= 1 || Fps <= 0.01f ? 0f : (FrameCount - 1) / Fps;

    public PreviewPoseKind ToFallbackPreviewPoseKind() => RecommendedWeapon switch
    {
        SourceRecommendedWeapon.Pistol => PreviewPoseKind.Pistol,
        SourceRecommendedWeapon.Shotgun => PreviewPoseKind.Shotgun,
        SourceRecommendedWeapon.Axe => PreviewPoseKind.Melee,
        SourceRecommendedWeapon.Medkit => PreviewPoseKind.Medkit,
        SourceRecommendedWeapon.Rifle => PreviewPoseKind.Rifle,
        _ => PreviewPoseKind.BindPose
    };
}

public sealed class SourceInspectionPreset
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string[] CandidateSequences { get; init; } = [];
    public PreviewPoseKind FallbackPoseKind { get; init; } = PreviewPoseKind.Rifle;
    public SourceRecommendedWeapon RecommendedWeapon { get; init; } = SourceRecommendedWeapon.None;
    public bool IsBindPose { get; init; }
    public bool LoopByDefault { get; init; } = true;
}

public readonly record struct SourceAnimationSampleInfo(
    string ResolvedSequenceName,
    int FrameCount,
    float Fps,
    float CurrentFrame,
    bool IsDeltaWithBaseOverlay,
    SourceRecommendedWeapon RecommendedWeapon);

public sealed class SurvivorAnimationLibrary
{
    public string RequestedSurvivorSet { get; init; } = "teenangst";
    public string ResolvedSurvivorSet { get; init; } = "teenangst";
    public string? ResolvedAssetRoot { get; init; }
    public IReadOnlyList<SourceAnimationSequenceEntry> Sequences { get; init; } = [];
    internal Dictionary<string, (SourceMdlArchive Archive, SourceMdlSequenceInfo Seq, SourceAnimationSequenceEntry Entry)> Lookup { get; init; }
        = new(StringComparer.OrdinalIgnoreCase);
    internal SourceMdlArchive? PrimaryAnimArchive { get; init; }
}

/// <summary>
/// Auto-discovers, aggregates, and caches the full official Left 4 Dead 2 survivor animation library
/// (~850-1000+ sequences across survivor_*.mdl, anim_*.mdl+.ani, gestures_*.mdl+.ani, anim_gestures.mdl)
/// from Steam VPKs or loose asset directories, providing curated presets, categorized search, and
/// exact PoseParameter-blended frame sampling (move_yaw, body_pitch, body_yaw, and delta base-pose padding).
/// </summary>
public static class SourceAnimationCatalog
{
    public static readonly string[] AllSurvivorSets =
    [
        "producer", "gambler", "coach", "mechanic",
        "teenangst", "namvet", "biker", "manager"
    ];

    public static readonly string[] AllCategories =
    [
        "全部",
        "精选检视",
        "步枪/主武器",
        "手枪/副武器",
        "霰弹/重武",
        "近战挥砍",
        "医疗/道具",
        "移动/蹲跳",
        "倒地/挂边/受控",
        "手势/叠加",
        "其他序列"
    ];

    public static IReadOnlyList<SourceInspectionPreset> CuratedPresets { get; } =
    [
        new SourceInspectionPreset
        {
            Id = "bindpose",
            DisplayName = "原骨",
            IsBindPose = true,
            FallbackPoseKind = PreviewPoseKind.BindPose,
            RecommendedWeapon = SourceRecommendedWeapon.None,
            LoopByDefault = false
        },
        new SourceInspectionPreset
        {
            Id = "idle_rifle",
            DisplayName = "步枪站立",
            CandidateSequences = ["Idle_Standing_Rifle", "Idle_Calm_Rifle"],
            FallbackPoseKind = PreviewPoseKind.Rifle,
            RecommendedWeapon = SourceRecommendedWeapon.Rifle
        },
        new SourceInspectionPreset
        {
            Id = "run_rifle",
            DisplayName = "步枪奔跑",
            CandidateSequences = ["Run_Rifle", "Walk_Rifle"],
            FallbackPoseKind = PreviewPoseKind.Run,
            RecommendedWeapon = SourceRecommendedWeapon.Rifle
        },
        new SourceInspectionPreset
        {
            Id = "crouch_rifle",
            DisplayName = "步枪蹲姿",
            CandidateSequences = ["Idle_Crouching_Rifle", "CrouchWalk_Rifle"],
            FallbackPoseKind = PreviewPoseKind.CrouchRifle,
            RecommendedWeapon = SourceRecommendedWeapon.Rifle
        },
        new SourceInspectionPreset
        {
            Id = "idle_pistol",
            DisplayName = "手枪站立",
            CandidateSequences = ["Idle_Standing_Pistol", "Idle_Calm_Pistol"],
            FallbackPoseKind = PreviewPoseKind.Pistol,
            RecommendedWeapon = SourceRecommendedWeapon.Pistol
        },
        new SourceInspectionPreset
        {
            Id = "idle_shotgun",
            DisplayName = "霰弹持握",
            CandidateSequences = ["Idle_Standing_PumpShotgun", "Idle_Standing_Shotgun", "Idle_Standing_AutoShotgun"],
            FallbackPoseKind = PreviewPoseKind.Shotgun,
            RecommendedWeapon = SourceRecommendedWeapon.Shotgun
        },
        new SourceInspectionPreset
        {
            Id = "melee_axe",
            DisplayName = "近战斧砍",
            CandidateSequences = ["Melee_Sweep_Axe_01", "Melee_Sweep_Axe", "Idle_Standing_axe", "Idle_Standing_katana"],
            FallbackPoseKind = PreviewPoseKind.Melee,
            RecommendedWeapon = SourceRecommendedWeapon.Axe
        },
        new SourceInspectionPreset
        {
            Id = "heal_self",
            DisplayName = "打包自救",
            CandidateSequences = ["Heal_Self_Standing", "Heal_Self_Standing_06", "Heal_Self_Crouching_01", "Idle_Standing_FirstAidKit"],
            FallbackPoseKind = PreviewPoseKind.Medkit,
            RecommendedWeapon = SourceRecommendedWeapon.Medkit
        },
        new SourceInspectionPreset
        {
            Id = "heal_friend",
            DisplayName = "扶队友",
            CandidateSequences = ["Heal_Incap_Standing", "Heal_Incap_Standing_03", "Heal_Friend_Standing", "Heal_Incap_Crouching"],
            FallbackPoseKind = PreviewPoseKind.Medkit,
            RecommendedWeapon = SourceRecommendedWeapon.Medkit
        },
        new SourceInspectionPreset
        {
            Id = "incap",
            DisplayName = "倒地躺姿",
            CandidateSequences = ["Idle_Incap_Pistol", "Idle_Incap_Elites", "Idle_Incap", "Collapse_to_Incap"],
            FallbackPoseKind = PreviewPoseKind.Pistol,
            RecommendedWeapon = SourceRecommendedWeapon.Pistol
        },
        new SourceInspectionPreset
        {
            Id = "hang",
            DisplayName = "挂边",
            CandidateSequences = ["Idle_Incap_Hanging1", "Idle_Incap_Hanging2", "Idle_Incap_Hanging3", "Ledge_Grab"],
            FallbackPoseKind = PreviewPoseKind.BindPose,
            RecommendedWeapon = SourceRecommendedWeapon.None
        },
        new SourceInspectionPreset
        {
            Id = "pinned",
            DisplayName = "被控挣扎",
            CandidateSequences = ["Idle_Charged", "Idle_Pounced", "Idle_Tongued_choking_ground", "Idle_Jockeyed"],
            FallbackPoseKind = PreviewPoseKind.BindPose,
            RecommendedWeapon = SourceRecommendedWeapon.None
        }
    ];

    private static readonly HashSet<string> CuratedSequenceNameSet = new(
        CuratedPresets.SelectMany(p => p.CandidateSequences),
        StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, SurvivorAnimationLibrary> LibraryCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly Lazy<string?> AutoDetectedL4d2Root = new(() =>
    {
        try
        {
            string? steamRoot = SteamLocator.Locate().L4d2RootPath;
            if (!string.IsNullOrWhiteSpace(steamRoot) && Directory.Exists(steamRoot))
                return steamRoot;
        }
        catch
        {
            // Ignore Steam detection failure on non-Windows hosts
        }

        foreach (string dir in EnumerateDevAssetRoots())
        {
            if (Directory.Exists(dir))
                return dir;
        }

        return null;
    });

    private static IEnumerable<string> EnumerateDevAssetRoots()
    {
        string? devRoot = Environment.GetEnvironmentVariable("MANIKIN_DEV_L4D2_ASSETS_DIR");
        if (string.IsNullOrWhiteSpace(devRoot))
            yield break;

        yield return devRoot;
        yield return Path.Combine(devRoot, "l4d2", "vrc2l4d2", "source", "official");
        yield return Path.Combine(devRoot, "l4d2-assets");
        yield return Path.Combine(devRoot, "l4d2_pak01_extract");
    }

    public static string NormalizeSurvivorSet(SurvivorKind survivor) =>
        SurvivorTemplateCatalog.Get(survivor).AnimSet;

    public static string NormalizeSurvivorSet(string? survivorSet)
    {
        if (string.IsNullOrWhiteSpace(survivorSet))
            return "teenangst";

        string trimmed = survivorSet.Trim().ToLowerInvariant();
        if (trimmed.StartsWith("survivor_", StringComparison.Ordinal))
            trimmed = trimmed["survivor_".Length..];
        if (trimmed.StartsWith("anim_", StringComparison.Ordinal))
            trimmed = trimmed["anim_".Length..];

        return trimmed switch
        {
            "zoey" or "teenangst" => "teenangst",
            "bill" or "namvet" => "namvet",
            "francis" or "biker" => "biker",
            "louis" or "manager" => "manager",
            "rochelle" or "producer" => "producer",
            "nick" or "gambler" => "gambler",
            "coach" => "coach",
            "ellis" or "mechanic" => "mechanic",
            _ => trimmed
        };
    }

    public static SurvivorAnimationLibrary GetLibrary(SurvivorKind survivor, string? l4d2Dir = null) =>
        GetLibrary(NormalizeSurvivorSet(survivor), l4d2Dir);

    public static SurvivorAnimationLibrary GetLibrary(string survivorSet, string? l4d2Dir = null)
    {
        string normalizedSet = NormalizeSurvivorSet(survivorSet);
        string rootKey = string.IsNullOrWhiteSpace(l4d2Dir) ? "<auto>" : l4d2Dir.Trim();
        string cacheKey = $"{rootKey}|{normalizedSet}";
        return LibraryCache.GetOrAdd(cacheKey, _ => BuildLibrary(normalizedSet, l4d2Dir));
    }

    public static void InvalidateCache() => LibraryCache.Clear();

    /// <summary>
    /// Searches a survivor's sequence catalog by category and free-text query (matches English
    /// sequence name, activity name, or Chinese category/keywords).
    /// </summary>
    public static IReadOnlyList<SourceAnimationSequenceEntry> FilterSequences(
        SurvivorAnimationLibrary library,
        string? searchQuery = null,
        string? category = null)
    {
        IEnumerable<SourceAnimationSequenceEntry> query = library.Sequences;

        if (!string.IsNullOrWhiteSpace(category) && !category.Equals("全部", StringComparison.OrdinalIgnoreCase))
        {
            if (category.Equals("精选检视", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(s =>
                    s.Category.Equals("精选检视", StringComparison.OrdinalIgnoreCase)
                    || CuratedSequenceNameSet.Contains(s.Name));
            }
            else
            {
                query = query.Where(s => s.Category.Equals(category, StringComparison.OrdinalIgnoreCase));
            }
        }

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            string[] tokens = searchQuery
                .Trim()
                .ToLowerInvariant()
                .Split([' ', '\t', ',', '，'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length > 0)
            {
                query = query.Where(s =>
                {
                    foreach (string tok in tokens)
                    {
                        if (!s.SearchIndex.Contains(tok, StringComparison.Ordinal))
                            return false;
                    }
                    return true;
                });
            }
        }

        return query.ToArray();
    }

    /// <summary>
    /// Resolves a curated preset to an actual sequence name available in the survivor's catalog (or null if BindPose/unavailable).
    /// </summary>
    public static SourceAnimationSequenceEntry? ResolvePresetSequence(
        SurvivorAnimationLibrary library,
        SourceInspectionPreset preset)
    {
        if (preset.IsBindPose)
            return null;

        foreach (string candidate in preset.CandidateSequences)
        {
            if (library.Lookup.TryGetValue(candidate, out var hit))
                return hit.Entry;
        }

        // Substring fallback if exact name differs slightly across L4D1/L4D2 survivor sets
        foreach (string candidate in preset.CandidateSequences)
        {
            var partial = library.Sequences.FirstOrDefault(s =>
                s.Name.Contains(candidate, StringComparison.OrdinalIgnoreCase));
            if (partial is not null)
                return partial;
        }

        return null;
    }

    public static IReadOnlyDictionary<string, SourceBonePose>? SampleSequencePose(
        SurvivorKind survivor,
        string sequenceName,
        float normalizedTime = 0f,
        float moveYawDeg = 0f,
        float bodyPitchDeg = 0f,
        float bodyYawDeg = 0f,
        string? l4d2Dir = null) =>
        SampleSequencePose(
            NormalizeSurvivorSet(survivor),
            sequenceName,
            normalizedTime,
            moveYawDeg,
            bodyPitchDeg,
            bodyYawDeg,
            l4d2Dir,
            out _);

    public static IReadOnlyDictionary<string, SourceBonePose>? SampleSequencePose(
        string survivorSet,
        string sequenceName,
        float normalizedTime,
        float moveYawDeg,
        float bodyPitchDeg,
        float bodyYawDeg,
        string? l4d2Dir,
        out SourceAnimationSampleInfo sampleInfo)
    {
        sampleInfo = new SourceAnimationSampleInfo(sequenceName, 1, 30f, 0f, false, SourceRecommendedWeapon.None);
        if (string.IsNullOrWhiteSpace(sequenceName) || sequenceName.Equals("BindPose", StringComparison.OrdinalIgnoreCase))
            return null;

        var lib = GetLibrary(survivorSet, l4d2Dir);
        if (!lib.Lookup.TryGetValue(sequenceName, out var found))
        {
            // Case-insensitive substring fallback
            var match = lib.Sequences.FirstOrDefault(s =>
                s.Name.Equals(sequenceName, StringComparison.OrdinalIgnoreCase)
                || s.Name.Contains(sequenceName, StringComparison.OrdinalIgnoreCase));
            if (match is null || !lib.Lookup.TryGetValue(match.Name, out found))
                return null;
        }

        var (archive, seq, entry) = found;
        float clampedNorm = float.IsFinite(normalizedTime) ? Math.Clamp(normalizedTime, 0f, 1f) : 0f;
        float currentFrame = entry.FrameCount > 1 ? clampedNorm * (entry.FrameCount - 1) : 0f;

        var poseParams = BuildPoseParameterMap(moveYawDeg, bodyPitchDeg, bodyYawDeg);

        try
        {
            if (entry.IsDelta)
            {
                // Pure upper-body Aim_* / Gesture_* delta sequence:
                // Pad onto a standing idle base pose so the lower body never collapses to T-Pose!
                var basePose = BuildStandingBasePose(lib, entry.RecommendedWeapon);
                var deltaPose = archive.EvaluateSequencePoseBlended(
                    seq,
                    clampedNorm,
                    isNormalizedCycle: true,
                    poseParams: poseParams,
                    returnRawDelta: true);

                SourceMdlArchive.ApplyDeltaOverlay(basePose, deltaPose, weight: 1.0f);
                sampleInfo = new SourceAnimationSampleInfo(
                    entry.Name,
                    entry.FrameCount,
                    entry.Fps,
                    currentFrame,
                    IsDeltaWithBaseOverlay: true,
                    entry.RecommendedWeapon);
                return basePose;
            }

            var pose = archive.EvaluateSequencePoseBlended(
                seq,
                clampedNorm,
                isNormalizedCycle: true,
                poseParams: poseParams,
                returnRawDelta: false);

            // If user adjusted body_pitch / body_yaw on a non-delta sequence that doesn't natively blend aim pitch,
            // smoothly overlay the matching AimMatrix_* delta so pitch/yaw inspection works everywhere.
            if (!entry.HasAimPitchBlend
                && (MathF.Abs(bodyPitchDeg) > 0.5f || MathF.Abs(bodyYawDeg) > 0.5f))
            {
                TryApplyMatchingAimMatrixOverlay(lib, entry.RecommendedWeapon, poseParams, pose);
            }

            sampleInfo = new SourceAnimationSampleInfo(
                entry.Name,
                entry.FrameCount,
                entry.Fps,
                currentFrame,
                IsDeltaWithBaseOverlay: false,
                entry.RecommendedWeapon);
            return pose;
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, float> BuildPoseParameterMap(float moveYawDeg, float bodyPitchDeg, float bodyYawDeg)
    {
        float yawClamped = float.IsFinite(moveYawDeg) ? Math.Clamp(moveYawDeg, -180f, 180f) : 0f;
        float pitchClamped = float.IsFinite(bodyPitchDeg) ? Math.Clamp(bodyPitchDeg, -90f, 90f) : 0f;
        float bodyYawClamped = float.IsFinite(bodyYawDeg) ? Math.Clamp(bodyYawDeg, -90f, 90f) : 0f;

        float rad = yawClamped * (MathF.PI / 180f);
        // Source L4D2 locomotion convention:
        // move_yaw = 0° => forward North (move_x = +1, move_y = 0)
        // move_yaw = +90° => strafe right East (move_x = 0, move_y = +1)
        // move_yaw = -90° => strafe left West (move_x = 0, move_y = -1)
        // move_yaw = ±180° => backward South (move_x = -1, move_y = 0)
        float moveX = MathF.Cos(rad);
        float moveY = MathF.Sin(rad);

        return new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
        {
            ["move_yaw"] = yawClamped,
            ["move_x"] = moveX,
            ["move_y"] = moveY,
            ["body_pitch"] = pitchClamped,
            ["body_yaw"] = bodyYawClamped,
            ["aim_pitch"] = pitchClamped,
            ["aim_yaw"] = bodyYawClamped,
            ["head_pitch"] = pitchClamped * 0.5f,
            ["head_yaw"] = bodyYawClamped * 0.5f
        };
    }

    private static Dictionary<string, SourceBonePose> BuildStandingBasePose(
        SurvivorAnimationLibrary lib,
        SourceRecommendedWeapon weapon)
    {
        string[] baseCandidates = weapon switch
        {
            SourceRecommendedWeapon.Pistol => ["Idle_Standing_Pistol", "Idle_Calm_Pistol", "Idle_Standing_Rifle"],
            SourceRecommendedWeapon.Shotgun => ["Idle_Standing_PumpShotgun", "Idle_Standing_Shotgun", "Idle_Standing_Rifle"],
            SourceRecommendedWeapon.Axe => ["Idle_Standing_axe", "Idle_Standing_katana", "Idle_Standing_Rifle"],
            SourceRecommendedWeapon.Medkit => ["Idle_Standing_FirstAidKit", "Idle_Standing_Rifle"],
            _ => ["Idle_Standing_Rifle", "Idle_Calm_Rifle", "Idle_Standing_Pistol"]
        };

        foreach (string name in baseCandidates)
        {
            if (lib.Lookup.TryGetValue(name, out var baseFound) && !baseFound.Entry.IsDelta)
            {
                try
                {
                    return baseFound.Archive.EvaluateSequencePoseBlended(
                        baseFound.Seq,
                        0f,
                        isNormalizedCycle: true,
                        poseParams: null,
                        returnRawDelta: false);
                }
                catch
                {
                    // Try next candidate
                }
            }
        }

        // Fallback to embedded standing rifle pose
        var embedded = BuiltinPoseLibrary.GetPose(PreviewPoseKind.Rifle);
        if (embedded is not null)
            return new Dictionary<string, SourceBonePose>(embedded, StringComparer.OrdinalIgnoreCase);

        var bindFallback = new Dictionary<string, SourceBonePose>(StringComparer.OrdinalIgnoreCase);
        if (lib.PrimaryAnimArchive is not null)
        {
            foreach (var b in lib.PrimaryAnimArchive.Bones)
                bindFallback[b.Name] = new SourceBonePose(b.LocalPosition, b.LocalQuaternion);
        }
        return bindFallback;
    }

    private static void TryApplyMatchingAimMatrixOverlay(
        SurvivorAnimationLibrary lib,
        SourceRecommendedWeapon weapon,
        IReadOnlyDictionary<string, float> poseParams,
        Dictionary<string, SourceBonePose> basePose)
    {
        string[] weaponTokens = weapon switch
        {
            SourceRecommendedWeapon.Pistol => ["Pistol", "Elites", "Rifle"],
            SourceRecommendedWeapon.Shotgun => ["PumpShotgun", "Shotgun", "Rifle"],
            SourceRecommendedWeapon.Axe => ["Axe", "Melee", "Rifle"],
            SourceRecommendedWeapon.Medkit => ["FirstAidKit", "Medkit", "Rifle"],
            _ => ["Rifle", "Pistol"]
        };

        SourceAnimationSequenceEntry? picked = null;
        foreach (string token in weaponTokens)
        {
            picked = lib.Sequences.FirstOrDefault(s =>
                s.HasAimPitchBlend
                && s.Name.Contains("AimMatrix", StringComparison.OrdinalIgnoreCase)
                && s.Name.Contains(token, StringComparison.OrdinalIgnoreCase)
                && !s.Name.Contains("Crouch", StringComparison.OrdinalIgnoreCase)
                && !s.Name.Contains("Incap", StringComparison.OrdinalIgnoreCase));
            if (picked is not null) break;
        }

        picked ??= lib.Sequences.FirstOrDefault(s =>
            s.HasAimPitchBlend && s.Name.Contains("AimMatrix", StringComparison.OrdinalIgnoreCase));
        picked ??= lib.Sequences.FirstOrDefault(s => s.HasAimPitchBlend);

        if (picked is null || !lib.Lookup.TryGetValue(picked.Name, out var aimFound))
            return;

        try
        {
            var delta = aimFound.Archive.EvaluateSequencePoseBlended(
                aimFound.Seq,
                0f,
                isNormalizedCycle: true,
                poseParams: poseParams,
                returnRawDelta: true);
            SourceMdlArchive.ApplyDeltaOverlay(basePose, delta, weight: 1.0f);
        }
        catch
        {
            // Ignore overlay failure
        }
    }

    private static SurvivorAnimationLibrary BuildLibrary(string requestedSet, string? explicitL4d2Dir)
    {
        var candidateRoots = EnumerateCandidateAssetRoots(explicitL4d2Dir).ToArray();
        var lookup = new Dictionary<string, (SourceMdlArchive, SourceMdlSequenceInfo, SourceAnimationSequenceEntry)>(
            StringComparer.OrdinalIgnoreCase);
        var orderedEntries = new List<SourceAnimationSequenceEntry>(1024);

        string resolvedSet = requestedSet;
        string? resolvedRoot = null;
        SourceMdlArchive? primaryAnimArchive = null;

        // First try requested survivor set across all candidate roots; if nothing found, fallback to teenangst
        string[] setsToTry = requestedSet.Equals("teenangst", StringComparison.OrdinalIgnoreCase)
            ? [requestedSet]
            : [requestedSet, "teenangst"];

        foreach (string trySet in setsToTry)
        {
            string[] relMdls =
            [
                $"models/survivors/anim_{trySet}.mdl",
                $"models/survivors/gestures_{trySet}.mdl",
                $"models/survivors/survivor_{trySet}.mdl",
                "models/survivors/anim_gestures.mdl"
            ];

            int loadedFiles = 0;
            foreach (string relMdl in relMdls)
            {
                var archive = TryLoadArchiveAcrossRoots(candidateRoots, relMdl, out string? hitRoot);
                if (archive is null) continue;

                loadedFiles++;
                resolvedRoot ??= hitRoot;
                if (primaryAnimArchive is null && relMdl.Contains("anim_", StringComparison.OrdinalIgnoreCase))
                    primaryAnimArchive = archive;

                string sourceFileName = Path.GetFileName(relMdl);
                foreach (var seq in archive.Sequences)
                {
                    if (string.IsNullOrWhiteSpace(seq.Label))
                        continue;
                    if (lookup.ContainsKey(seq.Label))
                        continue;

                    var entry = BuildSequenceEntry(archive, seq, sourceFileName);
                    lookup[seq.Label] = (archive, seq, entry);
                    orderedEntries.Add(entry);
                }
            }

            if (loadedFiles > 0)
            {
                resolvedSet = trySet;
                break;
            }
        }

        // Sort: Curated presets first, then alphabetical by category & name
        orderedEntries.Sort((a, b) =>
        {
            bool aCurated = CuratedSequenceNameSet.Contains(a.Name);
            bool bCurated = CuratedSequenceNameSet.Contains(b.Name);
            if (aCurated != bCurated) return aCurated ? -1 : 1;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        return new SurvivorAnimationLibrary
        {
            RequestedSurvivorSet = requestedSet,
            ResolvedSurvivorSet = resolvedSet,
            ResolvedAssetRoot = resolvedRoot,
            Sequences = orderedEntries,
            Lookup = lookup,
            PrimaryAnimArchive = primaryAnimArchive
        };
    }

    private static IEnumerable<string> EnumerateCandidateAssetRoots(string? explicitDir)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(explicitDir) && Directory.Exists(explicitDir) && seen.Add(explicitDir))
            yield return explicitDir;

        string? autoRoot = AutoDetectedL4d2Root.Value;
        if (!string.IsNullOrWhiteSpace(autoRoot) && Directory.Exists(autoRoot) && seen.Add(autoRoot))
            yield return autoRoot;

        foreach (string dir in EnumerateDevAssetRoots())
        {
            if (Directory.Exists(dir) && seen.Add(dir))
                yield return dir;
        }
    }

    private static SourceMdlArchive? TryLoadArchiveAcrossRoots(
        string[] roots,
        string relMdl,
        out string? matchedRoot)
    {
        matchedRoot = null;
        string relAni = Path.ChangeExtension(relMdl, ".ani").Replace('\\', '/');

        foreach (string root in roots)
        {
            try
            {
                if (!SourceVpkReader.TryReadAsset(root, relMdl, out byte[] mdlBytes) || mdlBytes.Length < 64)
                    continue;

                byte[]? aniBytes = null;
                if (SourceVpkReader.TryReadAsset(root, relAni, out byte[] loadedAni) && loadedAni.Length > 0)
                    aniBytes = loadedAni;

                var archive = SourceMdlArchive.Parse(mdlBytes, aniBytes);
                matchedRoot = root;
                return archive;
            }
            catch
            {
                // Gracefully skip corrupt/truncated MDL or missing _000.vpk chunk without crashing
            }
        }

        return null;
    }

    private static SourceAnimationSequenceEntry BuildSequenceEntry(
        SourceMdlArchive archive,
        SourceMdlSequenceInfo seq,
        string sourceFileName)
    {
        int maxFrames = 1;
        float fps = 30f;
        bool animDelta = false;
        bool foundAnyAnim = false;

        foreach (int animIdx in seq.AnimIndices)
        {
            if ((uint)animIdx >= (uint)archive.Animations.Count)
                continue;
            var anim = archive.Animations[animIdx];
            if (anim.NumFrames > maxFrames)
                maxFrames = anim.NumFrames;
            if (!foundAnyAnim && anim.Fps > 0.1f)
            {
                fps = anim.Fps;
                foundAnyAnim = true;
            }
            if ((anim.Flags & 0x0004) != 0) // STUDIO_ANIM_DELTA
                animDelta = true;
        }

        bool hasMoveYaw = SequenceUsesPoseParam(archive, seq, "move_yaw", "move_x", "move_y");
        bool hasAimPitch = SequenceUsesPoseParam(archive, seq, "body_pitch", "body_yaw", "aim_pitch", "aim_yaw");

        bool isDelta = (seq.Flags & SourceMdlSequenceInfo.FlagDelta) != 0
            || animDelta
            || seq.Label.StartsWith("AimMatrix", StringComparison.OrdinalIgnoreCase)
            || seq.Label.StartsWith("Aim_", StringComparison.OrdinalIgnoreCase)
            || seq.Label.StartsWith("Gesture_", StringComparison.OrdinalIgnoreCase)
            || seq.Label.StartsWith("g_", StringComparison.OrdinalIgnoreCase)
            || sourceFileName.StartsWith("gestures_", StringComparison.OrdinalIgnoreCase);

        var weapon = InferRecommendedWeapon(seq.Label, seq.ActivityName);
        string category = ClassifyCategory(seq.Label, seq.ActivityName, isDelta, weapon);

        string cnKeywords = BuildChineseSearchKeywords(seq.Label, category, weapon);
        string searchIndex = $"{seq.Label} {seq.ActivityName} {category} {cnKeywords}".ToLowerInvariant();

        return new SourceAnimationSequenceEntry
        {
            Name = seq.Label,
            ActivityName = seq.ActivityName,
            Category = category,
            FrameCount = maxFrames,
            Fps = fps,
            IsLooping = (seq.Flags & SourceMdlSequenceInfo.FlagLooping) != 0,
            IsDelta = isDelta,
            HasMoveYawBlend = hasMoveYaw,
            HasAimPitchBlend = hasAimPitch,
            RecommendedWeapon = weapon,
            SourceFile = sourceFileName,
            SearchIndex = searchIndex
        };
    }

    private static bool SequenceUsesPoseParam(SourceMdlArchive archive, SourceMdlSequenceInfo seq, params string[] names)
    {
        static bool Matches(SourceMdlArchive a, int idx, string[] targets)
        {
            if ((uint)idx >= (uint)a.PoseParameters.Count) return false;
            string pName = a.PoseParameters[idx].Name;
            foreach (string t in targets)
            {
                if (pName.Equals(t, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        return Matches(archive, seq.ParamIndex0, names) || Matches(archive, seq.ParamIndex1, names);
    }

    public static SourceRecommendedWeapon InferRecommendedWeapon(string sequenceName, string activityName = "")
    {
        string s = $"{sequenceName} {activityName}";

        if (ContainsAny(s, "FirstAidKit", "Medkit", "Heal_Self", "Heal_Friend", "Heal_Incap", "Defib", "Pills", "Adrenaline", "Grenade", "Molotov", "PipeBomb", "GasCan", "O2", "Cola"))
            return SourceRecommendedWeapon.Medkit;

        if (ContainsAny(s, "Axe", "Katana", "Melee", "Bat", "Crowbar", "Guitar", "Machete", "Pan", "Tonfa", "Golf", "Chainsaw", "Shovel", "Pitchfork", "Knife"))
            return SourceRecommendedWeapon.Axe;

        if (ContainsAny(s, "Shotgun", "PumpShotgun", "AutoShotgun", "Spas", "Chrome"))
            return SourceRecommendedWeapon.Shotgun;

        if (ContainsAny(s, "Pistol", "Elites", "Magnum", "Deagle", "Dual"))
            return SourceRecommendedWeapon.Pistol;

        if (ContainsAny(s, "Rifle", "AK47", "M16", "SCAR", "SG552", "SMG", "Uzi", "MP5", "Sniper", "Hunting", "AWP", "Scout", "M60", "GrenadeLauncher", "Minigun"))
            return SourceRecommendedWeapon.Rifle;

        return SourceRecommendedWeapon.None;
    }

    public static string ClassifyCategory(
        string sequenceName,
        string activityName,
        bool isDelta,
        SourceRecommendedWeapon weapon)
    {
        string s = $"{sequenceName} {activityName}";

        if (CuratedSequenceNameSet.Contains(sequenceName))
            return "精选检视";

        if (ContainsAny(s, "Incap", "Hang", "Ledge", "Pounced", "Charged", "Tongued", "Jockey", "Dragged", "Stagger", "Flinch", "Death", "Die", "Collapse", "GetUp", "Pinned", "Struggle"))
            return "倒地/挂边/受控";

        if (isDelta || ContainsAny(s, "Gesture", "AimMatrix", "Aim_", "Fidget", "Look", "Nod", "Wave", "Point", "Taunt", "Vomit", "Cough", "Laugh"))
            return "手势/叠加";

        if (weapon == SourceRecommendedWeapon.Medkit)
            return "医疗/道具";

        if (weapon == SourceRecommendedWeapon.Axe)
            return "近战挥砍";

        if (ContainsAny(s, "Run_", "Walk_", "Crouch", "Jump", "Fall", "Land", "Ladder", "Swim", "Climb", "Vault", "Turn", "Move"))
            return "移动/蹲跳";

        if (weapon == SourceRecommendedWeapon.Shotgun)
            return "霰弹/重武";

        if (weapon == SourceRecommendedWeapon.Pistol)
            return "手枪/副武器";

        if (weapon == SourceRecommendedWeapon.Rifle)
            return "步枪/主武器";

        return "其他序列";
    }

    private static string BuildChineseSearchKeywords(string seqName, string category, SourceRecommendedWeapon weapon)
    {
        var tags = new List<string>(8) { category };
        if (seqName.Contains("Crouch", StringComparison.OrdinalIgnoreCase)) tags.Add("蹲 下蹲 蹲姿");
        if (seqName.Contains("Run", StringComparison.OrdinalIgnoreCase)) tags.Add("跑 奔跑 跑步");
        if (seqName.Contains("Walk", StringComparison.OrdinalIgnoreCase)) tags.Add("走 行走");
        if (seqName.Contains("Jump", StringComparison.OrdinalIgnoreCase)) tags.Add("跳 跳跃");
        if (seqName.Contains("Idle", StringComparison.OrdinalIgnoreCase)) tags.Add("待机 站立");
        if (seqName.Contains("Reload", StringComparison.OrdinalIgnoreCase)) tags.Add("换弹 装填");
        if (seqName.Contains("Shoot", StringComparison.OrdinalIgnoreCase) || seqName.Contains("Fire", StringComparison.OrdinalIgnoreCase)) tags.Add("开火 射击");
        if (seqName.Contains("Heal", StringComparison.OrdinalIgnoreCase)) tags.Add("打包 治疗 医疗 扶队友");
        if (seqName.Contains("Incap", StringComparison.OrdinalIgnoreCase)) tags.Add("倒地 躺姿");
        if (seqName.Contains("Hang", StringComparison.OrdinalIgnoreCase) || seqName.Contains("Ledge", StringComparison.OrdinalIgnoreCase)) tags.Add("挂边 悬崖");
        if (seqName.Contains("Ladder", StringComparison.OrdinalIgnoreCase)) tags.Add("爬梯 梯子");
        if (weapon == SourceRecommendedWeapon.Rifle) tags.Add("步枪 冲锋枪 狙击");
        if (weapon == SourceRecommendedWeapon.Pistol) tags.Add("手枪 双枪 沙鹰");
        if (weapon == SourceRecommendedWeapon.Shotgun) tags.Add("霰弹 喷子");
        if (weapon == SourceRecommendedWeapon.Axe) tags.Add("近战 斧头 武士刀 挥砍");
        if (weapon == SourceRecommendedWeapon.Medkit) tags.Add("医疗包 药丸 道具");
        return string.Join(' ', tags);
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (string n in needles)
        {
            if (haystack.Contains(n, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
