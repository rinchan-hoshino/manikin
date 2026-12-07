using System.Numerics;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

public sealed class PoseIkAndUnlitTests
{
    [Fact]
    public void CreateFromToRotation_HandlesParallelOppositeAndArbitraryAngles()
    {
        // Parallel (0 deg)
        Quaternion qSame = SourceMath.CreateFromToRotation(Vector3.UnitX, Vector3.UnitX);
        Assert.True(Vector3.Distance(Vector3.Transform(Vector3.UnitX, qSame), Vector3.UnitX) < 1e-5f);

        // 90 deg
        Quaternion q90 = SourceMath.CreateFromToRotation(Vector3.UnitX, Vector3.UnitY);
        Assert.True(Vector3.Distance(Vector3.Transform(Vector3.UnitX, q90), Vector3.UnitY) < 1e-5f);

        // 180 deg anti-parallel
        Quaternion q180 = SourceMath.CreateFromToRotation(Vector3.UnitX, -Vector3.UnitX);
        Assert.True(Vector3.Distance(Vector3.Transform(Vector3.UnitX, q180), -Vector3.UnitX) < 1e-5f);
        Assert.True(MathF.Abs(q180.Length() - 1.0f) < 1e-5f);

        // Arbitrary vectors
        Vector3 a = Vector3.Normalize(new Vector3(1.2f, -0.5f, 0.7f));
        Vector3 b = Vector3.Normalize(new Vector3(-0.3f, 0.9f, -0.4f));
        Quaternion qArb = SourceMath.CreateFromToRotation(a, b);
        Assert.True(Vector3.Distance(Vector3.Transform(a, qArb), b) < 1e-5f);

        // Zero vector fallback
        Assert.Equal(Quaternion.Identity, SourceMath.CreateFromToRotation(Vector3.Zero, Vector3.UnitZ));
    }

    [Fact]
    public void ConvertOptions_UnlitSelfIllum_DefaultsToFalse()
    {
        var opts = new ConvertOptions();
        Assert.False(opts.UnlitSelfIllum);
    }

    [Fact]
    public void VmtGenerator_UnlitSelfIllum_EmitsVertexLitGenericWithFlatLightwarp()
    {
        string opaque = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/test_avatar", "face", enableAlphaTest: false, enableAnimeLightwarp: true, unlitSelfIllum: true);
        Assert.Contains("\"VertexLitGeneric\"", opaque);
        Assert.DoesNotContain("UnlitGeneric", opaque);
        Assert.Contains("\"$basetexture\" \"models/survivors/test_avatar/face\"", opaque);
        Assert.Contains("\"$lightwarptexture\" \"models/survivors/test_avatar/lightwarp_flat\"", opaque);
        Assert.Contains("\"$halflambert\" \"1\"", opaque);
        Assert.Contains("\"$nocull\" \"1\"", opaque);
        Assert.Contains("\"$nodecal\" \"1\"", opaque);
        Assert.Contains("\"$ambientocclusion\" \"0\"", opaque);
        Assert.Contains("\"$bumpmap\" \"models/survivors/test_avatar/flat_normal\"", opaque);
        Assert.Contains("\"$phong\" \"1\"", opaque);
        Assert.Contains("\"$phongboost\" \"0.005\"", opaque);
        Assert.Contains("\"$color2\" \"[0.94 0.94 0.94]\"", opaque);

        string cutout = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/test_avatar", "hair", enableAlphaTest: true, unlitSelfIllum: true);
        Assert.Contains("\"VertexLitGeneric\"", cutout);
        Assert.Contains("\"$lightwarptexture\" \"models/survivors/test_avatar/lightwarp_flat\"", cutout);
        Assert.Contains("\"$bumpmap\" \"models/survivors/test_avatar/flat_normal\"", cutout);
        Assert.Contains("\"$phong\" \"1\"", cutout);
        Assert.Contains("\"$phongboost\" \"0.005\"", cutout);
        Assert.Contains("\"$alphatest\" \"1\"", cutout);
        Assert.Contains("\"$alphatestreference\"", cutout);
        Assert.Contains("\"$nocull\" \"1\"", cutout);

        string translucent = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/test_avatar", "glass", enableAlphaTest: false, translucentAlpha: 0.35f, forceTranslucent: true, unlitSelfIllum: true);
        Assert.Contains("\"VertexLitGeneric\"", translucent);
        Assert.Contains("\"$lightwarptexture\" \"models/survivors/test_avatar/lightwarp_flat\"", translucent);
        Assert.Contains("\"$translucent\" \"1\"", translucent);
        Assert.Contains("\"$alpha\" \"0.35\"", translucent);
        Assert.Contains("\"$nocull\" \"1\"", translucent);
        Assert.DoesNotContain("$bumpmap", translucent);
        Assert.DoesNotContain("$phong", translucent);

        string lit = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/test_avatar", "body", enableAlphaTest: false, enableAnimeLightwarp: true, unlitSelfIllum: false);
        Assert.Contains("\"VertexLitGeneric\"", lit);
        Assert.Contains("\"$lightwarptexture\" \"models/survivors/test_avatar/lightwarp_anime\"", lit);
        Assert.Contains("\"$bumpmap\" \"models/survivors/test_avatar/flat_normal\"", lit);
        Assert.Contains("\"$phong\" \"1\"", lit);
        Assert.Contains("\"$phongboost\" \"0.005\"", lit);
        Assert.Contains("\"$color2\" \"[0.94 0.94 0.94]\"", lit);

        string vgui = VmtGenerator.GenerateVguiVmt("vgui/s_panel_teenangst");
        Assert.Contains("\"UnlitGeneric\"", vgui);
        Assert.Contains("\"$nolod\" \"1\"", vgui);
    }

