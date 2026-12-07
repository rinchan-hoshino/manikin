using System.Collections.Concurrent;
using System.Numerics;
using Manikin.Core.Compiler;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;

namespace Manikin.Core.SourceEngine;

public enum ViewmodelWeaponKind
{
    DesertEagle = 0,
    Pistols = 1,
    Rifle = 2,
    Medkit = 3,
    Sniper = 4
}

public enum ViewmodelActionKind
{
    Idle = 0,
    Deploy = 1,
    Reload = 2
}

/// <summary>
/// Authentic L4D2 1P viewmodel camera specification (cl_viewmodelfovsurvivor 51,
/// eye at Source origin looking along +X forward, +Z up).
/// </summary>
public readonly record struct ViewmodelCameraSpec(
    float VerticalFovDegrees,
    float NearPlane,
    float FarPlane,
    Vector3 SourceEyePosition,
    Vector3 SourceForward,
    Vector3 SourceUp)
{
    public static ViewmodelCameraSpec DefaultL4d2 => new(
        VerticalFovDegrees: 51f,
        NearPlane: 0.5f,
        FarPlane: 512f,
        SourceEyePosition: Vector3.Zero,
        SourceForward: Vector3.UnitX,
        SourceUp: Vector3.UnitZ);

    /// <summary>
    /// Converts Source Z-Up (+X forward, +Y left, +Z up) camera vectors to a standard
    /// Y-Up viewport camera frame (matching Viewport3DRenderer's Source-to-Viewport convention).
    /// </summary>
    public (Vector3 Eye, Vector3 Target, Vector3 Up) ToSourceCameraBasis() =>
        (SourceEyePosition, SourceEyePosition + SourceForward, SourceUp);
}

public sealed class EvaluatedViewmodelPreview
{
    public ViewmodelWeaponKind WeaponKind { get; init; }
    public ViewmodelActionKind ActionKind { get; init; }
    public float TimeSeconds { get; init; }
    public bool UsedRealL4d2Mdl { get; init; }
    public ViewmodelCameraSpec CameraSpec { get; init; } = ViewmodelCameraSpec.DefaultL4d2;
    public Matrix4x4[] ArmsBoneWorldMatrices { get; init; } = [];
    public Matrix4x4[] ArmsBoneSkinMatrices { get; init; } = [];
    public DualQuaternion[] ArmsBoneSkinDualQuaternions { get; init; } = [];
    public SourceWeaponMesh? WeaponMesh { get; init; }
    public Matrix4x4 WeaponWorldTransform { get; init; } = Matrix4x4.Identity;
}

/// <summary>
/// Evaluates authentic L4D2 1P viewmodel poses (v_arms bone skinning + held 1P weapon mesh +
/// exact cl_viewmodelfovsurvivor camera spec) by reading real models/v_models/v_*.mdl from L4D2
/// pak01_dir.vpk or loose directories, with a clean procedural fallback when L4D2 is absent.
/// </summary>
public static class ViewmodelPreviewEvaluator
{
    private sealed record CachedViewmodelAsset(SourceMdlArchive Archive, SourceWeaponMesh? Mesh);

    private static readonly ConcurrentDictionary<string, CachedViewmodelAsset?> AssetCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly Lazy<string?> AutoDetectedL4d2Root = new(() =>
    {
        try { return SteamLocator.Locate().L4d2RootPath; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException)
        {
            return null;
        }
    });

    public static string GetDisplayName(ViewmodelWeaponKind kind) => kind switch
    {
        ViewmodelWeaponKind.DesertEagle => "马格南 (Deagle)",
        ViewmodelWeaponKind.Pistols => "手枪 (Pistols)",
        ViewmodelWeaponKind.Rifle => "步枪 (M16)",
        ViewmodelWeaponKind.Medkit => "医疗包 (Medkit)",
        ViewmodelWeaponKind.Sniper => "狙击枪 (Military Sniper)",
        _ => "手枪"
    };

