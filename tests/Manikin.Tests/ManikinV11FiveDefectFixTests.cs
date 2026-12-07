using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Manikin.Core.Compiler;
using Manikin.Core.Formats;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Xunit;

namespace Manikin.Tests;

public class ManikinV11FiveDefectFixTests
{
    [Fact]
    public void BridgeV11_ContainsMissingShaderFallbackAaoStripFxVisibilityAndSrgbReadGuard()
    {
        Assert.Equal(23, UnityAutoBakeService.ExpectedBridgeVersion);
        string code = UnityAutoBakeService.LoadEmbeddedBridgeScript();

        Assert.Contains("public const int BridgeVersion = 23;", code);
        Assert.DoesNotContain("sqrMagnitude <= 1e-12f", code);
        Assert.Contains("cx * cx + cy * cy + cz * cz <= 1e-20", code);
        Assert.Contains("Hidden/InternalErrorShader", code);
        Assert.Contains("m_SavedProperties.m_TexEnvs", code);
        Assert.Contains("m_SavedProperties.m_Colors", code);
        Assert.Contains("m_SavedProperties.m_Floats", code);
        Assert.Contains("GraphicsFormatUtility.IsSRGBFormat", code);
        Assert.Contains("Anatawa12.AvatarOptimizer", code);
        Assert.Contains("ConfigureAvatarOptimizerForManikin", code);
        Assert.Contains("EvaluateInitialAvatarStateWithPlayableGraph", code);
        Assert.Contains("DefaultActive = defaultActive", code);
        Assert.DoesNotContain("DefaultActive = true", code);
    }

    [Fact]
    public void BuildAddonVpkFileName_PreservesOriginalNameEnforcesMax60BytesAndDeterministicHash()
    {
        foreach (SurvivorKind survivor in Enum.GetValues<SurvivorKind>())
        {
            string vpk = ManikinConverter.BuildAddonVpkFileName(
                "KLab_Avatar_Nemu_Deluxe_Super_Long_VRChat_Avatar_With_Cat_And_Succubus_Wings_v2",
                survivor);

            Assert.True(Encoding.UTF8.GetByteCount(vpk) <= ManikinConverter.MaxAddonVpkFileNameBytes,
                $"VPK name '{vpk}' exceeded {ManikinConverter.MaxAddonVpkFileNameBytes} bytes.");
            Assert.StartsWith("KLab_Avatar_", vpk);
            Assert.EndsWith($"_{survivor.ToString().ToLowerInvariant()}.vpk", vpk);
            Assert.Matches("^[A-Za-z0-9_-]+\\.vpk$", vpk);
            Assert.DoesNotContain("__", vpk);
        }

        // Deterministic collision resistance for long names sharing a prefix (>60 bytes)
        string a = ManikinConverter.BuildAddonVpkFileName(
            "KLab_Avatar_VeryLongSharedAvatarPrefixName_SuperDeluxe_VariantAlpha", SurvivorKind.Rochelle);
        string b = ManikinConverter.BuildAddonVpkFileName(
            "KLab_Avatar_VeryLongSharedAvatarPrefixName_SuperDeluxe_VariantBeta", SurvivorKind.Rochelle);
        string a2 = ManikinConverter.BuildAddonVpkFileName(
            "KLab_Avatar_VeryLongSharedAvatarPrefixName_SuperDeluxe_VariantAlpha", SurvivorKind.Rochelle);

        Assert.Equal(a, a2);
        Assert.NotEqual(a, b);
        Assert.True(Encoding.UTF8.GetByteCount(a) <= ManikinConverter.MaxAddonVpkFileNameBytes);
        Assert.True(Encoding.UTF8.GetByteCount(b) <= ManikinConverter.MaxAddonVpkFileNameBytes);

        // Exact real-world avatar naming verification (single & batch both use BuildAddonVpkFileName):
        string usagisanSingle = ManikinConverter.BuildAddonVpkFileName(
            "KLab_Avatar_plum_UsagisanRoomWearRe", SurvivorKind.Rochelle);
        Assert.Equal("KLab_Avatar_plum_UsagisanRoomWearRe_rochelle.vpk", usagisanSingle);
        Assert.Equal(48, Encoding.UTF8.GetByteCount(usagisanSingle));

        string usagisanBatchStem = ManikinConverter.SanitizeBaseFileName(
            "KLab_Avatar_plum_UsagisanRoomWearRe_8pack.vpk", "fallback");
        Assert.Equal("KLab_Avatar_plum_UsagisanRoomWearRe", usagisanBatchStem);
        string usagisanBatch = ManikinConverter.BuildAddonVpkFileName(
            usagisanBatchStem, SurvivorKind.Rochelle, "KLab_Avatar_plum_UsagisanRoomWearRe");
        Assert.Equal("KLab_Avatar_plum_UsagisanRoomWearRe_rochelle.vpk", usagisanBatch);

        // Unicode CJK names are preserved directly in outer .vpk filenames while staying <= 60 UTF-8 bytes
        string cjk = ManikinConverter.BuildAddonVpkFileName("铃酱_猫尾草", SurvivorKind.Zoey);
        Assert.Equal("铃酱_猫尾草_zoey.vpk", cjk);
        Assert.True(Encoding.UTF8.GetByteCount(cjk) <= ManikinConverter.MaxAddonVpkFileNameBytes);

        string cjkWithFallback = ManikinConverter.BuildAddonVpkFileName("铃酱_猫尾草", SurvivorKind.Zoey, "KLab_Avatar_base");
        Assert.Equal("铃酱_猫尾草_zoey.vpk", cjkWithFallback);

        // Empty/punctuation-only name still falls back to fallbackSceneName, then "Manikin"
        Assert.Equal("KLab_Avatar_base_zoey.vpk", ManikinConverter.BuildAddonVpkFileName("***///???", SurvivorKind.Zoey, "KLab_Avatar_base"));
        Assert.Equal("Manikin_zoey.vpk", ManikinConverter.BuildAddonVpkFileName("***///???", SurvivorKind.Zoey));
    }

