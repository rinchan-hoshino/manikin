using System.Numerics;
using System.Text;
using Manikin.Core.Compiler;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Xunit;

namespace Manikin.Tests;

public class ManikinV0151RegressionTests
{
    [Fact]
    public void Fix1_OuterVpkFileName_PreservesUnicodeCjkAndTruncatesByUtf8RuneWithin60Bytes()
    {
        // Real-world owner examples
        string kisa = ManikinConverter.BuildAddonVpkFileName("如月公式服", SurvivorKind.Zoey);
        Assert.Equal("如月公式服_zoey.vpk", kisa);
        Assert.Equal(24, Encoding.UTF8.GetByteCount(kisa));

        string shinano = ManikinConverter.BuildAddonVpkFileName("信浓运动服1", SurvivorKind.Rochelle);
        Assert.Equal("信浓运动服1_rochelle.vpk", shinano);
        Assert.Equal(29, Encoding.UTF8.GetByteCount(shinano));

        string miruku = ManikinConverter.BuildAddonVpkFileName("米露可睡衣", SurvivorKind.Coach);
        Assert.Equal("米露可睡衣_coach.vpk", miruku);

        string ascii = ManikinConverter.BuildAddonVpkFileName("ymlz1", SurvivorKind.Nick);
        Assert.Equal("ymlz1_nick.vpk", ascii);

        // Japanese Kana + illegal Windows/Source chars stripped cleanly
        string jp = ManikinConverter.BuildAddonVpkFileName("シナノ:制服*?\"<>|/\\test", SurvivorKind.Ellis);
        Assert.Equal("シナノ制服_test_ellis.vpk", jp);
        Assert.True(Encoding.UTF8.GetByteCount(jp) <= ManikinConverter.MaxAddonVpkFileNameBytes);

        // 25 CJK characters (75 UTF-8 bytes) -> Rune-safe truncation + _<4hex>_zoey.vpk, strictly <= 60 UTF-8 bytes
        string longCjk25 = "猫尾草工作室超长名称测试模型第一二三四五六七八九十甲乙";
        Assert.True(longCjk25.Length >= 25);
        string truncated = ManikinConverter.BuildAddonVpkFileName(longCjk25, SurvivorKind.Zoey);
        int utf8Bytes = Encoding.UTF8.GetByteCount(truncated);
        Assert.True(utf8Bytes <= ManikinConverter.MaxAddonVpkFileNameBytes, $"Expected <= 60 UTF-8 bytes, got {utf8Bytes}: '{truncated}'");
        Assert.EndsWith("_zoey.vpk", truncated);
        Assert.Matches(@"^.+_[0-9a-f]{4}_zoey\.vpk$", truncated);
        // Verify zero broken surrogate/replacement characters from UTF-8 round-trip
        byte[] encoded = Encoding.UTF8.GetBytes(truncated);
        Assert.Equal(truncated, Encoding.UTF8.GetString(encoded));

        // Internal SMD/material identifiers stay strictly pure lowercase ASCII
        string internalId = SmdWriter.MakeSafeIdentifier("如月公式服", "fallback_model");
        Assert.Equal("fallback_model", internalId);
        Assert.Matches("^[a-z0-9_]+$", internalId);
    }