    public static string GetViewmodelRelativeMdlPath(ViewmodelWeaponKind kind) => kind switch
    {
        ViewmodelWeaponKind.DesertEagle => "models/v_models/v_desert_eagle.mdl",
        ViewmodelWeaponKind.Pistols => "models/v_models/v_pistola.mdl",
        ViewmodelWeaponKind.Rifle => "models/v_models/v_rifle.mdl",
        ViewmodelWeaponKind.Medkit => "models/v_models/v_medkit.mdl",
        ViewmodelWeaponKind.Sniper => "models/v_models/v_sniper_military.mdl",
        _ => "models/v_models/v_pistola.mdl"
    };

    public static EvaluatedViewmodelPreview Evaluate(
        IReadOnlyList<SmdBone> viewmodelSkeleton,
        ViewmodelWeaponKind weaponKind = ViewmodelWeaponKind.Rifle,
        ViewmodelActionKind actionKind = ViewmodelActionKind.Idle,
        float timeSeconds = 0f,
        string? l4d2Dir = null)
    {
        float t = float.IsFinite(timeSeconds) ? MathF.Max(0f, timeSeconds) : 0f;
        int boneCount = viewmodelSkeleton.Count;
        var worldMats = new Matrix4x4[boneCount];
        var skinMats = new Matrix4x4[boneCount];
        var skinDqs = new DualQuaternion[boneCount];

        var asset = TryLoadViewmodelAsset(weaponKind, l4d2Dir);
        if (asset is not null)
        {
            var anim = ResolveActionAnimation(asset.Archive, actionKind);
            IReadOnlyDictionary<string, SourceBonePose>? vmPose = null;
            if (anim is not null && anim.NumFrames > 0)
            {
                try
                {
                    vmPose = EvaluateInterpolatedAnimation(asset.Archive, anim, t);
                }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException or IndexOutOfRangeException)
                {
                    vmPose = null;
                }
            }

            if (vmPose is not null && vmPose.Count > 0)
            {
                // Evaluate v_arms bones via exact $BoneMerge name-matching onto the v_models/*.mdl skeleton.
                // L4D2 viewmodels have ValveBiped rotated +90 deg X so arms extend along -Y in Source world space.
                // Applying inv(Camera) * Rx(+90 deg) * Rz(+90 deg) aligns -Y forward -> +X forward, +Z up, +Y left
                // so 1P arms & weapon sit cleanly centered in the 51 deg Source camera frustum.
                var vmBoneWorldByName = EvaluateArchiveWorldMatrices(asset.Archive, vmPose);
                Matrix4x4 cameraShift = Matrix4x4.Identity;
                Matrix4x4 rx90Rz90 = Matrix4x4.CreateRotationX(MathF.PI * 0.5f) * Matrix4x4.CreateRotationZ(MathF.PI * 0.5f);
                if (vmBoneWorldByName.TryGetValue("ValveBiped.Camera", out var camWorld) &&
                    Matrix4x4.Invert(camWorld, out var invCam))
                {
                    cameraShift = SelectBestCameraBasis(invCam, rx90Rz90, vmBoneWorldByName);
                }
                else if (vmBoneWorldByName.TryGetValue("ValveBiped.attach_camera", out var attachCamWorld) &&
                         Matrix4x4.Invert(attachCamWorld, out var invAttachCam))
                {
                    Matrix4x4 attachBasis = invAttachCam * Matrix4x4.CreateRotationY(-MathF.PI * 0.5f) * rx90Rz90;
                    cameraShift = SelectBestCameraBasis(invAttachCam, rx90Rz90, vmBoneWorldByName, attachBasis);
                }

                Matrix4x4 realRightHandWorld = Matrix4x4.CreateTranslation(18f, -4f, -6f);
                for (int i = 0; i < boneCount; i++)
                {
                    var b = viewmodelSkeleton[i];
                    if (vmBoneWorldByName.TryGetValue(b.Name, out var matchedWorld))
                    {
                        worldMats[i] = matchedWorld * cameraShift;
                    }
                    else
                    {
                        worldMats[i] = b.ParentId >= 0 && b.ParentId < i
                            ? b.LocalMatrix * worldMats[b.ParentId]
                            : b.LocalMatrix * cameraShift;
                    }

                    if (b.Name.Equals("ValveBiped.Bip01_R_Hand", StringComparison.OrdinalIgnoreCase))
                        realRightHandWorld = worldMats[i];

                    Matrix4x4.Invert(b.WorldMatrix, out var invBind);
                    skinMats[i] = invBind * worldMats[i];
                    skinDqs[i] = DualQuaternion.FromRigidMatrix(skinMats[i]);
                }

                // Weapon root transform: prioritize ValveBiped.weapon_bone / weapon / gun / root before
                // falling back to ParentId < 0 (which is ValveBiped.ValveBiped, not the weapon bone).
                Matrix4x4 weaponWorld = cameraShift;
                var rootBone =
                    asset.Archive.Bones.FirstOrDefault(b => b.Name.Equals("ValveBiped.weapon_bone", StringComparison.OrdinalIgnoreCase)) ??
                    asset.Archive.Bones.FirstOrDefault(b => b.Name.Contains("weapon_bone", StringComparison.OrdinalIgnoreCase)) ??
                    asset.Archive.Bones.FirstOrDefault(b => b.Name.Contains("weapon", StringComparison.OrdinalIgnoreCase)) ??
                    asset.Archive.Bones.FirstOrDefault(b => b.Name.Contains("gun", StringComparison.OrdinalIgnoreCase)) ??
                    asset.Archive.Bones.FirstOrDefault(b => b.Name.Contains("root", StringComparison.OrdinalIgnoreCase)) ??
                    asset.Archive.Bones.FirstOrDefault(b => b.ParentId < 0);
                if (rootBone is not null && vmBoneWorldByName.TryGetValue(rootBone.Name, out var rw))
                {
                    Matrix4x4 bindRoot = ComputeArchiveBindWorld(asset.Archive, rootBone.Id);
                    if (Matrix4x4.Invert(bindRoot, out var invBindRoot))
                        weaponWorld = invBindRoot * rw * cameraShift;
                }

                SourceWeaponMesh? resolvedWeaponMesh = asset.Mesh;
                if (resolvedWeaponMesh is null || resolvedWeaponMesh.TriangleVertices.Count == 0)
                {
                    var fallbackKind = weaponKind switch
                    {
                        ViewmodelWeaponKind.Rifle => PreviewPoseKind.Rifle,
                        ViewmodelWeaponKind.Medkit => PreviewPoseKind.Medkit,
                        _ => PreviewPoseKind.Pistol
                    };
                    resolvedWeaponMesh = BuiltinPoseLibrary.GetWeaponMesh(fallbackKind, externalL4d2ModelsRoot: null);
                    weaponWorld = realRightHandWorld;
                }

                return new EvaluatedViewmodelPreview
                {
                    WeaponKind = weaponKind,
                    ActionKind = actionKind,
                    TimeSeconds = t,
                    UsedRealL4d2Mdl = true,
                    CameraSpec = ViewmodelCameraSpec.DefaultL4d2,
                    ArmsBoneWorldMatrices = worldMats,
                    ArmsBoneSkinMatrices = skinMats,
                    ArmsBoneSkinDualQuaternions = skinDqs,
                    WeaponMesh = resolvedWeaponMesh,
                    WeaponWorldTransform = weaponWorld
                };
            }
        }

