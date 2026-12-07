using System.Numerics;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

public class InGameBugfixRegressionTests
{
    [Fact]
    public void PerSurvivorAttachments_EmitAccurateOfficialPistolAndMandatoryMacrosForAll8Survivors()
    {
        string[] requiredNames =
        [
            "pistol", "eholster", "primary", "medkit", "melee",
            "pills", "molotov", "survivor_light", "lfoot", "rfoot"
        ];

        foreach (SurvivorKind kind in Enum.GetValues<SurvivorKind>())
        {
            var surv = SurvivorTemplateCatalog.Get(kind);
            var byName = new Dictionary<string, (string Bone, Vector3 Offset, Vector3 Rotate)>(StringComparer.OrdinalIgnoreCase);

            foreach (string line in surv.Attachments)
            {
                Assert.True(SurvivorTemplateCatalog.TryParseAttachmentMacro(line, out var parsed), $"Failed to parse: {line}");
                byName[parsed.Name] = (parsed.BoneName, parsed.LocalOffset, parsed.RotateAngles);
            }

            foreach (string req in requiredNames)
            {
                Assert.True(byName.ContainsKey(req), $"{kind} missing attachment '{req}'");
                Assert.True(SurvivorTemplateCatalog.TryGetAttachmentMacro(kind, req, out string macro), $"{kind} TryGetAttachmentMacro failed for '{req}'");
                Assert.Contains($"\"{req}\"", macro);
            }
        }

        // Nick (Gambler) pistol must be +X (+3.24 +0.77 -5.86 on R_Thigh outer thigh), Ellis (Mechanic) must be -X (-3.16 1.95 -5.18)
        Assert.True(SurvivorTemplateCatalog.TryGetAttachmentMacro(SurvivorKind.Nick, "pistol", out string nickPistol));
        Assert.True(SurvivorTemplateCatalog.TryParseAttachmentMacro(nickPistol, out var nickParsed));
        Assert.Equal("ValveBiped.Bip01_R_Thigh", nickParsed.BoneName);
        Assert.InRange(nickParsed.LocalOffset.X, 3.20f, 3.28f);
        Assert.InRange(nickParsed.LocalOffset.Y, 0.73f, 0.81f);
        Assert.InRange(nickParsed.LocalOffset.Z, -5.90f, -5.82f);

        Assert.True(SurvivorTemplateCatalog.TryGetAttachmentMacro(SurvivorKind.Ellis, "pistol", out string ellisPistol));
        Assert.True(SurvivorTemplateCatalog.TryParseAttachmentMacro(ellisPistol, out var ellisParsed));
        Assert.Equal("ValveBiped.Bip01_R_Thigh", ellisParsed.BoneName);
        Assert.InRange(ellisParsed.LocalOffset.X, -3.20f, -3.12f);
        Assert.InRange(ellisParsed.LocalOffset.Y, 1.91f, 1.99f);
        Assert.InRange(ellisParsed.LocalOffset.Z, -5.22f, -5.14f);

        // Verify QcGenerator emits +X pistol for Nick and -X pistol for Ellis
        var nickSkel = SurvivorTemplateCatalog.LoadReferenceSkeleton(SurvivorKind.Nick);
        var nickModel = new RetargetedModel(null) { Survivor = SurvivorTemplateCatalog.Get(SurvivorKind.Nick) };
        nickModel.ReferenceSkeleton.AddRange(nickSkel);
        nickModel.ProportionSkeleton.AddRange(nickSkel);
        var manifest = new SmdExportManifest();
        var (nickQc, _) = QcGenerator.BuildSurvivorQcText(nickModel, manifest, new ConvertOptions { TargetSurvivor = SurvivorKind.Nick }, "models/survivors/test", "declare_gambler.qci");
        string nickPistolLine = nickQc.Split('\n').Single(l => l.Contains("$Attachment \"pistol\"", StringComparison.OrdinalIgnoreCase)).Trim();
        Assert.True(SurvivorTemplateCatalog.TryParseAttachmentMacro(nickPistolLine, out var qcNickPistol));
        Assert.True(qcNickPistol.LocalOffset.X > 2.5f, $"Nick QC pistol X must be positive outer thigh, got {qcNickPistol.LocalOffset}");
    }

