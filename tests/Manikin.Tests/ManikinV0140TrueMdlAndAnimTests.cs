using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Manikin.Core.Compiler;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Xunit;

namespace Manikin.Tests;

public sealed class ManikinV0140TrueMdlAndAnimTests
{
    private static string ResolveDevSubPath(params string[] relativeParts)
    {
        string? devDir = Environment.GetEnvironmentVariable("MANIKIN_DEV_L4D2_ASSETS_DIR");
        if (string.IsNullOrWhiteSpace(devDir))
            return string.Empty;
        return Path.Combine([devDir, .. relativeParts]);
    }

    private static string OfficialL4d2Dir => ResolveDevSubPath("l4d2", "vrc2l4d2", "source", "official");
    private static string RealCompiledZoeyVpk => ResolveDevSubPath("l4d2", "vrc2l4d2", "release", "rin_plum_zoey.vpk");
    private static string RealCompiledMaterialsVpk => ResolveDevSubPath("l4d2", "vrc2l4d2", "release", "rin_plum_materials.vpk");

    [Fact]
    public void SourceAnimationCatalog_EnumeratesOfficialTeenangstSequences_AndCuratedPresets()
    {
        if (!Directory.Exists(OfficialL4d2Dir))
            return;

        var lib = SourceAnimationCatalog.GetLibrary("teenangst", OfficialL4d2Dir);

        Assert.Equal("teenangst", lib.ResolvedSurvivorSet);
        Assert.True(lib.Sequences.Count >= 844, $"Expected >= 844 official sequences, got {lib.Sequences.Count}");

        // Verify Chinese/English search filtering
        var crouchHits = SourceAnimationCatalog.FilterSequences(lib, "crouch");
        Assert.NotEmpty(crouchHits);
        var cnCrouchHits = SourceAnimationCatalog.FilterSequences(lib, "蹲");
        Assert.NotEmpty(cnCrouchHits);
        var incapHits = SourceAnimationCatalog.FilterSequences(lib, "incap", "倒地/挂边/受控");
        Assert.NotEmpty(incapHits);

        // Verify curated presets resolve to real sequences
        int resolvedCurated = 0;
        foreach (var preset in SourceAnimationCatalog.CuratedPresets)
        {
            if (preset.IsBindPose) continue;
            var entry = SourceAnimationCatalog.ResolvePresetSequence(lib, preset);
            if (entry is not null)
                resolvedCurated++;
        }
        Assert.True(resolvedCurated >= 9, $"Expected at least 9 curated presets resolved, got {resolvedCurated}");
    }

    [Fact]
    public void SourceAnimationCatalog_SamplesMoveYaw_BodyPitch_HealSelf_Incap_AndDeltaWithBasePose()
    {
        if (!Directory.Exists(OfficialL4d2Dir))
            return;

        // 1. Run_Rifle move_yaw blending: forward (0 deg) vs strafe right (+90 deg) vs backward (180 deg)
        var runForward = SourceAnimationCatalog.SampleSequencePose(
            "teenangst", "Run_Rifle", normalizedTime: 0.35f, moveYawDeg: 0f, bodyPitchDeg: 0f, bodyYawDeg: 0f, OfficialL4d2Dir, out var runInfo);
        var runRight = SourceAnimationCatalog.SampleSequencePose(
            "teenangst", "Run_Rifle", normalizedTime: 0.35f, moveYawDeg: 90f, bodyPitchDeg: 0f, bodyYawDeg: 0f, OfficialL4d2Dir, out _);
        var runBack = SourceAnimationCatalog.SampleSequencePose(
            "teenangst", "Run_Rifle", normalizedTime: 0.35f, moveYawDeg: 180f, bodyPitchDeg: 0f, bodyYawDeg: 0f, OfficialL4d2Dir, out _);

        Assert.NotNull(runForward);
        Assert.NotNull(runRight);
        Assert.NotNull(runBack);
        Assert.True(runInfo.FrameCount > 1);
        AssertPoseFinite(runForward!);
        AssertPoseFinite(runRight!);
        AssertPoseFinite(runBack!);

        float diffForwardRight = MeasurePoseDifference(runForward!, runRight!);
        float diffForwardBack = MeasurePoseDifference(runForward!, runBack!);
        Assert.True(diffForwardRight > 0.01f, $"Expected Run_Rifle move_yaw 0° vs 90° to differ, diff={diffForwardRight}");
        Assert.True(diffForwardBack > 0.01f, $"Expected Run_Rifle move_yaw 0° vs 180° to differ, diff={diffForwardBack}");

        // 2. body_pitch aim blending (-45° vs +45°)
        var aimUp = SourceAnimationCatalog.SampleSequencePose(
            "teenangst", "Idle_Standing_Rifle", normalizedTime: 0.2f, moveYawDeg: 0f, bodyPitchDeg: -45f, bodyYawDeg: 0f, OfficialL4d2Dir, out _);
        var aimDown = SourceAnimationCatalog.SampleSequencePose(
            "teenangst", "Idle_Standing_Rifle", normalizedTime: 0.2f, moveYawDeg: 0f, bodyPitchDeg: 45f, bodyYawDeg: 0f, OfficialL4d2Dir, out _);

        Assert.NotNull(aimUp);
        Assert.NotNull(aimDown);
        AssertPoseFinite(aimUp!);
        AssertPoseFinite(aimDown!);
        float aimDiff = MeasurePoseDifference(aimUp!, aimDown!);
        Assert.True(aimDiff > 0.01f, $"Expected body_pitch -45° vs +45° to differ via AimMatrix overlay, diff={aimDiff}");

        // 3. Heal_Self & Incap sampling
        var healPose = SourceAnimationCatalog.SampleSequencePose(
            "teenangst", "Heal_Self_Standing", normalizedTime: 0.5f, moveYawDeg: 0f, bodyPitchDeg: 0f, bodyYawDeg: 0f, OfficialL4d2Dir, out var healInfo);
        Assert.NotNull(healPose);
        AssertPoseFinite(healPose!);
        Assert.Equal(SourceRecommendedWeapon.Medkit, healInfo.RecommendedWeapon);

        var incapPose = SourceAnimationCatalog.SampleSequencePose(
            "teenangst", "Idle_Incap_Pistol", normalizedTime: 0.5f, moveYawDeg: 0f, bodyPitchDeg: 0f, bodyYawDeg: 0f, OfficialL4d2Dir, out _);
        Assert.NotNull(incapPose);
        AssertPoseFinite(incapPose!);

        // 4. Delta / Gesture sequence automatically pads a standing base pose (no T-Pose lower body)
        var lib = SourceAnimationCatalog.GetLibrary("teenangst", OfficialL4d2Dir);
        var deltaEntry = lib.Sequences.FirstOrDefault(s => s.IsDelta);
        Assert.NotNull(deltaEntry);
        var deltaSample = SourceAnimationCatalog.SampleSequencePose(
            "teenangst", deltaEntry!.Name, normalizedTime: 0.4f, moveYawDeg: 0f, bodyPitchDeg: 15f, bodyYawDeg: 0f, OfficialL4d2Dir, out var deltaInfo);
        Assert.NotNull(deltaSample);
        Assert.True(deltaInfo.IsDeltaWithBaseOverlay);
        AssertPoseFinite(deltaSample!);
        Assert.True(deltaSample!.Count >= 30);
    }

