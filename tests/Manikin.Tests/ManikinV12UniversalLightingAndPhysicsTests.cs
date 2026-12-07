using System.Numerics;
using Manikin.Core.Compiler;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Xunit;

namespace Manikin.Tests;

public sealed class ManikinV12UniversalLightingAndPhysicsTests
{
    [Fact]
    public void FlatNormalVtf_UsesBgr888NeutralBytes_AndNonTranslucentVmtsRouteThroughPhong()
    {
        byte[] flatNormal = VtfWriter.CreateFlatNormalVtf();
        Assert.Equal((int)VtfImageFormat.Bgr888, BitConverter.ToInt32(flatNormal, 52));
        Assert.Equal((ushort)4, BitConverter.ToUInt16(flatNormal, 16));
        Assert.Equal((ushort)4, BitConverter.ToUInt16(flatNormal, 18));
        uint expectedFlags = (uint)(VtfFlags.ClampS | VtfFlags.ClampT | VtfFlags.NoMip | VtfFlags.NoLod);
        Assert.Equal(expectedFlags, BitConverter.ToUInt32(flatNormal, 20));
        Assert.Equal(80 + 4 * 4 * 3, flatNormal.Length);

        for (int i = 0; i < 16; i++)
        {
            int off = 80 + i * 3;
            Assert.Equal((byte)255, flatNormal[off + 0]); // B (+Z)
            Assert.Equal((byte)128, flatNormal[off + 1]); // G (0)
            Assert.Equal((byte)128, flatNormal[off + 2]); // R (0)
        }

        string opaqueVmt = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/manikin/universal",
            "face",
            enableAlphaTest: false,
            enableAnimeLightwarp: true);
        Assert.Contains("\"$bumpmap\" \"models/survivors/manikin/universal/flat_normal\"", opaqueVmt);
        Assert.Contains("\"$phong\" \"1\"", opaqueVmt);
        Assert.Contains("\"$phongboost\" \"0.005\"", opaqueVmt);
        Assert.Contains("\"$phongalbedotint\" \"1\"", opaqueVmt);
        Assert.Contains("\"$phongexponent\" \"5\"", opaqueVmt);
        Assert.Contains("\"$phongfresnelranges\" \"[0 0.5 1]\"", opaqueVmt);

