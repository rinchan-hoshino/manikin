using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Manikin.Core.Importers;
using Manikin.Core.Updater;
using Xunit;

namespace Manikin.Tests;

public sealed class ManikinCacheAndUpdaterTests
{
    private static string CreateTempUnityProject()
    {
        string root = Path.Combine(Path.GetTempPath(), "ManikinCacheTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Assets", "Avatars"));
        Directory.CreateDirectory(Path.Combine(root, "Assets", "Editor", "ManikinAutoBakeTemp"));
        Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));
        Directory.CreateDirectory(Path.Combine(root, "Packages"));

        File.WriteAllText(Path.Combine(root, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 2022.3.22f1\n");
        File.WriteAllText(Path.Combine(root, "Packages", "manifest.json"), "{\"dependencies\":{}}\n");
        File.WriteAllText(Path.Combine(root, "Packages", "packages-lock.json"), "{\"dependencies\":{}}\n");
        File.WriteAllText(Path.Combine(root, "Assets", "Avatars", "Nemu.prefab"), "%YAML 1.1\n--- !u!1 &1\nGameObject:\n  m_Name: Nemu\n");
        return root;
    }

    private static string CreateMinimalValidBundleZip(string destPath, int bridgeVersion, string avatarName = "Nemu")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        var entry = zip.CreateEntry("manifest.json");
        using var s = entry.Open();
        string json =
            $$"""
            {
              "format": "manikin-baked",
              "version": 2,
              "bridgeVersion": {{bridgeVersion}},
              "avatarName": "{{avatarName}}"
            }
            """;
        byte[] utf8 = new UTF8Encoding(false).GetBytes(json);
        s.Write(utf8, 0, utf8.Length);
        return destPath;
    }

    [Fact]
    public void UnityBakeCache_FingerprintIsDeterministic_AndExcludesTempBridgeAndOsJunk()
    {
        string project = CreateTempUnityProject();
        try
        {
            const string entryId = "Prefab|Assets/Avatars/Nemu.prefab|Nemu";
            string h1 = UnityBakeCache.ComputeFingerprint(project, entryId, UnityAutoBakeService.ExpectedBridgeVersion);
            string h2 = UnityBakeCache.ComputeFingerprint(project, entryId.ToUpperInvariant(), UnityAutoBakeService.ExpectedBridgeVersion);

            Assert.Equal(24, h1.Length);
            Assert.Equal(h1, h2);

            // Adding excluded temp/bridge/OS files must NOT alter fingerprint
            File.WriteAllText(Path.Combine(project, "Assets", "Editor", "ManikinAutoBakeTemp", "scratch.cs"), "// temp");
            File.WriteAllText(Path.Combine(project, "Assets", "Editor", "ManikinBakedExporter.cs"), "// bridge");
            File.WriteAllText(Path.Combine(project, "Assets", "Editor", "ManikinBakedExporter.cs.meta"), "guid: 1234");
            File.WriteAllText(Path.Combine(project, "Assets", ".DS_Store"), "mac");
            File.WriteAllText(Path.Combine(project, "Assets", "Avatars", "Thumbs.db"), "win");

            string h3 = UnityBakeCache.ComputeFingerprint(project, entryId, UnityAutoBakeService.ExpectedBridgeVersion);
            Assert.Equal(h1, h3);

            // Different BridgeVersion MUST invalidate fingerprint
            string hDiffBridge = UnityBakeCache.ComputeFingerprint(project, entryId, UnityAutoBakeService.ExpectedBridgeVersion + 1);
            Assert.NotEqual(h1, hDiffBridge);
        }
        finally
        {
            Directory.Delete(project, recursive: true);
        }
    }

    [Fact]
    public async Task UnityBakeCache_HitsInstantlyWithoutInvokingBake_AndInvalidatesOnAssetChangeOrForceRebake()
    {
        string project = CreateTempUnityProject();
        string tempBakeOut = Path.Combine(project, "temp_baked.manikin.zip");
        try
        {
            const string entryId = "Prefab|Assets/Avatars/Nemu.prefab|Nemu";
            int bakeCalls = 0;

            Task<string> FakeBake(CancellationToken _)
            {
                bakeCalls++;
                return Task.FromResult(CreateMinimalValidBundleZip(tempBakeOut, UnityAutoBakeService.ExpectedBridgeVersion, $"Nemu_Run{bakeCalls}"));
            }

            // 1. Cold miss invokes bake and writes into Library/ManikinCache/
            var first = await UnityBakeCache.GetOrBakeAsync(project, entryId, "Nemu", forceRebake: false, FakeBake);
            Assert.False(first.CacheHit);
            Assert.Equal(1, bakeCalls);
            Assert.True(File.Exists(first.ZipPath));
            Assert.StartsWith(UnityBakeCache.GetCacheDirectory(project), first.ZipPath, StringComparison.OrdinalIgnoreCase);

            // 2. Warm hit skips bake callback entirely and reports progress message
            var progressMessages = new List<string>();
            var progress = new SyncProgress(progressMessages);
            var second = await UnityBakeCache.GetOrBakeAsync(project, entryId, "Nemu", forceRebake: false, FakeBake, progress);
            Assert.True(second.CacheHit);
            Assert.Equal(1, bakeCalls);
            Assert.Equal(first.ZipPath, second.ZipPath);
            Assert.Contains(UnityBakeCache.CacheHitProgressMessage, progressMessages);

            // 3. forceRebake: true bypasses cache and re-runs bake
            var forced = await UnityBakeCache.GetOrBakeAsync(project, entryId, "Nemu", forceRebake: true, FakeBake);
            Assert.False(forced.CacheHit);
            Assert.Equal(2, bakeCalls);
            Assert.Equal("Nemu_Run2", forced.AvatarName);

            // 4. Changing an Assets/ file size/timestamp invalidates cache
            string prefabPath = Path.Combine(project, "Assets", "Avatars", "Nemu.prefab");
            File.AppendAllText(prefabPath, "\n# edited");
            File.SetLastWriteTimeUtc(prefabPath, DateTime.UtcNow.AddSeconds(5));

            var afterAssetEdit = await UnityBakeCache.GetOrBakeAsync(project, entryId, "Nemu", forceRebake: false, FakeBake);
            Assert.False(afterAssetEdit.CacheHit);
            Assert.Equal(3, bakeCalls);
            Assert.NotEqual(first.ZipPath, afterAssetEdit.ZipPath);

            // 5. BridgeVersion mismatch inside cached zip causes invalidation
            CreateMinimalValidBundleZip(afterAssetEdit.ZipPath, bridgeVersion: UnityAutoBakeService.ExpectedBridgeVersion - 1, "StaleBridge");
            Assert.False(UnityBakeCache.IsValidCachedBundle(afterAssetEdit.ZipPath, UnityAutoBakeService.ExpectedBridgeVersion));

            var afterBridgeMismatch = await UnityBakeCache.GetOrBakeAsync(project, entryId, "Nemu", forceRebake: false, FakeBake);
            Assert.False(afterBridgeMismatch.CacheHit);
            Assert.Equal(4, bakeCalls);
        }
        finally
        {
            Directory.Delete(project, recursive: true);
        }
    }

    [Fact]
    public void UnityBakeCache_PrunesOldestBundlesAboveMaxLimit()
    {
        string project = CreateTempUnityProject();
        try
        {
            string cacheDir = UnityBakeCache.GetCacheDirectory(project);
            Directory.CreateDirectory(cacheDir);
            DateTime baseTime = DateTime.UtcNow.AddMinutes(-60);

            for (int i = 0; i < 28; i++)
            {
                string p = Path.Combine(cacheDir, $"entry-{i:D2}.manikin.zip");
                CreateMinimalValidBundleZip(p, UnityAutoBakeService.ExpectedBridgeVersion, $"Avatar{i}");
                File.SetLastWriteTimeUtc(p, baseTime.AddMinutes(i));
            }

            UnityBakeCache.PruneOldEntries(cacheDir, UnityBakeCache.MaxCachedBundles);
            var remaining = Directory.GetFiles(cacheDir, "*.manikin.zip");
            Assert.Equal(24, remaining.Length);
            Assert.DoesNotContain(remaining, p => Path.GetFileName(p) == "entry-00.manikin.zip");
            Assert.Contains(remaining, p => Path.GetFileName(p) == "entry-27.manikin.zip");
        }
        finally
        {
            Directory.Delete(project, recursive: true);
        }
    }

    [Fact]
    public void ManikinUpdaterCore_SemverComparison_HandlesStandardAndPrefixedVersions()
    {
        Assert.True(ManikinUpdaterCore.IsNewerVersion("0.8.1", "0.8.0"));
        Assert.True(ManikinUpdaterCore.IsNewerVersion("v0.9.0", "0.8.9"));
        Assert.True(ManikinUpdaterCore.IsNewerVersion("1.0.0", "0.8.0"));
        Assert.False(ManikinUpdaterCore.IsNewerVersion("0.8.0", "0.8.0"));
        Assert.False(ManikinUpdaterCore.IsNewerVersion("0.7.9", "0.8.0"));
        Assert.Throws<InvalidDataException>(() => ManikinUpdaterCore.IsNewerVersion("not-a-ver", "0.8.0"));
    }

    [Fact]
    public void ManikinUpdaterCore_GitHubReleaseParsing_EnforcesTrustedOriginAndDigest()
    {
        string sha = new string('a', 64);

        string validJson =
            $$"""
            {
              "tag_name": "v0.16.0",
              "draft": false,
              "prerelease": false,
              "assets": [
                {
                  "name": "Manikin.zip",
                  "size": 12345,
                  "digest": "sha256:{{sha.ToUpperInvariant()}}",
                  "browser_download_url": "https://github.com/rinchan-hoshino/manikin/releases/download/v0.16.0/Manikin.zip"
                },
                {
                  "name": "SHA256SUMS.txt",
                  "size": 80,
                  "browser_download_url": "https://github.com/rinchan-hoshino/manikin/releases/download/v0.16.0/SHA256SUMS.txt"
                }
              ]
            }
            """;
        var parsed = ManikinUpdaterCore.ParseGitHubReleaseLatest(validJson);
        Assert.Equal("0.16.0", parsed.Version);
        Assert.Equal(sha, parsed.Sha256);
        Assert.Equal(12345, parsed.Size);
        Assert.Equal("Manikin.zip", parsed.AssetName);
        Assert.EndsWith("SHA256SUMS.txt", parsed.Sha256SumsUrl, StringComparison.Ordinal);

        // Evil origin MUST be rejected
        string evilJson =
            $$"""
            {
              "tag_name": "v0.16.0",
              "assets": [
                {
                  "name": "Manikin.zip",
                  "size": 12345,
                  "digest": "sha256:{{sha}}",
                  "browser_download_url": "https://evil.example.com/Manikin.zip"
                }
              ]
            }
            """;
        Assert.Throws<InvalidDataException>(() => ManikinUpdaterCore.ParseGitHubReleaseLatest(evilJson));

        // Loopback rejected by default, allowed ONLY with allowLoopback: true
        string loopbackJson =
            $$"""
            {
              "tag_name": "v0.16.0",
              "assets": [
                {
                  "name": "Manikin.zip",
                  "size": 12345,
                  "digest": "sha256:{{sha}}",
                  "browser_download_url": "http://127.0.0.1:8787/Manikin.zip"
                }
              ]
            }
            """;
        Assert.Throws<InvalidDataException>(() => ManikinUpdaterCore.ParseGitHubReleaseLatest(loopbackJson, allowLoopback: false));
        var loopbackParsed = ManikinUpdaterCore.ParseGitHubReleaseLatest(loopbackJson, allowLoopback: true);
        Assert.Equal("0.16.0", loopbackParsed.Version);

        // Draft and prerelease MUST be rejected
        string prereleaseJson = validJson.Replace("\"prerelease\": false", "\"prerelease\": true");
        Assert.Throws<InvalidDataException>(() => ManikinUpdaterCore.ParseGitHubReleaseLatest(prereleaseJson));
    }

    [Fact]
    public void ManikinUpdaterCore_VerifiesBytesAndExtractsPayloads_AndPerformsAtomicSwap()
    {
        byte[] mainPayload = Encoding.UTF8.GetBytes("FAKE_MANIKIN_EXE_V081");
        byte[] nekoPayload = Encoding.UTF8.GetBytes("FAKE_NEKOMDL_EXE_V081");

        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var e1 = zip.CreateEntry("Manikin/Manikin.exe");
                using (var s1 = e1.Open()) s1.Write(mainPayload);

                var e2 = zip.CreateEntry("Manikin/tools/nekomdl.exe");
                using (var s2 = e2.Open()) s2.Write(nekoPayload);
            }
            zipBytes = ms.ToArray();
        }

        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

        // Exact verification passes
        ManikinUpdaterCore.VerifyArchiveBytes(zipBytes, zipBytes.LongLength, expectedSha);

        // Size mismatch & SHA mismatch MUST throw
        Assert.Throws<InvalidDataException>(() =>
            ManikinUpdaterCore.VerifyArchiveBytes(zipBytes, zipBytes.LongLength + 1, expectedSha));
        Assert.Throws<InvalidDataException>(() =>
            ManikinUpdaterCore.VerifyArchiveBytes(zipBytes, zipBytes.LongLength, new string('0', 64)));

        // Payload extraction
        var extracted = ManikinUpdaterCore.ExtractVerifiedPayloads(zipBytes);
        Assert.Equal(mainPayload, extracted.MainExeBytes);
        Assert.Equal(nekoPayload, extracted.NekoMdlBytes);

        // Atomic staging + swap + cleanup in temp app directory
        string appDir = Path.Combine(Path.GetTempPath(), "ManikinSwapTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(appDir, "tools"));
            File.WriteAllText(Path.Combine(appDir, "Manikin.exe"), "OLD_MANIKIN_V080");
            File.WriteAllText(Path.Combine(appDir, "tools", "nekomdl.exe"), "OLD_NEKOMDL_V080");

            ManikinUpdaterCore.StagePayloads(appDir, extracted);
            Assert.True(File.Exists(Path.Combine(appDir, "Manikin.exe.new")));
            Assert.True(File.Exists(Path.Combine(appDir, "tools", "nekomdl.exe.new")));

            bool swapped = ManikinUpdaterCore.ApplyStagedUpdate(appDir);
            Assert.True(swapped);

            Assert.Equal(mainPayload, File.ReadAllBytes(Path.Combine(appDir, "Manikin.exe")));
            Assert.Equal(nekoPayload, File.ReadAllBytes(Path.Combine(appDir, "tools", "nekomdl.exe")));
            Assert.Equal("OLD_MANIKIN_V080", File.ReadAllText(Path.Combine(appDir, "Manikin.exe.old")));
            Assert.Equal("OLD_NEKOMDL_V080", File.ReadAllText(Path.Combine(appDir, "tools", "nekomdl.exe.old")));
            Assert.False(File.Exists(Path.Combine(appDir, "Manikin.exe.new")));
            Assert.False(File.Exists(Path.Combine(appDir, "tools", "nekomdl.exe.new")));

            // Startup cleanup removes .old files
            ManikinUpdaterCore.CleanupStagedAndOldFiles(appDir, maxRetries: 2, retryDelayMs: 1);
            Assert.False(File.Exists(Path.Combine(appDir, "Manikin.exe.old")));
            Assert.False(File.Exists(Path.Combine(appDir, "tools", "nekomdl.exe.old")));
        }
        finally
        {
            Directory.Delete(appDir, recursive: true);
        }
    }

    [Fact]
    public void ManikinUpdaterCore_AutoDerivesHttpsOriginFromFeedUrl_AndRejectsInsecureHttp()
    {
        var httpsOrigins = ManikinUpdaterCore.ResolveAllowedDownloadOrigins("https://mirror.example.com/tools/manikin/latest.json");
        Assert.Contains("https://mirror.example.com/", httpsOrigins, StringComparer.OrdinalIgnoreCase);

        var customPortOrigins = ManikinUpdaterCore.ResolveAllowedDownloadOrigins("https://cdn.example.org:8443/releases/latest.json");
        Assert.Contains("https://cdn.example.org:8443/", customPortOrigins, StringComparer.OrdinalIgnoreCase);

        var httpOrigins = ManikinUpdaterCore.ResolveAllowedDownloadOrigins("http://insecure.example.com/latest.json");
        Assert.DoesNotContain(httpOrigins, o => o.StartsWith("http://insecure.example.com", StringComparison.OrdinalIgnoreCase));

        var loopbackOrigins = ManikinUpdaterCore.ResolveAllowedDownloadOrigins("http://127.0.0.1:8787/latest.json");
        Assert.DoesNotContain(loopbackOrigins, o => o.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ManikinV0157_HeaderUpdateButton_AlwaysVisibleForManualCheck_AndBuildImmunityWired()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Manikin.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        string repoRoot = dir!.FullName;

        string mainXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Manikin.App", "MainWindow.xaml"), Encoding.UTF8);
        string updaterCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Manikin.App", "AppAutoUpdater.cs"), Encoding.UTF8);
        string appCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Manikin.App", "App.xaml.cs"), Encoding.UTF8);
        string buildDistSh = File.ReadAllText(Path.Combine(repoRoot, "scripts", "build-dist.sh"), Encoding.UTF8);

        Assert.Contains("x:Name=\"HeaderUpdateButton\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"检查更新\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Visibility=\"Visible\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("TriggerManualCheck", updaterCs, StringComparison.Ordinal);
        Assert.Contains("SemaphoreSlim", updaterCs, StringComparison.Ordinal);
        Assert.Contains("ReadAsStreamAsync", updaterCs, StringComparison.Ordinal);
        Assert.Contains("--print-update-config", appCs, StringComparison.Ordinal);
        Assert.Contains("--no-incremental", buildDistSh, StringComparison.Ordinal);
    }

    private sealed class SyncProgress(List<string> sink) : IProgress<string>
    {
        public void Report(string value) => sink.Add(value);
    }
}
