using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Manikin.Core.Diagnostics;
using Manikin.Core.Formats;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;
using Manikin.Core.Updater;
using StbImageWriteSharp;
using Xunit;

namespace Manikin.Tests;

public sealed class Stage1OssAndDiagnosticsTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Manikin.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Manikin.sln from test output directory.");
    }

    [Fact]
    public void OpenSourceHygiene_ZeroPrivateDomainsPersonalPathsDualTrackMacrosOrGitHubWorkflows()
    {
        string repoRoot = FindRepoRoot();

        // 1. No .github/workflows allowed
        Assert.False(Directory.Exists(Path.Combine(repoRoot, ".github", "workflows")));

        // 2. Scan all shipping source files, tests, UnityBridge, scripts, and top-level metadata/docs
        string[] scanRoots =
        [
            Path.Combine(repoRoot, "src"),
            Path.Combine(repoRoot, "tests"),
            Path.Combine(repoRoot, "UnityBridge"),
            Path.Combine(repoRoot, "scripts")
        ];

        var filesToScan = new List<string>
        {
            Path.Combine(repoRoot, "Directory.Build.props"),
            Path.Combine(repoRoot, "README.md"),
            Path.Combine(repoRoot, "FEATURE_MAP.md")
        };

        string[] textExtensions = [".cs", ".xaml", ".csproj", ".props", ".sh", ".json", ".md", ".manifest"];
        foreach (string root in scanRoots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (textExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    filesToScan.Add(file);
            }
        }

        string[] forbiddenLegacyDualTrackTokens =
        [
            "MANIKIN_INTERNAL_" + "UPDATER",
            "EnableInternal" + "Updater"
        ];

        var personalHomePathRegex = new Regex(
            @"(?:(?<![A-Za-z0-9_])(?:/Users/|/home/)|[A-Za-z]:\\Users\\)[A-Za-z0-9._-]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        var urlHostRegex = new Regex(
            @"https?://([A-Za-z0-9._-]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        var allowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "github.com",
            "api.github.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com",
            "raw.githubusercontent.com",
            "schemas.microsoft.com",
            "microsoft.com",
            "go.microsoft.com",
            "aka.ms",
            "creators.vrchat.com",
            "mirror.example.org",
            "example.com",
            "example.org",
            "localhost",
            "127.0.0.1"
        };

        bool IsAllowedHost(string host) =>
            allowedHosts.Contains(host) ||
            host.EndsWith(".example.com", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".example.org", StringComparison.OrdinalIgnoreCase);

        var violations = new List<string>();
        foreach (string file in filesToScan)
        {
            string rel = Path.GetRelativePath(repoRoot, file);
            string content = File.ReadAllText(file, Encoding.UTF8);

            foreach (string token in forbiddenLegacyDualTrackTokens)
            {
                if (content.Contains(token, StringComparison.OrdinalIgnoreCase))
                    violations.Add($"{rel} contains forbidden legacy token '{token}'");
            }

            foreach (Match homeMatch in personalHomePathRegex.Matches(content))
            {
                violations.Add($"{rel} contains personal home directory path '{homeMatch.Value}'");
            }

            foreach (Match urlMatch in urlHostRegex.Matches(content))
            {
                string host = urlMatch.Groups[1].Value;
                if (!IsAllowedHost(host))
                    violations.Add($"{rel} contains non-allowlisted URL host '{host}' ({urlMatch.Value})");
            }
        }

        Assert.True(violations.Count == 0, "OSS hygiene violations:\n" + string.Join("\n", violations));

        // 3. Also scan compiled Manikin.Core.dll binary bytes (both ASCII & UTF-16LE) against URL host allowlist
        string coreDll = typeof(ManikinUpdaterCore).Assembly.Location;
        Assert.True(File.Exists(coreDll));
        byte[] dllBytes = File.ReadAllBytes(coreDll);
        var binaryViolations = new List<string>();
        foreach (string decoded in new[] { Encoding.ASCII.GetString(dllBytes), Encoding.Unicode.GetString(dllBytes) })
        {
            foreach (Match urlMatch in urlHostRegex.Matches(decoded))
            {
                string host = urlMatch.Groups[1].Value;
                if (!IsAllowedHost(host))
                    binaryViolations.Add($"Manikin.Core.dll contains non-allowlisted URL host '{host}'");
            }
        }

        Assert.True(binaryViolations.Count == 0, "Binary OSS hygiene violations:\n" + string.Join("\n", binaryViolations));
    }

    [Fact]
    public void GitHubReleasesUpdater_ParsesSumsTxtFallbackBodyHashAndStandaloneExe()
    {
        string shaZip = new string('b', 64);
        string shaExe = new string('c', 64);

        // 1. SHA256SUMS.txt parsing matches exact asset filename
        string sumsContent =
            $"{shaExe}  Manikin.exe\n" +
            $"{shaZip}  Manikin.zip\n";
        Assert.Equal(shaZip, ManikinUpdaterCore.TryParseSha256FromSumsText(sumsContent, "Manikin.zip"));
        Assert.Equal(shaExe, ManikinUpdaterCore.TryParseSha256FromSumsText(sumsContent, "Manikin.exe"));

        // 2. Fallback to release body SHA-256 when asset.digest is omitted
        string bodyJson =
            $$"""
            {
              "tag_name": "v0.17.2",
              "draft": false,
              "prerelease": false,
              "body": "Release notes:\n`{{shaZip}}  Manikin.zip`",
              "assets": [
                {
                  "name": "Manikin.zip",
                  "size": 4096,
                  "browser_download_url": "https://objects.githubusercontent.com/release/Manikin.zip"
                }
              ]
            }
            """;
        var manifest = ManikinUpdaterCore.ParseGitHubReleaseLatest(bodyJson);
        Assert.Equal("0.17.2", manifest.Version);
        Assert.Equal(shaZip, manifest.Sha256);
        Assert.Equal("Manikin.zip", manifest.AssetName);

        // 3. Standalone .exe payload extraction validates MZ header
        byte[] fakePe = [(byte)'M', (byte)'Z', 0x90, 0x00, 0x03];
        var extractedExe = ManikinUpdaterCore.ExtractVerifiedPayloads(fakePe, "Manikin.exe");
        Assert.Equal(fakePe, extractedExe.MainExeBytes);
        Assert.Null(extractedExe.NekoMdlBytes);

        byte[] invalidPe = [0x00, 0x01, 0x02];
        Assert.Throws<InvalidDataException>(() => ManikinUpdaterCore.ExtractVerifiedPayloads(invalidPe, "Manikin.exe"));
    }

    [Fact]
    public void ParseReleaseManifest_SupportsBothSimpleLatestJsonAndGitHubReleaseSchemas()
    {
        string sha = new string('a', 64);

        // 1. Default open-source build has no embedded custom feed override and resolves to public GitHub Releases
        Assert.Null(ManikinUpdaterCore.GetAssemblyMetadataValue(ManikinUpdaterCore.UpdateFeedUrlMetadataKey));
        Assert.Equal(ManikinUpdaterCore.DefaultReleaseApiUrl, ManikinUpdaterCore.ResolveReleaseApiUrl(envOverride: string.Empty));

        // 2. Simple latest.json schema with trusted mirror origin
        string mirrorJson =
            $$"""
            {"version":"0.15.5","url":"https://mirror.example.org/tools/manikin/0.15.5/Manikin.zip","sha256":"{{sha}}","size":60217455}
            """;

        // Rejected when mirror origin is not trusted
        Assert.Throws<InvalidDataException>(() => ManikinUpdaterCore.ParseReleaseManifest(mirrorJson));

        // Accepted when mirror origin is explicitly configured
        var mirrorManifest = ManikinUpdaterCore.ParseReleaseManifest(
            mirrorJson,
            allowLoopback: false,
            extraAllowedOriginPrefix: "https://mirror.example.org/tools/manikin/");
        Assert.Equal("0.15.5", mirrorManifest.Version);
        Assert.Equal("https://mirror.example.org/tools/manikin/0.15.5/Manikin.zip", mirrorManifest.Url);
        Assert.Equal(sha, mirrorManifest.Sha256);
        Assert.Equal(60217455, mirrorManifest.Size);
        Assert.Equal("Manikin.zip", mirrorManifest.AssetName);

        // 3. GitHub /releases/latest schema continues to route cleanly through ParseReleaseManifest
        string ghJson =
            $$"""
            {
              "tag_name": "v0.16.0",
              "draft": false,
              "prerelease": false,
              "assets": [
                {
                  "name": "Manikin.zip",
                  "size": 123456,
                  "digest": "sha256:{{sha}}",
                  "browser_download_url": "https://github.com/rinchan-hoshino/manikin/releases/download/v0.16.0/Manikin.zip"
                }
              ]
            }
            """;
        var ghManifest = ManikinUpdaterCore.ParseReleaseManifest(ghJson);
        Assert.Equal("0.16.0", ghManifest.Version);
        Assert.Equal(sha, ghManifest.Sha256);
        Assert.Equal(123456, ghManifest.Size);
    }

    [Fact]
    public void ZeroNameHeuristics_RetargetPipelineAndUnityBridgeAreNameAgnostic()
    {
        string repoRoot = FindRepoRoot();
        string retargetCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Manikin.Core", "Pipeline", "AvatarRetargetPipeline.cs"), Encoding.UTF8);
        string bridgeCs = File.ReadAllText(Path.Combine(repoRoot, "UnityBridge", "ManikinBakedExporter.cs"), Encoding.UTF8);

        // Legacy English garment/hair/accessory name-guessing helpers must stay deleted
        Assert.DoesNotContain("IsNonHairHeadAccessoryName", retargetCs, StringComparison.Ordinal);
        Assert.DoesNotContain("IsNonBodySkinMaterialName", retargetCs, StringComparison.Ordinal);
        Assert.DoesNotContain("IsTransientFacialOrPosingLayerName", bridgeCs, StringComparison.Ordinal);
        Assert.Contains("IsTransientFacialOrPosingLayerByCurves", bridgeCs, StringComparison.Ordinal);
        Assert.Contains("BridgeVersion = 23", bridgeCs, StringComparison.Ordinal);
        Assert.Equal(23, UnityAutoBakeService.ExpectedBridgeVersion);
    }

    [Fact]
    public void EnvironmentDoctor_DiagnosesUnityProjectVrcSdkLockfileAndL4d2Toolchain()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ManikinDoctorTest_" + Guid.NewGuid().ToString("N"));
        string unityProj = Path.Combine(tempRoot, "MyAvatarProj");
        string fakeUnityDir = Path.Combine(tempRoot, "Unity", "2022.3.22f1", "Editor");
        string fakeL4d2 = Path.Combine(tempRoot, "Left 4 Dead 2");
        string addonsDir = Path.Combine(fakeL4d2, "left4dead2", "addons");
        string fakeNeko = Path.Combine(tempRoot, "tools", "nekomdl.exe");

        try
        {
            Directory.CreateDirectory(Path.Combine(unityProj, "Assets"));
            Directory.CreateDirectory(Path.Combine(unityProj, "ProjectSettings"));
            Directory.CreateDirectory(Path.Combine(unityProj, "Packages", "com.vrchat.avatars"));
            Directory.CreateDirectory(Path.Combine(unityProj, "Temp"));
            File.WriteAllText(Path.Combine(unityProj, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 2022.3.22f1\n");
            File.WriteAllText(Path.Combine(unityProj, "Temp", "UnityLockfile"), "");

            Directory.CreateDirectory(fakeUnityDir);
            string fakeUnityExe = Path.Combine(fakeUnityDir, "Unity.exe");
            File.WriteAllBytes(fakeUnityExe, new byte[8192]);

            Directory.CreateDirectory(addonsDir);
            Directory.CreateDirectory(Path.GetDirectoryName(fakeNeko)!);
            byte[] fakeMz = new byte[8192];
            fakeMz[0] = (byte)'M';
            fakeMz[1] = (byte)'Z';
            File.WriteAllBytes(fakeNeko, fakeMz);

            var report = EnvironmentDoctor.Diagnose(
                unityProjectPath: unityProj,
                customUnityExePath: fakeUnityExe,
                customL4d2Root: fakeL4d2,
                customNekoMdlPath: fakeNeko,
                probeAddonsWrite: true);

            Assert.Equal(0, report.ErrorCount);
            Assert.True(report.HasVrcSdkAvatars);
            Assert.True(report.IsAddonsWritable);
            Assert.True(report.IsCompilerValid);
            Assert.True(report.IsReadyToConvert);
            Assert.Equal("2022.3.22f1", report.ProjectUnityVersion);

            // Lockfile without live editor produces a warning (not an error)
            var lockItem = Assert.Single(report.Checks, c => c.Id == "unity_lockfile");
            Assert.Equal(DoctorStatus.Warning, lockItem.Status);

            // Missing VRCSDK3 in another project triggers Error
            string noSdkProj = Path.Combine(tempRoot, "NoSdkProj");
            Directory.CreateDirectory(Path.Combine(noSdkProj, "Assets"));
            Directory.CreateDirectory(Path.Combine(noSdkProj, "ProjectSettings"));
            File.WriteAllText(Path.Combine(noSdkProj, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 2022.3.22f1\n");

            var noSdkReport = EnvironmentDoctor.Diagnose(
                unityProjectPath: noSdkProj,
                customUnityExePath: fakeUnityExe,
                customL4d2Root: fakeL4d2,
                customNekoMdlPath: fakeNeko,
                probeAddonsWrite: false);
            var sdkItem = Assert.Single(noSdkReport.Checks, c => c.Id == "unity_project_sdk");
            Assert.Equal(DoctorStatus.Error, sdkItem.Status);
            Assert.False(noSdkReport.HasVrcSdkAvatars);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void L4d2AddonConflictScanner_DetectsEnabledModelAndAnimConflicts_IgnoresDisabledEntries()
    {
        string tempAddons = Path.Combine(Path.GetTempPath(), "ManikinConflictTest_" + Guid.NewGuid().ToString("N"));
        string workshopDir = Path.Combine(tempAddons, "workshop");
        try
        {
            Directory.CreateDirectory(workshopDir);

            // 1. Enabled Zoey 3P model VPK in addons/
            string zoeyConflictVpk = Path.Combine(tempAddons, "other_zoey.vpk");
            VpkWriter.Write(
            [
                new VpkWriter.VpkFileEntry("models/survivors/survivor_teenangst.mdl", Encoding.ASCII.GetBytes("IDST_FAKE")),
                new VpkWriter.VpkFileEntry("models/survivors/anim_teenangst.mdl", Encoding.ASCII.GetBytes("IDST_ANIM"))
            ], zoeyConflictVpk);

            // 2. Disabled Zoey VPK in addons/ (must be ignored because addonlist.txt sets "0")
            string disabledVpk = Path.Combine(tempAddons, "disabled_zoey.vpk");
            VpkWriter.Write(
            [
                new VpkWriter.VpkFileEntry("models/survivors/survivor_teenangst.mdl", Encoding.ASCII.GetBytes("IDST_FAKE"))
            ], disabledVpk);

            // 3. Enabled workshop 1P arms VPK
            string workshopArmsVpk = Path.Combine(workshopDir, "123456789.vpk");
            VpkWriter.Write(
            [
                new VpkWriter.VpkFileEntry("models/weapons/arms/v_arms_zoey.mdl", Encoding.ASCII.GetBytes("IDST_ARMS"))
            ], workshopArmsVpk);

            File.WriteAllText(Path.Combine(tempAddons, "addonlist.txt"),
                """
                "AddonList"
                {
                    "other_zoey.vpk" "1"
                    "disabled_zoey.vpk" "0"
                    "workshop\123456789.vpk" "1"
                }
                """);

            var conflicts = L4d2AddonConflictScanner.ScanSurvivorConflicts(tempAddons, SurvivorKind.Zoey);

            Assert.DoesNotContain(conflicts, c => c.RelativeKey.Contains("disabled_zoey", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(conflicts, c => c.RelativeKey == "other_zoey.vpk" && c.ConflictKind == "SurvivorModel");
            Assert.Contains(conflicts, c => c.RelativeKey == "other_zoey.vpk" && c.ConflictKind == "SurvivorAnimation");
            Assert.Contains(conflicts, c => c.RelativeKey == "workshop/123456789.vpk" && c.ConflictKind == "FirstPersonArms");

            // Scanning Rochelle finds zero conflicts from Zoey VPKs
            var rochelleConflicts = L4d2AddonConflictScanner.ScanSurvivorConflicts(tempAddons, SurvivorKind.Rochelle);
            Assert.Empty(rochelleConflicts);
        }
        finally
        {
            if (Directory.Exists(tempAddons))
                Directory.Delete(tempAddons, recursive: true);
        }
    }

    [Fact]
    public void AvatarDiagnosticsAnalyzer_FlagsBoneLimitZeroWeightsBlackAlphaStaleBridgeAndInvalidJiggle()
    {
        // Build a synthetic PNG with 50% pure-black transparent pixels
        byte[] rgba = new byte[16 * 16 * 4];
        for (int i = 0; i < 16 * 16; i++)
        {
            bool blackAlpha = i < 128;
            rgba[i * 4 + 0] = blackAlpha ? (byte)0 : (byte)200;
            rgba[i * 4 + 1] = blackAlpha ? (byte)0 : (byte)180;
            rgba[i * 4 + 2] = blackAlpha ? (byte)0 : (byte)160;
            rgba[i * 4 + 3] = blackAlpha ? (byte)0 : (byte)255;
        }
        using var pngMs = new MemoryStream();
        new ImageWriter().WritePng(rgba, 16, 16, ColorComponents.RedGreenBlueAlpha, pngMs);

        var scene = new AvatarScene
        {
            Name = "DiagTestAvatar",
            SourceFormat = "Baked",
            BridgeVersion = UnityAutoBakeService.ExpectedBridgeVersion - 1,
            Materials =
            {
                new AvatarMaterial
                {
                    Name = "OpaqueBlackAlphaMat",
                    HasExplicitUnityMaterial = true,
                    AlphaMode = MaterialAlphaMode.Opaque,
                    MainTexture = new AvatarTexture { Name = "tex0", EncodedBytes = pngMs.ToArray() }
                },
                new AvatarMaterial
                {
                    Name = "MissingTexMat",
                    HasExplicitUnityMaterial = true,
                    AlphaMode = MaterialAlphaMode.Opaque,
                    BaseColor = new Vector4(1f, 1f, 1f, 1f)
                }
            },
            MeshParts =
            {
                new AvatarMeshPart
                {
                    Name = "Body",
                    DefaultActive = true,
                    SubMeshes =
                    {
                        new AvatarSubMesh { MaterialIndex = 0 },
                        new AvatarSubMesh { MaterialIndex = 1 }
                    }
                }
            }
        };

        var retargeted = new RetargetedModel(viewmodelArmsMesh: null)
        {
            Survivor = SurvivorTemplateCatalog.Get(SurvivorKind.Zoey),
            MeshParts =
            {
                new RetargetedMeshPart
                {
                    Name = "Body",
                    ExportMode = PartExportMode.AlwaysVisible,
                    Vertices =
                    {
                        new RetargetedVertex { Position = new Vector3(0, 0, 10), Normal = Vector3.UnitZ, Bone0 = 0, Weight0 = 0f },
                        new RetargetedVertex { Position = new Vector3(1, 0, 10), Normal = Vector3.UnitZ, Bone0 = 0, Weight0 = 1f },
                        new RetargetedVertex { Position = new Vector3(0, 1, 10), Normal = Vector3.UnitZ, Bone0 = 0, Weight0 = 1f }
                    }
                }
            }
        };

        for (int i = 0; i < 130; i++)
        {
            retargeted.ProportionSkeleton.Add(new SmdBone
            {
                Id = i,
                Name = i == 0 ? "ValveBiped.Bip01_Pelvis" : $"AuxBone_{i}",
                ParentId = i == 0 ? -1 : 0,
                LocalPosition = new Vector3(0, 0, i * 0.1f),
                IsJiggleBone = i == 1,
                HasAsymmetricPitchConstraint = i == 1,
                PhysBoneMinPitchDeg = 10f, // Invalid: rest pose 0° outside [10, 45]
                PhysBoneMaxPitchDeg = 45f
            });
        }

        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            GenerateFirstPersonArms = false
        };

        var report = AvatarDiagnosticsAnalyzer.Analyze(scene, retargeted, options);

        Assert.Contains(report.Items, i => i.Code == "BONE_LIMIT_EXCEEDED" && i.Severity == DiagnosticSeverity.Error);
        Assert.Contains(report.Items, i => i.Code == "ZERO_WEIGHT_VERTICES");
        Assert.Contains(report.Items, i => i.Code == "FP_DISABLED" && i.Severity == DiagnosticSeverity.Warning);
        Assert.Contains(report.Items, i => i.Code == "MAT_MISSING_TEXTURE");
        Assert.Contains(report.Items, i => i.Code == "MAT_BLACK_ALPHA_OPAQUE");
        Assert.Contains(report.Items, i => i.Code == "STALE_BRIDGE_CACHE");
        Assert.Contains(report.Items, i => i.Code == "JIGGLE_REST_POSE_OOB" && i.Severity == DiagnosticSeverity.Error);

        string summary = report.BuildPlainTextSummary("DiagTestAvatar");
        Assert.Contains("BONE_LIMIT_EXCEEDED", summary);
        Assert.Contains("JIGGLE_REST_POSE_OOB", summary);
    }
}
