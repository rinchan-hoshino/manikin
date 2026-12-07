using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Manikin.Core.Importers;
using Xunit;

namespace Manikin.Tests;

public sealed class UnityFastDiscoveryAndProgressTests
{
    private static readonly string VrcDescriptorScript =
        $"{{fileID: {UnityYamlAvatarScanner.DefaultVrcAvatarDescriptorFileId}, guid: {UnityYamlAvatarScanner.DefaultVrcAvatarDescriptorGuid}, type: 3}}";

    [Fact]
    public void UnityYamlAvatarScanner_DiscoversDirectPrefabNestedVariantAndSceneOverrides()
    {
        string tmpRoot = Path.Combine(Path.GetTempPath(), "manikin_yaml_scan_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tmpRoot, "Assets", "Avatars"));
            Directory.CreateDirectory(Path.Combine(tmpRoot, "Assets", "Editor"));
            Directory.CreateDirectory(Path.Combine(tmpRoot, "ProjectSettings"));

            // 1. Base avatar prefab (direct VRCAvatarDescriptor on root GO 100)
            const string baseGuid = "11111111111111111111111111111111";
            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Avatars", "Plum.prefab.meta"),
                $"fileFormatVersion: 2\nguid: {baseGuid}\n");
            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Avatars", "Plum.prefab"), $$"""
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!1 &100
                GameObject:
                  m_Name: Plum
                --- !u!4 &101
                Transform:
                  m_GameObject: {fileID: 100}
                  m_Father: {fileID: 0}
                --- !u!114 &102
                MonoBehaviour:
                  m_GameObject: {fileID: 100}
                  m_Enabled: 1
                  m_Script: {{VrcDescriptorScript}}
                """);

            // 2. Wrapper prefab (root GO 200 containing nested PrefabInstance of Plum.prefab with stripped GO 250)
            const string wrapperGuid = "22222222222222222222222222222222";
            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Avatars", "Wrapper.prefab.meta"),
                $"fileFormatVersion: 2\nguid: {wrapperGuid}\n");
            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Avatars", "Wrapper.prefab"), $$"""
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!1 &200
                GameObject:
                  m_Name: WrapperRoot
                --- !u!4 &201
                Transform:
                  m_GameObject: {fileID: 200}
                  m_Father: {fileID: 0}
                --- !u!1001 &210
                PrefabInstance:
                  m_Modification:
                    m_TransformParent: {fileID: 201}
                    m_Modifications: []
                  m_SourcePrefab: {fileID: 100100000, guid: {{baseGuid}}, type: 3}
                --- !u!1 &250 stripped
                GameObject:
                  m_CorrespondingSourceObject: {fileID: 100, guid: {{baseGuid}}, type: 3}
                  m_PrefabInstance: {fileID: 210}
                """);

            // 3. Binary prefab should be skipped cleanly without throwing
            File.WriteAllBytes(Path.Combine(tmpRoot, "Assets", "Avatars", "BinaryBroken.prefab"), [0x00, 0xFF, 0x01, 0x02]);
            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Avatars", "BinaryBroken.prefab.meta"),
                "fileFormatVersion: 2\nguid: 33333333333333333333333333333333\n");

            // 4. Ignored Editor prefab should NOT be emitted
            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Editor", "Ignored.prefab.meta"),
                "fileFormatVersion: 2\nguid: 44444444444444444444444444444444\n");
            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Editor", "Ignored.prefab"), $$"""
                %YAML 1.1
                --- !u!1 &400
                GameObject:
                  m_Name: Ignored
                --- !u!4 &401
                Transform:
                  m_GameObject: {fileID: 400}
                  m_Father: {fileID: 0}
                --- !u!114 &402
                MonoBehaviour:
                  m_GameObject: {fileID: 400}
                  m_Script: {{VrcDescriptorScript}}
                """);

            // 5. Scene with:
            //    (a) PrefabInstance of Wrapper with m_Name overrides on both root GO 200 and stripped child GO 250
            //    (b) Direct nested scene GameObject with Unicode-escaped m_Name
            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Main.unity"), $$"""
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!1001 &500
                PrefabInstance:
                  m_Modification:
                    m_TransformParent: {fileID: 0}
                    m_Modifications:
                    - target: {fileID: 200, guid: {{wrapperGuid}},
                        type: 3}
                      propertyPath: m_Name
                      value: KLab_Avatar_plum_UsagisanRoomWearRe
                      objectReference: {fileID: 0}
                    - target: {fileID: 250, guid: {{wrapperGuid}},
                        type: 3}
                      propertyPath: m_Name
                      value: KLab_Avatar_plum_UsagisanRoomWearRe
                      objectReference: {fileID: 0}
                  m_SourcePrefab: {fileID: 100100000, guid: {{wrapperGuid}}, type: 3}
                --- !u!1 &600
                GameObject:
                  m_Name: StageFolder
                --- !u!4 &601
                Transform:
                  m_GameObject: {fileID: 600}
                  m_Father: {fileID: 0}
                --- !u!1 &610
                GameObject:
                  m_Name: "KLab_Avatar_\u30B7\u30E5\u30AC\u30FC"
                --- !u!4 &611
                Transform:
                  m_GameObject: {fileID: 610}
                  m_Father: {fileID: 601}
                --- !u!114 &612
                MonoBehaviour:
                  m_GameObject: {fileID: 610}
                  m_Script: {{VrcDescriptorScript}}
                """);

            var discovered = UnityAutoBakeService.DiscoverAvatarsFast(tmpRoot);

            // Only Scene avatars are emitted (no standalone Prefab entries, while scene PrefabInstances are still resolved)
            Assert.Equal(2, discovered.Count);
            Assert.All(discovered, a => Assert.Equal("Scene", a.SourceType));
            Assert.DoesNotContain(discovered, a => string.Equals(a.SourceType, "Prefab", StringComparison.OrdinalIgnoreCase));

            var usagi = Assert.Single(discovered, a => a.Name == "KLab_Avatar_plum_UsagisanRoomWearRe");
            Assert.Equal("Assets/Main.unity", usagi.AssetPath);
            Assert.Equal("KLab_Avatar_plum_UsagisanRoomWearRe/KLab_Avatar_plum_UsagisanRoomWearRe", usagi.HierarchyPath);
            Assert.Equal("Main · KLab_Avatar_plum_UsagisanRoomWearRe", usagi.DisplayName);
            Assert.DoesNotContain("场景:", usagi.DisplayName);

            var sugar = Assert.Single(discovered, a => a.Name == "KLab_Avatar_シュガー");
            Assert.Equal("StageFolder/KLab_Avatar_シュガー", sugar.HierarchyPath);
            Assert.Equal("Main · StageFolder / KLab_Avatar_シュガー", sugar.DisplayName);
        }
        finally
        {
            if (Directory.Exists(tmpRoot))
                Directory.Delete(tmpRoot, recursive: true);
        }
    }

    [Fact]
    public void UnityYamlAvatarScanner_SceneOnlyNaturalOrdering_AndCleanDisplayNames()
    {
        string tmpRoot = Path.Combine(Path.GetTempPath(), "manikin_scene_sort_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tmpRoot, "Assets", "Prefabs"));
            Directory.CreateDirectory(Path.Combine(tmpRoot, "Assets", "Scenes"));
            Directory.CreateDirectory(Path.Combine(tmpRoot, "ProjectSettings"));

            // Base prefab + Prefab Variant (both have descriptor; neither should appear as standalone Prefab)
            const string baseGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            const string variantGuid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Prefabs", "BaseAvatar.prefab.meta"),
                $"fileFormatVersion: 2\nguid: {baseGuid}\n");
            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Prefabs", "BaseAvatar.prefab"), $$"""
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!1 &100
                GameObject:
                  m_Name: BaseAvatar
                --- !u!4 &101
                Transform:
                  m_GameObject: {fileID: 100}
                  m_Father: {fileID: 0}
                --- !u!114 &102
                MonoBehaviour:
                  m_GameObject: {fileID: 100}
                  m_Script: {{VrcDescriptorScript}}
                """);

            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Prefabs", "VariantAvatar.prefab.meta"),
                $"fileFormatVersion: 2\nguid: {variantGuid}\n");
            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Prefabs", "VariantAvatar.prefab"), $$"""
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!1001 &200
                PrefabInstance:
                  m_Modification:
                    m_TransformParent: {fileID: 0}
                    m_Modifications:
                    - target: {fileID: 100, guid: {{baseGuid}}, type: 3}
                      propertyPath: m_Name
                      value: Outfit2
                      objectReference: {fileID: 0}
                  m_SourcePrefab: {fileID: 100100000, guid: {{baseGuid}}, type: 3}
                """);

            // Scenes with numeric names (10, 2, 1) and matching scene/avatar name (Mio.unity -> Mio)
            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Scenes", "Scene10.unity"), $$"""
                %YAML 1.1
                --- !u!1 &10
                GameObject:
                  m_Name: Char10
                --- !u!4 &11
                Transform:
                  m_GameObject: {fileID: 10}
                  m_Father: {fileID: 0}
                --- !u!114 &12
                MonoBehaviour:
                  m_GameObject: {fileID: 10}
                  m_Script: {{VrcDescriptorScript}}
                """);

            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Scenes", "Scene2.unity"), $$"""
                %YAML 1.1
                --- !u!1 &20
                GameObject:
                  m_Name: Outfit10
                --- !u!4 &21
                Transform:
                  m_GameObject: {fileID: 20}
                  m_Father: {fileID: 0}
                --- !u!114 &22
                MonoBehaviour:
                  m_GameObject: {fileID: 20}
                  m_Script: {{VrcDescriptorScript}}
                --- !u!1001 &23
                PrefabInstance:
                  m_Modification:
                    m_TransformParent: {fileID: 0}
                    m_Modifications: []
                  m_SourcePrefab: {fileID: 100100000, guid: {{variantGuid}}, type: 3}
                --- !u!1 &24
                GameObject:
                  m_Name: Outfit1
                --- !u!4 &25
                Transform:
                  m_GameObject: {fileID: 24}
                  m_Father: {fileID: 0}
                --- !u!114 &26
                MonoBehaviour:
                  m_GameObject: {fileID: 24}
                  m_Script: {{VrcDescriptorScript}}
                """);

            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Scenes", "Scene1.unity"), $$"""
                %YAML 1.1
                --- !u!1 &30
                GameObject:
                  m_Name: First
                --- !u!4 &31
                Transform:
                  m_GameObject: {fileID: 30}
                  m_Father: {fileID: 0}
                --- !u!114 &32
                MonoBehaviour:
                  m_GameObject: {fileID: 30}
                  m_Script: {{VrcDescriptorScript}}
                """);

            File.WriteAllText(Path.Combine(tmpRoot, "Assets", "Scenes", "Mio.unity"), $$"""
                %YAML 1.1
                --- !u!1 &40
                GameObject:
                  m_Name: Mio
                --- !u!4 &41
                Transform:
                  m_GameObject: {fileID: 40}
                  m_Father: {fileID: 0}
                --- !u!114 &42
                MonoBehaviour:
                  m_GameObject: {fileID: 40}
                  m_Script: {{VrcDescriptorScript}}
                """);

            var discovered = UnityAutoBakeService.DiscoverAvatarsFast(tmpRoot);

            // Must be 100% Scene entries, preserving Prefab Variant inside Scene2, sorted naturally:
            // Mio, Scene1 · First, Scene2 · Outfit1, Scene2 · Outfit2, Scene2 · Outfit10, Scene10 · Char10
            Assert.All(discovered, a => Assert.Equal("Scene", a.SourceType));
            Assert.Equal(
                [
                    "Mio",
                    "Scene1 · First",
                    "Scene2 · Outfit1",
                    "Scene2 · Outfit2",
                    "Scene2 · Outfit10",
                    "Scene10 · Char10"
                ],
                discovered.Select(a => a.DisplayName).ToArray());

            // Active scene always floats to top and gets clean suffix; stale Prefab entries are dropped
            var withActiveAndStale = new List<UnityProjectAvatarInfo>(discovered.Reverse())
            {
                new("StalePrefab", "Prefab", "Assets/Prefabs/BaseAvatar.prefab", "", false),
                new("Mio", "Scene", "Assets/Scenes/MioActive.unity", "Mio", true)
            };
            var sorted = UnityProjectAvatarInfo.SortSceneAvatars(withActiveAndStale);
            Assert.DoesNotContain(sorted, a => a.SourceType == "Prefab");
            Assert.Equal("MioActive · Mio（当前场景）", sorted[0].DisplayName);

            var sameNameActive = new UnityProjectAvatarInfo("Mio", "Scene", "Assets/Scenes/Mio.unity", "Mio", true);
            Assert.Equal("Mio（当前场景）", sameNameActive.DisplayName);

            // PackageEntry sorting matches UnityProjectAvatarInfo.SortSceneAvatars identically
            var pkgEntries = sorted
                .Reverse<UnityProjectAvatarInfo>()
                .Select(a => new Manikin.Core.Models.AvatarPackageEntry
                {
                    Id = a.EntryId,
                    DisplayName = a.DisplayName,
                    AssetPath = a.AssetPath,
                    Kind = a.SourceType,
                    Score = a.IsActiveScene ? 100 : 75
                })
                .ToList();
            var sortedPkg = UnityProjectAvatarInfo.SortScenePackageEntries(pkgEntries);
            Assert.Equal(sorted.Select(a => a.EntryId).ToArray(), sortedPkg.Select(e => e.Id).ToArray());

            // Bridge v14 contract check: no Prefab discovery, no mtime shuffle, no 24-scene cap
            Assert.Equal(23, UnityAutoBakeService.ExpectedBridgeVersion);
            string bridgeCode = UnityAutoBakeService.LoadEmbeddedBridgeScript();
            Assert.Contains("public const int BridgeVersion = 23;", bridgeCode);
            Assert.DoesNotContain("AssetDatabase.FindAssets(\"t:Prefab\"", bridgeCode, StringComparison.Ordinal);
            Assert.DoesNotContain("File.GetLastWriteTimeUtc", bridgeCode, StringComparison.Ordinal);
            Assert.DoesNotContain("Math.Min(scenePaths.Count, 24)", bridgeCode, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tmpRoot))
                Directory.Delete(tmpRoot, recursive: true);
        }
    }

    [Fact]
    public void UnityYamlAvatarScanner_MatchesRealUnityProjectBaselineWhenPresent()
    {
        const string realProject = "/tmp/manikin-v8-unity";
        const string baselineJson = "/tmp/manikin-v8-diag/resp_list.json";
        if (!Directory.Exists(realProject) || !File.Exists(baselineJson))
            return;

        var sw = Stopwatch.StartNew();
        var discovered = UnityAutoBakeService.DiscoverAvatarsFast(realProject);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 2500, $"Expected fast YAML scan, took {sw.ElapsedMilliseconds}ms");
        Assert.All(discovered, a => Assert.Equal("Scene", a.SourceType));
        Assert.NotEmpty(discovered);

        // Compare against Unity batchmode resp_list.json ground truth (Scene entries only)
        using var doc = JsonDocument.Parse(File.ReadAllText(baselineJson));
        var expectedEntries = doc.RootElement.GetProperty("avatars")
            .EnumerateArray()
            .Where(e => string.Equals(e.GetProperty("sourceType").GetString(), "Scene", StringComparison.OrdinalIgnoreCase))
            .Select(e => $"{e.GetProperty("sourceType").GetString()}|{e.GetProperty("assetPath").GetString()}|{e.GetProperty("hierarchyPath").GetString()}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var actualEntries = discovered
            .Select(a => a.EntryId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int matched = expectedEntries.Count(actualEntries.Contains);
        double recall = expectedEntries.Count > 0 ? (double)matched / expectedEntries.Count : 1.0;
        Assert.True(recall >= 0.95,
            $"Fast YAML scan matched {matched}/{expectedEntries.Count} ({recall:P1}) of Unity resp_list.json in {sw.ElapsedMilliseconds}ms. " +
            $"Missing sample: {string.Join(", ", expectedEntries.Except(actualEntries).Take(8))}");
    }

    [Fact]
    public void UnityAutoBakeService_PumpUnityLogProgress_ParsesAssetImportsCompileAndNdmfLines()
    {
        Assert.True(UnityAutoBakeService.TryFormatUnityLogProgressLine(
            "Start importing Assets/Amatousagi/Plum/Textures/Shoes.png using Guid(1234567890abcdef) Importer(-1,0000)",
            out string? importMsg, out bool importHigh));
        Assert.False(importHigh);
        Assert.Contains("Unity 正在导入缓存:", importMsg);
        Assert.Contains("Shoes.png", importMsg);

        Assert.True(UnityAutoBakeService.TryFormatUnityLogProgressLine(
            "Start importing Packages/nadena.dev.ndmf/__Generated/Avatar(Clone)/_assets/assets 1.asset using Guid(abcd)",
            out string? ndmfGenMsg, out bool ndmfGenHigh));
        Assert.False(ndmfGenHigh);
        Assert.Contains("VRCSDK 角色预处理临时资源:", ndmfGenMsg);

        Assert.True(UnityAutoBakeService.TryFormatUnityLogProgressLine(
            "DisplayProgressbar: Compiling Scripts", out string? compileMsg, out bool compileHigh));
        Assert.True(compileHigh);
        Assert.Equal("Unity 正在编译脚本...", compileMsg);

        Assert.True(UnityAutoBakeService.TryFormatUnityLogProgressLine(
            "AssetDatabase: script compilation time: 0.790226s", out string? compile2Msg, out bool compile2High));
        Assert.True(compile2High);
        Assert.Equal("Unity 正在编译脚本...", compile2Msg);

        Assert.True(UnityAutoBakeService.TryFormatUnityLogProgressLine(
            "[ManikinBridge] Exporting avatar via NDMF...", out string? bridgeMsg, out bool bridgeHigh));
        Assert.True(bridgeHigh);
        Assert.Equal("VRCSDK 角色预处理进行中...", bridgeMsg);

        Assert.False(UnityAutoBakeService.TryFormatUnityLogProgressLine(
            "[Performance] Compiling Scripts : 1 samples", out _, out _));

        // Verify PumpUnityLogProgress incremental offset & throttling
        string tmpLog = Path.Combine(Path.GetTempPath(), "manikin_log_pump_" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            var reported = new List<string>();
            var progress = new SyncProgress(reported);
            var throttle = new UnityAutoBakeService.LogProgressThrottleState();

            File.WriteAllText(tmpLog, string.Join('\n', new[]
            {
                "Application.AssetDatabase Initial Refresh Start",
                "Start importing Assets/Tex/A.png using Guid(1111) Importer(-1,0)",
                "Start importing Assets/Tex/B.png using Guid(2222) Importer(-1,0)",
                "Start importing Assets/Tex/Shoes.png using Guid(3333) Importer(-1,0)"
            }) + "\n", Encoding.UTF8);

            long pos = UnityAutoBakeService.PumpUnityLogProgress(tmpLog, 0, progress, throttle, minAssetReportIntervalMs: 0);
            Assert.True(pos > 0);
            Assert.Contains("Unity 正在初始化资源缓存...", reported);
            // Burst of 3 asset imports collapses to the latest asset in the chunk
            Assert.Single(reported, m => m.Contains("Unity 正在导入缓存:"));
            Assert.Contains(reported, m => m.Contains("Shoes.png"));

            // Append script compile + NDMF stage and pump incrementally from pos
            File.AppendAllText(tmpLog,
                "DisplayProgressbar: Compiling Scripts\n" +
                "[ManikinBridge] Running NDMF preprocess...\n", Encoding.UTF8);

            long pos2 = UnityAutoBakeService.PumpUnityLogProgress(tmpLog, pos, progress, throttle, minAssetReportIntervalMs: 250);
            Assert.True(pos2 > pos);
            Assert.Contains("Unity 正在编译脚本...", reported);
            Assert.Contains("VRCSDK 角色预处理进行中...", reported);
        }
        finally
        {
            if (File.Exists(tmpLog))
                File.Delete(tmpLog);
        }
    }

    private sealed class SyncProgress(List<string> sink) : IProgress<string>
    {
        public void Report(string value) => sink.Add(value);
    }
}