    [Fact]
    public void SourceAnimationCatalog_GracefullySkipsBrokenOrMissingChunkVpk()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"manikin_broken_vpk_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "left4dead2"));
        try
        {
            // Write a minimal truncated/corrupt pak01_dir.vpk without _000.vpk
            File.WriteAllBytes(Path.Combine(tempDir, "left4dead2", "pak01_dir.vpk"), [0x34, 0x12, 0xAA, 0x55, 0x02, 0x00, 0x00, 0x00]);
            var lib = SourceAnimationCatalog.GetLibrary("coach", tempDir);
            Assert.NotNull(lib);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CompiledCharacterVpkLoader_LoadsRealCompiledZoeyVpk_WithVtfLbsQuatInterpAndJiggle()
    {
        if (!File.Exists(RealCompiledZoeyVpk))
            return;

        string? matVpk = File.Exists(RealCompiledMaterialsVpk) ? RealCompiledMaterialsVpk : null;
        AvatarPreviewData preview = AvatarPreviewSession.LoadCompiledVpkPreview(
            RealCompiledZoeyVpk,
            mdlRelativePath: null,
            externalMaterialsVpkPath: matVpk);

        Assert.True(preview.IsCompiledMdlPreview);
        Assert.True(preview.UseLinearBlendSkinning);
        Assert.NotEmpty(preview.Parts);
        Assert.True(preview.TotalTriangles > 1000, $"Expected > 1000 triangles, got {preview.TotalTriangles}");
        Assert.NotNull(preview.RetargetedModel);
        Assert.NotEmpty(preview.Bones);
        Assert.NotEmpty(preview.Materials);

        // Verify VTF DXT decoded RGBA textures
        int decodedTexCount = preview.Materials.Count(m =>
            m.DecodedRgbaBytes is { Length: > 0 }
            && m.TextureWidth > 0
            && m.TextureHeight > 0
            && m.DecodedRgbaBytes.Length == m.TextureWidth * m.TextureHeight * 4);
        Assert.True(decodedTexCount > 0, "Expected at least one VTF material decoded to RGBA8888");

        // Verify 3-bone weights in RetargetedModel
        var retargeted = preview.RetargetedModel!;
        int totalVerts = 0;
        int multiWeightVerts = 0;
        int boneCount = retargeted.ProportionSkeleton.Count;
        foreach (var part in retargeted.MeshParts)
        {
            foreach (var v in part.Vertices)
            {
                totalVerts++;
                Assert.InRange(v.Bone0, 0, boneCount - 1);
                if (v.LinkCount >= 2 && v.Weight1 > 1e-4f)
                {
                    multiWeightVerts++;
                    Assert.InRange(v.Bone1, 0, boneCount - 1);
                }
                if (v.LinkCount >= 3 && v.Weight2 > 1e-4f)
                {
                    Assert.InRange(v.Bone2, 0, boneCount - 1);
                }
                float wSum = v.Weight0 + (v.LinkCount >= 2 ? v.Weight1 : 0f) + (v.LinkCount >= 3 ? v.Weight2 : 0f);
                Assert.InRange(wSum, 0.95f, 1.05f);
            }
        }
        Assert.True(totalVerts > 1000);
        Assert.True(multiWeightVerts > 0, "Expected multi-bone skinned vertices from compiled VVD");

        // Evaluate pose with QuatInterp + JiggleBone stepping + 3-weight LBS skinning
        IReadOnlyDictionary<string, SourceBonePose> animPose = Directory.Exists(OfficialL4d2Dir)
            ? (SourceAnimationCatalog.SampleSequencePose("teenangst", "Run_Rifle", 0.25f, 30f, -15f, 0f, OfficialL4d2Dir, out _)
                ?? BuiltinPoseLibrary.GetPose(PreviewPoseKind.Rifle)!)
            : BuiltinPoseLibrary.GetPose(PreviewPoseKind.Rifle)!;

        var jiggleSim = new SourceJiggleBoneSimulator();
        EvaluatedSkeletonPose pose1 = SourcePoseEvaluator.EvaluatePose(
            retargeted,
            animPose,
            sequenceName: "Run_Rifle",
            enableProportionTrick: true,
            jiggleSimulator: jiggleSim,
            deltaTimeSeconds: 1f / 60f);

        EvaluatedSkeletonPose pose2 = SourcePoseEvaluator.EvaluatePose(
            retargeted,
            animPose,
            sequenceName: "Run_Rifle",
            enableProportionTrick: true,
            jiggleSimulator: jiggleSim,
            deltaTimeSeconds: 1f / 60f);

        Assert.Equal(boneCount, pose2.BoneSkinMatrices.Length);

        // Verify SkinVertexLbs & unified SkinVertex(..., useLbs: true) produce valid finite results
        int sampleStep = Math.Max(1, retargeted.MeshParts[0].Vertices.Count / 200);
        for (int i = 0; i < retargeted.MeshParts[0].Vertices.Count; i += sampleStep)
        {
            var v = retargeted.MeshParts[0].Vertices[i];
            var (posLbs, normLbs) = SourcePoseEvaluator.SkinVertex(v, pose2, useLbs: true);
            Assert.True(float.IsFinite(posLbs.X) && float.IsFinite(posLbs.Y) && float.IsFinite(posLbs.Z));
            Assert.True(float.IsFinite(normLbs.X) && float.IsFinite(normLbs.Y) && float.IsFinite(normLbs.Z));
            float nLen = normLbs.Length();
            Assert.InRange(nLen, 0.9f, 1.1f);
        }

        // Verify procedural bones (QuatInterp / Jiggle) if present in compiled MDL are finite
        for (int i = 0; i < pose1.BoneWorldMatrices.Length; i++)
        {
            var t = pose2.BoneWorldMatrices[i].Translation;
            Assert.True(float.IsFinite(t.X) && float.IsFinite(t.Y) && float.IsFinite(t.Z));
        }
    }

    [Fact]
    public void SourceVtfReader_DecodesSyntheticDxt1Dxt5AndBgra8888_ToExactRgba()
    {
        // 1. BGRA8888 4x4: solid [B=20, G=120, R=240, A=180] -> RGBA [240, 120, 20, 180]
        byte[] bgraPayload = new byte[4 * 4 * 4];
        for (int i = 0; i < bgraPayload.Length; i += 4)
        {
            bgraPayload[i + 0] = 20;
            bgraPayload[i + 1] = 120;
            bgraPayload[i + 2] = 240;
            bgraPayload[i + 3] = 180;
        }
        var bgraDecoded = SourceVtfReader.Decode(BuildSyntheticVtf72(4, 4, SourceVtfFormat.Bgra8888, bgraPayload));
        Assert.Equal(4, bgraDecoded.Width);
        Assert.Equal(4, bgraDecoded.Height);
        Assert.Equal(64, bgraDecoded.RgbaBytes.Length);
        for (int i = 0; i < bgraDecoded.RgbaBytes.Length; i += 4)
        {
            Assert.Equal(240, bgraDecoded.RgbaBytes[i + 0]);
            Assert.Equal(120, bgraDecoded.RgbaBytes[i + 1]);
            Assert.Equal(20, bgraDecoded.RgbaBytes[i + 2]);
            Assert.Equal(180, bgraDecoded.RgbaBytes[i + 3]);
        }

        // 2. DXT1 4x4: pure red RGB565 (0xF800) in c0 & c1, selector 0 -> RGBA [255, 0, 0, 255]
        byte[] dxt1Payload = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(dxt1Payload.AsSpan(0, 2), 0xF800);
        BinaryPrimitives.WriteUInt16LittleEndian(dxt1Payload.AsSpan(2, 2), 0xF800);
        BinaryPrimitives.WriteUInt32LittleEndian(dxt1Payload.AsSpan(4, 4), 0u);
        var dxt1Decoded = SourceVtfReader.Decode(BuildSyntheticVtf72(4, 4, SourceVtfFormat.Dxt1, dxt1Payload));
        Assert.Equal(64, dxt1Decoded.RgbaBytes.Length);
        for (int i = 0; i < dxt1Decoded.RgbaBytes.Length; i += 4)
        {
            Assert.Equal(255, dxt1Decoded.RgbaBytes[i + 0]);
            Assert.Equal(0, dxt1Decoded.RgbaBytes[i + 1]);
            Assert.Equal(0, dxt1Decoded.RgbaBytes[i + 2]);
            Assert.Equal(255, dxt1Decoded.RgbaBytes[i + 3]);
        }

        // 3. DXT5 4x4: alpha0=200, alpha1=200, alphaIdx=0, pure red c0=0xF800, c1=0xF800 -> RGBA [255, 0, 0, 200]
        byte[] dxt5Payload = new byte[16];
        dxt5Payload[0] = 200;
        dxt5Payload[1] = 200;
        // bytes 2..7 = 0 (all 16 pixels select alpha0 = 200)
        BinaryPrimitives.WriteUInt16LittleEndian(dxt5Payload.AsSpan(8, 2), 0xF800);
        BinaryPrimitives.WriteUInt16LittleEndian(dxt5Payload.AsSpan(10, 2), 0xF800);
        BinaryPrimitives.WriteUInt32LittleEndian(dxt5Payload.AsSpan(12, 4), 0u);
        var dxt5Decoded = SourceVtfReader.Decode(BuildSyntheticVtf72(4, 4, SourceVtfFormat.Dxt5, dxt5Payload));
        Assert.Equal(64, dxt5Decoded.RgbaBytes.Length);
        for (int i = 0; i < dxt5Decoded.RgbaBytes.Length; i += 4)
        {
            Assert.Equal(255, dxt5Decoded.RgbaBytes[i + 0]);
            Assert.Equal(0, dxt5Decoded.RgbaBytes[i + 1]);
            Assert.Equal(0, dxt5Decoded.RgbaBytes[i + 2]);
            Assert.Equal(200, dxt5Decoded.RgbaBytes[i + 3]);
        }
    }

    [Fact]
    public void CompiledCharacterVpkLoader_MultiMaterialSubmodelBodygroups_AndWarmFaceSkinVtf()
    {
        if (!File.Exists(RealCompiledZoeyVpk))
            return;

        string? matVpk = File.Exists(RealCompiledMaterialsVpk) ? RealCompiledMaterialsVpk : null;
        AvatarPreviewData preview = AvatarPreviewSession.LoadCompiledVpkPreview(
            RealCompiledZoeyVpk,
            mdlRelativePath: null,
            externalMaterialsVpkPath: matVpk);

        var retargeted = preview.RetargetedModel!;
        Assert.NotEmpty(retargeted.MeshParts);

        // 1. BodyPartIndex / SubModelIndex / DefaultActive are cleanly populated for every part
        foreach (var part in retargeted.MeshParts)
        {
            Assert.True(part.BodyPartIndex >= 0, $"Part '{part.Name}' has invalid BodyPartIndex {part.BodyPartIndex}");
            Assert.True(part.SubModelIndex >= 0, $"Part '{part.Name}' has invalid SubModelIndex {part.SubModelIndex}");
            Assert.Equal(part.SubModelIndex == 0, part.DefaultActive);
        }

        // 2. Multi-material submodel (e.g. head_flex or multi-mesh body part) has distinct non-zero vertex ranges
        //    and non-identical geometry across its submeshes (regression guard for mstudiomesh_t +8/+12/+16/+20 offsets).
        var multiMeshParts = retargeted.MeshParts.Where(p => p.SubMeshes.Count >= 2).ToList();
        Assert.NotEmpty(multiMeshParts);

        bool foundDistinctMultiMesh = false;
        foreach (var part in multiMeshParts)
        {
            var centroids = new List<Vector3>();
            int prevEnd = 0;
            foreach (var sm in part.SubMeshes)
            {
                Assert.True(sm.VertexCount > 0);
                Assert.True(sm.StartVertex >= prevEnd, $"Overlapping SubMesh vertex ranges in '{part.Name}'");
                prevEnd = sm.StartVertex + sm.VertexCount;

                Vector3 sum = Vector3.Zero;
                for (int i = sm.StartVertex; i < sm.StartVertex + sm.VertexCount; i++)
                    sum += part.Vertices[i].Position;
                centroids.Add(sum / sm.VertexCount);
            }

            if (part.SubMeshes.Any(sm => sm.StartVertex > 0) &&
                centroids.Count >= 2 &&
                Vector3.Distance(centroids[0], centroids[1]) > 1e-3f)
            {
                foundDistinctMultiMesh = true;
            }
        }
        Assert.True(foundDistinctMultiMesh, "Expected at least one multi-material submodel with distinct non-zero vertex ranges and geometry");

        // 3. Face / skin VTF decodes with warm skin channels (R > G and R > B; guards against BGRA/RGBA channel swap)
        var faceMat = preview.Materials.FirstOrDefault(m =>
            m.DecodedRgbaBytes is { Length: > 0 } &&
            (m.Name.Contains("face", StringComparison.OrdinalIgnoreCase) ||
             m.Name.Contains("skin", StringComparison.OrdinalIgnoreCase) ||
             m.Name.Contains("head", StringComparison.OrdinalIgnoreCase)));
        Assert.NotNull(faceMat);

        byte[] rgba = faceMat!.DecodedRgbaBytes!;
        long sumR = 0, sumG = 0, sumB = 0, visibleCount = 0;
        for (int i = 0; i + 3 < rgba.Length; i += 4)
        {
            if (rgba[i + 3] < 128) continue;
            sumR += rgba[i + 0];
            sumG += rgba[i + 1];
            sumB += rgba[i + 2];
            visibleCount++;
        }
        Assert.True(visibleCount > 0, $"Face material '{faceMat.Name}' had no opaque pixels");
        double avgR = (double)sumR / visibleCount;
        double avgG = (double)sumG / visibleCount;
        double avgB = (double)sumB / visibleCount;
        Assert.True(avgR > avgG && avgR > avgB,
            $"Expected warm face skin channels (R > G and R > B) for '{faceMat.Name}', got R={avgR:F1}, G={avgG:F1}, B={avgB:F1}");
    }

    [Fact]
    public void CompiledCharacterVpkLoader_EmitsOutwardCcwWinding_MatchingVertexNormals()
    {
        // 1. Synthetic Source D3D9 CW .mdl + .vvd + .dx90.vtx (triangle list) -> must emit outward CCW triangles
        var (mdl, vvd, vtx) = BuildSyntheticCwSourceMesh();
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_ccw_char_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tmpDir, "models", "survivors"));
        try
        {
            string stem = Path.Combine(tmpDir, "models", "survivors", "survivor_gambler");
            File.WriteAllBytes(stem + ".mdl", mdl);
            File.WriteAllBytes(stem + ".vvd", vvd);
            File.WriteAllBytes(stem + ".dx90.vtx", vtx);

            var loaded = CompiledCharacterVpkLoader.LoadFromDirectory(tmpDir, "models/survivors/survivor_gambler.mdl");
            Assert.NotNull(loaded.RetargetedModel);
            Assert.Single(loaded.RetargetedModel!.MeshParts);
            var verts = loaded.RetargetedModel.MeshParts[0].Vertices;
            Assert.Equal(3, verts.Count);

            Vector3 faceNormal = Vector3.Cross(verts[1].Position - verts[0].Position, verts[2].Position - verts[0].Position);
            Vector3 avgNormal = Vector3.Normalize(verts[0].Normal + verts[1].Normal + verts[2].Normal);
            Assert.True(Vector3.Dot(faceNormal, avgNormal) > 0f,
                $"Expected outward CCW winding (dot > 0), got faceNormal={faceNormal}, avgNormal={avgNormal}");
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }

        // 2. Real compiled VPK check (when available on dev host)
        if (File.Exists(RealCompiledZoeyVpk))
        {
            string? matVpk = File.Exists(RealCompiledMaterialsVpk) ? RealCompiledMaterialsVpk : null;
            var loadedReal = CompiledCharacterVpkLoader.LoadFromVpk(RealCompiledZoeyVpk, null, matVpk);
            Assert.NotNull(loadedReal.RetargetedModel);
            int ccwCount = 0;
            int cwCount = 0;
            foreach (var part in loadedReal.RetargetedModel!.MeshParts)
            {
                var v = part.Vertices;
                for (int i = 0; i + 2 < v.Count; i += 3)
                {
                    Vector3 fn = Vector3.Cross(v[i + 1].Position - v[i].Position, v[i + 2].Position - v[i].Position);
                    if (fn.LengthSquared() < 1e-10f) continue;
                    Vector3 vn = v[i].Normal + v[i + 1].Normal + v[i + 2].Normal;
                    if (vn.LengthSquared() < 1e-10f) continue;
                    if (Vector3.Dot(fn, vn) > 0f) ccwCount++;
                    else cwCount++;
                }
            }
            int total = ccwCount + cwCount;
            Assert.True(total > 1000, $"Expected >1000 non-degenerate triangles, got {total}");
            double ccwRatio = (double)ccwCount / total;
            Assert.True(ccwRatio > 0.90,
                $"Expected >90% outward CCW triangles on compiled VPK, got {ccwRatio:P2} (CCW={ccwCount}, CW={cwCount})");
        }
    }

    [Fact]
    public void SourceWeaponMeshLoader_EmitsOutwardCcwWinding_MatchingVertexNormals()
    {
        var (mdl, vvd, vtx) = BuildSyntheticCwSourceMesh();
        var weaponMesh = SourceWeaponMeshLoader.Parse("synthetic_weapon", mdl, vvd, vtx);
        Assert.Equal(3, weaponMesh.TriangleVertices.Count);

        var v0 = weaponMesh.TriangleVertices[0];
        var v1 = weaponMesh.TriangleVertices[1];
        var v2 = weaponMesh.TriangleVertices[2];
        Vector3 faceNormal = Vector3.Cross(v1.Position - v0.Position, v2.Position - v0.Position);
        Vector3 avgNormal = Vector3.Normalize(v0.Normal + v1.Normal + v2.Normal);
        Assert.True(Vector3.Dot(faceNormal, avgNormal) > 0f,
            $"Expected weapon mesh outward CCW winding (dot > 0), got faceNormal={faceNormal}, avgNormal={avgNormal}");
    }

    [Fact]
    public void MainWindowXaml_BottomAnimationDrawer_UsesUniformGridAndWrappingCategoryPills()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string xamlPath = Path.Combine(repoRoot, "src", "Manikin.App", "MainWindow.xaml");
        Assert.True(File.Exists(xamlPath), $"MainWindow.xaml not found at {xamlPath}");
        string xaml = File.ReadAllText(xamlPath);

        int presetIdx = xaml.IndexOf("x:Name=\"CuratedPresetsItemsControl\"", StringComparison.Ordinal);
        Assert.True(presetIdx >= 0);
        string presetSlice = xaml.Substring(presetIdx, Math.Min(600, xaml.Length - presetIdx));
        Assert.Contains("<UniformGrid Columns=\"4\"", presetSlice, StringComparison.Ordinal);

        int catIdx = xaml.IndexOf("x:Name=\"SequenceCategoriesItemsControl\"", StringComparison.Ordinal);
        Assert.True(catIdx >= 0);
        string catSlice = xaml.Substring(catIdx, Math.Min(500, xaml.Length - catIdx));
        Assert.Contains("<WrapPanel Orientation=\"Horizontal\"", catSlice, StringComparison.Ordinal);
        Assert.DoesNotContain("<StackPanel Orientation=\"Horizontal\"", catSlice, StringComparison.Ordinal);
    }

    /// <summary>
    /// Builds a minimal valid Source v49 .mdl + .vvd + .dx90.vtx containing one triangle whose
    /// outward vertex normal is +Z and whose VTX indices (0, 1, 2) wind clockwise (CW) in RH space
    /// (matching Valve studiomdl/nekomdl D3D9 convention):
    ///   v0=(0,0,0), v1=(0,1,0), v2=(1,0,0) -> cross(v1-v0, v2-v0) = (0,0,-1) [CW].
    /// After loader CW->CCW flip (v0, v2, v1), cross(v2-v0, v1-v0) = (0,0,+1) [CCW, matches +Z normal].
    /// </summary>
    private static (byte[] Mdl, byte[] Vvd, byte[] Vtx) BuildSyntheticCwSourceMesh()
    {
        // --- Minimal MDL v49 (408-byte header + 1 bone + 1 bodypart + 1 model + 1 mesh) ---
        const int boneOff = 408;
        const int boneNameOff = boneOff + 216;
        const int bpOff = boneNameOff + 32; // mstudiobodyparts_t (16B)
        const int bpNameOff = bpOff + 16;
        const int modelOff = bpNameOff + 16; // mstudiomodel_t (148B)
        const int meshOff = modelOff + 148; // mstudiomesh_t (116B)
        byte[] mdl = new byte[meshOff + 128];

        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(0, 4), 0x54534449); // "IDST"
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(4, 4), 49);
        Encoding.ASCII.GetBytes("synthetic.mdl").CopyTo(mdl, 12);
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(76, 4), mdl.Length);
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(156, 4), 1); // bone_count
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(160, 4), boneOff);
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(232, 4), 1); // bodypart_count
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(236, 4), bpOff);

        // Bone 0 ("ValveBiped.weapon_bone")
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(boneOff + 0, 4), boneNameOff - boneOff);
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(boneOff + 4, 4), -1); // parent
        BinaryPrimitives.WriteSingleLittleEndian(mdl.AsSpan(boneOff + 56, 4), 1.0f); // quat.W = 1
        Encoding.ASCII.GetBytes("ValveBiped.weapon_bone").CopyTo(mdl, boneNameOff);

        // BodyPart 0
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(bpOff + 0, 4), bpNameOff - bpOff);
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(bpOff + 4, 4), 1); // nummodels
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(bpOff + 8, 4), 1); // base
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(bpOff + 12, 4), modelOff - bpOff);
        Encoding.ASCII.GetBytes("body").CopyTo(mdl, bpNameOff);

        // Model 0
        Encoding.ASCII.GetBytes("body.smd").CopyTo(mdl, modelOff);
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(modelOff + 72, 4), 1); // nummeshes
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(modelOff + 76, 4), meshOff - modelOff);
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(modelOff + 80, 4), 3); // numvertices

        // Mesh 0
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(meshOff + 0, 4), 0); // material
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(meshOff + 4, 4), modelOff - meshOff);
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(meshOff + 8, 4), 3); // numvertices
        BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(meshOff + 12, 4), 0); // vertexoffset

        // --- Minimal VVD v4 (64-byte header + 3 x 48-byte mstudiovertex_t) ---
        byte[] vvd = new byte[64 + 3 * 48];
        BinaryPrimitives.WriteInt32LittleEndian(vvd.AsSpan(0, 4), 0x56534449); // "IDSV"
        BinaryPrimitives.WriteInt32LittleEndian(vvd.AsSpan(4, 4), 4);
        BinaryPrimitives.WriteInt32LittleEndian(vvd.AsSpan(12, 4), 1); // numLODs
        BinaryPrimitives.WriteInt32LittleEndian(vvd.AsSpan(16, 4), 3); // numLODVertexes[0]
        BinaryPrimitives.WriteInt32LittleEndian(vvd.AsSpan(48, 4), 0); // numFixups
        BinaryPrimitives.WriteInt32LittleEndian(vvd.AsSpan(56, 4), 64); // vertexDataStart

        Vector3[] positions = [new(0f, 0f, 0f), new(0f, 1f, 0f), new(1f, 0f, 0f)];
        for (int i = 0; i < 3; i++)
        {
            int vo = 64 + i * 48;
            BinaryPrimitives.WriteSingleLittleEndian(vvd.AsSpan(vo + 0, 4), 1.0f); // weight[0]
            vvd[vo + 12] = 0; // bone[0]
            vvd[vo + 15] = 1; // numbones
            BinaryPrimitives.WriteSingleLittleEndian(vvd.AsSpan(vo + 16, 4), positions[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(vvd.AsSpan(vo + 20, 4), positions[i].Y);
            BinaryPrimitives.WriteSingleLittleEndian(vvd.AsSpan(vo + 24, 4), positions[i].Z);
            BinaryPrimitives.WriteSingleLittleEndian(vvd.AsSpan(vo + 28, 4), 0f);
            BinaryPrimitives.WriteSingleLittleEndian(vvd.AsSpan(vo + 32, 4), 0f);
            BinaryPrimitives.WriteSingleLittleEndian(vvd.AsSpan(vo + 36, 4), 1f); // +Z outward normal
        }

        // --- Minimal VTX v7 ---
        // Header (36B) -> BodyPart (8B) -> Model (8B) -> LOD (12B) -> Mesh (9B) -> StripGroup (25B) -> 3 verts (27B) -> 3 indices (6B)
        const int vtxBpOff = 36;
        const int vtxModelOff = vtxBpOff + 8;
        const int vtxLodOff = vtxModelOff + 8;
        const int vtxMeshOff = vtxLodOff + 12;
        const int vtxSgOff = vtxMeshOff + 9;
        const int vtxVertsOff = vtxSgOff + 25;
        const int vtxIdxOff = vtxVertsOff + 3 * 9;
        byte[] vtx = new byte[vtxIdxOff + 3 * 2];

        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(0, 4), 7); // version
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(28, 4), 1); // numBodyParts
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(32, 4), vtxBpOff);

        // BodyPart
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(vtxBpOff + 0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(vtxBpOff + 4, 4), vtxModelOff - vtxBpOff);

        // Model
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(vtxModelOff + 0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(vtxModelOff + 4, 4), vtxLodOff - vtxModelOff);

        // LOD
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(vtxLodOff + 0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(vtxLodOff + 4, 4), vtxMeshOff - vtxLodOff);

        // Mesh
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(vtxMeshOff + 0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(vtxMeshOff + 4, 4), vtxSgOff - vtxMeshOff);

        // StripGroup (25B)
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(vtxSgOff + 0, 4), 3); // numVerts
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(vtxSgOff + 4, 4), vtxVertsOff - vtxSgOff);
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(vtxSgOff + 8, 4), 3); // numIndices
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(vtxSgOff + 12, 4), vtxIdxOff - vtxSgOff);
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(vtxSgOff + 16, 4), 0); // numStrips
        BinaryPrimitives.WriteInt32LittleEndian(vtx.AsSpan(vtxSgOff + 20, 4), 0);

        // 3 VTX vertices (9B each, origMeshVertID at +4)
        for (ushort i = 0; i < 3; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(vtx.AsSpan(vtxVertsOff + i * 9 + 4, 2), i);
        }

        // CW indices (0, 1, 2)
        BinaryPrimitives.WriteUInt16LittleEndian(vtx.AsSpan(vtxIdxOff + 0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(vtx.AsSpan(vtxIdxOff + 2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(vtx.AsSpan(vtxIdxOff + 4, 2), 2);

        return (mdl, vvd, vtx);
    }

    private static byte[] BuildSyntheticVtf72(int width, int height, SourceVtfFormat format, byte[] mip0Payload)
    {
        const int headerSize = 64;
        byte[] buf = new byte[headerSize + mip0Payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x00465456u); // "VTF\0"
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 7u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), headerSize);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(16, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(18, 2), (ushort)height);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), 0u);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(24, 2), 1); // frames
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(26, 2), 0); // firstFrame
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(52, 4), (int)format);
        buf[56] = 1; // mipmapCount
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(57, 4), (int)SourceVtfFormat.None);
        buf[61] = 0; // lowResWidth
        buf[62] = 0; // lowResHeight
        Buffer.BlockCopy(mip0Payload, 0, buf, headerSize, mip0Payload.Length);
        return buf;
    }

    private static void AssertPoseFinite(IReadOnlyDictionary<string, SourceBonePose> pose)
    {
        Assert.NotEmpty(pose);
        foreach (var (_, bp) in pose)
        {
            Assert.True(float.IsFinite(bp.LocalPosition.X) && float.IsFinite(bp.LocalPosition.Y) && float.IsFinite(bp.LocalPosition.Z));
            Assert.True(float.IsFinite(bp.LocalRotation.X) && float.IsFinite(bp.LocalRotation.Y)
                        && float.IsFinite(bp.LocalRotation.Z) && float.IsFinite(bp.LocalRotation.W));
        }
    }

    [Fact]
    public void StudioThemeXaml_StudioFont_PrioritizesMicrosoftYaHeiUiOverSegoeUi()
    {
        string? dir = AppContext.BaseDirectory;
        string? repoRoot = null;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "src", "Manikin.App", "StudioTheme.xaml")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.NotNull(repoRoot);
        string xaml = File.ReadAllText(Path.Combine(repoRoot!, "src", "Manikin.App", "StudioTheme.xaml"));
        Assert.Contains("<FontFamily x:Key=\"StudioFont\">DengXian, Microsoft YaHei</FontFamily>", xaml, StringComparison.Ordinal);
        string mainXaml = File.ReadAllText(Path.Combine(repoRoot!, "src", "Manikin.App", "MainWindow.xaml"));
        Assert.Contains("xml:lang=\"zh-CN\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("TextOptions.TextFormattingMode=\"Display\"", mainXaml, StringComparison.Ordinal);
        string appCs = File.ReadAllText(Path.Combine(repoRoot!, "src", "Manikin.App", "App.xaml.cs"));
        Assert.Contains("FrameworkElement.LanguageProperty.OverrideMetadata", appCs, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedBridgeScript_RestrictsAvatarFallback_ToVrcAvatarDescriptorOnly()
    {
        string code = Manikin.Core.Importers.UnityAutoBakeService.LoadEmbeddedBridgeScript();
        Assert.Contains("public const int BridgeVersion = 23;", code, StringComparison.Ordinal);
        Assert.Contains("No VRChat avatar with VRCAvatarDescriptor found for request.", code, StringComparison.Ordinal);
        Assert.Contains("EditorApplication.quitting += RemoveBridgeReadyMarker;", code, StringComparison.Ordinal);
        Assert.Contains("AssemblyReloadEvents.beforeAssemblyReload += RemoveBridgeReadyMarker;", code, StringComparison.Ordinal);
        Assert.Contains("EditorApplication.isPlayingOrWillChangePlaymode", code, StringComparison.Ordinal);
        Assert.Contains("UtcTicks=", code, StringComparison.Ordinal);

        int findFirstStart = code.IndexOf("private static GameObject FindFirstAvatarInScene(Scene scene)", StringComparison.Ordinal);
        int findFirstEnd = code.IndexOf("private static string GetHierarchyPath(Transform t)", findFirstStart, StringComparison.Ordinal);
        Assert.True(findFirstStart > 0 && findFirstEnd > findFirstStart);
        string findFirstBody = code[findFirstStart..findFirstEnd];
        Assert.DoesNotContain("isHuman", findFirstBody, StringComparison.Ordinal);

        int resolveStart = code.IndexOf("private static GameObject ResolveTargetAvatarRoot()", StringComparison.Ordinal);
        int resolveEnd = code.IndexOf("private static bool HasAvatarDescriptor(GameObject go)", resolveStart, StringComparison.Ordinal);
        Assert.True(resolveStart > 0 && resolveEnd > resolveStart);
        string resolveBody = code[resolveStart..resolveEnd];
        Assert.DoesNotContain("isHuman", resolveBody, StringComparison.Ordinal);
    }

    [Fact]
    public void UnityYamlAvatarScanner_ExcludesNestedPrefabVariant_WhenSceneRemovesVrcAvatarDescriptor()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ManikinV141RemovedDesc_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "Assets", "Avatars"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "ProjectSettings"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "Packages", "com.vrchat.avatars", "Runtime", "VRCSDK", "Plugins"));

            const string sdkGuid = "4e921c348c6f3e4459c7f23a9b0c1234";
            File.WriteAllText(
                Path.Combine(tempRoot, "Packages", "com.vrchat.avatars", "Runtime", "VRCSDK", "Plugins", "VRCSDK3A.dll.meta"),
                $"fileFormatVersion: 2\nguid: {sdkGuid}\n");

            const string baseGuid = "11111111111111111111111111111111";
            const string variantGuid = "22222222222222222222222222222222";
            const long baseDescFileId = 11400001;
            const long variantPiFileId = 100100000;
            long derivedDescFileId = baseDescFileId ^ variantPiFileId;

            // Base prefab with VRCAvatarDescriptor
            File.WriteAllText(Path.Combine(tempRoot, "Assets", "Avatars", "ChiffonBase.prefab.meta"),
                $"fileFormatVersion: 2\nguid: {baseGuid}\n");
            File.WriteAllText(Path.Combine(tempRoot, "Assets", "Avatars", "ChiffonBase.prefab"),
                $$"""
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!1 &1000
                GameObject:
                  m_Name: ChiffonBase
                --- !u!4 &2000
                Transform:
                  m_GameObject: {fileID: 1000}
                  m_Father: {fileID: 0}
                --- !u!114 &{{baseDescFileId}}
                MonoBehaviour:
                  m_GameObject: {fileID: 1000}
                  m_Script: {fileID: {{Manikin.Core.Importers.UnityYamlAvatarScanner.DefaultVrcAvatarDescriptorFileId}}, guid: {{sdkGuid}}, type: 3}
                """);

            // Variant prefab referencing Base prefab (so DescriptorComponentAliases has both base & derived aliases)
            File.WriteAllText(Path.Combine(tempRoot, "Assets", "Avatars", "ChiffonVariant.prefab.meta"),
                $"fileFormatVersion: 2\nguid: {variantGuid}\n");
            File.WriteAllText(Path.Combine(tempRoot, "Assets", "Avatars", "ChiffonVariant.prefab"),
                $$"""
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!1001 &{{variantPiFileId}}
                PrefabInstance:
                  m_Modification:
                    m_TransformParent: {fileID: 0}
                    m_Modifications:
                    - target: {fileID: 1000, guid: {{baseGuid}}, type: 3}
                      propertyPath: m_Name
                      value: Chiffon_kisekae_kaihen
                    m_RemovedComponents: []
                    m_RemovedGameObjects: []
                  m_SourcePrefab: {fileID: 100100000, guid: {{baseGuid}}, type: 3}
                """);

            // Scene instantiates Variant twice:
            //   1) Chiffon_Valid (keeps VRCAvatarDescriptor)
            //   2) Chiffon_kisekae_kaihen (removes VRCAvatarDescriptor via derived alias in m_RemovedComponents)
            File.WriteAllText(Path.Combine(tempRoot, "Assets", "Avatars", "Main.unity"),
                $$"""
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!1001 &5001
                PrefabInstance:
                  m_Modification:
                    m_TransformParent: {fileID: 0}
                    m_Modifications:
                    - target: {fileID: 1000, guid: {{baseGuid}}, type: 3}
                      propertyPath: m_Name
                      value: Chiffon_Valid
                    m_RemovedComponents: []
                    m_RemovedGameObjects: []
                  m_SourcePrefab: {fileID: 100100000, guid: {{variantGuid}}, type: 3}
                --- !u!1001 &5002
                PrefabInstance:
                  m_Modification:
                    m_TransformParent: {fileID: 0}
                    m_Modifications:
                    - target: {fileID: 1000, guid: {{baseGuid}}, type: 3}
                      propertyPath: m_Name
                      value: Chiffon_kisekae_kaihen
                    m_RemovedComponents:
                    - {fileID: {{derivedDescFileId}}, guid: {{variantGuid}}, type: 3}
                    m_RemovedGameObjects: []
                  m_SourcePrefab: {fileID: 100100000, guid: {{variantGuid}}, type: 3}
                """);

            var discovered = Manikin.Core.Importers.UnityYamlAvatarScanner.DiscoverAvatars(tempRoot);
            Assert.Single(discovered);
            Assert.Equal("Chiffon_Valid", discovered[0].Name);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void UnityAutoBakeService_DefaultsToWarmResident_AndDetectsLiveEditorIpc()
    {
        // Default behavior keeps the fast 2s warm resident worker alive for the full Manikin session
        // (parent-bound lifecycle only; no arbitrary idle timeout; shut down on OpenUnityEditorInProject, project switch, or exit).
        string? prevDisable = Environment.GetEnvironmentVariable("MANIKIN_DISABLE_RESIDENT_UNITY");
        try
        {
            Environment.SetEnvironmentVariable("MANIKIN_DISABLE_RESIDENT_UNITY", null);
            Assert.False(Manikin.Core.Importers.UnityAutoBakeService.IsResidentModeDisabled);

            Environment.SetEnvironmentVariable("MANIKIN_DISABLE_RESIDENT_UNITY", "1");
            Assert.True(Manikin.Core.Importers.UnityAutoBakeService.IsResidentModeDisabled);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MANIKIN_DISABLE_RESIDENT_UNITY", prevDisable);
        }

        string bridgeScript = Manikin.Core.Importers.UnityAutoBakeService.LoadEmbeddedBridgeScript();
        Assert.DoesNotContain("ResidentIdleTimeout", bridgeScript, StringComparison.Ordinal);

        string tempRoot = Path.Combine(Path.GetTempPath(), "ManikinV141EditorIpc_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "Assets", "Editor"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "ProjectSettings"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "Temp", "ManikinBridge"));

            // No UnityLockfile -> not running
            Assert.False(Manikin.Core.Importers.UnityAutoBakeService.IsUnityEditorRunningForProject(tempRoot, out _));

            // With UnityLockfile + live bridge PID in bridge_ready.txt -> detected as open GUI Unity Editor
            File.WriteAllText(Path.Combine(tempRoot, "Temp", "UnityLockfile"), "lock");
            File.WriteAllText(
                Path.Combine(tempRoot, "Temp", "ManikinBridge", "bridge_ready.txt"),
                $"BridgeVersion={Manikin.Core.Importers.UnityAutoBakeService.ExpectedBridgeVersion}\nPid={Environment.ProcessId}\nMode=Editor\nUtcTicks={DateTime.UtcNow.Ticks}\n");

            bool running = Manikin.Core.Importers.UnityAutoBakeService.IsUnityEditorRunningForProject(tempRoot, out int? pid);
            Assert.True(running);
            Assert.Equal(Environment.ProcessId, pid);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void OpenUnityEditorInProject_FocusesExistingEditorOrLaunchesMatchingExecutable()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ManikinV141OpenEditor_" + Guid.NewGuid().ToString("N"));
        string fakeUnityExe = Path.Combine(tempRoot, "FakeUnity.exe");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "Assets"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "ProjectSettings"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "Temp", "ManikinBridge"));
            File.WriteAllText(fakeUnityExe, "stub");

            // Case 1: No Unity open -> resolves executable and launches with -projectPath "<projectRoot>"
            System.Diagnostics.ProcessStartInfo? capturedPsi = null;
            var launchRes = Manikin.Core.Importers.UnityAutoBakeService.OpenUnityEditorInProjectCore(
                tempRoot,
                fakeUnityExe,
                psi =>
                {
                    capturedPsi = psi;
                    return 4242;
                });

            Assert.False(launchRes.AlreadyOpen);
            Assert.Equal(4242, launchRes.ProcessId);
            Assert.Equal(fakeUnityExe, launchRes.UnityEditorPath);
            Assert.NotNull(capturedPsi);
            Assert.Equal(fakeUnityExe, capturedPsi!.FileName);
            Assert.Contains($"-projectPath \"{Path.GetFullPath(tempRoot)}\"", capturedPsi.Arguments, StringComparison.Ordinal);

            // Case 2: GUI Unity already open -> returns AlreadyOpen = true without launching a duplicate process
            File.WriteAllText(Path.Combine(tempRoot, "Temp", "UnityLockfile"), "lock");
            File.WriteAllText(
                Path.Combine(tempRoot, "Temp", "ManikinBridge", "bridge_ready.txt"),
                $"BridgeVersion={Manikin.Core.Importers.UnityAutoBakeService.ExpectedBridgeVersion}\nPid={Environment.ProcessId}\nMode=Editor\nUtcTicks={DateTime.UtcNow.Ticks}\n");

            bool launchedSecond = false;
            var alreadyRes = Manikin.Core.Importers.UnityAutoBakeService.OpenUnityEditorInProjectCore(
                tempRoot,
                fakeUnityExe,
                _ =>
                {
                    launchedSecond = true;
                    return 9999;
                });

            Assert.True(alreadyRes.AlreadyOpen);
            Assert.False(launchedSecond);
            Assert.Equal(Environment.ProcessId, alreadyRes.ProcessId);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void MainWindowXaml_IncludesOpenUnityEditorButtonNextToProjectSelector()
    {
        string? dir = AppContext.BaseDirectory;
        string? repoRoot = null;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "src", "Manikin.App", "MainWindow.xaml")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.NotNull(repoRoot);
        string xamlPath = Path.Combine(repoRoot!, "src", "Manikin.App", "MainWindow.xaml");
        Assert.True(File.Exists(xamlPath), $"MainWindow.xaml not found at {xamlPath}");
        string xaml = File.ReadAllText(xamlPath);

        int openModelIdx = xaml.IndexOf("Content=\"打开编译包\"", StringComparison.Ordinal);
        int openEditorIdx = xaml.IndexOf("Content=\"打开编辑器\"", StringComparison.Ordinal);
        int openProjectIdx = xaml.IndexOf("Content=\"选择 Unity 工程\"", StringComparison.Ordinal);

        Assert.True(openModelIdx > 0 && openEditorIdx > openModelIdx && openProjectIdx > openEditorIdx,
            "Expected right-panel header buttons in order: [打开编译包] [打开编辑器] [选择 Unity 工程].");
        Assert.Contains("x:Name=\"OpenUnityEditorButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"OpenUnityEditorButton_Click\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildBatchFailureException_FormatsClearChineseHints_ForMultiInstanceAndCompilerErrors()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ManikinV141BatchErr_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string lockLog = Path.Combine(tempDir, "lock.log");
            File.WriteAllText(lockLog, "It looks like another Unity instance is running with this project open.\nMultiple Unity instances cannot open the same project.");
            var (_, lockSummary) = Manikin.Core.Importers.UnityAutoBakeService.AnalyzeBatchFailureLog(lockLog);
            var lockEx = Manikin.Core.Importers.UnityAutoBakeService.BuildBatchFailureException(1, lockLog, lockSummary);
            Assert.Contains("该 Unity 工程正在编辑器窗口中打开", lockEx.Message, StringComparison.Ordinal);

            string csLog = Path.Combine(tempDir, "cs.log");
            File.WriteAllText(csLog,
                "Assets/Scripts/Broken.cs(12,5): error CS1002: ; expected\n" +
                "Assets/Scripts/Broken.cs(18,9): error CS0103: The name 'foo' does not exist\n" +
                "Scripts have compiler errors.");
            var (isCompile, csSummary) = Manikin.Core.Importers.UnityAutoBakeService.AnalyzeBatchFailureLog(csLog);
            Assert.True(isCompile);
            var csEx = Manikin.Core.Importers.UnityAutoBakeService.BuildBatchFailureException(1, csLog, csSummary);
            Assert.Contains("Unity 工程存在脚本编译报错，请先在 Unity Console 修复", csEx.Message, StringComparison.Ordinal);
            Assert.Contains("error CS1002", csEx.Message, StringComparison.Ordinal);
            Assert.Contains("error CS0103", csEx.Message, StringComparison.Ordinal);

            // Real-world Shinano / Packages\... compiler error + preserved last_unity_batch_error.log
            string pkgLog = Path.Combine(tempDir, "pkg_cs.log");
            File.WriteAllText(pkgLog,
                "Packages\\jp.unisakistudio.kawaiiposing\\Editor\\KawaiiPosingEditor.cs(59,41): error CS0506: 'KawaiiPosingEditor.OnInspectorGUI()': cannot override inherited member\n" +
                "Scripts have compiler errors.");
            var (isPkgCompile, pkgSummary) = Manikin.Core.Importers.UnityAutoBakeService.AnalyzeBatchFailureLog(pkgLog);
            Assert.True(isPkgCompile);
            Assert.Contains("KawaiiPosingEditor.cs(59,41): error CS0506", pkgSummary, StringComparison.Ordinal);
            var pkgEx = Manikin.Core.Importers.UnityAutoBakeService.BuildBatchFailureException(1, pkgLog, pkgSummary);
            Assert.Contains("Unity 工程存在脚本编译报错，请先在 Unity Console 修复", pkgEx.Message, StringComparison.Ordinal);
            Assert.Contains("KawaiiPosingEditor.cs(59,41): error CS0506", pkgEx.Message, StringComparison.Ordinal);
            Assert.True(File.Exists(Manikin.Core.Importers.UnityAutoBakeService.LastUnityBatchErrorLogPath));
            Assert.Contains("error CS0506", File.ReadAllText(Manikin.Core.Importers.UnityAutoBakeService.LastUnityBatchErrorLogPath), StringComparison.Ordinal);

            // Aborting batchmode due to failure (multi-line detail)
            string abortLog = Path.Combine(tempDir, "abort.log");
            File.WriteAllText(abortLog,
                "Aborting batchmode due to failure:\n" +
                "executeMethod class 'Manikin.UnityBridge.ManikinBakedExporter' could not be found.\n");
            var (isAbortCompile, abortSummary) = Manikin.Core.Importers.UnityAutoBakeService.AnalyzeBatchFailureLog(abortLog);
            Assert.False(isAbortCompile);
            Assert.Contains("executeMethod class", abortSummary, StringComparison.Ordinal);
            var abortEx = Manikin.Core.Importers.UnityAutoBakeService.BuildBatchFailureException(1, abortLog, abortSummary);
            Assert.Contains("Unity 批处理烘焙异常中止", abortEx.Message, StringComparison.Ordinal);
            Assert.Contains("executeMethod class", abortEx.Message, StringComparison.Ordinal);

            // Package Manager resolution failure
            string upmLog = Path.Combine(tempDir, "upm.log");
            File.WriteAllText(upmLog, "An error occurred while resolving packages:\n  Project has invalid dependencies:\n    nadena.dev.ndmf: Package not found");
            var (_, upmSummary) = Manikin.Core.Importers.UnityAutoBakeService.AnalyzeBatchFailureLog(upmLog);
            var upmEx = Manikin.Core.Importers.UnityAutoBakeService.BuildBatchFailureException(1, upmLog, upmSummary);
            Assert.Contains("Unity 工程包依赖解析失败", upmEx.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void EmbeddedBridgeScript_HasZeroOptionalPackageCompileDependencies_AndTopLevelExceptionGuards()
    {
        string bridge = Manikin.Core.Importers.UnityAutoBakeService.LoadEmbeddedBridgeScript();
        Assert.DoesNotContain("using nadena.", bridge, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("using VRC.", bridge, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("using Anatawa12.", bridge, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("BatchProcessFromCommandLine unhandled exception", bridge, StringComparison.Ordinal);
        Assert.Contains("RunResidentFromCommandLine failed", bridge, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedBridgeScript_V17_MutesTransientBlinkPosingLayers_AndProtectsEyeVisemeAndShrinkBlendShapes()
    {
        Assert.Equal(23, Manikin.Core.Importers.UnityAutoBakeService.ExpectedBridgeVersion);
        string bridge = Manikin.Core.Importers.UnityAutoBakeService.LoadEmbeddedBridgeScript();
        Assert.Contains("public const int BridgeVersion = 23;", bridge, StringComparison.Ordinal);
        Assert.Contains("[\"EyeHeightAsMeters\"] = 1.5f", bridge, StringComparison.Ordinal);
        Assert.Contains("[\"EyeHeightAsPercent\"] = 1f", bridge, StringComparison.Ordinal);
        Assert.Contains("IsTransientFacialOrPosingLayerByCurves", bridge, StringComparison.Ordinal);
        Assert.DoesNotContain("IsTransientFacialOrPosingLayerName", bridge, StringComparison.Ordinal);
        Assert.Contains("ctrlPlayable.SetLayerWeight(l, 0f);", bridge, StringComparison.Ordinal);
        Assert.Contains("CollectDescriptorProtectedBlendShapes", bridge, StringComparison.Ordinal);
        Assert.Contains("IsProtectedFacialOrEyeBlendShapeName", bridge, StringComparison.Ordinal);
        Assert.Contains("preFxBlendWeights", bridge, StringComparison.Ordinal);
        Assert.Contains("Mathf.Max(preWeight, sampledWeight)", bridge, StringComparison.Ordinal);
        Assert.Contains("if (!paramValues.TryGetValue(param.name, out float val)) continue;", bridge, StringComparison.Ordinal);
        Assert.Contains("eyelidsBlendshapes", bridge, StringComparison.Ordinal);
        Assert.Contains("VisemeBlendShapes", bridge, StringComparison.Ordinal);
    }

    [Fact]
    public void UnityAutoBakeService_ShouldBypassCacheForInteractiveEditor_DetectsOpenEditorAndAllowsResidentWorker()
    {
        string tempProj = Path.Combine(Path.GetTempPath(), "ManikinInteractiveCacheBypass_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tempProj, "Assets"));
            Directory.CreateDirectory(Path.Combine(tempProj, "ProjectSettings"));
            Directory.CreateDirectory(Path.Combine(tempProj, "Temp", "ManikinBridge"));

            // No editor marker and no lockfile -> cache is allowed
            Assert.False(Manikin.Core.Importers.UnityAutoBakeService.ShouldBypassCacheForInteractiveEditor(tempProj));

            // Interactive Editor bridge marker with live PID -> must bypass disk-mtime cache read
            string marker = Path.Combine(tempProj, "Temp", "ManikinBridge", "bridge_ready.txt");
            File.WriteAllText(marker, $"BridgeVersion=21\nPid={Environment.ProcessId}\nMode=Editor\n");
            Assert.True(Manikin.Core.Importers.UnityAutoBakeService.ShouldBypassCacheForInteractiveEditor(tempProj));

            // Headless Resident worker marker -> must NOT bypass cache read
            File.WriteAllText(marker, $"BridgeVersion=21\nPid={Environment.ProcessId}\nMode=Resident\n");
            Assert.False(Manikin.Core.Importers.UnityAutoBakeService.ShouldBypassCacheForInteractiveEditor(tempProj));
        }
        finally
        {
            if (Directory.Exists(tempProj))
                Directory.Delete(tempProj, recursive: true);
        }
    }

    private static float MeasurePoseDifference(
        IReadOnlyDictionary<string, SourceBonePose> a,
        IReadOnlyDictionary<string, SourceBonePose> b)
    {
        float sum = 0f;
        int count = 0;
        foreach (var (name, pa) in a)
        {
            if (!b.TryGetValue(name, out var pb)) continue;
            sum += Vector3.Distance(pa.LocalPosition, pb.LocalPosition);
            float dot = MathF.Abs(Quaternion.Dot(pa.LocalRotation, pb.LocalRotation));
            sum += (1f - Math.Clamp(dot, 0f, 1f)) * 10f;
            count++;
        }
        return count > 0 ? sum / count : 0f;
    }
}
