using System.Numerics;
using Manikin.Core.Exporters;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Xunit;

namespace Manikin.Tests;

public sealed class LightweightPhysicsAndL4nTests
{
    [Fact]
    public void ConvertOptions_MaxJiggleBoneCount_DefaultsTo72()
    {
        var opts = new ConvertOptions();
        Assert.Equal(72, opts.MaxJiggleBoneCount);
    }

    [Fact]
    public void FrontHairChain_Depth0Rigid_Depth1AntiClipJiggle_Depth2PlusRigid()
    {
        var scene = BuildBaseAvatar(out _, out int head);

        // 4-segment front-hair / bangs chain directly attached to Head
        int b0 = AddBone(scene, "Hair_Front_0", head, new(0f, 1.54f, 0.09f), isSpring: true);
        int b1 = AddBone(scene, "Hair_Front_1", b0, new(0f, 1.49f, 0.11f), isSpring: true);
        int b2 = AddBone(scene, "Hair_Front_2", b1, new(0f, 1.44f, 0.11f), isSpring: true);
        int b3 = AddBone(scene, "Hair_Front_3", b2, new(0f, 1.39f, 0.11f), isSpring: true);

        BindWeightedQuads(scene, b0, quadCount: 4);
        BindWeightedQuads(scene, b1, quadCount: 4);
        BindWeightedQuads(scene, b2, quadCount: 4);
        BindWeightedQuads(scene, b3, quadCount: 4);

        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            PhysBoneChainOverrides = { ["Hair_Front_0"] = true }
        };
        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        var byName = retargeted.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        Assert.False(byName["Hair_Front_0"].IsJiggleBone, "Front-hair depth 0 root must stay rigid to prevent forehead clipping.");
        Assert.True(byName["Hair_Front_1"].IsJiggleBone, "Front-hair depth 1 must be the single curated jigglebone.");
        Assert.False(byName["Hair_Front_2"].IsJiggleBone, "Front-hair depth 2 must stay rigid follower to eliminate micro-tip jitter.");
        Assert.False(byName["Hair_Front_3"].IsJiggleBone, "Front-hair depth 3 must stay rigid follower.");

        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_bangs_{Guid.NewGuid():N}");
        try
        {
            var matNames = new Dictionary<int, string> { [0] = "body_mat" };
            var manifest = SmdWriter.ExportAll(retargeted, tmpDir, matNames, splitForStudioMdl: false);
            var (qcText, jiggleCount) = QcGenerator.BuildSurvivorQcText(
                retargeted, manifest, options, "models/survivors/manikin/test", "declare_teenangst.qci");

            Assert.Equal(1, jiggleCount);
            Assert.DoesNotContain("$JiggleBone \"Hair_Front_0\"", qcText);
            Assert.Contains("$JiggleBone \"Hair_Front_1\"", qcText);
            Assert.Contains("tip_mass 18", qcText);
            Assert.Contains("angle_constraint 15.0", qcText);
            Assert.DoesNotContain("pitch_constraint 0 ", qcText);
            Assert.DoesNotContain("$JiggleBone \"Hair_Front_2\"", qcText);
            Assert.DoesNotContain("$JiggleBone \"Hair_Front_3\"", qcText);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void FourSegmentSkirtChain_KeepsFirstTwoJiggleSegments_AndCutsTipSegments()
    {
        var scene = BuildBaseAvatar(out int hips, out _);

        int s0 = AddBone(scene, "Skirt_Front_0", hips, new(0f, 0.84f, 0.12f), isSpring: true);
        int s1 = AddBone(scene, "Skirt_Front_1", s0, new(0f, 0.72f, 0.15f), isSpring: true);
        int s2 = AddBone(scene, "Skirt_Front_2", s1, new(0f, 0.60f, 0.18f), isSpring: true);
        int s3 = AddBone(scene, "Skirt_Front_3", s2, new(0f, 0.48f, 0.20f), isSpring: true);
        int s4 = AddBone(scene, "Skirt_Front_4", s3, new(0f, 0.36f, 0.22f), isSpring: true);

        BindWeightedQuads(scene, s0, quadCount: 4);
        BindWeightedQuads(scene, s1, quadCount: 4);
        BindWeightedQuads(scene, s2, quadCount: 4);
        BindWeightedQuads(scene, s3, quadCount: 4);
        BindWeightedQuads(scene, s4, quadCount: 4);

        var options = new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey };
        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        var byName = retargeted.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        Assert.True(byName["Skirt_Front_0"].IsJiggleBone, "Skirt depth 0 must jiggle (no stiff iron skirt).");
        Assert.True(byName["Skirt_Front_1"].IsJiggleBone, "Skirt depth 1 must jiggle for soft hem follow.");
        Assert.True(byName["Skirt_Front_2"].IsJiggleBone, "Skirt depth 2 is kept under v0.15.0 4-segment spring chains.");
        Assert.True(byName["Skirt_Front_3"].IsJiggleBone, "Skirt depth 3 is kept under v0.15.0 4-segment spring chains.");
        Assert.False(byName["Skirt_Front_4"].IsJiggleBone, "Skirt depth 4+ must stay rigid follower.");

        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_skirt_{Guid.NewGuid():N}");
        try
        {
            var matNames = new Dictionary<int, string> { [0] = "body_mat" };
            var manifest = SmdWriter.ExportAll(retargeted, tmpDir, matNames, splitForStudioMdl: false);
            var (qcText, jiggleCount) = QcGenerator.BuildSurvivorQcText(
                retargeted, manifest, options, "models/survivors/manikin/test", "declare_teenangst.qci");

            Assert.Equal(4, jiggleCount);
            Assert.Contains("$JiggleBone \"Skirt_Front_0\"", qcText);
            Assert.Contains("$JiggleBone \"Skirt_Front_1\"", qcText);
            Assert.Contains("$JiggleBone \"Skirt_Front_2\"", qcText);
            Assert.Contains("$JiggleBone \"Skirt_Front_3\"", qcText);
            Assert.DoesNotContain("$JiggleBone \"Skirt_Front_4\"", qcText);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void MaxJiggleBoneCount_RetainsHighestSubtreeWeightPrimaryChains()
    {
        var scene = BuildBaseAvatar(out int hips, out _);

        // 2 heavy primary skirt chains (4 jigglebones total: depth 0 & 1 each)
        var primaryNames = new List<string>();
        for (int c = 0; c < 2; c++)
        {
            int p = hips;
            for (int seg = 0; seg < 2; seg++)
            {
                string name = $"Skirt_Primary_{c}_{seg}";
                primaryNames.Add(name);
                p = AddBone(scene, name, p, new((c - 0.5f) * 0.14f, 0.84f - seg * 0.12f, 0.14f), isSpring: true);
                BindWeightedQuads(scene, p, quadCount: 12);
            }
        }

        // 5 lightweight charm/ribbon chains (10 eligible jigglebones total)
        var minorNames = new List<string>();
        for (int c = 0; c < 5; c++)
        {
            int p = hips;
            for (int seg = 0; seg < 2; seg++)
            {
                string name = $"Ribbon_Minor_{c}_{seg}";
                minorNames.Add(name);
                p = AddBone(scene, name, p, new((c - 2) * 0.06f, 0.88f - seg * 0.08f, -0.14f), isSpring: true);
                BindWeightedQuads(scene, p, quadCount: 1);
            }
        }

        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MaxJiggleBoneCount = 4
        };
        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        var jiggleBones = retargeted.ProportionSkeleton.Where(b => b.IsJiggleBone).ToList();

        Assert.Equal(4, jiggleBones.Count);
        foreach (string primary in primaryNames)
        {
            Assert.Contains(jiggleBones, b => b.Name.Equals(primary, StringComparison.OrdinalIgnoreCase));
        }
        foreach (string minor in minorNames)
        {
            Assert.DoesNotContain(jiggleBones, b => b.Name.Equals(minor, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void L4nBodygroup_SameGroupSameOptionMergesWithBlank_TwoOptionsSwapWithoutBlank()
    {
        var scene = BuildBaseAvatar(out _, out _);
        scene.MeshParts.Add(ClonePart(scene.MeshParts[0], "Coat_Main"));
        scene.MeshParts.Add(ClonePart(scene.MeshParts[0], "Coat_Ribbon"));
        scene.MeshParts.Add(ClonePart(scene.MeshParts[0], "Hair_StyleA_Base"));
        scene.MeshParts.Add(ClonePart(scene.MeshParts[0], "Hair_StyleA_Bangs"));
        scene.MeshParts.Add(ClonePart(scene.MeshParts[0], "Hair_StyleB"));

        var options = new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey };

        // Same group ("coat") + same OptionIndex (1) => merged into 1 SMD with blank toggle
        options.PartModes["Coat_Main"] = PartExportMode.BodygroupToggle;
        options.PartModes["Coat_Ribbon"] = PartExportMode.BodygroupToggle;
        options.PartBodygroupGroups["Coat_Main"] = "coat";
        options.PartBodygroupOptions["Coat_Main"] = 1;
        options.PartBodygroupGroups["Coat_Ribbon"] = "coat";
        options.PartBodygroupOptions["Coat_Ribbon"] = 1;

        // Same group ("hair") + Option 1 (2 merged parts) vs Option 2 (1 part) => 2 SMDs, default NO blank
        options.PartModes["Hair_StyleA_Base"] = PartExportMode.BodygroupToggle;
        options.PartModes["Hair_StyleA_Bangs"] = PartExportMode.BodygroupToggle;
        options.PartModes["Hair_StyleB"] = PartExportMode.BodygroupToggle;
        options.PartBodygroupGroups["Hair_StyleA_Base"] = "hair";
        options.PartBodygroupOptions["Hair_StyleA_Base"] = 1;
        options.PartBodygroupGroups["Hair_StyleA_Bangs"] = "hair";
        options.PartBodygroupOptions["Hair_StyleA_Bangs"] = 1;
        options.PartBodygroupGroups["Hair_StyleB"] = "hair";
        options.PartBodygroupOptions["Hair_StyleB"] = 2;

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_l4n_merge_{Guid.NewGuid():N}");
        try
        {
            var matNames = new Dictionary<int, string> { [0] = "body_mat" };
            var manifest = SmdWriter.ExportAll(retargeted, tmpDir, matNames, splitForStudioMdl: false);

            Assert.Equal(2, manifest.Bodygroups.Count);

            var coatGroup = Assert.Single(manifest.Bodygroups, g => g.Name == "coat");
            Assert.Single(coatGroup.StudioSmdFiles);
            Assert.True(coatGroup.IncludeBlank, "Single-option merged L4N set must include blank so it can be toggled off.");
            string coatSmdPath = Path.Combine(tmpDir, coatGroup.StudioSmdFiles[0]);
            Assert.True(File.Exists(coatSmdPath));
            // 2 merged parts x 2 triangles each = 4 triangles
            int coatMatLines = File.ReadAllLines(coatSmdPath).Count(l => l.Trim() == "body_mat");
            Assert.Equal(4, coatMatLines);

            var hairGroup = Assert.Single(manifest.Bodygroups, g => g.Name == "hair");
            Assert.Equal(2, hairGroup.StudioSmdFiles.Count);
            Assert.False(hairGroup.IncludeBlank, "Dual-option hairstyle swap must omit blank by default to avoid bald state.");
            int hairOpt1Tris = File.ReadAllLines(Path.Combine(tmpDir, hairGroup.StudioSmdFiles[0])).Count(l => l.Trim() == "body_mat");
            int hairOpt2Tris = File.ReadAllLines(Path.Combine(tmpDir, hairGroup.StudioSmdFiles[1])).Count(l => l.Trim() == "body_mat");
            Assert.Equal(4, hairOpt1Tris);
            Assert.Equal(2, hairOpt2Tris);

            var (qcText, _) = QcGenerator.BuildSurvivorQcText(
                retargeted, manifest, options, "models/survivors/manikin/test", "declare_teenangst.qci");

            // Check $BodyGroup "coat" has blank, while $BodyGroup "hair" does NOT have blank
            string coatBlock = ExtractBodygroupBlock(qcText, "coat");
            Assert.Contains($"studio \"{coatGroup.StudioSmdFiles[0]}\"", coatBlock);
            Assert.Contains("blank", coatBlock);

            string hairBlock = ExtractBodygroupBlock(qcText, "hair");
            Assert.Contains($"studio \"{hairGroup.StudioSmdFiles[0]}\"", hairBlock);
            Assert.Contains($"studio \"{hairGroup.StudioSmdFiles[1]}\"", hairBlock);
            Assert.DoesNotContain("blank", hairBlock);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static string ExtractBodygroupBlock(string qcText, string groupName)
    {
        string header = $"$BodyGroup \"{groupName}\"";
        int start = qcText.IndexOf(header, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing {header} in QC.");
        int end = qcText.IndexOf('}', start);
        Assert.True(end > start, $"Unterminated {header} block in QC.");
        return qcText[start..(end + 1)];
    }

    private static AvatarScene BuildBaseAvatar(out int hips, out int head)
    {
        var scene = new AvatarScene
        {
            Name = "PhysicsL4nTestAvatar",
            SourcePath = "synthetic.vrm",
            SourceFormat = "VRM/glTF"
        };

        hips = AddBone(scene, "Hips", -1, new(0, 0.90f, 0), HumanoidBone.Hips);
        int spine = AddBone(scene, "Spine", hips, new(0, 1.02f, 0), HumanoidBone.Spine);
        int chest = AddBone(scene, "Chest", spine, new(0, 1.18f, 0), HumanoidBone.Chest);
        int upperChest = AddBone(scene, "UpperChest", chest, new(0, 1.30f, 0), HumanoidBone.UpperChest);
        int neck = AddBone(scene, "Neck", upperChest, new(0, 1.40f, 0), HumanoidBone.Neck);
        head = AddBone(scene, "Head", neck, new(0, 1.52f, 0), HumanoidBone.Head);

        int lThigh = AddBone(scene, "LeftUpperLeg", hips, new(0.09f, 0.86f, 0), HumanoidBone.LeftUpperLeg);
        int lCalf = AddBone(scene, "LeftLowerLeg", lThigh, new(0.09f, 0.45f, 0), HumanoidBone.LeftLowerLeg);
        int lFoot = AddBone(scene, "LeftFoot", lCalf, new(0.09f, 0.08f, 0), HumanoidBone.LeftFoot);
        AddBone(scene, "LeftToes", lFoot, new(0.09f, 0.02f, 0.12f), HumanoidBone.LeftToes);

        int rThigh = AddBone(scene, "RightUpperLeg", hips, new(-0.09f, 0.86f, 0), HumanoidBone.RightUpperLeg);
        int rCalf = AddBone(scene, "RightLowerLeg", rThigh, new(-0.09f, 0.45f, 0), HumanoidBone.RightLowerLeg);
        int rFoot = AddBone(scene, "RightFoot", rCalf, new(-0.09f, 0.08f, 0), HumanoidBone.RightFoot);
        AddBone(scene, "RightToes", rFoot, new(-0.09f, 0.02f, 0.12f), HumanoidBone.RightToes);

        int lShoulder = AddBone(scene, "LeftShoulder", upperChest, new(0.06f, 1.35f, 0), HumanoidBone.LeftShoulder);
        int lUpperArm = AddBone(scene, "LeftUpperArm", lShoulder, new(0.16f, 1.33f, 0), HumanoidBone.LeftUpperArm);
        int lLowerArm = AddBone(scene, "LeftLowerArm", lUpperArm, new(0.40f, 1.33f, 0), HumanoidBone.LeftLowerArm);
        AddBone(scene, "LeftHand", lLowerArm, new(0.62f, 1.33f, 0), HumanoidBone.LeftHand);

        int rShoulder = AddBone(scene, "RightShoulder", upperChest, new(-0.06f, 1.35f, 0), HumanoidBone.RightShoulder);
        int rUpperArm = AddBone(scene, "RightUpperArm", rShoulder, new(-0.16f, 1.33f, 0), HumanoidBone.RightUpperArm);
        int rLowerArm = AddBone(scene, "RightLowerArm", rUpperArm, new(-0.40f, 1.33f, 0), HumanoidBone.RightLowerArm);
        AddBone(scene, "RightHand", rLowerArm, new(-0.62f, 1.33f, 0), HumanoidBone.RightHand);

        scene.Materials.Add(new AvatarMaterial
        {
            Index = 0,
            Name = "BodyMat",
            MainTexture = new AvatarTexture
            {
                Name = "body_tex",
                EncodedBytes = BakedBundleAndMaterialTests.CreateTinyValidPng(235, 200, 185, 255)
            }
        });

        var body = new AvatarMeshPart { Name = "Body", SourceNodeIndex = hips };
        AddQuad(body, new(-0.15f, 0.85f, 0.08f), new(0.15f, 0.85f, 0.08f), new(0.15f, 1.38f, 0.08f), new(-0.15f, 1.38f, 0.08f), BoneWeight4.Single(hips));
        AddQuad(body, new(0.04f, 0.0f, 0.0f), new(0.14f, 0.0f, 0.0f), new(0.14f, 0.10f, 0.0f), new(0.04f, 0.10f, 0.0f), BoneWeight4.Single(lFoot));
        AddQuad(body, new(-0.14f, 0.0f, 0.0f), new(-0.04f, 0.0f, 0.0f), new(-0.04f, 0.10f, 0.0f), new(-0.14f, 0.10f, 0.0f), BoneWeight4.Single(rFoot));
        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = body.Vertices.Count });
        scene.MeshParts.Add(body);
        return scene;
    }

    private static int AddBone(AvatarScene scene, string name, int parent, Vector3 worldPos, HumanoidBone role = HumanoidBone.None, bool isSpring = false)
    {
        int idx = scene.Bones.Count;
        Vector3 parentPos = parent >= 0 ? scene.Bones[parent].WorldMatrix.Translation : Vector3.Zero;
        scene.Bones.Add(new AvatarBone
        {
            Index = idx,
            ParentIndex = parent,
            Name = name,
            LocalPosition = worldPos - parentPos,
            LocalRotation = Quaternion.Identity,
            LocalScale = Vector3.One,
            WorldMatrix = Matrix4x4.CreateTranslation(worldPos),
            HumanoidRole = role,
            IsSpringBone = isSpring
        });
        return idx;
    }

    private static void BindWeightedQuads(AvatarScene scene, int boneIdx, int quadCount)
    {
        var body = scene.MeshParts[0];
        var bp = scene.Bones[boneIdx].WorldMatrix.Translation;
        for (int i = 0; i < quadCount; i++)
        {
            float off = i * 0.002f;
            AddQuad(
                body,
                bp + new Vector3(-0.02f, -0.02f, off),
                bp + new Vector3(0.02f, -0.02f, off),
                bp + new Vector3(0.02f, 0.02f, off),
                bp + new Vector3(-0.02f, 0.02f, off),
                BoneWeight4.Single(boneIdx));
        }
        body.SubMeshes[0] = new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = body.Vertices.Count };
    }

    private static void AddQuad(AvatarMeshPart part, Vector3 a, Vector3 b, Vector3 c, Vector3 d, BoneWeight4 w)
    {
        Vector3 n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
        part.Vertices.Add(new AvatarVertex { Position = a, Normal = n, Uv = new(0, 0), Weights = w });
        part.Vertices.Add(new AvatarVertex { Position = b, Normal = n, Uv = new(1, 0), Weights = w });
        part.Vertices.Add(new AvatarVertex { Position = c, Normal = n, Uv = new(1, 1), Weights = w });
        part.Vertices.Add(new AvatarVertex { Position = a, Normal = n, Uv = new(0, 0), Weights = w });
        part.Vertices.Add(new AvatarVertex { Position = c, Normal = n, Uv = new(1, 1), Weights = w });
        part.Vertices.Add(new AvatarVertex { Position = d, Normal = n, Uv = new(0, 1), Weights = w });
    }

    private static AvatarMeshPart ClonePart(AvatarMeshPart src, string newName)
    {
        var p = new AvatarMeshPart { Name = newName, SourceNodeIndex = src.SourceNodeIndex };
        p.Vertices.AddRange(src.Vertices.Take(6));
        p.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = p.Vertices.Count });
        return p;
    }
}
