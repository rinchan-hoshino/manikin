#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Playables;
using UnityEngine.SceneManagement;

namespace Manikin.UnityBridge
{
    /// <summary>
    /// Zero-dependency Unity Editor bridge (v17) for Manikin.
    /// Clones the target VRChat avatar into a valid active Scene with official VRCSDK "(Clone)" semantics,
    /// configures AvatarOptimizer (AAO) non-destructively (keeping mesh/blendshape/unused-object optimization
    /// while disabling mergeSkinnedMesh so independent outfit toggles remain intact),
    /// runs VRChat SDK's VRCBuildPipelineCallbacks.OnPreprocessAvatar (NDMF, Modular Avatar, VRCFury, AAO, etc.),
    /// evaluates initial avatar state (active flags, non-humanoid Transform TRS, BlendShape weights, MotionTime, Direct BlendTrees)
    /// using Unity's native Animator + PlayableGraph on the FX layer with expressionParameter defaults while strictly
    /// preserving the clean Humanoid rest pose (preventing Action/Additive/Gesture locomotion/AFK poses from bending limbs),
    /// extracts and static-evaluates all Unity/VRC Constraints (Parent/Position/Rotation/Scale/Aim),
    /// filters out unassigned-material / degenerate AntiCulling dummy meshes,
    /// bakes lilToon/Poiyomi/Standard/Glass textures with strict explicit-Opaque alpha=255 enforcement,
    /// extracts compiled VRCPhysBone/DynamicBone chains & colliders,
    /// and exports a lossless .manikin.zip bundle (Manifest v3, MeshBinary v2 with NormalDeltas).
    /// </summary>
    [InitializeOnLoad]
    public static class ManikinBakedExporter
    {
        private const string MenuPath = "Tools/Manikin/Export Baked Avatar (.manikin)";
        public const int BridgeVersion = 23;
        private const int ManifestVersion = 3;
        private const int MeshBinaryVersion = 2;
        private const int BinaryMagic = 0x424D4B4D; // "MKMB"

        private static double _nextIpcPollTime;
        private static double _nextHeartbeatTime;
        private static bool _ipcBusy;
        private static bool _isResidentMode;
        private static int _residentParentPid;
        private static long _lastIpcActivityUtcTicks = DateTime.UtcNow.Ticks;
        private static volatile bool _shutdownRequested;
        private static volatile bool _watchdogTriggered;
        private static double _nextResidentLifecycleCheckTime;
        private static System.Threading.Thread _residentWatchdogThread;

        static ManikinBakedExporter()
        {
            if (Application.isBatchMode)
            {
                // If domain reload occurred while running as a resident headless worker, re-arm IPC & watchdog
                if (HasCommandLineArg("RunResidentFromCommandLine"))
                {
                    StartResidentWorkerInternal();
                }
                return;
            }

            EnsureIpcListenerStarted();
        }

        private static bool HasCommandLineArg(string token)
        {
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] != null && args[i].IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static void EnsureIpcListenerStarted()
        {
            try
            {
                Application.runInBackground = true;
                TouchIpcActivity();
                WriteBridgeReadyMarker();
                EditorApplication.update -= PollIpcRequests;
                EditorApplication.update += PollIpcRequests;
                EditorApplication.quitting -= RemoveBridgeReadyMarker;
                EditorApplication.quitting += RemoveBridgeReadyMarker;
                AssemblyReloadEvents.beforeAssemblyReload -= RemoveBridgeReadyMarker;
                AssemblyReloadEvents.beforeAssemblyReload += RemoveBridgeReadyMarker;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[ManikinBridge] Failed to initialize IPC listener: " + ex.Message);
            }
        }

        private static void TouchIpcActivity()
        {
            System.Threading.Interlocked.Exchange(ref _lastIpcActivityUtcTicks, DateTime.UtcNow.Ticks);
        }

        private static DateTime GetLastIpcActivityUtc()
        {
            long ticks = System.Threading.Interlocked.Read(ref _lastIpcActivityUtcTicks);
            return new DateTime(ticks, DateTimeKind.Utc);
        }

        private static string GetBridgeDirectory()
        {
            string projectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? Directory.GetCurrentDirectory();
            return Path.Combine(projectRoot, "Temp", "ManikinBridge");
        }

        private static void WriteBridgeReadyMarker()
        {
            try
            {
                string dir = GetBridgeDirectory();
                Directory.CreateDirectory(dir);
                string markerPath = Path.Combine(dir, "bridge_ready.txt");
                StringBuilder sb = new StringBuilder(192);
                sb.Append("BridgeVersion=").Append(BridgeVersion).Append('\n');
                sb.Append("UnityVersion=").Append(Application.unityVersion).Append('\n');
                sb.Append("Pid=").Append(System.Diagnostics.Process.GetCurrentProcess().Id).Append('\n');
                sb.Append("Mode=").Append(_isResidentMode ? "Resident" : "Editor").Append('\n');
                sb.Append("UtcTicks=").Append(DateTime.UtcNow.Ticks).Append('\n');
                if (_residentParentPid > 0)
                    sb.Append("ParentPid=").Append(_residentParentPid).Append('\n');
                WriteFileAtomic(markerPath, sb.ToString());
            }
            catch
            {
                // Non-fatal
            }
        }

        private static void RemoveBridgeReadyMarker()
        {
            try
            {
                string markerPath = Path.Combine(GetBridgeDirectory(), "bridge_ready.txt");
                if (File.Exists(markerPath))
                    File.Delete(markerPath);
            }
            catch { }
        }

        /// <summary>
        /// Lazy parent-bound resident headless worker entrypoint invoked WITHOUT -quit:
        /// Unity.exe -batchmode [-nographics] -projectPath ... -logFile ... -executeMethod Manikin.UnityBridge.ManikinBakedExporter.RunResidentFromCommandLine -manikinParentPid &lt;pid&gt;
        /// </summary>
        public static void RunResidentFromCommandLine()
        {
            try
            {
                StartResidentWorkerInternal();
                Debug.Log("[ManikinBridge] Resident IPC worker ready (BridgeVersion=" + BridgeVersion +
                          ", Pid=" + System.Diagnostics.Process.GetCurrentProcess().Id +
                          ", ParentPid=" + _residentParentPid + ").");
            }
            catch (Exception ex)
            {
                Exception rootEx = UnwrapException(ex);
                Debug.LogError("[ManikinBridge] RunResidentFromCommandLine failed: " + FormatExceptionSummary(ex));
                Debug.LogException(rootEx);
                try
                {
                    string fallbackRespPath = Path.Combine(GetBridgeDirectory(), "response.json");
                    WriteFileAtomic(fallbackRespPath, BuildErrorResponse("", FormatExceptionSummary(ex)));
                }
                catch { }
                EditorApplication.Exit(1);
            }
        }

        private static void StartResidentWorkerInternal()
        {
            _isResidentMode = true;
            _shutdownRequested = false;
            _watchdogTriggered = false;
            _residentParentPid = ParseIntCommandLineArg("-manikinParentPid");
            TouchIpcActivity();
            EnsureIpcListenerStarted();

            EditorApplication.update -= CheckResidentLifecycle;
            EditorApplication.update += CheckResidentLifecycle;

            if (_residentWatchdogThread == null || !_residentWatchdogThread.IsAlive)
            {
                _residentWatchdogThread = new System.Threading.Thread(ResidentWatchdogLoop)
                {
                    IsBackground = true,
                    Name = "ManikinResidentWatchdog"
                };
                _residentWatchdogThread.Start();
            }
        }

