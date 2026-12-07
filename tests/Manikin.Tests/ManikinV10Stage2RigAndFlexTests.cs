using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Manikin.Core.Compiler;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

public sealed class ManikinV10Stage2RigAndFlexTests
{
    private static readonly string[] MandatoryAttachments =
    [
        "eyes", "mouth", "survivor_light", "bleedout",
        "medkit", "pills", "molotov", "eholster",
        "pistol", "primary", "melee"
    ];

    // -------------------------------------------------------------------------
    // (a) Adaptive $Attachment (11 incl. eholster), $EyePosition, $BBox & 17 $HBoxSet "L4D"
    // -------------------------------------------------------------------------
    [Fact]
    public void AdaptiveRigMetrics_ScalesAttachmentsEyePositionBBoxAnd17HitboxesAcrossBodyProportions()
    {
        var pipeline = new AvatarRetargetPipeline();
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            EnableProportionTrick = true,
            GenerateFirstPersonArms = false
        };

        var petiteScene = BuildParameterizedHumanoidAvatar(heightMeters: 1.20f, widthScale: 0.78f);
        var tallScene = BuildParameterizedHumanoidAvatar(heightMeters: 1.80f, widthScale: 1.22f);

        var petiteModel = pipeline.Process(petiteScene, options);
        var tallModel = pipeline.Process(tallScene, options);

        var petiteManifest = new SmdExportManifest();
        petiteManifest.AlwaysVisibleChunks.Add("body_part0.smd");
        var tallManifest = new SmdExportManifest();
        tallManifest.AlwaysVisibleChunks.Add("body_part0.smd");

        var (petiteQc, _) = QcGenerator.BuildSurvivorQcText(
            petiteModel, petiteManifest, options, "models/survivors/manikin/petite", "declare_teenangst.qci");
        var (tallQc, _) = QcGenerator.BuildSurvivorQcText(
            tallModel, tallManifest, options, "models/survivors/manikin/tall", "declare_teenangst.qci");

        // 1. All 11 mandatory $Attachment entries (including eholster) present on both models
        var petiteAttachments = ParseAttachments(petiteQc);
        var tallAttachments = ParseAttachments(tallQc);
        foreach (string att in MandatoryAttachments)
        {
            Assert.True(petiteAttachments.ContainsKey(att), $"Petite QC missing $Attachment \"{att}\"");
            Assert.True(tallAttachments.ContainsKey(att), $"Tall QC missing $Attachment \"{att}\"");
        }

        // Verify all 8 survivors emit all 11 mandatory attachments including eholster
        foreach (SurvivorKind kind in Enum.GetValues<SurvivorKind>())
        {
            var survOpt = new ConvertOptions
            {
                TargetSurvivor = kind,
                MatchReferenceHeight = false,
                GenerateFirstPersonArms = false
            };
            var m = pipeline.Process(BuildParameterizedHumanoidAvatar(1.55f, 1.0f), survOpt);
            var smdM = new SmdExportManifest();
            smdM.AlwaysVisibleChunks.Add("body_part0.smd");
            var (qc, _) = QcGenerator.BuildSurvivorQcText(m, smdM, survOpt, "models/survivors/manikin/test", $"declare_{m.Survivor.Codename}.qci");
            var atts = ParseAttachments(qc);
            foreach (string req in MandatoryAttachments)
                Assert.True(atts.ContainsKey(req), $"{kind} QC missing mandatory $Attachment \"{req}\"");
        }

        // 2. $EyePosition scales with character height (1.80m tall > 1.20m petite)
        Vector3 petiteEye = ParseSingleVector(petiteQc, @"\$EyePosition\s+([-\d\.]+)\s+([-\d\.]+)\s+([-\d\.]+)");
        Vector3 tallEye = ParseSingleVector(tallQc, @"\$EyePosition\s+([-\d\.]+)\s+([-\d\.]+)\s+([-\d\.]+)");
        Assert.True(tallEye.Z > petiteEye.Z + 12f,
            $"Expected tall $EyePosition Z ({tallEye.Z:F2}) to exceed petite ({petiteEye.Z:F2}) by >12 inches.");

        // 3. $BBox scales with height and body width
        var (petiteBbMin, petiteBbMax) = ParseBBox(petiteQc);
        var (tallBbMin, tallBbMax) = ParseBBox(tallQc);
        Assert.True(tallBbMax.Z > petiteBbMax.Z + 12f,
            $"Expected tall $BBox Max.Z ({tallBbMax.Z:F2}) > petite ({petiteBbMax.Z:F2}).");
        Assert.True((tallBbMax.X - tallBbMin.X) > (petiteBbMax.X - petiteBbMin.X) + 2f,
            $"Expected tall/broad $BBox X span > petite/slender.");

        // 4. Exactly 17 $HBox entries under $HBoxSet "L4D", scaling monotonically with height & girth
        Assert.Contains("$HBoxSet \"L4D\"", petiteQc);
        Assert.Contains("$HBoxSet \"L4D\"", tallQc);
        var petiteHBoxes = ParseHitboxes(petiteQc);
        var tallHBoxes = ParseHitboxes(tallQc);
        Assert.Equal(17, petiteHBoxes.Count);
        Assert.Equal(17, tallHBoxes.Count);

        Vector3 petiteThighExtent = petiteHBoxes["ValveBiped.Bip01_L_Thigh"].Max - petiteHBoxes["ValveBiped.Bip01_L_Thigh"].Min;
        Vector3 tallThighExtent = tallHBoxes["ValveBiped.Bip01_L_Thigh"].Max - tallHBoxes["ValveBiped.Bip01_L_Thigh"].Min;
        Assert.True(tallThighExtent.X > petiteThighExtent.X * 1.25f,
            $"Expected tall thigh hitbox length ({tallThighExtent.X:F2}) > 1.25x petite ({petiteThighExtent.X:F2}).");

        Vector3 petiteSpine2Extent = petiteHBoxes["ValveBiped.Bip01_Spine2"].Max - petiteHBoxes["ValveBiped.Bip01_Spine2"].Min;
        Vector3 tallSpine2Extent = tallHBoxes["ValveBiped.Bip01_Spine2"].Max - tallHBoxes["ValveBiped.Bip01_Spine2"].Min;
        Assert.True(tallSpine2Extent.Z > petiteSpine2Extent.Z * 1.15f,
            $"Expected tall broad Spine2 hitbox width ({tallSpine2Extent.Z:F2}) > 1.15x petite ({petiteSpine2Extent.Z:F2}).");

