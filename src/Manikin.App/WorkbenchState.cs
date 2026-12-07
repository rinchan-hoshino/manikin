using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Manikin.Core.Compiler;
using Manikin.Core.Diagnostics;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Manikin.Core.Templates;

namespace Manikin.App;

internal enum CameraPreset
{
    FullBody = 0,
    FaceShoulders = 1,
    FirstPersonArms = 2
}

internal enum PreviewLightingMode
{
    StudioIndoor = 0,
    OutdoorSunlight = 1
}

public sealed class PoseChoice
{
    public PreviewPoseKind Kind { get; init; }
    public string Label { get; init; } = string.Empty;
    public override string ToString() => Label;
}

public sealed class ExpressionChoice
{
    public FacialExpressionPreset Preset { get; init; }
    public string Label { get; init; } = string.Empty;
    public override string ToString() => Label;
}

public sealed class ViewmodelWeaponChoice
{
    public ViewmodelWeaponKind Kind { get; init; }
    public string Label { get; init; } = string.Empty;
    public override string ToString() => Label;
}

public sealed class ViewmodelActionChoice
{
    public ViewmodelActionKind Kind { get; init; }
    public string Label { get; init; } = string.Empty;
    public override string ToString() => Label;
}

public sealed class LightingChoice
{
    internal PreviewLightingMode Mode { get; init; }
    public string Label { get; init; } = string.Empty;
    public override string ToString() => Label;
}

public sealed class SurvivorChoice
{
    public SurvivorKind Kind { get; init; }
    public string Label { get; init; } = string.Empty;
    public string Codename { get; init; } = string.Empty;
    public string DisplayName => $"{Label} ({Codename})";
    public override string ToString() => DisplayName;
}

public sealed class BodygroupOptionChoice
{
    public int OptionIndex { get; init; }
    public string Label { get; init; } = string.Empty;
    public override string ToString() => Label;
}

internal sealed class PartUiRow : INotifyPropertyChanged
{
    private PartExportMode _mode = PartExportMode.AlwaysVisible;
    private string _bodygroupGroup = string.Empty;
    private int _bodygroupOptionIndex = 1;
    private bool _groupIncludeBlank = true;
    private bool _isGroupIncludeBlankEditable;
    private int _triangleCount;
    private int _vertexCount;
    private bool _includeInFirstPersonArms;

    public int Index { get; init; }
    public string Name { get; init; } = string.Empty;
    public int BodyPartIndex { get; init; } = -1;
    public string BodyPartName { get; init; } = string.Empty;
    public int SubModelIndex { get; init; }
    public int TriangleCount
    {
        get => _triangleCount;
        set
        {
            if (_triangleCount == value) return;
            _triangleCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Subtitle));
        }
    }

    public int VertexCount
    {
        get => _vertexCount;
        set
        {
            if (_vertexCount == value) return;
            _vertexCount = value;
            OnPropertyChanged();
        }
    }

    public bool DefaultActive { get; init; } = true;
    public string MaterialSummary { get; init; } = "默认材质";

    public IReadOnlyList<BodygroupOptionChoice> AvailableOptions => WorkbenchState.BodygroupOptions;

    public string Subtitle => DefaultActive
        ? $"{TriangleCount:N0} 面 / {MaterialSummary}"
        : $"默认隐藏 · {TriangleCount:N0} 面 / {MaterialSummary}";

    public PartExportMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value) return;
            _mode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsAlwaysVisible));
            OnPropertyChanged(nameof(IsHidden));
            OnPropertyChanged(nameof(IsL4nToggle));
            OnPropertyChanged(nameof(CanToggleFirstPerson));
            OnPropertyChanged(nameof(FirstPersonArmToolTip));
        }
    }

    public bool IncludeInFirstPersonArms
    {
        get => _includeInFirstPersonArms;
        set
        {
            if (_includeInFirstPersonArms == value) return;
            _includeInFirstPersonArms = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FirstPersonArmToolTip));
        }
    }

    public bool CanToggleFirstPerson => _mode != PartExportMode.Hidden;

    public string FirstPersonArmToolTip => !CanToggleFirstPerson
        ? "已剔除的部件不会进入第一人称手臂 (v_arms)"
        : _includeInFirstPersonArms
            ? "1P 已开启：该部件会生成进第一人称手臂 (v_arms)，点击关闭"
            : "1P 已关闭：该部件不进入第一人称手臂 (v_arms)，点击开启";

    public string BodygroupGroup
    {
        get => _bodygroupGroup;
        set
        {
            string normalized = value ?? string.Empty;
            if (string.Equals(_bodygroupGroup, normalized, StringComparison.Ordinal)) return;
            _bodygroupGroup = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasBodygroupGroup));
            OnPropertyChanged(nameof(ShowGroupPlaceholder));
        }
    }

    public int BodygroupOptionIndex
    {
        get => _bodygroupOptionIndex;
        set
        {
            int clamped = Math.Clamp(value, 1, 8);
            if (_bodygroupOptionIndex == clamped) return;
            _bodygroupOptionIndex = clamped;
            OnPropertyChanged();
        }
    }

    public bool HasBodygroupGroup => !string.IsNullOrWhiteSpace(_bodygroupGroup);
    public bool ShowGroupPlaceholder => string.IsNullOrEmpty(_bodygroupGroup);

    public bool GroupIncludeBlank
    {
        get => _groupIncludeBlank;
        set
        {
            if (_groupIncludeBlank == value) return;
            _groupIncludeBlank = value;
            OnPropertyChanged();
        }
    }

    public bool IsGroupIncludeBlankEditable
    {
        get => _isGroupIncludeBlankEditable;
        set
        {
            if (_isGroupIncludeBlankEditable == value) return;
            _isGroupIncludeBlankEditable = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(GroupIncludeBlankToolTip));
        }
    }

    public string GroupIncludeBlankToolTip => _isGroupIncludeBlankEditable
        ? "勾选后在多套切换外额外增加一个全关(blank)档位；不勾选则纯粹 A↔B 互斥切换（无光头档）"
        : "组内仅 1 个选项时必须保留全关(blank)档位，以便一键开关";

    public bool IsAlwaysVisible => _mode == PartExportMode.AlwaysVisible;
    public bool IsHidden => _mode == PartExportMode.Hidden;
    public bool IsL4nToggle => _mode == PartExportMode.BodygroupToggle;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal sealed class PhysBoneChainUiRow : INotifyPropertyChanged
{
    private bool _isEnabled;

    public string RootBoneName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public int BoneCount { get; init; }
    public bool DefaultEnabled { get; init; }
    public string BadgeText => $"{BoneCount} 骨";

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value) return;
            _isEnabled = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal sealed class NamedPresetUiRow
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public int BoundCount { get; init; }
    public string DisplayLabel => $"{Name} ({BoundCount}/8)";
    public override string ToString() => DisplayLabel;
}

internal sealed class RosterSlotUiRow : INotifyPropertyChanged
{
    private bool _isBound;
    private bool _isSelected;
    private bool _hasUnsavedChanges;
    private string _boundAvatarName = string.Empty;
    private string _sourcePath = string.Empty;
    private string? _avatarEntryId;

    public SurvivorKind Survivor { get; init; }
    public string ShortName { get; init; } = string.Empty;

    public bool IsBound
    {
        get => _isBound;
        set
        {
            if (_isBound == value) return;
            _isBound = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplaySubText));
            OnPropertyChanged(nameof(ToolTipText));
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public bool HasUnsavedChanges
    {
        get => _hasUnsavedChanges;
        set
        {
            if (_hasUnsavedChanges == value) return;
            _hasUnsavedChanges = value;
            OnPropertyChanged();
        }
    }

    public string BoundAvatarName
    {
        get => _boundAvatarName;
        set
        {
            string norm = value ?? string.Empty;
            if (string.Equals(_boundAvatarName, norm, StringComparison.Ordinal)) return;
            _boundAvatarName = norm;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplaySubText));
            OnPropertyChanged(nameof(ToolTipText));
        }
    }

    public string SourcePath
    {
        get => _sourcePath;
        set
        {
            string norm = value ?? string.Empty;
            if (string.Equals(_sourcePath, norm, StringComparison.Ordinal)) return;
            _sourcePath = norm;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ToolTipText));
        }
    }

    public string? AvatarEntryId
    {
        get => _avatarEntryId;
        set
        {
            if (string.Equals(_avatarEntryId, value, StringComparison.Ordinal)) return;
            _avatarEntryId = value;
            OnPropertyChanged();
        }
    }

    public string DisplaySubText
    {
        get
        {
            if (!_isBound || string.IsNullOrWhiteSpace(_boundAvatarName))
                return "未存入";

            string name = _boundAvatarName.Trim();
            return name.Length > 14 ? name[..13] + "…" : name;
        }
    }

    public string ToolTipText => _isBound
        ? $"{ShortName} 已存入：{_boundAvatarName}\n来源：{_sourcePath}\n点击将该槽位深拷贝载入临时试装台预览；点击右上角 × 清空该槽位"
        : $"{ShortName}（未存入）\n点击切换到该幸存者预览，调好参数后点击「存入槽位」即可写入当前方案";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal sealed class EnvironmentCheckUiRow
{
    public required EnvironmentCheckItem Item { get; init; }
    public string Title => Item.Title;
    public string Summary => Item.Summary;
    public string Detail => Item.Detail;
    public DoctorStatus Status => Item.Status;
    public DoctorActionKind ActionKind => Item.ActionKind;
    public string ActionLabel => Item.ActionLabel ?? string.Empty;
    public bool HasAction => Item.ActionKind != DoctorActionKind.None && !string.IsNullOrWhiteSpace(Item.ActionLabel);
    public string StatusTag => Item.Status switch
    {
        DoctorStatus.Pass => "PASS",
        DoctorStatus.Warning => "WARN",
        _ => "ERROR"
    };
    public string StatusGlyph => Item.Status switch
    {
        DoctorStatus.Pass => "●",
        DoctorStatus.Warning => "▲",
        _ => "✕"
    };
}

internal sealed class DiagnosticUiRow
{
    public required AvatarDiagnosticItem Item { get; init; }
    public string Title => Item.Title;
    public string Explanation => Item.Explanation;
    public string FixSuggestion => Item.FixSuggestion;
    public string SummaryLine => string.IsNullOrWhiteSpace(Item.FixSuggestion) || Item.Severity == DiagnosticSeverity.Pass
        ? Item.Explanation
        : $"{Item.Explanation} 建议：{Item.FixSuggestion}";
    public DiagnosticSeverity Severity => Item.Severity;
    public DiagnosticFocusAction FocusAction => Item.FocusAction;
    public string FocusActionLabel => Item.FocusActionLabel ?? string.Empty;
    public bool HasFocusAction => Item.FocusAction != DiagnosticFocusAction.None && !string.IsNullOrWhiteSpace(Item.FocusActionLabel);
    public string SeverityTag => Item.Severity switch
    {
        DiagnosticSeverity.Pass => "PASS",
        DiagnosticSeverity.Warning => "WARN",
        _ => "ERROR"
    };
    public string SeverityGlyph => Item.Severity switch
    {
        DiagnosticSeverity.Pass => "●",
        DiagnosticSeverity.Warning => "▲",
        _ => "✕"
    };
    public string CategoryLabel => Item.Category switch
    {
        DiagnosticCategory.SkeletonAndSkinning => "骨骼蒙皮",
        DiagnosticCategory.FirstPersonView => "1P 视野",
        DiagnosticCategory.MaterialsAndTextures => "材质贴图",
        DiagnosticCategory.PhysicsJiggleBones => "物理动骨",
        DiagnosticCategory.L4d2AddonConflicts => "Mod 冲突",
        DiagnosticCategory.CacheAndPipeline => "缓存管线",
        _ => "诊断"
    };
}

internal sealed class WorkbenchState : INotifyPropertyChanged
{
    public static readonly SurvivorKind[] RosterOrder =
    [
        SurvivorKind.Zoey,
        SurvivorKind.Nick,
        SurvivorKind.Rochelle,
        SurvivorKind.Coach,
        SurvivorKind.Ellis,
        SurvivorKind.Bill,
        SurvivorKind.Francis,
        SurvivorKind.Louis
    ];

    public static readonly IReadOnlyList<SurvivorChoice> Survivors =
    [
        new SurvivorChoice { Kind = SurvivorKind.Zoey, Label = "[一代] Zoey", Codename = "teenangst" },
        new SurvivorChoice { Kind = SurvivorKind.Bill, Label = "[一代] Bill", Codename = "namvet" },
        new SurvivorChoice { Kind = SurvivorKind.Francis, Label = "[一代] Francis", Codename = "biker" },
        new SurvivorChoice { Kind = SurvivorKind.Louis, Label = "[一代] Louis", Codename = "manager" },
        new SurvivorChoice { Kind = SurvivorKind.Rochelle, Label = "[二代] Rochelle", Codename = "producer" },
        new SurvivorChoice { Kind = SurvivorKind.Nick, Label = "[二代] Nick", Codename = "gambler" },
        new SurvivorChoice { Kind = SurvivorKind.Coach, Label = "[二代] Coach", Codename = "coach" },
        new SurvivorChoice { Kind = SurvivorKind.Ellis, Label = "[二代] Ellis", Codename = "mechanic" }
    ];

    public static readonly IReadOnlyList<PoseChoice> PreviewPoses =
    [
        new PoseChoice { Kind = PreviewPoseKind.BindPose, Label = "基准站姿" },
        new PoseChoice { Kind = PreviewPoseKind.Pistol, Label = "持手枪待机" },
        new PoseChoice { Kind = PreviewPoseKind.WalkPistol, Label = "持手枪行走" },
        new PoseChoice { Kind = PreviewPoseKind.Rifle, Label = "持步枪待机" },
        new PoseChoice { Kind = PreviewPoseKind.Run, Label = "持步枪奔跑" },
        new PoseChoice { Kind = PreviewPoseKind.CrouchRifle, Label = "下蹲持枪" },
        new PoseChoice { Kind = PreviewPoseKind.Shotgun, Label = "持霰弹待机" },
        new PoseChoice { Kind = PreviewPoseKind.Melee, Label = "持近战待机" },
        new PoseChoice { Kind = PreviewPoseKind.Medkit, Label = "打药包自疗" }
    ];

