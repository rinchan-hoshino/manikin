using System.Numerics;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

public sealed class UniformMedianSurvivorHeightTests
{
    [Fact]
    public void GetMedianReferenceHeadHeightZ_MatchesEightSurvivorArithmeticMedian()
    {
        float medianZ = SurvivorTemplateCatalog.GetMedianReferenceHeadHeightZ();
        Assert.InRange(medianZ, 64.59f, 64.61f);
    }

    [Fact]
    public void UniformMedianSurvivorHeight_Enabled_AlignsAllEightSurvivorsToIdenticalMedianHeadHeight()
    {
        var pipeline = new AvatarRetargetPipeline();
        float expectedMedianZ = SurvivorTemplateCatalog.GetMedianReferenceHeadHeightZ();
        var headHeights = new List<float>();
        var scaleValues = new List<float>();
        var meshMaxZs = new List<float>();

        foreach (SurvivorKind survivor in Enum.GetValues<SurvivorKind>())
        {
            var scene = BuildStandardHumanoidScene();
            var options = new ConvertOptions
            {
                TargetSurvivor = survivor,
                MatchReferenceHeight = true,
                UniformMedianSurvivorHeight = true,
                EnableProportionTrick = true,
                EnableJiggleBones = false,
                GenerateFirstPersonArms = false
            };

            var retargeted = pipeline.Process(scene, options);
            var head = retargeted.ProportionSkeleton.Single(b =>
                string.Equals(b.Name, "ValveBiped.Bip01_Head1", StringComparison.OrdinalIgnoreCase));
            headHeights.Add(head.WorldPosition.Z);
            scaleValues.Add(retargeted.AutoHeightScaleApplied);
            meshMaxZs.Add(retargeted.MeshParts.SelectMany(p => p.Vertices).Max(v => v.Position.Z));

            Assert.InRange(head.WorldPosition.Z, expectedMedianZ - 0.15f, expectedMedianZ + 0.15f);

            var ctx = pipeline.BuildCompiledContext(BuildStandardHumanoidScene(), options);
            Assert.Equal(retargeted.AutoHeightScaleApplied, ctx.HeightScale, 4);
        }

        Assert.True(scaleValues.Max() - scaleValues.Min() < 1e-5f,
            $"Expected identical AutoHeightScaleApplied across all 8 survivors, got spread {scaleValues.Max() - scaleValues.Min():F6}.");
        Assert.True(meshMaxZs.Max() - meshMaxZs.Min() < 0.10f,
            $"Expected uniform rendered avatar height across all 8 survivors, got mesh max-Z spread {meshMaxZs.Max() - meshMaxZs.Min():F4} in.");
        float headSpread = headHeights.Max() - headHeights.Min();
        Assert.True(headSpread < 0.10f, $"Expected uniform Bip01_Head1 Z across all 8 survivors, but spread was {headSpread:F4} in.");
    }

    [Fact]
    public void UniformMedianSurvivorHeight_Disabled_PreservesPerSurvivorReferenceHeightDifference()
    {
        var pipeline = new AvatarRetargetPipeline();

        var coachResult = pipeline.Process(BuildStandardHumanoidScene(), new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Coach,
            MatchReferenceHeight = true,
            UniformMedianSurvivorHeight = false,
            EnableProportionTrick = true,
            EnableJiggleBones = false,
            GenerateFirstPersonArms = false
        });

