using System.Diagnostics;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Manikin.Core.Compiler;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Xunit;

namespace Manikin.Tests;

public sealed class BakedBundleAndMaterialTests
{
    [Fact]
    public void ManikinBakedImporter_V1Compatibility_EndToEndImportAndRetarget()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_baked_v1_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string bundlePath = Path.Combine(tmpDir, "KisaragiBaked.manikin.zip");

        try
        {
            byte[] texBytes = BuildSolidTga(240, 120, 180, 255);
            WriteMinimalV1Bundle(bundlePath, "KisaragiBaked", texBytes);

            var converter = new ManikinConverter();
            var scene = converter.LoadScene(bundlePath);

            Assert.Equal("KisaragiBaked", scene.Name);
            Assert.Equal("VRCSDK 角色预处理", scene.SourceFormat);
            Assert.Equal(12, scene.Bones.Count);
            Assert.True(scene.Bones[5].IsSpringBone);
            Assert.Equal(HumanoidBone.LeftUpperArm, scene.Bones[6].HumanoidRole);
            Assert.InRange(scene.Bones[6].WorldMatrix.Translation.X, 0.149f, 0.151f);

            var part = Assert.Single(scene.MeshParts);
            Assert.Equal("Body", part.Name);
            Assert.Equal(3, part.Vertices.Count);
            var bs = Assert.Single(part.BlendShapes);
            Assert.Equal("Smile", bs.Name);
            Assert.Equal(50f, bs.AppliedWeight);
            Assert.Equal(2, bs.VertexIndices[0]);

            var preview = converter.PreparePreview(scene, new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey, MatchReferenceHeight = true });
            Assert.Equal(1, preview.TotalTriangles);
            Assert.True(preview.FinalBoneCount <= 128);
            Assert.True(preview.AutoHeightScaleApplied > 0.9f);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void ManikinBakedImporter_V2FullMetadata_DrivesAlphaCutoffPhysBonesLegCollidersAndUlnaConstraint()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_baked_v2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string bundlePath = Path.Combine(tmpDir, "V2Avatar.manikin.zip");

        try
        {
            byte[] texBytes = BuildSolidTga(250, 200, 220, 255);
            WriteV2FullMetadataBundle(bundlePath, texBytes);

            var converter = new ManikinConverter();
            var scene = converter.LoadScene(bundlePath);

            // 1. Verify v2 material metadata (AlphaCutoff & AlphaMode)
            Assert.Equal(2, scene.Materials.Count);
            Assert.Equal(MaterialAlphaMode.Cutout, scene.Materials[0].AlphaMode);
            Assert.Equal(0.62f, scene.Materials[0].AlphaCutoff, 3);
            Assert.Equal(MaterialAlphaMode.Translucent, scene.Materials[1].AlphaMode);

            string cutoutVmt = VmtGenerator.GenerateAnimeCharacterVmt(
                "models/survivors/manikin/v2",
                "lace",
                enableAlphaTest: true,
                alphaTestReference: scene.Materials[0].AlphaCutoff);
            Assert.Contains("\"$alphatest\" \"1\"", cutoutVmt);
            Assert.Contains("\"$alphatestreference\" \"0.62\"", cutoutVmt);

            string glassVmt = VmtGenerator.GenerateAnimeCharacterVmt(
                "models/survivors/manikin/v2",
                "glass",
                enableAlphaTest: false,
                forceTranslucent: true);
            Assert.Contains("\"$translucent\" \"1\"", glassVmt);
            Assert.DoesNotContain("\"$alphatest\"", glassVmt);

            // 2. Verify v2 PhysBoneChains + ignoreBoneIndices + immobile + PhysBoneColliders + RotationConstraints imported
            Assert.Equal(3, scene.PhysBones.Count);
            Assert.Single(scene.PhysBoneColliders);
            Assert.Equal(HumanoidBone.LeftUpperLeg, scene.PhysBoneColliders[0].HumanBone);
            Assert.Single(scene.RotationConstraints);
            Assert.Equal(0.75f, scene.RotationConstraints[0].Sources[0].Weight, 3);

            // 3. Run retarget pipeline + QC generator and verify exact consumption
            var pipeline = new AvatarRetargetPipeline();
            var options = new ConvertOptions
            {
                TargetSurvivor = SurvivorKind.Zoey,
                MatchReferenceHeight = false,
                EnableJiggleBones = true,
                JiggleConeAngleDeg = 20f,
                SkirtThighBlend = true
            };
            var retargeted = pipeline.Process(scene, options);

            // 3a. RotationConstraint drives L_ForearmTwist -> ValveBiped.Bip01_L_Ulna directly (NOT kept as aux bone)
            Assert.DoesNotContain(retargeted.ProportionSkeleton, b => b.Name.Contains("ForearmTwist", StringComparison.OrdinalIgnoreCase));
            var lUlna = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_L_Ulna");
            Assert.NotNull(lUlna);

            // 3b. Active Skirt_F chain with LeftUpperLeg collider -> IsJiggleBone + IsSkirtBone + smooth symmetric angle limit (no outward-only hard wall)
            var skirtBone = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("Skirt_F", StringComparison.OrdinalIgnoreCase));
            Assert.True(skirtBone.IsJiggleBone);
            Assert.True(skirtBone.IsSkirtBone);
            Assert.True(skirtBone.HasPhysBoneSpec);
            Assert.InRange(skirtBone.PhysBoneAngleLimitDeg, 12f, 30.1f);