        string cutoutVmt = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/manikin/universal",
            "hair_alpha",
            enableAlphaTest: true,
            enableAnimeLightwarp: true);
        Assert.Contains("\"$bumpmap\" \"models/survivors/manikin/universal/flat_normal\"", cutoutVmt);
        Assert.Contains("\"$phong\" \"1\"", cutoutVmt);
        Assert.Contains("\"$alphatest\" \"1\"", cutoutVmt);

        string translucentVmt = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/manikin/universal",
            "eyeshadow",
            enableAlphaTest: false,
            enableAnimeLightwarp: true,
            forceTranslucent: true);
        Assert.Contains("\"$translucent\" \"1\"", translucentVmt);
        Assert.DoesNotContain("$bumpmap", translucentVmt);
        Assert.DoesNotContain("$phong", translucentVmt);
    }

    [Fact]
    public void SoftGradientOverlay_AutoRoutesToTranslucent_PreventingLowCutoffBlackBlocks()
    {
        // 16x16 sparse soft-gradient eye-shadow overlay: 80% transparent (a=0), 20% smooth mid-alpha (a=60..160), 0% fully opaque
        byte[] softOverlayTga = BuildCustomAlphaTga(16, 16, (x, y) =>
        {
            if (x >= 4 && x < 12 && y >= 5 && y < 9)
                return (30, 20, 25, (byte)(64 + (x - 4) * 12));
            return (0, 0, 0, 0);
        });

        var softEncoded = VtfWriter.EncodeFromImageBytes(softOverlayTga, maxDimension: 256, compress: true);
        Assert.True(softEncoded.IsSoftGradientOverlay);

        // 16x16 opaque face skin with small cutout eye holes (~90% opaque, ~10% fully transparent)
        byte[] skinCutoutTga = BuildCustomAlphaTga(16, 16, (x, y) =>
        {
            bool eyeHole = (x >= 3 && x < 6 && y >= 6 && y < 9) || (x >= 10 && x < 13 && y >= 6 && y < 9);
            return eyeHole ? ((byte)0, (byte)0, (byte)0, (byte)0) : ((byte)245, (byte)215, (byte)200, (byte)255);
        });

        var skinEncoded = VtfWriter.EncodeFromImageBytes(skinCutoutTga, maxDimension: 256, compress: true);
        Assert.False(skinEncoded.IsSoftGradientOverlay);

        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_v12_mat_{Guid.NewGuid():N}");
        try
        {
            var materials = new List<AvatarMaterial>
            {
                new()
                {
                    Index = 0,
                    Name = "EyeShadow_Decal",
                    HasExplicitUnityMaterial = true,
                    AlphaMode = MaterialAlphaMode.Cutout,
                    AlphaCutoff = 0.15f,
                    MainTexture = new AvatarTexture { Name = "shadow", EncodedBytes = softOverlayTga }
                },
                new()
                {
                    Index = 1,
                    Name = "ExplicitOpaque_Mat",
                    HasExplicitUnityMaterial = true,
                    AlphaMode = MaterialAlphaMode.Opaque,
                    MainTexture = new AvatarTexture { Name = "opaque_soft", EncodedBytes = softOverlayTga }
                },
                new()
                {
                    Index = 2,
                    Name = "FaceSkin_Cutout",
                    HasExplicitUnityMaterial = true,
                    AlphaMode = MaterialAlphaMode.Cutout,
                    AlphaCutoff = 0.15f,
                    MainTexture = new AvatarTexture { Name = "face", EncodedBytes = skinCutoutTga }
                }
            };

            var warnings = new List<string>();
            ManikinConverter.ExportMaterialsToDirectory(
                materials,
                new ConvertOptions { ModelNamespace = "v12_test", EnableAlphaTestCutout = true },
                "V12Test",
                tmpDir,
                warnings);

            Assert.True(File.Exists(Path.Combine(tmpDir, "flat_normal.vtf")));

            string decalVmt = File.ReadAllText(Path.Combine(tmpDir, "eyeshadow_decal.vmt"));
            Assert.Contains("\"$translucent\" \"1\"", decalVmt);
            Assert.DoesNotContain("$alphatest", decalVmt);
            Assert.DoesNotContain("$phong", decalVmt);

            string explicitOpaqueVmt = File.ReadAllText(Path.Combine(tmpDir, "explicitopaque_mat.vmt"));
            Assert.DoesNotContain("$translucent", explicitOpaqueVmt);
            Assert.Contains("\"$phong\" \"1\"", explicitOpaqueVmt);

            string faceVmt = File.ReadAllText(Path.Combine(tmpDir, "faceskin_cutout.vmt"));
            Assert.DoesNotContain("$translucent", faceVmt);
            Assert.Contains("\"$alphatest\" \"1\"", faceVmt);
            Assert.Contains("\"$phong\" \"1\"", faceVmt);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void FaceAndEyeSphericalNormals_RemapOnBothPaths_WithoutDistortingHelmetOrSpringHair()
    {
        var scene = BuildBaseHumanoidScene(out int headIdx, out int leftEyeIdx, out int rightEyeIdx);

        // Add a dynamic hair bone under Head with an active PhysBoneChainSpec
        int hairBoneIdx = AddBone(scene, "Bang_0", headIdx, new Vector3(0f, 1.56f, 0.11f), HumanoidBone.None, isSpring: true);
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = hairBoneIdx,
            EndpointPosition = new Vector3(0f, -0.12f, 0.02f),
            LimitType = "Angle",
            MaxAngleX = 20f,
            Pull = 0.25f,
            Spring = 0.2f,
            Stiffness = 0.2f
        });

        // Part 0: Face + Eye + SpringHair triangles (has Blink blendshape -> partHasFaceSignals = true)
        var facePart = new AvatarMeshPart { Name = "FaceMesh", DefaultActive = true };
        // Tri 0: LeftEye vertices with recessed/downward raw normal in Unity RH Y-Up (+Z forward, +Y up, +X left)
        Vector3 badEyeNrm = Vector3.Normalize(new Vector3(0.35f, -0.55f, 0.75f));
        AddTri(facePart,
            new Vector3(0.032f, 1.555f, 0.085f),
            new Vector3(0.025f, 1.558f, 0.086f),
            new Vector3(0.032f, 1.562f, 0.084f),
            badEyeNrm, BoneWeight4.Single(leftEyeIdx));

        // Tri 1: Front cheek skin inside core head ellipsoid with harshly pinched sideways normal
        Vector3 pinchedCheekNrm = Vector3.Normalize(new Vector3(0.85f, -0.15f, 0.50f));
        AddTri(facePart,
            new Vector3(0.022f, 1.525f, 0.088f),
            new Vector3(0.030f, 1.525f, 0.086f),
            new Vector3(0.025f, 1.535f, 0.088f),
            pinchedCheekNrm, BoneWeight4.Single(headIdx));

        // Tri 2: Dynamic spring hair strand weighted to Bang_0 with strong lateral normal (+X)
        Vector3 hairRawNrm = Vector3.Normalize(new Vector3(0.98f, 0.0f, 0.20f));
        AddTri(facePart,
            new Vector3(0.01f, 1.55f, 0.11f),
            new Vector3(0.02f, 1.54f, 0.11f),
            new Vector3(0.01f, 1.53f, 0.11f),
            hairRawNrm, BoneWeight4.Single(hairBoneIdx));

        facePart.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = 9 });
        facePart.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "Blink",
            VertexIndices = [0],
            PositionDeltas = [new Vector3(0f, -0.002f, 0f)]
        });
        scene.MeshParts.Add(facePart);

        // Part 1: Independent Helmet / Hood shell (no face signals, far above head)
        var helmetPart = new AvatarMeshPart { Name = "HelmetShell", DefaultActive = true };
        Vector3 helmetRawNrm = Vector3.UnitY; // straight up in Unity -> +Z in Source
        AddTri(helmetPart,
            new Vector3(0f, 1.78f, 0.02f),
            new Vector3(0.05f, 1.78f, 0.02f),
            new Vector3(0f, 1.78f, 0.07f),
            helmetRawNrm, BoneWeight4.Single(headIdx));
        helmetPart.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = 3 });
        scene.MeshParts.Add(helmetPart);

        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            EnableJiggleBones = true
        };

        var pipeline = new AvatarRetargetPipeline();

        // Path A: Process()
        var processed = pipeline.Process(scene, options);
        var procFace = processed.MeshParts.Single(p => p.Name == "FaceMesh");
        var procHelmet = processed.MeshParts.Single(p => p.Name == "HelmetShell");

        // Path B: BuildCompiledContext() + RetargetPart()
        var ctx = pipeline.BuildCompiledContext(scene, options);
        var compFace = pipeline.RetargetPart(scene, facePart, ctx, PartExportMode.AlwaysVisible);
        var compHelmet = pipeline.RetargetPart(scene, helmetPart, ctx, PartExportMode.AlwaysVisible);

        foreach (var (face, helmet) in new[] { (procFace, procHelmet), (compFace, compHelmet) })
        {
            // v0.10.0 preserves native smooth vertex normals across eye, cheek, hair, and helmet without distortion
            Vector3 eyeN = face.Vertices[0].Normal;
            Assert.True(eyeN.Length() > 0.99f && eyeN.Length() < 1.01f, $"Eye normal must remain unit-length, got {eyeN}");

            Vector3 cheekN = face.Vertices[3].Normal;
            Assert.True(cheekN.Length() > 0.99f && cheekN.Length() < 1.01f, $"Cheek normal must remain unit-length, got {cheekN}");

            // Spring hair strand untouched (preserves lateral X normal ~0.98)
            Vector3 hairN = face.Vertices[6].Normal;
            Assert.True(MathF.Abs(hairN.X) > 0.90f, $"Spring hair normal must not be flattened, got {hairN}");

            // Independent helmet shell untouched (stays upward +Z > 0.95)
            Vector3 helmetN = helmet.Vertices[0].Normal;
            Assert.True(helmetN.Z > 0.95f, $"Helmet shell normal must remain untouched, got {helmetN}");
        }

        // Verify Process and CompiledContext+RetargetPart produce matching normals
        for (int i = 0; i < procFace.Vertices.Count; i++)
        {
            Assert.True(Vector3.Distance(procFace.Vertices[i].Normal, compFace.Vertices[i].Normal) < 1e-4f,
                $"Normal mismatch between Process and RetargetPart at vertex {i}");
        }
    }

    [Fact]
    public void UniversalPhysBoneCompiler_RadialOutwardHair_UprightEarsSymmetric_AndInsideBoundsIgnored()
    {
        var scene = BuildBaseHumanoidScene(out int headIdx, out _, out _);

        // Front bang (in front of head, hanging down)
        int frontIdx = AddBone(scene, "Hair_Front", headIdx, new Vector3(0.0f, 1.56f, 0.11f), HumanoidBone.None, isSpring: true);
        // Side hair left & right (at sides of head, hanging down)
        int sideLIdx = AddBone(scene, "Hair_Side_L", headIdx, new Vector3(-0.11f, 1.54f, 0.01f), HumanoidBone.None, isSpring: true);
        int sideRIdx = AddBone(scene, "Hair_Side_R", headIdx, new Vector3(0.11f, 1.54f, 0.01f), HumanoidBone.None, isSpring: true);
        // Back hair (behind head, hanging down)
        int backIdx = AddBone(scene, "Hair_Back", headIdx, new Vector3(0.0f, 1.54f, -0.11f), HumanoidBone.None, isSpring: true);
        // Upright kemono ear (standing straight up on top of head: dot(dir, +Z_src) > 0.80)
        int earIdx = AddBone(scene, "KemonoEar_L", headIdx, new Vector3(-0.06f, 1.65f, 0.0f), HumanoidBone.None, isSpring: true);

        // Add an insideBounds == true containment collider right in front of the forehead:
        // must NOT be treated as a solid outward repulsor that flips front hair inward!
        scene.PhysBoneColliders.Add(new PhysBoneColliderSpec
        {
            Index = 0,
            BoneIndex = headIdx,
            HumanBone = HumanoidBone.Head,
            ShapeType = "Sphere",
            Radius = 0.14f,
            Position = new Vector3(0f, 0.04f, 0.18f),
            InsideBounds = true
        });

        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = frontIdx,
            EndpointPosition = new Vector3(0f, -0.14f, 0.01f),
            LimitType = "Angle",
            MaxAngleX = 30f,
            Pull = 0.25f,
            Spring = 0.25f,
            Stiffness = 0.20f,
            ColliderIndices = { 0 }
        });
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = sideLIdx,
            EndpointPosition = new Vector3(-0.01f, -0.18f, 0f),
            LimitType = "Angle",
            MaxAngleX = 30f,
            Pull = 0.25f,
            Spring = 0.25f,
            Stiffness = 0.20f
        });
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = sideRIdx,
            EndpointPosition = new Vector3(0.01f, -0.18f, 0f),
            LimitType = "Angle",
            MaxAngleX = 30f,
            Pull = 0.25f,
            Spring = 0.25f,
            Stiffness = 0.20f
        });
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = backIdx,
            EndpointPosition = new Vector3(0f, -0.22f, -0.02f),
            LimitType = "Angle",
            MaxAngleX = 35f,
            Pull = 0.25f,
            Spring = 0.25f,
            Stiffness = 0.20f
        });
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = earIdx,
            EndpointPosition = new Vector3(-0.01f, 0.18f, 0f),
            LimitType = "Angle",
            MaxAngleX = 18f,
            Pull = 0.30f,
            Spring = 0.30f,
            Stiffness = 0.25f
        });

        // Skin one triangle to each bone so all are kept as active skinned bones
        var mesh = new AvatarMeshPart { Name = "HairAndEars", DefaultActive = true };
        foreach (int bi in new[] { headIdx, frontIdx, sideLIdx, sideRIdx, backIdx, earIdx })
        {
            Vector3 p = scene.Bones[bi].WorldMatrix.Translation;
            AddTri(mesh, p, p + new Vector3(0.01f, 0, 0), p + new Vector3(0, 0.01f, 0), Vector3.UnitZ, BoneWeight4.Single(bi));
        }
        mesh.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = mesh.Vertices.Count });
        scene.MeshParts.Add(mesh);

        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            EnableJiggleBones = true,
            PhysBoneChainOverrides =
            {
                ["Hair_Front"] = true,
                ["KemonoEar_L"] = true
            }
        };

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        var headBone = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_Head1");

        var front = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("Hair_Front", StringComparison.OrdinalIgnoreCase));
        var sideL = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("Hair_Side_L", StringComparison.OrdinalIgnoreCase));
        var sideR = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("Hair_Side_R", StringComparison.OrdinalIgnoreCase));
        var back = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("Hair_Back", StringComparison.OrdinalIgnoreCase));
        var ear = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("KemonoEar_L", StringComparison.OrdinalIgnoreCase));

        // Front / Side / Back hanging hair chains (v0.15.3: pure physics mapping, gravity == 0 => tip_mass == 0)
        Assert.True(front.IsJiggleBone);
        Assert.InRange(front.PhysBoneAngleLimitDeg, 10f, 30.01f);
        Assert.Equal(0f, front.PhysBoneTipMass);

        Assert.True(sideL.IsJiggleBone);
        Assert.InRange(sideL.PhysBoneAngleLimitDeg, 12f, 35.01f);
        Assert.True(sideR.IsJiggleBone);
        Assert.InRange(sideR.PhysBoneAngleLimitDeg, 12f, 35.01f);

        Assert.True(back.IsJiggleBone);
        Assert.InRange(back.PhysBoneAngleLimitDeg, 16f, 35.01f);

        // Upright kemono ear keeps symmetric micro-sway
        Assert.True(ear.IsJiggleBone);

        // Verify QC emits symmetric angle_constraint (and never legacy pitch_constraint 0 +N)
        var manifest = new SmdExportManifest();
        manifest.AlwaysVisibleChunks.Add("body.smd");
        var (qcText, _) = QcGenerator.BuildSurvivorQcText(
            retargeted, manifest, options, "models/survivors/manikin/v12", "declare_teenangst.qci");
        Assert.Contains($"$JiggleBone \"{front.Name}\"", qcText);
        Assert.Contains($"$JiggleBone \"{sideL.Name}\"", qcText);
        Assert.Contains($"$JiggleBone \"{back.Name}\"", qcText);
        Assert.Contains("angle_constraint", qcText);
        Assert.DoesNotContain("pitch_constraint 0 ", qcText);
    }

    [Fact]
    public void PhysBoneImmobileStiffness_NearCriticalDamping_AndTwoSegmentAngleSharing()
    {
        var scene = BuildBaseHumanoidScene(out int headIdx, out _, out _);

        // Chain A: single segment, immobile = 0.0
        int lowImmIdx = AddBone(scene, "Ribbon_LowImm", headIdx, new Vector3(-0.08f, 1.50f, -0.10f), HumanoidBone.None, isSpring: true);
        // Chain B: single segment, immobile = 0.80 (high stiffness compensation & tighter angle)
        int highImmIdx = AddBone(scene, "Ribbon_HighImm", headIdx, new Vector3(0.08f, 1.50f, -0.10f), HumanoidBone.None, isSpring: true);
        // Chain C: two-segment chain (Seg0 -> Seg1), immobile = 0.0, MaxAngleX = 35 -> 0.60 / 0.45 sharing
        int seg0Idx = AddBone(scene, "TwinTail_Seg0", headIdx, new Vector3(-0.09f, 1.52f, -0.11f), HumanoidBone.None, isSpring: true);
        int seg1Idx = AddBone(scene, "TwinTail_Seg1", seg0Idx, new Vector3(-0.09f, 1.36f, -0.13f), HumanoidBone.None, isSpring: true);
        // Chain D: LimitType == "None" -> safe bounded default instead of 45 deg
        int noLimitIdx = AddBone(scene, "Strand_NoLimit", headIdx, new Vector3(0.09f, 1.52f, -0.11f), HumanoidBone.None, isSpring: true);

        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = lowImmIdx,
            EndpointPosition = new Vector3(0f, -0.20f, -0.02f),
            LimitType = "Angle",
            MaxAngleX = 20f,
            Pull = 0.20f,
            Spring = 0.35f,
            Stiffness = 0.20f,
            Immobile = 0.0f
        });
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = highImmIdx,
            EndpointPosition = new Vector3(0f, -0.20f, -0.02f),
            LimitType = "Angle",
            MaxAngleX = 20f,
            Pull = 0.20f,
            Spring = 0.35f,
            Stiffness = 0.20f,
            Immobile = 0.80f
        });
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = seg0Idx,
            EndpointPosition = new Vector3(0f, -0.16f, -0.02f),
            LimitType = "Angle",
            MaxAngleX = 35f,
            Pull = 0.25f,
            Spring = 0.30f,
            Stiffness = 0.20f,
            Immobile = 0.0f
        });
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = noLimitIdx,
            EndpointPosition = new Vector3(0f, -0.18f, -0.02f),
            LimitType = "None",
            MaxAngleX = 45f,
            Pull = 0.25f,
            Spring = 0.30f,
            Stiffness = 0.20f,
            Immobile = 0.0f
        });

        var mesh = new AvatarMeshPart { Name = "Chains", DefaultActive = true };
        foreach (int bi in new[] { headIdx, lowImmIdx, highImmIdx, seg0Idx, seg1Idx, noLimitIdx })
        {
            Vector3 p = scene.Bones[bi].WorldMatrix.Translation;
            AddTri(mesh, p, p + new Vector3(0.01f, 0, 0), p + new Vector3(0, 0.01f, 0), Vector3.UnitZ, BoneWeight4.Single(bi));
        }
        mesh.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = mesh.Vertices.Count });
        scene.MeshParts.Add(mesh);

        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            EnableJiggleBones = true,
            JiggleConeAngleDeg = 25f
        });

        var lowImm = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("Ribbon_LowImm", StringComparison.OrdinalIgnoreCase));
        var highImm = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("Ribbon_HighImm", StringComparison.OrdinalIgnoreCase));
        var seg0 = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("TwinTail_Seg0", StringComparison.OrdinalIgnoreCase));
        var seg1 = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("TwinTail_Seg1", StringComparison.OrdinalIgnoreCase));
        var noLimit = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("Strand_NoLimit", StringComparison.OrdinalIgnoreCase));

        // High immobile -> strictly higher stiffness & strictly tighter angle (v0.15.0 softer natural hair stiffness)
        Assert.InRange(lowImm.PhysBoneStiffness, 30f, 180f);
        Assert.InRange(highImm.PhysBoneStiffness, 45f, 220f);
        Assert.True(highImm.PhysBoneStiffness > lowImm.PhysBoneStiffness,
            $"Expected high immobile stiffness boost: low={lowImm.PhysBoneStiffness}, high={highImm.PhysBoneStiffness}");
        Assert.True(highImm.PhysBoneAngleLimitDeg <= lowImm.PhysBoneAngleLimitDeg,
            $"Expected high immobile angle <= low immobile angle: low={lowImm.PhysBoneAngleLimitDeg}, high={highImm.PhysBoneAngleLimitDeg}");

        // Smooth damping clamped into [3.5, 28]
        foreach (var b in new[] { lowImm, highImm, seg0, seg1, noLimit })
            Assert.InRange(b.PhysBoneDamping, 3.5f, 28f);

        // Two-segment chain: root and child share smooth bounded limits
        Assert.InRange(seg0.PhysBoneAngleLimitDeg, 12f, 35f);
        Assert.InRange(seg1.PhysBoneAngleLimitDeg, 10f, 30f);
        Assert.True(seg1.PhysBoneAngleLimitDeg <= seg0.PhysBoneAngleLimitDeg);

        // LimitType == None gets safe bounded default
        Assert.InRange(noLimit.PhysBoneAngleLimitDeg, 4f, 35f);
    }

    [Fact]
    public void BoneBudgetCulling_ProtectsActivePhysBoneShortLeavesOverStaticDecorativeBones()
    {
        var scene = BuildBaseHumanoidScene(out int headIdx, out _, out _);
        int chestIdx = scene.Bones.FindIndex(b => b.HumanoidRole == HumanoidBone.Chest);

        var mesh = new AvatarMeshPart { Name = "CrowdedAvatar", DefaultActive = true };

        // Add 90 static non-physical decorative bones under Chest (forces total bones well over Source's 128 cap)
        for (int i = 0; i < 90; i++)
        {
            int decoIdx = AddBone(scene, $"StaticDeco_{i:D2}", chestIdx,
                new Vector3(-0.15f + (i % 10) * 0.03f, 1.15f + (i / 10) * 0.02f, 0.12f),
                HumanoidBone.None, isSpring: false);
            Vector3 p = scene.Bones[decoIdx].WorldMatrix.Translation;
            AddTri(mesh, p, p + new Vector3(0.008f, 0, 0), p + new Vector3(0, 0.008f, 0), Vector3.UnitZ, BoneWeight4.Single(decoIdx));
        }

        // Add 4 short active PhysBone leaf bones (e.g. bunny hat ears & ribbons)
        string[] physNames = ["EarLeaf_L", "EarLeaf_R", "RibbonLeaf_L", "RibbonLeaf_R"];
        for (int i = 0; i < physNames.Length; i++)
        {
            float sx = (i % 2 == 0) ? -0.07f : 0.07f;
            float sz = (i < 2) ? 0.0f : -0.09f;
            int pIdx = AddBone(scene, physNames[i], headIdx, new Vector3(sx, 1.62f, sz), HumanoidBone.None, isSpring: true);
            scene.PhysBones.Add(new PhysBoneChainSpec
            {
                RootBoneIndex = pIdx,
                EndpointPosition = new Vector3(0f, i < 2 ? 0.08f : -0.08f, 0f),
                LimitType = "Angle",
                MaxAngleX = 20f,
                Pull = 0.25f,
                Spring = 0.30f,
                Stiffness = 0.20f
            });
            Vector3 p = scene.Bones[pIdx].WorldMatrix.Translation;
            AddTri(mesh, p, p + new Vector3(0.01f, 0, 0), p + new Vector3(0, 0.01f, 0), Vector3.UnitZ, BoneWeight4.Single(pIdx));
        }

        mesh.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = mesh.Vertices.Count });
        scene.MeshParts.Add(mesh);

        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            EnableJiggleBones = true,
            PhysBoneChainOverrides =
            {
                ["EarLeaf_L"] = true,
                ["EarLeaf_R"] = true,
                ["RibbonLeaf_L"] = true,
                ["RibbonLeaf_R"] = true
            }
        });

        Assert.True(retargeted.ProportionSkeleton.Count <= 128,
            $"Final skeleton must respect 128 bone limit, got {retargeted.ProportionSkeleton.Count}");

        foreach (string name in physNames)
        {
            var kept = retargeted.ProportionSkeleton.SingleOrDefault(
                b => b.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(kept);
            Assert.True(kept!.IsJiggleBone, $"Active PhysBone short leaf '{name}' must survive culling as a JiggleBone");
        }

        int survivingStaticDeco = retargeted.ProportionSkeleton.Count(
            b => b.Name.Contains("StaticDeco_", StringComparison.OrdinalIgnoreCase));
        Assert.True(survivingStaticDeco < 90,
            $"Static non-physical decorative bones should be culled before active PhysBones, kept={survivingStaticDeco}");
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static AvatarScene BuildBaseHumanoidScene(out int headIdx, out int leftEyeIdx, out int rightEyeIdx)
    {
        var scene = new AvatarScene { Name = "UniversalV12Test", SourceFormat = "NDMF Baked" };
        scene.Materials.Add(new AvatarMaterial { Index = 0, Name = "BaseMat", BaseColor = Vector4.One });

        int hips = AddBone(scene, "Hips", -1, new Vector3(0f, 0.90f, 0f), HumanoidBone.Hips);
        int spine = AddBone(scene, "Spine", hips, new Vector3(0f, 1.02f, 0f), HumanoidBone.Spine);
        int chest = AddBone(scene, "Chest", spine, new Vector3(0f, 1.18f, 0f), HumanoidBone.Chest);
        int neck = AddBone(scene, "Neck", chest, new Vector3(0f, 1.40f, 0f), HumanoidBone.Neck);
        headIdx = AddBone(scene, "Head", neck, new Vector3(0f, 1.50f, 0f), HumanoidBone.Head);
        leftEyeIdx = AddBone(scene, "LeftEye", headIdx, new Vector3(0.032f, 1.555f, 0.068f), HumanoidBone.LeftEye);
        rightEyeIdx = AddBone(scene, "RightEye", headIdx, new Vector3(-0.032f, 1.555f, 0.068f), HumanoidBone.RightEye);

        int lShoulder = AddBone(scene, "LeftShoulder", chest, new Vector3(0.06f, 1.36f, 0f), HumanoidBone.LeftShoulder);
        int lUpperArm = AddBone(scene, "LeftUpperArm", lShoulder, new Vector3(0.15f, 1.35f, 0f), HumanoidBone.LeftUpperArm);
        int lLowerArm = AddBone(scene, "LeftLowerArm", lUpperArm, new Vector3(0.38f, 1.35f, 0f), HumanoidBone.LeftLowerArm);
        AddBone(scene, "LeftHand", lLowerArm, new Vector3(0.60f, 1.35f, 0f), HumanoidBone.LeftHand);

        int rShoulder = AddBone(scene, "RightShoulder", chest, new Vector3(-0.06f, 1.36f, 0f), HumanoidBone.RightShoulder);
        int rUpperArm = AddBone(scene, "RightUpperArm", rShoulder, new Vector3(-0.15f, 1.35f, 0f), HumanoidBone.RightUpperArm);
        int rLowerArm = AddBone(scene, "RightLowerArm", rUpperArm, new Vector3(-0.38f, 1.35f, 0f), HumanoidBone.RightLowerArm);
        AddBone(scene, "RightHand", rLowerArm, new Vector3(-0.60f, 1.35f, 0f), HumanoidBone.RightHand);

        int lUpperLeg = AddBone(scene, "LeftUpperLeg", hips, new Vector3(0.09f, 0.85f, 0f), HumanoidBone.LeftUpperLeg);
        int lLowerLeg = AddBone(scene, "LeftLowerLeg", lUpperLeg, new Vector3(0.09f, 0.45f, 0f), HumanoidBone.LeftLowerLeg);
        AddBone(scene, "LeftFoot", lLowerLeg, new Vector3(0.09f, 0.05f, 0f), HumanoidBone.LeftFoot);

        int rUpperLeg = AddBone(scene, "RightUpperLeg", hips, new Vector3(-0.09f, 0.85f, 0f), HumanoidBone.RightUpperLeg);
        int rLowerLeg = AddBone(scene, "RightLowerLeg", rUpperLeg, new Vector3(-0.09f, 0.45f, 0f), HumanoidBone.RightLowerLeg);
        AddBone(scene, "RightFoot", rLowerLeg, new Vector3(-0.09f, 0.05f, 0f), HumanoidBone.RightFoot);

        return scene;
    }

    [Fact]
    public void BridgeV12_And_AppVersion090_SupportSubStateMachineDirectBlendTreeAndExplicitMaDefaults()
    {
        Assert.Equal(23, Manikin.Core.Importers.UnityAutoBakeService.ExpectedBridgeVersion);
        Assert.Equal("0.15.9", Manikin.Core.Models.AppVersionInfo.GetCurrentAppVersion(typeof(Manikin.Core.Models.AppVersionInfo).Assembly));

        string bridgeCode = Manikin.Core.Importers.UnityAutoBakeService.LoadEmbeddedBridgeScript();
        Assert.Contains("public const int BridgeVersion = 23;", bridgeCode);
        Assert.Contains("EvaluateInitialAvatarStateWithPlayableGraph", bridgeCode);
        Assert.Contains("ConfigureAvatarOptimizerForManikin", bridgeCode);
        Assert.Contains("ExtractAllConstraints", bridgeCode);
        Assert.Contains("CapturePortraitThumbnailPng", bridgeCode);
        Assert.Contains("\"_Main\"", bridgeCode);
    }

    private static int AddBone(
        AvatarScene scene,
        string name,
        int parentIndex,
        Vector3 worldPos,
        HumanoidBone role,
        bool isSpring = false)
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
            IsSpringBone = isSpring
        });
        return idx;
    }

    private static void AddTri(
        AvatarMeshPart part,
        Vector3 p0,
        Vector3 p1,
        Vector3 p2,
        Vector3 normal,
        BoneWeight4 weight)
    {
        part.Vertices.Add(new AvatarVertex { Position = p0, Normal = normal, Uv = new Vector2(0f, 0f), Weights = weight });
        part.Vertices.Add(new AvatarVertex { Position = p1, Normal = normal, Uv = new Vector2(1f, 0f), Weights = weight });
        part.Vertices.Add(new AvatarVertex { Position = p2, Normal = normal, Uv = new Vector2(0f, 1f), Weights = weight });
    }

    private static byte[] BuildCustomAlphaTga(int width, int height, Func<int, int, (byte R, byte G, byte B, byte A)> pixelFunc)
    {
        byte[] tga = new byte[18 + width * height * 4];
        tga[2] = 2; // uncompressed true-color
        tga[12] = (byte)(width & 0xFF);
        tga[13] = (byte)((width >> 8) & 0xFF);
        tga[14] = (byte)(height & 0xFF);
        tga[15] = (byte)((height >> 8) & 0xFF);
        tga[16] = 32; // 32-bit BGRA
        tga[17] = 0x28; // top-left origin, 8-bit alpha

        int off = 18;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var (r, g, b, a) = pixelFunc(x, y);
                tga[off++] = b;
                tga[off++] = g;
                tga[off++] = r;
                tga[off++] = a;
            }
        }
        return tga;
    }
}
