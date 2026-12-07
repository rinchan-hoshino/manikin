using System.Numerics;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Templates;

namespace Manikin.Core.Pipeline;

public sealed class RetargetedVertex
{
    public Vector3 Position;
    public Vector3 Normal;
    public Vector2 Uv;
    public int Bone0;
    public int Bone1;
    public int Bone2;
    public float Weight0;
    public float Weight1;
    public float Weight2;
    public int LinkCount;
}

public sealed class RetargetedSubMesh
{
    public int MaterialIndex { get; set; }
    public int StartVertex { get; set; }
    public int VertexCount { get; set; }
}

public sealed class RetargetedFlexChannel
{
    public string Name { get; set; } = string.Empty;
    public string SourceBlendShapeName { get; set; } = string.Empty;
    public int[] VertexIndices { get; set; } = [];
    public Vector3[] PositionDeltas { get; set; } = [];
    public Vector3[] NormalDeltas { get; set; } = [];
}

public sealed class RetargetedMeshPart
{
    public string Name { get; set; } = string.Empty;
    public PartExportMode ExportMode { get; set; } = PartExportMode.AlwaysVisible;
    public string? BodygroupGroup { get; set; }
    public int BodygroupOptionIndex { get; set; } = 1;
    public int BodyPartIndex { get; set; } = -1;
    public string BodyPartName { get; set; } = string.Empty;
    public int SubModelIndex { get; set; }
    public string SubModelName { get; set; } = string.Empty;
    public bool DefaultActive { get; set; } = true;
    public List<RetargetedVertex> Vertices { get; } = [];
    public List<RetargetedSubMesh> SubMeshes { get; } = [];
    public List<RetargetedFlexChannel> FlexChannels { get; } = [];
}

public sealed record RetargetedBoneConstraintSource(int BoneId, float Weight);

public sealed class RetargetedBoneConstraint
{
    public BoneConstraintType Type { get; init; } = BoneConstraintType.Rotation;
    public int TargetBoneId { get; init; } = -1;
    public float GlobalWeight { get; init; } = 1.0f;
    public bool AffectsPositionX { get; init; }
    public bool AffectsPositionY { get; init; }
    public bool AffectsPositionZ { get; init; }
    public bool AffectsRotationX { get; init; }
    public bool AffectsRotationY { get; init; }
    public bool AffectsRotationZ { get; init; }
    public List<RetargetedBoneConstraintSource> Sources { get; } = [];
}

public sealed class RetargetedModel
{
    public SurvivorTemplateInfo Survivor { get; init; } = null!;
    public List<SmdBone> ReferenceSkeleton { get; } = [];
    public List<SmdBone> ProportionSkeleton { get; } = [];
    public List<RetargetedMeshPart> MeshParts { get; } = [];
    public List<AvatarMaterial> Materials { get; } = [];
    public List<RetargetedBoneConstraint> BoneConstraints { get; } = [];
    public Dictionary<string, bool> BodygroupIncludeBlankOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Optional procedural bone definitions (QuatInterp, AxisInterp, JiggleBone) loaded from compiled MDL.</summary>
    public List<SourceEngine.SourceMdlBone> ProceduralBones { get; } = [];
    /// <summary>Optional exact $proportiontrick predelta map decoded from companion manikin_prop_*.mdl.</summary>
    public Dictionary<string, SourceEngine.SourceBonePose> CompiledProportionDeltas { get; } = new(StringComparer.OrdinalIgnoreCase);

    // First-person viewmodel arms
    public List<SmdBone> ViewmodelSkeleton { get; } = [];
    public RetargetedMeshPart? ViewmodelArmsMesh { get; set; }

    public int OriginalBoneCount { get; set; }
    public int CollapsedBoneCount { get; set; }
    public float AutoArmFoldAppliedDeg { get; set; }
    public float AutoGroundOffsetInches { get; set; }
    public float AutoHeightScaleApplied { get; set; } = 1.0f;
    public List<string> Warnings { get; } = [];

    public RetargetedModel(RetargetedMeshPart? viewmodelArmsMesh)
    {
        ViewmodelArmsMesh = viewmodelArmsMesh;
    }
}

public sealed class CompiledRetargetContext
{
    public SurvivorTemplateInfo Survivor { get; init; } = null!;
    public bool Flip180 { get; init; }
    public float AutoUniformScale { get; init; } = 1.0f;
    public float HeightScale { get; init; } = 1.0f;
    public float AutoArmFoldAppliedDeg { get; init; }
    public float AutoGroundOffsetInches { get; init; }
    public Vector3 PreDqsRootShift { get; init; }
    public float PostGroundDelta { get; init; }
    public DualQuaternion[] BoneRetargetDqs { get; init; } = [];
    internal AvatarRetargetPipeline.LateralSleeveCoherenceContext? LateralSleeveCoherence { get; init; }
    public List<SmdBone> ReferenceSkeleton { get; } = [];
    public List<SmdBone> ProportionSkeleton { get; } = [];
    public int[] SrcToFinalBone { get; init; } = [];
    public bool[] ZeroScaleBones { get; init; } = [];
    public int CollapsedBoneCount { get; init; }
    public int OriginalBoneCount { get; init; }
    public List<SmdBone> ViewmodelSkeleton { get; } = [];
    public List<RetargetedBoneConstraint> BoneConstraints { get; } = [];
    public List<string> Warnings { get; } = [];
    public int CoreBoneCount { get; init; }
    public bool SkirtThighBlend { get; init; }
    public bool HasUpperChest { get; init; }
    public bool HasRealLeftForearmConstraint { get; init; }
    public bool HasRealRightForearmConstraint { get; init; }
    public int PelvisId { get; init; }
    public int SpineId { get; init; } = -1;
    public int Spine1Id { get; init; } = -1;
    public int Spine2Id { get; init; } = -1;
    public int Spine4Id { get; init; } = -1;
    public float PelvisZ { get; init; }
    public float SpineZ { get; init; }
    public float Spine2Z { get; init; }
    public float Spine4Z { get; init; }
    public int LeftThighId { get; init; } = -1;
    public int RightThighId { get; init; } = -1;
    public int LeftCalfId { get; init; } = -1;
    public int RightCalfId { get; init; } = -1;
    public int LeftForearmId { get; init; } = -1;
    public int RightForearmId { get; init; } = -1;
    public int LeftUlnaId { get; init; } = -1;
    public int RightUlnaId { get; init; } = -1;
    public int LeftHandId { get; init; } = -1;
    public int RightHandId { get; init; } = -1;
    public float LeftUlnaTwistRatio { get; init; } = 0.55f;
    public float RightUlnaTwistRatio { get; init; } = 0.55f;
    public float LegColliderClearanceInches { get; init; } = 3.4f;
    public HashSet<int> PelvisSkirtOrJiggleBoneIds { get; init; } = [];
    public Dictionary<int, (int ParentCoreId, int SourceCoreId, float SourceRatio)>? RotationConstraintFinalBoneSplits { get; init; }
    public Dictionary<int, (int ParentCoreId, int SourceCoreId, float SourceRatio)>? RotationConstraintCollapsedSrcSplits { get; init; }
    internal FaceNormalProxyContext FaceNormalProxy { get; init; }
}

internal readonly struct FaceNormalProxyContext
{
    public bool Enabled { get; init; }
    public int HeadFinalId { get; init; }
    public Vector3 HeadSphereCenter { get; init; }
    public float HeadRadius { get; init; }
    public bool HasEyeBones { get; init; }
    public Vector3 LeftEyePos { get; init; }
    public Vector3 RightEyePos { get; init; }
    public float EyeDiscRadius { get; init; }
    public bool AnyScenePartHasFaceSignals { get; init; }
    public HashSet<int> EyeSrcBones { get; init; }
    public HashSet<int> FacialDetailSrcBones { get; init; }
    public HashSet<int> SpringOrPhysSrcBones { get; init; }
}

public sealed class AvatarRetargetPipeline
{
    // First-person v_arms converge strictly to the 36 universal ValveBiped arm/finger bones.
    public static readonly IReadOnlyDictionary<HumanoidBone, string> HumanoidToValveBiped = new Dictionary<HumanoidBone, string>
    {
        [HumanoidBone.Hips] = "ValveBiped.Bip01_Pelvis",
        [HumanoidBone.Spine] = "ValveBiped.Bip01_Spine",
        [HumanoidBone.Chest] = "ValveBiped.Bip01_Spine2",
        [HumanoidBone.UpperChest] = "ValveBiped.Bip01_Spine4",
        [HumanoidBone.Neck] = "ValveBiped.Bip01_Neck1",
        [HumanoidBone.Head] = "ValveBiped.Bip01_Head1",

        [HumanoidBone.LeftUpperLeg] = "ValveBiped.Bip01_L_Thigh",
        [HumanoidBone.LeftLowerLeg] = "ValveBiped.Bip01_L_Calf",
        [HumanoidBone.LeftFoot] = "ValveBiped.Bip01_L_Foot",
        [HumanoidBone.LeftToes] = "ValveBiped.Bip01_L_Toe0",
        [HumanoidBone.RightUpperLeg] = "ValveBiped.Bip01_R_Thigh",
        [HumanoidBone.RightLowerLeg] = "ValveBiped.Bip01_R_Calf",
        [HumanoidBone.RightFoot] = "ValveBiped.Bip01_R_Foot",
        [HumanoidBone.RightToes] = "ValveBiped.Bip01_R_Toe0",

        [HumanoidBone.LeftShoulder] = "ValveBiped.Bip01_L_Clavicle",
        [HumanoidBone.LeftUpperArm] = "ValveBiped.Bip01_L_UpperArm",
        [HumanoidBone.LeftLowerArm] = "ValveBiped.Bip01_L_Forearm",
        [HumanoidBone.LeftHand] = "ValveBiped.Bip01_L_Hand",
        [HumanoidBone.RightShoulder] = "ValveBiped.Bip01_R_Clavicle",
        [HumanoidBone.RightUpperArm] = "ValveBiped.Bip01_R_UpperArm",
        [HumanoidBone.RightLowerArm] = "ValveBiped.Bip01_R_Forearm",
        [HumanoidBone.RightHand] = "ValveBiped.Bip01_R_Hand",

        [HumanoidBone.LeftThumbProximal] = "ValveBiped.Bip01_L_Finger0",
        [HumanoidBone.LeftThumbIntermediate] = "ValveBiped.Bip01_L_Finger01",
        [HumanoidBone.LeftThumbDistal] = "ValveBiped.Bip01_L_Finger02",
        [HumanoidBone.LeftIndexProximal] = "ValveBiped.Bip01_L_Finger1",
        [HumanoidBone.LeftIndexIntermediate] = "ValveBiped.Bip01_L_Finger11",
        [HumanoidBone.LeftIndexDistal] = "ValveBiped.Bip01_L_Finger12",
        [HumanoidBone.LeftMiddleProximal] = "ValveBiped.Bip01_L_Finger2",
        [HumanoidBone.LeftMiddleIntermediate] = "ValveBiped.Bip01_L_Finger21",
        [HumanoidBone.LeftMiddleDistal] = "ValveBiped.Bip01_L_Finger22",
        [HumanoidBone.LeftRingProximal] = "ValveBiped.Bip01_L_Finger3",
        [HumanoidBone.LeftRingIntermediate] = "ValveBiped.Bip01_L_Finger31",
        [HumanoidBone.LeftRingDistal] = "ValveBiped.Bip01_L_Finger32",
        [HumanoidBone.LeftLittleProximal] = "ValveBiped.Bip01_L_Finger4",
        [HumanoidBone.LeftLittleIntermediate] = "ValveBiped.Bip01_L_Finger41",
        [HumanoidBone.LeftLittleDistal] = "ValveBiped.Bip01_L_Finger42",

        [HumanoidBone.RightThumbProximal] = "ValveBiped.Bip01_R_Finger0",
        [HumanoidBone.RightThumbIntermediate] = "ValveBiped.Bip01_R_Finger01",
        [HumanoidBone.RightThumbDistal] = "ValveBiped.Bip01_R_Finger02",
        [HumanoidBone.RightIndexProximal] = "ValveBiped.Bip01_R_Finger1",
        [HumanoidBone.RightIndexIntermediate] = "ValveBiped.Bip01_R_Finger11",
        [HumanoidBone.RightIndexDistal] = "ValveBiped.Bip01_R_Finger12",
        [HumanoidBone.RightMiddleProximal] = "ValveBiped.Bip01_R_Finger2",
        [HumanoidBone.RightMiddleIntermediate] = "ValveBiped.Bip01_R_Finger21",
        [HumanoidBone.RightMiddleDistal] = "ValveBiped.Bip01_R_Finger22",
        [HumanoidBone.RightRingProximal] = "ValveBiped.Bip01_R_Finger3",
        [HumanoidBone.RightRingIntermediate] = "ValveBiped.Bip01_R_Finger31",
        [HumanoidBone.RightRingDistal] = "ValveBiped.Bip01_R_Finger32",
        [HumanoidBone.RightLittleProximal] = "ValveBiped.Bip01_R_Finger4",
        [HumanoidBone.RightLittleIntermediate] = "ValveBiped.Bip01_R_Finger41",
        [HumanoidBone.RightLittleDistal] = "ValveBiped.Bip01_R_Finger42"
    };

    private static readonly string[] RequiredCoreValveBones =
    [
        "ValveBiped.Bip01_Pelvis",
        "ValveBiped.Bip01_L_Thigh", "ValveBiped.Bip01_L_Calf", "ValveBiped.Bip01_L_Foot", "ValveBiped.Bip01_L_Toe0",
        "ValveBiped.Bip01_R_Thigh", "ValveBiped.Bip01_R_Calf", "ValveBiped.Bip01_R_Foot", "ValveBiped.Bip01_R_Toe0",
        "ValveBiped.Bip01_Spine", "ValveBiped.Bip01_Spine1", "ValveBiped.Bip01_Spine2", "ValveBiped.Bip01_Spine4",
        "ValveBiped.Bip01_Neck1", "ValveBiped.Bip01_Head1",
        "ValveBiped.Bip01_L_Clavicle", "ValveBiped.Bip01_L_UpperArm", "ValveBiped.Bip01_L_Forearm", "ValveBiped.Bip01_L_Ulna", "ValveBiped.Bip01_L_Hand",
        "ValveBiped.Bip01_L_Finger0", "ValveBiped.Bip01_L_Finger01", "ValveBiped.Bip01_L_Finger02",
        "ValveBiped.Bip01_L_Finger1", "ValveBiped.Bip01_L_Finger11", "ValveBiped.Bip01_L_Finger12",
        "ValveBiped.Bip01_L_Finger2", "ValveBiped.Bip01_L_Finger21", "ValveBiped.Bip01_L_Finger22",
        "ValveBiped.Bip01_L_Finger3", "ValveBiped.Bip01_L_Finger31", "ValveBiped.Bip01_L_Finger32",
        "ValveBiped.Bip01_L_Finger4", "ValveBiped.Bip01_L_Finger41", "ValveBiped.Bip01_L_Finger42",
        "ValveBiped.Bip01_R_Clavicle", "ValveBiped.Bip01_R_UpperArm", "ValveBiped.Bip01_R_Forearm", "ValveBiped.Bip01_R_Ulna", "ValveBiped.Bip01_R_Hand",
        "ValveBiped.Bip01_R_Finger0", "ValveBiped.Bip01_R_Finger01", "ValveBiped.Bip01_R_Finger02",
        "ValveBiped.Bip01_R_Finger1", "ValveBiped.Bip01_R_Finger11", "ValveBiped.Bip01_R_Finger12",
        "ValveBiped.Bip01_R_Finger2", "ValveBiped.Bip01_R_Finger21", "ValveBiped.Bip01_R_Finger22",
        "ValveBiped.Bip01_R_Finger3", "ValveBiped.Bip01_R_Finger31", "ValveBiped.Bip01_R_Finger32",
        "ValveBiped.Bip01_R_Finger4", "ValveBiped.Bip01_R_Finger41", "ValveBiped.Bip01_R_Finger42",
        "ValveBiped.weapon_bone", "ValveBiped.weapon_bone_Clip", "ValveBiped.L_weapon_bone"
    ];

    public RetargetedModel Process(AvatarScene scene, ConvertOptions options)
    {
        HumanoidBoneAutoMapper.FillMissingHumanoidRoles(scene);

        foreach (var part in scene.MeshParts)
            part.BakeInitialBlendShapes();

        var survivor = SurvivorTemplateCatalog.Get(options.TargetSurvivor);
        var fullRefSkeleton = SurvivorTemplateCatalog.LoadReferenceSkeleton(options.TargetSurvivor);

        // Keep clean core reference skeleton subset (always <= 65 bones, leaving plenty of room for jiggle bones)
        var refSkeleton = BuildCleanCoreReferenceSkeleton(fullRefSkeleton);
        var refByName = refSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        // 1. Detect if input avatar faces -Z (like VRM 1.0 or some Blender exports) instead of +Z
        bool flip180 = ShouldFlipForward180(scene);

        // Build foot/calf source bone sets so grounding anchors on Foot/Toe0 (preventing long tails/capes/dresses from lifting feet off the floor)
        var (footSrcBones, calfSrcBones) = CollectGroundingLimbBoneSets(scene);

        // 2. Compute uniform 1:1:1 height scale (optionally auto-matching target survivor head height)
        float userHeightScale = Math.Clamp(options.HeightScale, 0.25f, 3.0f);
        float autoUniformScale = 1.0f;
        if (options.MatchReferenceHeight)
        {
            var heightCandidateParts = new List<AvatarMeshPart>(scene.MeshParts.Count);
            foreach (var part in scene.MeshParts)
            {
                var mode = options.PartModes.TryGetValue(part.Name, out var m)
                    ? m
                    : (part.DefaultActive ? PartExportMode.AlwaysVisible : PartExportMode.Hidden);
                if (mode == PartExportMode.Hidden) continue;
                heightCandidateParts.Add(part);
            }

            bool hasAnyMaterialedHeightPart = heightCandidateParts.Any(HasAssignedMaterial);
            var defaultHeightParts = heightCandidateParts.Where(p => p.DefaultActive).ToList();
            var targetHeightParts = defaultHeightParts.Count > 0 ? defaultHeightParts : heightCandidateParts;
            var (rawMinZ, rawMaxZ) = ComputeGroundingMinMaxZFromSource(
                targetHeightParts, hasAnyMaterialedHeightPart, 1.0f, flip180, footSrcBones, calfSrcBones);
            if (float.IsInfinity(rawMinZ) && targetHeightParts != heightCandidateParts)
            {
                (rawMinZ, rawMaxZ) = ComputeGroundingMinMaxZFromSource(
                    heightCandidateParts, hasAnyMaterialedHeightPart, 1.0f, flip180, footSrcBones, calfSrcBones);
            }

            if (float.IsInfinity(rawMinZ) && scene.Bones.Count > 0)
            {
                foreach (var b in scene.Bones)
                {
                    float bz = SourceMath.MetersYUpToSourceInches(b.WorldMatrix.Translation, 1.0f, flip180).Z;
                    if (bz < rawMinZ) rawMinZ = bz;
                    if (bz > rawMaxZ) rawMaxZ = bz;
                }
            }

            if (!float.IsInfinity(rawMinZ))
            {
                var headBone = scene.Bones.FirstOrDefault(b => b.HumanoidRole == HumanoidBone.Head);
                float srcHeadHeight = headBone is not null
                    ? SourceMath.MetersYUpToSourceInches(headBone.WorldMatrix.Translation, 1.0f, flip180).Z - rawMinZ
                    : rawMaxZ - rawMinZ;
                if (srcHeadHeight <= 1e-3f)
                    srcHeadHeight = rawMaxZ - rawMinZ;

                float refHeadZ = options.UniformMedianSurvivorHeight
                    ? SurvivorTemplateCatalog.GetMedianReferenceHeadHeightZ()
                    : (refByName.TryGetValue("ValveBiped.Bip01_Head1", out var refHead) && refHead.WorldPosition.Z > 1.0f
                        ? refHead.WorldPosition.Z
                        : 66.0f);

                if (srcHeadHeight > 1e-3f)
                {
                    autoUniformScale = Math.Clamp(refHeadZ / srcHeadHeight, 0.4f, 2.5f);
                }
            }
        }

        float heightScale = autoUniformScale * userHeightScale;
        var srcBoneWorldPos = new Vector3[scene.Bones.Count];
        for (int i = 0; i < scene.Bones.Count; i++)
        {
            srcBoneWorldPos[i] = SourceMath.MetersYUpToSourceInches(scene.Bones[i].WorldMatrix.Translation, heightScale, flip180);
        }

        // 3. Resolve visible mesh parts, cull deeply hidden inner-body skin in bind-pose meters
        //    BEFORE A-pose retargeting (so both 3rd-person and v_arms benefit), then transform to Source Z-Up Inches
        var resolvedParts = new List<(AvatarMeshPart Source, PartExportMode Mode, string? BodygroupGroup, int BodygroupOptionIndex)>();
        var activeSourceParts = new List<AvatarMeshPart>(scene.MeshParts.Count);
        var alwaysVisibleOccluders = new HashSet<AvatarMeshPart>();
        var partWarnings = new List<string>();
        var matchedPartNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        float minZ = float.PositiveInfinity;
        int bodygroupCount = 0;
        var seenBodygroupGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in scene.MeshParts)
        {
            var mode = options.PartModes.TryGetValue(part.Name, out var m)
                ? m
                : (part.DefaultActive ? PartExportMode.AlwaysVisible : PartExportMode.Hidden);
            if (options.PartModes.ContainsKey(part.Name))
                matchedPartNames.Add(part.Name);

            if (mode == PartExportMode.Hidden) continue;

            string? bgGroup = null;
            int bgOptionIndex = 1;
            if (mode == PartExportMode.BodygroupToggle)
            {
                if (options.PartBodygroupGroups.TryGetValue(part.Name, out var rawGroup) &&
                    !string.IsNullOrWhiteSpace(rawGroup))
                {
                    bgGroup = rawGroup.Trim();
                }

                if (options.PartBodygroupOptions.TryGetValue(part.Name, out int rawOpt))
                {
                    bgOptionIndex = Math.Clamp(rawOpt, 1, 8);
                }

                bool consumesNewSlot = bgGroup is null || !seenBodygroupGroups.Contains(bgGroup);
                if (consumesNewSlot && bodygroupCount >= ConvertOptions.MaxL4nBodygroups)
                {
                    partWarnings.Add(
                        $"Part '{part.Name}' exceeded Source Engine 32-bit bodygroup limit ({ConvertOptions.MaxL4nBodygroups} L4N toggles) and was merged into AlwaysVisible.");
                    mode = PartExportMode.AlwaysVisible;
                    bgGroup = null;
                    bgOptionIndex = 1;
                }
                else if (consumesNewSlot)
                {
                    bodygroupCount++;
                    if (bgGroup is not null)
                        seenBodygroupGroups.Add(bgGroup);
                }
            }

            resolvedParts.Add((part, mode, bgGroup, bgOptionIndex));
            activeSourceParts.Add(part);
            if (mode == PartExportMode.AlwaysVisible)
                alwaysVisibleOccluders.Add(part);
        }

        var isZeroScaleBone = DetectZeroScaleBoneSubtrees(scene.Bones);
        var sanitizedResolvedParts = new List<(AvatarMeshPart Source, PartExportMode Mode, string? BodygroupGroup, int BodygroupOptionIndex)>(resolvedParts.Count);
        foreach (var (origPart, mode, bgGroup, bgOptionIndex) in resolvedParts)
        {
            var sanitized = SanitizeZeroScaleBoneGeometry(origPart, isZeroScaleBone);
            sanitizedResolvedParts.Add((sanitized, mode, bgGroup, bgOptionIndex));
        }

        var resolvedPartModes = sanitizedResolvedParts.Select(rp => (rp.Source, rp.Mode)).ToList();
        var culledByOrigPart = CullOccludedBodySkinParts(scene, resolvedPartModes);
        var firstPersonRecommendedSet = BuildFirstPersonRecommendedPartNames(scene);

        var activeParts = new List<(AvatarMeshPart Source, AvatarMeshPart OriginalSource, PartExportMode Mode, string? BodygroupGroup, int BodygroupOptionIndex, Vector3[] Pos, Vector3[] Nrm)>(sanitizedResolvedParts.Count);
        foreach (var (origPart, mode, bgGroup, bgOptionIndex) in sanitizedResolvedParts)
        {
            var effectivePart = culledByOrigPart.TryGetValue(origPart, out var culledPart) ? culledPart : origPart;
            if (effectivePart.Vertices.Count < 3) continue;

            var posArr = new Vector3[effectivePart.Vertices.Count];
            var nrmArr = new Vector3[effectivePart.Vertices.Count];
            for (int i = 0; i < effectivePart.Vertices.Count; i++)
            {
                var p = SourceMath.MetersYUpToSourceInches(effectivePart.Vertices[i].Position, heightScale, flip180);
                posArr[i] = p;
                nrmArr[i] = SourceMath.DirectionYUpToSource(effectivePart.Vertices[i].Normal, flip180);
            }
            activeParts.Add((effectivePart, origPart, mode, bgGroup, bgOptionIndex, posArr, nrmArr));
        }

        bool hasAnyMaterialedActivePart = activeParts.Any(ap => HasAssignedMaterial(ap.Source));
        minZ = ComputeGroundingMinZ(
            activeParts.Select(ap => (ap.Source, ap.Pos)).ToList(),
            hasAnyMaterialedActivePart,
            footSrcBones,
            calfSrcBones);

        foreach (var configuredPart in options.PartModes.Keys)
        {
            if (!matchedPartNames.Contains(configuredPart))
            {
                partWarnings.Add($"Configured part mode '{configuredPart}' did not match any mesh part in '{scene.Name}'.");
            }
        }

        if (float.IsInfinity(minZ)) minZ = 0.0f;
        float autoGroundShift = -minZ;
        float totalZShift = autoGroundShift + options.GroundOffsetInches;

        // Center Pelvis X to 0 and shift Z so feet rest on Z=0
        var hipsBone = scene.Bones.FirstOrDefault(b => b.HumanoidRole == HumanoidBone.Hips);
        float xShift = hipsBone is not null ? -srcBoneWorldPos[hipsBone.Index].X : 0.0f;
        float yShift = 0.0f;
        if (hipsBone is not null && refByName.TryGetValue("ValveBiped.Bip01_Pelvis", out var refPelvis))
        {
            // Keep pelvis Y aligned near reference pelvis Y so hitbox/BBox align nicely
            yShift = refPelvis.WorldPosition.Y - srcBoneWorldPos[hipsBone.Index].Y;
        }
        var rootShift = new Vector3(xShift, yShift, totalZShift);

        for (int i = 0; i < srcBoneWorldPos.Length; i++)
            srcBoneWorldPos[i] += rootShift;

        foreach (var ap in activeParts)
        {
            for (int i = 0; i < ap.Pos.Length; i++)
                ap.Pos[i] += rootShift;
        }

        // 4. Top-down 3D anatomical pose retargeting (UpperArm -> Forearm -> Hand -> 30 Finger phalanges)
        //    with Dual Quaternion Skinning (DQS) to eliminate wrist candy-wrapper collapse and stiff fingers.
        float refArmDropDeg = ComputeReferenceArmDropDegrees(refByName);
        float avatarArmDropDeg = ComputeAvatarArmDropDegrees(scene, srcBoneWorldPos);
        float autoArmFoldDeg = Math.Clamp(refArmDropDeg - avatarArmDropDeg, -20.0f, 75.0f);

        // Compute active mesh envelope to guard against out-of-envelope arm pivots (e.g. misaligned bone/mesh scale)
        Vector3 meshMin = new(float.PositiveInfinity);
        Vector3 meshMax = new(float.NegativeInfinity);
        foreach (var ap in activeParts)
        {
            for (int i = 0; i < ap.Pos.Length; i++)
            {
                meshMin = Vector3.Min(meshMin, ap.Pos[i]);
                meshMax = Vector3.Max(meshMax, ap.Pos[i]);
            }
        }

        // Capture pre-DQS upper-arm sleeve coherence context before srcBoneWorldPos is folded into A-Pose
        var lateralSleeveCtx = BuildLateralSleeveCoherenceContext(scene, srcBoneWorldPos);

        // Build per-source-bone rigid delta transforms (M_i = B_orig_i^-1 * B_retarget_i)
        var boneRetargetDeltas = BuildTopDownPoseRetargetDeltas(
            scene,
            srcBoneWorldPos,
            refByName,
            options.ArmFoldAngleDeg,
            meshMin,
            meshMax,
            partWarnings);

        var boneRetargetDqs = new DualQuaternion[boneRetargetDeltas.Length];
        for (int i = 0; i < boneRetargetDeltas.Length; i++)
        {
            boneRetargetDqs[i] = DualQuaternion.FromRigidMatrix(boneRetargetDeltas[i]);
            srcBoneWorldPos[i] = Vector3.Transform(srcBoneWorldPos[i], boneRetargetDeltas[i]);
        }

        // Bake retargeted pose into mesh vertices via volume-preserving Dual Quaternion Skinning (DQS)
        Span<(int Bone, float Weight)> weightPairs = stackalloc (int, float)[4];
        foreach (var ap in activeParts)
        {
            bool skipLateralSleeve = ShouldSkipLateralSleeveCoherence(ap.Source, scene);
            for (int i = 0; i < ap.Pos.Length; i++)
            {
                ap.Source.Vertices[i].Weights.GetPairs(weightPairs);
                if (!skipLateralSleeve)
                    ApplyLateralSleeveCoherentWeights(weightPairs, ap.Pos[i], lateralSleeveCtx);
                DualQuaternion blendedDq = BlendDualQuaternions(weightPairs, boneRetargetDqs, out bool hasWeights);
                if (hasWeights)
                {
                    ap.Pos[i] = blendedDq.TransformPoint(ap.Pos[i]);
                    ap.Nrm[i] = blendedDq.TransformNormal(ap.Nrm[i]);
                }
            }
        }

        // Post-retarget foot grounding calibration: ensure lowest valid foot/shoe vertex sits cleanly at Z = GroundOffsetInches
        float appliedPostGroundDelta = 0f;
        if (activeParts.Count > 0)
        {
            float postMinZ = ComputeGroundingMinZ(
                activeParts.Select(ap => (ap.Source, ap.Pos)).ToList(),
                hasAnyMaterialedActivePart,
                footSrcBones,
                calfSrcBones);
            if (!float.IsInfinity(postMinZ))
            {
                float postGroundDelta = options.GroundOffsetInches - postMinZ;
                if (MathF.Abs(postGroundDelta) > 1e-4f)
                {
                    appliedPostGroundDelta = postGroundDelta;
                    var zAdjust = new Vector3(0f, 0f, postGroundDelta);
                    for (int i = 0; i < srcBoneWorldPos.Length; i++)
                        srcBoneWorldPos[i] += zAdjust;
                    foreach (var ap in activeParts)
                    {
                        for (int i = 0; i < ap.Pos.Length; i++)
                            ap.Pos[i] += zAdjust;
                    }
                    autoGroundShift += postGroundDelta;
                }
            }
        }

        // 5. Compute per-source-bone total vertex weight across active meshes
        var srcBoneWeightSum = new double[scene.Bones.Count];
        foreach (var ap in activeParts)
        {
            for (int i = 0; i < ap.Source.Vertices.Count; i++)
            {
                ap.Source.Vertices[i].Weights.GetPairs(weightPairs);
                for (int k = 0; k < 4; k++)
                {
                    int b = weightPairs[k].Bone;
                    if (b >= 0 && b < srcBoneWeightSum.Length && weightPairs[k].Weight > 0f)
                        srcBoneWeightSum[b] += weightPairs[k].Weight;
                }
            }
        }

        // 6. Map source bones -> ValveBiped core bones + select auxiliary bones within 124 bone ceiling
        int maxBones = Math.Clamp(options.MaxBoneCount, refSkeleton.Count, 126);
        var (proportionSkeleton, srcToFinalBone, collapsedCount, warnings) =
            BuildProportionSkeletonAndCollapse(scene, refSkeleton, srcBoneWorldPos, srcBoneWeightSum, maxBones, options, heightScale, flip180);

        var retargetedConstraints = BuildRetargetedBoneConstraints(scene, srcToFinalBone, refSkeleton.Count, proportionSkeleton);

        // 7. Remap vertices to final bone indices, apply spine Bernstein subdivision,
        //    forearm->Ulna twist split, RotationConstraint shoulder/sleeve split, dead-skirt thigh blend,
        //    eye/face concave normal remap, and Top-3 normalization
        var weightCtx = BuildWeightPostProcessContext(scene, proportionSkeleton, srcToFinalBone, refSkeleton.Count, options.SkirtThighBlend, heightScale);
        var faceNormalCtx = BuildFaceNormalProxyContext(
            scene,
            proportionSkeleton,
            srcBoneWorldPos,
            srcToFinalBone,
            activeParts.Select(ap => (ap.Source, ap.Pos)));

        var retargetedParts = new List<RetargetedMeshPart>(activeParts.Count);
        var firstPersonArmParts = new List<RetargetedMeshPart>();
        foreach (var ap in activeParts)
        {
            var rPart = new RetargetedMeshPart
            {
                Name = ap.Source.Name,
                ExportMode = ap.Mode,
                BodygroupGroup = ap.BodygroupGroup,
                BodygroupOptionIndex = ap.BodygroupOptionIndex,
                DefaultActive = ap.Source.DefaultActive
            };
            rPart.Vertices.Capacity = ap.Pos.Length;

            bool partHasFaceSignals = HasPartFaceSignals(ap.Source, in faceNormalCtx);
            bool skipLateralSleeve = ShouldSkipLateralSleeveCoherence(ap.Source, scene);
            var accum = new Dictionary<int, float>(8);

            for (int i = 0; i < ap.Pos.Length; i++)
            {
                accum.Clear();
                ap.Source.Vertices[i].Weights.GetPairs(weightPairs);
                if (lateralSleeveCtx is not null && !skipLateralSleeve)
                {
                    Vector3 preDqsPos = SourceMath.MetersYUpToSourceInches(ap.Source.Vertices[i].Position, heightScale, flip180) + rootShift;
                    ApplyLateralSleeveCoherentWeights(weightPairs, preDqsPos, lateralSleeveCtx);
                }

                for (int k = 0; k < 4; k++)
                {
                    int srcB = weightPairs[k].Bone;
                    float w = weightPairs[k].Weight;
                    if (w <= 1e-6f) continue;

                    if (weightCtx.RotationConstraintCollapsedSrcSplits is not null &&
                        weightCtx.RotationConstraintCollapsedSrcSplits.TryGetValue(srcB, out var collapsedSplit))
                    {
                        float wSrc = w * collapsedSplit.SourceRatio;
                        float wPar = w - wSrc;
                        if (wPar > 1e-6f)
                            accum[collapsedSplit.ParentCoreId] = accum.TryGetValue(collapsedSplit.ParentCoreId, out float pp) ? pp + wPar : wPar;
                        if (wSrc > 1e-6f)
                            accum[collapsedSplit.SourceCoreId] = accum.TryGetValue(collapsedSplit.SourceCoreId, out float ps) ? ps + wSrc : wSrc;
                        continue;
                    }

                    int dstB = (srcB >= 0 && srcB < srcToFinalBone.Length) ? srcToFinalBone[srcB] : weightCtx.PelvisId;
                    if (dstB < 0 || dstB >= proportionSkeleton.Count) dstB = weightCtx.PelvisId;

                    accum[dstB] = accum.TryGetValue(dstB, out float prev) ? prev + w : w;
                }

                Vector3 vPos = ap.Pos[i];
                Vector3 vNrm = ResolvePreservedOrGeometricNormal(ap.Pos, i, ap.Nrm[i]);
                vNrm = RemapAnimeFaceOrEyeNormal(vPos, vNrm, weightPairs, srcToFinalBone, partHasFaceSignals, in faceNormalCtx);
                ApplyVertexWeightPostProcessing(
                    ref vPos,
                    vNrm,
                    accum,
                    proportionSkeleton,
                    in weightCtx);

                var rv = CreateTop3NormalizedVertex(vPos, vNrm, ap.Source.Vertices[i].Uv, accum, weightCtx.PelvisId);
                rPart.Vertices.Add(rv);
            }

            foreach (var sm in ap.Source.SubMeshes)
            {
                rPart.SubMeshes.Add(new RetargetedSubMesh
                {
                    MaterialIndex = sm.MaterialIndex,
                    StartVertex = sm.StartVertex,
                    VertexCount = sm.VertexCount
                });
            }

            if (ap.Source.BlendShapes.Count > 0)
            {
                rPart.FlexChannels.AddRange(BuildRetargetedFlexChannels(
                    ap.Source,
                    scene.FacialMapping,
                    boneRetargetDqs,
                    heightScale,
                    flip180));
            }

            retargetedParts.Add(rPart);
        }

        // 8. Optionally build First-Person Viewmodel Arms (v_arms)
        List<SmdBone> viewmodelSkel = [];
        RetargetedMeshPart? viewmodelMesh = null;
        if (options.GenerateFirstPersonArms)
        {
            var included1PEntries = new List<(AvatarMeshPart Source, AvatarMeshPart OriginalSource, RetargetedMeshPart Retargeted, PartExportMode Mode)>();
            for (int apIdx = 0; apIdx < activeParts.Count && apIdx < retargetedParts.Count; apIdx++)
            {
                var ap = activeParts[apIdx];
                if (ap.Mode == PartExportMode.Hidden) continue;
                bool includeIn1P = options.FirstPersonArmPartOverrides.TryGetValue(ap.OriginalSource.Name, out bool ov)
                    ? ov
                    : firstPersonRecommendedSet.Contains(ap.OriginalSource.Name);
                if (includeIn1P)
                    included1PEntries.Add((ap.Source, ap.OriginalSource, retargetedParts[apIdx], ap.Mode));
            }

            if (included1PEntries.Count > 0)
            {
                int totalSceneVerts = scene.MeshParts.Sum(p => p.Vertices.Count);
                var bodySkinParts = IdentifyHumanoidBodySkinCandidateParts(
                    scene,
                    resolvedPartModes,
                    minCandidateVertices: totalSceneVerts < 12_000 ? 0 : 3000);
                var included1POriginals = included1PEntries.Select(e => e.OriginalSource).ToList();
                bool hasExternalArmCover = HasExternalArmCoveringPartIn1P(scene, included1POriginals, bodySkinParts);

                foreach (var entry in included1PEntries)
                {
                    bool isBodyPart = bodySkinParts.Contains(entry.OriginalSource);
                    var srcFor1P = ResolveFirstPersonSourceMesh(entry.OriginalSource, isBodyPart, hasExternalArmCover);
                    if (ReferenceEquals(srcFor1P, entry.Source))
                    {
                        firstPersonArmParts.Add(entry.Retargeted);
                    }
                    else
                    {
                        firstPersonArmParts.Add(RetargetPartGeometryOnly(
                            srcFor1P,
                            entry.Mode,
                            heightScale,
                            flip180,
                            rootShift,
                            appliedPostGroundDelta,
                            boneRetargetDqs,
                            srcToFinalBone,
                            proportionSkeleton,
                            in weightCtx));
                    }
                }
            }

            viewmodelSkel = SurvivorTemplateCatalog.LoadViewmodelSkeleton(options.TargetSurvivor);
            if (firstPersonArmParts.Count > 0)
            {
                viewmodelMesh = BuildFirstPersonArmsMesh(
                    firstPersonArmParts,
                    proportionSkeleton,
                    viewmodelSkel,
                    scene.Materials);
            }
        }

        var result = new RetargetedModel(viewmodelMesh)
        {
            Survivor = survivor,
            OriginalBoneCount = scene.Bones.Count,
            CollapsedBoneCount = collapsedCount,
            AutoArmFoldAppliedDeg = autoArmFoldDeg,
            AutoGroundOffsetInches = autoGroundShift,
            AutoHeightScaleApplied = autoUniformScale
        };

        result.ReferenceSkeleton.AddRange(refSkeleton);
        result.ProportionSkeleton.AddRange(proportionSkeleton);
        result.MeshParts.AddRange(retargetedParts);
        result.Materials.AddRange(scene.Materials);
        result.BoneConstraints.AddRange(retargetedConstraints);
        foreach (var (grpKey, includeBlank) in options.BodygroupIncludeBlankOverrides)
        {
            if (!string.IsNullOrWhiteSpace(grpKey))
            {
                result.BodygroupIncludeBlankOverrides[grpKey.Trim()] = includeBlank;
            }
        }
        result.ViewmodelSkeleton.AddRange(viewmodelSkel);
        result.Warnings.AddRange(partWarnings);
        result.Warnings.AddRange(warnings);

        return result;
    }

    /// <summary>
    /// Builds an anchored, reusable <see cref="CompiledRetargetContext"/> for a scene and global retargeting parameters.
    /// Grounding, height scale, and arm-pivot envelope are anchored on the scene's default-active meshes (falling back to all meshes),
    /// while bone weight accumulation covers all meshes so any part can be toggled on/off in O(1) without rebuilding the skeleton.
    /// </summary>
    public CompiledRetargetContext BuildCompiledContext(AvatarScene baseScene, ConvertOptions options)
    {
        HumanoidBoneAutoMapper.FillMissingHumanoidRoles(baseScene);

        foreach (var part in baseScene.MeshParts)
            part.BakeInitialBlendShapes();

        var survivor = SurvivorTemplateCatalog.Get(options.TargetSurvivor);
        var fullRefSkeleton = SurvivorTemplateCatalog.LoadReferenceSkeleton(options.TargetSurvivor);
        var refSkeleton = BuildCleanCoreReferenceSkeleton(fullRefSkeleton);
        var refByName = refSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        bool flip180 = ShouldFlipForward180(baseScene);
        var (footSrcBones, calfSrcBones) = CollectGroundingLimbBoneSets(baseScene);

        float userHeightScale = Math.Clamp(options.HeightScale, 0.25f, 3.0f);
        float autoUniformScale = 1.0f;
        if (options.MatchReferenceHeight)
        {
            bool hasAnyMaterialedBasePart = baseScene.MeshParts.Any(HasAssignedMaterial);
            var defaultBaseParts = baseScene.MeshParts.Where(p => p.DefaultActive && p.Vertices.Count > 0).ToList();
            var targetBaseParts = defaultBaseParts.Count > 0 ? defaultBaseParts : baseScene.MeshParts;
            var (rawMinZ, rawMaxZ) = ComputeGroundingMinMaxZFromSource(
                targetBaseParts, hasAnyMaterialedBasePart, 1.0f, flip180, footSrcBones, calfSrcBones);
            if (float.IsInfinity(rawMinZ) && targetBaseParts != baseScene.MeshParts)
            {
                (rawMinZ, rawMaxZ) = ComputeGroundingMinMaxZFromSource(
                    baseScene.MeshParts, hasAnyMaterialedBasePart, 1.0f, flip180, footSrcBones, calfSrcBones);
            }

            if (float.IsInfinity(rawMinZ) && baseScene.Bones.Count > 0)
            {
                foreach (var b in baseScene.Bones)
                {
                    float bz = SourceMath.MetersYUpToSourceInches(b.WorldMatrix.Translation, 1.0f, flip180).Z;
                    if (bz < rawMinZ) rawMinZ = bz;
                    if (bz > rawMaxZ) rawMaxZ = bz;
                }
            }

            if (!float.IsInfinity(rawMinZ))
            {
                var headBone = baseScene.Bones.FirstOrDefault(b => b.HumanoidRole == HumanoidBone.Head);
                float srcHeadHeight = headBone is not null
                    ? SourceMath.MetersYUpToSourceInches(headBone.WorldMatrix.Translation, 1.0f, flip180).Z - rawMinZ
                    : rawMaxZ - rawMinZ;
                if (srcHeadHeight <= 1e-3f)
                    srcHeadHeight = rawMaxZ - rawMinZ;

                float refHeadZ = options.UniformMedianSurvivorHeight
                    ? SurvivorTemplateCatalog.GetMedianReferenceHeadHeightZ()
                    : (refByName.TryGetValue("ValveBiped.Bip01_Head1", out var refHead) && refHead.WorldPosition.Z > 1.0f
                        ? refHead.WorldPosition.Z
                        : 66.0f);

                if (srcHeadHeight > 1e-3f)
                {
                    autoUniformScale = Math.Clamp(refHeadZ / srcHeadHeight, 0.4f, 2.5f);
                }
            }
        }

        float heightScale = autoUniformScale * userHeightScale;
        var srcBoneWorldPos = new Vector3[baseScene.Bones.Count];
        for (int i = 0; i < baseScene.Bones.Count; i++)
        {
            srcBoneWorldPos[i] = SourceMath.MetersYUpToSourceInches(baseScene.Bones[i].WorldMatrix.Translation, heightScale, flip180);
        }

        bool hasDefaultActiveParts = baseScene.MeshParts.Any(p => p.DefaultActive && p.Vertices.Count > 0);
        float minZ = float.PositiveInfinity;
        var anchorParts = new List<AvatarMeshPart>(baseScene.MeshParts.Count);
        foreach (var part in baseScene.MeshParts)
        {
            if (part.Vertices.Count == 0) continue;
            if (!hasDefaultActiveParts || part.DefaultActive)
                anchorParts.Add(part);
        }

        bool hasAnyMaterialedAnchorPart = anchorParts.Any(HasAssignedMaterial);
        minZ = ComputeGroundingMinMaxZFromSource(
            anchorParts, hasAnyMaterialedAnchorPart, heightScale, flip180, footSrcBones, calfSrcBones).MinZ;

        if (float.IsInfinity(minZ)) minZ = 0.0f;
        float autoGroundShift = -minZ;
        float totalZShift = autoGroundShift + options.GroundOffsetInches;

        var hipsBone = baseScene.Bones.FirstOrDefault(b => b.HumanoidRole == HumanoidBone.Hips);
        float xShift = hipsBone is not null ? -srcBoneWorldPos[hipsBone.Index].X : 0.0f;
        float yShift = 0.0f;
        if (hipsBone is not null && refByName.TryGetValue("ValveBiped.Bip01_Pelvis", out var refPelvis))
        {
            yShift = refPelvis.WorldPosition.Y - srcBoneWorldPos[hipsBone.Index].Y;
        }
        var preDqsRootShift = new Vector3(xShift, yShift, totalZShift);

        for (int i = 0; i < srcBoneWorldPos.Length; i++)
            srcBoneWorldPos[i] += preDqsRootShift;

        float refArmDropDeg = ComputeReferenceArmDropDegrees(refByName);
        float avatarArmDropDeg = ComputeAvatarArmDropDegrees(baseScene, srcBoneWorldPos);
        float autoArmFoldDeg = Math.Clamp(refArmDropDeg - avatarArmDropDeg, -20.0f, 75.0f);

        Vector3 meshMin = new(float.PositiveInfinity);
        Vector3 meshMax = new(float.NegativeInfinity);
        foreach (var part in anchorParts)
        {
            for (int i = 0; i < part.Vertices.Count; i++)
            {
                var p = SourceMath.MetersYUpToSourceInches(part.Vertices[i].Position, heightScale, flip180) + preDqsRootShift;
                meshMin = Vector3.Min(meshMin, p);
                meshMax = Vector3.Max(meshMax, p);
            }
        }

        var lateralSleeveCtx = BuildLateralSleeveCoherenceContext(baseScene, srcBoneWorldPos);

        var contextWarnings = new List<string>();
        var boneRetargetDeltas = BuildTopDownPoseRetargetDeltas(
            baseScene,
            srcBoneWorldPos,
            refByName,
            options.ArmFoldAngleDeg,
            meshMin,
            meshMax,
            contextWarnings);

        var boneRetargetDqs = new DualQuaternion[boneRetargetDeltas.Length];
        for (int i = 0; i < boneRetargetDeltas.Length; i++)
        {
            boneRetargetDqs[i] = DualQuaternion.FromRigidMatrix(boneRetargetDeltas[i]);
            srcBoneWorldPos[i] = Vector3.Transform(srcBoneWorldPos[i], boneRetargetDeltas[i]);
        }

        // Post-retarget foot grounding calibration on anchor parts (Foot/Toe0 prioritized over capes/tails/dresses)
        float postGroundDelta = 0f;
        Span<(int Bone, float Weight)> weightPairs = stackalloc (int, float)[4];
        if (anchorParts.Count > 0)
        {
            var transformedAnchors = new List<(AvatarMeshPart Source, Vector3[] Pos)>(anchorParts.Count);
            foreach (var part in anchorParts)
            {
                var transformed = new Vector3[part.Vertices.Count];
                for (int i = 0; i < part.Vertices.Count; i++)
                {
                    var p = SourceMath.MetersYUpToSourceInches(part.Vertices[i].Position, heightScale, flip180) + preDqsRootShift;
                    part.Vertices[i].Weights.GetPairs(weightPairs);
                    DualQuaternion blendedDq = BlendDualQuaternions(weightPairs, boneRetargetDqs, out bool hasWeights);
                    if (hasWeights)
                        p = blendedDq.TransformPoint(p);
                    transformed[i] = p;
                }
                transformedAnchors.Add((part, transformed));
            }
            float postMinZ = ComputeGroundingMinZ(transformedAnchors, hasAnyMaterialedAnchorPart, footSrcBones, calfSrcBones);
            if (!float.IsInfinity(postMinZ))
            {
                float delta = options.GroundOffsetInches - postMinZ;
                if (MathF.Abs(delta) > 1e-4f)
                {
                    postGroundDelta = delta;
                    var zAdjust = new Vector3(0f, 0f, postGroundDelta);
                    for (int i = 0; i < srcBoneWorldPos.Length; i++)
                        srcBoneWorldPos[i] += zAdjust;
                    autoGroundShift += postGroundDelta;
                }
            }
        }

        // Accumulate bone weights across ALL mesh parts so toggling any part visible retains full bone mapping
        var isZeroScaleBone = DetectZeroScaleBoneSubtrees(baseScene.Bones);
        var srcBoneWeightSum = new double[baseScene.Bones.Count];
        foreach (var rawPart in baseScene.MeshParts)
        {
            var part = SanitizeZeroScaleBoneGeometry(rawPart, isZeroScaleBone);
            for (int i = 0; i < part.Vertices.Count; i++)
            {
                part.Vertices[i].Weights.GetPairs(weightPairs);
                for (int k = 0; k < 4; k++)
                {
                    int b = weightPairs[k].Bone;
                    if (b >= 0 && b < srcBoneWeightSum.Length && weightPairs[k].Weight > 0f)
                        srcBoneWeightSum[b] += weightPairs[k].Weight;
                }
            }
        }

        int maxBones = Math.Clamp(options.MaxBoneCount, refSkeleton.Count, 126);
        var (proportionSkeleton, srcToFinalBone, collapsedCount, warnings) =
            BuildProportionSkeletonAndCollapse(baseScene, refSkeleton, srcBoneWorldPos, srcBoneWeightSum, maxBones, options, heightScale, flip180);

        var retargetedConstraints = BuildRetargetedBoneConstraints(baseScene, srcToFinalBone, refSkeleton.Count, proportionSkeleton);
        var weightCtx = BuildWeightPostProcessContext(baseScene, proportionSkeleton, srcToFinalBone, refSkeleton.Count, options.SkirtThighBlend, heightScale);

        // Compute transformed anchor vertex positions for universal face-sphere calibration in compiled context
        var anchorPosPairs = new List<(AvatarMeshPart Part, Vector3[] Positions)>(baseScene.MeshParts.Count);
        var zAdjustVec = new Vector3(0f, 0f, postGroundDelta);
        foreach (var part in baseScene.MeshParts)
        {
            var pts = new Vector3[part.Vertices.Count];
            for (int i = 0; i < part.Vertices.Count; i++)
            {
                var p = SourceMath.MetersYUpToSourceInches(part.Vertices[i].Position, heightScale, flip180) + preDqsRootShift;
                part.Vertices[i].Weights.GetPairs(weightPairs);
                DualQuaternion blendedDq = BlendDualQuaternions(weightPairs, boneRetargetDqs, out bool hasWeights);
                if (hasWeights)
                    p = blendedDq.TransformPoint(p);
                if (postGroundDelta != 0f)
                    p += zAdjustVec;
                pts[i] = p;
            }
            anchorPosPairs.Add((part, pts));
        }
        var faceNormalCtx = BuildFaceNormalProxyContext(
            baseScene,
            proportionSkeleton,
            srcBoneWorldPos,
            srcToFinalBone,
            anchorPosPairs);

        List<SmdBone> viewmodelSkel = options.GenerateFirstPersonArms
            ? SurvivorTemplateCatalog.LoadViewmodelSkeleton(options.TargetSurvivor)
            : [];

        var ctx = new CompiledRetargetContext
        {
            Survivor = survivor,
            Flip180 = flip180,
            AutoUniformScale = autoUniformScale,
            HeightScale = heightScale,
            AutoArmFoldAppliedDeg = autoArmFoldDeg,
            AutoGroundOffsetInches = autoGroundShift,
            PreDqsRootShift = preDqsRootShift,
            PostGroundDelta = postGroundDelta,
            BoneRetargetDqs = boneRetargetDqs,
            LateralSleeveCoherence = lateralSleeveCtx,
            SrcToFinalBone = srcToFinalBone,
            ZeroScaleBones = isZeroScaleBone,
            CollapsedBoneCount = collapsedCount,
            OriginalBoneCount = baseScene.Bones.Count,
            CoreBoneCount = weightCtx.CoreBoneCount,
            SkirtThighBlend = options.SkirtThighBlend,
            HasUpperChest = weightCtx.HasUpperChest,
            HasRealLeftForearmConstraint = weightCtx.HasRealLeftForearmConstraint,
            HasRealRightForearmConstraint = weightCtx.HasRealRightForearmConstraint,
            PelvisId = weightCtx.PelvisId,
            SpineId = weightCtx.SpineId,
            Spine1Id = weightCtx.Spine1Id,
            Spine2Id = weightCtx.Spine2Id,
            Spine4Id = weightCtx.Spine4Id,
            PelvisZ = weightCtx.PelvisZ,
            SpineZ = weightCtx.SpineZ,
            Spine2Z = weightCtx.Spine2Z,
            Spine4Z = weightCtx.Spine4Z,
            LeftThighId = weightCtx.LeftThighId,
            RightThighId = weightCtx.RightThighId,
            LeftCalfId = weightCtx.LeftCalfId,
            RightCalfId = weightCtx.RightCalfId,
            LeftForearmId = weightCtx.LeftForearmId,
            RightForearmId = weightCtx.RightForearmId,
            LeftUlnaId = weightCtx.LeftUlnaId,
            RightUlnaId = weightCtx.RightUlnaId,
            LeftHandId = weightCtx.LeftHandId,
            RightHandId = weightCtx.RightHandId,
            LeftUlnaTwistRatio = weightCtx.LeftUlnaTwistRatio,
            RightUlnaTwistRatio = weightCtx.RightUlnaTwistRatio,
            LegColliderClearanceInches = weightCtx.LegColliderClearanceInches,
            PelvisSkirtOrJiggleBoneIds = weightCtx.PelvisSkirtOrJiggleBoneIds,
            RotationConstraintFinalBoneSplits = weightCtx.RotationConstraintFinalBoneSplits,
            RotationConstraintCollapsedSrcSplits = weightCtx.RotationConstraintCollapsedSrcSplits,
            FaceNormalProxy = faceNormalCtx
        };
        ctx.ReferenceSkeleton.AddRange(refSkeleton);
        ctx.ProportionSkeleton.AddRange(proportionSkeleton);
        ctx.ViewmodelSkeleton.AddRange(viewmodelSkel);
        ctx.BoneConstraints.AddRange(retargetedConstraints);
        ctx.Warnings.AddRange(contextWarnings);
        ctx.Warnings.AddRange(warnings);
        return ctx;
    }

    /// <summary>
    /// Retargets a single (optionally dynamically evaluated) <see cref="AvatarMeshPart"/> using an already-built
    /// <see cref="CompiledRetargetContext"/> without recomputing the skeleton or other parts.
    /// </summary>
    public RetargetedMeshPart RetargetPart(
        AvatarScene baseScene,
        AvatarMeshPart evaluatedPart,
        CompiledRetargetContext ctx,
        PartExportMode mode,
        string? bodygroupGroup = null,
        int bodygroupOptionIndex = 1)
    {
        evaluatedPart = SanitizeZeroScaleBoneGeometry(evaluatedPart, ctx.ZeroScaleBones);

        var rPart = new RetargetedMeshPart
        {
            Name = evaluatedPart.Name,
            ExportMode = mode,
            BodygroupGroup = bodygroupGroup,
            BodygroupOptionIndex = bodygroupOptionIndex,
            DefaultActive = evaluatedPart.DefaultActive
        };
        int vertCount = evaluatedPart.Vertices.Count;
        rPart.Vertices.Capacity = vertCount;

        var weightCtx = WeightPostProcessContext.FromCompiledContext(ctx);
        var faceNormalCtx = ctx.FaceNormalProxy;
        bool partHasFaceSignals = HasPartFaceSignals(evaluatedPart, in faceNormalCtx);
        bool skipLateralSleeve = ShouldSkipLateralSleeveCoherence(evaluatedPart, baseScene);
        var zAdjust = new Vector3(0f, 0f, ctx.PostGroundDelta);

        var transformedPos = new Vector3[vertCount];
        var transformedNrm = new Vector3[vertCount];

        var preDqsPosArr = new Vector3[vertCount];
        Span<(int Bone, float Weight)> weightPairs = stackalloc (int, float)[4];
        for (int i = 0; i < vertCount; i++)
        {
            var srcVert = evaluatedPart.Vertices[i];
            var pos = SourceMath.MetersYUpToSourceInches(srcVert.Position, ctx.HeightScale, ctx.Flip180) + ctx.PreDqsRootShift;
            preDqsPosArr[i] = pos;
            var nrm = SourceMath.DirectionYUpToSource(srcVert.Normal, ctx.Flip180);

            srcVert.Weights.GetPairs(weightPairs);
            if (!skipLateralSleeve)
                ApplyLateralSleeveCoherentWeights(weightPairs, pos, ctx.LateralSleeveCoherence);
            DualQuaternion blendedDq = BlendDualQuaternions(weightPairs, ctx.BoneRetargetDqs, out bool hasWeights);
            if (hasWeights)
            {
                pos = blendedDq.TransformPoint(pos);
                nrm = blendedDq.TransformNormal(nrm);
            }
            if (ctx.PostGroundDelta != 0f)
            {
                pos += zAdjust;
            }
            transformedPos[i] = pos;
            transformedNrm[i] = nrm;
        }

        var accum = new Dictionary<int, float>(8);
        for (int i = 0; i < vertCount; i++)
        {
            var srcVert = evaluatedPart.Vertices[i];
            var pos = transformedPos[i];
            var nrm = ResolvePreservedOrGeometricNormal(transformedPos, i, transformedNrm[i]);

            srcVert.Weights.GetPairs(weightPairs);
            if (!skipLateralSleeve)
                ApplyLateralSleeveCoherentWeights(weightPairs, preDqsPosArr[i], ctx.LateralSleeveCoherence);
            nrm = RemapAnimeFaceOrEyeNormal(pos, nrm, weightPairs, ctx.SrcToFinalBone, partHasFaceSignals, in faceNormalCtx);
            accum.Clear();
            for (int k = 0; k < 4; k++)
            {
                int srcB = weightPairs[k].Bone;
                float w = weightPairs[k].Weight;
                if (w <= 1e-6f) continue;

                if (weightCtx.RotationConstraintCollapsedSrcSplits is not null &&
                    weightCtx.RotationConstraintCollapsedSrcSplits.TryGetValue(srcB, out var collapsedSplit))
                {
                    float wSrc = w * collapsedSplit.SourceRatio;
                    float wPar = w - wSrc;
                    if (wPar > 1e-6f)
                        accum[collapsedSplit.ParentCoreId] = accum.TryGetValue(collapsedSplit.ParentCoreId, out float pp) ? pp + wPar : wPar;
                    if (wSrc > 1e-6f)
                        accum[collapsedSplit.SourceCoreId] = accum.TryGetValue(collapsedSplit.SourceCoreId, out float ps) ? ps + wSrc : wSrc;
                    continue;
                }

                int dstB = (srcB >= 0 && srcB < ctx.SrcToFinalBone.Length) ? ctx.SrcToFinalBone[srcB] : ctx.PelvisId;
                if (dstB < 0 || dstB >= ctx.ProportionSkeleton.Count) dstB = ctx.PelvisId;

                accum[dstB] = accum.TryGetValue(dstB, out float prev) ? prev + w : w;
            }

            ApplyVertexWeightPostProcessing(
                ref pos,
                nrm,
                accum,
                ctx.ProportionSkeleton,
                in weightCtx);

            rPart.Vertices.Add(CreateTop3NormalizedVertex(pos, nrm, srcVert.Uv, accum, ctx.PelvisId));
        }

        foreach (var sm in evaluatedPart.SubMeshes)
        {
            rPart.SubMeshes.Add(new RetargetedSubMesh
            {
                MaterialIndex = sm.MaterialIndex,
                StartVertex = sm.StartVertex,
                VertexCount = sm.VertexCount
            });
        }

        if (evaluatedPart.BlendShapes.Count > 0)
        {
            rPart.FlexChannels.AddRange(BuildRetargetedFlexChannels(
                evaluatedPart,
                baseScene.FacialMapping,
                ctx.BoneRetargetDqs,
                ctx.HeightScale,
                ctx.Flip180));
        }

        return rPart;
    }

    private static List<SmdBone> BuildCleanCoreReferenceSkeleton(List<SmdBone> fullRef)
    {
        var reqSet = new HashSet<string>(RequiredCoreValveBones, StringComparer.OrdinalIgnoreCase);
        // Include all required bones plus any ancestor of a required bone
        var byId = fullRef.ToDictionary(b => b.Id);
        var keepIds = new HashSet<int>();

        foreach (var b in fullRef)
        {
            if (reqSet.Contains(b.Name))
            {
                int cur = b.Id;
                while (cur >= 0 && byId.TryGetValue(cur, out var node))
                {
                    if (!keepIds.Add(cur)) break;
                    cur = node.ParentId;
                }
            }
        }

        var oldToNew = new Dictionary<int, int>();
        var result = new List<SmdBone>();
        foreach (var b in fullRef.OrderBy(x => x.Id))
        {
            if (!keepIds.Contains(b.Id)) continue;
            int newId = result.Count;
            oldToNew[b.Id] = newId;
            result.Add(new SmdBone
            {
                Id = newId,
                Name = b.Name,
                ParentId = b.ParentId >= 0 && oldToNew.TryGetValue(b.ParentId, out int np) ? np : -1,
                LocalPosition = b.LocalPosition,
                LocalRotationEuler = b.LocalRotationEuler
            });
        }

        // Ensure weapon_bone, weapon_bone_Clip, L_weapon_bone always exist
        void EnsureChildBone(string name, string parentName, Vector3 localPos)
        {
            if (result.Any(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return;
            var parent = result.FirstOrDefault(b => b.Name.Equals(parentName, StringComparison.OrdinalIgnoreCase));
            if (parent is null) return;
            result.Add(new SmdBone
            {
                Id = result.Count,
                Name = name,
                ParentId = parent.Id,
                LocalPosition = localPos,
                LocalRotationEuler = Vector3.Zero
            });
        }

        EnsureChildBone("ValveBiped.weapon_bone", "ValveBiped.Bip01_R_Hand", Vector3.Zero);
        EnsureChildBone("ValveBiped.weapon_bone_Clip", "ValveBiped.weapon_bone", new Vector3(0, 0, 10));
        EnsureChildBone("ValveBiped.L_weapon_bone", "ValveBiped.Bip01_L_Hand", Vector3.Zero);

        void EnsureUlnaBone(string ulnaName, string forearmName, string handName)
        {
            if (result.Any(b => b.Name.Equals(ulnaName, StringComparison.OrdinalIgnoreCase))) return;
            var forearm = result.FirstOrDefault(b => b.Name.Equals(forearmName, StringComparison.OrdinalIgnoreCase));
            if (forearm is null) return;
            var hand = result.FirstOrDefault(b => b.Name.Equals(handName, StringComparison.OrdinalIgnoreCase));
            Vector3 ulnaLocalPos = hand is not null ? hand.LocalPosition * 0.5f : new Vector3(5.2f, 0f, 0f);
            result.Add(new SmdBone
            {
                Id = result.Count,
                Name = ulnaName,
                ParentId = forearm.Id,
                LocalPosition = ulnaLocalPos,
                LocalRotationEuler = Vector3.Zero
            });
        }

        EnsureUlnaBone("ValveBiped.Bip01_L_Ulna", "ValveBiped.Bip01_L_Forearm", "ValveBiped.Bip01_L_Hand");
        EnsureUlnaBone("ValveBiped.Bip01_R_Ulna", "ValveBiped.Bip01_R_Forearm", "ValveBiped.Bip01_R_Hand");

        SmdSkeletonParser.RecomputeWorldMatrices(result);
        return result;
    }

    private static bool ShouldFlipForward180(AvatarScene scene)
    {
        // Primary check: Left shoulder vs Right shoulder X in Right-Handed Y-Up (+X is character-left when facing +Z)
        var lArm = scene.Bones.FirstOrDefault(b => b.HumanoidRole == HumanoidBone.LeftUpperArm);
        var rArm = scene.Bones.FirstOrDefault(b => b.HumanoidRole == HumanoidBone.RightUpperArm);
        if (lArm is not null && rArm is not null)
        {
            float dx = lArm.WorldMatrix.Translation.X - rArm.WorldMatrix.Translation.X;
            if (MathF.Abs(dx) > 0.02f)
            {
                // Facing +Z => character's left arm has positive X > right arm X
                return dx < 0f;
            }
        }

        // Secondary check: Foot -> Toe Z direction (facing +Z => toe.Z > foot.Z)
        var lFoot = scene.Bones.FirstOrDefault(b => b.HumanoidRole == HumanoidBone.LeftFoot);
        var lToe = scene.Bones.FirstOrDefault(b => b.HumanoidRole == HumanoidBone.LeftToes);
        if (lFoot is not null && lToe is not null)
        {
            float dz = lToe.WorldMatrix.Translation.Z - lFoot.WorldMatrix.Translation.Z;
            if (MathF.Abs(dz) > 0.01f)
            {
                return dz < 0f;
            }
        }

        return false;
    }

    private static float ComputeReferenceArmDropDegrees(Dictionary<string, SmdBone> refByName)
    {
        if (refByName.TryGetValue("ValveBiped.Bip01_L_UpperArm", out var lu) &&
            refByName.TryGetValue("ValveBiped.Bip01_L_Forearm", out var lf))
        {
            Vector3 v = lf.WorldPosition - lu.WorldPosition;
            return MathF.Atan2(-v.Z, MathF.Max(MathF.Abs(v.X), 0.01f)) * SourceMath.RadToDeg;
        }
        return 70.0f;
    }

    private static float ComputeAvatarArmDropDegrees(AvatarScene scene, Vector3[] worldPos)
    {
        var lu = scene.Bones.FirstOrDefault(b => b.HumanoidRole == HumanoidBone.LeftUpperArm);
        var lf = scene.Bones.FirstOrDefault(b => b.HumanoidRole == HumanoidBone.LeftLowerArm);
        if (lu is not null && lf is not null)
        {
            Vector3 v = worldPos[lf.Index] - worldPos[lu.Index];
            return MathF.Atan2(-v.Z, MathF.Max(MathF.Abs(v.X), 0.01f)) * SourceMath.RadToDeg;
        }
        return 0.0f;
    }

    private static DualQuaternion BlendDualQuaternions(
        ReadOnlySpan<(int Bone, float Weight)> weightPairs,
        DualQuaternion[] boneDqs,
        out bool hasWeights)
    {
        int dominantIdx = -1;
        float maxW = 0f;
        for (int k = 0; k < weightPairs.Length; k++)
        {
            int b = weightPairs[k].Bone;
            float w = weightPairs[k].Weight;
            if (w > maxW && (uint)b < (uint)boneDqs.Length)
            {
                maxW = w;
                dominantIdx = b;
            }
        }

        if (dominantIdx < 0 || maxW <= 1e-6f)
        {
            hasWeights = false;
            return DualQuaternion.Identity;
        }

        Quaternion refReal = boneDqs[dominantIdx].Real;
        Quaternion sumReal = new(0f, 0f, 0f, 0f);
        Quaternion sumDual = new(0f, 0f, 0f, 0f);
        float wSum = 0f;

        for (int k = 0; k < weightPairs.Length; k++)
        {
            int b = weightPairs[k].Bone;
            float w = weightPairs[k].Weight;
            if (w <= 1e-6f || (uint)b >= (uint)boneDqs.Length) continue;

            var dq = boneDqs[b];
            float sign = Quaternion.Dot(refReal, dq.Real) < 0f ? -1.0f : 1.0f;
            float ws = w * sign;
            sumReal += dq.Real * ws;
            sumDual += dq.Dual * ws;
            wSum += w;
        }

        if (wSum <= 1e-6f)
        {
            hasWeights = false;
            return DualQuaternion.Identity;
        }

        hasWeights = true;
        return new DualQuaternion(sumReal, sumDual).Normalized();
    }

    private static Matrix4x4[] BuildTopDownPoseRetargetDeltas(
        AvatarScene scene,
        Vector3[] worldPos,
        Dictionary<string, SmdBone> refByName,
        float userArmFoldAngleDeg,
        Vector3 meshMin,
        Vector3 meshMax,
        List<string>? warnings = null)
    {
        var deltas = new Matrix4x4[scene.Bones.Count];
        Array.Fill(deltas, Matrix4x4.Identity);
        if (scene.Bones.Count == 0) return deltas;

        var roleToBone = new Dictionary<HumanoidBone, int>();
        var childrenMap = new Dictionary<int, List<int>>();
        foreach (var b in scene.Bones)
        {
            if (b.HumanoidRole != HumanoidBone.None && !roleToBone.ContainsKey(b.HumanoidRole))
                roleToBone[b.HumanoidRole] = b.Index;

            if (b.ParentIndex >= 0)
            {
                if (!childrenMap.TryGetValue(b.ParentIndex, out var list))
                {
                    list = [];
                    childrenMap[b.ParentIndex] = list;
                }
                list.Add(b.Index);
            }
        }

        bool hasEnvelope = !float.IsInfinity(meshMin.X) && !float.IsInfinity(meshMax.X);
        const float envelopeMargin = 3.0f;

        var retargetedBones = new HashSet<int>();
        RetargetArmChain(isLeft: true);
        RetargetArmChain(isLeft: false);
        RetargetLegChain(isLeft: true);
        RetargetLegChain(isLeft: false);

        // General geometric virtual limb driver map (co-located sleeve/TwistCancel siblings + parallel unmerged outfit limbs)
        var virtualCoreDriverBySrc = BuildVirtualLimbDriverMap(scene, roleToBone);

        // Propagate nearest retargeted ancestor or virtual core driver delta to unmapped bones
        // (e.g. co-located UpperArmSode/LowerArmSode siblings, cuffs, twist bones, finger tips)
        for (int i = 0; i < scene.Bones.Count; i++)
        {
            if (retargetedBones.Contains(i)) continue;
            int cur = i;
            while (cur >= 0)
            {
                if (virtualCoreDriverBySrc.TryGetValue(cur, out int driverCoreIdx) &&
                    retargetedBones.Contains(driverCoreIdx))
                {
                    deltas[i] = deltas[driverCoreIdx];
                    break;
                }
                if (cur != i && retargetedBones.Contains(cur))
                {
                    deltas[i] = deltas[cur];
                    break;
                }
                cur = scene.Bones[cur].ParentIndex;
            }
        }

        // Stage 2: Propagate Unity/VRC Constraints (Position / Parent / Rotation) for any bone NOT already
        // retargeted directly by arm/leg chains (e.g. CardiganA..F driven by LowerArm PositionConstraints,
        // SailorCollarRoot driven by CardiganF.001 RotationConstraint, LegCenter driven by UpperLeg RotationConstraint).
        // Two passes handle chained constraints (e.g. LowerArm -> CardiganF -> CardiganF.001 -> SailorCollarRoot).
        if (scene.Constraints.Count > 0 || scene.RotationConstraints.Count > 0)
        {
            var unifiedConstraints = new List<BoneConstraintSpec>(scene.Constraints.Count + scene.RotationConstraints.Count);
            var coveredTargets = new HashSet<int>();
            foreach (var con in scene.Constraints)
            {
                if (con.Type is not (BoneConstraintType.Position or BoneConstraintType.Parent or BoneConstraintType.Rotation))
                    continue;
                if (con.GlobalWeight <= 1e-4f || con.Sources.Count == 0)
                    continue;
                unifiedConstraints.Add(con);
                coveredTargets.Add(con.TargetBoneIndex);
            }
            foreach (var rc in scene.RotationConstraints)
            {
                if (coveredTargets.Contains(rc.TargetBoneIndex))
                    continue;
                if (rc.GlobalWeight <= 1e-4f || rc.Sources.Count == 0)
                    continue;
                var spec = new BoneConstraintSpec
                {
                    Type = BoneConstraintType.Rotation,
                    TargetBoneIndex = rc.TargetBoneIndex,
                    GlobalWeight = rc.GlobalWeight,
                    AffectsRotationX = rc.AffectsX,
                    AffectsRotationY = rc.AffectsY,
                    AffectsRotationZ = rc.AffectsZ
                };
                foreach (var s in rc.Sources)
                    spec.Sources.Add(new BoneConstraintSourceSpec(s.BoneIndex, s.Weight));
                unifiedConstraints.Add(spec);
            }

            var constraintDriven = new HashSet<int>();
            for (int pass = 0; pass < 2; pass++)
            {
                var newlyDriven = new HashSet<int>();
                foreach (var con in unifiedConstraints)
                {
                    int targetIdx = con.TargetBoneIndex;
                    if (targetIdx < 0 || targetIdx >= scene.Bones.Count) continue;
                    if (retargetedBones.Contains(targetIdx) || constraintDriven.Contains(targetIdx)) continue;
                    if (!IsNearIdentityMatrix(deltas[targetIdx])) continue;

                    float globalW = Math.Clamp(con.GlobalWeight, 0f, 1f);
                    bool anySourceMoved = false;

                    if (con.Type == BoneConstraintType.Position)
                    {
                        if (!con.AffectsAnyPosition) continue;
                        Vector3 deltaAccum = Vector3.Zero;
                        float weightSum = 0f;
                        foreach (var src in con.Sources)
                        {
                            if (src.BoneIndex < 0 || src.BoneIndex >= deltas.Length || src.Weight <= 1e-4f)
                                continue;
                            Matrix4x4 srcDelta = deltas[src.BoneIndex];
                            if (!IsNearIdentityMatrix(srcDelta))
                                anySourceMoved = true;
                            Vector3 movedPos = Vector3.Transform(worldPos[src.BoneIndex], srcDelta);
                            deltaAccum += (movedPos - worldPos[src.BoneIndex]) * src.Weight;
                            weightSum += src.Weight;
                        }
                        if (!anySourceMoved || weightSum <= 1e-4f) continue;

                        Vector3 avgDelta = deltaAccum / weightSum;
                        // Map Unity Y-up constraint axis mask (X, Y-up, Z-fwd) -> Source Z-up (X, Y-fwd, Z-up)
                        Vector3 shift = new(
                            con.AffectsPositionX ? avgDelta.X * globalW : 0f,
                            con.AffectsPositionZ ? avgDelta.Y * globalW : 0f,
                            con.AffectsPositionY ? avgDelta.Z * globalW : 0f);
                        if (shift.LengthSquared() <= 1e-8f) continue;

                        deltas[targetIdx] = Matrix4x4.CreateTranslation(shift);
                        newlyDriven.Add(targetIdx);
                        constraintDriven.Add(targetIdx);
                        continue;
                    }

                    // Rotation or Parent constraint
                    Quaternion qAccum = new(0f, 0f, 0f, 0f);
                    Quaternion qRef = Quaternion.Identity;
                    bool hasRef = false;
                    Vector3 posAccum = Vector3.Zero;
                    float weightSumRp = 0f;

                    // Map Unity Y-up axis mask -> Source Z-up axis mask
                    bool rotX = con.AffectsRotationX;
                    bool rotY = con.AffectsRotationZ;
                    bool rotZ = con.AffectsRotationY;

                    foreach (var src in con.Sources)
                    {
                        if (src.BoneIndex < 0 || src.BoneIndex >= deltas.Length || src.Weight <= 1e-4f)
                            continue;

                        Matrix4x4 srcDelta = deltas[src.BoneIndex];
                        if (!IsNearIdentityMatrix(srcDelta))
                            anySourceMoved = true;

                        if (con.Type == BoneConstraintType.Parent && con.AffectsAnyPosition)
                        {
                            Vector3 drivenPos = Vector3.Transform(worldPos[targetIdx], srcDelta);
                            posAccum += drivenPos * src.Weight;
                        }

                        if (con.AffectsAnyRotation)
                        {
                            Matrix4x4 srcRotMat = SourceMath.ExtractRotationMatrix(srcDelta);
                            Quaternion qSrc = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(srcRotMat));
                            if (!(rotX && rotY && rotZ))
                                qSrc = MaskConstraintRotationAxes(qSrc, rotX, rotY, rotZ);

                            if (!hasRef)
                            {
                                qRef = qSrc;
                                hasRef = true;
                            }
                            else if (Quaternion.Dot(qRef, qSrc) < 0f)
                            {
                                qSrc = Quaternion.Negate(qSrc);
                            }

                            qAccum = new Quaternion(
                                qAccum.X + qSrc.X * src.Weight,
                                qAccum.Y + qSrc.Y * src.Weight,
                                qAccum.Z + qSrc.Z * src.Weight,
                                qAccum.W + qSrc.W * src.Weight);
                        }

                        weightSumRp += src.Weight;
                    }

                    if (!anySourceMoved || weightSumRp <= 1e-4f)
                        continue;

                    Quaternion qFinal = Quaternion.Identity;
                    if (con.AffectsAnyRotation && qAccum.LengthSquared() > 1e-8f)
                    {
                        Quaternion qAvg = Quaternion.Normalize(qAccum);
                        qFinal = Quaternion.Slerp(Quaternion.Identity, qAvg, globalW);
                    }

                    Vector3 targetPos = worldPos[targetIdx];
                    if (con.Type == BoneConstraintType.Parent && con.AffectsAnyPosition)
                    {
                        Vector3 idealPos = posAccum / weightSumRp;
                        targetPos = new Vector3(
                            con.AffectsPositionX ? float.Lerp(targetPos.X, idealPos.X, globalW) : targetPos.X,
                            con.AffectsPositionZ ? float.Lerp(targetPos.Y, idealPos.Y, globalW) : targetPos.Y,
                            con.AffectsPositionY ? float.Lerp(targetPos.Z, idealPos.Z, globalW) : targetPos.Z);
                    }

                    Matrix4x4 rDelta = Matrix4x4.CreateFromQuaternion(qFinal);
                    Matrix4x4 finalDelta = ComputeRigidDeltaFromRotation(rDelta, worldPos[targetIdx], targetPos);
                    if (IsNearIdentityMatrix(finalDelta))
                        continue;

                    deltas[targetIdx] = finalDelta;
                    newlyDriven.Add(targetIdx);
                    constraintDriven.Add(targetIdx);
                }

                if (newlyDriven.Count == 0)
                    break;

                // Propagate newly computed constraint deltas down to un-retargeted identity descendants
                // so pass 2 can see updated child sources (e.g. CardiganF -> CardiganF.001 -> SailorCollarRoot).
                for (int i = 0; i < scene.Bones.Count; i++)
                {
                    if (retargetedBones.Contains(i) || constraintDriven.Contains(i)) continue;
                    if (!IsNearIdentityMatrix(deltas[i])) continue;

                    int cur = scene.Bones[i].ParentIndex;
                    while (cur >= 0)
                    {
                        if (newlyDriven.Contains(cur))
                        {
                            deltas[i] = deltas[cur];
                            break;
                        }
                        if (retargetedBones.Contains(cur) || constraintDriven.Contains(cur))
                            break;
                        cur = scene.Bones[cur].ParentIndex;
                    }
                }
            }
        }

        return deltas;

        void RetargetLegChain(bool isLeft)
        {
            HumanoidBone upperRole = isLeft ? HumanoidBone.LeftUpperLeg : HumanoidBone.RightUpperLeg;
            HumanoidBone lowerRole = isLeft ? HumanoidBone.LeftLowerLeg : HumanoidBone.RightLowerLeg;
            HumanoidBone footRole = isLeft ? HumanoidBone.LeftFoot : HumanoidBone.RightFoot;
            HumanoidBone toeRole = isLeft ? HumanoidBone.LeftToes : HumanoidBone.RightToes;

            string sidePrefix = isLeft ? "ValveBiped.Bip01_L_" : "ValveBiped.Bip01_R_";
            if (!roleToBone.TryGetValue(upperRole, out int upperIdx)) return;
            if (!roleToBone.TryGetValue(lowerRole, out int lowerIdx)) return;
            if (!refByName.TryGetValue(sidePrefix + "Thigh", out var refUpper)) return;
            if (!refByName.TryGetValue(sidePrefix + "Calf", out var refLower)) return;

            Vector3 upperOrigPos = worldPos[upperIdx];
            bool pivotInBounds = !hasEnvelope || (
                upperOrigPos.X >= meshMin.X - envelopeMargin && upperOrigPos.X <= meshMax.X + envelopeMargin &&
                upperOrigPos.Z >= meshMin.Z - envelopeMargin && upperOrigPos.Z <= meshMax.Z + envelopeMargin);
            if (!pivotInBounds)
                return;

            if (Vector3.DistanceSquared(worldPos[lowerIdx], upperOrigPos) <= 1e-5f ||
                Vector3.DistanceSquared(refLower.WorldPosition, refUpper.WorldPosition) <= 1e-5f)
                return;

            // 1. Compute reference thigh & calf target axes with ~4.0 deg anatomical toe-forward knee pre-bend
            // 1. Align UpperLeg -> LowerLeg strictly to ReferenceSkeleton Thigh -> Calf direction and
            //    LowerLeg -> Foot strictly to ReferenceSkeleton Calf -> Foot direction.
            //    Keeping both segments strictly collinear with reference bone +X axes guarantees that
            //    BuildProportionSkeletonAndCollapse writes L/R_Calf and L/R_Foot at (boneLen, 0, 0) with
            //    zero lateral crank offset (eliminating knee/ankle twisting during roll/yaw animations
            //    now that rfoot/lfoot IK lock is released in $Sequence "proportions").
            Vector3 upperDir = Vector3.Normalize(worldPos[lowerIdx] - upperOrigPos);
            Vector3 targetUpperDir = Vector3.Normalize(refLower.WorldPosition - refUpper.WorldPosition);

            bool hasFoot = roleToBone.TryGetValue(footRole, out int footIdx);
            SmdBone? refFoot = null;
            bool hasRefFoot = hasFoot && refByName.TryGetValue(sidePrefix + "Foot", out refFoot);
            Vector3 lowerOrigPos = worldPos[lowerIdx];
            Vector3 targetLowerDir = Vector3.Zero;
            bool hasValidLower = hasRefFoot && refFoot is not null &&
                                 Vector3.DistanceSquared(worldPos[footIdx], lowerOrigPos) > 1e-5f &&
                                 Vector3.DistanceSquared(refFoot.WorldPosition, refLower.WorldPosition) > 1e-5f;

            if (hasValidLower)
            {
                targetLowerDir = Vector3.Normalize(refFoot!.WorldPosition - refLower.WorldPosition);
            }

            Quaternion upperSwingQ = SourceMath.CreateFromToRotation(upperDir, targetUpperDir);
            Matrix4x4 upperDeltaRot = Matrix4x4.CreateFromQuaternion(upperSwingQ);
            Vector3 upperTargetPos = upperOrigPos;

            deltas[upperIdx] = ComputeRigidDeltaFromRotation(upperDeltaRot, upperOrigPos, upperTargetPos);
            retargetedBones.Add(upperIdx);

            if (!hasRefFoot || refFoot is null)
                return;

            Vector3 lowerTargetPos = upperTargetPos + Vector3.TransformNormal(lowerOrigPos - upperOrigPos, upperDeltaRot);

            if (!hasValidLower)
            {
                deltas[lowerIdx] = ComputeRigidDeltaFromRotation(upperDeltaRot, lowerOrigPos, lowerTargetPos);
                retargetedBones.Add(lowerIdx);
                return;
            }

            // 2. Calf swing-only alignment on top of Thigh swing to pre-bent Calf -> Foot axis
            Vector3 lowerDir = Vector3.Normalize(worldPos[footIdx] - lowerOrigPos);
            Vector3 lowerDirAfterUpper = Vector3.TransformNormal(lowerDir, upperDeltaRot);
            Quaternion lowerSwingQ = SourceMath.CreateFromToRotation(lowerDirAfterUpper, targetLowerDir);
            Matrix4x4 lowerDeltaRot = upperDeltaRot * Matrix4x4.CreateFromQuaternion(lowerSwingQ);

            deltas[lowerIdx] = ComputeRigidDeltaFromRotation(lowerDeltaRot, lowerOrigPos, lowerTargetPos);
            retargetedBones.Add(lowerIdx);

            // 3. Foot grounding orientation: preserve natural modeled shoe/heel slope if already roughly level,
            //    or align to ReferenceSkeleton Foot -> Toe0 if the source foot was tucked/animated steeply.
            Vector3 footOrigPos = worldPos[footIdx];
            Vector3 footTargetPos = lowerTargetPos + Vector3.TransformNormal(footOrigPos - lowerOrigPos, lowerDeltaRot);
            Matrix4x4 footDeltaRot = lowerDeltaRot;

            if (roleToBone.TryGetValue(toeRole, out int toeIdx) &&
                Vector3.DistanceSquared(worldPos[toeIdx], footOrigPos) > 1e-5f &&
                refByName.TryGetValue(sidePrefix + "Toe0", out var refToe) &&
                Vector3.DistanceSquared(refToe.WorldPosition, refFoot.WorldPosition) > 1e-5f)
            {
                Vector3 footOrigDir = Vector3.Normalize(worldPos[toeIdx] - footOrigPos);
                Vector3 refFootDir = Vector3.Normalize(refToe.WorldPosition - refFoot.WorldPosition);
                // If original foot was already reasonably aligned with standing ground (<35 deg from ref), preserve its modeled angle;
                // otherwise swing it cleanly to refFootDir so tucked/kneeling feet land flat on the floor.
                Vector3 footTargetDir = Vector3.Dot(footOrigDir, refFootDir) >= 0.82f ? footOrigDir : refFootDir;
                Vector3 footDirAfterLower = Vector3.TransformNormal(footOrigDir, lowerDeltaRot);
                Quaternion footSwingQ = SourceMath.CreateFromToRotation(footDirAfterLower, footTargetDir);
                footDeltaRot = lowerDeltaRot * Matrix4x4.CreateFromQuaternion(footSwingQ);
            }

            deltas[footIdx] = ComputeRigidDeltaFromRotation(footDeltaRot, footOrigPos, footTargetPos);
            retargetedBones.Add(footIdx);
        }

        void RetargetArmChain(bool isLeft)
        {
            HumanoidBone upperRole = isLeft ? HumanoidBone.LeftUpperArm : HumanoidBone.RightUpperArm;
            HumanoidBone lowerRole = isLeft ? HumanoidBone.LeftLowerArm : HumanoidBone.RightLowerArm;
            HumanoidBone handRole = isLeft ? HumanoidBone.LeftHand : HumanoidBone.RightHand;

            string sidePrefix = isLeft ? "ValveBiped.Bip01_L_" : "ValveBiped.Bip01_R_";
            if (!roleToBone.TryGetValue(upperRole, out int upperIdx)) return;
            if (!refByName.TryGetValue(sidePrefix + "UpperArm", out var refUpper)) return;

            Vector3 upperOrigPos = worldPos[upperIdx];
            bool pivotInBounds = !hasEnvelope || (
                upperOrigPos.X >= meshMin.X - envelopeMargin && upperOrigPos.X <= meshMax.X + envelopeMargin &&
                upperOrigPos.Z >= meshMin.Z - envelopeMargin && upperOrigPos.Z <= meshMax.Z + envelopeMargin);
            if (!pivotInBounds)
            {
                warnings?.Add($"Skipped {(isLeft ? "LeftUpperArm" : "RightUpperArm")} retarget because bone pivot ({upperOrigPos.X:F1}, {upperOrigPos.Z:F1}) fell outside mesh envelope.");
                return;
            }

            float userFoldRad = Math.Clamp(userArmFoldAngleDeg, -35.0f, 35.0f) * SourceMath.DegToRad;
            Matrix4x4 userFoldRot = MathF.Abs(userFoldRad) > 1e-5f
                ? Matrix4x4.CreateRotationY(isLeft ? userFoldRad : -userFoldRad)
                : Matrix4x4.Identity;

            bool hasLower = roleToBone.TryGetValue(lowerRole, out int lowerIdx);
            bool hasHand = roleToBone.TryGetValue(handRole, out int handIdx);

            // 1. UpperArm swing-only minimum-arc rotation (avoids artificial arm roll twist that flips sleeves / weapon_bone)
            Vector3 upperDir = hasLower && Vector3.DistanceSquared(worldPos[lowerIdx], upperOrigPos) > 1e-5f
                ? Vector3.Normalize(worldPos[lowerIdx] - upperOrigPos)
                : (isLeft ? Vector3.UnitX : -Vector3.UnitX);
            Matrix4x4 refUpperRot = SourceMath.ExtractRotationMatrix(refUpper.WorldMatrix) * userFoldRot;
            Vector3 targetUpperDir = new(refUpperRot.M11, refUpperRot.M12, refUpperRot.M13);
            if (hasLower && refByName.TryGetValue(sidePrefix + "Forearm", out var refLowerForDir) &&
                Vector3.DistanceSquared(refLowerForDir.WorldPosition, refUpper.WorldPosition) > 1e-5f)
            {
                targetUpperDir = Vector3.Normalize(Vector3.TransformNormal(
                    refLowerForDir.WorldPosition - refUpper.WorldPosition, userFoldRot));
            }
            Quaternion upperSwingQ = SourceMath.CreateFromToRotation(upperDir, targetUpperDir);
            Matrix4x4 upperDeltaRot = Matrix4x4.CreateFromQuaternion(upperSwingQ);
            Vector3 upperTargetPos = upperOrigPos;

            deltas[upperIdx] = ComputeRigidDeltaFromRotation(upperDeltaRot, upperOrigPos, upperTargetPos);
            retargetedBones.Add(upperIdx);

            if (!hasLower || !refByName.TryGetValue(sidePrefix + "Forearm", out var refLower))
                return;

            // 2. Forearm swing-only minimum-arc rotation on top of UpperArm swing
            Vector3 lowerOrigPos = worldPos[lowerIdx];
            Vector3 lowerDir = hasHand && Vector3.DistanceSquared(worldPos[handIdx], lowerOrigPos) > 1e-5f
                ? Vector3.Normalize(worldPos[handIdx] - lowerOrigPos)
                : upperDir;
            Matrix4x4 refLowerRot = SourceMath.ExtractRotationMatrix(refLower.WorldMatrix) * userFoldRot;
            Vector3 targetLowerDir = new(refLowerRot.M11, refLowerRot.M12, refLowerRot.M13);
            if (hasHand && refByName.TryGetValue(sidePrefix + "Hand", out var refHandForDir) &&
                Vector3.DistanceSquared(refHandForDir.WorldPosition, refLower.WorldPosition) > 1e-5f)
            {
                targetLowerDir = Vector3.Normalize(Vector3.TransformNormal(
                    refHandForDir.WorldPosition - refLower.WorldPosition, userFoldRot));
            }
            Vector3 lowerDirAfterUpper = Vector3.TransformNormal(lowerDir, upperDeltaRot);
            Quaternion lowerSwingQ = SourceMath.CreateFromToRotation(lowerDirAfterUpper, targetLowerDir);
            Matrix4x4 lowerDeltaRot = upperDeltaRot * Matrix4x4.CreateFromQuaternion(lowerSwingQ);
            Vector3 lowerTargetPos = upperTargetPos + Vector3.TransformNormal(lowerOrigPos - upperOrigPos, upperDeltaRot);

            deltas[lowerIdx] = ComputeRigidDeltaFromRotation(lowerDeltaRot, lowerOrigPos, lowerTargetPos);
            retargetedBones.Add(lowerIdx);

            if (!hasHand || !refByName.TryGetValue(sidePrefix + "Hand", out var refHand))
                return;

            // 3. Hand anatomical basis (+X along wrist -> middle/avg finger knuckle, +Z across knuckles matching ValveBiped palm orientation)
            Vector3 handOrigPos = worldPos[handIdx];
            HumanoidBone idxRole = isLeft ? HumanoidBone.LeftIndexProximal : HumanoidBone.RightIndexProximal;
            HumanoidBone midRole = isLeft ? HumanoidBone.LeftMiddleProximal : HumanoidBone.RightMiddleProximal;
            HumanoidBone ringRole = isLeft ? HumanoidBone.LeftRingProximal : HumanoidBone.RightRingProximal;
            HumanoidBone pinkyRole = isLeft ? HumanoidBone.LeftLittleProximal : HumanoidBone.RightLittleProximal;

            bool hasIndex = roleToBone.TryGetValue(idxRole, out int idxBone);
            bool hasMid = roleToBone.TryGetValue(midRole, out int midBone);
            bool hasRing = roleToBone.TryGetValue(ringRole, out int ringBone);
            bool hasPinky = roleToBone.TryGetValue(pinkyRole, out int pinkyBone);

            Vector3 handX = lowerDir;
            if (hasMid && Vector3.DistanceSquared(worldPos[midBone], handOrigPos) > 1e-5f)
            {
                handX = Vector3.Normalize(worldPos[midBone] - handOrigPos);
            }
            else
            {
                Vector3 knuckleAvg = Vector3.Zero;
                int kCount = 0;
                if (hasIndex) { knuckleAvg += worldPos[idxBone]; kCount++; }
                if (hasRing) { knuckleAvg += worldPos[ringBone]; kCount++; }
                if (hasPinky) { knuckleAvg += worldPos[pinkyBone]; kCount++; }
                if (kCount > 0)
                {
                    Vector3 diff = (knuckleAvg / kCount) - handOrigPos;
                    if (diff.LengthSquared() > 1e-5f) handX = Vector3.Normalize(diff);
                }
            }

            // ValveBiped Left Hand +Z points pinky -> index; Right Hand +Z points index -> pinky
            Vector3 handZHint = isLeft ? -Vector3.UnitY : Vector3.UnitY;
            if (hasIndex && hasPinky && Vector3.DistanceSquared(worldPos[idxBone], worldPos[pinkyBone]) > 1e-5f)
            {
                handZHint = isLeft ? (worldPos[idxBone] - worldPos[pinkyBone]) : (worldPos[pinkyBone] - worldPos[idxBone]);
            }
            else if (hasIndex && hasRing && Vector3.DistanceSquared(worldPos[idxBone], worldPos[ringBone]) > 1e-5f)
            {
                handZHint = isLeft ? (worldPos[idxBone] - worldPos[ringBone]) : (worldPos[ringBone] - worldPos[idxBone]);
            }
            else if (hasIndex && hasMid && Vector3.DistanceSquared(worldPos[idxBone], worldPos[midBone]) > 1e-5f)
            {
                handZHint = isLeft ? (worldPos[idxBone] - worldPos[midBone]) : (worldPos[midBone] - worldPos[idxBone]);
            }

            Matrix4x4 handOrigRot = SourceMath.BuildBasisFromXAndZHint(handX, handZHint);
            Matrix4x4 handTargetRot = SourceMath.ExtractRotationMatrix(refHand.WorldMatrix) * userFoldRot;
            Vector3 handTargetPos = lowerTargetPos + Vector3.TransformNormal(handOrigPos - lowerOrigPos, lowerDeltaRot);

            deltas[handIdx] = ComputeRigidDelta(handOrigRot, handOrigPos, handTargetRot, handTargetPos);
            retargetedBones.Add(handIdx);

            Vector3 handOrigY = new(handOrigRot.M21, handOrigRot.M22, handOrigRot.M23);
            Vector3 handOrigZ = new(handOrigRot.M31, handOrigRot.M32, handOrigRot.M33);

            // 4. All 5 fingers (15 phalanges per hand, 30 total) retargeted top-down to reference natural half-grip curl
            (HumanoidBone P0, HumanoidBone P1, HumanoidBone P2, string ValvePrefix, bool IsThumb)[] fingerChains = isLeft
                ? [
                    (HumanoidBone.LeftThumbProximal, HumanoidBone.LeftThumbIntermediate, HumanoidBone.LeftThumbDistal, "Finger0", true),
                    (HumanoidBone.LeftIndexProximal, HumanoidBone.LeftIndexIntermediate, HumanoidBone.LeftIndexDistal, "Finger1", false),
                    (HumanoidBone.LeftMiddleProximal, HumanoidBone.LeftMiddleIntermediate, HumanoidBone.LeftMiddleDistal, "Finger2", false),
                    (HumanoidBone.LeftRingProximal, HumanoidBone.LeftRingIntermediate, HumanoidBone.LeftRingDistal, "Finger3", false),
                    (HumanoidBone.LeftLittleProximal, HumanoidBone.LeftLittleIntermediate, HumanoidBone.LeftLittleDistal, "Finger4", false)
                ]
                : [
                    (HumanoidBone.RightThumbProximal, HumanoidBone.RightThumbIntermediate, HumanoidBone.RightThumbDistal, "Finger0", true),
                    (HumanoidBone.RightIndexProximal, HumanoidBone.RightIndexIntermediate, HumanoidBone.RightIndexDistal, "Finger1", false),
                    (HumanoidBone.RightMiddleProximal, HumanoidBone.RightMiddleIntermediate, HumanoidBone.RightMiddleDistal, "Finger2", false),
                    (HumanoidBone.RightRingProximal, HumanoidBone.RightRingIntermediate, HumanoidBone.RightRingDistal, "Finger3", false),
                    (HumanoidBone.RightLittleProximal, HumanoidBone.RightLittleIntermediate, HumanoidBone.RightLittleDistal, "Finger4", false)
                ];

            foreach (var fc in fingerChains)
            {
                HumanoidBone[] roles = [fc.P0, fc.P1, fc.P2];
                string[] valveNames = [sidePrefix + fc.ValvePrefix, sidePrefix + fc.ValvePrefix + "1", sidePrefix + fc.ValvePrefix + "2"];

                Matrix4x4 parentOrigRot = handOrigRot;
                Vector3 parentOrigPos = handOrigPos;
                Matrix4x4 parentTargetRot = handTargetRot;
                Vector3 parentTargetPos = handTargetPos;
                Vector3 zHint = fc.IsThumb ? (isLeft ? -handOrigY : handOrigY) : handOrigZ;
                Vector3 prevX = handX;

                for (int j = 0; j < 3; j++)
                {
                    if (!roleToBone.TryGetValue(roles[j], out int fIdx)) break;
                    if (!refByName.TryGetValue(valveNames[j], out var refFinger)) break;

                    Vector3 fOrigPos = worldPos[fIdx];
                    Vector3 fX = prevX;

                    if (j + 1 < 3 && roleToBone.TryGetValue(roles[j + 1], out int nextIdx) &&
                        Vector3.DistanceSquared(worldPos[nextIdx], fOrigPos) > 1e-6f)
                    {
                        fX = Vector3.Normalize(worldPos[nextIdx] - fOrigPos);
                    }
                    else if (j == 2 && childrenMap.TryGetValue(fIdx, out var tipKids) && tipKids.Count > 0 &&
                             Vector3.DistanceSquared(worldPos[tipKids[0]], fOrigPos) > 1e-6f)
                    {
                        fX = Vector3.Normalize(worldPos[tipKids[0]] - fOrigPos);
                    }
                    else if (j == 0 && fc.IsThumb && Vector3.DistanceSquared(fOrigPos, handOrigPos) > 1e-6f)
                    {
                        fX = Vector3.Normalize(fOrigPos - handOrigPos);
                    }

                    Matrix4x4 fOrigRot = SourceMath.BuildBasisFromXAndZHint(fX, zHint);
                    Matrix4x4 fTargetRot = SourceMath.ExtractRotationMatrix(refFinger.WorldMatrix) * userFoldRot;
                    Vector3 fLocalInParent = Vector3.TransformNormal(fOrigPos - parentOrigPos, Matrix4x4.Transpose(parentOrigRot));
                    Vector3 fTargetPos = parentTargetPos + Vector3.TransformNormal(fLocalInParent, parentTargetRot);

                    deltas[fIdx] = ComputeRigidDelta(fOrigRot, fOrigPos, fTargetRot, fTargetPos);
                    retargetedBones.Add(fIdx);

                    parentOrigRot = fOrigRot;
                    parentOrigPos = fOrigPos;
                    parentTargetRot = fTargetRot;
                    parentTargetPos = fTargetPos;
                    zHint = new Vector3(fOrigRot.M31, fOrigRot.M32, fOrigRot.M33);
                    prevX = fX;
                }
            }
        }
    }

    private static Matrix4x4 ComputeRigidDelta(
        Matrix4x4 origRot,
        Vector3 origPos,
        Matrix4x4 targetRot,
        Vector3 targetPos)
    {
        // M = B_orig^-1 * B_target in row-vector convention:
        // R_delta = R_orig^T * R_target
        // t_delta = targetPos - origPos * R_delta
        Matrix4x4 rDelta = Matrix4x4.Transpose(origRot) * targetRot;
        return ComputeRigidDeltaFromRotation(rDelta, origPos, targetPos);
    }

    private static Matrix4x4 ComputeRigidDeltaFromRotation(
        Matrix4x4 rDelta,
        Vector3 origPos,
        Vector3 targetPos)
    {
        Vector3 rotatedOrig = Vector3.TransformNormal(origPos, rDelta);
        rDelta.M41 = targetPos.X - rotatedOrig.X;
        rDelta.M42 = targetPos.Y - rotatedOrig.Y;
        rDelta.M43 = targetPos.Z - rotatedOrig.Z;
        rDelta.M44 = 1.0f;
        return rDelta;
    }

    private static bool IsNearIdentityMatrix(Matrix4x4 m)
    {
        return MathF.Abs(m.M11 - 1f) < 1e-4f && MathF.Abs(m.M22 - 1f) < 1e-4f && MathF.Abs(m.M33 - 1f) < 1e-4f &&
               MathF.Abs(m.M12) < 1e-4f && MathF.Abs(m.M13) < 1e-4f &&
               MathF.Abs(m.M21) < 1e-4f && MathF.Abs(m.M23) < 1e-4f &&
               MathF.Abs(m.M31) < 1e-4f && MathF.Abs(m.M32) < 1e-4f &&
               MathF.Abs(m.M41) < 1e-4f && MathF.Abs(m.M42) < 1e-4f && MathF.Abs(m.M43) < 1e-4f;
    }

    private static Quaternion MaskConstraintRotationAxes(Quaternion q, bool affectsX, bool affectsY, bool affectsZ)
    {
        if (q.W < 0f) q = Quaternion.Negate(q);
        Vector3 imag = new(q.X, q.Y, q.Z);
        float sinHalf = imag.Length();
        if (sinHalf < 1e-6f) return Quaternion.Identity;

        float angle = 2f * MathF.Atan2(sinHalf, Math.Clamp(q.W, -1f, 1f));
        Vector3 rotVec = (imag / sinHalf) * angle;

        // Unity (X right, Y up, Z forward) -> Source (X right/left, Y forward, Z up)
        float sx = affectsX ? rotVec.X : 0f;
        float sy = affectsZ ? rotVec.Y : 0f;
        float sz = affectsY ? rotVec.Z : 0f;
        Vector3 masked = new(sx, sy, sz);
        float maskedAngle = masked.Length();
        if (maskedAngle < 1e-6f) return Quaternion.Identity;
        return Quaternion.CreateFromAxisAngle(masked / maskedAngle, maskedAngle);
    }

    /// <summary>
    /// General geometric virtual limb driver binding (zero hardcoded asset/bone names).
    /// Detects:
    /// - Rule A: Co-located limb siblings (e.g. TwistCancel / Sode / Sleeve / Roll bones parented to Shoulder
    ///   at the UpperArm pivot, or parented to UpperArm at the LowerArm pivot) whose geometry extends along the limb.
    /// - Rule B: Unmerged parallel outfit limb chains (e.g. separate jacket arm armature parented under Chest/Hips)
    ///   whose pivot and child bone / weighted vertex span align tightly with a core humanoid limb segment.
    /// Returns a map: nonCoreBoneIdx -> targetCoreHumanoidBoneIdx.
    /// </summary>
    internal static Dictionary<int, int> BuildVirtualLimbDriverMap(
        AvatarScene scene,
        IReadOnlyDictionary<HumanoidBone, int> roleToBone)
    {
        var result = new Dictionary<int, int>();
        var bestDistBySrc = new Dictionary<int, float>();
        int boneCount = scene.Bones.Count;
        if (boneCount == 0 || roleToBone.Count == 0)
            return result;

        var coreBoneSet = new HashSet<int>();
        var childrenMap = new Dictionary<int, List<int>>(boneCount);
        var bonePos = new Vector3[boneCount];
        for (int i = 0; i < boneCount; i++)
        {
            var b = scene.Bones[i];
            bonePos[i] = b.WorldMatrix.Translation;
            if (b.HumanoidRole != HumanoidBone.None)
                coreBoneSet.Add(i);

            if (b.ParentIndex >= 0 && b.ParentIndex < boneCount)
            {
                if (!childrenMap.TryGetValue(b.ParentIndex, out var list))
                {
                    list = [];
                    childrenMap[b.ParentIndex] = list;
                }
                list.Add(i);
            }
        }

        // Accumulate per-bone skin-weighted vertex centroids in scene bind-pose meters
        var boneWeightSum = new double[boneCount];
        var boneWeightedPosSum = new Vector3[boneCount];
        Span<(int Bone, float Weight)> weightPairs = stackalloc (int, float)[4];
        foreach (var part in scene.MeshParts)
        {
            for (int v = 0; v < part.Vertices.Count; v++)
            {
                var vert = part.Vertices[v];
                vert.Weights.GetPairs(weightPairs);
                for (int k = 0; k < 4; k++)
                {
                    int bIdx = weightPairs[k].Bone;
                    float w = weightPairs[k].Weight;
                    if (bIdx >= 0 && bIdx < boneCount && w > 1e-5f)
                    {
                        boneWeightSum[bIdx] += w;
                        boneWeightedPosSum[bIdx] += vert.Position * w;
                    }
                }
            }
        }

        bool TryGetBoneGeometryCentroid(int boneIdx, out Vector3 centroid, out bool hasOwnVertexWeight)
        {
            if (boneWeightSum[boneIdx] > 1e-4)
            {
                centroid = boneWeightedPosSum[boneIdx] / (float)boneWeightSum[boneIdx];
                hasOwnVertexWeight = true;
                return true;
            }

            hasOwnVertexWeight = false;

            // Fall back to non-core subtree weighted vertex centroid or child bone centroid
            double subWeight = 0;
            Vector3 subPos = Vector3.Zero;
            var stack = new Stack<int>();
            if (childrenMap.TryGetValue(boneIdx, out var directKids))
            {
                foreach (int k in directKids)
                {
                    if (!coreBoneSet.Contains(k))
                        stack.Push(k);
                }
            }
            while (stack.Count > 0)
            {
                int cur = stack.Pop();
                if (boneWeightSum[cur] > 1e-4)
                {
                    subWeight += boneWeightSum[cur];
                    subPos += boneWeightedPosSum[cur];
                }
                if (childrenMap.TryGetValue(cur, out var ck))
                {
                    foreach (int k in ck)
                    {
                        if (!coreBoneSet.Contains(k))
                            stack.Push(k);
                    }
                }
            }

            if (subWeight > 1e-4)
            {
                centroid = subPos / (float)subWeight;
                return true;
            }

            if (childrenMap.TryGetValue(boneIdx, out var kids) && kids.Count > 0)
            {
                Vector3 childSum = Vector3.Zero;
                int count = 0;
                foreach (int k in kids)
                {
                    if (coreBoneSet.Contains(k)) continue;
                    childSum += bonePos[k];
                    count++;
                }
                if (count > 0)
                {
                    centroid = childSum / count;
                    return true;
                }
            }

            centroid = bonePos[boneIdx];
            return false;
        }

        bool IsDescendantOrSelf(int boneIdx, int ancestorIdx)
        {
            int cur = boneIdx;
            int guard = 0;
            while (cur >= 0 && cur < boneCount && guard++ < boneCount)
            {
                if (cur == ancestorIdx) return true;
                cur = scene.Bones[cur].ParentIndex;
            }
            return false;
        }

        float torsoMidX = 0f;
        if (roleToBone.TryGetValue(HumanoidBone.Hips, out int hipsIdx))
            torsoMidX = bonePos[hipsIdx].X;
        else if (roleToBone.TryGetValue(HumanoidBone.Chest, out int chestIdx))
            torsoMidX = bonePos[chestIdx].X;
        else if (roleToBone.TryGetValue(HumanoidBone.Spine, out int spineIdx))
            torsoMidX = bonePos[spineIdx].X;

        var segments = new List<(int ParentIdx, int CoreIdx, Vector3 DistalPos, int DistalIdx, bool IsArm)>(10);

        void TryAddSegment(HumanoidBone parentRole, HumanoidBone coreRole, HumanoidBone distalRole, bool isArm)
        {
            if (!roleToBone.TryGetValue(coreRole, out int coreIdx)) return;
            if (!roleToBone.TryGetValue(distalRole, out int distalIdx)) return;

            int parentIdx = roleToBone.TryGetValue(parentRole, out int pIdx)
                ? pIdx
                : scene.Bones[coreIdx].ParentIndex;
            segments.Add((parentIdx, coreIdx, bonePos[distalIdx], distalIdx, isArm));
        }

        void TryAddHandSegment(bool isLeft)
        {
            HumanoidBone lowerRole = isLeft ? HumanoidBone.LeftLowerArm : HumanoidBone.RightLowerArm;
            HumanoidBone handRole = isLeft ? HumanoidBone.LeftHand : HumanoidBone.RightHand;
            if (!roleToBone.TryGetValue(handRole, out int handIdx)) return;

            int parentIdx = roleToBone.TryGetValue(lowerRole, out int lIdx)
                ? lIdx
                : scene.Bones[handIdx].ParentIndex;

            Vector3 handPos = bonePos[handIdx];
            Vector3 distalPos = Vector3.Zero;
            HumanoidBone midRole = isLeft ? HumanoidBone.LeftMiddleProximal : HumanoidBone.RightMiddleProximal;
            if (roleToBone.TryGetValue(midRole, out int midIdx) &&
                Vector3.DistanceSquared(bonePos[midIdx], handPos) > 1e-5f)
            {
                distalPos = bonePos[midIdx];
            }
            else
            {
                HumanoidBone[] fingers = isLeft
                    ? [HumanoidBone.LeftIndexProximal, HumanoidBone.LeftRingProximal, HumanoidBone.LeftLittleProximal]
                    : [HumanoidBone.RightIndexProximal, HumanoidBone.RightRingProximal, HumanoidBone.RightLittleProximal];
                Vector3 sum = Vector3.Zero;
                int cnt = 0;
                foreach (var fr in fingers)
                {
                    if (roleToBone.TryGetValue(fr, out int fIdx))
                    {
                        sum += bonePos[fIdx];
                        cnt++;
                    }
                }
                if (cnt > 0)
                    distalPos = sum / cnt;
                else if (parentIdx >= 0 && Vector3.DistanceSquared(handPos, bonePos[parentIdx]) > 1e-5f)
                    distalPos = handPos + Vector3.Normalize(handPos - bonePos[parentIdx]) * 0.08f;
                else
                    return;
            }

            segments.Add((parentIdx, handIdx, distalPos, -1, true));
        }

        TryAddSegment(HumanoidBone.LeftShoulder, HumanoidBone.LeftUpperArm, HumanoidBone.LeftLowerArm, isArm: true);
        TryAddSegment(HumanoidBone.LeftUpperArm, HumanoidBone.LeftLowerArm, HumanoidBone.LeftHand, isArm: true);
        TryAddHandSegment(isLeft: true);
        TryAddSegment(HumanoidBone.RightShoulder, HumanoidBone.RightUpperArm, HumanoidBone.RightLowerArm, isArm: true);
        TryAddSegment(HumanoidBone.RightUpperArm, HumanoidBone.RightLowerArm, HumanoidBone.RightHand, isArm: true);
        TryAddHandSegment(isLeft: false);
        TryAddSegment(HumanoidBone.Hips, HumanoidBone.LeftUpperLeg, HumanoidBone.LeftLowerLeg, isArm: false);
        TryAddSegment(HumanoidBone.LeftUpperLeg, HumanoidBone.LeftLowerLeg, HumanoidBone.LeftFoot, isArm: false);
        TryAddSegment(HumanoidBone.Hips, HumanoidBone.RightUpperLeg, HumanoidBone.RightLowerLeg, isArm: false);
        TryAddSegment(HumanoidBone.RightUpperLeg, HumanoidBone.RightLowerLeg, HumanoidBone.RightFoot, isArm: false);

        void RecordMapping(int srcBone, int driverCore, float dist)
        {
            if (!bestDistBySrc.TryGetValue(srcBone, out float prevDist) || dist < prevDist)
            {
                result[srcBone] = driverCore;
                bestDistBySrc[srcBone] = dist;
            }
        }

        // Rule A: Co-located limb sibling (TwistCancel / Sode / Sleeve / Roll)
        foreach (var seg in segments)
        {
            if (seg.ParentIdx < 0) continue;
            Vector3 cPos = bonePos[seg.CoreIdx];
            Vector3 pPos = bonePos[seg.ParentIdx];
            Vector3 limbVec = seg.DistalPos - cPos;
            float limbLen = limbVec.Length();
            if (limbLen < 0.02f) continue;
            Vector3 limbDir = limbVec / limbLen;
            float maxCoLocDist = MathF.Max(0.018f, limbLen * 0.10f);

            for (int b = 0; b < boneCount; b++)
            {
                if (coreBoneSet.Contains(b)) continue;
                if (IsDescendantOrSelf(b, seg.CoreIdx)) continue;

                int bParent = scene.Bones[b].ParentIndex;
                bool underP = bParent == seg.ParentIdx;
                if (!underP && bParent >= 0 && !coreBoneSet.Contains(bParent) &&
                    scene.Bones[bParent].ParentIndex == seg.ParentIdx)
                {
                    Vector3 bpPos = bonePos[bParent];
                    if (Vector3.Distance(bpPos, pPos) <= 0.015f || Vector3.Distance(bpPos, cPos) <= 0.015f)
                        underP = true;
                }
                if (!underP) continue;

                Vector3 bPos = bonePos[b];
                float dist = Vector3.Distance(bPos, cPos);
                if (dist > maxCoLocDist) continue;

                if (!TryGetBoneGeometryCentroid(b, out Vector3 centroid, out _))
                    continue;

                Vector3 relCentroid = centroid - cPos;
                float proj = Vector3.Dot(relCentroid, limbDir);
                if (proj <= limbLen * 0.08f)
                    continue;

                // Reject downward-hanging torso/collar geometry on horizontal arm segments
                float relLen = relCentroid.Length();
                if (seg.IsArm && MathF.Abs(limbDir.Y) < 0.65f && relLen > 1e-4f)
                {
                    float cosAlign = proj / relLen;
                    if (cosAlign < 0.30f)
                        continue;
                }

                RecordMapping(b, seg.CoreIdx, dist);
            }
        }

        // Rule B: Unmerged parallel outfit limb chains (under Chest / Spine / Hips / Armature / root)
        foreach (var seg in segments)
        {
            if (seg.DistalIdx < 0) continue; // Only concrete limb segments (UpperArm/LowerArm/UpperLeg/LowerLeg)
            Vector3 cPos = bonePos[seg.CoreIdx];
            Vector3 limbVec = seg.DistalPos - cPos;
            float limbLen = limbVec.Length();
            if (limbLen < 0.04f) continue;
            Vector3 limbDir = limbVec / limbLen;
            float maxPivotDist = MathF.Max(0.032f, limbLen * 0.16f);
            float maxDistalDist = MathF.Max(0.045f, limbLen * 0.22f);
            float coreSideX = cPos.X - torsoMidX;

            for (int b = 0; b < boneCount; b++)
            {
                if (coreBoneSet.Contains(b) || result.ContainsKey(b)) continue;
                if (IsDescendantOrSelf(b, seg.CoreIdx) || IsDescendantOrSelf(seg.CoreIdx, b)) continue;

                Vector3 bPos = bonePos[b];
                float dist = Vector3.Distance(bPos, cPos);
                if (dist > maxPivotDist) continue;

                // Strict same L/R hemisphere guard
                if (MathF.Abs(coreSideX) > 0.02f && (bPos.X - torsoMidX) * coreSideX <= 0f)
                    continue;

                bool matchedByChild = false;
                if (childrenMap.TryGetValue(b, out var kids))
                {
                    foreach (int bChild in kids)
                    {
                        if (coreBoneSet.Contains(bChild)) continue;
                        Vector3 childPos = bonePos[bChild];
                        Vector3 childVec = childPos - bPos;
                        float childLen = childVec.Length();
                        if (childLen < limbLen * 0.35f) continue;

                        float cosChild = Vector3.Dot(childVec / childLen, limbDir);
                        float distalErr = Vector3.Distance(childPos, seg.DistalPos);
                        if (cosChild >= 0.70f && distalErr <= maxDistalDist)
                        {
                            matchedByChild = true;
                            RecordMapping(b, seg.CoreIdx, dist);
                            // Also bind terminal child (e.g. outfit hand/foot) if it isn't core or already mapped
                            if (!result.ContainsKey(bChild) &&
                                (seg.DistalIdx >= 0 &&
                                 (scene.Bones[seg.DistalIdx].HumanoidRole == HumanoidBone.LeftHand ||
                                  scene.Bones[seg.DistalIdx].HumanoidRole == HumanoidBone.RightHand ||
                                  scene.Bones[seg.DistalIdx].HumanoidRole == HumanoidBone.LeftFoot ||
                                  scene.Bones[seg.DistalIdx].HumanoidRole == HumanoidBone.RightFoot)))
                            {
                                RecordMapping(bChild, seg.DistalIdx, distalErr);
                            }
                            break;
                        }
                    }
                }

                if (matchedByChild)
                    continue;

                // Single-bone parallel sleeve check via weighted vertex span alignment (strictly rejecting -Y torso/skirt/collar)
                if (boneWeightSum[b] > 1e-4 && TryGetBoneGeometryCentroid(b, out Vector3 vCentroid, out bool hasOwn) && hasOwn)
                {
                    Vector3 vOff = vCentroid - bPos;
                    float vLen = vOff.Length();
                    if (vLen > limbLen * 0.12f)
                    {
                        float cosVert = Vector3.Dot(vOff / vLen, limbDir);
                        bool downwardTorsoAmbiguity = seg.IsArm && MathF.Abs(limbDir.Y) < 0.65f && vOff.Y < -vLen * 0.65f;
                        if (cosVert >= 0.75f && !downwardTorsoAmbiguity)
                        {
                            RecordMapping(b, seg.CoreIdx, dist);
                        }
                    }
                }
            }
        }

        int ResolveCoreDriver(int srcIdx)
        {
            int cur = srcIdx;
            int guard = 0;
            while (cur >= 0 && cur < boneCount && guard++ < boneCount)
            {
                if (coreBoneSet.Contains(cur))
                    return cur;
                if (result.TryGetValue(cur, out int vDrv))
                    cur = vDrv;
                else
                    cur = scene.Bones[cur].ParentIndex;
            }
            return -1;
        }

        // Rule C: Cross-hierarchy Constraint Reparenting (first-principles ground truth from Unity/VRC Constraints).
        // Active Parent / Position constraints (GlobalWeight > 0.5, primary source Weight > 0.5) reparent non-core
        // props/accessories (e.g. a head plushie or hat mounted outside the Head hierarchy) directly to the primary
        // source's ValveBiped core driver while strictly preserving world bind transforms.
        if (scene.Constraints.Count > 0)
        {
            foreach (var con in scene.Constraints)
            {
                if (con.Type is not (BoneConstraintType.Parent or BoneConstraintType.Position)) continue;
                if (con.GlobalWeight <= 0.5f || con.Sources.Count == 0) continue;
                int targetIdx = con.TargetBoneIndex;
                if (targetIdx < 0 || targetIdx >= boneCount || coreBoneSet.Contains(targetIdx)) continue;

                BoneConstraintSourceSpec? primarySrc = null;
                foreach (var src in con.Sources)
                {
                    if (src.BoneIndex < 0 || src.BoneIndex >= boneCount) continue;
                    if (src.Weight > 0.5f && (primarySrc is null || src.Weight > primarySrc.Weight))
                        primarySrc = src;
                }
                if (primarySrc is null) continue;

                int coreDriver = ResolveCoreDriver(primarySrc.BoneIndex);
                if (coreDriver < 0 || IsDescendantOrSelf(coreDriver, targetIdx)) continue;

                result[targetIdx] = coreDriver;
                bestDistBySrc[targetIdx] = 0f;
            }
        }

        // Rule D: Shoulder/Sleeve PhysBone universal arm-tracking (both InsideBounds arm colliders and
        // spatial lateral upper-arm/deltoid sleeve zone detection for off-shoulder cardigans/sheer sleeves).
        // Strictly restricted to roots under {Chest, UpperChest, L/R Shoulder, L/R UpperArm} (never Hips/Pelvis skirts!)
        // and spatially excludes central chest, collar, breast, back-ribbon, and skirt chains.
        if (scene.PhysBones.Count > 0)
        {
            var collidersById = new Dictionary<int, PhysBoneColliderSpec>(scene.PhysBoneColliders.Count * 2);
            for (int ci = 0; ci < scene.PhysBoneColliders.Count; ci++)
            {
                var col = scene.PhysBoneColliders[ci];
                collidersById[col.Index] = col;
                collidersById.TryAdd(ci, col);
            }

            int lLowerIdx = -1;
            bool hasLeftArm = roleToBone.TryGetValue(HumanoidBone.LeftUpperArm, out int lUpperIdx) &&
                              roleToBone.TryGetValue(HumanoidBone.LeftLowerArm, out lLowerIdx);
            int rLowerIdx = -1;
            bool hasRightArm = roleToBone.TryGetValue(HumanoidBone.RightUpperArm, out int rUpperIdx) &&
                               roleToBone.TryGetValue(HumanoidBone.RightLowerArm, out rLowerIdx);

            static bool TryMatchLateralUpperArmSleeveZone(
                Vector3 rootPos,
                Vector3 chainPos,
                float torsoMidX,
                int upperIdx,
                int lowerIdx,
                Vector3[] allBonePos,
                out int matchedDriverIdx)
            {
                matchedDriverIdx = -1;
                Vector3 upperPos = allBonePos[upperIdx];
                Vector3 lowerPos = allBonePos[lowerIdx];
                float sideDelta = upperPos.X - torsoMidX;
                float shoulderHalfWidth = MathF.Abs(sideDelta);
                float armLen = Vector3.Distance(upperPos, lowerPos);
                if (shoulderHalfWidth < 0.03f || armLen < 0.06f)
                    return false;

                float sideSign = sideDelta >= 0f ? 1f : -1f;
                float latRoot = (rootPos.X - torsoMidX) * sideSign;
                float latChain = (chainPos.X - torsoMidX) * sideSign;

                // Strictly exclude central chest, collar, neck/back ribbons, and breast chains
                bool laterallyOnSleeve = latRoot >= shoulderHalfWidth * 0.72f ||
                                         (latChain >= shoulderHalfWidth * 0.88f && latRoot >= shoulderHalfWidth * 0.55f);
                if (!laterallyOnSleeve)
                    return false;

                // Vertical (Y-up in bind-pose meters) & forward/back (Z) envelope around the upper-arm deltoid/cuff zone
                float minArmY = MathF.Min(upperPos.Y, lowerPos.Y);
                float maxArmY = MathF.Max(upperPos.Y, lowerPos.Y);
                if (rootPos.Y < minArmY - armLen * 0.75f || rootPos.Y > maxArmY + armLen * 0.35f)
                    return false;
                if (MathF.Abs(rootPos.Z - upperPos.Z) > armLen * 0.55f)
                    return false;

                Vector3 armVec = lowerPos - upperPos;
                float armLenSq = armVec.LengthSquared();
                if (armLenSq < 1e-6f) return false;

                float tRoot = Vector3.Dot(rootPos - upperPos, armVec) / armLenSq;
                float tChain = Vector3.Dot(chainPos - upperPos, armVec) / armLenSq;
                if (tRoot < -0.30f || tRoot > 1.15f || tChain < -0.25f || tChain > 1.25f)
                    return false;

                Vector3 projRoot = upperPos + Math.Clamp(tRoot, 0f, 1f) * armVec;
                Vector3 projChain = upperPos + Math.Clamp(tChain, 0f, 1f) * armVec;
                float perpRoot = Vector3.Distance(rootPos, projRoot);
                float perpChain = Vector3.Distance(chainPos, projChain);
                if (perpRoot > armLen * 0.60f || perpChain > armLen * 0.70f)
                    return false;

                matchedDriverIdx = tChain > 0.68f ? lowerIdx : upperIdx;
                return true;
            }

            foreach (var pb in scene.PhysBones)
            {
                int rootIdx = pb.RootBoneIndex;
                if (rootIdx < 0 || rootIdx >= boneCount || coreBoneSet.Contains(rootIdx) || result.ContainsKey(rootIdx)) continue;

                int rootCoreIdx = ResolveNearestCoreAncestor(scene, rootIdx, coreBoneSet);
                if (rootCoreIdx < 0) continue;
                HumanoidBone rootCoreRole = scene.Bones[rootCoreIdx].HumanoidRole;
                if (!IsRuleDEligibleRootCoreRole(rootCoreRole)) continue;

                int bestDriverCore = -1;
                float bestDriverDist = float.PositiveInfinity;

                // Priority 1: Explicit InsideBounds == true arm collider
                if (pb.ColliderIndices.Count > 0 && collidersById.Count > 0)
                {
                    foreach (int colId in pb.ColliderIndices)
                    {
                        if (!collidersById.TryGetValue(colId, out var col)) continue;
                        if (!col.InsideBounds) continue;

                        int colCoreIdx = ResolveColliderCoreBone(scene, col, roleToBone, coreBoneSet);
                        if (colCoreIdx < 0 || colCoreIdx == rootCoreIdx) continue;
                        HumanoidBone colCoreRole = scene.Bones[colCoreIdx].HumanoidRole;
                        if (!IsRuleDCompatibleArmColliderRole(rootCoreRole, colCoreRole)) continue;
                        if (IsDescendantOrSelf(colCoreIdx, rootIdx)) continue;

                        float d = Vector3.Distance(bonePos[rootIdx], bonePos[colCoreIdx]);
                        if (d < bestDriverDist)
                        {
                            bestDriverDist = d;
                            bestDriverCore = colCoreIdx;
                        }
                    }
                }

                // Priority 2: Spatial lateral upper-arm/deltoid sleeve zone (handles off-shoulder cardigans
                // and sheer sleeves parented to Chest/UpperChest/Clavicle without an InsideBounds arm collider)
                if (bestDriverCore < 0 &&
                    rootCoreRole is HumanoidBone.Chest or HumanoidBone.UpperChest or HumanoidBone.LeftShoulder or HumanoidBone.RightShoulder)
                {
                    Vector3 rootPos = bonePos[rootIdx];
                    TryGetBoneGeometryCentroid(rootIdx, out Vector3 chainPos, out _);

                    bool tryLeft = hasLeftArm && rootCoreRole != HumanoidBone.RightShoulder;
                    bool tryRight = hasRightArm && rootCoreRole != HumanoidBone.LeftShoulder;

                    if (tryLeft &&
                        !IsDescendantOrSelf(lUpperIdx, rootIdx) &&
                        TryMatchLateralUpperArmSleeveZone(rootPos, chainPos, torsoMidX, lUpperIdx, lLowerIdx, bonePos, out int lDriver))
                    {
                        bestDriverCore = lDriver;
                    }
                    else if (tryRight &&
                             !IsDescendantOrSelf(rUpperIdx, rootIdx) &&
                             TryMatchLateralUpperArmSleeveZone(rootPos, chainPos, torsoMidX, rUpperIdx, rLowerIdx, bonePos, out int rDriver))
                    {
                        bestDriverCore = rDriver;
                    }
                }

                if (bestDriverCore >= 0)
                {
                    result[rootIdx] = bestDriverCore;
                    bestDistBySrc[rootIdx] = 0f;
                }
            }
        }

        return result;
    }

    private static int ResolveNearestCoreAncestor(AvatarScene scene, int srcIdx, HashSet<int> coreBoneSet)
    {
        int cur = scene.Bones[srcIdx].ParentIndex;
        int guard = 0;
        while (cur >= 0 && cur < scene.Bones.Count && guard++ < scene.Bones.Count)
        {
            if (coreBoneSet.Contains(cur))
                return cur;
            cur = scene.Bones[cur].ParentIndex;
        }
        return -1;
    }

    private static bool IsRuleDEligibleRootCoreRole(HumanoidBone role) => role is
        HumanoidBone.Chest or HumanoidBone.UpperChest or
        HumanoidBone.LeftShoulder or HumanoidBone.RightShoulder or
        HumanoidBone.LeftUpperArm or HumanoidBone.RightUpperArm;

    private static bool IsRuleDCompatibleArmColliderRole(HumanoidBone rootCoreRole, HumanoidBone colCoreRole)
    {
        bool colIsLeftArm = colCoreRole is HumanoidBone.LeftUpperArm or HumanoidBone.LeftLowerArm or HumanoidBone.LeftHand;
        bool colIsRightArm = colCoreRole is HumanoidBone.RightUpperArm or HumanoidBone.RightLowerArm or HumanoidBone.RightHand;
        if (!colIsLeftArm && !colIsRightArm) return false;

        return rootCoreRole switch
        {
            HumanoidBone.LeftShoulder or HumanoidBone.LeftUpperArm => colIsLeftArm,
            HumanoidBone.RightShoulder or HumanoidBone.RightUpperArm => colIsRightArm,
            HumanoidBone.Chest or HumanoidBone.UpperChest => true,
            _ => false
        };
    }

    private static int ResolveColliderCoreBone(
        AvatarScene scene,
        PhysBoneColliderSpec col,
        IReadOnlyDictionary<HumanoidBone, int> roleToBone,
        HashSet<int> coreBoneSet)
    {
        if (col.BoneIndex >= 0 && col.BoneIndex < scene.Bones.Count)
        {
            int cur = col.BoneIndex;
            int guard = 0;
            while (cur >= 0 && cur < scene.Bones.Count && guard++ < scene.Bones.Count)
            {
                if (coreBoneSet.Contains(cur))
                    return cur;
                cur = scene.Bones[cur].ParentIndex;
            }
        }
        if (col.HumanBone != HumanoidBone.None && roleToBone.TryGetValue(col.HumanBone, out int mapped))
            return mapped;
        return -1;
    }

    private static (List<SmdBone> Skeleton, int[] SrcToFinalBone, int CollapsedCount, List<string> Warnings)
        BuildProportionSkeletonAndCollapse(
            AvatarScene scene,
            List<SmdBone> refSkeleton,
            Vector3[] srcWorldPos,
            double[] srcWeightSum,
            int maxBoneCount,
            ConvertOptions options,
            float heightScale,
            bool flip180)
    {
        var warnings = new List<string>();
        var refByName = refSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        // Map ValveBiped name -> source bone index (if present on avatar)
        bool hasUpperChest = scene.Bones.Any(b => b.HumanoidRole == HumanoidBone.UpperChest);
        var valveNameToSrcIdx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var srcIdxToValveName = new Dictionary<int, string>();
        var roleToBoneForVirtual = new Dictionary<HumanoidBone, int>();
        foreach (var b in scene.Bones)
        {
            if (b.HumanoidRole == HumanoidBone.None) continue;
            roleToBoneForVirtual.TryAdd(b.HumanoidRole, b.Index);

            string? valveName = (!hasUpperChest && b.HumanoidRole == HumanoidBone.Chest)
                ? "ValveBiped.Bip01_Spine4"
                : (HumanoidToValveBiped.TryGetValue(b.HumanoidRole, out var mapped) ? mapped : null);

            if (valveName is not null && !valveNameToSrcIdx.ContainsKey(valveName))
            {
                valveNameToSrcIdx[valveName] = b.Index;
                srcIdxToValveName[b.Index] = valveName;
            }
        }

        var virtualCoreDriverBySrc = BuildVirtualLimbDriverMap(scene, roleToBoneForVirtual);

        // Pure kinematic/geometric forearm twist / ulna helper detection (zero bone-name dependency):
        // A non-core bone descending from LowerArm is mapped directly to Bip01_L/R_Ulna when:
        //   1) Not a spring bone and has no long swinging subtree (non-core subtree depth <= 1, no spring children);
        //   2) Lies collinearly along the LowerArm -> Hand segment (t in [-0.05, 0.92], perpendicular dist <= 1.2");
        //   3) Carries non-zero skinning weight.
        var allBoneChildren = new Dictionary<int, List<int>>(scene.Bones.Count);
        for (int i = 0; i < scene.Bones.Count; i++)
        {
            int p = scene.Bones[i].ParentIndex;
            if (p >= 0 && p < scene.Bones.Count)
            {
                if (!allBoneChildren.TryGetValue(p, out var list))
                {
                    list = [];
                    allBoneChildren[p] = list;
                }
                list.Add(i);
            }
        }

        // Collapse ModularAvatarScaleAdjuster zero-offset leaf "ScaleProxy" nodes into their parent bone
        // (baked scale is already captured in world vertex positions; collapsing preserves Spine Bernstein
        // subdivision, prevents Forearm/ScaleProxy at t=0 from matching Ulna, and saves bone budget).
        var constraintTargetSet = new HashSet<int>();
        foreach (var rc in scene.RotationConstraints)
        {
            if (rc.TargetBoneIndex >= 0)
                constraintTargetSet.Add(rc.TargetBoneIndex);
        }
        for (int i = scene.Bones.Count - 1; i >= 0; i--)
        {
            var b = scene.Bones[i];
            int p = b.ParentIndex;
            if (p < 0 || p >= scene.Bones.Count) continue;
            if (b.HumanoidRole != HumanoidBone.None || b.IsSpringBone) continue;
            if (allBoneChildren.ContainsKey(i) || constraintTargetSet.Contains(i)) continue;
            if (!string.Equals(b.Name, "ScaleProxy", StringComparison.Ordinal)) continue;
            if (Vector3.DistanceSquared(srcWorldPos[i], srcWorldPos[p]) > 1e-3f) continue;

            srcWeightSum[p] += srcWeightSum[i];
            srcWeightSum[i] = 0.0;
        }

        (int Depth, bool HasSpringDesc) MeasureNonCoreSubtree(int boneIdx)
        {
            if (!allBoneChildren.TryGetValue(boneIdx, out var kids))
                return (0, false);

            int maxDepth = 0;
            bool hasSpring = false;
            foreach (int k in kids)
            {
                if (srcIdxToValveName.ContainsKey(k)) continue; // Stop at core humanoid bones (e.g. Hand)
                if (scene.Bones[k].IsSpringBone) hasSpring = true;
                var (cd, cs) = MeasureNonCoreSubtree(k);
                if (1 + cd > maxDepth) maxDepth = 1 + cd;
                if (cs) hasSpring = true;
            }
            return (maxDepth, hasSpring);
        }

        int lFaSrc = -1, lHaSrc = -1, rFaSrc = -1, rHaSrc = -1;
        bool hasLeftForearmAxis =
            valveNameToSrcIdx.TryGetValue("ValveBiped.Bip01_L_Forearm", out lFaSrc) &&
            valveNameToSrcIdx.TryGetValue("ValveBiped.Bip01_L_Hand", out lHaSrc) &&
            refByName.ContainsKey("ValveBiped.Bip01_L_Ulna");
        bool hasRightForearmAxis =
            valveNameToSrcIdx.TryGetValue("ValveBiped.Bip01_R_Forearm", out rFaSrc) &&
            valveNameToSrcIdx.TryGetValue("ValveBiped.Bip01_R_Hand", out rHaSrc) &&
            refByName.ContainsKey("ValveBiped.Bip01_R_Ulna");

        // Forearm twist / ulna mapping:
        // Prefer exact Unity RotationConstraint / VRCRotationConstraint metadata when present.
        // Never run collinear geometric guessing when real exported rotation constraints exist (prevents wrist accessories from being hijacked as _Ulna).
        bool hasAnyRealRotationConstraint =
            scene.RotationConstraints.Count > 0 ||
            scene.Constraints.Any(c => c.Type is BoneConstraintType.Rotation or BoneConstraintType.Parent && c.AffectsAnyRotation && c.GlobalWeight > 1e-3f);

        if (hasAnyRealRotationConstraint)
        {
            void TryMapForearmTwistBone(int targetIdx, float globalWeight, IEnumerable<(int BoneIndex, float Weight)> sources)
            {
                if (targetIdx < 0 || targetIdx >= scene.Bones.Count) return;
                if (srcIdxToValveName.ContainsKey(targetIdx)) return;
                if (globalWeight <= 1e-3f) return;

                int cur = scene.Bones[targetIdx].ParentIndex;
                string? forearmSideValve = null;
                while (cur >= 0 && cur < scene.Bones.Count)
                {
                    if (srcIdxToValveName.TryGetValue(cur, out var pValve))
                    {
                        if (pValve.Equals("ValveBiped.Bip01_L_Forearm", StringComparison.OrdinalIgnoreCase) ||
                            pValve.Equals("ValveBiped.Bip01_R_Forearm", StringComparison.OrdinalIgnoreCase))
                        {
                            forearmSideValve = pValve;
                        }
                        break;
                    }
                    cur = scene.Bones[cur].ParentIndex;
                }
                if (forearmSideValve is null) return;

                bool isLeft = forearmSideValve.Equals("ValveBiped.Bip01_L_Forearm", StringComparison.OrdinalIgnoreCase);
                if (isLeft && !hasLeftForearmAxis) return;
                if (!isLeft && !hasRightForearmAxis) return;

                int expectedHandIdx = isLeft ? lHaSrc : rHaSrc;
                HumanoidBone expectedHandRole = isLeft ? HumanoidBone.LeftHand : HumanoidBone.RightHand;
                bool drivenByHand = sources.Any(s =>
                    s.Weight * globalWeight > 1e-2f &&
                    (s.BoneIndex == expectedHandIdx ||
                     (s.BoneIndex >= 0 && s.BoneIndex < scene.Bones.Count && scene.Bones[s.BoneIndex].HumanoidRole == expectedHandRole)));

                if (drivenByHand)
                {
                    srcIdxToValveName[targetIdx] = isLeft ? "ValveBiped.Bip01_L_Ulna" : "ValveBiped.Bip01_R_Ulna";
                }
            }

            foreach (var rc in scene.RotationConstraints)
                TryMapForearmTwistBone(rc.TargetBoneIndex, rc.GlobalWeight, rc.Sources.Select(s => (s.BoneIndex, s.Weight)));
            foreach (var c in scene.Constraints)
            {
                if (c.Type is BoneConstraintType.Rotation or BoneConstraintType.Parent && c.AffectsAnyRotation)
                    TryMapForearmTwistBone(c.TargetBoneIndex, c.GlobalWeight, c.Sources.Select(s => (s.BoneIndex, s.Weight)));
            }
        }
        else
        {
            for (int i = 0; i < scene.Bones.Count; i++)
            {
                if (srcIdxToValveName.ContainsKey(i)) continue;
                var b = scene.Bones[i];
                if (b.IsSpringBone) continue;
                if (srcWeightSum[i] <= 1e-4) continue;

                int cur = b.ParentIndex;
                string? forearmSideValve = null;
                while (cur >= 0)
                {
                    if (srcIdxToValveName.TryGetValue(cur, out var pValve))
                    {
                        if (pValve.Equals("ValveBiped.Bip01_L_Forearm", StringComparison.OrdinalIgnoreCase) ||
                            pValve.Equals("ValveBiped.Bip01_R_Forearm", StringComparison.OrdinalIgnoreCase))
                        {
                            forearmSideValve = pValve;
                        }
                        break;
                    }
                    cur = scene.Bones[cur].ParentIndex;
                }
                if (forearmSideValve is null) continue;

                bool isLeft = forearmSideValve.Equals("ValveBiped.Bip01_L_Forearm", StringComparison.OrdinalIgnoreCase);
                if (isLeft && !hasLeftForearmAxis) continue;
                if (!isLeft && !hasRightForearmAxis) continue;

                var (subDepth, hasSpringDesc) = MeasureNonCoreSubtree(i);
                if (subDepth > 1 || hasSpringDesc) continue;

                Vector3 faPos = srcWorldPos[isLeft ? lFaSrc : rFaSrc];
                Vector3 haPos = srcWorldPos[isLeft ? lHaSrc : rHaSrc];
                Vector3 seg = haPos - faPos;
                float segLenSq = seg.LengthSquared();
                if (segLenSq <= 1e-4f) continue;

                Vector3 rel = srcWorldPos[i] - faPos;
                float t = Vector3.Dot(rel, seg) / segLenSq;
                float perpDist = (rel - t * seg).Length();
                if (t >= -0.05f && t <= 0.92f && perpDist <= 1.2f)
                {
                    srcIdxToValveName[i] = isLeft ? "ValveBiped.Bip01_L_Ulna" : "ValveBiped.Bip01_R_Ulna";
                }
            }
        }

        // Compute world positions for all core ValveBiped bones in proportion skeleton:
        // - If mapped to a source bone, use avatar's actual world position.
        // - If missing (e.g. Spine1, Toe0, or missing finger), interpolate cleanly from parent/child or reference offset.
        var coreWorldPos = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);

        // First pass: direct mappings
        foreach (var rb in refSkeleton)
        {
            if (valveNameToSrcIdx.TryGetValue(rb.Name, out int srcIdx))
            {
                coreWorldPos[rb.Name] = srcWorldPos[srcIdx];
            }
        }

        if (!hasUpperChest)
        {
            // No UpperChest (e.g. Plum, Chocolat, Shinano): Chest maps to Bip01_Spine4 so Neck1/Clavicle
            // have zero unweighted gap, while Spine/Spine1/Spine2 are evenly distributed along Pelvis -> Spine4.
            if (coreWorldPos.TryGetValue("ValveBiped.Bip01_Pelvis", out var pelvisPos) &&
                coreWorldPos.TryGetValue("ValveBiped.Bip01_Spine4", out var sp4))
            {
                float totalSpanZ = sp4.Z - pelvisPos.Z;
                if (!coreWorldPos.TryGetValue("ValveBiped.Bip01_Spine", out var sp0) ||
                    (totalSpanZ > 1e-3f && (sp0.Z - pelvisPos.Z) < 0.28f * totalSpanZ))
                {
                    sp0 = Vector3.Lerp(pelvisPos, sp4, 0.28f);
                    coreWorldPos["ValveBiped.Bip01_Spine"] = sp0;
                }
                coreWorldPos["ValveBiped.Bip01_Spine1"] = Vector3.Lerp(sp0, sp4, 1f / 3f);
                coreWorldPos["ValveBiped.Bip01_Spine2"] = Vector3.Lerp(sp0, sp4, 2f / 3f);
            }
            else if (!coreWorldPos.ContainsKey("ValveBiped.Bip01_Spine4") &&
                     coreWorldPos.TryGetValue("ValveBiped.Bip01_Spine", out var sp0Only) &&
                     coreWorldPos.TryGetValue("ValveBiped.Bip01_Neck1", out var nkOnly))
            {
                Vector3 sp4Est = Vector3.Lerp(sp0Only, nkOnly, 0.72f);
                coreWorldPos["ValveBiped.Bip01_Spine4"] = sp4Est;
                coreWorldPos["ValveBiped.Bip01_Spine1"] = Vector3.Lerp(sp0Only, sp4Est, 1f / 3f);
                coreWorldPos["ValveBiped.Bip01_Spine2"] = Vector3.Lerp(sp0Only, sp4Est, 2f / 3f);
            }
        }
        else
        {
            // Has UpperChest: Spine -> Bip01_Spine, Chest -> Bip01_Spine2, UpperChest -> Bip01_Spine4
            if (!coreWorldPos.ContainsKey("ValveBiped.Bip01_Spine1") &&
                coreWorldPos.TryGetValue("ValveBiped.Bip01_Spine", out var sp0) &&
                coreWorldPos.TryGetValue("ValveBiped.Bip01_Spine2", out var sp2))
            {
                coreWorldPos["ValveBiped.Bip01_Spine1"] = Vector3.Lerp(sp0, sp2, 0.5f);
            }
        }

        // Place L/R_Ulna cleanly along avatar Forearm -> Hand using reference axial fraction
        void PlaceUlnaPosition(string sidePrefix)
        {
            string ulnaName = sidePrefix + "Ulna";
            string forearmName = sidePrefix + "Forearm";
            string handName = sidePrefix + "Hand";
            if (!coreWorldPos.ContainsKey(ulnaName) &&
                coreWorldPos.TryGetValue(forearmName, out var avFa) &&
                coreWorldPos.TryGetValue(handName, out var avHa) &&
                refByName.TryGetValue(forearmName, out var refFa) &&
                refByName.TryGetValue(handName, out var refHa) &&
                refByName.TryGetValue(ulnaName, out var refUl))
            {
                float refLen = Vector3.Distance(refFa.WorldPosition, refHa.WorldPosition);
                float refFrac = refLen > 1e-3f
                    ? Math.Clamp(Vector3.Distance(refFa.WorldPosition, refUl.WorldPosition) / refLen, 0.25f, 0.75f)
                    : 0.5f;
                coreWorldPos[ulnaName] = Vector3.Lerp(avFa, avHa, refFrac);
            }
        }
        PlaceUlnaPosition("ValveBiped.Bip01_L_");
        PlaceUlnaPosition("ValveBiped.Bip01_R_");

        // Second pass: fill any remaining core bones relative to their parent using scaled reference offset
        float heightRatio = 1.0f;
        if (coreWorldPos.TryGetValue("ValveBiped.Bip01_Head1", out var avHead) &&
            refByName.TryGetValue("ValveBiped.Bip01_Head1", out var refHead) &&
            refHead.WorldPosition.Z > 10f)
        {
            heightRatio = Math.Clamp(avHead.Z / refHead.WorldPosition.Z, 0.4f, 1.6f);
        }

        foreach (var rb in refSkeleton)
        {
            if (coreWorldPos.ContainsKey(rb.Name)) continue;

            if (rb.ParentId >= 0)
            {
                var refParent = refSkeleton[rb.ParentId];
                Vector3 parentPos = coreWorldPos.TryGetValue(refParent.Name, out var pp) ? pp : refParent.WorldPosition;
                Vector3 refDelta = rb.WorldPosition - refParent.WorldPosition;
                coreWorldPos[rb.Name] = parentPos + refDelta * heightRatio;
            }
            else
            {
                coreWorldPos[rb.Name] = rb.WorldPosition * heightRatio;
            }
        }

        // Build core proportion bones with EXACT reference world rotations (Bone Roll aligned!)
        float ComputeHandProportionScale(bool isLeft)
        {
            string p = isLeft ? "ValveBiped.Bip01_L_" : "ValveBiped.Bip01_R_";
            if (coreWorldPos.TryGetValue(p + "Hand", out var avHand) &&
                refByName.TryGetValue(p + "Hand", out var refHand))
            {
                string[] knuckles = [p + "Finger2", p + "Finger1", p + "Finger3"];
                foreach (var kn in knuckles)
                {
                    if (valveNameToSrcIdx.ContainsKey(kn) &&
                        coreWorldPos.TryGetValue(kn, out var avKn) &&
                        refByName.TryGetValue(kn, out var refKn))
                    {
                        float refPalm = Vector3.Distance(refHand.WorldPosition, refKn.WorldPosition);
                        float avPalm = Vector3.Distance(avHand, avKn);
                        if (refPalm > 0.5f && avPalm > 0.3f)
                            return Math.Clamp(avPalm / refPalm, 0.65f, 1.25f);
                    }
                }
                if (coreWorldPos.TryGetValue(p + "Forearm", out var avForearm) &&
                    refByName.TryGetValue(p + "Forearm", out var refForearm))
                {
                    float refLen = Vector3.Distance(refForearm.WorldPosition, refHand.WorldPosition);
                    float avLen = Vector3.Distance(avForearm, avHand);
                    if (refLen > 1.0f && avLen > 0.5f)
                        return Math.Clamp(avLen / refLen, 0.65f, 1.25f);
                }
            }
            return Math.Clamp(heightRatio, 0.65f, 1.25f);
        }

        float rightHandScale = ComputeHandProportionScale(isLeft: false);
        float leftHandScale = ComputeHandProportionScale(isLeft: true);

        var proportionBones = new List<SmdBone>(maxBoneCount);
        var coreNameToFinalId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < refSkeleton.Count; i++)
        {
            var rb = refSkeleton[i];
            Vector3 wPos = coreWorldPos[rb.Name];

            Vector3 localPos;
            Vector3 localEuler;

            if (rb.ParentId < 0)
            {
                localPos = wPos;
                localEuler = rb.LocalRotationEuler;
            }
            else
            {
                var parentBone = proportionBones[rb.ParentId];
                Matrix4x4 parentWorldRot = SourceMath.ExtractRotationMatrix(refSkeleton[rb.ParentId].WorldMatrix);
                Matrix4x4 invParentRot = Matrix4x4.Transpose(parentWorldRot);

                if (rb.Name.Equals("ValveBiped.weapon_bone", StringComparison.OrdinalIgnoreCase))
                {
                    // Adapt weapon_bone local position to the avatar's palm/forearm scale [0.65, 1.25] so grips sit snugly in small palms
                    localPos = rb.LocalPosition * rightHandScale + Vector3.TransformNormal(options.WeaponHandOffset, invParentRot);
                    localEuler = rb.LocalRotationEuler;
                }
                else if (rb.Name.Equals("ValveBiped.L_weapon_bone", StringComparison.OrdinalIgnoreCase))
                {
                    localPos = rb.LocalPosition * leftHandScale;
                    localEuler = rb.LocalRotationEuler;
                }
                else if (rb.Name.Equals("ValveBiped.weapon_bone_Clip", StringComparison.OrdinalIgnoreCase))
                {
                    // Strictly inherit target survivor's vanilla weapon attachment local transform
                    localPos = rb.LocalPosition;
                    localEuler = rb.LocalRotationEuler;
                }
                else
                {
                    Vector3 worldDelta = wPos - parentBone.WorldPosition;
                    localPos = Vector3.TransformNormal(worldDelta, invParentRot);
                    localEuler = rb.LocalRotationEuler; // Exact reference relative rotation!
                }
            }

            var pb = new SmdBone
            {
                Id = i,
                Name = rb.Name,
                ParentId = rb.ParentId,
                LocalPosition = localPos,
                LocalRotationEuler = localEuler
            };
            pb.LocalMatrix = SourceMath.ComposeLocalMatrix(pb.LocalPosition, pb.LocalRotationEuler);
            pb.WorldMatrix = rb.ParentId < 0 ? pb.LocalMatrix : pb.LocalMatrix * proportionBones[rb.ParentId].WorldMatrix;
            proportionBones.Add(pb);
            coreNameToFinalId[pb.Name] = pb.Id;
        }
        SmdSkeletonParser.RecomputeWorldMatrices(proportionBones);

        // Identify candidate auxiliary bones (non-core bones that actually skin mesh vertices)
        var srcChildren = new Dictionary<int, List<int>>();
        foreach (var b in scene.Bones)
        {
            if (b.ParentIndex >= 0)
            {
                if (!srcChildren.TryGetValue(b.ParentIndex, out var list))
                {
                    list = [];
                    srcChildren[b.ParentIndex] = list;
                }
                list.Add(b.Index);
            }
        }

        // Compute bone segment lengths (distance to first child or parent)
        var srcBoneLength = new float[scene.Bones.Count];
        for (int i = 0; i < scene.Bones.Count; i++)
        {
            if (srcChildren.TryGetValue(i, out var kids) && kids.Count > 0)
            {
                srcBoneLength[i] = kids.Max(k => Vector3.Distance(srcWorldPos[i], srcWorldPos[k]));
            }
            else if (scene.Bones[i].ParentIndex >= 0)
            {
                srcBoneLength[i] = Vector3.Distance(srcWorldPos[i], srcWorldPos[scene.Bones[i].ParentIndex]);
            }
        }

        // Collect all non-core auxiliary bones that have non-zero skin weight or are parents of weighted aux bones
        var auxKeepSet = new HashSet<int>();
        for (int i = 0; i < scene.Bones.Count; i++)
        {
            if (srcIdxToValveName.ContainsKey(i)) continue;
            if (srcWeightSum[i] > 1e-4)
            {
                int cur = i;
                while (cur >= 0 && !srcIdxToValveName.ContainsKey(cur))
                {
                    if (!auxKeepSet.Add(cur)) break;
                    // Virtual-limb-driven bones attach directly to their core limb driver in ValveBiped
                    if (virtualCoreDriverBySrc.ContainsKey(cur)) break;
                    cur = scene.Bones[cur].ParentIndex;
                }
            }
        }

        // Resolve exact Unity v2 PhysBone / DynamicBone chains & legacy spring chains via single-source-of-truth
        // classifier BEFORE bone pruning so active PhysBone leaves are protected over static decorative bones.
        var isZeroScaleBone = DetectZeroScaleBoneSubtrees(scene.Bones);
        int preHeadFinalId = coreNameToFinalId.TryGetValue("ValveBiped.Bip01_Head1", out int preHid) ? preHid : -1;
        Vector3 preHeadWorldPos = preHeadFinalId >= 0 ? proportionBones[preHeadFinalId].WorldPosition : Vector3.Zero;
        int preNeckFinalId = coreNameToFinalId.TryGetValue("ValveBiped.Bip01_Neck1", out int preNid) ? preNid : -1;
        Vector3 preNeckWorldPos = preNeckFinalId >= 0 ? proportionBones[preNeckFinalId].WorldPosition : preHeadWorldPos;
        float preHeadScale = (preHeadFinalId >= 0 && preNeckFinalId >= 0)
            ? Math.Clamp(Vector3.Distance(preHeadWorldPos, preNeckWorldPos) / 3.2f, 0.75f, 1.35f)
            : 1.0f;
        Vector3 preHeadCraniumCenter = preHeadWorldPos + new Vector3(0f, 0.25f * preHeadScale, 2.4f * preHeadScale);

        bool hasPhysBoneMetadata = scene.PhysBones.Count > 0;
        var (_, chainMetaBySrc) = EvaluatePhysBoneChainsInternal(
            scene,
            srcWorldPos,
            heightScale,
            flip180,
            isZeroScaleBone,
            roleToBoneForVirtual,
            srcIdxToValveName,
            srcChildren,
            preHeadFinalId >= 0,
            preHeadWorldPos,
            preNeckFinalId >= 0,
            preNeckWorldPos,
            preHeadCraniumCenter,
            preHeadScale);

        var activePhysBoneBySrc = new Dictionary<int, (PhysBoneChainSpec Spec, bool HasLegCollider)>();
        if (hasPhysBoneMetadata)
        {
            foreach (var (bIdx, meta) in chainMetaBySrc)
            {
                if (meta.Spec is null || isZeroScaleBone[bIdx]) continue;
                bool enabled = options.PhysBoneChainOverrides.TryGetValue(meta.RootBoneName, out bool userEn)
                    ? userEn
                    : meta.DefaultEnabled;
                if (enabled)
                {
                    activePhysBoneBySrc[bIdx] = (meta.Spec, meta.HasLegCollider);
                }
            }
        }

        // Iterative collapse until (core + auxKeepSet) <= maxBoneCount
        // Priority to drop FIRST:
        //   Tier 0..1: Unmapped facial detail bones (eye/eyebrow/cheek/lip/tongue/jaw/teeth)
        //   Tier 2..4: Static (non-PhysBone) decorative auxiliary bones (short leaves -> leaves -> interior)
        //   Tier 5..7: Active PhysBone chain bones (protected until all static decorative bones are exhausted)
        int auxBudget = Math.Max(0, maxBoneCount - proportionBones.Count);
        int collapsedCount = 0;

        while (auxKeepSet.Count > auxBudget)
        {
            // Prefer collapsing leaf bones of auxKeepSet first to preserve clean chains
            int victim = -1;
            int bestTier = int.MaxValue;
            double bestMetric = double.MaxValue;

            foreach (int idx in auxKeepSet)
            {
                bool hasKeptChild = srcChildren.TryGetValue(idx, out var kids) && kids.Any(k => auxKeepSet.Contains(k));
                bool isFace = IsFacialDetailBone(scene, idx);
                bool isShortLeaf = !hasKeptChild && srcBoneLength[idx] < 0.8f;
                bool isActivePhys = hasPhysBoneMetadata && activePhysBoneBySrc.ContainsKey(idx);

                int tier;
                if (isFace && !hasKeptChild) tier = 0;
                else if (isFace) tier = 1;
                else if (!isActivePhys && isShortLeaf) tier = 2;
                else if (!isActivePhys && !hasKeptChild) tier = 3;
                else if (!isActivePhys) tier = 4;
                else if (isShortLeaf) tier = 5;
                else if (!hasKeptChild) tier = 6;
                else tier = 7;

                double metric = srcWeightSum[idx];
                if (tier < bestTier || (tier == bestTier && metric < bestMetric))
                {
                    bestTier = tier;
                    bestMetric = metric;
                    victim = idx;
                }
            }

            if (victim < 0) break;

            // Collapse victim weight into its virtual limb driver (if any) or nearest kept/core ancestor
            int parent = virtualCoreDriverBySrc.TryGetValue(victim, out int virtualDriver)
                ? virtualDriver
                : scene.Bones[victim].ParentIndex;
            while (parent >= 0 && !srcIdxToValveName.ContainsKey(parent) && !auxKeepSet.Contains(parent))
            {
                parent = virtualCoreDriverBySrc.TryGetValue(parent, out int ancDriver)
                    ? ancDriver
                    : scene.Bones[parent].ParentIndex;
            }
            if (parent >= 0)
            {
                srcWeightSum[parent] += srcWeightSum[victim];
            }

            auxKeepSet.Remove(victim);
            collapsedCount++;
        }

        if (collapsedCount > 0)
        {
            warnings.Add($"Collapsed {collapsedCount} auxiliary bones to stay within {maxBoneCount}-bone budget.");
        }

        // Append surviving auxiliary bones to proportionSkeleton in topological (parent-before-child) order
        var srcToFinal = new int[scene.Bones.Count];
        Array.Fill(srcToFinal, coreNameToFinalId["ValveBiped.Bip01_Pelvis"]);

        foreach (var (srcIdx, valveName) in srcIdxToValveName)
        {
            if (coreNameToFinalId.TryGetValue(valveName, out int fid))
                srcToFinal[srcIdx] = fid;
        }

        var auxOrdered = TopologicalOrder(auxKeepSet, scene.Bones);
        var usedNames = new HashSet<string>(proportionBones.Select(b => b.Name), StringComparer.OrdinalIgnoreCase);

        int headFinalId = coreNameToFinalId.TryGetValue("ValveBiped.Bip01_Head1", out int hid) ? hid : -1;
        Vector3 headWorldPos = headFinalId >= 0 ? proportionBones[headFinalId].WorldPosition : Vector3.Zero;
        int neckFinalId = coreNameToFinalId.TryGetValue("ValveBiped.Bip01_Neck1", out int nid) ? nid : -1;
        Vector3 neckWorldPos = neckFinalId >= 0 ? proportionBones[neckFinalId].WorldPosition : headWorldPos;
        int pelvisFinalId = coreNameToFinalId.TryGetValue("ValveBiped.Bip01_Pelvis", out int pid) ? pid : 0;
        int spineFinalId = coreNameToFinalId.TryGetValue("ValveBiped.Bip01_Spine", out int spid) ? spid : -1;
        Vector3 pelvisWorldPos = pelvisFinalId >= 0 ? proportionBones[pelvisFinalId].WorldPosition : Vector3.Zero;

        // Precompute kept auxiliary topology (direct kept parent, kept children, nearest core ancestor)
        var keptAuxChildCount = new Dictionary<int, int>(auxOrdered.Count);
        var keptParentSrc = new Dictionary<int, int>(auxOrdered.Count);
        var keptChildrenSrc = new Dictionary<int, List<int>>(auxOrdered.Count);
        var nearestCoreBySrc = new Dictionary<int, int>(auxOrdered.Count);

        foreach (int idx in auxOrdered)
        {
            int kp = -1;
            int coreId = pelvisFinalId;

            if (virtualCoreDriverBySrc.TryGetValue(idx, out int directDriver) &&
                srcIdxToValveName.TryGetValue(directDriver, out var dValve) &&
                coreNameToFinalId.TryGetValue(dValve, out int dfid))
            {
                coreId = dfid;
            }
            else
            {
                int cur = scene.Bones[idx].ParentIndex;
                while (cur >= 0)
                {
                    if (srcIdxToValveName.TryGetValue(cur, out var pValve) && coreNameToFinalId.TryGetValue(pValve, out int pfid))
                    {
                        coreId = pfid;
                        break;
                    }
                    if (auxKeepSet.Contains(cur))
                    {
                        kp = cur;
                        coreId = nearestCoreBySrc.GetValueOrDefault(cur, pelvisFinalId);
                        keptAuxChildCount[cur] = keptAuxChildCount.GetValueOrDefault(cur) + 1;
                        if (!keptChildrenSrc.TryGetValue(cur, out var klist))
                        {
                            klist = [];
                            keptChildrenSrc[cur] = klist;
                        }
                        klist.Add(idx);
                        break;
                    }
                    if (virtualCoreDriverBySrc.TryGetValue(cur, out int ancDriver) &&
                        srcIdxToValveName.TryGetValue(ancDriver, out var aValve) &&
                        coreNameToFinalId.TryGetValue(aValve, out int afid))
                    {
                        coreId = afid;
                        break;
                    }
                    cur = scene.Bones[cur].ParentIndex;
                }
            }
            keptParentSrc[idx] = kp;
            nearestCoreBySrc[idx] = coreId;
        }

        // Pure topological rigid container / hub classification (zero name dictionary):
        // Any kept aux node with out-degree >= 2 or zero-weight pure parent container stays rigid.
        var isContainerHubBySrc = new Dictionary<int, bool>(auxOrdered.Count);
        foreach (int idx in auxOrdered)
        {
            int childCount = keptAuxChildCount.GetValueOrDefault(idx);
            isContainerHubBySrc[idx] = childCount >= 2 || (childCount >= 1 && srcWeightSum[idx] <= 1e-4);
        }

        // Pure spatial-geometric skirt cage detection (zero bone-name dependency):
        // Under Pelvis/Spine, find >= 3 downward-extending auxiliary chains whose roots surround the torso
        // across multiple azimuths (angular span >= 75 deg) within hip-to-knee height.
        var geometricSkirtSrcIds = DetectGeometricSkirtCageBones(
            auxOrdered,
            keptParentSrc,
            keptChildrenSrc,
            nearestCoreBySrc,
            isContainerHubBySrc,
            srcWorldPos,
            pelvisFinalId,
            spineFinalId,
            pelvisWorldPos);

        // Precompute kept auxiliary subtree depth & weight sum for each kept aux bone so front-hair chains (>= 2 segments)
        // and high-weight primary jiggle chains can be identified deterministically.
        var keptSubtreeHeight = new Dictionary<int, int>(auxOrdered.Count);
        var keptSubtreeWeight = new Dictionary<int, double>(auxOrdered.Count);
        for (int i = auxOrdered.Count - 1; i >= 0; i--)
        {
            int idx = auxOrdered[i];
            int maxChildH = 0;
            double subW = srcWeightSum[idx];
            if (srcChildren.TryGetValue(idx, out var kids))
            {
                foreach (int k in kids)
                {
                    if (keptSubtreeHeight.TryGetValue(k, out int ch) && ch > maxChildH)
                        maxChildH = ch;
                    if (keptSubtreeWeight.TryGetValue(k, out double cw))
                        subW += cw;
                }
            }
            keptSubtreeHeight[idx] = 1 + maxChildH;
            keptSubtreeWeight[idx] = subW;
        }

        // Build universal solid repulsors in Source inches from explicit PhysBoneColliders (excluding insideBounds == true
        // enclosing containment volumes!) plus anatomical core-skeleton fallbacks (Head cranium, Torso, Thighs).
        var solidCollidersByIndex = new Dictionary<int, (Vector3 PointA, Vector3 PointB, float Radius)>();
        var bodyRepulsors = new List<(Vector3 PointA, Vector3 PointB, float Radius)>();

        float headScale = (headFinalId >= 0 && neckFinalId >= 0)
            ? Math.Clamp(Vector3.Distance(headWorldPos, neckWorldPos) / 3.2f, 0.75f, 1.35f)
            : 1.0f;
        Vector3 headCraniumCenter = headWorldPos + new Vector3(0f, 0.25f * headScale, 2.4f * headScale);

        if (scene.PhysBoneColliders.Count > 0)
        {
            for (int ci = 0; ci < scene.PhysBoneColliders.Count; ci++)
            {
                var col = scene.PhysBoneColliders[ci];
                // insideBounds == true is an outer containment boundary, NEVER an outward solid repulsor!
                if (col.InsideBounds) continue;
                if (col.ShapeType.Equals("Plane", StringComparison.OrdinalIgnoreCase)) continue;

                Vector3 basePos = Vector3.Zero;
                Matrix4x4 boneRotRh = Matrix4x4.Identity;
                bool hasBase = false;
                if (col.BoneIndex >= 0 && col.BoneIndex < srcWorldPos.Length)
                {
                    basePos = srcWorldPos[col.BoneIndex];
                    boneRotRh = SourceMath.ExtractRotationMatrix(scene.Bones[col.BoneIndex].WorldMatrix);
                    hasBase = true;
                }
                else if (col.HumanBone != HumanoidBone.None &&
                         HumanoidToValveBiped.TryGetValue(col.HumanBone, out var vName) &&
                         coreNameToFinalId.TryGetValue(vName, out int cFid))
                {
                    basePos = proportionBones[cFid].WorldPosition;
                    hasBase = true;
                }
                if (!hasBase) continue;

                Vector3 localOffRh = Vector3.TransformNormal(col.Position, boneRotRh);
                Vector3 centerSrc = basePos + SourceMath.MetersYUpToSourceInches(localOffRh, heightScale, flip180);
                float radiusSrc = MathF.Max(0.4f, col.Radius * SourceMath.MetersToInches * heightScale);

                Vector3 ptA = centerSrc;
                Vector3 ptB = centerSrc;
                if (col.ShapeType.Equals("Capsule", StringComparison.OrdinalIgnoreCase) && col.Height > col.Radius * 2f)
                {
                    Vector3 axisRh = Vector3.TransformNormal(Vector3.Transform(Vector3.UnitY, col.Rotation), boneRotRh);
                    Vector3 axisSrc = SourceMath.DirectionYUpToSource(axisRh, flip180);
                    float halfSeg = MathF.Max(0f, (col.Height * 0.5f - col.Radius) * SourceMath.MetersToInches * heightScale);
                    ptA = centerSrc - axisSrc * halfSeg;
                    ptB = centerSrc + axisSrc * halfSeg;
                }

                solidCollidersByIndex[col.Index] = (ptA, ptB, radiusSrc);
                solidCollidersByIndex[ci] = (ptA, ptB, radiusSrc);

                HumanoidBone colRole = col.HumanBone != HumanoidBone.None
                    ? col.HumanBone
                    : (col.BoneIndex >= 0 && col.BoneIndex < scene.Bones.Count ? scene.Bones[col.BoneIndex].HumanoidRole : HumanoidBone.None);
                if (colRole is not (HumanoidBone.Head or HumanoidBone.Neck))
                {
                    bodyRepulsors.Add((ptA, ptB, radiusSrc));
                }
            }
        }

        // Anatomical torso & thigh capsule fallbacks (always active even when author omitted explicit colliders)
        Vector3 torsoTop = coreNameToFinalId.TryGetValue("ValveBiped.Bip01_Spine4", out int sp4Id)
            ? proportionBones[sp4Id].WorldPosition
            : (neckFinalId >= 0 ? neckWorldPos : pelvisWorldPos + new Vector3(0f, 0f, 18f));
        bodyRepulsors.Add((pelvisWorldPos, torsoTop, 4.8f));
        if (coreNameToFinalId.TryGetValue("ValveBiped.Bip01_L_Thigh", out int ltId) &&
            coreNameToFinalId.TryGetValue("ValveBiped.Bip01_L_Calf", out int lcId))
        {
            bodyRepulsors.Add((proportionBones[ltId].WorldPosition, proportionBones[lcId].WorldPosition, 3.0f));
        }
        if (coreNameToFinalId.TryGetValue("ValveBiped.Bip01_R_Thigh", out int rtId) &&
            coreNameToFinalId.TryGetValue("ValveBiped.Bip01_R_Calf", out int rcId))
        {
            bodyRepulsors.Add((proportionBones[rtId].WorldPosition, proportionBones[rcId].WorldPosition, 3.0f));
        }

        static Vector3 ClosestPointOnSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float lenSq = ab.LengthSquared();
            if (lenSq <= 1e-6f) return a;
            float t = Math.Clamp(Vector3.Dot(p - a, ab) / lenSq, 0f, 1f);
            return a + ab * t;
        }

        // Track head-attached chain root & depth (0 = direct child of ValveBiped.Bip01_Head1) unconditionally
        var headChainDepthByFinalId = new Dictionary<int, int>();
        var headChainIsFrontHairByFinalId = new Dictionary<int, bool>();
        var headChainIsSpringByFinalId = new Dictionary<int, bool>();
        var lockedHeadChainByFinalId = new HashSet<int>();
        // Track spring chain depth from first non-hub spring node (0, 1, 2...) for physics chains
        var springChainDepthByFinalId = new Dictionary<int, int>();
        var chainRootFinalParentByFinalId = new Dictionary<int, int>();
        var jiggleCandidates = new List<(SmdBone Bone, double SubtreeWeight, string AtomicGroupKey)>();

        foreach (int srcIdx in auxOrdered)
        {
            var sb = scene.Bones[srcIdx];

            int kpSrc = keptParentSrc.GetValueOrDefault(srcIdx, -1);
            int finalParentId = (kpSrc >= 0 && srcToFinal[kpSrc] >= refSkeleton.Count)
                ? srcToFinal[kpSrc]
                : nearestCoreBySrc.GetValueOrDefault(srcIdx, pelvisFinalId);

            string safeName = SanitizeBoneName(sb.Name, usedNames);
            usedNames.Add(safeName);

            var parentBone = proportionBones[finalParentId];
            Matrix4x4 parentWorldRot = SourceMath.ExtractRotationMatrix(parentBone.WorldMatrix);
            Matrix4x4 invParentRot = Matrix4x4.Transpose(parentWorldRot);

            Vector3 wPos = srcWorldPos[srcIdx];
            Vector3 localPos = Vector3.TransformNormal(wPos - parentBone.WorldPosition, invParentRot);

            bool hasActivePb = false;
            PhysBoneChainSpec? pbSpec = null;
            bool pbHasLegCollider = false;
            if (hasPhysBoneMetadata && activePhysBoneBySrc.TryGetValue(srcIdx, out var pbEntry))
            {
                hasActivePb = true;
                pbSpec = pbEntry.Spec;
                pbHasLegCollider = pbEntry.HasLegCollider;
            }

            bool baseIsSpring = hasPhysBoneMetadata ? hasActivePb : sb.IsSpringBone;
            bool isContainerHub = isContainerHubBySrc.GetValueOrDefault(srcIdx);
            bool isSkirtBone = !isContainerHub &&
                               (hasPhysBoneMetadata
                                   ? (pbHasLegCollider || (hasActivePb && geometricSkirtSrcIds.Contains(srcIdx)))
                                   : geometricSkirtSrcIds.Contains(srcIdx));

            int headChainDepth = -1;
            bool isFrontHair = false;
            bool chainIsSpring = baseIsSpring;
            int springChainDepth = -1;

            // Track head chain depth & front-hemisphere status for BOTH PhysBone and legacy rigs (fixes v2 gate bypass)
            if (headFinalId >= 0)
            {
                if (finalParentId == headFinalId)
                {
                    headChainDepth = 0;
                    int chainLen = keptSubtreeHeight.GetValueOrDefault(srcIdx, 1);
                    bool frontHemisphere = wPos.Y < headWorldPos.Y - 0.5f;
                    bool isUpwardHeadAcc = IsUpwardOrCrownHeadAccessory(srcIdx, keptChildrenSrc, srcWorldPos, headWorldPos);
                    isFrontHair = frontHemisphere && chainLen >= 2 && baseIsSpring && !isUpwardHeadAcc;
                }
                else if (headChainDepthByFinalId.TryGetValue(finalParentId, out int parentDepth))
                {
                    headChainDepth = parentDepth + 1;
                    bool parentFront = headChainIsFrontHairByFinalId.GetValueOrDefault(finalParentId);
                    bool parentSpring = headChainIsSpringByFinalId.GetValueOrDefault(finalParentId);
                    chainIsSpring = baseIsSpring || parentSpring;
                    isFrontHair = parentFront;
                }
            }

            // Lightweight jigglebone rules:
            // 0. Rigid container / multi-branch hubs (e.g. SkirtRoot, Hair_Root, >=2 kept aux children):
            //    ALWAYS stay rigid and do NOT increment springChainDepth so child strands start cleanly at depth 0/1.
            // 1. When Unity v2 PhysBone metadata is present: ONLY active PhysBone chain bones (not ignored, immobile < 0.99)
            //    get $JiggleBone (first 2 spring segments per strand); all other aux bones stay strictly rigid.
            // 2. Legacy v1 fallback (no PhysBone metadata): preserve spring-bone & front-hair anti-clipping logic.
            bool isJiggle;
            if (isContainerHub)
            {
                isJiggle = false;
                springChainDepth = -1;
            }
            else if (!hasPhysBoneMetadata && isFrontHair)
            {
                isJiggle = headChainDepth == 1 && options.JiggleConeAngleDeg > 0.5f && chainIsSpring;
            }
            else if (baseIsSpring)
            {
                springChainDepth = springChainDepthByFinalId.TryGetValue(finalParentId, out int parentSpringDepth)
                    ? parentSpringDepth + 1
                    : 0;
                // Allow up to 4 progressive flexible segments (depth 0..3) so long ponytails/ribbons drape naturally.
                isJiggle = options.JiggleConeAngleDeg > 0.5f && springChainDepth <= 3;
            }
            else
            {
                isJiggle = false;
            }

            // Orient jigglebone local +Z along bone->child (or PhysBone endpointPosition) direction for smooth symmetric swing.
            Matrix4x4 worldRot = parentWorldRot;
            float rawChainLenInches = srcBoneLength[srcIdx];
            float jiggleLen = Math.Clamp(rawChainLenInches, 2.0f, 24.0f);
            int nearestCoreFinalId = nearestCoreBySrc.GetValueOrDefault(srcIdx, -1);
            bool isHeadOrNeckAttached = (headFinalId >= 0 && nearestCoreFinalId == headFinalId) ||
                                        (neckFinalId >= 0 && nearestCoreFinalId == neckFinalId);
            bool isLowerBodyAttached = nearestCoreFinalId >= 0 && nearestCoreFinalId < proportionBones.Count &&
                                       IsLowerBodyCoreBoneName(proportionBones[nearestCoreFinalId].Name);
            bool isFrontHeadChain = false;
            bool isSideHeadChain = false;
            bool hasHeadOutwardNormal = false;
            bool isZeroScale = isZeroScaleBone[srcIdx];
            bool hasChainMeta = chainMetaBySrc.TryGetValue(srcIdx, out var srcChainMeta);
            bool hasExplicitChainOverride = hasChainMeta &&
                options.PhysBoneChainOverrides.TryGetValue(srcChainMeta.RootBoneName, out bool explicitChainEnabled);
            bool explicitChainState = hasExplicitChainOverride &&
                options.PhysBoneChainOverrides[srcChainMeta.RootBoneName];

            bool isLockedHeadChain = lockedHeadChainByFinalId.Contains(finalParentId);

            if (isZeroScale)
            {
                isJiggle = false;
            }
            else if (hasExplicitChainOverride)
            {
                if (!explicitChainState)
                {
                    isJiggle = false;
                    isLockedHeadChain = true;
                }
            }
            else if (hasChainMeta && !srcChainMeta.DefaultEnabled)
            {
                isJiggle = false;
                isLockedHeadChain = true;
            }

            if (isLockedHeadChain)
            {
                isJiggle = false;
            }

            if (isJiggle)
            {
                Vector3 dir = -Vector3.UnitZ;
                if (srcChildren.TryGetValue(srcIdx, out var kids) && kids.Count > 0)
                {
                    Vector3 childAvg = Vector3.Zero;
                    foreach (var k in kids) childAvg += srcWorldPos[k];
                    childAvg /= kids.Count;
                    Vector3 diff = childAvg - wPos;
                    if (diff.LengthSquared() > 1e-4f)
                    {
                        rawChainLenInches = diff.Length();
                        jiggleLen = Math.Clamp(rawChainLenInches, 2.0f, 24.0f);
                        dir = Vector3.Normalize(diff);
                    }
                }
                else if (pbSpec is not null && pbSpec.EndpointPosition.LengthSquared() > 1e-6f)
                {
                    Vector3 epInches = SourceMath.MetersYUpToSourceInches(pbSpec.EndpointPosition, heightScale, flip180);
                    float epLen = epInches.Length();
                    if (epLen > 1e-3f)
                    {
                        rawChainLenInches = epLen;
                        jiggleLen = Math.Clamp(epLen, 2.0f, 24.0f);
                        dir = epInches / epLen;
                    }
                }
                else
                {
                    Vector3 diff = wPos - parentBone.WorldPosition;
                    if (diff.LengthSquared() > 1e-4f && (!isSkirtBone || diff.Z < -0.1f))
                    {
                        rawChainLenInches = diff.Length();
                        jiggleLen = Math.Clamp(rawChainLenInches, 2.0f, 18.0f);
                        dir = Vector3.Normalize(diff);
                    }
                }

                // Filter micro pseudo-physics static pins/buttons shorter than 1.5 cm (0.59")
                if (rawChainLenInches < 0.59f)
                {
                    isJiggle = false;
                }

                if (isJiggle)
                {
                    Vector3? outwardHint = null;
                    bool isUprightHeadBone = isHeadOrNeckAttached && Vector3.Dot(dir, Vector3.UnitZ) > 0.80f;

                    if (isHeadOrNeckAttached && !isUprightHeadBone && headFinalId >= 0)
                    {
                        Vector3 radialXY = new(wPos.X - headCraniumCenter.X, wPos.Y - headCraniumCenter.Y, 0f);
                        if (radialXY.LengthSquared() < 0.25f)
                        {
                            Vector3 midPt = wPos + dir * MathF.Min(jiggleLen * 0.4f, 2.5f);
                            radialXY = new(midPt.X - headCraniumCenter.X, midPt.Y - headCraniumCenter.Y, 0f);
                        }
                        Vector3 uOut = radialXY.LengthSquared() > 1e-4f
                            ? Vector3.Normalize(radialXY)
                            : -Vector3.UnitY;

                        outwardHint = uOut;
                        hasHeadOutwardNormal = true;
                        isFrontHeadChain = uOut.Y < -0.25f && MathF.Abs(uOut.X) < 0.55f;
                        isSideHeadChain = !isFrontHeadChain && MathF.Abs(uOut.X) > 0.40f && uOut.Y < 0.45f;
                    }
                    else if (!isHeadOrNeckAttached)
                    {
                        Vector3 samplePt = wPos + dir * MathF.Min(jiggleLen * 0.35f, 3.0f);
                        bool foundCollider = false;
                        float bestSurfDist = float.PositiveInfinity;
                        Vector3 bestClosest = pelvisWorldPos;

                        if (pbSpec is not null && pbSpec.ColliderIndices.Count > 0)
                        {
                            foreach (int colIdx in pbSpec.ColliderIndices)
                            {
                                if (!solidCollidersByIndex.TryGetValue(colIdx, out var col)) continue;
                                Vector3 cp = ClosestPointOnSegment(samplePt, col.PointA, col.PointB);
                                float surfDist = Vector3.Distance(samplePt, cp) - col.Radius;
                                if (surfDist < bestSurfDist)
                                {
                                    bestSurfDist = surfDist;
                                    bestClosest = cp;
                                    foundCollider = true;
                                }
                            }
                        }

                        if (!foundCollider || bestSurfDist > 4.5f)
                        {
                            for (int ri = 0; ri < bodyRepulsors.Count; ri++)
                            {
                                var rep = bodyRepulsors[ri];
                                Vector3 cp = ClosestPointOnSegment(samplePt, rep.PointA, rep.PointB);
                                float surfDist = Vector3.Distance(samplePt, cp) - rep.Radius;
                                if (surfDist < bestSurfDist)
                                {
                                    bestSurfDist = surfDist;
                                    bestClosest = cp;
                                    foundCollider = true;
                                }
                            }
                        }

                        if (isSkirtBone || pbHasLegCollider || (foundCollider && bestSurfDist <= 4.5f))
                        {
                            Vector3 radial = new(samplePt.X - bestClosest.X, samplePt.Y - bestClosest.Y, 0f);
                            if (radial.LengthSquared() < 1e-4f)
                                radial = new(wPos.X - pelvisWorldPos.X, wPos.Y - pelvisWorldPos.Y, 0f);
                            outwardHint = radial.LengthSquared() > 1e-4f
                                ? Vector3.Normalize(radial)
                                : -Vector3.UnitY;
                        }
                    }

                    worldRot = SourceMath.BuildRotationWithLocalZ(dir, outwardHint);
                }
            }

            Matrix4x4 localRotMat = worldRot * invParentRot;
            Vector3 localEuler = SourceMath.ExtractSourceEuler(localRotMat);

            // Map Unity PhysBoneChainSpec to physically calibrated Source $JiggleBone parameters.
            // Pure physics mapping from VRC parameters + geometric chain depth only (zero body-part name guessing).
            // In Source jigglebones.cpp, is_flexible.tip_mass is a downward gravity multiplier (accel.z -= tipMass),
            // NOT pure inertia; therefore tip_mass MUST be 0 whenever |vrc.gravity| < 0.01.
            bool hasPbParams = isJiggle && pbSpec is not null;
            bool isLegacyFaceSideHair = isFrontHeadChain || isSideHeadChain || isFrontHair;
            float pbStiffness = isHeadOrNeckAttached ? Math.Clamp(options.JiggleStiffness, 35.0f, 75.0f) : options.JiggleStiffness;
            float pbDamping = isHeadOrNeckAttached ? Math.Clamp(options.JiggleDamping, 4.0f, 8.0f) : options.JiggleDamping;
            float pbAngleLimit = Math.Clamp(options.JiggleConeAngleDeg, 4.0f, 35.0f);
            float pbYawLimit = pbAngleLimit;
            float pbTipMass = isLegacyFaceSideHair ? 18.0f : (isSkirtBone ? 15.0f : (isHeadOrNeckAttached ? 26.0f : 15.0f));
            bool hasAsymPitch = false;
            float pbMinPitchDeg = -pbAngleLimit;
            float pbMaxPitchDeg = pbAngleLimit;
            bool hasAsymYaw = false;
            float pbMinYawDeg = -pbYawLimit;
            float pbMaxYawDeg = pbYawLimit;
            float pbPitchBounce = 0.0f;
            float pbYawBounce = 0.0f;
            float pbPitchFriction = 0.0f;
            float pbYawFriction = 0.0f;

            if (hasPbParams && pbSpec is not null)
            {
                float pull = Math.Clamp(pbSpec.Pull, 0f, 1f);
                float spring = Math.Clamp(pbSpec.Spring, 0f, 1f);
                float stiff = Math.Clamp(pbSpec.Stiffness, 0f, 1f);
                float gravityAbs = MathF.Abs(pbSpec.Gravity);
                float immobile = Math.Clamp(pbSpec.Immobile, 0f, 1.0f);
                float depthScale = MathF.Pow(0.88f, Math.Max(0, springChainDepth));

                // Pure physics stiffness: scales with VRC pull/stiffness + immobile, gently converges with chain depth.
                float immobileStiffBoost = immobile * immobile * 70.0f;
                pbStiffness = Math.Clamp((40.0f + pull * 30.0f + stiff * 25.0f) * depthScale + immobileStiffBoost, 25.0f, 160.0f);

                // Near-critical damping to prevent endless multi-segment whip oscillation.
                float criticalDamp = 1.15f * MathF.Sqrt(pbStiffness);
                pbDamping = Math.Clamp(criticalDamp + (1.0f - spring) * 3.5f + stiff * 1.5f + immobile * immobile * 6.0f, 8.0f, 20.0f);

                // tip_mass is Source's downward gravity multiplier: strictly 0 when |vrc.gravity| < 0.01,
                // otherwise gently proportional to gravity and capped to [0.5, 12.0].
                pbTipMass = gravityAbs < 0.01f
                    ? 0.0f
                    : Math.Clamp(Math.Clamp(gravityAbs, 0f, 1f) * 12.0f * (1.0f - immobile * 0.7f) * depthScale, 0.5f, 12.0f);

                string limitType = pbSpec.LimitType ?? "None";
                bool hasExplicitLimit = limitType.Equals("Hinge", StringComparison.OrdinalIgnoreCase) ||
                                        limitType.Equals("Polar", StringComparison.OrdinalIgnoreCase) ||
                                        limitType.Equals("Angle", StringComparison.OrdinalIgnoreCase);

                bool isFullyImmobile = immobile >= 0.99f;
                bool isZeroExplicitLimit = hasExplicitLimit && (
                    limitType.Equals("Polar", StringComparison.OrdinalIgnoreCase)
                        ? (pbSpec.MaxAngleX <= 0.5f && pbSpec.MaxAngleZ <= 0.5f)
                        : pbSpec.MaxAngleX <= 0.5f);

                if (isFullyImmobile || isZeroExplicitLimit)
                {
                    // Lock to tiny symmetric rest-centered micro-interval containing 0 deg.
                    pbMinPitchDeg = -1.5f;
                    pbMaxPitchDeg = 1.5f;
                    pbMinYawDeg = -1.5f;
                    pbMaxYawDeg = 1.5f;
                    hasAsymPitch = true;
                    hasAsymYaw = true;
                    pbAngleLimit = 1.5f;
                    pbYawLimit = 1.5f;
                    pbPitchBounce = 0.0f;
                    pbYawBounce = 0.0f;
                    pbPitchFriction = 2.0f;
                    pbYawFriction = 1.0f;
                }
                else
                {
                    // Multi-segment chain angle sharing (smooth progressive droop across up to 4 segments)
                    bool hasActiveChildJiggle = springChainDepth == 0 &&
                                                keptChildrenSrc.TryGetValue(srcIdx, out var keptKids) &&
                                                keptKids.Any(k => !isContainerHubBySrc.GetValueOrDefault(k) &&
                                                                  activePhysBoneBySrc.ContainsKey(k));
                    float segFactor = springChainDepth >= 2 ? 0.65f : (springChainDepth == 1 ? 0.78f : (hasActiveChildJiggle ? 0.88f : 1.0f));
                    float immobileAngleScale = Math.Clamp(1.0f - immobile * 0.85f, 0.08f, 1.0f);
                    float maxAngleCap = Math.Clamp(30.0f * immobileAngleScale, 2.0f, 30.0f);
                    float fallbackCone = Math.Clamp(options.JiggleConeAngleDeg, 10.0f, 30.0f) * segFactor * immobileAngleScale;

                    Matrix4x4 srcBoneRotRh = SourceMath.ExtractRotationMatrix(scene.Bones[srcIdx].WorldMatrix);
                    var proj = ProjectPhysBoneLimitsToSourceFrame(
                        pbSpec,
                        srcBoneRotRh,
                        worldRot,
                        flip180,
                        segFactor * immobileAngleScale,
                        fallbackCone,
                        maxAngleCap,
                        wPos,
                        jiggleLen,
                        heightScale,
                        solidCollidersByIndex);

                    pbMinPitchDeg = MathF.Min(proj.MinPitchDeg, 0f);
                    pbMaxPitchDeg = MathF.Max(proj.MaxPitchDeg, 0f);
                    pbMinYawDeg = MathF.Min(proj.MinYawDeg, 0f);
                    pbMaxYawDeg = MathF.Max(proj.MaxYawDeg, 0f);
                    hasAsymPitch = proj.HasExplicitOrColliderConstraint;
                    hasAsymYaw = proj.HasExplicitOrColliderConstraint;
                    pbAngleLimit = Math.Clamp(
                        MathF.Max(MathF.Max(MathF.Abs(pbMinPitchDeg), MathF.Abs(pbMaxPitchDeg)),
                                  MathF.Max(MathF.Abs(pbMinYawDeg), MathF.Abs(pbMaxYawDeg))),
                        1.5f, maxAngleCap);
                    pbYawLimit = Math.Clamp(MathF.Max(MathF.Abs(pbMinYawDeg), MathF.Abs(pbMaxYawDeg)), 1.5f, pbAngleLimit);

                    if (hasExplicitLimit || proj.HasColliderClip)
                    {
                        pbPitchBounce = 0.0f;
                        pbYawBounce = 0.0f;
                        pbPitchFriction = 2.0f;
                        pbYawFriction = 1.0f;
                    }
                }
            }

            // Fallback inward stop-wall for head-adjacent chains that have neither explicit LimitType nor colliders:
            // Local +Y = outward normal uOut (away from skull/face), so negative pitch swings INWARD into skull/face.
            if (isJiggle && isHeadOrNeckAttached && hasHeadOutwardNormal)
            {
                bool hasExplicitLimitType = pbSpec is not null &&
                    !string.IsNullOrWhiteSpace(pbSpec.LimitType) &&
                    !pbSpec.LimitType.Equals("None", StringComparison.OrdinalIgnoreCase);
                bool isLockedMicro = pbSpec is not null && pbSpec.Immobile >= 0.99f;

                if (!hasExplicitLimitType && !isLockedMicro)
                {
                    hasAsymPitch = true;
                    hasPbParams = true;
                    float inwardWall = isFrontHeadChain ? -1.5f : (isSideHeadChain ? -2.0f : -2.5f);
                    pbMinPitchDeg = MathF.Min(0f, MathF.Max(pbMinPitchDeg, inwardWall));
                    pbMaxPitchDeg = Math.Clamp(MathF.Max(pbMaxPitchDeg, 15.0f), 0f, 30.0f);
                    pbAngleLimit = MathF.Max(pbAngleLimit, MathF.Max(MathF.Abs(pbMinPitchDeg), pbMaxPitchDeg));
                    pbPitchBounce = 0.0f;
                    pbYawBounce = 0.0f;
                    pbPitchFriction = 2.0f;
                    pbYawFriction = 1.0f;
                }
                else if (!isLockedMicro)
                {
                    float inwardWall = isFrontHeadChain ? -1.5f : (isSideHeadChain ? -2.0f : -2.5f);
                    if (pbMinPitchDeg < inwardWall)
                    {
                        pbMinPitchDeg = MathF.Min(0f, inwardWall);
                        pbMaxPitchDeg = MathF.Max(pbMaxPitchDeg, 0f);
                        hasAsymPitch = true;
                    }
                }
            }

            // Short lower-limb / foot / pelvis chains (<= 3.0") vibrate rapidly on gait impulses;
            // cap stiffness <= 50, damping >= 16, tip_mass <= 1.5 to keep shoes/sock cuffs/hem ribbons steady.
            if (isJiggle && isLowerBodyAttached && jiggleLen <= 3.0f)
            {
                pbStiffness = MathF.Min(pbStiffness, 50.0f);
                pbDamping = MathF.Max(pbDamping, 16.0f);
                pbTipMass = MathF.Min(pbTipMass, 1.5f);
                hasPbParams = true;
            }

            int newId = proportionBones.Count;
            var newBone = new SmdBone
            {
                Id = newId,
                Name = safeName,
                ParentId = finalParentId,
                LocalPosition = localPos,
                LocalRotationEuler = localEuler,
                IsJiggleBone = isJiggle,
                IsFromVrcPhysBone = pbSpec is not null,
                IsFrontHairBone = isFrontHair,
                IsSkirtBone = isSkirtBone,
                JiggleLengthInches = jiggleLen,
                HasPhysBoneSpec = hasPbParams,
                PhysBoneStiffness = pbStiffness,
                PhysBoneDamping = pbDamping,
                PhysBoneAngleLimitDeg = pbAngleLimit,
                PhysBoneYawLimitDeg = pbYawLimit,
                PhysBoneTipMass = pbTipMass,
                HasAsymmetricPitchConstraint = hasAsymPitch,
                PhysBoneMinPitchDeg = pbMinPitchDeg,
                PhysBoneMaxPitchDeg = pbMaxPitchDeg,
                HasAsymmetricYawConstraint = hasAsymYaw,
                PhysBoneMinYawDeg = pbMinYawDeg,
                PhysBoneMaxYawDeg = pbMaxYawDeg,
                PhysBonePitchBounce = pbPitchBounce,
                PhysBoneYawBounce = pbYawBounce,
                PhysBonePitchFriction = pbPitchFriction,
                PhysBoneYawFriction = pbYawFriction
            };
            newBone.LocalMatrix = SourceMath.ComposeLocalMatrix(newBone.LocalPosition, newBone.LocalRotationEuler);
            newBone.WorldMatrix = newBone.LocalMatrix * parentBone.WorldMatrix;
            proportionBones.Add(newBone);
            srcToFinal[srcIdx] = newId;

            int chainRootParent = chainRootFinalParentByFinalId.TryGetValue(finalParentId, out int inheritedRootParent)
                ? inheritedRootParent
                : finalParentId;
            if (!isContainerHub)
                chainRootFinalParentByFinalId[newId] = chainRootParent;

            if (headChainDepth >= 0)
            {
                headChainDepthByFinalId[newId] = headChainDepth;
                headChainIsFrontHairByFinalId[newId] = isFrontHair;
                headChainIsSpringByFinalId[newId] = chainIsSpring;
            }
            if (isLockedHeadChain)
            {
                lockedHeadChainByFinalId.Add(newId);
            }
            if (springChainDepth >= 0 && !isContainerHub)
            {
                springChainDepthByFinalId[newId] = springChainDepth;
            }
            if (isJiggle)
            {
                // Atomic Chain Group key:
                // - Skirt rings or sibling chains sharing (chainRootParent, normalizedPrefix) allocate all-or-nothing
                //   so a skirt ring (e.g. 8 hem_* bones) NEVER splits into half jiggle + half rigid!
                string normPrefix = NormalizeAtomicChainPrefix(sb.Name);
                string atomicKey = !string.IsNullOrEmpty(normPrefix)
                    ? $"ring:{chainRootParent}:{normPrefix}"
                    : (pbSpec is not null
                        ? $"pb:{pbSpec.RootBoneIndex}"
                        : $"chain:{chainRootParent}:{newId}");
                jiggleCandidates.Add((newBone, keptSubtreeWeight.GetValueOrDefault(srcIdx, srcWeightSum[srcIdx]), atomicKey));
            }
        }

        // Enforce global $JiggleBone budget (default 72, dynamically capped to Source 126 - nonJiggleBoneCount)
        // using Atomic Chain Group allocation (whole chain/ring goes in or stays rigid together).
        int nonJiggleBoneCount = Math.Max(refSkeleton.Count, proportionBones.Count - jiggleCandidates.Count);
        int hardSourceJiggleCeiling = Math.Max(0, 126 - nonJiggleBoneCount);
        int maxJiggleBones = Math.Clamp(options.MaxJiggleBoneCount, 0, hardSourceJiggleCeiling);
        if (jiggleCandidates.Count > maxJiggleBones)
        {
            var groups = jiggleCandidates
                .GroupBy(c => c.AtomicGroupKey, StringComparer.OrdinalIgnoreCase)
                .Select(g => (
                    Key: g.Key,
                    Bones: g.Select(x => x.Bone).ToList(),
                    TotalWeight: g.Sum(x => x.SubtreeWeight),
                    MinBoneId: g.Min(x => x.Bone.Id)))
                .OrderByDescending(g => g.TotalWeight)
                .ThenBy(g => g.MinBoneId)
                .ToList();

            int usedJiggle = 0;
            int rejectedCount = 0;
            foreach (var grp in groups)
            {
                if (usedJiggle + grp.Bones.Count <= maxJiggleBones)
                {
                    usedJiggle += grp.Bones.Count;
                }
                else
                {
                    foreach (var b in grp.Bones)
                    {
                        b.IsJiggleBone = false;
                        rejectedCount++;
                    }
                }
            }
            if (rejectedCount > 0)
            {
                warnings.Add($"Capped jigglebones from {jiggleCandidates.Count} to {usedJiggle} (budget {maxJiggleBones}) using atomic chain-group allocation.");
            }
        }

        // Map any remaining collapsed/unmapped source bones to their virtual limb driver or nearest surviving ancestor
        for (int i = 0; i < scene.Bones.Count; i++)
        {
            if (srcIdxToValveName.ContainsKey(i) || auxKeepSet.Contains(i)) continue;
            int cur = i;
            int resolved = coreNameToFinalId["ValveBiped.Bip01_Pelvis"];
            while (cur >= 0)
            {
                if (virtualCoreDriverBySrc.TryGetValue(cur, out int driverCore) &&
                    srcIdxToValveName.ContainsKey(driverCore))
                {
                    resolved = srcToFinal[driverCore];
                    break;
                }
                if (cur != i && (srcIdxToValveName.ContainsKey(cur) || auxKeepSet.Contains(cur)))
                {
                    resolved = srcToFinal[cur];
                    break;
                }
                cur = scene.Bones[cur].ParentIndex;
            }
            srcToFinal[i] = resolved;
        }

        return (proportionBones, srcToFinal, collapsedCount, warnings);
    }

    private static List<int> TopologicalOrder(HashSet<int> subset, List<AvatarBone> allBones)
    {
        var result = new List<int>(subset.Count);
        var visited = new HashSet<int>();

        void Visit(int idx)
        {
            if (!visited.Add(idx)) return;
            int p = allBones[idx].ParentIndex;
            if (p >= 0 && subset.Contains(p)) Visit(p);
            result.Add(idx);
        }

        foreach (int idx in subset.OrderBy(x => x))
            Visit(idx);

        return result;
    }

    /// <summary>
    /// Pure topological &amp; Humanoid-role check for facial detail bones (zero bone-name string matching).
    /// Identifies Humanoid Eye/Jaw bones, their descendants, and non-spring direct children of Head.
    /// </summary>
    internal static bool IsFacialDetailBone(AvatarScene scene, int boneIdx)
    {
        if (scene is null || (uint)boneIdx >= (uint)scene.Bones.Count)
            return false;

        var bone = scene.Bones[boneIdx];
        if (bone.HumanoidRole is HumanoidBone.LeftEye or HumanoidBone.RightEye or HumanoidBone.Jaw)
            return true;

        if (bone.IsSpringBone)
            return false;

        // Descendant of LeftEye / RightEye / Jaw (e.g. eyelid, pupil, tongue, teeth chains)
        int cur = bone.ParentIndex;
        int guard = 0;
        while (cur >= 0 && cur < scene.Bones.Count && guard++ < 32)
        {
            var parentRole = scene.Bones[cur].HumanoidRole;
            if (parentRole is HumanoidBone.LeftEye or HumanoidBone.RightEye or HumanoidBone.Jaw)
                return true;
            if (parentRole == HumanoidBone.Head)
                break;
            cur = scene.Bones[cur].ParentIndex;
        }

        // Direct non-spring child of Head (e.g. brow, cheek, nose, lip detail bones regardless of naming language)
        int p = bone.ParentIndex;
        if (p >= 0 && p < scene.Bones.Count &&
            scene.Bones[p].HumanoidRole == HumanoidBone.Head &&
            !bone.IsSpringBone)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Pure geometric check replacing name-based head accessory detection: distinguishes upward-extending
    /// or crown-mounted accessories (kemono ears, horns, hats, crowns) from downward-hanging front bangs.
    /// </summary>
    private static bool IsUpwardOrCrownHeadAccessory(
        int rootSrcIdx,
        Dictionary<int, List<int>> keptChildrenSrc,
        Vector3[] srcWorldPos,
        Vector3 headWorldPos)
    {
        if ((uint)rootSrcIdx >= (uint)srcWorldPos.Length)
            return false;

        Vector3 rootPos = srcWorldPos[rootSrcIdx];
        int maxDepth = 0;
        Vector3 tipSum = Vector3.Zero;
        int tipCount = 0;

        void Walk(int idx, int depth)
        {
            if (!keptChildrenSrc.TryGetValue(idx, out var kids) || kids.Count == 0)
            {
                if (depth > maxDepth)
                {
                    maxDepth = depth;
                    tipSum = srcWorldPos[idx];
                    tipCount = 1;
                }
                else if (depth == maxDepth)
                {
                    tipSum += srcWorldPos[idx];
                    tipCount++;
                }
                return;
            }
            for (int i = 0; i < kids.Count; i++)
                Walk(kids[i], depth + 1);
        }

        Walk(rootSrcIdx, 0);
        if (tipCount == 0)
            return true;

        Vector3 avgTip = tipSum / tipCount;
        // Downward-hanging front hair bangs descend meaningfully in Source -Z; upward/horizontal chains are accessories
        if (avgTip.Z >= rootPos.Z - 0.25f)
            return true;

        // High crown attachments whose tip never descends below head bone center
        if (rootPos.Z > headWorldPos.Z + 3.5f && avgTip.Z > headWorldPos.Z)
            return true;

        return false;
    }

    private static HashSet<int> DetectGeometricSkirtCageBones(
        List<int> auxOrdered,
        Dictionary<int, int> keptParentSrc,
        Dictionary<int, List<int>> keptChildrenSrc,
        Dictionary<int, int> nearestCoreBySrc,
        Dictionary<int, bool> isContainerHubBySrc,
        Vector3[] srcWorldPos,
        int pelvisFinalId,
        int spineFinalId,
        Vector3 pelvisWorldPos)
    {
        var result = new HashSet<int>();
        const float minAngularSpanRad = 75f * MathF.PI / 180f;

        // Gather downward-extending candidate strand roots attached under Pelvis/Spine
        var candidatesByGroup = new Dictionary<int, List<(int RootSrc, float Azimuth)>>();
        var allPelvisCandidates = new List<(int RootSrc, float Azimuth)>();

        void CollectSubtree(int srcIdx, List<int> outList)
        {
            outList.Add(srcIdx);
            if (keptChildrenSrc.TryGetValue(srcIdx, out var kids))
            {
                for (int i = 0; i < kids.Count; i++)
                    CollectSubtree(kids[i], outList);
            }
        }

        void FindDeepestTip(int srcIdx, int depth, ref int maxDepth, ref Vector3 tipSum, ref int tipCount)
        {
            if (!keptChildrenSrc.TryGetValue(srcIdx, out var kids) || kids.Count == 0)
            {
                if (depth > maxDepth)
                {
                    maxDepth = depth;
                    tipSum = srcWorldPos[srcIdx];
                    tipCount = 1;
                }
                else if (depth == maxDepth)
                {
                    tipSum += srcWorldPos[srcIdx];
                    tipCount++;
                }
                return;
            }
            for (int i = 0; i < kids.Count; i++)
                FindDeepestTip(kids[i], depth + 1, ref maxDepth, ref tipSum, ref tipCount);
        }

        foreach (int idx in auxOrdered)
        {
            int coreId = nearestCoreBySrc.GetValueOrDefault(idx, -1);
            if (coreId != pelvisFinalId && coreId != spineFinalId) continue;
            if (isContainerHubBySrc.GetValueOrDefault(idx)) continue;

            int kp = keptParentSrc.GetValueOrDefault(idx, -1);
            bool isStrandRoot = kp < 0 || isContainerHubBySrc.GetValueOrDefault(kp);
            if (!isStrandRoot) continue;

            Vector3 rPos = srcWorldPos[idx];
            if (rPos.Z > pelvisWorldPos.Z + 3.0f || rPos.Z < pelvisWorldPos.Z - 24.0f)
                continue;

            int maxDepth = 0;
            Vector3 tipSum = rPos;
            int tipCount = 1;
            FindDeepestTip(idx, 0, ref maxDepth, ref tipSum, ref tipCount);
            Vector3 tipPos = tipSum / Math.Max(1, tipCount);

            float rootRx = rPos.X - pelvisWorldPos.X;
            float rootRy = rPos.Y - pelvisWorldPos.Y;
            float rootRad = float.Hypot(rootRx, rootRy);

            float tipRx = tipPos.X - pelvisWorldPos.X;
            float tipRy = tipPos.Y - pelvisWorldPos.Y;
            float tipRad = float.Hypot(tipRx, tipRy);

            if (maxDepth >= 1)
            {
                Vector3 delta = tipPos - rPos;
                float len = delta.Length();
                if (len <= 0.5f) continue;
                // Significant downward component (-Z in Source Z-Up) allows A-line / flared skirts
                // while rejecting horizontal rear-extending tails or wings.
                if (tipPos.Z >= rPos.Z - 0.5f || (-delta.Z) < 0.45f * len)
                    continue;
                if (rootRad < 0.8f && tipRad < 1.5f)
                    continue;
            }
            else
            {
                // Single-segment skirt panel below pelvis with clear radial offset
                if (rPos.Z >= pelvisWorldPos.Z - 0.5f || rootRad < 1.2f)
                    continue;
            }

            float az = rootRad >= 0.4f
                ? MathF.Atan2(rootRy, rootRx)
                : MathF.Atan2(tipRy, tipRx);

            int groupKey = kp >= 0 ? kp : -(coreId + 1);
            if (!candidatesByGroup.TryGetValue(groupKey, out var groupList))
            {
                groupList = [];
                candidatesByGroup[groupKey] = groupList;
            }
            groupList.Add((idx, az));
            if (coreId == pelvisFinalId)
                allPelvisCandidates.Add((idx, az));
        }

        void MarkIfSurroundingCage(List<(int RootSrc, float Azimuth)> group)
        {
            if (group.Count < 3) return;
            var angles = new float[group.Count];
            for (int i = 0; i < group.Count; i++) angles[i] = group[i].Azimuth;
            Array.Sort(angles);

            float maxGap = (2f * MathF.PI) - (angles[^1] - angles[0]);
            for (int i = 1; i < angles.Length; i++)
            {
                float gap = angles[i] - angles[i - 1];
                if (gap > maxGap) maxGap = gap;
            }

            float angularSpan = (2f * MathF.PI) - maxGap;
            if (angularSpan < minAngularSpanRad) return;

            var subtree = new List<int>();
            for (int i = 0; i < group.Count; i++)
            {
                subtree.Clear();
                CollectSubtree(group[i].RootSrc, subtree);
                for (int k = 0; k < subtree.Count; k++)
                    result.Add(subtree[k]);
            }
        }

        foreach (var group in candidatesByGroup.Values)
            MarkIfSurroundingCage(group);

        MarkIfSurroundingCage(allPelvisCandidates);
        return result;
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        if (MathF.Abs(edge1 - edge0) <= 1e-6f) return x >= edge1 ? 1f : 0f;
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static FaceNormalProxyContext BuildFaceNormalProxyContext(
        AvatarScene scene,
        List<SmdBone> proportionSkeleton,
        Vector3[] srcBoneWorldPos,
        int[] srcToFinalBone,
        IEnumerable<(AvatarMeshPart Part, Vector3[] Positions)> partPositions)
    {
        int headFinalId = -1;
        for (int i = 0; i < proportionSkeleton.Count; i++)
        {
            if (proportionSkeleton[i].Name.Equals("ValveBiped.Bip01_Head1", StringComparison.OrdinalIgnoreCase))
            {
                headFinalId = proportionSkeleton[i].Id;
                break;
            }
        }
        if (headFinalId < 0)
            return default;

        var eyeSrcBones = new HashSet<int>();
        var facialDetailSrcBones = new HashSet<int>();
        var springOrPhysSrcBones = new HashSet<int>();

        // Collect all active PhysBone chain bones (excluding ignored subtrees and immobile >= 0.99)
        var srcChildren = new Dictionary<int, List<int>>();
        for (int i = 0; i < scene.Bones.Count; i++)
        {
            int p = scene.Bones[i].ParentIndex;
            if (p >= 0 && p < scene.Bones.Count)
            {
                if (!srcChildren.TryGetValue(p, out var kids))
                {
                    kids = [];
                    srcChildren[p] = kids;
                }
                kids.Add(i);
            }
        }

        if (scene.PhysBones.Count > 0)
        {
            foreach (var pb in scene.PhysBones)
            {
                // Keep all active VRCPhysBone chains (including high-Immobile wings/ornaments);
                // only skip explicit angular limits < 1 deg or invalid/ignored roots.
                string limType = pb.LimitType ?? "None";
                bool hasExplicitLimit = limType.Equals("Angle", StringComparison.OrdinalIgnoreCase) ||
                                        limType.Equals("Hinge", StringComparison.OrdinalIgnoreCase) ||
                                        limType.Equals("Polar", StringComparison.OrdinalIgnoreCase);
                if (hasExplicitLimit && MathF.Max(pb.MaxAngleX, pb.MaxAngleZ) < 1.0f) continue;
                if (pb.RootBoneIndex < 0 || pb.RootBoneIndex >= scene.Bones.Count) continue;
                var ignoreSet = new HashSet<int>(pb.IgnoreBoneIndices);
                if (ignoreSet.Contains(pb.RootBoneIndex)) continue;

                var stack = new Stack<int>();
                stack.Push(pb.RootBoneIndex);
                while (stack.Count > 0)
                {
                    int bIdx = stack.Pop();
                    if (ignoreSet.Contains(bIdx)) continue;
                    springOrPhysSrcBones.Add(bIdx);
                    if (srcChildren.TryGetValue(bIdx, out var kids))
                    {
                        foreach (int k in kids)
                        {
                            if (!ignoreSet.Contains(k))
                                stack.Push(k);
                        }
                    }
                }
            }
        }

        int leftEyeSrc = -1;
        int rightEyeSrc = -1;
        for (int i = 0; i < scene.Bones.Count; i++)
        {
            var b = scene.Bones[i];
            if (b.IsSpringBone)
                springOrPhysSrcBones.Add(i);

            if (b.HumanoidRole == HumanoidBone.LeftEye)
            {
                leftEyeSrc = i;
                eyeSrcBones.Add(i);
                facialDetailSrcBones.Add(i);
            }
            else if (b.HumanoidRole == HumanoidBone.RightEye)
            {
                rightEyeSrc = i;
                eyeSrcBones.Add(i);
                facialDetailSrcBones.Add(i);
            }
            else if (b.HumanoidRole == HumanoidBone.Jaw)
            {
                facialDetailSrcBones.Add(i);
            }
            else if (!springOrPhysSrcBones.Contains(i) && IsFacialDetailBone(scene, i))
            {
                facialDetailSrcBones.Add(i);
            }
        }

        Vector3 headBonePos = proportionSkeleton[headFinalId].WorldPosition;
        bool hasEyeBones = leftEyeSrc >= 0 && rightEyeSrc >= 0 &&
                           leftEyeSrc < srcBoneWorldPos.Length && rightEyeSrc < srcBoneWorldPos.Length;
        Vector3 leftEyePos = hasEyeBones ? srcBoneWorldPos[leftEyeSrc] : Vector3.Zero;
        Vector3 rightEyePos = hasEyeBones ? srcBoneWorldPos[rightEyeSrc] : Vector3.Zero;

        bool anyPartHasFaceSignals = false;
        Vector3 headMin = new(float.PositiveInfinity);
        Vector3 headMax = new(float.NegativeInfinity);
        int headVertCount = 0;

        Span<(int Bone, float Weight)> wp = stackalloc (int, float)[4];
        foreach (var (part, positions) in partPositions)
        {
            if (part.BlendShapes.Count > 0)
                anyPartHasFaceSignals = true;

            int count = Math.Min(part.Vertices.Count, positions.Length);
            for (int i = 0; i < count; i++)
            {
                part.Vertices[i].Weights.GetPairs(wp);
                float rigidHeadW = 0f;
                for (int k = 0; k < 4; k++)
                {
                    int sb = wp[k].Bone;
                    float w = wp[k].Weight;
                    if (w <= 1e-6f || sb < 0 || sb >= scene.Bones.Count) continue;
                    var role = scene.Bones[sb].HumanoidRole;
                    if (role is HumanoidBone.LeftEye or HumanoidBone.RightEye or HumanoidBone.Jaw)
                        anyPartHasFaceSignals = true;
                    if (!springOrPhysSrcBones.Contains(sb) &&
                        sb < srcToFinalBone.Length &&
                        srcToFinalBone[sb] == headFinalId)
                    {
                        rigidHeadW += w;
                    }
                }

                if (rigidHeadW >= 0.5f)
                {
                    Vector3 p = positions[i];
                    if (MathF.Abs(p.X - headBonePos.X) <= 6.5f &&
                        MathF.Abs(p.Y - headBonePos.Y) <= 6.5f &&
                        p.Z >= headBonePos.Z - 1.5f &&
                        p.Z <= headBonePos.Z + 11.0f)
                    {
                        headMin = Vector3.Min(headMin, p);
                        headMax = Vector3.Max(headMax, p);
                        headVertCount++;
                    }
                }
            }
        }

        Vector3 headCenter;
        float headRadius;
        float eyeDiscRadius = 1.0f;

        if (hasEyeBones)
        {
            Vector3 eyeMid = 0.5f * (leftEyePos + rightEyePos);
            float interEye = Vector3.Distance(leftEyePos, rightEyePos);
            headRadius = Math.Clamp(interEye * 1.45f, 3.2f, 6.0f);
            // Source forward is -Y, so skull sphere center sits behind the eyes along +Y
            headCenter = new Vector3(eyeMid.X, eyeMid.Y + headRadius * 0.65f, eyeMid.Z - headRadius * 0.08f);
            eyeDiscRadius = Math.Clamp(interEye * 0.44f, 0.75f, 1.8f);
        }
        else if (headVertCount >= 4)
        {
            float spanX = headMax.X - headMin.X;
            headRadius = Math.Clamp(spanX > 1.0f ? spanX * 0.5f : 4.2f, 3.2f, 5.8f);
            float centerZ = headBonePos.Z + Math.Clamp((headMax.Z - headBonePos.Z) * 0.48f, 2.0f, 5.5f);
            headCenter = new Vector3(headBonePos.X, 0.5f * (headMin.Y + headMax.Y) + 0.1f * headRadius, centerZ);
        }
        else
        {
            headRadius = 4.2f;
            headCenter = new Vector3(headBonePos.X, headBonePos.Y + 0.4f, headBonePos.Z + 3.0f);
        }

        return new FaceNormalProxyContext
        {
            Enabled = true,
            HeadFinalId = headFinalId,
            HeadSphereCenter = headCenter,
            HeadRadius = headRadius,
            HasEyeBones = hasEyeBones,
            LeftEyePos = leftEyePos,
            RightEyePos = rightEyePos,
            EyeDiscRadius = eyeDiscRadius,
            AnyScenePartHasFaceSignals = anyPartHasFaceSignals,
            EyeSrcBones = eyeSrcBones,
            FacialDetailSrcBones = facialDetailSrcBones,
            SpringOrPhysSrcBones = springOrPhysSrcBones
        };
    }

    private static bool HasPartFaceSignals(AvatarMeshPart part, in FaceNormalProxyContext ctx)
    {
        if (!ctx.Enabled) return false;
        if (part.BlendShapes.Count > 0) return true;
        if (ctx.EyeSrcBones is null && ctx.FacialDetailSrcBones is null) return false;

        Span<(int Bone, float Weight)> wp = stackalloc (int, float)[4];
        for (int i = 0; i < part.Vertices.Count; i++)
        {
            part.Vertices[i].Weights.GetPairs(wp);
            for (int k = 0; k < 4; k++)
            {
                int sb = wp[k].Bone;
                if (wp[k].Weight <= 0.01f || sb < 0) continue;
                if (ctx.EyeSrcBones is not null && ctx.EyeSrcBones.Contains(sb))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Preserves 100% of artist/Unity native smooth vertex normals.
    /// Only computes a geometric triangle normal fallback when the input normal is degenerate (near-zero length).
    /// </summary>
    private static Vector3 ResolvePreservedOrGeometricNormal(Vector3[] positions, int vertexIndex, Vector3 rawNormal)
    {
        if (rawNormal.LengthSquared() > 1e-10f)
            return Vector3.Normalize(rawNormal);

        int triBase = (vertexIndex / 3) * 3;
        if (triBase + 2 < positions.Length)
        {
            Vector3 face = Vector3.Cross(positions[triBase + 1] - positions[triBase], positions[triBase + 2] - positions[triBase]);
            if (face.LengthSquared() > 1e-12f)
                return Vector3.Normalize(face);
        }

        return Vector3.UnitZ;
    }

    /// <summary>
    /// Refined anime face &amp; eye concave normal proxy (zero mesh/material name hardcoding):
    /// - Remaps recessed eyeball/sclera concave-bowl normals strongly toward soft forward-upward (-Y, +Z ~ +0.18)
    ///   so eye sockets never fall into dark shadow under overhead or flashlight lighting.
    /// - Applies a gentle forward-dome uplift floor to core front-hemisphere facial skin inside the head ellipsoid
    ///   while preserving artist smooth shading and leaving spring hair, helmets, hoods, and body geometry untouched.
    /// </summary>
    private static Vector3 RemapAnimeFaceOrEyeNormal(
        Vector3 pos,
        Vector3 rawNormal,
        ReadOnlySpan<(int Bone, float Weight)> srcWeights,
        int[] srcToFinalBone,
        bool partHasFaceSignals,
        in FaceNormalProxyContext ctx)
    {
        Vector3 n0 = rawNormal.LengthSquared() > 1e-10f ? Vector3.Normalize(rawNormal) : Vector3.UnitZ;
        if (!ctx.Enabled) return n0;
        if (ctx.AnyScenePartHasFaceSignals && !partHasFaceSignals) return n0;

        float eyeWeight = 0f;
        float facialDetailWeight = 0f;
        float rigidHeadWeight = 0f;
        float springWeight = 0f;

        for (int k = 0; k < srcWeights.Length; k++)
        {
            int sb = srcWeights[k].Bone;
            float w = srcWeights[k].Weight;
            if (w <= 1e-6f || sb < 0) continue;

            if (ctx.SpringOrPhysSrcBones is not null && ctx.SpringOrPhysSrcBones.Contains(sb))
            {
                springWeight += w;
                continue;
            }
            if (ctx.EyeSrcBones is not null && ctx.EyeSrcBones.Contains(sb))
                eyeWeight += w;
            if (ctx.FacialDetailSrcBones is not null && ctx.FacialDetailSrcBones.Contains(sb))
                facialDetailWeight += w;
            if (sb < srcToFinalBone.Length && srcToFinalBone[sb] == ctx.HeadFinalId)
                rigidHeadWeight += w;
        }

        // Never distort dynamic hair strands, kemono ears, or hat-strap PhysBones
        if (springWeight >= 0.25f)
            return n0;

        Vector3 rel = pos - ctx.HeadSphereCenter;

        // 1. Eye / sclera concave bowl vertices: blend 88% toward forward-upward (-Y + +Z~0.18)
        //    to eliminate recessed eye-socket darkening while keeping subtle horizontal eye-ball curvature.
        bool isEyeBoneVert = eyeWeight >= 0.25f;
        bool isInEyeSocket = ctx.HasEyeBones &&
                             rel.Y < -0.20f * ctx.HeadRadius &&
                             n0.Y < 0.25f &&
                             (Vector3.Distance(pos, ctx.LeftEyePos) <= ctx.EyeDiscRadius ||
                              Vector3.Distance(pos, ctx.RightEyePos) <= ctx.EyeDiscRadius);
        if (isEyeBoneVert || (rigidHeadWeight >= 0.50f && isInEyeSocket))
        {
            float sideSign = (pos.X - ctx.HeadSphereCenter.X) >= 0f ? 1f : -1f;
            Vector3 eyeTarget = Vector3.Normalize(new Vector3(0.10f * sideSign, -0.978f, 0.18f));
            Vector3 blendedEye = Vector3.Lerp(n0, eyeTarget, 0.88f);
            return blendedEye.LengthSquared() > 1e-10f ? Vector3.Normalize(blendedEye) : eyeTarget;
        }

        // 2. Core front-hemisphere facial skin inside head ellipsoid: gentle forward uplift floor
        //    (excludes helmets/hoods/ears/back-of-head and preserves artist native normal detail).
        if (facialDetailWeight < 0.25f && rigidHeadWeight < 0.50f)
            return n0;
        if (n0.Y >= 0.25f)
            return n0;
        if (!partHasFaceSignals && n0.Y >= -0.25f)
            return n0;

        float r = MathF.Max(ctx.HeadRadius, 2.5f);
        if (rel.Y >= -0.12f * r || rel.Y <= -1.35f * r)
            return n0;
        if (MathF.Abs(rel.X) > 0.92f * r || rel.Z < -0.95f * r || rel.Z > 0.95f * r)
            return n0;

        float ex = rel.X / (0.92f * r);
        float ey = rel.Y / (1.35f * r);
        float ez = rel.Z / (0.98f * r);
        float eDist = MathF.Sqrt(ex * ex + ey * ey + ez * ez);
        float maxEDist = partHasFaceSignals ? 1.05f : 0.92f;
        if (eDist > maxEDist)
            return n0;

        Vector3 radialDir = rel.LengthSquared() > 1e-6f ? Vector3.Normalize(rel) : new Vector3(0f, -1f, 0f);
        Vector3 domeN = Vector3.Normalize(Vector3.Lerp(new Vector3(0f, -1f, 0.08f), radialDir, 0.45f));
        float edgeFade = 1.0f - SmoothStep(maxEDist - 0.25f, maxEDist, eDist);
        float blend = 0.45f * edgeFade;
        Vector3 blended = Vector3.Lerp(n0, domeN, blend);
        return blended.LengthSquared() > 1e-10f ? Vector3.Normalize(blended) : domeN;
    }

    private static bool IsLowerBodyCoreBoneName(string name) =>
        name.Equals("ValveBiped.Bip01_Pelvis", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("_Thigh", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("_Calf", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("_Foot", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("_Toe0", StringComparison.OrdinalIgnoreCase);

    private readonly struct WeightPostProcessContext
    {
        public int CoreBoneCount { get; init; }
        public bool SkirtThighBlend { get; init; }
        public bool HasUpperChest { get; init; }
        public bool HasRealLeftForearmConstraint { get; init; }
        public bool HasRealRightForearmConstraint { get; init; }
        public int PelvisId { get; init; }
        public int SpineId { get; init; }
        public int Spine1Id { get; init; }
        public int Spine2Id { get; init; }
        public int Spine4Id { get; init; }
        public float PelvisZ { get; init; }
        public float SpineZ { get; init; }
        public float Spine2Z { get; init; }
        public float Spine4Z { get; init; }
        public int LeftThighId { get; init; }
        public int RightThighId { get; init; }
        public int LeftCalfId { get; init; }
        public int RightCalfId { get; init; }
        public int LeftForearmId { get; init; }
        public int RightForearmId { get; init; }
        public int LeftUlnaId { get; init; }
        public int RightUlnaId { get; init; }
        public int LeftHandId { get; init; }
        public int RightHandId { get; init; }
        public float LeftUlnaTwistRatio { get; init; }
        public float RightUlnaTwistRatio { get; init; }
        public float LegColliderClearanceInches { get; init; }
        public HashSet<int> PelvisSkirtOrJiggleBoneIds { get; init; }
        public Dictionary<int, (int ParentCoreId, int SourceCoreId, float SourceRatio)>? RotationConstraintFinalBoneSplits { get; init; }
        public Dictionary<int, (int ParentCoreId, int SourceCoreId, float SourceRatio)>? RotationConstraintCollapsedSrcSplits { get; init; }

        public static WeightPostProcessContext FromCompiledContext(CompiledRetargetContext ctx) => new()
        {
            CoreBoneCount = ctx.CoreBoneCount,
            SkirtThighBlend = ctx.SkirtThighBlend,
            HasUpperChest = ctx.HasUpperChest,
            HasRealLeftForearmConstraint = ctx.HasRealLeftForearmConstraint,
            HasRealRightForearmConstraint = ctx.HasRealRightForearmConstraint,
            PelvisId = ctx.PelvisId,
            SpineId = ctx.SpineId,
            Spine1Id = ctx.Spine1Id,
            Spine2Id = ctx.Spine2Id,
            Spine4Id = ctx.Spine4Id,
            PelvisZ = ctx.PelvisZ,
            SpineZ = ctx.SpineZ,
            Spine2Z = ctx.Spine2Z,
            Spine4Z = ctx.Spine4Z,
            LeftThighId = ctx.LeftThighId,
            RightThighId = ctx.RightThighId,
            LeftCalfId = ctx.LeftCalfId,
            RightCalfId = ctx.RightCalfId,
            LeftForearmId = ctx.LeftForearmId,
            RightForearmId = ctx.RightForearmId,
            LeftUlnaId = ctx.LeftUlnaId,
            RightUlnaId = ctx.RightUlnaId,
            LeftHandId = ctx.LeftHandId,
            RightHandId = ctx.RightHandId,
            LeftUlnaTwistRatio = ctx.LeftUlnaTwistRatio,
            RightUlnaTwistRatio = ctx.RightUlnaTwistRatio,
            LegColliderClearanceInches = ctx.LegColliderClearanceInches,
            PelvisSkirtOrJiggleBoneIds = ctx.PelvisSkirtOrJiggleBoneIds,
            RotationConstraintFinalBoneSplits = ctx.RotationConstraintFinalBoneSplits,
            RotationConstraintCollapsedSrcSplits = ctx.RotationConstraintCollapsedSrcSplits
        };
    }

    private static WeightPostProcessContext BuildWeightPostProcessContext(
        AvatarScene scene,
        List<SmdBone> proportionSkeleton,
        int[] srcToFinalBone,
        int coreBoneCount,
        bool skirtThighBlend,
        float heightScale)
    {
        var finalByName = proportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
        int GetId(string name) => finalByName.TryGetValue(name, out var b) ? b.Id : -1;

        int pelvisId = GetId("ValveBiped.Bip01_Pelvis");
        if (pelvisId < 0) pelvisId = 0;
        int spineId = GetId("ValveBiped.Bip01_Spine");
        int spine1Id = GetId("ValveBiped.Bip01_Spine1");
        int spine2Id = GetId("ValveBiped.Bip01_Spine2");
        int spine4Id = GetId("ValveBiped.Bip01_Spine4");
        int lThighId = GetId("ValveBiped.Bip01_L_Thigh");
        int rThighId = GetId("ValveBiped.Bip01_R_Thigh");
        int lCalfId = GetId("ValveBiped.Bip01_L_Calf");
        int rCalfId = GetId("ValveBiped.Bip01_R_Calf");
        int lForearmId = GetId("ValveBiped.Bip01_L_Forearm");
        int rForearmId = GetId("ValveBiped.Bip01_R_Forearm");
        int lUlnaId = GetId("ValveBiped.Bip01_L_Ulna");
        int rUlnaId = GetId("ValveBiped.Bip01_R_Ulna");
        int lHandId = GetId("ValveBiped.Bip01_L_Hand");
        int rHandId = GetId("ValveBiped.Bip01_R_Hand");

        // Compute actual forearm -> _Ulna twist split ratios from Unity RotationConstraints when available
        float leftUlnaTwistRatio = 0.55f;
        float rightUlnaTwistRatio = 0.55f;
        bool hasRealLeftForearmConstraint = false;
        bool hasRealRightForearmConstraint = false;
        if (scene.RotationConstraints.Count > 0 || scene.Constraints.Count > 0)
        {
            float maxLeft = 0f;
            float maxRight = 0f;
            void InspectForearmConstraint(int targetBoneIdx, float globalWeight, IEnumerable<(int BoneIndex, float Weight)> sources)
            {
                if (targetBoneIdx < 0 || targetBoneIdx >= scene.Bones.Count) return;
                if (globalWeight <= 1e-3f) return;

                int cur = scene.Bones[targetBoneIdx].ParentIndex;
                HumanoidBone forearmRole = HumanoidBone.None;
                while (cur >= 0 && cur < scene.Bones.Count)
                {
                    var role = scene.Bones[cur].HumanoidRole;
                    if (role != HumanoidBone.None)
                    {
                        if (role is HumanoidBone.LeftLowerArm or HumanoidBone.RightLowerArm)
                            forearmRole = role;
                        break;
                    }
                    cur = scene.Bones[cur].ParentIndex;
                }
                if (forearmRole == HumanoidBone.None) return;

                HumanoidBone expectedHand = forearmRole == HumanoidBone.LeftLowerArm
                    ? HumanoidBone.LeftHand
                    : HumanoidBone.RightHand;

                foreach (var src in sources)
                {
                    if (src.BoneIndex >= 0 && src.BoneIndex < scene.Bones.Count &&
                        scene.Bones[src.BoneIndex].HumanoidRole == expectedHand)
                    {
                        float eff = Math.Clamp(src.Weight * globalWeight, 0f, 1f);
                        if (forearmRole == HumanoidBone.LeftLowerArm)
                        {
                            maxLeft = MathF.Max(maxLeft, eff);
                            hasRealLeftForearmConstraint = true;
                        }
                        else
                        {
                            maxRight = MathF.Max(maxRight, eff);
                            hasRealRightForearmConstraint = true;
                        }
                    }
                }
            }

            foreach (var rc in scene.RotationConstraints)
                InspectForearmConstraint(rc.TargetBoneIndex, rc.GlobalWeight, rc.Sources.Select(s => (s.BoneIndex, s.Weight)));
            foreach (var c in scene.Constraints)
            {
                if (c.Type is BoneConstraintType.Rotation or BoneConstraintType.Parent && c.AffectsAnyRotation)
                    InspectForearmConstraint(c.TargetBoneIndex, c.GlobalWeight, c.Sources.Select(s => (s.BoneIndex, s.Weight)));
            }
            if (maxLeft > 1e-2f) leftUlnaTwistRatio = Math.Clamp(maxLeft, 0.15f, 0.90f);
            if (maxRight > 1e-2f) rightUlnaTwistRatio = Math.Clamp(maxRight, 0.15f, 0.90f);
        }

        // Compute thigh collider clearance radius from Unity PhysBoneColliders (LeftUpperLeg / RightUpperLeg)
        float legColliderClearanceInches = 3.4f;
        if (scene.PhysBoneColliders.Count > 0)
        {
            float maxLegRadiusInches = 0f;
            foreach (var col in scene.PhysBoneColliders)
            {
                HumanoidBone role = col.HumanBone;
                if (role == HumanoidBone.None && col.BoneIndex >= 0 && col.BoneIndex < scene.Bones.Count)
                    role = scene.Bones[col.BoneIndex].HumanoidRole;

                if (role is HumanoidBone.LeftUpperLeg or HumanoidBone.RightUpperLeg)
                {
                    float rInches = col.Radius * SourceMath.MetersToInches * heightScale;
                    if (rInches > maxLegRadiusInches)
                        maxLegRadiusInches = rInches;
                }
            }
            if (maxLegRadiusInches > 0.5f)
                legColliderClearanceInches = Math.Clamp(maxLegRadiusInches + 0.8f, 2.6f, 6.5f);
        }

        // Collect all Pelvis-descendant non-core skirt/jiggle bones for skirt thigh-envelope blending
        var coreIds = new HashSet<int>();
        foreach (var b in proportionSkeleton)
        {
            if (b.Name.StartsWith("ValveBiped.", StringComparison.OrdinalIgnoreCase))
                coreIds.Add(b.Id);
        }

        var pelvisSkirtOrJiggle = new HashSet<int>();
        foreach (var b in proportionSkeleton)
        {
            if (coreIds.Contains(b.Id)) continue;
            bool inSkirtChain = b.IsSkirtBone;
            int cur = b.ParentId;
            while (!inSkirtChain && cur >= 0 && cur < proportionSkeleton.Count && !coreIds.Contains(cur))
            {
                if (proportionSkeleton[cur].IsSkirtBone)
                    inSkirtChain = true;
                cur = proportionSkeleton[cur].ParentId;
            }
            if (inSkirtChain)
            {
                pelvisSkirtOrJiggle.Add(b.Id);
            }
        }

        // Build non-spring explicit RotationConstraint shoulder/sleeve weight split table:
        // redistributes skinning weights of rigid RotationConstraint collar/shoulder/sleeve helper bones
        // proportionally between (ParentCoreDriver, SourceCoreDriver) so Source Engine (which lacks runtime
        // RotationConstraint evaluation on arbitrary aux bones) preserves smooth shoulder/armpit deformation.
        Dictionary<int, (int ParentCoreId, int SourceCoreId, float SourceRatio)>? rotSplitByFinalId = null;
        Dictionary<int, (int ParentCoreId, int SourceCoreId, float SourceRatio)>? rotSplitByCollapsedSrc = null;
        if (scene.RotationConstraints.Count > 0 || scene.Constraints.Count > 0)
        {
            var upperArmOrTorsoCoreIds = new HashSet<int>();
            foreach (string cname in new[]
            {
                "ValveBiped.Bip01_Spine2", "ValveBiped.Bip01_Spine4",
                "ValveBiped.Bip01_L_Clavicle", "ValveBiped.Bip01_R_Clavicle",
                "ValveBiped.Bip01_L_UpperArm", "ValveBiped.Bip01_R_UpperArm",
                "ValveBiped.Bip01_L_Forearm", "ValveBiped.Bip01_R_Forearm",
                "ValveBiped.Bip01_L_Hand", "ValveBiped.Bip01_R_Hand"
            })
            {
                int cid = GetId(cname);
                if (cid >= 0) upperArmOrTorsoCoreIds.Add(cid);
            }

            int ResolveFinalCoreDriver(int srcBoneIdx)
            {
                if (srcBoneIdx < 0 || srcBoneIdx >= srcToFinalBone.Length) return -1;
                int cur = srcToFinalBone[srcBoneIdx];
                int guard = 0;
                while (cur >= 0 && cur < proportionSkeleton.Count && guard++ < proportionSkeleton.Count)
                {
                    if (coreIds.Contains(cur))
                        return cur;
                    cur = proportionSkeleton[cur].ParentId;
                }
                return -1;
            }

            void InspectShoulderSleeveRotationConstraint(
                int targetSrcIdx,
                float globalWeight,
                IEnumerable<(int BoneIndex, float Weight)> sources)
            {
                if (targetSrcIdx < 0 || targetSrcIdx >= scene.Bones.Count || targetSrcIdx >= srcToFinalBone.Length) return;
                if (globalWeight <= 1e-3f) return;
                var targetSrcBone = scene.Bones[targetSrcIdx];
                if (targetSrcBone.HumanoidRole != HumanoidBone.None) return;

                int targetFinalId = srcToFinalBone[targetSrcIdx];
                if (targetFinalId < 0 || targetFinalId >= proportionSkeleton.Count) return;
                if (targetFinalId >= coreBoneCount && proportionSkeleton[targetFinalId].IsJiggleBone) return;
                if (targetSrcBone.IsSpringBone) return;

                int parentSrcIdx = targetSrcBone.ParentIndex;
                int parentCoreId = parentSrcIdx >= 0 ? ResolveFinalCoreDriver(parentSrcIdx) : -1;
                if (parentCoreId < 0 || !upperArmOrTorsoCoreIds.Contains(parentCoreId)) return;

                int bestSourceCoreId = -1;
                float bestSourceEffW = 0f;
                foreach (var (srcIdx, srcW) in sources)
                {
                    if (srcIdx < 0 || srcIdx >= scene.Bones.Count || srcW <= 1e-3f) continue;
                    int sCore = ResolveFinalCoreDriver(srcIdx);
                    if (sCore < 0 || sCore == parentCoreId || !upperArmOrTorsoCoreIds.Contains(sCore)) continue;

                    // Skip forearm -> hand twist constraints (already handled by ValveBiped _Ulna twist split)
                    bool isForearmToHand =
                        (parentCoreId == lForearmId && sCore == lHandId) ||
                        (parentCoreId == rForearmId && sCore == rHandId);
                    if (isForearmToHand) continue;

                    float effW = Math.Clamp(globalWeight * srcW, 0f, 1f);
                    if (effW > bestSourceEffW)
                    {
                        bestSourceEffW = effW;
                        bestSourceCoreId = sCore;
                    }
                }

                if (bestSourceCoreId < 0 || bestSourceEffW < 0.05f) return;

                if (targetFinalId >= coreBoneCount)
                {
                    rotSplitByFinalId ??= [];
                    rotSplitByFinalId[targetFinalId] = (parentCoreId, bestSourceCoreId, bestSourceEffW);
                }
                else
                {
                    rotSplitByCollapsedSrc ??= [];
                    rotSplitByCollapsedSrc[targetSrcIdx] = (parentCoreId, bestSourceCoreId, bestSourceEffW);
                }
            }

            foreach (var rc in scene.RotationConstraints)
                InspectShoulderSleeveRotationConstraint(rc.TargetBoneIndex, rc.GlobalWeight, rc.Sources.Select(s => (s.BoneIndex, s.Weight)));
            foreach (var c in scene.Constraints)
            {
                if (c.Type == BoneConstraintType.Rotation && c.AffectsAnyRotation)
                    InspectShoulderSleeveRotationConstraint(c.TargetBoneIndex, c.GlobalWeight, c.Sources.Select(s => (s.BoneIndex, s.Weight)));
            }
        }

        float GetZ(int id) => (id >= 0 && id < proportionSkeleton.Count) ? proportionSkeleton[id].WorldPosition.Z : 0f;

        return new WeightPostProcessContext
        {
            CoreBoneCount = coreBoneCount,
            SkirtThighBlend = skirtThighBlend,
            HasUpperChest = scene.Bones.Any(b => b.HumanoidRole == HumanoidBone.UpperChest),
            HasRealLeftForearmConstraint = hasRealLeftForearmConstraint,
            HasRealRightForearmConstraint = hasRealRightForearmConstraint,
            PelvisId = pelvisId,
            SpineId = spineId,
            Spine1Id = spine1Id,
            Spine2Id = spine2Id,
            Spine4Id = spine4Id,
            PelvisZ = GetZ(pelvisId),
            SpineZ = GetZ(spineId),
            Spine2Z = GetZ(spine2Id),
            Spine4Z = GetZ(spine4Id),
            LeftThighId = lThighId,
            RightThighId = rThighId,
            LeftCalfId = lCalfId,
            RightCalfId = rCalfId,
            LeftForearmId = lForearmId,
            RightForearmId = rForearmId,
            LeftUlnaId = lUlnaId,
            RightUlnaId = rUlnaId,
            LeftHandId = lHandId,
            RightHandId = rHandId,
            LeftUlnaTwistRatio = leftUlnaTwistRatio,
            RightUlnaTwistRatio = rightUlnaTwistRatio,
            LegColliderClearanceInches = legColliderClearanceInches,
            PelvisSkirtOrJiggleBoneIds = pelvisSkirtOrJiggle,
            RotationConstraintFinalBoneSplits = rotSplitByFinalId,
            RotationConstraintCollapsedSrcSplits = rotSplitByCollapsedSrc
        };
    }

    private static void ApplyVertexWeightPostProcessing(
        ref Vector3 vPos,
        Vector3 vNrm,
        Dictionary<int, float> accum,
        List<SmdBone> proportionSkeleton,
        in WeightPostProcessContext ctx)
    {
        // 0. Non-spring explicit RotationConstraint shoulder/sleeve weight split:
        //    redistribute rigid constraint bone weights between (ParentCoreDriver, SourceCoreDriver).
        if (ctx.RotationConstraintFinalBoneSplits is { Count: > 0 })
        {
            List<(int TargetId, int ParentCoreId, int SourceCoreId, float Ratio, float Weight)>? pendingSplits = null;
            foreach (var (bId, bw) in accum)
            {
                if (bw > 1e-6f && ctx.RotationConstraintFinalBoneSplits.TryGetValue(bId, out var split))
                {
                    pendingSplits ??= [];
                    pendingSplits.Add((bId, split.ParentCoreId, split.SourceCoreId, split.SourceRatio, bw));
                }
            }
            if (pendingSplits is not null)
            {
                foreach (var (targetId, parentCoreId, sourceCoreId, ratio, w) in pendingSplits)
                {
                    accum.Remove(targetId);
                    float wSrc = w * ratio;
                    float wPar = w - wSrc;
                    if (wPar > 1e-6f)
                        accum[parentCoreId] = accum.TryGetValue(parentCoreId, out float pp) ? pp + wPar : wPar;
                    if (wSrc > 1e-6f)
                        accum[sourceCoreId] = accum.TryGetValue(sourceCoreId, out float ps) ? ps + wSrc : wSrc;
                }
            }
        }

        float nonCoreWeight = 0f;
        foreach (var (bId, bw) in accum)
        {
            if (bw > 1e-6f && bId >= ctx.CoreBoneCount)
                nonCoreWeight += bw;
        }

        // 1. Smooth Bernstein spine weight subdivision (strictly limited to core Spine..UpperChest weights,
        //    never swallowing or crowding out custom child bones such as chest bows or back plushies)
        if (nonCoreWeight <= 1e-3f)
        {
            if (!ctx.HasUpperChest)
            {
                if (ctx.SpineId >= 0 && ctx.Spine1Id >= 0 && ctx.Spine2Id >= 0 && ctx.Spine4Id >= 0)
                {
                    float wS = accum.GetValueOrDefault(ctx.SpineId);
                    float wC = accum.GetValueOrDefault(ctx.Spine4Id);
                    float wTot = wS + wC;
                    float wPelvis = accum.GetValueOrDefault(ctx.PelvisId);
                    if (wTot > 1e-4f &&
                        (wTot + wPelvis) >= 0.35f &&
                        vPos.Z >= ctx.PelvisZ - 1.0f &&
                        vPos.Z <= ctx.Spine4Z + 1.5f)
                    {
                        bool bothWeighted = wS > 1e-3f && wC > 1e-3f;
                        bool insideSpan = vPos.Z > ctx.SpineZ + 0.15f && vPos.Z < ctx.Spine4Z - 0.15f && wTot >= 0.45f;
                        if (bothWeighted || insideSpan)
                        {
                            float uW = wC / wTot;
                            float uZ = Math.Clamp((vPos.Z - ctx.SpineZ) / MathF.Max(1.0f, ctx.Spine4Z - ctx.SpineZ), 0f, 1f);
                            float u = bothWeighted ? (0.65f * uW + 0.35f * uZ) : uZ;
                            if (vPos.Z > ctx.SpineZ + 0.25f && vPos.Z < ctx.Spine4Z - 0.25f)
                                u = Math.Clamp(u, 0.04f, 0.96f);

                            float om = 1f - u;
                            accum[ctx.SpineId] = wTot * om * om * om;
                            accum[ctx.Spine1Id] = accum.GetValueOrDefault(ctx.Spine1Id) + wTot * 3f * u * om * om;
                            accum[ctx.Spine2Id] = accum.GetValueOrDefault(ctx.Spine2Id) + wTot * 3f * u * u * om;
                            accum[ctx.Spine4Id] = wTot * u * u * u;
                        }
                    }
                }
            }
            else if (ctx.SpineId >= 0 && ctx.Spine1Id >= 0 && ctx.Spine2Id >= 0)
            {
                float wS = accum.GetValueOrDefault(ctx.SpineId);
                float wS2 = accum.GetValueOrDefault(ctx.Spine2Id);
                float wTot = wS + wS2;
                float wPelvis = accum.GetValueOrDefault(ctx.PelvisId);
                if (wTot > 1e-4f &&
                    (wTot + wPelvis) >= 0.35f &&
                    vPos.Z >= ctx.PelvisZ - 1.0f &&
                    vPos.Z <= ctx.Spine2Z + 1.5f)
                {
                    bool bothWeighted = wS > 1e-3f && wS2 > 1e-3f;
                    bool insideSpan = vPos.Z > ctx.SpineZ + 0.25f && vPos.Z < ctx.Spine2Z - 0.25f && wTot >= 0.45f;
                    if (bothWeighted || insideSpan)
                    {
                        float uW = wS2 / wTot;
                        float uZ = Math.Clamp((vPos.Z - ctx.SpineZ) / MathF.Max(1.0f, ctx.Spine2Z - ctx.SpineZ), 0f, 1f);
                        float u = bothWeighted ? (0.65f * uW + 0.35f * uZ) : uZ;
                        if (vPos.Z > ctx.SpineZ + 0.25f && vPos.Z < ctx.Spine2Z - 0.25f)
                            u = Math.Clamp(u, 0.04f, 0.96f);

                        float om = 1f - u;
                        accum[ctx.SpineId] = wTot * om * om;
                        accum[ctx.Spine1Id] = accum.GetValueOrDefault(ctx.Spine1Id) + wTot * 2f * u * om;
                        accum[ctx.Spine2Id] = wTot * u * u;
                    }
                }
            }
        }

        // 2. Third-person forearm / cuff -> _Ulna twist split (only when no real forearm RotationConstraint exists
        //    on that arm AND vertex carries no custom auxiliary wrist-accessory weights)
        if (nonCoreWeight <= 1e-3f)
        {
            if (!ctx.HasRealLeftForearmConstraint)
                ApplyForearmToUlnaTransfer(vPos, accum, proportionSkeleton, ctx.LeftForearmId, ctx.LeftUlnaId, ctx.LeftHandId, ctx.LeftUlnaTwistRatio);
            if (!ctx.HasRealRightForearmConstraint)
                ApplyForearmToUlnaTransfer(vPos, accum, proportionSkeleton, ctx.RightForearmId, ctx.RightUlnaId, ctx.RightHandId, ctx.RightUlnaTwistRatio);
        }

        // 3. Gentle thigh sharing ONLY for 100% boneless dead skirts bound strictly to core Pelvis/Spine.
        //    STRICTLY FORBIDDEN on any vertex carrying non-ValveBiped custom/physics weights (Tail, hem_*, skirt bones,
        //    ribbons, coat hems), and NEVER mutates vertex coordinates (vPos)!
        if (nonCoreWeight <= 1e-4f &&
            ctx.SkirtThighBlend && ctx.LeftThighId >= 0 && ctx.RightThighId >= 0 &&
            ctx.PelvisId >= 0 && ctx.PelvisId < proportionSkeleton.Count)
        {
            Vector3 pelvisPos = proportionSkeleton[ctx.PelvisId].WorldPosition;
            float pelvisZ = pelvisPos.Z;
            if (vPos.Z < pelvisZ - 0.35f && vPos.Z > pelvisZ - 20.0f)
            {
                Vector3 lThighPos = proportionSkeleton[ctx.LeftThighId].WorldPosition;
                Vector3 rThighPos = proportionSkeleton[ctx.RightThighId].WorldPosition;
                Vector3 lAxis = ComputeThighCenterAtZ(lThighPos, ctx.LeftCalfId >= 0 ? proportionSkeleton[ctx.LeftCalfId].WorldPosition : (Vector3?)null, vPos.Z);
                Vector3 rAxis = ComputeThighCenterAtZ(rThighPos, ctx.RightCalfId >= 0 ? proportionSkeleton[ctx.RightCalfId].WorldPosition : (Vector3?)null, vPos.Z);

                float rLeft = float.Hypot(vPos.X - lAxis.X, vPos.Y - lAxis.Y);
                float rRight = float.Hypot(vPos.X - rAxis.X, vPos.Y - rAxis.Y);
                float rThigh = MathF.Min(rLeft, rRight);

                float totalW = 0f;
                float pelvisOrSpineW = 0f;
                float legW = 0f;
                foreach (var (bId, bw) in accum)
                {
                    if (bw <= 1e-6f) continue;
                    totalW += bw;
                    if (bId == ctx.PelvisId || bId == ctx.SpineId) pelvisOrSpineW += bw;
                    if (bId == ctx.LeftThighId || bId == ctx.RightThighId ||
                        bId == ctx.LeftCalfId || bId == ctx.RightCalfId)
                        legW += bw;
                }

                float thighZ = 0.5f * (lThighPos.Z + rThighPos.Z);
                if (totalW > 1e-4f &&
                    rThigh < 6.5f &&
                    vPos.Z < thighZ - 1.2f &&
                    vPos.Z >= pelvisZ - 18.0f &&
                    (pelvisOrSpineW / totalW) >= 0.70f &&
                    (legW / totalW) < 0.25f)
                {
                    float depthT = SmoothStep(1.2f, 5.0f, thighZ - vPos.Z);
                    if (depthT > 1e-4f)
                    {
                        float gentleFollow = float.Lerp(0.50f, 0.32f, Math.Clamp((rThigh - 2.6f) / 3.4f, 0f, 1f));
                        float thighWeight = Math.Clamp(depthT * gentleFollow, 0f, 0.55f);

                        float wL = SmoothStep(-1.6f, 1.6f, vPos.X);
                        float wR = 1f - wL;

                        float scale = (1f - thighWeight) / totalW;
                        var keys = accum.Keys.ToArray();
                        for (int k = 0; k < keys.Length; k++)
                            accum[keys[k]] *= scale;

                        if (wL > 1e-5f)
                            accum[ctx.LeftThighId] = accum.GetValueOrDefault(ctx.LeftThighId) + thighWeight * wL;
                        if (wR > 1e-5f)
                            accum[ctx.RightThighId] = accum.GetValueOrDefault(ctx.RightThighId) + thighWeight * wR;
                    }
                }
            }
        }

        // 4. Midline hem cap cross-leg weight damper (e.g., knitted tunic/sweater bottom cap spanning across X=0
        //    below the hip joint whose left/right halves were auto-weighted to opposing UpperLeg.L / UpperLeg.R bones).
        //    Strictly scoped below the crotch on downward-facing hem caps only, never touching tight shorts/socks/inner-thigh walls.
        if (nonCoreWeight <= 1e-4f &&
            ctx.LeftThighId >= 0 && ctx.RightThighId >= 0 &&
            ctx.PelvisId >= 0 && ctx.PelvisId < proportionSkeleton.Count)
        {
            Vector3 lThighPos = proportionSkeleton[ctx.LeftThighId].WorldPosition;
            Vector3 rThighPos = proportionSkeleton[ctx.RightThighId].WorldPosition;
            float thighZ = 0.5f * (lThighPos.Z + rThighPos.Z);
            float thighHalfSpan = MathF.Max(1.8f, 0.5f * MathF.Abs(lThighPos.X - rThighPos.X));
            float absX = MathF.Abs(vPos.X);

            if (vPos.Z < thighZ - 1.5f &&
                vPos.Z >= proportionSkeleton[ctx.PelvisId].WorldPosition.Z - 18.0f &&
                absX < thighHalfSpan * 1.15f &&
                vNrm.Z < -0.62f)
            {
                float wL = accum.GetValueOrDefault(ctx.LeftThighId);
                float wR = accum.GetValueOrDefault(ctx.RightThighId);
                float legSum = wL + wR;
                if (legSum > 0.30f)
                {
                    float centerT = 1f - SmoothStep(thighHalfSpan * 0.20f, thighHalfSpan * 1.15f, absX);
                    float dampFactor = MathF.Max(0.72f, centerT * 0.85f);

                    float toPelvis = legSum * dampFactor;
                    float remainLeg = legSum - toPelvis;

                    // Smoothly symmetrize remaining thigh weights near the midline so adjacent vertices
                    // across X=0 never yank in opposite directions during wide crouch/run leg splits.
                    float symL = SmoothStep(-thighHalfSpan * 1.1f, thighHalfSpan * 1.1f, vPos.X);
                    float symR = 1f - symL;
                    float origLFrac = wL / legSum;
                    float origRFrac = wR / legSum;
                    float symBlend = MathF.Max(0.65f, centerT);
                    float finalLFrac = float.Lerp(origLFrac, symL, symBlend);
                    float finalRFrac = float.Lerp(origRFrac, symR, symBlend);

                    accum[ctx.LeftThighId] = remainLeg * finalLFrac;
                    accum[ctx.RightThighId] = remainLeg * finalRFrac;
                    accum[ctx.PelvisId] = accum.GetValueOrDefault(ctx.PelvisId) + toPelvis;
                }
            }
        }
    }

    private static void ApplyForearmToUlnaTransfer(
        Vector3 vPos,
        Dictionary<int, float> accum,
        List<SmdBone> proportionSkeleton,
        int forearmId,
        int ulnaId,
        int handId,
        float twistRatio)
    {
        if (forearmId < 0 || ulnaId < 0 || handId < 0) return;
        if (accum.GetValueOrDefault(ulnaId) > 1e-4f) return;
        if (!accum.TryGetValue(forearmId, out float wForearm) || wForearm <= 1e-4f) return;

        Vector3 forearmPos = proportionSkeleton[forearmId].WorldPosition;
        Vector3 handPos = proportionSkeleton[handId].WorldPosition;
        Vector3 seg = handPos - forearmPos;
        float segLenSq = seg.LengthSquared();
        if (segLenSq <= 1e-4f) return;

        float axialT = Math.Clamp(Vector3.Dot(vPos - forearmPos, seg) / segLenSq, 0f, 1f);
        float transfer = wForearm * SmoothStep(0.25f, 0.88f, axialT) * Math.Clamp(twistRatio, 0.1f, 0.95f);
        if (transfer > 1e-5f)
        {
            accum[forearmId] = wForearm - transfer;
            accum[ulnaId] = accum.GetValueOrDefault(ulnaId) + transfer;
        }
    }

    private static Vector3 ComputeThighCenterAtZ(Vector3 thighPos, Vector3? calfPos, float z)
    {
        if (!calfPos.HasValue) return new Vector3(thighPos.X, thighPos.Y, z);
        float dz = thighPos.Z - calfPos.Value.Z;
        if (MathF.Abs(dz) <= 1e-3f) return new Vector3(thighPos.X, thighPos.Y, z);
        float t = Math.Clamp((thighPos.Z - z) / dz, 0f, 1f);
        return Vector3.Lerp(thighPos, calfPos.Value, t);
    }

    private static string SanitizeBoneName(string raw, HashSet<string> used)
    {
        Span<char> buf = stackalloc char[Math.Min(raw.Length, 48)];
        int len = 0;
        foreach (char c in raw)
        {
            if (len >= buf.Length) break;
            buf[len++] = (char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-') ? c : '_';
        }
        string baseName = len > 0 ? new string(buf[..len]) : "aux_bone";
        if (baseName.StartsWith("ValveBiped.", StringComparison.OrdinalIgnoreCase))
            baseName = "Aux_" + baseName["ValveBiped.".Length..];

        string candidate = baseName;
        int suffix = 1;
        while (used.Contains(candidate))
        {
            candidate = $"{baseName}_{suffix++}";
        }
        return candidate;
    }

    public static RetargetedVertex CreateTop3NormalizedVertex(
        Vector3 pos,
        Vector3 nrm,
        Vector2 uv,
        IReadOnlyDictionary<int, float> weights,
        int fallbackBone)
    {
        int b0 = fallbackBone, b1 = 0, b2 = 0;
        float w0 = 0f, w1 = 0f, w2 = 0f;

        foreach (var (b, w) in weights)
        {
            if (w <= 1e-6f) continue;
            if (w > w0)
            {
                b2 = b1; w2 = w1;
                b1 = b0; w1 = w0;
                b0 = b; w0 = w;
            }
            else if (w > w1)
            {
                b2 = b1; w2 = w1;
                b1 = b; w1 = w;
            }
            else if (w > w2)
            {
                b2 = b; w2 = w;
            }
        }

        float sum = w0 + w1 + w2;
        if (sum <= 1e-6f)
        {
            return new RetargetedVertex
            {
                Position = pos,
                Normal = nrm,
                Uv = uv,
                Bone0 = fallbackBone,
                Weight0 = 1.0f,
                LinkCount = 1
            };
        }

        w0 /= sum;
        w1 /= sum;
        w2 /= sum;

        int links = 1;
        if (w1 > 1e-5f) links = 2;
        if (w2 > 1e-5f) links = 3;

        // Re-normalize strictly to 1.0 across active links
        if (links == 1) { w0 = 1.0f; w1 = 0f; w2 = 0f; }
        else if (links == 2) { float s2 = w0 + w1; w0 /= s2; w1 = 1.0f - w0; w2 = 0f; }
        else { float s3 = w0 + w1 + w2; w0 /= s3; w1 /= s3; w2 = Math.Max(0f, 1.0f - w0 - w1); }

        return new RetargetedVertex
        {
            Position = pos,
            Normal = nrm,
            Uv = uv,
            Bone0 = b0,
            Bone1 = b1,
            Bone2 = b2,
            Weight0 = w0,
            Weight1 = w1,
            Weight2 = w2,
            LinkCount = links
        };
    }

    private static RetargetedMeshPart RetargetPartGeometryOnly(
        AvatarMeshPart sourcePart,
        PartExportMode mode,
        float heightScale,
        bool flip180,
        Vector3 preDqsRootShift,
        float postGroundDelta,
        DualQuaternion[] boneRetargetDqs,
        int[] srcToFinalBone,
        List<SmdBone> proportionSkeleton,
        in WeightPostProcessContext weightCtx)
    {
        int vertCount = sourcePart.Vertices.Count;
        var transformedPos = new Vector3[vertCount];
        var transformedNrm = new Vector3[vertCount];
        var zAdjust = new Vector3(0f, 0f, postGroundDelta);
        Span<(int Bone, float Weight)> weightPairs = stackalloc (int, float)[4];

        for (int i = 0; i < vertCount; i++)
        {
            var srcVert = sourcePart.Vertices[i];
            var pos = SourceMath.MetersYUpToSourceInches(srcVert.Position, heightScale, flip180) + preDqsRootShift;
            var nrm = SourceMath.DirectionYUpToSource(srcVert.Normal, flip180);

            srcVert.Weights.GetPairs(weightPairs);
            DualQuaternion blendedDq = BlendDualQuaternions(weightPairs, boneRetargetDqs, out bool hasWeights);
            if (hasWeights)
            {
                pos = blendedDq.TransformPoint(pos);
                nrm = blendedDq.TransformNormal(nrm);
            }
            if (postGroundDelta != 0f)
                pos += zAdjust;

            transformedPos[i] = pos;
            transformedNrm[i] = nrm;
        }

        var rPart = new RetargetedMeshPart
        {
            Name = sourcePart.Name,
            ExportMode = mode,
            DefaultActive = sourcePart.DefaultActive
        };
        rPart.Vertices.Capacity = vertCount;

        var accum = new Dictionary<int, float>(8);
        for (int i = 0; i < vertCount; i++)
        {
            accum.Clear();
            var srcVert = sourcePart.Vertices[i];
            srcVert.Weights.GetPairs(weightPairs);

            for (int k = 0; k < 4; k++)
            {
                int srcB = weightPairs[k].Bone;
                float w = weightPairs[k].Weight;
                if (w <= 1e-6f) continue;

                if (weightCtx.RotationConstraintCollapsedSrcSplits is not null &&
                    weightCtx.RotationConstraintCollapsedSrcSplits.TryGetValue(srcB, out var collapsedSplit))
                {
                    float wSrc = w * collapsedSplit.SourceRatio;
                    float wPar = w - wSrc;
                    if (wPar > 1e-6f)
                        accum[collapsedSplit.ParentCoreId] = accum.TryGetValue(collapsedSplit.ParentCoreId, out float pp) ? pp + wPar : wPar;
                    if (wSrc > 1e-6f)
                        accum[collapsedSplit.SourceCoreId] = accum.TryGetValue(collapsedSplit.SourceCoreId, out float ps) ? ps + wSrc : wSrc;
                    continue;
                }

                int dstB = (srcB >= 0 && srcB < srcToFinalBone.Length) ? srcToFinalBone[srcB] : weightCtx.PelvisId;
                if (dstB < 0 || dstB >= proportionSkeleton.Count) dstB = weightCtx.PelvisId;
                accum[dstB] = accum.TryGetValue(dstB, out float prev) ? prev + w : w;
            }

            Vector3 vPos = transformedPos[i];
            Vector3 vNrm = ResolvePreservedOrGeometricNormal(transformedPos, i, transformedNrm[i]);
            ApplyVertexWeightPostProcessing(ref vPos, vNrm, accum, proportionSkeleton, in weightCtx);
            rPart.Vertices.Add(CreateTop3NormalizedVertex(vPos, vNrm, srcVert.Uv, accum, weightCtx.PelvisId));
        }

        foreach (var sm in sourcePart.SubMeshes)
        {
            rPart.SubMeshes.Add(new RetargetedSubMesh
            {
                MaterialIndex = sm.MaterialIndex,
                StartVertex = sm.StartVertex,
                VertexCount = sm.VertexCount
            });
        }

        return rPart;
    }

    internal static RetargetedMeshPart? BuildFirstPersonArmsMesh(
        List<RetargetedMeshPart> parts,
        List<SmdBone> worldSkeleton,
        List<SmdBone> viewmodelSkeleton,
        IReadOnlyList<AvatarMaterial>? materials = null,
        IReadOnlyList<RetargetedMeshPart>? preferredBareBodyParts = null)
    {
        var worldByName = worldSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
        var vmByName = viewmodelSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        var armBoneIds = new HashSet<int>();
        var strictArmBoneIds = new HashSet<int>();
        var distalArmBoneIds = new HashSet<int>();
        var worldToVmBone = new Dictionary<int, int>();
        var worldToVmDqs = new Dictionary<int, VmBoneDqsTransform>();
        var boneScaleXCache = new Dictionary<string, (float ScaleX, float ScaleYZ)>(StringComparer.OrdinalIgnoreCase);

        static string? GetPrimaryArmChildName(string boneName)
        {
            if (boneName.EndsWith("_Clavicle", StringComparison.OrdinalIgnoreCase)) return boneName[..^"_Clavicle".Length] + "_UpperArm";
            if (boneName.EndsWith("_UpperArm", StringComparison.OrdinalIgnoreCase)) return boneName[..^"_UpperArm".Length] + "_Forearm";
            if (boneName.EndsWith("_Forearm", StringComparison.OrdinalIgnoreCase)) return boneName[..^"_Forearm".Length] + "_Hand";
            for (int f = 0; f <= 4; f++)
            {
                if (boneName.EndsWith($"_Finger{f}", StringComparison.OrdinalIgnoreCase)) return boneName + "1";
                if (boneName.EndsWith($"_Finger{f}1", StringComparison.OrdinalIgnoreCase)) return boneName[..^1] + "2";
            }
            return null;
        }

        static string? GetDistalTipParentName(string boneName)
        {
            for (int f = 0; f <= 4; f++)
            {
                if (boneName.EndsWith($"_Finger{f}2", StringComparison.OrdinalIgnoreCase)) return boneName[..^1] + "1";
            }
            return null;
        }

        static Matrix4x4 BuildAxisScaleMatrix(Vector3 unitAxis, float sx, float syz)
        {
            float d = sx - syz;
            return new Matrix4x4(
                syz + d * unitAxis.X * unitAxis.X, d * unitAxis.X * unitAxis.Y, d * unitAxis.X * unitAxis.Z, 0f,
                d * unitAxis.Y * unitAxis.X, syz + d * unitAxis.Y * unitAxis.Y, d * unitAxis.Y * unitAxis.Z, 0f,
                d * unitAxis.Z * unitAxis.X, d * unitAxis.Z * unitAxis.Y, syz + d * unitAxis.Z * unitAxis.Z, 0f,
                0f, 0f, 0f, 1f);
        }

        // First pass: map core arm bones (UpperArm, Forearm, Hand, Finger*) with segment-proportional transforms.
        // Fold L_Clavicle / R_Clavicle weights directly into L_UpperArm / R_UpperArm so v_arms vertices bind
        // 100% to the 36 universal ValveBiped arm/finger bones present in both stock and workshop viewmodels.
        foreach (var wb in worldSkeleton)
        {
            bool isClavicle = wb.Name.Contains("_Clavicle", StringComparison.OrdinalIgnoreCase);
            bool isUpperArm = wb.Name.Contains("_UpperArm", StringComparison.OrdinalIgnoreCase);
            bool isForearm = wb.Name.Contains("_Forearm", StringComparison.OrdinalIgnoreCase);
            bool isHand = wb.Name.Contains("_Hand", StringComparison.OrdinalIgnoreCase);
            bool isFinger = wb.Name.Contains("_Finger", StringComparison.OrdinalIgnoreCase);

            if (!isClavicle && !isUpperArm && !isForearm && !isHand && !isFinger) continue;
            if (!vmByName.TryGetValue(wb.Name, out var vmb)) continue;

            int targetVmBoneId = vmb.Id;
            if (isClavicle)
            {
                string upperName = wb.Name.Replace("_Clavicle", "_UpperArm", StringComparison.OrdinalIgnoreCase);
                if (!vmByName.TryGetValue(upperName, out var vmUpper))
                    continue;
                targetVmBoneId = vmUpper.Id;
            }

            armBoneIds.Add(wb.Id);
            if (!isClavicle) strictArmBoneIds.Add(wb.Id);
            if (isForearm || isHand || isFinger) distalArmBoneIds.Add(wb.Id);
            worldToVmBone[wb.Id] = targetVmBoneId;

            Matrix4x4.Invert(wb.WorldMatrix, out var invWb);
            Matrix4x4.Invert(vmb.WorldMatrix, out var invVmb);
            Matrix4x4 wbRot = SourceMath.ExtractRotationMatrix(wb.WorldMatrix);
            Matrix4x4 invWbRot = Matrix4x4.Transpose(wbRot);

            Matrix4x4 localScalePos = Matrix4x4.Identity;
            Matrix4x4 localScaleNrm = Matrix4x4.Identity;
            Matrix4x4 rAlign = Matrix4x4.Identity;

            if (isHand)
            {
                string sidePrefix = wb.Name[..^"Hand".Length];
                float numX = 0f, denX = 0f;
                float numY = 0f, denY = 0f;
                float numZ = 0f, denZ = 0f;

                for (int f = 0; f <= 4; f++)
                {
                    string fName = sidePrefix + $"Finger{f}";
                    if (worldByName.TryGetValue(fName, out var wbF) && vmByName.TryGetValue(fName, out var vmF))
                    {
                        Vector3 pw = Vector3.Transform(wbF.WorldPosition, invWb);
                        Vector3 pv = Vector3.Transform(vmF.WorldPosition, invVmb);
                        if (MathF.Abs(pw.X) > 0.15f && pw.X * pv.X > 0f) { numX += pw.X * pv.X; denX += pw.X * pw.X; }
                        if (MathF.Abs(pw.Y) > 0.15f && pw.Y * pv.Y > 0f) { numY += pw.Y * pv.Y; denY += pw.Y * pw.Y; }
                        if (MathF.Abs(pw.Z) > 0.15f && pw.Z * pv.Z > 0f) { numZ += pw.Z * pv.Z; denZ += pw.Z * pw.Z; }
                    }
                }

                float fallbackScale = boneScaleXCache.TryGetValue(sidePrefix + "Forearm", out var faSc) ? faSc.ScaleX : 1.0f;
                float sx = (denX > 0.1f && numX > 0f) ? Math.Clamp(numX / denX, 0.60f, 1.65f) : Math.Clamp(fallbackScale, 0.60f, 1.65f);
                float sz = (denZ > 0.1f && numZ > 0f) ? Math.Clamp(numZ / denZ, 0.60f, 1.65f) : sx;
                float sy = (denY > 0.1f && numY > 0f) ? Math.Clamp(numY / denY, 0.60f, 1.65f) : Math.Clamp(0.5f * (sx + sz), 0.60f, 1.65f);

                localScalePos = Matrix4x4.CreateScale(sx, sy, sz);
                localScaleNrm = Matrix4x4.CreateScale(1f / sx, 1f / sy, 1f / sz);
            }
            else
            {
                string? childName = GetPrimaryArmChildName(wb.Name);
                if (childName is not null &&
                    worldByName.TryGetValue(childName, out var wbChild) &&
                    vmByName.TryGetValue(childName, out var vmChild))
                {
                    Vector3 pW = Vector3.Transform(wbChild.WorldPosition, invWb);
                    Vector3 pV = Vector3.Transform(vmChild.WorldPosition, invVmb);
                    float lenW = pW.Length();
                    float lenV = pV.Length();
                    if (lenW > 0.05f && lenV > 0.05f)
                    {
                        float sx = Math.Clamp(lenV / lenW, 0.55f, 1.85f);
                        float syz = Math.Clamp(MathF.Sqrt(sx), 0.78f, 1.28f);
                        boneScaleXCache[wb.Name] = (sx, syz);

                        Quaternion qAlign = SourceMath.CreateFromToRotation(pW, pV);
                        rAlign = Matrix4x4.CreateFromQuaternion(qAlign);
                        Vector3 axisW = pW / lenW;
                        localScalePos = BuildAxisScaleMatrix(axisW, sx, syz);
                        localScaleNrm = BuildAxisScaleMatrix(axisW, 1f / sx, 1f / syz);
                    }
                }
                else
                {
                    string? parentFinger = GetDistalTipParentName(wb.Name);
                    if (parentFinger is not null && boneScaleXCache.TryGetValue(parentFinger, out var tipScale))
                    {
                        localScalePos = Matrix4x4.CreateScale(tipScale.ScaleX, tipScale.ScaleYZ, tipScale.ScaleYZ);
                        localScaleNrm = Matrix4x4.CreateScale(1f / tipScale.ScaleX, 1f / tipScale.ScaleYZ, 1f / tipScale.ScaleYZ);
                    }
                }
            }

            // Exact factorization: (invWb * S_w * wb.WorldMatrix) * (invWb * rAlign * vmb.WorldMatrix)
            // == invWb * rAlign * S_v * vmb.WorldMatrix, separating positive rest-space scale from
            // pure rigid SE(3) Dual Quaternion Skinning so wrist/elbow/finger twists preserve volume.
            Matrix4x4 preScalePos = invWb * localScalePos * wb.WorldMatrix;
            Matrix4x4 preScaleNrm = invWbRot * localScaleNrm * wbRot;
            Matrix4x4 rigidMat = invWb * rAlign * vmb.WorldMatrix;
            worldToVmDqs[wb.Id] = new VmBoneDqsTransform(
                preScalePos,
                preScaleNrm,
                DualQuaternion.FromRigidMatrix(rigidMat));
        }

        // First-pass B: Data-driven dorsal centering for non-thumb fingers (Finger1..4).
        // Many VRChat anime rigs place Humanoid finger bones along the dorsal knuckle ridge so the
        // finger mesh hangs palmarly (-Y in ValveBiped finger local space), which causes Valve's
        // 1P weapon grips (e.g. v_desert_eagle.mdl front strap) to poke out through the dorsal
        // fingertips. Measure each finger chain's palmar bias in viewmodel bone-local Y and shift
        // the chain smoothly along local +Y (dorsal) so fingertips wrap cleanly outside the grip.
        {
            static string? GetNonThumbFingerChainKey(string boneName)
            {
                for (int f = 1; f <= 4; f++)
                {
                    if (boneName.EndsWith($"_L_Finger{f}", StringComparison.OrdinalIgnoreCase) ||
                        boneName.EndsWith($"_L_Finger{f}1", StringComparison.OrdinalIgnoreCase) ||
                        boneName.EndsWith($"_L_Finger{f}2", StringComparison.OrdinalIgnoreCase))
                        return $"L_Finger{f}";
                    if (boneName.EndsWith($"_R_Finger{f}", StringComparison.OrdinalIgnoreCase) ||
                        boneName.EndsWith($"_R_Finger{f}1", StringComparison.OrdinalIgnoreCase) ||
                        boneName.EndsWith($"_R_Finger{f}2", StringComparison.OrdinalIgnoreCase))
                        return $"R_Finger{f}";
                }
                return null;
            }

            var wbIdToChain = new Dictionary<int, (string ChainKey, Matrix4x4 InvVmb)>();
            foreach (var wb in worldSkeleton)
            {
                string? chainKey = GetNonThumbFingerChainKey(wb.Name);
                if (chainKey is null || !worldToVmDqs.ContainsKey(wb.Id) || !vmByName.TryGetValue(wb.Name, out var vmb))
                    continue;
                if (Matrix4x4.Invert(vmb.WorldMatrix, out var invVmb))
                    wbIdToChain[wb.Id] = (chainKey, invVmb);
            }

            if (wbIdToChain.Count > 0)
            {
                var chainYSum = new Dictionary<string, (float SumY, int Count)>(StringComparer.Ordinal);
                var sampleSourceParts = preferredBareBodyParts is { Count: > 0 } ? preferredBareBodyParts : parts;
                foreach (var part in sampleSourceParts)
                {
                    if (part.ExportMode == PartExportMode.Hidden) continue;
                    foreach (var v in part.Vertices)
                    {
                        if (v.Weight0 < 0.5f || !wbIdToChain.TryGetValue(v.Bone0, out var info))
                            continue;
                        if (!worldToVmDqs.TryGetValue(v.Bone0, out var dqs))
                            continue;
                        Vector3 scaled = Vector3.Transform(v.Position, dqs.PreScalePosMatrix);
                        Vector3 vmPos = dqs.RigidDq.TransformPoint(scaled);
                        Vector3 localVm = Vector3.Transform(vmPos, info.InvVmb);
                        var prev = chainYSum.GetValueOrDefault(info.ChainKey);
                        chainYSum[info.ChainKey] = (prev.SumY + localVm.Y, prev.Count + 1);
                    }
                }

                foreach (var wb in worldSkeleton)
                {
                    if (!wbIdToChain.TryGetValue(wb.Id, out var info)) continue;
                    if (!chainYSum.TryGetValue(info.ChainKey, out var stats) || stats.Count < 6) continue;
                    float meanLocalY = stats.SumY / stats.Count;
                    // Only apply dorsal (+Y) lift when the finger cylinder hangs palmarly below the bone axis
                    if (meanLocalY >= -0.02f) continue;

                    // Proximal phalanx gets 50% lift to blend seamlessly with palm; middle & distal get 100%
                    bool isProximal = wb.Name.EndsWith("Finger1", StringComparison.OrdinalIgnoreCase) ||
                                      wb.Name.EndsWith("Finger2", StringComparison.OrdinalIgnoreCase) ||
                                      wb.Name.EndsWith("Finger3", StringComparison.OrdinalIgnoreCase) ||
                                      wb.Name.EndsWith("Finger4", StringComparison.OrdinalIgnoreCase);
                    float fullShift = Math.Clamp(-meanLocalY + 0.06f, 0f, 0.24f);
                    float shiftY = isProximal ? fullShift * 0.5f : fullShift;

                    if (shiftY > 1e-4f && vmByName.TryGetValue(wb.Name, out var vmb))
                    {
                        var oldDqs = worldToVmDqs[wb.Id];
                        Vector3 worldDorsalOffset = Vector3.TransformNormal(new Vector3(0f, shiftY, 0f), vmb.WorldMatrix);
                        var shiftedDq = DualQuaternion.FromRotationTranslation(
                            oldDqs.RigidDq.Real,
                            oldDqs.RigidDq.ExtractTranslation() + worldDorsalOffset);
                        worldToVmDqs[wb.Id] = new VmBoneDqsTransform(
                            oldDqs.PreScalePosMatrix,
                            oldDqs.PreScaleNrmMatrix,
                            shiftedDq);
                    }
                }
            }
        }

        // Second pass: fold _Ulna twist bone directly into parent _Forearm (never _Driven_ulna)
        // so workshop weapon viewmodels lacking twist helper bones never pull vertices to origin.
        foreach (var wb in worldSkeleton)
        {
            bool isLUlna = wb.Name.Equals("ValveBiped.Bip01_L_Ulna", StringComparison.OrdinalIgnoreCase);
            bool isRUlna = wb.Name.Equals("ValveBiped.Bip01_R_Ulna", StringComparison.OrdinalIgnoreCase);
            if (!isLUlna && !isRUlna) continue;

            string sidePrefix = isLUlna ? "ValveBiped.Bip01_L_" : "ValveBiped.Bip01_R_";
            if (!worldByName.TryGetValue(sidePrefix + "Forearm", out var wbForearm) ||
                !worldToVmDqs.TryGetValue(wbForearm.Id, out var faDqs))
                continue;

            if (!vmByName.TryGetValue(sidePrefix + "Forearm", out var vmFa))
                continue;

            armBoneIds.Add(wb.Id);
            strictArmBoneIds.Add(wb.Id);
            distalArmBoneIds.Add(wb.Id);
            worldToVmBone[wb.Id] = vmFa.Id;
            worldToVmDqs[wb.Id] = faDqs;
        }

        if (strictArmBoneIds.Count == 0) return null;

        // Precompute left/right arm bone segments in upright world space for Pass 3 radial filtering
        // and proximal shoulder axial clipping.
        bool hasWorldLUpper = worldByName.TryGetValue("ValveBiped.Bip01_L_UpperArm", out var wLUpper);
        bool hasWorldLForearm = worldByName.TryGetValue("ValveBiped.Bip01_L_Forearm", out var wLForearm);
        bool hasWorldLHand = worldByName.TryGetValue("ValveBiped.Bip01_L_Hand", out var wLHand);
        bool hasWorldRUpper = worldByName.TryGetValue("ValveBiped.Bip01_R_UpperArm", out var wRUpper);
        bool hasWorldRForearm = worldByName.TryGetValue("ValveBiped.Bip01_R_Forearm", out var wRForearm);
        bool hasWorldRHand = worldByName.TryGetValue("ValveBiped.Bip01_R_Hand", out var wRHand);

        float MinDistToArmSegments(Vector3 pt, bool isLeftSide)
        {
            float best = float.PositiveInfinity;
            if (isLeftSide)
            {
                if (hasWorldLUpper && hasWorldLForearm)
                    best = MathF.Min(best, Vector3.Distance(pt, ClosestPointOnSegment(pt, wLUpper!.WorldPosition, wLForearm!.WorldPosition)));
                if (hasWorldLForearm && hasWorldLHand)
                    best = MathF.Min(best, Vector3.Distance(pt, ClosestPointOnSegment(pt, wLForearm!.WorldPosition, wLHand!.WorldPosition)));
            }
            else
            {
                if (hasWorldRUpper && hasWorldRForearm)
                    best = MathF.Min(best, Vector3.Distance(pt, ClosestPointOnSegment(pt, wRUpper!.WorldPosition, wRForearm!.WorldPosition)));
                if (hasWorldRForearm && hasWorldRHand)
                    best = MathF.Min(best, Vector3.Distance(pt, ClosestPointOnSegment(pt, wRForearm!.WorldPosition, wRHand!.WorldPosition)));
            }
            return best;
        }

        var coreArmBoneIds = new HashSet<int>(strictArmBoneIds);

        // Third pass: map only tight non-PhysBone auxiliary children under UpperArm / Forearm / Ulna / Hand / Finger*
        // (e.g. twist/helper/cuff bones within 3.5" of the arm bone axis; exclude VRCPhysBone chains & long tags/ribbons).
        foreach (var wb in worldSkeleton)
        {
            if (worldToVmBone.ContainsKey(wb.Id)) continue;
            if (wb.IsFromVrcPhysBone || wb.HasPhysBoneSpec || wb.IsJiggleBone) continue;

            bool blockedByPhysBone = false;
            int coreAncestorId = -1;
            int cur = wb.ParentId;
            while (cur >= 0)
            {
                if (coreArmBoneIds.Contains(cur))
                {
                    coreAncestorId = cur;
                    break;
                }
                var anc = worldSkeleton[cur];
                if (anc.IsFromVrcPhysBone || anc.HasPhysBoneSpec || anc.IsJiggleBone)
                {
                    blockedByPhysBone = true;
                    break;
                }
                if (anc.Name.Contains("_Clavicle", StringComparison.OrdinalIgnoreCase))
                    break; // Stop at Clavicle so collar/necklace bones do not leak
                cur = anc.ParentId;
            }

            if (blockedByPhysBone || coreAncestorId < 0 || !worldToVmBone.TryGetValue(coreAncestorId, out int vmbId))
                continue;

            bool isLeftAux = worldSkeleton[coreAncestorId].Name.Contains("_L_", StringComparison.OrdinalIgnoreCase);
            float radialDist = MinDistToArmSegments(wb.WorldPosition, isLeftAux);
            if (!float.IsInfinity(radialDist) && radialDist > 3.5f)
                continue;

            armBoneIds.Add(wb.Id);
            strictArmBoneIds.Add(wb.Id);
            if (distalArmBoneIds.Contains(coreAncestorId)) distalArmBoneIds.Add(wb.Id);
            worldToVmBone[wb.Id] = vmbId;
            worldToVmDqs[wb.Id] = worldToVmDqs[coreAncestorId];
        }

        // Build true torso/neck/head bone set (Pelvis/Spine*/Chest/Neck*/Head*, excluding Clavicle)
        // so cross-chest/back triangles with > 35% torso/head weight are dropped before DQS remapping.
        var torsoHeadBoneIds = new HashSet<int>();
        foreach (var wb in worldSkeleton)
        {
            if (armBoneIds.Contains(wb.Id)) continue;
            if (wb.Name.Contains("_Pelvis", StringComparison.OrdinalIgnoreCase) ||
                wb.Name.Contains("_Spine", StringComparison.OrdinalIgnoreCase) ||
                wb.Name.Contains("_Chest", StringComparison.OrdinalIgnoreCase) ||
                wb.Name.Contains("_Neck", StringComparison.OrdinalIgnoreCase) ||
                wb.Name.Contains("_Head", StringComparison.OrdinalIgnoreCase))
            {
                torsoHeadBoneIds.Add(wb.Id);
            }
        }
        foreach (var wb in worldSkeleton)
        {
            if (armBoneIds.Contains(wb.Id) || torsoHeadBoneIds.Contains(wb.Id)) continue;
            int cur = wb.ParentId;
            while (cur >= 0)
            {
                if (armBoneIds.Contains(cur)) break;
                if (torsoHeadBoneIds.Contains(cur))
                {
                    torsoHeadBoneIds.Add(wb.Id);
                    break;
                }
                cur = worldSkeleton[cur].ParentId;
            }
        }

        var leftWorldArmIds = new HashSet<int>();
        var rightWorldArmIds = new HashSet<int>();
        foreach (int id in armBoneIds)
        {
            string bName = worldSkeleton[id].Name;
            if (bName.Contains("_L_", StringComparison.OrdinalIgnoreCase))
                leftWorldArmIds.Add(id);
            else if (bName.Contains("_R_", StringComparison.OrdinalIgnoreCase))
                rightWorldArmIds.Add(id);
            else
            {
                int cur = worldSkeleton[id].ParentId;
                while (cur >= 0)
                {
                    string pName = worldSkeleton[cur].Name;
                    if (pName.Contains("_L_", StringComparison.OrdinalIgnoreCase)) { leftWorldArmIds.Add(id); break; }
                    if (pName.Contains("_R_", StringComparison.OrdinalIgnoreCase)) { rightWorldArmIds.Add(id); break; }
                    cur = worldSkeleton[cur].ParentId;
                }
            }
        }

        bool hasLAxis = hasWorldLUpper && hasWorldLForearm &&
                        Vector3.DistanceSquared(wLForearm!.WorldPosition, wLUpper!.WorldPosition) > 1e-4f;
        Vector3 lUpperPos = hasLAxis ? wLUpper!.WorldPosition : Vector3.Zero;
        Vector3 lForearmPos = hasLAxis ? wLForearm!.WorldPosition : Vector3.Zero;
        Vector3 lHandPos = hasWorldLHand ? wLHand!.WorldPosition : lForearmPos;
        float lUpperLen = hasLAxis ? Vector3.Distance(lForearmPos, lUpperPos) : 1f;
        Vector3 lUpperDir = hasLAxis ? (lForearmPos - lUpperPos) / lUpperLen : Vector3.UnitX;

        bool hasRAxis = hasWorldRUpper && hasWorldRForearm &&
                        Vector3.DistanceSquared(wRForearm!.WorldPosition, wRUpper!.WorldPosition) > 1e-4f;
        Vector3 rUpperPos = hasRAxis ? wRUpper!.WorldPosition : Vector3.Zero;
        Vector3 rForearmPos = hasRAxis ? wRForearm!.WorldPosition : Vector3.Zero;
        Vector3 rHandPos = hasWorldRHand ? wRHand!.WorldPosition : rForearmPos;
        float rUpperLen = hasRAxis ? Vector3.Distance(rForearmPos, rUpperPos) : 1f;
        Vector3 rUpperDir = hasRAxis ? (rForearmPos - rUpperPos) / rUpperLen : Vector3.UnitX;

        bool IsProximalShoulderVertex(RetargetedVertex v, bool isLeftSide)
        {
            if (SumWeightOnSet(v, distalArmBoneIds) >= 0.35f)
                return false;

            if (isLeftSide)
            {
                if (!hasLAxis) return false;
                float t = Vector3.Dot(v.Position - lUpperPos, lUpperDir) / lUpperLen;
                if (t >= -0.35f) return false;
                float dUpperSq = Vector3.DistanceSquared(v.Position, lUpperPos);
                float dForearmSq = Vector3.DistanceSquared(v.Position, lForearmPos);
                float dHandSq = hasWorldLHand ? Vector3.DistanceSquared(v.Position, lHandPos) : float.PositiveInfinity;
                return dUpperSq < dForearmSq && dUpperSq < dHandSq;
            }
            else
            {
                if (!hasRAxis) return false;
                float t = Vector3.Dot(v.Position - rUpperPos, rUpperDir) / rUpperLen;
                if (t >= -0.35f) return false;
                float dUpperSq = Vector3.DistanceSquared(v.Position, rUpperPos);
                float dForearmSq = Vector3.DistanceSquared(v.Position, rForearmPos);
                float dHandSq = hasWorldRHand ? Vector3.DistanceSquared(v.Position, rHandPos) : float.PositiveInfinity;
                return dUpperSq < dForearmSq && dUpperSq < dHandSq;
            }
        }

        // Spatial bounds for preventing stray hip/skirt triangles from leaking into v_arms
        float pelvisZ = worldByName.TryGetValue("ValveBiped.Bip01_Pelvis", out var wPelvis) ? wPelvis.WorldPosition.Z : 0f;
        var distalWorldPositions = new List<Vector3>(distalArmBoneIds.Count);
        float minDistalBoneZ = float.PositiveInfinity;
        foreach (int id in distalArmBoneIds)
        {
            Vector3 p = worldSkeleton[id].WorldPosition;
            distalWorldPositions.Add(p);
            if (p.Z < minDistalBoneZ) minDistalBoneZ = p.Z;
        }

        // Precompute viewmodel Forearm -> Forearm_driven -> Driven_ulna parameters for smooth wrist twist
        var leftVmForearm = BuildViewmodelForearmTwistSpec(vmByName, "ValveBiped.Bip01_L_");
        var rightVmForearm = BuildViewmodelForearmTwistSpec(vmByName, "ValveBiped.Bip01_R_");

        // Build side & distal sets in viewmodel bone space for glove inner-skin occlusion culling
        var leftVmIds = new HashSet<int>();
        var rightVmIds = new HashSet<int>();
        var leftDistalVmIds = new HashSet<int>();
        var rightDistalVmIds = new HashSet<int>();
        foreach (var vmb in viewmodelSkeleton)
        {
            bool isL = vmb.Name.Contains("_L_", StringComparison.OrdinalIgnoreCase);
            bool isR = vmb.Name.Contains("_R_", StringComparison.OrdinalIgnoreCase);
            if (!isL && !isR) continue;
            if (isL) leftVmIds.Add(vmb.Id); else rightVmIds.Add(vmb.Id);

            bool isDistal = vmb.Name.Contains("_Hand", StringComparison.OrdinalIgnoreCase) ||
                            vmb.Name.Contains("_Finger", StringComparison.OrdinalIgnoreCase) ||
                            vmb.Name.Contains("_Driven_ulna", StringComparison.OrdinalIgnoreCase);
            if (isDistal)
            {
                if (isL) leftDistalVmIds.Add(vmb.Id); else rightDistalVmIds.Add(vmb.Id);
            }
        }

        var collectedTris = new List<VmArmTriangle>();

        void CollectArmTrianglesFromParts(IEnumerable<RetargetedMeshPart> sourceParts)
        {
            foreach (var part in sourceParts)
            {
                if (part.ExportMode == PartExportMode.Hidden) continue;
                foreach (var sm in part.SubMeshes)
                {
                    AvatarMaterial? mat = (materials is not null && sm.MaterialIndex >= 0 && sm.MaterialIndex < materials.Count)
                        ? materials[sm.MaterialIndex]
                        : null;
                    bool isOpaque = IsOpaqueMaterial(mat);

                    int end = Math.Min(sm.StartVertex + sm.VertexCount, part.Vertices.Count);
                    for (int i = sm.StartVertex; i + 2 < end; i += 3)
                    {
                        var v0 = part.Vertices[i];
                        var v1 = part.Vertices[i + 1];
                        var v2 = part.Vertices[i + 2];

                        if (SumWeightOnSet(v0, torsoHeadBoneIds) > 0.35f ||
                            SumWeightOnSet(v1, torsoHeadBoneIds) > 0.35f ||
                            SumWeightOnSet(v2, torsoHeadBoneIds) > 0.35f)
                            continue;

                        if (!IsArmVertex(v0, armBoneIds, strictArmBoneIds) ||
                            !IsArmVertex(v1, armBoneIds, strictArmBoneIds) ||
                            !IsArmVertex(v2, armBoneIds, strictArmBoneIds))
                            continue;

                        // Behind-shoulder axial clip (t < -0.08 along UpperArm -> Forearm):
                        // preserves full upper-arm length so 1P arms extend naturally off the 16:9 screen edge.
                        float lWorldW = SumWeightOnSet(v0, leftWorldArmIds) + SumWeightOnSet(v1, leftWorldArmIds) + SumWeightOnSet(v2, leftWorldArmIds);
                        float rWorldW = SumWeightOnSet(v0, rightWorldArmIds) + SumWeightOnSet(v1, rightWorldArmIds) + SumWeightOnSet(v2, rightWorldArmIds);
                        bool isLeftWorld = lWorldW >= rWorldW;
                        if (IsProximalShoulderVertex(v0, isLeftWorld) ||
                            IsProximalShoulderVertex(v1, isLeftWorld) ||
                            IsProximalShoulderVertex(v2, isLeftWorld))
                            continue;

                        // Spatial filter in upright world space before remapping:
                        // block skirt/hip vertices with stray arm weights while keeping genuine A-pose hands/fingers.
                        Vector3 centroid = (v0.Position + v1.Position + v2.Position) * (1f / 3f);
                        if (centroid.Z < pelvisZ + 2.0f)
                        {
                            bool hasDistalWeight =
                                SumWeightOnSet(v0, distalArmBoneIds) >= 0.45f ||
                                SumWeightOnSet(v1, distalArmBoneIds) >= 0.45f ||
                                SumWeightOnSet(v2, distalArmBoneIds) >= 0.45f;
                            if (!hasDistalWeight || centroid.Z < minDistalBoneZ - 3.5f)
                                continue;

                            float minDistSq = float.PositiveInfinity;
                            for (int dIdx = 0; dIdx < distalWorldPositions.Count; dIdx++)
                            {
                                float dSq = Vector3.DistanceSquared(centroid, distalWorldPositions[dIdx]);
                                if (dSq < minDistSq) minDistSq = dSq;
                            }
                            if (minDistSq > 6.5f * 6.5f)
                                continue;
                        }

                        var rv0 = RemapVertexToViewmodelDqs(v0, worldToVmBone, worldToVmDqs, leftVmForearm, rightVmForearm);
                        var rv1 = RemapVertexToViewmodelDqs(v1, worldToVmBone, worldToVmDqs, leftVmForearm, rightVmForearm);
                        var rv2 = RemapVertexToViewmodelDqs(v2, worldToVmBone, worldToVmDqs, leftVmForearm, rightVmForearm);

                        float lW = SumWeightOnSet(rv0, leftVmIds) + SumWeightOnSet(rv1, leftVmIds) + SumWeightOnSet(rv2, leftVmIds);
                        float rW = SumWeightOnSet(rv0, rightVmIds) + SumWeightOnSet(rv1, rightVmIds) + SumWeightOnSet(rv2, rightVmIds);
                        bool isLeft = lW >= rW;

                        collectedTris.Add(new VmArmTriangle(sm.MaterialIndex, isOpaque, isLeft, rv0, rv1, rv2));
                    }
                }
            }
        }

        // Collect from the caller-selected 1P arm parts (or preferredBareBodyParts if explicitly supplied).
        if (preferredBareBodyParts is { Count: > 0 })
        {
            CollectArmTrianglesFromParts(preferredBareBodyParts);
        }
        else
        {
            CollectArmTrianglesFromParts(parts);
        }

        if (collectedTris.Count == 0) return null;

        // Glove inner-skin occlusion culling & cuff weight sync on distal wrist/hand/finger region
        var finalTris = CullCoveredGloveInnerSkinTriangles(collectedTris, leftDistalVmIds, rightDistalVmIds);

        // Sleeve inner-skin occlusion culling: when an outer 1P sleeve encloses the upper/forearm,
        // cull the enclosed inner body-skin triangles (keeping exposed wrist/hand/fingers intact)
        // so inner pink skin never pokes out through loose 1P sleeves (e.g. hoodie).
        finalTris = CullSleeveCoveredInnerArmTriangles(finalTris, vmByName);

        // Soft C1 radial flare compression on oversized 1P bell-cuff sleeves:
        // leaves bare arms & tight arm warmers (r <= 2.05") untouched while smoothly contracting
        // wide flared forearm/wrist cuffs (3.5"-6.0") into a safe 1P silhouette (<= 2.55") so
        // enabling wide sleeves in 1P never blocks the 51-deg crosshair during sniper/rifle reload.
        CompressExcessiveFirstPersonSleeveFlare(finalTris, vmByName);

        // Close proximal shoulder open boundary loops with a smooth cap bound 100% to UpperArm
        // (strictly within the 36 universal arm bones, reusing the arm's own material & uniform interior UV)
        // so raising the upper arm into 1P view (e.g. Rifle Deploy) never exposes a hollow dark cylinder interior.
        CapProximalArmOpenBoundaries(finalTris, vmByName, leftDistalVmIds, rightDistalVmIds);

        var trisByMat = new Dictionary<int, List<RetargetedVertex>>();
        foreach (var tri in finalTris)
        {
            if (!trisByMat.TryGetValue(tri.MaterialIndex, out var bucket))
            {
                bucket = [];
                trisByMat[tri.MaterialIndex] = bucket;
            }
            bucket.Add(tri.V0);
            bucket.Add(tri.V1);
            bucket.Add(tri.V2);
        }

        var vmPart = new RetargetedMeshPart
        {
            Name = "v_arms",
            ExportMode = PartExportMode.AlwaysVisible
        };

        foreach (var (matIdx, verts) in trisByMat)
        {
            if (verts.Count == 0) continue;
            int start = vmPart.Vertices.Count;
            vmPart.Vertices.AddRange(verts);
            vmPart.SubMeshes.Add(new RetargetedSubMesh
            {
                MaterialIndex = matIdx,
                StartVertex = start,
                VertexCount = verts.Count
            });
        }

        if (vmPart.Vertices.Count > 0)
        {
            return vmPart;
        }

        return null;
    }

    private static List<VmArmTriangle> CullSleeveCoveredInnerArmTriangles(
        List<VmArmTriangle> triangles,
        Dictionary<string, SmdBone> vmByName)
    {
        if (triangles.Count == 0)
            return triangles;

        var (triShellIds, shellAreas) = PartitionTopologicalShells(triangles);
        if (shellAreas.Length <= 1)
            return triangles;

        // Collect Hand/Finger bone IDs so exposed hands/fingers are never touched by sleeve culling
        var handFingerVmIds = new HashSet<int>();
        foreach (var vmb in vmByName.Values)
        {
            if (vmb.Name.Contains("_Hand", StringComparison.OrdinalIgnoreCase) ||
                vmb.Name.Contains("_Finger", StringComparison.OrdinalIgnoreCase))
            {
                handFingerVmIds.Add(vmb.Id);
            }
        }

        const int upperSlices = 15; // t in [-0.45, 1.05]
        const int forearmSlices = 9; // t in [0.00, 0.88] (keeps wrist/cuff transition intact)
        const int totalSlices = upperSlices + forearmSlices;
        const int sectorCount = 12;
        const float minSleeveShellArea = 2.0f;
        const float maxSleeveRadius = 6.5f;

        var keep = new bool[triangles.Count];
        Array.Fill(keep, true);
        int culledCount = 0;

        foreach (bool isLeft in new[] { true, false })
        {
            string sidePrefix = isLeft ? "ValveBiped.Bip01_L_" : "ValveBiped.Bip01_R_";
            if (!vmByName.TryGetValue(sidePrefix + "UpperArm", out var vmUpper) ||
                !vmByName.TryGetValue(sidePrefix + "Forearm", out var vmForearm) ||
                !vmByName.TryGetValue(sidePrefix + "Hand", out var vmHand))
                continue;

            Vector3 uPos = vmUpper.WorldPosition;
            Vector3 fPos = vmForearm.WorldPosition;
            Vector3 hPos = vmHand.WorldPosition;
            Vector3 uAxisRaw = fPos - uPos;
            Vector3 fAxisRaw = hPos - fPos;
            float uLen = uAxisRaw.Length();
            float fLen = fAxisRaw.Length();
            if (uLen < 1e-3f || fLen < 1e-3f) continue;

            Vector3 uAxis = uAxisRaw / uLen;
            Vector3 fAxis = fAxisRaw / fLen;

            static (Vector3 U, Vector3 V) BuildOrthoBasis(Vector3 axis)
            {
                Vector3 up = MathF.Abs(axis.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitX;
                Vector3 u = Vector3.Normalize(Vector3.Cross(up, axis));
                Vector3 v = Vector3.Cross(axis, u);
                return (u, v);
            }

            var (uBasisX, uBasisY) = BuildOrthoBasis(uAxis);
            var (fBasisX, fBasisY) = BuildOrthoBasis(fAxis);

            bool TryProjectToArmSlice(Vector3 pt, out int sliceIdx, out int sectorIdx, out float radius)
            {
                // Project onto both segments and pick the closer valid one
                float tU = Vector3.Dot(pt - uPos, uAxis) / uLen;
                Vector3 perpU = (pt - uPos) - (tU * uLen) * uAxis;
                float rU = perpU.Length();
                bool validU = tU >= -0.45f && tU <= 1.05f && rU <= maxSleeveRadius;

                float tF = Vector3.Dot(pt - fPos, fAxis) / fLen;
                Vector3 perpF = (pt - fPos) - (tF * fLen) * fAxis;
                float rF = perpF.Length();
                bool validF = tF >= 0.0f && tF <= 0.88f && rF <= maxSleeveRadius;

                if (!validU && !validF)
                {
                    sliceIdx = -1;
                    sectorIdx = -1;
                    radius = 0f;
                    return false;
                }

                bool useUpper = validU && (!validF || (tU <= 0.98f && rU <= rF + 0.15f));
                if (useUpper)
                {
                    int s = Math.Clamp((int)MathF.Floor((tU + 0.45f) / 1.50f * upperSlices), 0, upperSlices - 1);
                    float ang = MathF.Atan2(Vector3.Dot(perpU, uBasisY), Vector3.Dot(perpU, uBasisX));
                    int sec = Math.Clamp((int)MathF.Floor((ang + MathF.PI) / (2f * MathF.PI) * sectorCount), 0, sectorCount - 1);
                    sliceIdx = s;
                    sectorIdx = sec;
                    radius = rU;
                    return true;
                }
                else
                {
                    int s = Math.Clamp((int)MathF.Floor(tF / 0.88f * forearmSlices), 0, forearmSlices - 1);
                    float ang = MathF.Atan2(Vector3.Dot(perpF, fBasisY), Vector3.Dot(perpF, fBasisX));
                    int sec = Math.Clamp((int)MathF.Floor((ang + MathF.PI) / (2f * MathF.PI) * sectorCount), 0, sectorCount - 1);
                    sliceIdx = upperSlices + s;
                    sectorIdx = sec;
                    radius = rF;
                    return true;
                }
            }

            // Per-slice, per-shell sector coverage bitmask & radial statistics
            var sliceShellStats = new Dictionary<int, (int SectorMask, float SumR, int Count)>[totalSlices];
            var sliceSectorMaxR = new float[totalSlices, sectorCount];
            var sliceSectorOuterShell = new int[totalSlices, sectorCount];
            for (int s = 0; s < totalSlices; s++)
            {
                sliceShellStats[s] = new Dictionary<int, (int, float, int)>();
                for (int sec = 0; sec < sectorCount; sec++)
                    sliceSectorOuterShell[s, sec] = -1;
            }

            for (int i = 0; i < triangles.Count; i++)
            {
                var tri = triangles[i];
                if (tri.IsLeft != isLeft || !tri.IsOpaque) continue;
                int sid = triShellIds[i];
                if (shellAreas[sid] < minSleeveShellArea) continue;

                Vector3 c = (tri.V0.Position + tri.V1.Position + tri.V2.Position) * (1f / 3f);
                if (!TryProjectToArmSlice(c, out int sIdx, out int secIdx, out float r)) continue;

                var dict = sliceShellStats[sIdx];
                if (dict.TryGetValue(sid, out var st))
                    dict[sid] = (st.SectorMask | (1 << secIdx), st.SumR + r, st.Count + 1);
                else
                    dict[sid] = (1 << secIdx, r, 1);

                if (r > sliceSectorMaxR[sIdx, secIdx])
                {
                    sliceSectorMaxR[sIdx, secIdx] = r;
                    sliceSectorOuterShell[sIdx, secIdx] = sid;
                }
            }

            // Identify slices that have a genuinely enclosing outer sleeve shell (>= 6/12 sectors = >= 180 deg wrap)
            var sliceEnclosingOuterShell = new int[totalSlices];
            var sliceOuterMeanR = new float[totalSlices];
            Array.Fill(sliceEnclosingOuterShell, -1);

            for (int s = 0; s < totalSlices; s++)
            {
                int bestShell = -1;
                float bestMeanR = 0f;
                foreach (var (sid, st) in sliceShellStats[s])
                {
                    if (System.Numerics.BitOperations.PopCount((uint)st.SectorMask) < 6)
                        continue;
                    float meanR = st.SumR / st.Count;
                    if (meanR > bestMeanR)
                    {
                        bestMeanR = meanR;
                        bestShell = sid;
                    }
                }
                sliceEnclosingOuterShell[s] = bestShell;
                sliceOuterMeanR[s] = bestMeanR;
            }

            // Cull inner-shell arm triangles enclosed inside a wider enclosing outer sleeve
            for (int i = 0; i < triangles.Count; i++)
            {
                if (!keep[i]) continue;
                var tri = triangles[i];
                if (tri.IsLeft != isLeft) continue;

                if (SumWeightOnSet(tri.V0, handFingerVmIds) >= 0.25f ||
                    SumWeightOnSet(tri.V1, handFingerVmIds) >= 0.25f ||
                    SumWeightOnSet(tri.V2, handFingerVmIds) >= 0.25f)
                    continue;

                Vector3 c = (tri.V0.Position + tri.V1.Position + tri.V2.Position) * (1f / 3f);
                if (!TryProjectToArmSlice(c, out int sIdx, out int secIdx, out float r)) continue;

                int outerSid = sliceEnclosingOuterShell[sIdx];
                if (outerSid < 0 || outerSid == triShellIds[i]) continue;

                float refOuterR = sliceSectorOuterShell[sIdx, secIdx] == outerSid
                    ? sliceSectorMaxR[sIdx, secIdx]
                    : sliceOuterMeanR[sIdx];

                if (r < refOuterR - 0.06f)
                {
                    keep[i] = false;
                    culledCount++;
                }
            }
        }

        if (culledCount == 0)
            return triangles;

        var result = new List<VmArmTriangle>(triangles.Count - culledCount);
        for (int i = 0; i < triangles.Count; i++)
        {
            if (keep[i])
                result.Add(triangles[i]);
        }
        return result;
    }

    private static void CompressExcessiveFirstPersonSleeveFlare(
        List<VmArmTriangle> triangles,
        Dictionary<string, SmdBone> vmByName)
    {
        if (triangles.Count == 0)
            return;

        var fingerVmIds = new HashSet<int>();
        var distalNonFingerVmIds = new HashSet<int>();
        foreach (var vmb in vmByName.Values)
        {
            if (vmb.Name.Contains("_Finger", StringComparison.OrdinalIgnoreCase))
            {
                fingerVmIds.Add(vmb.Id);
            }
            else if (vmb.Name.Contains("_Forearm", StringComparison.OrdinalIgnoreCase) ||
                     vmb.Name.Contains("_Hand", StringComparison.OrdinalIgnoreCase) ||
                     vmb.Name.Contains("_Driven_ulna", StringComparison.OrdinalIgnoreCase))
            {
                distalNonFingerVmIds.Add(vmb.Id);
            }
        }

        const float ForearmSoftRadius = 1.85f;
        const float ForearmMaxRadius = 2.20f;
        const float UpperArmSoftRadius = 2.25f;
        const float UpperArmMaxRadius = 2.75f;

        bool TryGetSideAxes(
            string prefix,
            out Vector3 uPos, out Vector3 uAxis, out float uLen,
            out Vector3 fPos, out Vector3 fAxis, out float fLen)
        {
            uPos = uAxis = fPos = fAxis = Vector3.Zero;
            uLen = fLen = 0f;
            if (!vmByName.TryGetValue(prefix + "UpperArm", out var vmU) ||
                !vmByName.TryGetValue(prefix + "Forearm", out var vmF) ||
                !vmByName.TryGetValue(prefix + "Hand", out var vmH))
                return false;

            uPos = vmU.WorldPosition;
            fPos = vmF.WorldPosition;
            Vector3 uRaw = fPos - uPos;
            Vector3 fRaw = vmH.WorldPosition - fPos;
            uLen = uRaw.Length();
            fLen = fRaw.Length();
            if (uLen < 1e-3f || fLen < 1e-3f) return false;
            uAxis = uRaw / uLen;
            fAxis = fRaw / fLen;
            return true;
        }

        bool hasL = TryGetSideAxes("ValveBiped.Bip01_L_", out var lUPos, out var lUAxis, out var lULen, out var lFPos, out var lFAxis, out var lFLen);
        bool hasR = TryGetSideAxes("ValveBiped.Bip01_R_", out var rUPos, out var rUAxis, out var rULen, out var rFPos, out var rFAxis, out var rFLen);
        if (!hasL && !hasR)
            return;

        RetargetedVertex CompressVertex(
            RetargetedVertex v,
            Vector3 uPos, Vector3 uAxis, float uLen,
            Vector3 fPos, Vector3 fAxis, float fLen)
        {
            // Never distort finger geometry
            if (SumWeightOnSet(v, fingerVmIds) >= 0.15f)
                return v;

            float tU = Math.Clamp(Vector3.Dot(v.Position - uPos, uAxis) / uLen, -0.35f, 1.0f);
            Vector3 pU = uPos + uAxis * (tU * uLen);
            Vector3 dU = v.Position - pU;
            float rU = dU.Length();

            float tF = Math.Clamp(Vector3.Dot(v.Position - fPos, fAxis) / fLen, 0.0f, 1.35f);
            Vector3 pF = fPos + fAxis * (tF * fLen);
            Vector3 dF = v.Position - pF;
            float rF = dF.Length();

            bool preferForearm = SumWeightOnSet(v, distalNonFingerVmIds) >= 0.50f || rF <= rU;
            Vector3 axisPt = preferForearm ? pF : pU;
            Vector3 radial = preferForearm ? dF : dU;
            float r = preferForearm ? rF : rU;
            float rSoft = preferForearm ? ForearmSoftRadius : UpperArmSoftRadius;
            float rMax = preferForearm ? ForearmMaxRadius : UpperArmMaxRadius;

            if (r <= rSoft || r < 1e-5f)
                return v;

            float span = rMax - rSoft;
            float newR = rSoft + span * MathF.Tanh((r - rSoft) / span);
            Vector3 newPos = axisPt + radial * (newR / r);

            return new RetargetedVertex
            {
                Position = newPos,
                Normal = v.Normal,
                Uv = v.Uv,
                LinkCount = v.LinkCount,
                Bone0 = v.Bone0,
                Weight0 = v.Weight0,
                Bone1 = v.Bone1,
                Weight1 = v.Weight1,
                Bone2 = v.Bone2,
                Weight2 = v.Weight2
            };
        }

        for (int i = 0; i < triangles.Count; i++)
        {
            var tri = triangles[i];
            if (tri.IsLeft)
            {
                if (!hasL) continue;
                triangles[i] = tri with
                {
                    V0 = CompressVertex(tri.V0, lUPos, lUAxis, lULen, lFPos, lFAxis, lFLen),
                    V1 = CompressVertex(tri.V1, lUPos, lUAxis, lULen, lFPos, lFAxis, lFLen),
                    V2 = CompressVertex(tri.V2, lUPos, lUAxis, lULen, lFPos, lFAxis, lFLen)
                };
            }
            else
            {
                if (!hasR) continue;
                triangles[i] = tri with
                {
                    V0 = CompressVertex(tri.V0, rUPos, rUAxis, rULen, rFPos, rFAxis, rFLen),
                    V1 = CompressVertex(tri.V1, rUPos, rUAxis, rULen, rFPos, rFAxis, rFLen),
                    V2 = CompressVertex(tri.V2, rUPos, rUAxis, rULen, rFPos, rFAxis, rFLen)
                };
            }
        }
    }

    private static void CapProximalArmOpenBoundaries(
        List<VmArmTriangle> triangles,
        Dictionary<string, SmdBone> vmByName,
        HashSet<int> leftDistalVmIds,
        HashSet<int> rightDistalVmIds)
    {
        if (triangles.Count == 0) return;

        static (int X, int Y, int Z) QuantizePos(Vector3 p) =>
            ((int)MathF.Round(p.X * 200f), (int)MathF.Round(p.Y * 200f), (int)MathF.Round(p.Z * 200f));

        var capTrisToAdd = new List<VmArmTriangle>();

        foreach (bool isLeft in new[] { true, false })
        {
            string sidePrefix = isLeft ? "ValveBiped.Bip01_L_" : "ValveBiped.Bip01_R_";
            if (!vmByName.TryGetValue(sidePrefix + "UpperArm", out var vmUpper) ||
                !vmByName.TryGetValue(sidePrefix + "Forearm", out var vmForearm))
                continue;

            Vector3 upperPos = vmUpper.WorldPosition;
            Vector3 axisRaw = vmForearm.WorldPosition - upperPos;
            float upperLen = axisRaw.Length();
            if (upperLen < 1e-3f) continue;

            Vector3 axis = axisRaw / upperLen;
            Vector3 capOutwardNormal = -axis;
            var distalIds = isLeft ? leftDistalVmIds : rightDistalVmIds;

            // Group opaque triangles on this side by material so each arm/sleeve tube is capped with its own material & UVs
            var trisByMat = new Dictionary<int, List<VmArmTriangle>>();
            for (int i = 0; i < triangles.Count; i++)
            {
                var tri = triangles[i];
                if (tri.IsLeft != isLeft || !tri.IsOpaque) continue;
                if (!trisByMat.TryGetValue(tri.MaterialIndex, out var list))
                {
                    list = [];
                    trisByMat[tri.MaterialIndex] = list;
                }
                list.Add(tri);
            }

            var sideCandidates = new List<(float AvgRadius, List<VmArmTriangle> Tris)>();

            foreach (var (matIdx, matTris) in trisByMat)
            {
                if (matTris.Count < 3) continue;

                var halfEdgeCounts = new Dictionary<((int, int, int) A, (int, int, int) B), int>(matTris.Count * 3);
                var halfEdgeSamples = new Dictionary<((int, int, int) A, (int, int, int) B), (RetargetedVertex Va, RetargetedVertex Vb, Vector2 TriCenterUv)>(matTris.Count * 3);

                void RecordHalfEdge(RetargetedVertex va, RetargetedVertex vb, RetargetedVertex vc)
                {
                    var ka = QuantizePos(va.Position);
                    var kb = QuantizePos(vb.Position);
                    if (ka == kb) return;
                    var key = (ka, kb);
                    halfEdgeCounts[key] = halfEdgeCounts.TryGetValue(key, out int c) ? c + 1 : 1;
                    halfEdgeSamples.TryAdd(key, (va, vb, (va.Uv + vb.Uv + vc.Uv) * (1f / 3f)));
                }

                for (int i = 0; i < matTris.Count; i++)
                {
                    var t = matTris[i];
                    RecordHalfEdge(t.V0, t.V1, t.V2);
                    RecordHalfEdge(t.V1, t.V2, t.V0);
                    RecordHalfEdge(t.V2, t.V0, t.V1);
                }

                // Collect open boundary edges strictly in the proximal half of the upper arm (never elbow/wrist/cuff)
                var proximalBoundaryEdges = new List<((int, int, int) Ka, (int, int, int) Kb, RetargetedVertex Va, RetargetedVertex Vb, Vector2 TriCenterUv)>();
                foreach (var (edgeKey, count) in halfEdgeCounts)
                {
                    int revCount = halfEdgeCounts.GetValueOrDefault((edgeKey.B, edgeKey.A), 0);
                    if (count <= revCount) continue;

                    var (va, vb, triCenterUv) = halfEdgeSamples[edgeKey];
                    float tA = Vector3.Dot(va.Position - upperPos, axis) / upperLen;
                    float tB = Vector3.Dot(vb.Position - upperPos, axis) / upperLen;
                    if (tA >= 0.50f || tB >= 0.50f) continue;

                    if (SumWeightOnSet(va, distalIds) >= 0.5f || SumWeightOnSet(vb, distalIds) >= 0.5f) continue;
                    if ((va.Bone0 == vmForearm.Id && va.Weight0 >= 0.5f) ||
                        (vb.Bone0 == vmForearm.Id && vb.Weight0 >= 0.5f)) continue;

                    proximalBoundaryEdges.Add((edgeKey.A, edgeKey.B, va, vb, triCenterUv));
                }

                if (proximalBoundaryEdges.Count < 3) continue;

                // Partition proximal boundary edges into connected loops/chains
                var adj = new Dictionary<(int, int, int), List<int>>(proximalBoundaryEdges.Count * 2);
                for (int ei = 0; ei < proximalBoundaryEdges.Count; ei++)
                {
                    var e = proximalBoundaryEdges[ei];
                    if (!adj.TryGetValue(e.Ka, out var la)) { la = []; adj[e.Ka] = la; }
                    la.Add(ei);
                    if (!adj.TryGetValue(e.Kb, out var lb)) { lb = []; adj[e.Kb] = lb; }
                    lb.Add(ei);
                }

                var visited = new bool[proximalBoundaryEdges.Count];
                var queue = new Queue<int>();
                var component = new List<int>();

                for (int start = 0; start < proximalBoundaryEdges.Count; start++)
                {
                    if (visited[start]) continue;
                    component.Clear();
                    visited[start] = true;
                    queue.Enqueue(start);

                    while (queue.Count > 0)
                    {
                        int cur = queue.Dequeue();
                        component.Add(cur);
                        var ce = proximalBoundaryEdges[cur];
                        foreach (int nb in adj[ce.Ka])
                        {
                            if (!visited[nb]) { visited[nb] = true; queue.Enqueue(nb); }
                        }
                        foreach (int nb in adj[ce.Kb])
                        {
                            if (!visited[nb]) { visited[nb] = true; queue.Enqueue(nb); }
                        }
                    }

                    if (component.Count < 3) continue;

                    // Compute component centroid & average UV from unique boundary vertices
                    var uniqueVerts = new Dictionary<(int, int, int), RetargetedVertex>(component.Count);
                    foreach (int ei in component)
                    {
                        var e = proximalBoundaryEdges[ei];
                        uniqueVerts.TryAdd(e.Ka, e.Va);
                        uniqueVerts.TryAdd(e.Kb, e.Vb);
                    }
                    if (uniqueVerts.Count < 3) continue;

                    Vector3 sumPos = Vector3.Zero;
                    Vector3 sumNrm = Vector3.Zero;
                    float sumRadial = 0f;
                    foreach (var v in uniqueVerts.Values)
                    {
                        sumPos += v.Position;
                        sumNrm += v.Normal;
                        Vector3 rel = v.Position - upperPos;
                        Vector3 perp = rel - Vector3.Dot(rel, axis) * axis;
                        sumRadial += perp.Length();
                    }
                    float invN = 1f / uniqueVerts.Count;
                    float avgRadial = sumRadial * invN;
                    // Keep the cap flush with the boundary loop centroid (no outward protrusion that could poke through sleeves)
                    Vector3 centerPos = sumPos * invN;
                    Vector3 avgNrm = sumNrm * invN + capOutwardNormal * 0.5f;
                    Vector3 centerNrm = avgNrm.LengthSquared() > 1e-8f ? Vector3.Normalize(avgNrm) : capOutwardNormal;

                    // Pick a single valid interior UV from this boundary loop (nudged 2% toward its adjacent face centroid
                    // to avoid UV-island edge bleed) and assign it uniformly to all cap vertices so no cap triangle can ever
                    // span across a longitudinal UV seam and sample unmapped grey atlas background.
                    Vector2 capRefUv = Vector2.Zero;
                    bool foundRefUv = false;
                    float bestFrontScore = float.NegativeInfinity;
                    foreach (int ei in component)
                    {
                        var e = proximalBoundaryEdges[ei];
                        if (Vector2.DistanceSquared(e.Va.Uv, e.Vb.Uv) >= 0.04f) continue;
                        Vector2 edgeMidUv = (e.Va.Uv + e.Vb.Uv) * 0.5f;
                        // Prefer a non-seam edge facing the inner-front of the upper arm (Source +X forward, inward toward center)
                        Vector3 edgeDir = (e.Va.Position + e.Vb.Position) * 0.5f - centerPos;
                        float score = edgeDir.X - (isLeft ? edgeDir.Y : -edgeDir.Y) * 0.5f;
                        if (!foundRefUv || score > bestFrontScore)
                        {
                            bestFrontScore = score;
                            capRefUv = Vector2.Lerp(edgeMidUv, e.TriCenterUv, 0.02f);
                            foundRefUv = true;
                        }
                    }
                    if (!foundRefUv)
                    {
                        var firstEdge = proximalBoundaryEdges[component[0]];
                        capRefUv = Vector2.Lerp(firstEdge.Va.Uv, firstEdge.TriCenterUv, 0.02f);
                    }

                    static RetargetedVertex CloneWithCapNormalAndUv(RetargetedVertex src, Vector3 capOutward, Vector2 refUv)
                    {
                        Vector3 blended = src.Normal * 0.65f + capOutward * 0.35f;
                        Vector3 nrm = blended.LengthSquared() > 1e-8f ? Vector3.Normalize(blended) : capOutward;
                        return new RetargetedVertex
                        {
                            Position = src.Position,
                            Normal = nrm,
                            Uv = refUv,
                            LinkCount = src.LinkCount,
                            Bone0 = src.Bone0,
                            Weight0 = src.Weight0,
                            Bone1 = src.Bone1,
                            Weight1 = src.Weight1,
                            Bone2 = src.Bone2,
                            Weight2 = src.Weight2
                        };
                    }

                    var capCenter = new RetargetedVertex
                    {
                        Position = centerPos,
                        Normal = centerNrm,
                        Uv = capRefUv,
                        LinkCount = 1,
                        Bone0 = vmUpper.Id,
                        Weight0 = 1.0f
                    };

                    var compCapTris = new List<VmArmTriangle>(component.Count);
                    foreach (int ei in component)
                    {
                        var e = proximalBoundaryEdges[ei];
                        // Reversing directed boundary edge (Va -> Vb) to (Vb, Va, capCenter) preserves exact manifold winding
                        if (Vector3.Cross(e.Va.Position - e.Vb.Position, centerPos - e.Vb.Position).LengthSquared() <= 1e-8f)
                            continue;

                        var vbCap = CloneWithCapNormalAndUv(e.Vb, capOutwardNormal, capRefUv);
                        var vaCap = CloneWithCapNormalAndUv(e.Va, capOutwardNormal, capRefUv);
                        compCapTris.Add(new VmArmTriangle(matIdx, true, isLeft, vbCap, vaCap, capCenter));
                    }

                    if (compCapTris.Count > 0)
                    {
                        sideCandidates.Add((avgRadial, compCapTris));
                    }
                }
            }

            if (sideCandidates.Count > 0)
            {
                // Cap only the outermost visible proximal shell on each side (never cap an inner skin tube
                // enclosed by a wider 1P sleeve, which could otherwise poke pink flesh through the sleeve).
                float maxRadial = 0f;
                for (int ci = 0; ci < sideCandidates.Count; ci++)
                {
                    if (sideCandidates[ci].AvgRadius > maxRadial)
                        maxRadial = sideCandidates[ci].AvgRadius;
                }
                foreach (var (avgR, tris) in sideCandidates)
                {
                    if (avgR >= maxRadial - 0.20f)
                        capTrisToAdd.AddRange(tris);
                }
            }
        }

        if (capTrisToAdd.Count > 0)
        {
            triangles.AddRange(capTrisToAdd);
        }
    }

    internal readonly record struct VmBoneDqsTransform(
        Matrix4x4 PreScalePosMatrix,
        Matrix4x4 PreScaleNrmMatrix,
        DualQuaternion RigidDq);

    internal readonly record struct VmForearmTwistSpec(
        bool Valid,
        int ForearmId,
        int ForearmDrivenId,
        int DrivenUlnaId,
        Matrix4x4 InvForearmWorld,
        float ForearmLen,
        float T1,
        float T2);

    private readonly record struct VmArmTriangle(
        int MaterialIndex,
        bool IsOpaque,
        bool IsLeft,
        RetargetedVertex V0,
        RetargetedVertex V1,
        RetargetedVertex V2);

    private static VmForearmTwistSpec BuildViewmodelForearmTwistSpec(
        Dictionary<string, SmdBone> vmByName,
        string sidePrefix)
    {
        if (!vmByName.TryGetValue(sidePrefix + "Forearm", out var vmFa) ||
            !vmByName.TryGetValue(sidePrefix + "Forearm_driven", out var vmFd) ||
            !vmByName.TryGetValue(sidePrefix + "Driven_ulna", out var vmDu) ||
            !vmByName.TryGetValue(sidePrefix + "Hand", out var vmHa))
        {
            return default;
        }

        Matrix4x4.Invert(vmFa.WorldMatrix, out var invFa);
        float faLen = MathF.Max(1.0f, Vector3.Transform(vmHa.WorldPosition, invFa).X);
        float t1 = Math.Clamp(Vector3.Transform(vmFd.WorldPosition, invFa).X / faLen, 0.15f, 0.55f);
        float t2 = Math.Clamp(Vector3.Transform(vmDu.WorldPosition, invFa).X / faLen, t1 + 0.15f, 0.90f);
        return new VmForearmTwistSpec(true, vmFa.Id, vmFd.Id, vmDu.Id, invFa, faLen, t1, t2);
    }

    private static bool IsOpaqueMaterial(AvatarMaterial? mat)
    {
        if (mat is null) return true;
        return mat.AlphaMode == MaterialAlphaMode.Opaque &&
               !mat.ForceAlphaTest &&
               (mat.HasExplicitUnityMaterial || mat.BaseColor.W >= 0.98f);
    }

    private static float SumWeightOnSet(RetargetedVertex v, HashSet<int> boneIds)
    {
        float sum = 0f;
        if (boneIds.Contains(v.Bone0)) sum += v.Weight0;
        if (v.LinkCount >= 2 && boneIds.Contains(v.Bone1)) sum += v.Weight1;
        if (v.LinkCount >= 3 && boneIds.Contains(v.Bone2)) sum += v.Weight2;
        return sum;
    }

    private static bool IsArmVertex(RetargetedVertex v, HashSet<int> armBones, HashSet<int> strictArmBones)
    {
        float armW = SumWeightOnSet(v, armBones);
        if (armW < 0.5f) return false;
        float strictW = SumWeightOnSet(v, strictArmBones);
        return strictW >= 0.25f;
    }

    internal static RetargetedVertex RemapVertexToViewmodelDqs(
        RetargetedVertex v,
        Dictionary<int, int> worldToVmBone,
        Dictionary<int, VmBoneDqsTransform> worldToVmDqs,
        in VmForearmTwistSpec leftForearm,
        in VmForearmTwistSpec rightForearm)
    {
        var accum = new Dictionary<int, float>(6);
        Span<(int Bone, float Weight)> validLinks = stackalloc (int, float)[3];
        int validCount = 0;
        float wSum = 0f;

        int linkCount = Math.Clamp(v.LinkCount, 1, 3);
        for (int k = 0; k < linkCount; k++)
        {
            int b = k == 0 ? v.Bone0 : (k == 1 ? v.Bone1 : v.Bone2);
            float w = k == 0 ? v.Weight0 : (k == 1 ? v.Weight1 : v.Weight2);
            if (w <= 1e-6f || !worldToVmBone.TryGetValue(b, out int vb) || !worldToVmDqs.ContainsKey(b))
                continue;
            accum[vb] = accum.TryGetValue(vb, out float cur) ? cur + w : w;
            validLinks[validCount++] = (b, w);
            wSum += w;
        }

        Vector3 pos;
        Vector3 nrm;
        if (validCount > 0 && wSum > 1e-6f)
        {
            float invW = 1f / wSum;
            Vector3 scaledPos = Vector3.Zero;
            Vector3 scaledNrm = Vector3.Zero;
            Quaternion sumReal = default;
            Quaternion sumDual = default;
            Quaternion refReal = default;
            bool hasRef = false;

            for (int i = 0; i < validCount; i++)
            {
                float wn = validLinks[i].Weight * invW;
                var dqsT = worldToVmDqs[validLinks[i].Bone];
                scaledPos += Vector3.Transform(v.Position, dqsT.PreScalePosMatrix) * wn;
                scaledNrm += Vector3.TransformNormal(v.Normal, dqsT.PreScaleNrmMatrix) * wn;

                Quaternion qr = dqsT.RigidDq.Real;
                Quaternion qd = dqsT.RigidDq.Dual;
                if (!hasRef)
                {
                    refReal = qr;
                    hasRef = true;
                }
                else if (Quaternion.Dot(qr, refReal) < 0f)
                {
                    // Shortest-path hemisphere consistency for DQS blending
                    qr = -qr;
                    qd = -qd;
                }

                sumReal += qr * wn;
                sumDual += qd * wn;
            }

            DualQuaternion blendedDq = new DualQuaternion(sumReal, sumDual).Normalized();
            pos = blendedDq.TransformPoint(scaledPos);
            Vector3 baseNrm = scaledNrm.LengthSquared() > 1e-8f ? Vector3.Normalize(scaledNrm) : Vector3.UnitZ;
            nrm = blendedDq.TransformNormal(baseNrm);
        }
        else
        {
            pos = v.Position;
            nrm = v.Normal;
        }

        // Keep all forearm weights strictly on ValveBiped.Bip01_{L,R}_Forearm (no _Forearm_driven / _Driven_ulna split)
        // so workshop weapon viewmodels without twist helper bones never pull vertices to origin.
        int fallback = accum.Keys.FirstOrDefault();
        return CreateTop3NormalizedVertex(pos, nrm, v.Uv, accum, fallback);
    }

    private static (int[] TriShellIds, float[] ShellAreas) PartitionTopologicalShells(List<VmArmTriangle> triangles)
    {
        int n = triangles.Count;
        var parent = new int[n];
        var rank = new byte[n];
        for (int i = 0; i < n; i++) parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int a, int b)
        {
            int ra = Find(a);
            int rb = Find(b);
            if (ra == rb) return;
            if (rank[ra] < rank[rb]) parent[ra] = rb;
            else if (rank[ra] > rank[rb]) parent[rb] = ra;
            else { parent[rb] = ra; rank[ra]++; }
        }

        const float weldEps = 0.002f;
        const float weldEpsSq = weldEps * weldEps;
        const float invCell = 1f / weldEps;

        var weldGrid = new Dictionary<(int, int, int), List<(Vector3 Pos, int TriIdx)>>(n * 2);

        void RegisterVertex(Vector3 pos, int triIdx)
        {
            int cx = (int)MathF.Floor(pos.X * invCell);
            int cy = (int)MathF.Floor(pos.Y * invCell);
            int cz = (int)MathF.Floor(pos.Z * invCell);

            int matchedTri = -1;
            for (int dx = -1; dx <= 1 && matchedTri < 0; dx++)
                for (int dy = -1; dy <= 1 && matchedTri < 0; dy++)
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        if (!weldGrid.TryGetValue((cx + dx, cy + dy, cz + dz), out var bucket)) continue;
                        for (int k = 0; k < bucket.Count; k++)
                        {
                            if (Vector3.DistanceSquared(pos, bucket[k].Pos) <= weldEpsSq)
                            {
                                matchedTri = bucket[k].TriIdx;
                                break;
                            }
                        }
                        if (matchedTri >= 0) break;
                    }

            if (matchedTri >= 0)
            {
                Union(triIdx, matchedTri);
            }
            else
            {
                var key = (cx, cy, cz);
                if (!weldGrid.TryGetValue(key, out var list))
                {
                    list = [];
                    weldGrid[key] = list;
                }
                list.Add((pos, triIdx));
            }
        }

        for (int i = 0; i < n; i++)
        {
            var t = triangles[i];
            RegisterVertex(t.V0.Position, i);
            RegisterVertex(t.V1.Position, i);
            RegisterVertex(t.V2.Position, i);
        }

        var rootToShell = new Dictionary<int, int>();
        var triShellIds = new int[n];
        var shellAreas = new List<float>();

        for (int i = 0; i < n; i++)
        {
            int r = Find(i);
            if (!rootToShell.TryGetValue(r, out int sid))
            {
                sid = shellAreas.Count;
                rootToShell[r] = sid;
                shellAreas.Add(0f);
            }
            triShellIds[i] = sid;

            var t = triangles[i];
            float area = 0.5f * Vector3.Cross(t.V1.Position - t.V0.Position, t.V2.Position - t.V0.Position).Length();
            shellAreas[sid] += area;
        }

        return (triShellIds, shellAreas.ToArray());
    }

    private static List<VmArmTriangle> CullCoveredGloveInnerSkinTriangles(
        List<VmArmTriangle> triangles,
        HashSet<int> leftDistalVmIds,
        HashSet<int> rightDistalVmIds)
    {
        const float minSignedDist = 0.004f;
        const float maxSignedDist = 0.38f;
        const float maxTangentialDist = 0.12f;
        const float maxTangentialDistSq = maxTangentialDist * maxTangentialDist;
        const float maxCoverDist = 0.42f;
        const float maxCoverDistSq = maxCoverDist * maxCoverDist;
        const float minNormalDot = 0.42f;
        const float minOuterShellArea = 0.8f; // sq inches; blocks tiny rings/buttons from culling skin
        const float cellSize = 0.50f;

        if (triangles.Count == 0)
            return triangles;

        // 1. Pure topological shell flood-fill (Union-Find with 0.002" spatial vertex welding).
        //    Works identically even when skin and gloves are merged into one mesh + one atlas material.
        var (triShellIds, shellAreas) = PartitionTopologicalShells(triangles);
        if (shellAreas.Length <= 1)
            return triangles;

        var leftOuterTriIndices = new List<int>();
        var rightOuterTriIndices = new List<int>();

        for (int i = 0; i < triangles.Count; i++)
        {
            var tri = triangles[i];
            if (!tri.IsOpaque) continue;
            if (shellAreas[triShellIds[i]] < minOuterShellArea) continue;

            var distalSet = tri.IsLeft ? leftDistalVmIds : rightDistalVmIds;
            bool touchesDistal =
                SumWeightOnSet(tri.V0, distalSet) >= 0.20f ||
                SumWeightOnSet(tri.V1, distalSet) >= 0.20f ||
                SumWeightOnSet(tri.V2, distalSet) >= 0.20f;
            if (!touchesDistal) continue;

            if (tri.IsLeft) leftOuterTriIndices.Add(i);
            else rightOuterTriIndices.Add(i);
        }

        if (leftOuterTriIndices.Count == 0 && rightOuterTriIndices.Count == 0)
            return triangles;

        static Dictionary<(int, int, int), List<int>> BuildSpatialGrid(
            List<VmArmTriangle> allTris,
            List<int> outerTriIndices)
        {
            var grid = new Dictionary<(int, int, int), List<int>>();
            for (int k = 0; k < outerTriIndices.Count; k++)
            {
                int triIdx = outerTriIndices[k];
                var t = allTris[triIdx];
                Vector3 mn = Vector3.Min(t.V0.Position, Vector3.Min(t.V1.Position, t.V2.Position)) - new Vector3(maxCoverDist);
                Vector3 mx = Vector3.Max(t.V0.Position, Vector3.Max(t.V1.Position, t.V2.Position)) + new Vector3(maxCoverDist);
                int x0 = (int)MathF.Floor(mn.X / cellSize), x1 = (int)MathF.Floor(mx.X / cellSize);
                int y0 = (int)MathF.Floor(mn.Y / cellSize), y1 = (int)MathF.Floor(mx.Y / cellSize);
                int z0 = (int)MathF.Floor(mn.Z / cellSize), z1 = (int)MathF.Floor(mx.Z / cellSize);
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                        for (int z = z0; z <= z1; z++)
                        {
                            var key = (x, y, z);
                            if (!grid.TryGetValue(key, out var list))
                            {
                                list = [];
                                grid[key] = list;
                            }
                            list.Add(triIdx);
                        }
            }
            return grid;
        }

        var leftGrid = leftOuterTriIndices.Count > 0 ? BuildSpatialGrid(triangles, leftOuterTriIndices) : null;
        var rightGrid = rightOuterTriIndices.Count > 0 ? BuildSpatialGrid(triangles, rightOuterTriIndices) : null;

        bool TryFindOuterShellCover(
            Vector3 pPos,
            Vector3 pNrm,
            int myShellId,
            Dictionary<(int, int, int), List<int>>? grid,
            out RetargetedVertex nearestOuterVert)
        {
            nearestOuterVert = default!;
            if (grid is null) return false;

            var cell = (
                (int)MathF.Floor(pPos.X / cellSize),
                (int)MathF.Floor(pPos.Y / cellSize),
                (int)MathF.Floor(pPos.Z / cellSize));
            if (!grid.TryGetValue(cell, out var candidates)) return false;

            float bestDistSq = maxCoverDistSq;
            bool found = false;

            for (int c = 0; c < candidates.Count; c++)
            {
                int otIdx = candidates[c];
                if (triShellIds[otIdx] == myShellId) continue;

                var ot = triangles[otIdx];
                Vector3 qPos = ClosestPointOnTriangle(pPos, ot.V0.Position, ot.V1.Position, ot.V2.Position, out float b0, out float b1, out float b2);
                Vector3 delta = qPos - pPos;
                float distSq = delta.LengthSquared();
                if (distSq > bestDistSq) continue;

                // Strictly outside along outward normal: outer gloves have signedDist < 0 relative to inner skin,
                // so outer shells can never be mistakenly culled by inner shells.
                float signedDist = Vector3.Dot(delta, pNrm);
                if (signedDist < minSignedDist || signedDist > maxSignedDist) continue;

                Vector3 tangential = delta - signedDist * pNrm;
                if (tangential.LengthSquared() > maxTangentialDistSq) continue;

                Vector3 qNrm = b0 * ot.V0.Normal + b1 * ot.V1.Normal + b2 * ot.V2.Normal;
                if (qNrm.LengthSquared() <= 1e-8f)
                    qNrm = Vector3.Cross(ot.V1.Position - ot.V0.Position, ot.V2.Position - ot.V0.Position);
                if (qNrm.LengthSquared() <= 1e-8f) continue;
                qNrm = Vector3.Normalize(qNrm);

                if (Vector3.Dot(qNrm, pNrm) < minNormalDot) continue;

                bestDistSq = distSq;
                nearestOuterVert = (b0 >= b1 && b0 >= b2) ? ot.V0 : (b1 >= b2 ? ot.V1 : ot.V2);
                found = true;
            }

            return found;
        }

        static Vector3 SafeUnitNormal(Vector3 n, Vector3 fallback)
        {
            if (n.LengthSquared() > 1e-8f) return Vector3.Normalize(n);
            if (fallback.LengthSquared() > 1e-8f) return Vector3.Normalize(fallback);
            return Vector3.UnitZ;
        }

        static RetargetedVertex InsetAndBlendBoundaryVertex(RetargetedVertex innerVert, RetargetedVertex outerVert)
        {
            Vector3 nrm = innerVert.Normal.LengthSquared() > 1e-8f ? Vector3.Normalize(innerVert.Normal) : Vector3.UnitZ;
            Vector3 pos = innerVert.Position - 0.03f * nrm;

            var accum = new Dictionary<int, float>(6);
            void AddVert(RetargetedVertex rv, float scale)
            {
                accum[rv.Bone0] = accum.GetValueOrDefault(rv.Bone0) + rv.Weight0 * scale;
                if (rv.LinkCount >= 2 && rv.Weight1 > 1e-6f)
                    accum[rv.Bone1] = accum.GetValueOrDefault(rv.Bone1) + rv.Weight1 * scale;
                if (rv.LinkCount >= 3 && rv.Weight2 > 1e-6f)
                    accum[rv.Bone2] = accum.GetValueOrDefault(rv.Bone2) + rv.Weight2 * scale;
            }
            AddVert(outerVert, 0.75f);
            AddVert(innerVert, 0.25f);
            return CreateTop3NormalizedVertex(pos, innerVert.Normal, innerVert.Uv, accum, outerVert.Bone0);
        }

        var output = new List<VmArmTriangle>(triangles.Count);
        for (int i = 0; i < triangles.Count; i++)
        {
            var tri = triangles[i];
            var distalSet = tri.IsLeft ? leftDistalVmIds : rightDistalVmIds;
            bool isDistalTri =
                SumWeightOnSet(tri.V0, distalSet) >= 0.30f ||
                SumWeightOnSet(tri.V1, distalSet) >= 0.30f ||
                SumWeightOnSet(tri.V2, distalSet) >= 0.30f;

            if (!isDistalTri)
            {
                output.Add(tri);
                continue;
            }

            int myShellId = triShellIds[i];
            var grid = tri.IsLeft ? leftGrid : rightGrid;
            Vector3 faceNrm = Vector3.Cross(tri.V1.Position - tri.V0.Position, tri.V2.Position - tri.V0.Position);

            Vector3 n0 = SafeUnitNormal(tri.V0.Normal, faceNrm);
            Vector3 n1 = SafeUnitNormal(tri.V1.Normal, faceNrm);
            Vector3 n2 = SafeUnitNormal(tri.V2.Normal, faceNrm);

            bool c0 = TryFindOuterShellCover(tri.V0.Position, n0, myShellId, grid, out var g0);
            bool c1 = TryFindOuterShellCover(tri.V1.Position, n1, myShellId, grid, out var g1);
            bool c2 = TryFindOuterShellCover(tri.V2.Position, n2, myShellId, grid, out var g2);

            if (c0 && c1 && c2)
            {
                Vector3 centroidPos = (tri.V0.Position + tri.V1.Position + tri.V2.Position) * (1f / 3f);
                Vector3 centroidNrm = SafeUnitNormal(n0 + n1 + n2, faceNrm);
                bool cCenter = TryFindOuterShellCover(centroidPos, centroidNrm, myShellId, grid, out _);
                if (cCenter)
                    continue; // All 3 vertices + centroid strictly enclosed by an opaque outer shell -> cull
            }

            if (c0 || c1 || c2)
            {
                var nv0 = c0 ? InsetAndBlendBoundaryVertex(tri.V0, g0) : tri.V0;
                var nv1 = c1 ? InsetAndBlendBoundaryVertex(tri.V1, g1) : tri.V1;
                var nv2 = c2 ? InsetAndBlendBoundaryVertex(tri.V2, g2) : tri.V2;
                output.Add(tri with { V0 = nv0, V1 = nv1, V2 = nv2 });
            }
            else
            {
                output.Add(tri);
            }
        }

        return output;
    }

    private static Vector3 ClosestPointOnTriangle(
        Vector3 p, Vector3 a, Vector3 b, Vector3 c,
        out float b0, out float b1, out float b2)
    {
        // Ericson, Real-Time Collision Detection
        Vector3 ab = b - a;
        Vector3 ac = c - a;
        Vector3 ap = p - a;
        float d1 = Vector3.Dot(ab, ap);
        float d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f) { b0 = 1f; b1 = 0f; b2 = 0f; return a; }

        Vector3 bp = p - b;
        float d3 = Vector3.Dot(ab, bp);
        float d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3) { b0 = 0f; b1 = 1f; b2 = 0f; return b; }

        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            float v = d1 / MathF.Max(1e-8f, d1 - d3);
            b0 = 1f - v; b1 = v; b2 = 0f;
            return a + v * ab;
        }

        Vector3 cp = p - c;
        float d5 = Vector3.Dot(ab, cp);
        float d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6) { b0 = 0f; b1 = 0f; b2 = 1f; return c; }

        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            float w = d2 / MathF.Max(1e-8f, d2 - d6);
            b0 = 1f - w; b1 = 0f; b2 = w;
            return a + w * ac;
        }

        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
        {
            float w = (d4 - d3) / MathF.Max(1e-8f, (d4 - d3) + (d5 - d6));
            b0 = 0f; b1 = 1f - w; b2 = w;
            return b + w * (c - b);
        }

        float denom = 1f / MathF.Max(1e-8f, va + vb + vc);
        float vCoord = vb * denom;
        float wCoord = vc * denom;
        b0 = 1f - vCoord - wCoord;
        b1 = vCoord;
        b2 = wCoord;
        return a + ab * vCoord + ac * wCoord;
    }

    private static bool HasAssignedMaterial(AvatarMeshPart part)
    {
        if (part.Vertices.Count == 0) return false;
        if (part.SubMeshes.Count == 0) return false;
        foreach (var sm in part.SubMeshes)
        {
            if (sm.MaterialIndex >= 0 && sm.VertexCount > 0)
                return true;
        }
        return false;
    }

    private static bool IsGroundingCandidatePart(AvatarMeshPart part, bool hasAnyMaterialedPart)
    {
        if (part.Vertices.Count == 0) return false;
        if (!hasAnyMaterialedPart) return true;
        return HasAssignedMaterial(part);
    }

    private static (HashSet<int> FootBones, HashSet<int> CalfBones) CollectGroundingLimbBoneSets(AvatarScene scene)
    {
        var footBones = new HashSet<int>();
        var calfBones = new HashSet<int>();
        for (int i = 0; i < scene.Bones.Count; i++)
        {
            var role = scene.Bones[i].HumanoidRole;
            if (role is HumanoidBone.LeftFoot or HumanoidBone.RightFoot or HumanoidBone.LeftToes or HumanoidBone.RightToes)
                footBones.Add(i);
            else if (role is HumanoidBone.LeftLowerLeg or HumanoidBone.RightLowerLeg)
                calfBones.Add(i);
        }
        return (footBones, calfBones);
    }

    private static bool IsVertexWeightedToSet(in BoneWeight4 weights, HashSet<int> boneSet)
    {
        if (boneSet.Count == 0) return false;
        float sum = 0f;
        if (weights.Weight0 > 1e-5f && boneSet.Contains(weights.Bone0)) sum += weights.Weight0;
        if (weights.Weight1 > 1e-5f && boneSet.Contains(weights.Bone1)) sum += weights.Weight1;
        if (weights.Weight2 > 1e-5f && boneSet.Contains(weights.Bone2)) sum += weights.Weight2;
        if (weights.Weight3 > 1e-5f && boneSet.Contains(weights.Bone3)) sum += weights.Weight3;
        return sum >= 0.45f;
    }

    private static float ComputeGroundingMinZ(
        IReadOnlyList<(AvatarMeshPart Source, Vector3[] Pos)> parts,
        bool hasAnyMaterialedPart,
        HashSet<int> footSrcBones,
        HashSet<int> calfSrcBones)
    {
        float footMinZ = float.PositiveInfinity;
        float calfMinZ = float.PositiveInfinity;
        float allNonDegMinZ = float.PositiveInfinity;

        foreach (var (part, pos) in parts)
        {
            if (!IsGroundingCandidatePart(part, hasAnyMaterialedPart)) continue;
            int triCount = Math.Min(part.Vertices.Count, pos.Length) / 3;
            for (int t = 0; t < triCount; t++)
            {
                int i0 = t * 3;
                Vector3 p0 = pos[i0];
                Vector3 p1 = pos[i0 + 1];
                Vector3 p2 = pos[i0 + 2];
                if (Vector3.Cross(p1 - p0, p2 - p0).LengthSquared() <= 1e-8f)
                    continue;

                for (int c = 0; c < 3; c++)
                {
                    int vi = i0 + c;
                    float z = pos[vi].Z;
                    if (z < allNonDegMinZ) allNonDegMinZ = z;
                    var w = part.Vertices[vi].Weights;
                    if (IsVertexWeightedToSet(in w, footSrcBones) && z < footMinZ)
                        footMinZ = z;
                    else if (IsVertexWeightedToSet(in w, calfSrcBones) && z < calfMinZ)
                        calfMinZ = z;
                }
            }
        }

        if (!float.IsInfinity(footMinZ)) return footMinZ;
        if (!float.IsInfinity(calfMinZ)) return calfMinZ;
        if (!float.IsInfinity(allNonDegMinZ)) return allNonDegMinZ;

        float rawMinZ = float.PositiveInfinity;
        foreach (var (_, pos) in parts)
        {
            for (int i = 0; i < pos.Length; i++)
                if (pos[i].Z < rawMinZ) rawMinZ = pos[i].Z;
        }
        return rawMinZ;
    }

    private static (float MinZ, float MaxZ) ComputeGroundingMinMaxZFromSource(
        IReadOnlyList<AvatarMeshPart> parts,
        bool hasAnyMaterialedPart,
        float heightScale,
        bool flip180,
        HashSet<int> footSrcBones,
        HashSet<int> calfSrcBones)
    {
        float footMinZ = float.PositiveInfinity;
        float calfMinZ = float.PositiveInfinity;
        float allNonDegMinZ = float.PositiveInfinity;
        float allNonDegMaxZ = float.NegativeInfinity;

        foreach (var part in parts)
        {
            if (!IsGroundingCandidatePart(part, hasAnyMaterialedPart)) continue;
            int triCount = part.Vertices.Count / 3;
            for (int t = 0; t < triCount; t++)
            {
                int i0 = t * 3;
                Vector3 p0 = SourceMath.MetersYUpToSourceInches(part.Vertices[i0].Position, heightScale, flip180);
                Vector3 p1 = SourceMath.MetersYUpToSourceInches(part.Vertices[i0 + 1].Position, heightScale, flip180);
                Vector3 p2 = SourceMath.MetersYUpToSourceInches(part.Vertices[i0 + 2].Position, heightScale, flip180);
                if (Vector3.Cross(p1 - p0, p2 - p0).LengthSquared() <= 1e-8f)
                    continue;

                ReadOnlySpan<Vector3> pts = [p0, p1, p2];
                for (int c = 0; c < 3; c++)
                {
                    int vi = i0 + c;
                    float z = pts[c].Z;
                    if (z < allNonDegMinZ) allNonDegMinZ = z;
                    if (z > allNonDegMaxZ) allNonDegMaxZ = z;
                    var w = part.Vertices[vi].Weights;
                    if (IsVertexWeightedToSet(in w, footSrcBones) && z < footMinZ)
                        footMinZ = z;
                    else if (IsVertexWeightedToSet(in w, calfSrcBones) && z < calfMinZ)
                        calfMinZ = z;
                }
            }
        }

        float chosenMinZ = !float.IsInfinity(footMinZ)
            ? footMinZ
            : (!float.IsInfinity(calfMinZ) ? calfMinZ : allNonDegMinZ);

        if (!float.IsInfinity(chosenMinZ))
            return (chosenMinZ, allNonDegMaxZ);

        float rawMinZ = float.PositiveInfinity;
        float rawMaxZ = float.NegativeInfinity;
        foreach (var part in parts)
        {
            for (int i = 0; i < part.Vertices.Count; i++)
            {
                float z = SourceMath.MetersYUpToSourceInches(part.Vertices[i].Position, heightScale, flip180).Z;
                if (z < rawMinZ) rawMinZ = z;
                if (z > rawMaxZ) rawMaxZ = z;
            }
        }
        return (rawMinZ, rawMaxZ);
    }

    private static List<RetargetedBoneConstraint> BuildRetargetedBoneConstraints(
        AvatarScene scene,
        int[] srcToFinalBone,
        int coreBoneCount,
        List<SmdBone> proportionSkeleton)
    {
        var list = new List<RetargetedBoneConstraint>();
        if (scene.Constraints.Count == 0 || proportionSkeleton.Count == 0)
            return list;

        foreach (var con in scene.Constraints)
        {
            if (con.Type is not (BoneConstraintType.Parent or BoneConstraintType.Position or BoneConstraintType.Rotation))
                continue;
            if (con.GlobalWeight <= 1e-3f || con.Sources.Count == 0)
                continue;
            if (con.TargetBoneIndex < 0 || con.TargetBoneIndex >= srcToFinalBone.Length)
                continue;

            int targetId = srcToFinalBone[con.TargetBoneIndex];
            if (targetId < coreBoneCount || targetId >= proportionSkeleton.Count)
                continue;

            var mergedSources = new Dictionary<int, float>();
            foreach (var src in con.Sources)
            {
                if (src.BoneIndex < 0 || src.BoneIndex >= srcToFinalBone.Length || src.Weight <= 1e-4f)
                    continue;
                int srcId = srcToFinalBone[src.BoneIndex];
                if (srcId < 0 || srcId >= proportionSkeleton.Count || srcId == targetId)
                    continue;
                mergedSources[srcId] = mergedSources.TryGetValue(srcId, out float prev) ? prev + src.Weight : src.Weight;
            }
            if (mergedSources.Count == 0)
                continue;

            var rc = new RetargetedBoneConstraint
            {
                Type = con.Type,
                TargetBoneId = targetId,
                GlobalWeight = Math.Clamp(con.GlobalWeight, 0f, 1f),
                // Map Unity Y-up constraint axis masks (X, Y-up, Z-fwd) -> Source Z-up (X, Y-fwd, Z-up)
                AffectsPositionX = con.AffectsPositionX,
                AffectsPositionY = con.AffectsPositionZ,
                AffectsPositionZ = con.AffectsPositionY,
                AffectsRotationX = con.AffectsRotationX,
                AffectsRotationY = con.AffectsRotationZ,
                AffectsRotationZ = con.AffectsRotationY
            };
            foreach (var (sId, sW) in mergedSources)
                rc.Sources.Add(new RetargetedBoneConstraintSource(sId, sW));
            list.Add(rc);
        }

        return list;
    }

    private static string NormalizeAtomicChainPrefix(string boneName)
    {
        if (string.IsNullOrWhiteSpace(boneName))
            return string.Empty;

        string s = boneName.Trim().ToLowerInvariant();
        // Iteratively strip trailing numeric/segment/directional indices (e.g. hem_01_02, skirt_F_1, hair.L.001 -> hem / skirt / hair)
        while (s.Length > 1)
        {
            int cut = s.Length;
            while (cut > 0 && (char.IsDigit(s[cut - 1]) || s[cut - 1] is '_' or '.' or '-'))
                cut--;
            if (cut < s.Length)
            {
                s = s[..cut];
                continue;
            }

            // Strip single-letter directional suffix separated by delimiter (_l, _r, _f, _b, .l, .r)
            if (s.Length >= 3 && s[^2] is '_' or '.' or '-' && s[^1] is 'l' or 'r' or 'f' or 'b')
            {
                s = s[..^2];
                continue;
            }
            // Strip two-letter diagonal suffix (_fl, _fr, _bl, _br)
            if (s.Length >= 4 && s[^3] is '_' or '.' or '-' &&
                s[^2] is 'f' or 'b' && s[^1] is 'l' or 'r')
            {
                s = s[..^3];
                continue;
            }
            break;
        }

        return s.Trim('_', '.', '-');
    }

    private static float ComputeNonDegenerateMinZ(Vector3[] positions)
    {
        float minZ = float.PositiveInfinity;
        int triCount = positions.Length / 3;
        for (int t = 0; t < triCount; t++)
        {
            int i0 = t * 3;
            Vector3 p0 = positions[i0];
            Vector3 p1 = positions[i0 + 1];
            Vector3 p2 = positions[i0 + 2];
            if (Vector3.Cross(p1 - p0, p2 - p0).LengthSquared() <= 1e-8f)
                continue;
            if (p0.Z < minZ) minZ = p0.Z;
            if (p1.Z < minZ) minZ = p1.Z;
            if (p2.Z < minZ) minZ = p2.Z;
        }
        return minZ;
    }

    private static float ComputeNonDegenerateMinZFromSource(AvatarMeshPart part, float heightScale, bool flip180)
        => ComputeNonDegenerateMinMaxZFromSource(part, heightScale, flip180).MinZ;

    private static (float MinZ, float MaxZ) ComputeNonDegenerateMinMaxZFromSource(AvatarMeshPart part, float heightScale, bool flip180)
    {
        float minZ = float.PositiveInfinity;
        float maxZ = float.NegativeInfinity;
        int triCount = part.Vertices.Count / 3;
        for (int t = 0; t < triCount; t++)
        {
            int i0 = t * 3;
            Vector3 p0 = SourceMath.MetersYUpToSourceInches(part.Vertices[i0].Position, heightScale, flip180);
            Vector3 p1 = SourceMath.MetersYUpToSourceInches(part.Vertices[i0 + 1].Position, heightScale, flip180);
            Vector3 p2 = SourceMath.MetersYUpToSourceInches(part.Vertices[i0 + 2].Position, heightScale, flip180);
            if (Vector3.Cross(p1 - p0, p2 - p0).LengthSquared() <= 1e-8f)
                continue;
            if (p0.Z < minZ) minZ = p0.Z;
            if (p1.Z < minZ) minZ = p1.Z;
            if (p2.Z < minZ) minZ = p2.Z;
            if (p0.Z > maxZ) maxZ = p0.Z;
            if (p1.Z > maxZ) maxZ = p1.Z;
            if (p2.Z > maxZ) maxZ = p2.Z;
        }
        return (minZ, maxZ);
    }

    // -------------------------------------------------------------------------
    // Facial BlendShape -> L4D2 Source VTA Flex Retargeting
    // -------------------------------------------------------------------------

    private static readonly (string CanonicalFlexName, string[] ExactAliases)[] FacialFlexFallbackAliases =
    [
        ("blink", ["blink", "vrc.blink", "blink_both", "eye_blink", "eyes_blink", "eye_close", "eyes_close", "eyes_closed", "close_eyes", "fcl_eye_close", "まばたき", "目閉じ", "両目閉じ"]),
        ("left_lid_closer", ["blink_left", "blink_l", "wink_left", "wink_l", "eye_close_l", "eye_close_left", "fcl_eye_close_l", "left_lid_closer", "leftlid", "ウィンク左", "ウインク左", "左目閉じ"]),
        ("right_lid_closer", ["blink_right", "blink_r", "wink_right", "wink_r", "eye_close_r", "eye_close_right", "fcl_eye_close_r", "right_lid_closer", "rightlid", "ウィンク右", "ウインク右", "右目閉じ"]),
        ("lid_raiser", ["look_up", "lookup", "eyes_up", "eye_lookup", "vrc.lookup", "lid_raiser", "eye_wide"]),
        ("lid_droop", ["look_down", "lookdown", "eyes_down", "eye_lookdown", "vrc.lookdown", "lid_droop"]),
        ("jaw_drop", ["vrc.v_aa", "v_aa", "viseme_aa", "mouth_a", "mth_a", "fcl_mth_a", "jaw_drop", "mouth_open", "aa", "a", "あ"]),
        ("lip_part", ["vrc.v_e", "v_e", "viseme_e", "mouth_e", "mth_e", "fcl_mth_e", "e", "え"]),
        ("lip_stretch", ["vrc.v_ih", "v_ih", "viseme_ih", "mouth_i", "mth_i", "fcl_mth_i", "ih", "i", "い"]),
        ("lip_funnel", ["vrc.v_oh", "v_oh", "viseme_oh", "mouth_o", "mth_o", "fcl_mth_o", "oh", "o", "お"]),
        ("lip_pucker", ["vrc.v_ou", "v_ou", "viseme_ou", "mouth_u", "mth_u", "fcl_mth_u", "ou", "u", "う"]),
        ("bite", ["vrc.v_ff", "v_ff", "viseme_ff", "vrc.v_th", "v_th", "viseme_th", "bite"]),
        ("presser", ["vrc.v_pp", "v_pp", "viseme_pp", "presser", "mouth_close"]),
        ("smile", ["smile", "happy", "joy", "laugh", "fcl_all_joy", "fcl_mth_joy", "fcl_mth_fun", "笑い", "笑顔", "にっこり"])
    ];

    internal static List<RetargetedFlexChannel> BuildRetargetedFlexChannels(
        AvatarMeshPart sourcePart,
        AvatarFacialMapping? facialMapping,
        DualQuaternion[] boneRetargetDqs,
        float heightScale,
        bool flip180)
    {
        var result = new List<RetargetedFlexChannel>();
        if (sourcePart.BlendShapes.Count == 0 || sourcePart.Vertices.Count == 0)
            return result;

        // Index source blendshapes by exact name (and case-insensitive fallback)
        var byExactName = new Dictionary<string, AvatarBlendShapeChannel>(StringComparer.Ordinal);
        var byIgnoreCase = new Dictionary<string, AvatarBlendShapeChannel>(StringComparer.OrdinalIgnoreCase);
        var byStrippedPrefix = new Dictionary<string, AvatarBlendShapeChannel>(StringComparer.OrdinalIgnoreCase);
        foreach (var ch in sourcePart.BlendShapes)
        {
            if (string.IsNullOrWhiteSpace(ch.Name)) continue;
            byExactName.TryAdd(ch.Name, ch);
            byIgnoreCase.TryAdd(ch.Name, ch);
            string stripped = StripBlendShapeGroupPrefix(ch.Name);
            if (!string.IsNullOrEmpty(stripped))
                byStrippedPrefix.TryAdd(stripped, ch);
        }

        AvatarBlendShapeChannel? FindChannel(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            if (byExactName.TryGetValue(name, out var exact)) return exact;
            if (byIgnoreCase.TryGetValue(name, out var ic)) return ic;
            string stripped = StripBlendShapeGroupPrefix(name);
            return !string.IsNullOrEmpty(stripped) && byStrippedPrefix.TryGetValue(stripped, out var sp) ? sp : null;
        }

        // Prefer standard VRChat visemes (e.g. vrc.v_aa, vrc.v_oh) over extreme face-tracking .FT variants
        // (e.g. vrc.v_aa.FT) whenever the standard non-FT shape exists on the mesh.
        AvatarBlendShapeChannel? FindPreferredVisemeChannel(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            string trimmed = name.Trim();
            if (trimmed.EndsWith(".FT", StringComparison.OrdinalIgnoreCase) ||
                trimmed.EndsWith("_FT", StringComparison.OrdinalIgnoreCase))
            {
                string baseName = trimmed[..^3];
                var standard = FindChannel(baseName);
                if (standard is not null)
                    return standard;
            }
            return FindChannel(trimmed);
        }

        var selectedPairs = new List<(string CanonicalName, AvatarBlendShapeChannel Channel)>();
        var assignedCanonical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAssign(string canonicalName, AvatarBlendShapeChannel? ch)
        {
            if (ch is null || assignedCanonical.Contains(canonicalName))
                return;
            assignedCanonical.Add(canonicalName);
            selectedPairs.Add((canonicalName, ch));
        }

        // 1. Priority: explicit VRCAvatarDescriptor FacialMapping (visemes & eyelids)
        if (facialMapping is not null)
        {
            bool eyelidsMeshMatches = string.IsNullOrWhiteSpace(facialMapping.EyelidsMeshName) ||
                string.Equals(facialMapping.EyelidsMeshName, sourcePart.Name, StringComparison.OrdinalIgnoreCase);
            if (eyelidsMeshMatches)
            {
                TryAssign("blink", FindChannel(facialMapping.BlinkBlendShape));
                TryAssign("lid_raiser", FindChannel(facialMapping.LookUpBlendShape));
                TryAssign("lid_droop", FindChannel(facialMapping.LookDownBlendShape));
            }

            bool visemeMeshMatches = string.IsNullOrWhiteSpace(facialMapping.VisemeMeshName) ||
                string.Equals(facialMapping.VisemeMeshName, sourcePart.Name, StringComparison.OrdinalIgnoreCase);
            if (visemeMeshMatches && facialMapping.VisemeBlendShapes is { Length: > 0 } visemes)
            {
                // Standard VRChat 15 visemes: 0:sil, 1:PP, 2:FF, 3:TH, 4:DD, 5:kk, 6:CH, 7:SS, 8:nn, 9:RR, 10:aa, 11:E, 12:ih, 13:oh, 14:ou
                if (visemes.Length > 10) TryAssign("jaw_drop", FindPreferredVisemeChannel(visemes[10]));
                if (visemes.Length > 11) TryAssign("lip_part", FindPreferredVisemeChannel(visemes[11]));
                if (visemes.Length > 12) TryAssign("lip_stretch", FindPreferredVisemeChannel(visemes[12]));
                if (visemes.Length > 13) TryAssign("lip_funnel", FindPreferredVisemeChannel(visemes[13]));
                if (visemes.Length > 14) TryAssign("lip_pucker", FindPreferredVisemeChannel(visemes[14]));
                if (visemes.Length > 2) TryAssign("bite", FindPreferredVisemeChannel(visemes[2]));
                if (visemes.Length > 3) TryAssign("bite", FindPreferredVisemeChannel(visemes[3]));
                if (visemes.Length > 1) TryAssign("presser", FindPreferredVisemeChannel(visemes[1]));
            }
        }

        // 2. Gentle fallback matching for common blink/wink/viseme/smile names on unassigned canonical channels
        foreach (var (canonicalName, aliases) in FacialFlexFallbackAliases)
        {
            if (assignedCanonical.Contains(canonicalName))
                continue;

            AvatarBlendShapeChannel? matched = null;
            for (int a = 0; a < aliases.Length && matched is null; a++)
            {
                matched = FindChannel(aliases[a]);
            }

            if (matched is not null)
            {
                TryAssign(canonicalName, matched);
            }
        }

        if (selectedPairs.Count == 0)
            return result;

        // 3. Transform remaining deltas (post pre-bake subtraction) into Source Z-Up Inches + DQS retargeted orientation
        Span<(int Bone, float Weight)> weightPairs = stackalloc (int, float)[4];
        const float minPosDeltaSq = 1e-8f;
        const float minNrmDeltaSq = 1e-7f;

        foreach (var (canonicalName, ch) in selectedPairs)
        {
            var (remPos, remNrm) = ch.ComputeRemainingFlexDeltas();
            int count = Math.Min(ch.VertexIndices.Length, remPos.Length);
            if (count == 0)
                continue;

            var outIndices = new List<int>(count);
            var outPos = new List<Vector3>(count);
            var outNrm = new List<Vector3>(count);

            for (int i = 0; i < count; i++)
            {
                int vi = ch.VertexIndices[i];
                if (vi < 0 || vi >= sourcePart.Vertices.Count)
                    continue;

                Vector3 dpSrc = SourceMath.MetersYUpToSourceInches(remPos[i], heightScale, flip180);
                Vector3 dnRaw = i < remNrm.Length ? remNrm[i] : Vector3.Zero;
                float dnx = flip180 ? -dnRaw.X : dnRaw.X;
                float dnz = flip180 ? -dnRaw.Z : dnRaw.Z;
                Vector3 dnSrc = new(dnx, -dnz, dnRaw.Y);

                if (dpSrc.LengthSquared() < minPosDeltaSq && dnSrc.LengthSquared() < minNrmDeltaSq)
                    continue;

                if (boneRetargetDqs.Length > 0)
                {
                    sourcePart.Vertices[vi].Weights.GetPairs(weightPairs);
                    DualQuaternion blendedDq = BlendDualQuaternions(weightPairs, boneRetargetDqs, out bool hasWeights);
                    if (hasWeights)
                    {
                        dpSrc = Vector3.Transform(dpSrc, blendedDq.Real);
                        dnSrc = Vector3.Transform(dnSrc, blendedDq.Real);
                    }
                }

                if (dpSrc.LengthSquared() < minPosDeltaSq && dnSrc.LengthSquared() < minNrmDeltaSq)
                    continue;

                outIndices.Add(vi);
                outPos.Add(dpSrc);
                outNrm.Add(dnSrc);
            }

            if (outIndices.Count == 0)
                continue;

            // Cap maximum downward / mouth-opening flex displacement to a natural proportion of head size
            // (~3.2% of head height, ~0.16..0.28 in) so L4D2 speech/hurt flexes never stretch the mouth unnaturally wide.
            bool isMouthOpeningChannel = canonicalName is "jaw_drop" or "lip_part" or "lip_funnel" or "lip_pucker" or "lip_stretch";
            if (isMouthOpeningChannel)
            {
                float estimatedHeadHeightInches = 8.0f * Math.Clamp(heightScale, 0.5f, 2.0f);
                float maxDownwardCap = Math.Clamp(estimatedHeadHeightInches * 0.032f, 0.16f, 0.28f);
                float maxMagCap = maxDownwardCap * 1.15f;
                float maxDownward = 0f;
                float maxMag = 0f;
                for (int k = 0; k < outPos.Count; k++)
                {
                    float down = -outPos[k].Z;
                    if (down > maxDownward) maxDownward = down;
                    float mag = outPos[k].Length();
                    if (mag > maxMag) maxMag = mag;
                }

                float scale = 1f;
                if (maxDownward > maxDownwardCap)
                    scale = MathF.Min(scale, maxDownwardCap / maxDownward);
                if (maxMag > maxMagCap)
                    scale = MathF.Min(scale, maxMagCap / maxMag);

                if (scale < 0.999f)
                {
                    for (int k = 0; k < outPos.Count; k++)
                    {
                        outPos[k] *= scale;
                        outNrm[k] *= scale;
                    }
                }
            }

            result.Add(new RetargetedFlexChannel
            {
                Name = canonicalName,
                SourceBlendShapeName = ch.Name,
                VertexIndices = outIndices.ToArray(),
                PositionDeltas = outPos.ToArray(),
                NormalDeltas = outNrm.ToArray()
            });
        }

        return result;
    }

    private static string StripBlendShapeGroupPrefix(string name)
    {
        string trimmed = name.Trim();
        int dotIdx = trimmed.LastIndexOf('.');
        if (dotIdx > 0 && dotIdx < trimmed.Length - 1)
        {
            string prefix = trimmed[..dotIdx];
            if (!prefix.Equals("vrc", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed[(dotIdx + 1)..];
        }
        return trimmed.Trim();
    }

    // -------------------------------------------------------------------------
    // Conservative Rest-Pose Inner Body Skin Occlusion Culling
    // (AvatarOptimizer-style 5-ray cone short-range raycast + interior pinhole denoising + 3-ring topological safety erosion)
    // -------------------------------------------------------------------------

    private readonly record struct OccluderTri(Vector3 V0, Vector3 V1, Vector3 V2, Vector3 Edge1, Vector3 Edge2);

    // -------------------------------------------------------------------------
    // Zero-scale hidden bone subtree sanitization & data-driven 1P / PhysBone inspection
    // -------------------------------------------------------------------------

    internal static bool[] DetectZeroScaleBoneSubtrees(IReadOnlyList<AvatarBone> bones)
    {
        int n = bones.Count;
        var result = new bool[n];
        if (n == 0) return result;

        var directZero = new bool[n];
        bool anyZero = false;
        for (int i = 0; i < n; i++)
        {
            var s = bones[i].LocalScale;
            if (s.LengthSquared() < 1e-6f ||
                MathF.Abs(s.X) < 1e-4f ||
                MathF.Abs(s.Y) < 1e-4f ||
                MathF.Abs(s.Z) < 1e-4f)
            {
                directZero[i] = true;
                anyZero = true;
            }
        }

        if (!anyZero) return result;

        for (int i = 0; i < n; i++)
        {
            int cur = i;
            int guard = 0;
            while (cur >= 0 && cur < n && guard++ < n)
            {
                if (directZero[cur])
                {
                    result[i] = true;
                    break;
                }
                cur = bones[cur].ParentIndex;
            }
        }

        return result;
    }

    internal static AvatarMeshPart SanitizeZeroScaleBoneGeometry(AvatarMeshPart part, bool[] isZeroScaleBone)
    {
        if (isZeroScaleBone.Length == 0 || part.Vertices.Count < 3)
            return part;

        bool anyZeroBone = false;
        for (int i = 0; i < isZeroScaleBone.Length; i++)
        {
            if (isZeroScaleBone[i]) { anyZeroBone = true; break; }
        }
        if (!anyZeroBone) return part;

        static float ZeroScaleWeightSum(in BoneWeight4 bw, bool[] zeroMask)
        {
            float sum = 0f;
            if (bw.Weight0 > 1e-6f && (uint)bw.Bone0 < (uint)zeroMask.Length && zeroMask[bw.Bone0]) sum += bw.Weight0;
            if (bw.Weight1 > 1e-6f && (uint)bw.Bone1 < (uint)zeroMask.Length && zeroMask[bw.Bone1]) sum += bw.Weight1;
            if (bw.Weight2 > 1e-6f && (uint)bw.Bone2 < (uint)zeroMask.Length && zeroMask[bw.Bone2]) sum += bw.Weight2;
            if (bw.Weight3 > 1e-6f && (uint)bw.Bone3 < (uint)zeroMask.Length && zeroMask[bw.Bone3]) sum += bw.Weight3;
            return sum;
        }

        static BoneWeight4 StripAndRenormalizeZeroScaleWeights(in BoneWeight4 bw, bool[] zeroMask)
        {
            int b0 = bw.Bone0, b1 = bw.Bone1, b2 = bw.Bone2, b3 = bw.Bone3;
            float w0 = bw.Weight0, w1 = bw.Weight1, w2 = bw.Weight2, w3 = bw.Weight3;

            if ((uint)b0 < (uint)zeroMask.Length && zeroMask[b0]) { b0 = 0; w0 = 0f; }
            if ((uint)b1 < (uint)zeroMask.Length && zeroMask[b1]) { b1 = 0; w1 = 0f; }
            if ((uint)b2 < (uint)zeroMask.Length && zeroMask[b2]) { b2 = 0; w2 = 0f; }
            if ((uint)b3 < (uint)zeroMask.Length && zeroMask[b3]) { b3 = 0; w3 = 0f; }

            float rem = w0 + w1 + w2 + w3;
            if (rem > 1e-6f)
            {
                float inv = 1f / rem;
                w0 *= inv;
                w1 *= inv;
                w2 *= inv;
                w3 *= inv;
            }

            return new BoneWeight4
            {
                Bone0 = b0, Bone1 = b1, Bone2 = b2, Bone3 = b3,
                Weight0 = w0, Weight1 = w1, Weight2 = w2, Weight3 = w3
            };
        }

        // Fast path: check if any vertex in this part references a zero-scale bone
        bool touchesZeroBone = false;
        for (int i = 0; i < part.Vertices.Count; i++)
        {
            if (ZeroScaleWeightSum(part.Vertices[i].Weights, isZeroScaleBone) > 0f)
            {
                touchesZeroBone = true;
                break;
            }
        }
        if (!touchesZeroBone) return part;

        int vertCount = part.Vertices.Count;
        var cleaned = new AvatarMeshPart
        {
            Name = part.Name,
            SourceNodeIndex = part.SourceNodeIndex,
            DefaultActive = part.DefaultActive,
            BlendShapesPreBakedIntoVertices = part.BlendShapesPreBakedIntoVertices
        };
        cleaned.Vertices.Capacity = vertCount;

        var oldToNewVertex = new int[vertCount];
        Array.Fill(oldToNewVertex, -1);

        foreach (var sm in part.SubMeshes)
        {
            int newStart = cleaned.Vertices.Count;
            int start = Math.Max(0, sm.StartVertex);
            int end = Math.Min(vertCount, sm.StartVertex + sm.VertexCount);
            for (int vi = start; vi + 2 < end; vi += 3)
            {
                var v0 = part.Vertices[vi];
                var v1 = part.Vertices[vi + 1];
                var v2 = part.Vertices[vi + 2];

                float z0 = ZeroScaleWeightSum(v0.Weights, isZeroScaleBone);
                float z1 = ZeroScaleWeightSum(v1.Weights, isZeroScaleBone);
                float z2 = ZeroScaleWeightSum(v2.Weights, isZeroScaleBone);

                // Drop any triangle where any vertex is >= 50% weighted to a zero-scale hidden bone subtree
                if (z0 >= 0.50f || z1 >= 0.50f || z2 >= 0.50f)
                    continue;

                if (z0 > 0f) v0.Weights = StripAndRenormalizeZeroScaleWeights(v0.Weights, isZeroScaleBone);
                if (z1 > 0f) v1.Weights = StripAndRenormalizeZeroScaleWeights(v1.Weights, isZeroScaleBone);
                if (z2 > 0f) v2.Weights = StripAndRenormalizeZeroScaleWeights(v2.Weights, isZeroScaleBone);

                int dstBase = cleaned.Vertices.Count;
                oldToNewVertex[vi] = dstBase;
                oldToNewVertex[vi + 1] = dstBase + 1;
                oldToNewVertex[vi + 2] = dstBase + 2;
                cleaned.Vertices.Add(v0);
                cleaned.Vertices.Add(v1);
                cleaned.Vertices.Add(v2);
            }

            int newCount = cleaned.Vertices.Count - newStart;
            if (newCount > 0)
            {
                cleaned.SubMeshes.Add(new AvatarSubMesh
                {
                    MaterialIndex = sm.MaterialIndex,
                    StartVertex = newStart,
                    VertexCount = newCount
                });
            }
        }

        foreach (var bs in part.BlendShapes)
        {
            if (bs.VertexIndices.Length == 0) continue;
            var newIndices = new List<int>(bs.VertexIndices.Length);
            var newPos = new List<Vector3>(bs.VertexIndices.Length);
            var newNrm = new List<Vector3>(bs.VertexIndices.Length);
            for (int k = 0; k < bs.VertexIndices.Length; k++)
            {
                int oldVi = bs.VertexIndices[k];
                if ((uint)oldVi >= (uint)oldToNewVertex.Length) continue;
                int newVi = oldToNewVertex[oldVi];
                if (newVi < 0) continue;

                newIndices.Add(newVi);
                newPos.Add(k < bs.PositionDeltas.Length ? bs.PositionDeltas[k] : Vector3.Zero);
                newNrm.Add(k < bs.NormalDeltas.Length ? bs.NormalDeltas[k] : Vector3.Zero);
            }

            if (newIndices.Count > 0)
            {
                cleaned.BlendShapes.Add(new AvatarBlendShapeChannel
                {
                    Name = bs.Name,
                    VertexIndices = newIndices.ToArray(),
                    PositionDeltas = newPos.ToArray(),
                    NormalDeltas = newNrm.ToArray(),
                    AppliedWeight = bs.AppliedWeight
                });
            }
        }

        return cleaned;
    }

    private static bool IsForearmOrHandRole(HumanoidBone r) =>
        r is HumanoidBone.LeftLowerArm or HumanoidBone.RightLowerArm or
             HumanoidBone.LeftHand or HumanoidBone.RightHand ||
        (r >= HumanoidBone.LeftThumbProximal && r <= HumanoidBone.RightLittleDistal);

    private static bool HasSignificantForearmOrHandWeights(AvatarMeshPart part, HumanoidBone[] nearestRole)
    {
        if (part.Vertices.Count < 3 || nearestRole.Length == 0)
            return false;

        int step = Math.Max(1, part.Vertices.Count / 4000);
        int sampled = 0;
        int distalVerts = 0;
        for (int i = 0; i < part.Vertices.Count; i += step)
        {
            sampled++;
            var bw = part.Vertices[i].Weights;
            float w = 0f;
            if (bw.Weight0 > 1e-5f && (uint)bw.Bone0 < (uint)nearestRole.Length && IsForearmOrHandRole(nearestRole[bw.Bone0])) w += bw.Weight0;
            if (bw.Weight1 > 1e-5f && (uint)bw.Bone1 < (uint)nearestRole.Length && IsForearmOrHandRole(nearestRole[bw.Bone1])) w += bw.Weight1;
            if (bw.Weight2 > 1e-5f && (uint)bw.Bone2 < (uint)nearestRole.Length && IsForearmOrHandRole(nearestRole[bw.Bone2])) w += bw.Weight2;
            if (bw.Weight3 > 1e-5f && (uint)bw.Bone3 < (uint)nearestRole.Length && IsForearmOrHandRole(nearestRole[bw.Bone3])) w += bw.Weight3;
            if (w >= 0.25f)
                distalVerts++;
        }

        return distalVerts >= 6 || (sampled > 0 && distalVerts / (float)sampled >= 0.02f);
    }

    public static HashSet<string> BuildFirstPersonRecommendedPartNames(AvatarScene scene)
    {
        var recommended = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (scene.Bones.Count == 0 || scene.MeshParts.Count == 0)
            return recommended;

        var nearestRole = BuildNearestHumanoidRoleMap(scene.Bones);
        bool hasAnyActive = scene.MeshParts.Any(p => p.DefaultActive && p.Vertices.Count >= 3);
        var evalParts = new List<(AvatarMeshPart Part, PartExportMode Mode)>(scene.MeshParts.Count);
        int totalSceneVerts = 0;
        foreach (var p in scene.MeshParts)
        {
            totalSceneVerts += p.Vertices.Count;
            var mode = (!hasAnyActive || p.DefaultActive) ? PartExportMode.AlwaysVisible : PartExportMode.Hidden;
            evalParts.Add((p, mode));
        }

        var bodySkinParts = IdentifyHumanoidBodySkinCandidateParts(scene, evalParts, minCandidateVertices: 3000);
        if (bodySkinParts.Count == 0 && totalSceneVerts < 12_000)
        {
            bodySkinParts = IdentifyHumanoidBodySkinCandidateParts(scene, evalParts, minCandidateVertices: 0);
        }

        foreach (var bp in bodySkinParts)
        {
            if (HasSignificantForearmOrHandWeights(bp, nearestRole))
                recommended.Add(bp.Name);
        }

        // Also include default-active tight arm warmers / gloves (>= 85% arm/finger weight, < 2% torso/head/leg weight,
        // non-PhysBone prop, and 95th-percentile radial distance <= 3.2" from UpperArm->Forearm->Hand segments).
        AddTightArmWarmerAndGloveRecommendations(scene, nearestRole, recommended);

        // Also recommend any non-default-active body skin mesh in case the user toggles an alternate body mesh on
        if (recommended.Count > 0)
        {
            int minVerts = totalSceneVerts < 12_000 ? 0 : 3000;
            foreach (var p in scene.MeshParts)
            {
                if (!p.DefaultActive &&
                    IsHumanoidBodySkinCandidatePart(p, nearestRole, minVerts) &&
                    HasSignificantForearmOrHandWeights(p, nearestRole))
                {
                    recommended.Add(p.Name);
                }
            }
            return recommended;
        }

        // Fallback when the avatar has no monolithic humanoid body mesh: include any part carrying forearm/hand weights
        foreach (var p in scene.MeshParts)
        {
            if (HasSignificantForearmOrHandWeights(p, nearestRole))
                recommended.Add(p.Name);
        }

        return recommended;
    }

    private static Vector3 ClosestPointOnSegment(Vector3 p, Vector3 a, Vector3 b)
    {
        Vector3 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq <= 1e-8f) return a;
        float t = Math.Clamp(Vector3.Dot(p - a, ab) / lenSq, 0f, 1f);
        return a + ab * t;
    }

    private static bool IsStrictArmOrFingerRole(HumanoidBone r) =>
        r is HumanoidBone.LeftUpperArm or HumanoidBone.RightUpperArm or
             HumanoidBone.LeftLowerArm or HumanoidBone.RightLowerArm or
             HumanoidBone.LeftHand or HumanoidBone.RightHand ||
        (r >= HumanoidBone.LeftThumbProximal && r <= HumanoidBone.RightLittleDistal);

    private static bool IsTorsoHeadOrLegRole(HumanoidBone r) =>
        r is HumanoidBone.Hips or HumanoidBone.Spine or HumanoidBone.Chest or HumanoidBone.UpperChest or
             HumanoidBone.Neck or HumanoidBone.Head or HumanoidBone.LeftEye or HumanoidBone.RightEye or HumanoidBone.Jaw or
             HumanoidBone.LeftShoulder or HumanoidBone.RightShoulder or
             HumanoidBone.LeftUpperLeg or HumanoidBone.RightUpperLeg or
             HumanoidBone.LeftLowerLeg or HumanoidBone.RightLowerLeg or
             HumanoidBone.LeftFoot or HumanoidBone.RightFoot or
             HumanoidBone.LeftToes or HumanoidBone.RightToes;

    private static void AddTightArmWarmerAndGloveRecommendations(
        AvatarScene scene,
        HumanoidBone[] nearestRole,
        HashSet<string> recommended)
    {
        // Build arm bone segments in scene (Unity meters) space
        var armSegments = new List<(Vector3 A, Vector3 B)>(4);
        Vector3? FindRolePos(HumanoidBone role)
        {
            foreach (var b in scene.Bones)
            {
                if (b.HumanoidRole == role)
                    return b.WorldMatrix.Translation;
            }
            return null;
        }

        var lUpper = FindRolePos(HumanoidBone.LeftUpperArm);
        var lLower = FindRolePos(HumanoidBone.LeftLowerArm);
        var lHand = FindRolePos(HumanoidBone.LeftHand);
        var rUpper = FindRolePos(HumanoidBone.RightUpperArm);
        var rLower = FindRolePos(HumanoidBone.RightLowerArm);
        var rHand = FindRolePos(HumanoidBone.RightHand);

        if (lUpper.HasValue && lLower.HasValue) armSegments.Add((lUpper.Value, lLower.Value));
        if (lLower.HasValue && lHand.HasValue) armSegments.Add((lLower.Value, lHand.Value));
        if (rUpper.HasValue && rLower.HasValue) armSegments.Add((rUpper.Value, rLower.Value));
        if (rLower.HasValue && rHand.HasValue) armSegments.Add((rLower.Value, rHand.Value));
        if (armSegments.Count == 0)
            return;

        // Collect all non-humanoid VRCPhysBone subtree bone indices
        var physBoneIndices = new HashSet<int>();
        if (scene.PhysBones.Count > 0)
        {
            var children = new Dictionary<int, List<int>>();
            for (int i = 0; i < scene.Bones.Count; i++)
            {
                int p = scene.Bones[i].ParentIndex;
                if (p >= 0)
                {
                    if (!children.TryGetValue(p, out var list)) { list = []; children[p] = list; }
                    list.Add(i);
                }
            }

            var queue = new Queue<int>();
            foreach (var pb in scene.PhysBones)
            {
                if (pb.RootBoneIndex < 0 || pb.RootBoneIndex >= scene.Bones.Count) continue;
                var ignoreSet = pb.IgnoreBoneIndices.Count > 0 ? new HashSet<int>(pb.IgnoreBoneIndices) : null;
                queue.Enqueue(pb.RootBoneIndex);
                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    if (ignoreSet is not null && ignoreSet.Contains(cur)) continue;
                    if (scene.Bones[cur].HumanoidRole == HumanoidBone.None && physBoneIndices.Add(cur))
                    {
                        if (children.TryGetValue(cur, out var kids))
                        {
                            foreach (int kid in kids) queue.Enqueue(kid);
                        }
                    }
                }
            }
        }

        const float MetersToInches = 39.3701f;
        var radialDists = new List<float>(256);

        foreach (var p in scene.MeshParts)
        {
            if (!p.DefaultActive || p.Vertices.Count < 3 || recommended.Contains(p.Name))
                continue;
            if (p.SourceNodeIndex >= 0 && physBoneIndices.Contains(p.SourceNodeIndex))
                continue;
            if (!HasSignificantForearmOrHandWeights(p, nearestRole))
                continue;

            int step = Math.Max(1, p.Vertices.Count / 2000);
            int sampled = 0;
            float totalArmWeight = 0f;
            float totalTorsoHeadLegWeight = 0f;
            float totalPhysBoneWeight = 0f;
            float totalWeight = 0f;
            radialDists.Clear();

            for (int i = 0; i < p.Vertices.Count; i += step)
            {
                sampled++;
                var v = p.Vertices[i];
                var bw = v.Weights;

                void Accum(int bIdx, float w)
                {
                    if (w <= 1e-5f || (uint)bIdx >= (uint)nearestRole.Length) return;
                    totalWeight += w;
                    if (physBoneIndices.Contains(bIdx)) totalPhysBoneWeight += w;
                    var role = nearestRole[bIdx];
                    if (IsStrictArmOrFingerRole(role)) totalArmWeight += w;
                    else if (IsTorsoHeadOrLegRole(role)) totalTorsoHeadLegWeight += w;
                }

                Accum(bw.Bone0, bw.Weight0);
                Accum(bw.Bone1, bw.Weight1);
                Accum(bw.Bone2, bw.Weight2);
                Accum(bw.Bone3, bw.Weight3);

                float bestDist = float.PositiveInfinity;
                for (int s = 0; s < armSegments.Count; s++)
                {
                    var seg = armSegments[s];
                    float d = Vector3.Distance(v.Position, ClosestPointOnSegment(v.Position, seg.A, seg.B));
                    if (d < bestDist) bestDist = d;
                }
                radialDists.Add(bestDist * MetersToInches);
            }

            if (sampled == 0 || totalWeight <= 1e-4f || radialDists.Count == 0)
                continue;

            float armShare = totalArmWeight / totalWeight;
            float torsoHeadLegShare = totalTorsoHeadLegWeight / totalWeight;
            float physBoneShare = totalPhysBoneWeight / totalWeight;
            if (armShare < 0.85f || torsoHeadLegShare >= 0.02f || physBoneShare >= 0.20f)
                continue;

            radialDists.Sort();
            int p95Idx = Math.Clamp((int)MathF.Floor((radialDists.Count - 1) * 0.95f), 0, radialDists.Count - 1);
            if (radialDists[p95Idx] <= 3.2f)
            {
                recommended.Add(p.Name);
            }
        }
    }

    /// <summary>
    /// Single-source-of-truth default recommendation for whether <paramref name="part"/> should be included
    /// in first-person viewmodel arms (<c>v_arms</c>). Returns <c>true</c> for humanoid bare body/hand meshes,
    /// <c>false</c> for outer wide-sleeve clothing/hair/face/shoes, and falls back to forearm/hand-weighted
    /// parts when no monolithic body skin mesh is present.
    /// </summary>
    internal static bool HasExternalArmCoveringPartIn1P(
        AvatarScene scene,
        IReadOnlyList<AvatarMeshPart> included1PParts,
        HashSet<AvatarMeshPart> bodySkinParts)
    {
        if (scene.Bones.Count == 0 || included1PParts.Count == 0)
            return false;

        var nearestRole = BuildNearestHumanoidRoleMap(scene.Bones);
        Span<(int Bone, float Weight)> pairs = stackalloc (int, float)[4];

        foreach (var part in included1PParts)
        {
            if (bodySkinParts.Contains(part) || part.Vertices.Count < 3)
                continue;

            int sleeveVerts = 0;
            for (int i = 0; i < part.Vertices.Count; i++)
            {
                part.Vertices[i].Weights.GetPairs(pairs);
                float armSegmentWeight = 0f;
                for (int k = 0; k < 4; k++)
                {
                    int b = pairs[k].Bone;
                    float w = pairs[k].Weight;
                    if (w <= 1e-5f || (uint)b >= (uint)nearestRole.Length) continue;
                    var role = nearestRole[b];
                    if (role is HumanoidBone.LeftUpperArm or HumanoidBone.RightUpperArm or
                        HumanoidBone.LeftLowerArm or HumanoidBone.RightLowerArm)
                    {
                        armSegmentWeight += w;
                    }
                }
                if (armSegmentWeight >= 0.25f)
                    sleeveVerts++;
            }

            int threshold = part.Vertices.Count < 200 ? 3 : 30;
            if (sleeveVerts >= threshold)
                return true;
        }

        return false;
    }

    internal static AvatarMeshPart ResolveFirstPersonSourceMesh(
        AvatarMeshPart originalPart,
        bool isBodySkinPart,
        bool hasExternalArmCoveringPartIn1P)
    {
        if (isBodySkinPart &&
            !hasExternalArmCoveringPartIn1P &&
            originalPart.Intact1PMesh is { Vertices.Count: > 0 })
        {
            return originalPart.Intact1PMesh;
        }

        return originalPart;
    }

    public static bool RecommendIncludeInFirstPersonArms(AvatarScene scene, AvatarMeshPart part)
    {
        if (scene is null || part is null || part.Vertices.Count < 3 || scene.Bones.Count == 0)
            return false;

        return BuildFirstPersonRecommendedPartNames(scene).Contains(part.Name);
    }

    private static string CleanPhysBoneDisplayName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return "PhysBone";

        string trimmed = rawName.Trim();
        int dollarIdx = trimmed.IndexOf('$');
        if (dollarIdx > 0)
        {
            string prefix = trimmed[..dollarIdx].TrimEnd('_', ' ', '-', '.');
            if (!string.IsNullOrWhiteSpace(prefix))
                trimmed = prefix;
        }
        return trimmed;
    }

    private readonly record struct EvaluatedPhysBoneSrcMeta(
        PhysBoneChainSpec? Spec,
        bool HasLegCollider,
        string RootBoneName,
        bool DefaultEnabled);

    /// <summary>
    /// Single-source-of-truth PhysBone / spring-bone chain inspector shared by the desktop UI and
    /// <see cref="BuildProportionSkeletonAndCollapse"/>. Skips zero-scale dead chains while keeping active high-immobile chains.
    /// </summary>
    public static IReadOnlyList<PhysBoneChainInfo> InspectPhysBoneChains(AvatarScene scene)
    {
        if (scene is null || scene.Bones.Count == 0)
            return [];

        bool flip180 = ShouldFlipForward180(scene);
        var srcWorldPos = new Vector3[scene.Bones.Count];
        for (int i = 0; i < scene.Bones.Count; i++)
        {
            srcWorldPos[i] = SourceMath.MetersYUpToSourceInches(scene.Bones[i].WorldMatrix.Translation, 1.0f, flip180);
        }

        var isZeroScaleBone = DetectZeroScaleBoneSubtrees(scene.Bones);
        var roleToBone = new Dictionary<HumanoidBone, int>();
        var coreBoneIndices = new Dictionary<int, string>();
        for (int i = 0; i < scene.Bones.Count; i++)
        {
            var role = scene.Bones[i].HumanoidRole;
            if (role != HumanoidBone.None)
            {
                roleToBone.TryAdd(role, i);
                if (HumanoidToValveBiped.TryGetValue(role, out var vName))
                    coreBoneIndices[i] = vName;
            }
        }

        var srcChildren = new Dictionary<int, List<int>>();
        foreach (var b in scene.Bones)
        {
            if (b.ParentIndex >= 0)
            {
                if (!srcChildren.TryGetValue(b.ParentIndex, out var list))
                {
                    list = [];
                    srcChildren[b.ParentIndex] = list;
                }
                list.Add(b.Index);
            }
        }

        bool hasHead = roleToBone.TryGetValue(HumanoidBone.Head, out int headIdx);
        bool hasNeck = roleToBone.TryGetValue(HumanoidBone.Neck, out int neckIdx);
        Vector3 headWorldPos = hasHead ? srcWorldPos[headIdx] : Vector3.Zero;
        Vector3 neckWorldPos = hasNeck ? srcWorldPos[neckIdx] : headWorldPos;
        float headScale = (hasHead && hasNeck)
            ? Math.Clamp(Vector3.Distance(headWorldPos, neckWorldPos) / 3.2f, 0.75f, 1.35f)
            : 1.0f;
        Vector3 headCraniumCenter = headWorldPos + new Vector3(0f, 0.25f * headScale, 2.4f * headScale);

        var (chains, _) = EvaluatePhysBoneChainsInternal(
            scene,
            srcWorldPos,
            heightScale: 1.0f,
            flip180,
            isZeroScaleBone,
            roleToBone,
            coreBoneIndices,
            srcChildren,
            hasHead,
            headWorldPos,
            hasNeck,
            neckWorldPos,
            headCraniumCenter,
            headScale);

        return chains;
    }

    private static (List<PhysBoneChainInfo> Chains, Dictionary<int, EvaluatedPhysBoneSrcMeta> MetaBySrc)
        EvaluatePhysBoneChainsInternal(
            AvatarScene scene,
            Vector3[] srcWorldPos,
            float heightScale,
            bool flip180,
            bool[] isZeroScaleBone,
            Dictionary<HumanoidBone, int> roleToBone,
            Dictionary<int, string> coreBoneSetMap,
            Dictionary<int, List<int>> srcChildren,
            bool hasHead,
            Vector3 headWorldPos,
            bool hasNeck,
            Vector3 neckWorldPos,
            Vector3 headCraniumCenter,
            float headScale)
    {
        var chains = new List<PhysBoneChainInfo>();
        var metaBySrc = new Dictionary<int, EvaluatedPhysBoneSrcMeta>();
        var coreBoneSet = new HashSet<int>(roleToBone.Values);
        var seenRootIndices = new HashSet<int>();

        // Collect candidates deduplicated by unique bone index (never bare bone name) so sibling
        // duplicate-named chains (e.g. Plum's two Ahoge chains) are all preserved and disambiguated.
        var rawEntries = new List<(
            int RootIdx,
            string RawRootName,
            List<int> Members,
            PhysBoneChainSpec? PbSpec,
            bool HasLegCollider)>();

        if (scene.PhysBones.Count > 0)
        {
            var legColliderIndices = new HashSet<int>();
            for (int ci = 0; ci < scene.PhysBoneColliders.Count; ci++)
            {
                var col = scene.PhysBoneColliders[ci];
                if (col.InsideBounds) continue;
                HumanoidBone role = col.HumanBone;
                if (role == HumanoidBone.None && col.BoneIndex >= 0 && col.BoneIndex < scene.Bones.Count)
                    role = scene.Bones[col.BoneIndex].HumanoidRole;

                if (role is HumanoidBone.LeftUpperLeg or HumanoidBone.RightUpperLeg or HumanoidBone.Hips)
                {
                    legColliderIndices.Add(col.Index);
                    legColliderIndices.Add(ci);
                }
            }

            foreach (var pb in scene.PhysBones)
            {
                string limType = pb.LimitType ?? "None";
                bool hasExplicitLimit = limType.Equals("Angle", StringComparison.OrdinalIgnoreCase) ||
                                        limType.Equals("Hinge", StringComparison.OrdinalIgnoreCase) ||
                                        limType.Equals("Polar", StringComparison.OrdinalIgnoreCase);
                if (hasExplicitLimit && MathF.Max(pb.MaxAngleX, pb.MaxAngleZ) < 1.0f) continue;
                if (pb.RootBoneIndex < 0 || pb.RootBoneIndex >= scene.Bones.Count) continue;
                if (isZeroScaleBone[pb.RootBoneIndex]) continue;

                var ignoreSet = new HashSet<int>(pb.IgnoreBoneIndices);
                if (ignoreSet.Contains(pb.RootBoneIndex)) continue;

                bool hasLegCollider = pb.ColliderIndices.Any(legColliderIndices.Contains);
                var members = new List<int>();
                var stack = new Stack<int>();
                stack.Push(pb.RootBoneIndex);
                while (stack.Count > 0)
                {
                    int bIdx = stack.Pop();
                    if (ignoreSet.Contains(bIdx) || isZeroScaleBone[bIdx]) continue;
                    if (!coreBoneSetMap.ContainsKey(bIdx))
                        members.Add(bIdx);

                    if (srcChildren.TryGetValue(bIdx, out var kids))
                    {
                        foreach (int k in kids)
                        {
                            if (!ignoreSet.Contains(k) && !isZeroScaleBone[k])
                                stack.Push(k);
                        }
                    }
                }

                if (members.Count == 0) continue;
                if (!seenRootIndices.Add(pb.RootBoneIndex)) continue;

                rawEntries.Add((
                    pb.RootBoneIndex,
                    scene.Bones[pb.RootBoneIndex].Name,
                    members,
                    pb,
                    hasLegCollider));
            }
        }
        else
        {
            // Legacy v1 fallback: group contiguous IsSpringBone subtrees by their top-most spring root bone
            for (int i = 0; i < scene.Bones.Count; i++)
            {
                var b = scene.Bones[i];
                if (!b.IsSpringBone || isZeroScaleBone[i] || coreBoneSetMap.ContainsKey(i))
                    continue;

                int p = b.ParentIndex;
                bool parentIsSpringAux = p >= 0 && p < scene.Bones.Count &&
                                         scene.Bones[p].IsSpringBone &&
                                         !isZeroScaleBone[p] &&
                                         !coreBoneSetMap.ContainsKey(p);
                if (parentIsSpringAux)
                    continue;

                var members = new List<int>();
                var stack = new Stack<int>();
                stack.Push(i);
                while (stack.Count > 0)
                {
                    int cur = stack.Pop();
                    if (isZeroScaleBone[cur] || coreBoneSetMap.ContainsKey(cur) || !scene.Bones[cur].IsSpringBone)
                        continue;
                    members.Add(cur);
                    if (srcChildren.TryGetValue(cur, out var kids))
                    {
                        foreach (int k in kids)
                            stack.Push(k);
                    }
                }

                if (members.Count == 0) continue;
                if (!seenRootIndices.Add(i)) continue;

                rawEntries.Add((i, b.Name, members, null, false));
            }
        }

        // Count bare root names to disambiguate duplicate-named chains via short parent name (and #N if still colliding)
        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in rawEntries)
        {
            nameCounts[e.RawRootName] = nameCounts.TryGetValue(e.RawRootName, out int c) ? c + 1 : 1;
        }

        var usedChainKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in rawEntries)
        {
            string baseKey = e.RawRootName;
            string displayName = CleanPhysBoneDisplayName(e.RawRootName);

            if (nameCounts.GetValueOrDefault(e.RawRootName) > 1)
            {
                int parentIdx = scene.Bones[e.RootIdx].ParentIndex;
                string? parentName = (parentIdx >= 0 && parentIdx < scene.Bones.Count)
                    ? CleanPhysBoneDisplayName(scene.Bones[parentIdx].Name)
                    : null;
                if (!string.IsNullOrWhiteSpace(parentName))
                {
                    baseKey = $"{parentName}/{e.RawRootName}";
                    displayName = $"{displayName} ({parentName})";
                }
            }

            string uniqueKey = baseKey;
            string uniqueDisplay = displayName;
            int dupNum = 2;
            while (!usedChainKeys.Add(uniqueKey))
            {
                uniqueKey = $"{baseKey}#{dupNum}";
                uniqueDisplay = $"{displayName} #{dupNum}";
                dupNum++;
            }

            // All active PhysBone chains in Unity are enabled by default (zero body-part guessing).
            const bool defaultEnabled = true;
            chains.Add(new PhysBoneChainInfo(
                uniqueKey,
                uniqueDisplay,
                e.Members.Count,
                defaultEnabled));

            var meta = new EvaluatedPhysBoneSrcMeta(e.PbSpec, e.HasLegCollider, uniqueKey, defaultEnabled);
            foreach (int bIdx in e.Members)
            {
                if (!metaBySrc.TryGetValue(bIdx, out var existing) ||
                    (e.HasLegCollider && !existing.HasLegCollider))
                {
                    metaBySrc[bIdx] = meta;
                }
            }
        }

        return (chains, metaBySrc);
    }

    internal readonly record struct ProjectedPhysBoneLimits(
        float MinPitchDeg,
        float MaxPitchDeg,
        float MinYawDeg,
        float MaxYawDeg,
        bool HasExplicitOrColliderConstraint,
        bool HasColliderClip);

    /// <summary>
    /// Universal 3D quaternion projection of VRCPhysBone <c>LimitType</c> (<c>Hinge</c>/<c>Polar</c>/<c>Angle</c>),
    /// <c>MaxAngleX</c>/<c>MaxAngleZ</c>, and <c>LimitRotation</c> (Unity LH Euler degrees) into the bone's Source
    /// <c>$jigglebone</c> local orthonormal frame (<c>+X = goalLeft/yaw</c>, <c>+Y = goalUp/pitch</c>, <c>+Z = goalForward</c>),
    /// followed by analytical tangent clipping against all attached non-InsideBounds <c>VRCPhysBoneCollider</c> spheres/capsules.
    /// </summary>
    internal static ProjectedPhysBoneLimits ProjectPhysBoneLimitsToSourceFrame(
        PhysBoneChainSpec pbSpec,
        Matrix4x4 srcBoneWorldRotRh,
        Matrix4x4 jiggleWorldRotSrc,
        bool flip180,
        float segFactor,
        float fallbackConeDeg,
        float maxAngleCapDeg,
        Vector3 boneOriginSrc,
        float jiggleLenInches,
        float heightScale,
        IReadOnlyDictionary<int, (Vector3 PointA, Vector3 PointB, float Radius)> solidCollidersByIndex)
    {
        Vector3 goalLeft = new(jiggleWorldRotSrc.M11, jiggleWorldRotSrc.M12, jiggleWorldRotSrc.M13);
        Vector3 goalUp = new(jiggleWorldRotSrc.M21, jiggleWorldRotSrc.M22, jiggleWorldRotSrc.M23);
        Vector3 goalForward = new(jiggleWorldRotSrc.M31, jiggleWorldRotSrc.M32, jiggleWorldRotSrc.M33);
        goalLeft = goalLeft.LengthSquared() > 1e-8f ? Vector3.Normalize(goalLeft) : Vector3.UnitX;
        goalUp = goalUp.LengthSquared() > 1e-8f ? Vector3.Normalize(goalUp) : Vector3.UnitY;
        goalForward = goalForward.LengthSquared() > 1e-8f ? Vector3.Normalize(goalForward) : -Vector3.UnitZ;

        string limitType = pbSpec.LimitType ?? "None";
        bool isHinge = limitType.Equals("Hinge", StringComparison.OrdinalIgnoreCase);
        bool isPolar = limitType.Equals("Polar", StringComparison.OrdinalIgnoreCase);
        bool isAngle = limitType.Equals("Angle", StringComparison.OrdinalIgnoreCase);
        bool hasExplicitLimit = isHinge || isPolar || isAngle;

        float minPitch = -fallbackConeDeg;
        float maxPitch = fallbackConeDeg;
        float minYaw = -fallbackConeDeg;
        float maxYaw = fallbackConeDeg;

        if (hasExplicitLimit)
        {
            // Unity Left-Handed Quaternion.Euler(ex, ey, ez) = Ry(ey) * Rx(ex) * Rz(ez)
            float ex = pbSpec.LimitRotation.X * SourceMath.DegToRad;
            float ey = pbSpec.LimitRotation.Y * SourceMath.DegToRad;
            float ez = pbSpec.LimitRotation.Z * SourceMath.DegToRad;
            Quaternion qx = Quaternion.CreateFromAxisAngle(Vector3.UnitX, ex);
            Quaternion qy = Quaternion.CreateFromAxisAngle(Vector3.UnitY, ey);
            Quaternion qz = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, ez);
            Quaternion qLimitLh = Quaternion.Normalize(qy * qx * qz);
            Quaternion qLimitRh = SourceMath.UnityRotationToRh(qLimitLh);

            // Align the bone's rest +Y axis with the actual segment direction (goalForward in RH Y-Up)
            // via minimal-arc rotation so LimitRotation always operates around the true child bone direction.
            Vector3 goalFwdRh = new(
                flip180 ? -goalForward.X : goalForward.X,
                goalForward.Z,
                flip180 ? goalForward.Y : -goalForward.Y);
            goalFwdRh = goalFwdRh.LengthSquared() > 1e-8f ? Vector3.Normalize(goalFwdRh) : -Vector3.UnitY;

            Vector3 boneUpRh = new(srcBoneWorldRotRh.M21, srcBoneWorldRotRh.M22, srcBoneWorldRotRh.M23);
            boneUpRh = boneUpRh.LengthSquared() > 1e-8f ? Vector3.Normalize(boneUpRh) : Vector3.UnitY;
            Quaternion qAlignToRest = SourceMath.CreateFromToRotation(boneUpRh, goalFwdRh);
            Matrix4x4 restBasisRh = srcBoneWorldRotRh * Matrix4x4.CreateFromQuaternion(qAlignToRest);

            Vector3 ToSourceDir(Vector3 localDirRh)
            {
                Vector3 rotatedLocal = Vector3.Transform(localDirRh, qLimitRh);
                Vector3 worldRh = Vector3.TransformNormal(rotatedLocal, restBasisRh);
                return SourceMath.DirectionYUpToSource(worldRh, flip180);
            }

            Vector3 limCenterSrc = ToSourceDir(Vector3.UnitY);
            Vector3 limSwingZSrc = ToSourceDir(Vector3.UnitZ);
            Vector3 limSwingXSrc = ToSourceDir(Vector3.UnitX);

            bool isZeroLimit = isPolar
                ? (pbSpec.MaxAngleX <= 0.5f && pbSpec.MaxAngleZ <= 0.5f)
                : pbSpec.MaxAngleX <= 0.5f;

            if (isZeroLimit)
            {
                float micro = MathF.Min(1.5f, maxAngleCapDeg);
                minPitch = -micro;
                maxPitch = micro;
                minYaw = -micro;
                maxYaw = micro;
            }
            else
            {
                float limAngleX = isPolar
                    ? (pbSpec.MaxAngleX > 0.5f ? Math.Clamp(pbSpec.MaxAngleX * segFactor, 0f, maxAngleCapDeg) : 0f)
                    : Math.Clamp(pbSpec.MaxAngleX * segFactor, 0.5f, maxAngleCapDeg);
                float limAngleZ = isPolar
                    ? (pbSpec.MaxAngleZ > 0.5f ? Math.Clamp(pbSpec.MaxAngleZ * segFactor, 0f, maxAngleCapDeg) : 0f)
                    : limAngleX;

                // Always include rest pose 0 deg (goalForward) so Source $jigglebone constraints NEVER exclude
                // the rest pose (which would violently snap the bone on frame 1).
                float pMin = 0f, pMax = 0f;
                float yMin = 0f, yMax = 0f;

                void AccumulateDir(Vector3 vSrc)
                {
                    if (vSrc.LengthSquared() <= 1e-8f) return;
                    vSrc = Vector3.Normalize(vSrc);
                    float dl = Vector3.Dot(vSrc, goalLeft);
                    float du = Vector3.Dot(vSrc, goalUp);
                    float df = Vector3.Dot(vSrc, goalForward);
                    if (df < 0.05f) df = 0.05f;
                    float yawDeg = MathF.Atan2(dl, MathF.Sqrt(df * df + du * du)) * SourceMath.RadToDeg;
                    float pitchDeg = MathF.Atan2(du, MathF.Sqrt(df * df + dl * dl)) * SourceMath.RadToDeg;
                    if (pitchDeg < pMin) pMin = pitchDeg;
                    if (pitchDeg > pMax) pMax = pitchDeg;
                    if (yawDeg < yMin) yMin = yawDeg;
                    if (yawDeg > yMax) yMax = yawDeg;
                }

                AccumulateDir(limCenterSrc);
                if (isHinge)
                {
                    // VRCPhysBone Hinge swings in the YZ plane (around local X) by +/-MaxAngleX along local Z
                    float rad = limAngleX * SourceMath.DegToRad;
                    for (int s = -4; s <= 4; s++)
                    {
                        float a = rad * (s / 4.0f);
                        AccumulateDir(limCenterSrc * MathF.Cos(a) + limSwingZSrc * MathF.Sin(a));
                    }
                }
                else if (isPolar)
                {
                    float radP = limAngleX * SourceMath.DegToRad;
                    float radY = limAngleZ * SourceMath.DegToRad;
                    const int samples = 16;
                    for (int s = 0; s < samples; s++)
                    {
                        float phi = (2f * MathF.PI * s) / samples;
                        float cp = MathF.Cos(phi);
                        float sp = MathF.Sin(phi);
                        float ang = MathF.Sqrt((cp * radP) * (cp * radP) + (sp * radY) * (sp * radY));
                        Vector3 tangent = limSwingZSrc * (cp * radP) + limSwingXSrc * (sp * radY);
                        if (tangent.LengthSquared() > 1e-8f)
                        {
                            tangent = Vector3.Normalize(tangent);
                            AccumulateDir(limCenterSrc * MathF.Cos(ang) + tangent * MathF.Sin(ang));
                        }
                    }
                }
                else // Angle cone
                {
                    float rad = limAngleX * SourceMath.DegToRad;
                    const int samples = 16;
                    for (int s = 0; s < samples; s++)
                    {
                        float phi = (2f * MathF.PI * s) / samples;
                        Vector3 tangent = limSwingZSrc * MathF.Cos(phi) + limSwingXSrc * MathF.Sin(phi);
                        AccumulateDir(limCenterSrc * MathF.Cos(rad) + tangent * MathF.Sin(rad));
                    }
                }

                // Clamp while strictly preserving the rest-pose invariant: min <= 0 <= max.
                minPitch = Math.Clamp(MathF.Min(pMin, 0f), -maxAngleCapDeg, 0f);
                maxPitch = Math.Clamp(MathF.Max(pMax, 0f), 0f, maxAngleCapDeg);
                minYaw = Math.Clamp(MathF.Min(yMin, 0f), -maxAngleCapDeg, 0f);
                maxYaw = Math.Clamp(MathF.Max(yMax, 0f), 0f, maxAngleCapDeg);

                // Keep a tiny +/-1.5 deg conditioning floor on locked hinge axes while keeping 0 deg strictly inside.
                float floorHalf = MathF.Min(1.5f, maxAngleCapDeg);
                if (maxPitch - minPitch < floorHalf * 2f)
                {
                    minPitch = MathF.Min(minPitch, -floorHalf);
                    maxPitch = MathF.Max(maxPitch, floorHalf);
                }
                if (maxYaw - minYaw < floorHalf * 2f)
                {
                    minYaw = MathF.Min(minYaw, -floorHalf);
                    maxYaw = MathF.Max(maxYaw, floorHalf);
                }
            }
        }

        // Analytical VRCPhysBoneCollider tangent clipping (Sphere & Capsule):
        // Tightens whichever of (+pitch, -pitch, +yaw, -yaw) swings toward an attached solid collider.
        bool hasColliderClip = false;
        if (pbSpec.ColliderIndices.Count > 0 && solidCollidersByIndex.Count > 0 && jiggleLenInches > 0.2f)
        {
            float boneRadiusSrc = MathF.Max(0f, pbSpec.Radius * SourceMath.MetersToInches * heightScale);
            ReadOnlySpan<float> sampleLengths = [jiggleLenInches * 0.5f, jiggleLenInches];

            foreach (int colIdx in pbSpec.ColliderIndices)
            {
                if (!solidCollidersByIndex.TryGetValue(colIdx, out var col)) continue;
                float rEff = col.Radius + boneRadiusSrc;

                for (int si = 0; si < sampleLengths.Length; si++)
                {
                    float sLen = sampleLengths[si];
                    Vector3 samplePt = boneOriginSrc + goalForward * sLen;
                    Vector3 ab = col.PointB - col.PointA;
                    float abLenSq = ab.LengthSquared();
                    Vector3 cPt = abLenSq > 1e-6f
                        ? col.PointA + ab * Math.Clamp(Vector3.Dot(samplePt - col.PointA, ab) / abLenSq, 0f, 1f)
                        : col.PointA;

                    Vector3 dVec = cPt - boneOriginSrc;
                    float dLen = dVec.Length();
                    if (dLen <= 1e-4f || dLen > sLen + rEff + 2.0f)
                        continue;

                    float a = Vector3.Dot(dVec, goalForward);
                    float rhs = (sLen * sLen + dLen * dLen - rEff * rEff) / (2f * sLen);
                    float curDistToCol = Vector3.Distance(samplePt, cPt);

                    void ClipDirection(Vector3 axis, ref float limitBound, bool isPositiveBound)
                    {
                        float b = Vector3.Dot(dVec, axis);
                        if (b <= 1e-4f) return; // Collider is not on this side
                        float mag = MathF.Sqrt(a * a + b * b);
                        if (mag <= 1e-5f) return;

                        float ratio = rhs / mag;
                        if (ratio >= 1.0f) return; // Bone arc stays strictly outside sphere

                        float maxAllowedDeg;
                        if (curDistToCol <= rEff || ratio <= -1.0f)
                        {
                            maxAllowedDeg = 0.0f;
                        }
                        else
                        {
                            float phi = MathF.Atan2(b, a);
                            float alpha = MathF.Acos(Math.Clamp(ratio, -1f, 1f));
                            maxAllowedDeg = MathF.Max(0.0f, (phi - alpha) * SourceMath.RadToDeg);
                        }

                        if (isPositiveBound)
                        {
                            if (maxAllowedDeg < limitBound)
                            {
                                limitBound = maxAllowedDeg;
                                hasColliderClip = true;
                            }
                        }
                        else
                        {
                            float minAllowed = -maxAllowedDeg;
                            if (minAllowed > limitBound)
                            {
                                limitBound = minAllowed;
                                hasColliderClip = true;
                            }
                        }
                    }

                    ClipDirection(goalUp, ref maxPitch, isPositiveBound: true);
                    ClipDirection(-goalUp, ref minPitch, isPositiveBound: false);
                    ClipDirection(goalLeft, ref maxYaw, isPositiveBound: true);
                    ClipDirection(-goalLeft, ref minYaw, isPositiveBound: false);
                }
            }

            minPitch = MathF.Min(minPitch, 0f);
            maxPitch = MathF.Max(maxPitch, 0f);
            minYaw = MathF.Min(minYaw, 0f);
            maxYaw = MathF.Max(maxYaw, 0f);
        }

        // Final rest-pose invariant guard: 0 deg must always lie within [minPitch, maxPitch] and [minYaw, maxYaw].
        minPitch = MathF.Min(minPitch, 0f);
        maxPitch = MathF.Max(maxPitch, 0f);
        minYaw = MathF.Min(minYaw, 0f);
        maxYaw = MathF.Max(maxYaw, 0f);

        return new ProjectedPhysBoneLimits(
            minPitch,
            maxPitch,
            minYaw,
            maxYaw,
            HasExplicitOrColliderConstraint: hasExplicitLimit || hasColliderClip,
            HasColliderClip: hasColliderClip);
    }

    internal static HashSet<AvatarMeshPart> IdentifyHumanoidBodySkinCandidateParts(
        AvatarScene scene,
        IReadOnlyList<(AvatarMeshPart Part, PartExportMode Mode)> parts,
        int minCandidateVertices = 3000)
    {
        var result = new HashSet<AvatarMeshPart>();
        if (scene.Bones.Count == 0 || parts.Count == 0)
            return result;

        var nearestHumanoidRole = BuildNearestHumanoidRoleMap(scene.Bones);
        for (int i = 0; i < parts.Count; i++)
        {
            if (parts[i].Mode != PartExportMode.AlwaysVisible || parts[i].Part.Vertices.Count < 3)
                continue;
            if (IsHumanoidBodySkinCandidatePart(parts[i].Part, nearestHumanoidRole, minCandidateVertices))
                result.Add(parts[i].Part);
        }
        return result;
    }

    internal static Dictionary<AvatarMeshPart, AvatarMeshPart> CullOccludedBodySkinParts(
        AvatarScene scene,
        IReadOnlyList<(AvatarMeshPart Part, PartExportMode Mode)> parts,
        int minCandidateVertices = 3000)
    {
        var result = new Dictionary<AvatarMeshPart, AvatarMeshPart>();
        if (scene.Bones.Count == 0 || parts.Count < 2)
            return result;

        var nearestHumanoidRole = BuildNearestHumanoidRoleMap(scene.Bones);
        var alwaysVisibleParts = new List<AvatarMeshPart>(parts.Count);
        for (int i = 0; i < parts.Count; i++)
        {
            if (parts[i].Mode == PartExportMode.AlwaysVisible && parts[i].Part.Vertices.Count >= 3)
                alwaysVisibleParts.Add(parts[i].Part);
        }

        if (alwaysVisibleParts.Count < 2)
            return result;

        for (int i = 0; i < alwaysVisibleParts.Count; i++)
        {
            var candidate = alwaysVisibleParts[i];
            if (!IsHumanoidBodySkinCandidatePart(candidate, nearestHumanoidRole, minCandidateVertices))
                continue;

            var occluderParts = new List<AvatarMeshPart>(alwaysVisibleParts.Count - 1);
            for (int j = 0; j < alwaysVisibleParts.Count; j++)
            {
                if (j == i) continue;
                var other = alwaysVisibleParts[j];
                if (IsOpaqueClothingOccluderPart(scene, other, nearestHumanoidRole))
                    occluderParts.Add(other);
            }

            if (occluderParts.Count == 0)
                continue;

            var culled = CullOccludedBodySkinTriangles(scene, candidate, occluderParts, nearestHumanoidRole);
            if (!ReferenceEquals(culled, candidate))
                result[candidate] = culled;
        }

        return result;
    }

    internal static AvatarMeshPart CullOccludedBodySkinTriangles(
        AvatarScene scene,
        AvatarMeshPart bodyPart,
        IReadOnlyList<AvatarMeshPart> occluderParts,
        HumanoidBone[]? precomputedNearestRole = null)
    {
        int vertCount = bodyPart.Vertices.Count;
        int triCount = vertCount / 3;
        if (triCount == 0 || occluderParts.Count == 0 || scene.Bones.Count == 0)
            return bodyPart;

        var nearestRole = precomputedNearestRole ?? BuildNearestHumanoidRoleMap(scene.Bones);

        // 1. Collect opaque clothing occluder triangles and index into a uniform 3D spatial grid (cellSize = 0.04m)
        const float cellSize = 0.04f;
        const float invCellSize = 1f / cellSize;
        const float rayOriginOffset = 0.0004f;
        const float minRayDist = 0.0002f;
        const float maxRayDist = 0.08f;
        const float cosCone = 0.92718385f; // cos(22 deg)
        const float sinCone = 0.37460659f; // sin(22 deg)
        const int pinholeMaxTris = 20;
        const int safetyRings = 3;

        var occluderTris = new List<OccluderTri>(4096);
        var grid = new Dictionary<(int, int, int), List<int>>(4096);
        var matByIndex = new Dictionary<int, AvatarMaterial>(scene.Materials.Count);
        for (int m = 0; m < scene.Materials.Count; m++)
            matByIndex[scene.Materials[m].Index] = scene.Materials[m];

        for (int opIdx = 0; opIdx < occluderParts.Count; opIdx++)
        {
            var oPart = occluderParts[opIdx];
            var oVerts = oPart.Vertices;
            foreach (var sm in oPart.SubMeshes)
            {
                if (!matByIndex.TryGetValue(sm.MaterialIndex, out var mat) || !IsStrictlyOpaqueMaterial(mat))
                    continue;

                int start = Math.Max(0, sm.StartVertex);
                int end = Math.Min(oVerts.Count, sm.StartVertex + sm.VertexCount);
                for (int vi = start; vi + 2 < end; vi += 3)
                {
                    var v0 = oVerts[vi];
                    var v1 = oVerts[vi + 1];
                    var v2 = oVerts[vi + 2];

                    // Never let head/hair-weighted triangles act as body clothing occluders
                    if (IsHeadDominatedTriangle(v0.Weights, v1.Weights, v2.Weights, nearestRole))
                        continue;

                    Vector3 e1 = v1.Position - v0.Position;
                    Vector3 e2 = v2.Position - v0.Position;
                    if (Vector3.Cross(e1, e2).LengthSquared() <= 1e-12f)
                        continue;

                    int otId = occluderTris.Count;
                    occluderTris.Add(new OccluderTri(v0.Position, v1.Position, v2.Position, e1, e2));

                    Vector3 mn = Vector3.Min(v0.Position, Vector3.Min(v1.Position, v2.Position));
                    Vector3 mx = Vector3.Max(v0.Position, Vector3.Max(v1.Position, v2.Position));
                    int x0 = (int)MathF.Floor(mn.X * invCellSize);
                    int x1 = (int)MathF.Floor(mx.X * invCellSize);
                    int y0 = (int)MathF.Floor(mn.Y * invCellSize);
                    int y1 = (int)MathF.Floor(mx.Y * invCellSize);
                    int z0 = (int)MathF.Floor(mn.Z * invCellSize);
                    int z1 = (int)MathF.Floor(mx.Z * invCellSize);

                    for (int gx = x0; gx <= x1; gx++)
                    {
                        for (int gy = y0; gy <= y1; gy++)
                        {
                            for (int gz = z0; gz <= z1; gz++)
                            {
                                var key = (gx, gy, gz);
                                if (!grid.TryGetValue(key, out var list))
                                {
                                    list = [];
                                    grid[key] = list;
                                }
                                list.Add(otId);
                            }
                        }
                    }
                }
            }
        }

        if (occluderTris.Count == 0)
            return bodyPart;

        // 2. Identify eligible skin submesh triangles on the candidate body mesh using pure skinning-weight
        //    anatomy (zero material-name string heuristics): exclude submeshes dominated by Head/Face/Eye or spring bones.
        var triEligible = new bool[triCount];
        var bodyVerts = bodyPart.Vertices;
        foreach (var sm in bodyPart.SubMeshes)
        {
            if (!matByIndex.TryGetValue(sm.MaterialIndex, out var mat) ||
                !IsStrictlyOpaqueMaterial(mat) ||
                IsNonBodySkinSubMeshByWeights(bodyVerts, sm, nearestRole, scene.Bones))
                continue;

            int start = Math.Max(0, sm.StartVertex);
            int end = Math.Min(bodyVerts.Count, sm.StartVertex + sm.VertexCount);
            for (int vi = start; vi + 2 < end; vi += 3)
            {
                int t = vi / 3;
                if ((uint)t < (uint)triCount)
                    triEligible[t] = true;
            }
        }

        // 3. Evaluate 5-ray cone occlusion on each eligible, non-protected body skin triangle
        var rawCovered = new bool[triCount];
        var protectedTri = new bool[triCount];
        int rawCoveredCount = 0;

        var testedMark = new int[occluderTris.Count];
        int rayStamp = 0;

        bool RayHitsOccluder(Vector3 origin, Vector3 dir)
        {
            rayStamp++;
            Vector3 endPt = origin + dir * maxRayDist;
            Vector3 mn = Vector3.Min(origin, endPt);
            Vector3 mx = Vector3.Max(origin, endPt);
            int x0 = (int)MathF.Floor(mn.X * invCellSize);
            int x1 = (int)MathF.Floor(mx.X * invCellSize);
            int y0 = (int)MathF.Floor(mn.Y * invCellSize);
            int y1 = (int)MathF.Floor(mx.Y * invCellSize);
            int z0 = (int)MathF.Floor(mn.Z * invCellSize);
            int z1 = (int)MathF.Floor(mx.Z * invCellSize);

            for (int gx = x0; gx <= x1; gx++)
            {
                for (int gy = y0; gy <= y1; gy++)
                {
                    for (int gz = z0; gz <= z1; gz++)
                    {
                        if (!grid.TryGetValue((gx, gy, gz), out var bucket))
                            continue;

                        for (int b = 0; b < bucket.Count; b++)
                        {
                            int otId = bucket[b];
                            if (testedMark[otId] == rayStamp)
                                continue;
                            testedMark[otId] = rayStamp;

                            var ot = occluderTris[otId];
                            if (RayIntersectsTriangleTwoSided(origin, dir, ot, minRayDist, maxRayDist))
                                return true;
                        }
                    }
                }
            }

            return false;
        }

        for (int t = 0; t < triCount; t++)
        {
            int vi = t * 3;
            var v0 = bodyVerts[vi];
            var v1 = bodyVerts[vi + 1];
            var v2 = bodyVerts[vi + 2];

            Vector3 c = (v0.Position + v1.Position + v2.Position) * (1f / 3f);

            if (!triEligible[t])
                continue;

            // Absolute protection zone: head/jaw/eyes/hands/fingers/feet/toes > 0.05 or neck > 0.35
            if (IsProtectedBodySkinVertex(v0.Weights, nearestRole) ||
                IsProtectedBodySkinVertex(v1.Weights, nearestRole) ||
                IsProtectedBodySkinVertex(v2.Weights, nearestRole))
            {
                protectedTri[t] = true;
                continue;
            }

            Vector3 geoN = Vector3.Cross(v1.Position - v0.Position, v2.Position - v0.Position);
            float geoLenSq = geoN.LengthSquared();
            Vector3 avgVertN = v0.Normal + v1.Normal + v2.Normal;
            Vector3 n;
            if (geoLenSq > 1e-12f)
            {
                n = geoN / MathF.Sqrt(geoLenSq);
                if (avgVertN.LengthSquared() > 1e-8f && Vector3.Dot(n, avgVertN) < 0f)
                    n = -n;
            }
            else if (avgVertN.LengthSquared() > 1e-8f)
            {
                n = Vector3.Normalize(avgVertN);
            }
            else
            {
                continue;
            }

            Vector3 origin = c + n * rayOriginOffset;
            if (!RayHitsOccluder(origin, n))
                continue;

            Vector3 upRef = MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            Vector3 u = Vector3.Normalize(Vector3.Cross(upRef, n));
            Vector3 v = Vector3.Cross(n, u);

            int sideHits = 0;
            if (RayHitsOccluder(origin, Vector3.Normalize(cosCone * n + sinCone * u))) sideHits++;
            if (RayHitsOccluder(origin, Vector3.Normalize(cosCone * n - sinCone * u))) sideHits++;
            if (RayHitsOccluder(origin, Vector3.Normalize(cosCone * n + sinCone * v))) sideHits++;
            if (sideHits < 1) continue; // Cannot reach >= 2 even if 4th hits
            if (RayHitsOccluder(origin, Vector3.Normalize(cosCone * n - sinCone * v))) sideHits++;

            if (sideHits >= 2)
            {
                rawCovered[t] = true;
                rawCoveredCount++;
            }
        }

        if (rawCoveredCount == 0)
            return bodyPart;

        // 4. Build welded vertex adjacency graph for pinhole denoising & pure 3-ring topological safety erosion
        var vertToTris = new Dictionary<(int, int, int), List<int>>(triCount);
        var triWeldedVerts = new (int, int, int)[triCount * 3];
        for (int t = 0; t < triCount; t++)
        {
            int vi = t * 3;
            for (int c = 0; c < 3; c++)
            {
                Vector3 p = bodyVerts[vi + c].Position;
                var key = (
                    (int)MathF.Round(p.X * 2000f),
                    (int)MathF.Round(p.Y * 2000f),
                    (int)MathF.Round(p.Z * 2000f));
                triWeldedVerts[vi + c] = key;
                if (!vertToTris.TryGetValue(key, out var list))
                {
                    list = new List<int>(6);
                    vertToTris[key] = list;
                }
                list.Add(t);
            }
        }

        // 4a. Interior pinhole denoising: small isolated !rawCovered pockets (< 20 connected triangles,
        //     touching covered clothing area and containing no protected/ineligible triangles) caused by
        //     grazing rays in concave armpit/shoulder creases are folded back into rawCovered so safety
        //     erosion never expands a 1-2 triangle crease miss into a visible skin patch.
        var compVisited = new bool[triCount];
        var compQueue = new Queue<int>(64);
        var compMembers = new List<int>(64);
        for (int t = 0; t < triCount; t++)
        {
            if (rawCovered[t] || compVisited[t])
                continue;

            compMembers.Clear();
            compQueue.Clear();
            compVisited[t] = true;
            compQueue.Enqueue(t);
            bool hasProtectedOrIneligible = false;
            bool touchesCovered = false;

            while (compQueue.Count > 0)
            {
                int cur = compQueue.Dequeue();
                compMembers.Add(cur);
                if (!triEligible[cur] || protectedTri[cur])
                    hasProtectedOrIneligible = true;

                int baseIdx = cur * 3;
                for (int c = 0; c < 3; c++)
                {
                    if (!vertToTris.TryGetValue(triWeldedVerts[baseIdx + c], out var neighbors))
                        continue;

                    for (int nIdx = 0; nIdx < neighbors.Count; nIdx++)
                    {
                        int nb = neighbors[nIdx];
                        if (rawCovered[nb])
                        {
                            touchesCovered = true;
                            continue;
                        }
                        if (!compVisited[nb])
                        {
                            compVisited[nb] = true;
                            compQueue.Enqueue(nb);
                        }
                    }
                }
            }

            if (touchesCovered && !hasProtectedOrIneligible && compMembers.Count < pinholeMaxTris)
            {
                for (int k = 0; k < compMembers.Count; k++)
                    rawCovered[compMembers[k]] = true;
            }
        }

        // 4b. Pure 3-ring surface topological safety erosion from true exposed regions (no cross-space Euclidean jumps)
        var keepTri = new bool[triCount];
        var bfsQueue = new Queue<(int TriIdx, int Hop)>(triCount);
        for (int t = 0; t < triCount; t++)
        {
            if (!rawCovered[t])
            {
                keepTri[t] = true;
                bfsQueue.Enqueue((t, 0));
            }
        }

        while (bfsQueue.Count > 0)
        {
            var (curTri, hop) = bfsQueue.Dequeue();
            int nextHop = hop + 1;
            if (nextHop > safetyRings)
                continue;

            int baseIdx = curTri * 3;
            for (int c = 0; c < 3; c++)
            {
                if (!vertToTris.TryGetValue(triWeldedVerts[baseIdx + c], out var neighbors))
                    continue;

                for (int nIdx = 0; nIdx < neighbors.Count; nIdx++)
                {
                    int nb = neighbors[nIdx];
                    if (keepTri[nb])
                        continue;

                    keepTri[nb] = true;
                    bfsQueue.Enqueue((nb, nextHop));
                }
            }
        }

        int keptTriCount = 0;
        for (int t = 0; t < triCount; t++)
        {
            if (keepTri[t]) keptTriCount++;
        }

        if (keptTriCount == triCount || keptTriCount == 0)
            return bodyPart;

        // 5. Build non-destructive filtered AvatarMeshPart with compacted SubMeshes and remapped BlendShapes
        var filtered = new AvatarMeshPart
        {
            Name = bodyPart.Name,
            SourceNodeIndex = bodyPart.SourceNodeIndex,
            DefaultActive = bodyPart.DefaultActive,
            BlendShapesPreBakedIntoVertices = bodyPart.BlendShapesPreBakedIntoVertices
        };
        filtered.Vertices.Capacity = keptTriCount * 3;

        int[] oldToNewVertex = new int[vertCount];
        Array.Fill(oldToNewVertex, -1);

        foreach (var sm in bodyPart.SubMeshes)
        {
            int newStart = filtered.Vertices.Count;
            int start = Math.Max(0, sm.StartVertex);
            int end = Math.Min(vertCount, sm.StartVertex + sm.VertexCount);
            for (int vi = start; vi + 2 < end; vi += 3)
            {
                int t = vi / 3;
                if ((uint)t >= (uint)triCount || !keepTri[t])
                    continue;

                int dstBase = filtered.Vertices.Count;
                oldToNewVertex[vi] = dstBase;
                oldToNewVertex[vi + 1] = dstBase + 1;
                oldToNewVertex[vi + 2] = dstBase + 2;
                filtered.Vertices.Add(bodyVerts[vi]);
                filtered.Vertices.Add(bodyVerts[vi + 1]);
                filtered.Vertices.Add(bodyVerts[vi + 2]);
            }

            int newCount = filtered.Vertices.Count - newStart;
            if (newCount > 0)
            {
                filtered.SubMeshes.Add(new AvatarSubMesh
                {
                    MaterialIndex = sm.MaterialIndex,
                    StartVertex = newStart,
                    VertexCount = newCount
                });
            }
        }

        foreach (var bs in bodyPart.BlendShapes)
        {
            if (bs.VertexIndices.Length == 0) continue;
            var newIndices = new List<int>(bs.VertexIndices.Length);
            var newPos = new List<Vector3>(bs.VertexIndices.Length);
            var newNrm = new List<Vector3>(bs.VertexIndices.Length);
            for (int k = 0; k < bs.VertexIndices.Length; k++)
            {
                int oldVi = bs.VertexIndices[k];
                if ((uint)oldVi >= (uint)oldToNewVertex.Length) continue;
                int newVi = oldToNewVertex[oldVi];
                if (newVi < 0) continue;

                newIndices.Add(newVi);
                newPos.Add(k < bs.PositionDeltas.Length ? bs.PositionDeltas[k] : Vector3.Zero);
                newNrm.Add(k < bs.NormalDeltas.Length ? bs.NormalDeltas[k] : Vector3.Zero);
            }

            if (newIndices.Count > 0)
            {
                filtered.BlendShapes.Add(new AvatarBlendShapeChannel
                {
                    Name = bs.Name,
                    VertexIndices = newIndices.ToArray(),
                    PositionDeltas = newPos.ToArray(),
                    NormalDeltas = newNrm.ToArray(),
                    AppliedWeight = bs.AppliedWeight
                });
            }
        }

        return filtered;
    }

    private static HumanoidBone[] BuildNearestHumanoidRoleMap(List<AvatarBone> bones)
    {
        var map = new HumanoidBone[bones.Count];
        for (int i = 0; i < bones.Count; i++)
        {
            int cur = i;
            int guard = 0;
            while (cur >= 0 && cur < bones.Count && guard++ < 64)
            {
                if (bones[cur].HumanoidRole != HumanoidBone.None)
                {
                    map[i] = bones[cur].HumanoidRole;
                    break;
                }
                cur = bones[cur].ParentIndex;
            }
        }
        return map;
    }

    private static bool IsStrictlyOpaqueMaterial(AvatarMaterial? mat) =>
        mat is not null &&
        mat.AlphaMode == MaterialAlphaMode.Opaque &&
        !mat.ForceAlphaTest &&
        (mat.HasExplicitUnityMaterial || mat.BaseColor.W >= 0.98f);

    /// <summary>
    /// Pure skinning-weight check replacing material-name heuristics: returns true when a submesh is dominated
    /// by Head/Eye/Jaw/Neck vertices or spring/PhysBone accessory bones rather than torso/limb body skin.
    /// </summary>
    private static bool IsNonBodySkinSubMeshByWeights(
        IReadOnlyList<AvatarVertex> verts,
        AvatarSubMesh sm,
        HumanoidBone[] nearestRole,
        IReadOnlyList<AvatarBone> bones)
    {
        int start = Math.Max(0, sm.StartVertex);
        int end = Math.Min(verts.Count, sm.StartVertex + sm.VertexCount);
        int total = end - start;
        if (total <= 0) return true;

        int headVerts = 0;
        int springVerts = 0;
        Span<(int Bone, float Weight)> wp = stackalloc (int, float)[4];
        for (int vi = start; vi < end; vi++)
        {
            verts[vi].Weights.GetPairs(wp);
            float headW = 0f;
            float springW = 0f;
            for (int k = 0; k < 4; k++)
            {
                int b = wp[k].Bone;
                float w = wp[k].Weight;
                if (w <= 1e-5f || (uint)b >= (uint)nearestRole.Length) continue;
                var r = nearestRole[b];
                if (IsHeadRole(r) || r == HumanoidBone.Neck)
                    headW += w;
                if ((uint)b < (uint)bones.Count && bones[b].IsSpringBone)
                    springW += w;
            }
            if (headW >= 0.45f) headVerts++;
            if (springW >= 0.50f) springVerts++;
        }

        return (float)headVerts / total >= 0.40f || (float)springVerts / total >= 0.50f;
    }

    private static bool IsTorsoRole(HumanoidBone r) =>
        r is HumanoidBone.Hips or HumanoidBone.Spine or HumanoidBone.Chest or HumanoidBone.UpperChest;

    private static bool IsArmRole(HumanoidBone r) =>
        r is HumanoidBone.LeftShoulder or HumanoidBone.RightShoulder or
             HumanoidBone.LeftUpperArm or HumanoidBone.RightUpperArm or
             HumanoidBone.LeftLowerArm or HumanoidBone.RightLowerArm;

    private static bool IsUpperLegRole(HumanoidBone r) =>
        r is HumanoidBone.LeftUpperLeg or HumanoidBone.RightUpperLeg;

    private static bool IsLowerLegOrFootRole(HumanoidBone r) =>
        r is HumanoidBone.LeftLowerLeg or HumanoidBone.RightLowerLeg or
             HumanoidBone.LeftFoot or HumanoidBone.RightFoot or
             HumanoidBone.LeftToes or HumanoidBone.RightToes;

    private static bool IsHandOrFingerRole(HumanoidBone r) =>
        r is HumanoidBone.LeftHand or HumanoidBone.RightHand ||
        (r >= HumanoidBone.LeftThumbProximal && r <= HumanoidBone.RightLittleDistal);

    private static bool IsHeadRole(HumanoidBone r) =>
        r is HumanoidBone.Head or HumanoidBone.Jaw or HumanoidBone.LeftEye or HumanoidBone.RightEye;

    private static bool IsProtectedBodySkinRole(HumanoidBone r) =>
        IsHeadRole(r) ||
        IsHandOrFingerRole(r) ||
        r is HumanoidBone.LeftFoot or HumanoidBone.RightFoot or HumanoidBone.LeftToes or HumanoidBone.RightToes;

    private static bool IsProtectedBodySkinVertex(in BoneWeight4 weights, HumanoidBone[] nearestRole)
    {
        float protectedW = 0f;
        float neckW = 0f;
        AccumulateRole(weights.Bone0, weights.Weight0);
        AccumulateRole(weights.Bone1, weights.Weight1);
        AccumulateRole(weights.Bone2, weights.Weight2);
        AccumulateRole(weights.Bone3, weights.Weight3);
        return protectedW > 0.05f || neckW > 0.35f;

        void AccumulateRole(int bIdx, float w)
        {
            if (w <= 1e-5f || (uint)bIdx >= (uint)nearestRole.Length) return;
            var r = nearestRole[bIdx];
            if (IsProtectedBodySkinRole(r)) protectedW += w;
            else if (r == HumanoidBone.Neck) neckW += w;
        }
    }

    private static bool IsHeadDominatedTriangle(
        in BoneWeight4 w0,
        in BoneWeight4 w1,
        in BoneWeight4 w2,
        HumanoidBone[] nearestRole)
    {
        float headW = HeadWeight(w0) + HeadWeight(w1) + HeadWeight(w2);
        return headW > 1.5f; // Average > 0.50 across the 3 vertices

        float HeadWeight(in BoneWeight4 bw)
        {
            float s = 0f;
            if ((uint)bw.Bone0 < (uint)nearestRole.Length && IsHeadRole(nearestRole[bw.Bone0])) s += bw.Weight0;
            if ((uint)bw.Bone1 < (uint)nearestRole.Length && IsHeadRole(nearestRole[bw.Bone1])) s += bw.Weight1;
            if ((uint)bw.Bone2 < (uint)nearestRole.Length && IsHeadRole(nearestRole[bw.Bone2])) s += bw.Weight2;
            if ((uint)bw.Bone3 < (uint)nearestRole.Length && IsHeadRole(nearestRole[bw.Bone3])) s += bw.Weight3;
            return s;
        }
    }

    private static bool IsHumanoidBodySkinCandidatePart(
        AvatarMeshPart part,
        HumanoidBone[] nearestRole,
        int minCandidateVertices)
    {
        if (part.Vertices.Count <= minCandidateVertices)
            return false;

        bool hasTorso = false;
        bool hasArm = false;
        bool hasLowerLegOrFoot = false;

        int step = Math.Max(1, part.Vertices.Count / 6000);
        for (int i = 0; i < part.Vertices.Count; i += step)
        {
            var bw = part.Vertices[i].Weights;
            CheckBone(bw.Bone0, bw.Weight0);
            CheckBone(bw.Bone1, bw.Weight1);
            CheckBone(bw.Bone2, bw.Weight2);
            CheckBone(bw.Bone3, bw.Weight3);
            if (hasTorso && hasArm && hasLowerLegOrFoot)
                return true;
        }

        return hasTorso && hasArm && hasLowerLegOrFoot;

        void CheckBone(int bIdx, float w)
        {
            if (w < 0.10f || (uint)bIdx >= (uint)nearestRole.Length) return;
            var r = nearestRole[bIdx];
            if (IsTorsoRole(r)) hasTorso = true;
            else if (IsArmRole(r)) hasArm = true;
            else if (IsLowerLegOrFootRole(r)) hasLowerLegOrFoot = true;
        }
    }

    private static bool IsOpaqueClothingOccluderPart(
        AvatarScene scene,
        AvatarMeshPart part,
        HumanoidBone[] nearestRole)
    {
        bool hasOpaqueSubmesh = false;
        for (int s = 0; s < part.SubMeshes.Count; s++)
        {
            int matIdx = part.SubMeshes[s].MaterialIndex;
            var mat = scene.Materials.FirstOrDefault(m => m.Index == matIdx);
            if (IsStrictlyOpaqueMaterial(mat))
            {
                hasOpaqueSubmesh = true;
                break;
            }
        }
        if (!hasOpaqueSubmesh)
            return false;

        float totalW = 0f;
        float torsoOrLimbW = 0f;
        float headW = 0f;
        int step = Math.Max(1, part.Vertices.Count / 4000);
        for (int i = 0; i < part.Vertices.Count; i += step)
        {
            var bw = part.Vertices[i].Weights;
            Accum(bw.Bone0, bw.Weight0);
            Accum(bw.Bone1, bw.Weight1);
            Accum(bw.Bone2, bw.Weight2);
            Accum(bw.Bone3, bw.Weight3);
        }

        return totalW > 1e-3f &&
               torsoOrLimbW >= totalW * 0.25f &&
               headW < totalW * 0.45f;

        void Accum(int bIdx, float w)
        {
            if (w <= 1e-5f || (uint)bIdx >= (uint)nearestRole.Length) return;
            totalW += w;
            var r = nearestRole[bIdx];
            if (IsTorsoRole(r) || IsArmRole(r) || IsUpperLegRole(r) || IsLowerLegOrFootRole(r))
                torsoOrLimbW += w;
            else if (IsHeadRole(r))
                headW += w;
        }
    }

    private static bool RayIntersectsTriangleTwoSided(
        Vector3 origin,
        Vector3 dir,
        in OccluderTri tri,
        float minDist,
        float maxDist)
    {
        Vector3 h = Vector3.Cross(dir, tri.Edge2);
        float a = Vector3.Dot(tri.Edge1, h);
        if (MathF.Abs(a) < 1e-8f)
            return false;

        float f = 1f / a;
        Vector3 s = origin - tri.V0;
        float u = f * Vector3.Dot(s, h);
        if (u < -1e-4f || u > 1.0001f)
            return false;

        Vector3 q = Vector3.Cross(s, tri.Edge1);
        float v = f * Vector3.Dot(dir, q);
        if (v < -1e-4f || u + v > 1.0001f)
            return false;

        float t = f * Vector3.Dot(tri.Edge2, q);
        return t >= minDist && t <= maxDist;
    }

    // -------------------------------------------------------------------------
    // Lateral Upper-Arm / Off-Shoulder Sleeve Straddle Coherence (T-Pose -> A-Pose)
    // -------------------------------------------------------------------------

    internal sealed class LateralSleeveCoherenceContext
    {
        public int LeftUpperArmSrcIdx { get; init; } = -1;
        public int RightUpperArmSrcIdx { get; init; } = -1;
        public Vector3 LeftUpperPos { get; init; }
        public Vector3 LeftLowerPos { get; init; }
        public Vector3 RightUpperPos { get; init; }
        public Vector3 RightLowerPos { get; init; }
        public HashSet<int> TorsoOrClavicleSrcBones { get; init; } = [];
        public HashSet<int> LeftArmSrcBones { get; init; } = [];
        public HashSet<int> RightArmSrcBones { get; init; } = [];
    }

    internal static LateralSleeveCoherenceContext? BuildLateralSleeveCoherenceContext(
        AvatarScene scene,
        Vector3[] preDqsBoneWorldPos)
    {
        int boneCount = scene.Bones.Count;
        if (boneCount == 0 || preDqsBoneWorldPos.Length < boneCount)
            return null;

        var roleToBone = new Dictionary<HumanoidBone, int>();
        for (int i = 0; i < boneCount; i++)
        {
            var r = scene.Bones[i].HumanoidRole;
            if (r != HumanoidBone.None)
                roleToBone.TryAdd(r, i);
        }

        int lLower = -1;
        bool hasL = roleToBone.TryGetValue(HumanoidBone.LeftUpperArm, out int lUpper) &&
                    roleToBone.TryGetValue(HumanoidBone.LeftLowerArm, out lLower);
        int rLower = -1;
        bool hasR = roleToBone.TryGetValue(HumanoidBone.RightUpperArm, out int rUpper) &&
                    roleToBone.TryGetValue(HumanoidBone.RightLowerArm, out rLower);
        if (!hasL && !hasR)
            return null;

        var virtualDrivers = BuildVirtualLimbDriverMap(scene, roleToBone);
        var torsoSet = new HashSet<int>();
        var leftArmSet = new HashSet<int>();
        var rightArmSet = new HashSet<int>();

        HumanoidBone ResolveEffectiveCoreRole(int bIdx)
        {
            int cur = bIdx;
            int guard = 0;
            while (cur >= 0 && cur < boneCount && guard++ < boneCount)
            {
                var role = scene.Bones[cur].HumanoidRole;
                if (role != HumanoidBone.None)
                    return role;
                if (virtualDrivers.TryGetValue(cur, out int vDriver) && vDriver != cur)
                {
                    cur = vDriver;
                    continue;
                }
                cur = scene.Bones[cur].ParentIndex;
            }
            return HumanoidBone.None;
        }

        static bool IsLeftArmRole(HumanoidBone role) => role is
            HumanoidBone.LeftUpperArm or HumanoidBone.LeftLowerArm or HumanoidBone.LeftHand or
            HumanoidBone.LeftThumbProximal or HumanoidBone.LeftThumbIntermediate or HumanoidBone.LeftThumbDistal or
            HumanoidBone.LeftIndexProximal or HumanoidBone.LeftIndexIntermediate or HumanoidBone.LeftIndexDistal or
            HumanoidBone.LeftMiddleProximal or HumanoidBone.LeftMiddleIntermediate or HumanoidBone.LeftMiddleDistal or
            HumanoidBone.LeftRingProximal or HumanoidBone.LeftRingIntermediate or HumanoidBone.LeftRingDistal or
            HumanoidBone.LeftLittleProximal or HumanoidBone.LeftLittleIntermediate or HumanoidBone.LeftLittleDistal;

        static bool IsRightArmRole(HumanoidBone role) => role is
            HumanoidBone.RightUpperArm or HumanoidBone.RightLowerArm or HumanoidBone.RightHand or
            HumanoidBone.RightThumbProximal or HumanoidBone.RightThumbIntermediate or HumanoidBone.RightThumbDistal or
            HumanoidBone.RightIndexProximal or HumanoidBone.RightIndexIntermediate or HumanoidBone.RightIndexDistal or
            HumanoidBone.RightMiddleProximal or HumanoidBone.RightMiddleIntermediate or HumanoidBone.RightMiddleDistal or
            HumanoidBone.RightRingProximal or HumanoidBone.RightRingIntermediate or HumanoidBone.RightRingDistal or
            HumanoidBone.RightLittleProximal or HumanoidBone.RightLittleIntermediate or HumanoidBone.RightLittleDistal;

        for (int i = 0; i < boneCount; i++)
        {
            HumanoidBone eff = ResolveEffectiveCoreRole(i);
            if (eff is HumanoidBone.Spine or HumanoidBone.Chest or HumanoidBone.UpperChest or
                HumanoidBone.LeftShoulder or HumanoidBone.RightShoulder)
            {
                torsoSet.Add(i);
            }
            else if (IsLeftArmRole(eff))
            {
                leftArmSet.Add(i);
            }
            else if (IsRightArmRole(eff))
            {
                rightArmSet.Add(i);
            }
        }

        return new LateralSleeveCoherenceContext
        {
            LeftUpperArmSrcIdx = hasL ? lUpper : -1,
            RightUpperArmSrcIdx = hasR ? rUpper : -1,
            LeftUpperPos = hasL ? preDqsBoneWorldPos[lUpper] : Vector3.Zero,
            LeftLowerPos = hasL ? preDqsBoneWorldPos[lLower] : Vector3.Zero,
            RightUpperPos = hasR ? preDqsBoneWorldPos[rUpper] : Vector3.Zero,
            RightLowerPos = hasR ? preDqsBoneWorldPos[rLower] : Vector3.Zero,
            TorsoOrClavicleSrcBones = torsoSet,
            LeftArmSrcBones = leftArmSet,
            RightArmSrcBones = rightArmSet
        };
    }

    /// <summary>
    /// Pure skinning-weight &amp; anatomical-coverage check (zero mesh-name or BlendShape-count heuristics).
    /// Skips base humanoid skin / head / full-body meshes that cover Head/Neck, Hands/Fingers, or Feet,
    /// while enabling lateral sleeve coherence on shoulder/arm-spanning garments regardless of mesh name.
    /// </summary>
    internal static bool ShouldSkipLateralSleeveCoherence(AvatarMeshPart part, AvatarScene? scene)
    {
        if (part is null || part.Vertices.Count == 0 || scene is null || scene.Bones.Count == 0)
            return true;

        var nearestRole = BuildNearestHumanoidRoleMap(scene.Bones);
        int vertCount = part.Vertices.Count;
        int armVerts = 0;
        int headNeckVerts = 0;
        int handFingerVerts = 0;
        int footToeVerts = 0;
        int torsoVerts = 0;

        Span<(int Bone, float Weight)> wp = stackalloc (int, float)[4];
        for (int i = 0; i < vertCount; i++)
        {
            part.Vertices[i].Weights.GetPairs(wp);
            float armW = 0f, headW = 0f, handW = 0f, footW = 0f, torsoW = 0f;
            for (int k = 0; k < 4; k++)
            {
                int b = wp[k].Bone;
                float w = wp[k].Weight;
                if (w <= 1e-5f || (uint)b >= (uint)nearestRole.Length) continue;
                var r = nearestRole[b];
                if (IsArmRole(r)) armW += w;
                else if (IsHeadRole(r) || r == HumanoidBone.Neck) headW += w;
                else if (IsHandOrFingerRole(r)) handW += w;
                else if (r is HumanoidBone.LeftFoot or HumanoidBone.RightFoot or HumanoidBone.LeftToes or HumanoidBone.RightToes) footW += w;
                else if (IsTorsoRole(r)) torsoW += w;
            }

            if (armW >= 0.20f) armVerts++;
            if (headW >= 0.35f) headNeckVerts++;
            if (handW >= 0.35f) handFingerVerts++;
            if (footW >= 0.35f) footToeVerts++;
            if (torsoW >= 0.25f) torsoVerts++;
        }

        float inv = 1f / vertCount;
        float armRatio = armVerts * inv;
        float headRatio = headNeckVerts * inv;
        float handRatio = handFingerVerts * inv;
        float footRatio = footToeVerts * inv;
        float torsoRatio = torsoVerts * inv;

        // No meaningful shoulder/arm coverage -> sleeve coherence has no purpose on this mesh
        if (armRatio < 0.04f)
            return true;

        // Head/face mesh or full naked humanoid base body spanning head/hands/feet + torso -> skip
        if (headRatio >= 0.12f)
            return true;
        if (torsoRatio >= 0.10f && (handRatio >= 0.04f || footRatio >= 0.04f))
            return true;
        if (handRatio >= 0.15f || footRatio >= 0.15f)
            return true;

        return false;
    }

    internal static void ApplyLateralSleeveCoherentWeights(
        Span<(int Bone, float Weight)> weightPairs,
        Vector3 preDqsPosSrc,
        LateralSleeveCoherenceContext? ctx)
    {
        if (ctx is null) return;

        float wTorso = 0f;
        float wLeft = 0f;
        float wRight = 0f;
        for (int k = 0; k < weightPairs.Length; k++)
        {
            int b = weightPairs[k].Bone;
            float w = weightPairs[k].Weight;
            if (w <= 1e-6f || b < 0) continue;
            if (ctx.TorsoOrClavicleSrcBones.Contains(b)) wTorso += w;
            else if (ctx.LeftArmSrcBones.Contains(b)) wLeft += w;
            else if (ctx.RightArmSrcBones.Contains(b)) wRight += w;
        }

        if (wTorso <= 0.05f || (wLeft <= 0.05f && wRight <= 0.05f))
            return;

        bool isLeft = wLeft >= wRight;
        int upperIdx = isLeft ? ctx.LeftUpperArmSrcIdx : ctx.RightUpperArmSrcIdx;
        if (upperIdx < 0) return;

        Vector3 upperPos = isLeft ? ctx.LeftUpperPos : ctx.RightUpperPos;
        Vector3 lowerPos = isLeft ? ctx.LeftLowerPos : ctx.RightLowerPos;
        Vector3 armVec = lowerPos - upperPos;
        float armLen = armVec.Length();
        if (armLen < 1.0f) return;

        // Strict T-Pose-space outboard lateral X gate:
        // In pre-DQS VRChat T-Pose space (Source inches), X is the lateral left/right axis.
        // Ribcage/torso vertices lie inboard of UpperArm_T.X (|X_tpose| <= |UpperArm_T.X|) and must
        // suffer 0.0 weight modification so raising the arm never pulls ribcage skin through a dress.
        float dxArm = lowerPos.X - upperPos.X;
        float sideSign = MathF.Abs(dxArm) > 1e-3f ? MathF.Sign(dxArm) : MathF.Sign(upperPos.X);
        float lateralRamp = 1f;
        if (sideSign != 0f)
        {
            float lateralPastShoulder = (preDqsPosSrc.X - upperPos.X) * sideSign;
            float lateralMargin = MathF.Max(armLen * 0.08f, 0.5f);
            if (lateralPastShoulder <= lateralMargin)
                return;
            float latU = Math.Clamp((lateralPastShoulder - lateralMargin) / MathF.Max(armLen * 0.25f, 1.0f), 0f, 1f);
            lateralRamp = latU * latU * (3f - 2f * latU);
        }

        float t = Vector3.Dot(preDqsPosSrc - upperPos, armVec) / (armLen * armLen);
        if (t <= 0.12f || t > 1.30f)
            return;

        Vector3 proj = upperPos + Math.Clamp(t, 0f, 1.15f) * armVec;
        float r = Vector3.Distance(preDqsPosSrc, proj);
        float rOuter = MathF.Max(armLen * 0.55f, 4.5f);
        if (r >= rOuter)
            return;

        // Smooth C1 falloff along all boundaries (outboard lateral X, axial t_tpose, radial r, and wArm)
        // so there is never a hard step cliff that rips adjacent sleeve/cardigan/collar vertices apart.
        float u = Math.Clamp((t - 0.12f) / 0.30f, 0f, 1f);
        float axialRamp = u * u * (3f - 2f * u);
        if (t > 1.05f)
        {
            float tOut = Math.Clamp((1.30f - t) / 0.25f, 0f, 1f);
            axialRamp *= tOut * tOut * (3f - 2f * tOut);
        }

        float rInner = rOuter * 0.55f;
        float rU = Math.Clamp((rOuter - r) / MathF.Max(rOuter - rInner, 1e-4f), 0f, 1f);
        float radialRamp = rU * rU * (3f - 2f * rU);

        float wArm = isLeft ? wLeft : wRight;
        float wArmU = Math.Clamp((wArm - 0.05f) / 0.30f, 0f, 1f);
        float wArmRamp = wArmU * wArmU * (3f - 2f * wArmU);

        float alpha = lateralRamp * axialRamp * radialRamp * wArmRamp;
        if (alpha <= 1e-4f) return;

        float transferred = 0f;
        int existingUpperSlot = -1;
        int bestFallbackSlot = -1;
        float smallestWeight = float.PositiveInfinity;

        for (int k = 0; k < weightPairs.Length; k++)
        {
            int b = weightPairs[k].Bone;
            float w = weightPairs[k].Weight;
            if (b == upperIdx && w > 0f)
                existingUpperSlot = k;

            if (w > 1e-6f && b >= 0 && ctx.TorsoOrClavicleSrcBones.Contains(b))
            {
                float take = w * alpha;
                transferred += take;
                float rem = w - take;
                weightPairs[k] = rem > 1e-5f ? (b, rem) : (0, 0f);
            }
        }

        if (transferred <= 1e-5f) return;

        if (existingUpperSlot >= 0)
        {
            weightPairs[existingUpperSlot] = (upperIdx, weightPairs[existingUpperSlot].Weight + transferred);
        }
        else
        {
            int emptySlot = -1;
            for (int k = 0; k < weightPairs.Length; k++)
            {
                if (weightPairs[k].Weight <= 1e-6f)
                {
                    emptySlot = k;
                    break;
                }
                if (weightPairs[k].Weight < smallestWeight)
                {
                    smallestWeight = weightPairs[k].Weight;
                    bestFallbackSlot = k;
                }
            }

            if (emptySlot >= 0)
            {
                weightPairs[emptySlot] = (upperIdx, transferred);
            }
            else if (bestFallbackSlot >= 0)
            {
                // Merge into the smallest slot (or transfer to an existing arm slot on the same side)
                int armSlot = -1;
                var armSet = isLeft ? ctx.LeftArmSrcBones : ctx.RightArmSrcBones;
                for (int k = 0; k < weightPairs.Length; k++)
                {
                    if (weightPairs[k].Weight > 1e-6f && armSet.Contains(weightPairs[k].Bone))
                    {
                        armSlot = k;
                        break;
                    }
                }
                if (armSlot >= 0)
                    weightPairs[armSlot] = (weightPairs[armSlot].Bone, weightPairs[armSlot].Weight + transferred);
                else
                    weightPairs[bestFallbackSlot] = (upperIdx, weightPairs[bestFallbackSlot].Weight + transferred);
            }
        }

        float sum = 0f;
        for (int k = 0; k < weightPairs.Length; k++)
            if (weightPairs[k].Weight > 0f) sum += weightPairs[k].Weight;
        if (sum > 1e-6f)
        {
            float inv = 1f / sum;
            for (int k = 0; k < weightPairs.Length; k++)
                if (weightPairs[k].Weight > 0f)
                    weightPairs[k] = (weightPairs[k].Bone, weightPairs[k].Weight * inv);
        }
    }

    // -------------------------------------------------------------------------
    // Coplanar Fingernail / Skin Z-Fighting Separation (3P Hands & 1P v_arms)
    // -------------------------------------------------------------------------

    private readonly record struct SpatialPosKey(long X, long Y, long Z)
    {
        public static SpatialPosKey From(Vector3 p) => new(
            (long)Math.Round(p.X * 1000.0),
            (long)Math.Round(p.Y * 1000.0),
            (long)Math.Round(p.Z * 1000.0));
    }

    private readonly record struct PosUvKey(long X, long Y, long Z, long U, long V)
    {
        public static PosUvKey From(Vector3 p, Vector2 uv) => new(
            (long)Math.Round(p.X * 1000.0),
            (long)Math.Round(p.Y * 1000.0),
            (long)Math.Round(p.Z * 1000.0),
            (long)Math.Round(uv.X * 100.0),
            (long)Math.Round(uv.Y * 100.0));
    }

}