            // 3c. Ignored child under Skirt_F (Skirt_IgnoredTip) -> strictly rigid (NOT jigglebone)
            var ignoredTip = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("Skirt_IgnoredTip", StringComparison.OrdinalIgnoreCase));
            Assert.False(ignoredTip.IsJiggleBone);

            // 3d. High-Immobile active chain (RigidCollar, Immobile=0.99) -> v0.15.2 keeps it active with high stiffness/damping
            var rigidCollar = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("RigidCollar", StringComparison.OrdinalIgnoreCase));
            Assert.True(rigidCollar.IsJiggleBone);
            Assert.True(rigidCollar.HasPhysBoneSpec);
            Assert.True(rigidCollar.PhysBoneStiffness >= 100f, $"High immobile chain should map to high stiffness, got {rigidCollar.PhysBoneStiffness}");

            // 3e. Unlisted aux bone (UnlistedRibbon, even if isSpringBone=true in legacy field) -> strictly rigid when v2 PhysBones exist
            var unlistedRibbon = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("UnlistedRibbon", StringComparison.OrdinalIgnoreCase));
            Assert.False(unlistedRibbon.IsJiggleBone);

            // 3f. Active Polar hair chain (Hair_Back) -> smooth angle & yaw limits (v0.15.0 allows up to 35 deg)
            var hairBack = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("Hair_Back", StringComparison.OrdinalIgnoreCase));
            Assert.True(hairBack.IsJiggleBone);
            Assert.True(hairBack.HasPhysBoneSpec);
            Assert.InRange(hairBack.PhysBoneAngleLimitDeg, 16f, 35.1f);
            Assert.InRange(hairBack.PhysBoneYawLimitDeg, 10f, 18.1f);

            // 3g. Verify QC output carries exact symmetric PhysBone constraints and excludes ignored/immobile/unlisted bones
            var smdManifest = new SmdExportManifest();
            smdManifest.AlwaysVisibleChunks.Add("body_part0.smd");
            var (qcText, jiggleCount) = QcGenerator.BuildSurvivorQcText(
                retargeted, smdManifest, options, "models/survivors/manikin/v2", "declare_teenangst.qci");

            Assert.Equal(3, jiggleCount); // Skirt_F, Hair_Back, and high-stiffness active RigidCollar
            Assert.Contains($"$JiggleBone \"{skirtBone.Name}\"", qcText);
            Assert.DoesNotContain("pitch_constraint 0 ", qcText);
            Assert.Contains($"$JiggleBone \"{hairBack.Name}\"", qcText);
            Assert.Contains("angle_constraint", qcText);
            Assert.Contains("yaw_constraint -", qcText);
            Assert.DoesNotContain($"$JiggleBone \"{ignoredTip.Name}\"", qcText);
            Assert.Contains($"$JiggleBone \"{rigidCollar.Name}\"", qcText);
            Assert.DoesNotContain($"$JiggleBone \"{unlistedRibbon.Name}\"", qcText);

            // 3h. Skirt vertices driven by custom Skirt_F jiggle bone preserve their original PhysBone weights
            // (v0.10.0 forbids stealing custom/jiggle bone weights onto Thigh).
            var skirtPart = retargeted.MeshParts.Single(p => p.Name == "Skirt");
            Assert.True(skirtPart.Vertices.Any(v => v.Bone0 == skirtBone.Id || v.Bone1 == skirtBone.Id || v.Bone2 == skirtBone.Id),
                "Skirt vertices must preserve their Skirt_F PhysBone weights without being hijacked onto Thigh.");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void InstallUnityBakedExporterBridge_CopiesV2ScriptToAssetsEditor()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_bridge_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tmpDir, "Assets"));
        Directory.CreateDirectory(Path.Combine(tmpDir, "ProjectSettings"));

        try
        {
            string installed = ManikinConverter.InstallUnityBakedExporterBridge(tmpDir);
            Assert.True(File.Exists(installed));
            Assert.EndsWith(Path.Combine("Assets", "Editor", "ManikinBakedExporter.cs"), installed);
            string code = File.ReadAllText(installed);
            Assert.Contains("Tools/Manikin/Export Baked Avatar (.manikin)", code);
            Assert.Contains("nadena.dev.ndmf.AvatarProcessor", code);
            Assert.Contains("ManikinBridge", code);
            Assert.Contains("physBones", code);
            Assert.Contains("rotationConstraints", code);

            // Idempotent check
            Assert.False(UnityAutoBakeService.EnsureBridgeScriptInstalled(tmpDir));

            // Stale v10 script upgrade check -> must overwrite with v20
            File.WriteAllText(installed, code.Replace("BridgeVersion = 23;", "BridgeVersion = 10;", StringComparison.Ordinal));
            Assert.True(UnityAutoBakeService.EnsureBridgeScriptInstalled(tmpDir));
            string upgraded = File.ReadAllText(installed);
            Assert.Contains("public const int BridgeVersion = 23;", upgraded);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void UnityBridgeV7_StrictPreprocessAntiCullingAndLilToonAlpha_ContractVerification()
    {
        Assert.Equal(23, UnityAutoBakeService.ExpectedBridgeVersion);

        string code = UnityAutoBakeService.LoadEmbeddedBridgeScript();
        Assert.Contains("public const int BridgeVersion = 23;", code);
        Assert.DoesNotContain("ApplyLightweightModularAvatarFallback", code, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveMaObjectReferenceTransform", code, StringComparison.Ordinal);
        Assert.DoesNotContain("UnpackPrefabInstances", code, StringComparison.Ordinal);

        // Must preserve official VRCSDK "(Clone)" semantics, run OnPostprocessAvatar cleanup,
        // pair BakeMesh(baked, useScale) with smr.transform.localToWorldMatrix,
        // skip unassigned-material / degenerate AntiCulling dummy meshes,
        // and classify lilToonTransparent via shader name + _DstBlend + baked pixel alpha histogram.
        Assert.Contains("effectiveSource.name + \"(Clone)\"", code, StringComparison.Ordinal);
        Assert.Contains("OnPostprocessAvatar", code, StringComparison.Ordinal);
        Assert.Contains("smr.BakeMesh(baked, useScale);", code, StringComparison.Ordinal);
        Assert.Contains("smr.transform.localToWorldMatrix", code, StringComparison.Ordinal);
        Assert.Contains("VRCSDK OnPreprocessAvatar reported build failure", code, StringComparison.Ordinal);
        Assert.Contains("ResolveEffectiveSkinBone", code, StringComparison.Ordinal);
        Assert.Contains("if (mat == null) continue;", code, StringComparison.Ordinal);
        Assert.Contains("cx * cx + cy * cy + cz * cz <= 1e-20", code, StringComparison.Ordinal);
        Assert.Contains("_DstBlend", code, StringComparison.Ordinal);
        Assert.Contains("pixels[i].a = 1f;", code, StringComparison.Ordinal);
    }

    [Fact]
    public void AntiCullingZeroMaterialDegenerateDummyMesh_DoesNotFloatAvatarOffGround()
    {
        var scene = new AvatarScene
        {
            Name = "AntiCullingTestAvatar",
            SourceFormat = "NDMF Baked"
        };

        int AddBone(string name, int parent, Vector3 pos, HumanoidBone role)
        {
            int idx = scene.Bones.Count;
            scene.Bones.Add(new AvatarBone
            {
                Index = idx,
                ParentIndex = parent,
                Name = name,
                LocalPosition = parent >= 0 ? pos - scene.Bones[parent].WorldMatrix.Translation : pos,
                WorldMatrix = Matrix4x4.CreateTranslation(pos),
                HumanoidRole = role
            });
            return idx;
        }

        int hips = AddBone("Hips", -1, new Vector3(0f, 0.72f, 0f), HumanoidBone.Hips);
        int spine = AddBone("Spine", hips, new Vector3(0f, 0.82f, 0f), HumanoidBone.Spine);
        int chest = AddBone("Chest", spine, new Vector3(0f, 0.94f, 0f), HumanoidBone.Chest);
        int neck = AddBone("Neck", chest, new Vector3(0f, 1.04f, 0f), HumanoidBone.Neck);
        int head = AddBone("Head", neck, new Vector3(0f, 1.12f, 0f), HumanoidBone.Head);
        int lUa = AddBone("LeftUpperArm", chest, new Vector3(0.11f, 0.98f, 0f), HumanoidBone.LeftUpperArm);
        int lLa = AddBone("LeftLowerArm", lUa, new Vector3(0.28f, 0.98f, 0f), HumanoidBone.LeftLowerArm);
        int lHa = AddBone("LeftHand", lLa, new Vector3(0.45f, 0.98f, 0f), HumanoidBone.LeftHand);
        int rUa = AddBone("RightUpperArm", chest, new Vector3(-0.11f, 0.98f, 0f), HumanoidBone.RightUpperArm);
        int rLa = AddBone("RightLowerArm", rUa, new Vector3(-0.28f, 0.98f, 0f), HumanoidBone.RightLowerArm);
        int rHa = AddBone("RightHand", rLa, new Vector3(-0.45f, 0.98f, 0f), HumanoidBone.RightHand);
        int lUl = AddBone("LeftUpperLeg", hips, new Vector3(0.07f, 0.68f, 0f), HumanoidBone.LeftUpperLeg);
        int lLl = AddBone("LeftLowerLeg", lUl, new Vector3(0.07f, 0.35f, 0f), HumanoidBone.LeftLowerLeg);
        int lFt = AddBone("LeftFoot", lLl, new Vector3(0.07f, 0.04f, 0.01f), HumanoidBone.LeftFoot);
        int rUl = AddBone("RightUpperLeg", hips, new Vector3(-0.07f, 0.68f, 0f), HumanoidBone.RightUpperLeg);
        int rLl = AddBone("RightLowerLeg", rUl, new Vector3(-0.07f, 0.35f, 0f), HumanoidBone.RightLowerLeg);
        int rFt = AddBone("RightFoot", rLl, new Vector3(-0.07f, 0.04f, 0.01f), HumanoidBone.RightFoot);

        scene.Materials.Add(new AvatarMaterial
        {
            Index = 0,
            Name = "Outfit",
            AlphaMode = MaterialAlphaMode.Opaque,
            HasExplicitUnityMaterial = true
        });

        // Real boot triangle touching Y = 0.00m
        var boots = new AvatarMeshPart { Name = "Boots", DefaultActive = true };
        boots.Vertices.Add(new AvatarVertex { Position = new Vector3(0.04f, 0.0f, 0.05f), Normal = Vector3.UnitY, Weights = BoneWeight4.Single(lFt) });
        boots.Vertices.Add(new AvatarVertex { Position = new Vector3(0.10f, 0.0f, 0.05f), Normal = Vector3.UnitY, Weights = BoneWeight4.Single(lFt) });
        boots.Vertices.Add(new AvatarVertex { Position = new Vector3(0.07f, 0.0f, -0.05f), Normal = Vector3.UnitY, Weights = BoneWeight4.Single(lFt) });
        boots.Vertices.Add(new AvatarVertex { Position = new Vector3(-0.04f, 0.0f, 0.05f), Normal = Vector3.UnitY, Weights = BoneWeight4.Single(rFt) });
        boots.Vertices.Add(new AvatarVertex { Position = new Vector3(-0.10f, 0.0f, 0.05f), Normal = Vector3.UnitY, Weights = BoneWeight4.Single(rFt) });
        boots.Vertices.Add(new AvatarVertex { Position = new Vector3(-0.07f, 0.0f, -0.05f), Normal = Vector3.UnitY, Weights = BoneWeight4.Single(rFt) });
        boots.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = 6 });
        scene.MeshParts.Add(boots);

        // Degenerate zero-material AntiCulling dummy sitting at Y = -0.304m (just like real VRChat avatars)
        var antiCulling = new AvatarMeshPart { Name = "AntiCulling", DefaultActive = true };
        for (int i = 0; i < 6; i++)
        {
            antiCulling.Vertices.Add(new AvatarVertex
            {
                Position = new Vector3(-0.111f, -0.304f, 0.026f),
                Normal = Vector3.UnitY,
                Weights = BoneWeight4.Single(hips)
            });
        }
        antiCulling.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = -1, StartVertex = 0, VertexCount = 6 });
        scene.MeshParts.Add(antiCulling);

        var pipeline = new AvatarRetargetPipeline();
        var options = new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey, MatchReferenceHeight = true };
        var retargeted = pipeline.Process(scene, options);
        var ctx = pipeline.BuildCompiledContext(scene, options);

        // Ground shift must be ~0 inches (real boots at Y=0), NOT +14 inches caused by AntiCulling at Y=-0.304m!
        Assert.InRange(retargeted.AutoGroundOffsetInches, -1.5f, 1.5f);
        Assert.InRange(ctx.AutoGroundOffsetInches, -1.5f, 1.5f);
        // Height scale must match head at 1.12m (44.1 in) -> Zoey head (~66 in) => ~1.5x, NOT shrunken by -0.304m!
        Assert.InRange(ctx.AutoUniformScale, 1.35f, 1.65f);
        Assert.InRange(retargeted.AutoHeightScaleApplied, 1.35f, 1.65f);
    }

    [Fact]
    public void ModularAvatarScaledChibiCardigan_WithScaleProxyNodes_PreservesSnugHoodSleevesSpineAndUlna()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_chibi_ma_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string bundlePath = Path.Combine(tmpDir, "ChocolatCardigan.manikin.zip");

        try
        {
            byte[] texBytes = CreateTinyValidPng(180, 215, 255, 255);
            WriteChibiScaledCardiganBundle(bundlePath, texBytes);

            var converter = new ManikinConverter();
            var scene = converter.LoadScene(bundlePath);

            var options = new ConvertOptions
            {
                TargetSurvivor = SurvivorKind.Zoey,
                MatchReferenceHeight = true,
                EnableJiggleBones = true
            };

            var pipeline = new AvatarRetargetPipeline();
            var retargeted = pipeline.Process(scene, options);

            // 1. Zero "ScaleProxy" leaf nodes should leak into Source Engine's proportion skeleton
            Assert.DoesNotContain(retargeted.ProportionSkeleton, b => b.Name.Contains("ScaleProxy", StringComparison.OrdinalIgnoreCase));

            var headBone = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_Head1");
            var lUpperArm = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_L_UpperArm");
            var lForearm = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_L_Forearm");
            var lUlna = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_L_Ulna");
            var spine1 = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_Spine1");
            var spine2 = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_Spine2");

            var bodyPart = retargeted.MeshParts.Single(p => p.Name == "Body");
            var cardiganPart = retargeted.MeshParts.Single(p => p.Name == "Cardigan");

            // 2. Cat-ear cardigan hood top must sit snugly near Head (NOT 1.28x floating high above!)
            float maxCardiganZ = cardiganPart.Vertices.Max(v => v.Position.Z);
            float bodyMaxZ = bodyPart.Vertices.Max(v => v.Position.Z);
            Assert.InRange(maxCardiganZ - bodyMaxZ, 0.5f, 8.5f);
            Assert.InRange(maxCardiganZ - headBone.WorldPosition.Z, 2.0f, 14.0f);

            // 3. Cardigan sleeves must fold down cleanly into L4D2 A-pose alongside the body's arms
            //    (shoulder X envelope stays tight, cuff drops well below shoulder Z).
            float maxCardiganAbsX = cardiganPart.Vertices.Max(v => MathF.Abs(v.Position.X));
            float shoulderRefAbsX = MathF.Abs(lUpperArm.WorldPosition.X);
            Assert.True(
                maxCardiganAbsX < shoulderRefAbsX + 12.0f,
                $"Cardigan sleeve swung out too wide (max |X|={maxCardiganAbsX:F2}, shoulder |X|={shoulderRefAbsX:F2}).");

            // Sleeve cuff vertices (originally at wrist X=-0.36m, Y=0.72m in T-pose) must fold downward below Z < lUpperArm.Z - 10"
            float minSleeveZ = cardiganPart.Vertices
                .Where(v => v.Bone0 == lForearm.Id || v.Bone0 == lUlna.Id || v.Bone1 == lUlna.Id)
                .Min(v => v.Position.Z);
            Assert.True(
                minSleeveZ < lUpperArm.WorldPosition.Z - 10.0f,
                $"Cardigan sleeve cuff did not fold down into A-pose (minSleeveZ={minSleeveZ:F2}, shoulderZ={lUpperArm.WorldPosition.Z:F2}).");

            // 4. LeftLowerArm/ScaleProxy at t=0 must NOT be misidentified as L_Ulna:
            //    proximal elbow sleeve keeps majority L_Forearm weight while distal cuff receives L_Ulna twist split,
            //    and Chest/ScaleProxy torso vertices receive Bernstein Spine1/Spine2 subdivision.
            bool hasForearmWeight = cardiganPart.Vertices.Any(v =>
                (v.Bone0 == lForearm.Id && v.Weight0 > 0.6f));
            bool hasDistalUlnaSplit = cardiganPart.Vertices.Any(v =>
                (v.Bone0 == lUlna.Id && v.Weight0 > 0.2f) || (v.Bone1 == lUlna.Id && v.Weight1 > 0.2f));
            bool hasSpineSubdivision = cardiganPart.Vertices.Any(v =>
                v.Bone0 == spine1.Id || v.Bone1 == spine1.Id || v.Bone0 == spine2.Id || v.Bone1 == spine2.Id);

            Assert.True(hasForearmWeight, "Proximal sleeve weighted to LeftLowerArm/ScaleProxy must retain Bip01_L_Forearm weight.");
            Assert.True(hasDistalUlnaSplit, "Distal sleeve weighted to LeftLowerArm/ScaleProxy must receive Bip01_L_Ulna twist split.");
            Assert.True(hasSpineSubdivision, "Torso cardigan weighted to Chest/ScaleProxy must receive Bernstein Spine1/Spine2 subdivision.");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void UnityAutoBakeService_ProjectDiscoveryVersionParsingAndCustomEditorPath()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_unity_disc_{Guid.NewGuid():N}");
        string assetsDir = Path.Combine(tmpDir, "Assets");
        string settingsDir = Path.Combine(tmpDir, "ProjectSettings");
        Directory.CreateDirectory(assetsDir);
        Directory.CreateDirectory(settingsDir);
        string fakeUnity = Path.Combine(tmpDir, "FakeUnity.exe");
        File.WriteAllText(fakeUnity, "dummy");
        File.WriteAllText(
            Path.Combine(settingsDir, "ProjectVersion.txt"),
            "m_EditorVersion: 2022.3.22f1\nm_EditorVersionWithRevision: 2022.3.22f1 (887be4894c44)\n");

        try
        {
            Assert.True(UnityAutoBakeService.IsUnityProjectDirectory(tmpDir));
            Assert.True(UnityAutoBakeService.IsUnityProjectDirectory(assetsDir));
            Assert.Equal(Path.GetFullPath(tmpDir), UnityAutoBakeService.ResolveUnityProjectRoot(assetsDir));
            Assert.Null(UnityAutoBakeService.ResolveUnityProjectRoot(Path.GetTempPath()));

            Assert.Equal("2022.3.22f1", UnityAutoBakeService.ReadProjectUnityVersion(tmpDir));
            Assert.Equal(fakeUnity, UnityAutoBakeService.FindUnityEditorExecutable("2022.3.22f1", customUnityExePath: fakeUnity));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task UnityAutoBakeService_ResidentEditorIpc_ListsAvatarsAndImportsBakedScene()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_unity_ipc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tmpDir, "Assets", "Editor"));
        Directory.CreateDirectory(Path.Combine(tmpDir, "ProjectSettings"));
        string bridgeDir = Path.Combine(tmpDir, "Temp", "ManikinBridge");
        Directory.CreateDirectory(bridgeDir);

        try
        {
            // Pre-install identical v2 bridge script so service doesn't wait for recompile
            UnityAutoBakeService.EnsureBridgeScriptInstalled(tmpDir);

            // Simulate running Unity Editor with Temp/UnityLockfile + bridge_ready.txt (current PID alive)
            File.WriteAllText(Path.Combine(tmpDir, "Temp", "UnityLockfile"), "");
            File.WriteAllText(
                Path.Combine(bridgeDir, "bridge_ready.txt"),
                $"BridgeVersion={UnityAutoBakeService.ExpectedBridgeVersion}\nPid={Environment.ProcessId}\n");

            string reqPath = Path.Combine(bridgeDir, "request.json");
            string respPath = Path.Combine(bridgeDir, "response.json");
            byte[] texBytes = BuildSolidTga(220, 180, 240, 255);

            // Background mock Unity Editor IPC responder
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var mockEditorTask = Task.Run(async () =>
            {
                string? lastHandledId = null;
                while (!cts.IsCancellationRequested)
                {
                    if (File.Exists(reqPath))
                    {
                        try
                        {
                            string raw = File.ReadAllText(reqPath, Encoding.UTF8);
                            using var doc = JsonDocument.Parse(raw);
                            var root = doc.RootElement;
                            string id = root.GetProperty("requestId").GetString() ?? "";
                            string action = root.GetProperty("action").GetString() ?? "";
                            if (id != lastHandledId && !string.IsNullOrEmpty(id))
                            {
                                lastHandledId = id;
                                if (action == "list_avatars")
                                {
                                    string resp = $$"""
                                    {
                                      "requestId": "{{id}}",
                                      "ok": true,
                                      "avatars": [
                                        {"name": "Mio_Winter", "sourceType": "Scene", "assetPath": "Assets/Winter.unity", "hierarchyPath": "Mio_Winter", "isActiveScene": false},
                                        {"name": "Mio_Default", "sourceType": "Scene", "assetPath": "Assets/Main.unity", "hierarchyPath": "Mio_Default", "isActiveScene": true},
                                        {"name": "Stale_Prefab", "sourceType": "Prefab", "assetPath": "Assets/Prefabs/Stale.prefab", "hierarchyPath": "", "isActiveScene": false}
                                      ]
                                    }
                                    """;
                                    File.WriteAllText(respPath, resp, new UTF8Encoding(false));
                                }
                                else if (action == "export_avatar")
                                {
                                    string outPath = root.GetProperty("outputPath").GetString()!;
                                    Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                                    WriteMinimalV1Bundle(outPath, "Mio_Winter", texBytes);
                                    string escapedOut = outPath.Replace("\\", "\\\\");
                                    string resp = $$"""
                                    {
                                      "requestId": "{{id}}",
                                      "ok": true,
                                      "avatarName": "Mio_Winter",
                                      "outputPath": "{{escapedOut}}"
                                    }
                                    """;
                                    File.WriteAllText(respPath, resp, new UTF8Encoding(false));
                                }
                            }
                        }
                        catch { }
                    }
                    await Task.Delay(30, cts.Token).ConfigureAwait(false);
                }
            }, cts.Token);

            var service = new UnityAutoBakeService();
            var progressLog = new List<string>();
            var progress = new Progress<string>(msg => { lock (progressLog) { progressLog.Add(msg); } });

            var scene = service.ImportUnityProject(tmpDir, entryId: "Mio_Winter", progress: progress, ct: cts.Token);
            cts.Cancel();
            try { await mockEditorTask; } catch (OperationCanceledException) { }

            Assert.Equal("Mio_Winter", scene.Name);
            Assert.Equal(tmpDir, scene.SourcePath);
            Assert.Equal(2, scene.AvailableEntries.Count);
            Assert.Equal("Scene|Assets/Main.unity|Mio_Default", scene.AvailableEntries[0].Id);
            Assert.Equal("Scene|Assets/Winter.unity|Mio_Winter", scene.AvailableEntries[1].Id);
            Assert.Equal("Scene|Assets/Winter.unity|Mio_Winter", scene.SelectedEntryId);
            Assert.Contains(scene.Diagnostics, d => d.Contains("Running Editor IPC", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    internal static byte[] CreateTinyValidPng(byte r, byte g, byte b, byte a)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        static void WriteChunk(Stream s, string type, byte[] data)
        {
            Span<byte> lenBytes = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(lenBytes, (uint)data.Length);
            s.Write(lenBytes);
            byte[] typeBytes = Encoding.ASCII.GetBytes(type);
            s.Write(typeBytes);
            s.Write(data);

            byte[] crcInput = new byte[4 + data.Length];
            Buffer.BlockCopy(typeBytes, 0, crcInput, 0, 4);
            Buffer.BlockCopy(data, 0, crcInput, 4, data.Length);
            uint crc = Core.Formats.VpkWriter.ComputeCrc32(crcInput);
            Span<byte> crcBytes = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
            s.Write(crcBytes);
        }

        byte[] ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), 2);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), 2);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(ms, "IHDR", ihdr);

        byte[] raw = new byte[18];
        for (int row = 0; row < 2; row++)
        {
            int o = row * 9;
            raw[o] = 0;
            for (int col = 0; col < 2; col++)
            {
                int po = o + 1 + col * 4;
                raw[po] = r;
                raw[po + 1] = g;
                raw[po + 2] = b;
                raw[po + 3] = a;
            }
        }

        byte[] idat;
        using (var zms = new MemoryStream())
        {
            using (var zs = new ZLibStream(zms, CompressionLevel.Optimal, leaveOpen: true))
                zs.Write(raw, 0, raw.Length);
            idat = zms.ToArray();
        }
        WriteChunk(ms, "IDAT", idat);
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static byte[] BuildSolidTga(byte r, byte g, byte b, byte a)
    {
        byte[] rgba = new byte[2 * 2 * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = r;
            rgba[i + 1] = g;
            rgba[i + 2] = b;
            rgba[i + 3] = a;
        }
        return VtfWriter.EncodeRgbaToTga(rgba, 2, 2);
    }

    private static void WriteMinimalV1Bundle(string bundlePath, string avatarName, byte[] texBytes)
    {
        using var fs = File.Create(bundlePath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        string manifestJson = $$"""
        {
          "format": "manikin-baked",
          "version": 1,
          "avatarName": "{{avatarName}}",
          "ndmfProcessed": true,
          "coordinateSystem": "UnityLeftHandedYUp",
          "bones": [
            {"index": 0, "parentIndex": -1, "name": "Hips", "humanoidBone": "Hips", "isSpringBone": false, "localPosition": [0,0.85,0], "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,0.85,0], "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 1, "parentIndex": 0, "name": "Spine", "humanoidBone": "Spine", "isSpringBone": false, "localPosition": [0,0.15,0], "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,1.00,0], "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 2, "parentIndex": 1, "name": "Chest", "humanoidBone": "Chest", "isSpringBone": false, "localPosition": [0,0.18,0], "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,1.18,0], "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 3, "parentIndex": 2, "name": "Neck", "humanoidBone": "Neck", "isSpringBone": false, "localPosition": [0,0.15,0], "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,1.33,0], "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 4, "parentIndex": 3, "name": "Head", "humanoidBone": "Head", "isSpringBone": false, "localPosition": [0,0.12,0], "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,1.45,0], "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 5, "parentIndex": 4, "name": "Hair_Tail", "humanoidBone": "", "isSpringBone": true, "localPosition": [0,-0.1,0.1], "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,1.35,0.1], "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 6, "parentIndex": 2, "name": "LeftUpperArm", "humanoidBone": "LeftUpperArm", "isSpringBone": false, "localPosition": [-0.15,0.12,0], "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [-0.15,1.30,0], "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 7, "parentIndex": 6, "name": "LeftLowerArm", "humanoidBone": "LeftLowerArm", "isSpringBone": false, "localPosition": [-0.22,0,0], "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [-0.37,1.30,0], "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 8, "parentIndex": 7, "name": "LeftHand", "humanoidBone": "LeftHand", "isSpringBone": false, "localPosition": [-0.20,0,0], "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [-0.57,1.30,0], "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 9, "parentIndex": 2, "name": "RightUpperArm", "humanoidBone": "RightUpperArm", "isSpringBone": false, "localPosition": [0.15,0.12,0], "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0.15,1.30,0], "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 10, "parentIndex": 9, "name": "RightLowerArm", "humanoidBone": "RightLowerArm", "isSpringBone": false, "localPosition": [0.22,0,0], "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0.37,1.30,0], "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 11, "parentIndex": 10, "name": "RightHand", "humanoidBone": "RightHand", "isSpringBone": false, "localPosition": [0.20,0,0], "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0.57,1.30,0], "worldRotation": [0,0,0,1], "worldScale": [1,1,1]}
          ],
          "materials": [
            {"index": 0, "name": "Eye_Baked", "textureFile": "textures/0.tga", "baseColor": [1,1,1,1], "forceAlphaTest": false}
          ],
          "meshes": [
            {"name": "Body", "sourceNodeIndex": 0, "defaultActive": true, "binaryFile": "meshes/0.bin"}
          ]
        }
        """;

        using (var s = zip.CreateEntry("manifest.json").Open())
            s.Write(Encoding.UTF8.GetBytes(manifestJson));
        using (var s = zip.CreateEntry("textures/0.tga").Open())
            s.Write(texBytes);
        using (var s = zip.CreateEntry("meshes/0.bin").Open())
        using (var bw = new BinaryWriter(s, Encoding.UTF8, false))
        {
            bw.Write(ManikinBakedImporter.BinaryMagic);
            bw.Write(1);
            bw.Write(3);
            WriteVert(bw, new Vector3(-0.1f, 0.0f, 0.0f), Vector3.UnitZ, new Vector2(0f, 0f), 0);
            WriteVert(bw, new Vector3(0.0f, 1.55f, 0.05f), Vector3.UnitZ, new Vector2(0.5f, 1f), 4);
            WriteVert(bw, new Vector3(0.1f, 0.0f, 0.0f), Vector3.UnitZ, new Vector2(1f, 0f), 0);
            bw.Write(1);
            bw.Write(0);
            bw.Write(0);
            bw.Write(3);
            bw.Write(1);
            bw.Write("Smile");
            bw.Write(50f);
            bw.Write(1);
            bw.Write(1);
            bw.Write(0.01f);
            bw.Write(0.02f);
            bw.Write(0.0f);
        }
    }

    private static void WriteV2FullMetadataBundle(string bundlePath, byte[] texBytes)
    {
        using var fs = File.Create(bundlePath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        // Bones:
        //  0: Hips, 1: Spine, 2: Chest, 3: Neck, 4: Head
        //  5: LeftUpperLeg, 6: LeftLowerLeg, 7: RightUpperLeg, 8: RightLowerLeg
        //  9: LeftUpperArm, 10: LeftLowerArm, 11: LeftHand, 12: L_ForearmTwist (driven by RotationConstraint -> LeftHand)
        // 13: RightUpperArm, 14: RightLowerArm, 15: RightHand
        // 16: Skirt_F (PhysBone with LeftUpperLeg collider, Angle 28 deg)
        // 17: Skirt_IgnoredTip (child of Skirt_F, listed in ignoreBoneIndices -> MUST be rigid)
        // 18: RigidCollar (PhysBone with immobile = 1.0 -> MUST be rigid)
        // 19: UnlistedRibbon (isSpringBone = true in legacy field, NOT in physBones -> MUST be rigid)
        // 20: Hair_Back (PhysBone Polar 32/14 deg)
        string manifestJson = """
        {
          "format": "manikin-baked",
          "version": 2,
          "avatarName": "V2Avatar",
          "ndmfProcessed": true,
          "coordinateSystem": "UnityLeftHandedYUp",
          "bones": [
            {"index": 0,  "parentIndex": -1, "name": "Hips",             "humanoidBone": "Hips",          "isSpringBone": false, "localPosition": [0,0.90,0],      "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,0.90,0],      "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 1,  "parentIndex": 0,  "name": "Spine",            "humanoidBone": "Spine",         "isSpringBone": false, "localPosition": [0,0.14,0],      "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,1.04,0],      "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 2,  "parentIndex": 1,  "name": "Chest",            "humanoidBone": "Chest",         "isSpringBone": false, "localPosition": [0,0.18,0],      "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,1.22,0],      "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 3,  "parentIndex": 2,  "name": "Neck",             "humanoidBone": "Neck",          "isSpringBone": false, "localPosition": [0,0.16,0],      "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,1.38,0],      "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 4,  "parentIndex": 3,  "name": "Head",             "humanoidBone": "Head",          "isSpringBone": false, "localPosition": [0,0.12,0],      "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,1.50,0],      "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 5,  "parentIndex": 0,  "name": "LeftUpperLeg",     "humanoidBone": "LeftUpperLeg",  "isSpringBone": false, "localPosition": [-0.09,-0.04,0], "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [-0.09,0.86,0],  "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 6,  "parentIndex": 5,  "name": "LeftLowerLeg",     "humanoidBone": "LeftLowerLeg",  "isSpringBone": false, "localPosition": [0,-0.40,0],     "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [-0.09,0.46,0],  "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 7,  "parentIndex": 0,  "name": "RightUpperLeg",    "humanoidBone": "RightUpperLeg", "isSpringBone": false, "localPosition": [0.09,-0.04,0],  "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0.09,0.86,0],   "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 8,  "parentIndex": 7,  "name": "RightLowerLeg",    "humanoidBone": "RightLowerLeg", "isSpringBone": false, "localPosition": [0,-0.40,0],     "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0.09,0.46,0],   "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 9,  "parentIndex": 2,  "name": "LeftUpperArm",     "humanoidBone": "LeftUpperArm",  "isSpringBone": false, "localPosition": [-0.15,0.12,0],  "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [-0.15,1.34,0],  "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 10, "parentIndex": 9,  "name": "LeftLowerArm",     "humanoidBone": "LeftLowerArm",  "isSpringBone": false, "localPosition": [-0.24,0,0],     "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [-0.39,1.34,0],  "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 11, "parentIndex": 10, "name": "LeftHand",         "humanoidBone": "LeftHand",      "isSpringBone": false, "localPosition": [-0.22,0,0],     "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [-0.61,1.34,0],  "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 12, "parentIndex": 10, "name": "L_ForearmTwist",   "humanoidBone": "",              "isSpringBone": false, "localPosition": [-0.11,0,0],     "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [-0.50,1.34,0],  "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 13, "parentIndex": 2,  "name": "RightUpperArm",    "humanoidBone": "RightUpperArm", "isSpringBone": false, "localPosition": [0.15,0.12,0],   "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0.15,1.34,0],   "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 14, "parentIndex": 13, "name": "RightLowerArm",    "humanoidBone": "RightLowerArm", "isSpringBone": false, "localPosition": [0.24,0,0],      "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0.39,1.34,0],   "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 15, "parentIndex": 14, "name": "RightHand",        "humanoidBone": "RightHand",     "isSpringBone": false, "localPosition": [0.22,0,0],      "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0.61,1.34,0],   "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 16, "parentIndex": 0,  "name": "Skirt_F",          "humanoidBone": "",              "isSpringBone": true,  "localPosition": [0,-0.06,0.10],  "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,0.84,0.10],   "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 17, "parentIndex": 16, "name": "Skirt_IgnoredTip", "humanoidBone": "",              "isSpringBone": true,  "localPosition": [0,-0.20,0.02],  "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,0.64,0.12],   "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 18, "parentIndex": 2,  "name": "RigidCollar",      "humanoidBone": "",              "isSpringBone": true,  "localPosition": [0,0.05,0.08],   "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,1.27,0.08],   "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 19, "parentIndex": 2,  "name": "UnlistedRibbon",   "humanoidBone": "",              "isSpringBone": true,  "localPosition": [0,0.0,-0.10],   "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,1.22,-0.10],  "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 20, "parentIndex": 4,  "name": "Hair_Back",        "humanoidBone": "",              "isSpringBone": true,  "localPosition": [0,-0.12,-0.10], "localRotation": [0,0,0,1], "localScale": [1,1,1], "worldPosition": [0,1.38,-0.10],  "worldRotation": [0,0,0,1], "worldScale": [1,1,1]}
          ],
          "physBoneColliders": [
            {"index": 0, "boneIndex": 5, "humanBone": "LeftUpperLeg", "shapeType": "Capsule", "radius": 0.08, "height": 0.36, "position": [0,-0.18,0], "rotation": [0,0,0,1], "insideBounds": false}
          ],
          "physBones": [
            {"rootBoneIndex": 16, "ignoreBoneIndices": [17], "endpointPosition": [0,-0.22,0], "limitType": "Angle", "maxAngleX": 28, "maxAngleZ": 10, "limitRotation": [0,0,0], "pull": 0.35, "spring": 0.25, "stiffness": 0.30, "immobile": 0.0, "colliderIndices": [0]},
            {"rootBoneIndex": 18, "ignoreBoneIndices": [],   "endpointPosition": [0,-0.08,0], "limitType": "Angle", "maxAngleX": 25, "maxAngleZ": 25, "limitRotation": [0,0,0], "pull": 0.20, "spring": 0.20, "stiffness": 0.20, "immobile": 1.0, "colliderIndices": []},
            {"rootBoneIndex": 20, "ignoreBoneIndices": [],   "endpointPosition": [0,-0.25,0], "limitType": "Polar", "maxAngleX": 32, "maxAngleZ": 14, "limitRotation": [0,0,0], "pull": 0.25, "spring": 0.40, "stiffness": 0.20, "immobile": 0.0, "colliderIndices": []}
          ],
          "rotationConstraints": [
            {"targetBoneIndex": 12, "globalWeight": 1.0, "affectsX": true, "affectsY": true, "affectsZ": true, "sources": [{"boneIndex": 11, "weight": 0.75}]}
          ],
          "materials": [
            {"index": 0, "name": "Lace_Cutout", "textureFile": "textures/0.tga", "baseColor": [1,1,1,1], "forceAlphaTest": true, "alphaMode": "Cutout", "alphaCutoff": 0.62, "renderQueue": 2450},
            {"index": 1, "name": "Lens_Glass",  "textureFile": "textures/0.tga", "baseColor": [1,1,1,0.5], "forceAlphaTest": false, "alphaMode": "Translucent", "alphaCutoff": 0.5, "renderQueue": 3000}
          ],
          "meshes": [
            {"name": "Body",  "sourceNodeIndex": 0, "defaultActive": true, "binaryFile": "meshes/0.bin"},
            {"name": "Skirt", "sourceNodeIndex": 0, "defaultActive": true, "binaryFile": "meshes/1.bin"}
          ]
        }
        """;

        using (var s = zip.CreateEntry("manifest.json").Open())
            s.Write(Encoding.UTF8.GetBytes(manifestJson));
        using (var s = zip.CreateEntry("textures/0.tga").Open())
            s.Write(texBytes);

        // Mesh 0: Body (gives skin weight to core bones, L_ForearmTwist, RigidCollar, UnlistedRibbon, Hair_Back)
        using (var s = zip.CreateEntry("meshes/0.bin").Open())
        using (var bw = new BinaryWriter(s, Encoding.UTF8, false))
        {
            bw.Write(ManikinBakedImporter.BinaryMagic);
            bw.Write(1);
            bw.Write(12); // 4 triangles
            // Tri 0: Hips / Head / L_ForearmTwist
            WriteVert(bw, new Vector3(-0.10f, 0.0f, 0.0f), Vector3.UnitZ, new Vector2(0f, 0f), 0);
            WriteVert(bw, new Vector3(0.0f, 1.60f, 0.05f), Vector3.UnitZ, new Vector2(0.5f, 1f), 4);
            WriteVert(bw, new Vector3(-0.50f, 1.34f, 0.0f), Vector3.UnitZ, new Vector2(1f, 0f), 12);
            // Tri 1: RigidCollar
            WriteVert(bw, new Vector3(-0.04f, 1.27f, 0.08f), Vector3.UnitZ, new Vector2(0f, 0f), 18);
            WriteVert(bw, new Vector3(0.04f, 1.27f, 0.08f), Vector3.UnitZ, new Vector2(1f, 0f), 18);
            WriteVert(bw, new Vector3(0.0f, 1.32f, 0.08f), Vector3.UnitZ, new Vector2(0.5f, 1f), 18);
            // Tri 2: UnlistedRibbon
            WriteVert(bw, new Vector3(-0.04f, 1.22f, -0.10f), -Vector3.UnitZ, new Vector2(0f, 0f), 19);
            WriteVert(bw, new Vector3(0.04f, 1.22f, -0.10f), -Vector3.UnitZ, new Vector2(1f, 0f), 19);
            WriteVert(bw, new Vector3(0.0f, 1.15f, -0.10f), -Vector3.UnitZ, new Vector2(0.5f, 1f), 19);
            // Tri 3: Hair_Back
            WriteVert(bw, new Vector3(-0.05f, 1.38f, -0.10f), -Vector3.UnitZ, new Vector2(0f, 0f), 20);
            WriteVert(bw, new Vector3(0.05f, 1.38f, -0.10f), -Vector3.UnitZ, new Vector2(1f, 0f), 20);
            WriteVert(bw, new Vector3(0.0f, 1.20f, -0.12f), -Vector3.UnitZ, new Vector2(0.5f, 1f), 20);
            bw.Write(1);
            bw.Write(0);
            bw.Write(0);
            bw.Write(12);
            bw.Write(0);
        }

        // Mesh 1: Skirt (weighted to Skirt_F & Skirt_IgnoredTip, hanging over upper thigh)
        using (var s = zip.CreateEntry("meshes/1.bin").Open())
        using (var bw = new BinaryWriter(s, Encoding.UTF8, false))
        {
            bw.Write(ManikinBakedImporter.BinaryMagic);
            bw.Write(1);
            bw.Write(6); // 2 triangles
            WriteVert(bw, new Vector3(-0.08f, 0.72f, 0.09f), Vector3.UnitZ, new Vector2(0f, 0f), 16);
            WriteVert(bw, new Vector3(0.08f, 0.72f, 0.09f), Vector3.UnitZ, new Vector2(1f, 0f), 16);
            WriteVert(bw, new Vector3(0.0f, 0.64f, 0.11f), Vector3.UnitZ, new Vector2(0.5f, 1f), 17);
            WriteVert(bw, new Vector3(-0.08f, 0.65f, 0.10f), Vector3.UnitZ, new Vector2(0f, 0f), 17);
            WriteVert(bw, new Vector3(0.08f, 0.65f, 0.10f), Vector3.UnitZ, new Vector2(1f, 0f), 17);
            WriteVert(bw, new Vector3(0.0f, 0.58f, 0.12f), Vector3.UnitZ, new Vector2(0.5f, 1f), 17);
            bw.Write(1);
            bw.Write(0);
            bw.Write(0);
            bw.Write(6);
            bw.Write(0);
        }
    }

    private static void WriteChibiScaledCardiganBundle(string bundlePath, byte[] pngBytes)
    {
        using var fs = File.Create(bundlePath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        string manifestJson = """
        {
          "format": "manikin-baked",
          "version": 2,
          "avatarName": "ChocolatCardigan",
          "ndmfProcessed": true,
          "coordinateSystem": "UnityLeftHandedYUp",
          "bones": [
            {"index": 0,  "parentIndex": -1, "name": "Hips",          "humanoidBone": "Hips",          "isSpringBone": false, "localPosition": [0,0.48,0],      "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [0,0.48,0],      "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 1,  "parentIndex": 0,  "name": "Spine",         "humanoidBone": "Spine",         "isSpringBone": false, "localPosition": [0,0.08,0],      "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [0,0.56,0],      "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 2,  "parentIndex": 1,  "name": "Chest",         "humanoidBone": "Chest",         "isSpringBone": false, "localPosition": [0,0.09,0],      "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [0,0.65,0],      "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 3,  "parentIndex": 2,  "name": "Neck",          "humanoidBone": "Neck",          "isSpringBone": false, "localPosition": [0,0.10,0],      "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [0,0.75,0],      "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 4,  "parentIndex": 3,  "name": "Head",          "humanoidBone": "Head",          "isSpringBone": false, "localPosition": [0,0.08,0],      "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [0,0.83,0],      "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 5,  "parentIndex": 0,  "name": "LeftUpperLeg",  "humanoidBone": "LeftUpperLeg",  "isSpringBone": false, "localPosition": [-0.06,-0.02,0], "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [-0.06,0.46,0],  "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 6,  "parentIndex": 5,  "name": "LeftLowerLeg",  "humanoidBone": "LeftLowerLeg",  "isSpringBone": false, "localPosition": [0,-0.22,0],     "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [-0.06,0.24,0],  "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 7,  "parentIndex": 6,  "name": "LeftFoot",      "humanoidBone": "LeftFoot",      "isSpringBone": false, "localPosition": [0,-0.21,0],     "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [-0.06,0.03,0],  "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 8,  "parentIndex": 0,  "name": "RightUpperLeg", "humanoidBone": "RightUpperLeg", "isSpringBone": false, "localPosition": [0.06,-0.02,0],  "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [0.06,0.46,0],   "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 9,  "parentIndex": 8,  "name": "RightLowerLeg", "humanoidBone": "RightLowerLeg", "isSpringBone": false, "localPosition": [0,-0.22,0],     "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [0.06,0.24,0],   "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 10, "parentIndex": 9,  "name": "RightFoot",     "humanoidBone": "RightFoot",     "isSpringBone": false, "localPosition": [0,-0.21,0],     "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [0.06,0.03,0],   "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 11, "parentIndex": 2,  "name": "LeftUpperArm",  "humanoidBone": "LeftUpperArm",  "isSpringBone": false, "localPosition": [-0.09,0.07,0],  "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [-0.09,0.72,0],  "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 12, "parentIndex": 11, "name": "LeftLowerArm",  "humanoidBone": "LeftLowerArm",  "isSpringBone": false, "localPosition": [-0.13,0,0],     "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [-0.22,0.72,0],  "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 13, "parentIndex": 12, "name": "LeftHand",      "humanoidBone": "LeftHand",      "isSpringBone": false, "localPosition": [-0.13,0,0],     "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [-0.35,0.72,0],  "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 14, "parentIndex": 2,  "name": "RightUpperArm", "humanoidBone": "RightUpperArm", "isSpringBone": false, "localPosition": [0.09,0.07,0],   "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [0.09,0.72,0],   "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 15, "parentIndex": 14, "name": "RightLowerArm", "humanoidBone": "RightLowerArm", "isSpringBone": false, "localPosition": [0.13,0,0],      "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [0.22,0.72,0],   "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 16, "parentIndex": 15, "name": "RightHand",     "humanoidBone": "RightHand",     "isSpringBone": false, "localPosition": [0.13,0,0],      "localRotation": [0,0,0,1], "localScale": [1,1,1],          "worldPosition": [0.35,0.72,0],   "worldRotation": [0,0,0,1], "worldScale": [1,1,1]},
            {"index": 17, "parentIndex": 2,  "name": "ScaleProxy",    "humanoidBone": "",              "isSpringBone": false, "localPosition": [0,0,0],         "localRotation": [0,0,0,1], "localScale": [0.78,0.78,0.78], "worldPosition": [0,0.65,0],      "worldRotation": [0,0,0,1], "worldScale": [0.78,0.78,0.78]},
            {"index": 18, "parentIndex": 4,  "name": "ScaleProxy",    "humanoidBone": "",              "isSpringBone": false, "localPosition": [0,0,0],         "localRotation": [0,0,0,1], "localScale": [0.78,0.78,0.78], "worldPosition": [0,0.83,0],      "worldRotation": [0,0,0,1], "worldScale": [0.78,0.78,0.78]},
            {"index": 19, "parentIndex": 11, "name": "ScaleProxy",    "humanoidBone": "",              "isSpringBone": false, "localPosition": [0,0,0],         "localRotation": [0,0,0,1], "localScale": [0.78,0.78,0.78], "worldPosition": [-0.09,0.72,0],  "worldRotation": [0,0,0,1], "worldScale": [0.78,0.78,0.78]},
            {"index": 20, "parentIndex": 12, "name": "ScaleProxy",    "humanoidBone": "",              "isSpringBone": false, "localPosition": [0,0,0],         "localRotation": [0,0,0,1], "localScale": [0.78,0.78,0.78], "worldPosition": [-0.22,0.72,0],  "worldRotation": [0,0,0,1], "worldScale": [0.78,0.78,0.78]},
            {"index": 21, "parentIndex": 14, "name": "ScaleProxy",    "humanoidBone": "",              "isSpringBone": false, "localPosition": [0,0,0],         "localRotation": [0,0,0,1], "localScale": [0.78,0.78,0.78], "worldPosition": [0.09,0.72,0],   "worldRotation": [0,0,0,1], "worldScale": [0.78,0.78,0.78]},
            {"index": 22, "parentIndex": 15, "name": "ScaleProxy",    "humanoidBone": "",              "isSpringBone": false, "localPosition": [0,0,0],         "localRotation": [0,0,0,1], "localScale": [0.78,0.78,0.78], "worldPosition": [0.22,0.72,0],   "worldRotation": [0,0,0,1], "worldScale": [0.78,0.78,0.78]}
          ],
          "physBoneColliders": [],
          "physBones": [],
          "rotationConstraints": [],
          "materials": [
            {"index": 0, "name": "Cardigan_Stripe", "textureFile": "textures/0.png", "baseColor": [1,1,1,1], "forceAlphaTest": false, "alphaMode": "Opaque", "alphaCutoff": 0.5, "renderQueue": 2000}
          ],
          "meshes": [
            {"name": "Body",     "sourceNodeIndex": 0, "defaultActive": true, "binaryFile": "meshes/0.bin"},
            {"name": "Cardigan", "sourceNodeIndex": 0, "defaultActive": true, "binaryFile": "meshes/1.bin"}
          ]
        }
        """;

        using (var s = zip.CreateEntry("manifest.json").Open())
            s.Write(Encoding.UTF8.GetBytes(manifestJson));
        using (var s = zip.CreateEntry("textures/0.png").Open())
            s.Write(pngBytes);

        // Mesh 0: Chibi Body (feet at Y=0.00m, top of head at Y=0.94m)
        using (var s = zip.CreateEntry("meshes/0.bin").Open())
        using (var bw = new BinaryWriter(s, Encoding.UTF8, false))
        {
            bw.Write(ManikinBakedImporter.BinaryMagic);
            bw.Write(1);
            bw.Write(6); // 2 triangles
            WriteVert(bw, new Vector3(-0.06f, 0.00f, 0.00f), Vector3.UnitZ, new Vector2(0f, 0f), 7);
            WriteVert(bw, new Vector3(0.06f, 0.00f, 0.00f), Vector3.UnitZ, new Vector2(1f, 0f), 10);
            WriteVert(bw, new Vector3(0.00f, 0.94f, 0.02f), Vector3.UnitZ, new Vector2(0.5f, 1f), 4);
            WriteVert(bw, new Vector3(-0.34f, 0.72f, 0.00f), Vector3.UnitZ, new Vector2(0f, 0.5f), 12);
            WriteVert(bw, new Vector3(0.34f, 0.72f, 0.00f), Vector3.UnitZ, new Vector2(1f, 0.5f), 15);
            WriteVert(bw, new Vector3(0.00f, 0.65f, 0.04f), Vector3.UnitZ, new Vector2(0.5f, 0.5f), 2);
            bw.Write(1);
            bw.Write(0);
            bw.Write(0);
            bw.Write(6);
            bw.Write(0);
        }

        // Mesh 1: Cat-ear hooded cardigan baked at 0.78 outfit scale & weighted to ScaleProxy nodes 17..22
        using (var s = zip.CreateEntry("meshes/1.bin").Open())
        using (var bw = new BinaryWriter(s, Encoding.UTF8, false))
        {
            bw.Write(ManikinBakedImporter.BinaryMagic);
            bw.Write(1);
            bw.Write(12); // 4 triangles
            // Tri 0: Cat-ear hood (weighted to Head/ScaleProxy = 18, snug 4cm above top of head)
            WriteVert(bw, new Vector3(-0.07f, 0.88f, 0.02f), Vector3.UnitZ, new Vector2(0f, 0.8f), 18);
            WriteVert(bw, new Vector3(0.07f, 0.88f, 0.02f), Vector3.UnitZ, new Vector2(1f, 0.8f), 18);
            WriteVert(bw, new Vector3(0.00f, 0.98f, 0.03f), Vector3.UnitZ, new Vector2(0.5f, 1f), 18);
            // Tri 1: Torso cardigan mid-spine (weighted to Chest/ScaleProxy = 17, spans Y=0.56..0.63m for Bernstein Spine1/Spine2)
            WriteVert(bw, new Vector3(-0.08f, 0.58f, 0.05f), Vector3.UnitZ, new Vector2(0f, 0.4f), 17);
            WriteVert(bw, new Vector3(0.08f, 0.58f, 0.05f), Vector3.UnitZ, new Vector2(1f, 0.4f), 17);
            WriteVert(bw, new Vector3(0.00f, 0.63f, 0.05f), Vector3.UnitZ, new Vector2(0.5f, 0.6f), 17);
            // Tri 2: Left sleeve (UpperArm/ScaleProxy=19, proximal LeftLowerArm/ScaleProxy=20 at X=-0.23, distal cuff=20 at X=-0.34)
            WriteVert(bw, new Vector3(-0.11f, 0.74f, 0.02f), Vector3.UnitZ, new Vector2(0.1f, 0.7f), 19);
            WriteVert(bw, new Vector3(-0.23f, 0.73f, 0.02f), Vector3.UnitZ, new Vector2(0.2f, 0.7f), 20);
            WriteVert(bw, new Vector3(-0.34f, 0.71f, 0.02f), Vector3.UnitZ, new Vector2(0.3f, 0.7f), 20);
            // Tri 3: Right sleeve (RightUpperArm/ScaleProxy=21, proximal RightLowerArm/ScaleProxy=22 at X=+0.23, distal cuff=22 at X=+0.34)
            WriteVert(bw, new Vector3(0.11f, 0.74f, 0.02f), Vector3.UnitZ, new Vector2(0.9f, 0.7f), 21);
            WriteVert(bw, new Vector3(0.23f, 0.73f, 0.02f), Vector3.UnitZ, new Vector2(0.8f, 0.7f), 22);
            WriteVert(bw, new Vector3(0.34f, 0.71f, 0.02f), Vector3.UnitZ, new Vector2(0.7f, 0.7f), 22);
            bw.Write(1);
            bw.Write(0);
            bw.Write(0);
            bw.Write(12);
            bw.Write(0);
        }
    }

    private static void WriteVert(BinaryWriter bw, Vector3 pos, Vector3 nrm, Vector2 uv, int bone0)
    {
        bw.Write(pos.X);
        bw.Write(pos.Y);
        bw.Write(pos.Z);
        bw.Write(nrm.X);
        bw.Write(nrm.Y);
        bw.Write(nrm.Z);
        bw.Write(uv.X);
        bw.Write(uv.Y);
        bw.Write(bone0);
        bw.Write(0);
        bw.Write(0);
        bw.Write(0);
        bw.Write(1f);
        bw.Write(0f);
        bw.Write(0f);
        bw.Write(0f);
    }
}