    public static readonly IReadOnlyList<ExpressionChoice> PreviewExpressions =
    [
        new ExpressionChoice { Preset = FacialExpressionPreset.None, Label = "默认表情" },
        new ExpressionChoice { Preset = FacialExpressionPreset.SpeakAa, Label = "说话 (aa)" },
        new ExpressionChoice { Preset = FacialExpressionPreset.SpeakOh, Label = "惊呼 (oh)" },
        new ExpressionChoice { Preset = FacialExpressionPreset.Smile, Label = "微笑" },
        new ExpressionChoice { Preset = FacialExpressionPreset.Blink, Label = "眨眼" },
        new ExpressionChoice { Preset = FacialExpressionPreset.Pain, Label = "受击" }
    ];

    public static readonly IReadOnlyList<ViewmodelWeaponChoice> Preview1PWeapons =
    [
        new ViewmodelWeaponChoice { Kind = ViewmodelWeaponKind.DesertEagle, Label = "沙漠之鹰" },
        new ViewmodelWeaponChoice { Kind = ViewmodelWeaponKind.Pistols, Label = "手枪" },
        new ViewmodelWeaponChoice { Kind = ViewmodelWeaponKind.Rifle, Label = "突击步枪" },
        new ViewmodelWeaponChoice { Kind = ViewmodelWeaponKind.Medkit, Label = "急救包" }
    ];

    public static readonly IReadOnlyList<ViewmodelActionChoice> Preview1PActions =
    [
        new ViewmodelActionChoice { Kind = ViewmodelActionKind.Idle, Label = "持枪待机" },
        new ViewmodelActionChoice { Kind = ViewmodelActionKind.Deploy, Label = "切枪取出" },
        new ViewmodelActionChoice { Kind = ViewmodelActionKind.Reload, Label = "换弹检视" }
    ];

    public static readonly IReadOnlyList<LightingChoice> PreviewLightingModes =
    [
        new LightingChoice { Mode = PreviewLightingMode.StudioIndoor, Label = "室内棚光" },
        new LightingChoice { Mode = PreviewLightingMode.OutdoorSunlight, Label = "户外强阳光 2x" }
    ];

    public static readonly IReadOnlyList<BodygroupOptionChoice> BodygroupOptions =
    [
        new BodygroupOptionChoice { OptionIndex = 1, Label = "选项1" },
        new BodygroupOptionChoice { OptionIndex = 2, Label = "选项2" },
        new BodygroupOptionChoice { OptionIndex = 3, Label = "选项3" },
        new BodygroupOptionChoice { OptionIndex = 4, Label = "选项4" }
    ];

    public ManikinConverter Converter { get; } = new();
    public L4d2EnvironmentInfo Environment { get; private set; }
    public ConvertOptions Options { get; } = new();

    private string? _loadedFilePath;
    private AvatarPackageEntry? _selectedEntry;

