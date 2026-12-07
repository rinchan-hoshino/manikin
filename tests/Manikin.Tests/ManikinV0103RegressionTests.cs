using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

/// <summary>
/// Comprehensive regression suite covering all 6 core upgrades in Manikin v0.10.3:
/// 1. C1 highlight roll-off (m &lt;= 0.60 untouched, 255 -&gt; 195 hue-preserving) + anime lightwarp 58..66 + $color2 0.94.
/// 2. 4 Valve-spec VGUI textures (128x128 panel, 256x128 incap with A=0 outer margin &amp; 1:1 upper-left bust above y=65..85 bar, 256x256 lobby/select).
/// 3. Lower-limb Calf/Foot strict +X (len, 0, 0) zero lateral offset + proportions ikrule rfoot/lfoot release + leg PhysBone &lt;= 12 deg.
/// 4. Unconditional AlwaysVisible 4,500-tri $Body chunking + zero-scale bone subtree triangle culling + $nodecal 1.
/// 5. Per-part FirstPersonArmPartOverrides and per-chain PhysBoneChainOverrides bidirectional toggles (+ Clone propagation).
/// 6. All 8 survivors sequence count &amp; ragdoll placement (6 at [1], Louis at [10], Francis at [13] with a_zero_delta) + v_arms $BoneMerge.
/// </summary>
public sealed class ManikinV0103RegressionTests : IDisposable
{
    private readonly string _tempDir;

    public ManikinV0103RegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"manikin_v0103_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    // -------------------------------------------------------------------------
    // Fix 1: C1 Highlight Roll-Off + Anime Lightwarp 58..66 + $color2 0.94
    // -------------------------------------------------------------------------
    [Fact]
    public void Fix1_C1HighlightRollOff_LeavesMidtonesUntouched_CompressesWhiteTo195PreservingHue_AndCalibratesLightwarpAndVmt()
    {
        // 4 test pixels:
        // [0] dark midtone (30, 80, 120, 255): max=120/255=0.471 <= 0.60 -> must be 100% untouched
        // [1] exact knee boundary (153, 100, 50, 255): max=153/255=0.60 -> must be 100% untouched
        // [2] pure white (255, 255, 255, 255): max=1.0 -> compressed to (195, 195, 195, 255)
        // [3] bright pastel pink (255, 180, 204, 210): max=1.0 -> R->195, G/R and B/R ratios preserved, alpha preserved
        byte[] src =
        [
            30,  80,  120, 255,
            153, 100,  50, 255,
            255, 255, 255, 255,
            255, 180, 204, 210
        ];

        byte[] dst = VtfWriter.ApplyHighlightRollOffRgba(src);
        Assert.Equal(src.Length, dst.Length);

        // Pixel 0 & 1: m <= 0.60 untouched
        for (int i = 0; i < 8; i++)
        {
            Assert.Equal(src[i], dst[i]);
        }

        // Pixel 2: pure white 255 -> 195
        Assert.Equal(195, dst[8]);
        Assert.Equal(195, dst[9]);
        Assert.Equal(195, dst[10]);
        Assert.Equal(255, dst[11]);

        // Pixel 3: hue-preserving ratio & alpha preserved
        Assert.Equal(195, dst[12]);
        Assert.InRange(dst[13], (int)MathF.Round(180f * 195f / 255f) - 1, (int)MathF.Round(180f * 195f / 255f) + 1);
        Assert.InRange(dst[14], (int)MathF.Round(204f * 195f / 255f) - 1, (int)MathF.Round(204f * 195f / 255f) + 1);
        Assert.Equal(210, dst[15]);

        // Anime lightwarp VTF: 256x1 BGR888, R in 58..66, G in 56..65, B in 60..64, monotonic non-decreasing
        byte[] warp = VtfWriter.CreateAnimeLightwarpVtf();
        var (w, h, fmt) = ReadVtfHeader(warp);
        Assert.Equal(256, w);
        Assert.Equal(1, h);
        Assert.Equal(VtfImageFormat.Bgr888, fmt);

        int dataOffset = VtfWriter.HeaderSizeV72;
        Assert.Equal(dataOffset + 256 * 3, warp.Length);
        byte prevR = 0;
        for (int x = 0; x < 256; x++)
        {
            byte b = warp[dataOffset + x * 3 + 0];
            byte g = warp[dataOffset + x * 3 + 1];
            byte r = warp[dataOffset + x * 3 + 2];
            Assert.InRange(r, 58, 66);
            Assert.InRange(g, 56, 65);
            Assert.InRange(b, 60, 64);
            Assert.True(r >= prevR, $"Lightwarp R must be monotonic non-decreasing at x={x}: {r} < {prevR}");
            prevR = r;
        }
        Assert.Equal(58, warp[dataOffset + 2]);            // x=0 R
        Assert.Equal(66, warp[dataOffset + 255 * 3 + 2]);  // x=255 R

        // VMT emits $color2 "[0.94 0.94 0.94]" and $nodecal "1"
        string vmt = VmtGenerator.GenerateAnimeCharacterVmt("models/survivors/manikin/v0103", "body", enableAlphaTest: false);
        Assert.Contains("\"$color2\" \"[0.94 0.94 0.94]\"", vmt);
        Assert.Contains("\"$nodecal\" \"1\"", vmt);
    }

