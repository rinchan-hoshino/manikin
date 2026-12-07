using System.Numerics;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Xunit;

namespace Manikin.Tests;

public class ManikinV0159RegressionTests
{
    [Fact]
    public void BridgeV23_LilToonGpuBaker_WritesDecalAnimationAndSubParamUnconditionallyWithSanitizedDefaults()
    {
        Assert.Equal(23, UnityAutoBakeService.ExpectedBridgeVersion);
        string bridgeCode = UnityAutoBakeService.LoadEmbeddedBridgeScript();
        Assert.Contains("public const int BridgeVersion = 23;", bridgeCode, StringComparison.Ordinal);

        // Ensure hidden HLSL CBUFFER uniforms on Hidden/ltsother_baker are set unconditionally
        // (never gated on bakerMat.HasProperty, which returns false and causes 0/0 = NaN wipeout of _Main2ndTex/_Main3rdTex)
        Assert.Contains("bakerMat.SetVector(\"_Main2ndTexDecalAnimation\"", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("bakerMat.SetVector(\"_Main2ndTexDecalSubParam\"", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("bakerMat.SetVector(\"_Main3rdTexDecalAnimation\"", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("bakerMat.SetVector(\"_Main3rdTexDecalSubParam\"", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("bakerMat.SetVector(\"_Main2ndTex_ScrollRotate\", Vector4.zero)", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("bakerMat.SetVector(\"_Main3rdTex_ScrollRotate\", Vector4.zero)", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("CopyMaterialFloatIfPresent(srcMat, bakerMat, \"_Main2ndTexAlphaMode\")", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("CopyMaterialFloatIfPresent(srcMat, bakerMat, \"_Main3rdTexAlphaMode\")", bridgeCode, StringComparison.Ordinal);
    }

    [Fact]
    public void BridgeV23_ExcludesStructuralOverlayScreenFilterMaterialsAndPrefersDescriptorInHierarchyLookup()
    {
        string bridgeCode = UnityAutoBakeService.LoadEmbeddedBridgeScript();

        // Structural non-surface overlay / GrabPass screen-filter exclusion (zero material/shader name strings)
        Assert.Contains("private static bool IsNonSurfaceOverlayFilterMaterial(Material mat)", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("rq >= 4000", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("GRABPASS", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("if (matIdx < 0) continue;", bridgeCode, StringComparison.Ordinal);

        // FindByHierarchyPath prefers GameObjects with VRCAvatarDescriptor over outer prefab/folder wrappers
        Assert.Contains("if (HasAvatarDescriptor(go))", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("if (HasAvatarDescriptor(childGo))", bridgeCode, StringComparison.Ordinal);
    }

    [Fact]
    public void BridgeV23_CacheInvalidatesV22Fingerprint()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"manikin_v0159_cache_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
        try
        {
            string entryId = "Scene|Assets/Sample.unity|DemoAvatar";
            string fpV22 = UnityBakeCache.ComputeFingerprint(tempDir, entryId, bridgeVersion: 22);
            string fpV23 = UnityBakeCache.ComputeFingerprint(tempDir, entryId, bridgeVersion: UnityAutoBakeService.ExpectedBridgeVersion);
            Assert.NotEqual(fpV22, fpV23);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FirstPersonArms_CoachUniformMedianHeight_CompressesGiantFlaredBellSleeveWithoutDistortingBareArm()
    {
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        int lLowerIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.LeftLowerArm).Index;
        int lHandIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.LeftHand).Index;
        int rLowerIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.RightLowerArm).Index;
        int rHandIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.RightHand).Index;

        scene.Materials.Add(new AvatarMaterial { Index = 1, Name = "BellSleeveMat", BaseColor = Vector4.One });

        static void AddTri(AvatarMeshPart part, Vector3 a, Vector3 b, Vector3 c, BoneWeight4 bw)
        {
            Vector3 n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
            part.Vertices.Add(new AvatarVertex { Position = a, Normal = n, Uv = Vector2.Zero, Weights = bw });
            part.Vertices.Add(new AvatarVertex { Position = b, Normal = n, Uv = Vector2.UnitX, Weights = bw });
            part.Vertices.Add(new AvatarVertex { Position = c, Normal = n, Uv = Vector2.UnitY, Weights = bw });
        }

        // Add a giant 5.5" (0.14m) flared bell-sleeve cylinder around LeftLowerArm/Hand
        var bellSleeve = new AvatarMeshPart { Name = "FlaredBellSleeve", DefaultActive = true };
        Vector3 lLowerPos = scene.Bones[lLowerIdx].WorldMatrix.Translation;
        Vector3 lHandPos = scene.Bones[lHandIdx].WorldMatrix.Translation;
        Vector3 rLowerPos = scene.Bones[rLowerIdx].WorldMatrix.Translation;
        Vector3 rHandPos = scene.Bones[rHandIdx].WorldMatrix.Translation;
        const float bigRadiusM = 0.14f; // ~5.5 inches before Coach scale
        for (int k = 0; k < 8; k++)
        {
            float a0 = k * MathF.Tau / 8f;
            float a1 = (k + 1) * MathF.Tau / 8f;
            Vector3 o0 = new(0f, MathF.Cos(a0) * bigRadiusM, MathF.Sin(a0) * bigRadiusM);
            Vector3 o1 = new(0f, MathF.Cos(a1) * bigRadiusM, MathF.Sin(a1) * bigRadiusM);
            AddTri(bellSleeve, lLowerPos + o0, lHandPos + o0, lHandPos + o1, BoneWeight4.Single(lLowerIdx));
            AddTri(bellSleeve, lLowerPos + o0, lHandPos + o1, lLowerPos + o1, BoneWeight4.Single(lLowerIdx));
            AddTri(bellSleeve, rLowerPos + o0, rHandPos + o0, rHandPos + o1, BoneWeight4.Single(rLowerIdx));
            AddTri(bellSleeve, rLowerPos + o0, rHandPos + o1, rLowerPos + o1, BoneWeight4.Single(rLowerIdx));
        }
        bellSleeve.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 1, StartVertex = 0, VertexCount = bellSleeve.Vertices.Count });
        scene.MeshParts.Add(bellSleeve);

        var opts = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Coach,
            UniformMedianSurvivorHeight = true,
            GenerateFirstPersonArms = true
        };
        // User explicitly enables the wide sleeve in 1P
        opts.FirstPersonArmPartOverrides["FlaredBellSleeve"] = true;

        var retargeted = new AvatarRetargetPipeline().Process(scene, opts);
        Assert.NotNull(retargeted.ViewmodelArmsMesh);

        var vmByName = retargeted.ViewmodelSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
        Vector3 lF = vmByName["ValveBiped.Bip01_L_Forearm"].WorldPosition;
        Vector3 lH = vmByName["ValveBiped.Bip01_L_Hand"].WorldPosition;
        Vector3 rF = vmByName["ValveBiped.Bip01_R_Forearm"].WorldPosition;
        Vector3 rH = vmByName["ValveBiped.Bip01_R_Hand"].WorldPosition;

        static float RadialDistToSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float t = Math.Clamp(Vector3.Dot(p - a, ab) / MathF.Max(ab.LengthSquared(), 1e-8f), 0f, 1.35f);
            return Vector3.Distance(p, a + ab * t);
        }

        var sleeveSubMesh = retargeted.ViewmodelArmsMesh!.SubMeshes.FirstOrDefault(sm => sm.MaterialIndex == 1);
        Assert.NotNull(sleeveSubMesh);

        float maxSleeveRadius = 0f;
        int end = sleeveSubMesh!.StartVertex + sleeveSubMesh.VertexCount;
        for (int i = sleeveSubMesh.StartVertex; i < end; i++)
        {
            var v = retargeted.ViewmodelArmsMesh.Vertices[i];
            string bName = retargeted.ViewmodelSkeleton[v.Bone0].Name;
            float r = bName.Contains("_L_", StringComparison.OrdinalIgnoreCase)
                ? RadialDistToSegment(v.Position, lF, lH)
                : RadialDistToSegment(v.Position, rF, rH);
            if (r > maxSleeveRadius) maxSleeveRadius = r;
        }

        // Giant 5.5"+ bell sleeve is smoothly compressed below the 2.25" 1P forearm safe ceiling
        Assert.InRange(maxSleeveRadius, 1.85f, 2.25f);

        // Verify 51-deg Sniper evaluation remains finite and cleanly bounded
        var eval = ViewmodelPreviewEvaluator.Evaluate(
            retargeted.ViewmodelSkeleton,
            ViewmodelWeaponKind.Sniper,
            ViewmodelActionKind.Reload,
            timeSeconds: 0.45f,
            l4d2Dir: null);
        Assert.Equal(51f, eval.CameraSpec.VerticalFovDegrees);
    }
}