        var rochelleResult = pipeline.Process(BuildStandardHumanoidScene(), new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Rochelle,
            MatchReferenceHeight = true,
            UniformMedianSurvivorHeight = false,
            EnableProportionTrick = true,
            EnableJiggleBones = false,
            GenerateFirstPersonArms = false
        });

        float coachHeadZ = coachResult.ProportionSkeleton
            .Single(b => string.Equals(b.Name, "ValveBiped.Bip01_Head1", StringComparison.OrdinalIgnoreCase))
            .WorldPosition.Z;
        float rochelleHeadZ = rochelleResult.ProportionSkeleton
            .Single(b => string.Equals(b.Name, "ValveBiped.Bip01_Head1", StringComparison.OrdinalIgnoreCase))
            .WorldPosition.Z;

        Assert.InRange(coachHeadZ, 67.6f, 68.1f);
        Assert.InRange(rochelleHeadZ, 57.1f, 57.6f);
        Assert.True(coachHeadZ - rochelleHeadZ > 10.0f,
            $"Expected Coach ({coachHeadZ:F2}) to exceed Rochelle ({rochelleHeadZ:F2}) by > 10.0 in.");
    }

    [Fact]
    public void UniformMedianSurvivorHeight_RoundTripsThroughClonePresetAndLivePreviewSignature()
    {
        var baseOpts = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Coach,
            MatchReferenceHeight = true,
            UniformMedianSurvivorHeight = false
        };
        var uniformOpts = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Coach,
            MatchReferenceHeight = true,
            UniformMedianSurvivorHeight = true
        };

        Assert.NotEqual(baseOpts.BuildLivePreviewCacheSignature(), uniformOpts.BuildLivePreviewCacheSignature());

        var cloned = uniformOpts.Clone(SurvivorKind.Rochelle);
        Assert.True(cloned.UniformMedianSurvivorHeight);
        Assert.Equal(SurvivorKind.Rochelle, cloned.TargetSurvivor);

        var presetFalse = SavedConvertPreset.FromConvertOptions(baseOpts);
        var presetTrue = SavedConvertPreset.FromConvertOptions(uniformOpts);
        Assert.False(presetFalse.UniformMedianSurvivorHeight);
        Assert.True(presetTrue.UniformMedianSurvivorHeight);
        Assert.False(presetFalse.ContentEquals(presetTrue));

        var presetTrueClone = presetTrue.Clone();
        Assert.True(presetTrueClone.UniformMedianSurvivorHeight);
        Assert.True(presetTrue.ContentEquals(presetTrueClone));

        var applied = new ConvertOptions { UniformMedianSurvivorHeight = false };
        presetTrue.ApplyToConvertOptions(applied);
        Assert.True(applied.UniformMedianSurvivorHeight);
    }

    private static AvatarScene BuildStandardHumanoidScene()
    {
        var scene = new AvatarScene
        {
            Name = "MedianHeightTestAvatar",
            SourceFormat = "Baked"
        };
        scene.Materials.Add(new AvatarMaterial { Index = 0, Name = "BodyMat", BaseColor = Vector4.One });

        int hips = AddBone(scene, "Hips", -1, new Vector3(0f, 0.85f, 0f), HumanoidBone.Hips);
        int spine = AddBone(scene, "Spine", hips, new Vector3(0f, 0.98f, 0f), HumanoidBone.Spine);
        int chest = AddBone(scene, "Chest", spine, new Vector3(0f, 1.14f, 0f), HumanoidBone.Chest);
        int neck = AddBone(scene, "Neck", chest, new Vector3(0f, 1.32f, 0f), HumanoidBone.Neck);
        int head = AddBone(scene, "Head", neck, new Vector3(0f, 1.42f, 0f), HumanoidBone.Head);

        int lSh = AddBone(scene, "LeftShoulder", chest, new Vector3(0.06f, 1.28f, 0f), HumanoidBone.LeftShoulder);
        int lUa = AddBone(scene, "LeftUpperArm", lSh, new Vector3(0.15f, 1.27f, 0f), HumanoidBone.LeftUpperArm);
        int lLa = AddBone(scene, "LeftLowerArm", lUa, new Vector3(0.36f, 1.27f, 0f), HumanoidBone.LeftLowerArm);
        AddBone(scene, "LeftHand", lLa, new Vector3(0.56f, 1.27f, 0f), HumanoidBone.LeftHand);

        int rSh = AddBone(scene, "RightShoulder", chest, new Vector3(-0.06f, 1.28f, 0f), HumanoidBone.RightShoulder);
        int rUa = AddBone(scene, "RightUpperArm", rSh, new Vector3(-0.15f, 1.27f, 0f), HumanoidBone.RightUpperArm);
        int rLa = AddBone(scene, "RightLowerArm", rUa, new Vector3(-0.36f, 1.27f, 0f), HumanoidBone.RightLowerArm);
        AddBone(scene, "RightHand", rLa, new Vector3(-0.56f, 1.27f, 0f), HumanoidBone.RightHand);

        int lLeg = AddBone(scene, "LeftUpperLeg", hips, new Vector3(0.08f, 0.82f, 0f), HumanoidBone.LeftUpperLeg);
        int lKnee = AddBone(scene, "LeftLowerLeg", lLeg, new Vector3(0.08f, 0.44f, 0f), HumanoidBone.LeftLowerLeg);
        int lFoot = AddBone(scene, "LeftFoot", lKnee, new Vector3(0.08f, 0.06f, 0f), HumanoidBone.LeftFoot);
        AddBone(scene, "LeftToes", lFoot, new Vector3(0.08f, 0.01f, 0.08f), HumanoidBone.LeftToes);

        int rLeg = AddBone(scene, "RightUpperLeg", hips, new Vector3(-0.08f, 0.82f, 0f), HumanoidBone.RightUpperLeg);
        int rKnee = AddBone(scene, "RightLowerLeg", rLeg, new Vector3(-0.08f, 0.44f, 0f), HumanoidBone.RightLowerLeg);
        int rFoot = AddBone(scene, "RightFoot", rKnee, new Vector3(-0.08f, 0.06f, 0f), HumanoidBone.RightFoot);
        AddBone(scene, "RightToes", rFoot, new Vector3(-0.08f, 0.01f, 0.08f), HumanoidBone.RightToes);

        var body = new AvatarMeshPart { Name = "Body", DefaultActive = true };
        body.Vertices.AddRange(
        [
            // Foot sole vertices at y = 0.0m
            new AvatarVertex { Position = new Vector3(0.08f, 0.00f, 0.02f), Normal = Vector3.UnitZ, Weights = BoneWeight4.Single(lFoot) },
            new AvatarVertex { Position = new Vector3(0.10f, 0.00f, 0.02f), Normal = Vector3.UnitZ, Weights = BoneWeight4.Single(lFoot) },
            new AvatarVertex { Position = new Vector3(0.08f, 0.04f, 0.04f), Normal = Vector3.UnitZ, Weights = BoneWeight4.Single(lFoot) },
            // Head vertices near y = 1.48m
            new AvatarVertex { Position = new Vector3(-0.05f, 1.42f, 0.05f), Normal = Vector3.UnitZ, Weights = BoneWeight4.Single(head) },
            new AvatarVertex { Position = new Vector3(0.05f, 1.42f, 0.05f), Normal = Vector3.UnitZ, Weights = BoneWeight4.Single(head) },
            new AvatarVertex { Position = new Vector3(0.00f, 1.50f, 0.05f), Normal = Vector3.UnitZ, Weights = BoneWeight4.Single(head) }
        ]);
        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = 6 });
        scene.MeshParts.Add(body);
        return scene;
    }

    private static int AddBone(AvatarScene scene, string name, int parentIndex, Vector3 worldPos, HumanoidBone role)
    {
        int idx = scene.Bones.Count;
        scene.Bones.Add(new AvatarBone
        {
            Index = idx,
            Name = name,
            ParentIndex = parentIndex,
            HumanoidRole = role,
            WorldMatrix = Matrix4x4.CreateTranslation(worldPos)
        });
        return idx;
    }
}
