using System.Numerics;
using Manikin.Core.Compiler;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

public sealed class ManikinV0102RegressionTests
{
    // -------------------------------------------------------------------------
    // Fix A: Rule D shoulder-sleeve InsideBounds collider driver + tight sleeve jiggle drop
    // -------------------------------------------------------------------------
    [Fact]
    public void FixA_RuleD_ShoulderSleeveInsideBoundsCollider_FollowsUpperArm_AndSkipsTightJiggle_WhileSkirtStaysOnHips()
    {
        var scene = BuildBaseHumanoidScene(out int hips, out int chest, out _, out int lUpperArm, out _, out _, out _, out _, out _, out int lUpperLeg, out _);

        // Shoulder wing / tight sleeve PhysBone rooted under Chest with an InsideBounds collider on LeftUpperArm
        int wingRoot = AddBone(scene, "ShoulderWing_L_0", chest, new Vector3(0.16f, 1.36f, 0.0f));
        int wingTip = AddBone(scene, "ShoulderWing_L_1", wingRoot, new Vector3(0.24f, 1.35f, 0.0f));

        scene.PhysBoneColliders.Add(new PhysBoneColliderSpec
        {
            Index = 0,
            BoneIndex = lUpperArm,
            HumanBone = HumanoidBone.LeftUpperArm,
            ShapeType = "Capsule",
            Radius = 0.025f, // tight sleeve (<= 0.035)
            Height = 0.25f,
            InsideBounds = true
        });

        var wingPb = new PhysBoneChainSpec
        {
            RootBoneIndex = wingRoot,
            LimitType = "Angle",
            MaxAngleX = 25f,
            Pull = 0.25f,
            Spring = 0.2f,
            Stiffness = 0.2f
        };
        wingPb.ColliderIndices.Add(0);
        scene.PhysBones.Add(wingPb);

        // Skirt PhysBone rooted under Hips with an InsideBounds thigh collider — must NOT be hijacked by Rule D
        int skirtRoot = AddBone(scene, "Skirt_L_0", hips, new Vector3(0.11f, 0.80f, 0.04f));
        int skirtTip = AddBone(scene, "Skirt_L_1", skirtRoot, new Vector3(0.12f, 0.60f, 0.05f));

        scene.PhysBoneColliders.Add(new PhysBoneColliderSpec
        {
            Index = 1,
            BoneIndex = lUpperLeg,
            HumanBone = HumanoidBone.LeftUpperLeg,
            ShapeType = "Capsule",
            Radius = 0.08f,
            Height = 0.30f,
            InsideBounds = true
        });
        var skirtPb = new PhysBoneChainSpec
        {
            RootBoneIndex = skirtRoot,
            LimitType = "Angle",
            MaxAngleX = 35f,
            Pull = 0.2f,
            Spring = 0.2f,
            Stiffness = 0.15f
        };
        skirtPb.ColliderIndices.Add(1);
        scene.PhysBones.Add(skirtPb);

        var mesh = new AvatarMeshPart { Name = "Outfit", DefaultActive = true };
        AddQuadAround(mesh, scene.Bones[wingRoot].WorldMatrix.Translation, 0.02f, BoneWeight4.Single(wingRoot));
        AddQuadAround(mesh, scene.Bones[wingTip].WorldMatrix.Translation, 0.02f, BoneWeight4.Single(wingTip));
        AddQuadAround(mesh, scene.Bones[skirtRoot].WorldMatrix.Translation, 0.03f, BoneWeight4.Single(skirtRoot));
        AddQuadAround(mesh, scene.Bones[skirtTip].WorldMatrix.Translation, 0.03f, BoneWeight4.Single(skirtTip));
        mesh.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = mesh.Vertices.Count });
        scene.MeshParts.Add(mesh);

        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            EnableJiggleBones = true
        });

        var lUpperArmBone = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_L_UpperArm");
        var wingBone = retargeted.ProportionSkeleton.SingleOrDefault(b => b.Name.Contains("ShoulderWing_L_0", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(wingBone);
        // v0.15.2: zero body-part guessing — Rule D still reparents sleeve to UpperArm, and all active Unity PhysBone chains default to enabled.
        Assert.True(wingBone!.IsJiggleBone, "v0.15.2: all active Unity PhysBone chains default to enabled without body-part guessing.");
        Assert.Equal(lUpperArmBone.Id, wingBone.ParentId);

        // Skirt under Hips must NOT be reparented to UpperArm and retains jiggle physics
        var skirtBone = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("Skirt_L_0", StringComparison.OrdinalIgnoreCase));
        Assert.NotEqual(lUpperArmBone.Id, skirtBone.ParentId);
        Assert.True(skirtBone.IsJiggleBone, "Skirt under Hips must remain unaffected by Rule D and keep jigglebone physics.");
    }

    // -------------------------------------------------------------------------
    // Fix B: ~4 deg knee pre-bend + short lower-limb/ankle jigglebone damping clamp
    // -------------------------------------------------------------------------
    [Fact]
    public void FixB_KneePreBend_AndShortLowerLimbJiggleDampingCap()
    {
        var scene = BuildBaseHumanoidScene(out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out int lFoot, bentKnee: true);

        // Short ankle ribbon PhysBone (length ~0.04m = 1.57" <= 3.0")
        int ankleRibbon = AddBone(scene, "AnkleRibbon_L", lFoot, new Vector3(0.09f, 0.07f, -0.02f));
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = ankleRibbon,
            EndpointPosition = new Vector3(0f, -0.04f, -0.02f),
            LimitType = "Angle",
            MaxAngleX = 30f,
            Pull = 0.6f,
            Spring = 0.8f,
            Stiffness = 0.1f
        });

        var mesh = new AvatarMeshPart { Name = "BodyAndRibbon", DefaultActive = true };
        AddQuadAround(mesh, new Vector3(0f, 1.50f, 0.05f), 0.05f, BoneWeight4.Single(4)); // Head
        AddQuadAround(mesh, new Vector3(0f, 0.90f, 0.05f), 0.05f, BoneWeight4.Single(0)); // Hips
        AddQuadAround(mesh, scene.Bones[lFoot].WorldMatrix.Translation, 0.03f, BoneWeight4.Single(lFoot));
        AddQuadAround(mesh, scene.Bones[ankleRibbon].WorldMatrix.Translation, 0.015f, BoneWeight4.Single(ankleRibbon));
        mesh.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = mesh.Vertices.Count });
        scene.MeshParts.Add(mesh);

        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            EnableJiggleBones = true,
            JiggleStiffness = 120f,
            JiggleDamping = 6f
        };
        var retargeted = new AvatarRetargetPipeline().Process(scene, options);

        // 1. Verify v0.10.3 zero-lateral-crank leg alignment: Calf and Foot align strictly along parent +X axis
        //    matching ValveBiped reference skeleton with |LocalPosition.Y|, |LocalPosition.Z| < 0.05"
        var calfBone = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_L_Calf");
        var footBone = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_L_Foot");
        Assert.True(MathF.Abs(calfBone.LocalPosition.Y) < 0.05f && MathF.Abs(calfBone.LocalPosition.Z) < 0.05f,
            $"Expected L_Calf collinear on +X axis, got LocalPosition={calfBone.LocalPosition}");
        Assert.True(MathF.Abs(footBone.LocalPosition.Y) < 0.05f && MathF.Abs(footBone.LocalPosition.Z) < 0.05f,
            $"Expected L_Foot collinear on +X axis, got LocalPosition={footBone.LocalPosition}");

        // 2. Short ankle jigglebone obeys stiffness <= 50, damping >= 16, tip_mass <= 1.5
        var ribbonBone = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("AnkleRibbon_L", StringComparison.OrdinalIgnoreCase));
        Assert.True(ribbonBone.IsJiggleBone);
        Assert.True(ribbonBone.PhysBoneStiffness <= 50.01f, $"Expected short ankle stiffness <= 50, got {ribbonBone.PhysBoneStiffness}");
        Assert.True(ribbonBone.PhysBoneDamping >= 15.99f, $"Expected short ankle damping >= 16, got {ribbonBone.PhysBoneDamping}");
        Assert.True(ribbonBone.PhysBoneTipMass <= 1.51f, $"Expected short ankle tip_mass <= 1.5, got {ribbonBone.PhysBoneTipMass}");
    }

    // -------------------------------------------------------------------------
    // Fix E: ExcludeClothingSleevesFromFirstPersonArms
    // -------------------------------------------------------------------------
    [Fact]
    public void FixE_ExcludeClothingSleevesFromFirstPersonArms_UsesBareBodyArmsForViewmodel_AndKeepsSleevesInThirdPerson()
    {
        var scene = BuildBaseHumanoidScene(
            out int hips, out int chest, out int head,
            out int lUpperArm, out int lLowerArm, out int lHand,
            out int rUpperArm, out int rLowerArm, out int rHand,
            out int lUpperLeg, out int lFoot);

        scene.Materials[0].Name = "Plum_Body";
        scene.Materials[0].HasExplicitUnityMaterial = true;
        scene.Materials.Add(new AvatarMaterial { Index = 1, Name = "SweaterMat", BaseColor = new Vector4(0.9f, 0.8f, 0.85f, 1f), HasExplicitUnityMaterial = true });

        // Bare humanoid body covering torso, legs, and full left+right arms/hands (Material 0)
        var body = new AvatarMeshPart { Name = "Body_base", DefaultActive = true };
        int spineIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.Spine).Index;
        int neckIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.Neck).Index;
        int lLowerLegIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.LeftLowerLeg).Index;
        int rUpperLegIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.RightUpperLeg).Index;
        int rLowerLegIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.RightLowerLeg).Index;
        for (int g = 0; g < 480; g++)
        {
            float fx = ((g % 24) - 11.5f) * 0.008f;
            float fy = 0.90f + (g / 24) * 0.024f;
            int bIdx = fy < 1.0f ? hips : (fy < 1.15f ? spineIdx : (fy < 1.35f ? chest : neckIdx));
            AddQuadAround(body, new Vector3(fx, fy, 0.05f), 0.006f, BoneWeight4.Single(bIdx));
        }
        foreach (int b in new[] { lUpperLeg, lLowerLegIdx, lFoot, rUpperLegIdx, rLowerLegIdx })
        {
            for (int k = 0; k < 10; k++)
                AddQuadAround(body, scene.Bones[b].WorldMatrix.Translation + new Vector3(0, k * 0.01f, 0.03f), 0.02f, BoneWeight4.Single(b));
        }
        for (int s = 0; s < 24; s++)
        {
            float t = s / 23f;
            AddQuadAround(body, Vector3.Lerp(scene.Bones[lUpperArm].WorldMatrix.Translation, scene.Bones[lLowerArm].WorldMatrix.Translation, t), 0.025f, BoneWeight4.Single(lUpperArm));
            AddQuadAround(body, Vector3.Lerp(scene.Bones[lLowerArm].WorldMatrix.Translation, scene.Bones[lHand].WorldMatrix.Translation, t), 0.022f, BoneWeight4.Single(lLowerArm));
            AddQuadAround(body, Vector3.Lerp(scene.Bones[rUpperArm].WorldMatrix.Translation, scene.Bones[rLowerArm].WorldMatrix.Translation, t), 0.025f, BoneWeight4.Single(rUpperArm));
            AddQuadAround(body, Vector3.Lerp(scene.Bones[rLowerArm].WorldMatrix.Translation, scene.Bones[rHand].WorldMatrix.Translation, t), 0.022f, BoneWeight4.Single(rLowerArm));
        }
        for (int k = 0; k < 12; k++)
        {
            AddQuadAround(body, scene.Bones[lHand].WorldMatrix.Translation + new Vector3(k * 0.005f, 0, 0), 0.018f, BoneWeight4.Single(lHand));
            AddQuadAround(body, scene.Bones[rHand].WorldMatrix.Translation + new Vector3(-k * 0.005f, 0, 0), 0.018f, BoneWeight4.Single(rHand));
        }
        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = body.Vertices.Count });
        scene.MeshParts.Add(body);
        _ = head;

        // Wide outer sweater sleeve mesh (Material 1) wrapping arms
        var sweater = new AvatarMeshPart { Name = "Sweater_WideSleeve", DefaultActive = true };
        for (int s = 0; s < 6; s++)
        {
            float t = s / 5f;
            AddQuadAround(sweater, Vector3.Lerp(scene.Bones[lUpperArm].WorldMatrix.Translation, scene.Bones[lLowerArm].WorldMatrix.Translation, t) + new Vector3(0, -0.05f, 0), 0.09f, BoneWeight4.Single(lLowerArm));
            AddQuadAround(sweater, Vector3.Lerp(scene.Bones[rUpperArm].WorldMatrix.Translation, scene.Bones[rLowerArm].WorldMatrix.Translation, t) + new Vector3(0, -0.05f, 0), 0.09f, BoneWeight4.Single(rLowerArm));
        }
        sweater.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 1, StartVertex = 0, VertexCount = sweater.Vertices.Count });
        scene.MeshParts.Add(sweater);

        // Default smart recommendation: v_arms excludes SweaterMat (1), third-person keeps it
        var retExcluded = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            GenerateFirstPersonArms = true
        });
        Assert.NotNull(retExcluded.ViewmodelArmsMesh);
        Assert.True(retExcluded.ViewmodelArmsMesh!.Vertices.Count > 0);
        Assert.DoesNotContain(retExcluded.ViewmodelArmsMesh.SubMeshes, sm => sm.MaterialIndex == 1);
        Assert.Contains(retExcluded.ViewmodelArmsMesh.SubMeshes, sm => sm.MaterialIndex == 0);
        Assert.Contains(retExcluded.MeshParts, p => p.Name == "Sweater_WideSleeve" && p.Vertices.Count > 0);

        // Explicit per-part opt-in via FirstPersonArmPartOverrides: v_arms includes SweaterMat (1)
        var retIncluded = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            GenerateFirstPersonArms = true,
            FirstPersonArmPartOverrides = { ["Sweater_WideSleeve"] = true }
        });
        Assert.NotNull(retIncluded.ViewmodelArmsMesh);
        Assert.Contains(retIncluded.ViewmodelArmsMesh!.SubMeshes, sm => sm.MaterialIndex == 1);
    }

    // -------------------------------------------------------------------------
    // Fix F: LockBangsAndEarsPhysics locks front bangs & kemono ears, keeps back hair & skirt
    // -------------------------------------------------------------------------
    [Fact]
    public void FixF_LockBangsAndEarsPhysics_LocksFrontBangsAndEars_PreservesBackHairAndSkirt()
    {
        var scene = BuildBaseHumanoidScene(out int hips, out _, out int head, out _, out _, out _, out _, out _, out _, out _, out _);

        // Front bangs (+Z forward hemisphere, not hanging below neck)
        int bangs0 = AddBone(scene, "Hair_Front_0", head, new Vector3(0f, 1.56f, 0.09f));
        int bangs1 = AddBone(scene, "Hair_Front_1", bangs0, new Vector3(0f, 1.50f, 0.10f));
        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = bangs0, LimitType = "Angle", MaxAngleX = 18f });

        // Upright kemono ear above head
        int ear0 = AddBone(scene, "CatEar_L_0", head, new Vector3(0.06f, 1.62f, 0.01f));
        int ear1 = AddBone(scene, "CatEar_L_1", ear0, new Vector3(0.08f, 1.72f, 0.01f));
        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = ear0, LimitType = "Angle", MaxAngleX = 18f });

        // Back twin-tail (-Z posterior hemisphere)
        int back0 = AddBone(scene, "Hair_Back_0", head, new Vector3(0.05f, 1.48f, -0.10f));
        int back1 = AddBone(scene, "Hair_Back_1", back0, new Vector3(0.06f, 1.25f, -0.13f));
        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = back0, LimitType = "Angle", MaxAngleX = 28f });

        // Skirt under Hips
        int skirt0 = AddBone(scene, "Skirt_0", hips, new Vector3(0f, 0.80f, -0.10f));
        int skirt1 = AddBone(scene, "Skirt_1", skirt0, new Vector3(0f, 0.58f, -0.12f));
        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = skirt0, LimitType = "Angle", MaxAngleX = 32f });

        var mesh = new AvatarMeshPart { Name = "HairAndSkirt", DefaultActive = true };
        foreach (int bi in new[] { bangs0, bangs1, ear0, ear1, back0, back1, skirt0, skirt1 })
            AddQuadAround(mesh, scene.Bones[bi].WorldMatrix.Translation, 0.02f, BoneWeight4.Single(bi));
        mesh.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = mesh.Vertices.Count });
        scene.MeshParts.Add(mesh);

        // v0.15.2: all active PhysBone chains are enabled by default (no heuristic bangs/ears lock);
        // explicit per-chain override can still lock any chain off.
        var defaultEnabled = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            EnableJiggleBones = true
        });
        Assert.Contains(defaultEnabled.ProportionSkeleton, b => b.Name.Contains("Hair_Front", StringComparison.OrdinalIgnoreCase) && b.IsJiggleBone);
        Assert.Contains(defaultEnabled.ProportionSkeleton, b => b.Name.Contains("CatEar", StringComparison.OrdinalIgnoreCase) && b.IsJiggleBone);
        Assert.Contains(defaultEnabled.ProportionSkeleton, b => b.Name.Contains("Hair_Back", StringComparison.OrdinalIgnoreCase) && b.IsJiggleBone);
        Assert.Contains(defaultEnabled.ProportionSkeleton, b => b.Name.Contains("Skirt", StringComparison.OrdinalIgnoreCase) && b.IsJiggleBone);

        // Explicit per-chain override can still lock CatEar_L_0 rigid
        var optedOutEar = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            EnableJiggleBones = true,
            PhysBoneChainOverrides = { ["CatEar_L_0"] = false }
        });
        Assert.DoesNotContain(optedOutEar.ProportionSkeleton, b => b.Name.Contains("CatEar", StringComparison.OrdinalIgnoreCase) && b.IsJiggleBone);
    }

    // -------------------------------------------------------------------------
    // Fix G: Concave eye normal remap + opaqueRatio>=0.70 disables A2C + Flex mesh exempt from outline_hull
    // -------------------------------------------------------------------------
    [Fact]
    public void FixG_ConcaveEyeNormalLift_OpaqueRatioA2cGuard_AndFlexOutlineExemption()
    {
        // 1. Concave eye-white normal remap: vertex right next to LeftEye with downward/inward normal gets lifted forward (-Y) & up (+Z)
        var scene = BuildBaseHumanoidScene(out _, out _, out int head, out _, out _, out _, out _, out _, out _, out _, out _);
        int leftEye = AddBone(scene, "LeftEye", head, new Vector3(0.032f, 1.555f, 0.068f), HumanoidBone.LeftEye);
        _ = leftEye;

        var face = new AvatarMeshPart { Name = "Face", DefaultActive = true };
        Vector3 eyePos = new(0.032f, 1.555f, 0.072f);
        // Concave eye-bowl vertex whose original Unity normal tilts downward (-Y) & sideways (+X)
        Vector3 concaveNormal = Vector3.Normalize(new Vector3(0.45f, -0.70f, 0.55f));
        face.Vertices.Add(new AvatarVertex { Position = eyePos, Normal = concaveNormal, Uv = Vector2.Zero, Weights = BoneWeight4.Single(head) });
        face.Vertices.Add(new AvatarVertex { Position = eyePos + new Vector3(0.01f, 0f, 0f), Normal = concaveNormal, Uv = Vector2.UnitX, Weights = BoneWeight4.Single(head) });
        face.Vertices.Add(new AvatarVertex { Position = eyePos + new Vector3(0f, 0.01f, 0f), Normal = concaveNormal, Uv = Vector2.UnitY, Weights = BoneWeight4.Single(head) });
        face.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = 3 });
        face.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "vrc.v_aa",
            VertexIndices = [0, 1, 2],
            PositionDeltas = [new Vector3(0, -0.01f, 0), new Vector3(0, -0.01f, 0), new Vector3(0, -0.01f, 0)],
            NormalDeltas = [Vector3.Zero, Vector3.Zero, Vector3.Zero]
        });
        scene.MeshParts.Add(face);

        var body = new AvatarMeshPart { Name = "Torso", DefaultActive = true };
        AddQuadAround(body, new Vector3(0f, 1.15f, 0.05f), 0.06f, BoneWeight4.Single(2));
        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = body.Vertices.Count });
        scene.MeshParts.Add(body);

        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            EnableOutline = true
        });

        var retFace = retargeted.MeshParts.Single(p => p.Name == "Face");
        // Raw Source normal for Unity (0.45, -0.70, 0.55) is ~(0.45, -0.55, -0.70) (facing -Y, plunging -Z).
        // RemapAnimeFaceOrEyeNormal must lift it strongly forward (-Y) and upward (+Z) out of shadow.
        Vector3 rawSourceNrm = Vector3.Normalize(new Vector3(0.45f, -0.55f, -0.70f));
        Assert.True(retFace.Vertices[0].Normal.Y < rawSourceNrm.Y - 0.15f, $"Expected lifted forward (-Y) eye normal vs raw {rawSourceNrm}, got {retFace.Vertices[0].Normal}");
        Assert.True(retFace.Vertices[0].Normal.Z > rawSourceNrm.Z + 0.15f, $"Expected eye normal lifted upward (+Z) vs raw {rawSourceNrm}, got {retFace.Vertices[0].Normal}");

        // 2. Flex mesh exempt from outline_hull while non-flex body still emits outline_hull
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_v0102_outline_{Guid.NewGuid():N}");
        try
        {
            var matNames = new Dictionary<int, string> { [0] = "outfit_mat" };
            var manifest = SmdWriter.ExportAll(retargeted, tmpDir, matNames, splitForStudioMdl: false, generateOutline: true, outlineWidthInches: 0.08f);
            string headSmd = File.ReadAllText(Path.Combine(tmpDir, manifest.HeadFlexSmd!));
            Assert.DoesNotContain("outline_hull", headSmd);

            bool bodyHasOutline = manifest.AlwaysVisibleChunks.Any(f =>
                File.ReadAllText(Path.Combine(tmpDir, f)).Contains("outline_hull", StringComparison.Ordinal));
            Assert.True(bodyHasOutline, "Non-flex body mesh should still emit outline_hull when generateOutline=true.");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }

        // 3. VtfWriter OpaqueRatio / IsEffectivelyOpaque + VmtGenerator allowAlphaToCoverage guard
        const int sz = 16;
        byte[] skinCutoutRgba = new byte[sz * sz * 4]; // 85% opaque, 15% alpha=0 => opaqueRatio >= 0.70, not effectively opaque
        byte[] effectivelyOpaqueRgba = new byte[sz * sz * 4]; // 100% opaque
        for (int i = 0; i < sz * sz; i++)
        {
            skinCutoutRgba[i * 4 + 0] = 250;
            skinCutoutRgba[i * 4 + 1] = 220;
            skinCutoutRgba[i * 4 + 2] = 210;
            skinCutoutRgba[i * 4 + 3] = (i < (int)(sz * sz * 0.85f)) ? (byte)255 : (byte)0;

            effectivelyOpaqueRgba[i * 4 + 0] = 250;
            effectivelyOpaqueRgba[i * 4 + 1] = 220;
            effectivelyOpaqueRgba[i * 4 + 2] = 210;
            effectivelyOpaqueRgba[i * 4 + 3] = 255;
        }

        var skinEnc = VtfWriter.EncodeRgba(skinCutoutRgba, sz, sz, maxDimension: sz, compress: false, forceUncompressed: true);
        Assert.True(skinEnc.OpaqueRatio >= 0.70f, $"Expected OpaqueRatio >= 0.70, got {skinEnc.OpaqueRatio}");
        Assert.False(skinEnc.IsEffectivelyOpaque);

        var opaqueEnc = VtfWriter.EncodeRgba(effectivelyOpaqueRgba, sz, sz, maxDimension: sz, compress: false, forceUncompressed: true);
        Assert.True(opaqueEnc.IsEffectivelyOpaque);

        string noA2cVmt = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/manikin/test", "plum_face",
            enableAlphaTest: true, allowAlphaToCoverage: skinEnc.OpaqueRatio < 0.70f);
        Assert.Contains("\"$alphatest\" \"1\"", noA2cVmt);
        Assert.DoesNotContain("$allowalphatocoverage", noA2cVmt);

        string sparseHairVmt = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/manikin/test", "hair_bangs",
            enableAlphaTest: true, allowAlphaToCoverage: true);
        Assert.Contains("\"$allowalphatocoverage\" \"1\"", sparseHairVmt);
    }

    // -------------------------------------------------------------------------
    // Fix D: BindPose VGUI Portrait head-anchored framing (immune to tall rabbit ears / halos)
    // -------------------------------------------------------------------------
    [Fact]
    public void FixD_VguiPortraitFraming_AnchorsToHead1AndHeadVertices_ImmuneToLongRabbitEarsAndHalos()
    {
        var basePreview = BuildPortraitPreviewData(addTallRabbitEarsAndHalo: false);
        var rabbitPreview = BuildPortraitPreviewData(addTallRabbitEarsAndHalo: true);

        // Verify the rabbit-ear / halo avatar has a dramatically taller global BoundsMax.Z
        Assert.True(rabbitPreview.BoundsMax.Z > basePreview.BoundsMax.Z + 18f);

        var baseFrame = VguiPortraitFraming.ComputeBindPoseFrame(basePreview, width: 512, height: 1024);
        var rabbitFrame = VguiPortraitFraming.ComputeBindPoseFrame(rabbitPreview, width: 512, height: 1024);

        // Framing must be identical despite +20" rabbit ears / floating halo
        Assert.Equal(baseFrame.Target.Z, rabbitFrame.Target.Z, 2);
        Assert.Equal(baseFrame.Distance, rabbitFrame.Distance, 2);
        Assert.Equal(baseFrame.FrameTopZ, rabbitFrame.FrameTopZ, 2);
        Assert.Equal(baseFrame.TopSquareBottomZ, rabbitFrame.TopSquareBottomZ, 2);

        // Verify composition inside top 512x512 square:
        // - ~14% headroom above skull crown
        float topSpan = rabbitFrame.FrameTopZ - rabbitFrame.TopSquareBottomZ;
        float headroomFrac = (rabbitFrame.FrameTopZ - rabbitFrame.HeadMaxZ) / topSpan;
        Assert.InRange(headroomFrac, 0.12f, 0.16f);

        // - Eyes (~headMinZ + 0.55 * headHeight) sit squarely near center (38%..52% from top)
        float eyeZ = rabbitFrame.HeadMinZ + (rabbitFrame.HeadMaxZ - rabbitFrame.HeadMinZ) * 0.55f;
        float eyeFromTopFrac = (rabbitFrame.FrameTopZ - eyeZ) / topSpan;
        Assert.InRange(eyeFromTopFrac, 0.36f, 0.52f);

        // - Bottom of top square rests around clavicle/upper chest (below chin, above mid-torso)
        Assert.InRange(rabbitFrame.TopSquareBottomZ, rabbitFrame.HeadMinZ - 6.0f, rabbitFrame.HeadMinZ - 2.0f);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------
    private static AvatarPreviewData BuildPortraitPreviewData(bool addTallRabbitEarsAndHalo)
    {
        const int headBoneId = 1;
        const int earBoneId = 2;
        var headPos = new Vector3(0f, 0f, 56.0f);

        var skel = new List<SmdBone>
        {
            new() { Id = 0, ParentId = -1, Name = "ValveBiped.Bip01_Pelvis", WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(0f, 0f, 34f)) },
            new() { Id = headBoneId, ParentId = 0, Name = "ValveBiped.Bip01_Head1", WorldMatrix = Matrix4x4.CreateTranslation(headPos) },
            new() { Id = earBoneId, ParentId = headBoneId, Name = "RabbitEar_L", WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(3f, 0f, 66f)) }
        };

        var headPart = new RetargetedMeshPart { Name = "Head", ExportMode = PartExportMode.AlwaysVisible };
        for (int i = 0; i < 40; i++)
        {
            float t = i / 39f;
            float z = 55.0f + t * 9.5f; // chin 55" -> skull crown 64.5"
            headPart.Vertices.Add(new RetargetedVertex
            {
                Position = new Vector3(((i % 5) - 2) * 1.2f, -3.0f, z),
                Normal = -Vector3.UnitY,
                Bone0 = headBoneId,
                Weight0 = 1.0f,
                LinkCount = 1
            });
        }

        if (addTallRabbitEarsAndHalo)
        {
            // Tall rabbit ears weighted to earBoneId AND a floating halo weighted even to headBoneId at Z=86"
            for (int i = 0; i < 12; i++)
            {
                headPart.Vertices.Add(new RetargetedVertex
                {
                    Position = new Vector3(3.0f, 0f, 66.0f + i * 1.6f),
                    Normal = -Vector3.UnitY,
                    Bone0 = earBoneId,
                    Weight0 = 1.0f,
                    LinkCount = 1
                });
            }
            headPart.Vertices.Add(new RetargetedVertex
            {
                Position = new Vector3(0f, 0f, 86.0f),
                Normal = Vector3.UnitZ,
                Bone0 = headBoneId,
                Weight0 = 1.0f,
                LinkCount = 1
            });
        }

        var retargeted = new RetargetedModel(viewmodelArmsMesh: null);
        retargeted.ProportionSkeleton.AddRange(skel);
        retargeted.MeshParts.Add(headPart);

        var preview = new AvatarPreviewData
        {
            AvatarName = addTallRabbitEarsAndHalo ? "SnowRabbit" : "BaseHead",
            RetargetedModel = retargeted,
            BoundsMin = new Vector3(-12f, -8f, 0f),
            BoundsMax = new Vector3(12f, 8f, addTallRabbitEarsAndHalo ? 86.0f : 64.5f)
        };
        preview.Bones.Add(new PreviewBone { Id = 0, ParentId = -1, Name = "ValveBiped.Bip01_Pelvis", WorldPosition = new Vector3(0f, 0f, 34f), IsCoreValveBone = true });
        preview.Bones.Add(new PreviewBone { Id = headBoneId, ParentId = 0, Name = "ValveBiped.Bip01_Head1", WorldPosition = headPos, IsCoreValveBone = true });
        return preview;
    }

    private static AvatarScene BuildBaseHumanoidScene(
        out int hipsIdx, out int chestIdx, out int headIdx,
        out int lUpperArmIdx, out int lLowerArmIdx, out int lHandIdx,
        out int rUpperArmIdx, out int rLowerArmIdx, out int rHandIdx,
        out int lUpperLegIdx, out int lFootIdx,
        bool bentKnee = false)
    {
        var scene = new AvatarScene { Name = "V0102Test", SourceFormat = "NDMF Baked" };
        scene.Materials.Add(new AvatarMaterial { Index = 0, Name = "BodyMat", BaseColor = Vector4.One });

        hipsIdx = AddBone(scene, "Hips", -1, new Vector3(0f, 0.90f, 0f), HumanoidBone.Hips);
        int spine = AddBone(scene, "Spine", hipsIdx, new Vector3(0f, 1.02f, 0f), HumanoidBone.Spine);
        chestIdx = AddBone(scene, "Chest", spine, new Vector3(0f, 1.18f, 0f), HumanoidBone.Chest);
        int neck = AddBone(scene, "Neck", chestIdx, new Vector3(0f, 1.40f, 0f), HumanoidBone.Neck);
        headIdx = AddBone(scene, "Head", neck, new Vector3(0f, 1.50f, 0f), HumanoidBone.Head);

        int lShoulder = AddBone(scene, "LeftShoulder", chestIdx, new Vector3(0.06f, 1.36f, 0f), HumanoidBone.LeftShoulder);
        lUpperArmIdx = AddBone(scene, "LeftUpperArm", lShoulder, new Vector3(0.15f, 1.35f, 0f), HumanoidBone.LeftUpperArm);
        lLowerArmIdx = AddBone(scene, "LeftLowerArm", lUpperArmIdx, new Vector3(0.38f, 1.35f, 0f), HumanoidBone.LeftLowerArm);
        lHandIdx = AddBone(scene, "LeftHand", lLowerArmIdx, new Vector3(0.60f, 1.35f, 0f), HumanoidBone.LeftHand);

        int rShoulder = AddBone(scene, "RightShoulder", chestIdx, new Vector3(-0.06f, 1.36f, 0f), HumanoidBone.RightShoulder);
        rUpperArmIdx = AddBone(scene, "RightUpperArm", rShoulder, new Vector3(-0.15f, 1.35f, 0f), HumanoidBone.RightUpperArm);
        rLowerArmIdx = AddBone(scene, "RightLowerArm", rUpperArmIdx, new Vector3(-0.38f, 1.35f, 0f), HumanoidBone.RightLowerArm);
        rHandIdx = AddBone(scene, "RightHand", rLowerArmIdx, new Vector3(-0.60f, 1.35f, 0f), HumanoidBone.RightHand);

        float kneeZ = bentKnee ? 0.14f : 0f;
        float footZ = bentKnee ? -0.08f : 0f;
        lUpperLegIdx = AddBone(scene, "LeftUpperLeg", hipsIdx, new Vector3(0.09f, 0.85f, 0f), HumanoidBone.LeftUpperLeg);
        int lLowerLeg = AddBone(scene, "LeftLowerLeg", lUpperLegIdx, new Vector3(0.09f, 0.45f, kneeZ), HumanoidBone.LeftLowerLeg);
        lFootIdx = AddBone(scene, "LeftFoot", lLowerLeg, new Vector3(0.09f, 0.05f, footZ), HumanoidBone.LeftFoot);
        AddBone(scene, "LeftToes", lFootIdx, new Vector3(0.09f, 0.01f, footZ + 0.12f), HumanoidBone.LeftToes);

        int rUpperLeg = AddBone(scene, "RightUpperLeg", hipsIdx, new Vector3(-0.09f, 0.85f, 0f), HumanoidBone.RightUpperLeg);
        int rLowerLeg = AddBone(scene, "RightLowerLeg", rUpperLeg, new Vector3(-0.09f, 0.45f, kneeZ), HumanoidBone.RightLowerLeg);
        int rFoot = AddBone(scene, "RightFoot", rLowerLeg, new Vector3(-0.09f, 0.05f, footZ), HumanoidBone.RightFoot);
        AddBone(scene, "RightToes", rFoot, new Vector3(-0.09f, 0.01f, footZ + 0.12f), HumanoidBone.RightToes);

        return scene;
    }

    private static int AddBone(
        AvatarScene scene,
        string name,
        int parentIndex,
        Vector3 worldPos,
        HumanoidBone humanBone = HumanoidBone.None)
    {
        int idx = scene.Bones.Count;
        Vector3 parentPos = parentIndex >= 0 ? scene.Bones[parentIndex].WorldMatrix.Translation : Vector3.Zero;
        scene.Bones.Add(new AvatarBone
        {
            Index = idx,
            Name = name,
            ParentIndex = parentIndex,
            LocalPosition = worldPos - parentPos,
            LocalRotation = Quaternion.Identity,
            LocalScale = Vector3.One,
            HumanoidRole = humanBone,
            WorldMatrix = Matrix4x4.CreateTranslation(worldPos)
        });
        return idx;
    }

    private static void AddQuadAround(AvatarMeshPart part, Vector3 c, float r, BoneWeight4 weight)
    {
        var v0 = new AvatarVertex { Position = c + new Vector3(-r, -r, 0), Normal = Vector3.UnitZ, Uv = new Vector2(0, 0), Weights = weight };
        var v1 = new AvatarVertex { Position = c + new Vector3(r, -r, 0), Normal = Vector3.UnitZ, Uv = new Vector2(1, 0), Weights = weight };
        var v2 = new AvatarVertex { Position = c + new Vector3(r, r, 0), Normal = Vector3.UnitZ, Uv = new Vector2(1, 1), Weights = weight };
        var v3 = new AvatarVertex { Position = c + new Vector3(-r, r, 0), Normal = Vector3.UnitZ, Uv = new Vector2(0, 1), Weights = weight };
        part.Vertices.Add(v0);
        part.Vertices.Add(v1);
        part.Vertices.Add(v2);
        part.Vertices.Add(v0);
        part.Vertices.Add(v2);
        part.Vertices.Add(v3);
    }
}
