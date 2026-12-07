using System.Buffers.Binary;
using Manikin.Core.Compiler;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Manikin.Core.SourceEngine;
using StbImageWriteSharp;
using Xunit;

namespace Manikin.Tests;

public sealed class Stage2APortraitStudioTests
{
    private static byte[] CreateSyntheticPng(int w, int h, Func<int, int, (byte R, byte G, byte B, byte A)> pixelFn)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                var (r, g, b, a) = pixelFn(x, y);
                int o = (y * w + x) * 4;
                rgba[o + 0] = r;
                rgba[o + 1] = g;
                rgba[o + 2] = b;
                rgba[o + 3] = a;
            }
        }
        using var ms = new MemoryStream();
        new ImageWriter().WritePng(rgba, w, h, ColorComponents.RedGreenBlueAlpha, ms);
        return ms.ToArray();
    }

    private static byte[] CreateSyntheticJpg(int w, int h, Func<int, int, (byte R, byte G, byte B)> pixelFn)
    {
        byte[] rgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                var (r, g, b) = pixelFn(x, y);
                int o = (y * w + x) * 3;
                rgb[o + 0] = r;
                rgb[o + 1] = g;
                rgb[o + 2] = b;
            }
        }
        using var ms = new MemoryStream();
        new ImageWriter().WriteJpg(rgb, w, h, ColorComponents.RedGreenBlue, ms, 95);
        return ms.ToArray();
    }

    [Fact]
    public void BackgroundPresets_SolidGradientAndTransparent_CompositeCleanly()
    {
        // Transparent cutout avatar: opaque cyan circle in center, transparent corners
        byte[] cutoutPng = CreateSyntheticPng(128, 128, (x, y) =>
        {
            float dx = x - 64f;
            float dy = y - 64f;
            return dx * dx + dy * dy <= 34f * 34f
                ? ((byte)40, (byte)220, (byte)200, (byte)255)
                : ((byte)0, (byte)0, (byte)0, (byte)0);
        });

        // 1. Solid custom hex background (#3366CC)
        var solidCfg = new VguiPortraitSettings
        {
            SourceMode = PortraitSourceMode.Captured3D,
            BackgroundPreset = PortraitBackgroundPreset.SolidColor,
            CustomBackgroundHex = "#3366CC"
        };
        var solidSlots = VguiPortraitComposer.ComposeAllFourSlots(cutoutPng, null, solidCfg);
        // Sample background pixel inside rounded corner (x=12, y=12) on 128x128 panel
        int bgOff = (12 * 128 + 12) * 4;
        Assert.InRange(solidSlots.PanelRgba[bgOff + 0], (byte)48, (byte)55);   // R ~ 0x33 (51)
        Assert.InRange(solidSlots.PanelRgba[bgOff + 1], (byte)98, (byte)106);  // G ~ 0x66 (102)
        Assert.InRange(solidSlots.PanelRgba[bgOff + 2], (byte)200, (byte)208); // B ~ 0xCC (204)
        Assert.Equal(255, solidSlots.PanelRgba[bgOff + 3]);

        // Sample center foreground pixel (x=64, y=64): cyan avatar preserved
        int fgOff = (64 * 128 + 64) * 4;
        Assert.InRange(solidSlots.PanelRgba[fgOff + 1], (byte)210, (byte)225);

        // 2. WarmAmberBacklight gradient has warmer red channel than DeepTealNightFog
        var amberSlots = VguiPortraitComposer.ComposeAllFourSlots(cutoutPng, null, new VguiPortraitSettings
        {
            BackgroundPreset = PortraitBackgroundPreset.WarmAmberBacklight
        });
        var tealSlots = VguiPortraitComposer.ComposeAllFourSlots(cutoutPng, null, new VguiPortraitSettings
        {
            BackgroundPreset = PortraitBackgroundPreset.DeepTealNightFog
        });
        Assert.True(amberSlots.PanelRgba[bgOff + 0] > tealSlots.PanelRgba[bgOff + 0],
            "WarmAmberBacklight should have stronger red warmth than DeepTealNightFog.");
        Assert.True(tealSlots.PanelRgba[bgOff + 2] > amberSlots.PanelRgba[bgOff + 2],
            "DeepTealNightFog should have stronger blue-teal tone than WarmAmberBacklight.");

        // 3. Transparent preset preserves alpha=0 outside character silhouette on Panel, Lobby, Select
        var transSlots = VguiPortraitComposer.ComposeAllFourSlots(cutoutPng, null, new VguiPortraitSettings
        {
            BackgroundPreset = PortraitBackgroundPreset.Transparent
        });
        Assert.Equal(0, transSlots.PanelRgba[bgOff + 3]);
        Assert.Equal(255, transSlots.PanelRgba[fgOff + 3]);
        Assert.Equal(0, transSlots.LobbyRgba[(12 * 256 + 12) * 4 + 3]);
        Assert.Equal(0, transSlots.SelectRgba[(12 * 256 + 12) * 4 + 3]);
    }

    [Fact]
    public void LocalPngAndJpg_ZoomAndPanFraming_ProducesExactFourSlotDimensions()
    {
        // Wide landscape JPG: left half red, right half blue
        byte[] wideJpg = CreateSyntheticJpg(240, 120, (x, y) =>
            x < 120 ? ((byte)230, (byte)30, (byte)30) : ((byte)30, (byte)60, (byte)235));

        var panLeft = new VguiPortraitSettings
        {
            SourceMode = PortraitSourceMode.LocalImage,
            Zoom = 1.6f,
            PanX = 0.55f, // shifts left-half red content toward center
            PanY = 0f
        };
        var panRight = new VguiPortraitSettings
        {
            SourceMode = PortraitSourceMode.LocalImage,
            Zoom = 1.6f,
            PanX = -0.55f, // shifts right-half blue content toward center
            PanY = 0f
        };

        var leftEncoded = VguiPortraitComposer.ComposeAndEncodeAll(wideJpg, null, panLeft);
        var rightEncoded = VguiPortraitComposer.ComposeAndEncodeAll(wideJpg, null, panRight);

        // Verify all 4 VTF headers match exact Valve L4D2 dimensions
        AssertVtfHeader(leftEncoded.PanelVtf, 128, 128);
        AssertVtfHeader(leftEncoded.IncapVtf, 256, 128);
        AssertVtfHeader(leftEncoded.LobbyVtf, 256, 256);
        AssertVtfHeader(leftEncoded.SelectVtf, 256, 256);
        Assert.True(leftEncoded.AddonImageJpg.Length > 500);

        // Verify pan actually shifts sampled image pixels
        var leftPanel = SourceVtfReader.Decode(leftEncoded.PanelVtf);
        var rightPanel = SourceVtfReader.Decode(rightEncoded.PanelVtf);
        int centerOff = (64 * 128 + 64) * 4;
        Assert.True(leftPanel.RgbaBytes[centerOff + 0] > 180 && leftPanel.RgbaBytes[centerOff + 2] < 80,
            "Positive PanX should bring the left red half into center.");
        Assert.True(rightPanel.RgbaBytes[centerOff + 2] > 180 && rightPanel.RgbaBytes[centerOff + 0] < 80,
            "Negative PanX should bring the right blue half into center.");
    }

    [Fact]
    public void IncapPortrait_CustomOverrideAndInjuredTintToggle_WorkCorrectly()
    {
        byte[] mainGreen = CreateSyntheticPng(128, 128, (_, _) => ((byte)40, (byte)200, (byte)60, (byte)255));
        byte[] incapYellow = CreateSyntheticPng(128, 128, (_, _) => ((byte)235, (byte)215, (byte)40, (byte)255));

        var tintedDefault = VguiPortraitComposer.ComposeAllFourSlots(mainGreen, null, new VguiPortraitSettings
        {
            UseCustomIncapImage = false,
            ApplyIncapInjuredTint = true
        });
        var customUntinted = VguiPortraitComposer.ComposeAllFourSlots(mainGreen, incapYellow, new VguiPortraitSettings
        {
            UseCustomIncapImage = true,
            ApplyIncapInjuredTint = false
        });

        // Bust center inside 256x128 incap card is at x=51, y=31 (bust box x=20..82, y=0..62)
        int bustOff = (31 * 256 + 51) * 4;
        // Outer margin (x=2, y=2) must remain A=0 per Valve spec
        Assert.Equal(0, tintedDefault.IncapRgba[(2 * 256 + 2) * 4 + 3]);
        Assert.Equal(0, customUntinted.IncapRgba[(2 * 256 + 2) * 4 + 3]);

        // Custom untinted incap should preserve bright yellow bust (R>220, G>200)
        Assert.True(customUntinted.IncapRgba[bustOff + 0] > 215);
        Assert.True(customUntinted.IncapRgba[bustOff + 1] > 195);
        // Default tinted green should have much lower red than custom yellow
        Assert.True(customUntinted.IncapRgba[bustOff + 0] > tintedDefault.IncapRgba[bustOff + 0] + 100);
    }

    [Fact]
    public void WorkspaceProfile_PortraitSettingsAndCachedIncapPath_RoundTripCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"manikin-stage2a-prof-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string profilePath = Path.Combine(tempDir, "workspace-profile.json");
            var profile = WorkspaceProfile.CreateDefault();
            var active = profile.GetActivePreset();

            byte[] dummyIncap = CreateSyntheticPng(16, 16, (_, _) => ((byte)200, (byte)50, (byte)50, (byte)255));
            string? incapPath = WorkspaceProfileStore.SaveCachedIncapPortrait(
                SurvivorKind.Zoey, dummyIncap, profilePath, active.Id);
            Assert.False(string.IsNullOrWhiteSpace(incapPath));
            Assert.True(File.Exists(incapPath));

            var preset = new SavedConvertPreset
            {
                AddonTitle = "PortraitTestAvatar",
                PortraitSettings = new VguiPortraitSettings
                {
                    SourceMode = PortraitSourceMode.LocalImage,
                    BackgroundPreset = PortraitBackgroundPreset.WarmAmberBacklight,
                    CustomBackgroundHex = "#445566",
                    CameraFramingPreset = PortraitCameraFramingPreset.ThreeQuarterPortrait,
                    IncludeCurrentPoseAndExpression = false,
                    LocalImagePath = @"C:\Demo\avatar.png",
                    Zoom = 1.45f,
                    PanX = -0.15f,
                    PanY = 0.20f,
                    UseCustomIncapImage = true,
                    CustomIncapImagePath = @"C:\Demo\avatar_incap.png",
                    ApplyIncapInjuredTint = false
                }
            };

            active.Bindings[SurvivorKind.Zoey] = new SurvivorSlotBinding
            {
                Survivor = SurvivorKind.Zoey,
                SourcePath = @"C:\Demo\Project",
                AvatarDisplayName = "PortraitTestAvatar",
                OptionsPreset = preset,
                CachedIncapPortraitPath = incapPath
            };

            WorkspaceProfileStore.SaveAtomic(profile, profilePath);
            var reloaded = WorkspaceProfileStore.Load(profilePath);
            var reloadedBinding = reloaded.GetActivePreset().Bindings[SurvivorKind.Zoey];

            Assert.Equal(incapPath, reloadedBinding.CachedIncapPortraitPath);
            Assert.True(preset.ContentEquals(reloadedBinding.OptionsPreset));

            // Dirty detection: mutating background preset must flip ContentEquals to false
            var mutated = reloadedBinding.OptionsPreset.Clone();
            mutated.PortraitSettings.BackgroundPreset = PortraitBackgroundPreset.CrimsonAlert;
            Assert.False(preset.ContentEquals(mutated));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void EndToEndVpk_ContainsValidCustomVguiVtfHeadersAndPixels()
    {
        byte[] customMainPng = CreateSyntheticPng(128, 128, (x, y) =>
        {
            float dx = x - 64f, dy = y - 64f;
            return dx * dx + dy * dy <= 38f * 38f
                ? ((byte)240, (byte)230, (byte)210, (byte)255)
                : ((byte)0, (byte)0, (byte)0, (byte)0);
        });
        byte[] customIncapPng = CreateSyntheticPng(128, 128, (_, _) => ((byte)220, (byte)40, (byte)180, (byte)255));

        var settings = new VguiPortraitSettings
        {
            SourceMode = PortraitSourceMode.Captured3D,
            BackgroundPreset = PortraitBackgroundPreset.SolidColor,
            CustomBackgroundHex = "#104080",
            UseCustomIncapImage = true,
            ApplyIncapInjuredTint = false
        };

        var encoded = VguiPortraitComposer.ComposeAndEncodeAll(customMainPng, customIncapPng, settings);

        string tempDir = Path.Combine(Path.GetTempPath(), $"manikin-stage2a-vpk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string stageDir = Path.Combine(tempDir, "stage");
            string vguiDir = Path.Combine(stageDir, "materials", "vgui");
            Directory.CreateDirectory(vguiDir);

            var surv = Manikin.Core.Templates.SurvivorTemplateCatalog.Get(SurvivorKind.Zoey);
            File.WriteAllBytes(Path.Combine(vguiDir, $"{surv.VguiPanelName}.vtf"), encoded.PanelVtf);
            File.WriteAllBytes(Path.Combine(vguiDir, $"{surv.VguiIncapName}.vtf"), encoded.IncapVtf);
            File.WriteAllBytes(Path.Combine(vguiDir, $"{surv.VguiLobbyName}.vtf"), encoded.LobbyVtf);
            File.WriteAllBytes(Path.Combine(vguiDir, $"{surv.VguiSelectName}.vtf"), encoded.SelectVtf);

            string vpkPath = Path.Combine(tempDir, "custom_portrait_zoey.vpk");
            VpkWriter.WriteFromDirectory(stageDir, vpkPath);

            Assert.True(SourceVpkReader.TryReadFromVpk(vpkPath, $"materials/vgui/{surv.VguiPanelName}.vtf", out byte[] panelVtf));
            Assert.True(SourceVpkReader.TryReadFromVpk(vpkPath, $"materials/vgui/{surv.VguiIncapName}.vtf", out byte[] incapVtf));
            Assert.True(SourceVpkReader.TryReadFromVpk(vpkPath, $"materials/vgui/{surv.VguiLobbyName}.vtf", out byte[] lobbyVtf));
            Assert.True(SourceVpkReader.TryReadFromVpk(vpkPath, $"materials/vgui/{surv.VguiSelectName}.vtf", out byte[] selectVtf));

            AssertVtfHeader(panelVtf, 128, 128);
            AssertVtfHeader(incapVtf, 256, 128);
            AssertVtfHeader(lobbyVtf, 256, 256);
            AssertVtfHeader(selectVtf, 256, 256);

            var decodedPanel = SourceVtfReader.Decode(panelVtf);
            int bgOff = (10 * 128 + 10) * 4;
            Assert.InRange(decodedPanel.RgbaBytes[bgOff + 0], (byte)12, (byte)22);   // #10
            Assert.InRange(decodedPanel.RgbaBytes[bgOff + 1], (byte)60, (byte)68);   // #40
            Assert.InRange(decodedPanel.RgbaBytes[bgOff + 2], (byte)124, (byte)134); // #80

            var decodedIncap = SourceVtfReader.Decode(incapVtf);
            int bustOff = (31 * 256 + 51) * 4;
            Assert.True(decodedIncap.RgbaBytes[bustOff + 0] > 200);
            Assert.True(decodedIncap.RgbaBytes[bustOff + 2] > 160);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void BauhausAppIcon_SvgAndMultiResIco_ArePresentAndValid()
    {
        string repoRoot = FindRepoRoot();
        string svgPath = Path.Combine(repoRoot, "assets", "icon.svg");
        string icoPath = Path.Combine(repoRoot, "src", "Manikin.App", "Assets", "manikin.ico");

        Assert.True(File.Exists(svgPath), $"Missing {svgPath}");
        Assert.True(File.Exists(icoPath), $"Missing {icoPath}");

        string svg = File.ReadAllText(svgPath);
        Assert.Contains("viewBox=\"0 0 64 64\"", svg);
        Assert.Contains("#FFFFFF", svg);
        Assert.DoesNotContain("<text", svg, StringComparison.OrdinalIgnoreCase);

        byte[] ico = File.ReadAllBytes(icoPath);
        Assert.True(ico.Length > 4096);
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(0, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(2, 2))); // ICO type
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4, 2));
        Assert.Equal(7, count); // 16, 24, 32, 48, 64, 128, 256
    }

    private static void AssertVtfHeader(byte[] vtfBytes, int expectedW, int expectedH)
    {
        Assert.True(vtfBytes.Length >= VtfWriter.HeaderSizeV72);
        Assert.Equal((byte)'V', vtfBytes[0]);
        Assert.Equal((byte)'T', vtfBytes[1]);
        Assert.Equal((byte)'F', vtfBytes[2]);
        Assert.Equal((byte)0, vtfBytes[3]);
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(vtfBytes.AsSpan(4, 4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(vtfBytes.AsSpan(8, 4)));
        Assert.Equal((ushort)expectedW, BinaryPrimitives.ReadUInt16LittleEndian(vtfBytes.AsSpan(16, 2)));
        Assert.Equal((ushort)expectedH, BinaryPrimitives.ReadUInt16LittleEndian(vtfBytes.AsSpan(18, 2)));
        Assert.Equal((int)VtfImageFormat.Bgra8888, BinaryPrimitives.ReadInt32LittleEndian(vtfBytes.AsSpan(52, 4)));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Manikin.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Manikin.sln from test base directory.");
    }
}
