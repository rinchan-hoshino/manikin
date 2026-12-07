using System.Numerics;
using Manikin.Core.Exporters;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

public sealed class WysiwygPreviewAndSeq923Tests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "manikin_wysiwyg_tests_" + Guid.NewGuid().ToString("N"));

    public WysiwygPreviewAndSeq923Tests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void CoopSeq923Fix_CompanionProportionsIncludeAvoidsLocalSeqCollisionOnNick()
    {
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Nick,
            EnableProportionTrick = true,
            GenerateFirstPersonArms = true
        };

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        var manifest = SmdWriter.ExportAll(retargeted, _tempDir, new Dictionary<int, string> { [0] = "body" }, splitForStudioMdl: false);
        var (mainQcPath, _, propQcPath, propModelRelPath, propShimQcPath, propShimModelRelPath, _) = QcGenerator.GenerateWithCompanionAndShim(
            retargeted, manifest, options, _tempDir, "models/survivors/manikin/nick_test");

        Assert.NotNull(propQcPath);
        Assert.NotNull(propModelRelPath);
        Assert.NotNull(propShimQcPath);
        Assert.NotNull(propShimModelRelPath);
        Assert.True(File.Exists(propQcPath));
        Assert.True(File.Exists(propShimQcPath));

        string rootQc = File.ReadAllText(mainQcPath);
        string shimQc = File.ReadAllText(propShimQcPath);
        string compQc = File.ReadAllText(propQcPath);

        // Root survivor_gambler.qc has ONLY 2 local sequences (gambler + ragdoll), zero $DeclareSequence,
        // and includes the 0-seq depth-1 shim LAST after anim_gambler & gestures_gambler,
        // which defers manikin_prop_gambler_*.mdl to depth-2 after XDR slot_001..048 & xnim_*.mdl.
        Assert.DoesNotContain("$Include \"declare_gambler.qci\"", rootQc);
        Assert.DoesNotContain("$Sequence \"proportions\"", rootQc);
        int idxAnim = rootQc.IndexOf("$IncludeModel \"survivors/anim_gambler.mdl\"", StringComparison.Ordinal);
        int idxGest = rootQc.IndexOf("$IncludeModel \"survivors/gestures_gambler.mdl\"", StringComparison.Ordinal);
        int idxShim = rootQc.IndexOf($"$IncludeModel \"{propShimModelRelPath}\"", StringComparison.Ordinal);
        Assert.True(idxAnim >= 0 && idxGest > idxAnim && idxShim > idxGest);

        Assert.Contains($"$ModelName \"{propShimModelRelPath}\"", shimQc);
        Assert.Contains($"$IncludeModel \"{propModelRelPath}\"", shimQc);
        Assert.DoesNotContain("$Sequence", shimQc);

        // Companion QC preserves full reference skeleton via $bonemerge (including Neck1 & Head1)
        // and contains predelta autoplay proportions + foot IK release.
        Assert.Contains($"$ModelName \"{propModelRelPath}\"", compQc);
        Assert.Contains("$bonemerge \"ValveBiped.Bip01_Neck1\"", compQc);
        Assert.Contains("$bonemerge \"ValveBiped.Bip01_Head1\"", compQc);
        Assert.Contains("$Sequence \"proportions\" \"a_proportions\" {", compQc);
        Assert.Contains("predelta", compQc);
        Assert.Contains("autoplay", compQc);
        Assert.Contains("ikrule \"rfoot\" release", compQc);
        Assert.Contains("ikrule \"lfoot\" release", compQc);
    }

    [Fact]
    public void MultiFrameClipEvaluator_ProducesSmoothTimeVaryingPosesAcrossAllPreviewActions()
    {
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        var options = new ConvertOptions { TargetSurvivor = SurvivorKind.Nick };
        var model = new AvatarRetargetPipeline().Process(scene, options);

        PreviewPoseKind[] actions =
        [
            PreviewPoseKind.BindPose,
            PreviewPoseKind.Pistol,
            PreviewPoseKind.WalkPistol,
            PreviewPoseKind.Rifle,
            PreviewPoseKind.Run,
            PreviewPoseKind.CrouchRifle,
            PreviewPoseKind.Melee,
            PreviewPoseKind.Medkit
        ];

        foreach (var action in actions)
        {
            var poseT0 = SourcePoseEvaluator.EvaluateClipPoseAtTime(model, action, 0.0f, l4d2Dir: null);
            var poseT1 = SourcePoseEvaluator.EvaluateClipPoseAtTime(model, action, 0.35f, l4d2Dir: null);

            Assert.Equal(model.ProportionSkeleton.Count, poseT0.BoneWorldMatrices.Length);
            Assert.Equal(model.ProportionSkeleton.Count, poseT1.BoneSkinDualQuaternions.Length);
            Assert.True(poseT0.TryGetWeaponBoneWorld(out var wb0));
            Assert.True(float.IsFinite(wb0.M41) && float.IsFinite(wb0.M42) && float.IsFinite(wb0.M43));

            if (action != PreviewPoseKind.BindPose)
            {
                // Verify continuous motion between t=0.0s and t=0.35s
                float maxBoneDelta = 0f;
                for (int i = 0; i < poseT0.BoneWorldMatrices.Length; i++)
                {
                    float d = Vector3.Distance(poseT0.BoneWorldMatrices[i].Translation, poseT1.BoneWorldMatrices[i].Translation);
                    if (d > maxBoneDelta) maxBoneDelta = d;
                }
                Assert.True(maxBoneDelta > 1e-4f, $"Expected smooth multi-frame motion for {action}, got delta={maxBoneDelta}");
            }
        }
    }

    [Fact]
    public void ViewmodelPreviewEvaluator_ReturnsAuthenticL4d2CameraSpecSkinningAndWeaponMesh()
    {
        var vmSkeleton = SurvivorTemplateCatalog.LoadViewmodelSkeleton(SurvivorKind.Nick);

        foreach (ViewmodelWeaponKind weapon in Enum.GetValues<ViewmodelWeaponKind>())
        {
            var evalIdle = ViewmodelPreviewEvaluator.Evaluate(vmSkeleton, weapon, ViewmodelActionKind.Idle, 0.25f, l4d2Dir: null);
            var evalDeploy = ViewmodelPreviewEvaluator.Evaluate(vmSkeleton, weapon, ViewmodelActionKind.Deploy, 0.05f, l4d2Dir: null);

            Assert.Equal(51f, evalIdle.CameraSpec.VerticalFovDegrees);
            Assert.Equal(0.5f, evalIdle.CameraSpec.NearPlane);
            Assert.Equal(Vector3.Zero, evalIdle.CameraSpec.SourceEyePosition);
            Assert.Equal(Vector3.UnitX, evalIdle.CameraSpec.SourceForward);
            Assert.Equal(Vector3.UnitZ, evalIdle.CameraSpec.SourceUp);

            Assert.Equal(vmSkeleton.Count, evalIdle.ArmsBoneWorldMatrices.Length);
            Assert.Equal(vmSkeleton.Count, evalIdle.ArmsBoneSkinMatrices.Length);
            Assert.Equal(vmSkeleton.Count, evalIdle.ArmsBoneSkinDualQuaternions.Length);
            Assert.NotNull(evalIdle.WeaponMesh);
            Assert.True(evalIdle.WeaponMesh!.TriangleVertices.Count >= 12);

            // Deploy at t=0.05s sits lower than idle
            Assert.True(evalDeploy.ArmsBoneWorldMatrices[0].Translation.Z < evalIdle.ArmsBoneWorldMatrices[0].Translation.Z);
        }
    }

    [Fact]
    public void AttachmentPreviewEvaluator_PlacesNicksHolsteredPistolOnOuterRightThighNotBetweenThighs()
    {
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        var nickOptions = new ConvertOptions { TargetSurvivor = SurvivorKind.Nick };
        var nickModel = new AvatarRetargetPipeline().Process(scene, nickOptions);
        var bindPose = SourcePoseEvaluator.EvaluateClipPoseAtTime(nickModel, PreviewPoseKind.BindPose, 0f);

        var items = AttachmentPreviewEvaluator.EvaluateHolsteredAttachments(nickModel, bindPose, l4d2Dir: null);
        var pistol = items.FirstOrDefault(i => i.Slot == HolsteredAttachmentSlot.Pistol);
        var primary = items.FirstOrDefault(i => i.Slot == HolsteredAttachmentSlot.PrimaryRifle);
        var medkit = items.FirstOrDefault(i => i.Slot == HolsteredAttachmentSlot.Medkit);

        Assert.NotNull(pistol);
        Assert.NotNull(primary);
        Assert.NotNull(medkit);
        Assert.Equal("ValveBiped.Bip01_R_Thigh", pistol!.ParentBoneName);

        // Verify Nick's holstered pistol sits on the OUTER right thigh, NOT between thighs!
        // Compute midpoint between L_Thigh and R_Thigh; pistol must be further from L_Thigh than R_Thigh is
        // (i.e. lateral dot away from midline is strictly positive).
        Assert.True(bindPose.WorldByBoneName.TryGetValue("ValveBiped.Bip01_R_Thigh", out var rThighWorld));
        Assert.True(bindPose.WorldByBoneName.TryGetValue("ValveBiped.Bip01_L_Thigh", out var lThighWorld));

        Vector3 rPos = rThighWorld.Translation;
        Vector3 lPos = lThighWorld.Translation;
        Vector3 outwardRightDir = Vector3.Normalize(new Vector3(rPos.X - lPos.X, rPos.Y - lPos.Y, 0f));
        float lateralFromRThigh = Vector3.Dot(pistol.WorldPosition - rPos, outwardRightDir);

        Assert.True(lateralFromRThigh > 0.5f,
            $"Nick's holstered pistol must sit on the OUTER side of R_Thigh (lateralFromRThigh > 0.5\"), got {lateralFromRThigh:F2}\" (pistol={pistol.WorldPosition}, rThigh={rPos}, lThigh={lPos})");
    }

    [Fact]
    public void FacialFlexPreviewer_EvaluatesPresetsWithExactUnitControllerBoundsWithoutMutatingSource()
    {
        var headPart = new RetargetedMeshPart { Name = "Body_Head" };
        var basePos = new Vector3(1f, 2f, 60f);
        var baseNrm = Vector3.UnitX;
        headPart.Vertices.Add(new RetargetedVertex { Position = basePos, Normal = baseNrm, Uv = Vector2.Zero, Bone0 = 0, Weight0 = 1f, LinkCount = 1 });
        headPart.Vertices.Add(new RetargetedVertex { Position = basePos + new Vector3(0f, 0f, 1f), Normal = baseNrm, Uv = Vector2.Zero, Bone0 = 0, Weight0 = 1f, LinkCount = 1 });

        headPart.FlexChannels.Add(new RetargetedFlexChannel
        {
            Name = "jaw_drop",
            SourceBlendShapeName = "vrc.v_aa",
            VertexIndices = [0],
            PositionDeltas = [new Vector3(0f, 0f, -0.25f)],
            NormalDeltas = [new Vector3(0f, 0f, -0.1f)]
        });
        headPart.FlexChannels.Add(new RetargetedFlexChannel
        {
            Name = "blink",
            SourceBlendShapeName = "Blink",
            VertexIndices = [1],
            PositionDeltas = [new Vector3(0f, 0f, -0.15f)],
            NormalDeltas = [Vector3.Zero]
        });

        var none = FacialFlexPreviewer.Evaluate(headPart, FacialExpressionPreset.None, 1.0f);
        Assert.Equal(basePos, none.Positions[0]);

        var speakAa = FacialFlexPreviewer.Evaluate(headPart, FacialExpressionPreset.SpeakAa, 1.0f);
        Assert.True(speakAa.Positions[0].Z < basePos.Z - 0.15f);
        Assert.Equal(basePos + new Vector3(0f, 0f, 1f), speakAa.Positions[1]);

        var blink = FacialFlexPreviewer.Evaluate(headPart, FacialExpressionPreset.Blink, 1.0f);
        Assert.Equal(basePos, blink.Positions[0]);
        Assert.True(blink.Positions[1].Z < basePos.Z + 1f - 0.10f);

        // Over-driving custom weight > 1.0 must clamp strictly to VtaWriter's [0, 1] controller bound
        var overdriven = FacialFlexPreviewer.EvaluateCustom(headPart, new Dictionary<string, float> { ["jaw_drop"] = 3.5f });
        Assert.Equal(basePos.Z - 0.25f, overdriven.Positions[0].Z, precision: 4);

        // Original part vertices must remain untouched
        Assert.Equal(basePos, headPart.Vertices[0].Position);
    }

    [Fact]
    public void AttachmentPreviewEvaluator_OrientsNicksHolsteredPistolBarrelDownwardAlongRightThigh()
    {
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        var nickModel = new AvatarRetargetPipeline().Process(scene, new ConvertOptions { TargetSurvivor = SurvivorKind.Nick });
        var bindPose = SourcePoseEvaluator.EvaluateClipPoseAtTime(nickModel, PreviewPoseKind.BindPose, 0f);

        var items = AttachmentPreviewEvaluator.EvaluateHolsteredAttachments(
            nickModel, bindPose, l4d2Dir: null, [HolsteredAttachmentSlot.Pistol]);
        var pistol = Assert.Single(items);

        Assert.True(bindPose.WorldByBoneName.TryGetValue("ValveBiped.Bip01_R_Thigh", out var rThighWorld));
        Assert.True(bindPose.WorldByBoneName.TryGetValue("ValveBiped.Bip01_R_Calf", out var rCalfWorld));

        // WeaponBoneToAttachmentRotation maps weapon_bone +Z (pistol barrel) -> attachment +X (along R_Thigh +X downward)
        Vector3 mappedBarrelInAttSpace = Vector3.Normalize(
            Vector3.TransformNormal(Vector3.UnitZ, AttachmentPreviewEvaluator.WeaponBoneToAttachmentRotation));
        Assert.True(mappedBarrelInAttSpace.X > 0.99f,
            $"Expected WeaponBoneToAttachmentRotation to map +Z barrel to +X, got {mappedBarrelInAttSpace}");

        Vector3 barrelWorldDir = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, pistol.WorldMatrix));
        Vector3 thighDownDir = Vector3.Normalize(rCalfWorld.Translation - rThighWorld.Translation);
        Vector3 thighPlusXDir = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitX, rThighWorld));

        float alignWithThighX = Vector3.Dot(barrelWorldDir, thighPlusXDir);
        float alignWithThighDown = Vector3.Dot(barrelWorldDir, thighDownDir);

        Assert.True(alignWithThighX > 0.75f,
            $"Expected Nick's holstered pistol barrel to align along R_Thigh +X (> 0.75), got dot={alignWithThighX:F3} (barrel={barrelWorldDir}, thighX={thighPlusXDir})");
        Assert.True(alignWithThighDown > 0.75f && barrelWorldDir.Z < -0.65f,
            $"Expected Nick's holstered pistol barrel to point downward along outer thigh (not horizontal), got barrel={barrelWorldDir}, thighDown={thighDownDir}");
    }

    [Fact]
    public void FacialFlex_SpeakAaAndQcRuleExpression_PreventMouthVisemeOverSumming()
    {
        var headPart = new RetargetedMeshPart { Name = "Body_Head" };
        var basePos = new Vector3(0f, -2f, 64f);
        headPart.Vertices.Add(new RetargetedVertex
        {
            Position = basePos,
            Normal = -Vector3.UnitY,
            Uv = Vector2.Zero,
            Bone0 = 0,
            Weight0 = 1f,
            LinkCount = 1
        });
        headPart.FlexChannels.Add(new RetargetedFlexChannel
        {
            Name = "jaw_drop",
            SourceBlendShapeName = "vrc.v_aa",
            VertexIndices = [0],
            PositionDeltas = [new Vector3(0f, 0f, -0.25f)],
            NormalDeltas = [Vector3.Zero]
        });
        headPart.FlexChannels.Add(new RetargetedFlexChannel
        {
            Name = "lip_part",
            SourceBlendShapeName = "vrc.v_e",
            VertexIndices = [0],
            PositionDeltas = [new Vector3(0f, 0f, -0.20f)],
            NormalDeltas = [Vector3.Zero]
        });

        // SpeakAa must drive a single primary mouth viseme (jaw_drop) without 1.5x stacking lip_part
        var speakAa = FacialFlexPreviewer.Evaluate(headPart, FacialExpressionPreset.SpeakAa, 1.0f);
        Assert.True(speakAa.ActiveChannelWeights.TryGetValue("jaw_drop", out float jawW) && jawW > 0.7f && jawW <= 1.0f);
        Assert.False(speakAa.ActiveChannelWeights.ContainsKey("lip_part"));
        float dispAa = Vector3.Distance(speakAa.Positions[0], basePos);
        Assert.True(dispAa <= 0.25f + 1e-4f, $"SpeakAa displacement must not exceed 1.0x single channel (<= 0.25\"), got {dispAa:F4}\"");

        // EvaluateCustom with simultaneous jaw_drop=0.85 + lip_part=0.65 must normalize combined sum <= 1.0
        var custom = FacialFlexPreviewer.EvaluateCustom(headPart, new Dictionary<string, float>
        {
            ["jaw_drop"] = 0.85f,
            ["lip_part"] = 0.65f
        });
        float combinedWeight = custom.ActiveChannelWeights["jaw_drop"] + custom.ActiveChannelWeights["lip_part"];
        Assert.InRange(combinedWeight, 0.999f, 1.001f);
        float dispCustom = Vector3.Distance(custom.Positions[0], basePos);
        Assert.True(dispCustom <= 0.25f + 1e-4f, $"Normalized custom mouth displacement must not over-sum (<= 0.25\"), got {dispCustom:F4}\"");

        // VtaWriter.ResolveRuleExpression must damp secondary mouth visemes by * (1 - jaw_drop)
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "jaw_drop", "lip_part", "lip_funnel", "smile" };
        Assert.Equal("jaw_drop", VtaWriter.ResolveRuleExpression("jaw_drop", present));
        Assert.Contains("* (1 - jaw_drop)", VtaWriter.ResolveRuleExpression("lip_part", present));
        Assert.Contains("* (1 - jaw_drop)", VtaWriter.ResolveRuleExpression("lip_funnel", present));
        Assert.DoesNotContain("* (1 - jaw_drop)", VtaWriter.ResolveRuleExpression("smile", present));

        // Verify QcGenerator emits the damped %lip_part rule in generated QC
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        var model = new AvatarRetargetPipeline().Process(scene, new ConvertOptions { TargetSurvivor = SurvivorKind.Nick });
        model.MeshParts[0].FlexChannels.Clear();
        model.MeshParts[0].FlexChannels.Add(new RetargetedFlexChannel
        {
            Name = "jaw_drop",
            SourceBlendShapeName = "vrc.v_aa",
            VertexIndices = [0],
            PositionDeltas = [new Vector3(0f, 0f, -0.2f)],
            NormalDeltas = [Vector3.Zero]
        });
        model.MeshParts[0].FlexChannels.Add(new RetargetedFlexChannel
        {
            Name = "lip_part",
            SourceBlendShapeName = "vrc.v_e",
            VertexIndices = [0],
            PositionDeltas = [new Vector3(0f, 0f, -0.15f)],
            NormalDeltas = [Vector3.Zero]
        });
        var manifest = SmdWriter.ExportAll(model, _tempDir, new Dictionary<int, string> { [0] = "body" }, splitForStudioMdl: false);
        var (qcPath, _, _, _, _) = QcGenerator.GenerateWithCompanion(
            model, manifest, new ConvertOptions { TargetSurvivor = SurvivorKind.Nick }, _tempDir, "models/survivors/manikin/flex_test");
        string qcText = File.ReadAllText(qcPath);
        Assert.Contains("%lip_part = ((right_part + left_part) * 0.5) * (1 - jaw_drop)", qcText);
    }

    [Fact]
    public void OffShoulderSleeve_RuleAProtectionAndC1SmoothstepCoherence_PreventWeightCliff()
    {
        // 1. Rule A protection in BuildVirtualLimbDriverMap:
        //    A sleeve PhysBone root (e.g. UpperArmSode_R) co-located with RightUpperArm must retain its
        //    Rule A exact co-located mapping even when its PhysBone chain/collider reaches toward RightLowerArm.
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        int chestIdx = scene.Bones.FindIndex(b => b.HumanoidRole == HumanoidBone.Chest);
        int rUpperIdx = scene.Bones.FindIndex(b => b.HumanoidRole == HumanoidBone.RightUpperArm);
        int rLowerIdx = scene.Bones.FindIndex(b => b.HumanoidRole == HumanoidBone.RightLowerArm);
        Assert.True(chestIdx >= 0 && rUpperIdx >= 0 && rLowerIdx >= 0);

        Vector3 rUpperPos = scene.Bones[rUpperIdx].WorldMatrix.Translation;
        Vector3 rLowerPos = scene.Bones[rLowerIdx].WorldMatrix.Translation;
        Vector3 chestPos = scene.Bones[chestIdx].WorldMatrix.Translation;
        int sodeRootIdx = scene.Bones.Count;
        scene.Bones.Add(new AvatarBone
        {
            Index = sodeRootIdx,
            Name = "UpperArmSode_R(UsagisanRoomWearRe)",
            ParentIndex = chestIdx,
            HumanoidRole = HumanoidBone.None,
            LocalPosition = rUpperPos - chestPos,
            LocalRotation = Quaternion.Identity,
            LocalScale = Vector3.One,
            WorldMatrix = Matrix4x4.CreateTranslation(rUpperPos)
        });
        int sodeTipIdx = scene.Bones.Count;
        Vector3 sodeTipPos = Vector3.Lerp(rUpperPos, rLowerPos, 0.85f);
        scene.Bones.Add(new AvatarBone
        {
            Index = sodeTipIdx,
            Name = "UpperArmSode_R_001",
            ParentIndex = sodeRootIdx,
            HumanoidRole = HumanoidBone.None,
            LocalPosition = sodeTipPos - rUpperPos,
            LocalRotation = Quaternion.Identity,
            LocalScale = Vector3.One,
            WorldMatrix = Matrix4x4.CreateTranslation(sodeTipPos)
        });
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = sodeRootIdx
        });

        var roleToBone = new Dictionary<HumanoidBone, int>();
        for (int i = 0; i < scene.Bones.Count; i++)
        {
            if (scene.Bones[i].HumanoidRole != HumanoidBone.None)
                roleToBone.TryAdd(scene.Bones[i].HumanoidRole, i);
        }

        var virtualDrivers = AvatarRetargetPipeline.BuildVirtualLimbDriverMap(scene, roleToBone);
        Assert.True(virtualDrivers.TryGetValue(sodeRootIdx, out int mappedDriver));
        Assert.Equal(rUpperIdx, mappedDriver);

        // 2. C1 smoothstep continuity in ApplyLateralSleeveCoherentWeights:
        //    Adjacent vertices straddling wArm=0.05 or r=rOuter must not experience a hard weight cliff.
        var ctx = new AvatarRetargetPipeline.LateralSleeveCoherenceContext
        {
            LeftUpperArmSrcIdx = -1,
            RightUpperArmSrcIdx = rUpperIdx,
            LeftUpperPos = Vector3.Zero,
            LeftLowerPos = Vector3.Zero,
            RightUpperPos = new Vector3(0f, 0f, 0f),
            RightLowerPos = new Vector3(10f, 0f, 0f),
            TorsoOrClavicleSrcBones = new HashSet<int> { chestIdx },
            LeftArmSrcBones = new HashSet<int>(),
            RightArmSrcBones = new HashSet<int> { rUpperIdx, rLowerIdx }
        };

        float EvalTransferredUpperWeight(Vector3 pos, float wArm)
        {
            Span<(int Bone, float Weight)> weights =
            [
                (chestIdx, 1f - wArm),
                (rUpperIdx, wArm),
                (0, 0f),
                (0, 0f)
            ];
            AvatarRetargetPipeline.ApplyLateralSleeveCoherentWeights(weights, pos, ctx);
            float upperW = 0f;
            for (int i = 0; i < weights.Length; i++)
                if (weights[i].Bone == rUpperIdx) upperW += weights[i].Weight;
            return upperW;
        }

        // Across wArm = 0.05 threshold (0.049 vs 0.055): must be C1 smooth, no cliff
        float wBelow = EvalTransferredUpperWeight(new Vector3(5f, 1f, 0f), 0.049f);
        float wJustAbove = EvalTransferredUpperWeight(new Vector3(5f, 1f, 0f), 0.055f);
        Assert.True(MathF.Abs(wJustAbove - wBelow) < 0.02f,
            $"Expected C1 smoothstep across wArm=0.05 boundary, got jump {wBelow:F4} -> {wJustAbove:F4}");

        // Across rOuter = max(10 * 0.55, 4.5) = 5.5 threshold (r=5.45 vs r=5.55): must be C1 smooth
        float rOutside = EvalTransferredUpperWeight(new Vector3(5f, 5.55f, 0f), 0.45f);
        float rJustInside = EvalTransferredUpperWeight(new Vector3(5f, 5.45f, 0f), 0.45f);
        Assert.True(MathF.Abs(rJustInside - rOutside) < 0.02f,
            $"Expected C1 smoothstep across radial rOuter boundary, got jump {rOutside:F4} -> {rJustInside:F4}");

        // Deep inside sleeve (t=0.5, r=0.5, wArm=0.5): full smooth convergence to ~1.0 upper-arm weight
        float wInterior = EvalTransferredUpperWeight(new Vector3(5f, 0.5f, 0f), 0.50f);
        Assert.True(wInterior > 0.99f, $"Expected full sleeve coherence interior weight > 0.99, got {wInterior:F4}");

        // 3. Ribcage T-Pose-space protection: vertices inboard of UpperArm_T.X (|X_tpose| <= |UpperArm_T.X|)
        //    must suffer 0.0 weight modification even if they carry slight arm weight and sit near the shoulder.
        var tPoseCtx = new AvatarRetargetPipeline.LateralSleeveCoherenceContext
        {
            LeftUpperArmSrcIdx = -1,
            RightUpperArmSrcIdx = rUpperIdx,
            LeftUpperPos = new Vector3(-5f, 0f, 50f),
            LeftLowerPos = new Vector3(-15f, 0f, 50f),
            RightUpperPos = new Vector3(5f, 0f, 50f),
            RightLowerPos = new Vector3(15f, 0f, 50f),
            TorsoOrClavicleSrcBones = new HashSet<int> { chestIdx },
            LeftArmSrcBones = new HashSet<int>(),
            RightArmSrcBones = new HashSet<int> { rUpperIdx, rLowerIdx }
        };
        Span<(int Bone, float Weight)> ribWeights = [(chestIdx, 0.70f), (rUpperIdx, 0.30f), (0, 0f), (0, 0f)];
        AvatarRetargetPipeline.ApplyLateralSleeveCoherentWeights(ribWeights, new Vector3(4.5f, 0f, 47.5f), tPoseCtx);
        Assert.Equal(0.70f, ribWeights[0].Weight, 6);
        Assert.Equal(0.30f, ribWeights[1].Weight, 6);

        // At exactly |X_tpose| == |UpperArm_T.X| (5.0f): still 0.0 weight modification
        Span<(int Bone, float Weight)> shoulderEdgeWeights = [(chestIdx, 0.70f), (rUpperIdx, 0.30f), (0, 0f), (0, 0f)];
        AvatarRetargetPipeline.ApplyLateralSleeveCoherentWeights(shoulderEdgeWeights, new Vector3(5.0f, 0f, 48.0f), tPoseCtx);
        Assert.Equal(0.70f, shoulderEdgeWeights[0].Weight, 6);
        Assert.Equal(0.30f, shoulderEdgeWeights[1].Weight, 6);

        // Geometry/skinning-weight-driven classification (zero part-name or BlendShape-count heuristics):
        // Base body mesh spanning Head + Torso + Arms + Hands must be skipped even if named in Chinese/numbers,
        // while a shoulder/arm garment mesh is processed even if named "网格_01" with >= 5 BlendShapes.
        var geoScene = new AvatarScene { Name = "GeoSleeveTest" };
        geoScene.Bones.Add(new AvatarBone { Name = "B0", HumanoidRole = HumanoidBone.Chest });
        geoScene.Bones.Add(new AvatarBone { Name = "B1", HumanoidRole = HumanoidBone.RightUpperArm, ParentIndex = 0 });
        geoScene.Bones.Add(new AvatarBone { Name = "B2", HumanoidRole = HumanoidBone.Head, ParentIndex = 0 });
        geoScene.Bones.Add(new AvatarBone { Name = "B3", HumanoidRole = HumanoidBone.RightHand, ParentIndex = 1 });

        var baseBodyPart = new AvatarMeshPart { Name = "素体_00" };
        for (int k = 0; k < 4; k++) baseBodyPart.Vertices.Add(new AvatarVertex { Weights = new BoneWeight4 { Bone0 = 0, Weight0 = 1f } });
        for (int k = 0; k < 2; k++) baseBodyPart.Vertices.Add(new AvatarVertex { Weights = new BoneWeight4 { Bone0 = 1, Weight0 = 1f } });
        for (int k = 0; k < 2; k++) baseBodyPart.Vertices.Add(new AvatarVertex { Weights = new BoneWeight4 { Bone0 = 2, Weight0 = 1f } });
        for (int k = 0; k < 2; k++) baseBodyPart.Vertices.Add(new AvatarVertex { Weights = new BoneWeight4 { Bone0 = 3, Weight0 = 1f } });

        var garmentPart = new AvatarMeshPart { Name = "外套_01" };
        for (int k = 0; k < 6; k++) garmentPart.Vertices.Add(new AvatarVertex { Weights = new BoneWeight4 { Bone0 = 0, Weight0 = 0.7f, Bone1 = 1, Weight1 = 0.3f } });
        for (int k = 0; k < 4; k++) garmentPart.Vertices.Add(new AvatarVertex { Weights = new BoneWeight4 { Bone0 = 1, Weight0 = 1f } });
        for (int k = 0; k < 6; k++) garmentPart.BlendShapes.Add(new AvatarBlendShapeChannel { Name = $"Shape_{k}" });

        Assert.True(AvatarRetargetPipeline.ShouldSkipLateralSleeveCoherence(baseBodyPart, geoScene));
        Assert.False(AvatarRetargetPipeline.ShouldSkipLateralSleeveCoherence(garmentPart, geoScene));
    }
}