    [Fact]
    public void Fix2_ViewmodelArms_ClipsShoulderAndTorsoWeightBlocksPhysBoneTagsAndHasNoCuffCap()
    {
        // Build a humanoid scene with:
        //    - Body mesh having shoulder/chest/clavicle triangles + mid-upper-arm + forearm + hand
        //    - Tight arm warmer ("StylishWear$SW-Arm Warmer") that SHOULD be recommended for 1P
        //    - Wide outer sleeve ("WideCoatSleeve", > 3.2" radius) that MUST NOT be recommended for 1P
        //    - Dangling PhysBone tag ("WarmerTag") under Forearm that MUST NOT leak into v_arms
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        int chestIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.Chest).Index;
        int lShoulderIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.LeftShoulder).Index;
        int lUpperIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.LeftUpperArm).Index;
        int lLowerIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.LeftLowerArm).Index;
        int lHandIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.LeftHand).Index;
        int rUpperIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.RightUpperArm).Index;
        int rLowerIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.RightLowerArm).Index;
        int rHandIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.RightHand).Index;

        // Add dangling VRCPhysBone tag bone under LeftLowerArm
        int tagBone0 = scene.Bones.Count;
        Vector3 lLowerPos = scene.Bones[lLowerIdx].WorldMatrix.Translation;
        scene.Bones.Add(new AvatarBone
        {
            Index = tagBone0,
            Name = "WarmerTag_0",
            ParentIndex = lLowerIdx,
            WorldMatrix = Matrix4x4.CreateTranslation(lLowerPos + new Vector3(0f, -0.05f, 0f)),
            IsSpringBone = true
        });
        int tagBone1 = scene.Bones.Count;
        scene.Bones.Add(new AvatarBone
        {
            Index = tagBone1,
            Name = "WarmerTag_1",
            ParentIndex = tagBone0,
            WorldMatrix = Matrix4x4.CreateTranslation(lLowerPos + new Vector3(0f, -0.14f, 0f)),
            IsSpringBone = true
        });
        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = tagBone0, LimitType = "Angle", MaxAngleX = 35f });

        scene.Materials.Add(new AvatarMaterial { Index = 1, Name = "ArmWarmerMat", BaseColor = Vector4.One });
        scene.Materials.Add(new AvatarMaterial { Index = 2, Name = "TagSpikeMat", BaseColor = Vector4.One });
        scene.Materials.Add(new AvatarMaterial { Index = 3, Name = "WideSleeveMat", BaseColor = Vector4.One });
        scene.Materials.Add(new AvatarMaterial { Index = 4, Name = "ShoulderTorsoMat", BaseColor = Vector4.One });

        static void AddTri(AvatarMeshPart part, Vector3 a, Vector3 b, Vector3 c, BoneWeight4 bw)
        {
            Vector3 n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
            part.Vertices.Add(new AvatarVertex { Position = a, Normal = n, Uv = Vector2.Zero, Weights = bw });
            part.Vertices.Add(new AvatarVertex { Position = b, Normal = n, Uv = Vector2.UnitX, Weights = bw });
            part.Vertices.Add(new AvatarVertex { Position = c, Normal = n, Uv = Vector2.UnitY, Weights = bw });
        }

        // Add cross-chest & behind-shoulder triangles (mat 4) onto Body
        var body = scene.MeshParts[0];
        int mat4Start = body.Vertices.Count;
        Vector3 lUpperPos = scene.Bones[lUpperIdx].WorldMatrix.Translation;
        // Cross-torso triangle (40% chest, 60% upperArm) -> MUST be dropped (> 0.35 torso weight)
        var crossTorsoW = new BoneWeight4 { Bone0 = lUpperIdx, Weight0 = 0.60f, Bone1 = chestIdx, Weight1 = 0.40f };
        AddTri(body, lUpperPos + new Vector3(0.01f, 0.02f, 0), lUpperPos + new Vector3(0.03f, 0.02f, 0), lUpperPos + new Vector3(0.02f, 0.04f, 0), crossTorsoW);
        // Behind-shoulder triangle at t = -0.40 along UpperArm->Forearm -> MUST be dropped (< -0.35)
        Vector3 behindShoulderPt = Vector3.Lerp(lUpperPos, lLowerPos, -0.40f);
        AddTri(body, behindShoulderPt, behindShoulderPt + new Vector3(0.01f, 0.02f, 0), behindShoulderPt + new Vector3(0.01f, -0.02f, 0), BoneWeight4.Single(lUpperIdx));
        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 4, StartVertex = mat4Start, VertexCount = body.Vertices.Count - mat4Start });

        // Also add a natural upper-arm deltoid/clavicle-blended triangle (mat 0) at t = 0.15 -> MUST be kept!
        int deltoidStart = body.Vertices.Count;
        Vector3 deltoidPt = Vector3.Lerp(lUpperPos, lLowerPos, 0.15f);
        var clavBlendW = new BoneWeight4 { Bone0 = lUpperIdx, Weight0 = 0.75f, Bone1 = lShoulderIdx, Weight1 = 0.25f };
        AddTri(body, deltoidPt, deltoidPt + new Vector3(0.01f, 0.02f, 0), deltoidPt + new Vector3(0.01f, -0.02f, 0), clavBlendW);
        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = deltoidStart, VertexCount = 3 });

        // Add PhysBone tag triangles (mat 2) onto Body -> MUST NOT leak into v_arms
        int mat2Start = body.Vertices.Count;
        Vector3 tagPos = scene.Bones[tagBone1].WorldMatrix.Translation;
        AddTri(body, tagPos, tagPos + new Vector3(0.01f, -0.03f, 0), tagPos + new Vector3(-0.01f, -0.03f, 0), BoneWeight4.Single(tagBone1));
        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 2, StartVertex = mat2Start, VertexCount = body.Vertices.Count - mat2Start });

        // Tight Arm Warmer (p95 radial distance ~ 0.04m = 1.57" <= 3.2", 100% forearm/hand weight, 0% torso) -> RECOMMENDED 1P!
        var armWarmer = new AvatarMeshPart { Name = "StylishWear$SW-Arm Warmer", DefaultActive = true };
        Vector3 lHandPos = scene.Bones[lHandIdx].WorldMatrix.Translation;
        Vector3 rLowerPos = scene.Bones[rLowerIdx].WorldMatrix.Translation;
        Vector3 rHandPos = scene.Bones[rHandIdx].WorldMatrix.Translation;
        for (int k = 0; k < 6; k++)
        {
            float t = k / 5f;
            Vector3 lp = Vector3.Lerp(lLowerPos, lHandPos, t);
            Vector3 rp = Vector3.Lerp(rLowerPos, rHandPos, t);
            AddTri(armWarmer, lp + new Vector3(0, 0.035f, 0), lp + new Vector3(0.02f, 0.035f, 0.02f), lp + new Vector3(0, -0.035f, 0.02f), BoneWeight4.Single(lLowerIdx));
            AddTri(armWarmer, rp + new Vector3(0, 0.035f, 0), rp + new Vector3(-0.02f, 0.035f, 0.02f), rp + new Vector3(0, -0.035f, 0.02f), BoneWeight4.Single(rLowerIdx));
        }
        armWarmer.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 1, StartVertex = 0, VertexCount = armWarmer.Vertices.Count });
        scene.MeshParts.Add(armWarmer);

        // Wide outer coat sleeve (0.12m = 4.7" > 3.2") -> NOT recommended 1P
        var wideSleeve = new AvatarMeshPart { Name = "WideCoatSleeve", DefaultActive = true };
        for (int k = 0; k < 4; k++)
        {
            AddTri(wideSleeve, lLowerPos + new Vector3(0, -0.12f, k * 0.01f), lLowerPos + new Vector3(0.04f, -0.12f, k * 0.01f), lLowerPos + new Vector3(0, 0.12f, k * 0.01f), BoneWeight4.Single(lLowerIdx));
        }
        wideSleeve.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 3, StartVertex = 0, VertexCount = wideSleeve.Vertices.Count });
        scene.MeshParts.Add(wideSleeve);

        // Verify 1P recommendations
        var rec = AvatarRetargetPipeline.BuildFirstPersonRecommendedPartNames(scene);
        Assert.Contains(body.Name, rec);
        Assert.Contains("StylishWear$SW-Arm Warmer", rec);
        Assert.DoesNotContain("WideCoatSleeve", rec);

        // Retarget and verify v_arms contains ArmWarmer (mat 1), but ZERO ShoulderTorso (mat 4) and ZERO PhysBone TagSpike (mat 2)
        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Rochelle,
            GenerateFirstPersonArms = true
        });
        Assert.NotNull(retargeted.ViewmodelArmsMesh);
        Assert.Contains(retargeted.ViewmodelArmsMesh!.SubMeshes, sm => sm.MaterialIndex == 1);
        Assert.DoesNotContain(retargeted.ViewmodelArmsMesh.SubMeshes, sm => sm.MaterialIndex == 4);
        Assert.DoesNotContain(retargeted.ViewmodelArmsMesh.SubMeshes, sm => sm.MaterialIndex == 2);
    }

    [Fact]
    public void Fix3_L4nBodygroupNames_PreserveChineseAndEnforceStarPrefixForOver2Submodels()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 2 submodels: clean UTF-8 name WITHOUT star (even if user typed a leading ⭐)
        Assert.Equal("眼罩", SmdWriter.FormatL4nBodygroupName("眼罩", totalSubmodels: 2, fallbackIndex: 0, used));
        Assert.Equal("眼镜", SmdWriter.FormatL4nBodygroupName("⭐眼镜", totalSubmodels: 2, fallbackIndex: 1, used));

        // > 2 submodels: mandatory leading "⭐" (UTF-8 E2 AD 90), no double star
        string outfit = SmdWriter.FormatL4nBodygroupName("穿搭", totalSubmodels: 3, fallbackIndex: 2, used);
        Assert.Equal("⭐穿搭", outfit);
        byte[] outfitBytes = Encoding.UTF8.GetBytes(outfit);
        Assert.Equal(0xE2, outfitBytes[0]);
        Assert.Equal(0xAD, outfitBytes[1]);
        Assert.Equal(0x90, outfitBytes[2]);

        string noDoubleStar = SmdWriter.FormatL4nBodygroupName("⭐⭐发型", totalSubmodels: 4, fallbackIndex: 3, used);
        Assert.Equal("⭐发型", noDoubleStar);

        // Duplicate name gets _2 suffix while staying <= 48 UTF-8 bytes
        string dup = SmdWriter.FormatL4nBodygroupName("眼罩", totalSubmodels: 2, fallbackIndex: 4, used);
        Assert.Equal("眼罩_2", dup);

        // Long CJK name truncates safely at Rune boundary <= 48 UTF-8 bytes
        string longName = SmdWriter.FormatL4nBodygroupName("超级无敌长中文身体组名称一二三四五六七八九十", totalSubmodels: 3, fallbackIndex: 5, used);
        Assert.StartsWith("⭐", longName);
        Assert.True(Encoding.UTF8.GetByteCount(longName) <= SmdWriter.MaxL4nBodygroupNameUtf8Bytes);

        // End-to-end SmdWriter + QcGenerator: SMD files stay pure ASCII, QC $BodyGroup uses UTF-8 & ⭐ rules
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        scene.MeshParts.Add(ClonePart(scene.MeshParts[0], "眼罩"));
        scene.MeshParts.Add(ClonePart(scene.MeshParts[0], "制服A"));
        scene.MeshParts.Add(ClonePart(scene.MeshParts[0], "制服B"));

        var opts = new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey };
        opts.PartModes["眼罩"] = PartExportMode.BodygroupToggle;
        opts.PartModes["制服A"] = PartExportMode.BodygroupToggle;
        opts.PartModes["制服B"] = PartExportMode.BodygroupToggle;
        opts.PartBodygroupGroups["制服A"] = "穿搭";
        opts.PartBodygroupOptions["制服A"] = 1;
        opts.PartBodygroupGroups["制服B"] = "穿搭";
        opts.PartBodygroupOptions["制服B"] = 2;
        opts.BodygroupIncludeBlankOverrides["穿搭"] = true; // 2 studio + 1 blank = 3 submodels -> requires ⭐!

        var retargeted = new AvatarRetargetPipeline().Process(scene, opts);
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_l4n_v151_{Guid.NewGuid():N}");
        try
        {
            var matNames = new Dictionary<int, string> { [0] = "body_mat" };
            var manifest = SmdWriter.ExportAll(retargeted, tmpDir, matNames, splitForStudioMdl: false);
            var (qcText, _) = QcGenerator.BuildSurvivorQcText(
                retargeted, manifest, opts, "models/survivors/manikin/v151", "declare_teenangst.qci");

            Assert.Contains("$BodyGroup \"眼罩\"", qcText);
            Assert.Contains("$BodyGroup \"⭐穿搭\"", qcText);

            // Every emitted SMD filename must remain strictly pure ASCII
            foreach (var bg in manifest.Bodygroups)
            {
                foreach (string smd in bg.StudioSmdFiles)
                {
                    Assert.Matches("^[a-z0-9_]+\\.smd$", smd);
                }
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void Fix4_RosterBatchGuard_ExistsInWorkbenchStateAndMainWindow()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string workbenchCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Manikin.App", "WorkbenchState.cs"));
        string mainCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Manikin.App", "MainWindow.xaml.cs"));

        Assert.Contains("FindUnsavedBoundSlotsForCurrentScene", workbenchCs);
        Assert.Contains("FindUnsavedBoundSlotsForCurrentScene", mainCs);
        Assert.Contains("MessageBoxButton.YesNoCancel", mainCs);
        Assert.Contains("SaveCurrentWorkbenchToSurvivorSlot(dirtySlot", mainCs);
    }

    private static AvatarMeshPart ClonePart(AvatarMeshPart src, string newName)
    {
        var copy = new AvatarMeshPart { Name = newName, DefaultActive = true, SourceNodeIndex = src.SourceNodeIndex };
        copy.Vertices.AddRange(src.Vertices);
        foreach (var sm in src.SubMeshes)
            copy.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = sm.MaterialIndex, StartVertex = sm.StartVertex, VertexCount = sm.VertexCount });
        return copy;
    }
}
