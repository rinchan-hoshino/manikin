using System.Numerics;
using Manikin.Core.Compiler;
using Manikin.Core.Formats;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Xunit;

namespace Manikin.Tests;

public class ManikinV8MaterialsAndSleevesTests
{
    [Fact]
    public void UntexturedGlassMaterial_EmitsTranslucentAlphaWithoutDoubleMultiplication()
    {
        var scene = BuildMinimalHumanoidScene(out _, out _, out _, out _);

        // Simulate NYAHOLIC_Glasses.mat (Shader Forge/oy_Glass: _Incident_Color RGB + _BaseColor.a = 0.192, untextured)
        scene.Materials.Clear();
        scene.Materials.Add(new AvatarMaterial
        {
            Index = 0,
            Name = "NYAHOLIC_Glasses",
            BaseColor = new Vector4(0.734f, 0.701f, 0.830f, 0.192f),
            AlphaMode = MaterialAlphaMode.Translucent,
            AlphaCutoff = 0.5f,
            RenderQueue = 3000,
            HasExplicitUnityMaterial = true
        });
        // Explicit invisible _Dummy
        scene.Materials.Add(new AvatarMaterial
        {
            Index = 1,
            Name = "_Dummy",
            BaseColor = new Vector4(1f, 1f, 1f, 0f),
            AlphaMode = MaterialAlphaMode.Translucent,
            AlphaCutoff = 0.5f,
            RenderQueue = 3000,
            HasExplicitUnityMaterial = true
        });
        // Explicit Opaque Fur/TwoPass (100% opaque pixels + RenderQueue 3000 -> must stay Opaque, ZWrite On!)
        scene.Materials.Add(new AvatarMaterial
        {
            Index = 2,
            Name = "UsagisanRoomWearRe_Fur",
            BaseColor = Vector4.One,
            AlphaMode = MaterialAlphaMode.Opaque,
            AlphaCutoff = 0.5f,
            RenderQueue = 3000,
            HasExplicitUnityMaterial = true
        });
        // Low _Cutoff Cutout material (0.02f must NOT be clamped up to 0.5f)
        scene.Materials.Add(new AvatarMaterial
        {
            Index = 3,
            Name = "Eyelash_LowCutoff",
            BaseColor = Vector4.One,
            AlphaMode = MaterialAlphaMode.Cutout,
            ForceAlphaTest = true,
            AlphaCutoff = 0.02f,
            RenderQueue = 2450,
            HasExplicitUnityMaterial = true
        });

        // Verify preview material parity
        var previewMats = ManikinConverter.BuildPreviewMaterials(scene.Materials);
        Assert.Equal(MaterialAlphaMode.Translucent, previewMats[0].AlphaMode);
        Assert.Equal(0.192f, previewMats[0].BaseColor.W, 3);
        Assert.Equal(MaterialAlphaMode.Opaque, previewMats[2].AlphaMode);
        Assert.Equal(0.02f, previewMats[3].AlphaCutoff, 3);

        // Export materials via real ManikinConverter.ExportMaterialsToDirectory
        string tmpDir = Path.Combine(Path.GetTempPath(), "manikin_v8_mat_" + Guid.NewGuid().ToString("N"));
        try
        {
            var opts = new ConvertOptions
            {
                TargetSurvivor = SurvivorKind.Zoey,
                EnableAlphaTestCutout = true
            };
            var warnings = new List<string>();
            var bundle = ManikinConverter.ExportMaterialsToDirectory(scene.Materials, opts, scene.Name, tmpDir, warnings);

            // 1. Glasses: $translucent 1 + $alpha 0.192, AND fallback VTF has opaque alpha=255 (NO W * W double multiply!)
            string glassName = bundle.MaterialSafeNames[0];
            string glassVmt = File.ReadAllText(Path.Combine(tmpDir, $"{glassName}.vmt"));
            Assert.Contains("\"$translucent\" \"1\"", glassVmt);
            Assert.Contains("\"$alpha\" \"0.192\"", glassVmt);
            Assert.DoesNotContain("\"$alphatest\"", glassVmt);

            byte[] glassVtf = File.ReadAllBytes(Path.Combine(tmpDir, $"{glassName}.vtf"));
            // VTF v7.2 header (80 bytes) + mip chain; BGRA8888 uncompressed ends with top mip (16x16x4 = 1024 bytes)
            // Last 4 bytes of top mip are (B, G, R, A)
            byte vtfAlpha = glassVtf[^1];
            Assert.Equal((byte)255, vtfAlpha);

            // 2. _Dummy: stays Translucent with $alpha 0 (completely invisible, NOT bumped to 0.08 or solid white)
            string dummyVmt = File.ReadAllText(Path.Combine(tmpDir, $"{bundle.MaterialSafeNames[1]}.vmt"));
            Assert.Contains("\"$translucent\" \"1\"", dummyVmt);
            Assert.Contains("\"$alpha\" \"0\"", dummyVmt);

            // 3. Fur TwoPass classified Opaque: NO $translucent, NO $alphatest (preserves depth write!)
            string furVmt = File.ReadAllText(Path.Combine(tmpDir, $"{bundle.MaterialSafeNames[2]}.vmt"));
            Assert.DoesNotContain("\"$translucent\"", furVmt);
            Assert.DoesNotContain("\"$alphatest\"", furVmt);

            // 4. Low _Cutoff (0.02f): clamped to [0.05, 0.9] in v0.15.2 (NOT jumped to 0.5!)
            string lashVmt = File.ReadAllText(Path.Combine(tmpDir, $"{bundle.MaterialSafeNames[3]}.vmt"));
            Assert.Contains("\"$alphatest\" \"1\"", lashVmt);
            Assert.Contains("\"$alphatestreference\" \"0.05\"", lashVmt);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void UnityBridgeV8_GlassTwoPassFurCutoffAndParentConstraint_ContractVerification()
    {
        Assert.Equal(23, UnityAutoBakeService.ExpectedBridgeVersion);
        string code = UnityAutoBakeService.LoadEmbeddedBridgeScript();

        Assert.Contains("public const int BridgeVersion = 23;", code);
        Assert.Contains("ShaderUtil.GetPropertyCount", code);
        Assert.Contains("m_SavedProperties.m_Colors", code);
        Assert.Contains("_Incident_Color", code);
        Assert.Contains("FakeShadow", code);
        Assert.Contains("FurCutout", code);
        Assert.Contains("NormalizeCutoutThreshold", code);
        Assert.Contains("ParentConstraint", code);
    }

    [Fact]
    public void UnityAutoBakeService_BatchFailureLogAnalyzer_DetectsCompileErrorsAndLockMessages()
    {
        string csErrLog = """
            Refresh completed in 1.23 seconds.
            Assets/Editor/BrokenScript.cs(42,15): error CS1002: ; expected
            Scripts have compiler errors.
            Exiting batchmode successfully now!
            """;
        var (isCompile, summary) = UnityAutoBakeService.AnalyzeBatchFailureLogText(csErrLog);
        Assert.True(isCompile);
        Assert.NotNull(summary);
        Assert.Contains("error CS1002:", summary);

        string fallbackCompileLog = "Aborting batchmode due to failure:\nScripts have compiler errors.\n";
        var (isCompile2, summary2) = UnityAutoBakeService.AnalyzeBatchFailureLogText(fallbackCompileLog);
        Assert.True(isCompile2);
        Assert.Contains("Scripts have compiler errors", summary2);

        string lockLog = "Multiple Unity instances cannot open the same project.\n";
        var (isCompile3, summary3) = UnityAutoBakeService.AnalyzeBatchFailureLogText(lockLog);
        Assert.False(isCompile3);
        Assert.Contains("Multiple Unity instances cannot open the same project", summary3);
    }

    [Fact]
    public void CoLocatedSleeveSiblings_FoldIntoAPoseAndAttachToArmBones_WhileTorsoCardiganStaysOnSpine()
    {
        var scene = BuildMinimalHumanoidScene(
            out int lShoulder, out int lUpperArm, out int lLowerArm, out int chest);

        // Co-located sibling sleeve bones matching standard Booth avatar sleeve topology:
        // UpperArmSode_L is a sibling of LeftUpperArm under LeftShoulder (0.02mm offset!)
        Vector3 lUpperPos = scene.Bones[lUpperArm].WorldMatrix.Translation;
        Vector3 lLowerPos = scene.Bones[lLowerArm].WorldMatrix.Translation;
        Vector3 lHandPos = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.LeftHand).WorldMatrix.Translation;

        int upperArmSodeL = AddBone(scene, "UpperArmSode_L", lShoulder, lUpperPos + new Vector3(0.00002f, 0f, 0f));
        int lowerArmSodeL = AddBone(scene, "LowerArmSode_L", lUpperArm, lLowerPos + new Vector3(0.00003f, 0f, 0f));

        // Torso cardigan & sailor collar bones under Chest hanging downward (-Y): must NOT be mapped to UpperArm!
        Vector3 chestPos = scene.Bones[chest].WorldMatrix.Translation;
        int cardiganRoot = AddBone(scene, "CardiganRoot", chest, chestPos + new Vector3(0.09f, -0.02f, 0.04f));
        int cardiganHem = AddBone(scene, "CardiganA", cardiganRoot, chestPos + new Vector3(0.09f, -0.22f, 0.04f));
        int sailorCollarRoot = AddBone(scene, "SailorCollarRoot", chest, chestPos + new Vector3(0.05f, 0.02f, -0.05f));

        // Add sleeve mesh weighted to UpperArmSode_L and LowerArmSode_L extending along +X arm
        var sleevePart = new AvatarMeshPart { Name = "CardiganSleeves" };
        Vector3 upperMid = Vector3.Lerp(lUpperPos, lLowerPos, 0.55f);
        Vector3 lowerMid = Vector3.Lerp(lLowerPos, lHandPos, 0.55f);
        AddTri(sleevePart,
            upperMid + new Vector3(-0.04f, 0.02f, 0.03f),
            upperMid + new Vector3(0.04f, 0.02f, 0.03f),
            upperMid + new Vector3(0.00f, -0.03f, 0.03f),
            BoneWeight4.Single(upperArmSodeL));
        AddTri(sleevePart,
            lowerMid + new Vector3(-0.04f, 0.02f, 0.03f),
            lowerMid + new Vector3(0.04f, 0.02f, 0.03f),
            lowerMid + new Vector3(0.00f, -0.03f, 0.03f),
            BoneWeight4.Single(lowerArmSodeL));
        // Add cardigan torso & collar triangles hanging downward (-Y)
        AddTri(sleevePart,
            chestPos + new Vector3(0.08f, -0.10f, 0.06f),
            chestPos + new Vector3(0.11f, -0.10f, 0.06f),
            chestPos + new Vector3(0.09f, -0.25f, 0.06f),
            BoneWeight4.Single(cardiganRoot));
        AddTri(sleevePart,
            chestPos + new Vector3(0.08f, -0.22f, 0.06f),
            chestPos + new Vector3(0.11f, -0.22f, 0.06f),
            chestPos + new Vector3(0.09f, -0.35f, 0.06f),
            BoneWeight4.Single(cardiganHem));
        AddTri(sleevePart,
            chestPos + new Vector3(0.03f, -0.04f, -0.07f),
            chestPos + new Vector3(0.07f, -0.04f, -0.07f),
            chestPos + new Vector3(0.05f, -0.14f, -0.07f),
            BoneWeight4.Single(sailorCollarRoot));
        scene.MeshParts.Add(sleevePart);

        // 1. Verify BuildVirtualLimbDriverMap directly
        var roleToBone = scene.Bones
            .Where(b => b.HumanoidRole != HumanoidBone.None)
            .ToDictionary(b => b.HumanoidRole, b => b.Index);
        var virtualDrivers = AvatarRetargetPipeline.BuildVirtualLimbDriverMap(scene, roleToBone);

        Assert.True(virtualDrivers.TryGetValue(upperArmSodeL, out int upperDriver));
        Assert.Equal(lUpperArm, upperDriver);
        Assert.True(virtualDrivers.TryGetValue(lowerArmSodeL, out int lowerDriver));
        Assert.Equal(lLowerArm, lowerDriver);
        Assert.False(virtualDrivers.ContainsKey(cardiganRoot));
        Assert.False(virtualDrivers.ContainsKey(cardiganHem));
        Assert.False(virtualDrivers.ContainsKey(sailorCollarRoot));

        // 2. Full retarget: verify UpperArmSode_L & LowerArmSode_L swing down ~45° into A-pose
        var pipeline = new AvatarRetargetPipeline();
        var opts = new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey, MaxBoneCount = 124 };
        var retargeted = pipeline.Process(scene, opts);

        var rSleeve = retargeted.MeshParts.First(p => p.Name == "CardiganSleeves");
        var skel = retargeted.ProportionSkeleton;
        var boneByName = skel.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        var bipUpperL = boneByName["ValveBiped.Bip01_L_UpperArm"];
        var bipForearmL = boneByName["ValveBiped.Bip01_L_Forearm"];
        var bipClavicleL = boneByName["ValveBiped.Bip01_L_Clavicle"];

        // First triangle (UpperArmSode_L) must have folded DOWN (Z significantly below Bip01_L_UpperArm.Z!)
        Vector3 retUpperSleeveVert = rSleeve.Vertices[0].Position;
        Assert.True(retUpperSleeveVert.Z < bipUpperL.WorldPosition.Z - 2.0f,
            $"UpperArmSode_L sleeve stayed frozen in T-pose! vert.Z={retUpperSleeveVert.Z:F2}, upperArm.Z={bipUpperL.WorldPosition.Z:F2}");

        // Second triangle (LowerArmSode_L) must be near Forearm->Hand line (well below UpperArm.Z)
        Vector3 retLowerSleeveVert = rSleeve.Vertices[3].Position;
        Assert.True(retLowerSleeveVert.Z < bipForearmL.WorldPosition.Z - 2.0f,
            $"LowerArmSode_L sleeve stayed frozen! vert.Z={retLowerSleeveVert.Z:F2}, forearm.Z={bipForearmL.WorldPosition.Z:F2}");

        // 3. Verify ValveBiped skeleton parenting:
        // UpperArmSode_L must parent under Bip01_L_UpperArm (NOT Bip01_L_Clavicle!)
        // LowerArmSode_L must parent under Bip01_L_Forearm (NOT Bip01_L_UpperArm!)
        var sodeUpperBone = skel.First(b => b.Name.Contains("UpperArmSode_L", StringComparison.OrdinalIgnoreCase));
        var sodeLowerBone = skel.First(b => b.Name.Contains("LowerArmSode_L", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(bipUpperL.Id, sodeUpperBone.ParentId);
        Assert.NotEqual(bipClavicleL.Id, sodeUpperBone.ParentId);
        Assert.Equal(bipForearmL.Id, sodeLowerBone.ParentId);

        // CardiganRoot must remain on torso spine, NOT upper arm
        var cardiganBone = skel.First(b => b.Name.Contains("CardiganRoot", StringComparison.OrdinalIgnoreCase));
        Assert.NotEqual(bipUpperL.Id, cardiganBone.ParentId);
        Assert.NotEqual(bipForearmL.Id, cardiganBone.ParentId);

        // 4. Also verify bone-budget collapse routes UpperArmSode_L -> Bip01_L_UpperArm (not Clavicle!)
        var tightOpts = new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey, MaxBoneCount = 60 };
        var collapsedRetarget = pipeline.Process(scene, tightOpts);
        var cSkel = collapsedRetarget.ProportionSkeleton;
        var cByName = cSkel.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
        var cSleeve = collapsedRetarget.MeshParts.First(p => p.Name == "CardiganSleeves");
        Assert.Equal(cByName["ValveBiped.Bip01_L_UpperArm"].Id, cSleeve.Vertices[0].Bone0);
        Assert.Equal(cByName["ValveBiped.Bip01_L_Forearm"].Id, cSleeve.Vertices[3].Bone0);
    }

    [Fact]
    public void UnmergedParallelOutfitArmChainAndRotationConstraint_FoldCleanlyIntoAPose()
    {
        var scene = BuildMinimalHumanoidScene(
            out int lShoulder, out int lUpperArm, out int lLowerArm, out int chest);

        Vector3 lUpperPos = scene.Bones[lUpperArm].WorldMatrix.Translation;
        Vector3 lLowerPos = scene.Bones[lLowerArm].WorldMatrix.Translation;
        Vector3 lHandPos = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.LeftHand).WorldMatrix.Translation;

        // Unmerged jacket armature under Chest (Rule B)
        int outfitArmature = AddBone(scene, "JacketArmature", chest, scene.Bones[chest].WorldMatrix.Translation);
        int outfitUpperL = AddBone(scene, "JacketUpperArm_L", outfitArmature, lUpperPos + new Vector3(0.005f, 0.004f, 0.003f));
        int outfitLowerL = AddBone(scene, "JacketLowerArm_L", outfitUpperL, lLowerPos + new Vector3(0.005f, 0.004f, 0.003f));
        int outfitHandL = AddBone(scene, "JacketCuff_L", outfitLowerL, lHandPos + new Vector3(0.005f, 0.004f, 0.003f));

        // Non-co-located shoulder pad driven purely via RotationConstraint from LeftUpperArm (Stage 2)
        int padBone = AddBone(scene, "ShoulderPad_L", lShoulder, lUpperPos + new Vector3(0.00f, 0.06f, 0.00f));
        var rc = new RotationConstraintSpec
        {
            TargetBoneIndex = padBone,
            GlobalWeight = 1.0f,
            AffectsX = true,
            AffectsY = true,
            AffectsZ = true
        };
        rc.Sources.Add(new RotationConstraintSourceSpec(lUpperArm, 1.0f));
        scene.RotationConstraints.Add(rc);

        var outfitPart = new AvatarMeshPart { Name = "UnmergedJacket" };
        Vector3 uMid = Vector3.Lerp(lUpperPos, lLowerPos, 0.5f);
        AddTri(outfitPart,
            uMid + new Vector3(-0.03f, 0.02f, 0.02f),
            uMid + new Vector3(0.03f, 0.02f, 0.02f),
            uMid + new Vector3(0f, -0.02f, 0.02f),
            BoneWeight4.Single(outfitUpperL));
        // Pad tip vertex offset +X from pad pivot so rotating pad around pivot lowers its Z
        Vector3 padTip = scene.Bones[padBone].WorldMatrix.Translation + new Vector3(0.10f, 0f, 0f);
        AddTri(outfitPart,
            padTip + new Vector3(0f, 0.01f, 0.01f),
            padTip + new Vector3(0.02f, 0.01f, 0.01f),
            padTip + new Vector3(0.01f, -0.01f, 0.01f),
            BoneWeight4.Single(padBone));
        scene.MeshParts.Add(outfitPart);

        var roleToBone = scene.Bones
            .Where(b => b.HumanoidRole != HumanoidBone.None)
            .ToDictionary(b => b.HumanoidRole, b => b.Index);
        var virtualDrivers = AvatarRetargetPipeline.BuildVirtualLimbDriverMap(scene, roleToBone);
        Assert.Equal(lUpperArm, virtualDrivers[outfitUpperL]);
        Assert.Equal(lLowerArm, virtualDrivers[outfitLowerL]);
        Assert.False(virtualDrivers.ContainsKey(padBone)); // too far (6cm), driven by RotationConstraint instead

        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey });
        var byName = retargeted.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
        var rOutfit = retargeted.MeshParts.First(p => p.Name == "UnmergedJacket");

        // Unmerged jacket sleeve folded down cleanly
        Assert.True(rOutfit.Vertices[0].Position.Z < byName["ValveBiped.Bip01_L_UpperArm"].WorldPosition.Z - 2.0f);
        // RotationConstraint-driven pad rotated down with LeftUpperArm
        float padPivotZ = byName["ShoulderPad_L"].WorldPosition.Z;
        Assert.True(rOutfit.Vertices[3].Position.Z < padPivotZ - 1.5f,
            $"RotationConstraint pad did not rotate! tip.Z={rOutfit.Vertices[3].Position.Z:F2}, pivot.Z={padPivotZ:F2}");
    }

    private static AvatarScene BuildMinimalHumanoidScene(
        out int lShoulder, out int lUpperArm, out int lLowerArm, out int chest)
    {
        var scene = new AvatarScene { Name = "V8TestAvatar", OriginalUnitMeters = 1.0f };
        scene.Materials.Add(new AvatarMaterial { Index = 0, Name = "Body", BaseColor = Vector4.One });

        int hips = AddBone(scene, "Hips", -1, new(0f, 0.90f, 0f), HumanoidBone.Hips);
        int spine = AddBone(scene, "Spine", hips, new(0f, 1.02f, 0f), HumanoidBone.Spine);
        chest = AddBone(scene, "Chest", spine, new(0f, 1.18f, 0f), HumanoidBone.Chest);
        int neck = AddBone(scene, "Neck", chest, new(0f, 1.36f, 0f), HumanoidBone.Neck);
        int head = AddBone(scene, "Head", neck, new(0f, 1.44f, 0f), HumanoidBone.Head);

        // T-pose arms (+X left, -X right in RH Y-up meters)
        lShoulder = AddBone(scene, "Shoulder.L", chest, new(0.05f, 1.32f, 0f), HumanoidBone.LeftShoulder);
        lUpperArm = AddBone(scene, "UpperArm.L", lShoulder, new(0.14f, 1.32f, 0f), HumanoidBone.LeftUpperArm);
        lLowerArm = AddBone(scene, "LowerArm.L", lUpperArm, new(0.38f, 1.32f, 0f), HumanoidBone.LeftLowerArm);
        int lHand = AddBone(scene, "Hand.L", lLowerArm, new(0.60f, 1.32f, 0f), HumanoidBone.LeftHand);

        int rShoulder = AddBone(scene, "Shoulder.R", chest, new(-0.05f, 1.32f, 0f), HumanoidBone.RightShoulder);
        int rUpperArm = AddBone(scene, "UpperArm.R", rShoulder, new(-0.14f, 1.32f, 0f), HumanoidBone.RightUpperArm);
        int rLowerArm = AddBone(scene, "LowerArm.R", rUpperArm, new(-0.38f, 1.32f, 0f), HumanoidBone.RightLowerArm);
        int rHand = AddBone(scene, "Hand.R", rLowerArm, new(-0.60f, 1.32f, 0f), HumanoidBone.RightHand);

        int lThigh = AddBone(scene, "UpperLeg.L", hips, new(0.09f, 0.86f, 0f), HumanoidBone.LeftUpperLeg);
        int lCalf = AddBone(scene, "LowerLeg.L", lThigh, new(0.09f, 0.45f, 0f), HumanoidBone.LeftLowerLeg);
        int lFoot = AddBone(scene, "Foot.L", lCalf, new(0.09f, 0.06f, 0f), HumanoidBone.LeftFoot);

        int rThigh = AddBone(scene, "UpperLeg.R", hips, new(-0.09f, 0.86f, 0f), HumanoidBone.RightUpperLeg);
        int rCalf = AddBone(scene, "LowerLeg.R", rThigh, new(-0.09f, 0.45f, 0f), HumanoidBone.RightLowerLeg);
        int rFoot = AddBone(scene, "Foot.R", rCalf, new(-0.09f, 0.06f, 0f), HumanoidBone.RightFoot);

        var body = new AvatarMeshPart { Name = "Body" };
        // Grounding feet, head, torso, and arms so mesh envelope encompasses full avatar
        AddTri(body, new(0.06f, 0f, 0.02f), new(0.12f, 0f, 0.02f), new(0.09f, 0.08f, -0.02f), BoneWeight4.Single(lFoot));
        AddTri(body, new(-0.12f, 0f, 0.02f), new(-0.06f, 0f, 0.02f), new(-0.09f, 0.08f, -0.02f), BoneWeight4.Single(rFoot));
        AddTri(body, new(-0.08f, 1.44f, 0.06f), new(0.08f, 1.44f, 0.06f), new(0f, 1.62f, 0f), BoneWeight4.Single(head));
        AddTri(body, new(-0.15f, 0.90f, 0.05f), new(0.15f, 0.90f, 0.05f), new(0f, 1.35f, 0.05f), BoneWeight4.Single(chest));
        AddTri(body, new(0.14f, 1.30f, 0.02f), new(0.60f, 1.30f, 0.02f), new(0.38f, 1.36f, 0.02f), BoneWeight4.Single(lHand));
        AddTri(body, new(-0.60f, 1.30f, 0.02f), new(-0.14f, 1.30f, 0.02f), new(-0.38f, 1.36f, 0.02f), BoneWeight4.Single(rHand));
        scene.MeshParts.Add(body);

        return scene;
    }

    private static int AddBone(
        AvatarScene scene,
        string name,
        int parentIndex,
        Vector3 worldPos,
        HumanoidBone role = HumanoidBone.None)
    {
        int idx = scene.Bones.Count;
        Vector3 localPos = parentIndex >= 0 ? worldPos - scene.Bones[parentIndex].WorldMatrix.Translation : worldPos;
        scene.Bones.Add(new AvatarBone
        {
            Index = idx,
            ParentIndex = parentIndex,
            Name = name,
            HumanoidRole = role,
            LocalPosition = localPos,
            LocalRotation = Quaternion.Identity,
            LocalScale = Vector3.One,
            WorldMatrix = Matrix4x4.CreateTranslation(worldPos)
        });
        return idx;
    }

    private static void AddTri(AvatarMeshPart part, Vector3 a, Vector3 b, Vector3 c, BoneWeight4 w)
    {
        int start = part.Vertices.Count;
        part.Vertices.Add(new AvatarVertex { Position = a, Normal = Vector3.UnitZ, Uv = new(0f, 0f), Weights = w });
        part.Vertices.Add(new AvatarVertex { Position = b, Normal = Vector3.UnitZ, Uv = new(1f, 0f), Weights = w });
        part.Vertices.Add(new AvatarVertex { Position = c, Normal = Vector3.UnitZ, Uv = new(0.5f, 1f), Weights = w });
        part.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = start, VertexCount = 3 });
    }
}