        private static int ParseIntCommandLineArg(string flag)
        {
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(args[i + 1], out int parsed) && parsed > 0)
                    {
                        return parsed;
                    }
                }
            }
            catch { }
            return 0;
        }

        private static bool IsProcessAlive(int pid)
        {
            if (pid <= 0)
                return true;
            try
            {
                using (System.Diagnostics.Process proc = System.Diagnostics.Process.GetProcessById(pid))
                {
                    return !proc.HasExited;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void ResidentWatchdogLoop()
        {
            while (true)
            {
                System.Threading.Thread.Sleep(2000);
                if (!_isResidentMode)
                    return;

                bool parentGone = _residentParentPid > 0 && !IsProcessAlive(_residentParentPid);

                if (_shutdownRequested || parentGone)
                {
                    _watchdogTriggered = true;
                    RemoveBridgeReadyMarker();
                    try
                    {
                        EditorApplication.delayCall += () =>
                        {
                            try { EditorApplication.Exit(0); } catch { }
                        };
                    }
                    catch { }

                    // Give Unity main thread a few seconds to exit cleanly, then force fallback exit
                    System.Threading.Thread.Sleep(4000);
                    try { Environment.Exit(0); } catch { }
                    return;
                }
            }
        }

        private static void CheckResidentLifecycle()
        {
            if (!_isResidentMode)
                return;

            if (_shutdownRequested || _watchdogTriggered)
            {
                RemoveBridgeReadyMarker();
                EditorApplication.Exit(0);
                return;
            }

            double now = EditorApplication.timeSinceStartup;
            if (now < _nextResidentLifecycleCheckTime)
                return;
            _nextResidentLifecycleCheckTime = now + 2.0;

            bool parentGone = _residentParentPid > 0 && !IsProcessAlive(_residentParentPid);
            if (parentGone)
            {
                Debug.Log("[ManikinBridge] Resident worker exiting (parent exited).");
                _shutdownRequested = true;
                RemoveBridgeReadyMarker();
                EditorApplication.Exit(0);
            }
        }

        private static void PollIpcRequests()
        {
            if (_ipcBusy || EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                return;

            double now = EditorApplication.timeSinceStartup;
            if (!_isResidentMode && now >= _nextHeartbeatTime)
            {
                _nextHeartbeatTime = now + 2.0;
                WriteBridgeReadyMarker();
            }

            if (now < _nextIpcPollTime)
                return;
            _nextIpcPollTime = now + 0.25;

            string dir = GetBridgeDirectory();
            string reqPath = Path.Combine(dir, "request.json");
            if (!File.Exists(reqPath))
                return;

            _ipcBusy = true;
            TouchIpcActivity();
            try
            {
                string reqJson = File.ReadAllText(reqPath, Encoding.UTF8);
                try { File.Delete(reqPath); } catch { }

                BridgeRequest req = JsonUtility.FromJson<BridgeRequest>(reqJson);
                string respJson = ExecuteBridgeRequest(req, isBatchMode: _isResidentMode);
                string respPath = Path.Combine(dir, "response.json");
                WriteFileAtomic(respPath, respJson);
                TouchIpcActivity();

                if (_shutdownRequested)
                {
                    RemoveBridgeReadyMarker();
                    EditorApplication.delayCall += () => EditorApplication.Exit(0);
                }
            }
            catch (Exception ex)
            {
                Exception rootEx = UnwrapException(ex);
                Debug.LogException(rootEx);
                try
                {
                    string respPath = Path.Combine(dir, "response.json");
                    WriteFileAtomic(respPath, BuildErrorResponse("", FormatExceptionSummary(ex)));
                }
                catch { }
            }
            finally
            {
                _ipcBusy = false;
                TouchIpcActivity();
            }
        }

        /// <summary>
        /// Batchmode CLI entrypoint invoked via:
        /// Unity.exe -batchmode -nographics -quit -projectPath ... -executeMethod Manikin.UnityBridge.ManikinBakedExporter.BatchProcessFromCommandLine -manikinRequest &lt;jsonPath&gt;
        /// </summary>
        public static void BatchProcessFromCommandLine()
        {
            string reqPath = null;
            string respPath = null;
            string reqId = "";
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (string.Equals(args[i], "-manikinRequest", StringComparison.OrdinalIgnoreCase))
                        reqPath = args[i + 1];
                    else if (string.Equals(args[i], "-manikinResponse", StringComparison.OrdinalIgnoreCase))
                        respPath = args[i + 1];
                }

                if (string.IsNullOrEmpty(respPath))
                {
                    string reqDir = !string.IsNullOrEmpty(reqPath)
                        ? (Path.GetDirectoryName(reqPath) ?? GetBridgeDirectory())
                        : GetBridgeDirectory();
                    respPath = Path.Combine(reqDir, "response.json");
                }

                if (string.IsNullOrEmpty(reqPath) || !File.Exists(reqPath))
                {
                    string missingMsg = "Missing or invalid -manikinRequest file: " + (reqPath ?? "<null>");
                    Debug.LogError("[ManikinBridge] " + missingMsg);
                    try { WriteFileAtomic(respPath, BuildErrorResponse("", missingMsg)); } catch { }
                    EditorApplication.Exit(2);
                    return;
                }

                string reqJson = File.ReadAllText(reqPath, Encoding.UTF8);
                BridgeRequest req = JsonUtility.FromJson<BridgeRequest>(reqJson);
                reqId = req != null ? (req.requestId ?? "") : "";
                Debug.Log("[ManikinBridge] Batch request action=" + (req != null ? req.action : "<null>") + " id=" + reqId);
                string respJson = ExecuteBridgeRequest(req, isBatchMode: true);
                WriteFileAtomic(respPath, respJson);
                Debug.Log("[ManikinBridge] Batch request completed -> " + respPath);
                EditorApplication.Exit(0);
            }
            catch (Exception ex)
            {
                Exception rootEx = UnwrapException(ex);
                Debug.LogError("[ManikinBridge] BatchProcessFromCommandLine unhandled exception: " + FormatExceptionSummary(ex));
                Debug.LogException(rootEx);
                try
                {
                    string targetResp = !string.IsNullOrEmpty(respPath)
                        ? respPath
                        : Path.Combine(GetBridgeDirectory(), "response.json");
                    WriteFileAtomic(targetResp, BuildErrorResponse(reqId, FormatExceptionSummary(ex)));
                }
                catch { }
                EditorApplication.Exit(1);
            }
        }

        private static string ExecuteBridgeRequest(BridgeRequest req, bool isBatchMode)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.action))
                return BuildErrorResponse("", "Invalid bridge request: missing action.");

            string reqId = req.requestId ?? "";
            try
            {
                if (string.Equals(req.action, "ping", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(req.action, "status", StringComparison.OrdinalIgnoreCase))
                {
                    return BuildStatusResponse(reqId);
                }

                if (string.Equals(req.action, "shutdown", StringComparison.OrdinalIgnoreCase))
                {
                    _shutdownRequested = true;
                    return BuildOkResponse(reqId);
                }

                if (string.Equals(req.action, "list_avatars", StringComparison.OrdinalIgnoreCase))
                {
                    List<DiscoveredAvatar> avatars = DiscoverAvatars(isBatchMode);
                    return BuildListAvatarsResponse(reqId, avatars);
                }

                if (string.Equals(req.action, "export_avatar", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(req.action, "bake_avatar", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(req.outputPath))
                        return BuildErrorResponse(reqId, "export_avatar requires outputPath.");

                    string exportedName = ExportByRequest(req, isBatchMode);
                    return BuildExportResponse(reqId, req.outputPath, exportedName);
                }

                return BuildErrorResponse(reqId, "Unknown action: " + req.action);
            }
            catch (Exception ex)
            {
                Exception rootEx = UnwrapException(ex);
                Debug.LogException(rootEx);
                return BuildErrorResponse(reqId, FormatExceptionSummary(ex));
            }
        }

        private static List<DiscoveredAvatar> DiscoverAvatars(bool isBatchMode)
        {
            List<DiscoveredAvatar> results = new List<DiscoveredAvatar>();
            HashSet<string> dedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Scan currently loaded scenes
            for (int si = 0; si < SceneManager.sceneCount; si++)
            {
                Scene sc = SceneManager.GetSceneAt(si);
                if (!sc.isLoaded) continue;
                ScanSceneForAvatars(sc, isActiveScene: true, results, dedup);
            }

            // 2. In batchmode, also scan project .unity scenes under Assets/ (excluding SDK/Samples)
            if (isBatchMode)
            {
                string[] sceneGuids = AssetDatabase.FindAssets("t:Scene", new[] { "Assets" });
                List<string> scenePaths = new List<string>();
                for (int i = 0; i < sceneGuids.Length; i++)
                {
                    string sp = AssetDatabase.GUIDToAssetPath(sceneGuids[i]);
                    if (string.IsNullOrEmpty(sp) || IsIgnoredAssetPath(sp)) continue;
                    scenePaths.Add(sp);
                }

                scenePaths.Sort((a, b) =>
                {
                    int nameCmp = StringComparer.OrdinalIgnoreCase.Compare(
                        Path.GetFileNameWithoutExtension(a),
                        Path.GetFileNameWithoutExtension(b));
                    if (nameCmp != 0) return nameCmp;
                    return StringComparer.OrdinalIgnoreCase.Compare(a, b);
                });

                for (int i = 0; i < scenePaths.Count; i++)
                {
                    string sp = scenePaths[i];
                    try
                    {
                        Scene opened = EditorSceneManager.OpenScene(sp, OpenSceneMode.Single);
                        ScanSceneForAvatars(opened, isActiveScene: false, results, dedup);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("[ManikinBridge] Skipping scene '" + sp + "': " + ex.Message);
                    }
                }
            }

            return results;
        }

        private static bool IsIgnoredAssetPath(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath)) return true;
            if (!assetPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)) return true;
            string lower = assetPath.ToLowerInvariant();
            return lower.Contains("/vrcsdk/") ||
                   lower.Contains("/editor/") ||
                   lower.Contains("/samples/") ||
                   lower.Contains("/liltoon/") ||
                   lower.Contains("/modular avatar/") ||
                   lower.Contains("/nadena.dev.");
        }

        private static void ScanSceneForAvatars(Scene scene, bool isActiveScene, List<DiscoveredAvatar> results, HashSet<string> dedup)
        {
            GameObject[] roots = scene.GetRootGameObjects();
            for (int r = 0; r < roots.Length; r++)
            {
                Transform[] transforms = roots[r].GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < transforms.Length; i++)
                {
                    GameObject go = transforms[i].gameObject;
                    if (!HasAvatarDescriptor(go)) continue;

                    string hPath = GetHierarchyPath(go.transform);
                    string key = "Scene|" + (scene.path ?? "") + "|" + hPath;
                    if (dedup.Add(key))
                    {
                        results.Add(new DiscoveredAvatar
                        {
                            Name = go.name,
                            SourceType = "Scene",
                            AssetPath = scene.path ?? "",
                            HierarchyPath = hPath,
                            IsActiveScene = isActiveScene
                        });
                    }
                }
            }
        }

        private static string ExportByRequest(BridgeRequest req, bool isBatchMode)
        {
            string assetPath = req.assetPath ?? "";
            string hierarchyPath = req.hierarchyPath ?? "";

            // Case 1: Prefab asset
            if (assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
                if (prefab == null)
                    throw new FileNotFoundException("Prefab not found in Unity project: " + assetPath);

                if (isBatchMode)
                    EnsureValidActiveScene();

                ExportAvatarToBundle(prefab, req.outputPath, showProgressBar: false);
                return prefab.name;
            }

            // Case 2: Scene asset
            Scene previousActiveScene = SceneManager.GetActiveScene();
            Scene targetScene = default(Scene);
            bool openedTempAdditive = false;
            if (assetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    Scene sc = SceneManager.GetSceneAt(i);
                    if (sc.isLoaded && string.Equals(sc.path, assetPath, StringComparison.OrdinalIgnoreCase))
                    {
                        targetScene = sc;
                        break;
                    }
                }

                if (!targetScene.IsValid() || !targetScene.isLoaded)
                {
                    if (isBatchMode)
                    {
                        targetScene = EditorSceneManager.OpenScene(assetPath, OpenSceneMode.Single);
                    }
                    else
                    {
                        targetScene = EditorSceneManager.OpenScene(assetPath, OpenSceneMode.Additive);
                        openedTempAdditive = true;
                    }
                }
            }
            else
            {
                targetScene = SceneManager.GetActiveScene();
            }

            try
            {
                if (targetScene.IsValid() && targetScene.isLoaded && SceneManager.GetActiveScene() != targetScene)
                {
                    SceneManager.SetActiveScene(targetScene);
                }

                GameObject targetGo = null;
                if (targetScene.IsValid() && targetScene.isLoaded)
                {
                    if (!string.IsNullOrEmpty(hierarchyPath))
                        targetGo = FindByHierarchyPath(targetScene, hierarchyPath);

                    if (targetGo == null)
                        targetGo = FindFirstAvatarInScene(targetScene);
                }

                if (targetGo == null)
                    targetGo = ResolveTargetAvatarRoot();

                if (targetGo == null)
                    throw new InvalidOperationException("No VRChat avatar with VRCAvatarDescriptor found for request.");

                ExportAvatarToBundle(targetGo, req.outputPath, showProgressBar: false);
                return targetGo.name;
            }
            finally
            {
                if (previousActiveScene.IsValid() && previousActiveScene.isLoaded && SceneManager.GetActiveScene() != previousActiveScene)
                {
                    try { SceneManager.SetActiveScene(previousActiveScene); } catch { }
                }

                if (openedTempAdditive && targetScene.IsValid() && targetScene.isLoaded)
                {
                    EditorSceneManager.CloseScene(targetScene, true);
                }
            }
        }

        private static GameObject FindByHierarchyPath(Scene scene, string hierarchyPath)
        {
            GameObject[] roots = scene.GetRootGameObjects();
            GameObject nonDescriptorFallback = null;
            for (int r = 0; r < roots.Length; r++)
            {
                Transform[] transforms = roots[r].GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < transforms.Length; i++)
                {
                    if (string.Equals(GetHierarchyPath(transforms[i]), hierarchyPath, StringComparison.Ordinal))
                    {
                        GameObject go = transforms[i].gameObject;
                        if (HasAvatarDescriptor(go))
                            return go;
                        if (nonDescriptorFallback == null)
                            nonDescriptorFallback = go;
                    }
                }
            }

            // If the exact hierarchyPath matched an outer prefab/folder wrapper without VRCAvatarDescriptor,
            // descend into its subtree to locate the actual avatar root with VRCAvatarDescriptor.
            if (nonDescriptorFallback != null)
            {
                Transform[] childTransforms = nonDescriptorFallback.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < childTransforms.Length; i++)
                {
                    GameObject childGo = childTransforms[i].gameObject;
                    if (HasAvatarDescriptor(childGo))
                        return childGo;
                }
            }

            return nonDescriptorFallback;
        }

        private static GameObject FindFirstAvatarInScene(Scene scene)
        {
            GameObject[] roots = scene.GetRootGameObjects();
            GameObject anyFallback = null;
            for (int r = 0; r < roots.Length; r++)
            {
                Transform[] transforms = roots[r].GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < transforms.Length; i++)
                {
                    GameObject go = transforms[i].gameObject;
                    if (HasAvatarDescriptor(go))
                    {
                        if (go.activeInHierarchy) return go;
                        if (anyFallback == null) anyFallback = go;
                    }
                }
            }
            return anyFallback;
        }

        private static string GetHierarchyPath(Transform t)
        {
            if (t == null) return "";
            Stack<string> parts = new Stack<string>();
            Transform cur = t;
            while (cur != null)
            {
                parts.Push(cur.name);
                cur = cur.parent;
            }
            return string.Join("/", parts);
        }

        [MenuItem(MenuPath, false, 100)]
        public static void ExportSelectedAvatar()
        {
            GameObject sourceRoot = ResolveTargetAvatarRoot();
            if (sourceRoot == null)
            {
                EditorUtility.DisplayDialog(
                    "Manikin Exporter",
                    "请先在 Hierarchy 窗口中选中要导出的 VRChat 角色根节点（包含 Animator 或 VRC Avatar Descriptor）。",
                    "确定");
                return;
            }

            string safeName = SanitizeFileName(sourceRoot.name);
            string defaultDir = EditorPrefs.GetString("Manikin.LastExportDir", Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
            string savePath = EditorUtility.SaveFilePanel(
                "导出 Manikin 编译烘焙包 (.manikin.zip)",
                defaultDir,
                safeName + ".manikin.zip",
                "zip");

            if (string.IsNullOrEmpty(savePath))
                return;

            string dir = Path.GetDirectoryName(savePath);
            if (!string.IsNullOrEmpty(dir))
                EditorPrefs.SetString("Manikin.LastExportDir", dir);

            try
            {
                EditorUtility.DisplayProgressBar("Manikin Exporter", "正在克隆角色并运行 NDMF 非破坏管线...", 0.15f);
                ExportAvatarToBundle(sourceRoot, savePath, showProgressBar: true);
                EditorUtility.ClearProgressBar();
                EditorUtility.DisplayDialog(
                    "Manikin Exporter",
                    "烘焙导出成功！\n\n已保存到:\n" + savePath + "\n\n直接拖入 Manikin 即可所见即所得转换为 L4D2 幸存者 Mod。",
                    "太棒了");
            }
            catch (Exception ex)
            {
                EditorUtility.ClearProgressBar();
                Exception rootEx = UnwrapException(ex);
                Debug.LogException(rootEx);
                EditorUtility.DisplayDialog(
                    "Manikin Exporter",
                    "导出失败: " + FormatExceptionSummary(ex) + "\n\n详情请查看 Unity Console。",
                    "确定");
            }
        }

        public static void ExportAvatarToBundle(GameObject sourceRoot, string outputZipPath, bool showProgressBar = false)
        {
            if (sourceRoot == null)
                throw new ArgumentNullException(nameof(sourceRoot));

            bool useBar = showProgressBar && !Application.isBatchMode;
            string avatarExportName = sourceRoot.name;
            Scene previousActiveScene = SceneManager.GetActiveScene();
            UnityEngine.Object previousSelection = Selection.activeObject;
            GameObject tempSceneOriginal = null;
            GameObject clone = null;
            List<Material> transientExportMaterials = new List<Material>();
            bool ranVrcSdkPreprocess = false;
            bool ndmfUsedTempAssets = false;
            try
            {
                EnsureValidActiveScene();

                bool sourceIsPersistentAsset = !sourceRoot.scene.IsValid() || EditorUtility.IsPersistent(sourceRoot);
                GameObject effectiveSource;
                if (sourceIsPersistentAsset)
                {
                    // Official VRCSDK (VRCAvatarBuilder) and NDMF/VRCFury expect both the uncloned avatar "<Name>"
                    // and its build clone "<Name>(Clone)" to coexist in the active Scene during OnPreprocessAvatar.
                    tempSceneOriginal = UnityEngine.Object.Instantiate(sourceRoot);
                    tempSceneOriginal.name = sourceRoot.name;
                    tempSceneOriginal.SetActive(true);
                    effectiveSource = tempSceneOriginal;
                }
                else
                {
                    if (sourceRoot.scene.IsValid() && sourceRoot.scene.isLoaded && SceneManager.GetActiveScene() != sourceRoot.scene)
                    {
                        SceneManager.SetActiveScene(sourceRoot.scene);
                    }
                    effectiveSource = sourceRoot;
                }

                Selection.activeObject = effectiveSource;

                Debug.Log("[ManikinBridge] Instantiating build clone of '" + avatarExportName + "'...");
                clone = PrepareCloneForPreprocess(effectiveSource);

                Dictionary<string, float> preMaParamDefaults;
                Dictionary<string, bool> preMaActiveOverrides = CollectPrePreprocessModularAvatarToggles(clone, out preMaParamDefaults);
                int configuredAaoCount = ConfigureAvatarOptimizerForManikin(clone);
                if (configuredAaoCount > 0 || preMaActiveOverrides.Count > 0)
                {
                    Debug.Log("[ManikinBridge] Pre-preprocess prep: configured " + configuredAaoCount +
                              " AvatarOptimizer component(s) (mergeSkinnedMesh disabled, occlusion/blendshape optimization preserved), captured " +
                              preMaActiveOverrides.Count + " Modular Avatar default-visibility rule(s).");
                }

                Dictionary<string, PrePreprocessIntactMeshSnapshot> prePreprocessIntactArmSnapshots =
                    CapturePrePreprocessIntactArmSnapshots(clone);

                Debug.Log("[ManikinBridge] Running official VRChat SDK / NDMF preprocess pipeline...");
                bool ndmfProcessed = RunAvatarPreprocessPipeline(clone, out ranVrcSdkPreprocess, out ndmfUsedTempAssets);

                Dictionary<string, bool> fxGameObjectActive;
                Dictionary<string, bool> fxRendererEnabled;
                EvaluateInitialAvatarStateWithPlayableGraph(clone, preMaParamDefaults, transientExportMaterials, out fxGameObjectActive, out fxRendererEnabled);

                // Normalize preprocessed avatar root to world origin facing +Z (matching VRChat runtime spawn)
                // while preserving root localScale.
                clone.transform.position = Vector3.zero;
                clone.transform.rotation = Quaternion.identity;

                if (useBar)
                    EditorUtility.DisplayProgressBar("Manikin Exporter", "正在提取最终骨骼、物理链、约束与网格...", 0.55f);

                // 1. Collect all transforms under clone as bone hierarchy
                Transform[] allTransforms = clone.GetComponentsInChildren<Transform>(true);
                Dictionary<Transform, int> transformToIndex = new Dictionary<Transform, int>(allTransforms.Length);
                for (int i = 0; i < allTransforms.Length; i++)
                    transformToIndex[allTransforms[i]] = i;

                // 2. Collect Humanoid bone map from Animator (prefer root Animator over nested prop Animators)
                Dictionary<int, string> humanoidRoleByBoneIndex = new Dictionary<int, string>();
                Animator animator = clone.GetComponent<Animator>() ?? clone.GetComponentInChildren<Animator>(true);
                if (animator != null && animator.isHuman)
                {
                    foreach (HumanBodyBones hb in Enum.GetValues(typeof(HumanBodyBones)))
                    {
                        if (hb == HumanBodyBones.LastBone) continue;
                        Transform t = animator.GetBoneTransform(hb);
                        if (t != null && transformToIndex.TryGetValue(t, out int bIdx) && !humanoidRoleByBoneIndex.ContainsKey(bIdx))
                        {
                            humanoidRoleByBoneIndex[bIdx] = hb.ToString();
                        }
                    }
                }

                // 3. Extract compiled VRCPhysBone / DynamicBone chains & colliders via reflection
                List<ExportPhysBoneRecord> physBoneRecords;
                List<ExportPhysBoneColliderRecord> colliderRecords;
                HashSet<int> springBoneIndices;
                ExtractPhysBonesAndColliders(
                    clone,
                    allTransforms,
                    transformToIndex,
                    humanoidRoleByBoneIndex,
                    out physBoneRecords,
                    out colliderRecords,
                    out springBoneIndices);

                // 4. Extract all compiled Unity & VRC Constraints (Parent/Position/Rotation/Scale/Aim)
                //    and perform one static rest-frame alignment pass before mesh extraction.
                List<ExportConstraintRecord> allConstraints = ExtractAllConstraints(clone, transformToIndex);
                EvaluateStaticConstraints(allConstraints, allTransforms);
                HashSet<int> constraintTargetIndices = new HashSet<int>();
                for (int i = 0; i < allConstraints.Count; i++)
                    constraintTargetIndices.Add(allConstraints[i].TargetBoneIndex);

                // 4b. Capture clean 256x256 offscreen portrait thumbnail for VGUI icons (only when GPU device is active)
                byte[] portraitThumbnailPng = CapturePortraitThumbnailPng(clone, allTransforms, humanoidRoleByBoneIndex);

                // 5. Collect all SkinnedMeshRenderer and MeshRenderer components (including default-inactive
                //    accessories so users can toggle them in Manikin while keeping defaultActive accurate).
                List<ExportMeshRecord> meshRecords = new List<ExportMeshRecord>();
                List<Material> uniqueMaterials = new List<Material>();
                List<bool> materialIgnoreMasks = new List<bool>();
                Dictionary<string, int> effectiveMaterialToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
                Func<Renderer, int, Material, int> getOrAddRendererMaterial = delegate (Renderer rend, int subMeshIdx, Material mat)
                {
                    if (mat == null) return -1;
                    Material effectiveMat = ResolveEffectiveMaterialWithPropertyBlock(rend, subMeshIdx, mat, transientExportMaterials);
                    if (IsNonSurfaceOverlayFilterMaterial(effectiveMat)) return -1;
                    string cacheKey = BuildEffectiveMaterialCacheKey(effectiveMat, ignoreMasks: false);
                    if (effectiveMaterialToIndex.TryGetValue(cacheKey, out int existing)) return existing;
                    int idx = uniqueMaterials.Count;
                    uniqueMaterials.Add(effectiveMat);
                    materialIgnoreMasks.Add(false);
                    effectiveMaterialToIndex[cacheKey] = idx;
                    return idx;
                };
                Func<Material, int> getOrAddUnmaskedMaterial = delegate (Material mat)
                {
                    if (mat == null) return -1;
                    bool ignoreMasks = MaterialHasAlphaOrClippingMask(mat);
                    string cacheKey = BuildEffectiveMaterialCacheKey(mat, ignoreMasks);
                    if (effectiveMaterialToIndex.TryGetValue(cacheKey, out int existing)) return existing;
                    int idx = uniqueMaterials.Count;
                    uniqueMaterials.Add(mat);
                    materialIgnoreMasks.Add(ignoreMasks);
                    effectiveMaterialToIndex[cacheKey] = idx;
                    return idx;
                };

                Renderer[] renderers = clone.GetComponentsInChildren<Renderer>(true);
                HashSet<string> usedMeshNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (int rIdx = 0; rIdx < renderers.Length; rIdx++)
                {
                    Renderer rend = renderers[rIdx];
                    if (rend == null)
                        continue;

                    try
                    {
                        if (rend.CompareTag("EditorOnly"))
                            continue;
                    }
                    catch { }

                    SkinnedMeshRenderer smr = rend as SkinnedMeshRenderer;
                    MeshRenderer mr = rend as MeshRenderer;
                    if (smr == null && mr == null)
                        continue;

                    bool isDefaultActive = ComputeRendererDefaultActive(
                        clone.transform,
                        rend,
                        preMaActiveOverrides,
                        fxGameObjectActive,
                        fxRendererEnabled);

                    string rawName = string.IsNullOrWhiteSpace(rend.gameObject.name) ? ("Mesh_" + rIdx) : rend.gameObject.name;
                    string baseName = CleanExportPartName(rawName, "Mesh_" + rIdx);
                    string partName = baseName;
                    int suffix = 1;
                    while (!usedMeshNames.Add(partName))
                        partName = baseName + "_" + (suffix++);

                    int sourceNodeIndex = transformToIndex.TryGetValue(rend.transform, out int nIdx) ? nIdx : 0;

                    if (smr != null && smr.sharedMesh != null)
                    {
                        ExportMeshRecord rec = ExtractSkinnedMesh(
                            smr,
                            partName,
                            sourceNodeIndex,
                            isDefaultActive,
                            transformToIndex,
                            springBoneIndices,
                            constraintTargetIndices,
                            (subMeshIdx, mat) => getOrAddRendererMaterial(smr, subMeshIdx, mat));
                        if (rec != null && rec.VertexCount > 0)
                        {
                            rec.RelativePath = GetRelativeTransformPath(clone.transform, rend.transform);
                            meshRecords.Add(rec);
                        }
                    }
                    else if (mr != null)
                    {
                        MeshFilter mf = mr.GetComponent<MeshFilter>();
                        if (mf != null && mf.sharedMesh != null)
                        {
                            ExportMeshRecord rec = ExtractStaticMesh(
                                mr,
                                mf.sharedMesh,
                                partName,
                                sourceNodeIndex,
                                isDefaultActive,
                                (subMeshIdx, mat) => getOrAddRendererMaterial(mr, subMeshIdx, mat));
                            if (rec != null && rec.VertexCount > 0)
                                meshRecords.Add(rec);
                        }
                    }
                }

                // 5b. Attach pre-NDMF / pre-shrink / unmasked intact 1P bare-arm mesh snapshots to matching body parts
                AttachIntact1PMeshSnapshots(
                    clone.transform,
                    allTransforms,
                    humanoidRoleByBoneIndex,
                    meshRecords,
                    prePreprocessIntactArmSnapshots,
                    getOrAddUnmaskedMaterial);

                // 6. Bake each material's final WYSIWYG RGBA PNG texture (including _AlphaMask / _ClippingMask / _ST)
                Debug.Log("[ManikinBridge] Baking " + uniqueMaterials.Count + " material textures...");
                if (useBar)
                    EditorUtility.DisplayProgressBar("Manikin Exporter", "正在烘焙材质贴图 (lilToon / AlphaMask / 自定义 Shader)...", 0.75f);

                List<ExportMaterialRecord> materialRecords = new List<ExportMaterialRecord>(uniqueMaterials.Count);
                for (int i = 0; i < uniqueMaterials.Count; i++)
                {
                    Material mat = uniqueMaterials[i];
                    bool ignoreMasks = i < materialIgnoreMasks.Count && materialIgnoreMasks[i];
                    Color baseCol = GetMaterialBaseColor(mat);
                    string alphaMode;
                    float alphaCutoff;
                    byte[] pngBytes = BakeMaterialToPng(mat, ref baseCol, out alphaMode, out alphaCutoff, ignoreMasks);
                    int renderQueue = mat != null ? mat.renderQueue : 2000;
                    string cullMode = ResolveMaterialCullMode(mat);
                    string matBaseName = string.IsNullOrWhiteSpace(mat.name) ? ("Material_" + i) : mat.name;

                    materialRecords.Add(new ExportMaterialRecord
                    {
                        Index = i,
                        Name = ignoreMasks ? (matBaseName + "_intact1p") : matBaseName,
                        TextureFile = pngBytes != null ? ("textures/" + i + ".png") : null,
                        PngBytes = pngBytes,
                        BaseColor = baseCol,
                        ForceAlphaTest = !ignoreMasks && string.Equals(alphaMode, "Cutout", StringComparison.OrdinalIgnoreCase),
                        AlphaMode = ignoreMasks ? "Opaque" : alphaMode,
                        AlphaCutoff = alphaCutoff,
                        RenderQueue = renderQueue,
                        CullMode = cullMode
                    });
                }

                // 7. Write .manikin.zip
                if (useBar)
                    EditorUtility.DisplayProgressBar("Manikin Exporter", "正在写入 .manikin.zip 归档...", 0.90f);

                string parentDir = Path.GetDirectoryName(outputZipPath);
                if (!string.IsNullOrEmpty(parentDir))
                    Directory.CreateDirectory(parentDir);
                if (File.Exists(outputZipPath))
                    File.Delete(outputZipPath);

                using (FileStream fs = new FileStream(outputZipPath, FileMode.Create, FileAccess.Write))
                using (ZipArchive zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    for (int i = 0; i < meshRecords.Count; i++)
                    {
                        meshRecords[i].BinaryFile = "meshes/" + i + ".bin";
                        ZipArchiveEntry entry = zip.CreateEntry(meshRecords[i].BinaryFile, System.IO.Compression.CompressionLevel.Fastest);
                        using (Stream s = entry.Open())
                        using (BinaryWriter bw = new BinaryWriter(s, Encoding.UTF8, false))
                        {
                            WriteMeshBinary(bw, meshRecords[i]);
                        }

                        if (meshRecords[i].Intact1PMesh != null && meshRecords[i].Intact1PMesh.VertexCount > 0)
                        {
                            meshRecords[i].Intact1PMeshFile = "meshes/" + i + "_intact1p.bin";
                            ZipArchiveEntry intactEntry = zip.CreateEntry(meshRecords[i].Intact1PMeshFile, System.IO.Compression.CompressionLevel.Fastest);
                            using (Stream s = intactEntry.Open())
                            using (BinaryWriter bw = new BinaryWriter(s, Encoding.UTF8, false))
                            {
                                WriteMeshBinary(bw, meshRecords[i].Intact1PMesh);
                            }
                        }
                    }

                    for (int i = 0; i < materialRecords.Count; i++)
                    {
                        ExportMaterialRecord mr = materialRecords[i];
                        if (mr.PngBytes == null || mr.PngBytes.Length == 0 || string.IsNullOrEmpty(mr.TextureFile))
                            continue;
                        ZipArchiveEntry entry = zip.CreateEntry(mr.TextureFile, System.IO.Compression.CompressionLevel.NoCompression);
                        using (Stream s = entry.Open())
                        {
                            s.Write(mr.PngBytes, 0, mr.PngBytes.Length);
                        }
                    }

                    if (portraitThumbnailPng != null && portraitThumbnailPng.Length > 0)
                    {
                        ZipArchiveEntry thumbEntry = zip.CreateEntry("thumbnail.png", System.IO.Compression.CompressionLevel.NoCompression);
                        using (Stream s = thumbEntry.Open())
                        {
                            s.Write(portraitThumbnailPng, 0, portraitThumbnailPng.Length);
                        }
                    }

                    ExportFacialDescriptorRecord facialDescriptor = ExtractFacialDescriptorInfo(clone);

                    string manifestJson = BuildManifestJson(
                        avatarExportName,
                        ndmfProcessed,
                        allTransforms,
                        transformToIndex,
                        humanoidRoleByBoneIndex,
                        springBoneIndices,
                        materialRecords,
                        meshRecords,
                        physBoneRecords,
                        colliderRecords,
                        allConstraints,
                        facialDescriptor);

                    ZipArchiveEntry manifestEntry = zip.CreateEntry("manifest.json", System.IO.Compression.CompressionLevel.Optimal);
                    using (Stream s = manifestEntry.Open())
                    {
                        byte[] utf8 = new UTF8Encoding(false).GetBytes(manifestJson);
                        s.Write(utf8, 0, utf8.Length);
                    }
                }

                Debug.Log("[ManikinBridge] Exported baked avatar '" + avatarExportName + "' (NDMF=" + ndmfProcessed +
                          ", meshes=" + meshRecords.Count + ", materials=" + materialRecords.Count +
                          ", bones=" + allTransforms.Length + ", physBones=" + physBoneRecords.Count +
                          ", colliders=" + colliderRecords.Count + ", constraints=" + allConstraints.Count +
                          ") -> " + outputZipPath);
            }
            finally
            {
                try { Selection.activeObject = previousSelection; } catch { }

                if (clone != null)
                    UnityEngine.Object.DestroyImmediate(clone);
                if (tempSceneOriginal != null)
                    UnityEngine.Object.DestroyImmediate(tempSceneOriginal);
                for (int i = 0; i < transientExportMaterials.Count; i++)
                {
                    if (transientExportMaterials[i] != null)
                    {
                        try { UnityEngine.Object.DestroyImmediate(transientExportMaterials[i]); } catch { }
                    }
                }
                transientExportMaterials.Clear();

                if (previousActiveScene.IsValid() && previousActiveScene.isLoaded && SceneManager.GetActiveScene() != previousActiveScene)
                {
                    try { SceneManager.SetActiveScene(previousActiveScene); } catch { }
                }

                if (ranVrcSdkPreprocess)
                    TryRunVrcPostprocessAvatar();
                if (ndmfUsedTempAssets)
                    TryCleanNdmfTemporaryAssets();
            }
        }

        private static Exception UnwrapException(Exception ex)
        {
            Exception cur = ex;
            int guard = 0;
            while (cur != null && guard++ < 16)
            {
                if (cur is TargetInvocationException tie && tie.InnerException != null)
                {
                    cur = tie.InnerException;
                    continue;
                }
                if (cur is AggregateException ae && ae.InnerExceptions != null && ae.InnerExceptions.Count == 1 && ae.InnerExceptions[0] != null)
                {
                    cur = ae.InnerExceptions[0];
                    continue;
                }
                break;
            }
            return cur ?? ex;
        }

        private static string FormatExceptionSummary(Exception ex)
        {
            if (ex == null) return "Unknown error";
            Exception root = UnwrapException(ex);
            string msg = string.IsNullOrWhiteSpace(root.Message) ? root.GetType().Name : (root.GetType().Name + ": " + root.Message);
            if (!string.IsNullOrWhiteSpace(root.StackTrace))
            {
                string[] lines = root.StackTrace.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length > 0)
                    msg += " (" + lines[0].Trim() + ")";
            }
            return msg;
        }

        private static void EnsureValidActiveScene()
        {
            Scene active = SceneManager.GetActiveScene();
            if (active.IsValid() && active.isLoaded)
                return;

            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene sc = SceneManager.GetSceneAt(i);
                if (sc.IsValid() && sc.isLoaded)
                {
                    SceneManager.SetActiveScene(sc);
                    return;
                }
            }

            if (Application.isBatchMode)
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            }
        }

        private static GameObject PrepareCloneForPreprocess(GameObject effectiveSource)
        {
            GameObject clone = UnityEngine.Object.Instantiate(effectiveSource);
            if (!clone.name.EndsWith("(Clone)", StringComparison.Ordinal))
                clone.name = effectiveSource.name + "(Clone)";

            clone.SetActive(true);
            try
            {
                if (clone.CompareTag("EditorOnly"))
                    clone.tag = "Untagged";
            }
            catch { }

            if (effectiveSource.transform.parent != null)
            {
                clone.transform.position = effectiveSource.transform.position;
                clone.transform.rotation = effectiveSource.transform.rotation;
                clone.transform.localScale = effectiveSource.transform.lossyScale;
            }

            StripMissingScripts(clone);
            return clone;
        }

        private static void StripMissingScripts(GameObject root)
        {
            if (root == null) return;
            Transform[] transforms = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < transforms.Length; i++)
            {
                if (transforms[i] != null && transforms[i].gameObject != null)
                {
                    try { GameObjectUtility.RemoveMonoBehavioursWithMissingScript(transforms[i].gameObject); }
                    catch { }
                }
            }
        }

        private static GameObject ResolveTargetAvatarRoot()
        {
            GameObject selected = Selection.activeGameObject;
            if (selected != null)
            {
                Transform cur = selected.transform;
                while (cur != null)
                {
                    if (HasAvatarDescriptor(cur.gameObject))
                        return cur.gameObject;
                    cur = cur.parent;
                }
            }

            Animator[] animators = UnityEngine.Object.FindObjectsOfType<Animator>();
            foreach (Animator a in animators)
            {
                if (a != null && a.gameObject.activeInHierarchy && HasAvatarDescriptor(a.gameObject))
                    return a.gameObject;
            }
            return null;
        }

        private static bool HasAvatarDescriptor(GameObject go)
        {
            if (go == null) return false;
            Component[] comps = go.GetComponents<Component>();
            for (int i = 0; i < comps.Length; i++)
            {
                if (comps[i] == null) continue;
                if (comps[i].GetType().Name == "VRCAvatarDescriptor")
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Configures AvatarOptimizer (AAO) components for Manikin export without stripping them:
        /// preserves native AAO occlusion mesh removal (RemoveMeshByBlendShape/RemoveMeshInBox/RemoveMeshByMask),
        /// BlendShape freezing/optimization (FreezeBlendShapes/optimizeBlendShape), and removeUnusedObjects,
        /// while setting TraceAndOptimize.mergeSkinnedMesh = false and disabling standalone MergeSkinnedMesh
        /// so outfit parts remain independently toggleable.
        /// </summary>
        private static int ConfigureAvatarOptimizerForManikin(GameObject avatarClone)
        {
            if (avatarClone == null) return 0;
            int configured = 0;
            Component[] allComps = avatarClone.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < allComps.Length; i++)
            {
                Component c = allComps[i];
                if (c == null) continue;
                Type t = c.GetType();
                string ns = t.Namespace ?? string.Empty;
                string fullName = t.FullName ?? string.Empty;
                string asmName = t.Assembly != null ? (t.Assembly.GetName().Name ?? string.Empty) : string.Empty;

                bool isAao =
                    ns.StartsWith("Anatawa12.AvatarOptimizer", StringComparison.OrdinalIgnoreCase) ||
                    fullName.StartsWith("Anatawa12.AvatarOptimizer", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("Anatawa12.AvatarOptimizer", StringComparison.OrdinalIgnoreCase);
                if (!isAao) continue;

                string typeName = t.Name ?? string.Empty;
                if (string.Equals(typeName, "TraceAndOptimize", StringComparison.OrdinalIgnoreCase))
                {
                    bool updated = false;
                    try
                    {
                        using (SerializedObject so = new SerializedObject(c))
                        {
                            SerializedProperty it = so.GetIterator();
                            bool enterChildren = true;
                            while (it.NextVisible(enterChildren))
                            {
                                enterChildren = true;
                                if (it.propertyType == SerializedPropertyType.Boolean &&
                                    it.name.IndexOf("mergeSkinnedMesh", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    if (it.boolValue)
                                    {
                                        it.boolValue = false;
                                        updated = true;
                                    }
                                }
                            }
                            // Also check non-visible serialized fields directly by common AAO names
                            string[] directPropNames = { "mergeSkinnedMesh", "m_mergeSkinnedMesh", "MergeSkinnedMesh" };
                            for (int p = 0; p < directPropNames.Length; p++)
                            {
                                SerializedProperty prop = so.FindProperty(directPropNames[p]);
                                if (prop != null && prop.propertyType == SerializedPropertyType.Boolean)
                                {
                                    prop.boolValue = false;
                                    updated = true;
                                }
                            }
                            if (updated)
                                so.ApplyModifiedPropertiesWithoutUndo();
                        }
                    }
                    catch { }

                    // Reflection fallback for private/public fields or properties
                    try
                    {
                        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                        foreach (FieldInfo fi in t.GetFields(flags))
                        {
                            if (fi.FieldType == typeof(bool) &&
                                fi.Name.IndexOf("mergeSkinnedMesh", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                fi.SetValue(c, false);
                                updated = true;
                            }
                        }
                        foreach (PropertyInfo pi in t.GetProperties(flags))
                        {
                            if (pi.CanWrite && pi.PropertyType == typeof(bool) &&
                                pi.Name.IndexOf("mergeSkinnedMesh", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                pi.SetValue(c, false, null);
                                updated = true;
                            }
                        }
                    }
                    catch { }

                    if (updated) configured++;
                }
                else if (string.Equals(typeName, "MergeSkinnedMesh", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (c is Behaviour beh)
                            beh.enabled = false;
                        UnityEngine.Object.DestroyImmediate(c);
                        configured++;
                    }
                    catch { }
                }
            }
            return configured;
        }

        private static string GetRelativeTransformPath(Transform root, Transform target)
        {
            if (root == null || target == null || target == root)
                return string.Empty;

            List<string> parts = new List<string>();
            Transform cur = target;
            while (cur != null && cur != root)
            {
                parts.Add(cur.name);
                cur = cur.parent;
            }
            if (cur != root)
                return string.Empty;

            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        private static string CleanExportPartName(string rawName, string fallback)
        {
            if (string.IsNullOrWhiteSpace(rawName))
                return fallback;

            string cleaned = rawName.Trim();
            while (cleaned.StartsWith("$", StringComparison.Ordinal))
                cleaned = cleaned.Substring(1);

            int lastDollar = cleaned.LastIndexOf('$');
            if (lastDollar > 0 && lastDollar < cleaned.Length - 1)
            {
                bool allDigits = true;
                for (int i = lastDollar + 1; i < cleaned.Length; i++)
                {
                    if (!char.IsDigit(cleaned[i])) { allDigits = false; break; }
                }
                if (allDigits)
                    cleaned = cleaned.Substring(0, lastDollar);
            }

            cleaned = cleaned.Trim();
            return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
        }

        private static object GetMemberValue(object obj, string memberName)
        {
            if (obj == null || string.IsNullOrEmpty(memberName)) return null;
            Type t = obj.GetType();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            FieldInfo fi = t.GetField(memberName, flags);
            if (fi != null) return fi.GetValue(obj);
            PropertyInfo pi = t.GetProperty(memberName, flags);
            if (pi != null && pi.CanRead && pi.GetIndexParameters().Length == 0) return pi.GetValue(obj, null);
            return null;
        }

        private static Dictionary<string, bool> CollectPrePreprocessModularAvatarToggles(
            GameObject avatarClone,
            out Dictionary<string, float> maParamDefaults)
        {
            var activeOverrides = new Dictionary<string, bool>(StringComparer.Ordinal);
            maParamDefaults = new Dictionary<string, float>(StringComparer.Ordinal);
            if (avatarClone == null) return activeOverrides;

            Component[] allComps = avatarClone.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < allComps.Length; i++)
            {
                Component c = allComps[i];
                if (c == null) continue;
                string typeName = c.GetType().Name;

                if (string.Equals(typeName, "ModularAvatarParameters", StringComparison.Ordinal))
                {
                    try
                    {
                        IEnumerable paramList = GetMemberValue(c, "parameters") as IEnumerable;
                        if (paramList != null)
                        {
                            foreach (object p in paramList)
                            {
                                if (p == null) continue;
                                string pName = GetMemberValue(p, "nameOrPrefix") as string;
                                object isPrefixObj = GetMemberValue(p, "isPrefix");
                                if (isPrefixObj is bool isPrefix && isPrefix)
                                    continue;
                                object hasExplicitObj = GetMemberValue(p, "hasExplicitDefaultValue");
                                if (hasExplicitObj is bool hasExplicit && !hasExplicit)
                                    continue;
                                object defObj = GetMemberValue(p, "defaultValue");
                                if (!string.IsNullOrWhiteSpace(pName) && defObj != null)
                                {
                                    maParamDefaults[pName] = Convert.ToSingle(defObj, CultureInfo.InvariantCulture);
                                }
                            }
                        }
                    }
                    catch { }
                }
            }

            for (int i = 0; i < allComps.Length; i++)
            {
                Component c = allComps[i];
                if (c == null) continue;
                if (!string.Equals(c.GetType().Name, "ModularAvatarMenuItem", StringComparison.Ordinal))
                    continue;

                try
                {
                    object ctrl = GetMemberValue(c, "PortableControl") ?? GetMemberValue(c, "Control");
                    if (ctrl == null) continue;

                    object ctrlType = GetMemberValue(ctrl, "Type") ?? GetMemberValue(ctrl, "type");
                    if (ctrlType == null || !string.Equals(ctrlType.ToString(), "Toggle", StringComparison.OrdinalIgnoreCase))
                        continue;

                    bool isDefaultOn = false;
                    object isDefObj = GetMemberValue(c, "isDefault");
                    if (isDefObj is bool bDef)
                    {
                        isDefaultOn = bDef;
                    }
                    else
                    {
                        string paramName = GetMemberValue(ctrl, "Parameter") as string;
                        if (string.IsNullOrEmpty(paramName))
                        {
                            object pObj = GetMemberValue(ctrl, "parameter");
                            paramName = GetMemberValue(pObj, "name") as string;
                        }
                        if (!string.IsNullOrEmpty(paramName) && maParamDefaults.TryGetValue(paramName, out float pv))
                        {
                            isDefaultOn = pv >= 0.5f;
                        }
                    }

                    Component[] siblings = c.gameObject.GetComponents<Component>();
                    for (int s = 0; s < siblings.Length; s++)
                    {
                        Component sib = siblings[s];
                        if (sib == null || !string.Equals(sib.GetType().Name, "ModularAvatarObjectToggle", StringComparison.Ordinal))
                            continue;

                        IEnumerable toggledObjs = GetMemberValue(sib, "Objects") as IEnumerable;
                        if (toggledObjs == null) continue;

                        foreach (object item in toggledObjs)
                        {
                            if (item == null) continue;
                            object activeObj = GetMemberValue(item, "Active");
                            if (!(activeObj is bool activeWhenToggledOn)) continue;

                            // When toggle is OFF by default and Active==true, the target is hidden by default.
                            // When toggle is ON by default and Active==false, the target is hidden by default.
                            bool defaultVisible = isDefaultOn ? activeWhenToggledOn : !activeWhenToggledOn;
                            if (defaultVisible) continue;

                            object objRef = GetMemberValue(item, "Object");
                            if (objRef == null) continue;

                            GameObject targetGo = null;
                            try
                            {
                                MethodInfo getMi = objRef.GetType().GetMethod("Get", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Component) }, null);
                                if (getMi != null)
                                    targetGo = getMi.Invoke(objRef, new object[] { sib }) as GameObject;
                            }
                            catch { }

                            string relPath = targetGo != null
                                ? GetRelativeTransformPath(avatarClone.transform, targetGo.transform)
                                : (GetMemberValue(objRef, "referencePath") as string);

                            if (!string.IsNullOrWhiteSpace(relPath))
                            {
                                activeOverrides[relPath.TrimStart('/')] = false;
                            }
                        }
                    }
                }
                catch { }
            }

            return activeOverrides;
        }

        /// <summary>
        /// Evaluates initial avatar state (GameObject active flags, Renderer enabled flags, non-humanoid Transform TRS,
        /// and SkinnedMeshRenderer BlendShape weights) using Unity's native Animator + PlayableGraph on the FX layer
        /// seeded with VRCAvatarDescriptor expressionParameter defaults. Evaluates two manual frames (0s and 0.02s) so
        /// Entry transitions, MotionTime 1D curves, Direct BlendTrees, and parameter-driven toggles converge identically
        /// to VRChat runtime spawn while strictly preserving the Humanoid skeleton's clean rest pose (preventing
        /// Action/Additive/Gesture locomotion, cute-pose, or AFK animations from bending legs/arms or sinking Hips).
        /// </summary>
        private static void EvaluateInitialAvatarStateWithPlayableGraph(
            GameObject avatarClone,
            Dictionary<string, float> preMaParamDefaults,
            List<Material> transientExportMaterials,
            out Dictionary<string, bool> fxGameObjectActive,
            out Dictionary<string, bool> fxRendererEnabled)
        {
            fxGameObjectActive = new Dictionary<string, bool>(StringComparer.Ordinal);
            fxRendererEnabled = new Dictionary<string, bool>(StringComparer.Ordinal);
            if (avatarClone == null) return;

            // 1. Seed VRChat built-in default parameters, pre-MA defaults, and compiled expressionParameters
            var paramValues = new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["IsLocal"] = 1f,
                ["Grounded"] = 1f,
                ["Seated"] = 0f,
                ["AFK"] = 0f,
                ["MuteSelf"] = 0f,
                ["InStation"] = 0f,
                ["Earmuffs"] = 0f,
                ["VRMode"] = 0f,
                ["TrackingType"] = 3f,
                ["Viseme"] = 0f,
                ["GestureLeft"] = 0f,
                ["GestureRight"] = 0f,
                ["GestureLeftWeight"] = 0f,
                ["GestureRightWeight"] = 0f,
                ["VelocityX"] = 0f,
                ["VelocityY"] = 0f,
                ["VelocityZ"] = 0f,
                ["VelocityMagnitude"] = 0f,
                ["AngularY"] = 0f,
                ["Upright"] = 1f,
                ["ScaleFactor"] = 1f,
                ["ScaleFactorInverse"] = 1f,
                ["EyeHeightAsMeters"] = 1.5f,
                ["EyeHeightAsPercent"] = 1f
            };

            if (preMaParamDefaults != null)
            {
                foreach (var kv in preMaParamDefaults)
                    paramValues[kv.Key] = kv.Value;
            }

            Component descriptor = null;
            Component[] rootComps = avatarClone.GetComponents<Component>();
            for (int i = 0; i < rootComps.Length; i++)
            {
                if (rootComps[i] != null && string.Equals(rootComps[i].GetType().Name, "VRCAvatarDescriptor", StringComparison.Ordinal))
                {
                    descriptor = rootComps[i];
                    break;
                }
            }

            // Collect FX RuntimeAnimatorController only: in VRChat SDK3, FX owns appearance toggles, BlendShapes,
            // and accessory transforms, whereas Additive/Gesture/Action animate Humanoid muscles (idle/AFK/KawaiiPose).
            var layerControllers = new List<KeyValuePair<RuntimeAnimatorController, bool>>();
            if (descriptor != null)
            {
                try
                {
                    object exprParams = GetMemberValue(descriptor, "expressionParameters");
                    IEnumerable paramArray = GetMemberValue(exprParams, "parameters") as IEnumerable;
                    if (paramArray != null)
                    {
                        foreach (object p in paramArray)
                        {
                            if (p == null) continue;
                            string pName = GetMemberValue(p, "name") as string;
                            object defObj = GetMemberValue(p, "defaultValue");
                            if (!string.IsNullOrWhiteSpace(pName) && defObj != null)
                                paramValues[pName] = Convert.ToSingle(defObj, CultureInfo.InvariantCulture);
                        }
                    }
                }
                catch { }

                try
                {
                    string[] orderedLayerTypes = { "FX" };
                    IEnumerable baseLayers = GetMemberValue(descriptor, "baseAnimationLayers") as IEnumerable;
                    if (baseLayers != null)
                    {
                        var byType = new Dictionary<string, RuntimeAnimatorController>(StringComparer.OrdinalIgnoreCase);
                        foreach (object layer in baseLayers)
                        {
                            if (layer == null) continue;
                            object typeObj = GetMemberValue(layer, "type");
                            if (typeObj == null) continue;
                            string typeName = typeObj.ToString();
                            RuntimeAnimatorController ctrl = GetMemberValue(layer, "animatorController") as RuntimeAnimatorController;
                            if (ctrl != null && !string.IsNullOrEmpty(typeName))
                                byType[typeName] = ctrl;
                        }

                        for (int i = 0; i < orderedLayerTypes.Length; i++)
                        {
                            string lt = orderedLayerTypes[i];
                            if (byType.TryGetValue(lt, out RuntimeAnimatorController ctrl) && ctrl != null)
                            {
                                bool isAdditive = string.Equals(lt, "Additive", StringComparison.OrdinalIgnoreCase);
                                layerControllers.Add(new KeyValuePair<RuntimeAnimatorController, bool>(ctrl, isAdditive));
                            }
                        }
                    }
                }
                catch { }
            }

            Animator existingAnim = avatarClone.GetComponent<Animator>();
            if (layerControllers.Count == 0 && existingAnim != null && existingAnim.runtimeAnimatorController != null)
            {
                layerControllers.Add(new KeyValuePair<RuntimeAnimatorController, bool>(existingAnim.runtimeAnimatorController, false));
            }

            if (layerControllers.Count == 0)
            {
                return;
            }

            // Capture baseline rest pose before graph evaluation so Humanoid skeleton transforms are strictly protected
            Transform[] allTransforms = avatarClone.GetComponentsInChildren<Transform>(true);
            Renderer[] allRenderers = avatarClone.GetComponentsInChildren<Renderer>(true);
            SkinnedMeshRenderer[] allSmrs = avatarClone.GetComponentsInChildren<SkinnedMeshRenderer>(true);

            Vector3[] baselineLocalPos = new Vector3[allTransforms.Length];
            Quaternion[] baselineLocalRot = new Quaternion[allTransforms.Length];
            Vector3[] baselineLocalScale = new Vector3[allTransforms.Length];
            for (int i = 0; i < allTransforms.Length; i++)
            {
                Transform t = allTransforms[i];
                if (t == null) continue;
                baselineLocalPos[i] = t.localPosition;
                baselineLocalRot[i] = t.localRotation;
                baselineLocalScale[i] = t.localScale;
            }

            var protectedHumanoidTransforms = new HashSet<Transform>();
            protectedHumanoidTransforms.Add(avatarClone.transform);
            Animator humanoidCheckAnim = existingAnim ?? avatarClone.GetComponentInChildren<Animator>(true);
            if (humanoidCheckAnim != null && humanoidCheckAnim.isHuman)
            {
                foreach (HumanBodyBones hb in Enum.GetValues(typeof(HumanBodyBones)))
                {
                    if (hb == HumanBodyBones.LastBone) continue;
                    Transform hbTransform = humanoidCheckAnim.GetBoneTransform(hb);
                    if (hbTransform == null) continue;
                    protectedHumanoidTransforms.Add(hbTransform);
                    if (hb == HumanBodyBones.Hips)
                    {
                        Transform anc = hbTransform.parent;
                        while (anc != null)
                        {
                            protectedHumanoidTransforms.Add(anc);
                            if (anc == avatarClone.transform) break;
                            anc = anc.parent;
                        }
                    }
                }
            }

            bool[] sampledActiveSelf = new bool[allTransforms.Length];
            Vector3[] sampledLocalPos = new Vector3[allTransforms.Length];
            Quaternion[] sampledLocalRot = new Quaternion[allTransforms.Length];
            Vector3[] sampledLocalScale = new Vector3[allTransforms.Length];
            bool[] sampledRendererEnabled = new bool[allRenderers.Length];
            Material[][] baselineSharedMaterials = new Material[allRenderers.Length][];
            Material[][] sampledSharedMaterials = new Material[allRenderers.Length][];
            var rendererIndexByRelPath = new Dictionary<string, int>(allRenderers.Length, StringComparer.Ordinal);
            for (int i = 0; i < allRenderers.Length; i++)
            {
                Renderer r = allRenderers[i];
                if (r == null) continue;
                baselineSharedMaterials[i] = r.sharedMaterials;
                string animPath = AnimationUtility.CalculateTransformPath(r.transform, avatarClone.transform);
                if (!rendererIndexByRelPath.ContainsKey(animPath))
                    rendererIndexByRelPath[animPath] = i;
            }
            var capturedMaterialOverrides = new Dictionary<long, CapturedMaterialPropertyOverrides>();
            var preFxBlendWeights = new Dictionary<SkinnedMeshRenderer, float[]>(allSmrs.Length);
            for (int i = 0; i < allSmrs.Length; i++)
            {
                SkinnedMeshRenderer smr = allSmrs[i];
                if (smr == null || smr.sharedMesh == null) continue;
                int bsCount = smr.sharedMesh.blendShapeCount;
                if (bsCount <= 0) continue;
                float[] preWeights = new float[bsCount];
                for (int bs = 0; bs < bsCount; bs++)
                    preWeights[bs] = smr.GetBlendShapeWeight(bs);
                preFxBlendWeights[smr] = preWeights;
            }
            var protectedDescriptorBlendShapes = CollectDescriptorProtectedBlendShapes(descriptor);
            var sampledBlendWeights = new Dictionary<SkinnedMeshRenderer, float[]>(allSmrs.Length);
            int mutedTransientLayers = 0;

            Animator animator = existingAnim;
            bool addedTempAnimator = false;
            if (animator == null)
            {
                animator = avatarClone.AddComponent<Animator>();
                addedTempAnimator = true;
            }

            bool prevEnabled = animator.enabled;
            AnimatorCullingMode prevCulling = animator.cullingMode;
            bool prevApplyRootMotion = animator.applyRootMotion;
            RuntimeAnimatorController prevController = animator.runtimeAnimatorController;

            PlayableGraph graph = default(PlayableGraph);
            bool evaluatedOk = false;

            try
            {
                animator.enabled = true;
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                animator.applyRootMotion = false;
                animator.runtimeAnimatorController = null;

                graph = PlayableGraph.Create("ManikinInitialAvatarStateEval");
                graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);

                AnimationLayerMixerPlayable mixer = AnimationLayerMixerPlayable.Create(graph, layerControllers.Count);
                AnimationPlayableOutput output = AnimationPlayableOutput.Create(graph, "Animation", animator);
                output.SetSourcePlayable(mixer);

                var ctrlPlayables = new List<AnimatorControllerPlayable>(layerControllers.Count);
                var mutedLayersByCtrl = new List<HashSet<int>>(layerControllers.Count);
                for (int i = 0; i < layerControllers.Count; i++)
                {
                    RuntimeAnimatorController ctrl = layerControllers[i].Key;
                    bool isAdditive = layerControllers[i].Value;

                    AnimatorControllerPlayable ctrlPlayable = AnimatorControllerPlayable.Create(graph, ctrl);
                    int paramCount = ctrlPlayable.GetParameterCount();
                    for (int p = 0; p < paramCount; p++)
                    {
                        AnimatorControllerParameter param = ctrlPlayable.GetParameter(p);
                        if (string.IsNullOrEmpty(param.name)) continue;
                        if (!paramValues.TryGetValue(param.name, out float val)) continue;

                        if (param.type == AnimatorControllerParameterType.Float)
                            ctrlPlayable.SetFloat(param.nameHash, val);
                        else if (param.type == AnimatorControllerParameterType.Int)
                            ctrlPlayable.SetInteger(param.nameHash, Mathf.RoundToInt(val));
                        else if (param.type == AnimatorControllerParameterType.Bool)
                            ctrlPlayable.SetBool(param.nameHash, val >= 0.5f);
                    }

                    // Mute transient facial/eye/viseme/AFK/posing FX layers by statically inspecting each layer's
                    // AnimationClip EditorCurveBindings (zero layer-name string guessing).
                    var mutedLayers = new HashSet<int>();
                    try
                    {
                        AnimatorController animCtrl = ctrl as AnimatorController;
                        if (animCtrl == null && ctrl is AnimatorOverrideController overrideCtrl)
                            animCtrl = overrideCtrl.runtimeAnimatorController as AnimatorController;
                        if (animCtrl != null && animCtrl.layers != null)
                        {
                            var protectedShapePaths = BuildProtectedFacialBlendShapePaths(avatarClone.transform, protectedDescriptorBlendShapes);
                            var humanoidRelPaths = BuildTransformRelativePathSet(avatarClone.transform, protectedHumanoidTransforms);
                            int playableLayerCount = ctrlPlayable.GetLayerCount();
                            int layerLimit = Math.Min(animCtrl.layers.Length, playableLayerCount);
                            for (int l = 0; l < layerLimit; l++)
                            {
                                if (IsTransientFacialOrPosingLayerByCurves(animCtrl.layers[l], protectedShapePaths, humanoidRelPaths))
                                {
                                    ctrlPlayable.SetLayerWeight(l, 0f);
                                    mutedLayers.Add(l);
                                    mutedTransientLayers++;
                                }
                            }
                        }
                    }
                    catch { }

                    graph.Connect(ctrlPlayable, 0, mixer, i);
                    mixer.SetInputWeight(i, 1f);
                    if (isAdditive)
                        mixer.SetLayerAdditive((uint)i, true);
                    ctrlPlayables.Add(ctrlPlayable);
                    mutedLayersByCtrl.Add(mutedLayers);
                }

                // Two-step manual evaluation so Entry -> Default state, MotionTime 1D curves, Direct BlendTrees,
                // active toggles, Transform scale/position curves, and BlendShape weights all converge cleanly.
                graph.Evaluate(0f);
                graph.Evaluate(0.02f);

                // If any non-muted layer is still settling an immediate default transition, advance a few short ticks
                for (int step = 0; step < 4; step++)
                {
                    bool anyInTransition = false;
                    for (int c = 0; c < ctrlPlayables.Count && !anyInTransition; c++)
                    {
                        HashSet<int> muted = mutedLayersByCtrl[c];
                        int lc = ctrlPlayables[c].GetLayerCount();
                        for (int l = 0; l < lc; l++)
                        {
                            if (muted.Contains(l)) continue;
                            if (ctrlPlayables[c].IsInTransition(l))
                            {
                                anyInTransition = true;
                                break;
                            }
                        }
                    }
                    if (!anyInTransition) break;
                    graph.Evaluate(0.05f);
                }

                // Sample evaluated Transform TRS & active flags before destroying PlayableGraph
                for (int i = 0; i < allTransforms.Length; i++)
                {
                    Transform t = allTransforms[i];
                    if (t == null) continue;
                    sampledActiveSelf[i] = t.gameObject.activeSelf;
                    sampledLocalPos[i] = t.localPosition;
                    sampledLocalRot[i] = t.localRotation;
                    sampledLocalScale[i] = t.localScale;
                    if (t != avatarClone.transform)
                    {
                        string relPath = GetRelativeTransformPath(avatarClone.transform, t);
                        if (!string.IsNullOrEmpty(relPath))
                            fxGameObjectActive[relPath] = t.gameObject.activeInHierarchy;
                    }
                }

                for (int i = 0; i < allRenderers.Length; i++)
                {
                    Renderer r = allRenderers[i];
                    if (r == null) continue;
                    sampledRendererEnabled[i] = r.enabled;
                    sampledSharedMaterials[i] = r.sharedMaterials;
                    CaptureRendererPropertyBlockOverrides(r, i, sampledSharedMaterials[i], capturedMaterialOverrides);
                    string relPath = GetRelativeTransformPath(avatarClone.transform, r.transform);
                    if (!string.IsNullOrEmpty(relPath))
                    {
                        Vector3 ls = r.transform.lossyScale;
                        bool zeroScaled = Mathf.Abs(ls.x) < 1e-4f || Mathf.Abs(ls.y) < 1e-4f || Mathf.Abs(ls.z) < 1e-4f;
                        fxRendererEnabled[relPath] = r.enabled && r.gameObject.activeInHierarchy && !zeroScaled;
                    }
                }

                // Sample active non-muted FX clip material.* curves and m_Materials object-reference swaps
                // BEFORE graph.Destroy() so material overrides persist reliably in both GUI Editor and -batchmode.
                CaptureActiveFxClipMaterialOverrides(
                    ctrlPlayables,
                    mutedLayersByCtrl,
                    allRenderers,
                    rendererIndexByRelPath,
                    sampledSharedMaterials,
                    capturedMaterialOverrides);

                for (int i = 0; i < allSmrs.Length; i++)
                {
                    SkinnedMeshRenderer smr = allSmrs[i];
                    if (smr == null || smr.sharedMesh == null) continue;
                    int bsCount = smr.sharedMesh.blendShapeCount;
                    if (bsCount <= 0) continue;
                    float[] weights = new float[bsCount];
                    for (int bs = 0; bs < bsCount; bs++)
                        weights[bs] = smr.GetBlendShapeWeight(bs);
                    sampledBlendWeights[smr] = weights;
                }

                evaluatedOk = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[ManikinBridge] PlayableGraph initial-state evaluation warning: " + FormatExceptionSummary(ex));
            }
            finally
            {
                if (graph.IsValid())
                {
                    try { graph.Destroy(); } catch { }
                }

                if (animator != null)
                {
                    if (addedTempAnimator)
                    {
                        try { UnityEngine.Object.DestroyImmediate(animator); } catch { }
                    }
                    else
                    {
                        animator.enabled = prevEnabled;
                        animator.cullingMode = prevCulling;
                        animator.applyRootMotion = prevApplyRootMotion;
                        animator.runtimeAnimatorController = prevController;
                    }
                }
            }

            if (!evaluatedOk) return;

            // Persist sampled state onto clone in case Unity reverted animated properties on graph.Destroy(),
            // while restoring the pristine rest-pose TRS on all Humanoid skeleton bones & Hips ancestors.
            for (int i = 0; i < allTransforms.Length; i++)
            {
                Transform t = allTransforms[i];
                if (t == null || t == avatarClone.transform) continue;
                if (t.gameObject.activeSelf != sampledActiveSelf[i])
                    t.gameObject.SetActive(sampledActiveSelf[i]);
                if (protectedHumanoidTransforms.Contains(t))
                {
                    t.localPosition = baselineLocalPos[i];
                    t.localRotation = baselineLocalRot[i];
                    t.localScale = baselineLocalScale[i];
                }
                else
                {
                    t.localPosition = sampledLocalPos[i];
                    t.localRotation = sampledLocalRot[i];
                    t.localScale = sampledLocalScale[i];
                }
            }

            int fxSwappedMaterialRenderers = 0;
            int fxOverriddenMaterialSlots = 0;
            for (int i = 0; i < allRenderers.Length; i++)
            {
                Renderer r = allRenderers[i];
                if (r == null) continue;
                r.enabled = sampledRendererEnabled[i];

                Material[] sampledMats = sampledSharedMaterials[i];
                Material[] baseMats = baselineSharedMaterials[i];
                if (sampledMats == null || sampledMats.Length == 0) continue;

                bool anySlotSwapped = !AreMaterialArraysEqual(baseMats, sampledMats);
                bool hasRendererWideOverride = capturedMaterialOverrides.TryGetValue(MakeRendererSlotKey(i, -1), out CapturedMaterialPropertyOverrides wholeOverride) &&
                                               wholeOverride != null && !wholeOverride.IsEmpty;
                bool anySlotOverride = hasRendererWideOverride;
                if (!anySlotOverride)
                {
                    for (int s = 0; s < sampledMats.Length; s++)
                    {
                        if (capturedMaterialOverrides.TryGetValue(MakeRendererSlotKey(i, s), out CapturedMaterialPropertyOverrides slotOv) &&
                            slotOv != null && !slotOv.IsEmpty)
                        {
                            anySlotOverride = true;
                            break;
                        }
                    }
                }

                if (!anySlotSwapped && !anySlotOverride)
                    continue;

                Material[] finalMats = new Material[sampledMats.Length];
                for (int s = 0; s < sampledMats.Length; s++)
                {
                    Material srcMat = sampledMats[s];
                    capturedMaterialOverrides.TryGetValue(MakeRendererSlotKey(i, s), out CapturedMaterialPropertyOverrides slotOv);
                    bool slotHasOverride = hasRendererWideOverride || (slotOv != null && !slotOv.IsEmpty);
                    if (srcMat != null && slotHasOverride)
                    {
                        Material matClone = new Material(srcMat);
                        matClone.name = srcMat.name;
                        if (transientExportMaterials != null)
                            transientExportMaterials.Add(matClone);
                        if (hasRendererWideOverride)
                            ApplyCapturedOverridesToMaterial(matClone, wholeOverride);
                        if (slotOv != null && !slotOv.IsEmpty)
                            ApplyCapturedOverridesToMaterial(matClone, slotOv);
                        finalMats[s] = matClone;
                        fxOverriddenMaterialSlots++;
                    }
                    else
                    {
                        finalMats[s] = srcMat;
                    }
                }

                r.sharedMaterials = finalMats;
                if (anySlotOverride)
                {
                    try { r.SetPropertyBlock(null); } catch { }
                }
                if (anySlotSwapped)
                    fxSwappedMaterialRenderers++;
            }

            int nonZeroBlendShapes = 0;
            int protectedFacialBlendShapes = 0;
            foreach (var kv in sampledBlendWeights)
            {
                SkinnedMeshRenderer smr = kv.Key;
                float[] weights = kv.Value;
                if (smr == null || smr.sharedMesh == null) continue;
                Mesh sharedMesh = smr.sharedMesh;
                int count = Math.Min(weights.Length, sharedMesh.blendShapeCount);
                preFxBlendWeights.TryGetValue(smr, out float[] preWeights);
                protectedDescriptorBlendShapes.TryGetValue(smr, out HashSet<int> protectedIdxSet);

                for (int bs = 0; bs < count; bs++)
                {
                    float sampledWeight = weights[bs];
                    float preWeight = (preWeights != null && bs < preWeights.Length) ? preWeights[bs] : 0f;
                    bool isProtectedFacial = (protectedIdxSet != null && protectedIdxSet.Contains(bs)) ||
                                             IsProtectedFacialOrEyeBlendShapeName(sharedMesh.GetBlendShapeName(bs));
                    float finalWeight;
                    if (isProtectedFacial)
                    {
                        if (sampledWeight > preWeight + 0.01f)
                        {
                            finalWeight = preWeight;
                            protectedFacialBlendShapes++;
                        }
                        else
                        {
                            finalWeight = sampledWeight;
                        }
                    }
                    else
                    {
                        // Preserve Scene Inspector & NDMF/MA static Shape Changer shrink weights (e.g. Shrink_Foot = 100)
                        // against base FX Write-Defaults / Shoes-OFF states resetting them back to 0, while still applying
                        // any FX layer that activates a shrink (0 -> 100).
                        finalWeight = Mathf.Max(preWeight, sampledWeight);
                    }

                    smr.SetBlendShapeWeight(bs, finalWeight);
                    if (Mathf.Abs(finalWeight) > 1e-3f)
                        nonZeroBlendShapes++;
                }
            }

            Debug.Log("[ManikinBridge] PlayableGraph evaluated " + layerControllers.Count +
                      " layer(s) with " + paramValues.Count + " parameter default(s); muted " +
                      mutedTransientLayers + " transient facial/posing layer(s); protected " +
                      protectedFacialBlendShapes + " eye/viseme BlendShape(s); captured " +
                      nonZeroBlendShapes + " non-zero BlendShape weight(s); persisted " +
                      fxSwappedMaterialRenderers + " m_Materials swap(s) and " +
                      fxOverriddenMaterialSlots + " material.* override slot(s).");
        }

        private sealed class CapturedMaterialPropertyOverrides
        {
            public readonly Dictionary<string, float> Floats = new Dictionary<string, float>(StringComparer.Ordinal);
            public readonly Dictionary<string, Vector4> Vectors = new Dictionary<string, Vector4>(StringComparer.Ordinal);
            public readonly Dictionary<string, Color> Colors = new Dictionary<string, Color>(StringComparer.Ordinal);
            public readonly Dictionary<string, Texture> Textures = new Dictionary<string, Texture>(StringComparer.Ordinal);
            public readonly Dictionary<string, float[]> PartialComponents = new Dictionary<string, float[]>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> PartialComponentMask = new Dictionary<string, int>(StringComparer.Ordinal);

            public bool IsEmpty =>
                Floats.Count == 0 && Vectors.Count == 0 && Colors.Count == 0 &&
                Textures.Count == 0 && PartialComponents.Count == 0;
        }

        private static long MakeRendererSlotKey(int rendererIndex, int slotIndex)
        {
            return ((long)rendererIndex << 32) | (uint)(slotIndex + 1);
        }

        private static bool AreMaterialArraysEqual(Material[] a, Material[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        private static void CaptureRendererPropertyBlockOverrides(
            Renderer renderer,
            int rendererIndex,
            Material[] mats,
            Dictionary<long, CapturedMaterialPropertyOverrides> target)
        {
            if (renderer == null || !renderer.HasPropertyBlock() || mats == null || mats.Length == 0)
                return;

            var mpb = new MaterialPropertyBlock();
            renderer.GetPropertyBlock(mpb);
            if (!mpb.isEmpty)
            {
                // Resolve renderer-wide MPB properties per-slot against each slot's own Material shader
                // so properties from mats[0] never leak onto or miss different shaders on mats[1..N].
                for (int s = 0; s < mats.Length; s++)
                {
                    if (mats[s] != null)
                        ExtractPropertyBlockIntoOverrides(mpb, mats[s], MakeRendererSlotKey(rendererIndex, s), target);
                }
            }

            if (mats.Length > 1)
            {
                for (int s = 0; s < mats.Length; s++)
                {
                    if (mats[s] == null) continue;
                    mpb.Clear();
                    renderer.GetPropertyBlock(mpb, s);
                    if (!mpb.isEmpty)
                    {
                        ExtractPropertyBlockIntoOverrides(mpb, mats[s], MakeRendererSlotKey(rendererIndex, s), target);
                    }
                }
            }
        }

        private static void ExtractPropertyBlockIntoOverrides(
            MaterialPropertyBlock mpb,
            Material referenceMat,
            long key,
            Dictionary<long, CapturedMaterialPropertyOverrides> target)
        {
            if (mpb == null || mpb.isEmpty || referenceMat == null || referenceMat.shader == null)
                return;

            Shader shader = referenceMat.shader;
            int propCount = ShaderUtil.GetPropertyCount(shader);
            CapturedMaterialPropertyOverrides ov = null;

            for (int i = 0; i < propCount; i++)
            {
                string propName = ShaderUtil.GetPropertyName(shader, i);
                if (string.IsNullOrEmpty(propName)) continue;
                ShaderUtil.ShaderPropertyType pType = ShaderUtil.GetPropertyType(shader, i);
                if (pType == ShaderUtil.ShaderPropertyType.Color)
                {
                    if (mpb.HasColor(propName))
                    {
                        if (ov == null) ov = GetOrCreateCapturedOverrides(target, key);
                        ov.Colors[propName] = mpb.GetColor(propName);
                    }
                }
                else if (pType == ShaderUtil.ShaderPropertyType.Vector)
                {
                    if (mpb.HasVector(propName))
                    {
                        if (ov == null) ov = GetOrCreateCapturedOverrides(target, key);
                        ov.Vectors[propName] = mpb.GetVector(propName);
                    }
                }
                else if (pType == ShaderUtil.ShaderPropertyType.TexEnv)
                {
                    if (mpb.HasTexture(propName))
                    {
                        Texture tex = mpb.GetTexture(propName);
                        if (tex != null)
                        {
                            if (ov == null) ov = GetOrCreateCapturedOverrides(target, key);
                            ov.Textures[propName] = tex;
                        }
                    }
                }
                else
                {
                    if (mpb.HasFloat(propName))
                    {
                        if (ov == null) ov = GetOrCreateCapturedOverrides(target, key);
                        ov.Floats[propName] = mpb.GetFloat(propName);
                    }
                }
            }
        }

        private static CapturedMaterialPropertyOverrides GetOrCreateCapturedOverrides(
            Dictionary<long, CapturedMaterialPropertyOverrides> map,
            long key)
        {
            if (!map.TryGetValue(key, out CapturedMaterialPropertyOverrides ov))
            {
                ov = new CapturedMaterialPropertyOverrides();
                map[key] = ov;
            }
            return ov;
        }

        private static void CaptureActiveFxClipMaterialOverrides(
            List<AnimatorControllerPlayable> ctrlPlayables,
            List<HashSet<int>> mutedLayersByCtrl,
            Renderer[] allRenderers,
            Dictionary<string, int> rendererIndexByRelPath,
            Material[][] sampledSharedMaterials,
            Dictionary<long, CapturedMaterialPropertyOverrides> capturedMaterialOverrides)
        {
            if (ctrlPlayables == null || allRenderers == null || rendererIndexByRelPath == null)
                return;

            for (int c = 0; c < ctrlPlayables.Count; c++)
            {
                AnimatorControllerPlayable playable = ctrlPlayables[c];
                HashSet<int> muted = mutedLayersByCtrl[c];
                int layerCount = playable.GetLayerCount();
                for (int l = 0; l < layerCount; l++)
                {
                    if (muted != null && muted.Contains(l)) continue;
                    float layerWeight = (l == 0) ? 1f : playable.GetLayerWeight(l);
                    if (layerWeight <= 1e-4f) continue;

                    AnimatorClipInfo[] clipInfos = playable.GetCurrentAnimatorClipInfo(l);
                    if (clipInfos == null || clipInfos.Length == 0) continue;
                    AnimatorStateInfo stateInfo = playable.GetCurrentAnimatorStateInfo(l);

                    // Accumulate weighted scalar/component values across clips in a BlendTree on this layer
                    var scalarWeightedSum = new Dictionary<string, float>(StringComparer.Ordinal);
                    var scalarWeightTotal = new Dictionary<string, float>(StringComparer.Ordinal);

                    for (int ci = 0; ci < clipInfos.Length; ci++)
                    {
                        AnimationClip clip = clipInfos[ci].clip;
                        float w = clipInfos[ci].weight;
                        if (clip == null || w <= 1e-4f) continue;

                        float sampleTime = 0f;
                        if (clip.length > 1e-5f)
                        {
                            float norm = stateInfo.normalizedTime;
                            sampleTime = clip.isLooping
                                ? (norm - Mathf.Floor(norm)) * clip.length
                                : Mathf.Clamp01(norm) * clip.length;
                        }

                        // 1. ObjectReference curves: m_Materials.Array.data[slot]
                        EditorCurveBinding[] objBindings = AnimationUtility.GetObjectReferenceCurveBindings(clip);
                        if (objBindings != null)
                        {
                            for (int b = 0; b < objBindings.Length; b++)
                            {
                                EditorCurveBinding binding = objBindings[b];
                                if (string.IsNullOrEmpty(binding.propertyName) ||
                                    !binding.propertyName.StartsWith("m_Materials.Array.data[", StringComparison.Ordinal))
                                    continue;
                                if (!rendererIndexByRelPath.TryGetValue(binding.path ?? "", out int rIdx))
                                    continue;

                                int openIdx = binding.propertyName.IndexOf('[');
                                int closeIdx = binding.propertyName.IndexOf(']');
                                if (openIdx < 0 || closeIdx <= openIdx + 1) continue;
                                if (!int.TryParse(binding.propertyName.Substring(openIdx + 1, closeIdx - openIdx - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int slotIdx))
                                    continue;
                                if (slotIdx < 0) continue;

                                ObjectReferenceKeyframe[] keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                                if (keys == null || keys.Length == 0) continue;
                                Material targetMat = EvaluateObjectReferenceMaterial(keys, sampleTime);
                                if (targetMat != null && sampledSharedMaterials[rIdx] != null && slotIdx < sampledSharedMaterials[rIdx].Length)
                                {
                                    // Clone array before mutating so baselineSharedMaterials is untouched
                                    Material[] copy = (Material[])sampledSharedMaterials[rIdx].Clone();
                                    copy[slotIdx] = targetMat;
                                    sampledSharedMaterials[rIdx] = copy;
                                }
                            }
                        }

                        // 2. Float/Vector/Color curves: material.<prop>[.x|.y|.z|.w|.r|.g|.b|.a]
                        EditorCurveBinding[] floatBindings = AnimationUtility.GetCurveBindings(clip);
                        if (floatBindings != null)
                        {
                            for (int b = 0; b < floatBindings.Length; b++)
                            {
                                EditorCurveBinding binding = floatBindings[b];
                                if (string.IsNullOrEmpty(binding.propertyName) ||
                                    !binding.propertyName.StartsWith("material.", StringComparison.Ordinal))
                                    continue;
                                if (!rendererIndexByRelPath.TryGetValue(binding.path ?? "", out int rIdx))
                                    continue;

                                AnimationCurve curve = AnimationUtility.GetEditorCurve(clip, binding);
                                if (curve == null || curve.length == 0) continue;
                                float val = curve.Evaluate(sampleTime);
                                string accKey = rIdx.ToString(CultureInfo.InvariantCulture) + "|" + binding.propertyName;
                                scalarWeightedSum[accKey] = (scalarWeightedSum.TryGetValue(accKey, out float prevS) ? prevS : 0f) + val * w;
                                scalarWeightTotal[accKey] = (scalarWeightTotal.TryGetValue(accKey, out float prevW) ? prevW : 0f) + w;
                            }
                        }
                    }

                    foreach (var kv in scalarWeightedSum)
                    {
                        float totalW = scalarWeightTotal[kv.Key];
                        if (totalW <= 1e-5f) continue;
                        float finalVal = kv.Value / totalW;

                        int sep = kv.Key.IndexOf('|');
                        if (sep <= 0) continue;
                        int rIdx = int.Parse(kv.Key.Substring(0, sep), CultureInfo.InvariantCulture);
                        string propSpec = kv.Key.Substring(sep + 1 + "material.".Length);
                        if (string.IsNullOrEmpty(propSpec)) continue;

                        long ovKey = MakeRendererSlotKey(rIdx, -1);
                        CapturedMaterialPropertyOverrides ov = GetOrCreateCapturedOverrides(capturedMaterialOverrides, ovKey);

                        int dotIdx = propSpec.LastIndexOf('.');
                        int compIdx = -1;
                        if (dotIdx > 0 && dotIdx == propSpec.Length - 2)
                        {
                            char ch = propSpec[dotIdx + 1];
                            if (ch == 'x' || ch == 'r') compIdx = 0;
                            else if (ch == 'y' || ch == 'g') compIdx = 1;
                            else if (ch == 'z' || ch == 'b') compIdx = 2;
                            else if (ch == 'w' || ch == 'a') compIdx = 3;
                        }

                        if (compIdx >= 0)
                        {
                            string baseProp = propSpec.Substring(0, dotIdx);
                            if (!ov.PartialComponents.TryGetValue(baseProp, out float[] compArr))
                            {
                                compArr = new float[4];
                                ov.PartialComponents[baseProp] = compArr;
                                ov.PartialComponentMask[baseProp] = 0;
                            }
                            compArr[compIdx] = finalVal;
                            ov.PartialComponentMask[baseProp] |= (1 << compIdx);
                        }
                        else
                        {
                            ov.Floats[propSpec] = finalVal;
                        }
                    }
                }
            }
        }

        private static Material EvaluateObjectReferenceMaterial(ObjectReferenceKeyframe[] keys, float sampleTime)
        {
            if (keys == null || keys.Length == 0) return null;
            UnityEngine.Object chosen = keys[0].value;
            for (int i = 0; i < keys.Length; i++)
            {
                if (keys[i].time <= sampleTime + 1e-4f)
                    chosen = keys[i].value;
                else
                    break;
            }
            return chosen as Material;
        }

        private static void ApplyCapturedOverridesToMaterial(Material mat, CapturedMaterialPropertyOverrides ov)
        {
            if (mat == null || ov == null || ov.IsEmpty) return;

            foreach (var kv in ov.Floats)
            {
                if (mat.HasProperty(kv.Key))
                    mat.SetFloat(kv.Key, kv.Value);
            }
            foreach (var kv in ov.Vectors)
            {
                // If active FX clip curves only animated a subset of components (e.g. material._MainTexHSVG.x),
                // Unity's PlayableGraph MPB zero-pads the un-animated .y/.z/.w components; skip the full vector
                // so PartialComponents preserves the base material's existing components (e.g. S=1, V=1, G=1).
                if (ov.PartialComponentMask.TryGetValue(kv.Key, out int pm) && pm != 0 && pm != 0xF)
                    continue;
                if (mat.HasProperty(kv.Key))
                    mat.SetVector(kv.Key, kv.Value);
            }
            foreach (var kv in ov.Colors)
            {
                if (ov.PartialComponentMask.TryGetValue(kv.Key, out int pm) && pm != 0 && pm != 0xF)
                    continue;
                if (mat.HasProperty(kv.Key))
                    mat.SetColor(kv.Key, kv.Value);
            }
            foreach (var kv in ov.Textures)
            {
                if (mat.HasProperty(kv.Key))
                    mat.SetTexture(kv.Key, kv.Value);
            }
            foreach (var kv in ov.PartialComponents)
            {
                string propName = kv.Key;
                if (!mat.HasProperty(propName)) continue;
                int mask = ov.PartialComponentMask.TryGetValue(propName, out int m) ? m : 0;
                if (mask == 0) continue;

                bool isColorProp = IsShaderColorProperty(mat.shader, propName);
                if (isColorProp)
                {
                    Color cur = mat.GetColor(propName);
                    if ((mask & 1) != 0) cur.r = kv.Value[0];
                    if ((mask & 2) != 0) cur.g = kv.Value[1];
                    if ((mask & 4) != 0) cur.b = kv.Value[2];
                    if ((mask & 8) != 0) cur.a = kv.Value[3];
                    mat.SetColor(propName, cur);
                }
                else
                {
                    Vector4 cur = mat.GetVector(propName);
                    if ((mask & 1) != 0) cur.x = kv.Value[0];
                    if ((mask & 2) != 0) cur.y = kv.Value[1];
                    if ((mask & 4) != 0) cur.z = kv.Value[2];
                    if ((mask & 8) != 0) cur.w = kv.Value[3];
                    mat.SetVector(propName, cur);
                }
            }
        }

        private static bool IsShaderColorProperty(Shader shader, string propName)
        {
            if (shader == null || string.IsNullOrEmpty(propName)) return false;
            int count = ShaderUtil.GetPropertyCount(shader);
            for (int i = 0; i < count; i++)
            {
                if (string.Equals(ShaderUtil.GetPropertyName(shader, i), propName, StringComparison.Ordinal))
                    return ShaderUtil.GetPropertyType(shader, i) == ShaderUtil.ShaderPropertyType.Color;
            }
            return false;
        }

        private static Material ResolveEffectiveMaterialWithPropertyBlock(
            Renderer rend,
            int subMeshIdx,
            Material mat,
            List<Material> transientExportMaterials)
        {
            if (rend == null || mat == null || !rend.HasPropertyBlock())
                return mat;

            var overrides = new Dictionary<long, CapturedMaterialPropertyOverrides>();
            var mpb = new MaterialPropertyBlock();
            rend.GetPropertyBlock(mpb);
            if (!mpb.isEmpty)
                ExtractPropertyBlockIntoOverrides(mpb, mat, 0L, overrides);

            mpb.Clear();
            if (subMeshIdx >= 0)
            {
                try { rend.GetPropertyBlock(mpb, subMeshIdx); } catch { }
                if (!mpb.isEmpty)
                    ExtractPropertyBlockIntoOverrides(mpb, mat, 1L, overrides);
            }

            if (overrides.Count == 0)
                return mat;

            Material clone = new Material(mat);
            clone.name = mat.name;
            if (transientExportMaterials != null)
                transientExportMaterials.Add(clone);
            if (overrides.TryGetValue(0L, out CapturedMaterialPropertyOverrides wholeOv))
                ApplyCapturedOverridesToMaterial(clone, wholeOv);
            if (overrides.TryGetValue(1L, out CapturedMaterialPropertyOverrides slotOv))
                ApplyCapturedOverridesToMaterial(clone, slotOv);
            return clone;
        }

        private static string BuildEffectiveMaterialCacheKey(Material mat, bool ignoreMasks)
        {
            if (mat == null) return "null|" + (ignoreMasks ? "1" : "0");
            var sb = new StringBuilder(256);
            sb.Append(mat.shader != null ? mat.shader.name : "null");
            sb.Append('|').Append(ignoreMasks ? '1' : '0');
            sb.Append('|').Append(mat.renderQueue);
            sb.Append('|').Append(ResolveMaterialCullMode(mat));

            Color baseCol = GetMaterialBaseColor(mat);
            AppendColorKey(sb, baseCol);

            AppendTexKey(sb, mat, "_MainTex");
            AppendTexKey(sb, mat, "_BaseMap");
            AppendVectorKey(sb, mat, "_MainTexHSVG");
            AppendFloatKey(sb, mat, "_MainGradationStrength");
            AppendTexKey(sb, mat, "_MainGradationTex");
            AppendTexKey(sb, mat, "_MainColorAdjustMask");

            // Poiyomi hue shift keys
            AppendFloatKey(sb, mat, "_MainHueShiftToggle");
            AppendFloatKey(sb, mat, "_MainHueShift");
            AppendFloatKey(sb, mat, "_ColorAdjustToggle");
            AppendFloatKey(sb, mat, "_ColorAdjustHue");

            if (mat.HasProperty("_UseMain2ndTex") && mat.GetFloat("_UseMain2ndTex") >= 0.5f)
            {
                sb.Append("|2nd:");
                AppendTexKey(sb, mat, "_Main2ndTex");
                AppendTexKey(sb, mat, "_Main2ndBlendMask");
                AppendColorPropKey(sb, mat, "_Color2nd");
                AppendVectorKey(sb, mat, "_Main2ndTexHSVG");
                AppendFloatKey(sb, mat, "_Main2ndTexBlendMode");
                AppendFloatKey(sb, mat, "_Main2ndTexIsDecal");
                AppendFloatKey(sb, mat, "_Main2ndTexAngle");
            }
            if (mat.HasProperty("_UseMain3rdTex") && mat.GetFloat("_UseMain3rdTex") >= 0.5f)
            {
                sb.Append("|3rd:");
                AppendTexKey(sb, mat, "_Main3rdTex");
                AppendTexKey(sb, mat, "_Main3rdBlendMask");
                AppendColorPropKey(sb, mat, "_Color3rd");
                AppendVectorKey(sb, mat, "_Main3rdTexHSVG");
                AppendFloatKey(sb, mat, "_Main3rdTexBlendMode");
                AppendFloatKey(sb, mat, "_Main3rdTexIsDecal");
                AppendFloatKey(sb, mat, "_Main3rdTexAngle");
            }

            if (!ignoreMasks)
            {
                AppendFloatKey(sb, mat, "_AlphaMaskMode");
                AppendTexKey(sb, mat, "_AlphaMask");
                AppendFloatKey(sb, mat, "_AlphaMaskScale");
                AppendFloatKey(sb, mat, "_AlphaMaskValue");
                AppendFloatKey(sb, mat, "_AlphaMaskInvert");
                AppendTexKey(sb, mat, "_ClippingMask");
                AppendFloatKey(sb, mat, "_Inverse_Clipping");
                AppendFloatKey(sb, mat, "_Cutoff");
                AppendFloatKey(sb, mat, "_TransparentMode");
                AppendFloatKey(sb, mat, "_Mode");
                AppendFloatKey(sb, mat, "_Surface");
            }

            // Include material name so distinct assets with identical properties keep predictable naming
            sb.Append('|').Append(mat.name ?? "");
            return sb.ToString();
        }

        private static void AppendColorKey(StringBuilder sb, Color c)
        {
            sb.Append('|')
              .Append(Mathf.RoundToInt(c.r * 10000f)).Append(',')
              .Append(Mathf.RoundToInt(c.g * 10000f)).Append(',')
              .Append(Mathf.RoundToInt(c.b * 10000f)).Append(',')
              .Append(Mathf.RoundToInt(c.a * 10000f));
        }

        private static void AppendColorPropKey(StringBuilder sb, Material mat, string prop)
        {
            if (mat.HasProperty(prop))
                AppendColorKey(sb, mat.GetColor(prop));
        }

        private static void AppendVectorKey(StringBuilder sb, Material mat, string prop)
        {
            if (!mat.HasProperty(prop)) return;
            Vector4 v = mat.GetVector(prop);
            sb.Append('|').Append(prop).Append('=')
              .Append(Mathf.RoundToInt(v.x * 10000f)).Append(',')
              .Append(Mathf.RoundToInt(v.y * 10000f)).Append(',')
              .Append(Mathf.RoundToInt(v.z * 10000f)).Append(',')
              .Append(Mathf.RoundToInt(v.w * 10000f));
        }

        private static void AppendFloatKey(StringBuilder sb, Material mat, string prop)
        {
            if (!mat.HasProperty(prop)) return;
            sb.Append('|').Append(prop).Append('=').Append(Mathf.RoundToInt(mat.GetFloat(prop) * 10000f));
        }

        private static void AppendTexKey(StringBuilder sb, Material mat, string prop)
        {
            if (!mat.HasProperty(prop)) return;
            Texture t = mat.GetTexture(prop);
            if (t == null) return;
            Vector4 st = GetTexSt(mat, prop);
            sb.Append('|').Append(prop).Append('=').Append(t.GetInstanceID());
            if (!IsIdentitySt(st))
            {
                sb.Append('@')
                  .Append(Mathf.RoundToInt(st.x * 1000f)).Append(',')
                  .Append(Mathf.RoundToInt(st.y * 1000f)).Append(',')
                  .Append(Mathf.RoundToInt(st.z * 1000f)).Append(',')
                  .Append(Mathf.RoundToInt(st.w * 1000f));
            }
        }

        private static HashSet<string> BuildProtectedFacialBlendShapePaths(
            Transform avatarRoot,
            Dictionary<SkinnedMeshRenderer, HashSet<int>> protectedDescriptorBlendShapes)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            if (avatarRoot == null || protectedDescriptorBlendShapes == null) return result;
            foreach (var kv in protectedDescriptorBlendShapes)
            {
                SkinnedMeshRenderer smr = kv.Key;
                if (smr == null || smr.sharedMesh == null || kv.Value == null) continue;
                string relPath = AnimationUtility.CalculateTransformPath(smr.transform, avatarRoot);
                Mesh mesh = smr.sharedMesh;
                foreach (int idx in kv.Value)
                {
                    if (idx >= 0 && idx < mesh.blendShapeCount)
                        result.Add(relPath + "|blendShape." + mesh.GetBlendShapeName(idx));
                }
            }
            return result;
        }

        private static HashSet<string> BuildTransformRelativePathSet(Transform avatarRoot, HashSet<Transform> transforms)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            if (avatarRoot == null || transforms == null) return result;
            foreach (Transform t in transforms)
            {
                if (t == null) continue;
                result.Add(AnimationUtility.CalculateTransformPath(t, avatarRoot));
            }
            return result;
        }

        private static void CollectLayerAnimationClips(AnimatorStateMachine sm, List<AnimationClip> clips, HashSet<UnityEngine.Object> visited)
        {
            if (sm == null || !visited.Add(sm)) return;
            var states = sm.states;
            if (states != null)
            {
                for (int i = 0; i < states.Length; i++)
                    CollectMotionAnimationClips(states[i].state != null ? states[i].state.motion : null, clips, visited);
            }
            var subSms = sm.stateMachines;
            if (subSms != null)
            {
                for (int i = 0; i < subSms.Length; i++)
                    CollectLayerAnimationClips(subSms[i].stateMachine, clips, visited);
            }
        }

        private static void CollectMotionAnimationClips(Motion motion, List<AnimationClip> clips, HashSet<UnityEngine.Object> visited)
        {
            if (motion == null || !visited.Add(motion)) return;
            if (motion is AnimationClip clip)
            {
                clips.Add(clip);
            }
            else if (motion is BlendTree bt)
            {
                var children = bt.children;
                if (children != null)
                {
                    for (int i = 0; i < children.Length; i++)
                        CollectMotionAnimationClips(children[i].motion, clips, visited);
                }
            }
        }

        /// <summary>
        /// Statically inspects all AnimationClip EditorCurveBindings in an AnimatorControllerLayer (zero layer-name
        /// guessing): mutes layers that exclusively drive descriptor-protected eye/viseme BlendShapes, looping facial
        /// BlendShape animations, or Humanoid Transform / Animator muscle curves without toggling outfit visibility.
        /// </summary>
        private static bool IsTransientFacialOrPosingLayerByCurves(
            AnimatorControllerLayer layer,
            HashSet<string> protectedFacialBlendShapeKeys,
            HashSet<string> humanoidTransformPaths)
        {
            if (layer == null || layer.stateMachine == null) return false;

            var clips = new List<AnimationClip>();
            CollectLayerAnimationClips(layer.stateMachine, clips, new HashSet<UnityEngine.Object>());
            if (clips.Count == 0) return false;

            bool hasTransientSignal = false;
            bool hasOutfitOrVisibilityCurve = false;

            for (int c = 0; c < clips.Count; c++)
            {
                AnimationClip clip = clips[c];
                if (clip == null) continue;

                EditorCurveBinding[] objBindings = AnimationUtility.GetObjectReferenceCurveBindings(clip);
                if (objBindings != null && objBindings.Length > 0)
                {
                    // Material swaps or object reference curves belong to outfit/appearance toggles
                    hasOutfitOrVisibilityCurve = true;
                    break;
                }

                EditorCurveBinding[] bindings = AnimationUtility.GetCurveBindings(clip);
                if (bindings == null) continue;

                for (int b = 0; b < bindings.Length; b++)
                {
                    EditorCurveBinding binding = bindings[b];
                    string prop = binding.propertyName ?? string.Empty;

                    // Any GameObject active toggle, Renderer enable toggle, or material parameter is an outfit layer
                    if ((binding.type == typeof(GameObject) && prop == "m_IsActive") ||
                        (typeof(Renderer).IsAssignableFrom(binding.type) && prop == "m_Enabled") ||
                        prop.StartsWith("material.", StringComparison.Ordinal))
                    {
                        hasOutfitOrVisibilityCurve = true;
                        break;
                    }

                    // Humanoid muscle / root-motion / full-body AFK posing curves on Animator
                    if (binding.type == typeof(Animator))
                    {
                        hasTransientSignal = true;
                        continue;
                    }

                    // Transform TRS animation on a Humanoid skeleton bone (e.g. breathing, AFK pose, sleep, eye look)
                    if (binding.type == typeof(Transform) &&
                        humanoidTransformPaths != null &&
                        humanoidTransformPaths.Contains(binding.path ?? string.Empty))
                    {
                        hasTransientSignal = true;
                        continue;
                    }

                    // BlendShape curves: check descriptor-protected eye/viseme shapes or looping multi-keyframe animation
                    if (binding.type == typeof(SkinnedMeshRenderer) &&
                        prop.StartsWith("blendShape.", StringComparison.Ordinal))
                    {
                        string key = (binding.path ?? string.Empty) + "|" + prop;
                        if (protectedFacialBlendShapeKeys != null && protectedFacialBlendShapeKeys.Contains(key))
                        {
                            hasTransientSignal = true;
                            continue;
                        }

                        AnimationCurve curve = AnimationUtility.GetEditorCurve(clip, binding);
                        if (curve != null && (clip.isLooping || curve.length >= 3))
                        {
                            // Dynamic time-varying curve (e.g. auto-blink cycle) rather than a static 1-2 keyframe toggle
                            float minV = float.MaxValue, maxV = float.MinValue;
                            for (int k = 0; k < curve.length; k++)
                            {
                                float v = curve.keys[k].value;
                                if (v < minV) minV = v;
                                if (v > maxV) maxV = v;
                            }
                            if (maxV - minV > 1f)
                                hasTransientSignal = true;
                        }
                    }
                }

                if (hasOutfitOrVisibilityCurve)
                    break;
            }

            return hasTransientSignal && !hasOutfitOrVisibilityCurve;
        }

        private static bool IsProtectedFacialOrEyeBlendShapeName(string blendShapeName)
        {
            if (string.IsNullOrWhiteSpace(blendShapeName)) return false;
            return blendShapeName.IndexOf("blink", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("まばたき", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("瞬き", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("wink", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("ウィンク", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("ウインク", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("close", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("閉じ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("目を閉", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("細目", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("目細", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("半目", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("じと", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("ジト", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("まぶた", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("eyelid", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("sleep", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("寝", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("睡眠", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("vrc.blink", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("vrc.lowerlid", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   blendShapeName.IndexOf("vrc.v_", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static Dictionary<SkinnedMeshRenderer, HashSet<int>> CollectDescriptorProtectedBlendShapes(Component descriptor)
        {
            var result = new Dictionary<SkinnedMeshRenderer, HashSet<int>>();
            if (descriptor == null) return result;

            void AddProtected(SkinnedMeshRenderer smr, int idx)
            {
                if (smr == null || smr.sharedMesh == null || idx < 0 || idx >= smr.sharedMesh.blendShapeCount)
                    return;
                if (!result.TryGetValue(smr, out HashSet<int> set))
                {
                    set = new HashSet<int>();
                    result[smr] = set;
                }
                set.Add(idx);
            }

            try
            {
                SkinnedMeshRenderer visemeSmr = GetMemberValueReflect(descriptor, "VisemeSkinnedMesh", "visemeSkinnedMesh") as SkinnedMeshRenderer;
                if (visemeSmr != null && visemeSmr.sharedMesh != null &&
                    GetMemberValueReflect(descriptor, "VisemeBlendShapes", "visemeBlendShapes") is string[] rawVisemes)
                {
                    Mesh vMesh = visemeSmr.sharedMesh;
                    for (int i = 0; i < rawVisemes.Length; i++)
                    {
                        string vName = rawVisemes[i];
                        if (string.IsNullOrWhiteSpace(vName)) continue;
                        int bsIdx = vMesh.GetBlendShapeIndex(vName.Trim());
                        if (bsIdx >= 0) AddProtected(visemeSmr, bsIdx);
                    }
                }

                object eyeLook = GetMemberValueReflect(descriptor, "customEyeLookSettings", "CustomEyeLookSettings");
                if (eyeLook != null)
                {
                    SkinnedMeshRenderer eyeSmr = GetMemberValueReflect(eyeLook, "eyelidsSkinnedMesh", "EyelidsSkinnedMesh") as SkinnedMeshRenderer;
                    SkinnedMeshRenderer targetEyeSmr = eyeSmr ?? visemeSmr;
                    if (targetEyeSmr != null && targetEyeSmr.sharedMesh != null &&
                        GetMemberValueReflect(eyeLook, "eyelidsBlendshapes", "EyelidsBlendshapes") is int[] eyeIndices)
                    {
                        for (int i = 0; i < eyeIndices.Length; i++)
                        {
                            if (eyeIndices[i] >= 0)
                                AddProtected(targetEyeSmr, eyeIndices[i]);
                        }
                    }
                }
            }
            catch { }

            return result;
        }

        private static bool IsWorldFixedFollowerSubtree(Transform t, Transform avatarRoot)
        {
            if (t == null || avatarRoot == null)
                return false;

            Transform cur = t;
            while (cur != null && cur != avatarRoot)
            {
                Component[] comps = cur.GetComponents<Component>();
                if (comps != null)
                {
                    for (int i = 0; i < comps.Length; i++)
                    {
                        Component c = comps[i];
                        if (c == null)
                            continue;

                        if (c is Behaviour beh && !beh.enabled)
                            continue;

                        string typeName = c.GetType().Name;
                        if (typeName.IndexOf("ParentConstraint", StringComparison.Ordinal) < 0 &&
                            typeName.IndexOf("PositionConstraint", StringComparison.Ordinal) < 0)
                            continue;

                        if (!GetBoolMember(c, true, "IsActive", "constraintActive"))
                            continue;

                        if (GetBoolMember(c, false, "FreezeToWorld", "freezeToWorld"))
                            return true;
                    }
                }

                cur = cur.parent;
            }

            return false;
        }

        private static bool ComputeRendererDefaultActive(
            Transform avatarRoot,
            Renderer rend,
            Dictionary<string, bool> preMaActiveOverrides,
            Dictionary<string, bool> fxGameObjectActive,
            Dictionary<string, bool> fxRendererEnabled)
        {
            if (avatarRoot == null || rend == null) return false;

            // Detect Transform scale-to-zero hidden accessories (common in VRChat FX animations)
            Vector3 lossy = rend.transform.lossyScale;
            if (Mathf.Abs(lossy.x) < 1e-4f || Mathf.Abs(lossy.y) < 1e-4f || Mathf.Abs(lossy.z) < 1e-4f)
                return false;

            // World-space follower pets/props (e.g. VRCParentConstraint with FreezeToWorld=true)
            // detach from the humanoid skeleton in VRChat and would otherwise float stiffly in L4D2.
            // Still exported into manifest.json so users can opt-in as AlwaysVisible or L4N toggle.
            if (IsWorldFixedFollowerSubtree(rend.transform, avatarRoot))
                return false;
            if (rend is SkinnedMeshRenderer smrCheck &&
                smrCheck.rootBone != null &&
                IsWorldFixedFollowerSubtree(smrCheck.rootBone, avatarRoot))
                return false;

            Transform cur = rend.transform;
            while (cur != null && cur != avatarRoot)
            {
                string relPath = GetRelativeTransformPath(avatarRoot, cur);
                bool nodeActive;
                if (fxGameObjectActive != null && fxGameObjectActive.TryGetValue(relPath, out bool fxVal))
                    nodeActive = fxVal;
                else if (preMaActiveOverrides != null && preMaActiveOverrides.TryGetValue(relPath, out bool maVal))
                    nodeActive = maVal;
                else
                    nodeActive = cur.gameObject.activeSelf;

                if (!nodeActive)
                    return false;

                cur = cur.parent;
            }

            string rendPath = GetRelativeTransformPath(avatarRoot, rend.transform);
            if (fxRendererEnabled != null && fxRendererEnabled.TryGetValue(rendPath, out bool fxEn))
                return fxEn;

            return rend.enabled;
        }

        private static bool RunAvatarPreprocessPipeline(GameObject avatarClone, out bool ranVrcSdkPreprocess, out bool usedTempAssets)
        {
            ranVrcSdkPreprocess = false;
            usedTempAssets = false;

            bool restoredApplyOnBuild = false;
            PropertyInfo applyOnBuildProp = null;
            bool previousApplyOnBuild = true;
            UnityEngine.Object previousSelection = null;
            bool restoredSelection = false;

            try
            {
                // Ensure avatarClone is active at the root of the active loaded Scene and selected in Editor
                // so third-party IVRCSDKPreprocessAvatarCallback hooks (e.g. BuildFrameworkOptimizeHook, AAO,
                // VRCFury) that inspect Selection.activeGameObject or active scene root do not throw NRE.
                if (avatarClone != null)
                {
                    if (avatarClone.transform.parent != null)
                        avatarClone.transform.SetParent(null, true);

                    Scene activeScene = SceneManager.GetActiveScene();
                    if (activeScene.IsValid() && activeScene.isLoaded && avatarClone.scene != activeScene)
                    {
                        try { SceneManager.MoveGameObjectToScene(avatarClone, activeScene); } catch { }
                    }

                    if (!avatarClone.activeSelf)
                        avatarClone.SetActive(true);

                    try
                    {
                        previousSelection = Selection.activeObject;
                        Selection.activeGameObject = avatarClone;
                        restoredSelection = true;
                    }
                    catch { }
                }

                Type ndmfConfigType = FindTypeByFullName("nadena.dev.ndmf.config.Config");
                applyOnBuildProp = ndmfConfigType?.GetProperty("ApplyOnBuild", BindingFlags.Public | BindingFlags.Static);
                if (applyOnBuildProp != null && applyOnBuildProp.CanRead && applyOnBuildProp.CanWrite)
                {
                    object curVal = applyOnBuildProp.GetValue(null, null);
                    if (curVal is bool curBool && !curBool)
                    {
                        previousApplyOnBuild = false;
                        applyOnBuildProp.SetValue(null, true, null);
                        restoredApplyOnBuild = true;
                    }
                }
            }
            catch { }

            List<string> capturedErrors = new List<string>();
            Application.LogCallback logCollector = delegate (string condition, string stackTrace, LogType type)
            {
                if (string.IsNullOrWhiteSpace(condition)) return;
                if (type == LogType.Exception || type == LogType.Error ||
                    (type == LogType.Warning && condition.IndexOf("[NDMF] Error Reported:", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    string entry = condition.Trim();
                    if (!capturedErrors.Contains(entry))
                        capturedErrors.Add(entry);
                }
            };

            Application.logMessageReceived += logCollector;
            try
            {
                // 1. Official VRChat SDK build preprocess hooks:
                //    Discover and execute all IVRCSDKPreprocessAvatarCallback hooks (NDMF, Modular Avatar,
                //    VRCFury, TexTransTool, AAO, lilToon, etc.) in deterministic callbackOrder with per-hook
                //    exception isolation so a broken 3rd-party optimize hook (e.g. BuildFrameworkOptimizeHook
                //    throwing NullReferenceException in headless mode) logs a warning and NEVER aborts
                //    remaining outfit/armature baking hooks.
                if (HasAvatarDescriptor(avatarClone))
                {
                    Type vrcCallbacksType = FindTypeByFullName("VRC.SDKBase.Editor.BuildPipeline.VRCBuildPipelineCallbacks");
                    if (vrcCallbacksType != null)
                    {
                        ApplyModularAvatarCallbackFilterIfNeeded(vrcCallbacksType);
                        List<object> hooks = CollectSortedVrcPreprocessCallbacks(vrcCallbacksType);

                        if (hooks.Count > 0)
                        {
                            ranVrcSdkPreprocess = true;
                            usedTempAssets = true;

                            List<string> failedHooks = InvokeVrcPreprocessCallbacksIsolated(avatarClone, hooks);

                            // If any non-destructive components (Modular Avatar / VRCFury) still remain unbaked
                            // (e.g. if an NDMF wrapper hook was skipped), invoke NDMF AvatarProcessor directly.
                            if (HasUnprocessedNonDestructiveComponents(avatarClone))
                            {
                                TryRunNdmfAvatarProcessorFallback(avatarClone, capturedErrors);
                            }

                            ValidateAvatarPostPreprocess(avatarClone, failedHooks, capturedErrors);

                            if (failedHooks.Count > 0)
                            {
                                Debug.LogWarning(
                                    "[ManikinBakedExporter] VRCSDK preprocess completed with " + failedHooks.Count +
                                    " isolated hook warning(s): " + string.Join(" ; ", failedHooks.ToArray()));
                            }
                            else
                            {
                                Debug.Log("[ManikinBridge] Isolated IVRCSDKPreprocessAvatarCallback pipeline succeeded (" + hooks.Count + " hooks).");
                            }

                            return true;
                        }

                        // Fallback if reflection could not enumerate _preprocessAvatarCallbacks or interface types
                        MethodInfo onPreprocessMethod = vrcCallbacksType.GetMethod(
                            "OnPreprocessAvatar",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                            null,
                            new[] { typeof(GameObject) },
                            null);

                        if (onPreprocessMethod != null)
                        {
                            ranVrcSdkPreprocess = true;
                            usedTempAssets = true;

                            object res = null;
                            Exception vrcInvokeEx = null;
                            try
                            {
                                res = onPreprocessMethod.Invoke(null, new object[] { avatarClone });
                            }
                            catch (Exception ex)
                            {
                                vrcInvokeEx = UnwrapException(ex);
                            }

                            bool failed = vrcInvokeEx != null || (res is bool ok && !ok);
                            if (failed)
                            {
                                Debug.LogWarning(
                                    "[ManikinBakedExporter] Monolithic VRCSDK OnPreprocessAvatar reported failure; attempting NDMF fallback for '" +
                                    avatarClone.name + "'.");
                                bool ndmfFallbackOk = TryRunNdmfAvatarProcessorFallback(avatarClone, capturedErrors);
                                if (!ndmfFallbackOk)
                                {
                                    string details = JoinCapturedErrors(capturedErrors);
                                    if (vrcInvokeEx != null)
                                    {
                                        throw new InvalidOperationException(
                                            "VRCSDK OnPreprocessAvatar threw an exception: " + FormatExceptionSummary(vrcInvokeEx) +
                                            (string.IsNullOrEmpty(details) ? "" : " | Unity errors: " + details),
                                            vrcInvokeEx);
                                    }

                                    throw new InvalidOperationException(
                                        "VRCSDK OnPreprocessAvatar reported build failure for '" + avatarClone.name + "'" +
                                        (string.IsNullOrEmpty(details) ? "." : ": " + details));
                                }

                                ValidateAvatarPostPreprocess(avatarClone, new List<string>(), capturedErrors);
                                return true;
                            }

                            Debug.Log("[ManikinBridge] VRCBuildPipelineCallbacks.OnPreprocessAvatar succeeded.");
                            return true;
                        }
                    }
                }

                // 2. Non-VRCSDK projects that have NDMF installed directly (e.g. Generic/CVR NDMF setups):
                Type processorType = FindTypeByFullName("nadena.dev.ndmf.AvatarProcessor");
                MethodInfo processMethod = processorType?.GetMethod(
                    "ProcessAvatar",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(GameObject) },
                    null);

                if (processMethod != null)
                {
                    MethodInfo canProcessMethod = processorType.GetMethod(
                        "CanProcessObject",
                        BindingFlags.Public | BindingFlags.Static,
                        null,
                        new[] { typeof(GameObject) },
                        null);
                    if (canProcessMethod != null)
                    {
                        object canObj = canProcessMethod.Invoke(null, new object[] { avatarClone });
                        if (canObj is bool can && !can)
                        {
                            EnsureNoUnprocessedNonDestructiveComponents(avatarClone);
                            return false;
                        }
                    }

                    usedTempAssets = true;
                    try
                    {
                        processMethod.Invoke(null, new object[] { avatarClone });
                    }
                    catch (Exception ex)
                    {
                        Exception rootEx = UnwrapException(ex);
                        string details = JoinCapturedErrors(capturedErrors);
                        throw new InvalidOperationException(
                            "NDMF AvatarProcessor.ProcessAvatar failed: " + FormatExceptionSummary(rootEx) +
                            (string.IsNullOrEmpty(details) ? "" : " | Unity errors: " + details),
                            rootEx);
                    }

                    return true;
                }

                // 3. Plain Unity Humanoid without VRCSDK or NDMF: fail fast if Modular Avatar / VRCFury components exist!
                EnsureNoUnprocessedNonDestructiveComponents(avatarClone);
                return false;
            }
            finally
            {
                Application.logMessageReceived -= logCollector;
                if (restoredSelection)
                {
                    try { Selection.activeObject = previousSelection; } catch { }
                }
                if (restoredApplyOnBuild && applyOnBuildProp != null)
                {
                    try { applyOnBuildProp.SetValue(null, previousApplyOnBuild, null); } catch { }
                }
            }
        }

        private static List<object> CollectSortedVrcPreprocessCallbacks(Type vrcCallbacksType)
        {
            var collected = new List<object>();
            var seenTypes = new HashSet<Type>();
            bool filterVanillaRemoveEditorOnly =
                FindTypeByFullName("nadena.dev.modular_avatar.core.editor.ReplacementRemoveAvatarEditorOnly") != null;

            try
            {
                FieldInfo callbacksField = vrcCallbacksType.GetField("_preprocessAvatarCallbacks", BindingFlags.Static | BindingFlags.NonPublic);
                if (callbacksField != null)
                {
                    IList list = callbacksField.GetValue(null) as IList;
                    if (list != null)
                    {
                        for (int i = 0; i < list.Count; i++)
                        {
                            object item = list[i];
                            if (item == null) continue;
                            Type itemType = item.GetType();
                            if (filterVanillaRemoveEditorOnly && itemType.FullName == "RemoveAvatarEditorOnly")
                                continue;
                            if (seenTypes.Add(itemType))
                                collected.Add(item);
                        }
                    }
                }
            }
            catch { }

            if (collected.Count == 0)
            {
                Type ifaceType = FindTypeByFullName("VRC.SDKBase.Editor.BuildPipeline.IVRCSDKPreprocessAvatarCallback");
                if (ifaceType != null)
                {
                    Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                    for (int a = 0; a < assemblies.Length; a++)
                    {
                        Type[] types;
                        try { types = assemblies[a].GetTypes(); }
                        catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }
                        catch { continue; }

                        if (types == null) continue;
                        for (int t = 0; t < types.Length; t++)
                        {
                            Type candidate = types[t];
                            if (candidate == null || candidate.IsAbstract || candidate.IsInterface) continue;
                            if (!ifaceType.IsAssignableFrom(candidate)) continue;
                            if (filterVanillaRemoveEditorOnly && candidate.FullName == "RemoveAvatarEditorOnly")
                                continue;
                            if (!seenTypes.Add(candidate)) continue;

                            try
                            {
                                object instance = Activator.CreateInstance(candidate);
                                if (instance != null)
                                    collected.Add(instance);
                            }
                            catch { }
                        }
                    }
                }
            }

            collected.Sort(delegate (object a, object b)
            {
                int oa = GetCallbackOrder(a);
                int ob = GetCallbackOrder(b);
                int cmp = oa.CompareTo(ob);
                if (cmp != 0) return cmp;
                string na = a != null ? (a.GetType().FullName ?? a.GetType().Name) : "";
                string nb = b != null ? (b.GetType().FullName ?? b.GetType().Name) : "";
                return string.CompareOrdinal(na, nb);
            });

            return collected;
        }

        private static int GetCallbackOrder(object callback)
        {
            if (callback == null) return 0;
            try
            {
                PropertyInfo prop = callback.GetType().GetProperty("callbackOrder", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (prop != null && prop.CanRead)
                {
                    object val = prop.GetValue(callback, null);
                    if (val is int order) return order;
                }
            }
            catch { }
            return 0;
        }

        private static List<string> InvokeVrcPreprocessCallbacksIsolated(GameObject avatarClone, List<object> hooks)
        {
            var failedHooks = new List<string>();
            Type ifaceType = FindTypeByFullName("VRC.SDKBase.Editor.BuildPipeline.IVRCSDKPreprocessAvatarCallback");
            MethodInfo ifaceMethod = ifaceType?.GetMethod("OnPreprocessAvatar", new[] { typeof(GameObject) });

            for (int i = 0; i < hooks.Count; i++)
            {
                object hook = hooks[i];
                if (hook == null) continue;
                if (avatarClone == null) break;

                Type hookType = hook.GetType();
                string hookName = hookType.Name;
                MethodInfo method = hookType.GetMethod(
                    "OnPreprocessAvatar",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null,
                    new[] { typeof(GameObject) },
                    null) ?? ifaceMethod;

                if (method == null) continue;

                try
                {
                    object result = method.Invoke(hook, new object[] { avatarClone });
                    if (result is bool ok && !ok)
                    {
                        string msg = hookName + " returned false";
                        failedHooks.Add(msg);
                        Debug.LogWarning(
                            "[ManikinBakedExporter] Preprocess hook '" + hookName +
                            "' returned false; continuing export with remaining hooks");
                    }
                }
                catch (Exception ex)
                {
                    Exception rootEx = UnwrapException(ex);
                    string msg = hookName + " (" + rootEx.GetType().Name + ": " + rootEx.Message + ")";
                    failedHooks.Add(msg);
                    Debug.LogWarning(
                        "[ManikinBakedExporter] Preprocess hook '" + hookName + "' threw " +
                        rootEx.GetType().Name + ": " + rootEx.Message +
                        "; continuing export with remaining hooks");
                }
            }

            return failedHooks;
        }

        private static bool TryRunNdmfAvatarProcessorFallback(GameObject avatarClone, List<string> capturedErrors)
        {
            if (avatarClone == null) return false;
            try
            {
                Type processorType = FindTypeByFullName("nadena.dev.ndmf.AvatarProcessor");
                MethodInfo processMethod = processorType?.GetMethod(
                    "ProcessAvatar",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(GameObject) },
                    null);
                if (processMethod == null) return false;

                processMethod.Invoke(null, new object[] { avatarClone });
                Debug.Log("[ManikinBakedExporter] NDMF AvatarProcessor.ProcessAvatar fallback completed for '" + avatarClone.name + "'.");
                return true;
            }
            catch (Exception ex)
            {
                Exception rootEx = UnwrapException(ex);
                Debug.LogWarning("[ManikinBakedExporter] NDMF fallback threw " + rootEx.GetType().Name + ": " + rootEx.Message);
                return false;
            }
        }

        private static void ValidateAvatarPostPreprocess(GameObject avatarClone, List<string> failedHooks, List<string> capturedErrors)
        {
            if (avatarClone == null)
            {
                throw new InvalidOperationException(
                    "Avatar clone was destroyed during preprocessing. Hook warnings: " +
                    string.Join(" ; ", failedHooks.ToArray()));
            }

            bool hasValidMesh = false;
            SkinnedMeshRenderer[] smrs = avatarClone.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int i = 0; i < smrs.Length; i++)
            {
                if (smrs[i] != null && smrs[i].sharedMesh != null && smrs[i].sharedMesh.vertexCount > 0)
                {
                    hasValidMesh = true;
                    break;
                }
            }

            if (!hasValidMesh)
            {
                MeshRenderer[] mrs = avatarClone.GetComponentsInChildren<MeshRenderer>(true);
                for (int i = 0; i < mrs.Length; i++)
                {
                    if (mrs[i] == null) continue;
                    MeshFilter mf = mrs[i].GetComponent<MeshFilter>();
                    if (mf != null && mf.sharedMesh != null && mf.sharedMesh.vertexCount > 0)
                    {
                        hasValidMesh = true;
                        break;
                    }
                }
            }

            Animator anim = avatarClone.GetComponentInChildren<Animator>(true);
            if (!hasValidMesh || anim == null)
            {
                string details = JoinCapturedErrors(capturedErrors);
                string hookSummary = failedHooks.Count > 0 ? " | Failed hooks: " + string.Join(" ; ", failedHooks.ToArray()) : "";
                throw new InvalidOperationException(
                    "Post-preprocess avatar '" + avatarClone.name + "' is missing required " +
                    (!hasValidMesh ? "SkinnedMeshRenderer/MeshRenderer mesh geometry" : "Animator") +
                    hookSummary + (string.IsNullOrEmpty(details) ? "" : " | Unity errors: " + details));
            }
        }

        private static bool HasUnprocessedNonDestructiveComponents(GameObject root)
        {
            if (root == null) return false;
            Component[] comps = root.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < comps.Length; i++)
            {
                Component c = comps[i];
                if (c == null) continue;
                string ns = c.GetType().Namespace ?? "";
                string typeName = c.GetType().Name;
                if (ns.StartsWith("nadena.dev.modular_avatar", StringComparison.Ordinal) ||
                    ns.StartsWith("VF.", StringComparison.Ordinal) ||
                    typeName.StartsWith("ModularAvatar", StringComparison.Ordinal) ||
                    typeName.StartsWith("VRCFury", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// In Unity -batchmode -executeMethod, EditorApplication.delayCall callbacks registered during [InitializeOnLoad]
        /// have not yet fired. Replicate Modular Avatar's PreventStripTagObjects filter so VRCSDK's RemoveAvatarEditorOnly
        /// (-1024) does not prematurely strip IEditorOnly components before ReplacementRemoveIEditorOnly (int.MaxValue).
        /// </summary>
        private static void ApplyModularAvatarCallbackFilterIfNeeded(Type vrcCallbacksType)
        {
            try
            {
                if (FindTypeByFullName("nadena.dev.modular_avatar.core.editor.ReplacementRemoveAvatarEditorOnly") == null)
                    return;

                FieldInfo callbacksField = vrcCallbacksType.GetField("_preprocessAvatarCallbacks", BindingFlags.Static | BindingFlags.NonPublic);
                if (callbacksField == null) return;

                IList list = callbacksField.GetValue(null) as IList;
                if (list == null) return;

                for (int i = list.Count - 1; i >= 0; i--)
                {
                    object item = list[i];
                    if (item != null && item.GetType().FullName == "RemoveAvatarEditorOnly")
                    {
                        list.RemoveAt(i);
                    }
                }
            }
            catch { }
        }

        private static void EnsureNoUnprocessedNonDestructiveComponents(GameObject root)
        {
            if (root == null) return;
            Component[] comps = root.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < comps.Length; i++)
            {
                Component c = comps[i];
                if (c == null) continue;
                string ns = c.GetType().Namespace ?? "";
                string typeName = c.GetType().Name;
                if (ns.StartsWith("nadena.dev.modular_avatar", StringComparison.Ordinal) ||
                    ns.StartsWith("VF.", StringComparison.Ordinal) ||
                    typeName.StartsWith("ModularAvatar", StringComparison.Ordinal) ||
                    typeName.StartsWith("VRCFury", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "Avatar '" + root.name + "' contains non-destructive component '" + typeName +
                        "', but neither VRChat SDK (VRCBuildPipelineCallbacks) nor NDMF (AvatarProcessor) was available to compile it. " +
                        "Check Unity Console for package compilation errors.");
                }
            }
        }

        private static string JoinCapturedErrors(List<string> errors)
        {
            if (errors == null || errors.Count == 0) return "";
            int count = Math.Min(errors.Count, 5);
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < count; i++)
            {
                if (i > 0) sb.Append(" ; ");
                sb.Append(errors[i]);
            }
            return sb.ToString();
        }

        private static void TryRunVrcPostprocessAvatar()
        {
            try
            {
                Type vrcCallbacksType = FindTypeByFullName("VRC.SDKBase.Editor.BuildPipeline.VRCBuildPipelineCallbacks");
                MethodInfo postMethod = vrcCallbacksType?.GetMethod(
                    "OnPostprocessAvatar",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                    null,
                    Type.EmptyTypes,
                    null);
                if (postMethod != null)
                    postMethod.Invoke(null, null);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[ManikinBridge] OnPostprocessAvatar warning: " + UnwrapException(ex).Message);
            }
        }

        private static void TryCleanNdmfTemporaryAssets()
        {
            try
            {
                Type processorType = FindTypeByFullName("nadena.dev.ndmf.AvatarProcessor");
                if (processorType == null) return;
                MethodInfo cleanMethod = processorType.GetMethod(
                    "CleanTemporaryAssets",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    Type.EmptyTypes,
                    null);
                if (cleanMethod != null)
                    cleanMethod.Invoke(null, null);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[ManikinBridge] CleanTemporaryAssets warning: " + UnwrapException(ex).Message);
            }
        }

        private static Type FindTypeByFullName(string fullName)
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                try
                {
                    Type t = assemblies[i].GetType(fullName, false);
                    if (t != null) return t;
                }
                catch
                {
                    // Ignore dynamic or reflection-only assembly errors
                }
            }
            return null;
        }

        private static bool IsComponentActive(Component c)
        {
            if (c == null || !c.gameObject.activeInHierarchy) return false;
            if (c is Behaviour beh && !beh.enabled) return false;
            return true;
        }

        private static object GetMemberValue(object obj, params string[] names)
        {
            if (obj == null) return null;
            Type t = obj.GetType();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            for (int i = 0; i < names.Length; i++)
            {
                FieldInfo fi = t.GetField(names[i], flags);
                if (fi != null) return fi.GetValue(obj);
                PropertyInfo pi = t.GetProperty(names[i], flags);
                if (pi != null && pi.CanRead && pi.GetIndexParameters().Length == 0)
                {
                    try { return pi.GetValue(obj, null); } catch { }
                }
            }
            return null;
        }

        private static float GetFloatMember(object obj, float fallback, params string[] names)
        {
            object val = GetMemberValue(obj, names);
            if (val is float f) return float.IsNaN(f) || float.IsInfinity(f) ? fallback : f;
            if (val is double d) return (float)d;
            if (val is int iv) return iv;
            return fallback;
        }

        private static bool GetBoolMember(object obj, bool fallback, params string[] names)
        {
            object val = GetMemberValue(obj, names);
            if (val is bool b) return b;
            return fallback;
        }

        private static Vector3 GetVec3Member(object obj, Vector3 fallback, params string[] names)
        {
            object val = GetMemberValue(obj, names);
            if (val is Vector3 v) return v;
            return fallback;
        }

        private static Quaternion GetQuatMember(object obj, Quaternion fallback, params string[] names)
        {
            object val = GetMemberValue(obj, names);
            if (val is Quaternion q) return q;
            return fallback;
        }

        private static readonly HashSet<string> ColliderPriorityHumanBones = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "LeftUpperLeg", "RightUpperLeg", "Hips", "LeftLowerArm", "RightLowerArm"
        };

        private static int GetOrAddMaterialIndex(
            Material mat,
            List<Material> uniqueMaterials,
            Dictionary<Material, int> materialToIndex)
        {
            if (mat == null) return -1;
            if (materialToIndex.TryGetValue(mat, out int existing)) return existing;
            int idx = uniqueMaterials.Count;
            uniqueMaterials.Add(mat);
            materialToIndex[mat] = idx;
            return idx;
        }

        private static int RegisterCollider(
            Component colComp,
            Dictionary<Transform, int> transformToIndex,
            Dictionary<int, string> humanoidRoleByBoneIndex,
            Dictionary<Component, int> colliderToIndex,
            List<ExportPhysBoneColliderRecord> colliderList)
        {
            if (colComp == null || !IsComponentActive(colComp)) return -1;
            if (colliderToIndex.TryGetValue(colComp, out int existing)) return existing;

            Transform colTransform = GetMemberValue(colComp, "rootTransform") as Transform ?? colComp.transform;
            if (colTransform == null || !transformToIndex.TryGetValue(colTransform, out int boneIdx))
                return -1;

            // Resolve humanBone on mounted bone or its direct parent
            string humanBone = "";
            if (humanoidRoleByBoneIndex.TryGetValue(boneIdx, out string directRole) && !string.IsNullOrEmpty(directRole))
            {
                humanBone = directRole;
            }
            else if (colTransform.parent != null &&
                     transformToIndex.TryGetValue(colTransform.parent, out int parentIdx) &&
                     humanoidRoleByBoneIndex.TryGetValue(parentIdx, out string parentRole) &&
                     ColliderPriorityHumanBones.Contains(parentRole))
            {
                humanBone = parentRole;
            }

            string colTypeName = colComp.GetType().Name;
            bool isDynamicBoneCollider = colTypeName.IndexOf("DynamicBone", StringComparison.OrdinalIgnoreCase) >= 0;

            float radius = GetFloatMember(colComp, 0.05f, "radius", "m_Radius");
            float height = GetFloatMember(colComp, 0f, "height", "m_Height");
            Vector3 pos = GetVec3Member(colComp, Vector3.zero, "position", "m_Center");
            Quaternion rot = GetQuatMember(colComp, Quaternion.identity, "rotation");

            string shapeType = "Sphere";
            object shapeObj = GetMemberValue(colComp, "shapeType");
            if (shapeObj != null)
            {
                shapeType = shapeObj.ToString();
            }
            else if (isDynamicBoneCollider && height > 1e-4f)
            {
                shapeType = "Capsule";
            }

            bool insideBounds = GetBoolMember(colComp, false, "insideBounds");
            if (!insideBounds && isDynamicBoneCollider)
            {
                object boundObj = GetMemberValue(colComp, "m_Bound");
                if (boundObj != null && string.Equals(boundObj.ToString(), "Inside", StringComparison.OrdinalIgnoreCase))
                    insideBounds = true;
            }

            int idx = colliderList.Count;
            colliderToIndex[colComp] = idx;
            colliderList.Add(new ExportPhysBoneColliderRecord
            {
                Index = idx,
                BoneIndex = boneIdx,
                HumanBone = humanBone,
                ShapeType = shapeType,
                Radius = radius,
                Height = height,
                Position = pos,
                Rotation = rot,
                InsideBounds = insideBounds
            });
            return idx;
        }

        private static void ExtractPhysBonesAndColliders(
            GameObject root,
            Transform[] allTransforms,
            Dictionary<Transform, int> transformToIndex,
            Dictionary<int, string> humanoidRoleByBoneIndex,
            out List<ExportPhysBoneRecord> physBones,
            out List<ExportPhysBoneColliderRecord> colliders,
            out HashSet<int> springBoneIndices)
        {
            List<ExportPhysBoneRecord> pbList = new List<ExportPhysBoneRecord>();
            List<ExportPhysBoneColliderRecord> colliderList = new List<ExportPhysBoneColliderRecord>();
            HashSet<int> springSet = new HashSet<int>();
            Dictionary<Component, int> colliderToIndex = new Dictionary<Component, int>();

            Component[] comps = root.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < comps.Length; i++)
            {
                Component c = comps[i];
                if (!IsComponentActive(c)) continue;

                string typeName = c.GetType().Name;
                bool isVrcPb = typeName == "VRCPhysBone";
                bool isDynBone = typeName == "DynamicBone";
                if (!isVrcPb && !isDynBone) continue;

                Transform chainRoot = GetMemberValue(c, "rootTransform", "m_Root") as Transform ?? c.transform;
                if (chainRoot == null || !transformToIndex.TryGetValue(chainRoot, out int rootBoneIdx))
                    continue;

                // Collect ignored transforms recursively
                HashSet<int> ignoredSet = new HashSet<int>();
                object ignoreObj = GetMemberValue(c, "ignoreTransforms", "m_Exclusions");
                if (ignoreObj is IEnumerable ignoreEnum)
                {
                    foreach (object item in ignoreEnum)
                    {
                        Transform igT = item as Transform;
                        if (igT == null) continue;
                        Transform[] igSub = igT.GetComponentsInChildren<Transform>(true);
                        for (int k = 0; k < igSub.Length; k++)
                        {
                            if (transformToIndex.TryGetValue(igSub[k], out int igIdx))
                                ignoredSet.Add(igIdx);
                        }
                    }
                }

                // Mark active spring bone indices (excluding ignored subtrees)
                Transform[] sub = chainRoot.GetComponentsInChildren<Transform>(true);
                for (int j = 0; j < sub.Length; j++)
                {
                    if (transformToIndex.TryGetValue(sub[j], out int bIdx) && !ignoredSet.Contains(bIdx))
                        springSet.Add(bIdx);
                }

                // Limit type
                string limitType = "None";
                object limitObj = GetMemberValue(c, "limitType");
                if (limitObj != null)
                    limitType = limitObj.ToString();

                // Colliders referenced by this PhysBone
                List<int> colIndices = new List<int>();
                object colsObj = GetMemberValue(c, "colliders", "m_Colliders");
                if (colsObj is IEnumerable colsEnum)
                {
                    foreach (object item in colsEnum)
                    {
                        Component colComp = item as Component;
                        int colIdx = RegisterCollider(colComp, transformToIndex, humanoidRoleByBoneIndex, colliderToIndex, colliderList);
                        if (colIdx >= 0 && !colIndices.Contains(colIdx))
                            colIndices.Add(colIdx);
                    }
                }

                pbList.Add(new ExportPhysBoneRecord
                {
                    RootBoneIndex = rootBoneIdx,
                    IgnoreBoneIndices = ignoredSet.OrderBy(x => x).ToList(),
                    EndpointPosition = GetVec3Member(c, Vector3.zero, "endpointPosition", "m_EndOffset"),
                    LimitType = limitType,
                    MaxAngleX = GetFloatMember(c, 45f, "maxAngleX"),
                    MaxAngleZ = GetFloatMember(c, 0f, "maxAngleZ"),
                    LimitRotation = GetVec3Member(c, Vector3.zero, "limitRotation"),
                    Pull = GetFloatMember(c, 0.2f, "pull", "m_Elasticity"),
                    Spring = GetFloatMember(c, 0.2f, "spring", "m_Damping"),
                    Stiffness = GetFloatMember(c, 0.2f, "stiffness", "m_Stiffness"),
                    Gravity = GetFloatMember(c, 0f, "gravity", "m_Gravity"),
                    GravityFalloff = GetFloatMember(c, 0f, "gravityFalloff", "m_GravityFalloff"),
                    Immobile = GetFloatMember(c, 0f, "immobile", "m_Inert"),
                    Radius = GetFloatMember(c, 0f, "radius", "m_Radius"),
                    ColliderIndices = colIndices
                });
            }

            physBones = pbList;
            colliders = colliderList;
            springBoneIndices = springSet;
        }

        private static List<ExportConstraintRecord> ExtractAllConstraints(
            GameObject root,
            Dictionary<Transform, int> transformToIndex)
        {
            List<ExportConstraintRecord> result = new List<ExportConstraintRecord>();
            Component[] comps = root.GetComponentsInChildren<Component>(true);

            for (int i = 0; i < comps.Length; i++)
            {
                Component c = comps[i];
                if (!IsComponentActive(c)) continue;

                // --- Unity Native Constraints (UnityEngine.Animations) ---
                if (c is ParentConstraint unityPc)
                {
                    if (!unityPc.constraintActive || unityPc.weight <= 1e-5f) continue;
                    if (!transformToIndex.TryGetValue(unityPc.transform, out int targetIdx)) continue;

                    var rec = new ExportConstraintRecord
                    {
                        Type = "Parent",
                        TargetBoneIndex = targetIdx,
                        GlobalWeight = unityPc.weight,
                        Locked = unityPc.locked,
                        AffectsPosX = (unityPc.translationAxis & Axis.X) != 0,
                        AffectsPosY = (unityPc.translationAxis & Axis.Y) != 0,
                        AffectsPosZ = (unityPc.translationAxis & Axis.Z) != 0,
                        AffectsRotX = (unityPc.rotationAxis & Axis.X) != 0,
                        AffectsRotY = (unityPc.rotationAxis & Axis.Y) != 0,
                        AffectsRotZ = (unityPc.rotationAxis & Axis.Z) != 0,
                        TranslationAtRest = unityPc.translationAtRest,
                        RotationAtRest = unityPc.rotationAtRest
                    };

                    int srcCount = unityPc.sourceCount;
                    for (int s = 0; s < srcCount; s++)
                    {
                        ConstraintSource cs = unityPc.GetSource(s);
                        if (cs.sourceTransform != null && transformToIndex.TryGetValue(cs.sourceTransform, out int srcIdx))
                        {
                            rec.Sources.Add(new ExportConstraintSource
                            {
                                BoneIndex = srcIdx,
                                Weight = cs.weight,
                                TranslationOffset = unityPc.GetTranslationOffset(s),
                                RotationOffset = unityPc.GetRotationOffset(s)
                            });
                        }
                    }

                    if (rec.Sources.Count > 0) result.Add(rec);
                    continue;
                }

                if (c is PositionConstraint unityPosC)
                {
                    if (!unityPosC.constraintActive || unityPosC.weight <= 1e-5f) continue;
                    if (!transformToIndex.TryGetValue(unityPosC.transform, out int targetIdx)) continue;

                    var rec = new ExportConstraintRecord
                    {
                        Type = "Position",
                        TargetBoneIndex = targetIdx,
                        GlobalWeight = unityPosC.weight,
                        Locked = unityPosC.locked,
                        AffectsPosX = (unityPosC.translationAxis & Axis.X) != 0,
                        AffectsPosY = (unityPosC.translationAxis & Axis.Y) != 0,
                        AffectsPosZ = (unityPosC.translationAxis & Axis.Z) != 0,
                        TranslationAtRest = unityPosC.translationAtRest,
                        TranslationOffset = unityPosC.translationOffset
                    };

                    int srcCount = unityPosC.sourceCount;
                    for (int s = 0; s < srcCount; s++)
                    {
                        ConstraintSource cs = unityPosC.GetSource(s);
                        if (cs.sourceTransform != null && transformToIndex.TryGetValue(cs.sourceTransform, out int srcIdx))
                            rec.Sources.Add(new ExportConstraintSource { BoneIndex = srcIdx, Weight = cs.weight });
                    }

                    if (rec.Sources.Count > 0) result.Add(rec);
                    continue;
                }

                if (c is RotationConstraint unityRc)
                {
                    if (!unityRc.constraintActive || unityRc.weight <= 1e-5f) continue;
                    if (!transformToIndex.TryGetValue(unityRc.transform, out int targetIdx)) continue;

                    var rec = new ExportConstraintRecord
                    {
                        Type = "Rotation",
                        TargetBoneIndex = targetIdx,
                        GlobalWeight = unityRc.weight,
                        Locked = unityRc.locked,
                        AffectsRotX = (unityRc.rotationAxis & Axis.X) != 0,
                        AffectsRotY = (unityRc.rotationAxis & Axis.Y) != 0,
                        AffectsRotZ = (unityRc.rotationAxis & Axis.Z) != 0,
                        RotationAtRest = unityRc.rotationAtRest,
                        RotationOffset = unityRc.rotationOffset
                    };

                    int srcCount = unityRc.sourceCount;
                    for (int s = 0; s < srcCount; s++)
                    {
                        ConstraintSource cs = unityRc.GetSource(s);
                        if (cs.sourceTransform != null && transformToIndex.TryGetValue(cs.sourceTransform, out int srcIdx))
                            rec.Sources.Add(new ExportConstraintSource { BoneIndex = srcIdx, Weight = cs.weight });
                    }

                    if (rec.Sources.Count > 0) result.Add(rec);
                    continue;
                }

                if (c is ScaleConstraint unitySc)
                {
                    if (!unitySc.constraintActive || unitySc.weight <= 1e-5f) continue;
                    if (!transformToIndex.TryGetValue(unitySc.transform, out int targetIdx)) continue;

                    var rec = new ExportConstraintRecord
                    {
                        Type = "Scale",
                        TargetBoneIndex = targetIdx,
                        GlobalWeight = unitySc.weight,
                        Locked = unitySc.locked,
                        AffectsScaleX = (unitySc.scalingAxis & Axis.X) != 0,
                        AffectsScaleY = (unitySc.scalingAxis & Axis.Y) != 0,
                        AffectsScaleZ = (unitySc.scalingAxis & Axis.Z) != 0,
                        ScaleAtRest = unitySc.scaleAtRest,
                        ScaleOffset = unitySc.scaleOffset
                    };

                    int srcCount = unitySc.sourceCount;
                    for (int s = 0; s < srcCount; s++)
                    {
                        ConstraintSource cs = unitySc.GetSource(s);
                        if (cs.sourceTransform != null && transformToIndex.TryGetValue(cs.sourceTransform, out int srcIdx))
                            rec.Sources.Add(new ExportConstraintSource { BoneIndex = srcIdx, Weight = cs.weight });
                    }

                    if (rec.Sources.Count > 0) result.Add(rec);
                    continue;
                }

                if (c is AimConstraint unityAim)
                {
                    if (!unityAim.constraintActive || unityAim.weight <= 1e-5f) continue;
                    if (!transformToIndex.TryGetValue(unityAim.transform, out int targetIdx)) continue;

                    var rec = new ExportConstraintRecord
                    {
                        Type = "Aim",
                        TargetBoneIndex = targetIdx,
                        GlobalWeight = unityAim.weight,
                        Locked = unityAim.locked,
                        AffectsRotX = (unityAim.rotationAxis & Axis.X) != 0,
                        AffectsRotY = (unityAim.rotationAxis & Axis.Y) != 0,
                        AffectsRotZ = (unityAim.rotationAxis & Axis.Z) != 0,
                        RotationAtRest = unityAim.rotationAtRest,
                        RotationOffset = unityAim.rotationOffset,
                        AimVector = unityAim.aimVector,
                        UpVector = unityAim.upVector
                    };

                    int srcCount = unityAim.sourceCount;
                    for (int s = 0; s < srcCount; s++)
                    {
                        ConstraintSource cs = unityAim.GetSource(s);
                        if (cs.sourceTransform != null && transformToIndex.TryGetValue(cs.sourceTransform, out int srcIdx))
                            rec.Sources.Add(new ExportConstraintSource { BoneIndex = srcIdx, Weight = cs.weight });
                    }

                    if (rec.Sources.Count > 0) result.Add(rec);
                    continue;
                }

                // --- VRChat SDK3 Constraints (VRCConstraintBase subclasses via reflection) ---
                string tName = c.GetType().Name;
                string vrcConstraintType = null;
                if (tName == "VRCParentConstraint") vrcConstraintType = "Parent";
                else if (tName == "VRCPositionConstraint") vrcConstraintType = "Position";
                else if (tName == "VRCRotationConstraint") vrcConstraintType = "Rotation";
                else if (tName == "VRCScaleConstraint") vrcConstraintType = "Scale";
                else if (tName == "VRCAimConstraint") vrcConstraintType = "Aim";

                if (vrcConstraintType != null)
                {
                    bool isActive = GetBoolMember(c, true, "IsActive");
                    float globalWeight = GetFloatMember(c, 1f, "GlobalWeight");
                    if (!isActive || globalWeight <= 1e-5f) continue;

                    Transform targetT = GetMemberValue(c, "TargetTransform") as Transform ?? c.transform;
                    if (targetT == null || !transformToIndex.TryGetValue(targetT, out int targetIdx)) continue;

                    var rec = new ExportConstraintRecord
                    {
                        Type = vrcConstraintType,
                        TargetBoneIndex = targetIdx,
                        GlobalWeight = globalWeight,
                        Locked = GetBoolMember(c, true, "Locked"),
                        AffectsPosX = (vrcConstraintType == "Parent" || vrcConstraintType == "Position") && GetBoolMember(c, true, "AffectsPositionX"),
                        AffectsPosY = (vrcConstraintType == "Parent" || vrcConstraintType == "Position") && GetBoolMember(c, true, "AffectsPositionY"),
                        AffectsPosZ = (vrcConstraintType == "Parent" || vrcConstraintType == "Position") && GetBoolMember(c, true, "AffectsPositionZ"),
                        AffectsRotX = (vrcConstraintType == "Parent" || vrcConstraintType == "Rotation" || vrcConstraintType == "Aim") && GetBoolMember(c, true, "AffectsRotationX"),
                        AffectsRotY = (vrcConstraintType == "Parent" || vrcConstraintType == "Rotation" || vrcConstraintType == "Aim") && GetBoolMember(c, true, "AffectsRotationY"),
                        AffectsRotZ = (vrcConstraintType == "Parent" || vrcConstraintType == "Rotation" || vrcConstraintType == "Aim") && GetBoolMember(c, true, "AffectsRotationZ"),
                        AffectsScaleX = vrcConstraintType == "Scale" && GetBoolMember(c, true, "AffectsScaleX"),
                        AffectsScaleY = vrcConstraintType == "Scale" && GetBoolMember(c, true, "AffectsScaleY"),
                        AffectsScaleZ = vrcConstraintType == "Scale" && GetBoolMember(c, true, "AffectsScaleZ"),
                        TranslationAtRest = GetVector3Member(c, Vector3.zero, "PositionAtRest"),
                        RotationAtRest = GetVector3Member(c, Vector3.zero, "RotationAtRest"),
                        ScaleAtRest = GetVector3Member(c, Vector3.one, "ScaleAtRest"),
                        TranslationOffset = GetVector3Member(c, Vector3.zero, "PositionOffset"),
                        RotationOffset = GetVector3Member(c, Vector3.zero, "RotationOffset"),
                        ScaleOffset = GetVector3Member(c, Vector3.one, "ScaleOffset"),
                        AimVector = GetVector3Member(c, Vector3.forward, "AimAxis"),
                        UpVector = GetVector3Member(c, Vector3.up, "UpAxis")
                    };

                    object sourcesObj = GetMemberValue(c, "Sources");
                    if (sourcesObj is IEnumerable srcEnum)
                    {
                        foreach (object srcItem in srcEnum)
                        {
                            if (srcItem == null) continue;
                            Transform srcT = GetMemberValue(srcItem, "SourceTransform") as Transform;
                            float w = GetFloatMember(srcItem, 1f, "Weight");
                            if (srcT != null && transformToIndex.TryGetValue(srcT, out int srcIdx))
                            {
                                rec.Sources.Add(new ExportConstraintSource
                                {
                                    BoneIndex = srcIdx,
                                    Weight = w,
                                    TranslationOffset = GetVector3Member(srcItem, Vector3.zero, "ParentPositionOffset"),
                                    RotationOffset = GetVector3Member(srcItem, Vector3.zero, "ParentRotationOffset")
                                });
                            }
                        }
                    }

                    if (rec.Sources.Count > 0) result.Add(rec);
                }
            }

            return result;
        }

        private static Vector3 GetVector3Member(object obj, Vector3 fallback, string memberName)
        {
            object val = GetMemberValue(obj, memberName);
            if (val is Vector3 v3) return v3;
            return fallback;
        }

        /// <summary>
        /// Performs a topological static rest-frame alignment pass for active locked constraints
        /// so accessories attached via Parent/Position/Rotation/Scale/Aim constraints sit in their
        /// exact runtime rest position before mesh baking and bone transform extraction.
        /// </summary>
        private static void EvaluateStaticConstraints(List<ExportConstraintRecord> constraints, Transform[] allTransforms)
        {
            if (constraints == null || constraints.Count == 0 || allTransforms == null) return;

            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < constraints.Count; i++)
                {
                    ExportConstraintRecord c = constraints[i];
                    if (!c.Locked || c.GlobalWeight <= 1e-4f || c.Sources.Count == 0) continue;
                    if ((uint)c.TargetBoneIndex >= (uint)allTransforms.Length) continue;
                    Transform target = allTransforms[c.TargetBoneIndex];
                    if (target == null) continue;

                    float wSum = 0f;
                    for (int s = 0; s < c.Sources.Count; s++)
                    {
                        if ((uint)c.Sources[s].BoneIndex < (uint)allTransforms.Length && c.Sources[s].Weight > 1e-5f)
                            wSum += c.Sources[s].Weight;
                    }
                    if (wSum <= 1e-5f) continue;

                    float gw = Mathf.Clamp01(c.GlobalWeight);

                    if (c.Type == "Parent")
                    {
                        Vector3 blendedPos = Vector3.zero;
                        Quaternion qAccum = new Quaternion(0f, 0f, 0f, 0f);
                        Quaternion qRef = Quaternion.identity;
                        bool hasRef = false;

                        for (int s = 0; s < c.Sources.Count; s++)
                        {
                            ExportConstraintSource src = c.Sources[s];
                            if ((uint)src.BoneIndex >= (uint)allTransforms.Length || src.Weight <= 1e-5f) continue;
                            Transform srcT = allTransforms[src.BoneIndex];
                            if (srcT == null) continue;
                            float wn = src.Weight / wSum;

                            blendedPos += srcT.TransformPoint(src.TranslationOffset) * wn;
                            Quaternion q = srcT.rotation * Quaternion.Euler(src.RotationOffset);
                            if (!hasRef) { qRef = q; hasRef = true; }
                            else if (Quaternion.Dot(qRef, q) < 0f) q = new Quaternion(-q.x, -q.y, -q.z, -q.w);
                            qAccum.x += q.x * wn;
                            qAccum.y += q.y * wn;
                            qAccum.z += q.z * wn;
                            qAccum.w += q.w * wn;
                        }

                        if (c.AffectsPosX || c.AffectsPosY || c.AffectsPosZ)
                        {
                            Vector3 restWorld = target.parent != null ? target.parent.TransformPoint(c.TranslationAtRest) : c.TranslationAtRest;
                            Vector3 finalPos = Vector3.Lerp(restWorld, blendedPos, gw);
                            Vector3 curPos = target.position;
                            target.position = new Vector3(
                                c.AffectsPosX ? finalPos.x : curPos.x,
                                c.AffectsPosY ? finalPos.y : curPos.y,
                                c.AffectsPosZ ? finalPos.z : curPos.z);
                        }

                        if ((c.AffectsRotX || c.AffectsRotY || c.AffectsRotZ) && hasRef)
                        {
                            float qLen = Mathf.Sqrt(qAccum.x * qAccum.x + qAccum.y * qAccum.y + qAccum.z * qAccum.z + qAccum.w * qAccum.w);
                            if (qLen > 1e-5f)
                            {
                                Quaternion qAvg = new Quaternion(qAccum.x / qLen, qAccum.y / qLen, qAccum.z / qLen, qAccum.w / qLen);
                                Quaternion restWorldRot = target.parent != null ? target.parent.rotation * Quaternion.Euler(c.RotationAtRest) : Quaternion.Euler(c.RotationAtRest);
                                Quaternion finalRot = Quaternion.Slerp(restWorldRot, qAvg, gw);
                                if (c.AffectsRotX && c.AffectsRotY && c.AffectsRotZ)
                                {
                                    target.rotation = finalRot;
                                }
                                else
                                {
                                    Vector3 curEuler = target.localEulerAngles;
                                    Quaternion localFinal = target.parent != null ? Quaternion.Inverse(target.parent.rotation) * finalRot : finalRot;
                                    Vector3 finEuler = localFinal.eulerAngles;
                                    target.localEulerAngles = new Vector3(
                                        c.AffectsRotX ? finEuler.x : curEuler.x,
                                        c.AffectsRotY ? finEuler.y : curEuler.y,
                                        c.AffectsRotZ ? finEuler.z : curEuler.z);
                                }
                            }
                        }
                    }
                    else if (c.Type == "Position")
                    {
                        Vector3 blendedPos = Vector3.zero;
                        for (int s = 0; s < c.Sources.Count; s++)
                        {
                            ExportConstraintSource src = c.Sources[s];
                            if ((uint)src.BoneIndex >= (uint)allTransforms.Length || src.Weight <= 1e-5f) continue;
                            Transform srcT = allTransforms[src.BoneIndex];
                            if (srcT != null) blendedPos += srcT.position * (src.Weight / wSum);
                        }
                        blendedPos += c.TranslationOffset;
                        Vector3 restWorld = target.parent != null ? target.parent.TransformPoint(c.TranslationAtRest) : c.TranslationAtRest;
                        Vector3 finalPos = Vector3.Lerp(restWorld, blendedPos, gw);
                        Vector3 curPos = target.position;
                        target.position = new Vector3(
                            c.AffectsPosX ? finalPos.x : curPos.x,
                            c.AffectsPosY ? finalPos.y : curPos.y,
                            c.AffectsPosZ ? finalPos.z : curPos.z);
                    }
                    else if (c.Type == "Rotation")
                    {
                        Quaternion qAccum = new Quaternion(0f, 0f, 0f, 0f);
                        Quaternion qRef = Quaternion.identity;
                        bool hasRef = false;
                        for (int s = 0; s < c.Sources.Count; s++)
                        {
                            ExportConstraintSource src = c.Sources[s];
                            if ((uint)src.BoneIndex >= (uint)allTransforms.Length || src.Weight <= 1e-5f) continue;
                            Transform srcT = allTransforms[src.BoneIndex];
                            if (srcT == null) continue;
                            float wn = src.Weight / wSum;
                            Quaternion q = srcT.rotation * Quaternion.Euler(c.RotationOffset);
                            if (!hasRef) { qRef = q; hasRef = true; }
                            else if (Quaternion.Dot(qRef, q) < 0f) q = new Quaternion(-q.x, -q.y, -q.z, -q.w);
                            qAccum.x += q.x * wn;
                            qAccum.y += q.y * wn;
                            qAccum.z += q.z * wn;
                            qAccum.w += q.w * wn;
                        }
                        if (hasRef)
                        {
                            float qLen = Mathf.Sqrt(qAccum.x * qAccum.x + qAccum.y * qAccum.y + qAccum.z * qAccum.z + qAccum.w * qAccum.w);
                            if (qLen > 1e-5f)
                            {
                                Quaternion qAvg = new Quaternion(qAccum.x / qLen, qAccum.y / qLen, qAccum.z / qLen, qAccum.w / qLen);
                                Quaternion restWorldRot = target.parent != null ? target.parent.rotation * Quaternion.Euler(c.RotationAtRest) : Quaternion.Euler(c.RotationAtRest);
                                Quaternion finalRot = Quaternion.Slerp(restWorldRot, qAvg, gw);
                                if (c.AffectsRotX && c.AffectsRotY && c.AffectsRotZ)
                                {
                                    target.rotation = finalRot;
                                }
                                else
                                {
                                    Vector3 curEuler = target.localEulerAngles;
                                    Quaternion localFinal = target.parent != null ? Quaternion.Inverse(target.parent.rotation) * finalRot : finalRot;
                                    Vector3 finEuler = localFinal.eulerAngles;
                                    target.localEulerAngles = new Vector3(
                                        c.AffectsRotX ? finEuler.x : curEuler.x,
                                        c.AffectsRotY ? finEuler.y : curEuler.y,
                                        c.AffectsRotZ ? finEuler.z : curEuler.z);
                                }
                            }
                        }
                    }
                    else if (c.Type == "Scale")
                    {
                        Vector3 blendedScale = Vector3.zero;
                        for (int s = 0; s < c.Sources.Count; s++)
                        {
                            ExportConstraintSource src = c.Sources[s];
                            if ((uint)src.BoneIndex >= (uint)allTransforms.Length || src.Weight <= 1e-5f) continue;
                            Transform srcT = allTransforms[src.BoneIndex];
                            if (srcT != null) blendedScale += srcT.localScale * (src.Weight / wSum);
                        }
                        blendedScale = Vector3.Scale(blendedScale, c.ScaleOffset);
                        Vector3 finalScale = Vector3.Lerp(c.ScaleAtRest, blendedScale, gw);
                        Vector3 curScale = target.localScale;
                        target.localScale = new Vector3(
                            c.AffectsScaleX ? finalScale.x : curScale.x,
                            c.AffectsScaleY ? finalScale.y : curScale.y,
                            c.AffectsScaleZ ? finalScale.z : curScale.z);
                    }
                }
            }
        }

        private static Transform ResolveEffectiveSkinBone(
            Transform boneTransform,
            Dictionary<Transform, int> transformToIndex,
            HashSet<int> springBoneIndices,
            HashSet<int> constraintTargetIndices)
        {
            Transform cur = boneTransform;
            int guard = 0;
            while (cur != null && cur.parent != null && guard++ < 8)
            {
                // ModularAvatarScaleAdjuster creates a static zero-offset leaf child named "ScaleProxy"
                // whose scale is already baked into world vertex positions by BakeMesh + localToWorldMatrix.
                // Remap skinning weights directly to the real parent bone so A-pose retargeting,
                // Spine Bernstein subdivision, and Forearm->Ulna twist split operate on the true skeleton bone.
                if (string.Equals(cur.name, "ScaleProxy", StringComparison.Ordinal) &&
                    cur.childCount == 0 &&
                    cur.localPosition.sqrMagnitude <= 1e-8f &&
                    transformToIndex.TryGetValue(cur, out int curIdx) &&
                    transformToIndex.ContainsKey(cur.parent) &&
                    !springBoneIndices.Contains(curIdx) &&
                    !constraintTargetIndices.Contains(curIdx))
                {
                    cur = cur.parent;
                    continue;
                }
                break;
            }
            return cur;
        }

        private static ExportMeshRecord ExtractSkinnedMesh(
            SkinnedMeshRenderer smr,
            string partName,
            int sourceNodeIndex,
            bool defaultActive,
            Dictionary<Transform, int> transformToIndex,
            HashSet<int> springBoneIndices,
            HashSet<int> constraintTargetIndices,
            Func<int, Material, int> getOrAddMaterialForSubMesh)
        {
            Mesh shared = smr.sharedMesh;
            Mesh baked = new Mesh();
            try
            {
                // SkinnedMeshRenderer.BakeMesh(baked, useScale: true) outputs vertices in smr.transform's local space
                // (compensating for smr.transform.lossyScale), so pairing it with smr.transform.localToWorldMatrix
                // yields exact world-space vertices for both skinned outfits with scaled parent Transforms and
                // zero-bone BlendShape-only SkinnedMeshRenderers.
                Vector3 lossy = smr.transform.lossyScale;
                bool useScale = Mathf.Abs(lossy.x) > 1e-6f && Mathf.Abs(lossy.y) > 1e-6f && Mathf.Abs(lossy.z) > 1e-6f;
                smr.BakeMesh(baked, useScale);

                Vector3[] bakedVerts = baked.vertices;
                Vector3[] bakedNormals = baked.normals;
                if (bakedNormals == null || bakedNormals.Length != bakedVerts.Length)
                {
                    baked.RecalculateNormals();
                    bakedNormals = baked.normals;
                }

                Vector2[] uvs = shared.uv;
                BoneWeight[] boneWeights = shared.boneWeights;
                Transform[] smrBones = smr.bones;

                int[] boneRemap = new int[smrBones != null ? smrBones.Length : 0];
                for (int i = 0; i < boneRemap.Length; i++)
                {
                    Transform bt = ResolveEffectiveSkinBone(
                        smrBones[i],
                        transformToIndex,
                        springBoneIndices,
                        constraintTargetIndices);
                    boneRemap[i] = (bt != null && transformToIndex.TryGetValue(bt, out int idx)) ? idx : sourceNodeIndex;
                }

                Matrix4x4 toWorld = useScale
                    ? smr.transform.localToWorldMatrix
                    : Matrix4x4.TRS(smr.transform.position, smr.transform.rotation, Vector3.one);
                Quaternion rot = smr.transform.rotation;

                return BuildExpandedMeshRecord(
                    partName,
                    sourceNodeIndex,
                    defaultActive,
                    shared,
                    bakedVerts,
                    bakedNormals,
                    uvs,
                    boneWeights,
                    boneRemap,
                    toWorld,
                    rot,
                    smr.sharedMaterials,
                    getOrAddMaterialForSubMesh,
                    smr);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(baked);
            }
        }

        private static ExportMeshRecord ExtractStaticMesh(
            MeshRenderer mr,
            Mesh mesh,
            string partName,
            int sourceNodeIndex,
            bool defaultActive,
            Func<int, Material, int> getOrAddMaterialForSubMesh)
        {
            Vector3[] verts = mesh.vertices;
            Vector3[] normals = mesh.normals;
            if (normals == null || normals.Length != verts.Length)
            {
                normals = new Vector3[verts.Length];
                for (int i = 0; i < normals.Length; i++) normals[i] = Vector3.up;
            }

            Vector2[] uvs = mesh.uv;
            Matrix4x4 toWorld = mr.transform.localToWorldMatrix;
            Quaternion rot = mr.transform.rotation;

            return BuildExpandedMeshRecord(
                partName,
                sourceNodeIndex,
                defaultActive,
                mesh,
                verts,
                normals,
                uvs,
                null,
                null,
                toWorld,
                rot,
                mr.sharedMaterials,
                getOrAddMaterialForSubMesh,
                null);
        }

        private static ExportMeshRecord BuildExpandedMeshRecord(
            string partName,
            int sourceNodeIndex,
            bool defaultActive,
            Mesh sourceMesh,
            Vector3[] positions,
            Vector3[] normals,
            Vector2[] uvs,
            BoneWeight[] boneWeights,
            int[] boneRemap,
            Matrix4x4 toWorld,
            Quaternion normalRot,
            Material[] sharedMaterials,
            Func<int, Material, int> getOrAddMaterialForSubMesh,
            SkinnedMeshRenderer smr)
        {
            var rec = new ExportMeshRecord
            {
                Name = partName,
                SourceNodeIndex = sourceNodeIndex,
                DefaultActive = defaultActive
            };

            bool hasUvs = uvs != null && uvs.Length == positions.Length;
            bool hasWeights = boneWeights != null && boneWeights.Length == positions.Length && boneRemap != null && boneRemap.Length > 0;
            int subMeshCount = Math.Max(1, sourceMesh.subMeshCount);

            float det = toWorld.determinant;
            bool flipWinding = det < -1e-12f;
            Matrix4x4 normalMatrix = Mathf.Abs(det) > 1e-12f
                ? toWorld.inverse.transpose
                : Matrix4x4.Rotate(normalRot);

            Dictionary<int, List<int>> expandedBySrcVert = null;
            int blendShapeCount = smr != null ? sourceMesh.blendShapeCount : 0;
            if (blendShapeCount > 0)
                expandedBySrcVert = new Dictionary<int, List<int>>(positions.Length);

            for (int sm = 0; sm < subMeshCount; sm++)
            {
                int[] tris = sourceMesh.GetTriangles(sm);
                if (tris == null || tris.Length < 3) continue;

                Material mat = (sharedMaterials != null && sm < sharedMaterials.Length) ? sharedMaterials[sm] : null;
                // Skip submeshes with no assigned Material (e.g. VRChat AntiCulling / bounds-expander dummy meshes).
                if (mat == null) continue;

                int matIdx = getOrAddMaterialForSubMesh(sm, mat);
                if (matIdx < 0) continue;
                int startVert = rec.Vertices.Count;

                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    if ((uint)tris[t] >= (uint)positions.Length ||
                        (uint)tris[t + 1] >= (uint)positions.Length ||
                        (uint)tris[t + 2] >= (uint)positions.Length)
                    {
                        continue;
                    }

                    int i0 = tris[t];
                    int i1 = tris[t + (flipWinding ? 2 : 1)];
                    int i2 = tris[t + (flipWinding ? 1 : 2)];

                    Vector3 wp0 = toWorld.MultiplyPoint3x4(positions[i0]);
                    Vector3 wp1 = toWorld.MultiplyPoint3x4(positions[i1]);
                    Vector3 wp2 = toWorld.MultiplyPoint3x4(positions[i2]);

                    if (i0 == i1 || i1 == i2 || i2 == i0)
                        continue;

                    // Skip only truly collapsed/collinear zero-area triangles (e.g. zero-scale stubs or AntiCulling proxies).
                    // Compute cross product in double precision with a 1e-20 threshold (Area <= 5e-5 mm^2) so valid
                    // sub-millimeter facial/nose-tip pole triangles (which a single-precision 1e-12 squared-area guard in meters would drop) are NEVER dropped.
                    double e1x = (double)wp1.x - wp0.x, e1y = (double)wp1.y - wp0.y, e1z = (double)wp1.z - wp0.z;
                    double e2x = (double)wp2.x - wp0.x, e2y = (double)wp2.y - wp0.y, e2z = (double)wp2.z - wp0.z;
                    double cx = e1y * e2z - e1z * e2y;
                    double cy = e1z * e2x - e1x * e2z;
                    double cz = e1x * e2y - e1y * e2x;
                    if (cx * cx + cy * cy + cz * cz <= 1e-20)
                        continue;

                    int[] triIndices = { i0, i1, i2 };
                    Vector3[] triWorldPos = { wp0, wp1, wp2 };

                    for (int k = 0; k < 3; k++)
                    {
                        int vi = triIndices[k];
                        Vector3 wp = triWorldPos[k];
                        Vector3 wn = normalMatrix.MultiplyVector(normals[vi]);
                        if (wn.sqrMagnitude > 1e-8f) wn.Normalize();
                        else wn = Vector3.up;
                        Vector2 uv = hasUvs ? uvs[vi] : Vector2.zero;

                        int b0 = sourceNodeIndex, b1 = 0, b2 = 0, b3 = 0;
                        float w0 = 1f, w1 = 0f, w2 = 0f, w3 = 0f;
                        if (hasWeights)
                        {
                            BoneWeight bw = boneWeights[vi];
                            b0 = ((uint)bw.boneIndex0 < (uint)boneRemap.Length) ? boneRemap[bw.boneIndex0] : sourceNodeIndex;
                            b1 = ((uint)bw.boneIndex1 < (uint)boneRemap.Length) ? boneRemap[bw.boneIndex1] : 0;
                            b2 = ((uint)bw.boneIndex2 < (uint)boneRemap.Length) ? boneRemap[bw.boneIndex2] : 0;
                            b3 = ((uint)bw.boneIndex3 < (uint)boneRemap.Length) ? boneRemap[bw.boneIndex3] : 0;
                            w0 = bw.weight0;
                            w1 = bw.weight1;
                            w2 = bw.weight2;
                            w3 = bw.weight3;
                            float sum = w0 + w1 + w2 + w3;
                            if (sum <= 1e-5f) { b0 = sourceNodeIndex; w0 = 1f; w1 = w2 = w3 = 0f; }
                        }

                        int expIdx = rec.Vertices.Count;
                        rec.Vertices.Add(new ExportVertex
                        {
                            Pos = wp,
                            Normal = wn,
                            Uv = uv,
                            B0 = b0, B1 = b1, B2 = b2, B3 = b3,
                            W0 = w0, W1 = w1, W2 = w2, W3 = w3
                        });

                        if (expandedBySrcVert != null)
                        {
                            if (!expandedBySrcVert.TryGetValue(vi, out List<int> list))
                            {
                                list = new List<int>(4);
                                expandedBySrcVert[vi] = list;
                            }
                            list.Add(expIdx);
                        }
                    }
                }

                int count = rec.Vertices.Count - startVert;
                if (count > 0)
                {
                    rec.SubMeshes.Add(new ExportSubMesh
                    {
                        MaterialIndex = matIdx,
                        StartVertex = startVert,
                        VertexCount = count
                    });
                }
            }

            if (smr != null && blendShapeCount > 0 && expandedBySrcVert != null)
            {
                Vector3[] deltaVerts = new Vector3[positions.Length];
                Vector3[] deltaNormals = new Vector3[positions.Length];
                for (int bs = 0; bs < blendShapeCount; bs++)
                {
                    int frameCount = sourceMesh.GetBlendShapeFrameCount(bs);
                    if (frameCount <= 0) continue;

                    Array.Clear(deltaVerts, 0, deltaVerts.Length);
                    Array.Clear(deltaNormals, 0, deltaNormals.Length);
                    sourceMesh.GetBlendShapeFrameVertices(bs, frameCount - 1, deltaVerts, deltaNormals, null);

                    var ch = new ExportBlendShape
                    {
                        Name = sourceMesh.GetBlendShapeName(bs),
                        AppliedWeight = smr.GetBlendShapeWeight(bs)
                    };

                    for (int vi = 0; vi < deltaVerts.Length; vi++)
                    {
                        Vector3 d = deltaVerts[vi];
                        Vector3 dn = deltaNormals[vi];
                        if (d.sqrMagnitude < 1e-10f && dn.sqrMagnitude < 1e-10f) continue;
                        if (!expandedBySrcVert.TryGetValue(vi, out List<int> expList)) continue;

                        Vector3 wd = toWorld.MultiplyVector(d);
                        Vector3 wdn = normalMatrix.MultiplyVector(dn);
                        for (int j = 0; j < expList.Count; j++)
                        {
                            ch.VertexIndices.Add(expList[j]);
                            ch.PositionDeltas.Add(wd);
                            ch.NormalDeltas.Add(wdn);
                        }
                    }

                    if (ch.VertexIndices.Count > 0)
                        rec.BlendShapes.Add(ch);
                }
            }

            rec.BlendShapesPreBaked = smr != null;
            return rec;
        }

        private static Vector4 GetTexSt(Material mat, string texPropName)
        {
            if (mat == null) return new Vector4(1f, 1f, 0f, 0f);
            string stProp = texPropName + "_ST";
            if (mat.HasProperty(stProp))
                return mat.GetVector(stProp);
            if (mat.HasProperty(texPropName))
            {
                Vector2 sc = mat.GetTextureScale(texPropName);
                Vector2 of = mat.GetTextureOffset(texPropName);
                return new Vector4(sc.x, sc.y, of.x, of.y);
            }
            return new Vector4(1f, 1f, 0f, 0f);
        }

        private static readonly string[] SavedMainTexCandidates = new[]
        {
            "_MainTex", "_BaseMap", "_BaseColorMap", "_Albedo", "_MainTex_1st", "_ColorMap", "_DiffuseTex", "_Diffuse", "_Main"
        };

        private static readonly string[] SavedBaseColorCandidates = new[]
        {
            "_Color", "_BaseColor", "_LitColor"
        };

        private static bool IsMissingOrErrorShader(Material mat)
        {
            if (mat == null || mat.shader == null) return true;
            return string.Equals(mat.shader.name, "Hidden/InternalErrorShader", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsLikelyNonAlbedoTexProp(string propName)
        {
            if (string.IsNullOrEmpty(propName)) return true;
            string n = propName.ToLowerInvariant();
            return n.Contains("mask") || n.Contains("normal") || n.Contains("bump") || n.Contains("shadow") ||
                   n.Contains("shade") || n.Contains("emission") || n.Contains("emissive") || n.Contains("matcap") ||
                   n.Contains("rim") || n.Contains("outline") || n.Contains("noise") || n.Contains("ramp") ||
                   n.Contains("lut") || n.Contains("ao") || n.Contains("occlu") || n.Contains("rough") ||
                   n.Contains("metal") || n.Contains("spec") || n.Contains("smooth") || n.Contains("alpha") ||
                   n.Contains("clip") || n.Contains("cutout") || n.Contains("height") || n.Contains("parallax") ||
                   n.Contains("dissolve") || n.Contains("detail") || n.Contains("stencil") || n.Contains("sdf") ||
                   n.Contains("lightmap") || n.Contains("reflection") || n.Contains("cube") || n.Contains("glitter");
        }

        private static bool TryGetSavedMaterialTexture(
            Material mat,
            string[] candidateNames,
            bool allowFallbackScan,
            out Texture tex,
            out Vector4 st,
            out string matchedName)
        {
            tex = null;
            st = new Vector4(1f, 1f, 0f, 0f);
            matchedName = null;
            if (mat == null) return false;

            try
            {
                using (SerializedObject so = new SerializedObject(mat))
                {
                    SerializedProperty texEnvs = so.FindProperty("m_SavedProperties.m_TexEnvs");
                    if (texEnvs == null || !texEnvs.isArray) return false;

                    var entries = new List<KeyValuePair<string, SerializedProperty>>(texEnvs.arraySize);
                    for (int i = 0; i < texEnvs.arraySize; i++)
                    {
                        SerializedProperty entry = texEnvs.GetArrayElementAtIndex(i);
                        SerializedProperty first = entry.FindPropertyRelative("first");
                        SerializedProperty second = entry.FindPropertyRelative("second");
                        if (first != null && second != null)
                            entries.Add(new KeyValuePair<string, SerializedProperty>(first.stringValue ?? string.Empty, second));
                    }

                    if (candidateNames != null)
                    {
                        for (int c = 0; c < candidateNames.Length; c++)
                        {
                            string cand = candidateNames[c];
                            for (int i = 0; i < entries.Count; i++)
                            {
                                if (!string.Equals(entries[i].Key, cand, StringComparison.Ordinal)) continue;
                                SerializedProperty texProp = entries[i].Value.FindPropertyRelative("m_Texture");
                                Texture candidateTex = texProp != null ? texProp.objectReferenceValue as Texture : null;
                                if (candidateTex != null)
                                {
                                    tex = candidateTex;
                                    matchedName = cand;
                                    SerializedProperty scProp = entries[i].Value.FindPropertyRelative("m_Scale");
                                    SerializedProperty ofProp = entries[i].Value.FindPropertyRelative("m_Offset");
                                    Vector2 sc = scProp != null ? scProp.vector2Value : Vector2.one;
                                    Vector2 of = ofProp != null ? ofProp.vector2Value : Vector2.zero;
                                    if (Mathf.Abs(sc.x) < 1e-6f && Mathf.Abs(sc.y) < 1e-6f) sc = Vector2.one;
                                    st = new Vector4(sc.x, sc.y, of.x, of.y);
                                    return true;
                                }
                            }
                        }
                    }

                    if (allowFallbackScan)
                    {
                        for (int i = 0; i < entries.Count; i++)
                        {
                            if (IsLikelyNonAlbedoTexProp(entries[i].Key)) continue;
                            SerializedProperty texProp = entries[i].Value.FindPropertyRelative("m_Texture");
                            Texture candidateTex = texProp != null ? texProp.objectReferenceValue as Texture : null;
                            if (candidateTex != null)
                            {
                                tex = candidateTex;
                                matchedName = entries[i].Key;
                                SerializedProperty scProp = entries[i].Value.FindPropertyRelative("m_Scale");
                                SerializedProperty ofProp = entries[i].Value.FindPropertyRelative("m_Offset");
                                Vector2 sc = scProp != null ? scProp.vector2Value : Vector2.one;
                                Vector2 of = ofProp != null ? ofProp.vector2Value : Vector2.zero;
                                if (Mathf.Abs(sc.x) < 1e-6f && Mathf.Abs(sc.y) < 1e-6f) sc = Vector2.one;
                                st = new Vector4(sc.x, sc.y, of.x, of.y);
                                return true;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore SerializedObject errors on runtime-synthesized materials
            }

            return false;
        }

        private static bool TryGetSavedMaterialColorAny(Material mat, string[] candidateNames, out Color color)
        {
            color = Color.white;
            if (mat == null || candidateNames == null || candidateNames.Length == 0) return false;
            try
            {
                using (SerializedObject so = new SerializedObject(mat))
                {
                    SerializedProperty colorsProp = so.FindProperty("m_SavedProperties.m_Colors");
                    if (colorsProp == null || !colorsProp.isArray) return false;

                    for (int c = 0; c < candidateNames.Length; c++)
                    {
                        string targetName = candidateNames[c];
                        for (int i = 0; i < colorsProp.arraySize; i++)
                        {
                            SerializedProperty entry = colorsProp.GetArrayElementAtIndex(i);
                            SerializedProperty first = entry.FindPropertyRelative("first");
                            if (first == null || !string.Equals(first.stringValue, targetName, StringComparison.Ordinal))
                                continue;

                            SerializedProperty second = entry.FindPropertyRelative("second");
                            if (second == null) continue;

                            Color val = second.colorValue;
                            // Skip uninitialized all-zero / dead alpha==0 color slots
                            if (val.a <= 0.001f) continue;

                            color = val;
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool TryGetSavedMaterialFloat(Material mat, string propName, out float value)
        {
            value = 0f;
            if (mat == null || string.IsNullOrEmpty(propName)) return false;
            try
            {
                using (SerializedObject so = new SerializedObject(mat))
                {
                    SerializedProperty floatsProp = so.FindProperty("m_SavedProperties.m_Floats");
                    if (floatsProp == null || !floatsProp.isArray) return false;
                    for (int i = 0; i < floatsProp.arraySize; i++)
                    {
                        SerializedProperty entry = floatsProp.GetArrayElementAtIndex(i);
                        SerializedProperty first = entry.FindPropertyRelative("first");
                        if (first != null && string.Equals(first.stringValue, propName, StringComparison.Ordinal))
                        {
                            SerializedProperty second = entry.FindPropertyRelative("second");
                            if (second != null)
                            {
                                value = second.floatValue;
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static byte[] BakeMaterialToPng(
            Material mat,
            ref Color baseColor,
            out string resolvedAlphaMode,
            out float resolvedAlphaCutoff,
            bool ignoreAlphaAndClippingMasks = false)
        {
            resolvedAlphaCutoff = GetAlphaCutoff(mat);
            if (mat == null)
            {
                resolvedAlphaMode = "Opaque";
                baseColor = Color.white;
                return null;
            }

            bool missingShader = IsMissingOrErrorShader(mat);
            string mainProp = null;
            Texture mainTex = null;
            Vector4 mainSt = new Vector4(1f, 1f, 0f, 0f);

            if (!missingShader)
            {
                if (mat.HasProperty("_MainTex")) { mainTex = mat.GetTexture("_MainTex"); mainProp = "_MainTex"; }
                if (mainTex == null && mat.HasProperty("_BaseMap")) { mainTex = mat.GetTexture("_BaseMap"); mainProp = "_BaseMap"; }
                if (mainTex == null && mat.HasProperty("_BaseColorMap")) { mainTex = mat.GetTexture("_BaseColorMap"); mainProp = "_BaseColorMap"; }
                if (mainTex == null && mat.HasProperty("_Albedo")) { mainTex = mat.GetTexture("_Albedo"); mainProp = "_Albedo"; }
                if (mainTex == null && mat.HasProperty("_MainTex_1st")) { mainTex = mat.GetTexture("_MainTex_1st"); mainProp = "_MainTex_1st"; }
                if (mainTex == null && mat.HasProperty("_ColorMap")) { mainTex = mat.GetTexture("_ColorMap"); mainProp = "_ColorMap"; }
                if (mainTex == null && mat.HasProperty("_Main")) { mainTex = mat.GetTexture("_Main"); mainProp = "_Main"; }
                if (mainProp != null) mainSt = GetTexSt(mat, mainProp);
            }

            if (mainTex == null)
            {
                if (TryGetSavedMaterialTexture(mat, SavedMainTexCandidates, allowFallbackScan: missingShader, out Texture savedTex, out Vector4 savedSt, out string savedProp))
                {
                    mainTex = savedTex;
                    mainSt = savedSt;
                    mainProp = savedProp;
                    if (missingShader)
                    {
                        Debug.Log("[ManikinBridge] Recovered saved texture '" + mainTex.name + "' (" + savedProp + ") for missing-shader material '" + mat.name + "'.");
                    }
                }
            }

            if (missingShader)
            {
                baseColor = TryGetSavedMaterialColorAny(mat, SavedBaseColorCandidates, out Color savedCol)
                    ? savedCol
                    : Color.white;
            }

            bool forceTranslucentSpecial;
            ResolveSpecialMaterialBaseColor(mat, mainTex, ref baseColor, out forceTranslucentSpecial);

            Vector4 defaultHsvg = new Vector4(0f, 1f, 1f, 1f);
            Vector4 mainHsvg = (!missingShader && mat.HasProperty("_MainTexHSVG")) ? mat.GetVector("_MainTexHSVG") : defaultHsvg;
            float mainGradStrength = (!missingShader && mat.HasProperty("_MainGradationStrength")) ? mat.GetFloat("_MainGradationStrength") : 0f;
            Texture mainGradTex = (!missingShader && mat.HasProperty("_MainGradationTex")) ? mat.GetTexture("_MainGradationTex") : null;
            Texture mainColorAdjustMask = (!missingShader && mat.HasProperty("_MainColorAdjustMask")) ? mat.GetTexture("_MainColorAdjustMask") : null;
            Vector4 mainColorAdjustMaskSt = mainColorAdjustMask != null ? GetTexSt(mat, "_MainColorAdjustMask") : new Vector4(1f, 1f, 0f, 0f);

            bool has2nd = mat.HasProperty("_UseMain2ndTex") && mat.GetFloat("_UseMain2ndTex") >= 0.5f;
            Texture tex2nd = (has2nd && mat.HasProperty("_Main2ndTex")) ? mat.GetTexture("_Main2ndTex") : null;
            Texture mask2nd = (has2nd && mat.HasProperty("_Main2ndBlendMask")) ? mat.GetTexture("_Main2ndBlendMask") : null;
            Color col2nd = (has2nd && mat.HasProperty("_Color2nd")) ? mat.GetColor("_Color2nd") : Color.white;
            int mode2nd = (has2nd && mat.HasProperty("_Main2ndTexBlendMode")) ? Mathf.RoundToInt(mat.GetFloat("_Main2ndTexBlendMode")) : 0;
            Vector4 st2nd = has2nd ? GetTexSt(mat, "_Main2ndTex") : new Vector4(1f, 1f, 0f, 0f);
            bool decal2nd = has2nd && mat.HasProperty("_Main2ndTexIsDecal") && mat.GetFloat("_Main2ndTexIsDecal") >= 0.5f;
            Vector4 hsvg2nd = (has2nd && mat.HasProperty("_Main2ndTexHSVG")) ? mat.GetVector("_Main2ndTexHSVG") : defaultHsvg;

            bool has3rd = mat.HasProperty("_UseMain3rdTex") && mat.GetFloat("_UseMain3rdTex") >= 0.5f;
            Texture tex3rd = (has3rd && mat.HasProperty("_Main3rdTex")) ? mat.GetTexture("_Main3rdTex") : null;
            Texture mask3rd = (has3rd && mat.HasProperty("_Main3rdBlendMask")) ? mat.GetTexture("_Main3rdBlendMask") : null;
            Color col3rd = (has3rd && mat.HasProperty("_Color3rd")) ? mat.GetColor("_Color3rd") : Color.white;
            int mode3rd = (has3rd && mat.HasProperty("_Main3rdTexBlendMode")) ? Mathf.RoundToInt(mat.GetFloat("_Main3rdTexBlendMode")) : 0;
            Vector4 st3rd = has3rd ? GetTexSt(mat, "_Main3rdTex") : new Vector4(1f, 1f, 0f, 0f);
            bool decal3rd = has3rd && mat.HasProperty("_Main3rdTexIsDecal") && mat.GetFloat("_Main3rdTexIsDecal") >= 0.5f;
            Vector4 hsvg3rd = (has3rd && mat.HasProperty("_Main3rdTexHSVG")) ? mat.GetVector("_Main3rdTexHSVG") : defaultHsvg;

            // lilToon _AlphaMask
            int alphaMaskMode = mat.HasProperty("_AlphaMaskMode") ? Mathf.RoundToInt(mat.GetFloat("_AlphaMaskMode")) : 0;
            Texture alphaMaskTex = mat.HasProperty("_AlphaMask") ? mat.GetTexture("_AlphaMask") : null;
            if (alphaMaskTex != null && !mat.HasProperty("_AlphaMaskMode"))
                alphaMaskMode = 2; // Multiply fallback if _AlphaMask exists without _AlphaMaskMode
            float alphaMaskScale = mat.HasProperty("_AlphaMaskScale") ? mat.GetFloat("_AlphaMaskScale") : 1f;
            float alphaMaskValue = mat.HasProperty("_AlphaMaskValue") ? mat.GetFloat("_AlphaMaskValue") : 0f;
            bool alphaMaskInvert = mat.HasProperty("_AlphaMaskInvert") && mat.GetFloat("_AlphaMaskInvert") >= 0.5f;
            Vector4 alphaMaskSt = GetTexSt(mat, "_AlphaMask");

            // Poiyomi / Standard _ClippingMask
            Texture clippingMaskTex = mat.HasProperty("_ClippingMask") ? mat.GetTexture("_ClippingMask") : null;
            Vector4 clippingMaskSt = GetTexSt(mat, "_ClippingMask");
            bool clippingMaskInvert = mat.HasProperty("_Inverse_Clipping") && mat.GetFloat("_Inverse_Clipping") >= 0.5f;

            // Recover saved _AlphaMask / _ClippingMask when shader is missing or variant hides the property
            if (alphaMaskTex == null && TryGetSavedMaterialTexture(mat, new[] { "_AlphaMask" }, allowFallbackScan: false, out Texture savedAm, out Vector4 savedAmSt, out _))
            {
                if (!mat.HasProperty("_AlphaMaskMode") || alphaMaskMode > 0)
                {
                    alphaMaskTex = savedAm;
                    alphaMaskSt = savedAmSt;
                    if (!mat.HasProperty("_AlphaMaskMode"))
                        alphaMaskMode = 2;
                }
            }
            if (clippingMaskTex == null && TryGetSavedMaterialTexture(mat, new[] { "_ClippingMask" }, allowFallbackScan: false, out Texture savedCm, out Vector4 savedCmSt, out _))
            {
                clippingMaskTex = savedCm;
                clippingMaskSt = savedCmSt;
            }

            Texture sizeRef = mainTex ?? (alphaMaskMode > 0 ? alphaMaskTex : null) ?? clippingMaskTex ?? tex2nd ?? tex3rd;
            if (sizeRef == null)
            {
                resolvedAlphaMode = ResolveAlphaMode(mat, null, baseColor, forceTranslucentSpecial, ref resolvedAlphaCutoff);
                if (string.Equals(resolvedAlphaMode, "Opaque", StringComparison.OrdinalIgnoreCase))
                    baseColor.a = 1f;
                return null;
            }

            int width = Mathf.Clamp(sizeRef.width, 4, 2048);
            int height = Mathf.Clamp(sizeRef.height, 4, 2048);

            Texture2D output = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
            try
            {
                Color[] pixels = null;
                bool bakedOnGpu = false;

                // 1. Prefer lilToon's native GPU baker (Hidden/ltsother_baker) when running with a real GPU device
                //    so _MainTexHSVG, _MainGradationTex, _MainColorAdjustMask, _Color, and Main2nd/Main3rd decal/blend
                //    layers bake identically to Unity/VRChat runtime rendering.
                bool canUseLilGpuBaker = !missingShader &&
                                         IsLilToonMaterial(mat) &&
                                         IsDefaultHsvg(hsvg2nd) &&
                                         IsDefaultHsvg(hsvg3rd);
                if (canUseLilGpuBaker)
                {
                    bakedOnGpu = TryBakeLilToonMainOnGpu(
                        mat,
                        mainTex,
                        mainSt,
                        baseColor,
                        mainHsvg,
                        mainGradStrength,
                        mainGradTex,
                        mainColorAdjustMask,
                        has2nd,
                        tex2nd,
                        mask2nd,
                        col2nd,
                        has3rd,
                        tex3rd,
                        mask3rd,
                        col3rd,
                        width,
                        height,
                        ignoreAlphaAndClippingMasks,
                        out pixels);
                }

                // 2. CPU fallback (for -nographics, non-lilToon shaders, or when Hidden/ltsother_baker is unavailable)
                if (!bakedOnGpu)
                {
                    bool linearProject = QualitySettings.activeColorSpace == ColorSpace.Linear;
                    if (mainTex != null)
                    {
                        Texture2D mainReadable = ReadTextureViaRenderTexture(mainTex, width, height);
                        try
                        {
                            Color[] srcPixels = mainReadable.GetPixels();
                            pixels = IsIdentitySt(mainSt)
                                ? srcPixels
                                : ResampleWithSt(srcPixels, width, height, mainSt, clampEdge: false);
                        }
                        finally
                        {
                            UnityEngine.Object.DestroyImmediate(mainReadable);
                        }

                        if (!IsDefaultHsvg(mainHsvg))
                        {
                            ApplyLilToonToneCorrectionCpu(pixels, width, height, mainHsvg, mainColorAdjustMask, mainColorAdjustMaskSt, linearProject);
                        }
                        else if (!missingShader && !IsLilToonMaterial(mat) && TryResolvePoiyomiHueShift(mat, out Vector4 poiHsvg))
                        {
                            ApplyLilToonToneCorrectionCpu(pixels, width, height, poiHsvg, null, new Vector4(1f, 1f, 0f, 0f), linearProject);
                        }

                        bool hasBaseTint = Mathf.Abs(baseColor.r - 1f) > 1e-3f ||
                                           Mathf.Abs(baseColor.g - 1f) > 1e-3f ||
                                           Mathf.Abs(baseColor.b - 1f) > 1e-3f ||
                                           Mathf.Abs(baseColor.a - 1f) > 1e-3f;
                        if (hasBaseTint)
                        {
                            for (int i = 0; i < pixels.Length; i++)
                            {
                                pixels[i].r *= baseColor.r;
                                pixels[i].g *= baseColor.g;
                                pixels[i].b *= baseColor.b;
                                pixels[i].a *= baseColor.a;
                            }
                        }
                    }
                    else
                    {
                        pixels = new Color[width * height];
                        for (int i = 0; i < pixels.Length; i++)
                            pixels[i] = baseColor;
                    }

                    if (tex2nd != null)
                        CompositeLayer(pixels, width, height, tex2nd, mask2nd, col2nd, mode2nd, st2nd, decal2nd, hsvg2nd, linearProject);
                    if (tex3rd != null)
                        CompositeLayer(pixels, width, height, tex3rd, mask3rd, col3rd, mode3rd, st3rd, decal3rd, hsvg3rd, linearProject);
                }

                if (!ignoreAlphaAndClippingMasks && alphaMaskMode > 0 && alphaMaskTex != null)
                {
                    ApplyAlphaMask(pixels, width, height, alphaMaskTex, alphaMaskSt, alphaMaskMode, alphaMaskScale, alphaMaskValue, alphaMaskInvert);
                }

                if (!ignoreAlphaAndClippingMasks && clippingMaskTex != null)
                {
                    ApplyAlphaMask(pixels, width, height, clippingMaskTex, clippingMaskSt, mode: 2, scale: 1f, value: 0f, invert: clippingMaskInvert);
                }

                resolvedAlphaMode = ignoreAlphaAndClippingMasks
                    ? "Opaque"
                    : ResolveAlphaMode(mat, pixels, baseColor, forceTranslucentSpecial, ref resolvedAlphaCutoff);

                // For genuinely opaque materials, strip unused UV-gutter alpha so downstream encoders
                // use crisp DXT1 and never misclassify opaque outfits/hair as $alphatest.
                if (string.Equals(resolvedAlphaMode, "Opaque", StringComparison.OrdinalIgnoreCase))
                {
                    for (int i = 0; i < pixels.Length; i++)
                        pixels[i].a = 1f;
                }
                else
                {
                    // Alpha Bleed / Padding (4 passes): dilate neighboring opaque RGB into transparent
                    // cutout pixels (alpha <= cutoff) so mipmap downsampling and DXT5 never bleed black fringes.
                    float bleedThreshold = string.Equals(resolvedAlphaMode, "Cutout", StringComparison.OrdinalIgnoreCase)
                        ? Mathf.Clamp(resolvedAlphaCutoff, 0.02f, 0.95f)
                        : 0.02f;
                    BleedCutoutTransparentRgb(pixels, width, height, bleedThreshold, passes: 4);
                }

                // BaseColor RGB and Alpha have already been baked into the output PNG pixels;
                // emit neutral white so downstream VMT/VTF and D3D11 never double-multiply BaseColor * tex.
                baseColor = Color.white;

                output.SetPixels(pixels);
                output.Apply(false, false);
                return output.EncodeToPNG();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(output);
            }
        }

        private static bool IsIdentitySt(Vector4 st)
        {
            return Mathf.Abs(st.x - 1f) < 1e-4f &&
                   Mathf.Abs(st.y - 1f) < 1e-4f &&
                   Mathf.Abs(st.z) < 1e-4f &&
                   Mathf.Abs(st.w) < 1e-4f;
        }

        private static Color[] ResampleWithSt(Color[] src, int width, int height, Vector4 st, bool clampEdge)
        {
            Color[] dst = new Color[width * height];
            for (int y = 0; y < height; y++)
            {
                float v = (y + 0.5f) / height;
                float tv = v * st.y + st.w;
                for (int x = 0; x < width; x++)
                {
                    float u = (x + 0.5f) / width;
                    float tu = u * st.x + st.z;
                    if (clampEdge && (tu < 0f || tu > 1f || tv < 0f || tv > 1f))
                    {
                        dst[y * width + x] = new Color(0f, 0f, 0f, 0f);
                        continue;
                    }
                    dst[y * width + x] = SampleBilinear(src, width, height, tu, tv, clampEdge);
                }
            }
            return dst;
        }

        private static Color SampleBilinear(Color[] src, int width, int height, float u, float v, bool clampEdge)
        {
            if (clampEdge)
            {
                u = Mathf.Clamp01(u);
                v = Mathf.Clamp01(v);
            }
            else
            {
                u = u - Mathf.Floor(u);
                v = v - Mathf.Floor(v);
            }

            float fx = u * width - 0.5f;
            float fy = v * height - 0.5f;
            int x0 = Mathf.FloorToInt(fx);
            int y0 = Mathf.FloorToInt(fy);
            float tx = fx - x0;
            float ty = fy - y0;
            int x1 = x0 + 1;
            int y1 = y0 + 1;

            if (clampEdge)
            {
                x0 = Mathf.Clamp(x0, 0, width - 1);
                x1 = Mathf.Clamp(x1, 0, width - 1);
                y0 = Mathf.Clamp(y0, 0, height - 1);
                y1 = Mathf.Clamp(y1, 0, height - 1);
            }
            else
            {
                x0 = ((x0 % width) + width) % width;
                x1 = ((x1 % width) + width) % width;
                y0 = ((y0 % height) + height) % height;
                y1 = ((y1 % height) + height) % height;
            }

            Color c00 = src[y0 * width + x0];
            Color c10 = src[y0 * width + x1];
            Color c01 = src[y1 * width + x0];
            Color c11 = src[y1 * width + x1];
            Color top = Color.Lerp(c00, c10, tx);
            Color bot = Color.Lerp(c01, c11, tx);
            return Color.Lerp(top, bot, ty);
        }

        private static void ApplyAlphaMask(
            Color[] pixels,
            int width,
            int height,
            Texture maskTex,
            Vector4 maskSt,
            int mode,
            float scale,
            float value,
            bool invert)
        {
            Texture2D maskReadable = ReadTextureViaRenderTexture(maskTex, width, height);
            try
            {
                Color[] maskPixels = maskReadable.GetPixels();
                if (!IsIdentitySt(maskSt))
                    maskPixels = ResampleWithSt(maskPixels, width, height, maskSt, clampEdge: false);

                int count = Mathf.Min(pixels.Length, maskPixels.Length);
                bool useAlphaChannel = false;
                if (count > 0)
                {
                    float minR = 1f, maxR = 0f, minA = 1f;
                    int step = count > 16384 ? (count / 16384) : 1;
                    for (int i = 0; i < count; i += step)
                    {
                        float r = maskPixels[i].r;
                        float aVal = maskPixels[i].a;
                        if (r < minR) minR = r;
                        if (r > maxR) maxR = r;
                        if (aVal < minA) minA = aVal;
                    }
                    // Alpha8 or alpha-only masks blit with R==1 constant and real mask in A
                    if (minR > 0.99f && (maxR - minR) < 0.01f && minA < 0.95f)
                        useAlphaChannel = true;
                }

                for (int i = 0; i < count; i++)
                {
                    float m = useAlphaChannel ? maskPixels[i].a : maskPixels[i].r;
                    float am = Mathf.Clamp01(m * scale + value);
                    if (invert) am = 1f - am;

                    float a = pixels[i].a;
                    switch (mode)
                    {
                        case 1: // Replace
                            pixels[i].a = am;
                            break;
                        case 2: // Multiply
                            pixels[i].a = Mathf.Clamp01(a * am);
                            break;
                        case 3: // Add
                            pixels[i].a = Mathf.Clamp01(a + am);
                            break;
                        case 4: // Sub
                            pixels[i].a = Mathf.Clamp01(a - am);
                            break;
                    }
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(maskReadable);
            }
        }

        private static void BleedCutoutTransparentRgb(Color[] pixels, int width, int height, float alphaThreshold, int passes)
        {
            if (pixels == null || pixels.Length < width * height || width <= 0 || height <= 0 || passes <= 0)
                return;

            int count = width * height;
            bool[] valid = new bool[count];
            int validCount = 0;
            for (int i = 0; i < count; i++)
            {
                if (pixels[i].a > alphaThreshold)
                {
                    valid[i] = true;
                    validCount++;
                }
            }
            if (validCount == 0 || validCount == count)
                return;

            Color[] next = new Color[count];
            bool[] nextValid = new bool[count];
            for (int pass = 0; pass < passes; pass++)
            {
                Array.Copy(pixels, next, count);
                Array.Copy(valid, nextValid, count);
                bool changed = false;

                for (int y = 0; y < height; y++)
                {
                    int row = y * width;
                    int yMin = y > 0 ? y - 1 : 0;
                    int yMax = y + 1 < height ? y + 1 : height - 1;
                    for (int x = 0; x < width; x++)
                    {
                        int idx = row + x;
                        if (valid[idx])
                            continue;

                        int xMin = x > 0 ? x - 1 : 0;
                        int xMax = x + 1 < width ? x + 1 : width - 1;
                        float sumR = 0f, sumG = 0f, sumB = 0f, sumW = 0f;

                        for (int ny = yMin; ny <= yMax; ny++)
                        {
                            int nRow = ny * width;
                            for (int nx = xMin; nx <= xMax; nx++)
                            {
                                int nIdx = nRow + nx;
                                if (!valid[nIdx]) continue;
                                Color nc = pixels[nIdx];
                                float w = nc.a > alphaThreshold ? nc.a : 0.5f;
                                sumR += nc.r * w;
                                sumG += nc.g * w;
                                sumB += nc.b * w;
                                sumW += w;
                            }
                        }

                        if (sumW > 1e-5f)
                        {
                            next[idx] = new Color(sumR / sumW, sumG / sumW, sumB / sumW, pixels[idx].a);
                            nextValid[idx] = true;
                            changed = true;
                        }
                    }
                }

                Array.Copy(next, pixels, count);
                Array.Copy(nextValid, valid, count);
                if (!changed)
                    break;
            }
        }

        private static bool IsLilToonMaterial(Material mat)
        {
            if (mat == null || mat.shader == null) return false;
            string shaderName = mat.shader.name ?? "";
            bool hasLilHsvg = mat.HasProperty("_MainTexHSVG");
            if (!hasLilHsvg) return false;
            return shaderName.IndexOf("lilToon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   shaderName.IndexOf("lts", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   mat.HasProperty("_MainGradationStrength") ||
                   mat.HasProperty("_MainColorAdjustMask");
        }

        private static bool IsDefaultHsvg(Vector4 hsvg)
        {
            return Mathf.Abs(hsvg.x) < 1e-4f &&
                   Mathf.Abs(hsvg.y - 1f) < 1e-4f &&
                   Mathf.Abs(hsvg.z - 1f) < 1e-4f &&
                   Mathf.Abs(hsvg.w - 1f) < 1e-4f;
        }

        private static bool TryResolvePoiyomiHueShift(Material mat, out Vector4 hsvg)
        {
            hsvg = new Vector4(0f, 1f, 1f, 1f);
            if (mat == null) return false;

            bool hueEnabled =
                (mat.HasProperty("_MainHueShiftToggle") && mat.GetFloat("_MainHueShiftToggle") >= 0.5f) ||
                (mat.HasProperty("_ColorAdjustToggle") && mat.GetFloat("_ColorAdjustToggle") >= 0.5f) ||
                (mat.HasProperty("_MainColorAdjustToggle") && mat.GetFloat("_MainColorAdjustToggle") >= 0.5f);
            if (!hueEnabled) return false;

            float hue = 0f;
            if (mat.HasProperty("_MainHueShift"))
                hue = mat.GetFloat("_MainHueShift");
            else if (mat.HasProperty("_ColorAdjustHue"))
                hue = mat.GetFloat("_ColorAdjustHue");

            if (Mathf.Abs(hue) < 1e-4f)
                return false;

            hsvg = new Vector4(hue, 1f, 1f, 1f);
            return true;
        }

        private static bool TryBakeLilToonMainOnGpu(
            Material srcMat,
            Texture mainTex,
            Vector4 mainSt,
            Color baseColor,
            Vector4 mainHsvg,
            float mainGradStrength,
            Texture mainGradTex,
            Texture mainColorAdjustMask,
            bool has2nd,
            Texture tex2nd,
            Texture mask2nd,
            Color col2nd,
            bool has3rd,
            Texture tex3rd,
            Texture mask3rd,
            Color col3rd,
            int width,
            int height,
            bool ignoreAlphaAndClippingMasks,
            out Color[] pixels)
        {
            pixels = null;
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                return false;

            Shader bakerShader = Shader.Find("Hidden/ltsother_baker");
            if (bakerShader == null || !bakerShader.isSupported)
                return false;

            Material bakerMat = null;
            RenderTexture stRt = null;
            RenderTexture dstRt = null;
            Texture2D readback = null;
            RenderTexture prevActive = RenderTexture.active;
            bool prevSrgbWrite = GL.sRGBWrite;

            try
            {
                bakerMat = new Material(bakerShader);
                // Strictly disable alternate baker modes so pass 0 runs the exact Main + ToneCorrection + Main2nd/3rd path
                bakerMat.DisableKeyword("_TRIMASK");
                bakerMat.DisableKeyword("_ALPHAMASK");
                bakerMat.DisableKeyword("_NORMAL_DXGL");
                bakerMat.DisableKeyword("_TEXTURE_PACKING");
                bakerMat.DisableKeyword("_LUT3D_TO_2D");

                if (ignoreAlphaAndClippingMasks)
                {
                    if (bakerMat.HasProperty("_AlphaMaskMode")) bakerMat.SetFloat("_AlphaMaskMode", 0f);
                    if (bakerMat.HasProperty("_AlphaMask")) bakerMat.SetTexture("_AlphaMask", null);
                }

                bool linearProject = QualitySettings.activeColorSpace == ColorSpace.Linear;
                RenderTextureReadWrite srgbRw = linearProject ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Default;

                Texture effectiveMain = mainTex != null ? mainTex : Texture2D.whiteTexture;
                if (mainTex != null && !IsIdentitySt(mainSt))
                {
                    stRt = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, srgbRw);
                    if (linearProject) GL.sRGBWrite = true;
                    Graphics.Blit(mainTex, stRt, new Vector2(mainSt.x, mainSt.y), new Vector2(mainSt.z, mainSt.w));
                    effectiveMain = stRt;
                }

                bakerMat.SetTexture("_MainTex", effectiveMain);
                bakerMat.SetColor("_Color", baseColor);
                bakerMat.SetVector("_MainTex_ScrollRotate", Vector4.zero);
                bakerMat.SetVector("_MainTexHSVG", mainHsvg);
                bakerMat.SetFloat("_MainGradationStrength", mainGradStrength);
                bakerMat.SetTexture("_MainGradationTex", mainGradTex != null ? mainGradTex : Texture2D.whiteTexture);
                bakerMat.SetTexture("_MainColorAdjustMask", mainColorAdjustMask != null ? mainColorAdjustMask : Texture2D.whiteTexture);

                // Mirror official lilEditorTextureBaker: Hidden/ltsother_baker declares several decal/layer
                // uniforms (e.g. _Main2ndTexDecalAnimation, _Main2ndTexDecalSubParam, _Main2ndTexAlphaMode,
                // _Main2ndTex_ScrollRotate) only in its HLSL CBUFFER, NOT in ShaderLab Properties {}.
                // Never gate bakerMat SetFloat/SetVector calls on bakerMat.HasProperty(...), otherwise
                // DecalAnimation stays (0,0,0,0) and lilCalcAtlasAnimationAtAnimTime evaluates 0/0 = NaN.
                if (has2nd)
                {
                    bakerMat.SetFloat("_UseMain2ndTex", 1f);
                    bakerMat.SetColor("_Color2nd", col2nd);
                    bakerMat.SetTexture("_Main2ndTex", tex2nd != null ? tex2nd : Texture2D.whiteTexture);
                    bakerMat.SetTexture("_Main2ndBlendMask", mask2nd != null ? mask2nd : Texture2D.whiteTexture);
                    CopyMaterialScaleOffset(srcMat, bakerMat, "_Main2ndTex");
                    CopyMaterialScaleOffset(srcMat, bakerMat, "_Main2ndBlendMask");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main2ndTexAngle");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main2ndTexIsDecal");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main2ndTexIsLeftOnly");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main2ndTexIsRightOnly");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main2ndTexShouldCopy");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main2ndTexShouldFlipMirror");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main2ndTexShouldFlipCopy");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main2ndTexIsMSDF");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main2ndTexBlendMode");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main2ndTexAlphaMode");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main2ndTex_Cull");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main2ndTexUVMode");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main2ndTexIsPolar");
                    bakerMat.SetVector("_Main2ndTexDecalAnimation", ReadSanitizedDecalAnimation(srcMat, "_Main2ndTexDecalAnimation"));
                    bakerMat.SetVector("_Main2ndTexDecalSubParam", ReadSanitizedDecalSubParam(srcMat, "_Main2ndTexDecalSubParam"));
                    bakerMat.SetVector("_Main2ndTex_ScrollRotate", Vector4.zero);
                }
                else
                {
                    bakerMat.SetFloat("_UseMain2ndTex", 0f);
                }

                if (has3rd)
                {
                    bakerMat.SetFloat("_UseMain3rdTex", 1f);
                    bakerMat.SetColor("_Color3rd", col3rd);
                    bakerMat.SetTexture("_Main3rdTex", tex3rd != null ? tex3rd : Texture2D.whiteTexture);
                    bakerMat.SetTexture("_Main3rdBlendMask", mask3rd != null ? mask3rd : Texture2D.whiteTexture);
                    CopyMaterialScaleOffset(srcMat, bakerMat, "_Main3rdTex");
                    CopyMaterialScaleOffset(srcMat, bakerMat, "_Main3rdBlendMask");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main3rdTexAngle");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main3rdTexIsDecal");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main3rdTexIsLeftOnly");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main3rdTexIsRightOnly");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main3rdTexShouldCopy");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main3rdTexShouldFlipMirror");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main3rdTexShouldFlipCopy");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main3rdTexIsMSDF");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main3rdTexBlendMode");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main3rdTexAlphaMode");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main3rdTex_Cull");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main3rdTexUVMode");
                    CopyMaterialFloatIfPresent(srcMat, bakerMat, "_Main3rdTexIsPolar");
                    bakerMat.SetVector("_Main3rdTexDecalAnimation", ReadSanitizedDecalAnimation(srcMat, "_Main3rdTexDecalAnimation"));
                    bakerMat.SetVector("_Main3rdTexDecalSubParam", ReadSanitizedDecalSubParam(srcMat, "_Main3rdTexDecalSubParam"));
                    bakerMat.SetVector("_Main3rdTex_ScrollRotate", Vector4.zero);
                }
                else
                {
                    bakerMat.SetFloat("_UseMain3rdTex", 0f);
                }

                dstRt = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, srgbRw);
                if (linearProject) GL.sRGBWrite = true;
                Graphics.Blit(effectiveMain, dstRt, bakerMat, 0);

                RenderTexture.active = dstRt;
                readback = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
                readback.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                readback.Apply(false, false);
                pixels = readback.GetPixels();
                return pixels != null && pixels.Length == width * height;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[ManikinBridge] Hidden/ltsother_baker GPU bake fallback to CPU for '" +
                                 (srcMat != null ? srcMat.name : "null") + "': " + FormatExceptionSummary(ex));
                pixels = null;
                return false;
            }
            finally
            {
                GL.sRGBWrite = prevSrgbWrite;
                RenderTexture.active = prevActive;
                if (dstRt != null) RenderTexture.ReleaseTemporary(dstRt);
                if (stRt != null) RenderTexture.ReleaseTemporary(stRt);
                if (readback != null) UnityEngine.Object.DestroyImmediate(readback);
                if (bakerMat != null) UnityEngine.Object.DestroyImmediate(bakerMat);
            }
        }

        private static bool IsNonSurfaceOverlayFilterMaterial(Material mat)
        {
            if (mat == null) return true;
            int rq = mat.renderQueue;
            if (rq < 3000) return false;

            bool hasPrimarySurfaceTex = false;
            for (int i = 0; i < SavedMainTexCandidates.Length; i++)
            {
                string prop = SavedMainTexCandidates[i];
                if (mat.HasProperty(prop) && mat.GetTexture(prop) != null)
                {
                    hasPrimarySurfaceTex = true;
                    break;
                }
            }

            // Textureless Overlay-queue (renderQueue >= 4000) materials are camera/screen-space
            // post-process filters (e.g., VR headset darkness spheres, vignette domes, GrabPass fades),
            // never physical avatar surface geometry.
            if (rq >= 4000 && !hasPrimarySurfaceTex)
                return true;

            // Also exclude textureless GrabPass screen-filter shaders in Transparent/Overlay queues (>= 3000).
            if (!hasPrimarySurfaceTex && mat.shader != null)
            {
                int passCount = mat.passCount;
                for (int p = 0; p < passCount; p++)
                {
                    string passName = mat.GetPassName(p);
                    if (!string.IsNullOrEmpty(passName) &&
                        string.Equals(passName, "GRABPASS", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static Vector4 ReadSanitizedDecalAnimation(Material src, string propName)
        {
            Vector4 v = (src != null && src.HasProperty(propName))
                ? src.GetVector(propName)
                : new Vector4(1f, 1f, 1f, 30f);
            if (v.x <= 0f) v.x = 1f;
            if (v.y <= 0f) v.y = 1f;
            if (v.z <= 0f) v.z = 1f;
            if (v.w <= 0f) v.w = 30f;
            return v;
        }

        private static Vector4 ReadSanitizedDecalSubParam(Material src, string propName)
        {
            Vector4 v = (src != null && src.HasProperty(propName))
                ? src.GetVector(propName)
                : new Vector4(1f, 1f, 0f, 1f);
            if (v.x <= 0f) v.x = 1f;
            if (v.y <= 0f) v.y = 1f;
            if (v.w == 0f) v.w = 1f;
            return v;
        }

        private static void CopyMaterialFloatIfPresent(Material src, Material dst, string propName)
        {
            if (src != null && dst != null && src.HasProperty(propName))
                dst.SetFloat(propName, src.GetFloat(propName));
        }

        private static void CopyMaterialVectorIfPresent(Material src, Material dst, string propName)
        {
            if (src != null && dst != null && src.HasProperty(propName))
                dst.SetVector(propName, src.GetVector(propName));
        }

        private static void CopyMaterialScaleOffset(Material src, Material dst, string propName)
        {
            if (src != null && dst != null && src.HasProperty(propName))
            {
                Vector2 scale = src.GetTextureScale(propName);
                Vector2 offset = src.GetTextureOffset(propName);
                dst.SetTextureScale(propName, scale);
                dst.SetTextureOffset(propName, offset);
                dst.SetVector(propName + "_ST", new Vector4(scale.x, scale.y, offset.x, offset.y));
            }
        }

        private static void ApplyLilToonToneCorrectionCpu(
            Color[] pixels,
            int width,
            int height,
            Vector4 hsvg,
            Texture adjustMaskTex,
            Vector4 adjustMaskSt,
            bool linearSpace)
        {
            if (pixels == null || pixels.Length == 0 || IsDefaultHsvg(hsvg))
                return;

            Color[] maskPixels = null;
            if (adjustMaskTex != null)
            {
                Texture2D maskReadable = ReadTextureViaRenderTexture(adjustMaskTex, width, height);
                try
                {
                    maskPixels = maskReadable.GetPixels();
                    if (!IsIdentitySt(adjustMaskSt))
                        maskPixels = ResampleWithSt(maskPixels, width, height, adjustMaskSt, clampEdge: false);
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(maskReadable);
                }
            }

            for (int i = 0; i < pixels.Length; i++)
            {
                Color orig = pixels[i];
                Color shifted = ApplyLilToneCorrectionPixel(orig, hsvg, linearSpace);
                if (maskPixels != null && i < maskPixels.Length)
                {
                    float m = Mathf.Clamp01(maskPixels[i].r);
                    pixels[i] = new Color(
                        Mathf.Lerp(orig.r, shifted.r, m),
                        Mathf.Lerp(orig.g, shifted.g, m),
                        Mathf.Lerp(orig.b, shifted.b, m),
                        orig.a);
                }
                else
                {
                    pixels[i] = shifted;
                }
            }
        }

        private static Color ApplyLilToneCorrectionPixel(Color c, Vector4 hsvg, bool linearSpace)
        {
            float r = linearSpace ? Mathf.GammaToLinearSpace(Mathf.Clamp01(c.r)) : Mathf.Clamp01(c.r);
            float g = linearSpace ? Mathf.GammaToLinearSpace(Mathf.Clamp01(c.g)) : Mathf.Clamp01(c.g);
            float b = linearSpace ? Mathf.GammaToLinearSpace(Mathf.Clamp01(c.b)) : Mathf.Clamp01(c.b);

            // Exact port of lilToon HLSL lilToneCorrection(float3 c, float4 hsvg)
            if (Mathf.Abs(hsvg.w - 1f) > 1e-5f)
            {
                r = Mathf.Pow(Mathf.Abs(r), hsvg.w);
                g = Mathf.Pow(Mathf.Abs(g), hsvg.w);
                b = Mathf.Pow(Mathf.Abs(b), hsvg.w);
            }

            float px, py, pz, pw;
            if (b > g) { px = b; py = g; pz = -1f; pw = 2f / 3f; }
            else       { px = g; py = b; pz = 0f;  pw = -1f / 3f; }

            float qx, qy, qz, qw;
            if (px > r) { qx = px; qy = py; qz = pw; qw = r; }
            else        { qx = r;  qy = py; qz = pz; qw = px; }

            float d = qx - Mathf.Min(qw, qy);
            const float e = 1.0e-10f;
            float h = Mathf.Abs(qz + (qw - qy) / (6f * d + e));
            float s = d / (qx + e);
            float v = qx;

            h += hsvg.x;
            s = Mathf.Clamp01(s * hsvg.y);
            v = Mathf.Clamp01(v * hsvg.z);

            float kr = Mathf.Clamp01(Mathf.Abs(Frac(h + 1f) * 6f - 3f) - 1f);
            float kg = Mathf.Clamp01(Mathf.Abs(Frac(h + 2f / 3f) * 6f - 3f) - 1f);
            float kb = Mathf.Clamp01(Mathf.Abs(Frac(h + 1f / 3f) * 6f - 3f) - 1f);
            float vs = v * s;
            float baseV = v - vs;
            float outR = baseV + vs * kr;
            float outG = baseV + vs * kg;
            float outB = baseV + vs * kb;

            if (linearSpace)
            {
                outR = Mathf.LinearToGammaSpace(Mathf.Clamp01(outR));
                outG = Mathf.LinearToGammaSpace(Mathf.Clamp01(outG));
                outB = Mathf.LinearToGammaSpace(Mathf.Clamp01(outB));
            }
            return new Color(Mathf.Clamp01(outR), Mathf.Clamp01(outG), Mathf.Clamp01(outB), c.a);
        }

        private static float Frac(float x)
        {
            return x - Mathf.Floor(x);
        }

        private static void CompositeLayer(
            Color[] basePixels,
            int width,
            int height,
            Texture layerTex,
            Texture maskTex,
            Color tint,
            int blendMode,
            Vector4 layerSt,
            bool isDecal,
            Vector4 layerHsvg,
            bool linearSpace)
        {
            Texture2D layerReadable = ReadTextureViaRenderTexture(layerTex, width, height);
            Texture2D maskReadable = maskTex != null ? ReadTextureViaRenderTexture(maskTex, width, height) : null;
            try
            {
                Color[] layerPixels = layerReadable.GetPixels();
                if (!IsIdentitySt(layerSt) || isDecal)
                    layerPixels = ResampleWithSt(layerPixels, width, height, layerSt, clampEdge: isDecal);
                if (!IsDefaultHsvg(layerHsvg))
                    ApplyLilToonToneCorrectionCpu(layerPixels, width, height, layerHsvg, null, new Vector4(1f, 1f, 0f, 0f), linearSpace);

                Color[] maskPixels = maskReadable != null ? maskReadable.GetPixels() : null;

                int count = Mathf.Min(basePixels.Length, layerPixels.Length);
                for (int i = 0; i < count; i++)
                {
                    Color b = basePixels[i];
                    Color s = layerPixels[i];
                    float sr = s.r * tint.r;
                    float sg = s.g * tint.g;
                    float sb = s.b * tint.b;
                    float sa = s.a * tint.a;
                    if (maskPixels != null && i < maskPixels.Length)
                        sa *= maskPixels[i].r;

                    if (sa <= 1e-5f) continue;

                    float rr, rg, rb;
                    switch (blendMode)
                    {
                        case 1: // Add
                            rr = Mathf.Clamp01(b.r + sr * sa);
                            rg = Mathf.Clamp01(b.g + sg * sa);
                            rb = Mathf.Clamp01(b.b + sb * sa);
                            break;
                        case 2: // Screen
                            rr = b.r + (1f - (1f - b.r) * (1f - sr) - b.r) * sa;
                            rg = b.g + (1f - (1f - b.g) * (1f - sg) - b.g) * sa;
                            rb = b.b + (1f - (1f - b.b) * (1f - sb) - b.b) * sa;
                            break;
                        case 3: // Multiply
                            rr = b.r + (b.r * sr - b.r) * sa;
                            rg = b.g + (b.g * sg - b.g) * sa;
                            rb = b.b + (b.b * sb - b.b) * sa;
                            break;
                        default: // Normal Alpha
                            rr = b.r * (1f - sa) + sr * sa;
                            rg = b.g * (1f - sa) + sg * sa;
                            rb = b.b * (1f - sa) + sb * sa;
                            break;
                    }

                    basePixels[i] = new Color(rr, rg, rb, b.a);
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(layerReadable);
                if (maskReadable != null)
                    UnityEngine.Object.DestroyImmediate(maskReadable);
            }
        }

        private static Texture2D ReadTextureViaRenderTexture(Texture src, int width, int height)
        {
            bool linearProject = QualitySettings.activeColorSpace == ColorSpace.Linear;
            bool srcIsSrgb = false;
            if (linearProject && src != null)
            {
                if (src is RenderTexture srcRt)
                    srcIsSrgb = srcRt.sRGB;
                else
                    srcIsSrgb = GraphicsFormatUtility.IsSRGBFormat(src.graphicsFormat);
            }

            RenderTextureReadWrite rw = linearProject
                ? (srcIsSrgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear)
                : RenderTextureReadWrite.Default;

            RenderTexture prev = RenderTexture.active;
            bool prevSrgbWrite = GL.sRGBWrite;
            RenderTexture rt = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, rw);
            try
            {
                if (linearProject)
                    GL.sRGBWrite = srcIsSrgb;

                Graphics.Blit(src, rt);
                RenderTexture.active = rt;
                Texture2D tex = new Texture2D(width, height, TextureFormat.RGBA32, false, linearProject && !srcIsSrgb);
                tex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                tex.Apply(false, false);
                return tex;
            }
            finally
            {
                GL.sRGBWrite = prevSrgbWrite;
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        private static bool IsExplicitOpaqueShader(Material mat)
        {
            if (mat == null) return true;
            string shaderName = mat.shader != null ? mat.shader.name : "";
            string renderType = mat.GetTag("RenderType", false, "");
            int renderQueue = mat.renderQueue;
            bool hasTransparentMode = mat.HasProperty("_TransparentMode");
            int transparentMode = hasTransparentMode ? Mathf.RoundToInt(mat.GetFloat("_TransparentMode")) : -1;
            bool hasAlphaMaskMode = mat.HasProperty("_AlphaMaskMode");
            int alphaMaskMode = hasAlphaMaskMode ? Mathf.RoundToInt(mat.GetFloat("_AlphaMaskMode")) : 0;
            bool hasStdMode = mat.HasProperty("_Mode");
            int stdMode = hasStdMode ? Mathf.RoundToInt(mat.GetFloat("_Mode")) : -1;
            bool hasSurface = mat.HasProperty("_Surface");
            int surface = hasSurface ? Mathf.RoundToInt(mat.GetFloat("_Surface")) : -1;
            int dstBlend = mat.HasProperty("_DstBlend") ? Mathf.RoundToInt(mat.GetFloat("_DstBlend")) : -1;
            bool alphaClip = mat.HasProperty("_AlphaClip") && mat.GetFloat("_AlphaClip") >= 0.5f;

            bool shaderIsSpecialAlpha =
                shaderName.IndexOf("Cutout", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Transparent", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("AlphaTest", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Glass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Gem", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("FakeShadow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shaderName.IndexOf("Fur", StringComparison.OrdinalIgnoreCase) >= 0;

            bool hasClippingMask = mat.HasProperty("_ClippingMask") && mat.GetTexture("_ClippingMask") != null;
            bool hasAlphaMask = (hasAlphaMaskMode
                ? (alphaMaskMode > 0 && mat.HasProperty("_AlphaMask") && mat.GetTexture("_AlphaMask") != null)
                : (mat.HasProperty("_AlphaMask") && mat.GetTexture("_AlphaMask") != null)) || hasClippingMask;

            // 1. Explicit lilToon Opaque: _TransparentMode == 0 && !alphaClip && !hasAlphaMask
            //    (preserves cutout lace/stockings when _AlphaMaskMode > 0 + _AlphaMask != null or _AlphaClip >= 0.5,
            //     while locking opaque materials with _AlphaMaskMode == 0 to alpha = 255)
            if (hasTransparentMode && transparentMode == 0 && !alphaClip && !hasAlphaMask && !shaderIsSpecialAlpha)
            {
                return true;
            }

            // 2. Explicit Poiyomi / Standard / URP Opaque: _Mode == 0 (or _Surface == 0 without _AlphaClip)
            if (hasStdMode && stdMode == 0 && !hasAlphaMask && !alphaClip && !shaderIsSpecialAlpha)
            {
                return true;
            }
            if (hasSurface && surface == 0 && !hasAlphaMask && !alphaClip && !shaderIsSpecialAlpha)
            {
                return true;
            }

            // 3. Geometry queue (< 2450) with non-cutout/non-transparent/non-outline shader name
            if (renderQueue >= 0 && renderQueue < 2450 &&
                !hasAlphaMask &&
                !alphaClip &&
                !shaderIsSpecialAlpha &&
                shaderName.IndexOf("Outline", StringComparison.OrdinalIgnoreCase) < 0 &&
                renderType.IndexOf("Cutout", StringComparison.OrdinalIgnoreCase) < 0 &&
                renderType.IndexOf("Transparent", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return true;
            }

            // 4. Explicit RenderType == "Opaque" with opaque blend state
            if (string.Equals(renderType, "Opaque", StringComparison.OrdinalIgnoreCase) &&
                (dstBlend == 0 || dstBlend == -1) &&
                !hasAlphaMask &&
                !alphaClip &&
                !shaderIsSpecialAlpha)
            {
                return true;
            }

            return false;
        }

        private static bool TryGetSavedMaterialColor(Material mat, string propName, out Color color)
        {
            color = Color.white;
            if (mat == null) return false;
            try
            {
                using (SerializedObject so = new SerializedObject(mat))
                {
                    SerializedProperty colorsProp = so.FindProperty("m_SavedProperties.m_Colors");
                    if (colorsProp == null || !colorsProp.isArray) return false;
                    for (int i = 0; i < colorsProp.arraySize; i++)
                    {
                        SerializedProperty entry = colorsProp.GetArrayElementAtIndex(i);
                        SerializedProperty first = entry.FindPropertyRelative("first");
                        if (first != null && string.Equals(first.stringValue, propName, StringComparison.Ordinal))
                        {
                            SerializedProperty second = entry.FindPropertyRelative("second");
                            if (second != null)
                            {
                                color = second.colorValue;
                                return true;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore SerializedObject errors on runtime-synthesized materials
            }
            return false;
        }

        private static Color GetMaterialBaseColor(Material mat)
        {
            if (mat == null) return Color.white;
            if (IsMissingOrErrorShader(mat))
            {
                return TryGetSavedMaterialColorAny(mat, SavedBaseColorCandidates, out Color savedColor)
                    ? savedColor
                    : Color.white;
            }

            bool hasBaseColor = false;
            bool hasColor = false;
            bool hasTintColor = false;
            Color baseColorVal = Color.white;
            Color colorVal = Color.white;
            Color tintColorVal = Color.white;

            // Inspect color properties declared on the active shader first
            if (mat.shader != null)
            {
                int propCount = ShaderUtil.GetPropertyCount(mat.shader);
                for (int i = 0; i < propCount; i++)
                {
                    if (ShaderUtil.GetPropertyType(mat.shader, i) != ShaderUtil.ShaderPropertyType.Color)
                        continue;
                    string pName = ShaderUtil.GetPropertyName(mat.shader, i);
                    if (string.Equals(pName, "_BaseColor", StringComparison.Ordinal) && mat.HasProperty("_BaseColor"))
                    {
                        baseColorVal = mat.GetColor("_BaseColor");
                        hasBaseColor = true;
                    }
                    else if (string.Equals(pName, "_Color", StringComparison.Ordinal) && mat.HasProperty("_Color"))
                    {
                        colorVal = mat.GetColor("_Color");
                        hasColor = true;
                    }
                    else if (string.Equals(pName, "_TintColor", StringComparison.Ordinal) && mat.HasProperty("_TintColor"))
                    {
                        tintColorVal = mat.GetColor("_TintColor");
                        hasTintColor = true;
                    }
                }
            }

            if (!hasBaseColor && mat.HasProperty("_BaseColor"))
            {
                baseColorVal = mat.GetColor("_BaseColor");
                hasBaseColor = true;
            }
            if (!hasColor && mat.HasProperty("_Color"))
            {
                colorVal = mat.GetColor("_Color");
                hasColor = true;
            }
            if (!hasTintColor && mat.HasProperty("_TintColor"))
            {
                tintColorVal = mat.GetColor("_TintColor");
                hasTintColor = true;
            }

            // Fallback to SerializedObject m_SavedProperties.m_Colors for _BaseColor on non-opaque / custom shaders
            if (!hasBaseColor && !IsExplicitOpaqueShader(mat) && TryGetSavedMaterialColor(mat, "_BaseColor", out Color savedBase))
            {
                baseColorVal = savedBase;
                hasBaseColor = true;
            }

            Color primary = Color.white;
            bool hasPrimary = false;
            if (hasColor) { primary = colorVal; hasPrimary = true; }
            else if (hasBaseColor) { primary = baseColorVal; hasPrimary = true; }
            else if (hasTintColor) { primary = tintColorVal; hasPrimary = true; }

            if (!hasPrimary)
            {
                return TryGetSavedMaterialColorAny(mat, SavedBaseColorCandidates, out Color fallbackSaved)
                    ? fallbackSaved
                    : Color.white;
            }

            // When multiple base/tint color properties coexist (e.g. oy_Glass with unused _Color=(1,1,1,1)
            // and active _BaseColor=(1,1,1,0.192)), preserve the semi-transparent < 0.995f alpha.
            bool primaryNearWhiteRgb = primary.r >= 0.985f && primary.g >= 0.985f && primary.b >= 0.985f;
            if (hasBaseColor)
            {
                if (primary.a >= 0.995f && baseColorVal.a > 0.001f && baseColorVal.a < 0.995f)
                {
                    primary.a = baseColorVal.a;
                    if (primaryNearWhiteRgb && (baseColorVal.r < 0.985f || baseColorVal.g < 0.985f || baseColorVal.b < 0.985f))
                    {
                        primary.r = baseColorVal.r;
                        primary.g = baseColorVal.g;
                        primary.b = baseColorVal.b;
                    }
                }
                else if (primaryNearWhiteRgb && (baseColorVal.r < 0.985f || baseColorVal.g < 0.985f || baseColorVal.b < 0.985f) &&
                         !IsExplicitOpaqueShader(mat))
                {
                    primary.r = baseColorVal.r;
                    primary.g = baseColorVal.g;
                    primary.b = baseColorVal.b;
                }
            }

            if (hasTintColor && primary.a >= 0.995f && tintColorVal.a > 0.001f && tintColorVal.a < 0.995f)
            {
                primary.a = tintColorVal.a;
                if (primaryNearWhiteRgb && (tintColorVal.r < 0.985f || tintColorVal.g < 0.985f || tintColorVal.b < 0.985f))
                {
                    primary.r = tintColorVal.r;
                    primary.g = tintColorVal.g;
                    primary.b = tintColorVal.b;
                }
            }

            return primary;
        }

        private static bool TrySampleAverageTextureColor(Texture tex, out Color avgColor)
        {
            avgColor = Color.white;
            if (tex == null) return false;
            Texture2D readable = ReadTextureViaRenderTexture(tex, 8, 8);
            try
            {
                Color[] px = readable.GetPixels();
                if (px == null || px.Length == 0) return false;
                float r = 0f, g = 0f, b = 0f;
                for (int i = 0; i < px.Length; i++)
                {
                    r += px[i].r;
                    g += px[i].g;
                    b += px[i].b;
                }
                float inv = 1f / px.Length;
                avgColor = new Color(r * inv, g * inv, b * inv, 1f);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(readable);
            }
        }

        private static void ResolveSpecialMaterialBaseColor(
            Material mat,
            Texture mainTex,
            ref Color baseColor,
            out bool forceTranslucentSpecial)
        {
            forceTranslucentSpecial = false;
            if (mat == null) return;

            string shaderName = mat.shader != null ? mat.shader.name : "";
            string renderType = mat.GetTag("RenderType", false, "");
            int transparentMode = mat.HasProperty("_TransparentMode") ? Mathf.RoundToInt(mat.GetFloat("_TransparentMode")) : -1;
            bool hasSrcBlend = mat.HasProperty("_SrcBlend");
            bool hasDstBlend = mat.HasProperty("_DstBlend");
            int srcBlend = hasSrcBlend ? Mathf.RoundToInt(mat.GetFloat("_SrcBlend")) : -1;
            int dstBlend = hasDstBlend ? Mathf.RoundToInt(mat.GetFloat("_DstBlend")) : -1;

            // FakeShadow & multiplicative untextured shadow planes: translucent dark tint, never solid white
            bool isFakeShadow =
                shaderName.IndexOf("FakeShadow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (mainTex == null && hasSrcBlend && hasDstBlend && srcBlend == 0 && dstBlend == 3);
            if (isFakeShadow)
            {
                forceTranslucentSpecial = true;
                float lum = 0.299f * baseColor.r + 0.587f * baseColor.g + 0.114f * baseColor.b;
                if (lum > 0.35f)
                {
                    baseColor.r = 0.08f;
                    baseColor.g = 0.08f;
                    baseColor.b = 0.10f;
                }
                baseColor.a = (baseColor.a > 0.005f && baseColor.a <= 0.18f) ? baseColor.a : 0.14f;
                return;
            }

            bool isGlass = shaderName.IndexOf("Glass", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isGem = shaderName.IndexOf("Gem", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isRefraction = transparentMode == 6;
            bool isUntexturedTransparentOrAdditive =
                mainTex == null &&
                (string.Equals(renderType, "Transparent", StringComparison.OrdinalIgnoreCase) || mat.renderQueue >= 2900) &&
                (dstBlend == 1 || baseColor.a >= 0.98f);

            if (isGlass || isGem || isRefraction || isUntexturedTransparentOrAdditive)
            {
                forceTranslucentSpecial = true;

                // Derive glass/gem tint from _Incident_Color (e.g. oy_Glass) or subtle _Matcap tint if RGB is near-black
                bool nearWhite = baseColor.r >= 0.98f && baseColor.g >= 0.98f && baseColor.b >= 0.98f;
                bool nearBlack = Mathf.Max(baseColor.r, Mathf.Max(baseColor.g, baseColor.b)) < 0.06f;

                if (mat.HasProperty("_Incident_Color") && (nearWhite || nearBlack))
                {
                    Color inc = mat.GetColor("_Incident_Color");
                    if (inc.r + inc.g + inc.b > 0.03f)
                    {
                        baseColor.r = inc.r;
                        baseColor.g = inc.g;
                        baseColor.b = inc.b;
                        nearBlack = false;
                    }
                }

                if (nearBlack)
                {
                    Texture matcap = null;
                    if (mat.HasProperty("_Matcap")) matcap = mat.GetTexture("_Matcap");
                    else if (mat.HasProperty("_MatCap")) matcap = mat.GetTexture("_MatCap");
                    else if (mat.HasProperty("_MatCapTex")) matcap = mat.GetTexture("_MatCapTex");

                    if (matcap != null && TrySampleAverageTextureColor(matcap, out Color mcAvg))
                    {
                        baseColor.r = Mathf.Lerp(baseColor.r, mcAvg.r, 0.65f);
                        baseColor.g = Mathf.Lerp(baseColor.g, mcAvg.g, 0.65f);
                        baseColor.b = Mathf.Lerp(baseColor.b, mcAvg.b, 0.65f);
                    }
                }

                // Synthesize transmittance alpha when GrabPass / additive shader left alpha >= 0.95f
                if (baseColor.a >= 0.95f)
                {
                    baseColor.a = isGem ? 0.45f : 0.22f;
                }
            }
        }

        private static float GetAlphaCutoff(Material mat)
        {
            if (mat == null) return 0.5f;
            if (!IsMissingOrErrorShader(mat))
            {
                if (mat.HasProperty("_Cutoff")) return Mathf.Clamp01(mat.GetFloat("_Cutoff"));
                if (mat.HasProperty("_AlphaCutoff")) return Mathf.Clamp01(mat.GetFloat("_AlphaCutoff"));
                if (mat.HasProperty("_Cutout")) return Mathf.Clamp01(mat.GetFloat("_Cutout"));
            }
            if (TryGetSavedMaterialFloat(mat, "_Cutoff", out float savedCutoff)) return Mathf.Clamp01(savedCutoff);
            if (TryGetSavedMaterialFloat(mat, "_Cutout", out float savedCutout)) return Mathf.Clamp01(savedCutout);
            if (TryGetSavedMaterialFloat(mat, "_AlphaCutoff", out float savedAlphaCutoff)) return Mathf.Clamp01(savedAlphaCutoff);
            return 0.5f;
        }

        private static float NormalizeCutoutThreshold(float cutoff, bool hasAlphaMask = false)
        {
            if (hasAlphaMask && cutoff < 0.05f)
                return 0.15f;
            return cutoff <= 0.0005f ? 0.5f : Mathf.Clamp(cutoff, 0.005f, 0.98f);
        }

        private static string ResolveAlphaMode(
            Material mat,
            Color[] bakedPixels,
            Color baseColor,
            bool forceTranslucentSpecial,
            ref float alphaCutoff)
        {
            if (mat == null) return "Opaque";

            if (IsMissingOrErrorShader(mat))
            {
                // Missing/uninstalled shader (e.g. Sunao): read saved render queue & float hints conservatively.
                // Never accidentally enable Cutout on ordinary opaque materials.
                int rq = mat.renderQueue;
                int savedMode = TryGetSavedMaterialFloat(mat, "_Mode", out float fMode) ? Mathf.RoundToInt(fMode) : -1;
                int savedTransMode = TryGetSavedMaterialFloat(mat, "_TransparentMode", out float fTm) ? Mathf.RoundToInt(fTm) : -1;
                int savedSurface = TryGetSavedMaterialFloat(mat, "_Surface", out float fSurf) ? Mathf.RoundToInt(fSurf) : -1;
                int savedDstBlend = TryGetSavedMaterialFloat(mat, "_DstBlend", out float fDst) ? Mathf.RoundToInt(fDst) : -1;
                bool savedAlphaClip =
                    (TryGetSavedMaterialFloat(mat, "_AlphaClip", out float fClip) && fClip >= 0.5f) ||
                    (TryGetSavedMaterialFloat(mat, "_CutoutEnable", out float fCutEn) && fCutEn >= 0.5f);

                bool wantsBlend =
                    rq >= 2900 ||
                    savedTransMode >= 2 ||
                    savedMode == 2 || savedMode == 3 ||
                    savedSurface == 1 ||
                    savedDstBlend == 10 || savedDstBlend == 1;

                if (wantsBlend)
                {
                    if (baseColor.a < 0.98f) return "Translucent";
                    if (bakedPixels != null && bakedPixels.Length > 0)
                    {
                        for (int i = 0; i < bakedPixels.Length; i++)
                        {
                            if (bakedPixels[i].a < 0.95f) return "Translucent";
                        }
                    }
                }

                bool wantsCutout =
                    (rq >= 2400 && rq < 2600) ||
                    savedMode == 1 ||
                    savedTransMode == 1 ||
                    savedAlphaClip;

                if (wantsCutout && bakedPixels != null && bakedPixels.Length > 0)
                {
                    float thr = NormalizeCutoutThreshold(alphaCutoff, false);
                    for (int i = 0; i < bakedPixels.Length; i++)
                    {
                        if (bakedPixels[i].a < thr)
                        {
                            alphaCutoff = thr;
                            return "Cutout";
                        }
                    }
                }

                return "Opaque";
            }

            string renderType = mat.GetTag("RenderType", false, "");
            string shaderName = mat.shader != null ? mat.shader.name : "";
            int renderQueue = mat.renderQueue;
            bool hasZWrite = mat.HasProperty("_ZWrite");
            bool zWriteOn = hasZWrite && mat.GetFloat("_ZWrite") >= 0.5f;
            bool hasTransparentMode = mat.HasProperty("_TransparentMode");
            float transparentModeRaw = hasTransparentMode ? mat.GetFloat("_TransparentMode") : -1f;
            int transparentMode = hasTransparentMode ? Mathf.RoundToInt(transparentModeRaw) : -1;
            int dstBlend = mat.HasProperty("_DstBlend") ? Mathf.RoundToInt(mat.GetFloat("_DstBlend")) : -1;
            int stdMode = mat.HasProperty("_Mode") ? Mathf.RoundToInt(mat.GetFloat("_Mode")) : -1;
            bool hasAlphaMaskModeProp = mat.HasProperty("_AlphaMaskMode");
            int resolvedAlphaMaskMode = hasAlphaMaskModeProp ? Mathf.RoundToInt(mat.GetFloat("_AlphaMaskMode")) : 0;
            bool hasClippingMask = mat.HasProperty("_ClippingMask") && mat.GetTexture("_ClippingMask") != null;
            bool hasAlphaMask = (hasAlphaMaskModeProp
                ? (resolvedAlphaMaskMode > 0 && mat.HasProperty("_AlphaMask") && mat.GetTexture("_AlphaMask") != null)
                : (mat.HasProperty("_AlphaMask") && mat.GetTexture("_AlphaMask") != null)) || hasClippingMask;

            bool isExplicitOpaque = !forceTranslucentSpecial && IsExplicitOpaqueShader(mat);
            bool isFurCutout = shaderName.IndexOf("FurCutout", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isFurNonCutout = !isFurCutout && shaderName.IndexOf("Fur", StringComparison.OrdinalIgnoreCase) >= 0;

            bool shaderWantsCutout =
                isFurCutout ||
                shaderName.IndexOf("Cutout", StringComparison.OrdinalIgnoreCase) >= 0 ||
                transparentMode == 1 ||
                stdMode == 1 ||
                (mat.HasProperty("_AlphaClip") && mat.GetFloat("_AlphaClip") >= 0.5f) ||
                renderType.IndexOf("Cutout", StringComparison.OrdinalIgnoreCase) >= 0;

            bool alphaTestHint = shaderWantsCutout || hasAlphaMask;

            // Note: Hidden/lilToonTransparent declares Tags{"RenderType"="TransparentCutout"} with _DstBlend=10 (OneMinusSrcAlpha)
            // and _Cutoff=0.001, so check explicit Transparent/Glass/Gem/Fur shader & blend state BEFORE RenderType="Cutout".
            bool shaderWantsBlend =
                forceTranslucentSpecial ||
                (!isFurCutout &&
                 (shaderName.IndexOf("Transparent", StringComparison.OrdinalIgnoreCase) >= 0 ||
                  shaderName.IndexOf("Glass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                  shaderName.IndexOf("Gem", StringComparison.OrdinalIgnoreCase) >= 0 ||
                  isFurNonCutout ||
                  transparentMode >= 2 ||
                  (mat.HasProperty("_Surface") && Mathf.RoundToInt(mat.GetFloat("_Surface")) == 1) ||
                  dstBlend == 10 || dstBlend == 1 || dstBlend >= 5 ||
                  stdMode == 2 || stdMode == 3 ||
                  (renderType.IndexOf("Transparent", StringComparison.OrdinalIgnoreCase) >= 0 &&
                   renderType.IndexOf("Cutout", StringComparison.OrdinalIgnoreCase) < 0)));

            if (isExplicitOpaque)
                return "Opaque";

            if (bakedPixels == null || bakedPixels.Length == 0)
            {
                if (forceTranslucentSpecial)
                    return "Translucent";
                if (renderQueue >= 0 && renderQueue < 2500)
                {
                    if (alphaTestHint)
                    {
                        alphaCutoff = NormalizeCutoutThreshold(alphaCutoff, hasAlphaMask);
                        return "Cutout";
                    }
                    return "Opaque";
                }
                if (baseColor.a < 0.98f)
                    return "Translucent";
                if (hasTransparentMode && transparentModeRaw < 0.5f)
                {
                    if (alphaTestHint)
                    {
                        alphaCutoff = NormalizeCutoutThreshold(alphaCutoff, hasAlphaMask);
                        return "Cutout";
                    }
                    return "Opaque";
                }
                if (shaderWantsBlend)
                    return "Translucent";
                return "Opaque";
            }

            // Analyze actual baked alpha distribution:
            // CRITICAL TwoPass / Fur Depth-Occlusion Guard:
            // If baked texture is 100% opaque (alpha >= 250/255 everywhere) AND effective baseColor.a >= 0.98f,
            // keep Opaque so single-pass Source Engine & D3D11 preserve ZWrite On (preventing inside-out fur slippers / hair).
            int total = bakedPixels.Length;
            int step = total > 65536 ? (total / 65536) : 1;
            int sampled = 0;
            int transparentCount = 0;
            int semiCount = 0;
            int midSemiCount = 0;
            int visibleCount = 0;
            int sub250Count = 0;
            const float alpha250 = 250f / 255f;
            for (int i = 0; i < total; i += step)
            {
                float a = bakedPixels[i].a;
                sampled++;
                if (a < alpha250)
                    sub250Count++;
                if (a < 0.04f)
                {
                    transparentCount++;
                }
                else
                {
                    visibleCount++;
                    if (a < 0.96f)
                        semiCount++;
                    if (a >= 0.08f && a <= 0.88f)
                        midSemiCount++;
                }
            }

            float cutoutRatio = sampled > 0 ? (float)transparentCount / sampled : 0f;
            float semiRatio = sampled > 0 ? (float)semiCount / sampled : 0f;
            float sub250Ratio = sampled > 0 ? (float)sub250Count / sampled : 0f;
            float opaqueRatio = sampled > 0 ? (float)(sampled - sub250Count) / sampled : 1f;
            float semiOfVisible = visibleCount > 0 ? (float)semiCount / visibleCount : 0f;
            float midSemiOfVisible = visibleCount > 0 ? (float)midSemiCount / visibleCount : 0f;
            float visibleRatio = sampled > 0 ? (float)visibleCount / sampled : 0f;

            // Effectively 100% opaque everywhere (e.g. lilToonFurTwoPass slippers, TwoPassTransparent opaque hair).
            // When an explicit _AlphaMask / _ClippingMask is active, preserve Cutout if ANY pixel is transparent
            // (even small hair-card regions < 0.1% of a 2048x2048 atlas).
            if (!forceTranslucentSpecial && baseColor.a >= 0.98f &&
                (hasAlphaMask ? sub250Count == 0 : sub250Ratio < 0.001f))
                return "Opaque";

            // Soft semi-transparent decal/overlay guard (e.g. eye-shadow / blush / tear decals):
            // Prevent low-cutoff binary Cutout from turning translucent gradient shadows into solid black patches.
            bool isSoftGradientOverlay =
                !isFurCutout &&
                (shaderWantsBlend || alphaTestHint) &&
                visibleCount >= 16 &&
                visibleRatio >= 0.0005f &&
                opaqueRatio < 0.25f &&
                ((cutoutRatio >= 0.15f && midSemiOfVisible >= 0.45f) ||
                 (opaqueRatio < 0.05f && midSemiOfVisible >= 0.70f));
            if (isSoftGradientOverlay)
                return "Translucent";

            // Unity Render Pipeline Invariant (v9):
            // Materials in Geometry (2000) / AlphaTest (2450) queues (renderQueue < 2500) NEVER run in Unity's
            // back-to-front Transparent pass and ALWAYS write depth (ZWrite On).
            // Never classify them as Translucent (fixes lilToonTransparentOutline face masks like Plum_Face
            // where 1-2% anti-aliased eye-socket border pixels would otherwise disable ZWrite and expose mouth/teeth).
            if (!forceTranslucentSpecial && renderQueue >= 0 && renderQueue < 2500)
            {
                if (cutoutRatio > 0.0005f || alphaTestHint)
                {
                    alphaCutoff = NormalizeCutoutThreshold(alphaCutoff, hasAlphaMask);
                    return "Cutout";
                }
                return "Opaque";
            }

            // Even at renderQueue >= 2500, opaque baseColor with explicit ZWrite On (mostly solid) or
            // lilToon _TransparentMode == 0 (Opaque mode on a transparent-named shader variant) writes depth.
            if (!forceTranslucentSpecial && baseColor.a >= 0.98f &&
                ((hasZWrite && zWriteOn && opaqueRatio >= 0.80f) ||
                 (hasTransparentMode && transparentModeRaw < 0.5f)))
            {
                if (cutoutRatio > 0.0005f || alphaTestHint)
                {
                    alphaCutoff = NormalizeCutoutThreshold(alphaCutoff, hasAlphaMask);
                    return "Cutout";
                }
                return "Opaque";
            }

            if (isFurCutout || (shaderWantsCutout && !shaderWantsBlend))
            {
                alphaCutoff = NormalizeCutoutThreshold(alphaCutoff, hasAlphaMask);
                return "Cutout";
            }

            if (shaderWantsBlend)
            {
                // Soft semi-transparent overlays, glass/gem/veils, or real sub-one alpha pixels
                if (forceTranslucentSpecial || baseColor.a < 0.98f || semiOfVisible >= 0.20f || semiRatio >= 0.01f ||
                    (sub250Ratio >= 0.002f && cutoutRatio < 0.002f))
                {
                    return "Translucent";
                }

                // Strictly binary cutout holes on a Transparent shader -> Cutout preserving low _Cutoff
                alphaCutoff = NormalizeCutoutThreshold(alphaCutoff, hasAlphaMask);
                return "Cutout";
            }

            if (baseColor.a < 0.98f)
                return "Translucent";

            return "Opaque";
        }

        private static void WriteMeshBinary(BinaryWriter bw, ExportMeshRecord rec)
        {
            bw.Write(BinaryMagic);
            bw.Write(MeshBinaryVersion);
            byte meshFlags = 0;
            if (rec.BlendShapesPreBaked) meshFlags |= 0x01;
            meshFlags |= 0x02; // Includes BlendShape NormalDeltas
            bw.Write(meshFlags);
            bw.Write(rec.Vertices.Count);
            for (int i = 0; i < rec.Vertices.Count; i++)
            {
                ExportVertex v = rec.Vertices[i];
                bw.Write(v.Pos.x);
                bw.Write(v.Pos.y);
                bw.Write(v.Pos.z);
                bw.Write(v.Normal.x);
                bw.Write(v.Normal.y);
                bw.Write(v.Normal.z);
                bw.Write(v.Uv.x);
                bw.Write(v.Uv.y);
                bw.Write(v.B0);
                bw.Write(v.B1);
                bw.Write(v.B2);
                bw.Write(v.B3);
                bw.Write(v.W0);
                bw.Write(v.W1);
                bw.Write(v.W2);
                bw.Write(v.W3);
            }

            bw.Write(rec.SubMeshes.Count);
            for (int i = 0; i < rec.SubMeshes.Count; i++)
            {
                ExportSubMesh sm = rec.SubMeshes[i];
                bw.Write(sm.MaterialIndex);
                bw.Write(sm.StartVertex);
                bw.Write(sm.VertexCount);
            }

            bw.Write(rec.BlendShapes.Count);
            for (int i = 0; i < rec.BlendShapes.Count; i++)
            {
                ExportBlendShape bs = rec.BlendShapes[i];
                bw.Write(bs.Name ?? "");
                bw.Write(bs.AppliedWeight);
                bw.Write(bs.VertexIndices.Count);
                bool hasNormals = bs.NormalDeltas != null && bs.NormalDeltas.Count == bs.VertexIndices.Count;
                for (int j = 0; j < bs.VertexIndices.Count; j++)
                {
                    bw.Write(bs.VertexIndices[j]);
                    Vector3 d = bs.PositionDeltas[j];
                    bw.Write(d.x);
                    bw.Write(d.y);
                    bw.Write(d.z);
                    Vector3 dn = hasNormals ? bs.NormalDeltas[j] : Vector3.zero;
                    bw.Write(dn.x);
                    bw.Write(dn.y);
                    bw.Write(dn.z);
                }
            }
        }

        private static string BuildManifestJson(
            string avatarName,
            bool ndmfProcessed,
            Transform[] allTransforms,
            Dictionary<Transform, int> transformToIndex,
            Dictionary<int, string> humanoidRoleByBoneIndex,
            HashSet<int> springBoneIndices,
            List<ExportMaterialRecord> materials,
            List<ExportMeshRecord> meshes,
            List<ExportPhysBoneRecord> physBones,
            List<ExportPhysBoneColliderRecord> colliders,
            List<ExportConstraintRecord> constraints,
            ExportFacialDescriptorRecord facialDescriptor = null)
        {
            StringBuilder sb = new StringBuilder(32768);
            sb.Append("{\n");
            sb.Append("  \"format\": \"manikin-baked\",\n");
            sb.Append("  \"version\": ").Append(ManifestVersion).Append(",\n");
            sb.Append("  \"bridgeVersion\": ").Append(BridgeVersion).Append(",\n");
            sb.Append("  \"avatarName\": ").Append(JsonString(avatarName)).Append(",\n");
            sb.Append("  \"ndmfProcessed\": ").Append(ndmfProcessed ? "true" : "false").Append(",\n");
            sb.Append("  \"coordinateSystem\": \"UnityLeftHandedYUp\",\n");

            // Bones
            sb.Append("  \"bones\": [\n");
            for (int i = 0; i < allTransforms.Length; i++)
            {
                Transform t = allTransforms[i];
                int parentIdx = (t.parent != null && transformToIndex.TryGetValue(t.parent, out int pIdx)) ? pIdx : -1;
                humanoidRoleByBoneIndex.TryGetValue(i, out string role);
                bool isSpring = springBoneIndices.Contains(i);

                sb.Append("    {\"index\": ").Append(i)
                  .Append(", \"parentIndex\": ").Append(parentIdx)
                  .Append(", \"name\": ").Append(JsonString(t.name))
                  .Append(", \"humanoidBone\": ").Append(JsonString(role ?? ""))
                  .Append(", \"isSpringBone\": ").Append(isSpring ? "true" : "false")
                  .Append(", \"localPosition\": ").Append(JsonVec3(t.localPosition))
                  .Append(", \"localRotation\": ").Append(JsonQuat(t.localRotation))
                  .Append(", \"localScale\": ").Append(JsonVec3(t.localScale))
                  .Append(", \"worldPosition\": ").Append(JsonVec3(t.position))
                  .Append(", \"worldRotation\": ").Append(JsonQuat(t.rotation))
                  .Append(", \"worldScale\": ").Append(JsonVec3(t.lossyScale))
                  .Append("}");
                if (i + 1 < allTransforms.Length) sb.Append(",");
                sb.Append("\n");
            }
            sb.Append("  ],\n");

            // Materials
            sb.Append("  \"materials\": [\n");
            for (int i = 0; i < materials.Count; i++)
            {
                ExportMaterialRecord m = materials[i];
                sb.Append("    {\"index\": ").Append(m.Index)
                  .Append(", \"name\": ").Append(JsonString(m.Name))
                  .Append(", \"textureFile\": ").Append(m.TextureFile != null ? JsonString(m.TextureFile) : "null")
                  .Append(", \"baseColor\": ").Append(JsonColor(m.BaseColor))
                  .Append(", \"forceAlphaTest\": ").Append(m.ForceAlphaTest ? "true" : "false")
                  .Append(", \"alphaMode\": ").Append(JsonString(m.AlphaMode))
                  .Append(", \"alphaCutoff\": ").Append(F(m.AlphaCutoff))
                  .Append(", \"renderQueue\": ").Append(m.RenderQueue)
                  .Append(", \"cullMode\": ").Append(JsonString(m.CullMode ?? "Off"))
                  .Append("}");
                if (i + 1 < materials.Count) sb.Append(",");
                sb.Append("\n");
            }
            sb.Append("  ],\n");

            // Meshes
            sb.Append("  \"meshes\": [\n");
            for (int i = 0; i < meshes.Count; i++)
            {
                ExportMeshRecord m = meshes[i];
                sb.Append("    {\"name\": ").Append(JsonString(m.Name))
                  .Append(", \"sourceNodeIndex\": ").Append(m.SourceNodeIndex)
                  .Append(", \"defaultActive\": ").Append(m.DefaultActive ? "true" : "false")
                  .Append(", \"binaryFile\": ").Append(JsonString(m.BinaryFile));
                if (!string.IsNullOrEmpty(m.Intact1PMeshFile))
                    sb.Append(", \"intact1PMeshFile\": ").Append(JsonString(m.Intact1PMeshFile));
                sb.Append("}");
                if (i + 1 < meshes.Count) sb.Append(",");
                sb.Append("\n");
            }
            sb.Append("  ],\n");

            // PhysBones
            sb.Append("  \"physBones\": [\n");
            for (int i = 0; i < physBones.Count; i++)
            {
                ExportPhysBoneRecord pb = physBones[i];
                sb.Append("    {\"rootBoneIndex\": ").Append(pb.RootBoneIndex)
                  .Append(", \"ignoreBoneIndices\": ").Append(JsonIntArray(pb.IgnoreBoneIndices))
                  .Append(", \"endpointPosition\": ").Append(JsonVec3(pb.EndpointPosition))
                  .Append(", \"limitType\": ").Append(JsonString(pb.LimitType))
                  .Append(", \"maxAngleX\": ").Append(F(pb.MaxAngleX))
                  .Append(", \"maxAngleZ\": ").Append(F(pb.MaxAngleZ))
                  .Append(", \"limitRotation\": ").Append(JsonVec3(pb.LimitRotation))
                  .Append(", \"pull\": ").Append(F(pb.Pull))
                  .Append(", \"spring\": ").Append(F(pb.Spring))
                  .Append(", \"stiffness\": ").Append(F(pb.Stiffness))
                  .Append(", \"gravity\": ").Append(F(pb.Gravity))
                  .Append(", \"gravityFalloff\": ").Append(F(pb.GravityFalloff))
                  .Append(", \"immobile\": ").Append(F(pb.Immobile))
                  .Append(", \"radius\": ").Append(F(pb.Radius))
                  .Append(", \"colliderIndices\": ").Append(JsonIntArray(pb.ColliderIndices))
                  .Append("}");
                if (i + 1 < physBones.Count) sb.Append(",");
                sb.Append("\n");
            }
            sb.Append("  ],\n");

            // PhysBone Colliders
            sb.Append("  \"physBoneColliders\": [\n");
            for (int i = 0; i < colliders.Count; i++)
            {
                ExportPhysBoneColliderRecord col = colliders[i];
                sb.Append("    {\"index\": ").Append(col.Index)
                  .Append(", \"boneIndex\": ").Append(col.BoneIndex)
                  .Append(", \"humanBone\": ").Append(JsonString(col.HumanBone ?? ""))
                  .Append(", \"shapeType\": ").Append(JsonString(col.ShapeType))
                  .Append(", \"radius\": ").Append(F(col.Radius))
                  .Append(", \"height\": ").Append(F(col.Height))
                  .Append(", \"position\": ").Append(JsonVec3(col.Position))
                  .Append(", \"rotation\": ").Append(JsonQuat(col.Rotation))
                  .Append(", \"insideBounds\": ").Append(col.InsideBounds ? "true" : "false")
                  .Append("}");
                if (i + 1 < colliders.Count) sb.Append(",");
                sb.Append("\n");
            }
            sb.Append("  ],\n");

            // Full Constraints (v3: Parent, Position, Rotation, Scale, Aim)
            sb.Append("  \"constraints\": [\n");
            for (int i = 0; i < constraints.Count; i++)
            {
                ExportConstraintRecord c = constraints[i];
                sb.Append("    {\"type\": ").Append(JsonString(c.Type))
                  .Append(", \"targetBoneIndex\": ").Append(c.TargetBoneIndex)
                  .Append(", \"globalWeight\": ").Append(F(c.GlobalWeight))
                  .Append(", \"locked\": ").Append(c.Locked ? "true" : "false")
                  .Append(", \"affectsPositionAxes\": [")
                  .Append(c.AffectsPosX ? "true" : "false").Append(",")
                  .Append(c.AffectsPosY ? "true" : "false").Append(",")
                  .Append(c.AffectsPosZ ? "true" : "false").Append("]")
                  .Append(", \"affectsRotationAxes\": [")
                  .Append(c.AffectsRotX ? "true" : "false").Append(",")
                  .Append(c.AffectsRotY ? "true" : "false").Append(",")
                  .Append(c.AffectsRotZ ? "true" : "false").Append("]")
                  .Append(", \"affectsScaleAxes\": [")
                  .Append(c.AffectsScaleX ? "true" : "false").Append(",")
                  .Append(c.AffectsScaleY ? "true" : "false").Append(",")
                  .Append(c.AffectsScaleZ ? "true" : "false").Append("]")
                  .Append(", \"translationAtRest\": ").Append(JsonVec3(c.TranslationAtRest))
                  .Append(", \"rotationAtRest\": ").Append(JsonVec3(c.RotationAtRest))
                  .Append(", \"scaleAtRest\": ").Append(JsonVec3(c.ScaleAtRest))
                  .Append(", \"translationOffset\": ").Append(JsonVec3(c.TranslationOffset))
                  .Append(", \"rotationOffset\": ").Append(JsonVec3(c.RotationOffset))
                  .Append(", \"scaleOffset\": ").Append(JsonVec3(c.ScaleOffset))
                  .Append(", \"aimVector\": ").Append(JsonVec3(c.AimVector))
                  .Append(", \"upVector\": ").Append(JsonVec3(c.UpVector))
                  .Append(", \"sources\": [");
                for (int s = 0; s < c.Sources.Count; s++)
                {
                    ExportConstraintSource src = c.Sources[s];
                    sb.Append("{\"boneIndex\": ").Append(src.BoneIndex)
                      .Append(", \"weight\": ").Append(F(src.Weight))
                      .Append(", \"translationOffset\": ").Append(JsonVec3(src.TranslationOffset))
                      .Append(", \"rotationOffset\": ").Append(JsonVec3(src.RotationOffset))
                      .Append("}");
                    if (s + 1 < c.Sources.Count) sb.Append(",");
                }
                sb.Append("]}");
                if (i + 1 < constraints.Count) sb.Append(",");
                sb.Append("\n");
            }
            sb.Append("  ],\n");

            // Legacy Rotation Constraints view (backwards compatible for Rotation/Parent rotation channels)
            List<ExportConstraintRecord> rotView = new List<ExportConstraintRecord>();
            for (int i = 0; i < constraints.Count; i++)
            {
                ExportConstraintRecord c = constraints[i];
                if ((c.Type == "Rotation" || c.Type == "Parent") && (c.AffectsRotX || c.AffectsRotY || c.AffectsRotZ))
                    rotView.Add(c);
            }
            sb.Append("  \"rotationConstraints\": [\n");
            for (int i = 0; i < rotView.Count; i++)
            {
                ExportConstraintRecord rc = rotView[i];
                sb.Append("    {\"targetBoneIndex\": ").Append(rc.TargetBoneIndex)
                  .Append(", \"globalWeight\": ").Append(F(rc.GlobalWeight))
                  .Append(", \"affectsAxes\": [")
                  .Append(rc.AffectsRotX ? "true" : "false").Append(",")
                  .Append(rc.AffectsRotY ? "true" : "false").Append(",")
                  .Append(rc.AffectsRotZ ? "true" : "false").Append("]")
                  .Append(", \"sources\": [");
                for (int s = 0; s < rc.Sources.Count; s++)
                {
                    ExportConstraintSource src = rc.Sources[s];
                    sb.Append("{\"boneIndex\": ").Append(src.BoneIndex)
                      .Append(", \"weight\": ").Append(F(src.Weight)).Append("}");
                    if (s + 1 < rc.Sources.Count) sb.Append(",");
                }
                sb.Append("]}");
                if (i + 1 < rotView.Count) sb.Append(",");
                sb.Append("\n");
            }
            sb.Append("  ],\n");

            // Facial descriptor mapping (VRCAvatarDescriptor visemeBlendShapes & eyelidsBlendshapes)
            sb.Append("  \"facial\": ");
            if (facialDescriptor != null && facialDescriptor.HasAnyMapping)
            {
                sb.Append("{\n");
                sb.Append("    \"visemeMeshName\": ").Append(facialDescriptor.VisemeMeshName != null ? JsonString(facialDescriptor.VisemeMeshName) : "null").Append(",\n");
                sb.Append("    \"visemeBlendShapes\": [");
                if (facialDescriptor.VisemeBlendShapes != null)
                {
                    for (int i = 0; i < facialDescriptor.VisemeBlendShapes.Length; i++)
                    {
                        if (i > 0) sb.Append(", ");
                        sb.Append(JsonString(facialDescriptor.VisemeBlendShapes[i] ?? string.Empty));
                    }
                }
                sb.Append("],\n");
                sb.Append("    \"eyelidsMeshName\": ").Append(facialDescriptor.EyelidsMeshName != null ? JsonString(facialDescriptor.EyelidsMeshName) : "null").Append(",\n");
                sb.Append("    \"blinkBlendShape\": ").Append(facialDescriptor.BlinkBlendShape != null ? JsonString(facialDescriptor.BlinkBlendShape) : "null").Append(",\n");
                sb.Append("    \"lookUpBlendShape\": ").Append(facialDescriptor.LookUpBlendShape != null ? JsonString(facialDescriptor.LookUpBlendShape) : "null").Append(",\n");
                sb.Append("    \"lookDownBlendShape\": ").Append(facialDescriptor.LookDownBlendShape != null ? JsonString(facialDescriptor.LookDownBlendShape) : "null").Append("\n");
                sb.Append("  }\n");
            }
            else
            {
                sb.Append("null\n");
            }

            sb.Append("}\n");
            return sb.ToString();
        }

        private static object GetMemberValueReflect(object target, params string[] names)
        {
            if (target == null) return null;
            Type t = target.GetType();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            for (int i = 0; i < names.Length; i++)
            {
                FieldInfo fi = t.GetField(names[i], flags);
                if (fi != null) return fi.GetValue(target);
                PropertyInfo pi = t.GetProperty(names[i], flags);
                if (pi != null && pi.CanRead) return pi.GetValue(target, null);
            }
            return null;
        }

        private static ExportFacialDescriptorRecord ExtractFacialDescriptorInfo(GameObject avatarRoot)
        {
            ExportFacialDescriptorRecord rec = new ExportFacialDescriptorRecord();
            if (avatarRoot == null) return rec;

            try
            {
                Component descriptor = null;
                Component[] comps = avatarRoot.GetComponents<Component>();
                for (int i = 0; i < comps.Length; i++)
                {
                    if (comps[i] != null && string.Equals(comps[i].GetType().Name, "VRCAvatarDescriptor", StringComparison.Ordinal))
                    {
                        descriptor = comps[i];
                        break;
                    }
                }
                if (descriptor == null) return rec;

                SkinnedMeshRenderer visemeSmr = GetMemberValueReflect(descriptor, "VisemeSkinnedMesh", "visemeSkinnedMesh") as SkinnedMeshRenderer;
                if (visemeSmr != null)
                    rec.VisemeMeshName = visemeSmr.name;

                if (GetMemberValueReflect(descriptor, "VisemeBlendShapes", "visemeBlendShapes") is string[] rawVisemes && rawVisemes.Length > 0)
                {
                    rec.VisemeBlendShapes = new string[rawVisemes.Length];
                    for (int i = 0; i < rawVisemes.Length; i++)
                    {
                        string v = rawVisemes[i];
                        rec.VisemeBlendShapes[i] = string.IsNullOrWhiteSpace(v) ? string.Empty : v.Trim();
                    }
                }

                object eyeLook = GetMemberValueReflect(descriptor, "customEyeLookSettings", "CustomEyeLookSettings");
                if (eyeLook != null)
                {
                    SkinnedMeshRenderer eyeSmr = GetMemberValueReflect(eyeLook, "eyelidsSkinnedMesh", "EyelidsSkinnedMesh") as SkinnedMeshRenderer;
                    if (eyeSmr != null)
                        rec.EyelidsMeshName = eyeSmr.name;

                    Mesh eyeMesh = eyeSmr != null ? eyeSmr.sharedMesh : (visemeSmr != null ? visemeSmr.sharedMesh : null);
                    if (eyeMesh != null &&
                        GetMemberValueReflect(eyeLook, "eyelidsBlendshapes", "EyelidsBlendshapes") is int[] eyeIndices &&
                        eyeIndices.Length > 0)
                    {
                        int bsCount = eyeMesh.blendShapeCount;
                        string ResolveIdx(int slot)
                        {
                            if (slot >= eyeIndices.Length) return null;
                            int idx = eyeIndices[slot];
                            if (idx < 0 || idx >= bsCount) return null;
                            string n = eyeMesh.GetBlendShapeName(idx);
                            return string.IsNullOrWhiteSpace(n) ? null : n.Trim();
                        }
                        rec.BlinkBlendShape = ResolveIdx(0);
                        rec.LookUpBlendShape = ResolveIdx(1);
                        rec.LookDownBlendShape = ResolveIdx(2);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[ManikinBridge] Facial descriptor extraction skipped: " + ex.Message);
            }

            return rec;
        }

        private static string BuildListAvatarsResponse(string requestId, List<DiscoveredAvatar> avatars)
        {
            StringBuilder sb = new StringBuilder(2048);
            sb.Append("{\n");
            sb.Append("  \"requestId\": ").Append(JsonString(requestId)).Append(",\n");
            sb.Append("  \"ok\": true,\n");
            sb.Append("  \"error\": \"\",\n");
            sb.Append("  \"avatars\": [\n");
            for (int i = 0; i < avatars.Count; i++)
            {
                DiscoveredAvatar a = avatars[i];
                sb.Append("    {\"name\": ").Append(JsonString(a.Name))
                  .Append(", \"sourceType\": ").Append(JsonString(a.SourceType))
                  .Append(", \"assetPath\": ").Append(JsonString(a.AssetPath))
                  .Append(", \"hierarchyPath\": ").Append(JsonString(a.HierarchyPath))
                  .Append(", \"isActiveScene\": ").Append(a.IsActiveScene ? "true" : "false")
                  .Append("}");
                if (i + 1 < avatars.Count) sb.Append(",");
                sb.Append("\n");
            }
            sb.Append("  ]\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        private static string BuildStatusResponse(string requestId)
        {
            StringBuilder sb = new StringBuilder(256);
            sb.Append("{\n");
            sb.Append("  \"requestId\": ").Append(JsonString(requestId)).Append(",\n");
            sb.Append("  \"ok\": true,\n");
            sb.Append("  \"error\": \"\",\n");
            sb.Append("  \"bridgeVersion\": ").Append(BridgeVersion).Append(",\n");
            sb.Append("  \"pid\": ").Append(System.Diagnostics.Process.GetCurrentProcess().Id).Append(",\n");
            sb.Append("  \"resident\": ").Append(_isResidentMode ? "true" : "false").Append("\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        private static string BuildOkResponse(string requestId)
        {
            StringBuilder sb = new StringBuilder(160);
            sb.Append("{\n");
            sb.Append("  \"requestId\": ").Append(JsonString(requestId)).Append(",\n");
            sb.Append("  \"ok\": true,\n");
            sb.Append("  \"error\": \"\"\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        private static string BuildExportResponse(string requestId, string outputPath, string avatarName)
        {
            StringBuilder sb = new StringBuilder(512);
            sb.Append("{\n");
            sb.Append("  \"requestId\": ").Append(JsonString(requestId)).Append(",\n");
            sb.Append("  \"ok\": true,\n");
            sb.Append("  \"error\": \"\",\n");
            sb.Append("  \"outputPath\": ").Append(JsonString(outputPath)).Append(",\n");
            sb.Append("  \"avatarName\": ").Append(JsonString(avatarName)).Append("\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        private static string BuildErrorResponse(string requestId, string error)
        {
            StringBuilder sb = new StringBuilder(256);
            sb.Append("{\n");
            sb.Append("  \"requestId\": ").Append(JsonString(requestId)).Append(",\n");
            sb.Append("  \"ok\": false,\n");
            sb.Append("  \"error\": ").Append(JsonString(error ?? "Unknown error")).Append("\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        private static void WriteFileAtomic(string targetPath, string content)
        {
            string dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string tmpPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmpPath, content, new UTF8Encoding(false));
            if (File.Exists(targetPath))
                File.Delete(targetPath);
            File.Move(tmpPath, targetPath);
        }

        private static string JsonString(string value)
        {
            if (value == null) return "\"\"";
            StringBuilder sb = new StringBuilder(value.Length + 2);
            sb.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)c);
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static string F(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) v = 0f;
            return v.ToString("R", CultureInfo.InvariantCulture);
        }

        private static string JsonVec3(Vector3 v) => "[" + F(v.x) + "," + F(v.y) + "," + F(v.z) + "]";
        private static string JsonQuat(Quaternion q) => "[" + F(q.x) + "," + F(q.y) + "," + F(q.z) + "," + F(q.w) + "]";
        private static string JsonColor(Color c) => "[" + F(c.r) + "," + F(c.g) + "," + F(c.b) + "," + F(c.a) + "]";

        private static string JsonIntArray(List<int> list)
        {
            if (list == null || list.Count == 0) return "[]";
            StringBuilder sb = new StringBuilder(list.Count * 4 + 2);
            sb.Append('[');
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(list[i]);
            }
            sb.Append(']');
            return sb.ToString();
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Avatar";
            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            }
            return sb.ToString().Trim();
        }

        [Serializable]
        private sealed class BridgeRequest
        {
            public string requestId = "";
            public string action = "";
            public string assetPath = "";
            public string hierarchyPath = "";
            public string outputPath = "";
        }

        private sealed class DiscoveredAvatar
        {
            public string Name;
            public string SourceType;
            public string AssetPath;
            public string HierarchyPath;
            public bool IsActiveScene;
        }

        private struct ExportVertex
        {
            public Vector3 Pos;
            public Vector3 Normal;
            public Vector2 Uv;
            public int B0, B1, B2, B3;
            public float W0, W1, W2, W3;
        }

        private sealed class ExportSubMesh
        {
            public int MaterialIndex;
            public int StartVertex;
            public int VertexCount;
        }

        private sealed class ExportBlendShape
        {
            public string Name;
            public float AppliedWeight;
            public List<int> VertexIndices = new List<int>();
            public List<Vector3> PositionDeltas = new List<Vector3>();
            public List<Vector3> NormalDeltas = new List<Vector3>();
        }

        private sealed class ExportMeshRecord
        {
            public string Name;
            public string RelativePath;
            public int SourceNodeIndex;
            public bool DefaultActive;
            public bool BlendShapesPreBaked;
            public string BinaryFile;
            public string Intact1PMeshFile;
            public ExportMeshRecord Intact1PMesh;
            public List<ExportVertex> Vertices = new List<ExportVertex>();
            public List<ExportSubMesh> SubMeshes = new List<ExportSubMesh>();
            public List<ExportBlendShape> BlendShapes = new List<ExportBlendShape>();
            public int VertexCount => Vertices.Count;
        }

        private sealed class PrePreprocessIntactMeshSnapshot
        {
            public string RelativePath;
            public string CleanedName;
            public Vector3[] WorldPositions;
            public Vector3[] WorldNormals;
            public Vector2[] Uvs;
            public BoneWeight[] BoneWeights;
            public string[] BoneRelPaths;
            public string[] BoneHumanRoles;
            public bool FlipWinding;
            public List<int[]> SubMeshTriangles = new List<int[]>();
            public List<Material> SubMeshMaterials = new List<Material>();
        }

        private static readonly string[] ShrinkOrHideBlendShapeTokens = new[]
        {
            "shrink", "delete", "hide", "cull", "erase", "vanish", "invisible", "remove",
            "消去", "非表示", "縮小", "削除", "隠す"
        };

        private static bool IsShrinkOrHideBlendShapeName(string bsName)
        {
            if (string.IsNullOrWhiteSpace(bsName))
                return false;
            for (int i = 0; i < ShrinkOrHideBlendShapeTokens.Length; i++)
            {
                if (bsName.IndexOf(ShrinkOrHideBlendShapeTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static bool MaterialHasAlphaOrClippingMask(Material mat)
        {
            if (mat == null) return false;
            try
            {
                int alphaMaskMode = mat.HasProperty("_AlphaMaskMode") ? Mathf.RoundToInt(mat.GetFloat("_AlphaMaskMode")) : 0;
                Texture alphaMaskTex = mat.HasProperty("_AlphaMask") ? mat.GetTexture("_AlphaMask") : null;
                if (alphaMaskTex != null && (!mat.HasProperty("_AlphaMaskMode") || alphaMaskMode > 0))
                    return true;
                if (mat.HasProperty("_ClippingMask") && mat.GetTexture("_ClippingMask") != null)
                    return true;
                if (TryGetSavedMaterialTexture(mat, new[] { "_AlphaMask" }, allowFallbackScan: false, out _, out _, out _) &&
                    (!mat.HasProperty("_AlphaMaskMode") || alphaMaskMode > 0))
                    return true;
                if (TryGetSavedMaterialTexture(mat, new[] { "_ClippingMask" }, allowFallbackScan: false, out _, out _, out _))
                    return true;
            }
            catch { }
            return false;
        }

        private static Dictionary<string, PrePreprocessIntactMeshSnapshot> CapturePrePreprocessIntactArmSnapshots(GameObject clone)
        {
            var snapshots = new Dictionary<string, PrePreprocessIntactMeshSnapshot>(StringComparer.Ordinal);
            if (clone == null) return snapshots;

            Animator animator = clone.GetComponent<Animator>() ?? clone.GetComponentInChildren<Animator>(true);
            if (animator == null || !animator.isHuman)
                return snapshots;

            var armBoneTransforms = new HashSet<Transform>();
            var humanRoleByTransform = new Dictionary<Transform, string>();
            HumanBodyBones[] armRoles = new[]
            {
                HumanBodyBones.LeftUpperArm,
                HumanBodyBones.LeftLowerArm,
                HumanBodyBones.LeftHand,
                HumanBodyBones.RightUpperArm,
                HumanBodyBones.RightLowerArm,
                HumanBodyBones.RightHand
            };

            foreach (HumanBodyBones hb in Enum.GetValues(typeof(HumanBodyBones)))
            {
                if (hb == HumanBodyBones.LastBone) continue;
                Transform bt = animator.GetBoneTransform(hb);
                if (bt != null && !humanRoleByTransform.ContainsKey(bt))
                    humanRoleByTransform[bt] = hb.ToString();
            }

            for (int i = 0; i < armRoles.Length; i++)
            {
                Transform bt = animator.GetBoneTransform(armRoles[i]);
                if (bt != null) armBoneTransforms.Add(bt);
            }

            if (armBoneTransforms.Count == 0)
                return snapshots;

            Matrix4x4 cloneRootNormalize = Matrix4x4.TRS(clone.transform.position, clone.transform.rotation, Vector3.one).inverse;
            SkinnedMeshRenderer[] smrs = clone.GetComponentsInChildren<SkinnedMeshRenderer>(true);

            for (int sIdx = 0; sIdx < smrs.Length; sIdx++)
            {
                SkinnedMeshRenderer smr = smrs[sIdx];
                if (smr == null || smr.sharedMesh == null) continue;
                try
                {
                    if (smr.CompareTag("EditorOnly")) continue;
                }
                catch { }

                Transform[] smrBones = smr.bones;
                BoneWeight[] weights = smr.sharedMesh.boneWeights;
                if (smrBones == null || smrBones.Length == 0 || weights == null || weights.Length == 0)
                    continue;

                var armBoneLocalIndices = new HashSet<int>();
                for (int b = 0; b < smrBones.Length; b++)
                {
                    if (smrBones[b] != null && armBoneTransforms.Contains(smrBones[b]))
                        armBoneLocalIndices.Add(b);
                }

                if (armBoneLocalIndices.Count < 2)
                    continue;

                int armWeightedVerts = 0;
                for (int v = 0; v < weights.Length; v++)
                {
                    BoneWeight bw = weights[v];
                    float aw = 0f;
                    if (armBoneLocalIndices.Contains(bw.boneIndex0)) aw += bw.weight0;
                    if (armBoneLocalIndices.Contains(bw.boneIndex1)) aw += bw.weight1;
                    if (armBoneLocalIndices.Contains(bw.boneIndex2)) aw += bw.weight2;
                    if (armBoneLocalIndices.Contains(bw.boneIndex3)) aw += bw.weight3;
                    if (aw >= 0.25f) armWeightedVerts++;
                }

                if (armWeightedVerts < 30)
                    continue;

                Mesh shared = smr.sharedMesh;
                int bsCount = shared.blendShapeCount;
                float[] savedWeights = bsCount > 0 ? new float[bsCount] : null;
                int zeroedCount = 0;
                for (int b = 0; b < bsCount; b++)
                {
                    float w = smr.GetBlendShapeWeight(b);
                    savedWeights[b] = w;
                    if (Mathf.Abs(w) > 1e-4f && IsShrinkOrHideBlendShapeName(shared.GetBlendShapeName(b)))
                    {
                        smr.SetBlendShapeWeight(b, 0f);
                        zeroedCount++;
                    }
                }

                Mesh baked = new Mesh();
                try
                {
                    Vector3 lossy = smr.transform.lossyScale;
                    bool useScale = Mathf.Abs(lossy.x) > 1e-6f && Mathf.Abs(lossy.y) > 1e-6f && Mathf.Abs(lossy.z) > 1e-6f;
                    smr.BakeMesh(baked, useScale);

                    Vector3[] bakedVerts = baked.vertices;
                    Vector3[] bakedNormals = baked.normals;
                    if (bakedNormals == null || bakedNormals.Length != bakedVerts.Length)
                    {
                        baked.RecalculateNormals();
                        bakedNormals = baked.normals;
                    }

                    Matrix4x4 toWorld = cloneRootNormalize * (useScale
                        ? smr.transform.localToWorldMatrix
                        : Matrix4x4.TRS(smr.transform.position, smr.transform.rotation, Vector3.one));
                    float det = toWorld.determinant;
                    bool flipWinding = det < -1e-12f;
                    Matrix4x4 normalMatrix = Mathf.Abs(det) > 1e-12f
                        ? toWorld.inverse.transpose
                        : Matrix4x4.Rotate(Quaternion.Inverse(clone.transform.rotation) * smr.transform.rotation);

                    Vector3[] worldPos = new Vector3[bakedVerts.Length];
                    Vector3[] worldNrm = new Vector3[bakedVerts.Length];
                    for (int v = 0; v < bakedVerts.Length; v++)
                    {
                        worldPos[v] = toWorld.MultiplyPoint3x4(bakedVerts[v]);
                        Vector3 wn = normalMatrix.MultiplyVector(bakedNormals[v]);
                        worldNrm[v] = wn.sqrMagnitude > 1e-8f ? wn.normalized : Vector3.up;
                    }

                    string[] boneRelPaths = new string[smrBones.Length];
                    string[] boneHumanRoles = new string[smrBones.Length];
                    for (int b = 0; b < smrBones.Length; b++)
                    {
                        Transform bt = smrBones[b];
                        boneRelPaths[b] = bt != null ? GetRelativeTransformPath(clone.transform, bt) : "";
                        boneHumanRoles[b] = (bt != null && humanRoleByTransform.TryGetValue(bt, out string role)) ? role : "";
                    }

                    string relPath = GetRelativeTransformPath(clone.transform, smr.transform);
                    var snap = new PrePreprocessIntactMeshSnapshot
                    {
                        RelativePath = relPath,
                        CleanedName = CleanExportPartName(smr.gameObject.name, "Mesh_" + sIdx),
                        WorldPositions = worldPos,
                        WorldNormals = worldNrm,
                        Uvs = shared.uv,
                        BoneWeights = weights,
                        BoneRelPaths = boneRelPaths,
                        BoneHumanRoles = boneHumanRoles,
                        FlipWinding = flipWinding
                    };

                    int subMeshCount = Math.Max(1, shared.subMeshCount);
                    Material[] sharedMats = smr.sharedMaterials;
                    for (int sm = 0; sm < subMeshCount; sm++)
                    {
                        int[] tris = shared.GetTriangles(sm);
                        Material mat = (sharedMats != null && sm < sharedMats.Length) ? sharedMats[sm] : null;
                        if (tris == null || tris.Length < 3 || mat == null) continue;
                        snap.SubMeshTriangles.Add(tris);
                        snap.SubMeshMaterials.Add(mat);
                    }

                    if (snap.SubMeshTriangles.Count > 0)
                    {
                        snapshots[relPath] = snap;
                        Debug.Log("[ManikinBridge] Captured pre-NDMF intact 1P arm snapshot for '" + smr.gameObject.name +
                                  "' (verts=" + worldPos.Length + ", zeroedShrinkShapes=" + zeroedCount + ").");
                    }
                }
                finally
                {
                    if (savedWeights != null)
                    {
                        for (int b = 0; b < bsCount; b++)
                            smr.SetBlendShapeWeight(b, savedWeights[b]);
                    }
                    UnityEngine.Object.DestroyImmediate(baked);
                }
            }

            return snapshots;
        }

        private static void AttachIntact1PMeshSnapshots(
            Transform cloneRoot,
            Transform[] allTransforms,
            Dictionary<int, string> humanoidRoleByBoneIndex,
            List<ExportMeshRecord> meshRecords,
            Dictionary<string, PrePreprocessIntactMeshSnapshot> snapshots,
            Func<Material, int> getOrAddUnmaskedMaterial)
        {
            if (snapshots == null || snapshots.Count == 0 || meshRecords == null || meshRecords.Count == 0)
                return;

            var postPathToBoneIndex = new Dictionary<string, int>(allTransforms.Length, StringComparer.Ordinal);
            var postRoleToBoneIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < allTransforms.Length; i++)
            {
                string rp = GetRelativeTransformPath(cloneRoot, allTransforms[i]);
                if (!postPathToBoneIndex.ContainsKey(rp))
                    postPathToBoneIndex[rp] = i;
                if (humanoidRoleByBoneIndex.TryGetValue(i, out string role) && !string.IsNullOrEmpty(role) && !postRoleToBoneIndex.ContainsKey(role))
                    postRoleToBoneIndex[role] = i;
            }

            var snapshotsByName = new Dictionary<string, PrePreprocessIntactMeshSnapshot>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in snapshots)
            {
                if (!string.IsNullOrEmpty(kv.Value.CleanedName) && !snapshotsByName.ContainsKey(kv.Value.CleanedName))
                    snapshotsByName[kv.Value.CleanedName] = kv.Value;
            }

            for (int mIdx = 0; mIdx < meshRecords.Count; mIdx++)
            {
                ExportMeshRecord rec = meshRecords[mIdx];
                PrePreprocessIntactMeshSnapshot snap = null;
                if (!string.IsNullOrEmpty(rec.RelativePath))
                    snapshots.TryGetValue(rec.RelativePath, out snap);
                if (snap == null && !string.IsNullOrEmpty(rec.Name))
                    snapshotsByName.TryGetValue(rec.Name, out snap);
                if (snap == null)
                    continue;

                int[] boneRemap = new int[snap.BoneRelPaths.Length];
                for (int b = 0; b < boneRemap.Length; b++)
                {
                    if (!string.IsNullOrEmpty(snap.BoneRelPaths[b]) && postPathToBoneIndex.TryGetValue(snap.BoneRelPaths[b], out int mapped))
                        boneRemap[b] = mapped;
                    else if (!string.IsNullOrEmpty(snap.BoneHumanRoles[b]) && postRoleToBoneIndex.TryGetValue(snap.BoneHumanRoles[b], out int roleMapped))
                        boneRemap[b] = roleMapped;
                    else
                        boneRemap[b] = rec.SourceNodeIndex;
                }

                var intactRec = new ExportMeshRecord
                {
                    Name = rec.Name + "_intact1p",
                    SourceNodeIndex = rec.SourceNodeIndex,
                    DefaultActive = rec.DefaultActive,
                    BlendShapesPreBaked = true
                };

                Vector3[] posArr = snap.WorldPositions;
                Vector3[] nrmArr = snap.WorldNormals;
                Vector2[] uvArr = snap.Uvs;
                BoneWeight[] bwArr = snap.BoneWeights;
                bool hasUvs = uvArr != null && uvArr.Length == posArr.Length;
                bool hasWeights = bwArr != null && bwArr.Length == posArr.Length && boneRemap.Length > 0;

                for (int sm = 0; sm < snap.SubMeshTriangles.Count; sm++)
                {
                    int[] tris = snap.SubMeshTriangles[sm];
                    Material mat = snap.SubMeshMaterials[sm];
                    int matIdx = getOrAddUnmaskedMaterial(mat);
                    if (matIdx < 0) continue;

                    int startVert = intactRec.Vertices.Count;
                    for (int t = 0; t + 2 < tris.Length; t += 3)
                    {
                        if ((uint)tris[t] >= (uint)posArr.Length ||
                            (uint)tris[t + 1] >= (uint)posArr.Length ||
                            (uint)tris[t + 2] >= (uint)posArr.Length)
                            continue;

                        int i0 = tris[t];
                        int i1 = tris[t + (snap.FlipWinding ? 2 : 1)];
                        int i2 = tris[t + (snap.FlipWinding ? 1 : 2)];
                        if (i0 == i1 || i1 == i2 || i2 == i0) continue;

                        Vector3 wp0 = posArr[i0], wp1 = posArr[i1], wp2 = posArr[i2];
                        double e1x = (double)wp1.x - wp0.x, e1y = (double)wp1.y - wp0.y, e1z = (double)wp1.z - wp0.z;
                        double e2x = (double)wp2.x - wp0.x, e2y = (double)wp2.y - wp0.y, e2z = (double)wp2.z - wp0.z;
                        double cx = e1y * e2z - e1z * e2y;
                        double cy = e1z * e2x - e1x * e2z;
                        double cz = e1x * e2y - e1y * e2x;
                        if (cx * cx + cy * cy + cz * cz <= 1e-20)
                            continue;

                        int[] triIndices = { i0, i1, i2 };
                        for (int k = 0; k < 3; k++)
                        {
                            int vi = triIndices[k];
                            int b0 = rec.SourceNodeIndex, b1 = 0, b2 = 0, b3 = 0;
                            float w0 = 1f, w1 = 0f, w2 = 0f, w3 = 0f;
                            if (hasWeights)
                            {
                                BoneWeight bw = bwArr[vi];
                                b0 = ((uint)bw.boneIndex0 < (uint)boneRemap.Length) ? boneRemap[bw.boneIndex0] : rec.SourceNodeIndex;
                                b1 = ((uint)bw.boneIndex1 < (uint)boneRemap.Length) ? boneRemap[bw.boneIndex1] : 0;
                                b2 = ((uint)bw.boneIndex2 < (uint)boneRemap.Length) ? boneRemap[bw.boneIndex2] : 0;
                                b3 = ((uint)bw.boneIndex3 < (uint)boneRemap.Length) ? boneRemap[bw.boneIndex3] : 0;
                                w0 = bw.weight0;
                                w1 = bw.weight1;
                                w2 = bw.weight2;
                                w3 = bw.weight3;
                                float sum = w0 + w1 + w2 + w3;
                                if (sum <= 1e-5f) { b0 = rec.SourceNodeIndex; w0 = 1f; w1 = w2 = w3 = 0f; }
                            }

                            intactRec.Vertices.Add(new ExportVertex
                            {
                                Pos = posArr[vi],
                                Normal = nrmArr[vi],
                                Uv = hasUvs ? uvArr[vi] : Vector2.zero,
                                B0 = b0, B1 = b1, B2 = b2, B3 = b3,
                                W0 = w0, W1 = w1, W2 = w2, W3 = w3
                            });
                        }
                    }

                    int vertCount = intactRec.Vertices.Count - startVert;
                    if (vertCount > 0)
                    {
                        intactRec.SubMeshes.Add(new ExportSubMesh
                        {
                            MaterialIndex = matIdx,
                            StartVertex = startVert,
                            VertexCount = vertCount
                        });
                    }
                }

                if (intactRec.VertexCount > 0)
                    rec.Intact1PMesh = intactRec;
            }
        }

        private sealed class ExportMaterialRecord
        {
            public int Index;
            public string Name;
            public string TextureFile;
            public byte[] PngBytes;
            public Color BaseColor;
            public bool ForceAlphaTest;
            public string AlphaMode;
            public float AlphaCutoff;
            public int RenderQueue;
            public string CullMode;
        }

        private static string ResolveMaterialCullMode(Material mat)
        {
            if (mat == null) return "Off";
            string shaderName = mat.shader != null ? mat.shader.name : "";
            int cullVal = -1;
            if (mat.HasProperty("_Cull"))
                cullVal = Mathf.RoundToInt(mat.GetFloat("_Cull"));
            else if (mat.HasProperty("_CullMode"))
                cullVal = Mathf.RoundToInt(mat.GetFloat("_CullMode"));

            if (cullVal == 1)
                return "Front";
            if (cullVal == 0)
                return "Off";
            if (cullVal == 2)
                return "Back";

            if (shaderName.IndexOf("Outline", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Front";
            return "Off";
        }

        private static byte[] CapturePortraitThumbnailPng(
            GameObject clone,
            Transform[] allTransforms,
            Dictionary<int, string> humanoidRoleByBoneIndex)
        {
            if (clone == null || SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                return null;

            const int size = 256;
            const int portraitLayer = 31;
            var savedLayers = new Dictionary<GameObject, int>(allTransforms.Length);
            GameObject camObj = null;
            GameObject keyLightObj = null;
            GameObject fillLightObj = null;
            RenderTexture rt = null;
            Texture2D tex = null;
            RenderTexture prevActive = RenderTexture.active;

            try
            {
                Bounds bounds = new Bounds(Vector3.up * 0.9f, new Vector3(0.5f, 1.8f, 0.5f));
                bool hasBounds = false;
                Renderer[] renderers = clone.GetComponentsInChildren<Renderer>(false);
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer r = renderers[i];
                    if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                    if (!hasBounds)
                    {
                        bounds = r.bounds;
                        hasBounds = true;
                    }
                    else
                    {
                        bounds.Encapsulate(r.bounds);
                    }
                }

                float avatarHeight = hasBounds ? Mathf.Clamp(bounds.size.y, 0.4f, 3.0f) : 1.5f;
                Vector3 headPos = new Vector3(bounds.center.x, bounds.min.y + avatarHeight * 0.85f, bounds.center.z);
                Vector3 chestPos = new Vector3(bounds.center.x, bounds.min.y + avatarHeight * 0.72f, bounds.center.z);
                bool foundHead = false;
                foreach (KeyValuePair<int, string> kv in humanoidRoleByBoneIndex)
                {
                    if (kv.Key < 0 || kv.Key >= allTransforms.Length || allTransforms[kv.Key] == null) continue;
                    if (string.Equals(kv.Value, "Head", StringComparison.Ordinal))
                    {
                        headPos = allTransforms[kv.Key].position;
                        foundHead = true;
                    }
                    else if (string.Equals(kv.Value, "UpperChest", StringComparison.Ordinal) ||
                             string.Equals(kv.Value, "Chest", StringComparison.Ordinal))
                    {
                        chestPos = allTransforms[kv.Key].position;
                    }
                }

                Vector3 target = foundHead
                    ? new Vector3(headPos.x, Mathf.Lerp(chestPos.y, headPos.y, 0.78f) + avatarHeight * 0.03f, headPos.z)
                    : new Vector3(bounds.center.x, bounds.min.y + avatarHeight * 0.83f, bounds.center.z);

                float halfSpan = Mathf.Clamp(avatarHeight * 0.21f, 0.14f, 0.55f);
                const float fov = 26f;
                float distance = halfSpan / Mathf.Tan(fov * 0.5f * Mathf.Deg2Rad);

                for (int i = 0; i < allTransforms.Length; i++)
                {
                    if (allTransforms[i] == null) continue;
                    GameObject go = allTransforms[i].gameObject;
                    if (!savedLayers.ContainsKey(go))
                    {
                        savedLayers[go] = go.layer;
                        go.layer = portraitLayer;
                    }
                }

                camObj = new GameObject("__ManikinPortraitCamera");
                camObj.hideFlags = HideFlags.HideAndDontSave;
                Camera cam = camObj.AddComponent<Camera>();
                cam.enabled = false;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.10f, 0.12f, 0.18f, 0f);
                cam.cullingMask = 1 << portraitLayer;
                cam.fieldOfView = fov;
                cam.nearClipPlane = 0.03f;
                cam.farClipPlane = Mathf.Max(10f, distance * 4f);
                cam.allowHDR = false;
                cam.allowMSAA = true;
                cam.transform.position = target + new Vector3(0f, avatarHeight * 0.02f, distance);
                cam.transform.LookAt(target, Vector3.up);

                keyLightObj = new GameObject("__ManikinPortraitKeyLight");
                keyLightObj.hideFlags = HideFlags.HideAndDontSave;
                Light keyLight = keyLightObj.AddComponent<Light>();
                keyLight.type = LightType.Directional;
                keyLight.color = Color.white;
                keyLight.intensity = 1.05f;
                keyLight.shadows = LightShadows.None;
                keyLight.cullingMask = 1 << portraitLayer;
                keyLightObj.transform.rotation = Quaternion.Euler(20f, 165f, 0f);

                fillLightObj = new GameObject("__ManikinPortraitFillLight");
                fillLightObj.hideFlags = HideFlags.HideAndDontSave;
                Light fillLight = fillLightObj.AddComponent<Light>();
                fillLight.type = LightType.Directional;
                fillLight.color = new Color(0.95f, 0.96f, 1.0f, 1f);
                fillLight.intensity = 0.45f;
                fillLight.shadows = LightShadows.None;
                fillLight.cullingMask = 1 << portraitLayer;
                fillLightObj.transform.rotation = Quaternion.Euler(-10f, -150f, 0f);

                rt = RenderTexture.GetTemporary(size, size, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                cam.targetTexture = rt;
                cam.Render();

                RenderTexture.active = rt;
                tex = new Texture2D(size, size, TextureFormat.RGBA32, false, false);
                tex.ReadPixels(new Rect(0, 0, size, size), 0, 0);
                tex.Apply(false, false);
                return tex.EncodeToPNG();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[ManikinBridge] Offscreen portrait thumbnail capture skipped: " + ex.Message);
                return null;
            }
            finally
            {
                RenderTexture.active = prevActive;
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
                if (camObj != null) UnityEngine.Object.DestroyImmediate(camObj);
                if (keyLightObj != null) UnityEngine.Object.DestroyImmediate(keyLightObj);
                if (fillLightObj != null) UnityEngine.Object.DestroyImmediate(fillLightObj);
                foreach (KeyValuePair<GameObject, int> kv in savedLayers)
                {
                    if (kv.Key != null) kv.Key.layer = kv.Value;
                }
            }
        }

        private sealed class ExportPhysBoneRecord
        {
            public int RootBoneIndex;
            public List<int> IgnoreBoneIndices = new List<int>();
            public Vector3 EndpointPosition;
            public string LimitType;
            public float MaxAngleX;
            public float MaxAngleZ;
            public Vector3 LimitRotation;
            public float Pull;
            public float Spring;
            public float Stiffness;
            public float Gravity;
            public float GravityFalloff;
            public float Immobile;
            public float Radius;
            public List<int> ColliderIndices = new List<int>();
        }

        private sealed class ExportPhysBoneColliderRecord
        {
            public int Index;
            public int BoneIndex;
            public string HumanBone;
            public string ShapeType;
            public float Radius;
            public float Height;
            public Vector3 Position;
            public Quaternion Rotation;
            public bool InsideBounds;
        }

        private sealed class ExportConstraintSource
        {
            public int BoneIndex;
            public float Weight;
            public Vector3 TranslationOffset;
            public Vector3 RotationOffset;
        }

        private sealed class ExportConstraintRecord
        {
            public string Type = "Rotation";
            public int TargetBoneIndex;
            public float GlobalWeight = 1f;
            public bool Locked = true;
            public bool AffectsPosX;
            public bool AffectsPosY;
            public bool AffectsPosZ;
            public bool AffectsRotX;
            public bool AffectsRotY;
            public bool AffectsRotZ;
            public bool AffectsScaleX;
            public bool AffectsScaleY;
            public bool AffectsScaleZ;
            public Vector3 TranslationAtRest;
            public Vector3 RotationAtRest;
            public Vector3 ScaleAtRest = Vector3.one;
            public Vector3 TranslationOffset;
            public Vector3 RotationOffset;
            public Vector3 ScaleOffset = Vector3.one;
            public Vector3 AimVector = Vector3.forward;
            public Vector3 UpVector = Vector3.up;
            public List<ExportConstraintSource> Sources = new List<ExportConstraintSource>();
        }

        private sealed class ExportFacialDescriptorRecord
        {
            public string VisemeMeshName;
            public string[] VisemeBlendShapes;
            public string EyelidsMeshName;
            public string BlinkBlendShape;
            public string LookUpBlendShape;
            public string LookDownBlendShape;

            public bool HasAnyMapping
            {
                get
                {
                    if (!string.IsNullOrWhiteSpace(BlinkBlendShape) ||
                        !string.IsNullOrWhiteSpace(LookUpBlendShape) ||
                        !string.IsNullOrWhiteSpace(LookDownBlendShape))
                        return true;
                    if (VisemeBlendShapes != null)
                    {
                        for (int i = 0; i < VisemeBlendShapes.Length; i++)
                        {
                            if (!string.IsNullOrWhiteSpace(VisemeBlendShapes[i]))
                                return true;
                        }
                    }
                    return false;
                }
            }
        }
    }
}
#endif
