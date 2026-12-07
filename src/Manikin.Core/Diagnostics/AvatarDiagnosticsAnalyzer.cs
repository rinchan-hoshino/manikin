using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Manikin.Core.Compiler;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Manikin.Core.Templates;
using StbImageSharp;

namespace Manikin.Core.Diagnostics;

public enum DiagnosticSeverity
{
    Pass,
    Warning,
    Error
}

public enum DiagnosticCategory
{
    SkeletonAndSkinning,
    FirstPersonView,
    MaterialsAndTextures,
    PhysicsJiggleBones,
    L4d2AddonConflicts,
    CacheAndPipeline
}

public enum DiagnosticFocusAction
{
    None,
    Focus3P,
    Focus1PRifle,
    Focus1PPistol,
    Focus1PMelee,
    FocusFace,
    OpenAddonsFolder,
    RebakeUnityProject
}

public sealed class AvatarDiagnosticItem
{
    public required string Code { get; init; }
    public required DiagnosticCategory Category { get; init; }
    public required DiagnosticSeverity Severity { get; init; }
    public required string Title { get; init; }
    public required string Explanation { get; init; }
    public required string Cause { get; init; }
    public required string FixSuggestion { get; init; }
    public DiagnosticFocusAction FocusAction { get; init; } = DiagnosticFocusAction.None;
    public string? FocusActionLabel { get; init; }
    public string? RelatedTarget { get; init; }
}

public sealed class AddonConflictEntry
{
    public required string VpkPath { get; init; }
    public required string RelativeKey { get; init; }
    public required bool IsEnabledInAddonList { get; init; }
    public required string ConflictKind { get; init; } // "SurvivorModel", "FirstPersonArms", "SurvivorAnimation"
    public required string ConflictingInternalPath { get; init; }
}

public sealed class AvatarDiagnosticsReport
{
    public SurvivorKind TargetSurvivor { get; init; }
    public DateTimeOffset GeneratedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public List<AvatarDiagnosticItem> Items { get; } = [];
    public List<AddonConflictEntry> AddonConflicts { get; } = [];

    public int ErrorCount => Items.Count(i => i.Severity == DiagnosticSeverity.Error);
    public int WarningCount => Items.Count(i => i.Severity == DiagnosticSeverity.Warning);
    public int PassCount => Items.Count(i => i.Severity == DiagnosticSeverity.Pass);

    public DiagnosticSeverity OverallSeverity =>
        ErrorCount > 0 ? DiagnosticSeverity.Error :
        WarningCount > 0 ? DiagnosticSeverity.Warning :
        DiagnosticSeverity.Pass;

    public string Headline => OverallSeverity switch
    {
        DiagnosticSeverity.Error => $"发现 {ErrorCount} 项高危问题、{WarningCount} 项提醒，建议修复后再进游戏",
        DiagnosticSeverity.Warning => $"预检基本通过，有 {WarningCount} 项细节建议确认",
        _ => $"全部 {PassCount} 项进游戏前自检通过，可以放心导出"
    };

    public string BuildPlainTextSummary(
        string? avatarName = null,
        EnvironmentDoctorReport? envReport = null,
        IEnumerable<string>? recentLogs = null)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine($"=== Manikin Pre-Flight Diagnostics Summary ({GeneratedAtUtc:yyyy-MM-dd HH:mm:ss} UTC) ===");
        sb.AppendLine($"AppVersion: v{AppVersionInfo.GetCurrentAppVersion()}");
        if (!string.IsNullOrWhiteSpace(avatarName))
            sb.AppendLine($"Avatar: {avatarName}");
        sb.AppendLine($"TargetSurvivor: {TargetSurvivor}");
        sb.AppendLine($"Summary: {Headline} (Errors={ErrorCount}, Warnings={WarningCount}, Pass={PassCount})");
        sb.AppendLine();

        foreach (var item in Items)
        {
            string sev = item.Severity switch
            {
                DiagnosticSeverity.Error => "ERROR",
                DiagnosticSeverity.Warning => "WARN",
                _ => "PASS"
            };
            sb.AppendLine($"[{sev}] ({item.Category}/{item.Code}) {item.Title}");
            sb.AppendLine($"  说明: {item.Explanation}");
            sb.AppendLine($"  原因: {item.Cause}");
            sb.AppendLine($"  建议: {item.FixSuggestion}");
            if (!string.IsNullOrWhiteSpace(item.RelatedTarget))
                sb.AppendLine($"  对象: {item.RelatedTarget}");
        }

        if (envReport is not null)
        {
            sb.AppendLine();
            sb.Append(envReport.ToPlainTextSummary());
        }

        if (recentLogs is not null)
        {
            var logList = recentLogs.TakeLast(120).ToList();
            if (logList.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("=== Recent Pipeline / Compiler Logs ===");
                foreach (string line in logList)
                    sb.AppendLine(line);
            }
        }

        return sb.ToString();
    }
}

/// <summary>
/// Scans Left 4 Dead 2 <c>addons/</c> (including <c>workshop/</c> and <c>addonlist.txt</c>) for enabled
/// VPKs that occupy the same survivor slot (3P model, 1P viewmodel arms, or survivor animation tables).
/// </summary>
public static partial class L4d2AddonConflictScanner
{
    [GeneratedRegex("\"([^\"]+)\"\\s+\"([^\"]+)\"", RegexOptions.Compiled)]
    private static partial Regex AddonListEntryRegex();

