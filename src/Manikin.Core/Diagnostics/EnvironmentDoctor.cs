using System.Text;
using Manikin.Core.Compiler;
using Manikin.Core.Importers;

namespace Manikin.Core.Diagnostics;

public enum DoctorStatus
{
    Pass,
    Warning,
    Error
}

public enum DoctorActionKind
{
    None,
    LocateUnity,
    LocateL4d2,
    LocateUnityProject,
    OpenUnityDownloadGuide,
    OpenAddonsFolder,
    RetryCheck
}

public sealed class EnvironmentCheckItem
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required DoctorStatus Status { get; init; }
    public required string Summary { get; init; }
    public required string Detail { get; init; }
    public string? DetectedPath { get; init; }
    public DoctorActionKind ActionKind { get; init; } = DoctorActionKind.None;
    public string? ActionLabel { get; init; }
}

public sealed class EnvironmentDoctorReport
{
    public List<EnvironmentCheckItem> Checks { get; } = [];
    public required L4d2EnvironmentInfo L4d2Env { get; init; }
    public string? UnityEditorPath { get; init; }
    public string? ProjectUnityVersion { get; init; }
    public bool HasVrcSdkAvatars { get; init; }
    public bool IsInteractiveUnityEditorConnected { get; init; }
    public bool IsAddonsWritable { get; init; }
    public bool IsCompilerValid { get; init; }

    public int ErrorCount => Checks.Count(c => c.Status == DoctorStatus.Error);
    public int WarningCount => Checks.Count(c => c.Status == DoctorStatus.Warning);
    public int PassCount => Checks.Count(c => c.Status == DoctorStatus.Pass);

    public bool IsReadyToConvert => L4d2Env.HasL4d2 && IsCompilerValid;

    public DoctorStatus OverallStatus =>
        ErrorCount > 0 ? DoctorStatus.Error :
        WarningCount > 0 ? DoctorStatus.Warning :
        DoctorStatus.Pass;

    public string Headline => OverallStatus switch
    {
        DoctorStatus.Pass => "环境体检全部通过 · 可直接选择 Unity 工程或拖入烘焙包开始转换",
        DoctorStatus.Warning => $"环境基本就绪（{WarningCount} 项提醒）· 可继续使用，建议按提示补齐",
        _ => $"发现 {ErrorCount} 项必要环境缺失 · 点击下方按钮一键定位即可开始"
    };

    public string ToPlainTextSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[EnvironmentDoctor] {Headline}");
        foreach (var item in Checks)
        {
            string tag = item.Status switch
            {
                DoctorStatus.Pass => "PASS",
                DoctorStatus.Warning => "WARN",
                _ => "ERROR"
            };
            sb.AppendLine($"- [{tag}] {item.Title}: {item.Summary}");
            if (!string.IsNullOrWhiteSpace(item.DetectedPath))
                sb.AppendLine($"  Path: {item.DetectedPath}");
        }
        return sb.ToString();
    }
}

/// <summary>
/// Zero-barrier environment health checker for new users:
/// inspects Unity 2022.3 Editor, target Unity project VRCSDK3 Avatars &amp; Lockfile/IPC state,
/// Steam &amp; Left 4 Dead 2 installation, addons/ write permissions, and bundled nekomdl.exe integrity.
/// </summary>
public static class EnvironmentDoctor
{
    public const string Unity2022DownloadGuideUrl = "https://creators.vrchat.com/sdk/upgrade/current-unity-version/";

