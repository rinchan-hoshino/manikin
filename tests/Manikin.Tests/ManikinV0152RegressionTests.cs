using System.Numerics;
using Manikin.Core.Compiler;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

public sealed class ManikinV0152RegressionTests
{
    [Fact]
    public void V0152_1_CutoutWithSparseTransparentAlphaMask_ForcesDxt5EightBitAlpha_RgbEdgeBleed_AndAlphaTestVmt()
    {
        // Bridge v19 contract: generic _AlphaMask / _ClippingMask + _Inverse_Clipping + 4-pass RGB edge bleed
        Assert.Equal(22, UnityAutoBakeService.ExpectedBridgeVersion);
        string bridgeCode = UnityAutoBakeService.LoadEmbeddedBridgeScript();
        Assert.Contains("public const int BridgeVersion = 22;", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("_ClippingMask", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("_Inverse_Clipping", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("BleedCutoutTransparentRgb", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("TryGetSavedMaterialTexture", bridgeCode, StringComparison.Ordinal);

        // Create a 64x64 32-bit TGA texture where 99.6% of pixels are opaque pink (240, 140, 180, 255)
        // and only 16 pixels (0.39%, well below the old 1% heuristic) are transparent black (0, 0, 0, 0).
        const int width = 64;
        const int height = 64;
        byte[] tgaBytes = new byte[18 + width * height * 4];
        tgaBytes[2] = 2; // Uncompressed true-color
        tgaBytes[12] = width & 0xFF;
        tgaBytes[13] = (width >> 8) & 0xFF;
        tgaBytes[14] = height & 0xFF;
        tgaBytes[15] = (height >> 8) & 0xFF;
        tgaBytes[16] = 32; // 32 bpp BGRA
        tgaBytes[17] = 0x28; // top-left origin + 8-bit alpha
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int off = 18 + (y * width + x) * 4;
                bool isHole = x >= 28 && x < 32 && y >= 28 && y < 32;
                if (isHole)
                {
                    tgaBytes[off + 0] = 0;
                    tgaBytes[off + 1] = 0;
                    tgaBytes[off + 2] = 0;
                    tgaBytes[off + 3] = 0;
                }
                else
                {
                    tgaBytes[off + 0] = 180; // B
                    tgaBytes[off + 1] = 140; // G
                    tgaBytes[off + 2] = 240; // R
                    tgaBytes[off + 3] = 255; // A
                }
            }
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"manikin_v152_mask_{Guid.NewGuid():N}");
        try
        {
            var materials = new List<AvatarMaterial>
            {
                new()
                {
                    Index = 0,
                    Name = "chocolat_hairclone",
                    AlphaMode = MaterialAlphaMode.Cutout,
                    AlphaCutoff = 0.5f,
                    HasExplicitUnityMaterial = true,
                    MainTexture = new AvatarTexture
                    {
                        Name = "chocolat_hairclone.tga",
                        EncodedBytes = tgaBytes
                    },
                    BaseColor = Vector4.One
                }
            };
            var warnings = new List<string>();
            var bundle = ManikinConverter.ExportMaterialsToDirectory(
                materials,
                new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey },
                "PlumMaskTest",
                tempDir,
                warnings);

            string safeName = bundle.MaterialSafeNames[0];
            string vtfPath = Path.Combine(tempDir, $"{safeName}.vtf");
            string vmtPath = Path.Combine(tempDir, $"{safeName}.vmt");
            Assert.True(File.Exists(vtfPath));
            Assert.True(File.Exists(vmtPath));

            // 1. VTF MUST be DXT5 (format 15) with EightBitAlpha (0x2000) flag, NOT DXT1
            byte[] vtfBytes = File.ReadAllBytes(vtfPath);
            uint flags = BitConverter.ToUInt32(vtfBytes, 20);
            int highResFormat = BitConverter.ToInt32(vtfBytes, 52);
            Assert.Equal(15, highResFormat); // IMAGE_FORMAT_DXT5
            Assert.True((flags & 0x2000u) != 0, $"Expected EightBitAlpha flag (0x2000), got 0x{flags:X}");

            // 2. Decoded pixels in the masked cutout hole must remain transparent AND have edge-bled non-black RGB
            var decoded = SourceVtfReader.Decode(vtfBytes);
            int centerIdx = (30 * decoded.Width + 30) * 4;
            byte a = decoded.RgbaBytes[centerIdx + 3];
            byte r = decoded.RgbaBytes[centerIdx + 0];
            byte g = decoded.RgbaBytes[centerIdx + 1];
            byte b = decoded.RgbaBytes[centerIdx + 2];
            Assert.True(a < 128, $"Cutout pixel alpha should be transparent (<128), got {a}.");
            Assert.True(r > 120 && g > 60 && b > 80,
                $"Cutout transparent pixel RGB should be bled from neighboring pink pixels (not black), got ({r},{g},{b}).");

            // 3. VMT MUST emit $alphatest 1
            string vmt = File.ReadAllText(vmtPath);
            Assert.Contains("\"$alphatest\" \"1\"", vmt, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("\"$alphatestreference\" \"0.5\"", vmt, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void V0152_2_ViewmodelArms_Strict36BonesNoClavicleOrUlna_NoCuffCap_AndCoachHasWeaponBone()
    {
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        var pipeline = new AvatarRetargetPipeline();

        // 1. Zoey 1P v_arms: strictly no Clavicle / Ulna / Forearm_driven / Driven_ulna weights and no v_arms_cuff_cap
        var zoeyModel = pipeline.Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            GenerateFirstPersonArms = true
        });

        Assert.NotNull(zoeyModel.ViewmodelArmsMesh);
        var vmArms = zoeyModel.ViewmodelArmsMesh!;
        Assert.True(vmArms.Vertices.Count > 0);
        Assert.DoesNotContain(vmArms.SubMeshes, sm => sm.MaterialIndex < 0);

        var vmById = zoeyModel.ViewmodelSkeleton.ToDictionary(b => b.Id);
        var usedBoneNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in vmArms.Vertices)
        {
            if (v.Weight0 > 1e-5f) usedBoneNames.Add(vmById[v.Bone0].Name);
            if (v.LinkCount >= 2 && v.Weight1 > 1e-5f) usedBoneNames.Add(vmById[v.Bone1].Name);
            if (v.LinkCount >= 3 && v.Weight2 > 1e-5f) usedBoneNames.Add(vmById[v.Bone2].Name);
        }

        Assert.NotEmpty(usedBoneNames);
        Assert.DoesNotContain(usedBoneNames, n => n.Contains("Clavicle", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(usedBoneNames, n => n.Contains("Ulna", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(usedBoneNames, n => n.Contains("Forearm_driven", StringComparison.OrdinalIgnoreCase));

        // Export SMD and verify v_arms_cuff_cap is absent and skeleton has no Clavicle/Ulna in used bones
        string tempDir = Path.Combine(Path.GetTempPath(), $"manikin_v152_vm_{Guid.NewGuid():N}");
        try
        {
            var warnings = new List<string>();
            var matBundle = ManikinConverter.ExportMaterialsToDirectory(scene.Materials, new ConvertOptions(), "VmTest", Path.Combine(tempDir, "mat"), warnings);
            Assert.False(File.Exists(Path.Combine(tempDir, "mat", "v_arms_cuff_cap.vmt")));
            Assert.False(File.Exists(Path.Combine(tempDir, "mat", "v_arms_cuff_cap.vtf")));

            var smdManifest = SmdWriter.ExportAll(zoeyModel, Path.Combine(tempDir, "smd"), matBundle.MaterialSafeNames, splitForStudioMdl: true);
            string vmSmd = File.ReadAllText(Path.Combine(tempDir, "smd", smdManifest.ViewmodelArmsSmd!));
            Assert.DoesNotContain("v_arms_cuff_cap", vmSmd, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }

        // 2. Coach template attachments & retargeted skeleton MUST include ValveBiped.weapon_bone + weapon_bone attachment
        var coachTemplate = SurvivorTemplateCatalog.Get(SurvivorKind.Coach);
        Assert.Contains(coachTemplate.Attachments, a => a.Contains("\"weapon_bone\"", StringComparison.Ordinal) && a.Contains("ValveBiped.weapon_bone", StringComparison.Ordinal));

        var coachRefSkel = SurvivorTemplateCatalog.LoadReferenceSkeleton(SurvivorKind.Coach);
        Assert.Contains(coachRefSkel, b => b.Name.Equals("ValveBiped.weapon_bone", StringComparison.Ordinal));

        var coachModel = pipeline.Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Coach,
            GenerateFirstPersonArms = false
        });
        Assert.Contains(coachModel.ProportionSkeleton, b => b.Name.Equals("ValveBiped.weapon_bone", StringComparison.Ordinal));
    }

    [Fact]
    public void V0152_3_PhysBoneInspection_DeduplicatesByRootBoneIndex_KeepsDuplicateAhogeAndHighImmobileWings_NoCategoryLabel()
    {
        // Verify PhysBoneChainInfo has no heuristic CategoryLabel property
        Assert.Null(typeof(PhysBoneChainInfo).GetProperty("CategoryLabel"));

        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        int headIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.Head).Index;
        int chestIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.Chest).Index;
        Vector3 headPos = scene.Bones[headIdx].WorldMatrix.Translation;
        Vector3 chestPos = scene.Bones[chestIdx].WorldMatrix.Translation;

        int AddBone(string name, int parent, Vector3 pos)
        {
            int idx = scene.Bones.Count;
            scene.Bones.Add(new AvatarBone
            {
                Index = idx,
                Name = name,
                ParentIndex = parent,
                WorldMatrix = Matrix4x4.CreateTranslation(pos)
            });
            return idx;
        }

        // Two distinct Ahoge chains with identical root bone name under different parents (like Plum's dual Ahoge)
        int hairL = AddBone("Hair_Top_L", headIdx, headPos + new Vector3(0.03f, 0.14f, 0.01f));
        int ahogeL0 = AddBone("Ahoge", hairL, headPos + new Vector3(0.04f, 0.19f, 0.01f));
        int ahogeL1 = AddBone("Ahoge_end", ahogeL0, headPos + new Vector3(0.06f, 0.25f, 0.02f));

        int hairR = AddBone("Hair_Top_R", headIdx, headPos + new Vector3(-0.03f, 0.14f, 0.01f));
        int ahogeR0 = AddBone("Ahoge", hairR, headPos + new Vector3(-0.04f, 0.19f, 0.01f));
        int ahogeR1 = AddBone("Ahoge_end", ahogeR0, headPos + new Vector3(-0.06f, 0.25f, 0.02f));

        // High-immobile wing chain (Immobile = 0.98) that used to be dropped under >= 0.95 skip
        int wing0 = AddBone("Wing_L_0", chestIdx, chestPos + new Vector3(0.14f, 0.04f, -0.10f));
        int wing1 = AddBone("Wing_L_1", wing0, chestPos + new Vector3(0.30f, 0.08f, -0.18f));

        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = ahogeL0, LimitType = "Angle", MaxAngleX = 35f, Pull = 0.3f, Spring = 0.4f });
        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = ahogeR0, LimitType = "Angle", MaxAngleX = 35f, Pull = 0.3f, Spring = 0.4f });
        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = wing0, LimitType = "Angle", MaxAngleX = 25f, Immobile = 0.98f, Pull = 0.3f, Spring = 0.2f });

        // Bind geometry so collapse keeps these bones
        var bodyPart = scene.MeshParts[0];
        foreach (int bi in new[] { ahogeL0, ahogeL1, ahogeR0, ahogeR1, wing0, wing1 })
        {
            Vector3 p = scene.Bones[bi].WorldMatrix.Translation;
            int start = bodyPart.Vertices.Count;
            bodyPart.Vertices.Add(new AvatarVertex { Position = p, Normal = Vector3.UnitZ, Weights = BoneWeight4.Single(bi) });
            bodyPart.Vertices.Add(new AvatarVertex { Position = p + new Vector3(0.01f, 0f, 0f), Normal = Vector3.UnitZ, Weights = BoneWeight4.Single(bi) });
            bodyPart.Vertices.Add(new AvatarVertex { Position = p + new Vector3(0f, 0.01f, 0f), Normal = Vector3.UnitZ, Weights = BoneWeight4.Single(bi) });
            bodyPart.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = start, VertexCount = 3 });
        }

        var inspected = AvatarRetargetPipeline.InspectPhysBoneChains(scene);
        Assert.Equal(3, inspected.Count);
        Assert.All(inspected, c => Assert.True(c.DefaultEnabled));
        Assert.Equal(3, inspected.Select(c => c.RootBoneName).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(inspected, c => c.RootBoneName.Contains("Hair_Top_L", StringComparison.OrdinalIgnoreCase) && c.RootBoneName.Contains("Ahoge", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(inspected, c => c.RootBoneName.Contains("Hair_Top_R", StringComparison.OrdinalIgnoreCase) && c.RootBoneName.Contains("Ahoge", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(inspected, c => c.RootBoneName.Equals("Wing_L_0", StringComparison.OrdinalIgnoreCase));

        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            EnableJiggleBones = true
        });
        int ahogeJiggleRoots = retargeted.ProportionSkeleton.Count(b =>
            b.IsJiggleBone && b.Name.Contains("Ahoge", StringComparison.OrdinalIgnoreCase) && !b.Name.Contains("end", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, ahogeJiggleRoots);

        var wingBone = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("Wing_L_0", StringComparison.OrdinalIgnoreCase));
        Assert.True(wingBone.IsJiggleBone);
        Assert.True(wingBone.PhysBoneStiffness >= 100f, $"High immobile wing should have stiff spring, got {wingBone.PhysBoneStiffness}");
    }

    [Fact]
    public void V0152_4_ProjectPhysBoneLimitsToSourceFrame_FrontBangsHingeWithLimitRotation90AndForeheadCapsule_ClipsInwardHeadPenetration()
    {
        // Front bangs hanging straight down (-Z in Source), with Source jiggle basis:
        // goalLeft = +X (lateral), goalUp = +Y (inward toward forehead/skull), goalForward = -Z (downward hair rest direction).
        var jiggleWorldRotSrc = new Matrix4x4(
            1f, 0f, 0f, 0f,   // row 1: goalLeft = +X
            0f, 1f, 0f, 0f,   // row 2: goalUp = +Y (toward forehead/back of head)
            0f, 0f, -1f, 0f,  // row 3: goalForward = -Z (straight down)
            0f, 0f, 0f, 1f);

        var pbSpec = new PhysBoneChainSpec
        {
            RootBoneIndex = 0,
            LimitType = "Hinge",
            MaxAngleX = 45f,
            LimitRotation = new Vector3(0f, 0f, 90f) // Rotates Hinge plane by 90 deg around Z
        };
        pbSpec.ColliderIndices.Add(0);

        Vector3 boneOriginSrc = new(0f, -4.0f, 60.0f); // Bangs root slightly in front of forehead (-Y is forward in Source)
        // Forehead capsule collider positioned right behind the bangs (+Y direction) with radius 3.8 inches
        var solidColliders = new Dictionary<int, (Vector3 PointA, Vector3 PointB, float Radius)>
        {
            [0] = (new Vector3(0f, 0.0f, 62.0f), new Vector3(0f, 0.0f, 56.0f), 3.8f)
        };

        var withoutCollider = AvatarRetargetPipeline.ProjectPhysBoneLimitsToSourceFrame(
            pbSpec,
            Matrix4x4.Identity,
            jiggleWorldRotSrc,
            flip180: false,
            segFactor: 1.0f,
            fallbackConeDeg: 25f,
            maxAngleCapDeg: 45f,
            boneOriginSrc: boneOriginSrc,
            jiggleLenInches: 4.0f,
            heightScale: 1.0f,
            solidCollidersByIndex: new Dictionary<int, (Vector3, Vector3, float)>());

        var withForeheadCollider = AvatarRetargetPipeline.ProjectPhysBoneLimitsToSourceFrame(
            pbSpec,
            Matrix4x4.Identity,
            jiggleWorldRotSrc,
            flip180: false,
            segFactor: 1.0f,
            fallbackConeDeg: 25f,
            maxAngleCapDeg: 45f,
            boneOriginSrc: boneOriginSrc,
            jiggleLenInches: 4.0f,
            heightScale: 1.0f,
            solidCollidersByIndex: solidColliders);

        Assert.True(withoutCollider.HasExplicitOrColliderConstraint);
        Assert.False(withoutCollider.HasColliderClip);

        Assert.True(withForeheadCollider.HasExplicitOrColliderConstraint);
        Assert.True(withForeheadCollider.HasColliderClip, "Forehead capsule collider must clip inward swing.");
        // +Y (goalUp) points into the forehead collider, so MaxPitchDeg MUST be strictly clipped much smaller than withoutCollider!
        Assert.True(withForeheadCollider.MaxPitchDeg < withoutCollider.MaxPitchDeg - 5f,
            $"Expected inward MaxPitchDeg ({withForeheadCollider.MaxPitchDeg:F2}) to be clipped significantly below unclipped ({withoutCollider.MaxPitchDeg:F2}).");
        Assert.True(withForeheadCollider.MaxPitchDeg <= 10f,
            $"Expected inward MaxPitchDeg <= 10 deg against close forehead capsule, got {withForeheadCollider.MaxPitchDeg:F2}.");
        // Outward swing (-Y) away from forehead remains freer than inward swing
        Assert.True(-withForeheadCollider.MinPitchDeg > withForeheadCollider.MaxPitchDeg,
            $"Outward swing ({-withForeheadCollider.MinPitchDeg:F2}) should exceed inward clipped swing ({withForeheadCollider.MaxPitchDeg:F2}).");
    }
}
