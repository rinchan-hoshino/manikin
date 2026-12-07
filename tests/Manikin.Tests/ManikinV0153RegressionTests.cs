using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Manikin.Core.Exporters;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

public sealed class ManikinV0153RegressionTests
{
    private const int BinaryMeshMagic = ManikinBakedImporter.BinaryMagic;

    [Fact]
    public void V0153_1_ProjectPhysBoneLimits_WithEuler0_90_0_UsesTrueBoneAxis_IsSymmetric_AndContainsZero()
    {
        var emptyColliders = new Dictionary<int, (Vector3 PointA, Vector3 PointB, float Radius)>();

        // Test arbitrary bone world orientation + arbitrary bone-to-child goalForward (hanging slightly down-back)
        Matrix4x4 srcBoneRotRh = Matrix4x4.CreateFromYawPitchRoll(0.45f, -0.35f, 0.2f);
        Vector3 goalForward = Vector3.Normalize(new Vector3(0.25f, 0.40f, -0.88f));
        Matrix4x4 jiggleWorldRotSrc = SourceMath.BuildRotationWithLocalZ(goalForward, Vector3.UnitY);

        foreach (string limitType in new[] { "Hinge", "Polar", "Angle" })
        {
            var spec = new PhysBoneChainSpec
            {
                RootBoneIndex = 0,
                LimitType = limitType,
                MaxAngleX = 24f,
                MaxAngleZ = limitType == "Polar" ? 14f : 24f,
                LimitRotation = new Vector3(0f, 90f, 0f)
            };

            var proj = AvatarRetargetPipeline.ProjectPhysBoneLimitsToSourceFrame(
                spec,
                srcBoneRotRh,
                jiggleWorldRotSrc,
                flip180: false,
                segFactor: 1.0f,
                fallbackConeDeg: 25f,
                maxAngleCapDeg: 30f,
                boneOriginSrc: Vector3.Zero,
                jiggleLenInches: 5.0f,
                heightScale: 1.0f,
                emptyColliders);

            Assert.True(proj.HasExplicitOrColliderConstraint);
            Assert.True(proj.MinPitchDeg <= 0f && proj.MaxPitchDeg >= 0f,
                $"{limitType}: pitch [{proj.MinPitchDeg}, {proj.MaxPitchDeg}] must contain 0");
            Assert.True(proj.MinYawDeg <= 0f && proj.MaxYawDeg >= 0f,
                $"{limitType}: yaw [{proj.MinYawDeg}, {proj.MaxYawDeg}] must contain 0");

            // Pure twist Euler(0,90,0) around the true bone axis must stay symmetric around 0° (no 22°~30° one-sided bias)
            Assert.InRange(MathF.Abs(proj.MinPitchDeg + proj.MaxPitchDeg), 0f, 0.25f);
            Assert.InRange(MathF.Abs(proj.MinYawDeg + proj.MaxYawDeg), 0f, 0.25f);
        }

        // Eccentric tilted LimitRotation (e.g. Euler(28, 0, 0) with MaxAngleX=10) must STILL satisfy min <= 0 <= max
        var tiltedSpec = new PhysBoneChainSpec
        {
            RootBoneIndex = 0,
            LimitType = "Hinge",
            MaxAngleX = 10f,
            LimitRotation = new Vector3(28f, 0f, 0f)
        };
        var tiltedProj = AvatarRetargetPipeline.ProjectPhysBoneLimitsToSourceFrame(
            tiltedSpec,
            srcBoneRotRh,
            jiggleWorldRotSrc,
            flip180: false,
            segFactor: 1.0f,
            fallbackConeDeg: 25f,
            maxAngleCapDeg: 30f,
            boneOriginSrc: Vector3.Zero,
            jiggleLenInches: 5.0f,
            heightScale: 1.0f,
            emptyColliders);

        Assert.True(tiltedProj.MinPitchDeg <= 0f && tiltedProj.MaxPitchDeg >= 0f);
        Assert.True(tiltedProj.MinYawDeg <= 0f && tiltedProj.MaxYawDeg >= 0f);

        // Zero explicit limit must lock to micro symmetric interval containing 0° (never falling back to fallbackConeDeg)
        var zeroSpec = new PhysBoneChainSpec
        {
            RootBoneIndex = 0,
            LimitType = "Polar",
            MaxAngleX = 0f,
            MaxAngleZ = 0f,
            LimitRotation = new Vector3(0f, 90f, 0f)
        };
        var zeroProj = AvatarRetargetPipeline.ProjectPhysBoneLimitsToSourceFrame(
            zeroSpec,
            srcBoneRotRh,
            jiggleWorldRotSrc,
            flip180: false,
            segFactor: 1.0f,
            fallbackConeDeg: 25f,
            maxAngleCapDeg: 30f,
            boneOriginSrc: Vector3.Zero,
            jiggleLenInches: 5.0f,
            heightScale: 1.0f,
            emptyColliders);

        Assert.Equal(-1.5f, zeroProj.MinPitchDeg, 3);
        Assert.Equal(1.5f, zeroProj.MaxPitchDeg, 3);
        Assert.Equal(-1.5f, zeroProj.MinYawDeg, 3);
        Assert.Equal(1.5f, zeroProj.MaxYawDeg, 3);

        // QcGenerator final invariant guard: even if a crafted SmdBone has eccentric limits [12, 24], QC clamps min <= 0 <= max
        var model = new RetargetedModel(null) { Survivor = SurvivorTemplateCatalog.Get(SurvivorKind.Zoey) };
        model.ReferenceSkeleton.Add(new SmdBone { Id = 0, ParentId = -1, Name = "ValveBiped.Bip01_Pelvis" });
        model.ProportionSkeleton.Add(new SmdBone { Id = 0, ParentId = -1, Name = "ValveBiped.Bip01_Pelvis" });
        model.ProportionSkeleton.Add(new SmdBone
        {
            Id = 1,
            ParentId = 0,
            Name = "CraftedEccentricBone",
            LocalPosition = new Vector3(0, 0, 5),
            IsJiggleBone = true,
            HasPhysBoneSpec = true,
            PhysBoneStiffness = 50f,
            PhysBoneDamping = 12f,
            PhysBoneTipMass = 0f,
            PhysBoneAngleLimitDeg = 24f,
            PhysBoneYawLimitDeg = 24f,
            HasAsymmetricPitchConstraint = true,
            PhysBoneMinPitchDeg = 12f,
            PhysBoneMaxPitchDeg = 24f,
            HasAsymmetricYawConstraint = true,
            PhysBoneMinYawDeg = -20f,
            PhysBoneMaxYawDeg = -6f
        });
        var manifest = new SmdExportManifest();
        manifest.AlwaysVisibleChunks.Add("body_0.smd");
        var (qcText, jiggleCount) = QcGenerator.BuildSurvivorQcText(
            model, manifest, new ConvertOptions { EnableJiggleBones = true }, "models/survivors/test", "declare_teenangst.qci");

        Assert.Equal(1, jiggleCount);
        Assert.Contains("pitch_constraint 0.0 24.0", qcText, StringComparison.Ordinal);
        Assert.Contains("yaw_constraint -20.0 0.0", qcText, StringComparison.Ordinal);
        Assert.Contains("tip_mass 0", qcText, StringComparison.Ordinal);
    }

