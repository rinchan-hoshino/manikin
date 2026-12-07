using System.Numerics;
using System.Text;
using Manikin.Core.Compiler;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

public sealed class ExportFormatAndCompilerTests : IDisposable
{
    private readonly string _tempDir;

    public ExportFormatAndCompilerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"manikin_fmt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void QcGenerator_EmitsProportionTrickSafeCollisionJointsAndNoJointCollide()
    {
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 2, extraDecorBones: 0);
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            JiggleConeAngleDeg = 18.0f
        };

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        var manifest = SmdWriter.ExportAll(retargeted, _tempDir, new Dictionary<int, string> { [0] = "body_mat" }, splitForStudioMdl: true);
        var (qcText, jiggleCount) = QcGenerator.BuildSurvivorQcText(
            retargeted, manifest, options, "models/survivors/manikin/test", "declare_teenangst.qci");

        string propRel = QcGenerator.BuildProportionsModelRelPath(SurvivorKind.Zoey, "models/survivors/manikin/test");
        string propQc = QcGenerator.BuildProportionsCompanionQcText(retargeted, manifest, propRel);

        Assert.Contains("$ModelName \"survivors/survivor_teenangst.mdl\"", qcText);
        Assert.DoesNotContain("$Include \"declare_teenangst.qci\"", qcText);
        Assert.DoesNotContain("$Sequence \"proportions\"", qcText);
        Assert.Contains($"$IncludeModel \"{propRel}\"", qcText);
        Assert.Contains("$Animation \"reference\" \"reference.smd\"", propQc);
        Assert.Contains("$Animation \"a_proportions\" \"a_proportions.smd\" subtract \"reference\" 0", propQc);
        Assert.Contains("$Sequence \"proportions\" \"a_proportions\" {", propQc);
        Assert.Contains("    predelta", propQc);
        Assert.Contains("    autoplay", propQc);
        Assert.Contains("    ikrule \"rfoot\" release", propQc);
        Assert.Contains("    ikrule \"lfoot\" release", propQc);
        Assert.DoesNotContain("$IKAutoPlayLock \"rfoot\"", qcText);
        Assert.DoesNotContain("$IKAutoPlayLock \"lfoot\"", qcText);
        Assert.Contains("$CollisionJoints \"physics.smd\"", qcText);
        Assert.Contains("$rootbone \"ValveBiped.Bip01_Pelvis\"", qcText);
        Assert.DoesNotContain("$jointcollide", qcText, StringComparison.OrdinalIgnoreCase);
        Assert.True(jiggleCount > 0);
        Assert.Contains("$JiggleBone", qcText);
        Assert.Contains("angle_constraint 18.0", qcText);
    }

    [Fact]
    public void QcGenerator_EmitsBoneMergeForCoreBonesBeforeHBoxSet()
    {
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        var options = new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey };

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        var manifest = SmdWriter.ExportAll(retargeted, _tempDir, new Dictionary<int, string> { [0] = "body_mat" }, splitForStudioMdl: true);
        var (qcText, _) = QcGenerator.BuildSurvivorQcText(
            retargeted, manifest, options, "models/survivors/manikin/test", "declare_teenangst.qci");

        int hboxIndex = qcText.IndexOf("$HBoxSet \"L4D\"", StringComparison.Ordinal);
        Assert.True(hboxIndex > 0);
        Assert.Equal(26, QcGenerator.CoreBoneMergeBones.Length);

        foreach (string bone in QcGenerator.CoreBoneMergeBones)
        {
            string directive = $"$bonemerge \"{bone}\"";
            int idx = qcText.IndexOf(directive, StringComparison.Ordinal);
            Assert.True(idx >= 0, $"Missing directive: {directive}");
            Assert.True(idx < hboxIndex, $"Directive {directive} must appear before $HBoxSet");
        }
    }

    [Fact]
    public void VtfWriter_WritesValidV72BinaryHeaderAndPayloads()
    {
        byte[] opaquePng = BakedBundleAndMaterialTests.CreateTinyValidPng(200, 120, 80, 255);
        var dxt1Res = VtfWriter.EncodeFromImageBytes(opaquePng, maxDimension: 1024, compress: true);
        Assert.Equal(VtfImageFormat.Dxt1, dxt1Res.Format);
        Assert.False(dxt1Res.HasAlphaCutout);
        AssertVtfHeader(dxt1Res.VtfBytes, expectedW: 2, expectedH: 2, expectedFmt: VtfImageFormat.Dxt1);

        byte[] alphaPng = BakedBundleAndMaterialTests.CreateTinyValidPng(200, 120, 80, 64);
        var dxt5Res = VtfWriter.EncodeFromImageBytes(alphaPng, maxDimension: 1024, compress: true);
        Assert.Equal(VtfImageFormat.Dxt5, dxt5Res.Format);
        Assert.True(dxt5Res.HasAlphaCutout);
        AssertVtfHeader(dxt5Res.VtfBytes, expectedW: 2, expectedH: 2, expectedFmt: VtfImageFormat.Dxt5);

        byte[] lightwarp = VtfWriter.CreateAnimeLightwarpVtf();
        AssertVtfHeader(lightwarp, expectedW: 256, expectedH: 1, expectedFmt: VtfImageFormat.Bgr888);
        uint lwFlags = BitConverter.ToUInt32(lightwarp, 20);
        uint expectedLwFlags = (uint)(VtfFlags.ClampS | VtfFlags.ClampT | VtfFlags.NoMip | VtfFlags.NoLod);
        Assert.Equal(expectedLwFlags, lwFlags);

        byte[] flatLightwarp = VtfWriter.CreateFlatLightwarpVtf();
        AssertVtfHeader(flatLightwarp, expectedW: 256, expectedH: 1, expectedFmt: VtfImageFormat.Bgr888);
        Assert.Equal(expectedLwFlags, BitConverter.ToUInt32(flatLightwarp, 20));

        byte[] flatNormal = VtfWriter.CreateFlatNormalVtf();
        AssertVtfHeader(flatNormal, expectedW: 4, expectedH: 4, expectedFmt: VtfImageFormat.Bgr888);
        Assert.Equal(80 + 4 * 4 * 3, flatNormal.Length);
        for (int i = 0; i < 16; i++)
        {
            int off = 80 + i * 3;
            Assert.Equal((byte)255, flatNormal[off + 0]); // B (+Z)
            Assert.Equal((byte)128, flatNormal[off + 1]); // G (0)
            Assert.Equal((byte)128, flatNormal[off + 2]); // R (0)
        }

        byte[] vguiPanel = VtfWriter.CreateVguiPortraitVtf(opaquePng, 128, 128, grayscaleIncap: false);
        AssertVtfHeader(vguiPanel, expectedW: 128, expectedH: 128, expectedFmt: VtfImageFormat.Bgra8888);

        byte[] vguiIncap = VtfWriter.CreateVguiPortraitVtf(opaquePng, 128, 128, grayscaleIncap: true);
        AssertVtfHeader(vguiIncap, expectedW: 128, expectedH: 128, expectedFmt: VtfImageFormat.Bgra8888);
    }

    [Fact]
    public void VmtGenerator_UsesAlphaTestNotTranslucentForAnimeCharacterMaterials()
    {
        string vmt = VmtGenerator.GenerateAnimeCharacterVmt("models/survivors/manikin/eku", "hair", enableAlphaTest: true);
        Assert.Contains("\"VertexLitGeneric\"", vmt);
        Assert.Contains("\"$alphatest\" \"1\"", vmt);
        Assert.Contains("\"$nocull\" \"1\"", vmt);
        Assert.DoesNotContain("\"$translucent\"", vmt, StringComparison.OrdinalIgnoreCase);

        string addonInfo = VmtGenerator.GenerateAddonInfo(new ConvertOptions(), "Eku", "Zoey");
        Assert.Contains("addonSteamAppID         550", addonInfo);
        Assert.Contains("Manikin", addonInfo);
    }

    [Fact]
    public void VpkWriter_ProducesValidVpkV1ArchiveWithVerifiedEntriesAndCrc32()
    {
        string stageDir = Path.Combine(_tempDir, "stage");
        Directory.CreateDirectory(Path.Combine(stageDir, "materials", "vgui"));
        Directory.CreateDirectory(Path.Combine(stageDir, "models", "survivors"));

        byte[] addonBytes = Encoding.UTF8.GetBytes("\"AddonInfo\" { addonSteamAppID 550 }");
        byte[] vmtBytes = Encoding.UTF8.GetBytes("\"UnlitGeneric\" { \"$basetexture\" \"vgui/test\" }");
        byte[] mdlBytes = [0x49, 0x44, 0x53, 0x54, 0x31, 0x00, 0x00, 0x00]; // IDST v49 stub

        File.WriteAllBytes(Path.Combine(stageDir, "addoninfo.txt"), addonBytes);
        File.WriteAllBytes(Path.Combine(stageDir, "materials", "vgui", "test.vmt"), vmtBytes);
        File.WriteAllBytes(Path.Combine(stageDir, "models", "survivors", "survivor_teenangst.mdl"), mdlBytes);

        string vpkPath = Path.Combine(_tempDir, "out.vpk");
        VpkWriter.WriteFromDirectory(stageDir, vpkPath);

        byte[] vpk = File.ReadAllBytes(vpkPath);
        using var ms = new MemoryStream(vpk);
        using var br = new BinaryReader(ms, Encoding.UTF8);

        Assert.Equal(VpkWriter.VpkSignature, br.ReadUInt32());
        Assert.Equal(VpkWriter.VpkVersion1, br.ReadUInt32());
        uint treeSize = br.ReadUInt32();
        long dataStart = 12 + treeSize;
        Assert.True(dataStart < vpk.Length);

        var parsed = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            string ext = ReadCString(br);
            if (ext.Length == 0) break;
            while (true)
            {
                string dir = ReadCString(br);
                if (dir.Length == 0) break;
                while (true)
                {
                    string name = ReadCString(br);
                    if (name.Length == 0) break;

                    uint crc = br.ReadUInt32();
                    ushort preload = br.ReadUInt16();
                    ushort archiveIdx = br.ReadUInt16();
                    uint offset = br.ReadUInt32();
                    uint length = br.ReadUInt32();
                    ushort terminator = br.ReadUInt16();

                    Assert.Equal((ushort)0, preload);
                    Assert.Equal((ushort)0x7FFF, archiveIdx);
                    Assert.Equal((ushort)0xFFFF, terminator);

                    byte[] payload = new byte[length];
                    Buffer.BlockCopy(vpk, (int)(dataStart + offset), payload, 0, (int)length);
                    Assert.Equal(crc, VpkWriter.ComputeCrc32(payload));

                    string fullRel = dir == " " ? $"{name}.{ext}" : $"{dir}/{name}.{ext}";
                    parsed[fullRel] = payload;
                }
            }
        }

        Assert.Equal(3, parsed.Count);
        Assert.Equal(addonBytes, parsed["addoninfo.txt"]);
        Assert.Equal(vmtBytes, parsed["materials/vgui/test.vmt"]);
        Assert.Equal(mdlBytes, parsed["models/survivors/survivor_teenangst.mdl"]);
    }

    [Fact]
    public void SteamLocator_ParsesModernAndLegacyLibraryFoldersVdf()
    {
        const string vdf =
            """
            "libraryfolders"
            {
                "0"
                {
                    "path"      "C:\\Program Files (x86)\\Steam"
                    "label"     ""
                }
                "1"
                {
                    "path"      "D:\\games\\Steam"
                }
                "2"     "E:\\SteamLibrary"
            }
            """;

        var libs = SteamLocator.ParseLibraryFoldersVdf(vdf);

        Assert.Contains(@"C:\Program Files (x86)\Steam", libs);
        Assert.Contains(@"D:\games\Steam", libs);
        Assert.Contains(@"E:\SteamLibrary", libs);
    }

    [Fact]
    public void ModelCompiler_BuildSandboxGameInfo_PlacesSandboxFirstAndMountsRealGameReadOnly()
    {
        string gameInfo = ModelCompiler.BuildSandboxGameInfo(
            @"D:\rin-work\manikin-test\sandbox",
            @"D:\games\Steam\steamapps\common\Left 4 Dead 2",
            verifyDirectoriesExist: false);

        int sandboxIdx = gameInfo.IndexOf("Game                |gameinfo_path|.", StringComparison.Ordinal);
        int l4d2Idx = gameInfo.IndexOf(@"D:\games\Steam\steamapps\common\Left 4 Dead 2\left4dead2""", StringComparison.Ordinal);
        int dlc3Idx = gameInfo.IndexOf(@"D:\games\Steam\steamapps\common\Left 4 Dead 2\left4dead2_dlc3""", StringComparison.Ordinal);

        Assert.True(sandboxIdx > 0);
        Assert.True(l4d2Idx > sandboxIdx, "Sandbox path must come BEFORE real left4dead2 path in SearchPaths.");
        Assert.True(dlc3Idx > sandboxIdx && dlc3Idx < l4d2Idx);
        Assert.Contains("SteamAppId  550", gameInfo);
    }

    [Fact]
    public void Converter_InspectAndPreparePreview_ReturnsViewportReadyGeometryAndBones()
    {
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 2, extraDecorBones: 5);
        var converter = new ManikinConverter();

        var inspect = converter.Inspect(scene);
        Assert.Equal("SyntheticTestAvatar", inspect.AvatarName);
        Assert.Equal(1.0f, inspect.CoreBoneMatchRate, precision: 3);
        Assert.True(inspect.SpringBoneCount >= 8);
        Assert.Single(inspect.Parts);

        var preview = converter.PreparePreview(scene, new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey });
        Assert.Equal(SurvivorKind.Zoey, preview.TargetSurvivor);
        Assert.NotEmpty(preview.Parts);
        Assert.NotEmpty(preview.Bones);
        Assert.NotEmpty(preview.ReferenceBones);
        Assert.True(preview.BoundsMax.Z > preview.BoundsMin.Z);
        Assert.True(preview.FinalBoneCount <= 124);
    }

    [Fact]
    public void PipelineOptions_ControlProportionJiggleLightwarpAndOutlineEmission()
    {
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 2, extraDecorBones: 0);
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            EnableProportionTrick = false,
            EnableJiggleBones = true,
            JiggleConeAngleDeg = 20.0f,
            JiggleStiffness = 120.0f,
            JiggleDamping = 14.0f,
            EnableOutline = true
        };

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        var manifest = SmdWriter.ExportAll(
            retargeted,
            _tempDir,
            new Dictionary<int, string> { [0] = "body_mat" },
            splitForStudioMdl: true,
            generateOutline: options.EnableOutline,
            outlineWidthInches: options.OutlineWidthInches);

        var (qcText, jiggleCount) = QcGenerator.BuildSurvivorQcText(
            retargeted, manifest, options, "models/survivors/manikin/test", "declare_teenangst.qci");

        Assert.DoesNotContain("$Sequence \"proportions\"", qcText);
        Assert.True(jiggleCount > 0);
        Assert.Contains("pitch_stiffness 75", qcText);
        Assert.Contains("pitch_damping 8", qcText);

        string bodySmd = File.ReadAllText(Path.Combine(_tempDir, manifest.AlwaysVisibleChunks[0]));
        Assert.Contains("outline_hull", bodySmd);

        string nonToonVmt = VmtGenerator.GenerateAnimeCharacterVmt("models/survivors/manikin/test", "body_mat", enableAlphaTest: false, enableAnimeLightwarp: false);
        Assert.DoesNotContain("$lightwarptexture", nonToonVmt);
        string outlineVmt = VmtGenerator.GenerateOutlineVmt("models/survivors/manikin/test");
        Assert.Contains("\"VertexLitGeneric\"", outlineVmt);
        Assert.Contains("\"$lightwarptexture\" \"models/survivors/manikin/test/lightwarp_flat\"", outlineVmt);
        Assert.Contains("\"$halflambert\" \"1\"", outlineVmt);
        Assert.Contains("\"$ambientocclusion\" \"0\"", outlineVmt);
    }

    [Fact]
    public void SmdWriter_ChunksHighPolySingleMaterialAndSharesBaseTextureVmt()
    {
        const int totalTris = 13_000; // 39,000 indices > Source DX9 32,768 limit
        var retargeted = BuildHighPolySingleMaterialModel(totalTris, shareVertices: true);
        // Use BodygroupToggle so all 13,000 tris stay in one SMD and exercise single-SMD material submesh chunking
        // (AlwaysVisible is now unconditionally chunked into <= 4,500-tri $Body SMDs to prevent 16-bit vertex overflow).
        retargeted.MeshParts[0].ExportMode = PartExportMode.BodygroupToggle;
        string smdDir = Path.Combine(_tempDir, "smd_highpoly");
        string matDir = Path.Combine(_tempDir, "mats_highpoly");
        Directory.CreateDirectory(matDir);

        const string matSubDir = "models/survivors/manikin/eku";
        string baseJacketVmt = VmtGenerator.GenerateAnimeCharacterVmt(matSubDir, "jacket", enableAlphaTest: false);
        File.WriteAllText(Path.Combine(matDir, "jacket.vmt"), baseJacketVmt, new UTF8Encoding(false));

        var manifest = SmdWriter.ExportAll(
            retargeted,
            smdDir,
            new Dictionary<int, string> { [0] = "jacket" },
            splitForStudioMdl: false,
            generateOutline: false);

        Assert.Equal(totalTris, manifest.TotalExportedTriangles);
        Assert.Single(manifest.BodygroupSmds);
        Assert.True(manifest.DerivedMaterialAliases.TryGetValue("jacket_chunk2", out string? baseMat));
        Assert.Equal("jacket", baseMat);

        var stats = ParseSmdMaterialStats(Path.Combine(smdDir, manifest.BodygroupSmds[0].SmdFileName));
        Assert.Equal(totalTris, stats.Values.Sum(s => s.Triangles));
        Assert.True(stats.Count >= 2);
        foreach (var (matName, (tris, uniqueVerts)) in stats)
        {
            Assert.True(tris <= SmdWriter.MaxTrianglesPerMaterialChunk,
                $"Material '{matName}' has {tris} tris ({tris * 3} indices), exceeding {SmdWriter.MaxTrianglesPerMaterialChunk}.");
            Assert.True(tris * 3 <= 25_500, $"Material '{matName}' exceeds 25,500 indices.");
            Assert.True(uniqueVerts <= SmdWriter.MaxUniqueVerticesPerMaterialChunk,
                $"Material '{matName}' has {uniqueVerts} unique verts, exceeding {SmdWriter.MaxUniqueVerticesPerMaterialChunk}.");
        }

        int writtenVmts = VmtGenerator.WriteDerivedMaterialVmts(
            matDir,
            manifest.DerivedMaterialAliases,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["jacket"] = baseJacketVmt });
        Assert.Equal(manifest.DerivedMaterialAliases.Count, writtenVmts);

        foreach (string derivedName in manifest.DerivedMaterialAliases.Keys)
        {
            string derivedVmtPath = Path.Combine(matDir, $"{derivedName}.vmt");
            Assert.True(File.Exists(derivedVmtPath), $"Missing derived VMT: {derivedVmtPath}");
            string derivedVmt = File.ReadAllText(derivedVmtPath);
            Assert.Contains($"\"$basetexture\" \"{matSubDir}/jacket\"", derivedVmt);
            Assert.False(File.Exists(Path.Combine(matDir, $"{derivedName}.vtf")), "Derived chunk must not duplicate .vtf");
        }
    }

    [Fact]
    public void SmdWriter_ChunksInvertedHullOutlineAndEnforcesUniqueVertexLimit()
    {
        // 1. 13,000 tris with Inverted Hull outline in a BodygroupToggle -> both jacket and outline_hull must chunk cleanly
        var highPoly = BuildHighPolySingleMaterialModel(13_000, shareVertices: true);
        highPoly.MeshParts[0].ExportMode = PartExportMode.BodygroupToggle;
        string outlineSmdDir = Path.Combine(_tempDir, "smd_outline");
        string outlineMatDir = Path.Combine(_tempDir, "mats_outline");
        Directory.CreateDirectory(outlineMatDir);

        var outlineManifest = SmdWriter.ExportAll(
            highPoly,
            outlineSmdDir,
            new Dictionary<int, string> { [0] = "jacket" },
            splitForStudioMdl: false,
            generateOutline: true,
            outlineWidthInches: 0.08f);

        Assert.Equal(26_000, outlineManifest.TotalExportedTriangles);
        Assert.Contains("jacket_chunk2", outlineManifest.DerivedMaterialAliases.Keys);
        Assert.Contains("outline_hull_chunk2", outlineManifest.DerivedMaterialAliases.Keys);
        Assert.Equal("outline_hull", outlineManifest.DerivedMaterialAliases["outline_hull_chunk2"]);

        var outlineStats = ParseSmdMaterialStats(Path.Combine(outlineSmdDir, outlineManifest.BodygroupSmds[0].SmdFileName));
        foreach (var (matName, (tris, uniqueVerts)) in outlineStats)
        {
            Assert.True(tris <= SmdWriter.MaxTrianglesPerMaterialChunk, $"Outline test: '{matName}' has {tris} tris.");
            Assert.True(uniqueVerts <= SmdWriter.MaxUniqueVerticesPerMaterialChunk, $"Outline test: '{matName}' has {uniqueVerts} unique verts.");
        }

        const string matSubDir = "models/survivors/manikin/eku";
        var baseVmts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["jacket"] = VmtGenerator.GenerateAnimeCharacterVmt(matSubDir, "jacket", false),
            ["outline_hull"] = VmtGenerator.GenerateOutlineVmt(matSubDir)
        };
        VmtGenerator.WriteDerivedMaterialVmts(outlineMatDir, outlineManifest.DerivedMaterialAliases, baseVmts);
        string outlineChunkVmt = File.ReadAllText(Path.Combine(outlineMatDir, "outline_hull_chunk2.vmt"));
        Assert.Contains($"\"$basetexture\" \"{matSubDir}/outline_hull\"", outlineChunkVmt);

        // 2. 6,000 triangles with 18,000 completely distinct vertices (> 14,000 unique vertex cap) in a BodygroupToggle
        var unshared = BuildHighPolySingleMaterialModel(6_000, shareVertices: false);
        unshared.MeshParts[0].ExportMode = PartExportMode.BodygroupToggle;
        string unsharedDir = Path.Combine(_tempDir, "smd_unshared");
        var unsharedManifest = SmdWriter.ExportAll(
            unshared,
            unsharedDir,
            new Dictionary<int, string> { [0] = "unshared_mat" },
            splitForStudioMdl: false);

        Assert.Contains("unshared_mat_chunk2", unsharedManifest.DerivedMaterialAliases.Keys);
        var unsharedStats = ParseSmdMaterialStats(Path.Combine(unsharedDir, unsharedManifest.BodygroupSmds[0].SmdFileName));
        Assert.Equal(6_000, unsharedStats.Values.Sum(s => s.Triangles));
        foreach (var (matName, (tris, uniqueVerts)) in unsharedStats)
        {
            Assert.True(tris <= SmdWriter.MaxTrianglesPerMaterialChunk);
            Assert.True(uniqueVerts <= SmdWriter.MaxUniqueVerticesPerMaterialChunk,
                $"Unshared material '{matName}' has {uniqueVerts} unique verts > {SmdWriter.MaxUniqueVerticesPerMaterialChunk}.");
        }
    }

    private static RetargetedModel BuildHighPolySingleMaterialModel(int triangleCount, bool shareVertices)
    {
        var survivor = SurvivorTemplateCatalog.Get(SurvivorKind.Zoey);
        var refBones = SurvivorTemplateCatalog.LoadReferenceSkeleton(SurvivorKind.Zoey);
        var propBones = SurvivorTemplateCatalog.LoadReferenceSkeleton(SurvivorKind.Zoey);

        var verts = new List<RetargetedVertex>(triangleCount * 3);
        if (shareVertices)
        {
            // Regular grid so vertices are heavily shared (~0.5 unique verts per triangle)
            int cols = 100;
            int rows = (triangleCount / 2) / cols + 2;
            RetargetedVertex GridVert(int x, int y) => new()
            {
                Position = new Vector3(x * 0.1f, y * 0.1f, 36.0f),
                Normal = Vector3.UnitY,
                Uv = new Vector2(x / (float)cols, y / (float)rows),
                Bone0 = 0,
                Weight0 = 1.0f,
                LinkCount = 1
            };

            int emitted = 0;
            for (int y = 0; y < rows - 1 && emitted < triangleCount; y++)
            {
                for (int x = 0; x < cols - 1 && emitted < triangleCount; x++)
                {
                    var v00 = GridVert(x, y);
                    var v10 = GridVert(x + 1, y);
                    var v11 = GridVert(x + 1, y + 1);
                    var v01 = GridVert(x, y + 1);

                    verts.Add(v00); verts.Add(v10); verts.Add(v11);
                    emitted++;
                    if (emitted < triangleCount)
                    {
                        verts.Add(v00); verts.Add(v11); verts.Add(v01);
                        emitted++;
                    }
                }
            }
        }
        else
        {
            for (int t = 0; t < triangleCount; t++)
            {
                float bx = t * 0.01f;
                for (int c = 0; c < 3; c++)
                {
                    verts.Add(new RetargetedVertex
                    {
                        Position = new Vector3(bx + c * 0.002f, c * 0.003f, 36.0f + t * 0.0001f),
                        Normal = Vector3.UnitZ,
                        Uv = new Vector2(c * 0.25f, (t % 100) * 0.01f),
                        Bone0 = 0,
                        Weight0 = 1.0f,
                        LinkCount = 1
                    });
                }
            }
        }

        var part = new RetargetedMeshPart
        {
            Name = "Coat",
            ExportMode = PartExportMode.AlwaysVisible
        };
        part.Vertices.AddRange(verts);
        part.SubMeshes.Add(new RetargetedSubMesh
        {
            MaterialIndex = 0,
            StartVertex = 0,
            VertexCount = verts.Count
        });

        var model = new RetargetedModel(viewmodelArmsMesh: null) { Survivor = survivor };
        model.ReferenceSkeleton.AddRange(refBones);
        model.ProportionSkeleton.AddRange(propBones);
        model.MeshParts.Add(part);
        model.Materials.Add(new AvatarMaterial { Index = 0, Name = "Jacket" });
        return model;
    }

    private static Dictionary<string, (int Triangles, int UniqueVertices)> ParseSmdMaterialStats(string smdPath)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var uniqueVerts = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        string[] lines = File.ReadAllLines(smdPath);
        int i = 0;
        while (i < lines.Length && !lines[i].Trim().Equals("triangles", StringComparison.OrdinalIgnoreCase))
            i++;
        i++; // skip "triangles"

        while (i < lines.Length)
        {
            string matLine = lines[i].Trim();
            if (matLine.Equals("end", StringComparison.OrdinalIgnoreCase))
                break;
            if (string.IsNullOrEmpty(matLine))
            {
                i++;
                continue;
            }

            counts[matLine] = counts.TryGetValue(matLine, out int c) ? c + 1 : 1;
            if (!uniqueVerts.TryGetValue(matLine, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                uniqueVerts[matLine] = set;
            }

            set.Add(lines[i + 1].Trim());
            set.Add(lines[i + 2].Trim());
            set.Add(lines[i + 3].Trim());
            i += 4;
        }

        return counts.ToDictionary(
            kv => kv.Key,
            kv => (kv.Value, uniqueVerts[kv.Key].Count),
            StringComparer.OrdinalIgnoreCase);
    }

    private static void AssertVtfHeader(byte[] bytes, int expectedW, int expectedH, VtfImageFormat expectedFmt)
    {
        Assert.True(bytes.Length >= VtfWriter.HeaderSizeV72);
        Assert.Equal((byte)'V', bytes[0]);
        Assert.Equal((byte)'T', bytes[1]);
        Assert.Equal((byte)'F', bytes[2]);
        Assert.Equal((byte)0, bytes[3]);

        using var ms = new MemoryStream(bytes);
        using var br = new BinaryReader(ms);
        br.ReadUInt32(); // sig
        Assert.Equal(7u, br.ReadUInt32());
        Assert.Equal(2u, br.ReadUInt32());
        Assert.Equal((uint)VtfWriter.HeaderSizeV72, br.ReadUInt32());
        Assert.Equal((ushort)expectedW, br.ReadUInt16());
        Assert.Equal((ushort)expectedH, br.ReadUInt16());
        br.ReadUInt32(); // flags
        Assert.Equal((ushort)1, br.ReadUInt16()); // frames
        br.ReadUInt16(); // firstFrame
        br.ReadUInt32(); // pad
        br.ReadSingle(); br.ReadSingle(); br.ReadSingle(); // reflectivity
        br.ReadUInt32(); // pad
        br.ReadSingle(); // bumpmapScale
        Assert.Equal((int)expectedFmt, br.ReadInt32());
        byte mipCount = br.ReadByte();
        Assert.True(mipCount >= 1);
    }

    private static string ReadCString(BinaryReader br)
    {
        var bytes = new List<byte>();
        while (true)
        {
            byte b = br.ReadByte();
            if (b == 0) break;
            bytes.Add(b);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
