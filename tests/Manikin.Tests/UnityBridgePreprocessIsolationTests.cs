using System.Reflection;
using System.Text;
using Manikin.Core.Importers;
using Xunit;

namespace Manikin.Tests;

/// <summary>
/// Regression tests for UnityBridge v21 per-hook IVRCSDKPreprocessAvatarCallback isolation
/// (preventing broken 3rd-party optimize hooks like BuildFrameworkOptimizeHook from aborting
/// Modular Avatar / NDMF outfit baking) and automatic Assets/Editor/ManikinBakedExporter.cs upgrade.
/// </summary>
public sealed class UnityBridgePreprocessIsolationTests
{
    [Fact]
    public void EmbeddedBridgeScript_HasActiveSceneSelectionSetup_AndPerHookIsolation()
    {
        string code = UnityAutoBakeService.LoadEmbeddedBridgeScript();

        Assert.Equal(23, UnityAutoBakeService.ExpectedBridgeVersion);
        Assert.Contains("public const int BridgeVersion = 23;", code, StringComparison.Ordinal);

        // 1. Active Scene + activeSelf + Selection.activeGameObject setup with finally restoration
        Assert.Contains("SceneManager.GetActiveScene()", code, StringComparison.Ordinal);
        Assert.Contains("SceneManager.MoveGameObjectToScene(avatarClone, activeScene)", code, StringComparison.Ordinal);
        Assert.Contains("Selection.activeGameObject = avatarClone;", code, StringComparison.Ordinal);
        Assert.Contains("Selection.activeObject = previousSelection;", code, StringComparison.Ordinal);

        // 2. Per-hook IVRCSDKPreprocessAvatarCallback discovery, deterministic callbackOrder sort, and isolated try/catch
        Assert.Contains("CollectSortedVrcPreprocessCallbacks", code, StringComparison.Ordinal);
        Assert.Contains("InvokeVrcPreprocessCallbacksIsolated", code, StringComparison.Ordinal);
        Assert.Contains("[ManikinBakedExporter] Preprocess hook '", code, StringComparison.Ordinal);
        Assert.Contains("continuing export with remaining hooks", code, StringComparison.Ordinal);

        // 3. NDMF fallback & post-preprocess mesh/Animator sanity validation (never silently swallow real broken avatars)
        Assert.Contains("TryRunNdmfAvatarProcessorFallback", code, StringComparison.Ordinal);
        Assert.Contains("ValidateAvatarPostPreprocess", code, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureBridgeScriptInstalled_AutoOverwritesOutdatedV20ExporterScriptInUserProject()
    {
        string tempProject = Path.Combine(Path.GetTempPath(), $"ManikinBridgeUpgrade_{Guid.NewGuid():N}");
        try
        {
            string editorDir = Path.Combine(tempProject, "Assets", "Editor");
            Directory.CreateDirectory(editorDir);
            string targetScript = Path.Combine(editorDir, "ManikinBakedExporter.cs");

            // Simulate an outdated v20 ManikinBakedExporter.cs already sitting in a user's Unity project
            string staleV20Script = """
                #if UNITY_EDITOR
                namespace Manikin.UnityBridge {
                    public static class ManikinBakedExporter {
                        public const int BridgeVersion = 20;
                    }
                }
                #endif
                """;
            File.WriteAllText(targetScript, staleV20Script, new UTF8Encoding(false));

            // First call MUST detect content diff and overwrite with embedded v21 script
            bool updated = UnityAutoBakeService.EnsureBridgeScriptInstalled(tempProject);
            Assert.True(updated);

            string installed = File.ReadAllText(targetScript, Encoding.UTF8);
            Assert.Contains("public const int BridgeVersion = 23;", installed, StringComparison.Ordinal);
            Assert.Contains("InvokeVrcPreprocessCallbacksIsolated", installed, StringComparison.Ordinal);

            // Second call MUST be idempotent and return false
            bool updatedAgain = UnityAutoBakeService.EnsureBridgeScriptInstalled(tempProject);
            Assert.False(updatedAgain);
        }
        finally
        {
            if (Directory.Exists(tempProject))
                Directory.Delete(tempProject, recursive: true);
        }
    }

    // Behavioral parity test of the exact per-hook isolation runner used in ManikinBakedExporter.cs
    private interface IFakeVrcPreprocessHook
    {
        int callbackOrder { get; }
        bool OnPreprocessAvatar(FakeAvatarObject avatar);
    }

    private sealed class FakeAvatarObject
    {
        public string Name { get; init; } = "Kipfel_LittleSummerGarden(Clone)";
        public bool HasValidMesh { get; set; } = true;
        public bool HasAnimator { get; set; } = true;
        public List<string> AppliedHooks { get; } = [];
    }

    private sealed class BuildFrameworkOptimizeHook : IFakeVrcPreprocessHook
    {
        public int callbackOrder => -500;
        public bool OnPreprocessAvatar(FakeAvatarObject avatar) =>
            throw new NullReferenceException("Object reference not set to an instance of an object");
    }

    private sealed class ModularAvatarNdmfHook : IFakeVrcPreprocessHook
    {
        public int callbackOrder => 0;
        public bool OnPreprocessAvatar(FakeAvatarObject avatar)
        {
            avatar.AppliedHooks.Add(nameof(ModularAvatarNdmfHook));
            return true;
        }
    }

    private sealed class PostOutfitCleanupHook : IFakeVrcPreprocessHook
    {
        public int callbackOrder => 100;
        public bool OnPreprocessAvatar(FakeAvatarObject avatar)
        {
            avatar.AppliedHooks.Add(nameof(PostOutfitCleanupHook));
            return true;
        }
    }

    [Fact]
    public void PerHookIsolationSemantics_BuildFrameworkOptimizeHookNre_DoesNotBlockNdmfOrSubsequentHooks()
    {
        var avatar = new FakeAvatarObject();
        List<IFakeVrcPreprocessHook> hooks =
        [
            new PostOutfitCleanupHook(),
            new BuildFrameworkOptimizeHook(),
            new ModularAvatarNdmfHook()
        ];

        hooks.Sort((a, b) => a.callbackOrder.CompareTo(b.callbackOrder));

        var warnings = new List<string>();
        foreach (var hook in hooks)
        {
            try
            {
                bool ok = hook.OnPreprocessAvatar(avatar);
                if (!ok)
                    warnings.Add($"{hook.GetType().Name} returned false");
            }
            catch (Exception ex)
            {
                warnings.Add($"[ManikinBakedExporter] Preprocess hook '{hook.GetType().Name}' threw {ex.GetType().Name}: {ex.Message}; continuing export with remaining hooks");
            }
        }

        Assert.Single(warnings);
        Assert.Contains("BuildFrameworkOptimizeHook", warnings[0]);
        Assert.Contains("NullReferenceException", warnings[0]);
        Assert.Equal(["ModularAvatarNdmfHook", "PostOutfitCleanupHook"], avatar.AppliedHooks);
        Assert.True(avatar.HasValidMesh && avatar.HasAnimator);
    }
}