    [Fact]
    public void V0153_2_GravityZeroProducesZeroTipMass_WithZeroBodyPartNameGuessing()
    {
        var scene = BuildMinimalHumanoidScene();
        int chestIdx = scene.Bones.Single(b => b.HumanoidRole == HumanoidBone.Chest).Index;

        string[] boneNames = ["Breast_L", "Ear_L", "Skirt_F", "Hair_Front", "SailorCollar_L", "GenericChain_0"];
        var rootIndices = new List<int>();
        for (int i = 0; i < boneNames.Length; i++)
        {
            float xOff = -0.15f + i * 0.06f;
            int root = AddBone(scene, boneNames[i], chestIdx, new Vector3(xOff, 1.25f, 0.05f), HumanoidBone.None, isSpring: true);
            int tip = AddBone(scene, boneNames[i] + "_tip", root, new Vector3(xOff, 1.15f, 0.05f), HumanoidBone.None, isSpring: true);
            rootIndices.Add(root);

            // Identical VRC PhysBone parameters with Gravity = 0
            scene.PhysBones.Add(new PhysBoneChainSpec
            {
                RootBoneIndex = root,
                Pull = 0.25f,
                Spring = 0.55f,
                Stiffness = 0.20f,
                Gravity = 0.0f,
                Immobile = 0.10f,
                LimitType = "Angle",
                MaxAngleX = 20f
            });

            // Attach mesh weight so bone is kept
            AddTriangleForBone(scene.MeshParts[0], root, scene.Bones[root].WorldMatrix.Translation);
            AddTriangleForBone(scene.MeshParts[0], tip, scene.Bones[tip].WorldMatrix.Translation);
        }

        // Also add one bone with non-zero gravity to confirm tip_mass scales gently in [0.5, 12]
        int gravRoot = AddBone(scene, "GravityHair_0", chestIdx, new Vector3(0f, 1.25f, -0.08f), HumanoidBone.None, isSpring: true);
        int gravTip = AddBone(scene, "GravityHair_1", gravRoot, new Vector3(0f, 1.12f, -0.08f), HumanoidBone.None, isSpring: true);
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = gravRoot,
            Pull = 0.25f,
            Spring = 0.55f,
            Stiffness = 0.20f,
            Gravity = 0.6f,
            Immobile = 0.10f,
            LimitType = "Angle",
            MaxAngleX = 20f
        });
        AddTriangleForBone(scene.MeshParts[0], gravRoot, scene.Bones[gravRoot].WorldMatrix.Translation);
        AddTriangleForBone(scene.MeshParts[0], gravTip, scene.Bones[gravTip].WorldMatrix.Translation);

        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            EnableJiggleBones = true
        });

        var mapped = boneNames
            .Select(n => retargeted.ProportionSkeleton.Single(b => b.Name.Contains(n, StringComparison.OrdinalIgnoreCase) && !b.Name.Contains("_tip", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        float baselineStiff = mapped[0].PhysBoneStiffness;
        float baselineDamp = mapped[0].PhysBoneDamping;
        foreach (var b in mapped)
        {
            Assert.True(b.IsJiggleBone);
            Assert.Equal(0.0f, b.PhysBoneTipMass, 4);
            Assert.Equal(baselineStiff, b.PhysBoneStiffness, 3);
            Assert.Equal(baselineDamp, b.PhysBoneDamping, 3);
        }

        var gravBone = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("GravityHair_0", StringComparison.OrdinalIgnoreCase));
        Assert.InRange(gravBone.PhysBoneTipMass, 0.5f, 12.0f);
    }

    [Fact]
    public void V0153_3_FirstPersonBareArmsPreferIntact1PMesh_AndFallbackTo3PBodyWhenOuterSleeveEnabledIn1P()
    {
        var scene = BuildMinimalHumanoidScene();
        int rUa = scene.Bones.Single(b => b.HumanoidRole == HumanoidBone.RightUpperArm).Index;
        int rLa = scene.Bones.Single(b => b.HumanoidRole == HumanoidBone.RightLowerArm).Index;
        int rHand = scene.Bones.Single(b => b.HumanoidRole == HumanoidBone.RightHand).Index;
        int lUa = scene.Bones.Single(b => b.HumanoidRole == HumanoidBone.LeftUpperArm).Index;
        int lLa = scene.Bones.Single(b => b.HumanoidRole == HumanoidBone.LeftLowerArm).Index;
        int lHand = scene.Bones.Single(b => b.HumanoidRole == HumanoidBone.LeftHand).Index;

        // Material 0: 3P Body with _AlphaMask cutout holes on elbow; Material 1: Intact1P opaque body; Material 2: Hoodie
        scene.Materials.Clear();
        scene.Materials.Add(new AvatarMaterial { Index = 0, Name = "Body_3P_Masked", AlphaMode = MaterialAlphaMode.Cutout, BaseColor = Vector4.One });
        scene.Materials.Add(new AvatarMaterial { Index = 1, Name = "Body_Intact1P_Opaque", AlphaMode = MaterialAlphaMode.Opaque, BaseColor = Vector4.One });
        scene.Materials.Add(new AvatarMaterial { Index = 2, Name = "Hoodie_Mat", AlphaMode = MaterialAlphaMode.Opaque, BaseColor = Vector4.One });

        var bodyPart = scene.MeshParts[0];
        bodyPart.Name = "Body";
        bodyPart.Vertices.Clear();
        bodyPart.SubMeshes.Clear();

        // Populate 3P body with torso/legs/hands (minimal elbow geometry)
        foreach (var bone in scene.Bones)
        {
            if (bone.HumanoidRole is HumanoidBone.Hips or HumanoidBone.Spine or HumanoidBone.Chest or
                HumanoidBone.LeftUpperLeg or HumanoidBone.RightUpperLeg or
                HumanoidBone.LeftLowerLeg or HumanoidBone.RightLowerLeg or
                HumanoidBone.LeftFoot or HumanoidBone.RightFoot or
                HumanoidBone.LeftUpperArm or HumanoidBone.RightUpperArm or
                HumanoidBone.LeftLowerArm or HumanoidBone.RightLowerArm or
                HumanoidBone.LeftHand or HumanoidBone.RightHand)
            {
                AddTriangleForBone(bodyPart, bone.Index, bone.WorldMatrix.Translation, materialIndex: 0);
            }
        }

        // Build Intact1PMesh with extra elbow/upper-arm geometry using Material 1 (opaque unmasked)
        var intact1P = new AvatarMeshPart { Name = "Body_intact1p", DefaultActive = true };
        foreach (int bi in new[] { lUa, lLa, lHand, rUa, rLa, rHand })
        {
            Vector3 p = scene.Bones[bi].WorldMatrix.Translation;
            for (int k = 0; k < 4; k++)
            {
                AddTriangleForBone(intact1P, bi, p + new Vector3(0f, k * 0.005f, 0f), materialIndex: 1);
            }
        }
        bodyPart.Intact1PMesh = intact1P;

        // External hoodie covering upper/lower arms
        var hoodie = new AvatarMeshPart { Name = "Hoodie", DefaultActive = true };
        foreach (int bi in new[] { lUa, lLa, rUa, rLa })
        {
            Vector3 p = scene.Bones[bi].WorldMatrix.Translation;
            for (int k = 0; k < 3; k++)
            {
                AddTriangleForBone(hoodie, bi, p + new Vector3(0f, 0.02f + k * 0.005f, 0f), materialIndex: 2);
            }
        }
        scene.MeshParts.Add(hoodie);

        // Case A: Bare arms in 1P (Body 1P = true, Hoodie 1P = false) -> MUST pick Intact1PMesh (Material 1)
        var optsBare = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            GenerateFirstPersonArms = true
        };
        optsBare.FirstPersonArmPartOverrides["Body"] = true;
        optsBare.FirstPersonArmPartOverrides["Hoodie"] = false;

        var retargetedBare = new AvatarRetargetPipeline().Process(scene, optsBare);
        Assert.NotNull(retargetedBare.ViewmodelArmsMesh);
        Assert.Contains(retargetedBare.ViewmodelArmsMesh!.SubMeshes, sm => sm.MaterialIndex == 1);
        Assert.DoesNotContain(retargetedBare.ViewmodelArmsMesh.SubMeshes, sm => sm.MaterialIndex == 2);

        // Case B: Outer Hoodie enabled in 1P (Body 1P = true, Hoodie 1P = true) -> MUST fall back to 3P Body (Material 0) + Hoodie (Material 2) to prevent sleeve poke-through
        var optsSleeved = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            GenerateFirstPersonArms = true
        };
        optsSleeved.FirstPersonArmPartOverrides["Body"] = true;
        optsSleeved.FirstPersonArmPartOverrides["Hoodie"] = true;

        var retargetedSleeved = new AvatarRetargetPipeline().Process(scene, optsSleeved);
        Assert.NotNull(retargetedSleeved.ViewmodelArmsMesh);
        Assert.Contains(retargetedSleeved.ViewmodelArmsMesh!.SubMeshes, sm => sm.MaterialIndex == 2);
        Assert.DoesNotContain(retargetedSleeved.ViewmodelArmsMesh.SubMeshes, sm => sm.MaterialIndex == 1);
    }

    [Fact]
    public void V0153_4_Intact1PMeshFile_RoundTripInBakedZip_AndCloneAndScaleSync()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_v0153_zip_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string zipPath = Path.Combine(tmpDir, "test_v19.manikin.zip");

        try
        {
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var manifestObj = new
                {
                    format = "manikin-baked",
                    manifestVersion = 2,
                    bridgeVersion = 19,
                    avatarName = "V19IntactTest",
                    coordinateSystem = "UnityLH",
                    bones = new[]
                    {
                        new { index = 0, name = "Hips", parentIndex = -1, humanoidRole = "Hips", isSpringBone = false,
                              worldPosition = new[] { 0f, 0.9f, 0f }, worldRotation = new[] { 0f, 0f, 0f, 1f }, localScale = new[] { 1f, 1f, 1f } }
                    },
                    materials = new[]
                    {
                        new { index = 0, name = "Body_3P", baseColor = new[] { 1f, 1f, 1f, 1f }, alphaMode = "Cutout", alphaCutoff = 0.5f, cullMode = "Back" },
                        new { index = 1, name = "Body_Intact1P", baseColor = new[] { 1f, 1f, 1f, 1f }, alphaMode = "Opaque", alphaCutoff = 0.5f, cullMode = "Back" }
                    },
                    meshes = new[]
                    {
                        new { name = "Body", sourceNodeIndex = 0, defaultActive = true, binaryFile = "meshes/0.bin", intact1PMeshFile = "meshes/0_intact1p.bin" }
                    }
                };

                var manifestEntry = zip.CreateEntry("manifest.json");
                using (var sw = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(false)))
                    sw.Write(JsonSerializer.Serialize(manifestObj));

                WriteMinimalMeshBin(zip.CreateEntry("meshes/0.bin"), materialIndex: 0, triCount: 1, zBase: 0.1f);
                WriteMinimalMeshBin(zip.CreateEntry("meshes/0_intact1p.bin"), materialIndex: 1, triCount: 2, zBase: 0.2f);
            }

            var importer = new ManikinBakedImporter();
            var scene = importer.Import(zipPath);

            Assert.Single(scene.MeshParts);
            var body = scene.MeshParts[0];
            Assert.Equal(3, body.Vertices.Count);
            Assert.NotNull(body.Intact1PMesh);
            Assert.Equal(6, body.Intact1PMesh!.Vertices.Count);
            Assert.Equal(1, body.Intact1PMesh.SubMeshes[0].MaterialIndex);

            // Verify CloneForEvaluation preserves deep copy of Intact1PMesh
            var clonedPart = body.CloneForEvaluation();
            Assert.NotNull(clonedPart.Intact1PMesh);
            Assert.NotSame(body.Intact1PMesh, clonedPart.Intact1PMesh);
            Assert.Equal(6, clonedPart.Intact1PMesh!.Vertices.Count);

            // Verify ApplyUniformScale scales Intact1PMesh vertices identically
            float beforeZ = scene.MeshParts[0].Intact1PMesh!.Vertices[0].Position.Z;
            scene.ApplyUniformScale(2.0f);
            float afterZ = scene.MeshParts[0].Intact1PMesh!.Vertices[0].Position.Z;
            Assert.Equal(beforeZ * 2.0f, afterZ, 4);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void V0153_5_FirstPersonArms_CapsProximalShoulderOpenLoop_StrictlyOnUpperArmBone()
    {
        var scene = BuildMinimalHumanoidScene();
        int lUa = scene.Bones.Single(b => b.HumanoidRole == HumanoidBone.LeftUpperArm).Index;
        int lLa = scene.Bones.Single(b => b.HumanoidRole == HumanoidBone.LeftLowerArm).Index;
        Vector3 pUa = scene.Bones[lUa].WorldMatrix.Translation;
        Vector3 pLa = scene.Bones[lLa].WorldMatrix.Translation;

        // Build an open-ended 8-sided cylinder along the left upper arm (t = 0.0 -> 0.65)
        var body = scene.MeshParts[0];
        body.Vertices.Clear();
        body.SubMeshes.Clear();

        const int segs = 8;
        float radius = 0.045f;
        Vector3 p0 = Vector3.Lerp(pUa, pLa, 0.02f);
        Vector3 p1 = Vector3.Lerp(pUa, pLa, 0.65f);
        var ring0 = new Vector3[segs];
        var ring1 = new Vector3[segs];
        for (int i = 0; i < segs; i++)
        {
            float ang = i * (2f * MathF.PI / segs);
            Vector3 radial = new(0f, MathF.Cos(ang) * radius, MathF.Sin(ang) * radius);
            ring0[i] = p0 + radial;
            ring1[i] = p1 + radial;
        }

        int cylTriCount = 0;
        for (int i = 0; i < segs; i++)
        {
            int next = (i + 1) % segs;
            Vector3 n = Vector3.Normalize(ring0[i] - p0);
            Vector2 uvA = new(0.25f + 0.05f * i, 0.3f);
            Vector2 uvB = new(0.25f + 0.05f * next, 0.3f);
            var bw = BoneWeight4.Single(lUa);

            // Quad split into 2 consistently wound triangles
            body.Vertices.Add(new AvatarVertex { Position = ring0[i], Normal = n, Uv = uvA, Weights = bw });
            body.Vertices.Add(new AvatarVertex { Position = ring1[i], Normal = n, Uv = uvA, Weights = bw });
            body.Vertices.Add(new AvatarVertex { Position = ring1[next], Normal = n, Uv = uvB, Weights = bw });

            body.Vertices.Add(new AvatarVertex { Position = ring0[i], Normal = n, Uv = uvA, Weights = bw });
            body.Vertices.Add(new AvatarVertex { Position = ring1[next], Normal = n, Uv = uvB, Weights = bw });
            body.Vertices.Add(new AvatarVertex { Position = ring0[next], Normal = n, Uv = uvB, Weights = bw });
            cylTriCount += 2;
        }
        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = body.Vertices.Count });

        var opts = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            GenerateFirstPersonArms = true
        };
        opts.FirstPersonArmPartOverrides["Body"] = true;
        var retargeted = new AvatarRetargetPipeline().Process(scene, opts);

        Assert.NotNull(retargeted.ViewmodelArmsMesh);
        var vmArms = retargeted.ViewmodelArmsMesh!;

        // Proximal 8-edge open ring must be closed by 8 cap fan triangles (total = 16 + 8 = 24)
        Assert.Equal(cylTriCount + segs, vmArms.Vertices.Count / 3);
        Assert.Single(vmArms.SubMeshes);
        Assert.Equal(0, vmArms.SubMeshes[0].MaterialIndex);

        // Verify ZERO Clavicle bone references and all cap vertices strictly on L_UpperArm
        var vmBoneById = retargeted.ViewmodelSkeleton.ToDictionary(b => b.Id, b => b.Name);
        foreach (var v in vmArms.Vertices)
        {
            Assert.True(vmBoneById.TryGetValue(v.Bone0, out string? b0));
            Assert.DoesNotContain("Clavicle", b0!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("ValveBiped.Bip01_L_UpperArm", b0);
        }

        // Verify zero remaining open boundary edges at the proximal end (t < 0.35)
        var vmUpper = retargeted.ViewmodelSkeleton.Single(b => b.Name == "ValveBiped.Bip01_L_UpperArm");
        var vmForearm = retargeted.ViewmodelSkeleton.Single(b => b.Name == "ValveBiped.Bip01_L_Forearm");
        Vector3 axis = Vector3.Normalize(vmForearm.WorldPosition - vmUpper.WorldPosition);
        float upperLen = Vector3.Distance(vmForearm.WorldPosition, vmUpper.WorldPosition);

        static (int, int, int) Q(Vector3 p) =>
            ((int)MathF.Round(p.X * 200f), (int)MathF.Round(p.Y * 200f), (int)MathF.Round(p.Z * 200f));

        var edgeCounts = new Dictionary<((int, int, int), (int, int, int)), int>();
        var edgePos = new Dictionary<((int, int, int), (int, int, int)), (Vector3, Vector3)>();
        for (int i = 0; i + 2 < vmArms.Vertices.Count; i += 3)
        {
            var pts = new[] { vmArms.Vertices[i].Position, vmArms.Vertices[i + 1].Position, vmArms.Vertices[i + 2].Position };
            for (int e = 0; e < 3; e++)
            {
                var a = pts[e];
                var b = pts[(e + 1) % 3];
                var k = (Q(a), Q(b));
                edgeCounts[k] = edgeCounts.GetValueOrDefault(k) + 1;
                edgePos.TryAdd(k, (a, b));
            }
        }

        int proximalOpenEdges = 0;
        foreach (var (k, c) in edgeCounts)
        {
            if (c > edgeCounts.GetValueOrDefault((k.Item2, k.Item1)))
            {
                var (a, b) = edgePos[k];
                float tA = Vector3.Dot(a - vmUpper.WorldPosition, axis) / upperLen;
                float tB = Vector3.Dot(b - vmUpper.WorldPosition, axis) / upperLen;
                if (tA < 0.35f && tB < 0.35f) proximalOpenEdges++;
            }
        }
        Assert.Equal(0, proximalOpenEdges);
    }

    [Fact]
    public void V0153_6_LivePreviewCacheSignature_IncludesFirstPersonOverrides_AndWorkbenchSyncsThem()
    {
        var opts = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            GenerateFirstPersonArms = true
        };
        opts.PartModes["Body"] = PartExportMode.AlwaysVisible;
        opts.PartModes["Hoodie"] = PartExportMode.AlwaysVisible;
        opts.FirstPersonArmPartOverrides["Body"] = true;
        opts.FirstPersonArmPartOverrides["Hoodie"] = false;

        string sigBare = opts.BuildLivePreviewCacheSignature();

        opts.FirstPersonArmPartOverrides["Hoodie"] = true;
        string sigHoodie = opts.BuildLivePreviewCacheSignature();

        Assert.NotEqual(sigBare, sigHoodie);

        // Verify WorkbenchState.BuildTrueMdlCacheSignature syncs 1P overrides before hashing
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string wbPath = Path.Combine(repoRoot, "src", "Manikin.App", "WorkbenchState.cs");
        if (File.Exists(wbPath))
        {
            string wbText = File.ReadAllText(wbPath);
            int idx = wbText.IndexOf("private string BuildTrueMdlCacheSignature()", StringComparison.Ordinal);
            Assert.True(idx >= 0, "BuildTrueMdlCacheSignature not found in WorkbenchState.cs");
            string snippet = wbText.Substring(idx, Math.Min(400, wbText.Length - idx));
            Assert.Contains("SyncFirstPersonOverridesToOptions()", snippet, StringComparison.Ordinal);
            Assert.Contains("BuildLivePreviewCacheSignature()", snippet, StringComparison.Ordinal);
        }
    }

    private static void WriteMinimalMeshBin(ZipArchiveEntry entry, int materialIndex, int triCount, float zBase)
    {
        using var bw = new BinaryWriter(entry.Open(), Encoding.UTF8, leaveOpen: false);
        bw.Write(BinaryMeshMagic);
        bw.Write(2); // version 2
        bw.Write((byte)0x01); // verticesPreBaked = true
        bw.Write(triCount * 3);
        for (int t = 0; t < triCount; t++)
        {
            Vector3[] pts =
            [
                new(0.0f, 1.0f + t * 0.05f, zBase),
                new(0.1f, 1.0f + t * 0.05f, zBase),
                new(0.0f, 1.1f + t * 0.05f, zBase)
            ];
            foreach (var p in pts)
            {
                bw.Write(p.X); bw.Write(p.Y); bw.Write(p.Z);
                bw.Write(0f); bw.Write(0f); bw.Write(1f);
                bw.Write(0f); bw.Write(0f);
                bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
                bw.Write(1f); bw.Write(0f); bw.Write(0f); bw.Write(0f);
            }
        }
        bw.Write(1); // 1 submesh
        bw.Write(materialIndex);
        bw.Write(0);
        bw.Write(triCount * 3);
        bw.Write(0); // 0 blendshapes
    }

    private static AvatarScene BuildMinimalHumanoidScene()
    {
        var scene = new AvatarScene { Name = "V0153TestAvatar", SourceFormat = "Baked" };
        scene.Materials.Add(new AvatarMaterial { Index = 0, Name = "Mat0", BaseColor = Vector4.One });

        int hips = AddBone(scene, "Hips", -1, new Vector3(0f, 0.90f, 0f), HumanoidBone.Hips);
        int spine = AddBone(scene, "Spine", hips, new Vector3(0f, 1.02f, 0f), HumanoidBone.Spine);
        int chest = AddBone(scene, "Chest", spine, new Vector3(0f, 1.18f, 0f), HumanoidBone.Chest);
        int neck = AddBone(scene, "Neck", chest, new Vector3(0f, 1.40f, 0f), HumanoidBone.Neck);
        AddBone(scene, "Head", neck, new Vector3(0f, 1.50f, 0f), HumanoidBone.Head);

        int lSh = AddBone(scene, "LeftShoulder", chest, new Vector3(0.06f, 1.36f, 0f), HumanoidBone.LeftShoulder);
        int lUa = AddBone(scene, "LeftUpperArm", lSh, new Vector3(0.15f, 1.35f, 0f), HumanoidBone.LeftUpperArm);
        int lLa = AddBone(scene, "LeftLowerArm", lUa, new Vector3(0.38f, 1.35f, 0f), HumanoidBone.LeftLowerArm);
        AddBone(scene, "LeftHand", lLa, new Vector3(0.60f, 1.35f, 0f), HumanoidBone.LeftHand);

        int rSh = AddBone(scene, "RightShoulder", chest, new Vector3(-0.06f, 1.36f, 0f), HumanoidBone.RightShoulder);
        int rUa = AddBone(scene, "RightUpperArm", rSh, new Vector3(-0.15f, 1.35f, 0f), HumanoidBone.RightUpperArm);
        int rLa = AddBone(scene, "RightLowerArm", rUa, new Vector3(-0.38f, 1.35f, 0f), HumanoidBone.RightLowerArm);
        AddBone(scene, "RightHand", rLa, new Vector3(-0.60f, 1.35f, 0f), HumanoidBone.RightHand);

        int lUl = AddBone(scene, "LeftUpperLeg", hips, new Vector3(0.09f, 0.85f, 0f), HumanoidBone.LeftUpperLeg);
        int lLl = AddBone(scene, "LeftLowerLeg", lUl, new Vector3(0.09f, 0.45f, 0f), HumanoidBone.LeftLowerLeg);
        AddBone(scene, "LeftFoot", lLl, new Vector3(0.09f, 0.05f, 0f), HumanoidBone.LeftFoot);

        int rUl = AddBone(scene, "RightUpperLeg", hips, new Vector3(-0.09f, 0.85f, 0f), HumanoidBone.RightUpperLeg);
        int rLl = AddBone(scene, "RightLowerLeg", rUl, new Vector3(-0.09f, 0.45f, 0f), HumanoidBone.RightLowerLeg);
        AddBone(scene, "RightFoot", rLl, new Vector3(-0.09f, 0.05f, 0f), HumanoidBone.RightFoot);

        var body = new AvatarMeshPart { Name = "Body", DefaultActive = true };
        AddTriangleForBone(body, hips, new Vector3(0f, 0.90f, 0f));
        scene.MeshParts.Add(body);
        return scene;
    }

    private static int AddBone(AvatarScene scene, string name, int parentIndex, Vector3 pos, HumanoidBone role, bool isSpring = false)
    {
        int idx = scene.Bones.Count;
        scene.Bones.Add(new AvatarBone
        {
            Index = idx,
            Name = name,
            ParentIndex = parentIndex,
            WorldMatrix = Matrix4x4.CreateTranslation(pos),
            HumanoidRole = role,
            IsSpringBone = isSpring
        });
        return idx;
    }

    private static void AddTriangleForBone(AvatarMeshPart part, int boneIdx, Vector3 p, int materialIndex = 0)
    {
        int start = part.Vertices.Count;
        part.Vertices.Add(new AvatarVertex { Position = p, Normal = Vector3.UnitZ, Uv = Vector2.Zero, Weights = BoneWeight4.Single(boneIdx) });
        part.Vertices.Add(new AvatarVertex { Position = p + new Vector3(0.02f, 0f, 0f), Normal = Vector3.UnitZ, Uv = Vector2.UnitX, Weights = BoneWeight4.Single(boneIdx) });
        part.Vertices.Add(new AvatarVertex { Position = p + new Vector3(0f, 0.02f, 0f), Normal = Vector3.UnitZ, Uv = Vector2.UnitY, Weights = BoneWeight4.Single(boneIdx) });
        if (part.SubMeshes.Count > 0 && part.SubMeshes[^1].MaterialIndex == materialIndex &&
            part.SubMeshes[^1].StartVertex + part.SubMeshes[^1].VertexCount == start)
        {
            part.SubMeshes[^1].VertexCount += 3;
        }
        else
        {
            part.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = materialIndex, StartVertex = start, VertexCount = 3 });
        }
    }
}