    [Fact]
    public void VmtNoCullAndVtaFlexRanges_RespectBackCullModeAndClampMouthControllersToUnitRange()
    {
        // MaterialCullMode.Back must NOT emit $nocull; MaterialCullMode.Off emits $nocull; Front omits $nocull
        string backVmt = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/test", "plum_face", enableAlphaTest: false, enableNoCull: false);
        Assert.DoesNotContain("$nocull", backVmt, StringComparison.OrdinalIgnoreCase);

        string offVmt = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/test", "hair_double", enableAlphaTest: false, enableNoCull: true);
        Assert.Contains("\"$nocull\" \"1\"", offVmt, StringComparison.OrdinalIgnoreCase);

        // VTA flexcontroller ranges for jaw_drop and lip_funnel must be clamped to [0, 1]
        var jawBinding = VtaWriter.ResolveControllerBinding("jaw_drop");
        Assert.All(jawBinding.Controllers, c =>
        {
            Assert.Equal(0f, c.RangeMin);
            Assert.Equal(1f, c.RangeMax);
        });
        Assert.Equal("jaw_drop", jawBinding.RuleExpression);

        var funnelBinding = VtaWriter.ResolveControllerBinding("lip_funnel");
        Assert.All(funnelBinding.Controllers, c =>
        {
            Assert.Equal(0f, c.RangeMin);
            Assert.Equal(1f, c.RangeMax);
        });
        Assert.Equal("(right_funneler + left_funneler) * 0.5", funnelBinding.RuleExpression);
    }