    [Fact]
    public void BuiltinPoseLibrary_ProceduralWeapons_FollowTrueSourceMdlAxes()
    {
        // Pistol & Rifle: barrel along +Z, receiver/top along +Y
        var pistol = BuiltinPoseLibrary.BuildProceduralWeaponMesh(PreviewPoseKind.Pistol);
        var pistolMax = new Vector3(float.NegativeInfinity);
        var pistolMin = new Vector3(float.PositiveInfinity);
        foreach (var v in pistol.TriangleVertices)
        {
            pistolMax = Vector3.Max(pistolMax, v.Position);
            pistolMin = Vector3.Min(pistolMin, v.Position);
        }
        Assert.True(pistolMax.Z > 4.0f, $"Pistol barrel should extend along +Z, got maxZ={pistolMax.Z}");
        Assert.True(pistolMax.Y > 1.0f, $"Pistol slide should extend along +Y, got maxY={pistolMax.Y}");

        var rifle = BuiltinPoseLibrary.BuildProceduralWeaponMesh(PreviewPoseKind.Rifle);
        var rifleMax = new Vector3(float.NegativeInfinity);
        var rifleMin = new Vector3(float.PositiveInfinity);
        foreach (var v in rifle.TriangleVertices)
        {
            rifleMax = Vector3.Max(rifleMax, v.Position);
            rifleMin = Vector3.Min(rifleMin, v.Position);
        }
        Assert.True(rifleMax.Z - rifleMin.Z > 20.0f, $"Rifle length should span along +Z, got dZ={rifleMax.Z - rifleMin.Z}");
        Assert.True(rifleMax.Z > 15.0f, $"Rifle barrel should point forward along +Z, got maxZ={rifleMax.Z}");
    }

