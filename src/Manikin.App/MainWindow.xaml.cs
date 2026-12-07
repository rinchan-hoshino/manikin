using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Manikin.Core.Compiler;
using Manikin.Core.Diagnostics;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.SourceEngine;
using Manikin.Core.Updater;
using Microsoft.Win32;

namespace Manikin.App;

public partial class MainWindow : Window
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".manikin", ".zip", ".vpk"
    };

    private readonly WorkbenchState _state;
    private readonly bool _offscreenMode;
    private readonly AppAutoUpdater? _autoUpdater;
    private readonly D3D11ViewportHost? _viewportHost;
    private readonly ICollectionView _partsView;
    private readonly DispatcherTimer _sliderDebounceTimer;
    private readonly DispatcherTimer _playbackTimer;
    private readonly Stopwatch _playbackClock = new();

    private bool _suppressUiEvents = true;
    private bool _suppressEntrySelectionChange;
    private bool _suppressPresetSelectionChange;
    private bool _suppressAnimUiEvents;
    private bool _isAnimInspectorOpen = true;
    private bool _isDiagnosticsDrawerOpen;
    private int _activeDiagnosticsTab;
    private bool _isPortraitStudioOpen;
    private bool _suppressPortraitUiEvents;
    private bool _isRenamingPreset;
    private bool _isBusy;
    private int _updateUiGeneration;

    internal MainWindow(
        WorkbenchState state,
        bool offscreenMode = false,
        string? initialModelPath = null,
        string? initialEntryId = null,
        AppAutoUpdater? autoUpdater = null)
    {
        _state = state;
        _offscreenMode = offscreenMode;
        _autoUpdater = autoUpdater;

        _suppressPortraitUiEvents = true;
        InitializeComponent();
        _suppressPortraitUiEvents = false;

        HeaderVersionBadge.Text = $"v{AppVersionInfo.GetCurrentAppVersion(typeof(MainWindow).Assembly)}";
        if (!_offscreenMode && _autoUpdater is not null)
        {
            _autoUpdater.StatusChanged += OnAutoUpdaterStatusChanged;
            ApplyUpdaterStatusSnapshot(_autoUpdater.CurrentStatus);
        }

        _partsView = CollectionViewSource.GetDefaultView(_state.Parts);
        _partsView.Filter = FilterPartRow;
        PartsItemsControl.ItemsSource = _partsView;
        PhysBoneChainsItemsControl.ItemsSource = _state.PhysBoneChains;
        RosterSlotsItemsControl.ItemsSource = _state.RosterSlots;
        PresetComboBox.ItemsSource = _state.NamedPresets;
        DiagPreflightListBox.ItemsSource = _state.DiagnosticItems;
        DiagEnvListBox.ItemsSource = _state.EnvironmentChecks;
        EnvMissingItemsControl.ItemsSource = _state.MissingEnvironmentChecks;
        _state.LogUpdated += OnWorkbenchLogUpdated;

        SurvivorComboBox.ItemsSource = WorkbenchState.Survivors;
        PreviewExpressionComboBox.ItemsSource = WorkbenchState.PreviewExpressions;
        Preview1PWeaponComboBox.ItemsSource = WorkbenchState.Preview1PWeapons;
        Preview1PActionComboBox.ItemsSource = WorkbenchState.Preview1PActions;
        PreviewLightingComboBox.ItemsSource = WorkbenchState.PreviewLightingModes;
        ModelCardEntryCombo.ItemsSource = _state.AvailableEntries;
        CuratedPresetsItemsControl.ItemsSource = _state.CuratedPresets;
        SequenceCategoriesItemsControl.ItemsSource = _state.AnimationCategories;
        SequenceListBox.ItemsSource = _state.FilteredSequences;

        _sliderDebounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(95)
        };
        _sliderDebounceTimer.Tick += SliderDebounceTimer_Tick;

        _playbackTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _playbackTimer.Tick += PlaybackTimer_Tick;

        if (!_offscreenMode)
        {
            _state.LiveMdlCompileStateChanged += OnLiveMdlCompileStateChanged;
            _state.LiveMdlUpdated += OnLiveMdlUpdated;
            _viewportHost = new D3D11ViewportHost(_state);
            _viewportHost.FileDropped += path => Dispatcher.Invoke(() => StartLoadFile(path));
            _viewportHost.VguiPortraitUpdated += () => Dispatcher.Invoke(RefreshVguiThumbnail);
            ViewportSlot.Children.Add(_viewportHost);
        }
        else
        {
            OffscreenViewportImage.Visibility = Visibility.Visible;
        }

        SyncControlsFromState();
        RefreshTelemetryAndStatus();

        if (!_offscreenMode && !string.IsNullOrWhiteSpace(initialModelPath) &&
            (File.Exists(initialModelPath) || Directory.Exists(initialModelPath)))
        {
            Loaded += (_, _) => StartLoadFile(initialModelPath, initialEntryId);
        }
        else if (!_offscreenMode)
        {
            Loaded += (_, _) => TryAutoRestoreWorkspaceOnStartup();
        }
    }

    private void TryAutoRestoreWorkspaceOnStartup()
    {
        if (_isBusy || _state.HasModel)
            return;

        string? lastUnity = _state.Profile.LastUnityProjectPath;
        var warmBinding = _state.FindWarmStartupBinding();

        if (warmBinding is not null)
        {
            _state.Options.TargetSurvivor = warmBinding.Survivor;
            _state.RefreshRosterSlotUi();
            SyncControlsFromState();

            bool isUnity = Directory.Exists(warmBinding.SourcePath);
            if (isUnity)
            {
                // Populate Unity project's avatar list in background (<0.1s) before loading warm cached scene
                _ = Task.Run(() =>
                {
                    IReadOnlyList<UnityProjectAvatarInfo> avatars = [];
                    try { avatars = UnityAutoBakeService.DiscoverAvatarsFast(warmBinding.SourcePath); }
                    catch { }

                    Dispatcher.Invoke(() =>
                    {
                        if (avatars.Count > 0)
                            _state.SetPendingUnityProjectEntries(warmBinding.SourcePath, avatars);

                        StartBakeAndLoadScene(
                            warmBinding.SourcePath,
                            warmBinding.AvatarEntryId,
                            warmBinding.AvatarDisplayName,
                            isUnityProject: true,
                            isSwitch: false,
                            forceRebake: false,
                            presetToApply: warmBinding.OptionsPreset.Clone());
                    });
                });
                return;
            }

            StartBakeAndLoadScene(
                warmBinding.SourcePath,
                warmBinding.AvatarEntryId,
                warmBinding.AvatarDisplayName,
                isUnityProject: false,
                isSwitch: false,
                forceRebake: false,
                presetToApply: warmBinding.OptionsPreset.Clone());
            return;
        }

        if (!string.IsNullOrWhiteSpace(lastUnity) &&
            Directory.Exists(lastUnity) &&
            UnityAutoBakeService.IsUnityProjectDirectory(lastUnity))
        {
            _ = Task.Run(() =>
            {
                try
                {
                    var avatars = UnityAutoBakeService.DiscoverAvatarsFast(lastUnity);
                    if (avatars.Count == 0) return;
                    Dispatcher.Invoke(() =>
                    {
                        if (_state.HasModel || _isBusy) return;
                        _state.SetPendingUnityProjectEntries(lastUnity, avatars);
                        SyncControlsFromState();
                        RefreshTelemetryAndStatus();
                    });
                }
                catch { }
            });
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_autoUpdater is not null)
        {
            _autoUpdater.StatusChanged -= OnAutoUpdaterStatusChanged;
        }

        _sliderDebounceTimer?.Stop();
        _playbackTimer?.Stop();
        _playbackClock.Stop();
        if (!_offscreenMode)
            _state.SaveWorkspaceMetadataOnly();
        _state.LogUpdated -= OnWorkbenchLogUpdated;
        _viewportHost?.Dispose();
        _state.CancelPendingLiveMdlCompile();
        UnityAutoBakeService.ShutdownResidentWorker();
        _autoUpdater?.TryApplySilentlyOnExit();
        base.OnClosed(e);
    }

    private void OnAutoUpdaterStatusChanged(UpdaterStatusSnapshot snapshot)
    {
        Dispatcher.BeginInvoke(() => ApplyUpdaterStatusSnapshot(snapshot));
    }

    internal void ShowUpdateReadyPill(string version)
    {
        ApplyUpdaterStatusSnapshot(new UpdaterStatusSnapshot(UpdaterUiState.ReadyToRestart, Version: version));
    }

    private void ApplyHeaderUpdateButtonVisualState(bool highlightAmber)
    {
        string styleKey = highlightAmber ? "HeaderUpdateAmberStyle" : "HeaderUpdateNeutralButtonStyle";
        if (TryFindResource(styleKey) is Style style)
        {
            HeaderUpdateButton.Style = style;
        }
        HeaderUpdateButton.Visibility = Visibility.Visible;
    }

    private void ApplyUpdaterStatusSnapshot(UpdaterStatusSnapshot snapshot)
    {
        int gen = ++_updateUiGeneration;
        if (_autoUpdater?.HasStagedUpdate == true && snapshot.State != UpdaterUiState.ReadyToRestart)
        {
            snapshot = new UpdaterStatusSnapshot(UpdaterUiState.ReadyToRestart, Version: _autoUpdater.StagedVersion);
        }

        switch (snapshot.State)
        {
            case UpdaterUiState.Idle:
                ApplyHeaderUpdateButtonVisualState(highlightAmber: false);
                HeaderUpdateButton.IsEnabled = true;
                HeaderUpdateButton.Content = "检查更新";
                HeaderUpdateButton.ToolTip = "手动检查并下载 Manikin 最新版本";
                break;

            case UpdaterUiState.Checking:
                ApplyHeaderUpdateButtonVisualState(highlightAmber: false);
                HeaderUpdateButton.IsEnabled = false;
                HeaderUpdateButton.Content = "正在检查更新...";
                HeaderUpdateButton.ToolTip = "正在连接更新源检查最新版本...";
                break;

            case UpdaterUiState.UpToDate:
            {
                string ver = snapshot.Version ?? AppVersionInfo.GetCurrentAppVersion(typeof(MainWindow).Assembly);
                ApplyHeaderUpdateButtonVisualState(highlightAmber: false);
                HeaderUpdateButton.IsEnabled = true;
                HeaderUpdateButton.Content = "✓ 已是最新";
                HeaderUpdateButton.ToolTip = $"当前已是最新版本 (v{ver})，点击再次检查";
                _state.SetResultStatus($"当前已是最新版本 (v{ver})", isError: false, isSuccess: true);
                RefreshTelemetryAndStatus();
                _ = RevertUpToDatePillAfterDelayAsync(gen);
                break;
            }

            case UpdaterUiState.Downloading:
            {
                string ver = snapshot.Version ?? string.Empty;
                ApplyHeaderUpdateButtonVisualState(highlightAmber: true);
                HeaderUpdateButton.IsEnabled = false;
                HeaderUpdateButton.Content = snapshot.DownloadPercent is int pct
                    ? $"⬇ 正在下载 v{ver} ({pct}%)"
                    : $"⬇ 正在下载 v{ver}...";
                HeaderUpdateButton.ToolTip = $"正在后台下载并校验 Manikin v{ver}...";
                break;
            }

            case UpdaterUiState.ReadyToRestart:
            {
                string ver = snapshot.Version ?? _autoUpdater?.StagedVersion ?? string.Empty;
                ApplyHeaderUpdateButtonVisualState(highlightAmber: true);
                HeaderUpdateButton.IsEnabled = true;
                HeaderUpdateButton.Content = $"🔄 新版 v{ver} 已就绪 · 点击立即重启生效";
                HeaderUpdateButton.ToolTip = $"Manikin v{ver} 已在后台下载并校验完成。点击将自动保存工作区、替换新版本并立即重启生效。";
                _state.SetResultStatus($"新版 v{ver} 已在后台就绪，请点击右上角「点击立即重启生效」完成升级", isError: false, isSuccess: true);
                RefreshTelemetryAndStatus();
                break;
            }

            case UpdaterUiState.Failed:
            {
                string err = string.IsNullOrWhiteSpace(snapshot.Message) ? "无法连接更新源" : snapshot.Message!;
                ApplyHeaderUpdateButtonVisualState(highlightAmber: true);
                HeaderUpdateButton.IsEnabled = true;
                HeaderUpdateButton.Content = "⚠ 更新检查失败 · 点击重试";
                HeaderUpdateButton.ToolTip = err;
                _state.SetResultStatus($"检查更新失败：{err}", isError: true);
                RefreshTelemetryAndStatus();
                break;
            }
        }
    }

    private async Task RevertUpToDatePillAfterDelayAsync(int expectedGeneration)
    {
        try
        {
            await Task.Delay(4000);
            if (_updateUiGeneration == expectedGeneration && _autoUpdater?.HasStagedUpdate != true)
            {
                ApplyHeaderUpdateButtonVisualState(highlightAmber: false);
                HeaderUpdateButton.IsEnabled = true;
                HeaderUpdateButton.Content = "检查更新";
                HeaderUpdateButton.ToolTip = "手动检查并下载 Manikin 最新版本";
            }
        }
        catch
        {
            // Ignore shutdown races
        }
    }

    private void HeaderUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_autoUpdater is null)
            return;

        if (_autoUpdater.HasStagedUpdate)
        {
            HeaderUpdateButton.IsEnabled = false;
            HeaderUpdateButton.Content = "🔄 正在应用更新并重启...";
            if (!_autoUpdater.ApplyAndRestart())
            {
                ApplyHeaderUpdateButtonVisualState(highlightAmber: true);
                HeaderUpdateButton.IsEnabled = true;
                HeaderUpdateButton.Content = $"🔄 新版 v{_autoUpdater.StagedVersion} 已就绪 · 点击立即重启生效";
                _state.SetResultStatus("应用自动更新失败，关闭程序时将自动重试", isError: true);
                RefreshTelemetryAndStatus();
            }
            return;
        }

        _autoUpdater.TriggerManualCheck();
    }

    private void OnWorkbenchLogUpdated()
    {
        if (_offscreenMode)
            return;
        Dispatcher.BeginInvoke(RefreshDiagnosticsLogsUi);
    }

    private void RefreshDiagnosticsLogsUi()
    {
        int logCount = _state.LogCount;
        DiagTabLogsBtn.Content = $"编译日志 ({logCount})";
        DiagLogsTextBox.Text = _state.GetLogText();
        DiagLogsTextBox.ScrollToEnd();
    }

    internal void SetDiagnosticsDrawerState(bool open, int tabIndex = -1)
    {
        if (open && _isPortraitStudioOpen)
            SetPortraitStudioState(false);

        _isDiagnosticsDrawerOpen = open;
        if (tabIndex is >= 0 and <= 2)
            _activeDiagnosticsTab = tabIndex;

        DiagnosticsDrawerPanel.Visibility = _isDiagnosticsDrawerOpen ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsToggleBtn.Tag = _isDiagnosticsDrawerOpen ? "Active" : null;

        DiagPreflightTab.Visibility = _activeDiagnosticsTab == 0 ? Visibility.Visible : Visibility.Collapsed;
        DiagEnvTab.Visibility = _activeDiagnosticsTab == 1 ? Visibility.Visible : Visibility.Collapsed;
        DiagLogsTab.Visibility = _activeDiagnosticsTab == 2 ? Visibility.Visible : Visibility.Collapsed;

        DiagTabPreflightBtn.Tag = _activeDiagnosticsTab == 0 ? "Active" : null;
        DiagTabEnvBtn.Tag = _activeDiagnosticsTab == 1 ? "Active" : null;
        DiagTabLogsBtn.Tag = _activeDiagnosticsTab == 2 ? "Active" : null;

        RefreshDiagnosticsLogsUi();
        RefreshDiagnosticsUi();
    }

    private void RefreshDiagnosticsUi()
    {
        var env = _state.EnvironmentReport;
        if (env is not null)
        {
            if (env.ErrorCount > 0)
            {
                EnvDoctorHeaderBtn.Content = $"✕ 环境缺 {env.ErrorCount} 项";
                EnvDoctorHeaderBtn.Foreground = (Brush)FindResource("StatusDangerBrush");
            }
            else if (env.WarningCount > 0)
            {
                EnvDoctorHeaderBtn.Content = $"▲ 环境 {env.WarningCount} 提醒";
                EnvDoctorHeaderBtn.Foreground = (Brush)FindResource("StatusWarnBrush");
            }
            else
            {
                EnvDoctorHeaderBtn.Content = "● 环境就绪";
                EnvDoctorHeaderBtn.Foreground = (Brush)FindResource("StatusOkBrush");
            }

            EnvDoctorHeaderBtn.ToolTip = env.Headline;
            DiagTabEnvBtn.Content = $"环境体检 ({env.Checks.Count})";

            EnvMissingGuideCard.Visibility = _state.MissingEnvironmentChecks.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            EnvMissingGuideTitle.Text = $"发现 {env.ErrorCount} 项必要环境缺失";
        }

        var diag = _state.DiagnosticsReport;
        DiagPreflightEmptyText.Visibility = _state.DiagnosticItems.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (diag is not null)
        {
            DiagTabPreflightBtn.Content = $"预检自检 ({diag.Items.Count})";
            if (diag.ErrorCount > 0)
            {
                DiagnosticsToggleBtn.Content = $"自检 · {diag.ErrorCount} 高危";
                DiagnosticsToggleBtn.Foreground = (Brush)FindResource("StatusDangerBrush");
            }
            else if (diag.WarningCount > 0)
            {
                DiagnosticsToggleBtn.Content = $"自检 · {diag.WarningCount} 提醒";
                DiagnosticsToggleBtn.Foreground = (Brush)FindResource("StatusWarnBrush");
            }
            else
            {
                DiagnosticsToggleBtn.Content = "自检 · 全部通过";
                DiagnosticsToggleBtn.Foreground = (Brush)FindResource("StatusOkBrush");
            }
        }
        else
        {
            DiagTabPreflightBtn.Content = "预检自检 (0)";
            DiagnosticsToggleBtn.Content = "自检与日志";
            DiagnosticsToggleBtn.Foreground = (Brush)FindResource("TextSecondaryBrush");
        }

        DiagTabLogsBtn.Content = $"编译日志 ({_state.LogCount})";
        if (_isDiagnosticsDrawerOpen && _activeDiagnosticsTab == 2)
        {
            DiagLogsTextBox.Text = _state.GetLogText();
        }
    }

    private void EnvDoctorHeaderBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isDiagnosticsDrawerOpen && _activeDiagnosticsTab == 1)
            SetDiagnosticsDrawerState(false);
        else
            SetDiagnosticsDrawerState(true, tabIndex: 1);
    }

    private void DiagnosticsToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        SetDiagnosticsDrawerState(!_isDiagnosticsDrawerOpen);
    }

    private void DiagTabPreflightBtn_Click(object sender, RoutedEventArgs e) => SetDiagnosticsDrawerState(true, tabIndex: 0);
    private void DiagTabEnvBtn_Click(object sender, RoutedEventArgs e) => SetDiagnosticsDrawerState(true, tabIndex: 1);
    private void DiagTabLogsBtn_Click(object sender, RoutedEventArgs e) => SetDiagnosticsDrawerState(true, tabIndex: 2);
    private void DiagCloseBtn_Click(object sender, RoutedEventArgs e) => SetDiagnosticsDrawerState(false);

    // ── Portrait Studio (Custom 3D Capture / Local Image / Background / 4-Slot L4D2 VGUI Preview) ──

    internal void SetPortraitStudioState(bool open)
    {
        if (open && _isDiagnosticsDrawerOpen)
            SetDiagnosticsDrawerState(false);

        _isPortraitStudioOpen = open;
        PortraitStudioPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        PortraitStudioHeaderBtn.Tag = open ? "Active" : null;
        CardPortraitStudioBtn.Tag = open ? "Active" : null;

        if (open)
        {
            SyncPortraitStudioControlsFromState();
            RefreshVguiThumbnail();
        }
    }

    internal void CapturePortraitStudioOffscreen(OffscreenD3D11Session d3dSession, bool forIncap = false)
    {
        if (!_state.HasModel)
            return;
        var cfg = _state.Options.PortraitSettings;
        var req = new Viewport3DRenderer.Portrait3DCaptureRequest(
            FramingPreset: cfg.CameraFramingPreset,
            IncludeCurrentPoseAndExpression: cfg.IncludeCurrentPoseAndExpression);
        byte[]? png = d3dSession.CaptureCustomPortraitPng(_state, req);
        if (png is not { Length: > 0 })
            return;

        if (forIncap)
        {
            _state.CustomIncapPortraitPng = png;
            cfg.UseCustomIncapImage = true;
            cfg.CustomIncapImagePath = null;
        }
        else
        {
            _state.CustomCapturedPortraitPng = png;
            cfg.SourceMode = PortraitSourceMode.Captured3D;
        }
        SyncPortraitStudioControlsFromState();
        RefreshVguiThumbnail();
        _state.RefreshRosterSlotUi();
    }

    private void PortraitStudioToggleBtn_Click(object sender, RoutedEventArgs e) => SetPortraitStudioState(!_isPortraitStudioOpen);
    private void PortraitCloseBtn_Click(object sender, RoutedEventArgs e) => SetPortraitStudioState(false);
    private void VguiPortraitTile_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e) => SetPortraitStudioState(!_isPortraitStudioOpen);

    private void PortraitMode3DBtn_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _state.Options.PortraitSettings;
        if (cfg.SourceMode == PortraitSourceMode.LocalImage)
        {
            cfg.SourceMode = _state.CustomCapturedPortraitPng is { Length: > 0 }
                ? PortraitSourceMode.Captured3D
                : PortraitSourceMode.Auto3D;
        }
        SyncPortraitStudioControlsFromState();
        RefreshVguiThumbnail();
        _state.RefreshRosterSlotUi();
    }

    private void PortraitModeLocalBtn_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _state.Options.PortraitSettings;
        cfg.SourceMode = PortraitSourceMode.LocalImage;
        SyncPortraitStudioControlsFromState();
        RefreshVguiThumbnail();
        _state.RefreshRosterSlotUi();
    }

    private void PortraitFramingPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        var cfg = _state.Options.PortraitSettings;
        if (btn == PortraitPresetCloseUpBtn)
            cfg.CameraFramingPreset = PortraitCameraFramingPreset.HeadCloseUp;
        else if (btn == PortraitPresetThreeQuarterBtn)
            cfg.CameraFramingPreset = PortraitCameraFramingPreset.ThreeQuarterPortrait;
        else if (btn == PortraitPresetViewportBtn)
            cfg.CameraFramingPreset = PortraitCameraFramingPreset.CurrentViewport;
        else
            cfg.CameraFramingPreset = PortraitCameraFramingPreset.StandardBust;

        SyncPortraitStudioControlsFromState();
    }

    private void PortraitCaptureMainBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_state.HasModel || _viewportHost is null)
        {
            _state.SetResultStatus("请先加载角色模型后再使用 3D 拍照。", isError: true);
            RefreshTelemetryAndStatus();
            return;
        }

        var cfg = _state.Options.PortraitSettings;
        var req = new Viewport3DRenderer.Portrait3DCaptureRequest(
            FramingPreset: cfg.CameraFramingPreset,
            IncludeCurrentPoseAndExpression: cfg.IncludeCurrentPoseAndExpression);
        byte[]? captured = _viewportHost.CaptureCustomPortraitPng(req);
        if (captured is not { Length: > 0 })
        {
            _state.SetResultStatus("3D 拍照失败：当前渲染视图不可用。", isError: true);
            RefreshTelemetryAndStatus();
            return;
        }

        _state.CustomCapturedPortraitPng = captured;
        cfg.SourceMode = PortraitSourceMode.Captured3D;
        _state.SetResultStatus("已拍下 512×512 高清 3D 肖像并同步更新 4 张 L4D2 VGUI 头像。", isError: false, isSuccess: true);
        SyncPortraitStudioControlsFromState();
        RefreshVguiThumbnail();
        _state.RefreshRosterSlotUi();
        RefreshTelemetryAndStatus();
    }

    private void PortraitCaptureIncapBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_state.HasModel || _viewportHost is null)
        {
            _state.SetResultStatus("请先加载角色模型后再拍摄倒地头像。", isError: true);
            RefreshTelemetryAndStatus();
            return;
        }

        var cfg = _state.Options.PortraitSettings;
        var req = new Viewport3DRenderer.Portrait3DCaptureRequest(
            FramingPreset: cfg.CameraFramingPreset,
            IncludeCurrentPoseAndExpression: cfg.IncludeCurrentPoseAndExpression);
        byte[]? captured = _viewportHost.CaptureCustomPortraitPng(req);
        if (captured is not { Length: > 0 })
            return;

        _state.CustomIncapPortraitPng = captured;
        cfg.UseCustomIncapImage = true;
        cfg.CustomIncapImagePath = null;
        _state.SetResultStatus("已单独拍下倒地求救头像 (s_panel_*_incap)。", isError: false, isSuccess: true);
        SyncPortraitStudioControlsFromState();
        RefreshVguiThumbnail();
        _state.RefreshRosterSlotUi();
        RefreshTelemetryAndStatus();
    }

    private void PortraitPickLocalMainBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择自定义主头像图片",
            Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        byte[]? pngBytes = WicPngCodec.ConvertImageFileToPngBytes(dlg.FileName);
        if (pngBytes is not { Length: > 0 })
        {
            _state.SetResultStatus($"无法解码图片：{Path.GetFileName(dlg.FileName)}", isError: true);
            RefreshTelemetryAndStatus();
            return;
        }

        var cfg = _state.Options.PortraitSettings;
        cfg.SourceMode = PortraitSourceMode.LocalImage;
        cfg.LocalImagePath = dlg.FileName;
        _state.CustomLocalPortraitPng = pngBytes;
        _state.SetResultStatus($"已加载本地头像：{Path.GetFileName(dlg.FileName)}", isError: false, isSuccess: true);
        SyncPortraitStudioControlsFromState();
        RefreshVguiThumbnail();
        _state.RefreshRosterSlotUi();
        RefreshTelemetryAndStatus();
    }

    private void PortraitPickLocalIncapBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择单独的倒地求救头像图片",
            Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        byte[]? pngBytes = WicPngCodec.ConvertImageFileToPngBytes(dlg.FileName);
        if (pngBytes is not { Length: > 0 })
        {
            _state.SetResultStatus($"无法解码倒地图片：{Path.GetFileName(dlg.FileName)}", isError: true);
            RefreshTelemetryAndStatus();
            return;
        }

        var cfg = _state.Options.PortraitSettings;
        cfg.UseCustomIncapImage = true;
        cfg.CustomIncapImagePath = dlg.FileName;
        _state.CustomIncapPortraitPng = pngBytes;
        _state.SetResultStatus($"已加载单独倒地头像：{Path.GetFileName(dlg.FileName)}", isError: false, isSuccess: true);
        SyncPortraitStudioControlsFromState();
        RefreshVguiThumbnail();
        _state.RefreshRosterSlotUi();
        RefreshTelemetryAndStatus();
    }

    private void PortraitClearIncapBtn_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _state.Options.PortraitSettings;
        cfg.UseCustomIncapImage = false;
        cfg.CustomIncapImagePath = null;
        _state.CustomIncapPortraitPng = null;
        SyncPortraitStudioControlsFromState();
        RefreshVguiThumbnail();
        _state.RefreshRosterSlotUi();
    }

    private void PortraitBgPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        var cfg = _state.Options.PortraitSettings;
        if (btn == PortraitBgWarmAmberBtn)
            cfg.BackgroundPreset = PortraitBackgroundPreset.WarmAmberBacklight;
        else if (btn == PortraitBgDeepTealBtn)
            cfg.BackgroundPreset = PortraitBackgroundPreset.DeepTealNightFog;
        else if (btn == PortraitBgCrimsonBtn)
            cfg.BackgroundPreset = PortraitBackgroundPreset.CrimsonAlert;
        else if (btn == PortraitBgSolidBtn)
            cfg.BackgroundPreset = PortraitBackgroundPreset.SolidColor;
        else if (btn == PortraitBgTransparentBtn)
            cfg.BackgroundPreset = PortraitBackgroundPreset.Transparent;
        else
            cfg.BackgroundPreset = PortraitBackgroundPreset.SurvivalColdSteel;

        SyncPortraitStudioControlsFromState();
        RefreshVguiThumbnail();
        _state.RefreshRosterSlotUi();
    }

    private void PortraitHexTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressPortraitUiEvents || PortraitHexTextBox is null || PortraitHexSwatch is null) return;
        string raw = PortraitHexTextBox.Text?.Trim() ?? string.Empty;
        if (VguiPortraitSettings.TryParseHexRgb(raw, out byte r, out byte g, out byte b))
        {
            var cfg = _state.Options.PortraitSettings;
            cfg.CustomBackgroundHex = VguiPortraitSettings.NormalizeHexColor(raw);
            cfg.BackgroundPreset = PortraitBackgroundPreset.SolidColor;
            PortraitHexSwatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
            SyncPortraitBgPresetTags(cfg.BackgroundPreset);
            RefreshVguiThumbnail();
            _state.RefreshRosterSlotUi();
        }
    }

    private void PortraitTransformSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressPortraitUiEvents || PortraitZoomSlider is null || PortraitPanXSlider is null || PortraitPanYSlider is null)
            return;

        var cfg = _state.Options.PortraitSettings;
        cfg.Zoom = (float)Math.Round(PortraitZoomSlider.Value, 2);
        cfg.PanX = (float)Math.Round(PortraitPanXSlider.Value, 2);
        cfg.PanY = (float)Math.Round(PortraitPanYSlider.Value, 2);

        PortraitZoomValueText.Text = $"{cfg.Zoom:0.00}×";
        PortraitPanXValueText.Text = $"{(int)MathF.Round(cfg.PanX * 100f):+0;-0;0}%";
        PortraitPanYValueText.Text = $"{(int)MathF.Round(cfg.PanY * 100f):+0;-0;0}%";
        RefreshVguiThumbnail();
        _state.RefreshRosterSlotUi();
    }

    private void PortraitOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressPortraitUiEvents || PortraitIncludePoseCheck is null || PortraitIncapTintCheck is null) return;
        var cfg = _state.Options.PortraitSettings;
        cfg.IncludeCurrentPoseAndExpression = PortraitIncludePoseCheck.IsChecked == true;
        cfg.ApplyIncapInjuredTint = PortraitIncapTintCheck.IsChecked == true;
        RefreshVguiThumbnail();
        _state.RefreshRosterSlotUi();
    }

    private void PortraitResetAutoBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.ResetPortraitStudioToAutoDefault();
        SyncPortraitStudioControlsFromState();
        RefreshVguiThumbnail();
        _state.RefreshRosterSlotUi();
        _state.SetResultStatus("已恢复自动默认 BindPose 拍照与冷钢背景。", isError: false);
        RefreshTelemetryAndStatus();
    }

    internal void SyncPortraitStudioControlsFromState()
    {
        var cfg = _state.Options.PortraitSettings ??= new VguiPortraitSettings();
        bool prev = _suppressPortraitUiEvents;
        _suppressPortraitUiEvents = true;
        try
        {
            bool isLocal = cfg.SourceMode == PortraitSourceMode.LocalImage;
            PortraitMode3DBtn.Tag = !isLocal ? "Active" : null;
            PortraitModeLocalBtn.Tag = isLocal ? "Active" : null;
            Portrait3DControlsPanel.Visibility = !isLocal ? Visibility.Visible : Visibility.Collapsed;
            PortraitLocalControlsPanel.Visibility = isLocal ? Visibility.Visible : Visibility.Collapsed;

            PortraitStudioSourceBadge.Text = cfg.SourceMode switch
            {
                PortraitSourceMode.Captured3D => " · 3D 拍照定格",
                PortraitSourceMode.LocalImage => " · 本地图片",
                _ => " · 自动默认拍照"
            };

            PortraitPresetBustBtn.Tag = cfg.CameraFramingPreset == PortraitCameraFramingPreset.StandardBust ? "Active" : null;
            PortraitPresetCloseUpBtn.Tag = cfg.CameraFramingPreset == PortraitCameraFramingPreset.HeadCloseUp ? "Active" : null;
            PortraitPresetThreeQuarterBtn.Tag = cfg.CameraFramingPreset == PortraitCameraFramingPreset.ThreeQuarterPortrait ? "Active" : null;
            PortraitPresetViewportBtn.Tag = cfg.CameraFramingPreset == PortraitCameraFramingPreset.CurrentViewport ? "Active" : null;

            PortraitIncludePoseCheck.IsChecked = cfg.IncludeCurrentPoseAndExpression;
            PortraitIncapTintCheck.IsChecked = cfg.ApplyIncapInjuredTint;
            PortraitClearIncapBtn.Visibility = cfg.UseCustomIncapImage ? Visibility.Visible : Visibility.Collapsed;

            PortraitLocalFileLabel.Text = !string.IsNullOrWhiteSpace(cfg.LocalImagePath)
                ? Path.GetFileName(cfg.LocalImagePath)
                : "未选择本地图片";

            SyncPortraitBgPresetTags(cfg.BackgroundPreset);

            string hex = VguiPortraitSettings.NormalizeHexColor(cfg.CustomBackgroundHex);
            if (!string.Equals(PortraitHexTextBox.Text, hex, StringComparison.OrdinalIgnoreCase))
                PortraitHexTextBox.Text = hex;
            if (VguiPortraitSettings.TryParseHexRgb(hex, out byte r, out byte g, out byte b))
                PortraitHexSwatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));

            PortraitZoomSlider.Value = Math.Clamp(cfg.Zoom, 0.50f, 2.60f);
            PortraitPanXSlider.Value = Math.Clamp(cfg.PanX, -0.80f, 0.80f);
            PortraitPanYSlider.Value = Math.Clamp(cfg.PanY, -0.80f, 0.80f);
            PortraitZoomValueText.Text = $"{cfg.Zoom:0.00}×";
            PortraitPanXValueText.Text = $"{(int)MathF.Round(cfg.PanX * 100f):+0;-0;0}%";
            PortraitPanYValueText.Text = $"{(int)MathF.Round(cfg.PanY * 100f):+0;-0;0}%";
        }
        finally
        {
            _suppressPortraitUiEvents = prev;
        }
    }

    private void SyncPortraitBgPresetTags(PortraitBackgroundPreset preset)
    {
        PortraitBgColdSteelBtn.Tag = preset == PortraitBackgroundPreset.SurvivalColdSteel ? "Active" : null;
        PortraitBgWarmAmberBtn.Tag = preset == PortraitBackgroundPreset.WarmAmberBacklight ? "Active" : null;
        PortraitBgDeepTealBtn.Tag = preset == PortraitBackgroundPreset.DeepTealNightFog ? "Active" : null;
        PortraitBgCrimsonBtn.Tag = preset == PortraitBackgroundPreset.CrimsonAlert ? "Active" : null;
        PortraitBgSolidBtn.Tag = preset == PortraitBackgroundPreset.SolidColor ? "Active" : null;
        PortraitBgTransparentBtn.Tag = preset == PortraitBackgroundPreset.Transparent ? "Active" : null;
    }

    private void DiagRefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.RefreshEnvironmentDoctor(probeAddonsWrite: true);
        _state.RefreshAvatarDiagnostics();
        _state.AppendLog("体检", _state.EnvironmentReport?.Headline ?? "环境与角色预检已刷新");
        RefreshTelemetryAndStatus();
    }

    private void DiagCopySummaryBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string summary = _state.BuildDesensitizedDiagnosticsBundleText();
            Clipboard.SetText(summary);
            _state.SetResultStatus("已复制脱敏诊断摘要到剪贴板", isError: false, isSuccess: true);
            RefreshTelemetryAndStatus();
        }
        catch (Exception ex)
        {
            _state.SetResultStatus($"复制诊断摘要失败: {ex.Message}", isError: true);
            RefreshTelemetryAndStatus();
        }
    }

    private void DiagExportBundleBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "导出 Manikin 脱敏诊断日志包",
            Filter = "文本日志 (*.txt)|*.txt",
            FileName = $"manikin-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
            InitialDirectory = Directory.Exists(_state.OutputDirectory) ? _state.OutputDirectory : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            string summary = _state.BuildDesensitizedDiagnosticsBundleText();
            File.WriteAllText(dlg.FileName, summary);
            _state.SetResultStatus($"已导出脱敏诊断包: {dlg.FileName}", isError: false, isSuccess: true);
            RefreshTelemetryAndStatus();
        }
        catch (Exception ex)
        {
            _state.SetResultStatus($"导出诊断包失败: {ex.Message}", isError: true);
            RefreshTelemetryAndStatus();
        }
    }

    private void DiagFocusActionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DiagnosticUiRow row })
            return;

        switch (row.FocusAction)
        {
            case DiagnosticFocusAction.Focus3P:
                _state.ApplyCameraPreset(CameraPreset.FullBody);
                UpdateCameraPresetButtons();
                _viewportHost?.RequestRender();
                break;
            case DiagnosticFocusAction.FocusFace:
                _state.ApplyCameraPreset(CameraPreset.FaceShoulders);
                UpdateCameraPresetButtons();
                _viewportHost?.RequestRender();
                break;
            case DiagnosticFocusAction.Focus1PRifle:
                _state.SetFirstPersonWeapon(ViewmodelWeaponKind.Rifle);
                _state.SetFirstPersonAction(ViewmodelActionKind.Idle);
                _state.SetUseGame1PCamera(true);
                _state.ApplyCameraPreset(CameraPreset.FirstPersonArms);
                SyncControlsFromState();
                UpdateCameraPresetButtons();
                _viewportHost?.RequestRender();
                break;
            case DiagnosticFocusAction.Focus1PPistol:
                _state.SetFirstPersonWeapon(ViewmodelWeaponKind.Pistols);
                _state.SetFirstPersonAction(ViewmodelActionKind.Idle);
                _state.SetUseGame1PCamera(true);
                _state.ApplyCameraPreset(CameraPreset.FirstPersonArms);
                SyncControlsFromState();
                UpdateCameraPresetButtons();
                _viewportHost?.RequestRender();
                break;
            case DiagnosticFocusAction.Focus1PMelee:
                _state.SetFirstPersonWeapon(ViewmodelWeaponKind.DesertEagle);
                _state.SetFirstPersonAction(ViewmodelActionKind.Idle);
                _state.SetUseGame1PCamera(true);
                _state.ApplyCameraPreset(CameraPreset.FirstPersonArms);
                SyncControlsFromState();
                UpdateCameraPresetButtons();
                _viewportHost?.RequestRender();
                break;
            case DiagnosticFocusAction.OpenAddonsFolder:
                TryOpenDirectoryInExplorer(_state.Environment.AddonsDir);
                break;
            case DiagnosticFocusAction.RebakeUnityProject:
                RebakeButton_Click(sender, e);
                break;
        }
    }

    private void EnvDoctorActionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: EnvironmentCheckUiRow row })
            return;

        switch (row.ActionKind)
        {
            case DoctorActionKind.LocateUnity:
                var unityDlg = new OpenFileDialog
                {
                    Title = "选择 Unity 2022.3 编辑器 (Unity.exe)",
                    Filter = "Unity Editor (Unity.exe)|Unity.exe|可执行文件 (*.exe)|*.exe"
                };
                if (unityDlg.ShowDialog(this) == true && File.Exists(unityDlg.FileName))
                {
                    _state.CustomUnityExePath = unityDlg.FileName;
                    _state.RefreshEnvironmentDoctor(probeAddonsWrite: true);
                    RefreshTelemetryAndStatus();
                }
                break;
            case DoctorActionKind.LocateL4d2:
                var l4d2Dlg = new OpenFolderDialog
                {
                    Title = "选择 Left 4 Dead 2 游戏根目录"
                };
                if (l4d2Dlg.ShowDialog(this) == true && Directory.Exists(l4d2Dlg.FolderName))
                {
                    _state.Options.CustomL4d2RootPath = l4d2Dlg.FolderName;
                    _state.RefreshEnvironmentDoctor(probeAddonsWrite: true);
                    _state.RefreshAvatarDiagnostics();
                    RefreshTelemetryAndStatus();
                }
                break;
            case DoctorActionKind.LocateUnityProject:
                OpenProjectButton_Click(sender, e);
                break;
            case DoctorActionKind.OpenUnityDownloadGuide:
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = EnvironmentDoctor.Unity2022DownloadGuideUrl,
                        UseShellExecute = true
                    });
                }
                catch { }
                break;
            case DoctorActionKind.OpenAddonsFolder:
                TryOpenDirectoryInExplorer(_state.Environment.AddonsDir);
                break;
            case DoctorActionKind.RetryCheck:
                _state.RefreshEnvironmentDoctor(probeAddonsWrite: true);
                _state.RefreshAvatarDiagnostics();
                RefreshTelemetryAndStatus();
                break;
        }
    }

    private static void TryOpenDirectoryInExplorer(string? dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
            return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = dirPath,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void OnLiveMdlCompileStateChanged()
    {
        Dispatcher.BeginInvoke(() =>
        {
            LiveCompileBadge.Visibility = _state.IsCompilingTrueMdl ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    private void OnLiveMdlUpdated()
    {
        Dispatcher.BeginInvoke(() =>
        {
            LiveCompileBadge.Visibility = _state.IsCompilingTrueMdl ? Visibility.Visible : Visibility.Collapsed;
            SyncFidelityAndAnimInspectorUi();
            RefreshTelemetryAndStatus();
            _viewportHost?.RequestRender();
        });
    }

    private void RebakeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || string.IsNullOrWhiteSpace(_state.SourceUnityProjectPath) || _state.SelectedEntry is null)
            return;

        StartLoadFile(_state.SourceUnityProjectPath, _state.SelectedEntry.Id, forceRebake: true);
    }

    internal byte[] CaptureOffscreenPng(
        int width,
        int height,
        OffscreenD3D11Session d3dSession,
        double partsScrollOffset = 0,
        double rightPanelScrollOffset = 0)
    {
        SyncControlsFromState();
        RefreshTelemetryAndStatus();

        if (_state.HasModel && (_state.AutoVguiPortraitPng is null || _state.VguiThumbnailDirty))
        {
            _state.AutoVguiPortraitPng = d3dSession.CaptureVguiPortraitPng(_state);
            _state.VguiThumbnailDirty = false;
            RefreshVguiThumbnail();
        }

        // First layout pass to determine exact WPF ViewportSlot dimensions
        RootGrid.Width = width;
        RootGrid.Height = height;
        RootGrid.Measure(new Size(width, height));
        RootGrid.Arrange(new Rect(0, 0, width, height));
        RootGrid.UpdateLayout();

        int vpW = Math.Max(64, (int)Math.Round(ViewportSlot.ActualWidth));
        int vpH = Math.Max(64, (int)Math.Round(ViewportSlot.ActualHeight));
        OffscreenViewportImage.Source = d3dSession.RenderViewportBitmap(_state, vpW, vpH, 96.0);
        OffscreenViewportImage.Visibility = Visibility.Visible;

        if (partsScrollOffset > 0)
        {
            PartsListScrollViewer.ScrollToVerticalOffset(partsScrollOffset);
        }
        else
        {
            PartsListScrollViewer.ScrollToTop();
        }

        if (rightPanelScrollOffset > 0)
        {
            RightPanelScrollViewer.ScrollToVerticalOffset(rightPanelScrollOffset);
        }
        else
        {
            RightPanelScrollViewer.ScrollToTop();
        }

        // Second layout pass with 3D bitmap and scroll offsets applied
        RootGrid.Measure(new Size(width, height));
        RootGrid.Arrange(new Rect(0, 0, width, height));
        RootGrid.UpdateLayout();

        var rtb = new RenderTargetBitmap(width, height, 96.0, 96.0, PixelFormats.Pbgra32);
        rtb.Render(RootGrid);
        return WicPngCodec.EncodeBitmapSourceToPng(rtb);
    }

    private bool FilterPartRow(object item)
    {
        if (item is not PartUiRow row) return false;
        string query = PartFilterTextBox.Text.Trim();
        if (string.IsNullOrEmpty(query)) return true;
        return row.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || row.MaterialSummary.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void SyncControlsFromState()
    {
        _suppressUiEvents = true;
        _suppressEntrySelectionChange = true;
        _suppressPresetSelectionChange = true;
        try
        {
            bool canRebake = !string.IsNullOrWhiteSpace(_state.SourceUnityProjectPath) && _state.SelectedEntry is not null;
            bool showEntryPicker = (_state.HasModel && _state.AvailableEntries.Count >= 2) ||
                                   _state.HasPendingAvatarSelection ||
                                   canRebake;
            ModelCardEntryPanel.Visibility = showEntryPicker ? Visibility.Visible : Visibility.Collapsed;
            ModelCardRebakeButton.Visibility = canRebake ? Visibility.Visible : Visibility.Collapsed;
            OpenUnityEditorButton.IsEnabled = !_isBusy && ResolveConfiguredUnityProjectPath() is not null;
            ModelCardEntryCombo.SelectedItem = _state.SelectedEntry;
            DebugOverlaysToggleBtn.Tag = _state.ShowDebugOverlays ? "Active" : null;
            ModelCardEntryLabel.Text = _state.HasPendingAvatarSelection
                ? $"已发现 {_state.AvailableEntries.Count} 个角色 — 请选择要导入的角色（已缓存角色秒开）"
                : "工程角色（已烘焙角色命中缓存秒开）";

            SyncPresetComboSelection();

            SurvivorComboBox.SelectedItem = WorkbenchState.Survivors
                .FirstOrDefault(s => s.Kind == _state.Options.TargetSurvivor) ?? WorkbenchState.Survivors[0];
            PreviewExpressionComboBox.SelectedItem = WorkbenchState.PreviewExpressions
                .FirstOrDefault(ex => ex.Preset == _state.ActiveExpression) ?? WorkbenchState.PreviewExpressions[0];
            Preview1PWeaponComboBox.SelectedItem = WorkbenchState.Preview1PWeapons
                .FirstOrDefault(w => w.Kind == _state.Active1PWeapon) ?? WorkbenchState.Preview1PWeapons[0];
            Preview1PActionComboBox.SelectedItem = WorkbenchState.Preview1PActions
                .FirstOrDefault(a => a.Kind == _state.Active1PAction) ?? WorkbenchState.Preview1PActions[0];
            PreviewLightingComboBox.SelectedItem = WorkbenchState.PreviewLightingModes
                .FirstOrDefault(l => l.Mode == _state.ActiveLighting) ?? WorkbenchState.PreviewLightingModes[0];
            AttachmentsToggleBtn.Tag = _state.ShowHolsteredAttachments ? "Active" : null;
            ModTitleTextBox.Text = _state.Options.AddonTitle;
            OutputDirTextBox.Text = _state.OutputDirectory;

            MatchReferenceHeightCheckBox.IsChecked = _state.Options.MatchReferenceHeight;
            UniformMedianHeightCheckBox.IsChecked = _state.Options.UniformMedianSurvivorHeight;
            UniformMedianHeightCheckBox.IsEnabled = !_isBusy && _state.Options.MatchReferenceHeight;
            ProportionTrickCheckBox.IsChecked = _state.Options.EnableProportionTrick;
            HeightScaleSlider.Value = _state.Options.HeightScale;
            GroundOffsetSlider.Value = _state.Options.GroundOffsetInches;
            ArmFoldSlider.Value = _state.Options.ArmFoldAngleDeg;
            WeaponOffsetSlider.Value = _state.WeaponHandForwardOffset;

            EnableJiggleCheckBox.IsChecked = _state.Options.EnableJiggleBones;
            JiggleConeSlider.Value = _state.Options.JiggleConeAngleDeg;
            JiggleStiffnessSlider.Value = _state.Options.JiggleStiffness;
            JiggleDampingSlider.Value = _state.Options.JiggleDamping;
            UpdateJiggleSliderEnabledState();

            UnlitSelfIllumCheckBox.IsChecked = _state.Options.UnlitSelfIllum;
            AnimeLightwarpCheckBox.IsChecked = _state.Options.EnableAnimeLightwarp;
            AnimeLightwarpCheckBox.IsEnabled = !_state.Options.UnlitSelfIllum;
            AlphaTestCheckBox.IsChecked = _state.Options.EnableAlphaTestCutout;
            OutlineCheckBox.IsChecked = _state.Options.EnableOutline;
            FirstPersonArmsCheckBox.IsChecked = _state.Options.GenerateFirstPersonArms;
            VguiIconsCheckBox.IsChecked = _state.Options.GenerateVguiIcons;
            AutoNekoMdlCheckBox.IsChecked = _state.AutoUseNekoMdl;

            UpdateSliderReadouts();
            UpdateCameraPresetButtons();
            SyncFidelityAndAnimInspectorUi();
        }
        finally
        {
            _suppressEntrySelectionChange = false;
            _suppressPresetSelectionChange = false;
            _suppressUiEvents = false;
        }
    }

    private void SyncPresetComboSelection()
    {
        bool prev = _suppressPresetSelectionChange;
        _suppressPresetSelectionChange = true;
        try
        {
            string activeId = _state.ActiveRosterPreset.Id;
            PresetComboBox.SelectedItem = _state.NamedPresets
                .FirstOrDefault(p => string.Equals(p.Id, activeId, StringComparison.OrdinalIgnoreCase))
                ?? _state.NamedPresets.FirstOrDefault();
        }
        finally
        {
            _suppressPresetSelectionChange = prev;
        }
    }

    private void UpdateSliderReadouts()
    {
        HeightScaleValueText.Text = $"{_state.Options.HeightScale:F2}x";
        GroundOffsetValueText.Text = $"{_state.Options.GroundOffsetInches:+0.0;-0.0;0.0}\"";
        ArmFoldValueText.Text = $"{_state.Options.ArmFoldAngleDeg:+0.0;-0.0;0.0}°";
        WeaponOffsetValueText.Text = $"{_state.WeaponHandForwardOffset:+0.0;-0.0;0.0}\"";
        JiggleConeValueText.Text = $"{_state.Options.JiggleConeAngleDeg:F0}°";
        JiggleStiffnessValueText.Text = $"{_state.Options.JiggleStiffness:F0}";
        JiggleDampingValueText.Text = $"{_state.Options.JiggleDamping:F0}";
    }

    private void UpdateJiggleSliderEnabledState()
    {
        bool enabled = _state.Options.EnableJiggleBones;
        bool hasChains = _state.PhysBoneChains.Count > 0;
        PhysBoneSummaryText.Text = _state.PhysBoneSummaryText;
        PhysBoneListBorder.Visibility = hasChains ? Visibility.Visible : Visibility.Collapsed;
        PhysBoneBatchButtons.Visibility = hasChains ? Visibility.Visible : Visibility.Collapsed;
        PhysBoneChainsPanel.IsEnabled = enabled;
        PhysBoneChainsPanel.Opacity = enabled ? 1.0 : 0.45;
        JiggleConeSlider.IsEnabled = enabled;
        JiggleStiffnessSlider.IsEnabled = enabled;
        JiggleDampingSlider.IsEnabled = enabled;
    }

    private void UpdateCameraPresetButtons()
    {
        PresetFullBodyBtn.Tag = _state.ActivePreset == CameraPreset.FullBody ? "Active" : null;
        PresetFaceBtn.Tag = _state.ActivePreset == CameraPreset.FaceShoulders ? "Active" : null;
        PresetArmsBtn.Tag = _state.ActivePreset == CameraPreset.FirstPersonArms ? "Active" : null;

        bool is1P = _state.IsFirstPersonMode;
        ThirdPersonToolbarPanel.Visibility = is1P ? Visibility.Collapsed : Visibility.Visible;
        FirstPersonToolbarPanel.Visibility = is1P ? Visibility.Visible : Visibility.Collapsed;
        AnimationInspectorPanel.Visibility = !is1P && _isAnimInspectorOpen ? Visibility.Visible : Visibility.Collapsed;
        AnimInspectorToggleBtn.Tag = _isAnimInspectorOpen ? "Active" : null;

        Game1PCameraToggleBtn.Content = _state.UseGame1PCamera ? "实机视角" : "自由环视";
        Game1PCameraToggleBtn.Tag = _state.UseGame1PCamera ? "Active" : null;
        UpdatePlaybackControls();
    }

    private void SyncFidelityAndAnimInspectorUi()
    {
        bool prev = _suppressAnimUiEvents;
        _suppressAnimUiEvents = true;
        try
        {
            OpenVpkBtn.IsEnabled = !_isBusy;
            LiveCompileBadge.Visibility = _state.IsCompilingTrueMdl ? Visibility.Visible : Visibility.Collapsed;

            AnimCatalogTitleText.Text = _state.AnimationCatalogHeaderText;
            AutoEquipWeaponCheckBox.IsChecked = _state.AutoEquipRecommendedWeapon;

            int maxFrame = Math.Max(1, _state.TotalFrames - 1);
            FrameScrubberSlider.Minimum = 0;
            FrameScrubberSlider.Maximum = maxFrame;
            FrameScrubberSlider.IsEnabled = _state.TotalFrames > 1;
            FrameScrubberSlider.Value = Math.Clamp(_state.CurrentFrame, 0, maxFrame);
            FrameReadoutText.Text = _state.FrameReadoutText;

            MoveYawSlider.Value = _state.MoveYawDeg;
            MoveYawValueText.Text = $"{_state.MoveYawDeg:+0;-0;0}°";
            BodyPitchSlider.Value = _state.BodyPitchDeg;
            BodyPitchValueText.Text = $"{_state.BodyPitchDeg:+0;-0;0}°";

            Speed01Btn.Tag = MathF.Abs(_state.PlaybackSpeed - 0.1f) < 0.02f ? "Active" : null;
            Speed025Btn.Tag = MathF.Abs(_state.PlaybackSpeed - 0.25f) < 0.02f ? "Active" : null;
            Speed05Btn.Tag = MathF.Abs(_state.PlaybackSpeed - 0.5f) < 0.02f ? "Active" : null;
            Speed10Btn.Tag = MathF.Abs(_state.PlaybackSpeed - 1.0f) < 0.02f ? "Active" : null;

            SequenceSearchHintText.Visibility = string.IsNullOrEmpty(SequenceSearchTextBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (!ReferenceEquals(SequenceListBox.SelectedItem, _state.SelectedSequence))
            {
                SequenceListBox.SelectedItem = _state.SelectedSequence;
                if (_state.SelectedSequence is not null)
                {
                    SequenceListBox.ScrollIntoView(_state.SelectedSequence);
                }
            }
        }
        finally
        {
            _suppressAnimUiEvents = prev;
        }
    }

    private void UpdatePlaybackControls()
    {
        bool canAnimate = _state.CanAnimateCurrentMode;
        bool playing = canAnimate && _state.IsPlaybackPlaying;
        string glyph = playing ? "⏸" : "▶";

        PlaybackToggleBtn.Content = glyph;
        PlaybackToggleBtn.IsEnabled = canAnimate;
        PlaybackToggleBtn.Tag = playing ? "Active" : null;

        AnimPlayPauseBtn.Content = glyph;
        AnimPlayPauseBtn.IsEnabled = canAnimate;

        PlaybackToggle1PBtn.Content = glyph;
        PlaybackToggle1PBtn.IsEnabled = canAnimate;
        PlaybackToggle1PBtn.Tag = playing ? "Active" : null;

        if (!_offscreenMode && playing && _state.HasModel)
        {
            if (!_playbackTimer.IsEnabled)
            {
                _playbackClock.Restart();
                _playbackTimer.Start();
            }
        }
        else if (_playbackTimer.IsEnabled)
        {
            _playbackTimer.Stop();
            _playbackClock.Stop();
        }
    }

    private void PlaybackTimer_Tick(object? sender, EventArgs e)
    {
        if (_offscreenMode || !_state.HasModel || !_state.IsPlaybackPlaying || !_state.CanAnimateCurrentMode)
        {
            _playbackTimer.Stop();
            _playbackClock.Stop();
            return;
        }

        float dt = (float)_playbackClock.Elapsed.TotalSeconds;
        _playbackClock.Restart();
        if (_state.AdvanceAnimation(dt))
        {
            bool prev = _suppressAnimUiEvents;
            _suppressAnimUiEvents = true;
            try
            {
                int maxFrame = Math.Max(1, _state.TotalFrames - 1);
                FrameScrubberSlider.Maximum = maxFrame;
                FrameScrubberSlider.Value = Math.Clamp(_state.CurrentFrame, 0, maxFrame);
                FrameReadoutText.Text = _state.FrameReadoutText;
            }
            finally
            {
                _suppressAnimUiEvents = prev;
            }
            _viewportHost?.RequestRender();
        }
    }

    private void RefreshVguiThumbnail()
    {
        byte[]? effectiveMain = _state.ResolveEffectivePortraitSourceBytes();
        byte[]? effectiveIncap = _state.ResolveEffectiveIncapSourceBytes();
        var cfg = _state.Options.PortraitSettings ?? new VguiPortraitSettings();

        if (effectiveMain is { Length: > 0 } || _isPortraitStudioOpen)
        {
            var slots = Manikin.Core.Formats.VguiPortraitComposer.ComposeAllFourSlots(
                effectiveMain, effectiveIncap, cfg);
            var panelBmp = WicPngCodec.CreateBitmapSourceFromRgba(
                slots.PanelRgba,
                Manikin.Core.Formats.VguiPortraitComposer.PanelSize,
                Manikin.Core.Formats.VguiPortraitComposer.PanelSize);
            VguiPreviewImage.Source = panelBmp;
            VguiPlaceholderText.Visibility = effectiveMain is { Length: > 0 } ? Visibility.Collapsed : Visibility.Visible;

            if (_isPortraitStudioOpen)
            {
                PortraitSlotPanelImg.Source = panelBmp;
                PortraitSlotIncapImg.Source = WicPngCodec.CreateBitmapSourceFromRgba(
                    slots.IncapRgba,
                    Manikin.Core.Formats.VguiPortraitComposer.IncapWidth,
                    Manikin.Core.Formats.VguiPortraitComposer.IncapHeight);
                PortraitSlotLobbyImg.Source = WicPngCodec.CreateBitmapSourceFromRgba(
                    slots.LobbyRgba,
                    Manikin.Core.Formats.VguiPortraitComposer.LobbySize,
                    Manikin.Core.Formats.VguiPortraitComposer.LobbySize);
                PortraitSlotSelectImg.Source = WicPngCodec.CreateBitmapSourceFromRgba(
                    slots.SelectRgba,
                    Manikin.Core.Formats.VguiPortraitComposer.SelectSize,
                    Manikin.Core.Formats.VguiPortraitComposer.SelectSize);
            }
        }
        else
        {
            VguiPreviewImage.Source = null;
            VguiPlaceholderText.Visibility = Visibility.Visible;
        }

        if (!_offscreenMode && effectiveMain is { Length: > 0 })
        {
            _state.CachePortraitForActiveBoundSlot(effectiveMain);
        }
    }

    private void RefreshTelemetryAndStatus()
    {
        // Header & Model card
        if (_state.HasModel && _state.LoadedScene is not null)
        {
            string fmt = string.IsNullOrWhiteSpace(_state.LoadedScene.SourceFormat) ? "MODEL" : _state.LoadedScene.SourceFormat.ToUpperInvariant();
            string modeTag = _state.PreviewData is { IsCompiledMdlPreview: true } ? " · 实机真 MDL" : string.Empty;
            HeaderModelLabel.Text = $"{_state.LoadedScene.Name} ({fmt}{modeTag})";
            ModelNameText.Text = _state.LoadedScene.Name;
            ModelMetaText.Text = $"{fmt} · {_state.Parts.Count} 个部件 · {_state.InspectResult?.EmbeddedTextureCount ?? 0} 张贴图";
            PartsEmptyText.Visibility = _state.Parts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (_state.HasModel && _state.IsCompiledVpkDirectMode && _state.PreviewData is not null)
        {
            string vpkName = !string.IsNullOrWhiteSpace(_state.CompiledVpkPath)
                ? Path.GetFileName(_state.CompiledVpkPath)
                : _state.PreviewData.AvatarName;
            HeaderModelLabel.Text = $"{vpkName} (实机真 MDL)";
            ModelNameText.Text = _state.PreviewData.AvatarName;
            ModelMetaText.Text = $"实机 VPK · {_state.PreviewData.TargetSurvivor} · {_state.PreviewData.Parts.Count} 网格 · {_state.PreviewData.Materials.Count} VMT/VTF";
            PartsEmptyText.Visibility = _state.Parts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (_state.HasPendingAvatarSelection)
        {
            string projName = Path.GetFileName(
                (_state.SourceFilePath ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            HeaderModelLabel.Text = $"{projName}（待选择角色）";
            ModelNameText.Text = $"{projName}（待选择角色）";
            ModelMetaText.Text = $"已发现 {_state.AvailableEntries.Count} 个场景角色，请选择后自动烘焙";
            PartsEmptyText.Visibility = Visibility.Visible;
        }
        else
        {
            HeaderModelLabel.Text = "未加载模型";
            ModelNameText.Text = "尚未选择模型";
            ModelMetaText.Text = "支持 Unity 工程目录（自动执行 VRCSDK 角色预处理）或 .manikin / .manikin.zip 编译包";
            PartsEmptyText.Visibility = Visibility.Visible;
        }

        // Compiler badge
        string compilerLabel = _state.GetPlannedCompilerLabel();
        CompilerStatusLabel.Text = compilerLabel;
        CompilerStatusLabel.Foreground = _state.Environment.CanCompile
            ? (Brush)FindResource("StatusOkBrush")
            : (Brush)FindResource("StatusWarnBrush");

        // Viewport telemetry strip
        TelemetryVerticesText.Text = $"{_state.VisibleVertexCount:N0}";
        TelemetryTrianglesText.Text = $"{_state.VisibleTriangleCount:N0}";
        int finalBones = _state.FinalBoneCount;
        int origBones = _state.OriginalBoneCount;
        TelemetryBonesText.Text = _state.HasModel
            ? $"{finalBones} / 128 (源 {origBones})"
            : "0 / 128";

        if (!_state.HasModel)
        {
            TelemetryBoneSafetyText.Text = "L4D2 128 骨上限";
            TelemetryBoneSafetyText.Foreground = (Brush)FindResource("TextMutedBrush");
        }
        else if (_state.IsBoneCountSafe)
        {
            TelemetryBoneSafetyText.Text = "安全";
            TelemetryBoneSafetyText.Foreground = (Brush)FindResource("StatusOkBrush");
        }
        else
        {
            TelemetryBoneSafetyText.Text = "超限";
            TelemetryBoneSafetyText.Foreground = (Brush)FindResource("StatusDangerBrush");
        }

        int l4n = _state.L4nToggleCount;
        TelemetryL4nText.Text = $"{l4n} / {ConvertOptions.MaxL4nBodygroups}";
        PartsCountSummaryText.Text = $"{_state.Parts.Count} 部件 / L4N {l4n}/{ConvertOptions.MaxL4nBodygroups}";
        RefreshDiagnosticsUi();

        // Status bar & buttons
        var status = _state.GetStatusSnapshot();
        _isBusy = status.IsBusy;
        WorkProgressBar.Value = status.Percent;
        StatusMessageText.Text = status.Message;
        StatusPercentText.Text = status.IsBusy ? $"{status.Percent}%" : status.Stage;

        if (status.IsError)
        {
            StatusMessageText.Foreground = (Brush)FindResource("StatusDangerTextBrush");
            StatusPercentText.Foreground = (Brush)FindResource("StatusDangerBrush");
        }
        else if (status.IsSuccess)
        {
            StatusMessageText.Foreground = (Brush)FindResource("StatusOkBrush");
            StatusPercentText.Foreground = (Brush)FindResource("StatusOkBrush");
        }
        else if (status.IsBusy)
        {
            StatusMessageText.Foreground = (Brush)FindResource("TextPrimaryBrush");
            StatusPercentText.Foreground = (Brush)FindResource("AccentTealBrush");
        }
        else
        {
            StatusMessageText.Foreground = (Brush)FindResource("TextSecondaryBrush");
            StatusPercentText.Foreground = (Brush)FindResource("TextMutedBrush");
        }

        _state.RefreshRosterSlotUi();
        SyncPresetComboSelection();

        int boundCount = _state.BoundRosterCount;
        string activePresetName = _state.ActivePresetName;
        bool isCurrentBound = _state.IsSurvivorBound(_state.Options.TargetSurvivor);
        bool isDirty = _state.HasUnsavedChangesForActiveSlot;

        RosterHeaderText.Text = $"角色方案 · {activePresetName} ({boundCount}/8)";
        SaveCurrentSlotBtn.Content = isDirty
            ? $"覆盖存入 {_state.Options.TargetSurvivor} 槽位"
            : isCurrentBound
                ? $"更新 {_state.Options.TargetSurvivor} 槽位"
                : $"存入 {_state.Options.TargetSurvivor} 槽位";
        SaveCurrentSlotBtn.IsEnabled = _state.HasEditableScene && !_isBusy;
        WorkbenchDirtyBanner.Visibility = isDirty ? Visibility.Visible : Visibility.Collapsed;
        ClearRosterBtn.Visibility = boundCount > 0 && !_isBusy ? Visibility.Visible : Visibility.Collapsed;

        PresetComboBox.IsEnabled = !_isBusy;
        NewPresetBtn.IsEnabled = !_isBusy;
        RenamePresetBtn.IsEnabled = !_isBusy;
        DuplicatePresetBtn.IsEnabled = !_isBusy;
        DeletePresetBtn.IsEnabled = !_isBusy;

        bool canExport = _state.HasEditableScene && !_isBusy;
        GenerateVpkBtn.IsEnabled = canExport;
        GenerateEightPackBtn.IsEnabled = canExport;
        InstallAddonsBtn.IsEnabled = canExport && _state.Environment.HasL4d2;
        GenerateRosterBatchBtn.Content = $"批量导出本方案 ({boundCount}/8)";
        GenerateRosterBatchBtn.ToolTip = $"按当前方案「{activePresetName}」中各幸存者已存的模型与参数，一键批量编译导出 .vpk";
        GenerateRosterBatchBtn.IsEnabled = boundCount > 0 && !_isBusy;
        InstallRosterAddonsBtn.ToolTip = $"批量编译当前方案「{activePresetName}」的全部已存幸存者 .vpk 并直接装入 L4D2 addons 目录与 addonlist.txt";
        InstallRosterAddonsBtn.IsEnabled = boundCount > 0 && !_isBusy && _state.Environment.HasL4d2;
        ModelCardEntryCombo.IsEnabled = !_isBusy;
        ModelCardRebakeButton.IsEnabled = !_isBusy;
        OpenUnityEditorButton.IsEnabled = !_isBusy && ResolveConfiguredUnityProjectPath() is not null;
        AllAlwaysVisibleBtn.IsEnabled = _state.HasEditableScene && _state.Parts.Count > 0 && !_isBusy;
        SyncFidelityAndAnimInspectorUi();
    }

    private void StartLoadFile(string path, string? entryId = null, bool forceRebake = false)
    {
        if (_isBusy || string.IsNullOrWhiteSpace(path))
            return;

        bool isDir = Directory.Exists(path);
        bool isFile = !isDir && File.Exists(path);
        if (!isDir && !isFile)
            return;

        if (isDir)
        {
            if (!UnityAutoBakeService.IsUnityProjectDirectory(path))
            {
                _state.SetResultStatus("所选目录不是有效的 Unity 工程目录（需要包含 Assets 与 ProjectSettings 文件夹）", isError: true);
                RefreshTelemetryAndStatus();
                return;
            }
        }
        else
        {
            string ext = Path.GetExtension(path);
            if (!SupportedExtensions.Contains(ext))
            {
                _state.SetResultStatus($"不支持的文件格式: {ext}（支持 Unity 工程目录、.manikin / .manikin.zip 编译包或已编译 .vpk）", isError: true);
                RefreshTelemetryAndStatus();
                return;
            }

            if (ext.Equals(".vpk", StringComparison.OrdinalIgnoreCase))
            {
                StartLoadCompiledVpk(path);
                return;
            }
        }

        string displayTarget = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(displayTarget)) displayTarget = path;

        // User invariant: selecting a Unity project MUST NEVER start Unity or bake anything.
        // Discover avatars via pure-C# YAML scan (<0.1s) and let the user pick from the ComboBox.
        if (isDir && string.IsNullOrWhiteSpace(entryId))
        {
            _state.SetBusy(true, "扫描工程", 15, $"正在快速扫描 Unity 工程 {displayTarget}...");
            RefreshTelemetryAndStatus();

            _ = Task.Run(() =>
            {
                try
                {
                    var avatars = UnityAutoBakeService.DiscoverAvatarsFast(path);
                    Dispatcher.Invoke(() =>
                    {
                        if (avatars.Count == 0)
                        {
                            _state.SetResultStatus($"未在 Unity 工程 {displayTarget} 中发现包含 VRCAvatarDescriptor 的角色", isError: true);
                            RefreshTelemetryAndStatus();
                            return;
                        }

                        // Always present discovered avatars without starting Unity or auto-baking
                        _state.SetPendingUnityProjectEntries(path, avatars);
                        _state.PersistProfileSafe();
                        SyncControlsFromState();
                        _partsView.Refresh();
                        RefreshTelemetryAndStatus();
                        _viewportHost?.RequestRender();

                        if (!_offscreenMode)
                        {
                            ModelCardEntryCombo.Focus();
                            ModelCardEntryCombo.IsDropDownOpen = true;
                        }
                    });
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() =>
                    {
                        _state.SetResultStatus($"扫描 Unity 工程失败: {ex.Message}", isError: true);
                        RefreshTelemetryAndStatus();
                    });
                }
            });
            return;
        }

        StartBakeAndLoadScene(path, entryId, displayTarget, isUnityProject: isDir, isSwitch: false, forceRebake: forceRebake);
    }

    private void StartBakeAndLoadScene(
        string path,
        string? entryId,
        string displayLabel,
        bool isUnityProject,
        bool isSwitch = false,
        bool forceRebake = false,
        SavedConvertPreset? presetToApply = null)
    {
        if (_isBusy)
            return;

        string stage = isUnityProject ? (forceRebake ? "重新烘焙" : isSwitch ? "切换角色" : "VRCSDK 预处理") : "导入";
        int initialPercent = isUnityProject ? 12 : 25;
        string initialMsg = isUnityProject
            ? (forceRebake
                ? $"正在忽略缓存强制重新预处理 {displayLabel}..."
                : isSwitch ? $"正在加载角色 {displayLabel}..." : $"正在加载 Unity 角色 {displayLabel}...")
            : $"正在加载编译包 {displayLabel}...";

        _state.SetBusy(true, stage, initialPercent, initialMsg);
        RefreshTelemetryAndStatus();

        int bakeStep = initialPercent;
        var bakeProgress = new Progress<string>(msg =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                bakeStep = EstimateBakeProgressPercent(bakeStep, msg);
                _state.SetBusy(true, stage, bakeStep, msg);
                RefreshTelemetryAndStatus();
            });
        });

        _ = Task.Run(() =>
        {
            try
            {
                var scene = _state.Converter.LoadScene(path, entryId, bakeProgress, forceRebake);
                Dispatcher.Invoke(() =>
                {
                    // Strictly load into temporary workbench only; never auto-overwrite any preset slot
                    _state.Options.AddonTitle = scene.Name;
                    _state.LoadSceneSync(scene, path);

                    if (presetToApply is not null)
                    {
                        _state.ApplySavedPresetToCurrentScene(presetToApply.Clone());
                    }

                    _state.SaveWorkspaceMetadataOnly();

                    SyncControlsFromState();
                    _partsView.Refresh();
                    RefreshVguiThumbnail();
                    RefreshTelemetryAndStatus();
                    _viewportHost?.RequestRender();
                });
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    _state.SetResultStatus($"{(isSwitch ? "切换角色失败" : "导入失败")}: {ex.Message}", isError: true);
                    SyncControlsFromState();
                    RefreshTelemetryAndStatus();
                });
            }
        });
    }

    private static int EstimateBakeProgressPercent(int current, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return current;

        if (message.Contains("Loading baked avatar bundle", StringComparison.OrdinalIgnoreCase))
            return Math.Max(current, 92);
        if (message.Contains("VRCSDK", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("NDMF", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Exporting", StringComparison.OrdinalIgnoreCase))
            return Math.Min(88, Math.Max(current + 2, 72));
        if (message.Contains("编译脚本", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Compiling", StringComparison.OrdinalIgnoreCase))
            return Math.Max(current, 58);
        if (message.Contains("导入缓存", StringComparison.OrdinalIgnoreCase))
            return Math.Min(54, Math.Max(current + 1, 22));
        if (message.Contains("初始化资源缓存", StringComparison.OrdinalIgnoreCase))
            return Math.Max(current, 18);

        return Math.Min(85, current + 4);
    }

    private void ModelCardEntryCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEntrySelectionChange || _suppressUiEvents || _isBusy)
            return;

        if (sender is not ComboBox combo || combo.SelectedItem is not AvatarPackageEntry entry)
            return;

        if (_state.HasModel &&
            _state.SelectedEntry is not null &&
            string.Equals(_state.SelectedEntry.Id, entry.Id, StringComparison.OrdinalIgnoreCase))
            return;

        string? path = _state.SourceFilePath;
        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
            return;

        StartBakeAndLoadScene(path, entry.Id, entry.DisplayName, isUnityProject: Directory.Exists(path), isSwitch: _state.HasModel);
    }

    private byte[]? EnsureFreshVguiPortraitPng()
    {
        if (!_state.HasModel)
            return _state.AutoVguiPortraitPng;

        if (_state.AutoVguiPortraitPng is null || _state.VguiThumbnailDirty)
        {
            byte[]? fresh = _viewportHost?.CaptureVguiPortraitPng();
            if (fresh is { Length: > 0 })
            {
                _state.AutoVguiPortraitPng = fresh;
                _state.VguiThumbnailDirty = false;
                RefreshVguiThumbnail();
            }
        }

        return _state.AutoVguiPortraitPng;
    }

    private void StartCompile(bool installToAddons)
    {
        if (!_state.HasModel || _state.LoadedScene is null || _isBusy)
            return;

        byte[]? autoPortraitPng = EnsureFreshVguiPortraitPng();
        var optsSnapshot = _state.CreateCompileOptionsSnapshot(autoPortraitPng);
        var sceneRef = _state.LoadedScene;
        string defaultFile = _state.GetDefaultVpkFileName();

        string? tempInstallDir = null;
        string outVpkPath;
        if (installToAddons)
        {
            tempInstallDir = Path.Combine(Path.GetTempPath(), "mk_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tempInstallDir);
            outVpkPath = Path.Combine(tempInstallDir, defaultFile);
        }
        else
        {
            string outDir = string.IsNullOrWhiteSpace(_state.OutputDirectory)
                ? Environment.CurrentDirectory
                : _state.OutputDirectory;
            Directory.CreateDirectory(outDir);
            outVpkPath = Path.Combine(outDir, defaultFile);
        }

        _state.SetBusy(true, "准备", 5, "正在启动模型转换与编译...");
        RefreshTelemetryAndStatus();

        _ = Task.Run(() =>
        {
            try
            {
                var progress = new Progress<ConversionProgress>(p =>
                {
                    _state.SetBusy(true, p.Stage, p.Percent, p.Message);
                    Dispatcher.Invoke(RefreshTelemetryAndStatus);
                });

                var report = _state.Converter.ConvertToVpk(sceneRef, outVpkPath, optsSnapshot, progress);
                if (!report.Success)
                {
                    string err = report.Errors.FirstOrDefault() ?? "模型编译失败";
                    Dispatcher.Invoke(() =>
                    {
                        _state.SetResultStatus($"编译失败: {err}", isError: true);
                        RefreshTelemetryAndStatus();
                    });
                    return;
                }

                if (installToAddons)
                {
                    string installed = _state.Converter.InstallVpkToAddons(outVpkPath, optsSnapshot.CustomL4d2RootPath);
                    Dispatcher.Invoke(() =>
                    {
                        _state.SetResultStatus($"已装入 L4D2 addons: {Path.GetFileName(installed)}", isError: false, isSuccess: true);
                        RefreshTelemetryAndStatus();
                    });
                }
                else
                {
                    Dispatcher.Invoke(() =>
                    {
                        _state.SetResultStatus($"VPK 已生成: {Path.GetFileName(outVpkPath)}", isError: false, isSuccess: true);
                        RefreshTelemetryAndStatus();
                    });
                }
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    _state.SetResultStatus($"编译出错: {ex.Message}", isError: true);
                    RefreshTelemetryAndStatus();
                });
            }
            finally
            {
                if (tempInstallDir is not null && Directory.Exists(tempInstallDir))
                {
                    try { Directory.Delete(tempInstallDir, recursive: true); } catch { }
                }
            }
        });
    }

    private void StartCompileEightPack()
    {
        if (!_state.HasModel || _state.LoadedScene is null || _isBusy)
            return;

        string initialDir = string.IsNullOrWhiteSpace(_state.OutputDirectory)
            ? Environment.CurrentDirectory
            : _state.OutputDirectory;
        string defaultBase = _state.GetDefaultBaseFileName();

        var dlg = new SaveFileDialog
        {
            Title = "一键导出八人包（选择输出目录与文件名前缀）",
            Filter = "VPK 八人包前缀 (*.vpk)|*.vpk|所有文件 (*.*)|*.*",
            FileName = $"{defaultBase}_8pack",
            AddExtension = false,
            OverwritePrompt = false
        };
        if (Directory.Exists(initialDir))
            dlg.InitialDirectory = initialDir;

        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FileName))
            return;

        string outDir = Path.GetDirectoryName(dlg.FileName) ?? initialDir;
        string basePrefix = ManikinConverter.SanitizeBaseFileName(Path.GetFileNameWithoutExtension(dlg.FileName), defaultBase);
        Directory.CreateDirectory(outDir);

        byte[]? autoPortraitPng = EnsureFreshVguiPortraitPng();
        var optsSnapshot = _state.CreateCompileOptionsSnapshot(autoPortraitPng);
        var sceneRef = _state.LoadedScene;

        _state.SetBusy(true, "八人包", 2, "正在准备八人包共享贴图与模型...");
        RefreshTelemetryAndStatus();

        _ = Task.Run(async () =>
        {
            try
            {
                var progress = new Progress<ConversionProgress>(p =>
                {
                    _state.SetBusy(true, p.Stage, p.Percent, p.Message);
                    Dispatcher.Invoke(RefreshTelemetryAndStatus);
                });

                var batch = await _state.Converter.ConvertAllSurvivorsToVpksAsync(
                    sceneRef, outDir, basePrefix, optsSnapshot, progress);

                Dispatcher.Invoke(() =>
                {
                    _state.OutputDirectory = batch.OutputDirectory;
                    OutputDirTextBox.Text = batch.OutputDirectory;
                    _state.PersistProfileSafe();

                    if (batch.AllSucceeded)
                    {
                        _state.SetResultStatus(
                            $"八人包已生成 ({batch.SucceededCount}/8 个 .vpk): {batch.OutputDirectory}",
                            isError: false,
                            isSuccess: true);
                        RefreshTelemetryAndStatus();

                        string fileList = string.Join(Environment.NewLine,
                            batch.Reports.Select(r => $"  • {Path.GetFileName(r.OutputVpkPath)}"));
                        var openResult = MessageBox.Show(
                            this,
                            $"已成功生成 {batch.SucceededCount} 个独立单角色 VPK：\n\n{fileList}\n\n输出目录：\n{batch.OutputDirectory}\n\n是否立即打开输出文件夹？",
                            "Manikin 八人包导出完成",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Information);
                        if (openResult == MessageBoxResult.Yes)
                        {
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = batch.OutputDirectory,
                                UseShellExecute = true
                            });
                        }
                    }
                    else
                    {
                        string err = batch.Errors.FirstOrDefault() ?? "部分或全部角色编译失败";
                        _state.SetResultStatus(
                            $"八人包导出未完全成功 ({batch.SucceededCount}/8): {err}",
                            isError: true);
                        RefreshTelemetryAndStatus();

                        string detail = string.Join(Environment.NewLine, batch.Errors.Take(8).Select(e => $"  • {e}"));
                        MessageBox.Show(
                            this,
                            $"八人包导出完成 {batch.SucceededCount}/8，存在以下错误：\n\n{detail}\n\n输出目录：\n{batch.OutputDirectory}",
                            "Manikin 八人包导出提示",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    }
                });
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    _state.SetResultStatus($"八人包导出出错: {ex.Message}", isError: true);
                    RefreshTelemetryAndStatus();
                });
            }
        });
    }

    private void StartLoadCompiledVpk(string vpkPath)
    {
        if (_isBusy || string.IsNullOrWhiteSpace(vpkPath) || !File.Exists(vpkPath))
            return;

        string fileName = Path.GetFileName(vpkPath);
        _state.SetBusy(true, "加载 VPK", 25, $"正在解析实机 VPK ({fileName}) 的 .mdl / .vvd / .vtx / .vtf / .vmt...");
        RefreshTelemetryAndStatus();

        _ = Task.Run(() =>
        {
            try
            {
                Dispatcher.Invoke(() =>
                {
                    _state.LoadCompiledVpk(vpkPath);
                    SyncControlsFromState();
                    _partsView.Refresh();
                    RefreshTelemetryAndStatus();
                    _viewportHost?.RequestRender();
                });
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    _state.SetResultStatus($"加载 VPK 失败: {ex.Message}", isError: true);
                    RefreshTelemetryAndStatus();
                });
            }
        });
    }

    private void OpenVpkBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var dlg = new OpenFileDialog
        {
            Title = "打开已编译的 L4D2 幸存者 .vpk（实机真 MDL 预览）",
            Filter = "L4D2 角色包 (*.vpk)|*.vpk|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FileName))
        {
            StartLoadCompiledVpk(dlg.FileName);
        }
    }

    private void AnimInspectorToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _isAnimInspectorOpen = !_isAnimInspectorOpen;
        UpdateCameraPresetButtons();
    }

    private void AutoEquipWeaponCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressAnimUiEvents) return;
        _state.AutoEquipRecommendedWeapon = AutoEquipWeaponCheckBox.IsChecked == true;
        _state.RefreshActivePose();
        _viewportHost?.RequestRender();
    }

    private void CuratedPresetPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceInspectionPreset preset }) return;
        _state.SelectCuratedPreset(preset);
        SyncFidelityAndAnimInspectorUi();
        UpdatePlaybackControls();
        _viewportHost?.RequestRender();
    }

    private void PlaybackSpeedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.CommandParameter is not string raw) return;
        if (float.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float spd))
        {
            _state.SetPlaybackSpeed(spd);
            SyncFidelityAndAnimInspectorUi();
        }
    }

    private void FrameScrubberSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressAnimUiEvents || _suppressUiEvents) return;
        _state.SetCurrentFrame((float)FrameScrubberSlider.Value);
        FrameReadoutText.Text = _state.FrameReadoutText;
        UpdatePlaybackControls();
        _viewportHost?.RequestRender();
    }

    private void PoseParamSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressAnimUiEvents || _suppressUiEvents) return;
        float yaw = (float)MoveYawSlider.Value;
        float pitch = (float)BodyPitchSlider.Value;
        _state.SetPoseParams(yaw, pitch, 0f);
        MoveYawValueText.Text = $"{_state.MoveYawDeg:+0;-0;0}°";
        BodyPitchValueText.Text = $"{_state.BodyPitchDeg:+0;-0;0}°";
        _viewportHost?.RequestRender();
    }

    private void ResetPoseParamsBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.ResetPoseParams();
        SyncFidelityAndAnimInspectorUi();
        _viewportHost?.RequestRender();
    }

    private void SequenceSearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressAnimUiEvents) return;
        SequenceSearchHintText.Visibility = string.IsNullOrEmpty(SequenceSearchTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _state.SequenceSearchQuery = SequenceSearchTextBox.Text;
        AnimCatalogTitleText.Text = _state.AnimationCatalogHeaderText;
    }

    private void SequenceCategoryChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string category }) return;
        _state.SelectedSequenceCategory = category;
        AnimCatalogTitleText.Text = _state.AnimationCatalogHeaderText;
    }

    private void SequenceListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressAnimUiEvents || _suppressUiEvents) return;
        if (SequenceListBox.SelectedItem is SourceAnimationSequenceEntry entry)
        {
            _state.SelectSequence(entry, autoPlay: true);
            SyncFidelityAndAnimInspectorUi();
            UpdatePlaybackControls();
            _viewportHost?.RequestRender();
        }
    }

    private void PreviewExpressionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || PreviewExpressionComboBox.SelectedItem is not ExpressionChoice choice) return;
        _state.SetExpressionPreset(choice.Preset);
        _viewportHost?.RequestRender();
    }

    private void AttachmentsToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.SetShowHolsteredAttachments(!_state.ShowHolsteredAttachments);
        AttachmentsToggleBtn.Tag = _state.ShowHolsteredAttachments ? "Active" : null;
        _viewportHost?.RequestRender();
    }

    private void Preview1PWeaponComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || Preview1PWeaponComboBox.SelectedItem is not ViewmodelWeaponChoice choice) return;
        _state.SetFirstPersonWeapon(choice.Kind);
        UpdatePlaybackControls();
        _viewportHost?.RequestRender();
    }

    private void Preview1PActionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || Preview1PActionComboBox.SelectedItem is not ViewmodelActionChoice choice) return;
        _state.SetFirstPersonAction(choice.Kind);
        UpdatePlaybackControls();
        _viewportHost?.RequestRender();
    }

    private void PlaybackToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.TogglePlayback();
        UpdatePlaybackControls();
        _viewportHost?.RequestRender();
    }

    private void Game1PCameraToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.SetUseGame1PCamera(!_state.UseGame1PCamera);
        UpdateCameraPresetButtons();
        _viewportHost?.RequestRender();
    }

    private void PreviewLightingComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || PreviewLightingComboBox.SelectedItem is not LightingChoice choice) return;
        _state.SetPreviewLighting(choice.Mode);
        _viewportHost?.RequestRender();
    }

    private void DebugOverlaysToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.ShowDebugOverlays = !_state.ShowDebugOverlays;
        DebugOverlaysToggleBtn.Tag = _state.ShowDebugOverlays ? "Active" : null;
        _viewportHost?.RequestRender();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            StartLoadFile(files[0]);
            e.Handled = true;
        }
    }

    private void OpenModelButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "打开 Manikin 编译包",
            Filter = "Manikin 编译包 (*.manikin;*.zip)|*.manikin;*.zip|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) == true)
        {
            StartLoadFile(dlg.FileName);
        }
    }

    private string? ResolveConfiguredUnityProjectPath()
    {
        if (!string.IsNullOrWhiteSpace(_state.SourceUnityProjectPath) &&
            UnityAutoBakeService.IsUnityProjectDirectory(_state.SourceUnityProjectPath))
            return _state.SourceUnityProjectPath;
        if (!string.IsNullOrWhiteSpace(_state.Profile.LastUnityProjectPath) &&
            UnityAutoBakeService.IsUnityProjectDirectory(_state.Profile.LastUnityProjectPath))
            return _state.Profile.LastUnityProjectPath;
        return null;
    }

    private async void OpenUnityEditorButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        string? projectPath = ResolveConfiguredUnityProjectPath();
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            _state.SetResultStatus("请先选择有效的 Unity 工程目录后再打开编辑器", isError: true);
            RefreshTelemetryAndStatus();
            return;
        }

        OpenUnityEditorButton.IsEnabled = false;
        _state.SetResultStatus("正在释放后台烘焙进程并启动 Unity 编辑器...", isError: false, isSuccess: false);
        RefreshTelemetryAndStatus();

        try
        {
            var result = await Task.Run(() => UnityAutoBakeService.OpenUnityEditorInProject(projectPath));
            string msg = result.AlreadyOpen
                ? "Unity 编辑器已打开当前工程，已置顶窗口（支持 1-2s 联动秒导）"
                : $"已启动 Unity 编辑器（{Path.GetFileName(result.ProjectRoot)}），就绪后支持 1-2s 联动秒导";
            _state.SetResultStatus(msg, isError: false, isSuccess: true);
        }
        catch (Exception ex)
        {
            _state.SetResultStatus($"打开 Unity 编辑器失败: {ex.Message}", isError: true);
            MessageBox.Show(this, ex.Message, "打开 Unity 编辑器失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            RefreshTelemetryAndStatus();
        }
    }

    private void OpenProjectButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择 Unity 工程根目录或 Assets 文件夹（自动执行 VRCSDK 角色预处理）"
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            StartLoadFile(dlg.FolderName);
        }
    }

    private void BrowseOutputDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择 VPK 输出目录",
            InitialDirectory = Directory.Exists(_state.OutputDirectory) ? _state.OutputDirectory : Environment.CurrentDirectory
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _state.OutputDirectory = dlg.FolderName;
            OutputDirTextBox.Text = dlg.FolderName;
            _state.PersistProfileSafe();
        }
    }

    private void PresetFullBody_Click(object sender, RoutedEventArgs e)
    {
        _state.ApplyCameraPreset(CameraPreset.FullBody);
        UpdateCameraPresetButtons();
        _viewportHost?.RequestRender();
    }

    private void PresetFace_Click(object sender, RoutedEventArgs e)
    {
        _state.ApplyCameraPreset(CameraPreset.FaceShoulders);
        UpdateCameraPresetButtons();
        _viewportHost?.RequestRender();
    }

    private void PresetArms_Click(object sender, RoutedEventArgs e)
    {
        _state.ApplyCameraPreset(CameraPreset.FirstPersonArms);
        UpdateCameraPresetButtons();
        _viewportHost?.RequestRender();
    }

    private void ResetCamera_Click(object sender, RoutedEventArgs e)
    {
        _state.ApplyCameraPreset(_state.ActivePreset);
        _viewportHost?.RequestRender();
    }

    private void SurvivorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _isBusy) return;
        if (SurvivorComboBox.SelectedItem is SurvivorChoice choice && _state.Options.TargetSurvivor != choice.Kind)
        {
            SwitchActiveSurvivor(choice.Kind);
        }
    }

    private void PresetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPresetSelectionChange || _suppressUiEvents || _isBusy)
            return;

        if (PresetComboBox.SelectedItem is NamedPresetUiRow row &&
            !string.Equals(row.Id, _state.ActiveRosterPreset.Id, StringComparison.OrdinalIgnoreCase))
        {
            CancelInlinePresetRename();
            if (_state.SelectRosterPreset(row.Id))
            {
                _state.SetResultStatus($"已切换到角色方案「{_state.ActivePresetName}」（{_state.BoundRosterCount}/8 已存）", isError: false);
                RefreshTelemetryAndStatus();
            }
        }
    }

    private void NewPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        CancelInlinePresetRename();
        var created = _state.CreateRosterPreset();
        _state.SetResultStatus($"已新建角色方案「{created.Name}」", isError: false);
        RefreshTelemetryAndStatus();
    }

    private void RenamePresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (_isRenamingPreset)
        {
            CommitInlinePresetRename();
            return;
        }
        BeginInlinePresetRename();
    }

    internal void BeginInlinePresetRename(string? draftText = null)
    {
        _isRenamingPreset = true;
        PresetRenameTextBox.Text = draftText ?? _state.ActivePresetName;
        PresetComboBox.Visibility = Visibility.Collapsed;
        PresetRenameTextBox.Visibility = Visibility.Visible;
        RenamePresetBtn.Content = "保存";
        if (!_offscreenMode)
        {
            PresetRenameTextBox.Focus();
            PresetRenameTextBox.SelectAll();
        }
    }

    internal void CancelInlinePresetRename()
    {
        if (!_isRenamingPreset) return;
        _isRenamingPreset = false;
        PresetRenameTextBox.Visibility = Visibility.Collapsed;
        PresetComboBox.Visibility = Visibility.Visible;
        RenamePresetBtn.Content = "改名";
    }

    private void CommitInlinePresetRename()
    {
        if (!_isRenamingPreset) return;
        string candidate = PresetRenameTextBox.Text.Trim();
        _isRenamingPreset = false;
        PresetRenameTextBox.Visibility = Visibility.Collapsed;
        PresetComboBox.Visibility = Visibility.Visible;
        RenamePresetBtn.Content = "改名";

        if (!string.IsNullOrEmpty(candidate) &&
            !string.Equals(candidate, _state.ActivePresetName, StringComparison.Ordinal))
        {
            if (_state.RenameActiveRosterPreset(candidate))
            {
                _state.SetResultStatus($"已将当前方案重命名为「{_state.ActivePresetName}」", isError: false);
            }
        }

        RefreshTelemetryAndStatus();
    }

    private void PresetRenameTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitInlinePresetRename();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CancelInlinePresetRename();
            e.Handled = true;
        }
    }

    private void PresetRenameTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_isRenamingPreset)
        {
            CommitInlinePresetRename();
        }
    }

    private void DuplicatePresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        CancelInlinePresetRename();
        var copy = _state.DuplicateActiveRosterPreset();
        _state.SetResultStatus($"已复制方案为「{copy.Name}」（{_state.BoundRosterCount}/8 已存）", isError: false);
        RefreshTelemetryAndStatus();
    }

    private void DeletePresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        CancelInlinePresetRename();
        string oldName = _state.ActivePresetName;
        int prevCount = _state.Profile.Presets.Count;
        var next = _state.DeleteActiveRosterPreset();
        _state.SetResultStatus(
            prevCount <= 1
                ? $"已重置最后一套方案为空白「{next.Name}」"
                : $"已删除方案「{oldName}」，当前切换为「{next.Name}」",
            isError: false);
        RefreshTelemetryAndStatus();
    }

    private void RosterSlot_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (sender is Button { Tag: RosterSlotUiRow slot })
        {
            SwitchActiveSurvivor(slot.Survivor);
        }
    }

    private void RosterSlotUnbind_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_isBusy) return;
        if (sender is Button { Tag: RosterSlotUiRow slot })
        {
            _state.UnbindSurvivorSlot(slot.Survivor);
            _state.SetResultStatus($"已清空方案「{_state.ActivePresetName}」中的 {slot.ShortName} 槽位", isError: false);
            RefreshTelemetryAndStatus();
        }
    }

    private void SaveCurrentSlotBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || !_state.HasModel) return;
        _ = EnsureFreshVguiPortraitPng();
        _state.SaveCurrentWorkbenchToSurvivorSlot(_state.Options.TargetSurvivor);
        _state.SetResultStatus(
            $"已将「{_state.LoadedScene?.Name}」存入 {_state.Options.TargetSurvivor} 槽位（方案「{_state.ActivePresetName}」）",
            isError: false,
            isSuccess: true);
        RefreshTelemetryAndStatus();
    }

    private void ClearRosterBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        _state.ClearAllRosterBindings();
        _state.SetResultStatus($"已清空方案「{_state.ActivePresetName}」的全部槽位", isError: false);
        RefreshTelemetryAndStatus();
    }

    private void SwitchActiveSurvivor(SurvivorKind target)
    {
        // Strictly decoupled: NEVER write temporary workbench state back into the previous survivor's slot.
        _state.Options.TargetSurvivor = target;
        _state.RefreshAnimationCatalog();
        _state.RefreshRosterSlotUi();

        var binding = _state.GetSurvivorBinding(target);
        if (binding is not null && !string.IsNullOrWhiteSpace(binding.SourcePath))
        {
            if (_state.IsCurrentSceneMatchingBinding(binding))
            {
                _state.ApplySavedPresetToCurrentScene(binding.OptionsPreset.Clone());
                _state.SaveWorkspaceMetadataOnly();
                SyncControlsFromState();
                _partsView.Refresh();
                RefreshTelemetryAndStatus();
                _viewportHost?.RequestRender();
                return;
            }

            bool exists = File.Exists(binding.SourcePath) || Directory.Exists(binding.SourcePath);
            if (exists)
            {
                SyncControlsFromState();
                StartBakeAndLoadScene(
                    binding.SourcePath,
                    binding.AvatarEntryId,
                    binding.AvatarDisplayName,
                    isUnityProject: Directory.Exists(binding.SourcePath),
                    isSwitch: _state.HasModel,
                    forceRebake: false,
                    presetToApply: binding.OptionsPreset.Clone());
                return;
            }
        }

        // Unbound slot: keep current temporary workbench model open for preview without polluting any slot
        if (_state.HasModel)
        {
            _state.RebuildPreviewSync();
        }
        _state.SaveWorkspaceMetadataOnly();
        SyncControlsFromState();
        RefreshTelemetryAndStatus();
        _viewportHost?.RequestRender();
    }

    private void ModTitleTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _state.Options.AddonTitle = ModTitleTextBox.Text;
        RefreshTelemetryAndStatus();
    }

    private void PartFilterTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        PartFilterHintText.Visibility = string.IsNullOrEmpty(PartFilterTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _partsView.Refresh();
    }

    private void AllAlwaysVisible_Click(object sender, RoutedEventArgs e)
    {
        _state.SetAllPartsAlwaysVisible();
        RefreshTelemetryAndStatus();
        _viewportHost?.RequestRender();
    }

    private void PartModeAlways_Click(object sender, RoutedEventArgs e) => ApplyPartModeFromSender(sender, PartExportMode.AlwaysVisible);
    private void PartModeHidden_Click(object sender, RoutedEventArgs e) => ApplyPartModeFromSender(sender, PartExportMode.Hidden);
    private void PartModeL4n_Click(object sender, RoutedEventArgs e) => ApplyPartModeFromSender(sender, PartExportMode.BodygroupToggle);

    private void PartFirstPersonToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (sender is Button { Tag: PartUiRow row })
        {
            _state.TogglePartFirstPersonArms(row);
            if (_state.ActivePreset == CameraPreset.FirstPersonArms)
            {
                _state.ApplyCameraPreset(CameraPreset.FirstPersonArms);
            }
            RefreshTelemetryAndStatus();
            _viewportHost?.RequestRender();
        }
    }

    private void PhysBoneChainCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (sender is CheckBox { Tag: PhysBoneChainUiRow row } cb)
        {
            _state.SetPhysBoneChainEnabled(row, cb.IsChecked == true);
            UpdateJiggleSliderEnabledState();
            RefreshTelemetryAndStatus();
            _viewportHost?.RequestRender();
        }
    }

    private void PhysBoneAllOn_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _state.SetAllPhysBoneChains(true);
        UpdateJiggleSliderEnabledState();
        RefreshTelemetryAndStatus();
        _viewportHost?.RequestRender();
    }

    private void PhysBoneResetDefault_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _state.ResetPhysBoneChainsToDefault();
        UpdateJiggleSliderEnabledState();
        RefreshTelemetryAndStatus();
        _viewportHost?.RequestRender();
    }

    private void PhysBoneAllOff_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _state.SetAllPhysBoneChains(false);
        UpdateJiggleSliderEnabledState();
        RefreshTelemetryAndStatus();
        _viewportHost?.RequestRender();
    }

    private void PartBodygroupGroup_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (sender is TextBox { Tag: PartUiRow row } tb)
        {
            if (_state.SetPartBodygroupGroup(row, tb.Text))
            {
                RefreshTelemetryAndStatus();
                _viewportHost?.RequestRender();
            }
        }
    }

    private void PartBodygroupOption_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (sender is ComboBox { Tag: PartUiRow row, SelectedValue: int optIdx })
        {
            if (_state.SetPartBodygroupOption(row, optIdx))
            {
                RefreshTelemetryAndStatus();
                _viewportHost?.RequestRender();
            }
        }
    }

    private void PartBodygroupIncludeBlank_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (sender is CheckBox { Tag: PartUiRow row } cb && !string.IsNullOrWhiteSpace(row.BodygroupGroup))
        {
            _state.SetBodygroupGroupIncludeBlank(row.BodygroupGroup, cb.IsChecked == true);
            RefreshTelemetryAndStatus();
            _viewportHost?.RequestRender();
        }
    }

    private void ApplyPartModeFromSender(object sender, PartExportMode mode)
    {
        if (sender is Button { Tag: PartUiRow row })
        {
            _state.SetPartMode(row, mode);
            RefreshTelemetryAndStatus();
            _viewportHost?.RequestRender();
        }
    }

    private void ResetTuning_Click(object sender, RoutedEventArgs e)
    {
        _state.ResetTuningDefaults();
        SyncControlsFromState();
        RefreshTelemetryAndStatus();
        _viewportHost?.RequestRender();
    }

    private void GeometrySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        _state.Options.HeightScale = (float)HeightScaleSlider.Value;
        _state.Options.GroundOffsetInches = (float)GroundOffsetSlider.Value;
        _state.Options.ArmFoldAngleDeg = (float)ArmFoldSlider.Value;
        _state.WeaponHandForwardOffset = (float)WeaponOffsetSlider.Value;
        UpdateSliderReadouts();

        if (_state.HasModel)
        {
            _sliderDebounceTimer.Stop();
            _sliderDebounceTimer.Start();
        }
    }

    private void SliderDebounceTimer_Tick(object? sender, EventArgs e)
    {
        _sliderDebounceTimer.Stop();
        if (_state.HasModel)
        {
            _state.RebuildPreviewSync();
            RefreshTelemetryAndStatus();
            _viewportHost?.RequestRender();
        }
    }

    private void JiggleToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _state.Options.EnableJiggleBones = EnableJiggleCheckBox.IsChecked == true;
        UpdateJiggleSliderEnabledState();
        if (_state.HasModel)
        {
            _state.RebuildPreviewSync();
        }
        RefreshTelemetryAndStatus();
        _viewportHost?.RequestRender();
    }

    private void JiggleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        _state.Options.JiggleConeAngleDeg = (float)JiggleConeSlider.Value;
        _state.Options.JiggleStiffness = (float)JiggleStiffnessSlider.Value;
        _state.Options.JiggleDamping = (float)JiggleDampingSlider.Value;
        UpdateSliderReadouts();
        RefreshTelemetryAndStatus();
        _viewportHost?.RequestRender();
    }

    private void MatchReferenceHeightCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _state.Options.MatchReferenceHeight = MatchReferenceHeightCheckBox.IsChecked == true;
        UniformMedianHeightCheckBox.IsEnabled = !_isBusy && _state.Options.MatchReferenceHeight;
        if (_state.HasModel)
        {
            _state.RebuildPreviewSync();
        }
        RefreshTelemetryAndStatus();
        _viewportHost?.RequestRender();
    }

    private void UniformMedianHeightCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _state.Options.UniformMedianSurvivorHeight = UniformMedianHeightCheckBox.IsChecked == true;
        if (_state.HasModel)
        {
            _state.RebuildPreviewSync();
        }
        RefreshTelemetryAndStatus();
        _viewportHost?.RequestRender();
    }

    private void PipelineCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        bool prevProportion = _state.Options.EnableProportionTrick;
        bool prevUnlit = _state.Options.UnlitSelfIllum;
        bool prevLightwarp = _state.Options.EnableAnimeLightwarp;
        bool prevAlphaTest = _state.Options.EnableAlphaTestCutout;
        bool prevOutline = _state.Options.EnableOutline;
        bool prevFirstPersonArms = _state.Options.GenerateFirstPersonArms;

        _state.Options.EnableProportionTrick = ProportionTrickCheckBox.IsChecked == true;
        _state.Options.UnlitSelfIllum = UnlitSelfIllumCheckBox.IsChecked == true;
        _state.Options.EnableAnimeLightwarp = AnimeLightwarpCheckBox.IsChecked == true;
        AnimeLightwarpCheckBox.IsEnabled = !_state.Options.UnlitSelfIllum;
        _state.Options.EnableAlphaTestCutout = AlphaTestCheckBox.IsChecked == true;
        _state.Options.EnableOutline = OutlineCheckBox.IsChecked == true;
        _state.Options.GenerateFirstPersonArms = FirstPersonArmsCheckBox.IsChecked == true;
        _state.Options.GenerateVguiIcons = VguiIconsCheckBox.IsChecked == true;
        _state.AutoUseNekoMdl = AutoNekoMdlCheckBox.IsChecked == true;

        bool armsChanged = prevFirstPersonArms != _state.Options.GenerateFirstPersonArms;
        bool proportionChanged = prevProportion != _state.Options.EnableProportionTrick;
        bool visualChanged =
            prevUnlit != _state.Options.UnlitSelfIllum ||
            prevLightwarp != _state.Options.EnableAnimeLightwarp ||
            prevAlphaTest != _state.Options.EnableAlphaTestCutout ||
            prevOutline != _state.Options.EnableOutline;

        if (_state.HasModel)
        {
            if (armsChanged)
            {
                _state.RebuildPreviewSync();
                if (_state.ActivePreset == CameraPreset.FirstPersonArms)
                {
                    _state.ApplyCameraPreset(CameraPreset.FirstPersonArms);
                }
            }
            else if (proportionChanged)
            {
                _state.RefreshActivePose();
                _state.NotifyVisualOptionChanged();
            }
            else if (visualChanged)
            {
                _state.NotifyVisualOptionChanged();
            }
        }

        RefreshTelemetryAndStatus();
        _viewportHost?.RequestRender();
    }

    private void GenerateVpk_Click(object sender, RoutedEventArgs e) => StartCompile(installToAddons: false);

    private void GenerateEightPack_Click(object sender, RoutedEventArgs e) => StartCompileEightPack();

    private void InstallAddons_Click(object sender, RoutedEventArgs e) => StartCompile(installToAddons: true);

    private void GenerateRosterBatch_Click(object sender, RoutedEventArgs e) => StartCompileRosterBatch(installToAddons: false);

    private void InstallRosterAddons_Click(object sender, RoutedEventArgs e) => StartCompileRosterBatch(installToAddons: true);

    private void StartCompileRosterBatch(bool installToAddons)
    {
        if (_isBusy)
            return;

        // Guard against silent loss of right-panel edits (e.g. L4N switches or 1P toggles) on a model already bound in the active preset
        var unsavedSlots = _state.FindUnsavedBoundSlotsForCurrentScene();
        if (unsavedSlots.Count > 0)
        {
            string slotList = string.Join("、", unsavedSlots.Select(s => s.ToString()));
            var choice = MessageBox.Show(
                this,
                $"当前模型在右侧面板有尚未存入槽位（{slotList}）的修改（如 L4N 开关或 1P 部件）。\n\n" +
                "点「是」先将最新修改存入对应槽位并批量导出；\n" +
                "点「否」仅按之前已存的旧配置导出；\n" +
                "点「取消」返回检查。",
                "发现未存入槽位的修改",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (choice == MessageBoxResult.Cancel)
                return;

            if (choice == MessageBoxResult.Yes)
            {
                _ = EnsureFreshVguiPortraitPng();
                foreach (var dirtySlot in unsavedSlots)
                {
                    _state.SaveCurrentWorkbenchToSurvivorSlot(dirtySlot, saveToDisk: true);
                }
                _state.RefreshRosterSlotUi();
                RefreshTelemetryAndStatus();
            }
        }

        // Strictly read from active named preset; never overwrite any slot from temporary workbench
        byte[]? activePortrait = _state.HasUnsavedChangesForActiveSlot ? null : EnsureFreshVguiPortraitPng();
        string presetName = _state.ActivePresetName;

        var bindings = _state.GetOrderedRosterBindings();
        if (bindings.Count == 0)
        {
            _state.SetResultStatus($"当前方案「{presetName}」尚未存入任何幸存者角色，请先点击「存入槽位」保存至少 1 个角色", isError: true);
            RefreshTelemetryAndStatus();
            return;
        }

        string outDir = string.IsNullOrWhiteSpace(_state.OutputDirectory)
            ? Environment.CurrentDirectory
            : _state.OutputDirectory;
        if (!installToAddons)
            Directory.CreateDirectory(outDir);

        var activeSceneRef = _state.LoadedScene;
        string? activeSourcePath = _state.LoadedFilePath;
        string? activeEntryId = _state.SelectedEntry?.Id ?? _state.LoadedScene?.SelectedEntryId;
        var baseCompilerChoice = _state.Options.PreferredCompiler;
        string? customL4d2 = _state.Options.CustomL4d2RootPath;
        string? customNeko = _state.Options.CustomNekoMdlPath;

        _state.SetBusy(true, "阵容批量", 2, $"正在准备 {bindings.Count} 个已绑角色的场景与参数...");
        RefreshTelemetryAndStatus();

        _ = Task.Run(async () =>
        {
            try
            {
                var items = new List<RosterCompileItem>(bindings.Count);
                var sceneCache = new Dictionary<string, AvatarScene>(StringComparer.OrdinalIgnoreCase);
                if (activeSceneRef is not null && !string.IsNullOrWhiteSpace(activeSourcePath))
                {
                    sceneCache[WorkspaceProfile.MakeAvatarKey(activeSourcePath, activeEntryId)] = activeSceneRef;
                }

                for (int i = 0; i < bindings.Count; i++)
                {
                    var b = bindings[i];
                    string key = WorkspaceProfile.MakeAvatarKey(b.SourcePath, b.AvatarEntryId);
                    if (!sceneCache.TryGetValue(key, out var scene))
                    {
                        int prepPct = Math.Clamp(2 + (int)Math.Round(i * 15.0 / bindings.Count), 2, 18);
                        _state.SetBusy(true, "加载阵容", prepPct, $"正在加载 [{i + 1}/{bindings.Count}] {b.Survivor}: {b.AvatarDisplayName}...");
                        Dispatcher.Invoke(RefreshTelemetryAndStatus);
                        scene = _state.Converter.LoadScene(b.SourcePath, b.AvatarEntryId);
                        sceneCache[key] = scene;
                    }

                    byte[]? portraitBytes = null;
                    if (activeSceneRef is not null && ReferenceEquals(scene, activeSceneRef) && activePortrait is { Length: > 0 })
                    {
                        portraitBytes = activePortrait;
                    }
                    else if (!string.IsNullOrWhiteSpace(b.CachedPortraitPath) && File.Exists(b.CachedPortraitPath))
                    {
                        try { portraitBytes = File.ReadAllBytes(b.CachedPortraitPath); } catch { }
                    }

                    byte[]? incapBytes = null;
                    if (!string.IsNullOrWhiteSpace(b.CachedIncapPortraitPath) && File.Exists(b.CachedIncapPortraitPath))
                    {
                        try { incapBytes = File.ReadAllBytes(b.CachedIncapPortraitPath); } catch { }
                    }

                    var opts = b.OptionsPreset.ToConvertOptions(b.Survivor, portraitBytes, incapBytes);
                    opts.PreferredCompiler = baseCompilerChoice;
                    opts.CustomL4d2RootPath = customL4d2;
                    opts.CustomNekoMdlPath = customNeko;
                    if (string.IsNullOrWhiteSpace(opts.AddonTitle))
                        opts.AddonTitle = !string.IsNullOrWhiteSpace(b.AvatarDisplayName) ? b.AvatarDisplayName : scene.Name;

                    items.Add(new RosterCompileItem
                    {
                        Survivor = b.Survivor,
                        Scene = scene,
                        Options = opts,
                        DisplayName = b.AvatarDisplayName
                    });
                }

                var progress = new Progress<ConversionProgress>(p =>
                {
                    int mapped = 18 + (int)Math.Round(p.Percent * 0.82);
                    _state.SetBusy(true, p.Stage, Math.Clamp(mapped, 18, 99), p.Message);
                    Dispatcher.Invoke(RefreshTelemetryAndStatus);
                });

                var batch = await _state.Converter.ConvertRosterBindingsToVpksAsync(
                    items, outDir, installToAddons: installToAddons, progress: progress);

                Dispatcher.Invoke(() =>
                {
                    if (batch.AllSucceeded)
                    {
                        string actionLabel = installToAddons ? $"已将方案「{presetName}」批量装入 L4D2 addons" : $"已批量导出方案「{presetName}」";
                        _state.SetResultStatus(
                            $"{actionLabel} ({batch.SucceededCount}/{items.Count} 个 .vpk): {batch.OutputDirectory}",
                            isError: false,
                            isSuccess: true);
                        RefreshTelemetryAndStatus();

                        if (!installToAddons)
                        {
                            string fileList = string.Join(Environment.NewLine,
                                batch.Reports.Select(r => $"  • {Path.GetFileName(r.OutputVpkPath)}"));
                            var openResult = MessageBox.Show(
                                this,
                                $"已成功批量导出方案「{presetName}」的 {batch.SucceededCount} 个角色 VPK：\n\n{fileList}\n\n输出目录：\n{batch.OutputDirectory}\n\n是否立即打开输出文件夹？",
                                "Manikin 方案批量导出完成",
                                MessageBoxButton.YesNo,
                                MessageBoxImage.Information);
                            if (openResult == MessageBoxResult.Yes)
                            {
                                Process.Start(new ProcessStartInfo
                                {
                                    FileName = batch.OutputDirectory,
                                    UseShellExecute = true
                                });
                            }
                        }
                    }
                    else
                    {
                        string err = batch.Errors.FirstOrDefault() ?? "部分角色编译失败";
                        _state.SetResultStatus(
                            $"阵容批量导出未完全成功 ({batch.SucceededCount}/{items.Count}): {err}",
                            isError: true);
                        RefreshTelemetryAndStatus();
                    }
                });
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    _state.SetResultStatus($"阵容批量导出出错: {ex.Message}", isError: true);
                    RefreshTelemetryAndStatus();
                });
            }
        });
    }
}