    [Fact]
    public void FacialFlexBuilder_PrefersStandardVisemesOverFtVariantsAndCapsDownwardMouthOpening()
    {
        var part = new AvatarMeshPart { Name = "Body" };
        for (int i = 0; i < 3; i++)
        {
            part.Vertices.Add(new AvatarVertex
            {
                Position = new Vector3(0.01f * i, 1.45f, 0.08f),
                Normal = Vector3.UnitZ,
                Uv = new Vector2(0.5f, 0.5f),
                Weights = BoneWeight4.Single(0)
            });
        }

        // Standard vrc.v_aa (moderate 4mm downward) vs extreme vrc.v_aa.FT (25mm downward)
        part.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "vrc.v_aa",
            VertexIndices = [0, 1, 2],
            PositionDeltas = [new Vector3(0, -0.004f, 0), new Vector3(0, -0.004f, 0), new Vector3(0, -0.004f, 0)],
            NormalDeltas = [Vector3.Zero, Vector3.Zero, Vector3.Zero]
        });
        part.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "vrc.v_aa.FT",
            VertexIndices = [0, 1, 2],
            PositionDeltas = [new Vector3(0, -0.025f, 0), new Vector3(0, -0.025f, 0), new Vector3(0, -0.025f, 0)],
            NormalDeltas = [Vector3.Zero, Vector3.Zero, Vector3.Zero]
        });
        // Extreme vrc.v_oh.FT with no standard vrc.v_oh fallback (20mm downward -> ~0.79 in -> must be capped <= 0.28 in)
        part.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "vrc.v_oh.FT",
            VertexIndices = [0, 1, 2],
            PositionDeltas = [new Vector3(0, -0.020f, 0), new Vector3(0, -0.020f, 0), new Vector3(0, -0.020f, 0)],
            NormalDeltas = [Vector3.Zero, Vector3.Zero, Vector3.Zero]
        });

        var visemes = new string[15];
        visemes[10] = "vrc.v_aa.FT";
        visemes[13] = "vrc.v_oh.FT";
        var facialMapping = new AvatarFacialMapping
        {
            VisemeMeshName = "Body",
            VisemeBlendShapes = visemes
        };

        var channels = AvatarRetargetPipeline.BuildRetargetedFlexChannels(
            part, facialMapping, [], heightScale: 1.0f, flip180: false);

        var jaw = Assert.Single(channels, c => c.Name == "jaw_drop");
        Assert.Equal("vrc.v_aa", jaw.SourceBlendShapeName);

        var funnel = Assert.Single(channels, c => c.Name == "lip_funnel");
        Assert.Equal("vrc.v_oh.FT", funnel.SourceBlendShapeName);
        float maxDown = funnel.PositionDeltas.Max(d => -d.Z);
        Assert.True(maxDown <= 0.281f, $"Downward mouth flex must be capped to natural head proportion, got {maxDown:F4} in");
    }

    [Fact]
    public void FrontCulledOutlineSubmesh_IsSkippedOnSmdExport_AndViewmodelPistolUsesVPistola()
    {
        var skel = SurvivorTemplateCatalog.LoadReferenceSkeleton(SurvivorKind.Nick);
        var model = new RetargetedModel(null) { Survivor = SurvivorTemplateCatalog.Get(SurvivorKind.Nick) };
        model.ReferenceSkeleton.AddRange(skel);
        model.ProportionSkeleton.AddRange(skel);
        model.Materials.Add(new AvatarMaterial { Index = 0, Name = "Plum_Face", CullMode = MaterialCullMode.Back });
        model.Materials.Add(new AvatarMaterial { Index = 1, Name = "Plum_Face_Outline", CullMode = MaterialCullMode.Front });

        var part = new RetargetedMeshPart { Name = "Body", ExportMode = PartExportMode.AlwaysVisible };
        for (int i = 0; i < 6; i++)
        {
            part.Vertices.Add(new RetargetedVertex { Position = new Vector3(i, 0, 0), Normal = Vector3.UnitZ, Uv = Vector2.Zero, Bone0 = 0, Weight0 = 1f, LinkCount = 1 });
        }
        part.SubMeshes.Add(new RetargetedSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = 3 });
        part.SubMeshes.Add(new RetargetedSubMesh { MaterialIndex = 1, StartVertex = 3, VertexCount = 3 });
        model.MeshParts.Add(part);

        string tmpDir = Path.Combine(Path.GetTempPath(), "manikin_frontcull_" + Guid.NewGuid().ToString("N"));
        try
        {
            var manifest = SmdWriter.ExportAll(
                model,
                tmpDir,
                new Dictionary<int, string> { [0] = "plum_face", [1] = "plum_face_outline" },
                splitForStudioMdl: false);
            Assert.Equal(1, manifest.TotalExportedTriangles);
            string smdText = File.ReadAllText(Path.Combine(tmpDir, manifest.AlwaysVisibleChunks[0]));
            Assert.Contains("plum_face", smdText);
            Assert.DoesNotContain("plum_face_outline", smdText);
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }

        Assert.Equal(
            "models/v_models/v_pistola.mdl",
            Manikin.Core.SourceEngine.ViewmodelPreviewEvaluator.GetViewmodelRelativeMdlPath(
                Manikin.Core.SourceEngine.ViewmodelWeaponKind.Pistols));
    }

    [Fact]
    public void OffShoulderSleeveRuleDAndStraddleCoherence_TracksUpperArmAndExcludesCentralTorsoAndSkirts()
    {
        // Build a T-pose humanoid rig in Unity Y-up meters with:
        // - Off-shoulder cardigan PhysBone under UpperChest at lateral deltoid/upper-arm (NO InsideBounds collider)
        // - Central chest ribbon PhysBone under UpperChest (must NOT be bound to arm)
        // - Skirt PhysBone under Hips (must NOT be bound to arm)
        var scene = new AvatarScene();
        void AddBone(string name, int parent, Vector3 pos, HumanoidBone role = HumanoidBone.None)
        {
            scene.Bones.Add(new AvatarBone
            {
                Index = scene.Bones.Count,
                Name = name,
                ParentIndex = parent,
                HumanoidRole = role,
                WorldMatrix = Matrix4x4.CreateTranslation(pos)
            });
        }

        AddBone("Hips", -1, new Vector3(0f, 0.90f, 0f), HumanoidBone.Hips);                   // 0
        AddBone("Spine", 0, new Vector3(0f, 1.02f, 0f), HumanoidBone.Spine);                 // 1
        AddBone("Chest", 1, new Vector3(0f, 1.15f, 0f), HumanoidBone.Chest);                 // 2
        AddBone("UpperChest", 2, new Vector3(0f, 1.26f, 0f), HumanoidBone.UpperChest);       // 3
        AddBone("L_Shoulder", 3, new Vector3(0.06f, 1.32f, 0f), HumanoidBone.LeftShoulder);  // 4
        AddBone("L_UpperArm", 4, new Vector3(0.14f, 1.32f, 0f), HumanoidBone.LeftUpperArm);  // 5
        AddBone("L_LowerArm", 5, new Vector3(0.38f, 1.32f, 0f), HumanoidBone.LeftLowerArm);  // 6
        AddBone("R_Shoulder", 3, new Vector3(-0.06f, 1.32f, 0f), HumanoidBone.RightShoulder);// 7
        AddBone("R_UpperArm", 7, new Vector3(-0.14f, 1.32f, 0f), HumanoidBone.RightUpperArm);// 8
        AddBone("R_LowerArm", 8, new Vector3(-0.38f, 1.32f, 0f), HumanoidBone.RightLowerArm);// 9

        // Non-core PhysBone roots:
        AddBone("CardiganA_L", 3, new Vector3(0.20f, 1.28f, 0.01f));                         // 10 (lateral upper-arm sleeve)
        AddBone("CardiganA_L_end", 10, new Vector3(0.28f, 1.25f, 0.01f));                    // 11
        AddBone("ChestRibbon", 3, new Vector3(0.01f, 1.25f, 0.06f));                         // 12 (central chest)
        AddBone("Skirt_L", 0, new Vector3(0.16f, 0.80f, 0f));                                // 13 (hips skirt)

        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = 10 });
        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = 12 });
        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = 13 });

        var roleToBone = scene.Bones
            .Where(b => b.HumanoidRole != HumanoidBone.None)
            .ToDictionary(b => b.HumanoidRole, b => b.Index);

        var drivers = AvatarRetargetPipeline.BuildVirtualLimbDriverMap(scene, roleToBone);
        Assert.True(drivers.TryGetValue(10, out int cardiganDriver), "Lateral off-shoulder CardiganA_L must bind to LeftUpperArm without InsideBounds collider");
        Assert.Equal(5, cardiganDriver);
        Assert.False(drivers.ContainsKey(12), "Central ChestRibbon must NOT bind to arm");
        Assert.False(drivers.ContainsKey(13), "Hips Skirt_L must NOT bind to arm");

        // Now verify lateral sleeve straddle coherence:
        // A sleeve cuff vertex halfway down LeftUpperArm (t = 0.5) weighted 0.6 UpperChest + 0.4 LeftLowerArm
        // must transfer its torso weight to LeftUpperArm so T->A folding preserves cuff cross-section.
        var preDqsPos = scene.Bones.Select(b => SourceMath.MetersYUpToSourceInches(b.WorldMatrix.Translation, 1.0f, false)).ToArray();
        var sleeveCtx = AvatarRetargetPipeline.BuildLateralSleeveCoherenceContext(scene, preDqsPos);
        Assert.NotNull(sleeveCtx);

        Span<(int Bone, float Weight)> cuffWeights = stackalloc (int, float)[4];
        cuffWeights[0] = (3, 0.60f); // UpperChest
        cuffWeights[1] = (6, 0.40f); // LeftLowerArm
        Vector3 midUpperArmPos = Vector3.Lerp(preDqsPos[5], preDqsPos[6], 0.5f) + new Vector3(0f, 0f, -1.5f);
        AvatarRetargetPipeline.ApplyLateralSleeveCoherentWeights(cuffWeights, midUpperArmPos, sleeveCtx);

        float remTorso = 0f, newUpperArm = 0f;
        for (int k = 0; k < 4; k++)
        {
            if (cuffWeights[k].Bone == 3) remTorso += cuffWeights[k].Weight;
            if (cuffWeights[k].Bone == 5) newUpperArm += cuffWeights[k].Weight;
        }
        Assert.True(remTorso < 0.01f, $"Expected torso weight at mid-upper-arm cuff to transfer fully, got {remTorso:F3}");
        Assert.InRange(newUpperArm, 0.55f, 0.65f);

        // A vertex on the chest/shoulder cap (t <= 0) must keep its torso weight intact
        Span<(int Bone, float Weight)> torsoWeights = stackalloc (int, float)[4];
        torsoWeights[0] = (3, 0.60f);
        torsoWeights[1] = (5, 0.40f);
        Vector3 chestCapPos = preDqsPos[4]; // at shoulder/clavicle (t < 0)
        AvatarRetargetPipeline.ApplyLateralSleeveCoherentWeights(torsoWeights, chestCapPos, sleeveCtx);
        Assert.InRange(torsoWeights[0].Weight, 0.59f, 0.61f);
    }
}