    public static EnvironmentDoctorReport Diagnose(
        string? unityProjectPath = null,
        string? customUnityExePath = null,
        string? customL4d2Root = null,
        string? customNekoMdlPath = null,
        bool probeAddonsWrite = true)
    {
        string? resolvedProject = !string.IsNullOrWhiteSpace(unityProjectPath)
            ? UnityAutoBakeService.ResolveUnityProjectRoot(unityProjectPath)
            : null;
        bool hasProject = !string.IsNullOrWhiteSpace(resolvedProject) && Directory.Exists(resolvedProject);
        string? projectUnityVer = hasProject ? UnityAutoBakeService.ReadProjectUnityVersion(resolvedProject!) : null;

        string? unityExe = UnityAutoBakeService.FindUnityEditorExecutable(
            projectUnityVer ?? "2022.3.22f1",
            customUnityExePath);
        bool hasUnity = !string.IsNullOrWhiteSpace(unityExe) && File.Exists(unityExe);
        bool isUnity2022 = hasUnity &&
                           (unityExe!.Contains("2022.3", StringComparison.OrdinalIgnoreCase) ||
                            (!string.IsNullOrWhiteSpace(projectUnityVer) &&
                             projectUnityVer.StartsWith("2022.3", StringComparison.OrdinalIgnoreCase)));

        bool hasVrcSdk = hasProject && DetectVrcSdkAvatars(resolvedProject!);
        int? bridgePid = null;
        bool interactiveConnected = hasProject && UnityAutoBakeService.IsUnityEditorRunningForProject(resolvedProject!, out bridgePid);
        bool hasLockfile = hasProject && File.Exists(Path.Combine(resolvedProject!, "Temp", "UnityLockfile"));

        L4d2EnvironmentInfo l4d2Env = SteamLocator.Locate(customL4d2Root, customNekoMdlPath);
        bool addonsWritable = l4d2Env.HasL4d2 && (!probeAddonsWrite || ProbeDirectoryWritable(l4d2Env.AddonsDir));
        bool nekoValid = ValidateCompilerExecutable(l4d2Env.NekoMdlPath);
        bool studioValid = ValidateCompilerExecutable(l4d2Env.StudioMdlPath);
        bool compilerValid = nekoValid || studioValid;

        var report = new EnvironmentDoctorReport
        {
            L4d2Env = l4d2Env,
            UnityEditorPath = hasUnity ? unityExe : null,
            ProjectUnityVersion = projectUnityVer,
            HasVrcSdkAvatars = hasVrcSdk,
            IsInteractiveUnityEditorConnected = interactiveConnected,
            IsAddonsWritable = addonsWritable,
            IsCompilerValid = compilerValid
        };

        // 1. Unity Editor (2022.3.x)
        if (hasUnity && isUnity2022)
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "unity_editor",
                Title = "Unity 2022.3 编辑器",
                Status = DoctorStatus.Pass,
                Summary = $"已就绪{(string.IsNullOrWhiteSpace(projectUnityVer) ? "" : $"（工程版本 {projectUnityVer}）")}",
                Detail = "已自动检测到 VRChat 官方推荐的 Unity 2022.3 编辑器，可直接执行 VRCSDK 角色预处理。",
                DetectedPath = unityExe
            });
        }
        else if (hasUnity)
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "unity_editor",
                Title = "Unity 2022.3 编辑器",
                Status = DoctorStatus.Warning,
                Summary = "已找到 Unity，但路径未标注 2022.3 版本",
                Detail = "VRChat 模型通常需要 Unity 2022.3.22f1。如果预处理失败，请点击右侧打开安装指引或手动定位 2022.3 的 Unity.exe。",
                DetectedPath = unityExe,
                ActionKind = DoctorActionKind.LocateUnity,
                ActionLabel = "定位 Unity"
            });
        }
        else
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "unity_editor",
                Title = "Unity 2022.3 编辑器",
                Status = hasProject ? DoctorStatus.Error : DoctorStatus.Warning,
                Summary = "未检测到 Unity 2022.3（仅打开 .manikin.zip / .vpk 时不需要）",
                Detail = "要直接打开 VRChat Unity 工程，请先通过 Unity Hub 或 VCC 安装 Unity 2022.3.22f1，或点击右侧手动定位 Unity.exe。",
                ActionKind = DoctorActionKind.OpenUnityDownloadGuide,
                ActionLabel = "安装指引"
            });
        }

        // 2. VRCSDK3 Avatars in target Unity project
        if (!hasProject)
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "unity_project_sdk",
                Title = "VRCSDK3 Avatars 依赖",
                Status = DoctorStatus.Pass,
                Summary = "等待选择 Unity 工程",
                Detail = "点击「选择 Unity 工程」后将自动检查该工程是否已安装 VRCSDK3 Avatars。",
                ActionKind = DoctorActionKind.LocateUnityProject,
                ActionLabel = "选择工程"
            });
        }
        else if (hasVrcSdk)
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "unity_project_sdk",
                Title = "VRCSDK3 Avatars 依赖",
                Status = DoctorStatus.Pass,
                Summary = "已检测到 VRCSDK3 Avatars",
                Detail = "目标 Unity 工程包含 VRCSDK3 Avatars 包，支持完整的 NDMF / Modular Avatar / VRCFury 预处理。",
                DetectedPath = resolvedProject
            });
        }
        else
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "unity_project_sdk",
                Title = "VRCSDK3 Avatars 依赖",
                Status = DoctorStatus.Error,
                Summary = "目标工程未检测到 VRCSDK3 Avatars",
                Detail = "请在 VRChat Creator Companion (VCC) 中为该工程安装 VRChat SDK - Avatars，否则无法识别角色描述符与预处理回调。",
                DetectedPath = resolvedProject,
                ActionKind = DoctorActionKind.OpenUnityDownloadGuide,
                ActionLabel = "查看指引"
            });
        }

        // 3. Unity Lockfile / IPC connection status
        if (!hasProject)
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "unity_lockfile",
                Title = "Unity 编辑器连接状态",
                Status = DoctorStatus.Pass,
                Summary = "后台无头烘焙就绪",
                Detail = "未打开 Unity 编辑器时，Manikin 会按需自动在后台静默烘焙；如果你自己开着 Unity，Manikin 也会自动直连运行中的编辑器。"
            });
        }
        else if (interactiveConnected)
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "unity_lockfile",
                Title = "Unity 编辑器连接状态",
                Status = DoctorStatus.Pass,
                Summary = bridgePid is > 0 ? $"已连接运行中编辑器 IPC (PID {bridgePid})" : "已连接运行中编辑器 IPC",
                Detail = "检测到你正开着这个 Unity 工程，Manikin 将直接通过编辑器内存通道秒级导出，无需关闭 Unity。",
                DetectedPath = resolvedProject
            });
        }
        else if (hasLockfile)
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "unity_lockfile",
                Title = "Unity 编辑器连接状态",
                Status = DoctorStatus.Warning,
                Summary = "检测到 Temp/UnityLockfile 占用（后台无头模式将自动清理或等待）",
                Detail = "若 Unity 刚刚关闭或异常退出，残留锁文件会在下次预处理时自动清理；若你正在打开该工程，请等待 Unity 加载完毕后重试。",
                DetectedPath = Path.Combine(resolvedProject!, "Temp", "UnityLockfile"),
                ActionKind = DoctorActionKind.RetryCheck,
                ActionLabel = "重试检测"
            });
        }
        else
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "unity_lockfile",
                Title = "Unity 编辑器连接状态",
                Status = DoctorStatus.Pass,
                Summary = "后台无头烘焙就绪",
                Detail = "目标工程未被占用，Manikin 会在后台静默启动驻留烘焙进程并自动缓存结果。",
                DetectedPath = resolvedProject
            });
        }

        // 4. Steam & Left 4 Dead 2 installation
        if (l4d2Env.HasL4d2)
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "l4d2_install",
                Title = "Steam 与 Left 4 Dead 2",
                Status = DoctorStatus.Pass,
                Summary = "已自动定位 L4D2 游戏目录",
                Detail = "已识别到 Left 4 Dead 2 安装路径，可读取官方骨骼/动画参考并直接编译角色 Mod。",
                DetectedPath = l4d2Env.L4d2RootPath
            });
        }
        else
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "l4d2_install",
                Title = "Steam 与 Left 4 Dead 2",
                Status = DoctorStatus.Error,
                Summary = "未自动找到 Left 4 Dead 2 安装目录",
                Detail = "请确认已通过 Steam 安装 Left 4 Dead 2，或点击右侧手动定位 Left 4 Dead 2 文件夹。",
                ActionKind = DoctorActionKind.LocateL4d2,
                ActionLabel = "定位 L4D2"
            });
        }

        // 5. addons/ write permissions
        if (!l4d2Env.HasL4d2)
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "l4d2_addons_write",
                Title = "addons/ 写入权限",
                Status = DoctorStatus.Warning,
                Summary = "等待定位 L4D2 目录后检查",
                Detail = "定位 L4D2 后会自动检测 left4dead2/addons 目录是否可写，以支持一键装入游戏。",
                ActionKind = DoctorActionKind.LocateL4d2,
                ActionLabel = "定位 L4D2"
            });
        }
        else if (addonsWritable)
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "l4d2_addons_write",
                Title = "addons/ 写入权限",
                Status = DoctorStatus.Pass,
                Summary = "addons/ 目录读写正常",
                Detail = "导出完成后可直接一键写入 L4D2 addons 目录并立即进游戏生效。",
                DetectedPath = l4d2Env.AddonsDir,
                ActionKind = DoctorActionKind.OpenAddonsFolder,
                ActionLabel = "打开目录"
            });
        }
        else
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "l4d2_addons_write",
                Title = "addons/ 写入权限",
                Status = DoctorStatus.Error,
                Summary = "无法写入 left4dead2/addons 目录",
                Detail = "目录可能被杀毒软件拦截或缺少写入权限。你可以先导出到桌面再手动复制到 addons，或检查文件夹安全权限。",
                DetectedPath = l4d2Env.AddonsDir,
                ActionKind = DoctorActionKind.OpenAddonsFolder,
                ActionLabel = "打开目录"
            });
        }

        // 6. Compiler toolchain integrity (tools/nekomdl.exe or studiomdl.exe)
        if (nekoValid)
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "compiler_tool",
                Title = "内置编译器 (nekomdl.exe)",
                Status = DoctorStatus.Pass,
                Summary = "tools/nekomdl.exe 完整可用（免装 Authoring Tools）",
                Detail = "内置模型编译器校验通过，无需安装 Steam 的 L4D2 Authoring Tools 即可直接编译 .mdl。",
                DetectedPath = l4d2Env.NekoMdlPath
            });
        }
        else if (studioValid)
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "compiler_tool",
                Title = "模型编译器 (studiomdl.exe)",
                Status = DoctorStatus.Pass,
                Summary = "已就绪（使用 L4D2 Authoring Tools studiomdl.exe）",
                Detail = "未发现内置 tools/nekomdl.exe，已自动回退到本机 L4D2 Authoring Tools 的 studiomdl.exe。",
                DetectedPath = l4d2Env.StudioMdlPath
            });
        }
        else
        {
            report.Checks.Add(new EnvironmentCheckItem
            {
                Id = "compiler_tool",
                Title = "内置编译器 (nekomdl.exe)",
                Status = DoctorStatus.Error,
                Summary = "缺少或损坏 tools/nekomdl.exe（且未安装 studiomdl.exe）",
                Detail = "请确保解压 Manikin.zip 时保留了同级的 tools/nekomdl.exe，并未被杀毒软件误删隔离。",
                DetectedPath = l4d2Env.NekoMdlPath,
                ActionKind = DoctorActionKind.RetryCheck,
                ActionLabel = "重试检测"
            });
        }

        return report;
    }

    public static bool DetectVrcSdkAvatars(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
            return false;

        if (Directory.Exists(Path.Combine(projectRoot, "Packages", "com.vrchat.avatars")) ||
            Directory.Exists(Path.Combine(projectRoot, "Assets", "VRCSDK")))
        {
            return true;
        }

        string[] manifestCandidates =
        [
            Path.Combine(projectRoot, "Packages", "vpm-manifest.json"),
            Path.Combine(projectRoot, "Packages", "manifest.json"),
            Path.Combine(projectRoot, "Packages", "packages-lock.json")
        ];

        foreach (string manifest in manifestCandidates)
        {
            try
            {
                if (!File.Exists(manifest)) continue;
                string content = File.ReadAllText(manifest);
                if (content.Contains("com.vrchat.avatars", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch
            {
                // Non-fatal probe
            }
        }

        return false;
    }

    public static bool ProbeDirectoryWritable(string? dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
            return false;

        try
        {
            if (!Directory.Exists(dirPath))
            {
                string? parent = Path.GetDirectoryName(dirPath);
                if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
                    return false;
                Directory.CreateDirectory(dirPath);
            }

            string probe = Path.Combine(dirPath, $".manikin_write_probe_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool ValidateCompilerExecutable(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return false;

        try
        {
            var fi = new FileInfo(exePath);
            if (fi.Length < 4096)
                return false;

            if (exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                Span<byte> magic = stackalloc byte[2];
                using var fs = File.OpenRead(exePath);
                if (fs.Read(magic) < 2 || magic[0] != (byte)'M' || magic[1] != (byte)'Z')
                    return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
