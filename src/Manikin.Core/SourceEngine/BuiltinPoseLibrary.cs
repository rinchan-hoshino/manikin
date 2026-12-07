using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Manikin.Core.Compiler;

namespace Manikin.Core.SourceEngine;

public enum PreviewPoseKind
{
    BindPose = 0,
    Pistol = 1,
    Rifle = 2,
    Shotgun = 3,
    Melee = 4,
    Medkit = 5,
    CrouchRifle = 6,
    Run = 7,
    WalkPistol = 8
}

/// <summary>
/// Provides built-in official Valve L4D2 standing, crouching, and running weapon poses (embedded compact keyframes)
/// and weapon meshes (loading real official w_*.mdl when available, or accurate procedural
/// fallback weapon meshes in ValveBiped.weapon_bone local space).
/// </summary>
public static class BuiltinPoseLibrary
{
    private static readonly Lazy<Dictionary<string, Dictionary<string, SourceBonePose>>> EmbeddedPoses =
        new(LoadEmbeddedPoses);

    public static string GetDisplayName(PreviewPoseKind kind) => kind switch
    {
        PreviewPoseKind.BindPose => "基准站姿",
        PreviewPoseKind.Pistol => "持手枪",
        PreviewPoseKind.Rifle => "持步枪",
        PreviewPoseKind.Shotgun => "持霰弹",
        PreviewPoseKind.Melee => "持近战",
        PreviewPoseKind.Medkit => "背医疗包",
        PreviewPoseKind.CrouchRifle => "下蹲持枪",
        PreviewPoseKind.Run => "奔跑",
        PreviewPoseKind.WalkPistol => "持手枪行走",
        _ => "基准站姿"
    };