        // Procedural 1P fallback when L4D2 is not installed:
        // Place v_arms cleanly in front of the (0,0,0) +X camera with subtle breathing/deploy/reload motion.
        float breath = MathF.Sin(t * MathF.Tau * 0.45f);
        float actionOffsetZ = actionKind switch
        {
            ViewmodelActionKind.Deploy => -3.0f * MathF.Exp(-t * 4.0f),
            ViewmodelActionKind.Reload => -1.5f * MathF.Sin(MathF.Min(1f, (t % 2.0f) / 2.0f) * MathF.PI),
            _ => 0.18f * breath
        };
        float actionPitch = actionKind switch
        {
            ViewmodelActionKind.Reload => 0.14f * MathF.Sin(MathF.Min(1f, (t % 2.0f) / 2.0f) * MathF.PI),
            _ => 0.015f * breath
        };

        Matrix4x4 rootDelta =
            Matrix4x4.CreateRotationY(actionPitch) *
            Matrix4x4.CreateTranslation(0.25f * breath, 0f, actionOffsetZ);

        Matrix4x4 rightHandWorld = Matrix4x4.CreateTranslation(18f, -4f, -6f);
        for (int i = 0; i < boneCount; i++)
        {
            var b = viewmodelSkeleton[i];
            worldMats[i] = b.WorldMatrix * rootDelta;
            if (b.Name.Equals("ValveBiped.Bip01_R_Hand", StringComparison.OrdinalIgnoreCase))
                rightHandWorld = worldMats[i];

            Matrix4x4.Invert(b.WorldMatrix, out var invBind);
            skinMats[i] = invBind * worldMats[i];
            skinDqs[i] = DualQuaternion.FromRigidMatrix(skinMats[i]);
        }