        // Verify strictly no broken $jointcollide directive
        Assert.DoesNotContain("$jointcollide", petiteQc, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("$jointcollide", tallQc, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // (b) 1.20m, 1.55m, 1.80m physics.smd Bind-Pose Strictly Zero-Overlap Ragdoll Hulls
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(1.20f, 0.85f)]
    [InlineData(1.55f, 1.00f)]
    [InlineData(1.80f, 1.15f)]
    public void PhysicsSmd_AllBoneHullsHaveStrictlyZeroOverlapInBindPose(float heightMeters, float widthScale)
    {
        var pipeline = new AvatarRetargetPipeline();
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Rochelle,
            MatchReferenceHeight = false,
            EnableProportionTrick = true,
            GenerateFirstPersonArms = false
        };

        var scene = BuildParameterizedHumanoidAvatar(heightMeters, widthScale);
        var model = pipeline.Process(scene, options);

        string tempDir = Path.Combine(Path.GetTempPath(), $"manikin_phy_{Guid.NewGuid():N}");
        try
        {
            var manifest = SmdWriter.ExportAll(
                model,
                tempDir,
                new Dictionary<int, string> { [0] = "body_mat" },
                splitForStudioMdl: true);

            string physicsPath = Path.Combine(tempDir, manifest.PhysicsSmd);
            Assert.True(File.Exists(physicsPath), "physics.smd must be written to disk.");

            // Parse actual physics.smd bone hulls from disk
            var parsedHulls = ParsePhysicsSmdBoneHulls(physicsPath, model.ProportionSkeleton);
            Assert.True(parsedHulls.Count >= 10,
                $"Expected at least 10 ragdoll bone hulls in physics.smd for {heightMeters:F2}m avatar, found {parsedHulls.Count}.");

            // Check EVERY unordered pair of distinct bone hulls via exact 15-axis 3D OBB SAT separation!
            for (int i = 0; i < parsedHulls.Count; i++)
            {
                Assert.True(parsedHulls[i].TriangleCount >= 12,
                    $"Hull '{parsedHulls[i].BoneName}' must be a closed convex box (>=12 tris).");

                for (int j = i + 1; j < parsedHulls.Count; j++)
                {
                    float sep = ComputeObbSatGap(parsedHulls[i], parsedHulls[j]);
                    Assert.True(sep > 1e-3f,
                        $"Height {heightMeters:F2}m: physics.smd bone hulls '{parsedHulls[i].BoneName}' and '{parsedHulls[j].BoneName}' overlap or touch in bind pose (SAT gap = {sep:F5} in).");
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // (c) All 8 Survivors AnimSet & ValveBiped.weapon_bone Integrity
    // -------------------------------------------------------------------------
    [Fact]
    public void AllEightSurvivors_AnimSetAndWeaponBoneAlignmentAreValid()
    {
        var expectedAnimSets = new Dictionary<SurvivorKind, string>
        {
            [SurvivorKind.Zoey] = "teenangst",
            [SurvivorKind.Rochelle] = "producer",
            [SurvivorKind.Nick] = "gambler",
            [SurvivorKind.Ellis] = "mechanic",
            [SurvivorKind.Coach] = "coach",
            [SurvivorKind.Bill] = "namvet",
            [SurvivorKind.Francis] = "biker",
            [SurvivorKind.Louis] = "biker" // Authentic L4D2 survivor_manager.mdl includes anim_Biker.mdl
        };

        var pipeline = new AvatarRetargetPipeline();
        var baseScene = BuildParameterizedHumanoidAvatar(1.62f, 1.0f);

        foreach (SurvivorKind kind in Enum.GetValues<SurvivorKind>())
        {
            var info = SurvivorTemplateCatalog.Get(kind);
            Assert.Equal(expectedAnimSets[kind], info.AnimSet);

            var options = new ConvertOptions
            {
                TargetSurvivor = kind,
                MatchReferenceHeight = true,
                EnableProportionTrick = true,
                GenerateFirstPersonArms = false
            };

            var model = pipeline.Process(baseScene, options);
            var propByName = model.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
            var refByName = model.ReferenceSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

            Assert.True(propByName.TryGetValue("ValveBiped.weapon_bone", out var propWeapon),
                $"{kind}: ProportionSkeleton missing ValveBiped.weapon_bone");
            Assert.True(propByName.TryGetValue("ValveBiped.Bip01_R_Hand", out var propRHand),
                $"{kind}: ProportionSkeleton missing ValveBiped.Bip01_R_Hand");
            Assert.True(refByName.TryGetValue("ValveBiped.weapon_bone", out var refWeapon),
                $"{kind}: ReferenceSkeleton missing ValveBiped.weapon_bone");

            // Parent must strictly be ValveBiped.Bip01_R_Hand
            Assert.Equal(propRHand!.Id, propWeapon!.ParentId);

            // Local rotation must stay aligned with official reference weapon_bone (no twisted grip)
            Assert.True(Vector3.Distance(propWeapon.LocalRotationEuler, refWeapon!.LocalRotationEuler) < 1e-3f,
                $"{kind}: weapon_bone local rotation drifted from reference ({propWeapon.LocalRotationEuler} vs {refWeapon.LocalRotationEuler}).");

            // Seated cleanly within palm reach of R_Hand
            float distFromHand = Vector3.Distance(propWeapon.WorldPosition, propRHand.WorldPosition);
            Assert.InRange(distFromHand, 0f, 5.5f);

            // QC must include the exact anim_<AnimSet>.mdl and gestures_<AnimSet>.mdl
            var smdM = new SmdExportManifest();
            smdM.AlwaysVisibleChunks.Add("body_part0.smd");
            var (qc, _) = QcGenerator.BuildSurvivorQcText(model, smdM, options, "models/survivors/manikin/test", $"declare_{info.Codename}.qci");
            Assert.Contains($"$IncludeModel \"survivors/anim_{info.AnimSet}.mdl\"", qc);
            Assert.Contains($"$IncludeModel \"survivors/gestures_{info.AnimSet}.mdl\"", qc);
        }
    }

    // -------------------------------------------------------------------------
    // (d) Facial .vta Flex Pipeline: Pre-Baked Subtraction, Explicit & Fallback Mapping, Graceful Degradation
    // -------------------------------------------------------------------------
    [Fact]
    public void FacialVtaPipeline_SubtractsPreBakedWeightsEmitsQcModelFlexesAndDegradesCleanlyWhenEmpty()
    {
        var pipeline = new AvatarRetargetPipeline();
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Rochelle,
            MatchReferenceHeight = false,
            EnableProportionTrick = true,
            GenerateFirstPersonArms = false
        };

        // 1. Explicit FacialMapping + partial & full pre-baked blendshapes
        var flexScene = BuildParameterizedHumanoidAvatar(1.60f, 1.0f);
        var bodyPart = flexScene.MeshParts[0];

        // Pick the head face triangle vertices (added first in BuildParameterizedHumanoidAvatar)
        int[] faceIndices = [0, 1, 2];
        var blinkDelta = new Vector3(0f, -0.020f, 0f);   // 0% pre-baked -> 100% remaining
        var aaDelta = new Vector3(0f, -0.030f, 0f);      // 40% pre-baked -> 60% remaining
        var ohDelta = new Vector3(0f, -0.025f, 0f);      // 100% pre-baked -> 0% remaining (must NOT double-apply!)
        var smileDelta = new Vector3(0.015f, 0.010f, 0f);

        bodyPart.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "Custom_Blink_Shape",
            VertexIndices = faceIndices,
            PositionDeltas = [blinkDelta, blinkDelta, blinkDelta],
            NormalDeltas = [Vector3.Zero, Vector3.Zero, Vector3.Zero]
        });
        bodyPart.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "Custom_Viseme_AA",
            VertexIndices = faceIndices,
            PositionDeltas = [aaDelta, aaDelta, aaDelta],
            NormalDeltas = [Vector3.Zero, Vector3.Zero, Vector3.Zero]
        });
        bodyPart.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "Custom_Viseme_OH",
            VertexIndices = faceIndices,
            PositionDeltas = [ohDelta, ohDelta, ohDelta],
            NormalDeltas = [Vector3.Zero, Vector3.Zero, Vector3.Zero]
        });
        bodyPart.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "Smile",
            VertexIndices = faceIndices,
            PositionDeltas = [smileDelta, smileDelta, smileDelta],
            NormalDeltas = [Vector3.Zero, Vector3.Zero, Vector3.Zero]
        });

        bodyPart.InitialBlendShapeWeights["Custom_Viseme_AA"] = 40f;
        bodyPart.InitialBlendShapeWeights["Custom_Viseme_OH"] = 100f;

        var visemes = new string[15];
        visemes[10] = "Custom_Viseme_AA";
        visemes[13] = "Custom_Viseme_OH";
        flexScene.FacialMapping = new AvatarFacialMapping
        {
            VisemeMeshName = "Body",
            VisemeBlendShapes = visemes,
            EyelidsMeshName = "Body",
            BlinkBlendShape = "Custom_Blink_Shape"
        };

        var flexModel = pipeline.Process(flexScene, options);
        var retBody = flexModel.MeshParts[0];

        var blinkCh = Assert.Single(retBody.FlexChannels, c => c.Name == "blink");
        var jawCh = Assert.Single(retBody.FlexChannels, c => c.Name == "jaw_drop");
        var smileCh = Assert.Single(retBody.FlexChannels, c => c.Name == "smile");
        Assert.DoesNotContain(retBody.FlexChannels, c => c.Name == "lip_funnel"); // 100% pre-baked must be omitted!

        float expectedBlinkInches = 0.020f * SourceMath.MetersToInches;
        float expectedJawCappedInches = 0.256f; // 8.0 in * 0.032 natural downward mouth-open cap
        Assert.InRange(blinkCh.PositionDeltas[0].Length(), expectedBlinkInches * 0.98f, expectedBlinkInches * 1.02f);
        Assert.InRange(jawCh.PositionDeltas[0].Length(), expectedJawCappedInches * 0.98f, expectedJawCappedInches * 1.02f);
        Assert.True(smileCh.PositionDeltas[0].Length() > 0.1f);

        string tempDir = Path.Combine(Path.GetTempPath(), $"manikin_vta_{Guid.NewGuid():N}");
        try
        {
            var manifest = SmdWriter.ExportAll(
                flexModel,
                tempDir,
                new Dictionary<int, string> { [0] = "body_mat" },
                splitForStudioMdl: true);

            Assert.True(manifest.HasFacialFlexes);
            Assert.Equal("head_flex.smd", manifest.HeadFlexSmd);
            Assert.Equal("expressions.vta", manifest.ExpressionsVta);
            Assert.True(File.Exists(Path.Combine(tempDir, "head_flex.smd")));
            Assert.True(File.Exists(Path.Combine(tempDir, "expressions.vta")));

            // Verify every VTA time 0 base vertex matches a vertex in head_flex.smd and frame deltas equal remaining deltas
            var vtaFrames = ParseVtaVertexFrames(Path.Combine(tempDir, "expressions.vta"));
            Assert.True(vtaFrames.ContainsKey(0) && vtaFrames[0].Count > 0);
            var headSmdPositions = ParseSmdVertexPositions(Path.Combine(tempDir, "head_flex.smd"));
            foreach (var (_, basePos) in vtaFrames[0])
            {
                bool foundInSmd = headSmdPositions.Any(p => Vector3.DistanceSquared(p, basePos) < 1e-6f);
                Assert.True(foundInSmd, $"VTA frame 0 vertex {basePos} must strictly match a vertex in head_flex.smd.");
            }

            int jawFrameIdx = manifest.FlexFrames.Single(f => f.FlexName == "jaw_drop").FrameIndex;
            Assert.True(vtaFrames.TryGetValue(jawFrameIdx, out var jawVerts) && jawVerts.Count > 0);
            var (vId, targetPos) = jawVerts.First();
            float actualVtaJawDelta = Vector3.Distance(targetPos, vtaFrames[0][vId]);
            Assert.InRange(actualVtaJawDelta, expectedJawCappedInches * 0.98f, expectedJawCappedInches * 1.02f);

            // Verify QC emits $Model "head" + flexfile + authentic L4D2 native flexcontrollers + flexrules
            var (qcText, _) = QcGenerator.BuildSurvivorQcText(
                flexModel, manifest, options, "models/survivors/manikin/flextest", "declare_producer.qci");
            Assert.Contains("$Model \"head\" \"head_flex.smd\"", qcText);
            Assert.Contains("flexfile \"expressions.vta\"", qcText);
            Assert.Contains("defaultflex frame 0", qcText);
            Assert.Contains("flex \"blink\" frame", qcText);
            Assert.Contains("flex \"jaw_drop\" frame", qcText);
            Assert.Contains("flexcontroller eyelid range 0 1 \"blink\"", qcText);
            Assert.Contains("flexcontroller phoneme range 0 1 \"jaw_drop\"", qcText);
            Assert.Contains("flexcontroller mouth range 0 1 \"right_corner_puller\"", qcText);
            Assert.Contains("%blink = blink", qcText);
            Assert.Contains("%jaw_drop = jaw_drop", qcText);
            Assert.Contains("%smile = (right_corner_puller + left_corner_puller) * 0.5", qcText);

            // 2. Fallback naming without explicit FacialMapping (ignores non-facial shapes like Chest_Size)
            var fallbackScene = BuildParameterizedHumanoidAvatar(1.60f, 1.0f);
            var fbBody = fallbackScene.MeshParts[0];
            foreach (string shapeName in new[] { "Blink", "Wink_Left", "vrc.v_aa", "i", "u", "e", "o", "Chest_Size" })
            {
                fbBody.BlendShapes.Add(new AvatarBlendShapeChannel
                {
                    Name = shapeName,
                    VertexIndices = faceIndices,
                    PositionDeltas = [blinkDelta, blinkDelta, blinkDelta],
                    NormalDeltas = [Vector3.Zero, Vector3.Zero, Vector3.Zero]
                });
            }
            var fbModel = pipeline.Process(fallbackScene, options);
            var fbNames = fbModel.MeshParts[0].FlexChannels.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains("blink", fbNames);
            Assert.Contains("left_lid_closer", fbNames);
            Assert.Contains("jaw_drop", fbNames);
            Assert.Contains("lip_stretch", fbNames);
            Assert.Contains("lip_pucker", fbNames);
            Assert.Contains("lip_part", fbNames);
            Assert.Contains("lip_funnel", fbNames);
            Assert.DoesNotContain("Chest_Size", fbNames);

            // 3. Graceful degradation when avatar has NO facial blendshapes -> clean $Body, no VTA
            var plainScene = BuildParameterizedHumanoidAvatar(1.60f, 1.0f);
            var plainModel = pipeline.Process(plainScene, options);
            string plainDir = Path.Combine(tempDir, "plain");
            var plainManifest = SmdWriter.ExportAll(
                plainModel,
                plainDir,
                new Dictionary<int, string> { [0] = "body_mat" },
                splitForStudioMdl: true);

            Assert.False(plainManifest.HasFacialFlexes);
            Assert.Null(plainManifest.HeadFlexSmd);
            Assert.False(File.Exists(Path.Combine(plainDir, "expressions.vta")));

            var (plainQc, _) = QcGenerator.BuildSurvivorQcText(
                plainModel, plainManifest, options, "models/survivors/manikin/plain", "declare_producer.qci");
            Assert.Contains("$Body \"body_0\" \"body_part0.smd\"", plainQc);
            Assert.DoesNotContain("$Model \"head\"", plainQc);
            Assert.DoesNotContain("flexfile", plainQc);
            Assert.DoesNotContain("flexcontroller", plainQc);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // (e1) v_arms Dual Quaternion Skinning: Large-Angle Wrist Twist Volume Preservation vs LBS
    // -------------------------------------------------------------------------
    [Fact]
    public void ViewmodelArmsDqs_LargeAngleWristTwistPreservesCrossSectionRadiusUnlikeLbs()
    {
        // Forearm stays at identity; Hand twists 140 deg around the arm X axis
        const float twistRad = 140f * SourceMath.DegToRad;
        const float ringRadius = 1.5f;

        Matrix4x4 forearmMat = Matrix4x4.Identity;
        Matrix4x4 handMat = Matrix4x4.CreateRotationX(twistRad);

        // Intentionally flip the hand dual quaternion to the opposite hemisphere (-q) to verify shortest-path dot < 0 handling
        DualQuaternion forearmDq = DualQuaternion.FromRigidMatrix(forearmMat);
        DualQuaternion handDqRaw = DualQuaternion.FromRigidMatrix(handMat);
        DualQuaternion handDqFlipped = new(-handDqRaw.Real, -handDqRaw.Dual);

        var worldToVmBone = new Dictionary<int, int> { [0] = 0, [1] = 1 };
        var worldToVmDqs = new Dictionary<int, AvatarRetargetPipeline.VmBoneDqsTransform>
        {
            [0] = new(Matrix4x4.Identity, Matrix4x4.Identity, forearmDq),
            [1] = new(Matrix4x4.Identity, Matrix4x4.Identity, handDqFlipped)
        };
        var emptyTwist = default(AvatarRetargetPipeline.VmForearmTwistSpec);

        for (int k = 0; k < 12; k++)
        {
            float angle = k * (2f * MathF.PI / 12f);
            Vector3 p = new(5.0f, ringRadius * MathF.Cos(angle), ringRadius * MathF.Sin(angle));
            Vector3 n = Vector3.Normalize(new Vector3(0f, MathF.Cos(angle), MathF.Sin(angle)));

            var srcVert = new RetargetedVertex
            {
                Position = p,
                Normal = n,
                Uv = new(0.5f, 0.5f),
                Bone0 = 0, Weight0 = 0.5f,
                Bone1 = 1, Weight1 = 0.5f,
                LinkCount = 2
            };

            // LBS baseline collapses radius by cos(70 deg) ~= 0.342!
            Vector3 lbsPos = 0.5f * Vector3.Transform(p, forearmMat) + 0.5f * Vector3.Transform(p, handMat);
            float lbsRadius = new Vector2(lbsPos.Y, lbsPos.Z).Length();
            Assert.True(lbsRadius < ringRadius * 0.40f, $"Sanity check: LBS must collapse at 140 deg (got {lbsRadius:F3}).");

            // DQS preserves full radial volume (~100% of ringRadius) and stays finite
            var dqsVert = AvatarRetargetPipeline.RemapVertexToViewmodelDqs(
                srcVert, worldToVmBone, worldToVmDqs, in emptyTwist, in emptyTwist);
            float dqsRadius = new Vector2(dqsVert.Position.Y, dqsVert.Position.Z).Length();

            Assert.InRange(dqsRadius, ringRadius * 0.99f, ringRadius * 1.01f);
            Assert.True(dqsRadius > lbsRadius * 2.5f,
                $"DQS radius ({dqsRadius:F3}) must vastly preserve wrist volume vs LBS ({lbsRadius:F3}).");
        }
    }

    // -------------------------------------------------------------------------
    // (e2) v_arms > 14,500 Vertices Auto-Splits into Multiple $Body SMDs
    // -------------------------------------------------------------------------
    [Fact]
    public void ViewmodelArms_Exceeding14500Vertices_AutoSplitsIntoMultipleBodySmds()
    {
        var vmSkel = SurvivorTemplateCatalog.LoadViewmodelSkeleton(SurvivorKind.Zoey);
        var refSkel = SurvivorTemplateCatalog.LoadReferenceSkeleton(SurvivorKind.Zoey);
        int handBoneId = vmSkel.First(b => b.Name.Equals("ValveBiped.Bip01_R_Hand", StringComparison.OrdinalIgnoreCase)).Id;

        const int totalTris = 6_000; // 18,000 corner vertices > 14,500 StudioMdlMaxVerticesPerChunk
        var vmPart = new RetargetedMeshPart
        {
            Name = "v_arms",
            ExportMode = PartExportMode.AlwaysVisible
        };
        for (int t = 0; t < totalTris; t++)
        {
            float x = (t % 100) * 0.05f;
            float y = (t / 100) * 0.05f;
            vmPart.Vertices.Add(new RetargetedVertex { Position = new(x, y, 0f), Normal = Vector3.UnitZ, Bone0 = handBoneId, Weight0 = 1f, LinkCount = 1 });
            vmPart.Vertices.Add(new RetargetedVertex { Position = new(x + 0.04f, y, 0f), Normal = Vector3.UnitZ, Bone0 = handBoneId, Weight0 = 1f, LinkCount = 1 });
            vmPart.Vertices.Add(new RetargetedVertex { Position = new(x, y + 0.04f, 0f), Normal = Vector3.UnitZ, Bone0 = handBoneId, Weight0 = 1f, LinkCount = 1 });
        }
        vmPart.SubMeshes.Add(new RetargetedSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = vmPart.Vertices.Count });

        var model = new RetargetedModel(vmPart)
        {
            Survivor = SurvivorTemplateCatalog.Get(SurvivorKind.Zoey)
        };
        model.ReferenceSkeleton.AddRange(refSkel);
        model.ProportionSkeleton.AddRange(refSkel);
        model.ViewmodelSkeleton.AddRange(vmSkel);

        string tempDir = Path.Combine(Path.GetTempPath(), $"manikin_varms_split_{Guid.NewGuid():N}");
        try
        {
            var manifest = SmdWriter.ExportAll(
                model,
                tempDir,
                new Dictionary<int, string> { [0] = "fluffy_sleeve" },
                splitForStudioMdl: false);

            Assert.Equal(2, manifest.ViewmodelArmsChunks.Count);
            Assert.Equal("v_arms.smd", manifest.ViewmodelArmsChunks[0]);
            Assert.Equal("v_arms_part1.smd", manifest.ViewmodelArmsChunks[1]);

            int summedVerts = 0;
            foreach (string chunk in manifest.ViewmodelArmsChunks)
            {
                string chunkPath = Path.Combine(tempDir, chunk);
                Assert.True(File.Exists(chunkPath));
                int chunkVerts = ParseSmdVertexPositions(chunkPath).Count;
                Assert.InRange(chunkVerts, 3, SmdWriter.StudioMdlMaxVerticesPerChunk);
                summedVerts += chunkVerts;
            }
            Assert.Equal(totalTris * 3, summedVerts);

            var (_, vmQcPath, _) = QcGenerator.Generate(
                model, manifest, new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey }, tempDir, "models/survivors/manikin/fluffy");
            Assert.NotNull(vmQcPath);
            string vmQc = File.ReadAllText(vmQcPath!);
            Assert.Contains("$Body \"arms_0\" \"v_arms.smd\"", vmQc);
            Assert.Contains("$Body \"arms_1\" \"v_arms_part1.smd\"", vmQc);
            Assert.Contains("$Sequence \"idle\" \"v_arms.smd\" fps 30", vmQc);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // (e3) Truncated Proximal Sleeve -> v0.15.2 drops synthetic v_arms_cuff_cap geometry & VMT/VTF
    // -------------------------------------------------------------------------
    [Fact]
    public void ViewmodelArms_TruncatedSleeveBoundary_DoesNotGenerateSyntheticCuffCapGeometryOrMaterial()
    {
        var scene = BuildParameterizedHumanoidAvatar(1.60f, 1.0f, includeOpenUpperArmSleeves: true);
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = true,
            EnableProportionTrick = true,
            GenerateFirstPersonArms = true
        };

        var model = new AvatarRetargetPipeline().Process(scene, options);
        Assert.NotNull(model.ViewmodelArmsMesh);

        var vmArms = model.ViewmodelArmsMesh!;
        Assert.DoesNotContain(vmArms.SubMeshes, sm => sm.MaterialIndex < 0);

        string tempDir = Path.Combine(Path.GetTempPath(), $"manikin_cuffcap_{Guid.NewGuid():N}");
        try
        {
            string smdDir = Path.Combine(tempDir, "src");
            string matDir = Path.Combine(tempDir, "materials");
            var warnings = new List<string>();
            var matBundle = ManikinConverter.ExportMaterialsToDirectory(scene.Materials, options, "SleeveTest", matDir, warnings);

            Assert.False(File.Exists(Path.Combine(matDir, "v_arms_cuff_cap.vmt")));
            Assert.False(File.Exists(Path.Combine(matDir, "v_arms_cuff_cap.vtf")));

            var manifest = SmdWriter.ExportAll(model, smdDir, matBundle.MaterialSafeNames, splitForStudioMdl: true);
            string vmSmdText = File.ReadAllText(Path.Combine(smdDir, manifest.ViewmodelArmsSmd!));
            Assert.DoesNotContain("v_arms_cuff_cap", vmSmdText, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // (f) Stage 2B: CrouchRifle/Run Builtin Poses, PreviewMaterial.CullMode, ViewmodelArmsPart + CuffCap
    // -------------------------------------------------------------------------
    [Fact]
    public void BuiltinPoseLibrary_CrouchRifleAndRun_AreValidAndEvaluable()
    {
        var scene = BuildParameterizedHumanoidAvatar(1.62f, 1.0f);
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = true,
            EnableProportionTrick = true,
            GenerateFirstPersonArms = false
        };
        var model = new AvatarRetargetPipeline().Process(scene, options);

        var riflePose = BuiltinPoseLibrary.GetPose(PreviewPoseKind.Rifle);
        var crouchPose = BuiltinPoseLibrary.GetPose(PreviewPoseKind.CrouchRifle);
        var runPose = BuiltinPoseLibrary.GetPose(PreviewPoseKind.Run);

        Assert.NotNull(riflePose);
        Assert.NotNull(crouchPose);
        Assert.NotNull(runPose);
        Assert.NotEmpty(crouchPose!);
        Assert.NotEmpty(runPose!);

        var evalRifle = SourcePoseEvaluator.EvaluatePose(model, riflePose!, "Rifle", enableProportionTrick: true);
        var evalCrouch = SourcePoseEvaluator.EvaluatePose(model, crouchPose!, "CrouchRifle", enableProportionTrick: true);
        var evalRun = SourcePoseEvaluator.EvaluatePose(model, runPose!, "Run", enableProportionTrick: true);

        Assert.True(evalCrouch.WorldByBoneName.TryGetValue("ValveBiped.Bip01_Pelvis", out var crouchPelvis));
        Assert.True(evalRifle.WorldByBoneName.TryGetValue("ValveBiped.Bip01_Pelvis", out var riflePelvis));
        Assert.True(evalRun.WorldByBoneName.TryGetValue("ValveBiped.Bip01_Pelvis", out var runPelvis));

        Assert.True(float.IsFinite(crouchPelvis.Translation.Z) && float.IsFinite(runPelvis.Translation.Z));
        Assert.True(crouchPelvis.Translation.Z < riflePelvis.Translation.Z - 5.0f,
            $"Expected CrouchRifle pelvis Z ({crouchPelvis.Translation.Z:F2}) to be noticeably lower than standing Rifle ({riflePelvis.Translation.Z:F2}).");
    }

    [Fact]
    public void PreviewMaterials_PreservesCullModeWithoutCuffCapMaterial()
    {
        var materials = new List<AvatarMaterial>
        {
            new() { Index = 0, Name = "body_double", CullMode = MaterialCullMode.Off },
            new() { Index = 1, Name = "armor_single", CullMode = MaterialCullMode.Back },
            new() { Index = 2, Name = "anime_outline", CullMode = MaterialCullMode.Front }
        };

        var previewMats = ManikinConverter.BuildPreviewMaterials(materials);
        var byIndex = previewMats.ToDictionary(m => m.Index);

        Assert.Equal(MaterialCullMode.Off, byIndex[0].CullMode);
        Assert.Equal(MaterialCullMode.Back, byIndex[1].CullMode);
        Assert.Equal(MaterialCullMode.Front, byIndex[2].CullMode);
        Assert.DoesNotContain(previewMats, m => m.Name.Contains("cuff_cap", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PreviewSession_PopulatesViewmodelArmsPartAndRespondsToToggle()
    {
        var scene = BuildParameterizedHumanoidAvatar(1.60f, 1.0f, includeOpenUpperArmSleeves: true);
        var session = new AvatarPreviewSession(scene);

        var optsWithArms = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = true,
            EnableProportionTrick = true,
            GenerateFirstPersonArms = true
        };
        var updateOn = session.UpdatePreview(optsWithArms);
        Assert.NotNull(updateOn.PreviewData.ViewmodelArmsPart);
        Assert.True(updateOn.PreviewData.ViewmodelArmsPart!.Vertices.Length > 0);
        Assert.DoesNotContain(updateOn.PreviewData.ViewmodelArmsPart.SubMeshes, sm => sm.MaterialIndex < 0);

        var optsNoArms = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = true,
            EnableProportionTrick = true,
            GenerateFirstPersonArms = false
        };
        var updateOff = session.UpdatePreview(optsNoArms);
        Assert.Null(updateOff.PreviewData.ViewmodelArmsPart);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static AvatarScene BuildParameterizedHumanoidAvatar(
        float heightMeters,
        float widthScale,
        bool includeOpenUpperArmSleeves = false)
    {
        float h = heightMeters / 1.60f;
        float w = widthScale * h;
        var scene = new AvatarScene { Name = $"Avatar_{heightMeters:F2}m" };

        int AddBone(string name, int parent, Vector3 pos, HumanoidBone role)
        {
            int id = scene.Bones.Count;
            scene.Bones.Add(new AvatarBone
            {
                Index = id,
                Name = name,
                ParentIndex = parent,
                HumanoidRole = role,
                WorldMatrix = Matrix4x4.CreateTranslation(pos)
            });
            return id;
        }

        int hips = AddBone("Hips", -1, new(0f, 0.90f * h, 0f), HumanoidBone.Hips);
        int spine = AddBone("Spine", hips, new(0f, 1.02f * h, 0f), HumanoidBone.Spine);
        int chest = AddBone("Chest", spine, new(0f, 1.18f * h, 0f), HumanoidBone.Chest);
        int upperChest = AddBone("UpperChest", chest, new(0f, 1.32f * h, 0f), HumanoidBone.UpperChest);
        int neck = AddBone("Neck", upperChest, new(0f, 1.41f * h, 0f), HumanoidBone.Neck);
        int head = AddBone("Head", neck, new(0f, 1.49f * h, 0f), HumanoidBone.Head);

        int lThigh = AddBone("LeftUpperLeg", hips, new(0.09f * w, 0.87f * h, 0f), HumanoidBone.LeftUpperLeg);
        int lCalf = AddBone("LeftLowerLeg", lThigh, new(0.09f * w, 0.48f * h, 0f), HumanoidBone.LeftLowerLeg);
        int lFoot = AddBone("LeftFoot", lCalf, new(0.09f * w, 0.08f * h, 0f), HumanoidBone.LeftFoot);
        AddBone("LeftToes", lFoot, new(0.09f * w, 0.02f * h, 0.12f * h), HumanoidBone.LeftToes);

        int rThigh = AddBone("RightUpperLeg", hips, new(-0.09f * w, 0.87f * h, 0f), HumanoidBone.RightUpperLeg);
        int rCalf = AddBone("RightLowerLeg", rThigh, new(-0.09f * w, 0.48f * h, 0f), HumanoidBone.RightLowerLeg);
        int rFoot = AddBone("RightFoot", rCalf, new(-0.09f * w, 0.08f * h, 0f), HumanoidBone.RightFoot);
        AddBone("RightToes", rFoot, new(-0.09f * w, 0.02f * h, 0.12f * h), HumanoidBone.RightToes);

        int lShoulder = AddBone("LeftShoulder", upperChest, new(0.06f * w, 1.35f * h, 0f), HumanoidBone.LeftShoulder);
        int lUpperArm = AddBone("LeftUpperArm", lShoulder, new(0.16f * w, 1.33f * h, 0f), HumanoidBone.LeftUpperArm);
        int lLowerArm = AddBone("LeftLowerArm", lUpperArm, new(0.40f * w, 1.33f * h, 0f), HumanoidBone.LeftLowerArm);
        int lHand = AddBone("LeftHand", lLowerArm, new(0.62f * w, 1.33f * h, 0f), HumanoidBone.LeftHand);

        int rShoulder = AddBone("RightShoulder", upperChest, new(-0.06f * w, 1.35f * h, 0f), HumanoidBone.RightShoulder);
        int rUpperArm = AddBone("RightUpperArm", rShoulder, new(-0.16f * w, 1.33f * h, 0f), HumanoidBone.RightUpperArm);
        int rLowerArm = AddBone("RightLowerArm", rUpperArm, new(-0.40f * w, 1.33f * h, 0f), HumanoidBone.RightLowerArm);
        int rHand = AddBone("RightHand", rLowerArm, new(-0.62f * w, 1.33f * h, 0f), HumanoidBone.RightHand);

        scene.Materials.Add(new AvatarMaterial
        {
            Index = 0,
            Name = "BodyMat",
            AlphaMode = MaterialAlphaMode.Opaque,
            HasExplicitUnityMaterial = true,
            BaseColor = new Vector4(0.9f, 0.85f, 0.82f, 1f),
            MainTexture = new AvatarTexture
            {
                Name = "body_tex",
                EncodedBytes = BakedBundleAndMaterialTests.CreateTinyValidPng(230, 210, 195, 255)
            }
        });

        var body = new AvatarMeshPart { Name = "Body", SourceNodeIndex = hips };

        void AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, BoneWeight4 bw)
        {
            Vector3 n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
            body.Vertices.Add(new AvatarVertex { Position = a, Normal = n, Uv = new(0.1f, 0.1f), Weights = bw });
            body.Vertices.Add(new AvatarVertex { Position = b, Normal = n, Uv = new(0.9f, 0.1f), Weights = bw });
            body.Vertices.Add(new AvatarVertex { Position = c, Normal = n, Uv = new(0.9f, 0.9f), Weights = bw });
            body.Vertices.Add(new AvatarVertex { Position = a, Normal = n, Uv = new(0.1f, 0.1f), Weights = bw });
            body.Vertices.Add(new AvatarVertex { Position = c, Normal = n, Uv = new(0.9f, 0.9f), Weights = bw });
            body.Vertices.Add(new AvatarVertex { Position = d, Normal = n, Uv = new(0.1f, 0.9f), Weights = bw });
        }

        // Head front & back quads (vertices 0..11) for facial flex & Head1 adaptive surface bounds
        float headR = 0.095f * w;
        float headY0 = 1.45f * h;
        float headY1 = 1.60f * h;
        AddQuad(new(-headR, headY0, headR), new(headR, headY0, headR), new(headR, headY1, headR), new(-headR, headY1, headR), BoneWeight4.Single(head));
        AddQuad(new(headR, headY0, -headR), new(-headR, headY0, -headR), new(-headR, headY1, -headR), new(headR, headY1, -headR), BoneWeight4.Single(head));

        // Torso box surfaces (front/back/sides) so Spine2/Spine4/Pelvis adaptive bounds reflect actual widthScale
        float torsoX = 0.16f * w;
        float torsoZ = 0.11f * w;
        AddQuad(new(-torsoX, 0.86f * h, torsoZ), new(torsoX, 0.86f * h, torsoZ), new(torsoX, 1.38f * h, torsoZ), new(-torsoX, 1.38f * h, torsoZ), BoneWeight4.Single(chest));
        AddQuad(new(torsoX, 0.86f * h, -torsoZ), new(-torsoX, 0.86f * h, -torsoZ), new(-torsoX, 1.38f * h, -torsoZ), new(torsoX, 1.38f * h, -torsoZ), BoneWeight4.Single(upperChest));
        AddQuad(new(-torsoX, 0.84f * h, -torsoZ), new(torsoX, 0.84f * h, -torsoZ), new(torsoX, 0.98f * h, torsoZ), new(-torsoX, 0.98f * h, torsoZ), BoneWeight4.Single(hips));

        // Feet grounded at Y = 0
        AddQuad(new(0.04f * w, 0f, 0f), new(0.14f * w, 0f, 0f), new(0.14f * w, 0.08f * h, 0.12f * h), new(0.04f * w, 0.08f * h, 0.12f * h), BoneWeight4.Single(lFoot));
        AddQuad(new(-0.14f * w, 0f, 0f), new(-0.04f * w, 0f, 0f), new(-0.04f * w, 0.08f * h, 0.12f * h), new(-0.14f * w, 0.08f * h, 0.12f * h), BoneWeight4.Single(rFoot));

        if (includeOpenUpperArmSleeves)
        {
            // Open-ended hollow sleeve cylinders around L & R UpperArm -> Forearm (open proximal cut at UpperArm!)
            void AddOpenSleeveCylinder(float xStart, float xEnd, float yCenter, float radius, int upperBone, int lowerBone)
            {
                const int segs = 12;
                float xMid = 0.5f * (xStart + xEnd);
                for (int s = 0; s < segs; s++)
                {
                    float a0 = s * (2f * MathF.PI / segs);
                    float a1 = (s + 1) * (2f * MathF.PI / segs);
                    Vector3 off0 = new(0f, MathF.Cos(a0) * radius, MathF.Sin(a0) * radius);
                    Vector3 off1 = new(0f, MathF.Cos(a1) * radius, MathF.Sin(a1) * radius);

                    var p00 = new Vector3(xStart, yCenter, 0f) + off0;
                    var p01 = new Vector3(xStart, yCenter, 0f) + off1;
                    var p10 = new Vector3(xMid, yCenter, 0f) + off0;
                    var p11 = new Vector3(xMid, yCenter, 0f) + off1;
                    var p20 = new Vector3(xEnd, yCenter, 0f) + off0;
                    var p21 = new Vector3(xEnd, yCenter, 0f) + off1;

                    var wUpper = BoneWeight4.Single(upperBone);
                    var wMid = new BoneWeight4 { Bone0 = upperBone, Weight0 = 0.5f, Bone1 = lowerBone, Weight1 = 0.5f };
                    var wLower = BoneWeight4.Single(lowerBone);

                    // Segment 1 (UpperArm -> Elbow)
                    AddQuad(p00, p10, p11, p01, wUpper);
                    // Segment 2 (Elbow -> Mid-Forearm, weighted to forearm for realistic cuff boundary)
                    AddQuad(p10, p20, p21, p11, wLower);
                    _ = wMid;
                }
            }

            AddOpenSleeveCylinder(0.18f * w, 0.48f * w, 1.33f * h, 0.065f * w, lUpperArm, lLowerArm);
            AddOpenSleeveCylinder(-0.18f * w, -0.48f * w, 1.33f * h, 0.065f * w, rUpperArm, rLowerArm);
        }
        else
        {
            // Minimal forearm/hand quads
            AddQuad(new(0.40f * w, 1.28f * h, 0.04f), new(0.62f * w, 1.28f * h, 0.04f), new(0.62f * w, 1.38f * h, 0.04f), new(0.40f * w, 1.38f * h, 0.04f),
                new BoneWeight4 { Bone0 = lLowerArm, Weight0 = 0.6f, Bone1 = lHand, Weight1 = 0.4f });
            AddQuad(new(-0.62f * w, 1.28f * h, 0.04f), new(-0.40f * w, 1.28f * h, 0.04f), new(-0.40f * w, 1.38f * h, 0.04f), new(-0.62f * w, 1.38f * h, 0.04f),
                new BoneWeight4 { Bone0 = rLowerArm, Weight0 = 0.6f, Bone1 = rHand, Weight1 = 0.4f });
        }

        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = body.Vertices.Count });
        scene.MeshParts.Add(body);
        return scene;
    }

    private static Dictionary<string, string> ParseAttachments(string qcText)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(qcText, @"\$Attachment\s+""([^""]+)""\s+(.+)", RegexOptions.IgnoreCase))
        {
            result[m.Groups[1].Value] = m.Groups[2].Value.Trim();
        }
        return result;
    }

    private static Vector3 ParseSingleVector(string text, string pattern)
    {
        var m = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
        Assert.True(m.Success, $"Pattern not found in QC: {pattern}");
        return new Vector3(
            float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
            float.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
            float.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
    }

    private static (Vector3 Min, Vector3 Max) ParseBBox(string qcText)
    {
        var m = Regex.Match(
            qcText,
            @"\$BBox\s+([-\d\.]+)\s+([-\d\.]+)\s+([-\d\.]+)\s+([-\d\.]+)\s+([-\d\.]+)\s+([-\d\.]+)",
            RegexOptions.IgnoreCase);
        Assert.True(m.Success, "$BBox line missing in QC.");
        return (
            new Vector3(
                float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                float.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                float.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)),
            new Vector3(
                float.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture),
                float.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture),
                float.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture)));
    }

    private static Dictionary<string, (Vector3 Min, Vector3 Max)> ParseHitboxes(string qcText)
    {
        var result = new Dictionary<string, (Vector3 Min, Vector3 Max)>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(
                     qcText,
                     @"\$HBox\s+\d+\s+""([^""]+)""\s+([-\d\.]+)\s+([-\d\.]+)\s+([-\d\.]+)\s+([-\d\.]+)\s+([-\d\.]+)\s+([-\d\.]+)",
                     RegexOptions.IgnoreCase))
        {
            result[m.Groups[1].Value] = (
                new Vector3(
                    float.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                    float.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                    float.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture)),
                new Vector3(
                    float.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture),
                    float.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture),
                    float.Parse(m.Groups[7].Value, CultureInfo.InvariantCulture)));
        }
        return result;
    }

    private sealed record ParsedPhysicsHull(
        int BoneId,
        string BoneName,
        Vector3 Center,
        Vector3 AxisX,
        Vector3 AxisY,
        Vector3 AxisZ,
        Vector3 HalfExtents,
        int TriangleCount);

    private static List<ParsedPhysicsHull> ParsePhysicsSmdBoneHulls(string physicsSmdPath, IReadOnlyList<SmdBone> bones)
    {
        var boneById = bones.ToDictionary(b => b.Id);
        var boneVerts = new Dictionary<int, List<Vector3>>();
        var boneTriCounts = new Dictionary<int, int>();

        var lines = File.ReadAllLines(physicsSmdPath);
        bool inTriangles = false;
        int lineInTri = 0;
        int curBone = -1;

        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line == "triangles") { inTriangles = true; lineInTri = 0; continue; }
            if (line == "end") { inTriangles = false; continue; }
            if (!inTriangles) continue;

            if (lineInTri == 0)
            {
                lineInTri = 1;
                curBone = -1;
                continue;
            }

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int boneId = int.Parse(parts[0], CultureInfo.InvariantCulture);
            var pos = new Vector3(
                float.Parse(parts[1], CultureInfo.InvariantCulture),
                float.Parse(parts[2], CultureInfo.InvariantCulture),
                float.Parse(parts[3], CultureInfo.InvariantCulture));
            if (curBone < 0) curBone = boneId;
            if (!boneVerts.TryGetValue(boneId, out var list))
            {
                list = [];
                boneVerts[boneId] = list;
            }
            list.Add(pos);

            lineInTri++;
            if (lineInTri == 4)
            {
                boneTriCounts[curBone] = boneTriCounts.GetValueOrDefault(curBone) + 1;
                lineInTri = 0;
            }
        }

        // Reconstruct each bone's exact oriented bounding box in its bone world frame
        var result = new List<ParsedPhysicsHull>(boneVerts.Count);
        foreach (var (boneId, verts) in boneVerts)
        {
            var bone = boneById[boneId];
            var rot = SourceMath.ExtractRotationMatrix(bone.WorldMatrix);
            Vector3 ax = Vector3.Normalize(new Vector3(rot.M11, rot.M12, rot.M13));
            Vector3 ay = Vector3.Normalize(new Vector3(rot.M21, rot.M22, rot.M23));
            Vector3 az = Vector3.Normalize(new Vector3(rot.M31, rot.M32, rot.M33));

            float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
            float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
            float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
            foreach (var p in verts)
            {
                float px = Vector3.Dot(p, ax);
                float py = Vector3.Dot(p, ay);
                float pz = Vector3.Dot(p, az);
                if (px < minX) minX = px; if (px > maxX) maxX = px;
                if (py < minY) minY = py; if (py > maxY) maxY = py;
                if (pz < minZ) minZ = pz; if (pz > maxZ) maxZ = pz;
            }

            Vector3 center = ax * (0.5f * (minX + maxX)) + ay * (0.5f * (minY + maxY)) + az * (0.5f * (minZ + maxZ));
            Vector3 half = new(0.5f * (maxX - minX), 0.5f * (maxY - minY), 0.5f * (maxZ - minZ));
            result.Add(new ParsedPhysicsHull(boneId, bone.Name, center, ax, ay, az, half, boneTriCounts.GetValueOrDefault(boneId)));
        }

        return result;
    }

    private static float ComputeObbSatGap(ParsedPhysicsHull a, ParsedPhysicsHull b)
    {
        Span<Vector3> axesA = [a.AxisX, a.AxisY, a.AxisZ];
        Span<Vector3> axesB = [b.AxisX, b.AxisY, b.AxisZ];
        Vector3 delta = b.Center - a.Center;
        float maxGap = float.NegativeInfinity;

        float EvalAxis(Vector3 axis)
        {
            float lenSq = axis.LengthSquared();
            if (lenSq < 1e-8f) return float.NegativeInfinity;
            Vector3 n = axis / MathF.Sqrt(lenSq);
            float dist = MathF.Abs(Vector3.Dot(delta, n));
            float rA =
                a.HalfExtents.X * MathF.Abs(Vector3.Dot(a.AxisX, n)) +
                a.HalfExtents.Y * MathF.Abs(Vector3.Dot(a.AxisY, n)) +
                a.HalfExtents.Z * MathF.Abs(Vector3.Dot(a.AxisZ, n));
            float rB =
                b.HalfExtents.X * MathF.Abs(Vector3.Dot(b.AxisX, n)) +
                b.HalfExtents.Y * MathF.Abs(Vector3.Dot(b.AxisY, n)) +
                b.HalfExtents.Z * MathF.Abs(Vector3.Dot(b.AxisZ, n));
            return dist - (rA + rB);
        }

        for (int i = 0; i < 3; i++)
        {
            float gA = EvalAxis(axesA[i]);
            if (gA > maxGap) maxGap = gA;
            float gB = EvalAxis(axesB[i]);
            if (gB > maxGap) maxGap = gB;
        }
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
            {
                float gC = EvalAxis(Vector3.Cross(axesA[i], axesB[j]));
                if (gC > maxGap) maxGap = gC;
            }
        }
        return maxGap;
    }

    private static List<Vector3> ParseSmdVertexPositions(string smdPath)
    {
        var positions = new List<Vector3>();
        bool inTriangles = false;
        int lineInTri = 0;
        foreach (string raw in File.ReadAllLines(smdPath))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line == "triangles") { inTriangles = true; lineInTri = 0; continue; }
            if (line == "end") { inTriangles = false; continue; }
            if (!inTriangles) continue;
            if (lineInTri == 0) { lineInTri = 1; continue; }

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            positions.Add(new Vector3(
                float.Parse(parts[1], CultureInfo.InvariantCulture),
                float.Parse(parts[2], CultureInfo.InvariantCulture),
                float.Parse(parts[3], CultureInfo.InvariantCulture)));
            lineInTri++;
            if (lineInTri == 4) lineInTri = 0;
        }
        return positions;
    }

    private static Dictionary<int, Dictionary<int, Vector3>> ParseVtaVertexFrames(string vtaPath)
    {
        var frames = new Dictionary<int, Dictionary<int, Vector3>>();
        bool inVertAnim = false;
        int currentFrame = -1;

        foreach (string raw in File.ReadAllLines(vtaPath))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line == "vertexanimation") { inVertAnim = true; continue; }
            if (line == "end") { inVertAnim = false; continue; }
            if (!inVertAnim) continue;

            if (line.StartsWith("time ", StringComparison.Ordinal))
            {
                currentFrame = int.Parse(line[5..].Trim(), CultureInfo.InvariantCulture);
                frames[currentFrame] = new Dictionary<int, Vector3>();
                continue;
            }

            if (currentFrame >= 0)
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                int vid = int.Parse(parts[0], CultureInfo.InvariantCulture);
                frames[currentFrame][vid] = new Vector3(
                    float.Parse(parts[1], CultureInfo.InvariantCulture),
                    float.Parse(parts[2], CultureInfo.InvariantCulture),
                    float.Parse(parts[3], CultureInfo.InvariantCulture));
            }
        }
        return frames;
    }
}