    public static Dictionary<string, bool> ParseAddonListTxt(string content)
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(content))
            return result;

        foreach (Match m in AddonListEntryRegex().Matches(content))
        {
            string key = m.Groups[1].Value.Trim();
            string val = m.Groups[2].Value.Trim();
            if (key.Equals("AddonList", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!key.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase))
                continue;

            string norm = key.Replace('\\', '/').TrimStart('/');
            result[norm] = val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }

    public static List<AddonConflictEntry> ScanSurvivorConflicts(
        string? addonsDir,
        SurvivorKind targetSurvivor,
        string? ignoreVpkPath = null)
    {
        var conflicts = new List<AddonConflictEntry>();
        if (string.IsNullOrWhiteSpace(addonsDir) || !Directory.Exists(addonsDir))
            return conflicts;

        var info = SurvivorTemplateCatalog.Get(targetSurvivor);
        string target3P = ("models/" + info.ModelPath).Replace('\\', '/').ToLowerInvariant();
        string target1P = ("models/" + info.VArmsModelPath).Replace('\\', '/').ToLowerInvariant();
        string codename = info.Codename.ToLowerInvariant();
        string animPrefix = $"models/survivors/anim_{codename}.mdl";
        string gesturesPrefix = $"models/survivors/gestures_{codename}.mdl";

        var enabledMap = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        string addonListPath = Path.Combine(addonsDir, "addonlist.txt");
        if (File.Exists(addonListPath))
        {
            try
            {
                enabledMap = ParseAddonListTxt(File.ReadAllText(addonListPath));
            }
            catch
            {
                // Continue with best-effort directory scan
            }
        }

        string? normalizedIgnore = !string.IsNullOrWhiteSpace(ignoreVpkPath)
            ? Path.GetFullPath(ignoreVpkPath)
            : null;

        var candidateVpks = new List<(string FullPath, string RelKey)>();
        try
        {
            foreach (string file in Directory.EnumerateFiles(addonsDir, "*.vpk", SearchOption.TopDirectoryOnly))
                candidateVpks.Add((file, Path.GetFileName(file)));

            string workshopDir = Path.Combine(addonsDir, "workshop");
            if (Directory.Exists(workshopDir))
            {
                foreach (string file in Directory.EnumerateFiles(workshopDir, "*.vpk", SearchOption.TopDirectoryOnly))
                    candidateVpks.Add((file, "workshop/" + Path.GetFileName(file)));
            }
        }
        catch
        {
            return conflicts;
        }

        foreach (var (fullPath, relKey) in candidateVpks)
        {
            if (normalizedIgnore is not null &&
                string.Equals(Path.GetFullPath(fullPath), normalizedIgnore, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // If explicitly disabled in addonlist.txt ("0"), it won't conflict in game
            bool hasEntry = enabledMap.TryGetValue(relKey, out bool isEnabled);
            if (hasEntry && !isEnabled)
                continue;

            bool effectiveEnabled = !hasEntry || isEnabled;

            try
            {
                var entryList = SourceVpkReader.ListEntries(fullPath);
                var entrySet = new HashSet<string>(entryList, StringComparer.OrdinalIgnoreCase);
                if (entrySet.Contains(target3P))
                {
                    conflicts.Add(new AddonConflictEntry
                    {
                        VpkPath = fullPath,
                        RelativeKey = relKey,
                        IsEnabledInAddonList = effectiveEnabled,
                        ConflictKind = "SurvivorModel",
                        ConflictingInternalPath = target3P
                    });
                }
                else if (entrySet.Contains(target1P))
                {
                    conflicts.Add(new AddonConflictEntry
                    {
                        VpkPath = fullPath,
                        RelativeKey = relKey,
                        IsEnabledInAddonList = effectiveEnabled,
                        ConflictKind = "FirstPersonArms",
                        ConflictingInternalPath = target1P
                    });
                }

                if (entrySet.Contains(animPrefix))
                {
                    conflicts.Add(new AddonConflictEntry
                    {
                        VpkPath = fullPath,
                        RelativeKey = relKey,
                        IsEnabledInAddonList = effectiveEnabled,
                        ConflictKind = "SurvivorAnimation",
                        ConflictingInternalPath = animPrefix
                    });
                }
                else if (entrySet.Contains(gesturesPrefix))
                {
                    conflicts.Add(new AddonConflictEntry
                    {
                        VpkPath = fullPath,
                        RelativeKey = relKey,
                        IsEnabledInAddonList = effectiveEnabled,
                        ConflictKind = "SurvivorAnimation",
                        ConflictingInternalPath = gesturesPrefix
                    });
                }
            }
            catch
            {
                // Skip unreadable/non-vpk or locked files gracefully
            }
        }

        return conflicts;
    }
}

/// <summary>
/// Full Pre-Flight Inspector evaluating an avatar before entering Left 4 Dead 2:
/// 1) Bone budget &amp; skinning health;
/// 2) 1P 51° FOV viewmodel crosshair occlusion &amp; open-cuff hole check;
/// 3) Material &amp; texture integrity + stale bridge cache check;
/// 4) $JiggleBone count, rest-pose invariant, &amp; collider clipping risk;
/// 5) Local L4D2 addons/ survivor slot &amp; animation table conflict detection.
/// </summary>
public static class AvatarDiagnosticsAnalyzer
{
    public const int L4d2HardBoneLimit = 128;
    public const int L4d2SafeBoneThreshold = 120;

    public static AvatarDiagnosticsReport Analyze(
        AvatarScene? scene,
        RetargetedModel? retargetResult,
        ConvertOptions options,
        string? l4d2AddonsDir = null,
        string? ignoreVpkPath = null)
    {
        var report = new AvatarDiagnosticsReport
        {
            TargetSurvivor = options.TargetSurvivor
        };

        if (scene is null || retargetResult is null)
            return report;

        CheckSkeletonAndSkinning(retargetResult, report);
        CheckFirstPersonView(retargetResult, options, report);
        CheckMaterialsAndTextures(scene, options, report);
        CheckPhysicsJiggleBones(scene, retargetResult, options, report);
        CheckL4d2AddonConflicts(options.TargetSurvivor, l4d2AddonsDir, ignoreVpkPath, report);

        return report;
    }

    private static void CheckSkeletonAndSkinning(RetargetedModel result, AvatarDiagnosticsReport report)
    {
        int boneCount = result.ProportionSkeleton.Count;
        if (boneCount > L4d2HardBoneLimit)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "BONE_LIMIT_EXCEEDED",
                Category = DiagnosticCategory.SkeletonAndSkinning,
                Severity = DiagnosticSeverity.Error,
                Title = $"总骨骼数超标（{boneCount} / {L4d2HardBoneLimit}）",
                Explanation = $"编译后的骨骼总数为 {boneCount} 根，已超过 L4D2 引擎 128 根骨骼上限，编译会失败或进游戏崩溃。",
                Cause = "角色附带了过多非核心辅助骨或动骨链。",
                FixSuggestion = "在右侧「动骨链」面板关闭次要饰品动骨，或调低最大动骨数量上限。",
                FocusAction = DiagnosticFocusAction.Focus3P,
                FocusActionLabel = "切到 3P 全身"
            });
        }
        else if (boneCount > L4d2SafeBoneThreshold)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "BONE_LIMIT_NEAR",
                Category = DiagnosticCategory.SkeletonAndSkinning,
                Severity = DiagnosticSeverity.Warning,
                Title = $"骨骼数接近红线（{boneCount} / {L4d2HardBoneLimit}）",
                Explanation = $"当前模型使用了 {boneCount} 根骨骼，接近 L4D2 的 128 骨上限。",
                Cause = "保留了较多辅助动骨链。",
                FixSuggestion = "如遇复杂地图卡顿，可在右侧「动骨链」关闭不需要的小挂件动骨。",
                FocusAction = DiagnosticFocusAction.Focus3P,
                FocusActionLabel = "切到 3P 全身"
            });
        }
        else
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "BONE_LIMIT_OK",
                Category = DiagnosticCategory.SkeletonAndSkinning,
                Severity = DiagnosticSeverity.Pass,
                Title = $"骨骼数量健康（{boneCount} / {L4d2HardBoneLimit}）",
                Explanation = $"最终骨骼数 {boneCount} 根，处于 L4D2 安全范围内。",
                Cause = "核心 ValveBiped 骨骼与辅助动骨折叠正常。",
                FixSuggestion = "无需调整。",
                FocusAction = DiagnosticFocusAction.Focus3P,
                FocusActionLabel = "查看 3P"
            });
        }

        int totalVerts = 0;
        int zeroWeightVerts = 0;
        int degenerateTris = 0;
        int totalTris = 0;
        string? worstPart = null;
        int worstZeroInPart = 0;

        foreach (var part in result.MeshParts)
        {
            if (part.ExportMode == PartExportMode.Hidden) continue;
            int partZero = 0;
            for (int i = 0; i < part.Vertices.Count; i++)
            {
                totalVerts++;
                var v = part.Vertices[i];
                float wSum = v.Weight0 + v.Weight1 + v.Weight2;
                if (wSum <= 1e-4f || float.IsNaN(v.Position.X) || float.IsInfinity(v.Position.X))
                {
                    zeroWeightVerts++;
                    partZero++;
                }
            }

            if (partZero > worstZeroInPart)
            {
                worstZeroInPart = partZero;
                worstPart = part.Name;
            }

            for (int i = 0; i + 2 < part.Vertices.Count; i += 3)
            {
                totalTris++;
                Vector3 a = part.Vertices[i].Position;
                Vector3 b = part.Vertices[i + 1].Position;
                Vector3 c = part.Vertices[i + 2].Position;
                if (Vector3.Cross(b - a, c - a).LengthSquared() <= 1e-10f)
                    degenerateTris++;
            }
        }

        if (zeroWeightVerts > 0)
        {
            float ratio = totalVerts > 0 ? (float)zeroWeightVerts / totalVerts : 0f;
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "ZERO_WEIGHT_VERTICES",
                Category = DiagnosticCategory.SkeletonAndSkinning,
                Severity = ratio >= 0.05f ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning,
                Title = $"发现 {zeroWeightVerts} 个零权重/异常顶点",
                Explanation = $"部件「{worstPart ?? "未知"}」等网格中存在 {zeroWeightVerts} 个未绑定有效骨骼权重的顶点，进游戏可能停留在原点拉丝。",
                Cause = "原始网格中存在未刷权重的孤立顶点或异常坐标。",
                FixSuggestion = "如该部件为无关饰品，可在部件列表将其设为「剔除」；或在 Unity 中检查对应网格蒙皮。",
                FocusAction = DiagnosticFocusAction.Focus3P,
                FocusActionLabel = "切到 3P 检查",
                RelatedTarget = worstPart
            });
        }
        else if (totalTris > 0 && degenerateTris > Math.Max(32, totalTris / 10))
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "DEGENERATE_TRIANGLES",
                Category = DiagnosticCategory.SkeletonAndSkinning,
                Severity = DiagnosticSeverity.Warning,
                Title = $"存在较多退化三角面（{degenerateTris:N0} / {totalTris:N0}）",
                Explanation = "模型中含有超过 10% 的零面积退化三角面，会浪费渲染开销。",
                Cause = "原模型或隐藏缩骨区域残留重叠顶点。",
                FixSuggestion = "通常不影响正常游玩，若某配件异常可尝试在部件列表设为「剔除」。",
                FocusAction = DiagnosticFocusAction.Focus3P,
                FocusActionLabel = "查看 3P"
            });
        }
        else
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "SKINNING_HEALTH_OK",
                Category = DiagnosticCategory.SkeletonAndSkinning,
                Severity = DiagnosticSeverity.Pass,
                Title = $"蒙皮与网格拓扑健康（{totalTris:N0} 三角面）",
                Explanation = "全部可见部件均无零权重孤立顶点或异常坐标。",
                Cause = "蒙皮权重已规范化并匹配 ValveBiped 骨骼。",
                FixSuggestion = "无需调整。"
            });
        }
    }

    private static void CheckFirstPersonView(RetargetedModel result, ConvertOptions options, AvatarDiagnosticsReport report)
    {
        if (!options.GenerateFirstPersonArms)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "FP_DISABLED",
                Category = DiagnosticCategory.FirstPersonView,
                Severity = DiagnosticSeverity.Warning,
                Title = "已关闭第一人称（1P）手臂生成",
                Explanation = "当前未启用自定义 1P 手臂，进入 L4D2 后第一人称持枪会显示游戏原版角色手臂。",
                Cause = "你在参数面板取消勾选了「生成第一人称手臂」。",
                FixSuggestion = "如需第一人称也显示角色手臂，请勾选「生成第一人称手臂」。",
                FocusAction = DiagnosticFocusAction.Focus1PRifle,
                FocusActionLabel = "切到 1P 视角"
            });
            return;
        }

        if (result.ViewmodelArmsMesh is null || result.ViewmodelArmsMesh.Vertices.Count == 0 || result.ViewmodelSkeleton.Count == 0)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "FP_EMPTY",
                Category = DiagnosticCategory.FirstPersonView,
                Severity = DiagnosticSeverity.Warning,
                Title = "第一人称（1P）手臂网格为空",
                Explanation = "未能提取到可见的 1P 手臂/袖子几何体，进游戏第一人称可能看不到手臂。",
                Cause = "当前没有包含手臂权重的部件勾选了 1P 开关。",
                FixSuggestion = "请在左侧/右侧部件列表中勾选身体素体或上衣袖子部件的「1P」开关。",
                FocusAction = DiagnosticFocusAction.Focus1PRifle,
                FocusActionLabel = "切到 1P 视角"
            });
            return;
        }

        // Simulate 51° vertical FOV (16:9 aspect) across Rifle, Pistols, and DesertEagle/Melee keyframes
        // Check if any 1P mesh vertices intrude into the central crosshair cone (|ndcX| <= 0.14 && |ndcY| <= 0.14)
        float fovRad = 51f * MathF.PI / 180f;
        float tanHalfV = MathF.Tan(fovRad * 0.5f);
        float tanHalfH = tanHalfV * (16f / 9f);

        (ViewmodelWeaponKind Weapon, DiagnosticFocusAction Action, string Label)[] weaponsToTest =
        [
            (ViewmodelWeaponKind.Rifle, DiagnosticFocusAction.Focus1PRifle, "步枪"),
            (ViewmodelWeaponKind.Pistols, DiagnosticFocusAction.Focus1PPistol, "手枪"),
            (ViewmodelWeaponKind.DesertEagle, DiagnosticFocusAction.Focus1PMelee, "马格南/近战")
        ];

        int worstOccludingVerts = 0;
        string? worstWeaponLabel = null;
        DiagnosticFocusAction worstAction = DiagnosticFocusAction.Focus1PRifle;
        string worstPartName = result.ViewmodelArmsMesh.Name;

        foreach (var (weapon, focusAction, label) in weaponsToTest)
        {
            var eval = ViewmodelPreviewEvaluator.Evaluate(
                result.ViewmodelSkeleton,
                weapon,
                ViewmodelActionKind.Idle,
                0.25f,
                l4d2Dir: null);

            Matrix4x4[] skinMats = eval.ArmsBoneSkinMatrices;
            var cam = eval.CameraSpec;
            Vector3 camEye = cam.SourceEyePosition;
            Vector3 camFwd = Vector3.Normalize(cam.SourceForward);
            if (camFwd.LengthSquared() < 1e-6f) camFwd = Vector3.UnitX;
            Vector3 camRight = Vector3.Normalize(Vector3.Cross(camFwd, cam.SourceUp));
            if (camRight.LengthSquared() < 1e-6f) camRight = -Vector3.UnitY;
            Vector3 camUp = Vector3.Normalize(Vector3.Cross(camRight, camFwd));

            var part = result.ViewmodelArmsMesh;
            int occludingInPart = 0;
            for (int i = 0; i < part.Vertices.Count; i++)
            {
                var v = part.Vertices[i];
                Vector3 pos = SkinVertexPosition(v, skinMats);
                Vector3 rel = pos - camEye;
                float depth = Vector3.Dot(rel, camFwd);
                if (depth <= 0.5f || depth >= 22f)
                    continue;

                float ndcX = Vector3.Dot(rel, camRight) / (depth * tanHalfH);
                float ndcY = Vector3.Dot(rel, camUp) / (depth * tanHalfV);

                // Central crosshair / iron-sight exclusion cone
                if (MathF.Abs(ndcX) <= 0.14f && MathF.Abs(ndcY) <= 0.14f)
                    occludingInPart++;
            }

            if (occludingInPart > worstOccludingVerts)
            {
                worstOccludingVerts = occludingInPart;
                worstWeaponLabel = label;
                worstAction = focusAction;
            }
        }

        if (worstOccludingVerts >= 12)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "FP_CROSSHAIR_OCCLUSION",
                Category = DiagnosticCategory.FirstPersonView,
                Severity = worstOccludingVerts >= 60 ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning,
                Title = $"1P {worstWeaponLabel} 视角准星中心存在遮挡（{worstOccludingVerts} 顶点越界）",
                Explanation = $"在 51° FOV 持{worstWeaponLabel}预览中，1P 手臂网格有几何体伸入屏幕中央准星区域，进游戏举枪可能挡视野。",
                Cause = "宽大落肩袖、衣领或胸前饰品被一并勾入了 1P 手臂。",
                FixSuggestion = $"点击右侧切到 1P {worstWeaponLabel}视角确认，并在部件列表中取消宽松外套/大袖子的 1P 开关。",
                FocusAction = worstAction,
                FocusActionLabel = $"切到 1P {worstWeaponLabel}视角",
                RelatedTarget = worstPartName
            });
        }
        else
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "FP_VIEW_CLEAR",
                Category = DiagnosticCategory.FirstPersonView,
                Severity = DiagnosticSeverity.Pass,
                Title = "1P 51° 视野畅通（步枪 / 手枪 / 近战无挡准星）",
                Explanation = "已模拟 51° FOV 下握持步枪、手枪与近战关键帧，屏幕中心准星区域无袖子或饰品遮挡。",
                Cause = "1P 手臂与袖口几何体分布在合理视野边缘。",
                FixSuggestion = "无需调整。",
                FocusAction = DiagnosticFocusAction.Focus1PRifle,
                FocusActionLabel = "预览 1P 步枪"
            });
        }

        // Open-cuff / unsealed proximal cross-section detection on 1P arms mesh
        int openBoundaryEdges = CountLargeProximalBoundaryEdges([result.ViewmodelArmsMesh], out string? openCuffPart);
        if (openBoundaryEdges >= 18)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "FP_OPEN_CUFF",
                Category = DiagnosticCategory.FirstPersonView,
                Severity = DiagnosticSeverity.Warning,
                Title = $"1P 手臂网格存在较宽未封口边缘（{openBoundaryEdges} 条边界边）",
                Explanation = $"检测到 1P 手臂/袖子切口处有 {openBoundaryEdges} 条开放边界边，部分动作大角度挥臂时可能看到袖口内侧空洞。",
                Cause = "1P 裁剪在肩肘处截断了单面袖筒网格。",
                FixSuggestion = "切到 1P 视角转动观察；若视觉穿帮明显，可尝试取消该宽松袖子的 1P 开关以保留裸臂。",
                FocusAction = DiagnosticFocusAction.Focus1PRifle,
                FocusActionLabel = "切到 1P 检查",
                RelatedTarget = openCuffPart
            });
        }
    }

    private static void CheckMaterialsAndTextures(AvatarScene scene, ConvertOptions options, AvatarDiagnosticsReport report)
    {
        var usedMatIndices = new HashSet<int>();
        foreach (var part in scene.MeshParts)
        {
            var mode = options.PartModes.TryGetValue(part.Name, out var ov)
                ? ov
                : (part.DefaultActive ? PartExportMode.AlwaysVisible : PartExportMode.Hidden);
            if (mode == PartExportMode.Hidden) continue;
            foreach (var sm in part.SubMeshes)
                usedMatIndices.Add(sm.MaterialIndex);
        }

        var missingTexMats = new List<string>();
        var opaqueWithTransparentPixels = new List<string>();
        var oversizedTexMats = new List<string>();

        foreach (int idx in usedMatIndices)
        {
            if ((uint)idx >= (uint)scene.Materials.Count) continue;
            var mat = scene.Materials[idx];
            var tex = mat.MainTexture;

            if (tex is null || tex.EncodedBytes.Length == 0)
            {
                // Untextured transparent glass/lens materials are intentional; flag solid opaque Unity materials missing textures
                if (mat.HasExplicitUnityMaterial && mat.AlphaMode == MaterialAlphaMode.Opaque && mat.BaseColor.W >= 0.95f)
                    missingTexMats.Add(mat.Name);
                continue;
            }

            ImageResult? img = null;
            try
            {
                img = ImageResult.FromMemory(tex.EncodedBytes, ColorComponents.RedGreenBlueAlpha);
            }
            catch
            {
                missingTexMats.Add(mat.Name);
                continue;
            }

            if (img.Width > 4096 || img.Height > 4096 || img.Width < 4 || img.Height < 4)
                oversizedTexMats.Add($"{mat.Name} ({img.Width}x{img.Height})");

            // Check if an Opaque material carries significant transparent pixels with pure-black RGB
            if (mat.AlphaMode == MaterialAlphaMode.Opaque && !mat.ForceAlphaTest && img.Data.Length >= 4)
            {
                int pixelCount = img.Data.Length / 4;
                int stride = Math.Max(1, pixelCount / 4096);
                int sampled = 0;
                int blackAlpha = 0;
                for (int p = 0; p < pixelCount; p += stride)
                {
                    sampled++;
                    int off = p * 4;
                    byte r = img.Data[off];
                    byte g = img.Data[off + 1];
                    byte b = img.Data[off + 2];
                    byte a = img.Data[off + 3];
                    if (a < 128 && r < 12 && g < 12 && b < 12)
                        blackAlpha++;
                }

                if (sampled > 0 && (float)blackAlpha / sampled >= 0.02f)
                    opaqueWithTransparentPixels.Add(mat.Name);
            }
        }

        if (missingTexMats.Count > 0)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "MAT_MISSING_TEXTURE",
                Category = DiagnosticCategory.MaterialsAndTextures,
                Severity = DiagnosticSeverity.Warning,
                Title = $"有 {missingTexMats.Count} 个材质缺少漫反射贴图",
                Explanation = $"材质 {string.Join("、", missingTexMats.Take(3))} 未导出贴图，将回退为纯色显示。",
                Cause = "原 Unity 工程可能缺少该贴图资产或使用了自定义 Shader 贴图槽。",
                FixSuggestion = "检查 Unity 工程中对应材质球是否丢失贴图，修复后点击「重新预处理」。",
                FocusAction = DiagnosticFocusAction.FocusFace,
                FocusActionLabel = "切到面部/材质特写",
                RelatedTarget = missingTexMats[0]
            });
        }

        if (opaqueWithTransparentPixels.Count > 0)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "MAT_BLACK_ALPHA_OPAQUE",
                Category = DiagnosticCategory.MaterialsAndTextures,
                Severity = DiagnosticSeverity.Warning,
                Title = $"有 {opaqueWithTransparentPixels.Count} 个不透明材质含纯黑透明通道",
                Explanation = $"材质 {string.Join("、", opaqueWithTransparentPixels.Take(3))} 贴图含透明镂空像素但当前为 Opaque 模式，进游戏可能出现黑底或黑边。",
                Cause = "原始材质的渲染队列或透明模式在 Unity 中被标为不透明。",
                FixSuggestion = "确认 3D 视口中该部位是否有黑边；若有，请在 Unity 中将其渲染模式改为 Cutout/Transparent 后重新预处理。",
                FocusAction = DiagnosticFocusAction.FocusFace,
                FocusActionLabel = "切到近景检查",
                RelatedTarget = opaqueWithTransparentPixels[0]
            });
        }

        if (oversizedTexMats.Count > 0)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "MAT_ABNORMAL_RESOLUTION",
                Category = DiagnosticCategory.MaterialsAndTextures,
                Severity = DiagnosticSeverity.Warning,
                Title = $"有 {oversizedTexMats.Count} 张贴图分辨率异常",
                Explanation = $"贴图 {string.Join("、", oversizedTexMats.Take(3))} 超出常见 4K 上限或尺寸过小，可能导致 VPK 体积过大或显存占用过高。",
                Cause = "原始贴图导入尺寸过大或损坏。",
                FixSuggestion = "可在导出前适当降低贴图尺寸（建议 <= 2048px）。",
                RelatedTarget = oversizedTexMats[0]
            });
        }

        if (scene.BridgeVersion > 0 && scene.BridgeVersion < UnityAutoBakeService.ExpectedBridgeVersion)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "STALE_BRIDGE_CACHE",
                Category = DiagnosticCategory.CacheAndPipeline,
                Severity = DiagnosticSeverity.Warning,
                Title = $"烘焙缓存来自旧版 Bridge v{scene.BridgeVersion}（最新 v{UnityAutoBakeService.ExpectedBridgeVersion}）",
                Explanation = "当前加载的模型是由旧版 UnityBridge 导出的缓存，可能缺少最新版的贴图遮罩与动画静音修复。",
                Cause = "Manikin 已升级预处理管线版本。",
                FixSuggestion = "点击工作台上的「重新预处理」按钮即可一键刷新缓存。",
                FocusAction = DiagnosticFocusAction.RebakeUnityProject,
                FocusActionLabel = "重新预处理"
            });
        }

        if (missingTexMats.Count == 0 && opaqueWithTransparentPixels.Count == 0 && oversizedTexMats.Count == 0)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "MATERIALS_OK",
                Category = DiagnosticCategory.MaterialsAndTextures,
                Severity = DiagnosticSeverity.Pass,
                Title = $"材质与贴图完整（{usedMatIndices.Count} 个可见材质）",
                Explanation = "全部可见材质的贴图、透明通道模式与分辨率均正常。",
                Cause = "Unity 材质烘焙与 Alpha 分类无异常。",
                FixSuggestion = "无需调整。"
            });
        }
    }

    private static void CheckPhysicsJiggleBones(
        AvatarScene scene,
        RetargetedModel result,
        ConvertOptions options,
        AvatarDiagnosticsReport report)
    {
        var jiggleBones = result.ProportionSkeleton.Where(b => b.IsJiggleBone).ToList();
        if (jiggleBones.Count == 0)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "JIGGLE_NONE",
                Category = DiagnosticCategory.PhysicsJiggleBones,
                Severity = DiagnosticSeverity.Pass,
                Title = "当前未启用物理动骨（静态刚体模式）",
                Explanation = "所有辅助骨骼均保持刚性跟随，性能开销最低且无穿模抖动风险。",
                Cause = "角色无 PhysBone 链或已手动关闭动骨。",
                FixSuggestion = "如需头发/裙摆飘动，可在右侧「动骨链」面板开启。"
            });
            return;
        }

        var invalidRestBones = new List<string>();
        var wideUnprotectedBones = new List<string>();

        foreach (var jb in jiggleBones)
        {
            if (jb.HasAsymmetricPitchConstraint && (jb.PhysBoneMinPitchDeg > 0.5f || jb.PhysBoneMaxPitchDeg < -0.5f))
                invalidRestBones.Add(jb.Name);
            if (jb.HasAsymmetricYawConstraint && (jb.PhysBoneMinYawDeg > 0.5f || jb.PhysBoneMaxYawDeg < -0.5f))
                invalidRestBones.Add(jb.Name);

            float maxAngle = jb.HasAsymmetricPitchConstraint
                ? MathF.Max(MathF.Abs(jb.PhysBoneMinPitchDeg), MathF.Abs(jb.PhysBoneMaxPitchDeg))
                : jb.PhysBoneAngleLimitDeg;

            if (maxAngle > 45f && scene.PhysBoneColliders.Count == 0)
                wideUnprotectedBones.Add(jb.Name);
        }

        if (invalidRestBones.Count > 0)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "JIGGLE_REST_POSE_OOB",
                Category = DiagnosticCategory.PhysicsJiggleBones,
                Severity = DiagnosticSeverity.Error,
                Title = $"发现 {invalidRestBones.Count} 根动骨静止位越界",
                Explanation = $"动骨 {string.Join("、", invalidRestBones.Take(3))} 的角度约束区间不包含 0°，进游戏首帧会发生瞬弹或折叠。",
                Cause = "PhysBone 偏置角投影越界。",
                FixSuggestion = "在右侧「动骨链」关闭对应动骨链，或调低全局动骨摆幅。",
                FocusAction = DiagnosticFocusAction.Focus3P,
                FocusActionLabel = "切到 3P 检查",
                RelatedTarget = invalidRestBones[0]
            });
        }
        else if (wideUnprotectedBones.Count > 0)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "JIGGLE_CLIPPING_RISK",
                Category = DiagnosticCategory.PhysicsJiggleBones,
                Severity = DiagnosticSeverity.Warning,
                Title = $"有 {wideUnprotectedBones.Count} 根动骨无碰撞体保护且摆幅偏大（共 {jiggleBones.Count} 根动骨）",
                Explanation = $"动骨 {string.Join("、", wideUnprotectedBones.Take(3))} 摆幅超过 45° 且原模型未配置 PhysBoneCollider，奔跑急停时可能轻度穿体。",
                Cause = "原模型未给该动骨配置碰撞体。",
                FixSuggestion = "可在右侧适当调低「动骨摆幅」，或在「动骨链」列表关闭易穿模链条。",
                FocusAction = DiagnosticFocusAction.Focus3P,
                FocusActionLabel = "切到 3P 预览",
                RelatedTarget = wideUnprotectedBones[0]
            });
        }
        else
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "JIGGLE_OK",
                Category = DiagnosticCategory.PhysicsJiggleBones,
                Severity = DiagnosticSeverity.Pass,
                Title = $"物理动骨状态正常（共 {jiggleBones.Count} 根 $jigglebone）",
                Explanation = "所有动骨静止位角度合法，数量与摆幅处于安全范围。",
                Cause = "PhysBone 链与碰撞约束已正确映射。",
                FixSuggestion = "无需调整。"
            });
        }
    }

    private static void CheckL4d2AddonConflicts(
        SurvivorKind targetSurvivor,
        string? l4d2AddonsDir,
        string? ignoreVpkPath,
        AvatarDiagnosticsReport report)
    {
        if (string.IsNullOrWhiteSpace(l4d2AddonsDir) || !Directory.Exists(l4d2AddonsDir))
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "ADDONS_DIR_UNAVAILABLE",
                Category = DiagnosticCategory.L4d2AddonConflicts,
                Severity = DiagnosticSeverity.Pass,
                Title = "本机 L4D2 addons 冲突检测未运行（未定位游戏目录）",
                Explanation = "未检测到本机 L4D2 addons 目录，跳过槽位撞车扫描。",
                Cause = "尚未配置 Left 4 Dead 2 目录。",
                FixSuggestion = "在顶部环境体检中定位 L4D2 目录后将自动启用冲突预警。"
            });
            return;
        }

        var conflicts = L4d2AddonConflictScanner.ScanSurvivorConflicts(l4d2AddonsDir, targetSurvivor, ignoreVpkPath);
        report.AddonConflicts.AddRange(conflicts);

        if (conflicts.Count == 0)
        {
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "ADDON_NO_CONFLICT",
                Category = DiagnosticCategory.L4d2AddonConflicts,
                Severity = DiagnosticSeverity.Pass,
                Title = $"本机 addons/ 无 {targetSurvivor} 槽位冲突",
                Explanation = $"已扫描本机 L4D2 addons/（含创意工坊），未发现已启用的同槽位 {targetSurvivor} 角色或冲突动作包。",
                Cause = "当前槽位干净。",
                FixSuggestion = "无需调整。",
                FocusAction = DiagnosticFocusAction.OpenAddonsFolder,
                FocusActionLabel = "打开 addons"
            });
            return;
        }

        var modelConflicts = conflicts.Where(c => c.ConflictKind == "SurvivorModel").ToList();
        var animConflicts = conflicts.Where(c => c.ConflictKind == "SurvivorAnimation").ToList();
        var armConflicts = conflicts.Where(c => c.ConflictKind == "FirstPersonArms").ToList();

        if (modelConflicts.Count > 0)
        {
            string names = string.Join("、", modelConflicts.Select(c => c.RelativeKey).Take(3));
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "ADDON_SURVIVOR_SLOT_CONFLICT",
                Category = DiagnosticCategory.L4d2AddonConflicts,
                Severity = DiagnosticSeverity.Error,
                Title = $"你的游戏目前已勾选另一个 {targetSurvivor} 角色 Mod（会撞车！）",
                Explanation = $"检测到 {modelConflicts.Count} 个同槽位 Mod（{names}）同时替换 {targetSurvivor}，进游戏会互相冲突导致不生效或变 A-Pose！",
                Cause = $"这些 VPK 内同样包含 {modelConflicts[0].ConflictingInternalPath} 且在 addonlist.txt 中处于启用状态。",
                FixSuggestion = "请进 L4D2「附加组件」取消勾选上述旧 Mod，或点击右侧打开 addons 目录将其移出。",
                FocusAction = DiagnosticFocusAction.OpenAddonsFolder,
                FocusActionLabel = "打开 addons 目录",
                RelatedTarget = modelConflicts[0].RelativeKey
            });
        }

        if (animConflicts.Count > 0)
        {
            string names = string.Join("、", animConflicts.Select(c => c.RelativeKey).Take(3));
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "ADDON_ANIMATION_CONFLICT",
                Category = DiagnosticCategory.L4d2AddonConflicts,
                Severity = DiagnosticSeverity.Warning,
                Title = $"检测到 {targetSurvivor} 冲突动作表 Mod（可能导致 A-Pose）",
                Explanation = $"本机已启用动作包 {names}（替换 {animConflicts[0].ConflictingInternalPath}），与比例骨骼角色叠加时可能出现 A-Pose 或手脚错位。",
                Cause = "第三方动作包覆盖了幸存者骨骼动画序列。",
                FixSuggestion = "建议在 L4D2 附加组件中取消勾选该动作包，或改选其他空闲幸存者槽位。",
                FocusAction = DiagnosticFocusAction.OpenAddonsFolder,
                FocusActionLabel = "打开 addons 目录",
                RelatedTarget = animConflicts[0].RelativeKey
            });
        }

        if (armConflicts.Count > 0 && modelConflicts.Count == 0)
        {
            string names = string.Join("、", armConflicts.Select(c => c.RelativeKey).Take(3));
            report.Items.Add(new AvatarDiagnosticItem
            {
                Code = "ADDON_FP_ARMS_CONFLICT",
                Category = DiagnosticCategory.L4d2AddonConflicts,
                Severity = DiagnosticSeverity.Warning,
                Title = $"检测到 {targetSurvivor} 第一人称手臂 Mod 冲突",
                Explanation = $"本机已启用 1P 手臂 Mod（{names}），可能覆盖当前角色的 1P 手臂显示。",
                Cause = $"该 VPK 同样包含 {armConflicts[0].ConflictingInternalPath}。",
                FixSuggestion = "在 L4D2 附加组件中取消勾选该旧 1P 手臂 Mod 即可。",
                FocusAction = DiagnosticFocusAction.OpenAddonsFolder,
                FocusActionLabel = "打开 addons 目录",
                RelatedTarget = armConflicts[0].RelativeKey
            });
        }
    }

    private static Vector3 SkinVertexPosition(RetargetedVertex v, Matrix4x4[] skinMats)
    {
        if (skinMats.Length == 0)
            return v.Position;

        Vector3 acc = Vector3.Zero;
        float wSum = 0f;
        if (v.Weight0 > 1e-6f && (uint)v.Bone0 < (uint)skinMats.Length)
        {
            acc += Vector3.Transform(v.Position, skinMats[v.Bone0]) * v.Weight0;
            wSum += v.Weight0;
        }
        if (v.Weight1 > 1e-6f && (uint)v.Bone1 < (uint)skinMats.Length)
        {
            acc += Vector3.Transform(v.Position, skinMats[v.Bone1]) * v.Weight1;
            wSum += v.Weight1;
        }
        if (v.Weight2 > 1e-6f && (uint)v.Bone2 < (uint)skinMats.Length)
        {
            acc += Vector3.Transform(v.Position, skinMats[v.Bone2]) * v.Weight2;
            wSum += v.Weight2;
        }

        return wSum > 1e-5f ? acc / wSum : v.Position;
    }

    private static int CountLargeProximalBoundaryEdges(IReadOnlyList<RetargetedMeshPart> fpParts, out string? worstPartName)
    {
        int worstCount = 0;
        worstPartName = null;

        foreach (var part in fpParts)
        {
            if (part.Vertices.Count < 9) continue;

            // Quantize positions to 0.05-inch grid to match welded vertex edges cleanly
            var edgeCounts = new Dictionary<(long, long), int>(part.Vertices.Count);
            static long Quantize(Vector3 p)
            {
                long x = (long)MathF.Round(p.X * 20f) + 100000L;
                long y = (long)MathF.Round(p.Y * 20f) + 100000L;
                long z = (long)MathF.Round(p.Z * 20f) + 100000L;
                return (x << 40) ^ (y << 20) ^ z;
            }

            void AddEdge(long a, long b)
            {
                if (a == b) return;
                var key = a < b ? (a, b) : (b, a);
                edgeCounts.TryGetValue(key, out int c);
                edgeCounts[key] = c + 1;
            }

            for (int i = 0; i + 2 < part.Vertices.Count; i += 3)
            {
                long k0 = Quantize(part.Vertices[i].Position);
                long k1 = Quantize(part.Vertices[i + 1].Position);
                long k2 = Quantize(part.Vertices[i + 2].Position);
                AddEdge(k0, k1);
                AddEdge(k1, k2);
                AddEdge(k2, k0);
            }

            int boundary = 0;
            foreach (var kv in edgeCounts)
            {
                if (kv.Value == 1)
                    boundary++;
            }

            if (boundary > worstCount)
            {
                worstCount = boundary;
                worstPartName = part.Name;
            }
        }

        return worstCount;
    }
}