        var fallbackPoseKind = weaponKind switch
        {
            ViewmodelWeaponKind.Rifle => PreviewPoseKind.Rifle,
            ViewmodelWeaponKind.Medkit => PreviewPoseKind.Medkit,
            _ => PreviewPoseKind.Pistol
        };

        return new EvaluatedViewmodelPreview
        {
            WeaponKind = weaponKind,
            ActionKind = actionKind,
            TimeSeconds = t,
            UsedRealL4d2Mdl = false,
            CameraSpec = ViewmodelCameraSpec.DefaultL4d2,
            ArmsBoneWorldMatrices = worldMats,
            ArmsBoneSkinMatrices = skinMats,
            ArmsBoneSkinDualQuaternions = skinDqs,
            WeaponMesh = BuiltinPoseLibrary.GetWeaponMesh(fallbackPoseKind, externalL4d2ModelsRoot: null),
            WeaponWorldTransform = rightHandWorld
        };
    }

    private static Matrix4x4 SelectBestCameraBasis(
        Matrix4x4 invCam,
        Matrix4x4 rx90Rz90,
        IReadOnlyDictionary<string, Matrix4x4> vmBoneWorldByName,
        Matrix4x4? extraCandidate = null)
    {
        Matrix4x4 legacyBasis = invCam * rx90Rz90;
        if (!vmBoneWorldByName.TryGetValue("ValveBiped.Bip01_R_Hand", out var rawRHand) ||
            !vmBoneWorldByName.TryGetValue("ValveBiped.Bip01_L_Hand", out var rawLHand))
        {
            return extraCandidate ?? legacyBasis;
        }

        // Compare native Source camera basis (invCam: +X forward, +Y left, +Z up, used by v_rifle/v_sniper_military)
        // against XSI/Maya-rotated camera basis (invCam * Rx(+90) * Rz(+90), used by v_medkit/v_pistola).
        Matrix4x4[] candidates = extraCandidate is { } ex
            ? [ex, invCam, legacyBasis]
            : [invCam, legacyBasis];

        Matrix4x4 best = candidates[0];
        float bestScore = float.NegativeInfinity;
        foreach (var cand in candidates)
        {
            Vector3 rPos = (rawRHand * cand).Translation;
            Vector3 lPos = (rawLHand * cand).Translation;
            Vector3 mid = (rPos + lPos) * 0.5f;
            float score = mid.X * 2.0f + (lPos.Y - rPos.Y) * 1.5f - mid.Z * 1.0f;
            if (mid.X > 4f && mid.Z < 2f && rPos.Y <= lPos.Y + 1.5f)
                score += 100f;
            if (score > bestScore)
            {
                bestScore = score;
                best = cand;
            }
        }
        return best;
    }

    private static CachedViewmodelAsset? TryLoadViewmodelAsset(ViewmodelWeaponKind kind, string? l4d2Dir)
    {
        static string? NormalizeL4d2Root(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return null;
            string cur = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (Path.GetFileName(cur).Equals("models", StringComparison.OrdinalIgnoreCase))
                cur = Path.GetDirectoryName(cur) ?? cur;
            if (Path.GetFileName(cur).Equals("left4dead2", StringComparison.OrdinalIgnoreCase))
                cur = Path.GetDirectoryName(cur) ?? cur;
            return cur;
        }

        string? root = NormalizeL4d2Root(l4d2Dir) ?? AutoDetectedL4d2Root.Value;
        if (string.IsNullOrWhiteSpace(root))
            return null;

        string relMdl = GetViewmodelRelativeMdlPath(kind);
        string cacheKey = $"{root}|{relMdl}";
        return AssetCache.GetOrAdd(cacheKey, _ =>
        {
            string activeRoot = root;
            if (!SourceVpkReader.TryReadAsset(activeRoot, relMdl, out byte[] mdlBytes))
            {
                string? fallbackRoot = AutoDetectedL4d2Root.Value;
                if (string.IsNullOrWhiteSpace(fallbackRoot) ||
                    fallbackRoot.Equals(activeRoot, StringComparison.OrdinalIgnoreCase) ||
                    !SourceVpkReader.TryReadAsset(fallbackRoot, relMdl, out mdlBytes))
                {
                    return null;
                }
                activeRoot = fallbackRoot;
            }

            string stemRel = relMdl[..^4];
            SourceVpkReader.TryReadAsset(activeRoot, stemRel + ".ani", out byte[] aniBytes);
            try
            {
                var archive = SourceMdlArchive.Parse(mdlBytes, aniBytes.Length > 0 ? aniBytes : null);
                SourceWeaponMesh? mesh = null;
                if (SourceVpkReader.TryReadAsset(activeRoot, stemRel + ".vvd", out byte[] vvdBytes) &&
                    (SourceVpkReader.TryReadAsset(activeRoot, stemRel + ".dx90.vtx", out byte[] vtxBytes) ||
                     SourceVpkReader.TryReadAsset(activeRoot, stemRel + ".dx80.vtx", out vtxBytes)))
                {
                    mesh = SourceWeaponMeshLoader.Parse(
                        Path.GetFileNameWithoutExtension(relMdl),
                        mdlBytes,
                        vvdBytes,
                        vtxBytes,
                        keepModelSpace: true);
                }

                return new CachedViewmodelAsset(archive, mesh);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException or IndexOutOfRangeException)
            {
                return null;
            }
        });
    }

    private static SourceMdlAnimInfo? ResolveActionAnimation(SourceMdlArchive archive, ViewmodelActionKind action)
    {
        string[] keywords = action switch
        {
            ViewmodelActionKind.Deploy => ["deploy", "draw", "raise"],
            ViewmodelActionKind.Reload => ["reload", "reload_empty", "idle"],
            _ => ["idle", "idle_raw", "idle_01"]
        };

        foreach (string kw in keywords)
        {
            var seq = archive.Sequences.FirstOrDefault(s =>
                          s.Label.Equals(kw, StringComparison.OrdinalIgnoreCase))
                      ?? archive.Sequences.FirstOrDefault(s =>
                          s.Label.Contains(kw, StringComparison.OrdinalIgnoreCase) &&
                          !s.Label.Contains("layer", StringComparison.OrdinalIgnoreCase) &&
                          !s.IsDelta);
            if (seq is not null && seq.AnimIndices.Length > 0)
            {
                int idx = seq.AnimIndices[0];
                if (idx >= 0 && idx < archive.Animations.Count)
                    return archive.Animations[idx];
            }
        }

        return archive.Animations.FirstOrDefault(a => a.NumFrames > 0);
    }

    private static IReadOnlyDictionary<string, SourceBonePose> EvaluateInterpolatedAnimation(
        SourceMdlArchive archive,
        SourceMdlAnimInfo anim,
        float timeSeconds)
    {
        if (anim.NumFrames <= 1)
            return archive.EvaluateAnimationPose(anim, 0);

        float fps = anim.Fps > 1f ? anim.Fps : 30f;
        int span = Math.Max(1, anim.NumFrames - 1);
        float rawFrame = (timeSeconds * fps) % span;
        int f0 = (int)MathF.Floor(rawFrame);
        int f1 = (f0 + 1) % anim.NumFrames;
        float alpha = rawFrame - f0;

        var p0 = archive.EvaluateAnimationPose(anim, f0);
        if (alpha <= 1e-4f || f0 == f1)
            return p0;

        var p1 = archive.EvaluateAnimationPose(anim, f1);
        var blended = new Dictionary<string, SourceBonePose>(p0.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, a) in p0)
        {
            if (p1.TryGetValue(name, out var b))
            {
                Quaternion qb = Quaternion.Dot(a.LocalRotation, b.LocalRotation) < 0f ? -b.LocalRotation : b.LocalRotation;
                blended[name] = new SourceBonePose(
                    Vector3.Lerp(a.LocalPosition, b.LocalPosition, alpha),
                    Quaternion.Normalize(Quaternion.Slerp(a.LocalRotation, qb, alpha)));
            }
            else
            {
                blended[name] = a;
            }
        }
        return blended;
    }

    private static Dictionary<string, Matrix4x4> EvaluateArchiveWorldMatrices(
        SourceMdlArchive archive,
        IReadOnlyDictionary<string, SourceBonePose> pose)
    {
        int n = archive.Bones.Count;
        var world = new Matrix4x4[n];
        var byName = new Dictionary<string, Matrix4x4>(n, StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < n; i++)
        {
            var b = archive.Bones[i];
            Matrix4x4 local;
            if (pose.TryGetValue(b.Name, out var bp))
            {
                local = Matrix4x4.CreateFromQuaternion(bp.LocalRotation);
                local.M41 = bp.LocalPosition.X;
                local.M42 = bp.LocalPosition.Y;
                local.M43 = bp.LocalPosition.Z;
                local.M44 = 1f;
            }
            else
            {
                local = Matrix4x4.CreateFromQuaternion(b.LocalQuaternion);
                local.M41 = b.LocalPosition.X;
                local.M42 = b.LocalPosition.Y;
                local.M43 = b.LocalPosition.Z;
                local.M44 = 1f;
            }

            world[i] = b.ParentId >= 0 && b.ParentId < i ? local * world[b.ParentId] : local;
            byName[b.Name] = world[i];
        }

        return byName;
    }

    private static Matrix4x4 ComputeArchiveBindWorld(SourceMdlArchive archive, int boneId)
    {
        var chain = new Stack<SourceMdlBone>();
        int cur = boneId;
        int guard = 0;
        while (cur >= 0 && cur < archive.Bones.Count && guard++ < 128)
        {
            var b = archive.Bones[cur];
            chain.Push(b);
            cur = b.ParentId;
        }

        Matrix4x4 m = Matrix4x4.Identity;
        while (chain.Count > 0)
        {
            var b = chain.Pop();
            var local = Matrix4x4.CreateFromQuaternion(b.LocalQuaternion);
            local.M41 = b.LocalPosition.X;
            local.M42 = b.LocalPosition.Y;
            local.M43 = b.LocalPosition.Z;
            local.M44 = 1f;
            m = local * m;
        }
        return m;
    }
}
