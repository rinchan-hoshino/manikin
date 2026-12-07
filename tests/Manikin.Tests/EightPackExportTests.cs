using System.Runtime.InteropServices;
using System.Text;
using Manikin.Core.Compiler;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

public sealed class EightPackExportTests : IDisposable
{
    private readonly string _tempDir;

    public EightPackExportTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"manikin_8pack_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(null, "Miku", "Zoey", "Miku (Zoey)")]
    [InlineData("", "Miku", "Nick", "Miku (Nick)")]
    [InlineData("CustomAvatar", "Miku", "Rochelle", "CustomAvatar (Rochelle)")]
    [InlineData("MyAvatar (Zoey)", "MyAvatar", "Nick", "MyAvatar (Nick)")]
    [InlineData("MyAvatar (rochelle)", "MyAvatar", "Ellis", "MyAvatar (Ellis)")]
    [InlineData("我的模型（Coach）", "Avatar", "Louis", "我的模型 (Louis)")]
    [InlineData("TestModel (teenangst)", "TestModel", "Bill", "TestModel (Bill)")]
    [InlineData("Stacked (Zoey) (Francis)", "Stacked", "Coach", "Stacked (Coach)")]
    public void FormatSurvivorAddonTitle_NormalizesAndReplacesTrailingSurvivorSuffix(
        string? baseTitle, string avatarName, string survivorDisplayName, string expected)
    {
        string actual = VmtGenerator.FormatSurvivorAddonTitle(baseTitle, avatarName, survivorDisplayName);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void GenerateAddonInfo_AppliesNormalizedSurvivorSuffix()
    {
        var options = new ConvertOptions
        {
            AddonTitle = "RinModel (Zoey)",
            AddonAuthor = "ManikinTest"
        };

        string addonInfo = VmtGenerator.GenerateAddonInfo(options, "RinModel", "Ellis");
        Assert.Contains("addontitle              \"RinModel (Ellis)\"", addonInfo);
        Assert.DoesNotContain("(Zoey)", addonInfo);
    }

    [Fact]
    public void SanitizeBaseFileName_StripsVpkAnd8PackSuffixes()
    {
        Assert.Equal("MyAvatar", ManikinConverter.SanitizeBaseFileName("MyAvatar_8pack.vpk", "fallback"));
        Assert.Equal("my_model", ManikinConverter.SanitizeBaseFileName("my_model-8pack", "fallback"));
        Assert.Equal("fallback", ManikinConverter.SanitizeBaseFileName("   ", "fallback"));
    }

    [Fact]
    public async Task ConvertAllSurvivorsToVpksAsync_ProducesEightIsolatedSingleSurvivorVpksWithSharedPrecompute()
    {
        string fakeL4d2Root = Path.Combine(_tempDir, "fake_l4d2");
        Directory.CreateDirectory(Path.Combine(fakeL4d2Root, "left4dead2"));
        string fakeCompiler = CreateTestStudioMdlDriver(Path.Combine(_tempDir, "bin"));

        string outputDir = Path.Combine(_tempDir, "out_8pack");
        string workDir = Path.Combine(_tempDir, "work_8pack");

        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 1, extraDecorBones: 0);
        // Attach a real valid PNG texture + thumbnail so shared VTF & VGUI encoding executes for real
        byte[] validPng = BakedBundleAndMaterialTests.CreateTinyValidPng(180, 140, 220, 255);
        scene.ThumbnailImageBytes = validPng;
        if (scene.Materials.Count > 0)
        {
            scene.Materials[0].MainTexture = new AvatarTexture
            {
                Name = "body_albedo.png",
                EncodedBytes = validPng
            };
        }

        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            AddonTitle = "SyntheticAvatar (Zoey)",
            ModelNamespace = "synth_8pack",
            CustomL4d2RootPath = fakeL4d2Root,
            CustomCompilerPath = fakeCompiler,
            GenerateFirstPersonArms = true,
            GenerateVguiIcons = true,
            KeepWorkingDirectory = true,
            WorkingDirectoryOverride = workDir
        };

        var progressEvents = new List<ConversionProgress>();
        var progress = new Progress<ConversionProgress>(p =>
        {
            lock (progressEvents) progressEvents.Add(p);
        });

        var converter = new ManikinConverter();
        var batch = await converter.ConvertAllSurvivorsToVpksAsync(
            scene,
            outputDir,
            "my_avatar_8pack",
            options,
            progress);