    // -------------------------------------------------------------------------
    // Fix 2: 4 Valve-Spec VGUI Portraits (panel 128x128, incap 256x128, lobby/select 256x256)
    // -------------------------------------------------------------------------
    [Fact]
    public void Fix2_FourVguiTextures_MatchValveSpecs_AndIncapKeepsOuterTransparentAndBustAboveRedBar()
    {
        byte[] brightPortraitPng = BakedBundleAndMaterialTests.CreateTinyValidPng(240, 210, 195, 255);

        // 1. Standing HUD panel: 128x128 BGRA8888
        byte[] panelVtf = VtfWriter.CreateVguiPanelVtf(brightPortraitPng);
        var (pw, ph, pFmt) = ReadVtfHeader(panelVtf);
        Assert.Equal(128, pw);
        Assert.Equal(128, ph);
        Assert.Equal(VtfImageFormat.Bgra8888, pFmt);

        // 2. Incapacitated HUD card: 256x128 BGRA8888
        byte[] incapVtf = VtfWriter.CreateVguiIncapVtf(brightPortraitPng);
        var (iw, ih, iFmt) = ReadVtfHeader(incapVtf);
        Assert.Equal(256, iw);
        Assert.Equal(128, ih);
        Assert.Equal(VtfImageFormat.Bgra8888, iFmt);

        int incapOff = VtfWriter.HeaderSizeV72;
        Assert.Equal(incapOff + 256 * 128 * 4, incapVtf.Length);

        (byte B, byte G, byte R, byte A) GetIncapPixel(int x, int y)
        {
            int idx = incapOff + (y * 256 + x) * 4;
            return (incapVtf[idx], incapVtf[idx + 1], incapVtf[idx + 2], incapVtf[idx + 3]);
        }

        // Outer margin strictly transparent (A=0)
        Assert.Equal(0, GetIncapPixel(0, 0).A);
        Assert.Equal(0, GetIncapPixel(5, 64).A);
        Assert.Equal(0, GetIncapPixel(250, 64).A);
        Assert.Equal(0, GetIncapPixel(128, 124).A);
        Assert.Equal(0, GetIncapPixel(150, 5).A);

        // Upper-left 1:1 bust (x=20..82, y=0..62) peeks above card edge (y=0..17) and is bright/opaque
        var bustCenter = GetIncapPixel(51, 31);
        Assert.True(bustCenter.A > 200, $"Expected opaque bust pixel at (51,31), got A={bustCenter.A}");
        Assert.True(bustCenter.R > 100, $"Expected visible portrait bust at (51,31), got R={bustCenter.R}");
        var bustPeekTop = GetIncapPixel(51, 10);
        Assert.True(bustPeekTop.A > 200, "1:1 bust top must peek cleanly above y=18 card edge.");

        // Red health bar zone (y=65..83) inside lower dark HUD slot (x=18..224, y=62..114) stays dark (no portrait overlap)
        var barSlotLeft = GetIncapPixel(51, 72);
        Assert.True(barSlotLeft.A > 200);
        Assert.True(barSlotLeft.R < 35 && barSlotLeft.G < 35 && barSlotLeft.B < 35,
            $"Health bar zone (51,72) must remain dark HUD slot without face overlap, got RGB=({barSlotLeft.R},{barSlotLeft.G},{barSlotLeft.B})");

        // 1px crimson divider at y=84
        var divider = GetIncapPixel(120, 84);
        Assert.True(divider.R > divider.G * 2 && divider.R > 80,
            $"Expected crimson divider at y=84, got RGB=({divider.R},{divider.G},{divider.B})");

        // 3. Lobby & Select cards: 256x256 BGRA8888
        byte[] lobbySelectVtf = VtfWriter.CreateVguiLobbyOrSelectVtf(brightPortraitPng);
        var (lw, lh, lFmt) = ReadVtfHeader(lobbySelectVtf);
        Assert.Equal(256, lw);
        Assert.Equal(256, lh);
        Assert.Equal(VtfImageFormat.Bgra8888, lFmt);

        // 4. All 8 survivors expose distinct s_panel_lobby_* names
        var lobbyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in SurvivorTemplateCatalog.All)
        {
            Assert.StartsWith("s_panel_lobby_", info.VguiLobbyName, StringComparison.OrdinalIgnoreCase);
            Assert.True(lobbyNames.Add(info.VguiLobbyName), $"Duplicate VguiLobbyName: {info.VguiLobbyName}");
        }
        Assert.Equal(8, lobbyNames.Count);
    }

    // -------------------------------------------------------------------------
    // Fix 3: Lower-limb +X (len,0,0) Zero Lateral Offset + Proportions Foot IK Release + Leg PhysBone <= 12 deg
    // -------------------------------------------------------------------------
    [Fact]
    public void Fix3_LowerLimbPurePlusX_ProportionsReleasesFootIk_AndLegPhysBoneClampedTo12Deg()
    {
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);

        // Attach a leg ribbon/garter PhysBone chain directly under LeftUpperLeg with wide 35 deg limit
        int lThighIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.LeftUpperLeg).Index;
        int legRibbon0 = scene.Bones.Count;
        scene.Bones.Add(new AvatarBone
        {
            Index = legRibbon0,
            Name = "LegGarter_L_0",
            ParentIndex = lThighIdx,
            WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(-0.11f, 0.62f, 0.02f)),
            IsSpringBone = true
        });
        int legRibbon1 = scene.Bones.Count;
        scene.Bones.Add(new AvatarBone
        {
            Index = legRibbon1,
            Name = "LegGarter_L_1",
            ParentIndex = legRibbon0,
            WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(-0.11f, 0.48f, 0.02f)),
            IsSpringBone = true
        });
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = legRibbon0,
            LimitType = "Angle",
            MaxAngleX = 35f,
            Pull = 0.25f,
            Spring = 0.25f,
            Stiffness = 0.20f
        });

        // Skin triangles to leg ribbon bones so they are active
        var body = scene.MeshParts[0];
        foreach (int bi in new[] { legRibbon0, legRibbon1 })
        {
            Vector3 p = scene.Bones[bi].WorldMatrix.Translation;
            int start = body.Vertices.Count;
            body.Vertices.Add(new AvatarVertex { Position = p, Normal = Vector3.UnitZ, Weights = BoneWeight4.Single(bi) });
            body.Vertices.Add(new AvatarVertex { Position = p + new Vector3(0.01f, 0f, 0f), Normal = Vector3.UnitZ, Weights = BoneWeight4.Single(bi) });
            body.Vertices.Add(new AvatarVertex { Position = p + new Vector3(0f, 0.01f, 0f), Normal = Vector3.UnitZ, Weights = BoneWeight4.Single(bi) });
            body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = start, VertexCount = 3 });
        }

        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            EnableProportionTrick = true,
            EnableJiggleBones = true
        };
        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        var byName = retargeted.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        // 1. Calf and Foot local translations strictly along +X (len, 0, 0) with zero Y/Z lateral drift
        foreach (string legBone in new[]
        {
            "ValveBiped.Bip01_L_Calf",
            "ValveBiped.Bip01_R_Calf",
            "ValveBiped.Bip01_L_Foot",
            "ValveBiped.Bip01_R_Foot"
        })
        {
            Assert.True(byName.TryGetValue(legBone, out var b), $"Missing bone {legBone}");
            Assert.True(b!.LocalPosition.X > 1.0f, $"{legBone} must have positive +X bone length, got {b.LocalPosition}");
            Assert.True(MathF.Abs(b.LocalPosition.Y) < 1e-4f, $"{legBone} must have zero Y lateral offset, got {b.LocalPosition.Y}");
            Assert.True(MathF.Abs(b.LocalPosition.Z) < 1e-4f, $"{legBone} must have zero Z lateral offset, got {b.LocalPosition.Z}");
        }

        // 2. Proportions sequence releases rfoot/lfoot IK rules while keeping no $IKAutoPlayLock on feet,
        //    and leg-attached PhysBone jigglebone angle_constraint in QC is clamped <= 12 deg.
        var manifest = SmdWriter.ExportAll(retargeted, Path.Combine(_tempDir, "fix3"), new Dictionary<int, string> { [0] = "body" }, splitForStudioMdl: false);
        var (qcText, _) = QcGenerator.BuildSurvivorQcText(retargeted, manifest, options, "models/survivors/manikin/fix3", "declare_teenangst.qci");

        int jiggleIdx = qcText.IndexOf("$JiggleBone \"LegGarter_L_0\"", StringComparison.OrdinalIgnoreCase);
        Assert.True(jiggleIdx >= 0, "Expected $JiggleBone \"LegGarter_L_0\" in QC.");
        int jiggleEnd = qcText.IndexOf("\n}", jiggleIdx, StringComparison.Ordinal);
        string jiggleBlock = qcText[jiggleIdx..(jiggleEnd + 2)];
        var angleMatch = Regex.Match(jiggleBlock, @"angle_constraint\s+([0-9.]+)");
        Assert.True(angleMatch.Success, $"Expected angle_constraint in LegGarter_L_0 jiggle block:\n{jiggleBlock}");
        float emittedAngle = float.Parse(angleMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(emittedAngle <= 12.01f, $"Leg PhysBone angle_constraint must be <= 12 deg, got {emittedAngle:F2}");

        string propRel = QcGenerator.BuildProportionsModelRelPath(SurvivorKind.Zoey, "models/survivors/manikin/fix3");
        string propQc = QcGenerator.BuildProportionsCompanionQcText(retargeted, manifest, propRel);
        int propIdx = propQc.IndexOf("$Sequence \"proportions\"", StringComparison.Ordinal);
        Assert.True(propIdx >= 0, "Expected $Sequence \"proportions\" block in companion proportions QC.");
        int propEnd = propQc.IndexOf('}', propIdx);
        string propBlock = propQc[propIdx..(propEnd + 1)];
        Assert.Contains("ikrule \"rfoot\" release", propBlock);
        Assert.Contains("ikrule \"lfoot\" release", propBlock);
        Assert.Contains($"$IncludeModel \"{propRel}\"", qcText);
        Assert.DoesNotContain("$IKAutoPlayLock \"rfoot\"", qcText);
        Assert.DoesNotContain("$IKAutoPlayLock \"lfoot\"", qcText);
    }

    // -------------------------------------------------------------------------
    // Fix 4: Unconditional 4,500-tri AlwaysVisible $Body Chunking + Zero-Scale Subtree Culling + $nodecal 1
    // -------------------------------------------------------------------------
    [Fact]
    public void Fix4_Unconditional4500TriAlwaysVisibleChunking_ZeroScaleBoneCulling_AndNoDecalVmt()
    {
        // Part A: 13,000-tri AlwaysVisible mesh splits into 3 $Body chunks even with splitForStudioMdl: false
        var highPoly = BuildHighPolyAlwaysVisibleModel(13_000);
        string chunkDir = Path.Combine(_tempDir, "fix4_chunks");
        var manifest = SmdWriter.ExportAll(
            highPoly,
            chunkDir,
            new Dictionary<int, string> { [0] = "dress" },
            splitForStudioMdl: false);

        Assert.Equal(13_000, manifest.TotalExportedTriangles);
        Assert.Equal(3, manifest.AlwaysVisibleChunks.Count);
        int sumTris = 0;
        foreach (string chunkFile in manifest.AlwaysVisibleChunks)
        {
            int chunkTris = CountSmdTriangles(Path.Combine(chunkDir, chunkFile));
            Assert.True(chunkTris > 0 && chunkTris <= SmdWriter.MaxTrianglesPerBodyModelChunk,
                $"Chunk '{chunkFile}' has {chunkTris} tris, exceeding {SmdWriter.MaxTrianglesPerBodyModelChunk}.");
            sumTris += chunkTris;
        }
        Assert.Equal(13_000, sumTris);

        // Part B: Zero-scale bone subtree (e.g. VRChat toggled-off clothing parent with LocalScale = 0)
        // has its skinned triangles stripped cleanly while normal triangles survive intact
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        int chestIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.Chest).Index;
        int hiddenRoot = scene.Bones.Count;
        scene.Bones.Add(new AvatarBone
        {
            Index = hiddenRoot,
            Name = "HiddenAccessory_Root",
            ParentIndex = chestIdx,
            LocalScale = Vector3.Zero,
            WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(0f, 1.25f, 0.10f))
        });
        int hiddenChild = scene.Bones.Count;
        scene.Bones.Add(new AvatarBone
        {
            Index = hiddenChild,
            Name = "HiddenAccessory_Child",
            ParentIndex = hiddenRoot,
            LocalScale = Vector3.One, // Child inherits zero scale from parent!
            WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(0f, 1.20f, 0.14f))
        });

        var mixedPart = new AvatarMeshPart { Name = "MixedOutfit", DefaultActive = true };
        // 2 normal triangles weighted to Chest
        AddTri(mixedPart, new Vector3(0f, 1.25f, 0.08f), new Vector3(0.05f, 1.25f, 0.08f), new Vector3(0f, 1.30f, 0.08f), BoneWeight4.Single(chestIdx));
        AddTri(mixedPart, new Vector3(0f, 1.25f, 0.08f), new Vector3(-0.05f, 1.25f, 0.08f), new Vector3(0f, 1.30f, 0.08f), BoneWeight4.Single(chestIdx));
        // 3 hidden triangles weighted to zero-scale root & inherited zero-scale child
        AddTri(mixedPart, new Vector3(0f, 1.25f, 0.10f), new Vector3(0.05f, 1.25f, 0.10f), new Vector3(0f, 1.30f, 0.10f), BoneWeight4.Single(hiddenRoot));
        AddTri(mixedPart, new Vector3(0f, 1.20f, 0.14f), new Vector3(0.05f, 1.20f, 0.14f), new Vector3(0f, 1.25f, 0.14f), BoneWeight4.Single(hiddenChild));
        AddTri(mixedPart, new Vector3(0f, 1.20f, 0.14f), new Vector3(-0.05f, 1.20f, 0.14f), new Vector3(0f, 1.25f, 0.14f), BoneWeight4.Single(hiddenChild));
        mixedPart.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = mixedPart.Vertices.Count });
        scene.MeshParts.Add(mixedPart);

        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey });
        var outMixed = retargeted.MeshParts.Single(p => p.Name == "MixedOutfit");
        Assert.Equal(6, outMixed.Vertices.Count); // Only the 2 normal triangles (6 verts) survive; 3 zero-scale tris stripped!

        // Part C: All character VMTs carry $nodecal "1"
        string opaqueVmt = VmtGenerator.GenerateAnimeCharacterVmt("models/survivors/manikin/fix4", "body", enableAlphaTest: false);
        string cutoutVmt = VmtGenerator.GenerateAnimeCharacterVmt("models/survivors/manikin/fix4", "lace", enableAlphaTest: true);
        Assert.Contains("\"$nodecal\" \"1\"", opaqueVmt);
        Assert.Contains("\"$nodecal\" \"1\"", cutoutVmt);
    }

    // -------------------------------------------------------------------------
    // Fix 5: Per-Part FirstPersonArmPartOverrides & Per-Chain PhysBoneChainOverrides (Positive & Negative Toggles)
    // -------------------------------------------------------------------------
    [Fact]
    public void Fix5_PerPartFirstPersonAndPerChainPhysBoneOverrides_SupportBothPositiveAndNegativeToggles()
    {
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        int headIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.Head).Index;
        int hipsIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.Hips).Index;
        int lLowerArmIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.LeftLowerArm).Index;
        int rLowerArmIdx = scene.Bones.First(b => b.HumanoidRole == HumanoidBone.RightLowerArm).Index;

        // Add material 1 for outer sleeve part
        scene.Materials.Add(new AvatarMaterial { Index = 1, Name = "OuterSleeveMat", BaseColor = Vector4.One });
        var sleevePart = new AvatarMeshPart { Name = "Coat_WideSleeves", DefaultActive = true };
        Vector3 lArmPos = scene.Bones[lLowerArmIdx].WorldMatrix.Translation;
        Vector3 rArmPos = scene.Bones[rLowerArmIdx].WorldMatrix.Translation;
        for (int k = 0; k < 4; k++)
        {
            // Wide outer coat sleeves (> 3.2" / 8.1cm radial distance from forearm bone axis)
            AddTri(sleevePart, lArmPos + new Vector3(0, -0.12f, k * 0.01f), lArmPos + new Vector3(0.06f, -0.12f, k * 0.01f), lArmPos + new Vector3(0, 0.12f, k * 0.01f), BoneWeight4.Single(lLowerArmIdx));
            AddTri(sleevePart, rArmPos + new Vector3(0, -0.12f, k * 0.01f), rArmPos + new Vector3(-0.06f, -0.12f, k * 0.01f), rArmPos + new Vector3(0, 0.12f, k * 0.01f), BoneWeight4.Single(rLowerArmIdx));
        }
        sleevePart.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 1, StartVertex = 0, VertexCount = sleevePart.Vertices.Count });
        scene.MeshParts.Add(sleevePart);

        // Add 2 PhysBone chains: front bangs (default OFF) and back skirt (default ON)
        int bangs0 = scene.Bones.Count;
        scene.Bones.Add(new AvatarBone { Index = bangs0, Name = "Hair_Front_0", ParentIndex = headIdx, WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(0f, 1.56f, 0.09f)), IsSpringBone = true });
        int bangs1 = scene.Bones.Count;
        scene.Bones.Add(new AvatarBone { Index = bangs1, Name = "Hair_Front_1", ParentIndex = bangs0, WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(0f, 1.50f, 0.10f)), IsSpringBone = true });
        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = bangs0, LimitType = "Angle", MaxAngleX = 18f });

        int skirt0 = scene.Bones.Count;
        scene.Bones.Add(new AvatarBone { Index = skirt0, Name = "Skirt_Back_0", ParentIndex = hipsIdx, WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(0f, 0.80f, -0.10f)), IsSpringBone = true });
        int skirt1 = scene.Bones.Count;
        scene.Bones.Add(new AvatarBone { Index = skirt1, Name = "Skirt_Back_1", ParentIndex = skirt0, WorldMatrix = Matrix4x4.CreateTranslation(new Vector3(0f, 0.58f, -0.12f)), IsSpringBone = true });
        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = skirt0, LimitType = "Angle", MaxAngleX = 30f });

        var bodyPart = scene.MeshParts[0];
        foreach (int bi in new[] { bangs0, bangs1, skirt0, skirt1 })
        {
            Vector3 p = scene.Bones[bi].WorldMatrix.Translation;
            int start = bodyPart.Vertices.Count;
            AddTri(bodyPart, p, p + new Vector3(0.01f, 0, 0), p + new Vector3(0, 0.01f, 0), BoneWeight4.Single(bi));
            bodyPart.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = start, VertexCount = 3 });
        }

        // Verify inspection helpers reflect smart defaults
        var recommended1p = AvatarRetargetPipeline.BuildFirstPersonRecommendedPartNames(scene);
        Assert.Contains(bodyPart.Name, recommended1p);
        Assert.DoesNotContain("Coat_WideSleeves", recommended1p);

        var inspectedChains = AvatarRetargetPipeline.InspectPhysBoneChains(scene);
        var bangsInfo = inspectedChains.Single(c => c.RootBoneName == "Hair_Front_0");
        var skirtInfo = inspectedChains.Single(c => c.RootBoneName == "Skirt_Back_0");
        Assert.True(bangsInfo.DefaultEnabled); // v0.15.2: all active PhysBone chains enabled by default
        Assert.True(skirtInfo.DefaultEnabled);

        // Positive & negative overrides simultaneously + Clone() preservation
        var opts = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            GenerateFirstPersonArms = true,
            EnableJiggleBones = true,
            FirstPersonArmPartOverrides =
            {
                ["Coat_WideSleeves"] = true,  // opt-in outer sleeve
                [bodyPart.Name] = false       // opt-out bare body
            },
            PhysBoneChainOverrides =
            {
                ["Hair_Front_0"] = true,      // opt-in bangs
                ["Skirt_Back_0"] = false      // opt-out skirt
            }
        };
        var cloned = opts.Clone();
        Assert.True(cloned.FirstPersonArmPartOverrides["Coat_WideSleeves"]);
        Assert.False(cloned.FirstPersonArmPartOverrides[bodyPart.Name]);
        Assert.True(cloned.PhysBoneChainOverrides["Hair_Front_0"]);
        Assert.False(cloned.PhysBoneChainOverrides["Skirt_Back_0"]);

        var retargeted = new AvatarRetargetPipeline().Process(scene, cloned);

        // First-person arms now contain ONLY Coat_WideSleeves (mat 1), NOT bodyPart (mat 0)
        Assert.NotNull(retargeted.ViewmodelArmsMesh);
        Assert.Contains(retargeted.ViewmodelArmsMesh!.SubMeshes, sm => sm.MaterialIndex == 1);
        Assert.DoesNotContain(retargeted.ViewmodelArmsMesh.SubMeshes, sm => sm.MaterialIndex == 0);

        // PhysBones now enable Hair_Front_0 chain and disable Skirt_Back_0 chain
        Assert.Contains(retargeted.ProportionSkeleton, b => b.Name.StartsWith("Hair_Front", StringComparison.OrdinalIgnoreCase) && b.IsJiggleBone);
        Assert.DoesNotContain(retargeted.ProportionSkeleton, b => b.Name.StartsWith("Skirt_Back", StringComparison.OrdinalIgnoreCase) && b.IsJiggleBone);
    }

    // -------------------------------------------------------------------------
    // Fix 6: All 8 Survivors Sequence Alignment & ragdoll Index + v_arms $BoneMerge
    // -------------------------------------------------------------------------
    [Fact]
    public void Fix6_AllEightSurvivors_ExactSequenceCountsAndRagdollSlots_AndViewmodelBoneMerge()
    {
        // Official L4D2 update/pak01_dir.vpk root MDL numlocalseq counts:
        // 6 survivors have numlocalseq == 2 (codename + ragdoll) with 0 $DeclareSequence;
        // Francis (biker) has 1016 (ragdoll at 13) and Louis (manager) has 1013 (ragdoll at 10).
        // Proportions lives in the companion $IncludeModel placed LAST (zero collision with XDReanimsBase seq 923+).
        var expectedSpecs = new (SurvivorKind Kind, int TotalSequences, int RagdollIndex)[]
        {
            (SurvivorKind.Zoey,      2,    1),
            (SurvivorKind.Bill,      2,    1),
            (SurvivorKind.Francis,  1016, 13),
            (SurvivorKind.Louis,    1013, 10),
            (SurvivorKind.Rochelle,  2,    1),
            (SurvivorKind.Nick,      2,    1),
            (SurvivorKind.Ellis,     2,    1),
            (SurvivorKind.Coach,     2,    1)
        };

        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        var pipeline = new AvatarRetargetPipeline();
        var seqDeclRegex = new Regex(@"^\s*\$(?:Sequence|DeclareSequence)\s+""?([^""\s]+)""?", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        foreach (var (kind, expectedTotalSeq, expectedRagdollIdx) in expectedSpecs)
        {
            var options = new ConvertOptions
            {
                TargetSurvivor = kind,
                EnableProportionTrick = true,
                GenerateFirstPersonArms = true
            };
            var retargeted = pipeline.Process(scene, options);
            var info = SurvivorTemplateCatalog.Get(kind);
            string workDir = Path.Combine(_tempDir, $"fix6_{info.Codename}");
            var manifest = SmdWriter.ExportAll(retargeted, workDir, new Dictionary<int, string> { [0] = "body" }, splitForStudioMdl: false);

            string qciText = SurvivorTemplateCatalog.ReadDeclareSequencesQci(kind);
            string matSubDir = $"models/survivors/manikin/{info.Codename}";
            var (qcText, _) = QcGenerator.BuildSurvivorQcText(
                retargeted, manifest, options, matSubDir, $"declare_{info.Codename}.qci");

            // Expand $Include "declare_<codename>.qci" in-place when present (Francis & Louis)
            string expandedQc = qcText.Replace($"$Include \"declare_{info.Codename}.qci\"", qciText, StringComparison.OrdinalIgnoreCase);

            var seqNames = new List<string>();
            foreach (string line in expandedQc.Split('\n'))
            {
                var m = seqDeclRegex.Match(line);
                if (m.Success)
                {
                    seqNames.Add(m.Groups[1].Value);
                }
            }

            Assert.Equal(expectedTotalSeq, seqNames.Count);
            Assert.Equal(info.Codename, seqNames[0]);
            Assert.Equal("ragdoll", seqNames[expectedRagdollIdx]);
            Assert.DoesNotContain("proportions", seqNames);

            string propRel = QcGenerator.BuildProportionsModelRelPath(kind, matSubDir);
            int animIdx = qcText.IndexOf($"$IncludeModel \"survivors/anim_{info.AnimSet}.mdl\"", StringComparison.Ordinal);
            int gestIdx = qcText.IndexOf($"$IncludeModel \"survivors/gestures_{info.AnimSet}.mdl\"", StringComparison.Ordinal);
            int propInclIdx = qcText.IndexOf($"$IncludeModel \"{propRel}\"", StringComparison.Ordinal);
            Assert.True(animIdx >= 0 && gestIdx > animIdx && propInclIdx > gestIdx,
                $"[{kind}] Companion proportions $IncludeModel must appear LAST after anim_* and gestures_*.");

            if (kind == SurvivorKind.Francis)
            {
                Assert.Contains("a_zero_delta", expandedQc);
                Assert.Equal("francis_AimMatrix_Rifle_Running", seqNames[10]);
            }

            // Viewmodel QC must emit $BoneMerge for ValveBiped.* bones in ViewmodelSkeleton
            string vmQc = QcGenerator.BuildViewmodelQcText(retargeted, manifest.ViewmodelArmsChunks, $"models/survivors/manikin/{info.Codename}");
            Assert.Contains("$BoneMerge \"ValveBiped.Bip01_L_Hand\"", vmQc);
            Assert.Contains("$BoneMerge \"ValveBiped.Bip01_R_Hand\"", vmQc);
            Assert.Contains("$BoneMerge \"ValveBiped.Bip01_L_Forearm\"", vmQc);
            Assert.Contains("$BoneMerge \"ValveBiped.Bip01_R_Forearm\"", vmQc);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------
    private static (int Width, int Height, VtfImageFormat Format) ReadVtfHeader(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var br = new BinaryReader(ms);
        br.ReadUInt32(); // sig
        br.ReadUInt32(); // ver major
        br.ReadUInt32(); // ver minor
        br.ReadUInt32(); // header size
        int w = br.ReadUInt16();
        int h = br.ReadUInt16();
        br.ReadUInt32(); // flags
        br.ReadUInt16(); // frames
        br.ReadUInt16(); // firstFrame
        br.ReadUInt32(); // pad
        br.ReadSingle(); br.ReadSingle(); br.ReadSingle(); // reflectivity
        br.ReadUInt32(); // pad
        br.ReadSingle(); // bumpmapScale
        var fmt = (VtfImageFormat)br.ReadInt32();
        return (w, h, fmt);
    }

    private static RetargetedModel BuildHighPolyAlwaysVisibleModel(int triangleCount)
    {
        var pelvis = new SmdBone
        {
            Id = 0,
            Name = "ValveBiped.Bip01_Pelvis",
            ParentId = -1,
            LocalPosition = new Vector3(0f, 0f, 36f)
        };
        var part = new RetargetedMeshPart
        {
            Name = "HighPolyAlwaysVisible",
            ExportMode = PartExportMode.AlwaysVisible
        };

        for (int t = 0; t < triangleCount; t++)
        {
            float fx = (t % 200) * 0.05f;
            float fy = (t / 200) * 0.05f;
            part.Vertices.Add(new RetargetedVertex { Position = new Vector3(fx, fy, 36f), Normal = Vector3.UnitZ, Uv = new Vector2(0f, 0f), Bone0 = 0, Weight0 = 1f, LinkCount = 1 });
            part.Vertices.Add(new RetargetedVertex { Position = new Vector3(fx + 0.04f, fy, 36f), Normal = Vector3.UnitZ, Uv = new Vector2(0.5f, 0f), Bone0 = 0, Weight0 = 1f, LinkCount = 1 });
            part.Vertices.Add(new RetargetedVertex { Position = new Vector3(fx, fy + 0.04f, 36f), Normal = Vector3.UnitZ, Uv = new Vector2(0f, 0.5f), Bone0 = 0, Weight0 = 1f, LinkCount = 1 });
        }

        part.SubMeshes.Add(new RetargetedSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = part.Vertices.Count });

        var model = new RetargetedModel(viewmodelArmsMesh: null)
        {
            Survivor = SurvivorTemplateCatalog.Get(SurvivorKind.Zoey)
        };
        model.ReferenceSkeleton.Add(pelvis);
        model.ProportionSkeleton.Add(pelvis);
        model.MeshParts.Add(part);
        model.Materials.Add(new AvatarMaterial { Index = 0, Name = "Dress" });
        return model;
    }

    private static int CountSmdTriangles(string smdPath)
    {
        string[] lines = File.ReadAllLines(smdPath);
        int i = Array.FindIndex(lines, l => l.Trim().Equals("triangles", StringComparison.OrdinalIgnoreCase));
        if (i < 0) return 0;
        i++;
        int count = 0;
        while (i < lines.Length)
        {
            string line = lines[i].Trim();
            if (line.Equals("end", StringComparison.OrdinalIgnoreCase)) break;
            if (string.IsNullOrEmpty(line)) { i++; continue; }
            count++;
            i += 4;
        }
        return count;
    }

    private static void AddTri(AvatarMeshPart part, Vector3 a, Vector3 b, Vector3 c, BoneWeight4 weight)
    {
        part.Vertices.Add(new AvatarVertex { Position = a, Normal = Vector3.UnitZ, Uv = new Vector2(0f, 0f), Weights = weight });
        part.Vertices.Add(new AvatarVertex { Position = b, Normal = Vector3.UnitZ, Uv = new Vector2(1f, 0f), Weights = weight });
        part.Vertices.Add(new AvatarVertex { Position = c, Normal = Vector3.UnitZ, Uv = new Vector2(0f, 1f), Weights = weight });
    }
}