    public static IReadOnlyDictionary<string, SourceBonePose>? GetPose(
        PreviewPoseKind kind,
        string? externalL4d2ModelsRoot = null)
    {
        if (kind == PreviewPoseKind.BindPose)
            return null;

        string key = kind switch
        {
            PreviewPoseKind.Pistol => "pistol",
            PreviewPoseKind.Rifle => "rifle",
            PreviewPoseKind.Shotgun => "shotgun",
            PreviewPoseKind.Melee => "melee",
            PreviewPoseKind.Medkit => "medkit",
            PreviewPoseKind.CrouchRifle => "crouch_rifle",
            PreviewPoseKind.Run => "run_rifle",
            PreviewPoseKind.WalkPistol => "pistol",
            _ => "pistol"
        };

        // Optional live override from official L4D2 anim_teenangst.mdl if user supplies an assets dir
        if (!string.IsNullOrWhiteSpace(externalL4d2ModelsRoot))
        {
            string animPath = Path.Combine(externalL4d2ModelsRoot, "survivors", "anim_teenangst.mdl");
            if (File.Exists(animPath))
            {
                try
                {
                    var archive = SourceMdlArchive.Load(animPath);
                    if (kind == PreviewPoseKind.Run)
                    {
                        var runSeq = archive.FindSequence("Run_Rifle");
                        var runNAnim = runSeq?.AnimIndices
                            .Where(i => i >= 0 && i < archive.Animations.Count)
                            .Select(i => archive.Animations[i])
                            .FirstOrDefault(a => a.Name.Equals("a_Run_RifleN", StringComparison.OrdinalIgnoreCase));
                        if (runNAnim is not null)
                            return archive.EvaluateAnimationPose(runNAnim, frame: Math.Min(31, Math.Max(0, runNAnim.NumFrames - 1)));
                    }

                    string seq = kind switch
                    {
                        PreviewPoseKind.Pistol => "Idle_Standing_Pistol",
                        PreviewPoseKind.Rifle => "Idle_Standing_Rifle",
                        PreviewPoseKind.Shotgun => "Idle_Standing_PumpShotgun",
                        PreviewPoseKind.Melee => "Idle_Standing_axe",
                        PreviewPoseKind.Medkit => "Idle_Standing_FirstAidKit",
                        PreviewPoseKind.CrouchRifle => "Idle_Crouching_Rifle",
                        PreviewPoseKind.Run => "Run_Rifle",
                        _ => "Idle_Standing_Pistol"
                    };
                    return archive.EvaluateSequencePose(seq, frame: 0);
                }
                catch
                {
                    // Fall back to embedded official keyframes
                }
            }
        }

        return EmbeddedPoses.Value.TryGetValue(key, out var pose) ? pose : null;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SourceMdlArchive?> AnimArchiveCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Evaluates a continuous multi-frame L4D2 sequence pose at <paramref name="timeSeconds"/>.
    /// When L4D2 assets (loose or pak01_dir.vpk) are available, samples and smoothly interpolates
    /// frames from the survivor's official anim_*.mdl sequence loop. Otherwise synthesizes smooth
    /// procedural breathing / walk-bob / run-stride cycles around the embedded official keyframes.
    /// </summary>
    public static IReadOnlyDictionary<string, SourceBonePose>? EvaluateClipPoseAtTime(
        Manikin.Core.Models.SurvivorKind survivor,
        PreviewPoseKind poseKind,
        float timeSeconds,
        string? l4d2Dir = null)
    {
        if (poseKind == PreviewPoseKind.BindPose)
            return null;

        float t = float.IsFinite(timeSeconds) ? MathF.Max(0f, timeSeconds) : 0f;

        // 1. Try authentic multi-frame L4D2 anim_<animSet>.mdl sequence from loose files or pak01_dir.vpk
        var archive = TryLoadSurvivorAnimArchive(survivor, l4d2Dir);
        if (archive is not null)
        {
            var anim = ResolveClipAnimation(archive, poseKind);
            if (anim is not null && anim.NumFrames > 0)
            {
                try
                {
                    IReadOnlyDictionary<string, SourceBonePose> sampledPose;
                    if (anim.NumFrames == 1)
                    {
                        sampledPose = archive.EvaluateAnimationPose(anim, frame: 0);
                    }
                    else
                    {
                        float fps = anim.Fps > 1f ? anim.Fps : 30f;
                        int span = Math.Max(1, anim.NumFrames - 1);
                        float rawFrame = (t * fps) % span;
                        int f0 = (int)MathF.Floor(rawFrame);
                        int f1 = (f0 + 1) % anim.NumFrames;
                        float alpha = rawFrame - f0;

                        var pose0 = archive.EvaluateAnimationPose(anim, f0);
                        if (alpha <= 1e-4f || f0 == f1)
                        {
                            sampledPose = pose0;
                        }
                        else
                        {
                            var pose1 = archive.EvaluateAnimationPose(anim, f1);
                            sampledPose = InterpolatePoseDictionaries(pose0, pose1, alpha);
                        }
                    }

                    if (poseKind == PreviewPoseKind.WalkPistol)
                    {
                        IReadOnlyDictionary<string, SourceBonePose>? pistolUpper = null;
                        var idlePistolAnim = ResolveClipAnimation(archive, PreviewPoseKind.Pistol);
                        if (idlePistolAnim is not null && idlePistolAnim.NumFrames > 0)
                            pistolUpper = archive.EvaluateAnimationPose(idlePistolAnim, frame: 0);
                        pistolUpper ??= GetPose(PreviewPoseKind.Pistol, externalL4d2ModelsRoot: null);
                        if (pistolUpper is not null)
                            sampledPose = OverlayUpperBodyPose(sampledPose, pistolUpper);
                    }

                    return sampledPose;
                }
                catch
                {
                    // Fall through to procedural cycle around embedded keyframes
                }
            }
        }

        // 2. Fallback: smooth procedural breathing / walk-bob / run-stride / heal cycle around embedded keyframes
        var basePose = GetPose(poseKind, externalL4d2ModelsRoot: null);
        if (basePose is null || basePose.Count == 0)
            return null;

        return SynthesizeProceduralClipFrame(basePose, poseKind, t);
    }

    private static SourceMdlArchive? TryLoadSurvivorAnimArchive(
        Manikin.Core.Models.SurvivorKind survivor,
        string? l4d2Dir)
    {
        string? root = !string.IsNullOrWhiteSpace(l4d2Dir) ? l4d2Dir : AutoDetectedL4d2Root.Value;
        if (string.IsNullOrWhiteSpace(root))
            return null;

        var info = Manikin.Core.Templates.SurvivorTemplateCatalog.Get(survivor);
        string cacheKey = $"{root}|{info.AnimSet}";
        return AnimArchiveCache.GetOrAdd(cacheKey, _ =>
        {
            string relMdl = $"models/survivors/anim_{info.AnimSet}.mdl";
            string relAni = $"models/survivors/anim_{info.AnimSet}.ani";
            if (!SourceVpkReader.TryReadAsset(root, relMdl, out byte[] mdlBytes))
                return null;
            SourceVpkReader.TryReadAsset(root, relAni, out byte[] aniBytes);
            try
            {
                return SourceMdlArchive.Parse(mdlBytes, aniBytes.Length > 0 ? aniBytes : null);
            }
            catch
            {
                return null;
            }
        });
    }

    private static SourceMdlAnimInfo? ResolveClipAnimation(SourceMdlArchive archive, PreviewPoseKind kind)
    {
        string[] candidateSeqs = kind switch
        {
            PreviewPoseKind.Pistol => ["Idle_Standing_Pistol"],
            PreviewPoseKind.WalkPistol => ["Walk_Pistol", "Idle_Standing_Pistol"],
            PreviewPoseKind.Rifle => ["Idle_Standing_Rifle"],
            PreviewPoseKind.Shotgun => ["Idle_Standing_PumpShotgun", "Idle_Standing_Shotgun"],
            PreviewPoseKind.Melee => ["Idle_Standing_axe", "Idle_Standing_katana", "Idle_Standing_Frying_Pan"],
            PreviewPoseKind.Medkit => ["Heal_Self_Standing_06", "Idle_Standing_FirstAidKit"],
            PreviewPoseKind.CrouchRifle => ["Idle_Crouching_Rifle"],
            PreviewPoseKind.Run => ["Run_Rifle"],
            _ => ["Idle_Standing_Pistol"]
        };

        string? preferredAnimName = kind switch
        {
            PreviewPoseKind.Run => "a_Run_RifleN",
            PreviewPoseKind.WalkPistol => "a_Walk_PistolN",
            _ => null
        };

        foreach (string seqName in candidateSeqs)
        {
            var seq = archive.FindSequence(seqName);
            if (seq is null || seq.AnimIndices.Length == 0) continue;

            if (preferredAnimName is not null)
            {
                var preferred = seq.AnimIndices
                    .Where(i => i >= 0 && i < archive.Animations.Count)
                    .Select(i => archive.Animations[i])
                    .FirstOrDefault(a => a.Name.Equals(preferredAnimName, StringComparison.OrdinalIgnoreCase));
                if (preferred is not null)
                    return preferred;
            }

            // L4D2 3x3 directional locomotion blendspace layout is [NW, N, NE, W, C, E, SW, S, SE].
            // Pick pure forward North (index 1) instead of diagonal NW (index 0) for WalkPistol / Run.
            if ((kind is PreviewPoseKind.WalkPistol or PreviewPoseKind.Run) && seq.AnimIndices.Length >= 9)
            {
                int northIdx = seq.AnimIndices[1];
                if (northIdx >= 0 && northIdx < archive.Animations.Count)
                    return archive.Animations[northIdx];
            }

            int idx = seq.AnimIndices[0];
            if (idx >= 0 && idx < archive.Animations.Count)
                return archive.Animations[idx];
        }

        return null;
    }

    private static Dictionary<string, SourceBonePose> OverlayUpperBodyPose(
        IReadOnlyDictionary<string, SourceBonePose> lowerPose,
        IReadOnlyDictionary<string, SourceBonePose> upperPose)
    {
        var merged = new Dictionary<string, SourceBonePose>(lowerPose, StringComparer.OrdinalIgnoreCase);
        foreach (var (boneName, up) in upperPose)
        {
            if (IsUpperBodyWeaponHoldBone(boneName))
            {
                merged[boneName] = up;
            }
        }
        return merged;
    }

    private static bool IsUpperBodyWeaponHoldBone(string boneName)
    {
        return boneName.Contains("Spine2", StringComparison.OrdinalIgnoreCase)
            || boneName.Contains("Spine4", StringComparison.OrdinalIgnoreCase)
            || boneName.Contains("Neck", StringComparison.OrdinalIgnoreCase)
            || boneName.Contains("Head", StringComparison.OrdinalIgnoreCase)
            || boneName.Contains("Clavicle", StringComparison.OrdinalIgnoreCase)
            || boneName.Contains("UpperArm", StringComparison.OrdinalIgnoreCase)
            || boneName.Contains("Forearm", StringComparison.OrdinalIgnoreCase)
            || boneName.Contains("_Hand", StringComparison.OrdinalIgnoreCase)
            || boneName.Contains("_Finger", StringComparison.OrdinalIgnoreCase)
            || boneName.Contains("weapon_bone", StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, SourceBonePose> InterpolatePoseDictionaries(
        IReadOnlyDictionary<string, SourceBonePose> a,
        IReadOnlyDictionary<string, SourceBonePose> b,
        float alpha)
    {
        var result = new Dictionary<string, SourceBonePose>(a.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (boneName, pa) in a)
        {
            if (b.TryGetValue(boneName, out var pb))
            {
                Quaternion qb = Quaternion.Dot(pa.LocalRotation, pb.LocalRotation) < 0f
                    ? -pb.LocalRotation
                    : pb.LocalRotation;
                result[boneName] = new SourceBonePose(
                    Vector3.Lerp(pa.LocalPosition, pb.LocalPosition, alpha),
                    Quaternion.Normalize(Quaternion.Slerp(pa.LocalRotation, qb, alpha)));
            }
            else
            {
                result[boneName] = pa;
            }
        }
        return result;
    }

    private static Dictionary<string, SourceBonePose> SynthesizeProceduralClipFrame(
        IReadOnlyDictionary<string, SourceBonePose> basePose,
        PreviewPoseKind kind,
        float timeSeconds)
    {
        var result = new Dictionary<string, SourceBonePose>(basePose.Count, StringComparer.OrdinalIgnoreCase);
        bool isLocomotion = kind is PreviewPoseKind.WalkPistol or PreviewPoseKind.Run;
        float cycleHz = kind == PreviewPoseKind.Run ? 1.55f : (kind == PreviewPoseKind.WalkPistol ? 1.05f : 0.35f);
        float phase = timeSeconds * MathF.Tau * cycleHz;
        float sinP = MathF.Sin(phase);
        float cosP = MathF.Cos(phase);
        float doubleBob = MathF.Abs(sinP);

        foreach (var (boneName, bp) in basePose)
        {
            Vector3 pos = bp.LocalPosition;
            Quaternion rot = bp.LocalRotation;

            if (isLocomotion)
            {
                float strideDeg = kind == PreviewPoseKind.Run ? 24f : 15f;
                float kneeDeg = kind == PreviewPoseKind.Run ? 28f : 16f;
                float bobInches = kind == PreviewPoseKind.Run ? 1.25f : 0.65f;

                if (boneName.Equals("ValveBiped.Bip01_Pelvis", StringComparison.OrdinalIgnoreCase))
                {
                    pos += new Vector3(0f, 0f, (doubleBob - 0.5f) * bobInches);
                    rot = Quaternion.Normalize(rot * Quaternion.CreateFromAxisAngle(Vector3.UnitX, sinP * 0.045f));
                }
                else if (boneName.Equals("ValveBiped.Bip01_L_Thigh", StringComparison.OrdinalIgnoreCase))
                {
                    rot = Quaternion.Normalize(rot * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, sinP * strideDeg * (MathF.PI / 180f)));
                }
                else if (boneName.Equals("ValveBiped.Bip01_R_Thigh", StringComparison.OrdinalIgnoreCase))
                {
                    rot = Quaternion.Normalize(rot * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -sinP * strideDeg * (MathF.PI / 180f)));
                }
                else if (boneName.Equals("ValveBiped.Bip01_L_Calf", StringComparison.OrdinalIgnoreCase))
                {
                    float bend = MathF.Max(0f, -cosP) * kneeDeg * (MathF.PI / 180f);
                    rot = Quaternion.Normalize(rot * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, bend));
                }
                else if (boneName.Equals("ValveBiped.Bip01_R_Calf", StringComparison.OrdinalIgnoreCase))
                {
                    float bend = MathF.Max(0f, cosP) * kneeDeg * (MathF.PI / 180f);
                    rot = Quaternion.Normalize(rot * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, bend));
                }
                else if (boneName.Equals("ValveBiped.Bip01_Spine2", StringComparison.OrdinalIgnoreCase))
                {
                    rot = Quaternion.Normalize(rot * Quaternion.CreateFromAxisAngle(Vector3.UnitX, -sinP * 0.06f));
                }
            }
            else if (kind == PreviewPoseKind.Medkit)
            {
                // Subtle self-heal wrapping motion
                if (boneName.Equals("ValveBiped.Bip01_Spine2", StringComparison.OrdinalIgnoreCase))
                    rot = Quaternion.Normalize(rot * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (0.04f + 0.03f * sinP)));
                else if (boneName.Equals("ValveBiped.Bip01_R_Forearm", StringComparison.OrdinalIgnoreCase))
                    rot = Quaternion.Normalize(rot * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.10f * sinP));
                else if (boneName.Equals("ValveBiped.Bip01_L_Forearm", StringComparison.OrdinalIgnoreCase))
                    rot = Quaternion.Normalize(rot * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.08f * cosP));
            }
            else
            {
                // Idle breathing cycle
                if (boneName.Equals("ValveBiped.Bip01_Spine2", StringComparison.OrdinalIgnoreCase))
                    rot = Quaternion.Normalize(rot * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.022f * sinP));
                else if (boneName.Equals("ValveBiped.Bip01_Spine4", StringComparison.OrdinalIgnoreCase))
                    rot = Quaternion.Normalize(rot * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.018f * sinP));
                else if (boneName.Equals("ValveBiped.Bip01_Head1", StringComparison.OrdinalIgnoreCase))
                    rot = Quaternion.Normalize(rot * Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.020f * cosP));
            }

            result[boneName] = new SourceBonePose(pos, rot);
        }

        return result;
    }

    public static SourceWeaponMesh? GetWeaponMesh(
        PreviewPoseKind kind,
        string? externalL4d2ModelsRoot = null)
    {
        if (kind == PreviewPoseKind.BindPose)
            return null;

        string relPath = kind switch
        {
            PreviewPoseKind.Pistol or PreviewPoseKind.WalkPistol => Path.Combine("w_models", "weapons", "w_pistol_a.mdl"),
            PreviewPoseKind.Rifle or PreviewPoseKind.CrouchRifle or PreviewPoseKind.Run => Path.Combine("w_models", "weapons", "w_rifle_m16a2.mdl"),
            PreviewPoseKind.Shotgun => Path.Combine("w_models", "weapons", "w_shotgun.mdl"),
            PreviewPoseKind.Melee => Path.Combine("weapons", "melee", "w_katana.mdl"),
            PreviewPoseKind.Medkit => Path.Combine("w_models", "weapons", "w_eq_medkit.mdl"),
            _ => string.Empty
        };

        if (!string.IsNullOrWhiteSpace(relPath))
        {
            foreach (string root in EnumerateCandidateModelRoots(externalL4d2ModelsRoot))
            {
                string fullPath = Path.Combine(root, relPath);
                if (File.Exists(fullPath))
                {
                    try
                    {
                        return SourceWeaponMeshLoader.Load(fullPath);
                    }
                    catch
                    {
                        // Fall through to procedural fallback
                    }
                }
            }
        }

        return BuildProceduralWeaponMesh(kind);
    }

    private static readonly Lazy<string?> AutoDetectedL4d2Root = new(() =>
    {
        try
        {
            return SteamLocator.Locate().L4d2RootPath;
        }
        catch
        {
            return null;
        }
    });

    private static IEnumerable<string> EnumerateCandidateModelRoots(string? explicitRoot)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> ExpandRoot(string root)
        {
            yield return root;
            yield return Path.Combine(root, "models");
            yield return Path.Combine(root, "left4dead2", "models");
            yield return Path.Combine(root, "left4dead2_dlc1", "models");
            yield return Path.Combine(root, "left4dead2_dlc2", "models");
            yield return Path.Combine(root, "left4dead2_dlc3", "models");
        }

        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            foreach (string c in ExpandRoot(explicitRoot))
            {
                if (seen.Add(c) && Directory.Exists(c))
                    yield return c;
            }
        }

        string? steamL4d2Root = AutoDetectedL4d2Root.Value;
        if (!string.IsNullOrWhiteSpace(steamL4d2Root))
        {
            foreach (string c in ExpandRoot(steamL4d2Root))
            {
                if (seen.Add(c) && Directory.Exists(c))
                    yield return c;
            }
        }

        string? devRoot = Environment.GetEnvironmentVariable("MANIKIN_DEV_L4D2_ASSETS_DIR");
        if (!string.IsNullOrWhiteSpace(devRoot))
        {
            foreach (string c in ExpandRoot(devRoot))
            {
                if (seen.Add(c) && Directory.Exists(c))
                    yield return c;
            }

            string nestedModels = Path.Combine(devRoot, "l4d2-assets", "models");
            if (seen.Add(nestedModels) && Directory.Exists(nestedModels))
                yield return nestedModels;

            string pakModels = Path.Combine(devRoot, "l4d2_pak01_extract", "models");
            if (seen.Add(pakModels) && Directory.Exists(pakModels))
                yield return pakModels;
        }
    }

    private static Dictionary<string, Dictionary<string, SourceBonePose>> LoadEmbeddedPoses()
    {
        var result = new Dictionary<string, Dictionary<string, SourceBonePose>>(StringComparer.OrdinalIgnoreCase);
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("Templates.BuiltinPoses.l4d2_preview_poses.json");
        if (stream is null) return result;

        var raw = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, float[]>>>(stream);
        if (raw is null) return result;

        foreach (var (poseKey, bones) in raw)
        {
            var map = new Dictionary<string, SourceBonePose>(bones.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (boneName, arr) in bones)
            {
                if (arr.Length < 7) continue;
                var pos = new Vector3(arr[0], arr[1], arr[2]);
                var rot = Quaternion.Normalize(new Quaternion(arr[3], arr[4], arr[5], arr[6]));
                map[boneName] = new SourceBonePose(pos, rot);
            }
            result[poseKey] = map;
        }

        return result;
    }

    /// <summary>
    /// Procedural fallback weapon geometry matching exact L4D2 w_*.mdl dimensions and axes
    /// in ValveBiped.weapon_bone local space:
    ///   Firearms: +Z = barrel forward, +Y = up (slide/sights), +X = width, (0,0,0) = right-palm grip origin.
    ///   Melee (Katana/FireAxe): +Y = blade/shaft length, +Z = edge depth, (0,0,0) = grip origin.
    ///   Medkit: +X = case width across both hands, +Y = height, +Z = thickness.
    /// </summary>
    public static SourceWeaponMesh BuildProceduralWeaponMesh(PreviewPoseKind kind) =>
        BuildProceduralWeaponMesh(kind.ToString(), kind);

    /// <summary>
    /// Procedural fallback weapon geometry for all 9 L4D2 weapon silhouettes (Pistol, Magnum, M16, AK47,
    /// PumpShotgun, SMG Uzi, Sniper, Katana, FireAxe, Medkit) in exact ValveBiped.weapon_bone local space.
    /// </summary>
    public static SourceWeaponMesh BuildProceduralWeaponMesh(string? weaponHint, PreviewPoseKind fallbackKind)
    {
        string hint = (weaponHint ?? string.Empty).ToLowerInvariant();
        string resolvedKey = hint switch
        {
            _ when hint.Contains("desert_eagle") || hint.Contains("magnum") => "magnum",
            _ when hint.Contains("pistol") => "pistol",
            _ when hint.Contains("ak47") => "ak47",
            _ when hint.Contains("smg") || hint.Contains("uzi") => "smg",
            _ when hint.Contains("sniper") || hint.Contains("mini14") => "sniper",
            _ when hint.Contains("shotgun") || hint.Contains("autoshot") => "shotgun",
            _ when hint.Contains("fireaxe") || hint.Contains("axe") => "fireaxe",
            _ when hint.Contains("katana") => "katana",
            _ when hint.Contains("medkit") => "medkit",
            _ when hint.Contains("rifle") || hint.Contains("m16") => "rifle",
            _ => fallbackKind switch
            {
                PreviewPoseKind.Pistol => "pistol",
                PreviewPoseKind.Rifle or PreviewPoseKind.CrouchRifle or PreviewPoseKind.Run => "rifle",
                PreviewPoseKind.Shotgun => "shotgun",
                PreviewPoseKind.Melee => "katana",
                PreviewPoseKind.Medkit => "medkit",
                _ => "rifle"
            }
        };

        var mesh = new SourceWeaponMesh
        {
            Name = $"procedural_{resolvedKey}",
            AttachmentBoneName = resolvedKey == "fireaxe" ? "ValveBiped.L_weapon_bone" : "ValveBiped.weapon_bone"
        };
        Vector3 minB = new(float.PositiveInfinity);
        Vector3 maxB = new(float.NegativeInfinity);

        void AddBox(Vector3 bMin, Vector3 bMax)
        {
            Vector3 p000 = new(bMin.X, bMin.Y, bMin.Z);
            Vector3 p100 = new(bMax.X, bMin.Y, bMin.Z);
            Vector3 p110 = new(bMax.X, bMax.Y, bMin.Z);
            Vector3 p010 = new(bMin.X, bMax.Y, bMin.Z);
            Vector3 p001 = new(bMin.X, bMin.Y, bMax.Z);
            Vector3 p101 = new(bMax.X, bMin.Y, bMax.Z);
            Vector3 p111 = new(bMax.X, bMax.Y, bMax.Z);
            Vector3 p011 = new(bMin.X, bMax.Y, bMax.Z);

            void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n)
            {
                mesh.TriangleVertices.Add(new SourceWeaponVertex(a, n, Vector2.Zero));
                mesh.TriangleVertices.Add(new SourceWeaponVertex(b, n, Vector2.UnitX));
                mesh.TriangleVertices.Add(new SourceWeaponVertex(c, n, Vector2.One));
                mesh.TriangleVertices.Add(new SourceWeaponVertex(a, n, Vector2.Zero));
                mesh.TriangleVertices.Add(new SourceWeaponVertex(c, n, Vector2.One));
                mesh.TriangleVertices.Add(new SourceWeaponVertex(d, n, Vector2.UnitY));
            }

            Quad(p001, p101, p111, p011, Vector3.UnitZ);
            Quad(p010, p110, p100, p000, -Vector3.UnitZ);
            Quad(p000, p100, p101, p001, -Vector3.UnitY);
            Quad(p110, p010, p011, p111, Vector3.UnitY);
            Quad(p100, p110, p111, p101, Vector3.UnitX);
            Quad(p010, p000, p001, p011, -Vector3.UnitX);

            minB = Vector3.Min(minB, bMin);
            maxB = Vector3.Max(maxB, bMax);
        }

        switch (resolvedKey)
        {
            case "pistol":
                // Exact w_pistol_a local space: +Z barrel forward, +Y up, grip centered at (0,0,0)
                AddBox(new(-0.58f, -3.70f, -1.15f), new(0.58f, 0.75f, 1.20f));   // Grip
                AddBox(new(-0.24f, -1.05f, 1.20f), new(0.24f, 0.55f, 2.85f));    // Trigger guard
                AddBox(new(-0.68f, 0.65f, -1.30f), new(0.68f, 2.45f, 7.65f));    // Slide & frame
                AddBox(new(-0.34f, 1.15f, 7.65f), new(0.34f, 1.95f, 7.90f));     // Muzzle tip
                AddBox(new(-0.14f, 2.45f, 6.95f), new(0.14f, 2.75f, 7.50f));     // Front sight
                break;

            case "magnum":
                // Exact w_desert_eagle local space: heavier & longer +Z slide
                AddBox(new(-0.62f, -3.35f, -1.35f), new(0.62f, 0.85f, 1.25f));   // Grip
                AddBox(new(-0.26f, -1.00f, 1.25f), new(0.26f, 0.60f, 3.10f));    // Trigger guard
                AddBox(new(-0.70f, 0.75f, -2.05f), new(0.70f, 2.80f, 9.75f));    // Heavy slide
                AddBox(new(-0.16f, 2.80f, 8.95f), new(0.16f, 3.10f, 9.60f));     // Front sight
                break;

            case "rifle":
                // Exact w_rifle_m16a2 local space: +Z barrel forward [-11..+28.5], +Y up, grip at (0,0,0)
                AddBox(new(-0.62f, -3.20f, -1.15f), new(0.62f, 0.80f, 1.35f));   // Pistol grip
                AddBox(new(-0.82f, -2.35f, -10.95f), new(0.82f, 2.25f, -1.15f)); // Buttstock
                AddBox(new(-1.02f, 0.05f, -1.15f), new(1.02f, 3.35f, 8.20f));    // Receiver
                AddBox(new(-0.50f, 3.35f, -0.35f), new(0.50f, 5.55f, 6.80f));    // Carry handle
                AddBox(new(-0.52f, -4.55f, 4.30f), new(0.52f, 0.20f, 7.10f));    // Magazine
                AddBox(new(-0.96f, 0.65f, 8.20f), new(0.96f, 2.85f, 18.60f));    // Handguard (L_Hand at Z~9.3)
                AddBox(new(-0.40f, 1.25f, 18.60f), new(0.40f, 2.10f, 28.55f));   // Barrel & flash hider
                AddBox(new(-0.22f, 2.10f, 19.10f), new(0.22f, 4.55f, 20.80f));   // Front sight triangle
                break;

            case "ak47":
                // Exact w_rifle_ak47 local space: +Z barrel forward [-12.2..+26.5], curved mag
                AddBox(new(-0.62f, -3.20f, -1.10f), new(0.62f, 0.75f, 1.30f));   // Grip
                AddBox(new(-0.80f, -2.85f, -12.20f), new(0.80f, 1.90f, -1.10f)); // Wooden stock
                AddBox(new(-1.00f, 0.00f, -1.10f), new(1.00f, 3.20f, 8.40f));    // Receiver
                AddBox(new(-0.52f, -6.30f, 4.60f), new(0.52f, 0.10f, 7.60f));    // Banana magazine
                AddBox(new(-0.90f, 0.55f, 8.40f), new(0.90f, 2.75f, 17.50f));    // Handguard
                AddBox(new(-0.38f, 1.15f, 17.50f), new(0.38f, 2.00f, 26.55f));   // Barrel
                AddBox(new(-0.22f, 2.00f, 24.40f), new(0.22f, 3.85f, 25.60f));   // Front sight
                break;

            case "smg":
                // Exact w_smg_uzi local space: compact +Z [-6..+12.6]
                AddBox(new(-0.65f, -3.50f, -1.20f), new(0.65f, 0.85f, 1.45f));   // Grip
                AddBox(new(-0.48f, -6.30f, -0.80f), new(0.48f, -3.50f, 1.10f));  // Extended mag
                AddBox(new(-1.05f, 0.65f, -6.00f), new(1.05f, 3.70f, 8.40f));    // Compact receiver
                AddBox(new(-0.36f, 1.55f, 8.40f), new(0.36f, 2.35f, 12.65f));    // Short barrel
                break;

            case "sniper":
                // Exact w_sniper_mini14 local space: +Z [-10.3..+27.5] + top scope
                AddBox(new(-0.62f, -2.65f, -1.10f), new(0.62f, 0.75f, 1.30f));   // Grip
                AddBox(new(-0.82f, -2.35f, -10.35f), new(0.82f, 2.10f, -1.10f)); // Stock
                AddBox(new(-0.98f, 0.05f, -1.10f), new(0.98f, 3.10f, 16.80f));   // Receiver & forend
                AddBox(new(-0.55f, 3.55f, 0.20f), new(0.55f, 5.45f, 11.40f));    // Optical scope
                AddBox(new(-0.36f, 1.25f, 16.80f), new(0.36f, 2.05f, 27.55f));   // Long barrel
                break;

            case "shotgun":
                // Exact w_shotgun local space: +Z barrel forward [-13..+28], pump at Z~13.7
                AddBox(new(-0.82f, -3.15f, -13.00f), new(0.82f, 1.95f, -0.45f)); // Stock & wrist grip
                AddBox(new(-0.92f, -0.35f, -0.45f), new(0.92f, 3.15f, 8.60f));   // Receiver
                AddBox(new(-0.98f, -0.25f, 9.80f), new(0.98f, 2.05f, 18.20f));   // Pump forend
                AddBox(new(-0.46f, 1.45f, 8.60f), new(0.46f, 2.75f, 28.05f));    // Top barrel
                AddBox(new(-0.42f, 0.30f, 8.60f), new(0.42f, 1.35f, 23.50f));    // Underbarrel mag tube
                break;

            case "katana":
                // Exact w_katana local space: +Y blade length [-9..+29.6]
                AddBox(new(-0.52f, -9.00f, -0.72f), new(0.52f, 1.20f, 0.72f));   // Hilt
                AddBox(new(-1.30f, 1.20f, -1.65f), new(1.30f, 1.95f, 1.65f));    // Tsuba guard
                AddBox(new(-0.18f, 1.95f, -0.78f), new(0.18f, 29.60f, 0.78f));   // Blade
                break;

            case "fireaxe":
                // Exact w_fireaxe local space (L_weapon_bone): +Y shaft [-8.7..+31.5], +Z axe head
                AddBox(new(-0.58f, -8.65f, -0.95f), new(0.58f, 31.50f, 0.95f));  // Wooden handle
                AddBox(new(-0.62f, 24.40f, -6.50f), new(0.62f, 31.70f, 8.40f));  // Steel axe head & pick
                break;

            case "medkit":
                // Exact w_eq_medkit local space: +X width [+0.5..+12.0] across both hands
                AddBox(new(0.55f, -3.65f, -2.75f), new(11.95f, 4.40f, 2.70f));   // Main first-aid case
                AddBox(new(4.10f, 4.40f, -0.75f), new(8.40f, 5.20f, 0.75f));     // Top carry handle
                break;
        }

        mesh.BoundsMin = float.IsInfinity(minB.X) ? Vector3.Zero : minB;
        mesh.BoundsMax = float.IsInfinity(maxB.X) ? Vector3.Zero : maxB;
        return mesh;
    }
}