        Assert.True(batch.AllSucceeded, $"Expected all 8 survivors to succeed. Errors: {string.Join("; ", batch.Errors)}");
        Assert.Equal(8, batch.SucceededCount);
        Assert.Equal(8, batch.Reports.Count);
        Assert.Equal(Path.GetFullPath(outputDir), batch.OutputDirectory);
        Assert.Equal("my_avatar", batch.BaseFileName);

        // Verify shared_materials directory was created once
        string sharedMatDir = Path.Combine(workDir, "shared_materials");
        Assert.True(Directory.Exists(sharedMatDir), "Expected shared_materials directory to be created once.");
        Assert.NotEmpty(Directory.GetFiles(sharedMatDir, "*.vtf"));

        // Verify all 8 independent VPK files and their exact isolated contents
        foreach (var survivor in ManikinConverter.AllSurvivors)
        {
            var info = SurvivorTemplateCatalog.Get(survivor);
            string expectedFile = Path.Combine(outputDir, $"my_avatar_{survivor.ToString().ToLowerInvariant()}.vpk");
            Assert.True(File.Exists(expectedFile), $"Missing VPK for {info.DisplayName}: {expectedFile}");

            var report = Assert.Single(batch.Reports, r => r.TargetSurvivor == survivor);
            Assert.True(report.Success);
            Assert.True(report.GeneratedFirstPersonArms);
            Assert.Equal(Path.GetFullPath(expectedFile), report.OutputVpkPath);

            var entries = ParseVpkEntries(expectedFile);

            // 1. Expected survivor third-person model + v_arms
            string expectedMdl = $"models/{info.ModelPath}";
            string expectedVArms = $"models/{info.VArmsModelPath}";
            Assert.True(entries.ContainsKey(expectedMdl), $"{info.DisplayName} VPK missing {expectedMdl}");
            Assert.True(entries.ContainsKey(expectedVArms), $"{info.DisplayName} VPK missing {expectedVArms}");

            // 2. Expected survivor-specific VGUI portraits (VTF + VMT), including 256x256 lobby portrait
            string panelVtf = $"materials/vgui/{info.VguiPanelName}.vtf";
            string incapVtf = $"materials/vgui/{info.VguiIncapName}.vtf";
            string lobbyVtf = $"materials/vgui/{info.VguiLobbyName}.vtf";
            string selectVtf = $"materials/vgui/{info.VguiSelectName}.vtf";
            Assert.True(entries.ContainsKey(panelVtf), $"{info.DisplayName} VPK missing {panelVtf}");
            Assert.True(entries.ContainsKey(incapVtf), $"{info.DisplayName} VPK missing {incapVtf}");
            Assert.True(entries.ContainsKey(lobbyVtf), $"{info.DisplayName} VPK missing {lobbyVtf}");
            Assert.True(entries.ContainsKey(selectVtf), $"{info.DisplayName} VPK missing {selectVtf}");
            Assert.True(entries.ContainsKey($"materials/vgui/{info.VguiPanelName}.vmt"));
            Assert.True(entries.ContainsKey($"materials/vgui/{info.VguiIncapName}.vmt"));
            Assert.True(entries.ContainsKey($"materials/vgui/{info.VguiLobbyName}.vmt"));
            Assert.True(entries.ContainsKey($"materials/vgui/{info.VguiSelectName}.vmt"));

            // 3. Shared character material textures exist under the namespace
            Assert.Contains(entries.Keys, k => k.StartsWith("materials/models/survivors/manikin/synth_8pack/", StringComparison.OrdinalIgnoreCase) && k.EndsWith(".vtf", StringComparison.OrdinalIgnoreCase));

            // 4. addoninfo.txt carries exact survivor display suffix without stale (Zoey) + valid addonimage.jpg
            Assert.True(entries.TryGetValue("addoninfo.txt", out byte[]? addonBytes));
            string addonText = Encoding.UTF8.GetString(addonBytes!);
            Assert.Contains($"addontitle              \"SyntheticAvatar ({info.DisplayName})\"", addonText);

            Assert.True(entries.TryGetValue("addonimage.jpg", out byte[]? addonImgBytes), $"{info.DisplayName} VPK missing addonimage.jpg");
            Assert.True(addonImgBytes!.Length > 256 && addonImgBytes[0] == 0xFF && addonImgBytes[1] == 0xD8,
                $"{info.DisplayName} VPK addonimage.jpg is not a valid JPEG.");

            // 5. Strict isolation: NO other survivor's models or VGUI icons may leak into this VPK
            foreach (var other in ManikinConverter.AllSurvivors)
            {
                if (other == survivor) continue;
                var otherInfo = SurvivorTemplateCatalog.Get(other);
                Assert.False(entries.ContainsKey($"models/{otherInfo.ModelPath}"),
                    $"{info.DisplayName} VPK leaked {otherInfo.DisplayName}'s model {otherInfo.ModelPath}");
                Assert.False(entries.ContainsKey($"models/{otherInfo.VArmsModelPath}"),
                    $"{info.DisplayName} VPK leaked {otherInfo.DisplayName}'s v_arms {otherInfo.VArmsModelPath}");
                Assert.False(entries.ContainsKey($"materials/vgui/{otherInfo.VguiPanelName}.vtf"),
                    $"{info.DisplayName} VPK leaked {otherInfo.DisplayName}'s VGUI panel");
                Assert.False(entries.ContainsKey($"materials/vgui/{otherInfo.VguiLobbyName}.vtf"),
                    $"{info.DisplayName} VPK leaked {otherInfo.DisplayName}'s VGUI lobby");
                Assert.False(entries.ContainsKey($"materials/vgui/{otherInfo.VguiSelectName}.vtf"),
                    $"{info.DisplayName} VPK leaked {otherInfo.DisplayName}'s VGUI select");
            }
        }
    }

    /// <summary>
    /// Creates a lightweight executable test driver that mimics studiomdl CLI arguments
    /// (-game &lt;sandbox&gt; -nop4 -verbose &lt;qcPath&gt;), parses $ModelName from the QC,
    /// and writes minimal compiled .mdl/.vvd/.dx90.vtx/.phy artifacts into the sandbox.
    /// </summary>
    private static string CreateTestStudioMdlDriver(string dir)
    {
        Directory.CreateDirectory(dir);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            string batPath = Path.Combine(dir, "test_studiomdl.cmd");
            string script = """
                @echo off
                setlocal enabledelayedexpansion
                set "GAME_DIR=%~2"
                set "QC_PATH=%~5"
                for /f "tokens=2 delims= " %%A in ('findstr /i /c:"$ModelName" "%QC_PATH%"') do (
                    set "REL=%%~A"
                )
                set "REL=%REL:/=\%"
                set "OUT=%GAME_DIR%\models\%REL%"
                for %%F in ("%OUT%") do mkdir "%%~dpF" 2>nul
                set "BASE=%OUT:~0,-4%"
                echo IDST>"%BASE%.mdl"
                echo IDSV>"%BASE%.vvd"
                echo VTX9>"%BASE%.dx90.vtx"
                echo PHY0>"%BASE%.phy"
                exit /b 0
                """;
            File.WriteAllText(batPath, script, new UTF8Encoding(false));
            return batPath;
        }
        else
        {
            string shPath = Path.Combine(dir, "test_studiomdl.sh");
            string script = """
                #!/bin/sh
                set -eu
                GAME_DIR=""
                QC_PATH=""
                while [ "$#" -gt 0 ]; do
                    case "$1" in
                        -game)
                            GAME_DIR="$2"
                            shift 2
                            ;;
                        -nop4|-verbose)
                            shift
                            ;;
                        *)
                            QC_PATH="$1"
                            shift
                            ;;
                    esac
                done
                REL=$(grep -i '\$ModelName' "$QC_PATH" | head -n 1 | sed -E 's/.*"([^"]+)".*/\1/')
                OUT="$GAME_DIR/models/$REL"
                mkdir -p "$(dirname "$OUT")"
                BASE="${OUT%.mdl}"
                printf 'IDST1\0\0\0' > "${BASE}.mdl"
                printf 'IDSV\0\0\0\0' > "${BASE}.vvd"
                printf 'VTX9\0\0\0\0' > "${BASE}.dx90.vtx"
                printf 'PHY0\0\0\0\0' > "${BASE}.phy"
                exit 0
                """;
            File.WriteAllText(shPath, script.Replace("\r\n", "\n"), new UTF8Encoding(false));
            File.SetUnixFileMode(shPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            return shPath;
        }
    }

    private static Dictionary<string, byte[]> ParseVpkEntries(string vpkPath)
    {
        byte[] vpk = File.ReadAllBytes(vpkPath);
        using var ms = new MemoryStream(vpk);
        using var br = new BinaryReader(ms, Encoding.UTF8);

        Assert.Equal(VpkWriter.VpkSignature, br.ReadUInt32());
        Assert.Equal(VpkWriter.VpkVersion1, br.ReadUInt32());
        uint treeSize = br.ReadUInt32();
        long dataStart = 12 + treeSize;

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

        return parsed;
    }

    private static string ReadCString(BinaryReader br)
    {
        var bytes = new List<byte>(32);
        while (true)
        {
            byte b = br.ReadByte();
            if (b == 0) break;
            bytes.Add(b);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