    [Fact]
    public void ExportMaterialsToDirectory_StrictlyRespectsMaterialCullModeForNoCullEmission()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_cull_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var materials = new List<AvatarMaterial>
            {
                new() { Index = 0, Name = "Plum_Face(Clone)", CullMode = MaterialCullMode.Back, HasExplicitUnityMaterial = true },
                new() { Index = 1, Name = "Usagisan_Cloth(Clone)", CullMode = MaterialCullMode.Off, HasExplicitUnityMaterial = true },
                new() { Index = 2, Name = "Face_Outline(Clone)", CullMode = MaterialCullMode.Front, HasExplicitUnityMaterial = true },
            };
            var warnings = new List<string>();
            var bundle = ManikinConverter.ExportMaterialsToDirectory(
                materials,
                new ConvertOptions { TargetSurvivor = SurvivorKind.Rochelle, EnableAnimeLightwarp = true },
                "PlumCullTest",
                tmpDir,
                warnings);

            string faceVmt = bundle.BaseMaterialVmts[bundle.MaterialSafeNames[0]];
            string clothVmt = bundle.BaseMaterialVmts[bundle.MaterialSafeNames[1]];
            string outlineVmt = bundle.BaseMaterialVmts[bundle.MaterialSafeNames[2]];

            Assert.DoesNotContain("$nocull", faceVmt, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("\"$nocull\" \"1\"", clothVmt, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("$nocull", outlineVmt, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void DefaultActiveFalse_ExcludedInInspectAndHeadlessRetargetPipeline_AndCleansAaoDollarNames()
    {
        Assert.Equal("ICO球.004", ManikinBakedImporter.CleanPartDisplayName("$ICO球.004$0"));
        Assert.Equal("AAO_AUTO_MERGE", ManikinBakedImporter.CleanPartDisplayName("$$AAO_AUTO_MERGE"));
        Assert.Equal("Body", ManikinBakedImporter.CleanPartDisplayName("Body"));

        var scene = BuildMinimalHumanoidSceneWithHiddenAccessory();

        // 1. Inspect recommends Hidden for default-inactive accessories
        var converter = new ManikinConverter();
        var inspect = converter.Inspect(scene);
        var bodySummary = Assert.Single(inspect.Parts, p => p.Name == "Body");
        var catSummary = Assert.Single(inspect.Parts, p => p.Name == "しがみつく猫");
        Assert.True(bodySummary.DefaultActive);
        Assert.Equal(PartExportMode.AlwaysVisible, bodySummary.RecommendedMode);
        Assert.False(catSummary.DefaultActive);
        Assert.Equal(PartExportMode.Hidden, catSummary.RecommendedMode);

        // 2. Direct/headless retargeting with empty PartModes excludes DefaultActive == false parts
        var pipeline = new AvatarRetargetPipeline();
        var opts = new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey };
        Assert.False(opts.UnlitSelfIllum);

        var retargeted = pipeline.Process(scene, opts);
        Assert.Contains(retargeted.MeshParts, p => p.Name == "Body");
        Assert.DoesNotContain(retargeted.MeshParts, p => p.Name == "しがみつく猫");

        // 3. Explicit user override can re-enable the hidden accessory
        opts.PartModes["しがみつく猫"] = PartExportMode.AlwaysVisible;
        var retargetedWithCat = pipeline.Process(scene, opts);
        Assert.Contains(retargetedWithCat.MeshParts, p => p.Name == "しがみつく猫");
    }

    [Fact]
    public void UpdateAddonListTxt_PinsNewVpkAtTopAndStripsLegacy32HexGuidEntries()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_addonlist_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Returns false when addonlist.txt does not exist
            Assert.False(ManikinConverter.UpdateAddonListTxt(tmpDir, "manikin_zoey_nemu.vpk"));
            Assert.False(File.Exists(Path.Combine(tmpDir, "addonlist.txt")));

            string addonListPath = Path.Combine(tmpDir, "addonlist.txt");
            File.WriteAllText(addonListPath, """
                "AddonList"
                {
                	"workshop\123456789.vpk"		"1"
                	"manikin_0123456789abcdef0123456789abcdef_sample_nemu_zoey.vpk"		"1"
                	"other_custom_mod.vpk"		"0"
                	"manikin_zoey_nemu.vpk"		"0"
                }
                """, new UTF8Encoding(false));

            bool updated = ManikinConverter.UpdateAddonListTxt(tmpDir, "manikin_zoey_nemu.vpk");
            Assert.True(updated);

            string content = File.ReadAllText(addonListPath, Encoding.UTF8);
            Assert.DoesNotContain("0123456789abcdef0123456789abcdef", content);
            Assert.Contains("\"workshop\\123456789.vpk\"\t\t\"1\"", content);
            Assert.Contains("\"other_custom_mod.vpk\"\t\t\"0\"", content);

            int idxNew = content.IndexOf("\"manikin_zoey_nemu.vpk\"\t\t\"1\"", StringComparison.Ordinal);
            int idxWorkshop = content.IndexOf("\"workshop\\123456789.vpk\"", StringComparison.Ordinal);
            Assert.True(idxNew > 0 && idxWorkshop > idxNew, "New VPK must be pinned at the top of AddonList with value \"1\".");
            Assert.Single(Regex.Matches(content, "manikin_zoey_nemu\\.vpk"));
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void CreateAddonImageJpg_ProducesValidBaselineRgbJpegAndPacksIntoVpkRoot()
    {
        // Generate valid 256x256 Baseline RGB JPEG from placeholder portrait
        byte[] jpg = VtfWriter.CreateAddonImageJpg(null, 256, 256, quality: 90);
        Assert.True(jpg.Length > 256);
        Assert.Equal(0xFF, jpg[0]);
        Assert.Equal(0xD8, jpg[1]); // JPEG SOI
        Assert.Equal(0xFF, jpg[^2]);
        Assert.Equal(0xD9, jpg[^1]); // JPEG EOI

        var decoded = VtfWriter.DecodeToRgba(jpg);
        Assert.Equal(256, decoded.Width);
        Assert.Equal(256, decoded.Height);

        // Verify packing into a VPK preserves root addonimage.jpg byte-for-byte
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_addonimg_vpk_{Guid.NewGuid():N}");
        string stageDir = Path.Combine(tmpDir, "stage");
        string vpkPath = Path.Combine(tmpDir, "manikin_zoey_test.vpk");
        Directory.CreateDirectory(stageDir);
        try
        {
            File.WriteAllText(Path.Combine(stageDir, "addoninfo.txt"), "\"AddonInfo\" { }", new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(stageDir, "addonimage.jpg"), jpg);

            VpkWriter.WriteFromDirectory(stageDir, vpkPath);
            Assert.True(File.Exists(vpkPath));

            using var fs = File.OpenRead(vpkPath);
            using var br = new BinaryReader(fs, Encoding.ASCII);
            Assert.Equal(0x55AA1234u, br.ReadUInt32());
            Assert.Equal(1u, br.ReadUInt32());
            uint treeSize = br.ReadUInt32();
            long dataStart = 12 + treeSize;

            byte[]? foundJpg = null;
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
                        string file = ReadCString(br);
                        if (file.Length == 0) break;

                        _ = br.ReadUInt32(); // crc
                        ushort preload = br.ReadUInt16();
                        _ = br.ReadUInt16(); // archiveIdx
                        uint offset = br.ReadUInt32();
                        uint length = br.ReadUInt32();
                        Assert.Equal(0xFFFF, br.ReadUInt16());
                        byte[] preloadData = preload > 0 ? br.ReadBytes(preload) : [];

                        if (dir == " " && file == "addonimage" && ext == "jpg")
                        {
                            long savedPos = fs.Position;
                            fs.Position = dataStart + offset;
                            byte[] body = br.ReadBytes((int)length);
                            foundJpg = [.. preloadData, .. body];
                            fs.Position = savedPos;
                        }
                    }
                }
            }

            Assert.NotNull(foundJpg);
            Assert.Equal(jpg, foundJpg);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static string ReadCString(BinaryReader br)
    {
        var bytes = new List<byte>();
        byte b;
        while ((b = br.ReadByte()) != 0)
            bytes.Add(b);
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static AvatarScene BuildMinimalHumanoidSceneWithHiddenAccessory()
    {
        var scene = new AvatarScene
        {
            Name = "TestAvatar",
            SourceFormat = "MANIKIN",
            SourcePath = "test.manikin"
        };

        void AddBone(int id, int parent, string name, Vector3 pos, HumanoidBone role)
        {
            Vector3 parentPos = parent < 0 ? Vector3.Zero : scene.Bones[parent].WorldMatrix.Translation;
            scene.Bones.Add(new AvatarBone
            {
                Index = id,
                ParentIndex = parent,
                Name = name,
                LocalPosition = pos - parentPos,
                LocalRotation = Quaternion.Identity,
                WorldMatrix = Matrix4x4.CreateTranslation(pos),
                HumanoidRole = role
            });
        }

        AddBone(0, -1, "Hips", new Vector3(0, 0.90f, 0), HumanoidBone.Hips);
        AddBone(1, 0, "Spine", new Vector3(0, 1.02f, 0), HumanoidBone.Spine);
        AddBone(2, 1, "Chest", new Vector3(0, 1.22f, 0), HumanoidBone.Chest);
        AddBone(3, 2, "Neck", new Vector3(0, 1.40f, 0), HumanoidBone.Neck);
        AddBone(4, 3, "Head", new Vector3(0, 1.50f, 0), HumanoidBone.Head);
        AddBone(5, 2, "L_UpperArm", new Vector3(0.16f, 1.34f, 0), HumanoidBone.LeftUpperArm);
        AddBone(6, 5, "L_LowerArm", new Vector3(0.40f, 1.34f, 0), HumanoidBone.LeftLowerArm);
        AddBone(7, 6, "L_Hand", new Vector3(0.62f, 1.34f, 0), HumanoidBone.LeftHand);
        AddBone(8, 2, "R_UpperArm", new Vector3(-0.16f, 1.34f, 0), HumanoidBone.RightUpperArm);
        AddBone(9, 8, "R_LowerArm", new Vector3(-0.40f, 1.34f, 0), HumanoidBone.RightLowerArm);
        AddBone(10, 9, "R_Hand", new Vector3(-0.62f, 1.34f, 0), HumanoidBone.RightHand);
        AddBone(11, 0, "L_UpperLeg", new Vector3(0.09f, 0.85f, 0), HumanoidBone.LeftUpperLeg);
        AddBone(12, 11, "L_LowerLeg", new Vector3(0.09f, 0.45f, 0), HumanoidBone.LeftLowerLeg);
        AddBone(13, 12, "L_Foot", new Vector3(0.09f, 0.05f, 0), HumanoidBone.LeftFoot);
        AddBone(14, 0, "R_UpperLeg", new Vector3(-0.09f, 0.85f, 0), HumanoidBone.RightUpperLeg);
        AddBone(15, 14, "R_LowerLeg", new Vector3(-0.09f, 0.45f, 0), HumanoidBone.RightLowerLeg);
        AddBone(16, 15, "R_Foot", new Vector3(-0.09f, 0.05f, 0), HumanoidBone.RightFoot);

        scene.Materials.Add(new AvatarMaterial { Index = 0, Name = "BodyMat", BaseColor = Vector4.One });

        var body = new AvatarMeshPart { Name = "Body", DefaultActive = true, SourceNodeIndex = 0 };
        body.Vertices.Add(new AvatarVertex { Position = new Vector3(-0.1f, 0.0f, 0), Normal = Vector3.UnitZ, Uv = Vector2.Zero, Weights = BoneWeight4.Single(0) });
        body.Vertices.Add(new AvatarVertex { Position = new Vector3(0.1f, 0.0f, 0), Normal = Vector3.UnitZ, Uv = Vector2.UnitX, Weights = BoneWeight4.Single(0) });
        body.Vertices.Add(new AvatarVertex { Position = new Vector3(0.0f, 1.6f, 0), Normal = Vector3.UnitZ, Uv = Vector2.UnitY, Weights = BoneWeight4.Single(4) });
        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = 3 });
        scene.MeshParts.Add(body);

        var cat = new AvatarMeshPart { Name = "しがみつく猫", DefaultActive = false, SourceNodeIndex = 4 };
        cat.Vertices.Add(new AvatarVertex { Position = new Vector3(-0.05f, 1.62f, 0), Normal = Vector3.UnitZ, Uv = Vector2.Zero, Weights = BoneWeight4.Single(4) });
        cat.Vertices.Add(new AvatarVertex { Position = new Vector3(0.05f, 1.62f, 0), Normal = Vector3.UnitZ, Uv = Vector2.UnitX, Weights = BoneWeight4.Single(4) });
        cat.Vertices.Add(new AvatarVertex { Position = new Vector3(0.0f, 1.72f, 0), Normal = Vector3.UnitZ, Uv = Vector2.UnitY, Weights = BoneWeight4.Single(4) });
        cat.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = 3 });
        scene.MeshParts.Add(cat);

        return scene;
    }
}
