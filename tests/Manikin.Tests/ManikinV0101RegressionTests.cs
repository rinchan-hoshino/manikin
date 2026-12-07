using System.IO.Compression;
using System.Numerics;
using System.Text;
using Manikin.Core.Compiler;
using Manikin.Core.Exporters;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

public sealed class ManikinV0101RegressionTests
{
    [Fact]
    public void QcGenerator_NeverEmitsStandaloneOpenBraceLines_ForNekoMdlCompatibility()
    {
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 2, extraDecorBones: 0);

        // Add facial blendshape so $Model + flexfile blocks are emitted
        var bodyPart = scene.MeshParts[0];
        bodyPart.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "blink",
            VertexIndices = Enumerable.Range(0, bodyPart.Vertices.Count).ToArray(),
            PositionDeltas = Enumerable.Repeat(new Vector3(0f, -0.005f, 0f), bodyPart.Vertices.Count).ToArray(),
            NormalDeltas = new Vector3[bodyPart.Vertices.Count]
        });

        // Add a toggleable accessory part so $BodyGroup block is emitted
        int headIdx = scene.Bones.FindIndex(b => b.HumanoidRole == HumanoidBone.Head);
        var hatPart = new AvatarMeshPart
        {
            Name = "HatAccessory",
            DefaultActive = true,
        };
        var w = new BoneWeight4 { Bone0 = headIdx, Weight0 = 1f };
        hatPart.Vertices.Add(new AvatarVertex { Position = new Vector3(-0.08f, 1.62f, 0f), Normal = Vector3.UnitY, Uv = Vector2.Zero, Weights = w });
        hatPart.Vertices.Add(new AvatarVertex { Position = new Vector3( 0.08f, 1.62f, 0f), Normal = Vector3.UnitY, Uv = Vector2.UnitX, Weights = w });
        hatPart.Vertices.Add(new AvatarVertex { Position = new Vector3( 0.00f, 1.72f, 0f), Normal = Vector3.UnitY, Uv = Vector2.UnitY, Weights = w });
        hatPart.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = 3 });
        scene.MeshParts.Add(hatPart);

        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            EnableJiggleBones = true,
            MaxJiggleBoneCount = 8,
            PartModes = new Dictionary<string, PartExportMode>(StringComparer.OrdinalIgnoreCase)
            {
                ["HatAccessory"] = PartExportMode.BodygroupToggle
            }
        };

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        string tmpDir = Path.Combine(Path.GetTempPath(), "manikin_v0101_qc_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmpDir);
            var manifest = SmdWriter.ExportAll(
                retargeted,
                tmpDir,
                new Dictionary<int, string> { [0] = "body_mat" },
                splitForStudioMdl: true);
            var (qcText, _) = QcGenerator.BuildSurvivorQcText(
                retargeted,
                manifest,
                options,
                "models/survivors/test_v0101/",
                "declare_teenangst.qci");

            Assert.Contains("$CollisionJoints", qcText, StringComparison.Ordinal);
            Assert.Contains("$BodyGroup", qcText, StringComparison.Ordinal);
            Assert.Contains("$JiggleBone", qcText, StringComparison.Ordinal);

            string[] lines = qcText.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                Assert.False(
                    trimmed == "{",
                    $"Standalone '{{' line found at QC line {i + 1}, which breaks nekomdl.exe parser:\n{lines[Math.Max(0, i - 1)]}\n{lines[i]}");
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void ModelCompiler_ExtractCompilerErrorSummary_PrioritizesErrorLinesAndFallsBackToTail()
    {
        const string errorLog = """
            qdir:    "C:\tmp\work\"
            gamedir: "C:\tmp\sandbox\"
            g_path:  "survivor_teenangst.qc"
            ERROR: c:\tmp\work\survivor_teenangst.qc(42): - bad command {
            ERROR: Aborted Processing on 'survivors/survivor_teenangst.mdl'
            """;

        string summary = ModelCompiler.ExtractCompilerErrorSummary(errorLog);
        Assert.Contains("ERROR: c:\\tmp\\work\\survivor_teenangst.qc(42): - bad command {", summary, StringComparison.Ordinal);
        Assert.Contains("ERROR: Aborted Processing", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("qdir:", summary, StringComparison.Ordinal);

        const string noErrorLog = "line01\nline02\nline03\nline04\nline05\nline06\nline07\nline08\nline09\nline10";
        string tailSummary = ModelCompiler.ExtractCompilerErrorSummary(noErrorLog);
        Assert.DoesNotContain("line01", tailSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("line02", tailSummary, StringComparison.Ordinal);
        Assert.Contains("line03", tailSummary, StringComparison.Ordinal);
        Assert.Contains("line10", tailSummary, StringComparison.Ordinal);
        Assert.Equal(string.Empty, ModelCompiler.ExtractCompilerErrorSummary("   "));
    }

    [Fact]
    public async Task UnityAutoBakeService_ImportUnityProject_DirectCacheHitSkipsListAvatarsIpc()
    {
        string tmpProject = Path.Combine(Path.GetTempPath(), "manikin_v0101_cache_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tmpProject, "Assets"));
            Directory.CreateDirectory(Path.Combine(tmpProject, "ProjectSettings"));
            Directory.CreateDirectory(Path.Combine(tmpProject, "Packages"));
            File.WriteAllText(Path.Combine(tmpProject, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 2022.3.22f1\n");
            File.WriteAllText(Path.Combine(tmpProject, "Packages", "manifest.json"), "{}\n");
            File.WriteAllText(Path.Combine(tmpProject, "Assets", "Demo.unity"), "%YAML 1.1\n");

            const string entryId = "Scene|Assets/Demo.unity|DemoAvatar";
            string fakeZip = Path.Combine(tmpProject, "temp_baked.manikin.zip");
            CreateMinimalBakedBundle(fakeZip, "DemoAvatar", UnityAutoBakeService.ExpectedBridgeVersion);

            var stored = await UnityBakeCache.GetOrBakeAsync(
                tmpProject,
                entryId,
                "DemoAvatar",
                forceRebake: false,
                _ => Task.FromResult(fakeZip));
            Assert.True(File.Exists(stored.ZipPath));

            var progressMsgs = new List<string>();
            var progress = new SyncProgress(progressMsgs);

            // Provide a deliberately nonexistent Unity executable: if ListAvatarsAsync or Unity launch
            // were invoked, this would fail or throw; direct cache hit must succeed immediately.
            var svc = new UnityAutoBakeService();
            var scene = svc.ImportUnityProject(
                tmpProject,
                entryId: entryId,
                customUnityExePath: Path.Combine(tmpProject, "nonexistent_unity_editor.exe"),
                progress: progress,
                forceRebake: false);

            Assert.Equal("DemoAvatar", scene.Name);
            Assert.Equal(entryId, scene.SelectedEntryId);
            Assert.Contains(scene.Diagnostics, d => d.Contains("skipped ListAvatarsAsync IPC", StringComparison.Ordinal));
            Assert.Contains(UnityBakeCache.CacheHitProgressMessage, progressMsgs);
        }
        finally
        {
            if (Directory.Exists(tmpProject)) Directory.Delete(tmpProject, recursive: true);
        }
    }

    [Fact]
    public void AvatarRetargetPipeline_RetargetLegChainAndTwoPassConstraints_StraightenBentKneeAndPropagateAccessories()
    {
        var scene = BuildBentLegAndConstraintScene();
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            EnableJiggleBones = false,
            GenerateFirstPersonArms = false,
        };

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);

        // 1. RetargetLegChain must straighten a bent bind-pose knee so calf is aligned below thigh
        var thighBone = retargeted.ProportionSkeleton.First(b => b.Name == "ValveBiped.Bip01_L_Thigh");
        var calfBone = retargeted.ProportionSkeleton.First(b => b.Name == "ValveBiped.Bip01_L_Calf");
        var footBone = retargeted.ProportionSkeleton.First(b => b.Name == "ValveBiped.Bip01_L_Foot");

        Vector3 upperDir = Vector3.Normalize(calfBone.WorldPosition - thighBone.WorldPosition);
        Vector3 lowerDir = Vector3.Normalize(footBone.WorldPosition - calfBone.WorldPosition);
        float legStraightDot = Vector3.Dot(upperDir, lowerDir);
        Assert.True(
            legStraightDot > 0.96f,
            $"Expected straightened leg dot > 0.96, got {legStraightDot:F4} (thigh={thighBone.WorldPosition}, calf={calfBone.WorldPosition}, foot={footBone.WorldPosition})");

        // 2. Two-pass PositionConstraint (CardiganF driven by LeftLowerArm) -> RotationConstraint (Collar driven by CardiganF)
        //    must have Unity Y-up -> Source Z-up axis mapping (Unity Y -> Source Z, Unity Z -> Source Y).
        var posCon = retargeted.BoneConstraints.FirstOrDefault(c => c.Type == BoneConstraintType.Position);
        Assert.NotNull(posCon);
        Assert.True(posCon!.AffectsPositionX);
        Assert.False(posCon.AffectsPositionY);
        Assert.True(posCon.AffectsPositionZ);

        var rotCon = retargeted.BoneConstraints.FirstOrDefault(c => c.Type == BoneConstraintType.Rotation);
        Assert.NotNull(rotCon);
        Assert.False(rotCon!.AffectsRotationX);
        Assert.True(rotCon.AffectsRotationY);
        Assert.False(rotCon.AffectsRotationZ);
    }

    [Fact]
    public void UnityBridgeV14_EvaluatesOnlyFxLayerAndRestoresCleanHumanoidPose()
    {
        Assert.Equal(22, UnityAutoBakeService.ExpectedBridgeVersion);
        string code = UnityAutoBakeService.LoadEmbeddedBridgeScript();
        Assert.Contains("public const int BridgeVersion = 22;", code, StringComparison.Ordinal);
        Assert.Contains("string[] orderedLayerTypes = { \"FX\" };", code, StringComparison.Ordinal);
        Assert.Contains("EvaluateInitialAvatarStateWithPlayableGraph", code, StringComparison.Ordinal);
    }

    private sealed class SyncProgress(List<string> sink) : IProgress<string>
    {
        public void Report(string value) => sink.Add(value);
    }

    private static void CreateMinimalBakedBundle(string zipPath, string avatarName, int bridgeVersion)
    {
        using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        var manifestEntry = zip.CreateEntry("manifest.json");
        using (var sw = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(false)))
        {
            sw.Write($$"""
            {
              "format": "manikin-baked",
              "version": 2,
              "bridgeVersion": {{bridgeVersion}},
              "avatarName": "{{avatarName}}",
              "bones": [
                { "name": "Hips", "parentIndex": -1, "humanoidRole": "Hips", "worldPosition": [0, 0.9, 0], "worldRotation": [0, 0, 0, 1] },
                { "name": "Head", "parentIndex": 0, "humanoidRole": "Head", "worldPosition": [0, 1.5, 0], "worldRotation": [0, 0, 0, 1] }
              ],
              "materials": [
                { "name": "Mat0", "alphaMode": "Opaque", "baseColor": [1, 1, 1, 1] }
              ],
              "meshes": [
                { "name": "Body", "file": "meshes/mesh_0.bin", "defaultActive": true }
              ]
            }
            """);
        }

        // Write a minimal valid v2 mesh binary (3 vertices, 1 submesh with 1 triangle)
        var meshEntry = zip.CreateEntry("meshes/mesh_0.bin");
        using var bw = new BinaryWriter(meshEntry.Open());
        bw.Write(Encoding.ASCII.GetBytes("MNKM")); // magic
        bw.Write((int)2); // version
        bw.Write((int)3); // vertexCount
        for (int i = 0; i < 3; i++)
        {
            bw.Write(i == 1 ? 0.1f : 0f); bw.Write(1.5f + (i == 2 ? 0.1f : 0f)); bw.Write(0f); // pos
            bw.Write(0f); bw.Write(0f); bw.Write(1f); // normal
            bw.Write(0f); bw.Write(0f); // uv
            bw.Write((int)0); bw.Write((int)0); bw.Write((int)0); bw.Write((int)0); // bone indices
            bw.Write(1f); bw.Write(0f); bw.Write(0f); bw.Write(0f); // bone weights
        }
        bw.Write((int)1); // submeshCount
        bw.Write((int)0); // materialIndex
        bw.Write((int)3); // indexCount
        bw.Write((int)0); bw.Write((int)1); bw.Write((int)2);
        bw.Write((int)0); // blendshapeCount
    }

    private static AvatarScene BuildBentLegAndConstraintScene()
    {
        var scene = new AvatarScene { Name = "V0101BentLegTest", SourceFormat = "NDMF Baked" };
        scene.Materials.Add(new AvatarMaterial { Index = 0, Name = "BodyMat", BaseColor = Vector4.One });

        int hips = AddBone(scene, "Hips", -1, new Vector3(0f, 0.90f, 0f), HumanoidBone.Hips);
        int spine = AddBone(scene, "Spine", hips, new Vector3(0f, 1.02f, 0f), HumanoidBone.Spine);
        int chest = AddBone(scene, "Chest", spine, new Vector3(0f, 1.18f, 0f), HumanoidBone.Chest);
        int neck = AddBone(scene, "Neck", chest, new Vector3(0f, 1.36f, 0f), HumanoidBone.Neck);
        int head = AddBone(scene, "Head", neck, new Vector3(0f, 1.45f, 0f), HumanoidBone.Head);

        int lShoulder = AddBone(scene, "LeftShoulder", chest, new Vector3(0.06f, 1.32f, 0f), HumanoidBone.LeftShoulder);
        int lUpperArm = AddBone(scene, "LeftUpperArm", lShoulder, new Vector3(0.14f, 1.30f, 0f), HumanoidBone.LeftUpperArm);
        int lLowerArm = AddBone(scene, "LeftLowerArm", lUpperArm, new Vector3(0.38f, 1.30f, 0f), HumanoidBone.LeftLowerArm);
        AddBone(scene, "LeftHand", lLowerArm, new Vector3(0.60f, 1.30f, 0f), HumanoidBone.LeftHand);

        int rShoulder = AddBone(scene, "RightShoulder", chest, new Vector3(-0.06f, 1.32f, 0f), HumanoidBone.RightShoulder);
        int rUpperArm = AddBone(scene, "RightUpperArm", rShoulder, new Vector3(-0.14f, 1.30f, 0f), HumanoidBone.RightUpperArm);
        int rLowerArm = AddBone(scene, "RightLowerArm", rUpperArm, new Vector3(-0.38f, 1.30f, 0f), HumanoidBone.RightLowerArm);
        AddBone(scene, "RightHand", rLowerArm, new Vector3(-0.60f, 1.30f, 0f), HumanoidBone.RightHand);

        // In Unity (+Z forward), a bent knee pushes LowerLeg forward (+Z) and pulls Foot back (-Z)
        int lUpperLeg = AddBone(scene, "LeftUpperLeg", hips, new Vector3(0.09f, 0.85f, 0f), HumanoidBone.LeftUpperLeg);
        int lLowerLeg = AddBone(scene, "LeftLowerLeg", lUpperLeg, new Vector3(0.09f, 0.48f, 0.16f), HumanoidBone.LeftLowerLeg);
        AddBone(scene, "LeftFoot", lLowerLeg, new Vector3(0.09f, 0.06f, -0.10f), HumanoidBone.LeftFoot);

        int rUpperLeg = AddBone(scene, "RightUpperLeg", hips, new Vector3(-0.09f, 0.85f, 0f), HumanoidBone.RightUpperLeg);
        int rLowerLeg = AddBone(scene, "RightLowerLeg", rUpperLeg, new Vector3(-0.09f, 0.48f, 0.16f), HumanoidBone.RightLowerLeg);
        AddBone(scene, "RightFoot", rLowerLeg, new Vector3(-0.09f, 0.06f, -0.10f), HumanoidBone.RightFoot);

        int cardiganF = AddBone(scene, "CardiganF.L", chest, new Vector3(0.28f, 1.26f, 0f), HumanoidBone.None);
        int collar = AddBone(scene, "SailorCollar.L", chest, new Vector3(0.18f, 1.34f, 0f), HumanoidBone.None);

        var posConstraint = new BoneConstraintSpec
        {
            Type = BoneConstraintType.Position,
            TargetBoneIndex = cardiganF,
            GlobalWeight = 1.0f,
            AffectsPositionX = true,
            AffectsPositionY = true,
            AffectsPositionZ = false,
        };
        posConstraint.Sources.Add(new BoneConstraintSourceSpec(lLowerArm, 1.0f));
        scene.Constraints.Add(posConstraint);

        var rotConstraint = new BoneConstraintSpec
        {
            Type = BoneConstraintType.Rotation,
            TargetBoneIndex = collar,
            GlobalWeight = 0.8f,
            AffectsRotationX = false,
            AffectsRotationY = false,
            AffectsRotationZ = true,
        };
        rotConstraint.Sources.Add(new BoneConstraintSourceSpec(cardiganF, 1.0f));
        scene.Constraints.Add(rotConstraint);

        var part = new AvatarMeshPart { Name = "Body", DefaultActive = true };
        part.Vertices.Add(new AvatarVertex { Position = new Vector3(-0.12f, 1.50f, 0.05f), Normal = Vector3.UnitZ, Uv = Vector2.Zero, Weights = new BoneWeight4 { Bone0 = head, Weight0 = 1f } });
        part.Vertices.Add(new AvatarVertex { Position = new Vector3( 0.12f, 1.50f, 0.05f), Normal = Vector3.UnitZ, Uv = Vector2.UnitX, Weights = new BoneWeight4 { Bone0 = cardiganF, Weight0 = 1f } });
        part.Vertices.Add(new AvatarVertex { Position = new Vector3( 0.00f, 0.06f, 0.00f), Normal = Vector3.UnitZ, Uv = Vector2.UnitY, Weights = new BoneWeight4 { Bone0 = collar, Weight0 = 1f } });
        part.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = 3 });
        scene.MeshParts.Add(part);

        return scene;
    }

    private static int AddBone(AvatarScene scene, string name, int parentIndex, Vector3 worldPos, HumanoidBone role)
    {
        int idx = scene.Bones.Count;
        Vector3 parentPos = parentIndex >= 0 ? scene.Bones[parentIndex].WorldMatrix.Translation : Vector3.Zero;
        scene.Bones.Add(new AvatarBone
        {
            Index = idx,
            ParentIndex = parentIndex,
            Name = name,
            LocalPosition = worldPos - parentPos,
            LocalRotation = Quaternion.Identity,
            LocalScale = Vector3.One,
            WorldMatrix = Matrix4x4.CreateTranslation(worldPos),
            HumanoidRole = role,
        });
        return idx;
    }

    [Fact]
    public void EmbeddedBridgeScript_HidesWorldFixedFollowerSubtreesByDefault_WhileKeepingBridgeV14()
    {
        var asm = typeof(UnityAutoBakeService).Assembly;
        using var stream = asm.GetManifestResourceStream("UnityBridge.ManikinBakedExporter.cs");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!, Encoding.UTF8);
        string src = reader.ReadToEnd();

        Assert.Contains("public const int BridgeVersion = 22;", src, StringComparison.Ordinal);
        Assert.Contains("private static bool IsWorldFixedFollowerSubtree(Transform t, Transform avatarRoot)", src, StringComparison.Ordinal);
        Assert.Contains("ParentConstraint", src, StringComparison.Ordinal);
        Assert.Contains("PositionConstraint", src, StringComparison.Ordinal);
        Assert.Contains("FreezeToWorld", src, StringComparison.Ordinal);
        Assert.Contains("if (IsWorldFixedFollowerSubtree(rend.transform, avatarRoot))", src, StringComparison.Ordinal);
    }

    [Fact]
    public void CullOccludedBodySkinTriangles_RemovesDeepCoveredArmpitChest_PreservesMarginNeckHandsAndBareLegs()
    {
        var scene = new AvatarScene { Name = "OcclusionCullTest", SourceFormat = "NDMF Baked" };
        scene.Materials.Add(new AvatarMaterial
        {
            Index = 0,
            Name = "Plum_Body",
            AlphaMode = MaterialAlphaMode.Opaque,
            ForceAlphaTest = false,
            BaseColor = Vector4.One,
            HasExplicitUnityMaterial = true
        });
        scene.Materials.Add(new AvatarMaterial
        {
            Index = 1,
            Name = "CatHoodie_Mat",
            AlphaMode = MaterialAlphaMode.Opaque,
            ForceAlphaTest = false,
            BaseColor = Vector4.One,
            HasExplicitUnityMaterial = true
        });
        scene.Materials.Add(new AvatarMaterial
        {
            Index = 2,
            Name = "Lace_Cutout",
            AlphaMode = MaterialAlphaMode.Cutout,
            ForceAlphaTest = true,
            BaseColor = Vector4.One,
            HasExplicitUnityMaterial = true
        });

        int hips = AddBone(scene, "Hips", -1, new Vector3(0f, 0.90f, 0f), HumanoidBone.Hips);
        int spine = AddBone(scene, "Spine", hips, new Vector3(0f, 1.02f, 0f), HumanoidBone.Spine);
        int chest = AddBone(scene, "Chest", spine, new Vector3(0f, 1.18f, 0f), HumanoidBone.Chest);
        int neck = AddBone(scene, "Neck", chest, new Vector3(0f, 1.36f, 0f), HumanoidBone.Neck);
        int rUpperArm = AddBone(scene, "RightUpperArm", chest, new Vector3(-0.14f, 1.30f, 0f), HumanoidBone.RightUpperArm);
        int rHand = AddBone(scene, "RightHand", rUpperArm, new Vector3(-0.52f, 1.30f, 0f), HumanoidBone.RightHand);
        int lUpperLeg = AddBone(scene, "LeftUpperLeg", hips, new Vector3(0.09f, 0.85f, 0f), HumanoidBone.LeftUpperLeg);
        int lLowerLeg = AddBone(scene, "LeftLowerLeg", lUpperLeg, new Vector3(0.09f, 0.48f, 0f), HumanoidBone.LeftLowerLeg);

        // Build a 14x14 grid of 1cm x 1cm quads on Z=0 facing +Z (rows y=0..13, cols x=0..13)
        // representing chest/armpit skin (weighted to Chest + RightUpperArm).
        const int gridW = 14;
        const int gridH = 14;
        const float step = 0.01f; // 1cm
        var body = new AvatarMeshPart { Name = "Body_base", DefaultActive = true };

        static void AddQuad(AvatarMeshPart part, Vector3 p00, Vector3 p10, Vector3 p11, Vector3 p01, Vector3 nrm, BoneWeight4 w)
        {
            part.Vertices.Add(new AvatarVertex { Position = p00, Normal = nrm, Uv = Vector2.Zero, Weights = w });
            part.Vertices.Add(new AvatarVertex { Position = p10, Normal = nrm, Uv = Vector2.UnitX, Weights = w });
            part.Vertices.Add(new AvatarVertex { Position = p11, Normal = nrm, Uv = Vector2.One, Weights = w });
            part.Vertices.Add(new AvatarVertex { Position = p00, Normal = nrm, Uv = Vector2.Zero, Weights = w });
            part.Vertices.Add(new AvatarVertex { Position = p11, Normal = nrm, Uv = Vector2.One, Weights = w });
            part.Vertices.Add(new AvatarVertex { Position = p01, Normal = nrm, Uv = Vector2.UnitY, Weights = w });
        }

        var chestArmWeight = new BoneWeight4 { Bone0 = chest, Weight0 = 0.7f, Bone1 = rUpperArm, Weight1 = 0.3f };
        for (int gy = 0; gy < gridH; gy++)
        {
            for (int gx = 0; gx < gridW; gx++)
            {
                float x0 = gx * step, x1 = (gx + 1) * step;
                float y0 = 1.05f + gy * step, y1 = 1.05f + (gy + 1) * step;
                AddQuad(
                    body,
                    new Vector3(x0, y0, 0f),
                    new Vector3(x1, y0, 0f),
                    new Vector3(x1, y1, 0f),
                    new Vector3(x0, y1, 0f),
                    Vector3.UnitZ,
                    chestArmWeight);
            }
        }

        // Add protected Neck quad and protected RightHand quad (separate X under the same hoodie so they don't weld into chest grid),
        // plus an uncovered bare LeftLowerLeg quad
        AddQuad(body, new Vector3(0.22f, 1.08f, 0f), new Vector3(0.24f, 1.08f, 0f), new Vector3(0.24f, 1.10f, 0f), new Vector3(0.22f, 1.10f, 0f), Vector3.UnitZ, BoneWeight4.Single(neck));
        AddQuad(body, new Vector3(0.26f, 1.08f, 0f), new Vector3(0.28f, 1.08f, 0f), new Vector3(0.28f, 1.10f, 0f), new Vector3(0.26f, 1.10f, 0f), Vector3.UnitZ, BoneWeight4.Single(rHand));
        AddQuad(body, new Vector3(0.08f, 0.45f, 0f), new Vector3(0.10f, 0.45f, 0f), new Vector3(0.10f, 0.48f, 0f), new Vector3(0.08f, 0.48f, 0f), Vector3.UnitZ, BoneWeight4.Single(lLowerLeg));

        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = body.Vertices.Count });
        // Attach a BlendShape spanning both interior and bare-leg vertices to verify lossless index remapping
        body.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "test_shape",
            VertexIndices = [0, body.Vertices.Count - 1],
            PositionDeltas = [new Vector3(0f, 0.001f, 0f), new Vector3(0f, 0.002f, 0f)],
            NormalDeltas = [Vector3.Zero, Vector3.Zero]
        });

        // Build opaque Hoodie hovering 8mm (+Z = 0.008m) over the lower/middle region (x=-0.05..0.32, y=1.00..1.16)
        // leaving top rows gy=11..13 (y=1.16..1.19) exposed as an open neckline!
        var hoodie = new AvatarMeshPart { Name = "CatHoodie", DefaultActive = true };
        AddQuad(
            hoodie,
            new Vector3(-0.05f, 1.00f, 0.008f),
            new Vector3( 0.32f, 1.00f, 0.008f),
            new Vector3( 0.32f, 1.16f, 0.008f),
            new Vector3(-0.05f, 1.16f, 0.008f),
            Vector3.UnitZ,
            chestArmWeight);
        hoodie.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 1, StartVertex = 0, VertexCount = hoodie.Vertices.Count });

        scene.MeshParts.Add(body);
        scene.MeshParts.Add(hoodie);

        // 1. AlwaysVisible opaque hoodie culls deep interior chest/armpit skin while preserving margin & protected zones
        var culledMap = AvatarRetargetPipeline.CullOccludedBodySkinParts(
            scene,
            [(body, PartExportMode.AlwaysVisible), (hoodie, PartExportMode.AlwaysVisible)],
            minCandidateVertices: 100);

        Assert.True(culledMap.TryGetValue(body, out var culledBody), "Expected deep covered body triangles to be culled.");
        Assert.True(culledBody.Vertices.Count < body.Vertices.Count, "Culled body should have fewer vertices.");

        int deepInteriorKept = 0;
        int necklineMarginKept = 0;
        int neckTrisKept = 0;
        int handTrisKept = 0;
        int legTrisKept = 0;

        for (int vi = 0; vi + 2 < culledBody.Vertices.Count; vi += 3)
        {
            var v0 = culledBody.Vertices[vi];
            var v1 = culledBody.Vertices[vi + 1];
            var v2 = culledBody.Vertices[vi + 2];
            Vector3 cen = (v0.Position + v1.Position + v2.Position) / 3f;

            if (v0.Weights.Bone0 == neck) neckTrisKept++;
            else if (v0.Weights.Bone0 == rHand) handTrisKept++;
            else if (v0.Weights.Bone0 == lLowerLeg) legTrisKept++;
            else if (cen.Y < 1.12f && cen.X > 0.03f && cen.X < 0.11f) deepInteriorKept++;
            else if (cen.Y >= 1.135f && cen.Y <= 1.16f) necklineMarginKept++;
        }

        Assert.Equal(0, deepInteriorKept);
        Assert.True(necklineMarginKept > 0, "Expected 3-ring topological safety band near neckline to be preserved.");
        Assert.Equal(2, neckTrisKept);
        Assert.Equal(2, handTrisKept);
        Assert.Equal(2, legTrisKept);

        Assert.Single(culledBody.BlendShapes);
        Assert.All(culledBody.BlendShapes[0].VertexIndices, idx => Assert.InRange(idx, 0, culledBody.Vertices.Count - 1));

        // 1b. Interior pinhole denoising & clothing-not-body guard:
        //     Add a 1-quad (2-tri) crease pinhole in the hoodie over the deep chest AND give the hoodie
        //     Hand + UpperLeg weights (like a long hoodie/coat) without LowerLeg/Foot.
        //     The interior pinhole (< 20 tris) must be denoised and culled, and the hoodie itself must NOT be culled.
        var pinholeHoodie = new AvatarMeshPart { Name = "LongCoat", DefaultActive = true };
        var coatVertWeight = new BoneWeight4 { Bone0 = chest, Weight0 = 0.4f, Bone1 = rUpperArm, Weight1 = 0.3f, Bone2 = rHand, Weight2 = 0.15f, Bone3 = lUpperLeg, Weight3 = 0.15f };
        // Four panels surrounding a tiny 1cm x 1cm hole at x=[0.06..0.07], y=[1.08..1.09]
        AddQuad(pinholeHoodie, new Vector3(-0.05f, 1.00f, 0.008f), new Vector3(0.32f, 1.00f, 0.008f), new Vector3(0.32f, 1.08f, 0.008f), new Vector3(-0.05f, 1.08f, 0.008f), Vector3.UnitZ, coatVertWeight);
        AddQuad(pinholeHoodie, new Vector3(-0.05f, 1.09f, 0.008f), new Vector3(0.32f, 1.09f, 0.008f), new Vector3(0.32f, 1.16f, 0.008f), new Vector3(-0.05f, 1.16f, 0.008f), Vector3.UnitZ, coatVertWeight);
        AddQuad(pinholeHoodie, new Vector3(-0.05f, 1.08f, 0.008f), new Vector3(0.06f, 1.08f, 0.008f), new Vector3(0.06f, 1.09f, 0.008f), new Vector3(-0.05f, 1.09f, 0.008f), Vector3.UnitZ, coatVertWeight);
        AddQuad(pinholeHoodie, new Vector3(0.07f, 1.08f, 0.008f), new Vector3(0.32f, 1.08f, 0.008f), new Vector3(0.32f, 1.09f, 0.008f), new Vector3(0.07f, 1.09f, 0.008f), Vector3.UnitZ, coatVertWeight);
        // Replicate vertices so pinholeHoodie exceeds minCandidateVertices (100) to verify it is NOT classified as body skin
        for (int rep = 0; rep < 6; rep++)
        {
            AddQuad(pinholeHoodie, new Vector3(-0.05f, 1.00f, 0.012f), new Vector3(0.32f, 1.00f, 0.012f), new Vector3(0.32f, 1.08f, 0.012f), new Vector3(-0.05f, 1.08f, 0.012f), Vector3.UnitZ, coatVertWeight);
        }
        pinholeHoodie.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 1, StartVertex = 0, VertexCount = pinholeHoodie.Vertices.Count });

        var pinholeMap = AvatarRetargetPipeline.CullOccludedBodySkinParts(
            scene,
            [(body, PartExportMode.AlwaysVisible), (pinholeHoodie, PartExportMode.AlwaysVisible)],
            minCandidateVertices: 40);

        Assert.True(pinholeMap.TryGetValue(body, out var culledBodyPinhole), "Expected body under pinhole coat to be culled.");
        Assert.False(pinholeMap.ContainsKey(pinholeHoodie), "Long-sleeve outer coat without LowerLeg/Foot weights must NEVER be classified as a body skin candidate.");
        int pinholeInteriorKept = 0;
        for (int vi = 0; vi + 2 < culledBodyPinhole.Vertices.Count; vi += 3)
        {
            var v0 = culledBodyPinhole.Vertices[vi];
            var v1 = culledBodyPinhole.Vertices[vi + 1];
            var v2 = culledBodyPinhole.Vertices[vi + 2];
            Vector3 cen = (v0.Position + v1.Position + v2.Position) / 3f;
            if (v0.Weights.Bone0 == chest && cen.Y < 1.12f && cen.X > 0.03f && cen.X < 0.11f)
                pinholeInteriorKept++;
        }
        Assert.Equal(0, pinholeInteriorKept);

        // 2. Toggleable bodygroup hoodie must NEVER cull underlying skin
        var toggleMap = AvatarRetargetPipeline.CullOccludedBodySkinParts(
            scene,
            [(body, PartExportMode.AlwaysVisible), (hoodie, PartExportMode.BodygroupToggle)],
            minCandidateVertices: 100);
        Assert.Empty(toggleMap);

        // 3. Alpha-Cutout lace material must NEVER cull underlying skin
        hoodie.SubMeshes[0].MaterialIndex = 2;
        var cutoutMap = AvatarRetargetPipeline.CullOccludedBodySkinParts(
            scene,
            [(body, PartExportMode.AlwaysVisible), (hoodie, PartExportMode.AlwaysVisible)],
            minCandidateVertices: 100);
        Assert.Empty(cutoutMap);
    }
}
