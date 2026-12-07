using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Manikin.Core.Models;

namespace Manikin.Core.Importers;

public sealed record UnityProjectAvatarInfo(
    string Name,
    string SourceType,
    string AssetPath,
    string HierarchyPath,
    bool IsActiveScene)
{
    private static readonly StringComparer s_naturalComparer =
        StringComparer.Create(CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

    public string EntryId => $"{SourceType}|{AssetPath}|{HierarchyPath}";
    public string DisplayName => FormatDisplayName();

    private string FormatDisplayName()
    {
        string sceneName = string.IsNullOrWhiteSpace(AssetPath)
            ? "Scene"
            : Path.GetFileNameWithoutExtension(AssetPath);
        string label = string.IsNullOrWhiteSpace(Name) ? sceneName : Name;
        if (!string.IsNullOrWhiteSpace(HierarchyPath))
        {
            int slash = HierarchyPath.LastIndexOf('/');
            if (slash > 0)
            {
                string parent = HierarchyPath[..slash];
                int prevSlash = parent.LastIndexOf('/');
                string immediateParent = prevSlash >= 0 ? parent[(prevSlash + 1)..] : parent;
                if (!string.IsNullOrWhiteSpace(immediateParent) &&
                    !string.Equals(immediateParent, Name, StringComparison.OrdinalIgnoreCase))
                {
                    label = $"{immediateParent} / {Name}";
                }
            }
        }

        string baseLabel = string.Equals(sceneName, label, StringComparison.OrdinalIgnoreCase)
            ? label
            : $"{sceneName} · {label}";
        return IsActiveScene ? $"{baseLabel}（当前场景）" : baseLabel;
    }

    public static List<UnityProjectAvatarInfo> SortSceneAvatars(IEnumerable<UnityProjectAvatarInfo> items)
    {
        if (items is null)
            return [];

        return items
            .Where(a => a is not null && string.Equals(a.SourceType, "Scene", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => a.IsActiveScene)
            .ThenBy(a => string.IsNullOrWhiteSpace(a.AssetPath) ? string.Empty : Path.GetFileNameWithoutExtension(a.AssetPath), s_naturalComparer)
            .ThenBy(a => a.DisplayName, s_naturalComparer)
            .ThenBy(a => a.AssetPath, s_naturalComparer)
            .ThenBy(a => a.HierarchyPath, s_naturalComparer)
            .ToList();
    }

    public static List<AvatarPackageEntry> SortScenePackageEntries(IEnumerable<AvatarPackageEntry> entries)
    {
        if (entries is null)
            return [];

        return entries
            .Where(e => e is not null &&
                        (string.IsNullOrWhiteSpace(e.Kind) || string.Equals(e.Kind, "Scene", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(e => e.Score >= 100)
            .ThenBy(e => string.IsNullOrWhiteSpace(e.AssetPath) ? string.Empty : Path.GetFileNameWithoutExtension(e.AssetPath), s_naturalComparer)
            .ThenBy(e => e.DisplayName, s_naturalComparer)
            .ThenBy(e => e.AssetPath, s_naturalComparer)
            .ThenBy(e => ExtractHierarchyPath(e.Id), s_naturalComparer)
            .ToList();
    }

    private static string ExtractHierarchyPath(string? entryId)
    {
        if (string.IsNullOrWhiteSpace(entryId))
            return string.Empty;
        string[] parts = entryId.Split('|', 3);
        return parts.Length == 3 ? parts[2] : entryId;
    }
}

public sealed record UnityBakeResult(
    string OutputZipPath,
    string AvatarName,
    bool UsedRunningEditorIpc,
    string? UnityEditorPath,
    string? LogFilePath,
    bool CacheHit = false);

public sealed record UnityEditorLaunchResult(
    bool AlreadyOpen,
    bool FocusedExistingWindow,
    string? UnityEditorPath,
    int? ProcessId,
    string ProjectRoot);

/// <summary>
/// Zero-friction Unity project auto-bake orchestrator.
/// Automatically injects/updates <c>Assets/Editor/ManikinBakedExporter.cs</c> (v16),
/// serves &lt;0.3s persistent cached bundles from <c>Library/ManikinCache/</c> without launching Unity,
/// and on cache miss routes requests through an open GUI Unity Editor, a lazy parent-bound resident
/// headless Unity IPC worker (shut down cleanly on project switch, <c>OpenUnityEditorInProject</c>, or Manikin exit),
/// or one-shot <c>-batchmode -quit</c> when <c>MANIKIN_DISABLE_RESIDENT_UNITY=1</c>.
/// </summary>
public sealed partial class UnityAutoBakeService
{
    public const int ExpectedBridgeVersion = 22;
    private const string EmbeddedBridgeResourceName = "UnityBridge.ManikinBakedExporter.cs";
    private const string RelativeBridgeScriptPath = "Assets/Editor/ManikinBakedExporter.cs";

    private sealed class ResidentUnityWorker
    {
        public required string ProjectRoot { get; init; }
        public required Process Process { get; init; }
        public required int Pid { get; init; }
        public required string UnityExe { get; init; }
        public required string LogPath { get; init; }
        public required bool UseNoGraphics { get; init; }
    }

    private static readonly object s_residentLock = new();
    private static ResidentUnityWorker? s_residentWorker;

    static UnityAutoBakeService()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ShutdownResidentWorker();
    }

    public static bool IsResidentModeDisabled =>
        string.Equals(Environment.GetEnvironmentVariable("MANIKIN_DISABLE_RESIDENT_UNITY")?.Trim(), "1", StringComparison.Ordinal);

    /// <summary>
    /// Cleanly shuts down any lazy resident headless Unity IPC worker spawned by this process.
    /// Safe to call multiple times (e.g. from MainWindow.OnClosed, App.OnExit, OpenUnityEditorInProject, or auto-updater restart).
    /// </summary>
    public static void ShutdownResidentWorker()
    {
        ResidentUnityWorker? worker;
        lock (s_residentLock)
        {
            worker = s_residentWorker;
            s_residentWorker = null;
        }

        if (worker is null)
            return;

        TerminateResidentWorker(worker);
    }

    internal enum BridgeRouteAction
    {
        ReuseResidentWorker,
        RestartResidentWorker,
        UseInteractiveEditorIpc,
        LaunchNewWorker
    }

    internal static BridgeRouteAction DecideBridgeRoute(
        bool hasAliveSameProjectResident,
        int? residentPid,
        bool scriptUpdated,
        int readyVersion,
        int? readyPid,
        bool hasInteractiveGuiEditor)
    {
        if (hasAliveSameProjectResident)
        {
            bool versionMatches = readyVersion >= ExpectedBridgeVersion;
            bool pidMatches = !readyPid.HasValue || !residentPid.HasValue || readyPid.Value == residentPid.Value;
            if (!scriptUpdated && versionMatches && pidMatches)
                return BridgeRouteAction.ReuseResidentWorker;
            return BridgeRouteAction.RestartResidentWorker;
        }

        return hasInteractiveGuiEditor
            ? BridgeRouteAction.UseInteractiveEditorIpc
            : BridgeRouteAction.LaunchNewWorker;
    }

    private static ResidentUnityWorker? TryGetAliveResidentWorkerForProject(string projectRoot)
    {
        string normalized = Path.GetFullPath(projectRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        lock (s_residentLock)
        {
            if (s_residentWorker is not null &&
                string.Equals(
                    s_residentWorker.ProjectRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    normalized,
                    StringComparison.OrdinalIgnoreCase) &&
                !IsProcessExitedSafe(s_residentWorker.Process))
            {
                return s_residentWorker;
            }
        }
        return null;
    }

    private static void ShutdownResidentWorkerIfDifferentProject(string projectRoot)
    {
        string normalized = Path.GetFullPath(projectRoot);
        ResidentUnityWorker? stale = null;
        lock (s_residentLock)
        {
            if (s_residentWorker is not null)
            {
                bool sameProject = string.Equals(s_residentWorker.ProjectRoot, normalized, StringComparison.OrdinalIgnoreCase);
                bool alive = !IsProcessExitedSafe(s_residentWorker.Process);
                if (!sameProject || !alive)
                {
                    stale = s_residentWorker;
                    s_residentWorker = null;
                }
            }
        }

        if (stale is not null)
            TerminateResidentWorker(stale);
    }

    private static void TerminateResidentWorker(ResidentUnityWorker worker)
    {
        try
        {
            if (!IsProcessExitedSafe(worker.Process))
            {
                try
                {
                    string bridgeDir = Path.Combine(worker.ProjectRoot, "Temp", "ManikinBridge");
                    if (Directory.Exists(bridgeDir))
                    {
                        string reqPath = Path.Combine(bridgeDir, "request.json");
                        string reqJson = SerializeBridgeRequest(Guid.NewGuid().ToString("N"), "shutdown", "", "", "");
                        WriteFileAtomic(reqPath, reqJson);
                    }
                }
                catch { }

                try
                {
                    if (!worker.Process.WaitForExit(2000))
                    {
                        worker.Process.Kill(entireProcessTree: true);
                        try { worker.Process.WaitForExit(5000); } catch { }
                    }
                }
                catch
                {
                    try
                    {
                        worker.Process.Kill(entireProcessTree: true);
                        worker.Process.WaitForExit(5000);
                    }
                    catch { }
                }
            }
        }
        finally
        {
            try
            {
                string markerPath = Path.Combine(worker.ProjectRoot, "Temp", "ManikinBridge", "bridge_ready.txt");
                var info = ReadBridgeReadyInfo(worker.ProjectRoot);
                if (info.Pid == worker.Pid && File.Exists(markerPath))
                    File.Delete(markerPath);
            }
            catch { }

            try { worker.Process.Dispose(); } catch { }

            WaitForUnityLockfileReleased(worker.ProjectRoot, timeoutMs: 5000);
        }
    }

    internal static bool WaitForUnityLockfileReleased(string projectRoot, int timeoutMs = 5000)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
            return true;

        string lockFile = Path.Combine(projectRoot, "Temp", "UnityLockfile");
        var deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(0, timeoutMs));
        while (true)
        {
            if (!File.Exists(lockFile))
                return true;

            try
            {
                using var fs = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            if (DateTime.UtcNow >= deadline)
                return false;

            Thread.Sleep(100);
        }
    }

    private static bool IsProcessExitedSafe(Process proc)
    {
        try { return proc.HasExited; }
        catch { return true; }
    }

    public static bool IsUnityProjectDirectory(string? path)
        => ResolveUnityProjectRoot(path) is not null;

    /// <summary>
    /// Resolves a Unity project root directory from either the project root itself
    /// or its <c>Assets</c> subdirectory. Returns null if not a valid Unity project.
    /// </summary>
    public static string? ResolveUnityProjectRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return null;

        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (HasUnityProjectMarkers(full))
            return full;

        if (string.Equals(Path.GetFileName(full), "Assets", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Directory.GetParent(full)?.FullName;
            if (!string.IsNullOrWhiteSpace(parent) && HasUnityProjectMarkers(parent))
                return parent;
        }

        return null;
    }

    private static bool HasUnityProjectMarkers(string dir)
    {
        return Directory.Exists(Path.Combine(dir, "Assets")) &&
               Directory.Exists(Path.Combine(dir, "ProjectSettings"));
    }

    /// <summary>
    /// Idempotently installs or updates <c>Assets/Editor/ManikinBakedExporter.cs</c> from embedded resources.
    /// Returns true if the file was created or modified.
    /// </summary>
    public static bool EnsureBridgeScriptInstalled(string projectRoot)
    {
        string scriptContent = LoadEmbeddedBridgeScript();
        string targetPath = Path.Combine(projectRoot, "Assets", "Editor", "ManikinBakedExporter.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

        if (File.Exists(targetPath))
        {
            string existing = File.ReadAllText(targetPath, Encoding.UTF8);
            if (string.Equals(existing, scriptContent, StringComparison.Ordinal))
                return false;
        }

        File.WriteAllText(targetPath, scriptContent, new UTF8Encoding(false));
        return true;
    }

    public static string LoadEmbeddedBridgeScript()
    {
        var asm = typeof(UnityAutoBakeService).Assembly;
        using Stream? s = asm.GetManifestResourceStream(EmbeddedBridgeResourceName);
        if (s is null)
            throw new InvalidOperationException($"Embedded Unity bridge resource '{EmbeddedBridgeResourceName}' not found.");
        using var sr = new StreamReader(s, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    /// <summary>
    /// Parses <c>m_EditorVersion</c> from <c>ProjectSettings/ProjectVersion.txt</c>.
    /// </summary>
    public static string? ReadProjectUnityVersion(string projectRoot)
    {
        string versionFile = Path.Combine(projectRoot, "ProjectSettings", "ProjectVersion.txt");
        if (!File.Exists(versionFile))
            return null;

        foreach (string line in File.ReadLines(versionFile))
        {
            var m = EditorVersionRegex().Match(line);
            if (m.Success)
                return m.Groups[1].Value.Trim();
        }
        return null;
    }

    /// <summary>
    /// Detects whether an interactive GUI Unity Editor process currently has <paramref name="projectRoot"/> open
    /// by checking <c>Temp/UnityLockfile</c>, bridge marker mode/PID, and (on Windows) whether a visible
    /// interactive Unity window actually exists—explicitly excluding Manikin's own resident worker and
    /// headless/orphan <c>-batchmode</c> or child-process residual locks.
    /// </summary>
    public static bool IsUnityEditorRunningForProject(string projectRoot, out int? bridgePid)
    {
        bridgePid = null;
        if (string.IsNullOrWhiteSpace(projectRoot))
            return false;

        var (_, readyPid, readyMode) = ReadBridgeReadyDetails(projectRoot);
        int? ownResidentPid = TryGetAliveResidentWorkerForProject(projectRoot)?.Pid;

        string lockFile = Path.Combine(projectRoot, "Temp", "UnityLockfile");
        bool lockFileExists = File.Exists(lockFile);
        bool lockFileHeldByOs = false;
        if (lockFileExists)
        {
            try
            {
                using var fs = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                lockFileHeldByOs = false;
            }
            catch (IOException)
            {
                lockFileHeldByOs = true;
            }
            catch (UnauthorizedAccessException)
            {
                lockFileHeldByOs = true;
            }
        }

        int? resolvedVisiblePid = null;
        bool isInteractive = EvaluateInteractiveEditorLockState(
            lockFileExists: lockFileExists,
            lockFileHeldByOs: lockFileHeldByOs,
            readyMode: readyMode,
            readyPid: readyPid,
            ownResidentPid: ownResidentPid,
            isWindows: OperatingSystem.IsWindows(),
            isPidAlive: IsProcessAlive,
            hasVisibleWindow: pid => pid == Environment.ProcessId || HasVisibleMainWindow(pid),
            findVisibleUnityPidForProject: () =>
            {
                resolvedVisiblePid = FindVisibleUnityEditorPidForProject(projectRoot);
                return resolvedVisiblePid;
            },
            hasAnyVisibleUnityWindow: HasAnyVisibleUnityEditorWindow);

        if (isInteractive)
            bridgePid = resolvedVisiblePid ?? readyPid;

        return isInteractive;
    }

    internal static bool EvaluateInteractiveEditorLockState(
        bool lockFileExists,
        bool lockFileHeldByOs,
        string? readyMode,
        int? readyPid,
        int? ownResidentPid,
        bool isWindows,
        Func<int, bool> isPidAlive,
        Func<int, bool> hasVisibleWindow,
        Func<int?> findVisibleUnityPidForProject,
        Func<bool> hasAnyVisibleUnityWindow)
    {
        // Never misclassify Manikin's own resident worker or any Mode=Resident headless worker as a GUI Editor.
        if (string.Equals(readyMode, "Resident", StringComparison.OrdinalIgnoreCase))
            return false;

        if (ownResidentPid is int rp && readyPid == rp)
            return false;

        if (!lockFileExists)
            return false;

        if (!lockFileHeldByOs)
        {
            // Lockfile is not exclusively held by OS.
            // On macOS/Linux (advisory locks) or unit tests with Mode=Editor & live PID, honor live Editor PID.
            if (readyPid is int pid && pid != ownResidentPid && isPidAlive(pid))
            {
                if (!isWindows)
                    return true;
                return hasVisibleWindow(pid);
            }
            return false;
        }

        // Lockfile IS held by an OS process.
        if (!isWindows)
            return true;

        // On Windows, verify that a real visible interactive GUI Unity Editor exists instead of blindly
        // assuming IOException == GUI Editor (which misclassifies headless -batchmode or leaked child locks).
        if (readyPid is int lockOwnerPid && lockOwnerPid != ownResidentPid && isPidAlive(lockOwnerPid))
        {
            if (hasVisibleWindow(lockOwnerPid))
                return true;

            // The recorded bridge PID is alive but has no visible window (headless/zombie):
            // only treat as interactive GUI if another visible Unity window explicitly matches this project.
            return findVisibleUnityPidForProject() is not null;
        }

        // No live bridgePid recorded (e.g. fresh project opened in GUI Unity before bridge installed,
        // or crashed headless Unity whose child process inherited UnityLockfile).
        if (findVisibleUnityPidForProject() is not null)
            return true;

        // If there are zero visible Unity windows on the machine at all, the lock CANNOT be a GUI Editor.
        return hasAnyVisibleUnityWindow();
    }

    /// <summary>
    /// Cleans up stale <c>Temp/UnityLockfile</c>, stale <c>bridge_ready.txt</c>, or orphan headless
    /// (windowless) Unity processes holding a project lock when no interactive GUI Unity Editor is open.
    /// Returns true if any residual lock or headless process was cleaned up.
    /// </summary>
    internal static bool TryCleanupHeadlessResidualLock(string projectRoot, IProgress<string>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
            return false;

        string lockFile = Path.Combine(projectRoot, "Temp", "UnityLockfile");
        string markerPath = Path.Combine(projectRoot, "Temp", "ManikinBridge", "bridge_ready.txt");
        if (!File.Exists(lockFile) && !File.Exists(markerPath))
            return false;

        // Never touch an interactive GUI Unity Editor or our own currently tracked resident worker.
        if (TryGetAliveResidentWorkerForProject(projectRoot) is not null)
            return false;
        if (IsUnityEditorRunningForProject(projectRoot, out _))
            return false;

        bool cleaned = false;
        var (_, readyPid, readyMode) = ReadBridgeReadyDetails(projectRoot);
        bool isResidentMarker = string.Equals(readyMode, "Resident", StringComparison.OrdinalIgnoreCase);

        // 1. If bridge_ready.txt points to a live headless/resident PID (no visible window), terminate its process tree.
        if (readyPid is int pid && pid != Environment.ProcessId && IsProcessAlive(pid))
        {
            bool shouldKill = isResidentMarker || (OperatingSystem.IsWindows() && !HasVisibleMainWindow(pid));
            if (shouldKill)
            {
                progress?.Report($"检测到残留无窗口后台 Unity 进程 (PID {pid})，正在自动清理以释放工程锁...");
                if (TryKillProcessTree(pid))
                    cleaned = true;
            }
        }

        // 2. If lockfile is still held on Windows and no visible GUI Unity Editor exists, terminate orphan windowless Unity.exe processes.
        if (OperatingSystem.IsWindows() && File.Exists(lockFile) && !WaitForUnityLockfileReleased(projectRoot, timeoutMs: 800))
        {
            if (FindVisibleUnityEditorPidForProject(projectRoot) is null && !HasAnyVisibleUnityEditorWindow())
            {
                foreach (int headlessPid in FindWindowlessUnityProcessIds())
                {
                    if (headlessPid == Environment.ProcessId)
                        continue;
                    progress?.Report($"检测到无窗口残留 Unity 进程 (PID {headlessPid}) 占用工程锁，正在清理...");
                    if (TryKillProcessTree(headlessPid))
                        cleaned = true;
                }

                WaitForUnityLockfileReleased(projectRoot, timeoutMs: 5000);
            }
        }

        // 3. Remove stale bridge_ready.txt and unlocked stale UnityLockfile.
        bool lockReleased = !File.Exists(lockFile) || WaitForUnityLockfileReleased(projectRoot, timeoutMs: 500);
        if (lockReleased)
        {
            if (File.Exists(markerPath) && (isResidentMarker || readyPid is null || !IsProcessAlive(readyPid.Value)))
            {
                try
                {
                    File.Delete(markerPath);
                    cleaned = true;
                }
                catch { }
            }

            if (File.Exists(lockFile))
            {
                try
                {
                    File.Delete(lockFile);
                    cleaned = true;
                }
                catch { }
            }
        }

        return cleaned;
    }

    /// <summary>
    /// Locates the best matching Unity Editor executable on this machine for <paramref name="targetVersion"/>.
    /// Checks custom override, UNITY_EDITOR_PATH, Unity Hub editors.json, and standard Hub/Editor install paths.
    /// </summary>
    public static string? FindUnityEditorExecutable(string? targetVersion = null, string? customUnityExePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customUnityExePath) && File.Exists(customUnityExePath))
            return customUnityExePath;

        string? envPath = Environment.GetEnvironmentVariable("UNITY_EDITOR_PATH");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            return envPath;

        var candidates = new List<(string Version, string ExePath)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string version, string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;
            string full = Path.GetFullPath(exePath);
            if (seen.Add(full))
                candidates.Add((version, full));
        }

        if (OperatingSystem.IsWindows())
        {
            // 1. Unity Hub editors.json / editors-v2.json
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(appData))
            {
                string hubDir = Path.Combine(appData, "UnityHub");
                TryCollectFromUnityHubJson(Path.Combine(hubDir, "editors-v2.json"), AddCandidate);
                TryCollectFromUnityHubJson(Path.Combine(hubDir, "editors.json"), AddCandidate);
            }

            // 2. Standard Hub & standalone paths across fixed drives
            var rootsToScan = new List<string>();
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(progFiles))
            {
                rootsToScan.Add(Path.Combine(progFiles, "Unity", "Hub", "Editor"));
                AddCandidate(string.Empty, Path.Combine(progFiles, "Unity", "Editor", "Unity.exe"));
            }

            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                string root = drive.RootDirectory.FullName;
                rootsToScan.Add(Path.Combine(root, "Program Files", "Unity", "Hub", "Editor"));
                rootsToScan.Add(Path.Combine(root, "Unity", "Hub", "Editor"));
                rootsToScan.Add(Path.Combine(root, "UnityHub", "Editor"));
                AddCandidate(string.Empty, Path.Combine(root, "Program Files", "Unity", "Editor", "Unity.exe"));
            }

            foreach (string hubEditorRoot in rootsToScan.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(hubEditorRoot)) continue;
                try
                {
                    foreach (string verDir in Directory.EnumerateDirectories(hubEditorRoot))
                    {
                        string ver = Path.GetFileName(verDir);
                        string exe = Path.Combine(verDir, "Editor", "Unity.exe");
                        AddCandidate(ver, exe);
                    }
                }
                catch { }
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            const string macHub = "/Applications/Unity/Hub/Editor";
            if (Directory.Exists(macHub))
            {
                foreach (string verDir in Directory.EnumerateDirectories(macHub))
                {
                    string ver = Path.GetFileName(verDir);
                    AddCandidate(ver, Path.Combine(verDir, "Unity.app", "Contents", "MacOS", "Unity"));
                }
            }
            AddCandidate(string.Empty, "/Applications/Unity/Unity.app/Contents/MacOS/Unity");
        }
        else
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string linuxHub = Path.Combine(home, "Unity", "Hub", "Editor");
            if (Directory.Exists(linuxHub))
            {
                foreach (string verDir in Directory.EnumerateDirectories(linuxHub))
                {
                    string ver = Path.GetFileName(verDir);
                    AddCandidate(ver, Path.Combine(verDir, "Editor", "Unity"));
                }
            }
        }

        if (candidates.Count == 0)
            return null;

        // 1. Exact version match
        if (!string.IsNullOrWhiteSpace(targetVersion))
        {
            var exact = candidates.FirstOrDefault(c =>
                string.Equals(c.Version, targetVersion, StringComparison.OrdinalIgnoreCase));
            if (exact.ExePath is not null)
                return exact.ExePath;

            // 2. Same major.minor (e.g. 2022.3.*)
            string? majorMinor = ExtractMajorMinor(targetVersion);
            if (!string.IsNullOrWhiteSpace(majorMinor))
            {
                var sameMinor = candidates
                    .Where(c => string.Equals(ExtractMajorMinor(c.Version), majorMinor, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(c => c.Version, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (sameMinor.ExePath is not null)
                    return sameMinor.ExePath;
            }
        }

        // 3. Fallback: prefer Unity 2022.3.* first, else highest version string
        var preferred2022 = candidates
            .Where(c => c.Version.StartsWith("2022.3.", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.Version, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (preferred2022.ExePath is not null)
            return preferred2022.ExePath;

        return candidates
            .OrderByDescending(c => c.Version, StringComparer.OrdinalIgnoreCase)
            .First().ExePath;
    }

    public static IReadOnlyList<UnityProjectAvatarInfo> DiscoverAvatarsFast(string projectPath)
        => UnityYamlAvatarScanner.DiscoverAvatars(projectPath);

    /// <summary>
    /// Fast, zero-Unity-launch check for whether a valid <c>Library/ManikinCache</c> bundle
    /// already exists for the specified Unity project and avatar entry.
    /// </summary>
    public static bool HasWarmCache(string? projectPath, string? entryId, string? displayName = null)
    {
        string? projectRoot = ResolveUnityProjectRoot(projectPath);
        if (string.IsNullOrWhiteSpace(projectRoot))
            return false;

        string name = !string.IsNullOrWhiteSpace(displayName)
            ? displayName
            : Path.GetFileName(projectRoot);
        return UnityBakeCache.TryGetCachedBundle(
            projectRoot,
            entryId ?? string.Empty,
            name,
            out _,
            out _,
            ExpectedBridgeVersion);
    }

    public async Task<IReadOnlyList<UnityProjectAvatarInfo>> ListAvatarsAsync(
        string projectPath,
        string? customUnityExePath = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        string projectRoot = ResolveUnityProjectRoot(projectPath)
            ?? throw new DirectoryNotFoundException($"Not a valid Unity project directory: '{projectPath}'.");

        // Fast path: when Unity Editor is NOT open on this project, scan YAML files directly (<0.1s)
        // instead of paying a cold Unity.exe -batchmode -quit startup just to list avatars.
        if (!IsUnityEditorRunningForProject(projectRoot, out _))
        {
            progress?.Report("正在快速扫描 Unity 工程角色列表...");
            var fastAvatars = await Task.Run(() => UnityYamlAvatarScanner.DiscoverAvatars(projectRoot), ct)
                .ConfigureAwait(false);
            if (fastAvatars.Count > 0)
            {
                progress?.Report($"已快速发现 {fastAvatars.Count} 个场景角色");
                return UnityProjectAvatarInfo.SortSceneAvatars(fastAvatars);
            }
        }

        var (respDoc, _, _, _) = await SendBridgeRequestAsync(
            projectRoot,
            action: "list_avatars",
            assetPath: "",
            hierarchyPath: "",
            outputPath: "",
            customUnityExePath,
            progress,
            ct).ConfigureAwait(false);

        using (respDoc)
        {
            var root = respDoc.RootElement;
            EnsureResponseOk(root);

            var list = new List<UnityProjectAvatarInfo>();
            if (root.TryGetProperty("avatars", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var elem in arr.EnumerateArray())
                {
                    list.Add(new UnityProjectAvatarInfo(
                        Name: elem.TryGetProperty("name", out var nP) ? (nP.GetString() ?? "Avatar") : "Avatar",
                        SourceType: elem.TryGetProperty("sourceType", out var sP) ? (sP.GetString() ?? "Scene") : "Scene",
                        AssetPath: elem.TryGetProperty("assetPath", out var aP) ? (aP.GetString() ?? "") : "",
                        HierarchyPath: elem.TryGetProperty("hierarchyPath", out var hP) ? (hP.GetString() ?? "") : "",
                        IsActiveScene: elem.TryGetProperty("isActiveScene", out var actP) && actP.ValueKind == JsonValueKind.True));
                }
            }
            return UnityProjectAvatarInfo.SortSceneAvatars(list);
        }
    }

    public Task<UnityBakeResult> BakeFromUnityProject(
        string projectPath,
        UnityProjectAvatarInfo? avatar = null,
        string? outputZipPath = null,
        string? customUnityExePath = null,
        IProgress<string>? progress = null,
        bool forceRebake = false,
        CancellationToken ct = default)
        => ExportAvatarAsync(projectPath, avatar, outputZipPath, customUnityExePath, progress, ct, forceRebake);

    public async Task<UnityBakeResult> ExportAvatarAsync(
        string projectPath,
        UnityProjectAvatarInfo? avatar = null,
        string? outputZipPath = null,
        string? customUnityExePath = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        bool forceRebake = false)
    {
        string projectRoot = ResolveUnityProjectRoot(projectPath)
            ?? throw new DirectoryNotFoundException($"Not a valid Unity project directory: '{projectPath}'.");

        string cacheEntryKey = avatar?.EntryId ?? string.Empty;
        string cacheDisplayName = avatar?.Name ?? Path.GetFileName(projectRoot);

        // Fast persistent cache path (<0.3s, zero Unity.exe launch).
        // Bypass disk-mtime cache reads when an interactive Unity Editor has this project open
        // so unsaved in-memory Scene / BlendShape / MA edits always export fresh via live Editor IPC.
        bool bypassCacheForInteractiveEditor = ShouldBypassCacheForInteractiveEditor(projectRoot);
        if (!forceRebake &&
            !bypassCacheForInteractiveEditor &&
            UnityBakeCache.TryGetCachedBundle(
                projectRoot,
                cacheEntryKey,
                cacheDisplayName,
                out string cachedZipPath,
                out string? cachedAvatarName,
                ExpectedBridgeVersion))
        {
            progress?.Report(UnityBakeCache.CacheHitProgressMessage);
            string finalPath = cachedZipPath;
            if (!string.IsNullOrWhiteSpace(outputZipPath))
            {
                string requestedPath = Path.GetFullPath(outputZipPath);
                if (!string.Equals(requestedPath, Path.GetFullPath(cachedZipPath), StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(requestedPath)!);
                    string tmp = requestedPath + ".tmp." + Guid.NewGuid().ToString("N");
                    File.Copy(cachedZipPath, tmp, overwrite: true);
                    File.Move(tmp, requestedPath, overwrite: true);
                    finalPath = requestedPath;
                }
            }

            string resolvedName = !string.IsNullOrWhiteSpace(cachedAvatarName)
                ? cachedAvatarName
                : cacheDisplayName;
            return new UnityBakeResult(
                finalPath,
                resolvedName,
                UsedRunningEditorIpc: false,
                UnityEditorPath: null,
                LogFilePath: null,
                CacheHit: true);
        }

        string resolvedOutput = !string.IsNullOrWhiteSpace(outputZipPath)
            ? Path.GetFullPath(outputZipPath)
            : Path.Combine(
                Path.GetTempPath(),
                "ManikinUnityBake",
                $"{SanitizeFileName(cacheDisplayName)}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.manikin.zip");

        Directory.CreateDirectory(Path.GetDirectoryName(resolvedOutput)!);

        var (respDoc, usedIpc, unityExe, logPath) = await SendBridgeRequestAsync(
            projectRoot,
            action: "export_avatar",
            assetPath: avatar?.AssetPath ?? "",
            hierarchyPath: avatar?.HierarchyPath ?? "",
            outputPath: resolvedOutput,
            customUnityExePath,
            progress,
            ct).ConfigureAwait(false);

        using (respDoc)
        {
            var root = respDoc.RootElement;
            EnsureResponseOk(root);

            string outPath = root.TryGetProperty("outputPath", out var oP) && !string.IsNullOrWhiteSpace(oP.GetString())
                ? oP.GetString()!
                : resolvedOutput;
            string avatarName = root.TryGetProperty("avatarName", out var aP) && !string.IsNullOrWhiteSpace(aP.GetString())
                ? aP.GetString()!
                : cacheDisplayName;

            if (!File.Exists(outPath))
                throw new FileNotFoundException($"Unity reported export success but output bundle was not found at '{outPath}'.", outPath);

            string returnedPath = outPath;
            try
            {
                if (UnityBakeCache.IsValidCachedBundle(outPath, ExpectedBridgeVersion))
                {
                    string storedCachePath = UnityBakeCache.StoreBundleAtomic(
                        projectRoot,
                        cacheEntryKey,
                        cacheDisplayName,
                        outPath,
                        ExpectedBridgeVersion);
                    if (string.IsNullOrWhiteSpace(outputZipPath))
                        returnedPath = storedCachePath;
                }
            }
            catch
            {
                // Non-fatal: return freshly baked output even if cache persistence fails (e.g. read-only Library)
            }

            return new UnityBakeResult(returnedPath, avatarName, usedIpc, unityExe, logPath, CacheHit: false);
        }
    }

    /// <summary>
    /// Synchronous convenience wrapper for CLI / <see cref="AvatarImporterFactory"/> to auto-bake
    /// and import a Unity project directory into an <see cref="AvatarScene"/>.
    /// </summary>
    public AvatarScene ImportUnityProject(
        string projectPath,
        string? entryId = null,
        string? customUnityExePath = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        bool forceRebake = false)
    {
        // Fast persistent cache bypass: when !forceRebake and entryId is a full SourceType|AssetPath|HierarchyPath,
        // probe UnityBakeCache directly BEFORE launching/querying Unity via ListAvatarsAsync,
        // unless an interactive Unity Editor currently has the project open (unsaved in-memory edits).
        if (!forceRebake && TryParseExplicitEntryId(entryId, out UnityProjectAvatarInfo? explicitEntry))
        {
            string? projectRoot = ResolveUnityProjectRoot(projectPath);
            if (!string.IsNullOrWhiteSpace(projectRoot) &&
                !ShouldBypassCacheForInteractiveEditor(projectRoot) &&
                UnityBakeCache.TryGetCachedBundle(
                    projectRoot,
                    explicitEntry!.EntryId,
                    explicitEntry.Name,
                    out string fastCachedZip,
                    out string? fastCachedName,
                    ExpectedBridgeVersion))
            {
                progress?.Report(UnityBakeCache.CacheHitProgressMessage);
                string resolvedName = !string.IsNullOrWhiteSpace(fastCachedName) ? fastCachedName : explicitEntry.Name;
                progress?.Report($"Loading baked avatar bundle '{resolvedName}'...");
                var fastImporter = new ManikinBakedImporter();
                var fastScene = fastImporter.Import(fastCachedZip);
                fastScene.SourcePath = projectPath;
                fastScene.SelectedEntryId = explicitEntry.EntryId;
                fastScene.Diagnostics.Add($"Unity auto-bake cache hit -> {fastCachedZip} (skipped ListAvatarsAsync IPC)");
                return fastScene;
            }
        }

        IReadOnlyList<UnityProjectAvatarInfo> allAvatars = [];
        try
        {
            allAvatars = ListAvatarsAsync(projectPath, customUnityExePath, progress, ct).GetAwaiter().GetResult();
        }
        catch
        {
            // Fallback to direct export if listing failed but an explicit entryId was provided
            if (string.IsNullOrWhiteSpace(entryId))
                throw;
        }

        UnityProjectAvatarInfo? chosen = null;
        if (!string.IsNullOrWhiteSpace(entryId))
        {
            if (int.TryParse(entryId.Trim(), out int idx) && idx >= 0 && idx < allAvatars.Count)
            {
                chosen = allAvatars[idx];
            }
            else
            {
                chosen = allAvatars.FirstOrDefault(a =>
                    string.Equals(a.EntryId, entryId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a.AssetPath, entryId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a.Name, entryId, StringComparison.OrdinalIgnoreCase));
            }

            if (chosen is null && TryParseExplicitEntryId(entryId, out UnityProjectAvatarInfo? parsedFallback))
            {
                chosen = parsedFallback;
            }
        }
        else if (allAvatars.Count > 0)
        {
            chosen = allAvatars.FirstOrDefault(a => a.IsActiveScene) ?? allAvatars[0];
        }

        var bake = ExportAvatarAsync(projectPath, chosen, outputZipPath: null, customUnityExePath, progress, ct, forceRebake)
            .GetAwaiter().GetResult();

        progress?.Report($"Loading baked avatar bundle '{bake.AvatarName}'...");
        var importer = new ManikinBakedImporter();
        var scene = importer.Import(bake.OutputZipPath);
        scene.SourcePath = projectPath;
        scene.SelectedEntryId = chosen?.EntryId;
        foreach (var av in allAvatars)
        {
            scene.AvailableEntries.Add(new AvatarPackageEntry
            {
                Id = av.EntryId,
                DisplayName = av.DisplayName,
                AssetPath = av.AssetPath,
                Kind = av.SourceType,
                Score = av.IsActiveScene ? 100 : 75
            });
        }
        scene.Diagnostics.Add(bake.CacheHit
            ? "Loaded from persistent local bake cache (<0.3s, zero Unity launch)."
            : $"Auto-baked via Unity ({(bake.UsedRunningEditorIpc ? "Running Editor IPC" : "Headless Batchmode")}).");
        return scene;
    }

    internal static bool TryParseExplicitEntryId(string? entryId, out UnityProjectAvatarInfo? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(entryId))
            return false;

        string[] parts = entryId.Split('|', 3);
        if (parts.Length != 3 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
            return false;

        string hierarchy = parts[2].Trim();
        string displayName = !string.IsNullOrWhiteSpace(hierarchy)
            ? hierarchy.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? Path.GetFileNameWithoutExtension(parts[1])
            : Path.GetFileNameWithoutExtension(parts[1]);

        entry = new UnityProjectAvatarInfo(
            Name: displayName,
            SourceType: parts[0].Trim(),
            AssetPath: parts[1].Trim(),
            HierarchyPath: hierarchy,
            IsActiveScene: false);
        return true;
    }

    private async Task<(JsonDocument Response, bool UsedIpc, string? UnityExe, string? LogPath)> SendBridgeRequestAsync(
        string projectRoot,
        string action,
        string assetPath,
        string hierarchyPath,
        string outputPath,
        string? customUnityExePath,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        progress?.Report($"Syncing Manikin UnityBridge v{ExpectedBridgeVersion} script into Assets/Editor/...");
        bool scriptUpdated = EnsureBridgeScriptInstalled(projectRoot);

        // Shut down any dead resident worker or resident worker belonging to a different Unity project
        // before probing lock state or launching a new Unity instance.
        ShutdownResidentWorkerIfDifferentProject(projectRoot);

        string requestId = Guid.NewGuid().ToString("N");

        // 1. Check whether our own resident headless worker for this exact project is alive.
        var aliveResident = TryGetAliveResidentWorkerForProject(projectRoot);
        var (readyVer, readyPid, _) = ReadBridgeReadyDetails(projectRoot);
        bool interactiveEditorOpen = aliveResident is null && IsUnityEditorRunningForProject(projectRoot, out _);

        var route = DecideBridgeRoute(
            hasAliveSameProjectResident: aliveResident is not null,
            residentPid: aliveResident?.Pid,
            scriptUpdated: scriptUpdated,
            readyVersion: readyVer,
            readyPid: readyPid,
            hasInteractiveGuiEditor: interactiveEditorOpen);

        if (route == BridgeRouteAction.ReuseResidentWorker && aliveResident is not null)
        {
            progress?.Report("复用常驻无窗口 Unity 烘焙服务，正在执行极速烘焙...");
            var residentDoc = await SendIpcToResidentWorkerAsync(
                aliveResident, requestId, action, assetPath, hierarchyPath, outputPath, progress, ct).ConfigureAwait(false);
            return (residentDoc, true, aliveResident.UnityExe, aliveResident.LogPath);
        }

        if (route == BridgeRouteAction.RestartResidentWorker)
        {
            progress?.Report($"桥接脚本已更新至 v{ExpectedBridgeVersion}，正在重启常驻无窗口 Unity 服务...");
            ShutdownResidentWorker();
        }

        // 2. Before checking interactive GUI Editor IPC, clean up any orphan headless/residual lock
        //    so a stale -batchmode or leaked child-process handle never triggers a bogus GUI wait.
        TryCleanupHeadlessResidualLock(projectRoot, progress);

        bool editorOpen = IsUnityEditorRunningForProject(projectRoot, out int? bridgePid);

        if (editorOpen)
        {
            progress?.Report("Detected live Unity IPC; executing fast bake via Temp/ManikinBridge...");
            var resp = await ExecuteViaRunningEditorIpcAsync(
                projectRoot, requestId, action, assetPath, hierarchyPath, outputPath,
                scriptUpdated, bridgePid, progress, ct).ConfigureAwait(false);
            return (resp, true, null, null);
        }
        else
        {
            string? projectVer = ReadProjectUnityVersion(projectRoot);
            string? unityExe = FindUnityEditorExecutable(projectVer, customUnityExePath);
            if (string.IsNullOrWhiteSpace(unityExe))
            {
                throw new InvalidOperationException(
                    $"Unity Editor not found for project version '{projectVer ?? "unknown"}'. " +
                    "Install Unity via Unity Hub or set UNITY_EDITOR_PATH.");
            }

            if (IsResidentModeDisabled)
            {
                progress?.Report($"Launching Unity headless batchmode ({projectVer ?? Path.GetFileName(unityExe)})...");
                var (resp, logPath) = await ExecuteViaBatchmodeAsync(
                    projectRoot, unityExe, requestId, action, assetPath, hierarchyPath, outputPath,
                    progress, ct).ConfigureAwait(false);
                return (resp, false, unityExe, logPath);
            }

            progress?.Report($"Launching lazy resident headless Unity IPC worker ({projectVer ?? Path.GetFileName(unityExe)})...");
            var (resDoc, resLogPath) = await ExecuteViaResidentWorkerAsync(
                projectRoot, unityExe, requestId, action, assetPath, hierarchyPath, outputPath,
                progress, ct).ConfigureAwait(false);
            return (resDoc, true, unityExe, resLogPath);
        }
    }

    private static async Task<(JsonDocument Response, string LogPath)> ExecuteViaResidentWorkerAsync(
        string projectRoot,
        string unityExe,
        string requestId,
        string action,
        string assetPath,
        string hierarchyPath,
        string outputPath,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        bool preferGpu = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
        if (preferGpu)
        {
            var (gpuWorker, gpuLog, gpuExit) = await TryLaunchResidentWorkerAsync(
                projectRoot, unityExe, useNoGraphics: false, progress, ct).ConfigureAwait(false);
            if (gpuWorker is not null)
            {
                var doc = await SendIpcToResidentWorkerAsync(
                    gpuWorker, requestId, action, assetPath, hierarchyPath, outputPath, progress, ct).ConfigureAwait(false);
                return (doc, gpuLog);
            }

            var (gpuCompileError, gpuSummary) = AnalyzeBatchFailureLog(gpuLog);
            if (gpuCompileError || !string.Equals(action, "discover", StringComparison.OrdinalIgnoreCase))
                throw BuildBatchFailureException(gpuExit, gpuLog, gpuSummary, projectRoot);

            progress?.Report($"Resident GPU headless worker exited ({gpuExit}); retrying discovery with -nographics...");
        }

        var (ngWorker, ngLog, ngExit) = await TryLaunchResidentWorkerAsync(
            projectRoot, unityExe, useNoGraphics: true, progress, ct).ConfigureAwait(false);
        if (ngWorker is not null)
        {
            var doc = await SendIpcToResidentWorkerAsync(
                ngWorker, requestId, action, assetPath, hierarchyPath, outputPath, progress, ct).ConfigureAwait(false);
            return (doc, ngLog);
        }

        var (_, ngSummary) = AnalyzeBatchFailureLog(ngLog);
        throw BuildBatchFailureException(ngExit, ngLog, ngSummary, projectRoot);
    }

    private static async Task<(ResidentUnityWorker? Worker, string LogPath, int ExitCode)> TryLaunchResidentWorkerAsync(
        string projectRoot,
        string unityExe,
        bool useNoGraphics,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        string normalizedRoot = Path.GetFullPath(projectRoot);
        string workDir = Path.Combine(Path.GetTempPath(), "ManikinUnityBridge", "resident_" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(workDir);
        string logPath = Path.Combine(workDir, "unity_batch.log");

        // Remove stale marker so we wait strictly for this child PID's bridge_ready.txt
        string bridgeDir = Path.Combine(normalizedRoot, "Temp", "ManikinBridge");
        string markerPath = Path.Combine(bridgeDir, "bridge_ready.txt");
        try { if (File.Exists(markerPath)) File.Delete(markerPath); } catch { }

        string gfxFlag = useNoGraphics ? "-nographics " : "";
        string args =
            $"-batchmode {gfxFlag}" +
            $"-projectPath \"{normalizedRoot}\" " +
            $"-logFile \"{logPath}\" " +
            $"-executeMethod Manikin.UnityBridge.ManikinBakedExporter.RunResidentFromCommandLine " +
            $"-manikinParentPid {Environment.ProcessId}";

        var psi = new ProcessStartInfo
        {
            FileName = unityExe,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start resident Unity process: '{unityExe}'.");

        long lastLogPos = 0;
        var throttleState = new LogProgressThrottleState();
        var startupDeadline = DateTime.UtcNow.AddMinutes(10);

        while (DateTime.UtcNow < startupDeadline)
        {
            if (ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                proc.Dispose();
                ct.ThrowIfCancellationRequested();
            }

            lastLogPos = PumpUnityLogProgress(logPath, lastLogPos, progress, throttleState);

            if (proc.HasExited)
            {
                PumpUnityLogProgress(logPath, lastLogPos, progress, throttleState);
                int code = proc.ExitCode;
                proc.Dispose();
                return (null, logPath, code);
            }

            var ready = ReadBridgeReadyInfo(normalizedRoot);
            if (ready.Version >= ExpectedBridgeVersion && ready.Pid == proc.Id)
            {
                // Verify IPC responds to ping before declaring worker ready
                bool pingOk = await PingResidentWorkerAsync(normalizedRoot, proc, logPath, lastLogPos, progress, throttleState, ct)
                    .ConfigureAwait(false);
                if (pingOk)
                {
                    var worker = new ResidentUnityWorker
                    {
                        ProjectRoot = normalizedRoot,
                        Process = proc,
                        Pid = proc.Id,
                        UnityExe = unityExe,
                        LogPath = logPath,
                        UseNoGraphics = useNoGraphics
                    };
                    lock (s_residentLock)
                    {
                        s_residentWorker = worker;
                    }
                    progress?.Report("Unity 常驻烘焙服务已就绪，正在执行烘焙...");
                    return (worker, logPath, 0);
                }

                if (proc.HasExited)
                {
                    int code = proc.ExitCode;
                    proc.Dispose();
                    return (null, logPath, code);
                }
            }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }

        try { proc.Kill(entireProcessTree: true); } catch { }
        proc.Dispose();
        throw new TimeoutException($"Timed out waiting for resident Unity IPC worker to initialize. Log: {logPath}");
    }

    private static async Task<bool> PingResidentWorkerAsync(
        string projectRoot,
        Process proc,
        string logPath,
        long lastLogPos,
        IProgress<string>? progress,
        LogProgressThrottleState throttleState,
        CancellationToken ct)
    {
        string bridgeDir = Path.Combine(projectRoot, "Temp", "ManikinBridge");
        string reqPath = Path.Combine(bridgeDir, "request.json");
        string respPath = Path.Combine(bridgeDir, "response.json");
        string pingId = "ping_" + Guid.NewGuid().ToString("N")[..8];

        try { if (File.Exists(respPath)) File.Delete(respPath); } catch { }
        WriteFileAtomic(reqPath, SerializeBridgeRequest(pingId, "ping", "", "", ""));

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            lastLogPos = PumpUnityLogProgress(logPath, lastLogPos, progress, throttleState);
            if (proc.HasExited)
                return false;

            if (File.Exists(respPath))
            {
                try
                {
                    string json = await File.ReadAllTextAsync(respPath, Encoding.UTF8, ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("requestId", out var rId) &&
                        string.Equals(rId.GetString(), pingId, StringComparison.Ordinal))
                    {
                        try { File.Delete(respPath); } catch { }
                        return doc.RootElement.TryGetProperty("ok", out var okP) && okP.ValueKind == JsonValueKind.True;
                    }
                }
                catch (IOException) { }
            }

            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        return false;
    }

    private static async Task<JsonDocument> SendIpcToResidentWorkerAsync(
        ResidentUnityWorker worker,
        string requestId,
        string action,
        string assetPath,
        string hierarchyPath,
        string outputPath,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        string bridgeDir = Path.Combine(worker.ProjectRoot, "Temp", "ManikinBridge");
        Directory.CreateDirectory(bridgeDir);
        string reqPath = Path.Combine(bridgeDir, "request.json");
        string respPath = Path.Combine(bridgeDir, "response.json");

        try { if (File.Exists(respPath)) File.Delete(respPath); } catch { }
        WriteFileAtomic(reqPath, SerializeBridgeRequest(requestId, action, assetPath, hierarchyPath, outputPath));

        long lastLogPos = File.Exists(worker.LogPath) ? new FileInfo(worker.LogPath).Length : 0;
        var throttleState = new LogProgressThrottleState();
        var deadline = DateTime.UtcNow.AddMinutes(8);

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            lastLogPos = PumpUnityLogProgress(worker.LogPath, lastLogPos, progress, throttleState);

            if (File.Exists(respPath))
            {
                try
                {
                    string json = await File.ReadAllTextAsync(respPath, Encoding.UTF8, ct).ConfigureAwait(false);
                    var doc = JsonDocument.Parse(json);
                    if (!doc.RootElement.TryGetProperty("requestId", out var rId) ||
                        string.IsNullOrEmpty(rId.GetString()) ||
                        string.Equals(rId.GetString(), requestId, StringComparison.Ordinal))
                    {
                        try { File.Delete(respPath); } catch { }
                        return doc;
                    }
                    doc.Dispose();
                }
                catch (IOException) { }
            }

            if (IsProcessExitedSafe(worker.Process))
            {
                PumpUnityLogProgress(worker.LogPath, lastLogPos, progress, throttleState);
                int exitCode = 1;
                try { exitCode = worker.Process.ExitCode; } catch { }
                ShutdownResidentWorker();
                var (_, summary) = AnalyzeBatchFailureLog(worker.LogPath);
                throw BuildBatchFailureException(exitCode, worker.LogPath, summary, worker.ProjectRoot);
            }

            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        throw new TimeoutException(
            $"Timed out waiting for resident Unity IPC worker to execute '{action}'. Log: {worker.LogPath}");
    }

    private static async Task<JsonDocument> ExecuteViaRunningEditorIpcAsync(
        string projectRoot,
        string requestId,
        string action,
        string assetPath,
        string hierarchyPath,
        string outputPath,
        bool scriptUpdated,
        int? bridgePid,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        string bridgeDir = Path.Combine(projectRoot, "Temp", "ManikinBridge");
        Directory.CreateDirectory(bridgeDir);

        string reqPath = Path.Combine(bridgeDir, "request.json");
        string respPath = Path.Combine(bridgeDir, "response.json");

        // If script was just installed/updated or bridge version isn't loaded yet, nudge GUI Unity Editor to recompile
        var readyInfo = ReadBridgeReadyInfo(projectRoot);
        if (scriptUpdated || readyInfo.Version < ExpectedBridgeVersion)
        {
            progress?.Report($"检测到已打开 Unity 编辑器，请切回 Unity 窗口触发一次脚本刷新即可联动秒导 (ManikinBakedExporter v{ExpectedBridgeVersion})...");
            if (OperatingSystem.IsWindows())
                TryNudgeUnityWindowRefresh(projectRoot, bridgePid);

            var recompileDeadline = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < recompileDeadline)
            {
                ct.ThrowIfCancellationRequested();

                if (bridgePid is int watchedPid && !IsProcessAlive(watchedPid) && !IsUnityEditorRunningForProject(projectRoot, out _))
                {
                    throw new InvalidOperationException(
                        "检测到外部 Unity 编辑器进程已退出，IPC 脚本刷新已中断。请重试以自动走后台烘焙通道。");
                }

                readyInfo = ReadBridgeReadyInfo(projectRoot);
                if (readyInfo.Version >= ExpectedBridgeVersion && !scriptUpdated)
                    break;

                string markerPath = Path.Combine(bridgeDir, "bridge_ready.txt");
                if (readyInfo.Version >= ExpectedBridgeVersion &&
                    File.Exists(markerPath) &&
                    File.GetLastWriteTimeUtc(markerPath) >= File.GetLastWriteTimeUtc(Path.Combine(projectRoot, "Assets", "Editor", "ManikinBakedExporter.cs")))
                {
                    break;
                }

                await Task.Delay(350, ct).ConfigureAwait(false);
            }
        }

        // Clear stale response
        try { if (File.Exists(respPath)) File.Delete(respPath); } catch { }

        string reqJson = SerializeBridgeRequest(requestId, action, assetPath, hierarchyPath, outputPath);
        WriteFileAtomic(reqPath, reqJson);

        progress?.Report($"Waiting for Unity Editor to execute '{action}'...");
        var startUtc = DateTime.UtcNow;
        var handshakeDeadline = startUtc.AddSeconds(90);
        var executionDeadline = startUtc.AddMinutes(3);
        bool nudgedAgain = false;

        while (DateTime.UtcNow < executionDeadline)
        {
            ct.ThrowIfCancellationRequested();

            if (File.Exists(respPath))
            {
                try
                {
                    string json = await File.ReadAllTextAsync(respPath, Encoding.UTF8, ct).ConfigureAwait(false);
                    var doc = JsonDocument.Parse(json);
                    if (!doc.RootElement.TryGetProperty("requestId", out var rId) ||
                        string.IsNullOrEmpty(rId.GetString()) ||
                        string.Equals(rId.GetString(), requestId, StringComparison.Ordinal))
                    {
                        try { File.Delete(respPath); } catch { }
                        return doc;
                    }
                    doc.Dispose();
                }
                catch (IOException)
                {
                    // Still being finalized
                }
            }

            if (bridgePid is int watchedPid && !IsProcessAlive(watchedPid) && !IsUnityEditorRunningForProject(projectRoot, out _))
            {
                throw new InvalidOperationException(
                    $"检测到外部 Unity 编辑器进程 (PID {watchedPid}) 已关闭，等待执行 '{action}' 已中断。请重试以自动走后台烘焙通道。");
            }

            bool requestStillUnclaimed = File.Exists(reqPath);
            if (requestStillUnclaimed && DateTime.UtcNow >= handshakeDeadline)
            {
                throw new TimeoutException(
                    $"检测到已打开 Unity 编辑器窗口，但 90 秒内未响应 IPC 请求 '{action}'。请切回 Unity 窗口确认未处于编译报错、弹窗阻塞或 Play 模式，并检查 Console 中 Assets/Editor/ManikinBakedExporter.cs。");
            }

            // If request hasn't been picked up after 4 seconds on Windows, send one gentle WM_ACTIVATEAPP nudge
            if (!nudgedAgain && OperatingSystem.IsWindows() && requestStillUnclaimed && DateTime.UtcNow > startUtc.AddSeconds(4))
            {
                nudgedAgain = true;
                TryNudgeUnityWindowRefresh(projectRoot, bridgePid);
            }

            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        throw new TimeoutException(
            $"已向 Unity 编辑器发送 '{action}' 请求但执行超过 3 分钟未完成，请切回 Unity 窗口查看 Console 日志或进度弹窗。");
    }

    private static async Task<(JsonDocument Response, string LogPath)> ExecuteViaBatchmodeAsync(
        string projectRoot,
        string unityExe,
        string requestId,
        string action,
        string assetPath,
        string hierarchyPath,
        string outputPath,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        // Prefer headless -batchmode WITHOUT -nographics on Windows/macOS so ComputeShader & RenderTexture
        // passes (TexTransTool, lilToon, Graphics.Blit) run on the real GPU while keeping zero UI windows.
        bool preferGpu = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
        if (preferGpu)
        {
            var (gpuDoc, gpuLog, gpuExit) = await RunSingleBatchAttemptAsync(
                projectRoot, unityExe, requestId, action, assetPath, hierarchyPath, outputPath,
                useNoGraphics: false, progress, ct).ConfigureAwait(false);
            if (gpuDoc is not null)
                return (gpuDoc, gpuLog);

            var (gpuCompileError, gpuSummary) = AnalyzeBatchFailureLog(gpuLog);
            if (gpuCompileError || !string.Equals(action, "discover", StringComparison.OrdinalIgnoreCase))
            {
                throw BuildBatchFailureException(gpuExit, gpuLog, gpuSummary, projectRoot);
            }

            progress?.Report($"Headless GPU batchmode exited ({gpuExit}); retrying discovery with -nographics...");
        }

        var (doc, logPath, exitCode) = await RunSingleBatchAttemptAsync(
            projectRoot, unityExe, requestId + "_ng", action, assetPath, hierarchyPath, outputPath,
            useNoGraphics: true, progress, ct).ConfigureAwait(false);
        if (doc is not null)
            return (doc, logPath);

        var (_, ngSummary) = AnalyzeBatchFailureLog(logPath);
        throw BuildBatchFailureException(exitCode, logPath, ngSummary, projectRoot);
    }

    private static readonly System.Text.RegularExpressions.Regex CsErrorLineRegex =
        new(@"error CS\d+:.*", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    internal static (bool IsScriptCompileError, string? Summary) AnalyzeBatchFailureLog(string logPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
                return (false, null);

            return AnalyzeBatchFailureLogLines(File.ReadLines(logPath));
        }
        catch
        {
            return (false, null);
        }
    }

    internal static (bool IsScriptCompileError, string? Summary) AnalyzeBatchFailureLogText(string logContent)
    {
        if (string.IsNullOrEmpty(logContent))
            return (false, null);

        return AnalyzeBatchFailureLogLines(logContent.Split('\n'));
    }

    public static string LastUnityBatchErrorLogPath =>
        Path.Combine(Path.GetTempPath(), "ManikinUnityBake", "last_unity_batch_error.log");

    internal static string? PreserveFailureBatchLog(string? logPath)
    {
        if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
            return null;

        try
        {
            string target = LastUnityBatchErrorLogPath;
            string? dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string fullSrc = Path.GetFullPath(logPath);
            string fullDst = Path.GetFullPath(target);
            if (!string.Equals(fullSrc, fullDst, StringComparison.OrdinalIgnoreCase))
            {
                using var src = new FileStream(fullSrc, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var dst = new FileStream(fullDst, FileMode.Create, FileAccess.Write, FileShare.Read);
                src.CopyTo(dst);
            }

            return target;
        }
        catch
        {
            return null;
        }
    }

    private static (bool IsScriptCompileError, string? Summary) AnalyzeBatchFailureLogLines(IEnumerable<string> lines)
    {
        bool isCompileError = false;
        var csErrors = new List<string>(2);
        string? compileFallbackSummary = null;
        string? lockOrLicenseSummary = null;
        string? packageErrorSummary = null;
        string? abortSummary = null;
        string? exceptionOrFatalSummary = null;
        bool captureNextLineForAbort = false;
        bool captureNextLineForCompilerOutput = false;

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (captureNextLineForAbort)
            {
                captureNextLineForAbort = false;
                abortSummary = abortSummary is null ? line : $"{abortSummary} {line}";
            }

            if (captureNextLineForCompilerOutput)
            {
                captureNextLineForCompilerOutput = false;
                if (!line.StartsWith("---", StringComparison.Ordinal))
                {
                    compileFallbackSummary ??= line;
                }
            }

            if (csErrors.Count < 2 && CsErrorLineRegex.IsMatch(line))
            {
                isCompileError = true;
                csErrors.Add(line);
                continue;
            }

            if (line.Contains("Scripts have compiler errors", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Assembly has reference to non-existent assembly", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Compilation failed:", StringComparison.OrdinalIgnoreCase))
            {
                isCompileError = true;
                compileFallbackSummary ??= line;
                continue;
            }

            if (line.Contains("CompilerOutput:", StringComparison.OrdinalIgnoreCase))
            {
                captureNextLineForCompilerOutput = true;
                continue;
            }

            if (lockOrLicenseSummary is null &&
                (line.Contains("Multiple Unity instances", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("another Unity instance is running", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("No valid Unity Editor license found", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("License is not active", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("Failed to activate/update license", StringComparison.OrdinalIgnoreCase)))
            {
                lockOrLicenseSummary = line;
                continue;
            }

            if (packageErrorSummary is null &&
                (line.Contains("An error occurred while resolving packages:", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("Project has invalid dependencies", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("Package Manager Error", StringComparison.OrdinalIgnoreCase)))
            {
                packageErrorSummary = line;
                continue;
            }

            if (abortSummary is null &&
                line.Contains("Aborting batchmode due to failure:", StringComparison.OrdinalIgnoreCase))
            {
                abortSummary = line;
                if (line.EndsWith(":", StringComparison.Ordinal))
                    captureNextLineForAbort = true;
                continue;
            }

            if (exceptionOrFatalSummary is null &&
                (line.Contains("executeMethod class", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("executeMethod method", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("Unhandled exception", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("Exception:", StringComparison.Ordinal) ||
                 line.Contains("Fatal error", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("Crash!!!", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("Failed to initialize graphics", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("Out of memory", StringComparison.OrdinalIgnoreCase)))
            {
                exceptionOrFatalSummary = line;
            }
        }

        string? csErrorSummary = csErrors.Count > 0 ? string.Join(" | ", csErrors) : null;
        string? summary = csErrorSummary
            ?? compileFallbackSummary
            ?? lockOrLicenseSummary
            ?? packageErrorSummary
            ?? abortSummary
            ?? exceptionOrFatalSummary;
        return (isCompileError, summary);
    }

    internal static InvalidOperationException BuildBatchFailureException(
        int exitCode,
        string logPath,
        string? summary,
        string? projectRoot = null)
    {
        string? preservedLogPath = PreserveFailureBatchLog(logPath);
        string logTail = ReadLogTail(logPath, maxLines: 25);
        string combined = $"{summary}\n{logTail}";
        string logDisplay = !string.IsNullOrWhiteSpace(preservedLogPath)
            ? $"{preservedLogPath} (source: {logPath})"
            : logPath;

        bool isMultiInstance =
            combined.Contains("another Unity instance is running", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Multiple Unity instances", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(projectRoot) && IsUnityEditorRunningForProject(projectRoot, out _));

        if (isMultiInstance)
        {
            return new InvalidOperationException(
                "该 Unity 工程正在编辑器窗口中打开（若刚更新 Manikin，请切回 Unity 窗口聚焦刷新一次脚本即可双开直连；或先关闭 Unity 窗口再试）。\n" +
                $"Unity batchmode exited with code {exitCode}. Log: {logDisplay}");
        }

        if (!string.IsNullOrWhiteSpace(summary) &&
            (CsErrorLineRegex.IsMatch(summary) ||
             summary.Contains("Scripts have compiler errors", StringComparison.OrdinalIgnoreCase) ||
             summary.Contains("Assembly has reference to non-existent assembly", StringComparison.OrdinalIgnoreCase) ||
             summary.Contains("Compilation failed:", StringComparison.OrdinalIgnoreCase)))
        {
            return new InvalidOperationException(
                $"Unity 工程存在脚本编译报错，请先在 Unity Console 修复：{summary}\n" +
                $"Unity batchmode exited with code {exitCode}. Log: {logDisplay}\n{logTail}");
        }

        if (!string.IsNullOrWhiteSpace(summary) &&
            (summary.Contains("An error occurred while resolving packages:", StringComparison.OrdinalIgnoreCase) ||
             summary.Contains("Project has invalid dependencies", StringComparison.OrdinalIgnoreCase) ||
             summary.Contains("Package Manager Error", StringComparison.OrdinalIgnoreCase)))
        {
            return new InvalidOperationException(
                $"Unity 工程包依赖解析失败（请先用 VCC 或 Unity 编辑器打开工程修复缺失依赖）：{summary}\n" +
                $"Unity batchmode exited with code {exitCode}. Log: {logDisplay}\n{logTail}");
        }

        string hint = logTail.Contains("No valid Unity Editor license found", StringComparison.OrdinalIgnoreCase) ||
                      logTail.Contains("License is not active", StringComparison.OrdinalIgnoreCase)
            ? "\nHint: Unity Editor license is not active or has expired. Open Unity Hub to sign in / refresh your license, then retry."
            : "";
        if (!string.IsNullOrWhiteSpace(summary))
        {
            return new InvalidOperationException(
                $"Unity 批处理烘焙异常中止（code {exitCode}）：{summary}{hint}\n" +
                $"Log: {logDisplay}\n{logTail}");
        }

        return new InvalidOperationException(
            $"Unity batchmode exited with code {exitCode} without writing a response.{hint}\n" +
            $"Log: {logDisplay}\n{logTail}");
    }

    private static async Task<(JsonDocument? Response, string LogPath, int ExitCode)> RunSingleBatchAttemptAsync(
        string projectRoot,
        string unityExe,
        string attemptId,
        string action,
        string assetPath,
        string hierarchyPath,
        string outputPath,
        bool useNoGraphics,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        string workDir = Path.Combine(Path.GetTempPath(), "ManikinUnityBridge", attemptId);
        Directory.CreateDirectory(workDir);

        string reqPath = Path.Combine(workDir, "request.json");
        string respPath = Path.Combine(workDir, "response.json");
        string logPath = Path.Combine(workDir, "unity_batch.log");

        // serialize with original logical requestId if suffixed
        string reqIdBase = attemptId.EndsWith("_ng", StringComparison.Ordinal)
            ? attemptId[..^3]
            : attemptId;
        File.WriteAllText(reqPath, SerializeBridgeRequest(reqIdBase, action, assetPath, hierarchyPath, outputPath), new UTF8Encoding(false));

        string gfxFlag = useNoGraphics ? "-nographics " : "";
        string args =
            $"-batchmode {gfxFlag}-quit " +
            $"-projectPath \"{projectRoot}\" " +
            $"-logFile \"{logPath}\" " +
            $"-executeMethod Manikin.UnityBridge.ManikinBakedExporter.BatchProcessFromCommandLine " +
            $"-manikinRequest \"{reqPath}\" " +
            $"-manikinResponse \"{respPath}\"";

        var psi = new ProcessStartInfo
        {
            FileName = unityExe,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start Unity process: '{unityExe}'.");

        long lastLogPos = 0;
        var throttleState = new LogProgressThrottleState();
        try
        {
            while (!proc.HasExited)
            {
                if (ct.IsCancellationRequested)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    ct.ThrowIfCancellationRequested();
                }

                lastLogPos = PumpUnityLogProgress(logPath, lastLogPos, progress, throttleState);
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
            throw;
        }

        PumpUnityLogProgress(logPath, lastLogPos, progress, throttleState);

        if (File.Exists(respPath))
        {
            string respJson = await File.ReadAllTextAsync(respPath, Encoding.UTF8, ct).ConfigureAwait(false);
            return (JsonDocument.Parse(respJson), logPath, proc.ExitCode);
        }

        return (null, logPath, proc.ExitCode);
    }

    internal sealed class LogProgressThrottleState
    {
        public long LastThrottledReportTimestamp { get; set; }
        public string? LastReportedMessage { get; set; }
    }

    internal static long PumpUnityLogProgress(
        string logPath,
        long offset,
        IProgress<string>? progress,
        LogProgressThrottleState? throttleState = null,
        int minAssetReportIntervalMs = 250)
    {
        if (progress is null || !File.Exists(logPath))
            return offset;

        throttleState ??= new LogProgressThrottleState();

        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length <= offset) return offset;
            fs.Seek(offset, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, Encoding.UTF8);

            string? latestThrottledMsg = null;
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (!TryFormatUnityLogProgressLine(line, out string? formatted, out bool isHighPriority) ||
                    string.IsNullOrWhiteSpace(formatted))
                {
                    continue;
                }

                if (isHighPriority)
                {
                    if (!string.Equals(formatted, throttleState.LastReportedMessage, StringComparison.Ordinal))
                    {
                        progress.Report(formatted);
                        throttleState.LastReportedMessage = formatted;
                        throttleState.LastThrottledReportTimestamp = Stopwatch.GetTimestamp();
                    }
                    latestThrottledMsg = null;
                }
                else
                {
                    latestThrottledMsg = formatted;
                }
            }

            if (!string.IsNullOrWhiteSpace(latestThrottledMsg) &&
                !string.Equals(latestThrottledMsg, throttleState.LastReportedMessage, StringComparison.Ordinal))
            {
                double elapsedMs = throttleState.LastThrottledReportTimestamp == 0
                    ? double.MaxValue
                    : Stopwatch.GetElapsedTime(throttleState.LastThrottledReportTimestamp).TotalMilliseconds;
                if (elapsedMs >= minAssetReportIntervalMs)
                {
                    progress.Report(latestThrottledMsg);
                    throttleState.LastReportedMessage = latestThrottledMsg;
                    throttleState.LastThrottledReportTimestamp = Stopwatch.GetTimestamp();
                }
            }

            return fs.Position;
        }
        catch
        {
            return offset;
        }
    }

    /// <summary>
    /// Formats a single <c>unity_batch.log</c> line into a concise, human-readable progress message.
    /// Returns false for noisy or irrelevant lines.
    /// </summary>
    public static bool TryFormatUnityLogProgressLine(string? rawLine, out string? message, out bool isHighPriority)
    {
        message = null;
        isHighPriority = false;
        if (string.IsNullOrWhiteSpace(rawLine))
            return false;

        string line = rawLine.Trim();

        // 1. Bridge status lines (highest priority)
        if (line.Contains("[ManikinBridge]", StringComparison.OrdinalIgnoreCase))
        {
            isHighPriority = true;
            if (line.Contains("Running NDMF", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Exporting", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("OnPreprocessAvatar", StringComparison.OrdinalIgnoreCase))
            {
                message = "VRCSDK 角色预处理进行中...";
                return true;
            }
            message = line;
            return true;
        }

        // 2. NDMF pass / framework lines
        if (line.Contains("[NDMF]", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("nadena.dev.ndmf", StringComparison.OrdinalIgnoreCase) &&
            (line.Contains("Running pass", StringComparison.OrdinalIgnoreCase) ||
             line.Contains("BuildFramework", StringComparison.OrdinalIgnoreCase) ||
             line.Contains("AvatarProcessor", StringComparison.OrdinalIgnoreCase)))
        {
            isHighPriority = true;
            message = $"VRCSDK 角色预处理进行中: {ShortenProgressDetail(line, 68)}";
            return true;
        }

        // 3. Script compilation lines
        if (line.Contains("DisplayProgressbar: Compiling Scripts", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("AssetDatabase: script compilation", StringComparison.OrdinalIgnoreCase) ||
            (line.StartsWith("Compiling ", StringComparison.OrdinalIgnoreCase) &&
             !line.StartsWith("[Performance]", StringComparison.OrdinalIgnoreCase)))
        {
            isHighPriority = true;
            message = "Unity 正在编译脚本...";
            return true;
        }

        // 4. AssetDatabase initial refresh
        if (line.Contains("Application.AssetDatabase Initial Refresh Start", StringComparison.OrdinalIgnoreCase))
        {
            isHighPriority = true;
            message = "Unity 正在初始化资源缓存...";
            return true;
        }

        // 5. Asset import lines: "Start importing <path> using Guid(...)"
        if (line.StartsWith("Start importing ", StringComparison.OrdinalIgnoreCase))
        {
            int usingIdx = line.IndexOf(" using Guid(", StringComparison.OrdinalIgnoreCase);
            string assetPath = usingIdx > 16
                ? line[16..usingIdx].Trim()
                : line[16..].Trim();

            if (string.IsNullOrWhiteSpace(assetPath))
                return false;

            if (assetPath.Contains("nadena.dev.ndmf/__Generated", StringComparison.OrdinalIgnoreCase))
            {
                message = $"VRCSDK 角色预处理临时资源: {ShortenAssetPath(assetPath)}";
            }
            else
            {
                message = $"Unity 正在导入缓存: {ShortenAssetPath(assetPath)}";
            }
            isHighPriority = false;
            return true;
        }

        return false;
    }

    private static string ShortenAssetPath(string path, int maxLen = 58)
    {
        string normalized = path.Replace('\\', '/').Trim();
        if (normalized.Length <= maxLen)
            return normalized;

        int firstSlash = normalized.IndexOf('/');
        int lastSlash = normalized.LastIndexOf('/');
        if (firstSlash > 0 && lastSlash > firstSlash)
        {
            string prefix = normalized[..firstSlash];
            string fileName = normalized[(lastSlash + 1)..];
            string compact = $"{prefix}/.../{fileName}";
            if (compact.Length <= maxLen)
                return compact;
        }

        return "..." + normalized[^(maxLen - 3)..];
    }

    private static string ShortenProgressDetail(string text, int maxLen)
    {
        return text.Length <= maxLen ? text : text[..(maxLen - 3)] + "...";
    }

    private static string ReadLogTail(string logPath, int maxLines)
    {
        if (!File.Exists(logPath)) return "(no log file)";
        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            var queue = new Queue<string>(maxLines + 1);
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (queue.Count == maxLines)
                    queue.Dequeue();
                queue.Enqueue(line);
            }
            return queue.Count > 0 ? string.Join(Environment.NewLine, queue) : "(empty log file)";
        }
        catch (Exception ex)
        {
            return $"(unable to read log file: {ex.Message})";
        }
    }

    private static void EnsureResponseOk(JsonElement root)
    {
        bool ok = root.TryGetProperty("ok", out var okP) && okP.ValueKind == JsonValueKind.True;
        if (!ok)
        {
            string err = root.TryGetProperty("error", out var errP) ? (errP.GetString() ?? "Unknown Unity bridge error.") : "Unknown Unity bridge error.";
            throw new InvalidOperationException($"Unity bridge error: {err}");
        }
    }

    private static string SerializeBridgeRequest(string requestId, string action, string assetPath, string hierarchyPath, string outputPath)
    {
        return JsonSerializer.Serialize(new
        {
            requestId,
            action,
            assetPath,
            hierarchyPath,
            outputPath
        });
    }

    private static void WriteFileAtomic(string targetPath, string content)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, targetPath, overwrite: true);
    }

    /// <summary>
    /// Returns true when an interactive GUI Unity Editor currently has <paramref name="projectRoot"/> open
    /// (excluding Manikin's own background headless resident worker), indicating that disk-mtime cache reads
    /// should be bypassed so unsaved in-memory Scene / BlendShape / Modular Avatar edits export fresh via IPC.
    /// </summary>
    internal static bool ShouldBypassCacheForInteractiveEditor(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
            return false;

        int? residentPid = null;
        string normalizedRoot = Path.GetFullPath(projectRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        lock (s_residentLock)
        {
            if (s_residentWorker is not null &&
                string.Equals(s_residentWorker.ProjectRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    if (!s_residentWorker.Process.HasExited)
                        residentPid = s_residentWorker.Pid;
                }
                catch { }
            }
        }

        var (_, readyPid, readyMode) = ReadBridgeReadyDetails(projectRoot);
        if (string.Equals(readyMode, "Resident", StringComparison.OrdinalIgnoreCase))
            return false;

        if (IsUnityEditorRunningForProject(projectRoot, out int? lockPid))
        {
            if (residentPid is int rp && (lockPid == rp || readyPid == rp))
                return false;
            return true;
        }

        if (string.Equals(readyMode, "Editor", StringComparison.OrdinalIgnoreCase) &&
            readyPid is int editorPid &&
            editorPid != residentPid &&
            IsProcessAlive(editorPid))
        {
            return true;
        }

        return false;
    }

    private static (int Version, int? Pid) ReadBridgeReadyInfo(string projectRoot)
    {
        var (ver, pid, _) = ReadBridgeReadyDetails(projectRoot);
        return (ver, pid);
    }

    private static (int Version, int? Pid, string? Mode) ReadBridgeReadyDetails(string projectRoot)
    {
        string markerPath = Path.Combine(projectRoot, "Temp", "ManikinBridge", "bridge_ready.txt");
        if (!File.Exists(markerPath))
            return (0, null, null);

        int ver = 0;
        int? pid = null;
        string? mode = null;
        try
        {
            foreach (string line in File.ReadLines(markerPath))
            {
                if (line.StartsWith("BridgeVersion=", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line["BridgeVersion=".Length..].Trim(), out int v))
                    ver = v;
                else if (line.StartsWith("Pid=", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(line["Pid=".Length..].Trim(), out int p))
                    pid = p;
                else if (line.StartsWith("Mode=", StringComparison.OrdinalIgnoreCase))
                    mode = line["Mode=".Length..].Trim();
            }
        }
        catch { }
        return (ver, pid, mode);
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasVisibleMainWindow(int pid)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited)
                return false;
            p.Refresh();
            return p.MainWindowHandle != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    private static int? FindVisibleUnityEditorPidForProject(string projectRoot)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(projectRoot))
            return null;

        string projectName = Path.GetFileName(
            Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(projectName))
            return null;

        try
        {
            foreach (var p in Process.GetProcessesByName("Unity"))
            {
                try
                {
                    if (!p.HasExited &&
                        p.MainWindowHandle != IntPtr.Zero &&
                        p.MainWindowTitle.Contains(projectName, StringComparison.OrdinalIgnoreCase))
                    {
                        return p.Id;
                    }
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch { }

        return null;
    }

    private static bool HasAnyVisibleUnityEditorWindow()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            foreach (var p in Process.GetProcessesByName("Unity"))
            {
                try
                {
                    if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero)
                        return true;
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch { }

        return false;
    }

    private static List<int> FindWindowlessUnityProcessIds()
    {
        var result = new List<int>();
        if (!OperatingSystem.IsWindows())
            return result;
        try
        {
            foreach (var p in Process.GetProcessesByName("Unity"))
            {
                try
                {
                    if (!p.HasExited && p.MainWindowHandle == IntPtr.Zero)
                        result.Add(p.Id);
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch { }
        return result;
    }

    private static bool TryKillProcessTree(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited)
                return false;
            p.Kill(entireProcessTree: true);
            try { p.WaitForExit(5000); } catch { }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryCollectFromUnityHubJson(string jsonPath, Action<string, string> addCandidate)
    {
        if (!File.Exists(jsonPath)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
            CollectEditorsRecursive(doc.RootElement, addCandidate);
        }
        catch { }
    }

    private static void CollectEditorsRecursive(JsonElement elem, Action<string, string> addCandidate)
    {
        if (elem.ValueKind == JsonValueKind.Object)
        {
            string version = "";
            if (elem.TryGetProperty("version", out var vP) && vP.ValueKind == JsonValueKind.String)
                version = vP.GetString() ?? "";

            if (elem.TryGetProperty("location", out var locP))
            {
                if (locP.ValueKind == JsonValueKind.String)
                {
                    addCandidate(version, locP.GetString() ?? "");
                }
                else if (locP.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in locP.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                            addCandidate(version, item.GetString() ?? "");
                    }
                }
            }

            foreach (var prop in elem.EnumerateObject())
            {
                if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    CollectEditorsRecursive(prop.Value, addCandidate);
            }
        }
        else if (elem.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in elem.EnumerateArray())
                CollectEditorsRecursive(item, addCandidate);
        }
    }

    private static string? ExtractMajorMinor(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        var m = MajorMinorRegex().Match(version);
        return m.Success ? m.Value : null;
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Avatar";
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        return sb.ToString().Trim();
    }

    /// <summary>
    /// Releases any background resident headless Unity worker (freeing <c>Temp/UnityLockfile</c>) and
    /// either brings the already-open GUI Unity Editor for <paramref name="projectPath"/> to the foreground
    /// or launches the matching Unity Editor executable with <c>-projectPath</c>.
    /// </summary>
    public static UnityEditorLaunchResult OpenUnityEditorInProject(
        string projectPath,
        string? customUnityExePath = null)
        => OpenUnityEditorInProjectCore(projectPath, customUnityExePath, launcherOverride: null);

    internal static UnityEditorLaunchResult OpenUnityEditorInProjectCore(
        string projectPath,
        string? customUnityExePath,
        Func<ProcessStartInfo, int?>? launcherOverride)
    {
        string projectRoot = ResolveUnityProjectRoot(projectPath)
            ?? throw new DirectoryNotFoundException($"不是有效的 Unity 工程目录：'{projectPath}'。");

        // 1. Immediately stop any background resident headless Unity worker and clear orphan headless locks (<0.3s)
        ShutdownResidentWorker();
        TryCleanupHeadlessResidualLock(projectRoot);

        // 2. If GUI Unity Editor already has this project open, bring its main window to foreground
        if (IsUnityEditorRunningForProject(projectRoot, out int? existingPid))
        {
            bool focused = TryFocusUnityEditorWindow(projectRoot, existingPid);
            return new UnityEditorLaunchResult(
                AlreadyOpen: true,
                FocusedExistingWindow: focused,
                UnityEditorPath: null,
                ProcessId: existingPid,
                ProjectRoot: projectRoot);
        }

        // 3. Otherwise resolve matching Unity Editor executable and launch GUI Editor cleanly
        string? projectVer = ReadProjectUnityVersion(projectRoot);
        string? unityExe = FindUnityEditorExecutable(projectVer, customUnityExePath);
        if (string.IsNullOrWhiteSpace(unityExe))
        {
            throw new InvalidOperationException(
                $"未找到匹配工程版本（{projectVer ?? "未知"}）的 Unity 编辑器。请通过 Unity Hub 安装对应版本或设置 UNITY_EDITOR_PATH。");
        }

        var psi = new ProcessStartInfo
        {
            FileName = unityExe,
            Arguments = $"-projectPath \"{projectRoot}\"",
            UseShellExecute = true
        };

        int? launchedPid;
        if (launcherOverride is not null)
        {
            launchedPid = launcherOverride(psi);
        }
        else
        {
            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException($"无法启动 Unity 编辑器：'{unityExe}'。");
            launchedPid = proc.Id;
        }

        return new UnityEditorLaunchResult(
            AlreadyOpen: false,
            FocusedExistingWindow: false,
            UnityEditorPath: unityExe,
            ProcessId: launchedPid,
            ProjectRoot: projectRoot);
    }

    // Gentle Windows WM_ACTIVATEAPP refresh nudge so an unfocused Unity Editor compiles injected scripts
    private const uint WM_ACTIVATEAPP = 0x001C;
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    private static bool TryFocusUnityEditorWindow(string projectRoot, int? preferredPid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            if (preferredPid is int pid)
            {
                using var p = Process.GetProcessById(pid);
                if (p.MainWindowHandle != IntPtr.Zero)
                {
                    if (IsIconic(p.MainWindowHandle))
                        ShowWindow(p.MainWindowHandle, SW_RESTORE);
                    SetForegroundWindow(p.MainWindowHandle);
                    return true;
                }
            }

            string projectName = Path.GetFileName(projectRoot);
            foreach (var p in Process.GetProcessesByName("Unity"))
            {
                try
                {
                    if (p.MainWindowHandle != IntPtr.Zero &&
                        p.MainWindowTitle.Contains(projectName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (IsIconic(p.MainWindowHandle))
                            ShowWindow(p.MainWindowHandle, SW_RESTORE);
                        SetForegroundWindow(p.MainWindowHandle);
                        return true;
                    }
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
            // Best-effort only
        }
        return false;
    }

    private static void TryNudgeUnityWindowRefresh(string projectRoot, int? preferredPid)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            string projectName = Path.GetFileName(projectRoot);
            if (preferredPid is int pid)
            {
                using var p = Process.GetProcessById(pid);
                if (p.MainWindowHandle != IntPtr.Zero)
                {
                    PostMessage(p.MainWindowHandle, WM_ACTIVATEAPP, (IntPtr)1, IntPtr.Zero);
                    return;
                }
            }

            foreach (var p in Process.GetProcessesByName("Unity"))
            {
                try
                {
                    if (p.MainWindowHandle != IntPtr.Zero &&
                        p.MainWindowTitle.Contains(projectName, StringComparison.OrdinalIgnoreCase))
                    {
                        PostMessage(p.MainWindowHandle, WM_ACTIVATEAPP, (IntPtr)1, IntPtr.Zero);
                        return;
                    }
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
            // Best-effort only
        }
    }

    [GeneratedRegex(@"^\s*m_EditorVersion\s*:\s*(.+)$")]
    private static partial Regex EditorVersionRegex();

    [GeneratedRegex(@"^\d+\.\d+")]
    private static partial Regex MajorMinorRegex();
}
