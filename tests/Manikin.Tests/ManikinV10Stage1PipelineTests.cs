using System.IO.Compression;
using System.Numerics;
using System.Text;
using Manikin.Core.Compiler;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Xunit;

namespace Manikin.Tests;

public sealed class ManikinV10Stage1PipelineTests
{
    [Fact]
    public void LightwarpAndNoMipVtf_CalibratedFor2xOverbright_AndSkipsLowResThumbnail()
    {
        byte[] animeVtf = VtfWriter.CreateAnimeLightwarpVtf();
        Assert.Equal(80 + 256 * 3, animeVtf.Length);
        Assert.Equal((int)VtfImageFormat.None, BitConverter.ToInt32(animeVtf, 57)); // lowResFmt = None
        Assert.Equal((byte)0, animeVtf[61]); // lowResW = 0
        Assert.Equal((byte)0, animeVtf[62]); // lowResH = 0

        // Shadow band t <= 0.18 -> RGB(58, 56, 60) (~0.455x in Source 2x overbright)
        Assert.Equal((byte)60, animeVtf[80 + 0]); // B
        Assert.Equal((byte)56, animeVtf[80 + 1]); // G
        Assert.Equal((byte)58, animeVtf[80 + 2]); // R

        // Mid transition (t = 0.59 -> u = 0.5 -> s = 0.5) is smooth between shadow and lit
        int midIdx = (int)MathF.Round(0.59f * 255f);
        byte midR = animeVtf[80 + midIdx * 3 + 2];
        Assert.InRange(midR, (byte)60, (byte)64);

        // Lit peak at t = 1.0 -> RGB(66, 65, 64) (~0.518x in Source 2x overbright)
        int litOff = 80 + 255 * 3;
        Assert.Equal((byte)64, animeVtf[litOff + 0]); // B
        Assert.Equal((byte)65, animeVtf[litOff + 1]); // G
        Assert.Equal((byte)66, animeVtf[litOff + 2]); // R

        byte[] flatVtf = VtfWriter.CreateFlatLightwarpVtf();
        Assert.Equal(80 + 256 * 3, flatVtf.Length);
        Assert.Equal((int)VtfImageFormat.None, BitConverter.ToInt32(flatVtf, 57));
        Assert.Equal((byte)124, flatVtf[80 + 0]);
        Assert.Equal((byte)124, flatVtf[80 + 1]);
        Assert.Equal((byte)124, flatVtf[80 + 2]);

        // VGUI portrait VTF (128x128 with NoMip) also skips the 16x16 low-res DXT1 thumbnail
        byte[] vguiVtf = VtfWriter.CreateVguiPortraitVtf(null, 128, 128);
        Assert.Equal((int)VtfImageFormat.None, BitConverter.ToInt32(vguiVtf, 57));
        Assert.Equal((byte)0, vguiVtf[61]);
        Assert.Equal(80 + 128 * 128 * 4, vguiVtf.Length);
    }