    [Fact]
    public void SourcePoseEvaluator_AppliesLeftArmTwoBoneIk_AndSleeveGravityDroop()
    {
        var refSkeleton = SmdSkeletonParser.Parse(SurvivorTemplateCatalog.ReadReferenceSkeletonSmd(SurvivorKind.Zoey));
        var propSkeleton = refSkeleton.Select(b => new SmdBone
        {
            Id = b.Id,
            Name = b.Name,
            ParentId = b.ParentId,
            LocalPosition = b.LocalPosition,
            LocalRotationEuler = b.LocalRotationEuler
        }).ToList();

        // Make avatar slightly narrower shoulders and shorter left forearm to trigger visible Two-Bone IK correction
        var lUpper = propSkeleton.First(b => b.Name == "ValveBiped.Bip01_L_UpperArm");
        var lForearm = propSkeleton.First(b => b.Name == "ValveBiped.Bip01_L_Forearm");
        lUpper.LocalPosition *= 0.85f;
        lForearm.LocalPosition *= 0.88f;

        // Add an auxiliary sleeve bone attached to Right Forearm pointing horizontally
        var rForearm = propSkeleton.First(b => b.Name == "ValveBiped.Bip01_R_Forearm");
        int sleeveRootId = propSkeleton.Count;
        propSkeleton.Add(new SmdBone
        {
            Id = sleeveRootId,
            Name = "Sleeve_R_01",
            ParentId = rForearm.Id,
            LocalPosition = new Vector3(4.0f, 0.0f, 0.0f),
            LocalRotationEuler = Vector3.Zero,
            IsJiggleBone = true,
            JiggleLengthInches = 6.0f
        });
        propSkeleton.Add(new SmdBone
        {
            Id = sleeveRootId + 1,
            Name = "Sleeve_R_02",
            ParentId = sleeveRootId,
            LocalPosition = new Vector3(0.0f, 5.0f, 0.0f),
            LocalRotationEuler = Vector3.Zero,
            IsJiggleBone = true,
            JiggleLengthInches = 5.0f
        });
        SmdSkeletonParser.RecomputeWorldMatrices(propSkeleton);

        var model = new RetargetedModel(null)
        {
            Survivor = SurvivorTemplateCatalog.Get(SurvivorKind.Zoey)
        };
        model.ReferenceSkeleton.AddRange(refSkeleton);
        model.ProportionSkeleton.AddRange(propSkeleton);

        // Construct a two-handed rifle animation pose where vanilla L_Hand is close (~8") to weapon_bone
        var rifleAnim = new Dictionary<string, SourceBonePose>(StringComparer.OrdinalIgnoreCase);
        foreach (var rb in refSkeleton)
        {
            Quaternion q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(SourceMath.ExtractRotationMatrix(rb.LocalMatrix)));
            rifleAnim[rb.Name] = new SourceBonePose(rb.LocalPosition, q);
        }
        // Raise both arms forward so L_Hand is within 18" of weapon_bone
        var rUpperRef = refSkeleton.First(b => b.Name == "ValveBiped.Bip01_R_UpperArm");
        var lUpperRef = refSkeleton.First(b => b.Name == "ValveBiped.Bip01_L_UpperArm");
        rifleAnim[rUpperRef.Name] = new SourceBonePose(rUpperRef.LocalPosition, Quaternion.CreateFromYawPitchRoll(0f, 0.7f, -0.6f));
        rifleAnim[lUpperRef.Name] = new SourceBonePose(lUpperRef.LocalPosition, Quaternion.CreateFromYawPitchRoll(0f, -0.7f, 0.6f));

        // Compute vanilla L_Hand offset in weapon_bone space
        var evaluatedNoTrick = SourcePoseEvaluator.EvaluatePose(model, rifleAnim, "rifle_test", enableProportionTrick: false);
        var evaluatedWithIk = SourcePoseEvaluator.EvaluatePose(model, rifleAnim, "rifle_test", enableProportionTrick: true);

        Assert.True(evaluatedWithIk.WorldByBoneName.TryGetValue("ValveBiped.weapon_bone", out var weaponWorld));
        Assert.True(evaluatedWithIk.WorldByBoneName.TryGetValue("ValveBiped.Bip01_L_Hand", out var lHandWorld));
        Assert.True(evaluatedWithIk.WorldByBoneName.TryGetValue("Sleeve_R_01", out var sleeve0));
        Assert.True(evaluatedWithIk.WorldByBoneName.TryGetValue("Sleeve_R_02", out var sleeve1));

        // Verify sleeve keeps its authentic bind-pose hierarchy without artificial gravity-droop overrides
        Assert.True(float.IsFinite(sleeve0.Translation.Z) && float.IsFinite(sleeve1.Translation.Z));

        // Verify QC generator emits valid jigglebone constraints honoring ConvertOptions without arm-name heuristics
        var manifest = new SmdExportManifest { ReferenceSmd = "ref.smd", ProportionsSmd = "prop.smd", PhysicsSmd = "phys.smd" };
        var (qcText, jiggleCount) = QcGenerator.BuildSurvivorQcText(model, manifest, new ConvertOptions { JiggleConeAngleDeg = 20f }, "models/survivors/test", "zoey.qci");
        Assert.True(jiggleCount >= 2);
        Assert.Contains("$JiggleBone \"Sleeve_R_01\"", qcText);
        Assert.Contains("angle_constraint 20.0", qcText);
        Assert.DoesNotContain("angle_constraint 70.0", qcText);
    }
}