    public string? LoadedFilePath
    {
        get => _loadedFilePath;
        private set
        {
            if (string.Equals(_loadedFilePath, value, StringComparison.Ordinal)) return;
            _loadedFilePath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SourceFilePath));
        }
    }

    public string? SourceFilePath => LoadedFilePath;

    private string? _sourceUnityProjectPath;
    public string? SourceUnityProjectPath
    {
        get => _sourceUnityProjectPath;
        private set
        {
            if (string.Equals(_sourceUnityProjectPath, value, StringComparison.Ordinal)) return;
            _sourceUnityProjectPath = value;
            OnPropertyChanged();
        }
    }

    public AvatarScene? LoadedScene { get; private set; }
    private AvatarPreviewSession? _previewSession;
    private AvatarPreviewData? _cachedTrueMdlPreviewData;
    private string? _cachedTrueMdlSignature;
    private CancellationTokenSource? _liveCompileDebounceCts;
    private readonly SourceJiggleBoneSimulator _jiggleSimulator = new();

    public AvatarInspectResult? InspectResult { get; private set; }
    public AvatarPreviewData? PreviewData { get; private set; }
    public bool IsCompiledVpkDirectMode { get; private set; }
    public string? CompiledVpkPath { get; private set; }
    public bool IsCompilingTrueMdl { get; private set; }
    public bool SuppressAutoLiveMdlCompile { get; set; }
    public bool HasEditableScene => LoadedScene is not null;

    public event Action? LiveMdlCompileStateChanged;
    public event Action? LiveMdlUpdated;

    public SurvivorAnimationLibrary? AnimationLibrary { get; private set; }
    public ObservableCollection<SourceAnimationSequenceEntry> FilteredSequences { get; } = [];
    public IReadOnlyList<SourceInspectionPreset> CuratedPresets => SourceAnimationCatalog.CuratedPresets;
    public IReadOnlyList<string> AnimationCategories => SourceAnimationCatalog.AllCategories;
    public static readonly float[] PlaybackSpeedChoices = [0.1f, 0.25f, 0.5f, 1.0f];

    private string _sequenceSearchQuery = string.Empty;
    public string SequenceSearchQuery
    {
        get => _sequenceSearchQuery;
        set
        {
            string norm = value ?? string.Empty;
            if (string.Equals(_sequenceSearchQuery, norm, StringComparison.Ordinal)) return;
            _sequenceSearchQuery = norm;
            OnPropertyChanged();
            ApplySequenceFilter();
        }
    }

    private string _selectedSequenceCategory = "全部";
    public string SelectedSequenceCategory
    {
        get => _selectedSequenceCategory;
        set
        {
            string norm = string.IsNullOrWhiteSpace(value) ? "全部" : value;
            if (string.Equals(_selectedSequenceCategory, norm, StringComparison.Ordinal)) return;
            _selectedSequenceCategory = norm;
            OnPropertyChanged();
            ApplySequenceFilter();
        }
    }

    public SourceAnimationSequenceEntry? SelectedSequence { get; private set; }
    public string? ActiveSequenceName { get; private set; }
    public string ActivePresetId { get; private set; } = "bindpose";
    public float PlaybackSpeed { get; private set; } = 1.0f;
    public float CurrentFrame { get; private set; }
    public int TotalFrames { get; private set; } = 1;
    public float CurrentSequenceFps { get; private set; } = 30f;
    public float MoveYawDeg { get; private set; }
    public float BodyPitchDeg { get; private set; }
    public float BodyYawDeg { get; private set; }
    public bool AutoEquipRecommendedWeapon { get; set; } = true;

    public int TotalSequenceCount => AnimationLibrary?.Sequences.Count ?? 0;
    public string AnimationCatalogHeaderText => TotalSequenceCount > 0
        ? (FilteredSequences.Count == TotalSequenceCount
            ? $"动作库 ({TotalSequenceCount})"
            : $"动作库 ({FilteredSequences.Count}/{TotalSequenceCount})")
        : "动作库 (内置姿态)";
    public string FrameReadoutText => $"帧 {(int)MathF.Round(CurrentFrame)} / {Math.Max(1, TotalFrames)}";
    public ObservableCollection<AvatarPackageEntry> AvailableEntries { get; } = [];
    public AvatarPackageEntry? SelectedEntry
    {
        get => _selectedEntry;
        set
        {
            if (ReferenceEquals(_selectedEntry, value)) return;
            _selectedEntry = value;
            OnPropertyChanged();
        }
    }

    public ObservableCollection<PartUiRow> Parts { get; } = [];
    public ObservableCollection<PhysBoneChainUiRow> PhysBoneChains { get; } = [];
    public ObservableCollection<RosterSlotUiRow> RosterSlots { get; } = [];
    public ObservableCollection<NamedPresetUiRow> NamedPresets { get; } = [];

    // Stage 1: Environment Doctor, Pre-Flight Diagnostics & Pipeline Logs
    public EnvironmentDoctorReport? EnvironmentReport { get; private set; }
    public AvatarDiagnosticsReport? DiagnosticsReport { get; private set; }
    public ObservableCollection<EnvironmentCheckUiRow> EnvironmentChecks { get; } = [];
    public ObservableCollection<EnvironmentCheckUiRow> MissingEnvironmentChecks { get; } = [];
    public ObservableCollection<DiagnosticUiRow> DiagnosticItems { get; } = [];
    public string? CustomUnityExePath { get; set; }

    private readonly object _logLock = new();
    private readonly List<string> _logLines = new(128);
    private string? _lastLoggedLine;
    private RetargetedModel? _latestRetargetedModelForDiagnostics;

    public event Action? LogUpdated;
    public WorkspaceProfile Profile { get; private set; } = WorkspaceProfile.CreateDefault();
    public string? ProfilePathOverride { get; }
    public NamedRosterPreset ActiveRosterPreset => Profile.GetActivePreset();
    public string ActivePresetName => ActiveRosterPreset.Name;
    public int BoundRosterCount => RosterSlots.Count(s => s.IsBound);
    public bool HasUnsavedChangesForActiveSlot => ComputeHasUnsavedChangesForActiveSlot();
    public string PhysBoneSummaryText => PhysBoneChains.Count == 0
        ? "当前模型无物理动骨链"
        : $"动骨链 (已启用 {PhysBoneChains.Count(c => c.IsEnabled)}/{PhysBoneChains.Count})";
    public byte[]? AutoVguiPortraitPng { get; set; }
    public byte[]? CustomCapturedPortraitPng { get; set; }
    public byte[]? CustomLocalPortraitPng { get; set; }
    public byte[]? CustomIncapPortraitPng { get; set; }
    public bool VguiThumbnailDirty { get; set; }
    public long VguiThumbnailDirtyTicks { get; private set; }

    public byte[]? ResolveEffectivePortraitSourceBytes(byte[]? autoFallback = null)
    {
        var cfg = Options.PortraitSettings ?? new VguiPortraitSettings();
        if (cfg.SourceMode == PortraitSourceMode.LocalImage)
        {
            if (CustomLocalPortraitPng is { Length: > 0 })
                return CustomLocalPortraitPng;
            if (!string.IsNullOrWhiteSpace(cfg.LocalImagePath) && File.Exists(cfg.LocalImagePath))
            {
                CustomLocalPortraitPng = WicPngCodec.ConvertImageFileToPngBytes(cfg.LocalImagePath);
                if (CustomLocalPortraitPng is { Length: > 0 })
                    return CustomLocalPortraitPng;
            }
        }
        else if (cfg.SourceMode == PortraitSourceMode.Captured3D && CustomCapturedPortraitPng is { Length: > 0 })
        {
            return CustomCapturedPortraitPng;
        }

        return autoFallback ?? AutoVguiPortraitPng;
    }

    public byte[]? ResolveEffectiveIncapSourceBytes()
    {
        var cfg = Options.PortraitSettings ?? new VguiPortraitSettings();
        if (!cfg.UseCustomIncapImage)
            return null;

        if (CustomIncapPortraitPng is { Length: > 0 })
            return CustomIncapPortraitPng;

        if (!string.IsNullOrWhiteSpace(cfg.CustomIncapImagePath) && File.Exists(cfg.CustomIncapImagePath))
        {
            CustomIncapPortraitPng = WicPngCodec.ConvertImageFileToPngBytes(cfg.CustomIncapImagePath);
            return CustomIncapPortraitPng;
        }

        return null;
    }

    public void ResetPortraitStudioToAutoDefault()
    {
        Options.PortraitSettings = new VguiPortraitSettings();
        CustomCapturedPortraitPng = null;
        CustomLocalPortraitPng = null;
        CustomIncapPortraitPng = null;
        MarkVguiThumbnailDirty();
        RefreshRosterSlotUi();
    }

    public void MarkVguiThumbnailDirty()
    {
        VguiThumbnailDirty = true;
        VguiThumbnailDirtyTicks = System.Environment.TickCount64;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public string OutputDirectory { get; set; }

    public int MaterialRevision { get; private set; }
    public int GeometryRevision { get; private set; }
    public int PartGeometryRevision { get; private set; }
    public int PoseRevision { get; private set; }
    public int VisibilityRevision { get; private set; }

    public PreviewPoseKind ActivePose { get; private set; } = PreviewPoseKind.BindPose;
    public FacialExpressionPreset ActiveExpression { get; private set; } = FacialExpressionPreset.None;
    public float ExpressionWeight { get; private set; } = 1.0f;
    public bool ShowHolsteredAttachments { get; private set; } = true;
    public bool IsPlaybackPlaying { get; private set; }
    public float PlaybackTimeSeconds { get; private set; }
    public bool UseGame1PCamera { get; private set; } = true;
    public ViewmodelWeaponKind Active1PWeapon { get; private set; } = ViewmodelWeaponKind.DesertEagle;
    public ViewmodelActionKind Active1PAction { get; private set; } = ViewmodelActionKind.Idle;
    public bool IsFirstPersonMode => ActivePreset == CameraPreset.FirstPersonArms;
    public bool CanAnimateCurrentMode =>
        IsFirstPersonMode
        || (!string.IsNullOrWhiteSpace(ActiveSequenceName) && TotalFrames > 1)
        || (string.IsNullOrWhiteSpace(ActiveSequenceName) && ActivePose != PreviewPoseKind.BindPose);

    public PreviewLightingMode ActiveLighting { get; private set; } = PreviewLightingMode.StudioIndoor;
    private bool _showDebugOverlays;
    public bool ShowDebugOverlays
    {
        get => _showDebugOverlays;
        set
        {
            if (_showDebugOverlays == value) return;
            _showDebugOverlays = value;
            OnPropertyChanged();
        }
    }
    public string? ExternalL4d2ModelsRoot { get; set; }
    public string? L4d2AddonsDirOverride { get; set; }
    public EvaluatedSkeletonPose? ActiveEvaluatedPose { get; private set; }
    public SourceWeaponMesh? ActiveWeaponMesh { get; private set; }
    public Vector4 ActiveWeaponTint { get; private set; } = new(0.32f, 0.35f, 0.40f, 1.0f);
    public IReadOnlyList<EvaluatedAttachmentItem> ActiveHolsteredAttachments { get; private set; } = [];
    public EvaluatedViewmodelPreview? ActiveViewmodelPreview { get; private set; }

    public string? EffectiveL4d2ModelsRoot =>
        !string.IsNullOrWhiteSpace(ExternalL4d2ModelsRoot)
            ? ExternalL4d2ModelsRoot
            : (!string.IsNullOrWhiteSpace(Options.CustomL4d2RootPath)
                ? Options.CustomL4d2RootPath
                : Environment.L4d2RootPath);

    // Orbit camera in Source Z-Up inches (avatar faces -Y, +X is avatar-left, +Z is up)
    public CameraPreset ActivePreset { get; private set; } = CameraPreset.FullBody;
    public float CameraYaw { get; set; } = 0.24f;
    public float CameraPitch { get; set; } = 0.08f;
    public float CameraDistance { get; set; } = 108f;
    public Vector3 CameraTarget { get; set; } = new(0f, 0f, 36f);

    public float WeaponHandForwardOffset { get; set; } = 0.0f;

    public bool AutoUseNekoMdl
    {
        get => Options.PreferredCompiler != CompilerKind.StudioMdl;
        set => Options.PreferredCompiler = value ? CompilerKind.Auto : CompilerKind.StudioMdl;
    }

    private readonly object _statusLock = new();
    private bool _isBusy;
    private string _busyStage = string.Empty;
    private int _busyPercent;
    private string _statusMessage = "拖入 VRChat 模型或 Unity 工程目录开始预览与转换";
    private bool _isErrorStatus;
    private bool _isSuccessStatus;

    public bool HasModel => PreviewData is not null;

    public int L4nToggleCount => ComputeDistinctL4nBodygroupCount();

    private int ComputeDistinctL4nBodygroupCount(PartUiRow? pendingRow = null, PartExportMode? pendingMode = null, string? pendingGroup = null)
    {
        int ungrouped = 0;
        var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Parts)
        {
            var mode = ReferenceEquals(p, pendingRow) && pendingMode.HasValue ? pendingMode.Value : p.Mode;
            if (mode != PartExportMode.BodygroupToggle) continue;
            string grp = (ReferenceEquals(p, pendingRow) && pendingGroup is not null ? pendingGroup : p.BodygroupGroup).Trim();
            if (string.IsNullOrEmpty(grp))
                ungrouped++;
            else
                groups.Add(grp);
        }
        return ungrouped + groups.Count;
    }

    public int VisibleTriangleCount => Parts
        .Where(p => p.Mode != PartExportMode.Hidden)
        .Sum(p => p.TriangleCount);

    public int VisibleVertexCount => Parts
        .Where(p => p.Mode != PartExportMode.Hidden)
        .Sum(p => p.VertexCount);

    public int FinalBoneCount => PreviewData?.FinalBoneCount ?? 0;

    public int OriginalBoneCount => PreviewData?.OriginalBoneCount ?? InspectResult?.TotalBones ?? 0;

    public bool IsBoneCountSafe => FinalBoneCount <= 128;

    public WorkbenchState(string? profilePathOverride = null)
    {
        ProfilePathOverride = profilePathOverride;
        Environment = Converter.DetectEnvironment();
        string docs = System.Environment.GetFolderPath(System.Environment.SpecialFolder.DesktopDirectory);
        OutputDirectory = !string.IsNullOrWhiteSpace(docs) && Directory.Exists(docs)
            ? docs
            : System.Environment.CurrentDirectory;

        foreach (SurvivorKind surv in RosterOrder)
        {
            RosterSlots.Add(new RosterSlotUiRow
            {
                Survivor = surv,
                ShortName = surv.ToString()
            });
        }

        LoadWorkspaceProfile();
        RefreshAnimationCatalog();
        RefreshEnvironmentDoctor(probeAddonsWrite: false);
        AppendLog("启动", $"Manikin v{AppVersionInfo.GetCurrentAppVersion(typeof(WorkbenchState).Assembly)} 工作台已就绪");
    }

    public void LoadWorkspaceProfile()
    {
        Profile = WorkspaceProfileStore.Load(ProfilePathOverride);
        if (!string.IsNullOrWhiteSpace(Profile.LastOutputDirectory) && Directory.Exists(Profile.LastOutputDirectory))
        {
            OutputDirectory = Profile.LastOutputDirectory;
        }
        Options.TargetSurvivor = Profile.LastSelectedSurvivor;
        RefreshRosterSlotUi();
    }

    public void RefreshRosterSlotUi()
    {
        var activePreset = Profile.GetActivePreset();
        var bindings = activePreset.Bindings;

        NamedPresets.Clear();
        foreach (var preset in Profile.Presets)
        {
            NamedPresets.Add(new NamedPresetUiRow
            {
                Id = preset.Id,
                Name = preset.Name,
                BoundCount = preset.Bindings.Count(kv => kv.Value is not null && !string.IsNullOrWhiteSpace(kv.Value.SourcePath))
            });
        }

        bool activeDirty = ComputeHasUnsavedChangesForActiveSlot();
        foreach (var slot in RosterSlots)
        {
            slot.IsSelected = slot.Survivor == Options.TargetSurvivor;
            if (bindings.TryGetValue(slot.Survivor, out var binding) &&
                !string.IsNullOrWhiteSpace(binding.SourcePath))
            {
                slot.IsBound = true;
                slot.BoundAvatarName = !string.IsNullOrWhiteSpace(binding.AvatarDisplayName)
                    ? binding.AvatarDisplayName
                    : Path.GetFileNameWithoutExtension(binding.SourcePath);
                slot.SourcePath = binding.SourcePath;
                slot.AvatarEntryId = binding.AvatarEntryId;
                slot.HasUnsavedChanges = slot.IsSelected && activeDirty;
            }
            else
            {
                slot.IsBound = false;
                slot.BoundAvatarName = string.Empty;
                slot.SourcePath = string.Empty;
                slot.AvatarEntryId = null;
                slot.HasUnsavedChanges = false;
            }
        }
        OnPropertyChanged(nameof(BoundRosterCount));
        OnPropertyChanged(nameof(ActivePresetName));
        OnPropertyChanged(nameof(HasUnsavedChangesForActiveSlot));
    }

    private bool ComputeHasUnsavedChangesForActiveSlot()
    {
        if (!HasModel || LoadedScene is null)
            return false;

        var activePreset = Profile.GetActivePreset();
        if (!activePreset.Bindings.TryGetValue(Options.TargetSurvivor, out var binding) ||
            string.IsNullOrWhiteSpace(binding.SourcePath))
        {
            return false;
        }

        if (!IsCurrentSceneMatchingBinding(binding))
            return true;

        var currentSnapshot = CaptureCurrentPreset();
        return !currentSnapshot.ContentEquals(binding.OptionsPreset);
    }

    /// <summary>
    /// Returns all survivor slots in the active named roster preset that are bound to the currently loaded
    /// avatar scene AND have unsaved right-panel edits (e.g. L4N toggles, 1P switches, PhysBone overrides, or
    /// proportion tweaks) compared to the workbench's live state — even if the user switched the target dropdown.
    /// </summary>
    public IReadOnlyList<SurvivorKind> FindUnsavedBoundSlotsForCurrentScene()
    {
        var dirty = new List<SurvivorKind>();
        if (!HasModel || LoadedScene is null)
            return dirty;

        var activePreset = Profile.GetActivePreset();
        SavedConvertPreset? currentSnapshot = null;

        foreach (SurvivorKind surv in RosterOrder)
        {
            if (!activePreset.Bindings.TryGetValue(surv, out var binding) ||
                string.IsNullOrWhiteSpace(binding.SourcePath))
            {
                continue;
            }

            if (!IsCurrentSceneMatchingBinding(binding))
                continue;

            currentSnapshot ??= CaptureCurrentPreset();
            if (!currentSnapshot.ContentEquals(binding.OptionsPreset))
            {
                dirty.Add(surv);
            }
        }

        return dirty;
    }

    public bool IsSurvivorBound(SurvivorKind survivor) =>
        ActiveRosterPreset.Bindings.ContainsKey(survivor);

    public SurvivorSlotBinding? GetSurvivorBinding(SurvivorKind survivor) =>
        ActiveRosterPreset.Bindings.TryGetValue(survivor, out var b) ? b : null;

    public IReadOnlyList<SurvivorSlotBinding> GetOrderedRosterBindings()
    {
        var bindings = ActiveRosterPreset.Bindings;
        var list = new List<SurvivorSlotBinding>(8);
        foreach (SurvivorKind surv in RosterOrder)
        {
            if (bindings.TryGetValue(surv, out var binding) &&
                !string.IsNullOrWhiteSpace(binding.SourcePath))
            {
                list.Add(binding.Clone());
            }
        }
        return list;
    }

    public bool SelectRosterPreset(string presetId, bool saveToDisk = true)
    {
        if (!Profile.SelectPreset(presetId))
            return false;

        RefreshRosterSlotUi();
        if (saveToDisk)
            PersistProfileSafe();
        return true;
    }

    public NamedRosterPreset CreateRosterPreset(string? name = null, bool saveToDisk = true)
    {
        var created = Profile.CreatePreset(name);
        RefreshRosterSlotUi();
        if (saveToDisk)
            PersistProfileSafe();
        return created;
    }

    public NamedRosterPreset DuplicateActiveRosterPreset(string? name = null, bool saveToDisk = true)
    {
        var copy = Profile.DuplicateActivePreset(name);
        RefreshRosterSlotUi();
        if (saveToDisk)
            PersistProfileSafe();
        return copy;
    }

    public bool RenameActiveRosterPreset(string newName, bool saveToDisk = true)
    {
        if (!Profile.RenameActivePreset(newName))
            return false;

        RefreshRosterSlotUi();
        if (saveToDisk)
            PersistProfileSafe();
        return true;
    }

    public NamedRosterPreset DeleteActiveRosterPreset(bool saveToDisk = true)
    {
        var next = Profile.DeleteActivePreset();
        RefreshRosterSlotUi();
        if (saveToDisk)
            PersistProfileSafe();
        return next;
    }

    public bool IsCurrentSceneMatchingBinding(SurvivorSlotBinding binding)
    {
        if (!HasModel)
            return false;

        string? currentSource = !string.IsNullOrWhiteSpace(LoadedFilePath)
            ? LoadedFilePath
            : LoadedScene?.SourcePath;
        if (string.IsNullOrWhiteSpace(currentSource))
            return false;

        string currentKey = WorkspaceProfile.MakeAvatarKey(currentSource, SelectedEntry?.Id ?? LoadedScene?.SelectedEntryId);
        string bindingKey = WorkspaceProfile.MakeAvatarKey(binding.SourcePath, binding.AvatarEntryId);
        return string.Equals(currentKey, bindingKey, StringComparison.OrdinalIgnoreCase);
    }

    public SavedConvertPreset CaptureCurrentPreset()
    {
        SyncPartModesToOptions();
        Options.WeaponHandOffset = new Vector3(0f, -WeaponHandForwardOffset, 0f);
        return SavedConvertPreset.FromConvertOptions(Options);
    }

    /// <summary>
    /// Persists only global workspace metadata (output directory, last selected survivor, last Unity project)
    /// WITHOUT mutating any saved preset or survivor slot binding.
    /// </summary>
    public void SaveWorkspaceMetadataOnly(bool saveToDisk = true)
    {
        Profile.LastOutputDirectory = OutputDirectory;
        Profile.LastSelectedSurvivor = Options.TargetSurvivor;
        if (!string.IsNullOrWhiteSpace(SourceUnityProjectPath))
            Profile.LastUnityProjectPath = SourceUnityProjectPath;

        RefreshRosterSlotUi();
        if (saveToDisk)
            PersistProfileSafe();
    }

    /// <summary>
    /// Explicitly saves a deep-cloned snapshot of the current temporary workbench into the
    /// specified survivor slot of the active named preset.
    /// </summary>
    public void SaveCurrentWorkbenchToSurvivorSlot(SurvivorKind survivor, bool saveToDisk = true)
    {
        if (!HasModel || LoadedScene is null)
            return;

        string sourcePath = !string.IsNullOrWhiteSpace(LoadedFilePath)
            ? LoadedFilePath
            : LoadedScene.SourcePath;
        if (string.IsNullOrWhiteSpace(sourcePath))
            return;

        var activePreset = Profile.GetActivePreset();
        string? entryId = SelectedEntry?.Id ?? LoadedScene.SelectedEntryId;
        var presetSnapshot = CaptureCurrentPreset().Clone();
        string displayName = !string.IsNullOrWhiteSpace(Options.AddonTitle)
            ? Options.AddonTitle.Trim()
            : LoadedScene.Name;

        string? cachedPortrait = activePreset.Bindings.TryGetValue(survivor, out var prev)
            ? prev.CachedPortraitPath
            : null;
        byte[]? effectivePortrait = ResolveEffectivePortraitSourceBytes();
        if (effectivePortrait is { Length: > 0 })
        {
            cachedPortrait = WorkspaceProfileStore.SaveCachedPortrait(
                survivor, effectivePortrait, ProfilePathOverride, activePreset.Id)
                ?? cachedPortrait;
        }

        string? cachedIncapPortrait = activePreset.Bindings.TryGetValue(survivor, out var prevIncap)
            ? prevIncap.CachedIncapPortraitPath
            : null;
        byte[]? effectiveIncap = ResolveEffectiveIncapSourceBytes();
        if (effectiveIncap is { Length: > 0 })
        {
            cachedIncapPortrait = WorkspaceProfileStore.SaveCachedIncapPortrait(
                survivor, effectiveIncap, ProfilePathOverride, activePreset.Id)
                ?? cachedIncapPortrait;
        }
        else if (!Options.PortraitSettings.UseCustomIncapImage)
        {
            cachedIncapPortrait = null;
        }

        activePreset.Bindings[survivor] = new SurvivorSlotBinding
        {
            Survivor = survivor,
            SourcePath = sourcePath,
            AvatarEntryId = entryId,
            AvatarDisplayName = displayName,
            OptionsPreset = presetSnapshot,
            CachedPortraitPath = cachedPortrait,
            CachedIncapPortraitPath = cachedIncapPortrait
        };
        activePreset.UpdatedAtUtc = DateTime.UtcNow;

        Profile.LastOutputDirectory = OutputDirectory;
        Profile.LastSelectedSurvivor = Options.TargetSurvivor;
        if (!string.IsNullOrWhiteSpace(SourceUnityProjectPath))
            Profile.LastUnityProjectPath = SourceUnityProjectPath;

        RefreshRosterSlotUi();
        if (saveToDisk)
            PersistProfileSafe();
    }

    public void BindSlotExplicit(SurvivorSlotBinding binding, bool saveToDisk = true)
    {
        var activePreset = Profile.GetActivePreset();
        activePreset.Bindings[binding.Survivor] = binding.Clone();
        activePreset.UpdatedAtUtc = DateTime.UtcNow;
        RefreshRosterSlotUi();
        if (saveToDisk)
            PersistProfileSafe();
    }

    public void CachePortraitForActiveBoundSlot(byte[]? pngBytes)
    {
        if (pngBytes is not { Length: > 0 } || HasUnsavedChangesForActiveSlot)
            return;

        var activePreset = Profile.GetActivePreset();
        if (activePreset.Bindings.TryGetValue(Options.TargetSurvivor, out var binding) &&
            IsCurrentSceneMatchingBinding(binding))
        {
            string? path = WorkspaceProfileStore.SaveCachedPortrait(
                Options.TargetSurvivor, pngBytes, ProfilePathOverride, activePreset.Id);
            if (!string.IsNullOrWhiteSpace(path))
            {
                binding.CachedPortraitPath = path;
                PersistProfileSafe();
            }
        }
    }

    public void UnbindSurvivorSlot(SurvivorKind survivor, bool saveToDisk = true)
    {
        var activePreset = Profile.GetActivePreset();
        if (activePreset.Bindings.Remove(survivor))
        {
            activePreset.UpdatedAtUtc = DateTime.UtcNow;
            RefreshRosterSlotUi();
            if (saveToDisk)
                PersistProfileSafe();
        }
    }

    public void ClearAllRosterBindings(bool saveToDisk = true)
    {
        var activePreset = Profile.GetActivePreset();
        if (activePreset.Bindings.Count == 0)
            return;

        activePreset.Bindings.Clear();
        activePreset.UpdatedAtUtc = DateTime.UtcNow;
        RefreshRosterSlotUi();
        if (saveToDisk)
            PersistProfileSafe();
    }

    public void PersistProfileSafe()
    {
        try
        {
            Profile.LastOutputDirectory = OutputDirectory;
            Profile.LastSelectedSurvivor = Options.TargetSurvivor;
            if (!string.IsNullOrWhiteSpace(SourceUnityProjectPath))
                Profile.LastUnityProjectPath = SourceUnityProjectPath;
            WorkspaceProfileStore.SaveAtomic(Profile, ProfilePathOverride);
        }
        catch
        {
            // Non-fatal persistence failure (e.g. read-only profile location)
        }
    }

    public void ApplySavedPresetToCurrentScene(SavedConvertPreset preset)
    {
        if (preset is null)
            return;

        // Always operate on a deep clone so temporary workbench edits can never mutate the stored preset
        var snapshot = preset.Clone();
        snapshot.ApplyToConvertOptions(Options, replacePartDictionaries: true);
        if (string.IsNullOrWhiteSpace(snapshot.AddonTitle) && LoadedScene is not null)
        {
            Options.AddonTitle = LoadedScene.Name;
        }
        WeaponHandForwardOffset = -Options.WeaponHandOffset.Y;

        if (LoadedScene is not null)
        {
            var recommended1p = AvatarRetargetPipeline.BuildFirstPersonRecommendedPartNames(LoadedScene);
            foreach (var row in Parts)
            {
                if (snapshot.PartModes.TryGetValue(row.Name, out var mode))
                    row.Mode = mode;
                else
                    row.Mode = row.DefaultActive ? PartExportMode.AlwaysVisible : PartExportMode.Hidden;

                row.BodygroupGroup = snapshot.PartBodygroupGroups.TryGetValue(row.Name, out var grp)
                    ? grp
                    : string.Empty;
                row.BodygroupOptionIndex = snapshot.PartBodygroupOptions.TryGetValue(row.Name, out var opt)
                    ? Math.Clamp(opt, 1, 8)
                    : 1;

                row.IncludeInFirstPersonArms = snapshot.FirstPersonArmPartOverrides.TryGetValue(row.Name, out bool include1p)
                    ? include1p
                    : recommended1p.Contains(row.Name);
            }

            foreach (var chain in PhysBoneChains)
            {
                chain.IsEnabled = snapshot.PhysBoneChainOverrides.TryGetValue(chain.RootBoneName, out bool enabled)
                    ? enabled
                    : chain.DefaultEnabled;
            }

            Options.BodygroupIncludeBlankOverrides.Clear();
            foreach (var kv in snapshot.BodygroupIncludeBlankOverrides)
                Options.BodygroupIncludeBlankOverrides[kv.Key] = kv.Value;

            RefreshBodygroupGroupUiStates();
            SyncPartModesToOptions();
            OnPropertyChanged(nameof(PhysBoneSummaryText));
            RebuildPreviewSync();
            RefreshRosterSlotUi();
        }
    }

    /// <summary>
    /// Fast startup restore check: finds a bound survivor slot in the active preset whose
    /// <c>.manikin</c>/<c>.zip</c> exists on disk OR whose Unity project already has a warm
    /// <c>Library/ManikinCache</c> hit (zero cold Unity Editor launch on startup).
    /// </summary>
    public SurvivorSlotBinding? FindWarmStartupBinding()
    {
        static bool IsWarmAndAvailable(SurvivorSlotBinding b)
        {
            if (string.IsNullOrWhiteSpace(b.SourcePath))
                return false;
            if (File.Exists(b.SourcePath))
                return true;
            if (Directory.Exists(b.SourcePath) && UnityAutoBakeService.IsUnityProjectDirectory(b.SourcePath))
                return UnityAutoBakeService.HasWarmCache(b.SourcePath, b.AvatarEntryId, b.AvatarDisplayName);
            return false;
        }

        var bindings = ActiveRosterPreset.Bindings;
        if (bindings.TryGetValue(Options.TargetSurvivor, out var active) &&
            IsWarmAndAvailable(active))
        {
            return active.Clone();
        }

        foreach (SurvivorKind surv in RosterOrder)
        {
            if (bindings.TryGetValue(surv, out var b) && IsWarmAndAvailable(b))
                return b.Clone();
        }

        return null;
    }

    public (bool IsBusy, string Stage, int Percent, string Message, bool IsError, bool IsSuccess) GetStatusSnapshot()
    {
        lock (_statusLock)
        {
            return (_isBusy, _busyStage, _busyPercent, _statusMessage, _isErrorStatus, _isSuccessStatus);
        }
    }

    public void SetBusy(bool busy, string stage, int percent, string message)
    {
        lock (_statusLock)
        {
            _isBusy = busy;
            _busyStage = stage;
            _busyPercent = Math.Clamp(percent, 0, 100);
            _statusMessage = message;
            _isErrorStatus = false;
            _isSuccessStatus = false;
        }
        if (!string.IsNullOrWhiteSpace(message))
            AppendLog(string.IsNullOrWhiteSpace(stage) ? "进度" : stage, message);
    }

    public void SetResultStatus(string message, bool isError, bool isSuccess = false)
    {
        lock (_statusLock)
        {
            _isBusy = false;
            _busyStage = isError ? "失败" : isSuccess ? "完成" : string.Empty;
            _busyPercent = isSuccess ? 100 : 0;
            _statusMessage = message;
            _isErrorStatus = isError;
            _isSuccessStatus = isSuccess;
        }
        if (!string.IsNullOrWhiteSpace(message))
            AppendLog(isError ? "错误" : isSuccess ? "完成" : "状态", message);
    }

    public void AppendLog(string stage, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        string cleaned = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        string tag = string.IsNullOrWhiteSpace(stage) ? "信息" : stage.Trim();
        string dedupKey = $"{tag}|{cleaned}";
        string entry = $"[{DateTime.Now:HH:mm:ss}] [{tag}] {cleaned}";

        lock (_logLock)
        {
            if (string.Equals(_lastLoggedLine, dedupKey, StringComparison.Ordinal))
                return;
            _lastLoggedLine = dedupKey;
            _logLines.Add(entry);
            if (_logLines.Count > 400)
                _logLines.RemoveRange(0, _logLines.Count - 400);
        }
        LogUpdated?.Invoke();
    }

    public IReadOnlyList<string> GetLogSnapshot()
    {
        lock (_logLock)
            return _logLines.ToArray();
    }

    public int LogCount
    {
        get { lock (_logLock) return _logLines.Count; }
    }

    public string GetLogText()
    {
        lock (_logLock)
            return _logLines.Count == 0 ? "暂无编译或预处理日志。" : string.Join(System.Environment.NewLine, _logLines);
    }

    public void RefreshEnvironment()
    {
        RefreshEnvironmentDoctor(probeAddonsWrite: true);
    }

    public void RefreshEnvironmentDoctor(bool probeAddonsWrite = true)
    {
        var report = EnvironmentDoctor.Diagnose(
            unityProjectPath: SourceUnityProjectPath,
            customUnityExePath: CustomUnityExePath,
            customL4d2Root: Options.CustomL4d2RootPath,
            customNekoMdlPath: Options.CustomNekoMdlPath,
            probeAddonsWrite: probeAddonsWrite);

        EnvironmentReport = report;
        Environment = report.L4d2Env;

        EnvironmentChecks.Clear();
        MissingEnvironmentChecks.Clear();
        foreach (var item in report.Checks)
        {
            var row = new EnvironmentCheckUiRow { Item = item };
            EnvironmentChecks.Add(row);
            if (item.Status == DoctorStatus.Error)
                MissingEnvironmentChecks.Add(row);
        }
    }

    public void RefreshAvatarDiagnostics()
    {
        var retargeted = _latestRetargetedModelForDiagnostics ?? PreviewData?.RetargetedModel;
        if (LoadedScene is null || retargeted is null)
        {
            DiagnosticsReport = null;
            DiagnosticItems.Clear();
            return;
        }

        var report = AvatarDiagnosticsAnalyzer.Analyze(
            LoadedScene,
            retargeted,
            Options,
            l4d2AddonsDir: !string.IsNullOrWhiteSpace(L4d2AddonsDirOverride) ? L4d2AddonsDirOverride : Environment.AddonsDir);

        DiagnosticsReport = report;
        DiagnosticItems.Clear();
        foreach (var item in report.Items
            .OrderByDescending(i => i.Severity == DiagnosticSeverity.Error)
            .ThenByDescending(i => i.Severity == DiagnosticSeverity.Warning))
        {
            DiagnosticItems.Add(new DiagnosticUiRow { Item = item });
        }
    }

    public string BuildDesensitizedDiagnosticsBundleText()
    {
        var logs = GetLogSnapshot();
        string raw;
        if (DiagnosticsReport is not null)
        {
            raw = DiagnosticsReport.BuildPlainTextSummary(
                avatarName: LoadedScene?.Name,
                envReport: EnvironmentReport,
                recentLogs: logs);
        }
        else
        {
            var sb = new StringBuilder(1024);
            sb.AppendLine($"=== Manikin Diagnostics Summary ({DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss} UTC) ===");
            sb.AppendLine($"AppVersion: v{AppVersionInfo.GetCurrentAppVersion(typeof(WorkbenchState).Assembly)}");
            if (EnvironmentReport is not null)
            {
                sb.AppendLine();
                sb.Append(EnvironmentReport.ToPlainTextSummary());
            }
            if (logs.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("=== Recent Pipeline / Compiler Logs ===");
                foreach (string line in logs.TakeLast(120))
                    sb.AppendLine(line);
            }
            raw = sb.ToString();
        }

        return DesensitizeDiagnosticText(raw);
    }

    public static string DesensitizeDiagnosticText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        string result = Regex.Replace(text, @"([A-Za-z]:\\Users\\)[^\\\r\n]+", "$1<USER>", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"(/Users/)[^/\r\n]+", "$1<USER>", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"(/home/)[^/\r\n]+", "$1<USER>", RegexOptions.IgnoreCase);

        string userName = System.Environment.UserName;
        if (!string.IsNullOrWhiteSpace(userName) && userName.Length >= 3)
        {
            result = result.Replace($"\\{userName}\\", "\\<USER>\\", StringComparison.OrdinalIgnoreCase);
            result = result.Replace($"/{userName}/", "/<USER>/", StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }

    public bool HasPendingAvatarSelection =>
        !HasModel && AvailableEntries.Count > 0 && !string.IsNullOrWhiteSpace(LoadedFilePath);

    public void SetPendingUnityProjectEntries(string projectPath, IReadOnlyList<UnityProjectAvatarInfo> avatars)
    {
        LoadedFilePath = projectPath;
        SourceUnityProjectPath = UnityAutoBakeService.ResolveUnityProjectRoot(projectPath) ?? projectPath;
        LoadedScene = null;
        _previewSession = null;
        PreviewData = null;
        InspectResult = null;
        AutoVguiPortraitPng = null;
        Parts.Clear();
        PhysBoneChains.Clear();
        OnPropertyChanged(nameof(PhysBoneSummaryText));

        AvailableEntries.Clear();
        var ordered = UnityProjectAvatarInfo.SortSceneAvatars(avatars);

        foreach (var av in ordered)
        {
            AvailableEntries.Add(new AvatarPackageEntry
            {
                Id = av.EntryId,
                DisplayName = av.DisplayName,
                AssetPath = av.AssetPath,
                Kind = av.SourceType,
                Score = av.IsActiveScene ? 100 : 75
            });
        }

        SelectedEntry = null;
        SetResultStatus($"已发现 {AvailableEntries.Count} 个场景角色，请在上方或右侧下拉框选择要导入的角色", isError: false);
    }

    public void LoadFromFile(string filePath, string? entryId = null, bool forceRebake = false)
    {
        var scene = Converter.LoadScene(filePath, entryId, progress: null, forceRebake: forceRebake);
        LoadSceneSync(scene, filePath);
    }

    public void LoadAvatarSync(string filePath, string? entryId = null, bool forceRebake = false) =>
        LoadFromFile(filePath, entryId, forceRebake);

    public void LoadSceneSync(AvatarScene scene, string? filePath)
    {
        var inspect = Converter.Inspect(scene);

        string? previousUnityProject = SourceUnityProjectPath;
        LoadedFilePath = filePath;
        CompiledVpkPath = null;
        IsCompiledVpkDirectMode = false;
        CancelPendingLiveMdlCompile();
        _cachedTrueMdlPreviewData = null;
        _cachedTrueMdlSignature = null;
        _jiggleSimulator.ResetToRest();
        SourceUnityProjectPath = !string.IsNullOrWhiteSpace(filePath) && UnityAutoBakeService.IsUnityProjectDirectory(filePath)
            ? (UnityAutoBakeService.ResolveUnityProjectRoot(filePath) ?? filePath)
            : null;
        LoadedScene = scene;
        _previewSession = Converter.CreatePreviewSession(scene);
        AutoVguiPortraitPng = null;
        VguiThumbnailDirty = true;
        MaterialRevision++;
        InspectResult = inspect;

        bool preserveExistingEntries =
            scene.AvailableEntries.Count == 0 &&
            AvailableEntries.Count > 0 &&
            !string.IsNullOrWhiteSpace(SourceUnityProjectPath) &&
            string.Equals(previousUnityProject, SourceUnityProjectPath, StringComparison.OrdinalIgnoreCase);

        if (!preserveExistingEntries)
        {
            AvailableEntries.Clear();
            foreach (var entry in UnityProjectAvatarInfo.SortScenePackageEntries(scene.AvailableEntries))
            {
                AvailableEntries.Add(entry);
            }
        }

        SelectedEntry = !string.IsNullOrWhiteSpace(scene.SelectedEntryId)
            ? AvailableEntries.FirstOrDefault(e => string.Equals(e.Id, scene.SelectedEntryId, StringComparison.OrdinalIgnoreCase))
              ?? AvailableEntries.FirstOrDefault()
            : AvailableEntries.FirstOrDefault();

        if (string.IsNullOrWhiteSpace(Options.AddonTitle))
        {
            Options.AddonTitle = scene.Name;
        }

        Options.PartModes.Clear();
        Options.PartBodygroupGroups.Clear();
        Options.PartBodygroupOptions.Clear();
        Options.BodygroupIncludeBlankOverrides.Clear();
        Options.FirstPersonArmPartOverrides.Clear();
        Options.PhysBoneChainOverrides.Clear();
        Parts.Clear();
        PhysBoneChains.Clear();

        var recommendedFirstPersonParts = AvatarRetargetPipeline.BuildFirstPersonRecommendedPartNames(scene);
        for (int i = 0; i < inspect.Parts.Count; i++)
        {
            var part = inspect.Parts[i];
            var mode = part.DefaultActive ? part.RecommendedMode : PartExportMode.Hidden;
            bool include1p = recommendedFirstPersonParts.Contains(part.Name);
            Options.PartModes[part.Name] = mode;
            Options.FirstPersonArmPartOverrides[part.Name] = include1p;
            string matSummary = part.MaterialNames.Count > 0
                ? string.Join(", ", part.MaterialNames.Take(2))
                : "默认材质";
            if (part.MaterialNames.Count > 2)
            {
                matSummary += $" +{part.MaterialNames.Count - 2}";
            }

            Parts.Add(new PartUiRow
            {
                Index = i,
                Name = part.Name,
                TriangleCount = part.TriangleCount,
                VertexCount = part.VertexCount,
                DefaultActive = part.DefaultActive,
                MaterialSummary = matSummary,
                Mode = mode,
                IncludeInFirstPersonArms = include1p
            });
        }

        foreach (var chain in AvatarRetargetPipeline.InspectPhysBoneChains(scene))
        {
            Options.PhysBoneChainOverrides[chain.RootBoneName] = chain.DefaultEnabled;
            PhysBoneChains.Add(new PhysBoneChainUiRow
            {
                RootBoneName = chain.RootBoneName,
                DisplayName = chain.DisplayName,
                BoneCount = chain.BoneCount,
                DefaultEnabled = chain.DefaultEnabled,
                IsEnabled = chain.DefaultEnabled
            });
        }
        OnPropertyChanged(nameof(PhysBoneSummaryText));

        RebuildPreviewSync();
        RefreshEnvironmentDoctor(probeAddonsWrite: false);
        RefreshAnimationCatalog();
        ApplyCameraPreset(CameraPreset.FullBody);
        SetResultStatus($"已加载 {scene.Name} ({VisibleTriangleCount:N0} 可见面, {FinalBoneCount}/128 骨)", isError: false);
    }

    /// <summary>
    /// Opens a compiled L4D2 survivor .vpk directly in True-MDL fidelity mode
    /// (compiled .mdl/.vvd/.dx90.vtx/.vtf/.vmt, 3-weight LBS, QuatInterp, JiggleBone).
    /// </summary>
    public void LoadCompiledVpk(string vpkPath, string? mdlRelativePath = null)
    {
        var compiled = AvatarPreviewSession.LoadCompiledVpkPreview(vpkPath, mdlRelativePath);

        LoadedFilePath = vpkPath;
        CompiledVpkPath = vpkPath;
        SourceUnityProjectPath = null;
        LoadedScene = null;
        _previewSession = null;
        InspectResult = null;
        IsCompiledVpkDirectMode = true;
        CancelPendingLiveMdlCompile();
        _cachedTrueMdlPreviewData = compiled;
        _cachedTrueMdlSignature = null;
        PreviewData = compiled;
        AutoVguiPortraitPng = null;
        VguiThumbnailDirty = true;
        _jiggleSimulator.ResetToRest();

        Options.TargetSurvivor = compiled.TargetSurvivor;
        Options.AddonTitle = compiled.AvatarName;

        AvailableEntries.Clear();
        SelectedEntry = null;
        Options.PartModes.Clear();
        Options.PartBodygroupGroups.Clear();
        Options.PartBodygroupOptions.Clear();
        Options.BodygroupIncludeBlankOverrides.Clear();
        Options.FirstPersonArmPartOverrides.Clear();
        Options.PhysBoneChainOverrides.Clear();
        Parts.Clear();
        PhysBoneChains.Clear();

        for (int i = 0; i < compiled.Parts.Count; i++)
        {
            var part = compiled.Parts[i];
            PartExportMode initialMode = part.DefaultActive ? PartExportMode.AlwaysVisible : PartExportMode.Hidden;
            Options.PartModes[part.Name] = initialMode;
            Parts.Add(new PartUiRow
            {
                Index = i,
                Name = part.Name,
                BodyPartIndex = part.BodyPartIndex,
                BodyPartName = part.BodyPartName,
                SubModelIndex = part.SubModelIndex,
                TriangleCount = part.TriangleCount,
                VertexCount = part.Vertices.Length,
                DefaultActive = part.DefaultActive,
                MaterialSummary = string.IsNullOrWhiteSpace(part.BodyPartName)
                    ? "实机 VMT/VTF"
                    : $"实机 VMT/VTF · {part.BodyPartName}[{part.SubModelIndex}]",
                Mode = initialMode,
                BodygroupGroup = part.SubModelIndex > 0 ? part.BodyPartName : string.Empty,
                BodygroupOptionIndex = Math.Clamp(part.SubModelIndex + 1, 1, 8),
                IncludeInFirstPersonArms = false
            });
        }

        OnPropertyChanged(nameof(PhysBoneSummaryText));
        OnPropertyChanged(nameof(HasModel));
        OnPropertyChanged(nameof(HasEditableScene));
        OnPropertyChanged(nameof(IsCompiledVpkDirectMode));

        MaterialRevision++;
        GeometryRevision++;
        VisibilityRevision++;
        MarkVguiThumbnailDirty();

        RefreshAnimationCatalog();
        ApplyCameraPreset(CameraPreset.FullBody);
        SetResultStatus(
            $"已加载实机 VPK: {Path.GetFileName(vpkPath)} ({compiled.TargetSurvivor}, {compiled.TotalTriangles:N0} 面, {compiled.FinalBoneCount} 骨)",
            isError: false,
            isSuccess: true);
    }

    public void CancelPendingLiveMdlCompile()
    {
        try { _liveCompileDebounceCts?.Cancel(); } catch { }
        try { _liveCompileDebounceCts?.Dispose(); } catch { }
        _liveCompileDebounceCts = null;
    }

    /// <summary>
    /// Debounces live incremental MDL recompilation (default 180ms) while preserving the previous
    /// compiled MDL frame on screen (zero flicker / zero black screen) and atomically swaps in
    /// the new compiled .mdl once ready.
    /// </summary>
    public void ScheduleLiveMdlCompile(int debounceMs = 180)
    {
        if (SuppressAutoLiveMdlCompile || IsCompiledVpkDirectMode || LoadedScene is null)
            return;

        CancelPendingLiveMdlCompile();
        var cts = new CancellationTokenSource();
        _liveCompileDebounceCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                if (debounceMs > 0)
                    await Task.Delay(debounceMs, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                    return;

                await CompileLiveTrueMdlNowAsync(progress: null, cancellationToken: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer edit
            }
            catch
            {
                // Non-fatal in background live preview (e.g. L4D2 not installed yet)
            }
        }, ct);
    }

    public async Task<bool> CompileLiveTrueMdlNowAsync(
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (IsCompiledVpkDirectMode)
            return PreviewData is not null;

        if (LoadedScene is null)
            return false;

        _previewSession ??= Converter.CreatePreviewSession(LoadedScene);
        string sig = BuildTrueMdlCacheSignature();
        if (_cachedTrueMdlPreviewData is not null &&
            string.Equals(_cachedTrueMdlSignature, sig, StringComparison.Ordinal))
        {
            PreviewData = _cachedTrueMdlPreviewData;
            MaterialRevision++;
            GeometryRevision++;
            VisibilityRevision++;
            ReapplyActivePose(settleJiggle: true);
            LiveMdlUpdated?.Invoke();
            return true;
        }

        IsCompilingTrueMdl = true;
        OnPropertyChanged(nameof(IsCompilingTrueMdl));
        LiveMdlCompileStateChanged?.Invoke();
        try
        {
            var opts = CreateCompileOptionsSnapshot(AutoVguiPortraitPng);
            var (compiled, _) = await _previewSession.CompileForLivePreviewAsync(
                opts,
                progress: progress,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
                return false;

            _cachedTrueMdlPreviewData = compiled;
            _cachedTrueMdlSignature = sig;
            PreviewData = compiled;
            MaterialRevision++;
            GeometryRevision++;
            VisibilityRevision++;
            ReapplyActivePose(settleJiggle: true);
            MarkVguiThumbnailDirty();
            LiveMdlUpdated?.Invoke();
            return true;
        }
        finally
        {
            IsCompilingTrueMdl = false;
            OnPropertyChanged(nameof(IsCompilingTrueMdl));
            LiveMdlCompileStateChanged?.Invoke();
        }
    }

    private string BuildTrueMdlCacheSignature()
    {
        SyncPartModesToOptions();
        SyncFirstPersonOverridesToOptions();
        Options.WeaponHandOffset = new Vector3(0f, -WeaponHandForwardOffset, 0f);
        return Options.BuildLivePreviewCacheSignature();
    }

    public void RefreshAnimationCatalog()
    {
        try
        {
            AnimationLibrary = SourceAnimationCatalog.GetLibrary(Options.TargetSurvivor, EffectiveL4d2ModelsRoot);
        }
        catch
        {
            AnimationLibrary = null;
        }

        ApplySequenceFilter();
        OnPropertyChanged(nameof(TotalSequenceCount));
        OnPropertyChanged(nameof(AnimationCatalogHeaderText));

        // If a catalog sequence was active, re-resolve it against the new survivor's library
        if (!string.IsNullOrWhiteSpace(ActiveSequenceName) && AnimationLibrary is not null)
        {
            var match = AnimationLibrary.Sequences.FirstOrDefault(s =>
                s.Name.Equals(ActiveSequenceName, StringComparison.OrdinalIgnoreCase));
            SelectedSequence = match;
            if (match is not null)
            {
                TotalFrames = Math.Max(1, match.FrameCount);
                CurrentSequenceFps = match.Fps > 0.01f ? match.Fps : 30f;
            }
            OnPropertyChanged(nameof(SelectedSequence));
            OnPropertyChanged(nameof(TotalFrames));
            OnPropertyChanged(nameof(FrameReadoutText));
        }
    }

    public void ApplySequenceFilter()
    {
        FilteredSequences.Clear();
        if (AnimationLibrary is not null)
        {
            var filtered = SourceAnimationCatalog.FilterSequences(
                AnimationLibrary,
                _sequenceSearchQuery,
                _selectedSequenceCategory);
            foreach (var entry in filtered)
            {
                FilteredSequences.Add(entry);
            }
        }
        OnPropertyChanged(nameof(AnimationCatalogHeaderText));
    }

    public void SelectCuratedPreset(SourceInspectionPreset preset)
    {
        ActivePresetId = preset.Id;
        OnPropertyChanged(nameof(ActivePresetId));

        if (preset.IsBindPose)
        {
            SelectedSequence = null;
            ActiveSequenceName = null;
            ActivePose = PreviewPoseKind.BindPose;
            TotalFrames = 1;
            CurrentFrame = 0f;
            PlaybackTimeSeconds = 0f;
            IsPlaybackPlaying = false;
            OnPropertyChanged(nameof(SelectedSequence));
            OnPropertyChanged(nameof(TotalFrames));
            OnPropertyChanged(nameof(CurrentFrame));
            OnPropertyChanged(nameof(FrameReadoutText));
            ReapplyActivePose(settleJiggle: true);
            return;
        }

        if (AnimationLibrary is not null)
        {
            var resolved = SourceAnimationCatalog.ResolvePresetSequence(AnimationLibrary, preset);
            if (resolved is not null)
            {
                SelectSequence(resolved, autoPlay: preset.LoopByDefault);
                return;
            }
        }

        // Fallback to embedded builtin pose when official L4D2 VPKs are not present
        SelectedSequence = null;
        ActiveSequenceName = null;
        ActivePose = preset.FallbackPoseKind;
        TotalFrames = 30;
        CurrentFrame = 0f;
        PlaybackTimeSeconds = 0f;
        IsPlaybackPlaying = preset.LoopByDefault;
        OnPropertyChanged(nameof(SelectedSequence));
        OnPropertyChanged(nameof(TotalFrames));
        OnPropertyChanged(nameof(CurrentFrame));
        OnPropertyChanged(nameof(FrameReadoutText));
        ReapplyActivePose(settleJiggle: true);
    }

    public void SelectSequence(SourceAnimationSequenceEntry? entry, bool autoPlay = true)
    {
        if (entry is null)
        {
            SelectedSequence = null;
            ActiveSequenceName = null;
            ActivePresetId = "bindpose";
            ActivePose = PreviewPoseKind.BindPose;
            TotalFrames = 1;
            CurrentFrame = 0f;
            PlaybackTimeSeconds = 0f;
            IsPlaybackPlaying = false;
        }
        else
        {
            SelectedSequence = entry;
            ActiveSequenceName = entry.Name;
            ActivePose = entry.ToFallbackPreviewPoseKind();
            TotalFrames = Math.Max(1, entry.FrameCount);
            CurrentSequenceFps = entry.Fps > 0.01f ? entry.Fps : 30f;
            CurrentFrame = 0f;
            PlaybackTimeSeconds = 0f;
            IsPlaybackPlaying = autoPlay && entry.FrameCount > 1;
        }

        OnPropertyChanged(nameof(SelectedSequence));
        OnPropertyChanged(nameof(ActivePresetId));
        OnPropertyChanged(nameof(TotalFrames));
        OnPropertyChanged(nameof(CurrentFrame));
        OnPropertyChanged(nameof(FrameReadoutText));
        ReapplyActivePose(settleJiggle: true);
    }

    public bool SelectSequenceByName(
        string sequenceName,
        float normalizedTime = 0f,
        float? moveYawDeg = null,
        float? bodyPitchDeg = null,
        bool autoPlay = false)
    {
        if (moveYawDeg.HasValue) MoveYawDeg = Math.Clamp(moveYawDeg.Value, -180f, 180f);
        if (bodyPitchDeg.HasValue) BodyPitchDeg = Math.Clamp(bodyPitchDeg.Value, -90f, 90f);

        if (AnimationLibrary is null)
            RefreshAnimationCatalog();

        SourceAnimationSequenceEntry? match = null;
        if (AnimationLibrary is not null)
        {
            match = AnimationLibrary.Sequences.FirstOrDefault(s =>
                s.Name.Equals(sequenceName, StringComparison.OrdinalIgnoreCase))
                ?? AnimationLibrary.Sequences.FirstOrDefault(s =>
                    s.Name.Contains(sequenceName, StringComparison.OrdinalIgnoreCase));
        }

        if (match is null)
        {
            ActiveSequenceName = sequenceName;
            SelectedSequence = null;
            TotalFrames = 1;
            CurrentFrame = 0f;
            PlaybackTimeSeconds = 0f;
            IsPlaybackPlaying = false;
            ReapplyActivePose(settleJiggle: true);
            return false;
        }

        SelectedSequence = match;
        ActiveSequenceName = match.Name;
        ActivePose = match.ToFallbackPreviewPoseKind();
        TotalFrames = Math.Max(1, match.FrameCount);
        CurrentSequenceFps = match.Fps > 0.01f ? match.Fps : 30f;
        float clampedNorm = Math.Clamp(normalizedTime, 0f, 1f);
        CurrentFrame = TotalFrames > 1 ? clampedNorm * (TotalFrames - 1) : 0f;
        PlaybackTimeSeconds = CurrentSequenceFps > 0.01f ? CurrentFrame / CurrentSequenceFps : 0f;
        IsPlaybackPlaying = autoPlay && TotalFrames > 1;

        OnPropertyChanged(nameof(SelectedSequence));
        OnPropertyChanged(nameof(TotalFrames));
        OnPropertyChanged(nameof(CurrentFrame));
        OnPropertyChanged(nameof(MoveYawDeg));
        OnPropertyChanged(nameof(BodyPitchDeg));
        OnPropertyChanged(nameof(FrameReadoutText));
        ReapplyActivePose(settleJiggle: true);
        return true;
    }

    public void SetCurrentFrame(float frame)
    {
        int maxFrame = Math.Max(0, TotalFrames - 1);
        CurrentFrame = Math.Clamp(frame, 0f, maxFrame);
        PlaybackTimeSeconds = CurrentSequenceFps > 0.01f ? CurrentFrame / CurrentSequenceFps : 0f;
        IsPlaybackPlaying = false;
        OnPropertyChanged(nameof(CurrentFrame));
        OnPropertyChanged(nameof(FrameReadoutText));
        ReapplyActivePose(settleJiggle: true);
    }

    public void SetPlaybackSpeed(float speed)
    {
        PlaybackSpeed = Math.Clamp(speed, 0.05f, 2.0f);
        OnPropertyChanged(nameof(PlaybackSpeed));
    }

    public void SetPoseParams(float moveYawDeg, float bodyPitchDeg, float bodyYawDeg = 0f)
    {
        MoveYawDeg = Math.Clamp(moveYawDeg, -180f, 180f);
        BodyPitchDeg = Math.Clamp(bodyPitchDeg, -90f, 90f);
        BodyYawDeg = Math.Clamp(bodyYawDeg, -90f, 90f);
        OnPropertyChanged(nameof(MoveYawDeg));
        OnPropertyChanged(nameof(BodyPitchDeg));
        OnPropertyChanged(nameof(BodyYawDeg));
        ReapplyActivePose(settleJiggle: true);
    }

    public void ResetPoseParams()
    {
        SetPoseParams(0f, 0f, 0f);
    }

    public void RebuildPreviewSync()
    {
        if (LoadedScene is null) return;

        // Character faces -Y in Source Engine, so positive forward slider pushes weapon forward along -Y
        Options.WeaponHandOffset = new Vector3(0f, -WeaponHandForwardOffset, 0f);
        SyncPartModesToOptions();

        _previewSession ??= Converter.CreatePreviewSession(LoadedScene);
        var previewOpts = CloneOptionsForPreview();
        var update = _previewSession.UpdatePreview(previewOpts);
        _latestRetargetedModelForDiagnostics = update.PreviewData.RetargetedModel;
        _cachedTrueMdlSignature = null;

        // Keep the previous compiled true-MDL frame visible while incremental background compilation runs
        // (zero flicker / zero downgrade to fast preview); populate initial geometry only before the first MDL completes.
        if (PreviewData is null || !PreviewData.IsCompiledMdlPreview)
        {
            PreviewData = update.PreviewData;

            if (update.FullGeometryRebuild)
            {
                SyncPartGeometryCountsFromPreview(changedPartNames: null);
                GeometryRevision++;
                ReapplyActivePose(settleJiggle: true);
            }
            else if (update.ChangedPartNames.Count > 0)
            {
                SyncPartGeometryCountsFromPreview(update.ChangedPartNames);
                PartGeometryRevision++;
            }

            VisibilityRevision++;
            MarkVguiThumbnailDirty();
        }
        else
        {
            SyncPartGeometryCountsFromPreview(update.FullGeometryRebuild ? null : update.ChangedPartNames);
        }

        ScheduleLiveMdlCompile(debounceMs: 180);
        RefreshAvatarDiagnostics();
    }

    private void SyncPartGeometryCountsFromPreview(IReadOnlyList<string>? changedPartNames)
    {
        if (PreviewData is null) return;
        HashSet<string>? filter = changedPartNames is { Count: > 0 }
            ? new HashSet<string>(changedPartNames, StringComparer.OrdinalIgnoreCase)
            : null;

        var previewByName = new Dictionary<string, PreviewMeshPart>(PreviewData.Parts.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var p in PreviewData.Parts)
        {
            if (filter is null || filter.Contains(p.Name))
                previewByName.TryAdd(p.Name, p);
        }

        foreach (var row in Parts)
        {
            if (previewByName.TryGetValue(row.Name, out var previewPart))
            {
                row.TriangleCount = previewPart.TriangleCount;
                row.VertexCount = previewPart.Vertices.Length;
            }
        }
    }

    public void SetPreviewPose(PreviewPoseKind kind)
    {
        ActiveSequenceName = null;
        SelectedSequence = null;
        ActivePose = kind;
        PlaybackTimeSeconds = 0f;
        CurrentFrame = 0f;
        TotalFrames = kind == PreviewPoseKind.BindPose ? 1 : 30;
        CurrentSequenceFps = 30f;
        IsPlaybackPlaying = kind != PreviewPoseKind.BindPose;
        OnPropertyChanged(nameof(SelectedSequence));
        OnPropertyChanged(nameof(CurrentFrame));
        OnPropertyChanged(nameof(TotalFrames));
        OnPropertyChanged(nameof(FrameReadoutText));
        ReapplyActivePose(settleJiggle: true);
    }

    public void SetExpressionPreset(FacialExpressionPreset preset, float weight = 1.0f)
    {
        ActiveExpression = preset;
        ExpressionWeight = Math.Clamp(weight, 0f, 1f);
        PoseRevision++;
    }

    public void SetShowHolsteredAttachments(bool show)
    {
        if (ShowHolsteredAttachments == show) return;
        ShowHolsteredAttachments = show;
        ReapplyActivePose();
        VisibilityRevision++;
    }

    public void SetFirstPersonWeapon(ViewmodelWeaponKind weapon)
    {
        Active1PWeapon = weapon;
        PlaybackTimeSeconds = 0f;
        IsPlaybackPlaying = true;
        ReapplyActivePose();
    }

    public void SetFirstPersonAction(ViewmodelActionKind action)
    {
        Active1PAction = action;
        PlaybackTimeSeconds = 0f;
        IsPlaybackPlaying = true;
        ReapplyActivePose();
    }

    public void SetUseGame1PCamera(bool useGameCamera)
    {
        if (UseGame1PCamera == useGameCamera) return;
        UseGame1PCamera = useGameCamera;
        if (!useGameCamera && ActivePreset == CameraPreset.FirstPersonArms)
        {
            FrameFirstPersonOrbitCamera();
        }
        VisibilityRevision++;
    }

    public void SetPlaybackPlaying(bool playing)
    {
        IsPlaybackPlaying = playing && CanAnimateCurrentMode;
    }

    public void TogglePlayback()
    {
        if (!CanAnimateCurrentMode)
        {
            IsPlaybackPlaying = false;
            return;
        }
        IsPlaybackPlaying = !IsPlaybackPlaying;
    }

    public void SetPlaybackTime(float seconds)
    {
        PlaybackTimeSeconds = float.IsFinite(seconds) ? MathF.Max(0f, seconds) : 0f;
        if (TotalFrames > 1 && CurrentSequenceFps > 0.01f)
        {
            CurrentFrame = (PlaybackTimeSeconds * CurrentSequenceFps) % TotalFrames;
            OnPropertyChanged(nameof(CurrentFrame));
            OnPropertyChanged(nameof(FrameReadoutText));
        }
        ReapplyActivePose(settleJiggle: true);
    }

    public bool AdvanceAnimation(float deltaSeconds)
    {
        if (!IsPlaybackPlaying || !HasModel || !CanAnimateCurrentMode)
            return false;

        float rawDt = float.IsFinite(deltaSeconds) ? Math.Clamp(deltaSeconds, 0f, 0.1f) : 0f;
        if (rawDt <= 1e-5f)
            return false;

        float jiggleDt = MathF.Min(rawDt, 1f / 30f);
        float scaledDt = rawDt * PlaybackSpeed;
        PlaybackTimeSeconds = (PlaybackTimeSeconds + scaledDt) % 600f;

        if (!IsFirstPersonMode && !string.IsNullOrWhiteSpace(ActiveSequenceName) && TotalFrames > 1)
        {
            float fps = CurrentSequenceFps > 0.01f ? CurrentSequenceFps : 30f;
            float duration = MathF.Max(1e-4f, (TotalFrames - 1) / fps);
            float wrappedTime = PlaybackTimeSeconds % duration;
            CurrentFrame = Math.Clamp(wrappedTime * fps, 0f, TotalFrames - 1);
            OnPropertyChanged(nameof(CurrentFrame));
            OnPropertyChanged(nameof(FrameReadoutText));
        }

        ReapplyActivePose(settleJiggle: false, jiggleDt: jiggleDt);
        return true;
    }

    public void SetCustomPreviewPose(
        IReadOnlyDictionary<string, SourceBonePose>? animPose,
        string sequenceName,
        SourceWeaponMesh? weaponMesh,
        Vector4? weaponTint = null)
    {
        if (PreviewData?.RetargetedModel is null || animPose is null)
        {
            ActiveEvaluatedPose = null;
            ActiveWeaponMesh = null;
            PoseRevision++;
            return;
        }

        ActiveEvaluatedPose = SourcePoseEvaluator.EvaluatePose(
            PreviewData.RetargetedModel,
            animPose,
            sequenceName,
            Options.EnableProportionTrick);
        ActiveWeaponMesh = weaponMesh;
        ActiveWeaponTint = weaponTint ?? new Vector4(0.30f, 0.33f, 0.38f, 1.0f);
        PoseRevision++;
    }

    public void SetPreviewLighting(PreviewLightingMode mode)
    {
        if (ActiveLighting == mode) return;
        ActiveLighting = mode;
        VisibilityRevision++;
        MarkVguiThumbnailDirty();
    }

    public void NotifyVisualOptionChanged()
    {
        VisibilityRevision++;
        MarkVguiThumbnailDirty();
    }

    public void RefreshActivePose()
    {
        ReapplyActivePose(settleJiggle: true);
    }

    private EvaluatedSkeletonPose EvaluatePoseWithJiggle(
        RetargetedModel model,
        IReadOnlyDictionary<string, SourceBonePose> animPose,
        string sequenceName,
        bool enableProportionTrick,
        float jiggleDt,
        bool settleJiggle)
    {
        if (!Options.EnableJiggleBones && !IsCompiledVpkDirectMode)
        {
            return SourcePoseEvaluator.EvaluatePose(
                model,
                animPose,
                sequenceName,
                enableProportionTrick);
        }

        if (settleJiggle)
        {
            _jiggleSimulator.ResetToRest();
            var settled = SourcePoseEvaluator.EvaluatePose(
                model,
                animPose,
                sequenceName,
                enableProportionTrick,
                _jiggleSimulator,
                0f);
            for (int i = 0; i < 30; i++)
            {
                settled = SourcePoseEvaluator.EvaluatePose(
                    model,
                    animPose,
                    sequenceName,
                    enableProportionTrick,
                    _jiggleSimulator,
                    1f / 60f);
            }
            return settled;
        }

        return SourcePoseEvaluator.EvaluatePose(
            model,
            animPose,
            sequenceName,
            enableProportionTrick,
            _jiggleSimulator,
            Math.Clamp(jiggleDt, 0f, 1f / 30f));
    }

    private static PreviewPoseKind WeaponToPreviewPoseKind(SourceRecommendedWeapon weapon) => weapon switch
    {
        SourceRecommendedWeapon.Rifle => PreviewPoseKind.Rifle,
        SourceRecommendedWeapon.Pistol => PreviewPoseKind.Pistol,
        SourceRecommendedWeapon.Shotgun => PreviewPoseKind.Shotgun,
        SourceRecommendedWeapon.Axe => PreviewPoseKind.Melee,
        SourceRecommendedWeapon.Medkit => PreviewPoseKind.Medkit,
        _ => PreviewPoseKind.BindPose
    };

    private static Vector4 GetWeaponTintForPose(PreviewPoseKind poseKind) => poseKind switch
    {
        PreviewPoseKind.Melee => new Vector4(0.76f, 0.80f, 0.86f, 1.0f),
        PreviewPoseKind.Medkit => new Vector4(0.84f, 0.24f, 0.22f, 1.0f),
        _ => new Vector4(0.30f, 0.33f, 0.38f, 1.0f)
    };

    private void ReapplyActivePose(bool settleJiggle = false, float jiggleDt = 0f)
    {
        var model = PreviewData?.RetargetedModel;
        if (model is null)
        {
            ActiveEvaluatedPose = null;
            ActiveWeaponMesh = null;
            ActiveHolsteredAttachments = [];
            ActiveViewmodelPreview = null;
            PoseRevision++;
            return;
        }

        string? root = EffectiveL4d2ModelsRoot;

        if (ActivePreset == CameraPreset.FirstPersonArms &&
            Options.GenerateFirstPersonArms &&
            model.ViewmodelSkeleton.Count > 0)
        {
            ActiveViewmodelPreview = ViewmodelPreviewEvaluator.Evaluate(
                model.ViewmodelSkeleton,
                Active1PWeapon,
                Active1PAction,
                PlaybackTimeSeconds,
                root);
            ActiveWeaponTint = Active1PWeapon switch
            {
                ViewmodelWeaponKind.Medkit => new Vector4(0.84f, 0.24f, 0.22f, 1.0f),
                _ => new Vector4(0.32f, 0.35f, 0.40f, 1.0f)
            };
            PoseRevision++;
            return;
        }

        ActiveViewmodelPreview = null;

        // Primary path: full official SourceAnimationCatalog sequence with move_yaw/body_pitch/delta + JiggleBone
        if (!string.IsNullOrWhiteSpace(ActiveSequenceName) &&
            !ActiveSequenceName.Equals("BindPose", StringComparison.OrdinalIgnoreCase))
        {
            float normTime = TotalFrames > 1 ? Math.Clamp(CurrentFrame / (TotalFrames - 1), 0f, 1f) : 0f;
            var sampled = SourceAnimationCatalog.SampleSequencePose(
                SourceAnimationCatalog.NormalizeSurvivorSet(Options.TargetSurvivor),
                ActiveSequenceName,
                normTime,
                MoveYawDeg,
                BodyPitchDeg,
                BodyYawDeg,
                root,
                out var sampleInfo);

            if (sampled is { Count: > 0 })
            {
                ActiveEvaluatedPose = EvaluatePoseWithJiggle(
                    model,
                    sampled,
                    sampleInfo.ResolvedSequenceName,
                    Options.EnableProportionTrick,
                    jiggleDt,
                    settleJiggle);

                var weaponPoseKind = WeaponToPreviewPoseKind(sampleInfo.RecommendedWeapon);
                ActiveWeaponMesh = AutoEquipRecommendedWeapon && sampleInfo.RecommendedWeapon != SourceRecommendedWeapon.None
                    ? BuiltinPoseLibrary.GetWeaponMesh(weaponPoseKind, root)
                    : null;
                ActiveWeaponTint = GetWeaponTintForPose(weaponPoseKind);

                if (ShowHolsteredAttachments && ActiveEvaluatedPose is not null)
                {
                    ActiveHolsteredAttachments = AttachmentPreviewEvaluator.EvaluateHolsteredAttachments(
                        model,
                        ActiveEvaluatedPose,
                        root,
                        GetNonDuplicateHolsteredSlots(weaponPoseKind));
                }
                else
                {
                    ActiveHolsteredAttachments = [];
                }

                PoseRevision++;
                return;
            }
        }

        if (ActivePose == PreviewPoseKind.BindPose)
        {
            ActiveEvaluatedPose = null;
            ActiveWeaponMesh = null;
            if (ShowHolsteredAttachments)
            {
                var bindPose = SourcePoseEvaluator.EvaluatePose(
                    model,
                    new Dictionary<string, SourceBonePose>(),
                    "BindPose",
                    enableProportionTrick: false);
                ActiveHolsteredAttachments = AttachmentPreviewEvaluator.EvaluateHolsteredAttachments(
                    model,
                    bindPose,
                    root);
            }
            else
            {
                ActiveHolsteredAttachments = [];
            }
            PoseRevision++;
            return;
        }

        var localPoses = BuiltinPoseLibrary.EvaluateClipPoseAtTime(model.Survivor.Kind, ActivePose, PlaybackTimeSeconds, root);
        ActiveEvaluatedPose = localPoses is { Count: > 0 }
            ? EvaluatePoseWithJiggle(
                model,
                localPoses,
                $"{ActivePose}@{PlaybackTimeSeconds:F2}s",
                Options.EnableProportionTrick,
                jiggleDt,
                settleJiggle)
            : SourcePoseEvaluator.EvaluatePose(model, new Dictionary<string, SourceBonePose>(), "BindPose", enableProportionTrick: false);

        ActiveWeaponMesh = AutoEquipRecommendedWeapon
            ? BuiltinPoseLibrary.GetWeaponMesh(ActivePose, root)
            : null;
        ActiveWeaponTint = GetWeaponTintForPose(ActivePose);

        if (ShowHolsteredAttachments && ActiveEvaluatedPose is not null)
        {
            ActiveHolsteredAttachments = AttachmentPreviewEvaluator.EvaluateHolsteredAttachments(
                model,
                ActiveEvaluatedPose,
                root,
                GetNonDuplicateHolsteredSlots(ActivePose));
        }
        else
        {
            ActiveHolsteredAttachments = [];
        }

        PoseRevision++;
    }

    private static IReadOnlyCollection<HolsteredAttachmentSlot> GetNonDuplicateHolsteredSlots(PreviewPoseKind activePose)
    {
        var slots = new List<HolsteredAttachmentSlot>(5)
        {
            HolsteredAttachmentSlot.Pistol,
            HolsteredAttachmentSlot.PrimaryRifle,
            HolsteredAttachmentSlot.Medkit,
            HolsteredAttachmentSlot.Pills,
            HolsteredAttachmentSlot.Molotov
        };

        switch (activePose)
        {
            case PreviewPoseKind.Pistol:
            case PreviewPoseKind.WalkPistol:
                slots.Remove(HolsteredAttachmentSlot.Pistol);
                break;
            case PreviewPoseKind.Rifle:
            case PreviewPoseKind.Shotgun:
            case PreviewPoseKind.CrouchRifle:
            case PreviewPoseKind.Run:
                slots.Remove(HolsteredAttachmentSlot.PrimaryRifle);
                break;
            case PreviewPoseKind.Medkit:
                slots.Remove(HolsteredAttachmentSlot.Medkit);
                break;
        }

        return slots;
    }

    public bool SetPartMode(PartUiRow row, PartExportMode mode)
    {
        if (row.Mode == mode) return false;

        if (mode == PartExportMode.BodygroupToggle &&
            row.Mode != PartExportMode.BodygroupToggle &&
            ComputeDistinctL4nBodygroupCount(row, mode) > ConvertOptions.MaxL4nBodygroups)
        {
            SetResultStatus($"L4N 动态开关已达 Source 引擎上限 ({ConvertOptions.MaxL4nBodygroups}/31)", isError: true);
            return false;
        }

        row.Mode = mode;
        Options.PartModes[row.Name] = mode;

        // When inspecting a compiled MDL with $bodygroup submodels, activating one submodel switches
        // that mstudiobodyparts_t exclusively (hiding sibling submodels of the same BodyPartIndex).
        if (row.BodyPartIndex >= 0 &&
            mode != PartExportMode.Hidden)
        {
            foreach (var sibling in Parts)
            {
                if (!ReferenceEquals(sibling, row) &&
                    sibling.BodyPartIndex == row.BodyPartIndex &&
                    sibling.SubModelIndex != row.SubModelIndex &&
                    sibling.Mode != PartExportMode.Hidden)
                {
                    sibling.Mode = PartExportMode.Hidden;
                    Options.PartModes[sibling.Name] = PartExportMode.Hidden;
                }
            }
        }
        if (mode == PartExportMode.BodygroupToggle && !string.IsNullOrWhiteSpace(row.BodygroupGroup))
        {
            Options.PartBodygroupGroups[row.Name] = row.BodygroupGroup.Trim();
            Options.PartBodygroupOptions[row.Name] = row.BodygroupOptionIndex;
        }
        else
        {
            Options.PartBodygroupGroups.Remove(row.Name);
            Options.PartBodygroupOptions.Remove(row.Name);
        }
        RefreshBodygroupGroupUiStates();
        if (LoadedScene is not null)
        {
            RebuildPreviewSync();
        }
        else
        {
            VisibilityRevision++;
            MarkVguiThumbnailDirty();
        }
        return true;
    }

    public bool SetPartBodygroupGroup(PartUiRow row, string? groupName)
    {
        string normalized = (groupName ?? string.Empty).Trim();
        if (string.Equals(row.BodygroupGroup, normalized, StringComparison.Ordinal))
            return false;

        if (row.Mode == PartExportMode.BodygroupToggle &&
            ComputeDistinctL4nBodygroupCount(row, row.Mode, normalized) > ConvertOptions.MaxL4nBodygroups)
        {
            SetResultStatus($"L4N 动态开关已达 Source 引擎上限 ({ConvertOptions.MaxL4nBodygroups}/31)", isError: true);
            return false;
        }

        row.BodygroupGroup = normalized;
        if (row.Mode == PartExportMode.BodygroupToggle && !string.IsNullOrEmpty(normalized))
        {
            Options.PartBodygroupGroups[row.Name] = normalized;
            Options.PartBodygroupOptions[row.Name] = row.BodygroupOptionIndex;
        }
        else
        {
            Options.PartBodygroupGroups.Remove(row.Name);
            Options.PartBodygroupOptions.Remove(row.Name);
        }
        RefreshBodygroupGroupUiStates();
        if (row.Mode == PartExportMode.BodygroupToggle && LoadedScene is not null)
        {
            RebuildPreviewSync();
        }
        return true;
    }

    public bool SetPartBodygroupOption(PartUiRow row, int optionIndex)
    {
        int clamped = Math.Clamp(optionIndex, 1, 8);
        if (row.BodygroupOptionIndex == clamped)
            return false;

        row.BodygroupOptionIndex = clamped;
        if (row.Mode == PartExportMode.BodygroupToggle && !string.IsNullOrWhiteSpace(row.BodygroupGroup))
        {
            Options.PartBodygroupOptions[row.Name] = clamped;
        }
        RefreshBodygroupGroupUiStates();
        if (row.Mode == PartExportMode.BodygroupToggle && LoadedScene is not null)
        {
            RebuildPreviewSync();
        }
        return true;
    }

    public void SetBodygroupGroupIncludeBlank(string groupName, bool includeBlank)
    {
        string normalized = (groupName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalized)) return;

        Options.BodygroupIncludeBlankOverrides[normalized] = includeBlank;
        RefreshBodygroupGroupUiStates();
        if (LoadedScene is not null)
        {
            RebuildPreviewSync();
        }
    }

    public void RefreshBodygroupGroupUiStates()
    {
        var groupOptionCounts = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Parts)
        {
            if (p.Mode != PartExportMode.BodygroupToggle || string.IsNullOrWhiteSpace(p.BodygroupGroup))
                continue;
            string grp = p.BodygroupGroup.Trim();
            if (!groupOptionCounts.TryGetValue(grp, out var opts))
            {
                opts = [];
                groupOptionCounts[grp] = opts;
            }
            opts.Add(p.BodygroupOptionIndex);
        }

        foreach (var p in Parts)
        {
            if (p.Mode != PartExportMode.BodygroupToggle || string.IsNullOrWhiteSpace(p.BodygroupGroup))
            {
                p.GroupIncludeBlank = true;
                p.IsGroupIncludeBlankEditable = false;
                continue;
            }

            string grp = p.BodygroupGroup.Trim();
            int distinctOptions = groupOptionCounts.TryGetValue(grp, out var opts) ? opts.Count : 1;
            if (distinctOptions <= 1)
            {
                p.GroupIncludeBlank = true;
                p.IsGroupIncludeBlankEditable = false;
            }
            else
            {
                bool includeBlank = Options.BodygroupIncludeBlankOverrides.TryGetValue(grp, out bool ov) && ov;
                p.GroupIncludeBlank = includeBlank;
                p.IsGroupIncludeBlankEditable = true;
            }
        }
    }

    public void SetAllPartsAlwaysVisible()
    {
        bool changed = false;
        foreach (var row in Parts)
        {
            if (row.Mode != PartExportMode.AlwaysVisible)
            {
                row.Mode = PartExportMode.AlwaysVisible;
                Options.PartModes[row.Name] = PartExportMode.AlwaysVisible;
                changed = true;
            }
        }

        if (changed)
        {
            RefreshBodygroupGroupUiStates();
            if (LoadedScene is not null)
            {
                RebuildPreviewSync();
            }
            else
            {
                VisibilityRevision++;
                MarkVguiThumbnailDirty();
            }
            SetResultStatus("已将全部部件设为常驻显示", isError: false);
        }
    }

    public void SetPartModeByName(string nameSubstring, PartExportMode mode)
    {
        foreach (var row in Parts)
        {
            if (row.Name.Contains(nameSubstring, StringComparison.OrdinalIgnoreCase))
            {
                SetPartMode(row, mode);
            }
        }
    }

    public void TogglePartFirstPersonArms(PartUiRow row)
    {
        if (!row.CanToggleFirstPerson)
            return;

        row.IncludeInFirstPersonArms = !row.IncludeInFirstPersonArms;
        SyncFirstPersonOverridesToOptions();
        if (LoadedScene is not null)
        {
            RebuildPreviewSync();
        }
    }

    public void SetPhysBoneChainEnabled(PhysBoneChainUiRow row, bool enabled)
    {
        if (row.IsEnabled == enabled)
            return;

        row.IsEnabled = enabled;
        SyncPhysBoneOverridesToOptions();
        OnPropertyChanged(nameof(PhysBoneSummaryText));
        if (LoadedScene is not null)
        {
            RebuildPreviewSync();
        }
    }

    public void SetAllPhysBoneChains(bool enabled)
    {
        bool changed = false;
        foreach (var chain in PhysBoneChains)
        {
            if (chain.IsEnabled != enabled)
            {
                chain.IsEnabled = enabled;
                changed = true;
            }
        }
        if (!changed)
            return;

        SyncPhysBoneOverridesToOptions();
        OnPropertyChanged(nameof(PhysBoneSummaryText));
        if (LoadedScene is not null)
        {
            RebuildPreviewSync();
        }
    }

    public void ResetPhysBoneChainsToDefault()
    {
        bool changed = false;
        foreach (var chain in PhysBoneChains)
        {
            if (chain.IsEnabled != chain.DefaultEnabled)
            {
                chain.IsEnabled = chain.DefaultEnabled;
                changed = true;
            }
        }
        if (!changed)
            return;

        SyncPhysBoneOverridesToOptions();
        OnPropertyChanged(nameof(PhysBoneSummaryText));
        if (LoadedScene is not null)
        {
            RebuildPreviewSync();
        }
    }

    public void SyncFirstPersonOverridesToOptions()
    {
        Options.FirstPersonArmPartOverrides.Clear();
        foreach (var row in Parts)
        {
            Options.FirstPersonArmPartOverrides[row.Name] = row.IncludeInFirstPersonArms;
        }
    }

    public void SyncPhysBoneOverridesToOptions()
    {
        Options.PhysBoneChainOverrides.Clear();
        foreach (var chain in PhysBoneChains)
        {
            Options.PhysBoneChainOverrides[chain.RootBoneName] = chain.IsEnabled;
        }
    }

    public void SyncPartModesToOptions()
    {
        Options.PartModes.Clear();
        Options.PartBodygroupGroups.Clear();
        Options.PartBodygroupOptions.Clear();
        var activeGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Parts)
        {
            Options.PartModes[row.Name] = row.Mode;
            if (row.Mode == PartExportMode.BodygroupToggle && !string.IsNullOrWhiteSpace(row.BodygroupGroup))
            {
                string grp = row.BodygroupGroup.Trim();
                Options.PartBodygroupGroups[row.Name] = grp;
                Options.PartBodygroupOptions[row.Name] = row.BodygroupOptionIndex;
                activeGroups.Add(grp);
            }
        }
        foreach (var staleKey in Options.BodygroupIncludeBlankOverrides.Keys.Where(k => !activeGroups.Contains(k)).ToList())
        {
            Options.BodygroupIncludeBlankOverrides.Remove(staleKey);
        }
        SyncFirstPersonOverridesToOptions();
        SyncPhysBoneOverridesToOptions();
    }

    public void ResetTuningDefaults()
    {
        Options.EnableProportionTrick = true;
        Options.MatchReferenceHeight = true;
        Options.UniformMedianSurvivorHeight = false;
        Options.HeightScale = 1.0f;
        Options.GroundOffsetInches = 0.0f;
        Options.ArmFoldAngleDeg = 0.0f;
        WeaponHandForwardOffset = 0.0f;
        Options.WeaponHandOffset = Vector3.Zero;
        Options.EnableJiggleBones = true;
        Options.JiggleConeAngleDeg = 15.0f;
        Options.JiggleStiffness = 85.0f;
        Options.JiggleDamping = 10.0f;
        Options.UnlitSelfIllum = false;
        Options.EnableAnimeLightwarp = true;
        Options.EnableAlphaTestCutout = true;
        Options.EnableOutline = false;
        Options.GenerateFirstPersonArms = true;
        Options.GenerateVguiIcons = true;
        AutoUseNekoMdl = true;

        if (LoadedScene is not null)
        {
            var recommended1p = AvatarRetargetPipeline.BuildFirstPersonRecommendedPartNames(LoadedScene);
            foreach (var row in Parts)
            {
                row.IncludeInFirstPersonArms = recommended1p.Contains(row.Name);
            }
            foreach (var chain in PhysBoneChains)
            {
                chain.IsEnabled = chain.DefaultEnabled;
            }
            SyncFirstPersonOverridesToOptions();
            SyncPhysBoneOverridesToOptions();
            OnPropertyChanged(nameof(PhysBoneSummaryText));
            RebuildPreviewSync();
            SetResultStatus("已恢复默认转换参数", isError: false);
        }
    }

    public (Vector3 Min, Vector3 Max) GetVisibleBounds()
    {
        if (PreviewData is null)
            return (Vector3.Zero, new Vector3(16f, 16f, 72f));

        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (var part in PreviewData.Parts)
        {
            PartExportMode mode = Options.PartModes.TryGetValue(part.Name, out var configured)
                ? configured
                : part.ExportMode;
            if (mode == PartExportMode.Hidden)
                continue;

            foreach (var v in part.Vertices)
            {
                min = Vector3.Min(min, v.Position);
                max = Vector3.Max(max, v.Position);
            }
        }

        if (float.IsInfinity(min.X))
            return (PreviewData.BoundsMin, PreviewData.BoundsMax);

        return (min, max);
    }

    public void ApplyCameraPreset(CameraPreset preset)
    {
        ActivePreset = preset;
        var (visMin, visMax) = GetVisibleBounds();
        float topZ = PreviewData is not null ? Math.Clamp(visMax.Z, 40f, 92f) : 72f;
        float minZ = PreviewData is not null ? Math.Clamp(visMin.Z, -10f, 12f) : 0f;
        float midZ = (topZ + minZ) * 0.5f;

        Vector3 headPos = FindBonePos("ValveBiped.Bip01_Head1") ?? new Vector3(0f, 0f, topZ * 0.86f);
        Vector3 spinePos = FindBonePos("ValveBiped.Bip01_Spine2") ?? new Vector3(0f, 0f, topZ * 0.68f);
        Vector3 rHandPos = FindBonePos("ValveBiped.Bip01_R_Hand") ?? new Vector3(-14f, -4f, topZ * 0.58f);
        Vector3 rArmPos = FindBonePos("ValveBiped.Bip01_R_Forearm") ?? new Vector3(-12f, -2f, topZ * 0.62f);

        switch (preset)
        {
            case CameraPreset.FullBody:
                CameraTarget = new Vector3(0f, 0f, midZ + 1.5f);
                CameraYaw = 0.24f;
                CameraPitch = 0.06f;
                CameraDistance = Math.Max(92f, (topZ - minZ) * 1.52f);
                break;

            case CameraPreset.FaceShoulders:
                CameraTarget = Vector3.Lerp(spinePos, headPos, 0.58f);
                CameraYaw = 0.28f;
                CameraPitch = 0.04f;
                CameraDistance = 36f;
                break;

            case CameraPreset.FirstPersonArms:
                IsPlaybackPlaying = true;
                ReapplyActivePose();
                FrameFirstPersonOrbitCamera();
                return;
        }

        if (preset != CameraPreset.FirstPersonArms)
        {
            IsPlaybackPlaying = ActivePose != PreviewPoseKind.BindPose;
        }
        ReapplyActivePose();
    }

    private void FrameFirstPersonOrbitCamera()
    {
        var (_, visMax) = GetVisibleBounds();
        float topZ = PreviewData is not null ? Math.Clamp(visMax.Z, 40f, 92f) : 72f;
        Vector3 rHandPos = FindBonePos("ValveBiped.Bip01_R_Hand") ?? new Vector3(-14f, -4f, topZ * 0.58f);
        Vector3 rArmPos = FindBonePos("ValveBiped.Bip01_R_Forearm") ?? new Vector3(-12f, -2f, topZ * 0.62f);

        if (ActiveViewmodelPreview is { ArmsBoneWorldMatrices.Length: > 0 } vmEval)
        {
            var vmSkel = PreviewData?.RetargetedModel?.ViewmodelSkeleton;
            var vmMin = new Vector3(float.PositiveInfinity);
            var vmMax = new Vector3(float.NegativeInfinity);
            int valid = 0;
            for (int bi = 0; bi < vmEval.ArmsBoneWorldMatrices.Length; bi++)
            {
                if (vmSkel is not null && bi < vmSkel.Count)
                {
                    string bn = vmSkel[bi].Name;
                    bool isArmBone =
                        bn.Contains("UpperArm", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Forearm", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Hand", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Ulna", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Wrist", StringComparison.OrdinalIgnoreCase) ||
                        bn.Contains("Finger", StringComparison.OrdinalIgnoreCase);
                    if (!isArmBone) continue;
                }
                Vector3 p = vmEval.ArmsBoneWorldMatrices[bi].Translation;
                if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) continue;
                vmMin = Vector3.Min(vmMin, p);
                vmMax = Vector3.Max(vmMax, p);
                valid++;
            }
            if (valid == 0)
            {
                foreach (var m in vmEval.ArmsBoneWorldMatrices)
                {
                    Vector3 p = m.Translation;
                    if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) continue;
                    vmMin = Vector3.Min(vmMin, p);
                    vmMax = Vector3.Max(vmMax, p);
                    valid++;
                }
            }
            if (valid > 0)
            {
                Vector3 vmCenter = (vmMin + vmMax) * 0.5f;
                float vmSpan = Math.Max(14f, Vector3.Distance(vmMin, vmMax));
                CameraTarget = vmCenter;
                CameraYaw = -0.65f;
                CameraPitch = 0.28f;
                CameraDistance = Math.Clamp(vmSpan * 1.15f, 22f, 52f);
                return;
            }
        }

        if (Options.GenerateFirstPersonArms && PreviewData?.ViewmodelArmsPart is { Vertices.Length: > 0 } vmPart)
        {
            var vmMin = new Vector3(float.PositiveInfinity);
            var vmMax = new Vector3(float.NegativeInfinity);
            foreach (var v in vmPart.Vertices)
            {
                vmMin = Vector3.Min(vmMin, v.Position);
                vmMax = Vector3.Max(vmMax, v.Position);
            }
            Vector3 vmCenter = (vmMin + vmMax) * 0.5f;
            float vmSpan = Math.Max(12f, Vector3.Distance(vmMin, vmMax));
            CameraTarget = vmCenter;
            CameraYaw = -0.45f;
            CameraPitch = 0.24f;
            CameraDistance = Math.Clamp(vmSpan * 1.15f, 18f, 48f);
        }
        else
        {
            CameraTarget = Vector3.Lerp(rArmPos, rHandPos, 0.55f);
            CameraYaw = -0.65f;
            CameraPitch = 0.22f;
            CameraDistance = 32f;
        }
    }

    public Vector3? FindBonePos(string boneName)
    {
        if (ActiveEvaluatedPose is not null &&
            ActiveEvaluatedPose.WorldByBoneName.TryGetValue(boneName, out var posedWorld))
        {
            return posedWorld.Translation;
        }
        if (PreviewData is null) return null;
        foreach (var b in PreviewData.Bones)
        {
            if (b.Name.Equals(boneName, StringComparison.OrdinalIgnoreCase))
                return b.WorldPosition;
        }
        return null;
    }

    public string GetPlannedCompilerLabel()
    {
        if (!Environment.CanCompile) return "未检测到编译器";
        if (Options.PreferredCompiler == CompilerKind.StudioMdl)
            return Environment.HasStudioMdl ? "StudioMDL 原版" : "缺少 StudioMDL";

        int visibleTris = VisibleTriangleCount;
        bool needNeko = visibleTris > ConvertOptions.StudioMdlSafeTriangleLimit || L4nToggleCount > 12;
        if (needNeko && Environment.HasNekoMdl) return "NekoMDL 高模自动";
        if (Environment.HasStudioMdl) return "StudioMDL 原版";
        return Environment.HasNekoMdl ? "NekoMDL 就绪" : "未检测到编译器";
    }

    public string GetDefaultBaseFileName()
    {
        string rawName = !string.IsNullOrWhiteSpace(Options.AddonTitle)
            ? Options.AddonTitle
            : (LoadedScene?.Name ?? "Manikin");
        return ManikinConverter.SanitizeBaseFileName(rawName, LoadedScene?.Name ?? "Manikin");
    }

    public string GetDefaultVpkFileName()
    {
        string rawName = !string.IsNullOrWhiteSpace(Options.AddonTitle)
            ? Options.AddonTitle
            : (LoadedScene?.Name ?? "Manikin");
        return ManikinConverter.BuildAddonVpkFileName(rawName, Options.TargetSurvivor, LoadedScene?.Name);
    }

    public ConvertOptions CreateCompileOptionsSnapshot(byte[]? autoPortraitPng)
    {
        SyncPartModesToOptions();
        Options.WeaponHandOffset = new Vector3(0f, -WeaponHandForwardOffset, 0f);

        var clone = Options.Clone();
        clone.AddonTitle = string.IsNullOrWhiteSpace(Options.AddonTitle)
            ? $"{LoadedScene?.Name ?? "VRChat Avatar"} ({Options.TargetSurvivor})"
            : Options.AddonTitle.Trim();
        clone.CustomVguiPortraitBytes = ResolveEffectivePortraitSourceBytes(autoPortraitPng);
        clone.CustomVguiIncapPortraitBytes = ResolveEffectiveIncapSourceBytes();
        return clone;
    }

    public IReadOnlyList<PreviewBone> GetReferenceSkeletonForEmptyState()
    {
        var parsed = SmdSkeletonParser.Parse(SurvivorTemplateCatalog.ReadReferenceSkeletonSmd(Options.TargetSurvivor));
        var list = new List<PreviewBone>(parsed.Count);
        foreach (var b in parsed)
        {
            list.Add(new PreviewBone
            {
                Id = b.Id,
                ParentId = b.ParentId,
                Name = b.Name,
                WorldPosition = b.WorldPosition,
                IsCoreValveBone = true
            });
        }
        return list;
    }

    private ConvertOptions CloneOptionsForPreview()
    {
        var clone = new ConvertOptions
        {
            TargetSurvivor = Options.TargetSurvivor,
            EnableProportionTrick = Options.EnableProportionTrick,
            MatchReferenceHeight = Options.MatchReferenceHeight,
            UniformMedianSurvivorHeight = Options.UniformMedianSurvivorHeight,
            HeightScale = Options.HeightScale,
            GroundOffsetInches = Options.GroundOffsetInches,
            ArmFoldAngleDeg = Options.ArmFoldAngleDeg,
            WeaponHandOffset = Options.WeaponHandOffset,
            EnableJiggleBones = Options.EnableJiggleBones,
            JiggleConeAngleDeg = Options.JiggleConeAngleDeg,
            JiggleStiffness = Options.JiggleStiffness,
            JiggleDamping = Options.JiggleDamping,
            SkirtThighBlend = Options.SkirtThighBlend,
            UnlitSelfIllum = Options.UnlitSelfIllum,
            EnableAnimeLightwarp = Options.EnableAnimeLightwarp,
            EnableAlphaTestCutout = Options.EnableAlphaTestCutout,
            EnableOutline = Options.EnableOutline,
            GenerateFirstPersonArms = Options.GenerateFirstPersonArms,
            GenerateVguiIcons = Options.GenerateVguiIcons,
            MaxBoneCount = Options.MaxBoneCount,
            MaxJiggleBoneCount = Options.MaxJiggleBoneCount
        };
        foreach (var row in Parts)
        {
            clone.PartModes[row.Name] = row.Mode;
        }
        foreach (var kv in Options.PartBodygroupGroups)
        {
            clone.PartBodygroupGroups[kv.Key] = kv.Value;
        }
        foreach (var kv in Options.PartBodygroupOptions)
        {
            clone.PartBodygroupOptions[kv.Key] = kv.Value;
        }
        foreach (var kv in Options.BodygroupIncludeBlankOverrides)
        {
            clone.BodygroupIncludeBlankOverrides[kv.Key] = kv.Value;
        }
        foreach (var kv in Options.FirstPersonArmPartOverrides)
        {
            clone.FirstPersonArmPartOverrides[kv.Key] = kv.Value;
        }
        foreach (var kv in Options.PhysBoneChainOverrides)
        {
            clone.PhysBoneChainOverrides[kv.Key] = kv.Value;
        }
        return clone;
    }
}