    [Fact]
    public void PadCutoutTransparentRgb_AndAlphaWeightedMipmaps_EliminateBlackFringe()
    {
        const int w = 8, h = 8;
        byte[] rgba = new byte[w * h * 4];
        // Left half opaque bright pink (240, 120, 160, 255); right half transparent black (0, 0, 0, 0)
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                if (x < 4)
                {
                    rgba[o + 0] = 240;
                    rgba[o + 1] = 120;
                    rgba[o + 2] = 160;
                    rgba[o + 3] = 255;
                }
            }
        }

        byte[] padded = VtfWriter.PadCutoutTransparentRgb(rgba, w, h, alphaCutoff: 16, passes: 4);
        // Adjacent transparent pixel at x=4 must inherit pink RGB while keeping alpha == 0
        int edgeOff = (2 * w + 4) * 4;
        Assert.Equal((byte)0, padded[edgeOff + 3]);
        Assert.Equal((byte)240, padded[edgeOff + 0]);
        Assert.Equal((byte)120, padded[edgeOff + 1]);
        Assert.Equal((byte)160, padded[edgeOff + 2]);

        // Original buffer must not be mutated
        Assert.Equal((byte)0, rgba[edgeOff + 0]);

        // Uncompressed mipmapped VTF downsampling preserves pure pink RGB in 1x1 mip instead of halving toward black
        var encoded = VtfWriter.EncodeRgba(rgba, w, h, maxDimension: 8, compress: false, forceUncompressed: true, generateMipmaps: true);
        Assert.True(encoded.HasAlphaCutout);
        // Smallest mip (1x1 BGRA) starts immediately after 80-byte header (since w=8 < 16 has no lowRes)
        byte b = encoded.VtfBytes[80 + 0];
        byte g = encoded.VtfBytes[80 + 1];
        byte r = encoded.VtfBytes[80 + 2];
        Assert.True(r >= 220 && g >= 110 && b >= 145, $"Expected un-darkened pink mip RGB, got ({r},{g},{b})");
    }

    [Fact]
    public void LilToonAlphaClassifier_RespectsAlphaMaskMode0AsOpaque_AndCullModeFrontOmitsNoCull()
    {
        float cutoff = 0.5f;
        var opaqueInput = new UnityMaterialAlphaClassifier.MaterialClassificationInput(
            ShaderName: "lilToon",
            RenderType: "Opaque",
            RenderQueue: 2000,
            BaseColorAlpha: 1f,
            HasZWrite: true,
            ZWriteOn: true,
            HasTransparentMode: true,
            TransparentMode: 0f,
            DstBlend: 0,
            StdMode: 0,
            AlphaClip: false,
            Surface: 0,
            HasAlphaMask: false,
            ForceTranslucentSpecial: false,
            IsExplicitOpaqueShader: false);

        string opaqueMode = UnityMaterialAlphaClassifier.Classify(opaqueInput, [], ref cutoff);
        Assert.Equal("Opaque", opaqueMode);

        // When _AlphaMaskMode > 0 (HasAlphaMask = true) or _AlphaClip = true, classify as Cutout
        var cutoutInput = opaqueInput with { HasAlphaMask = true };
        string cutoutMode = UnityMaterialAlphaClassifier.Classify(cutoutInput, [], ref cutoff);
        Assert.Equal("Cutout", cutoutMode);

        // VMT with enableNoCull: false omits $nocull and uses converged cel Phong
        string outlineVmt = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/manikin/test", "body_outline",
            enableAlphaTest: false, enableAnimeLightwarp: true, enableNoCull: false);
        Assert.DoesNotContain("$nocull", outlineVmt);
        Assert.Contains("\"$phongboost\" \"0.005\"", outlineVmt);
        Assert.Contains("\"$phongexponent\" \"5\"", outlineVmt);
        Assert.Contains("\"$phongfresnelranges\" \"[0 0.5 1]\"", outlineVmt);

        // VGUI VMT includes $nolod 1
        string vguiVmt = VmtGenerator.GenerateVguiVmt("vgui/select_teenangst");
        Assert.Contains("\"$nolod\" \"1\"", vguiVmt);
    }

    [Fact]
    public void BlendShapePreBake_AndComputeRemainingFlexDeltas_AvoidDoubleBaking()
    {
        var part = new AvatarMeshPart { Name = "Face", DefaultActive = true, BlendShapesPreBakedIntoVertices = false };
        part.Vertices.Add(new AvatarVertex
        {
            Position = new Vector3(0f, 1.5f, 0.1f),
            Normal = Vector3.UnitZ,
            Uv = Vector2.Zero,
            Weights = BoneWeight4.Single(0)
        });
        part.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "vrc.blink",
            AppliedWeight = 40f,
            VertexIndices = [0],
            PositionDeltas = [new Vector3(0f, -0.02f, 0f)],
            NormalDeltas = [new Vector3(0f, 0.2f, 0f)]
        });
        part.InitialBlendShapeWeights["vrc.blink"] = 40f;

        // First bake applies 40% of delta
        part.BakeInitialBlendShapes();
        Assert.True(part.BlendShapesPreBakedIntoVertices);
        Assert.Equal(1.5f - 0.008f, part.Vertices[0].Position.Y, 4);

        // Second call is idempotent (no double-bake)
        part.BakeInitialBlendShapes();
        Assert.Equal(1.5f - 0.008f, part.Vertices[0].Position.Y, 4);

        // Remaining flex delta is (100 - 40)/100 = 0.60x
        var (remPos, remNrm) = part.BlendShapes[0].ComputeRemainingFlexDeltas();
        Assert.Equal(-0.012f, remPos[0].Y, 4);
        Assert.Equal(0.12f, remNrm[0].Y, 4);
    }

    [Fact]
    public void V3Constraints_ReparentInPipeline_AndFollowInSourcePoseEvaluator()
    {
        var scene = BuildMinimalHumanoidScene(out int hips, out int spine, out int head);
        // Add an accessory bone parented to Hips, but driven by a Parent constraint targeting Head!
        int ribbonIdx = AddBone(scene, "Headband_Constrained", hips, new Vector3(0f, 1.62f, 0.05f), HumanoidBone.None);
        var parentConstraint = new BoneConstraintSpec
        {
            Type = BoneConstraintType.Parent,
            TargetBoneIndex = ribbonIdx,
            GlobalWeight = 1.0f,
            AffectsPositionX = true,
            AffectsPositionY = true,
            AffectsPositionZ = true,
            AffectsRotationX = true,
            AffectsRotationY = true,
            AffectsRotationZ = true
        };
        parentConstraint.Sources.Add(new BoneConstraintSourceSpec(head, 1.0f));
        scene.Constraints.Add(parentConstraint);

        // Add a rotation-constrained neck charm
        int rotHelperIdx = AddBone(scene, "NeckCharm_RotConstrained", spine, new Vector3(0f, 1.40f, 0.06f), HumanoidBone.None);
        var rotConstraint = new BoneConstraintSpec
        {
            Type = BoneConstraintType.Rotation,
            TargetBoneIndex = rotHelperIdx,
            GlobalWeight = 1.0f,
            AffectsRotationX = true,
            AffectsRotationY = true,
            AffectsRotationZ = true
        };
        rotConstraint.Sources.Add(new BoneConstraintSourceSpec(head, 1.0f));
        scene.Constraints.Add(rotConstraint);

        var mesh = new AvatarMeshPart { Name = "Body", DefaultActive = true };
        AddQuadOnBone(mesh, head, new Vector3(0f, 1.60f, 0.05f), 0.04f);
        AddQuadOnBone(mesh, ribbonIdx, new Vector3(0f, 1.62f, 0.05f), 0.02f);
        AddQuadOnBone(mesh, rotHelperIdx, new Vector3(0f, 1.40f, 0.06f), 0.02f);
        mesh.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = mesh.Vertices.Count });
        scene.MeshParts.Add(mesh);

        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false
        });

        var headCore = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_Head1");
        var headband = retargeted.ProportionSkeleton.Single(b => b.Name == "Headband_Constrained");
        Assert.Equal(headCore.Id, headband.ParentId);

        // Pose evaluation: rotate Head by 45 deg yaw and verify Rotation-constrained NeckCharm rotates with Head
        var pose = new Dictionary<string, SourceBonePose>(StringComparer.OrdinalIgnoreCase);
        foreach (var rb in retargeted.ReferenceSkeleton)
        {
            Quaternion q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(SourceMath.ExtractRotationMatrix(rb.LocalMatrix)));
            pose[rb.Name] = new SourceBonePose(rb.LocalPosition, q);
        }
        var restEval = SourcePoseEvaluator.EvaluatePose(retargeted, pose, "rest", enableProportionTrick: true);

        var headRef = retargeted.ReferenceSkeleton.Single(b => b.Name == "ValveBiped.Bip01_Head1");
        Quaternion qTurn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4f);
        pose[headRef.Name] = new SourceBonePose(headRef.LocalPosition, Quaternion.Normalize(qTurn * pose[headRef.Name].LocalRotation));
        var turnedEval = SourcePoseEvaluator.EvaluatePose(retargeted, pose, "turned", enableProportionTrick: true);

        Assert.True(turnedEval.WorldByBoneName.TryGetValue("NeckCharm_RotConstrained", out var charmTurned));
        Assert.True(restEval.WorldByBoneName.TryGetValue("NeckCharm_RotConstrained", out var charmRest));
        Vector3 xRest = Vector3.Normalize(new Vector3(charmRest.M11, charmRest.M12, charmRest.M13));
        Vector3 xTurned = Vector3.Normalize(new Vector3(charmTurned.M11, charmTurned.M12, charmTurned.M13));
        Assert.True(Vector3.Dot(xRest, xTurned) < 0.90f,
            $"Expected rotation-constrained bone to follow Head rotation, dot={Vector3.Dot(xRest, xTurned):F3}");
    }

    [Fact]
    public void AtomicJiggleGroupAllocation_SkirtRingAdmittedOrExcludedAtomically()
    {
        var scene = BuildMinimalHumanoidScene(out int hips, out _, out int head);
        var mesh = new AvatarMeshPart { Name = "Body", DefaultActive = true };

        // 1) Two hair chains (4 bones total) with high vertex count so they take priority
        for (int i = 0; i < 4; i++)
        {
            int h = AddBone(scene, $"Hair_Back_{i}", head, new Vector3(-0.06f + i * 0.04f, 1.48f, -0.08f), HumanoidBone.None, isSpring: true);
            for (int q = 0; q < 8; q++)
                AddQuadOnBone(mesh, h, new Vector3(-0.06f + i * 0.04f, 1.45f, -0.08f), 0.02f);
        }

        // 2) An 8-bone skirt ring around Hips with fewer vertices than Hair
        for (int i = 0; i < 8; i++)
        {
            float angle = i * (2f * MathF.PI / 8f);
            Vector3 p = new(MathF.Sin(angle) * 0.14f, 0.80f, MathF.Cos(angle) * 0.14f);
            int s = AddBone(scene, $"SkirtRing_{i:D2}", hips, p, HumanoidBone.None, isSpring: true);
            AddQuadOnBone(mesh, s, p - new Vector3(0f, 0.10f, 0f), 0.03f);
        }
        mesh.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = mesh.Vertices.Count });
        scene.MeshParts.Add(mesh);

        // Budget of 6: fits Hair (4), leaves 2 slots which CANNOT fit the 8-bone SkirtRing atomically -> 0 skirt bones active!
        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            EnableJiggleBones = true,
            MaxJiggleBoneCount = 6
        });

        int activeSkirt = retargeted.ProportionSkeleton.Count(b => b.Name.StartsWith("SkirtRing_") && b.IsJiggleBone);
        Assert.True(activeSkirt == 0 || activeSkirt == 8,
            $"SkirtRing must be allocated atomically (0 or 8), never partially cut (got {activeSkirt}).");
        Assert.Equal(0, activeSkirt);
    }

    [Fact]
    public void FootGrounding_ExcludesAntiCullingStrayVertexBelowFeet()
    {
        var scene = BuildMinimalHumanoidScene(out _, out _, out int head);
        int lFoot = scene.Bones.FindIndex(b => b.HumanoidRole == HumanoidBone.LeftFoot);
        int rFoot = scene.Bones.FindIndex(b => b.HumanoidRole == HumanoidBone.RightFoot);

        var body = new AvatarMeshPart { Name = "Body", DefaultActive = true };
        AddQuadOnBone(body, lFoot, new Vector3(0.09f, 0.02f, 0f), 0.02f);
        AddQuadOnBone(body, rFoot, new Vector3(-0.09f, 0.02f, 0f), 0.02f);
        AddQuadOnBone(body, head, new Vector3(0f, 1.62f, 0f), 0.04f);
        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = body.Vertices.Count });
        scene.MeshParts.Add(body);

        // AntiCulling dummy mesh extending way below floor at Y = -2.0m
        var antiCull = new AvatarMeshPart { Name = "AntiCulling_BoundsBox", DefaultActive = true };
        AddQuadOnBone(antiCull, head, new Vector3(0f, -2.0f, 0f), 0.05f);
        antiCull.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = antiCull.Vertices.Count });
        scene.MeshParts.Add(antiCull);

        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false
        });

        var retargetedBody = retargeted.MeshParts.Single(p => p.Name == "Body");
        float minFootZ = retargetedBody.Vertices.Min(v => v.Position.Z);
        Assert.InRange(minFootZ, -1.5f, 1.5f); // Foot grounded near Z=0, NOT pushed +78" skyward by AntiCulling!
    }

    [Fact]
    public void VpkWriter_SkipsJunkAndHiddenFiles_AndDeduplicatesCaseInsensitivePaths()
    {
        using var ms = new MemoryStream();
        var entries = new[]
        {
            new VpkWriter.VpkFileEntry("addoninfo.txt", Encoding.UTF8.GetBytes("v1")),
            new VpkWriter.VpkFileEntry("AddonInfo.TXT", Encoding.UTF8.GetBytes("v2_dup")),
            new VpkWriter.VpkFileEntry(".DS_Store", [1, 2, 3]),
            new VpkWriter.VpkFileEntry("materials/.hidden_temp.vtf", [4, 5]),
            new VpkWriter.VpkFileEntry("__MACOSX/models/foo.mdl", [6, 7]),
            new VpkWriter.VpkFileEntry("materials/Thumbs.db", [8, 9]),
            new VpkWriter.VpkFileEntry("materials/body.vmt", Encoding.UTF8.GetBytes("ok"))
        };
        VpkWriter.WriteToStream(entries, ms);
        byte[] bytes = ms.ToArray();
        string rawAscii = Encoding.ASCII.GetString(bytes);

        Assert.DoesNotContain("ds_store", rawAscii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("thumbs", rawAscii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("macosx", rawAscii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hidden_temp", rawAscii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("v2_dup", rawAscii, StringComparison.Ordinal);
        Assert.Contains("addoninfo", rawAscii, StringComparison.Ordinal);
        Assert.Contains("body", rawAscii, StringComparison.Ordinal);
    }

    [Fact]
    public void DxtEncoder_RoundedRgb565AndPcaEndpoints_AccuratelyEncodeTwoColorAndGradientBlocks()
    {
        // Pure white 4x4 block must round to exact 0xFFFF in RGB565
        byte[] white = new byte[4 * 4 * 4];
        Array.Fill(white, (byte)255);
        byte[] dxt1White = DxtEncoder.EncodeDxt1(white, 4, 4);
        ushort c0White = BitConverter.ToUInt16(dxt1White, 0);
        Assert.Equal((ushort)0xFFFF, c0White);

        // High-contrast red-to-cyan 2-color block (PCA axis separates endpoints cleanly without 1/16 clipping)
        byte[] twoColor = new byte[4 * 4 * 4];
        for (int i = 0; i < 16; i++)
        {
            bool red = (i & 1) == 0;
            twoColor[i * 4 + 0] = red ? (byte)255 : (byte)0;
            twoColor[i * 4 + 1] = red ? (byte)0 : (byte)255;
            twoColor[i * 4 + 2] = red ? (byte)0 : (byte)255;
            twoColor[i * 4 + 3] = 255;
        }
        byte[] dxt1Two = DxtEncoder.EncodeDxt1(twoColor, 4, 4);
        ushort tc0 = BitConverter.ToUInt16(dxt1Two, 0);
        ushort tc1 = BitConverter.ToUInt16(dxt1Two, 2);
        // Pure red = 0xF800, pure cyan = 0x07FF
        Assert.Equal((ushort)0xF800, tc0);
        Assert.Equal((ushort)0x07FF, tc1);
    }

    [Fact]
    public void ManikinBakedImporter_ReadsThumbnailPngIntoAvatarScene()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_thumb_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string zipPath = Path.Combine(tmpDir, "avatar.manikin.zip");
            byte[] png = BakedBundleAndMaterialTests.CreateTinyValidPng(200, 150, 100, 255);
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                using (var sw = new StreamWriter(zip.CreateEntry("manifest.json").Open(), Encoding.UTF8))
                {
                    sw.Write("""{"format":"manikin-baked","version":3,"avatarName":"ThumbTest","bones":[],"materials":[],"meshes":[]}""");
                }
                using (var ts = zip.CreateEntry("thumbnail.png").Open())
                {
                    ts.Write(png, 0, png.Length);
                }
            }

            var scene = new ManikinBakedImporter().Import(zipPath);
            Assert.NotNull(scene.ThumbnailImageBytes);
            Assert.Equal(png, scene.ThumbnailImageBytes);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static AvatarScene BuildMinimalHumanoidScene(out int hipsIdx, out int spineIdx, out int headIdx)
    {
        var scene = new AvatarScene { Name = "V10Stage1Test" };
        scene.Materials.Add(new AvatarMaterial { Index = 0, Name = "Body", BaseColor = Vector4.One });

        hipsIdx = AddBone(scene, "Hips", -1, new Vector3(0f, 0.90f, 0f), HumanoidBone.Hips);
        spineIdx = AddBone(scene, "Spine", hipsIdx, new Vector3(0f, 1.05f, 0f), HumanoidBone.Spine);
        int chest = AddBone(scene, "Chest", spineIdx, new Vector3(0f, 1.25f, 0f), HumanoidBone.Chest);
        int neck = AddBone(scene, "Neck", chest, new Vector3(0f, 1.44f, 0f), HumanoidBone.Neck);
        headIdx = AddBone(scene, "Head", neck, new Vector3(0f, 1.56f, 0f), HumanoidBone.Head);

        int lArm = AddBone(scene, "LeftUpperArm", chest, new Vector3(0.16f, 1.38f, 0f), HumanoidBone.LeftUpperArm);
        int lFore = AddBone(scene, "LeftLowerArm", lArm, new Vector3(0.40f, 1.38f, 0f), HumanoidBone.LeftLowerArm);
        AddBone(scene, "LeftHand", lFore, new Vector3(0.62f, 1.38f, 0f), HumanoidBone.LeftHand);

        int rArm = AddBone(scene, "RightUpperArm", chest, new Vector3(-0.16f, 1.38f, 0f), HumanoidBone.RightUpperArm);
        int rFore = AddBone(scene, "RightLowerArm", rArm, new Vector3(-0.40f, 1.38f, 0f), HumanoidBone.RightLowerArm);
        AddBone(scene, "RightHand", rFore, new Vector3(-0.62f, 1.38f, 0f), HumanoidBone.RightHand);

        int lLeg = AddBone(scene, "LeftUpperLeg", hipsIdx, new Vector3(0.09f, 0.85f, 0f), HumanoidBone.LeftUpperLeg);
        int lKnee = AddBone(scene, "LeftLowerLeg", lLeg, new Vector3(0.09f, 0.45f, 0f), HumanoidBone.LeftLowerLeg);
        AddBone(scene, "LeftFoot", lKnee, new Vector3(0.09f, 0.05f, 0f), HumanoidBone.LeftFoot);

        int rLeg = AddBone(scene, "RightUpperLeg", hipsIdx, new Vector3(-0.09f, 0.85f, 0f), HumanoidBone.RightUpperLeg);
        int rKnee = AddBone(scene, "RightLowerLeg", rLeg, new Vector3(-0.09f, 0.45f, 0f), HumanoidBone.RightLowerLeg);
        AddBone(scene, "RightFoot", rKnee, new Vector3(-0.09f, 0.05f, 0f), HumanoidBone.RightFoot);

        return scene;
    }

    private static int AddBone(AvatarScene scene, string name, int parentIndex, Vector3 worldPos, HumanoidBone role, bool isSpring = false)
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

    private static void AddQuadOnBone(AvatarMeshPart part, int boneIdx, Vector3 center, float halfSize)
    {
        var bw = BoneWeight4.Single(boneIdx);
        var v0 = new AvatarVertex { Position = center + new Vector3(-halfSize, -halfSize, 0f), Normal = Vector3.UnitZ, Weights = bw };
        var v1 = new AvatarVertex { Position = center + new Vector3(halfSize, -halfSize, 0f), Normal = Vector3.UnitZ, Weights = bw };
        var v2 = new AvatarVertex { Position = center + new Vector3(halfSize, halfSize, 0f), Normal = Vector3.UnitZ, Weights = bw };
        var v3 = new AvatarVertex { Position = center + new Vector3(-halfSize, halfSize, 0f), Normal = Vector3.UnitZ, Weights = bw };
        part.Vertices.Add(v0);
        part.Vertices.Add(v1);
        part.Vertices.Add(v2);
        part.Vertices.Add(v0);
        part.Vertices.Add(v2);
        part.Vertices.Add(v3);
    }
}
