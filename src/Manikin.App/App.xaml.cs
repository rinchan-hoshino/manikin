using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.SourceEngine;
using Manikin.Core.Updater;

namespace Manikin.App;

public partial class App : Application
{
    private const int AttachParentProcess = -1;
    private AppAutoUpdater? _autoUpdater;

    static App()
    {
        FrameworkElement.LanguageProperty.OverrideMetadata(
            typeof(FrameworkElement),
            new FrameworkPropertyMetadata(System.Windows.Markup.XmlLanguage.GetLanguage("zh-CN")));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int dwProcessId);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string? printUpdateConfigOutPath = null;
        string? verifyOutDir = null;
        string? verifyDiagBundlePath = null;
        string? verifyDiagOutDir = null;
        string? verifyDiagAltBundlePath = null;
        string? verifyV14VpkPath = null;
        string? verifyV14L4d2Dir = null;
        string? verifyV14OutDir = null;
        string? verifyV15BundlePath = null;
        string? verifyV15L4d2Dir = null;
        string? verifyV15OutDir = null;
        string? verifyV151BundlePath = null;
        string? verifyV151L4d2Dir = null;
        string? verifyV151OutDir = null;
        string? inputModelPath = null;
        string? entryId = null;
        string? l4d2AssetsRoot = null;
        var enableParts = new List<string>();

        string[] args = e.Args;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("--print-update-config", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                printUpdateConfigOutPath = args[++i];
            }
            else if (a.Equals("--verify-v151", StringComparison.OrdinalIgnoreCase) && i + 3 < args.Length)
            {
                verifyV151BundlePath = args[++i];
                verifyV151L4d2Dir = args[++i];
                verifyV151OutDir = args[++i];
            }
            else if (a.Equals("--verify-v15", StringComparison.OrdinalIgnoreCase) && i + 3 < args.Length)
            {
                verifyV15BundlePath = args[++i];
                verifyV15L4d2Dir = args[++i];
                verifyV15OutDir = args[++i];
            }
            else if (a.Equals("--verify-v14", StringComparison.OrdinalIgnoreCase) && i + 3 < args.Length)
            {
                verifyV14VpkPath = args[++i];
                verifyV14L4d2Dir = args[++i];
                verifyV14OutDir = args[++i];
            }
            else if (a.Equals("--verify-diag", StringComparison.OrdinalIgnoreCase) && i + 2 < args.Length)
            {
                verifyDiagBundlePath = args[++i];
                verifyDiagOutDir = args[++i];
            }
            else if (a.Equals("--verify-ui", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                verifyOutDir = args[++i];
                if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                {
                    inputModelPath = args[++i];
                }
            }
            else if ((a.Equals("--input", StringComparison.OrdinalIgnoreCase) || a.Equals("-i", StringComparison.OrdinalIgnoreCase)) && i + 1 < args.Length)
            {
                inputModelPath = args[++i];
            }
            else if ((a.Equals("--entry", StringComparison.OrdinalIgnoreCase) || a.Equals("-e", StringComparison.OrdinalIgnoreCase)) && i + 1 < args.Length)
            {
                entryId = args[++i];
            }
            else if (a.Equals("--alt-bundle", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                verifyDiagAltBundlePath = args[++i];
            }
            else if (a.Equals("--l4d2-assets", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                l4d2AssetsRoot = args[++i];
            }
            else if (a.Equals("--enable-part", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                enableParts.Add(args[++i]);
            }
            else if (!a.StartsWith('-') && (File.Exists(a) || Directory.Exists(a)) && inputModelPath is null)
            {
                inputModelPath = a;
            }
        }

        if (!string.IsNullOrWhiteSpace(printUpdateConfigOutPath))
        {
            int code = RunSilentPrintUpdateConfig(printUpdateConfigOutPath);
            Shutdown(code);
            return;
        }

        if (!string.IsNullOrWhiteSpace(verifyV151BundlePath) &&
            !string.IsNullOrWhiteSpace(verifyV151L4d2Dir) &&
            !string.IsNullOrWhiteSpace(verifyV151OutDir))
        {
            if (!Console.IsOutputRedirected) AttachConsole(AttachParentProcess);
            int code = RunSilentVerifyV151(verifyV151BundlePath, verifyV151L4d2Dir, verifyV151OutDir);
            Shutdown(code);
            return;
        }

        if (!string.IsNullOrWhiteSpace(verifyV15BundlePath) &&
            !string.IsNullOrWhiteSpace(verifyV15L4d2Dir) &&
            !string.IsNullOrWhiteSpace(verifyV15OutDir))
        {
            if (!Console.IsOutputRedirected) AttachConsole(AttachParentProcess);
            int code = RunSilentVerifyV15(verifyV15BundlePath, verifyV15L4d2Dir, verifyV15OutDir);
            Shutdown(code);
            return;
        }

        if (!string.IsNullOrWhiteSpace(verifyV14VpkPath) &&
            !string.IsNullOrWhiteSpace(verifyV14L4d2Dir) &&
            !string.IsNullOrWhiteSpace(verifyV14OutDir))
        {
            if (!Console.IsOutputRedirected) AttachConsole(AttachParentProcess);
            int code = RunSilentVerifyV14(verifyV14VpkPath, verifyV14L4d2Dir, verifyV14OutDir, inputModelPath);
            Shutdown(code);
            return;
        }

        if (!string.IsNullOrWhiteSpace(verifyDiagBundlePath) && !string.IsNullOrWhiteSpace(verifyDiagOutDir))
        {
            if (!Console.IsOutputRedirected) AttachConsole(AttachParentProcess);
            int code = RunSilentDiagnosticGrid(verifyDiagBundlePath, verifyDiagOutDir, l4d2AssetsRoot, verifyDiagAltBundlePath);
            Environment.Exit(code);
            return;
        }

        if (!string.IsNullOrWhiteSpace(verifyOutDir))
        {
            if (!Console.IsOutputRedirected) AttachConsole(AttachParentProcess);
            int code = RunSilentOffscreenVerify(verifyOutDir, inputModelPath, entryId, l4d2AssetsRoot, enableParts);
            Shutdown(code);
            return;
        }

        var state = new WorkbenchState();
        _autoUpdater = new AppAutoUpdater();
        var window = new MainWindow(state, offscreenMode: false, initialModelPath: inputModelPath, initialEntryId: entryId, autoUpdater: _autoUpdater);
        MainWindow = window;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        window.Show();
        _autoUpdater.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        UnityAutoBakeService.ShutdownResidentWorker();
        _autoUpdater?.TryApplySilentlyOnExit();
        _autoUpdater?.Dispose();
        _autoUpdater = null;
        base.OnExit(e);
    }

    private static int RunSilentPrintUpdateConfig(string outJsonPath)
    {
        try
        {
            string fullPath = Path.GetFullPath(outJsonPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var payload = new
            {
                version = ManikinUpdaterCore.GetCurrentAppVersion(typeof(App).Assembly),
                feedUrl = ManikinUpdaterCore.ResolveReleaseApiUrl(),
                allowedOrigins = ManikinUpdaterCore.ResolveAllowedDownloadOrigins()
            };
            string json = System.Text.Json.JsonSerializer.Serialize(
                payload,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(fullPath, json, new System.Text.UTF8Encoding(false));
            return 0;
        }
        catch (Exception ex)
        {
            if (!Console.IsOutputRedirected) AttachConsole(AttachParentProcess);
            Console.Error.WriteLine($"[print-update-config] failed: {ex}");
            return 1;
        }
    }

    /// <summary>
    /// Zero-window, zero-focus-theft WPF + D3D11 offscreen verification harness.
    /// Captures 1440x900 main view, 1200x760 scrolled parts view, empty state, and VGUI portrait.
    /// </summary>
    private static int RunSilentOffscreenVerify(
        string outputDir,
        string? sampleModelPath,
        string? entryId = null,
        string? l4d2AssetsRoot = null,
        IReadOnlyList<string>? enableParts = null)
    {
        try
        {
            Directory.CreateDirectory(outputDir);
            string isolatedProfilePath = Path.Combine(outputDir, ".verify-ui-profile.json");
            if (File.Exists(isolatedProfilePath))
                File.Delete(isolatedProfilePath);

            // Synthetic isolated addons/ fixture so --verify-ui never scans or leaks personal local VPK filenames
            string demoAddonsDir = Path.Combine(outputDir, ".verify-demo-addons");
            if (Directory.Exists(demoAddonsDir))
                Directory.Delete(demoAddonsDir, recursive: true);
            Directory.CreateDirectory(demoAddonsDir);
            string demoVpkStage = Path.Combine(outputDir, ".verify-demo-vpk-stage");
            if (Directory.Exists(demoVpkStage))
                Directory.Delete(demoVpkStage, recursive: true);
            string demoModelDir = Path.Combine(demoVpkStage, "models", "survivors");
            Directory.CreateDirectory(demoModelDir);
            File.WriteAllBytes(Path.Combine(demoModelDir, "survivor_teenangst.mdl"), "IDST\0\0\0\0"u8.ToArray());
            Manikin.Core.Formats.VpkWriter.WriteFromDirectory(
                demoVpkStage,
                Path.Combine(demoAddonsDir, "SampleConflict_Zoey.vpk"));
            Directory.Delete(demoVpkStage, recursive: true);

            var state = new WorkbenchState(profilePathOverride: isolatedProfilePath)
            {
                ExternalL4d2ModelsRoot = l4d2AssetsRoot,
                L4d2AddonsDirOverride = demoAddonsDir
            };
            using var d3dSession = new OffscreenD3D11Session();
            var window = new MainWindow(state, offscreenMode: true);

            // 1. Empty state (1440x900)
            byte[] emptyPng = window.CaptureOffscreenPng(1440, 900, d3dSession);
            string emptyPath = Path.Combine(outputDir, "manikin-wpf-empty-1440x900.png");
            File.WriteAllBytes(emptyPath, emptyPng);
            Console.WriteLine($"[verify-ui] wrote {emptyPath}");

            // 2. Load real sample model or Unity project directory if provided, otherwise synthesize a multi-part humanoid test avatar
            if (!string.IsNullOrWhiteSpace(sampleModelPath) && (File.Exists(sampleModelPath) || Directory.Exists(sampleModelPath)))
            {
                state.LoadFromFile(sampleModelPath, entryId);
                Console.WriteLine(
                    $"[verify-ui] loaded scene='{state.LoadedScene?.Name}' entry='{state.SelectedEntry?.DisplayName ?? "(none)"}' " +
                    $"entries={state.AvailableEntries.Count} parts={state.Parts.Count} visibleTris={state.VisibleTriangleCount}");
                if (enableParts is { Count: > 0 })
                {
                    foreach (string sub in enableParts)
                    {
                        foreach (var row in state.Parts)
                        {
                            if (row.Name.Contains(sub, StringComparison.OrdinalIgnoreCase))
                            {
                                state.SetPartMode(row, PartExportMode.AlwaysVisible);
                                Console.WriteLine($"[verify-ui] enabled part '{row.Name}' via --enable-part '{sub}'");
                            }
                        }
                    }
                }

                foreach (var row in state.Parts)
                {
                    if (row.Mode == PartExportMode.Hidden) continue;
                    if (row.Name.Contains("Jacket", StringComparison.OrdinalIgnoreCase) ||
                        row.Name.Contains("Animal_Ear", StringComparison.OrdinalIgnoreCase) ||
                        row.Name.Contains("Tail", StringComparison.OrdinalIgnoreCase))
                    {
                        state.SetPartMode(row, PartExportMode.BodygroupToggle);
                    }
                }
            }
            else
            {
                var synth = BuildProceduralVerificationAvatar();
                synth.SourceFormat = "VRCSDK 角色预处理";
                synth.SourcePath = @"SampleProjects/AvatarAlpha";
                synth.SelectedEntryId = "Scene|Assets/AvatarAlpha.unity|SampleAvatar_CasualWear";
                state.LoadSceneSync(synth, synth.SourcePath);

                // Showcase both new L4N workflows in the verification UI capture:
                // 1) Hair_Front (opt 1) + Hair_Back (opt 2) in group "hair" => A/B swap without blank
                // 2) Jacket (opt 1) + Ribbon (opt 1) in group "coat" => merged single-toggle with blank
                // 3) Kemono_Ear (ungrouped) => standalone toggle
                var hairFront = state.Parts.FirstOrDefault(p => p.Name == "Hair_Front");
                var hairBack = state.Parts.FirstOrDefault(p => p.Name == "Hair_Back");
                var jacket = state.Parts.FirstOrDefault(p => p.Name == "Jacket");
                var ribbon = state.Parts.FirstOrDefault(p => p.Name == "Ribbon");
                var ear = state.Parts.FirstOrDefault(p => p.Name == "Kemono_Ear");
                var cape = state.Parts.FirstOrDefault(p => p.Name == "Cape");

                if (hairFront is not null)
                {
                    state.SetPartMode(hairFront, PartExportMode.BodygroupToggle);
                    state.SetPartBodygroupGroup(hairFront, "hair");
                    state.SetPartBodygroupOption(hairFront, 1);
                }
                if (hairBack is not null)
                {
                    state.SetPartMode(hairBack, PartExportMode.BodygroupToggle);
                    state.SetPartBodygroupGroup(hairBack, "hair");
                    state.SetPartBodygroupOption(hairBack, 2);
                }
                if (jacket is not null)
                {
                    state.SetPartMode(jacket, PartExportMode.BodygroupToggle);
                    state.SetPartBodygroupGroup(jacket, "coat");
                    state.SetPartBodygroupOption(jacket, 1);
                }
                if (ribbon is not null)
                {
                    state.SetPartMode(ribbon, PartExportMode.BodygroupToggle);
                    state.SetPartBodygroupGroup(ribbon, "coat");
                    state.SetPartBodygroupOption(ribbon, 1);
                }
                if (ear is not null)
                {
                    state.SetPartMode(ear, PartExportMode.BodygroupToggle);
                }
                if (cape is not null)
                {
                    state.SetPartMode(cape, PartExportMode.Hidden);
                }
            }

            // State 1 (v0.13.0): Default initial preset ("默认方案") with 1 cleanly saved slot (zero unsaved-change banner)
            state.SaveCurrentWorkbenchToSurvivorSlot(SurvivorKind.Zoey, saveToDisk: false);
            state.SetResultStatus(
                $"默认方案就绪：{state.LoadedScene?.Name} ({state.VisibleTriangleCount:N0} 可见面, L4N {state.L4nToggleCount}/31)",
                isError: false);

            byte[] defaultState1440 = window.CaptureOffscreenPng(1440, 900, d3dSession, partsScrollOffset: 0, rightPanelScrollOffset: 0);
            string defaultStatePath = Path.Combine(outputDir, "manikin-wpf-preset-default-1440x900.png");
            File.WriteAllBytes(defaultStatePath, defaultState1440);
            Console.WriteLine($"[verify-ui] wrote {defaultStatePath}");

            // State 2 (v0.13.0): Create 2nd named preset ("夏日居家团"), bind 4 survivors, then tweak temporary workbench
            // without overwriting the saved preset so the unsaved-changes banner & amber slot dot appear organically.
            state.CreateRosterPreset("夏日居家团", saveToDisk: false);
            state.SaveCurrentWorkbenchToSurvivorSlot(SurvivorKind.Zoey, saveToDisk: false);
            state.BindSlotExplicit(new SurvivorSlotBinding
            {
                Survivor = SurvivorKind.Rochelle,
                SourcePath = @"SampleProjects/AvatarBeta",
                AvatarEntryId = "Scene|Assets/AvatarBeta.unity|SampleAvatar_StreetStyle",
                AvatarDisplayName = "SampleAvatar_StreetStyle",
                OptionsPreset = new SavedConvertPreset { AddonTitle = "SampleAvatar_StreetStyle" }
            }, saveToDisk: false);
            state.BindSlotExplicit(new SurvivorSlotBinding
            {
                Survivor = SurvivorKind.Francis,
                SourcePath = @"SampleProjects/AvatarGamma",
                AvatarEntryId = "Scene|Assets/AvatarGamma.unity|SampleAvatar_HoodieSet",
                AvatarDisplayName = "SampleAvatar_HoodieSet",
                OptionsPreset = new SavedConvertPreset { AddonTitle = "SampleAvatar_HoodieSet" }
            }, saveToDisk: false);
            state.BindSlotExplicit(new SurvivorSlotBinding
            {
                Survivor = SurvivorKind.Louis,
                SourcePath = @"SampleProjects/AvatarDelta",
                AvatarEntryId = "Scene|Assets/AvatarDelta.unity|SampleAvatar_CampusLook",
                AvatarDisplayName = "SampleAvatar_CampusLook",
                OptionsPreset = new SavedConvertPreset { AddonTitle = "SampleAvatar_CampusLook" }
            }, saveToDisk: false);

            // Modify temporary workbench (toggle outline / height) without saving -> triggers unsaved-changes notice
            state.Options.EnableOutline = true;
            state.Options.HeightScale = 1.05f;
            state.RebuildPreviewSync();
            state.SetResultStatus(
                $"方案「{state.ActivePresetName}」已存 {state.BoundRosterCount}/8 槽位 · 临时试装台改动未覆盖原方案",
                isError: false);

            // 2a. 1440x900 State 2 (2nd named preset + 4 bound slots + unsaved workbench changes banner)
            byte[] main1440 = window.CaptureOffscreenPng(1440, 900, d3dSession, partsScrollOffset: 0, rightPanelScrollOffset: 0);
            string main1440Path = Path.Combine(outputDir, "manikin-wpf-1440x900.png");
            File.WriteAllBytes(main1440Path, main1440);
            string dirtyStatePath = Path.Combine(outputDir, "manikin-wpf-preset-v2-dirty-1440x900.png");
            File.WriteAllBytes(dirtyStatePath, main1440);
            Console.WriteLine($"[verify-ui] wrote {main1440Path} and {dirtyStatePath}");

            // 2a-rename. Capture inline rename TextBox active in-place (zero popup dialog)
            window.BeginInlinePresetRename("夏日居家团");
            byte[] rename1440 = window.CaptureOffscreenPng(1440, 900, d3dSession, partsScrollOffset: 0, rightPanelScrollOffset: 0);
            string renamePath = Path.Combine(outputDir, "manikin-wpf-preset-inline-rename-1440x900.png");
            File.WriteAllBytes(renamePath, rename1440);
            window.CancelInlinePresetRename();
            Console.WriteLine($"[verify-ui] wrote {renamePath}");

            // 2a2. 1440x900 scrolled right panel showcasing Section 4 PhysBoneChains free toggle list
            byte[] physBone1440 = window.CaptureOffscreenPng(1440, 900, d3dSession, partsScrollOffset: 0, rightPanelScrollOffset: 540);
            string physBone1440Path = Path.Combine(outputDir, "manikin-wpf-physbone-1440x900.png");
            File.WriteAllBytes(physBone1440Path, physBone1440);
            Console.WriteLine($"[verify-ui] wrote {physBone1440Path}");

            // 2a3. Stage 1 Diagnostics & Logs Drawer: collapsed + 3 expanded tabs + 2x2 overview collage
            window.SetDiagnosticsDrawerState(open: false);
            byte[] diagCollapsedPng = window.CaptureOffscreenPng(1440, 900, d3dSession, partsScrollOffset: 0, rightPanelScrollOffset: 0);
            File.WriteAllBytes(Path.Combine(outputDir, "manikin-wpf-diag-collapsed-1440x900.png"), diagCollapsedPng);

            window.SetDiagnosticsDrawerState(open: true, tabIndex: 0);
            byte[] diagPreflightPng = window.CaptureOffscreenPng(1440, 900, d3dSession, partsScrollOffset: 0, rightPanelScrollOffset: 0);
            File.WriteAllBytes(Path.Combine(outputDir, "manikin-wpf-diag-preflight-1440x900.png"), diagPreflightPng);

            window.SetDiagnosticsDrawerState(open: true, tabIndex: 1);
            byte[] diagEnvPng = window.CaptureOffscreenPng(1440, 900, d3dSession, partsScrollOffset: 0, rightPanelScrollOffset: 0);
            File.WriteAllBytes(Path.Combine(outputDir, "manikin-wpf-diag-env-1440x900.png"), diagEnvPng);

            window.SetDiagnosticsDrawerState(open: true, tabIndex: 2);
            byte[] diagLogsPng = window.CaptureOffscreenPng(1440, 900, d3dSession, partsScrollOffset: 0, rightPanelScrollOffset: 0);
            File.WriteAllBytes(Path.Combine(outputDir, "manikin-wpf-diag-logs-1440x900.png"), diagLogsPng);

            window.SetDiagnosticsDrawerState(open: false);

            var stage1Tiles = new List<(BitmapSource Image, string Caption)>
            {
                (DecodePngBytes(diagCollapsedPng), "1. 默认收起态（顶栏环境徽标 + 底栏自检开关）"),
                (DecodePngBytes(diagPreflightPng), "2. 自检与日志台 · Tab 1 预检自检"),
                (DecodePngBytes(diagEnvPng), "3. 自检与日志台 · Tab 2 环境体检"),
                (DecodePngBytes(diagLogsPng), "4. 自检与日志台 · Tab 3 编译日志")
            };
            byte[] stage1GridPng = ComposeLabeledGridPng(cols: 2, rows: 2, tileW: 960, tileH: 600, stage1Tiles);
            using (var pngMs = new MemoryStream(stage1GridPng))
            {
                var dec = new PngBitmapDecoder(pngMs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var jpg = new JpegBitmapEncoder { QualityLevel = 92 };
                jpg.Frames.Add(BitmapFrame.Create(dec.Frames[0]));
                string stage1GridPath = Path.Combine(outputDir, "manikin_stage1_ui_grid.jpg");
                using var fs = File.Create(stage1GridPath);
                jpg.Save(fs);
                Console.WriteLine($"[verify-ui] wrote {stage1GridPath}");
            }

            if (state.AutoVguiPortraitPng is { Length: > 0 })
            {
                string portraitPath = Path.Combine(outputDir, "manikin-vgui-portrait.png");
                File.WriteAllBytes(portraitPath, state.AutoVguiPortraitPng);
                Console.WriteLine($"[verify-ui] wrote {portraitPath}");
            }

            // 2a4. Stage 2A Portrait Studio + Bauhaus 4n Brand Mark 2x2 showcase collage
            {
                var savedPortraitSettings = state.Options.PortraitSettings.Clone();
                state.Options.PortraitSettings = new VguiPortraitSettings
                {
                    SourceMode = PortraitSourceMode.Auto3D,
                    BackgroundPreset = PortraitBackgroundPreset.SurvivalColdSteel,
                    CameraFramingPreset = PortraitCameraFramingPreset.StandardBust
                };
                window.SetPortraitStudioState(open: true);
                byte[] psTile1 = window.CaptureOffscreenPng(1440, 900, d3dSession, partsScrollOffset: 0, rightPanelScrollOffset: 0);

                // Tile 2: 3D Head Close-up + Warm Amber Backlight + Captured 3D photo
                state.Options.PortraitSettings.CameraFramingPreset = PortraitCameraFramingPreset.HeadCloseUp;
                state.Options.PortraitSettings.BackgroundPreset = PortraitBackgroundPreset.WarmAmberBacklight;
                window.CapturePortraitStudioOffscreen(d3dSession, forIncap: false);
                byte[] psTile2 = window.CaptureOffscreenPng(1440, 900, d3dSession, partsScrollOffset: 0, rightPanelScrollOffset: 0);

                // Tile 3: 3D 3/4 Portrait + Deep Teal Night Fog + dedicated incap capture
                state.Options.PortraitSettings.CameraFramingPreset = PortraitCameraFramingPreset.ThreeQuarterPortrait;
                state.Options.PortraitSettings.BackgroundPreset = PortraitBackgroundPreset.DeepTealNightFog;
                window.CapturePortraitStudioOffscreen(d3dSession, forIncap: false);
                state.Options.PortraitSettings.CameraFramingPreset = PortraitCameraFramingPreset.HeadCloseUp;
                window.CapturePortraitStudioOffscreen(d3dSession, forIncap: true);
                byte[] psTile3 = window.CaptureOffscreenPng(1440, 900, d3dSession, partsScrollOffset: 0, rightPanelScrollOffset: 0);

                // Tile 4: Local Image mode + Crimson Alert + zoom/pan framing
                string demoLocalImgPath = Path.Combine(outputDir, "demo_custom_avatar.png");
                if (state.AutoVguiPortraitPng is { Length: > 0 })
                    File.WriteAllBytes(demoLocalImgPath, state.AutoVguiPortraitPng);
                state.Options.PortraitSettings.SourceMode = PortraitSourceMode.LocalImage;
                state.Options.PortraitSettings.LocalImagePath = demoLocalImgPath;
                state.CustomLocalPortraitPng = state.AutoVguiPortraitPng;
                state.Options.PortraitSettings.BackgroundPreset = PortraitBackgroundPreset.CrimsonAlert;
                state.Options.PortraitSettings.Zoom = 1.25f;
                state.Options.PortraitSettings.PanY = 0.08f;
                window.SyncPortraitStudioControlsFromState();
                byte[] psTile4 = window.CaptureOffscreenPng(1440, 900, d3dSession, partsScrollOffset: 0, rightPanelScrollOffset: 0);

                var stage2aTiles = new List<(BitmapSource Image, string Caption)>
                {
                    (DecodePngBytes(psTile1), "1. 头像工坊 · 3D 标准半身 + 求生暗调冷钢 + 四槽预览"),
                    (DecodePngBytes(psTile2), "2. 头像工坊 · 3D 大头特写拍照 + 暖琥珀逆光"),
                    (DecodePngBytes(psTile3), "3. 头像工坊 · 3/4 肖像 + 深青夜雾 + 单独倒地拍照"),
                    (DecodePngBytes(psTile4), "4. 头像工坊 · 本地图片裁切缩放 + 绯红警戒背景")
                };
                byte[] stage2aGridPng = ComposeLabeledGridPng(cols: 2, rows: 2, tileW: 960, tileH: 600, stage2aTiles);
                using (var pngMs = new MemoryStream(stage2aGridPng))
                {
                    var dec = new PngBitmapDecoder(pngMs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    var jpg = new JpegBitmapEncoder { QualityLevel = 92 };
                    jpg.Frames.Add(BitmapFrame.Create(dec.Frames[0]));
                    string stage2aGridPath = Path.Combine(outputDir, "manikin_stage2a_portrait_grid.jpg");
                    using var fs = File.Create(stage2aGridPath);
                    jpg.Save(fs);
                    Console.WriteLine($"[verify-ui] wrote {stage2aGridPath}");
                }

                window.SetPortraitStudioState(open: false);
                state.Options.PortraitSettings = savedPortraitSettings;
                state.CustomCapturedPortraitPng = null;
                state.CustomLocalPortraitPng = null;
                state.CustomIncapPortraitPng = null;
            }

            // 2b. 1200x760 compact desktop with scrolled parts list and scrolled parameter panel (showing UnlitSelfIllum checkbox)
            state.ApplyCameraPreset(CameraPreset.FaceShoulders);
            state.SetResultStatus("1200x760 纯自发光无光照模式与材质选项面板验收", isError: false);

            byte[] scrolled1200 = window.CaptureOffscreenPng(1200, 760, d3dSession, partsScrollOffset: 160, rightPanelScrollOffset: 640);
            string scrolled1200Path = Path.Combine(outputDir, "manikin-wpf-1200x760-scrolled.png");
            File.WriteAllBytes(scrolled1200Path, scrolled1200);
            Console.WriteLine($"[verify-ui] wrote {scrolled1200Path}");

            // 3. Stage 2 full weapon & anti-overexposure visual verification grids (reset tuning to clean defaults)
            state.Options.HeightScale = 1.0f;
            state.Options.ArmFoldAngleDeg = 0.0f;
            state.Options.JiggleConeAngleDeg = 15.0f;
            state.Options.EnableOutline = false;
            state.Options.EnableAnimeLightwarp = true;
            state.RebuildPreviewSync();

            // 3a. Workbench 1440x900 showing Rifle pose + Holstered Attachments + Outdoor Sunlight 2x
            state.SetShowHolsteredAttachments(true);
            state.SetPreviewPose(PreviewPoseKind.Rifle);
            state.SetPlaybackTime(0.4f);
            state.SetPreviewLighting(PreviewLightingMode.OutdoorSunlight);
            state.ApplyCameraPreset(CameraPreset.FullBody);
            state.CameraYaw = -0.52f;
            state.SetResultStatus("3P 视口预览：持步枪待机 + 挂点道具 + 户外强阳光 2x", isError: false);
            byte[] rifleUiPng = window.CaptureOffscreenPng(1440, 900, d3dSession, partsScrollOffset: 0, rightPanelScrollOffset: 0);
            string rifleUiPath = Path.Combine(outputDir, "manikin-wpf-rifle-outdoor-1440x900.png");
            File.WriteAllBytes(rifleUiPath, rifleUiPng);
            Console.WriteLine($"[verify-ui] wrote {rifleUiPath}");

            // 3a2. Workbench 1440x900 showing 1P Viewmodel Game Camera (51° FOV) + Desert Eagle
            state.SetPreviewLighting(PreviewLightingMode.StudioIndoor);
            state.SetUseGame1PCamera(true);
            state.SetFirstPersonWeapon(ViewmodelWeaponKind.DesertEagle);
            state.SetFirstPersonAction(ViewmodelActionKind.Idle);
            state.ApplyCameraPreset(CameraPreset.FirstPersonArms);
            state.SetPlaybackTime(0.35f);
            state.SetResultStatus("1P 实机视角：沙漠之鹰持枪待机 (FOV 51°)", isError: false);
            byte[] fp1440Png = window.CaptureOffscreenPng(1440, 900, d3dSession, partsScrollOffset: 0, rightPanelScrollOffset: 0);
            string fp1440Path = Path.Combine(outputDir, "manikin-wpf-1p-deagle-1440x900.png");
            File.WriteAllBytes(fp1440Path, fp1440Png);
            Console.WriteLine($"[verify-ui] wrote {fp1440Path}");

            // Restore 3P camera before turnaround/weapon grids
            state.ApplyCameraPreset(CameraPreset.FullBody);

            // 3b. Stage 1 + Outdoor Lightwarp Anti-Overexposure 2x2 verification grid
            RenderStage2LightingAndStage1Grid(outputDir, state, d3dSession);

            // 3b2. Full 360-degree multi-angle turnaround & shoulder/head close-ups (Front, Side ±45°, Back 180°, Close-ups)
            RenderTurnaroundVerificationGrid(outputDir, state, d3dSession);

            // 3b3. Pistol two-handed aim pose + right armpit/shoulder verification grid (Front, Right-3/4, Right-Side, Armpit Close-up)
            RenderPistolArmpitVerificationGrid(outputDir, state, d3dSession);

            // 3c. Full L4D2 Weapon & Multi-Angle Grip Collages (9 weapon categories x 3 angles)
            RenderStage2WeaponCollages(outputDir, state, d3dSession, l4d2AssetsRoot);

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[verify-ui] failed: {ex}");
            return 1;
        }
    }

    /// <summary>
    /// Zero-window offscreen 2x2 diagnostic collage for core rendering &amp; animation regression verification.
    /// </summary>
    private static int RunSilentDiagnosticGrid(
        string bundlePath,
        string outputDir,
        string? l4d2AssetsRoot = null,
        string? altBundlePath = null)
    {
        try
        {
            Directory.CreateDirectory(outputDir);
            string isolatedProfilePath = Path.Combine(outputDir, ".verify-diag-profile.json");
            if (File.Exists(isolatedProfilePath))
                File.Delete(isolatedProfilePath);

            var state = new WorkbenchState(profilePathOverride: isolatedProfilePath)
            {
                ExternalL4d2ModelsRoot = l4d2AssetsRoot
            };
            using var d3dSession = new OffscreenD3D11Session();

            state.LoadFromFile(bundlePath, null);
            state.Options.HeightScale = 1.0f;
            state.Options.ArmFoldAngleDeg = 0.0f;
            state.Options.JiggleConeAngleDeg = 15.0f;
            state.Options.EnableAnimeLightwarp = true;
            state.RebuildPreviewSync();

            Console.WriteLine(
                $"[verify-diag] loaded scene='{state.LoadedScene?.Name}' parts={state.Parts.Count} visibleTris={state.VisibleTriangleCount}");

            var (visMin, visMax) = state.GetVisibleBounds();
            float topZ = Math.Clamp(visMax.Z, 44f, 88f);
            float minZ = Math.Clamp(visMin.Z, -4f, 8f);
            float height = Math.Max(48f, topZ - minZ);
            float midZ = (topZ + minZ) * 0.5f;

            const int tileW = 944;
            const int tileH = 668;
            var tiles = new List<(BitmapSource Image, string Caption)>(4);

            // 1. Top-Left: Ultra-close nose tip & lips front-3/4 close-up
            state.ApplyCameraPreset(CameraPreset.FullBody);
            state.SetPreviewPose(PreviewPoseKind.BindPose);
            state.SetPreviewLighting(PreviewLightingMode.StudioIndoor);
            Vector3 headPos = state.FindBonePos("ValveBiped.Bip01_Head1") ?? new Vector3(0f, 0f, topZ - 6f);
            var tileFace = d3dSession.RenderCustomViewBitmap(
                state, tileW, tileH,
                target: headPos + new Vector3(0f, -1.5f, 1.3f),
                yaw: 0.30f, pitch: 0.01f, distance: 10.5f,
                fovDeg: 24f, includeOverlays: false);
            tiles.Add((tileFace, "1. 鼻尖+嘴唇超近距正侧特写 (BridgeV15 零破洞 + 原材质 CullBack)"));

            // 2. Top-Right: Alt cached avatar full-body/bust front view (when --alt-bundle provided), or WalkPistol
            if (!string.IsNullOrWhiteSpace(altBundlePath) && (File.Exists(altBundlePath) || Directory.Exists(altBundlePath)))
            {
                var altState = new WorkbenchState(profilePathOverride: isolatedProfilePath)
                {
                    ExternalL4d2ModelsRoot = l4d2AssetsRoot
                };
                altState.LoadFromFile(altBundlePath, null);
                altState.Options.HeightScale = 1.0f;
                altState.Options.ArmFoldAngleDeg = 0.0f;
                altState.Options.JiggleConeAngleDeg = 15.0f;
                altState.Options.EnableAnimeLightwarp = true;
                altState.RebuildPreviewSync();
                altState.ApplyCameraPreset(CameraPreset.FullBody);
                altState.SetPreviewPose(PreviewPoseKind.BindPose);
                altState.SetPreviewLighting(PreviewLightingMode.StudioIndoor);
                var (altMin, altMax) = altState.GetVisibleBounds();
                float altTopZ = Math.Clamp(altMax.Z, 44f, 88f);
                float altMinZ = Math.Clamp(altMin.Z, -4f, 8f);
                float altHeight = Math.Max(48f, altTopZ - altMinZ);
                float altMidZ = (altTopZ + altMinZ) * 0.5f;
                var tileAlt = d3dSession.RenderCustomViewBitmap(
                    altState, tileW, tileH,
                    target: new Vector3(0f, 0f, altMidZ + 2f),
                    yaw: 0.12f, pitch: 0.02f, distance: Math.Max(78f, altHeight * 1.28f),
                    fovDeg: 34f, includeOverlays: false);
                tiles.Add((tileAlt, $"2. 对比角色正视图 ({altState.LoadedScene?.Name ?? Path.GetFileNameWithoutExtension(altBundlePath)})"));
            }
            else
            {
                state.ApplyCameraPreset(CameraPreset.FullBody);
                state.SetPreviewPose(PreviewPoseKind.WalkPistol);
                state.SetPreviewLighting(PreviewLightingMode.StudioIndoor);
                state.SetPlaybackTime(0.25f);
                var tileWalkPistol = d3dSession.RenderCustomViewBitmap(
                    state, tileW, tileH,
                    target: new Vector3(1.5f, 0f, midZ + 1f),
                    yaw: 0.55f, pitch: 0.05f, distance: Math.Max(82f, height * 1.38f),
                    fovDeg: 36f, includeOverlays: true);
                tiles.Add((tileWalkPistol, "2. 3P WalkPistol 正北迈步 + 双手稳持手枪"));
            }

            // 3. Bottom-Left: 1P FirstPersonArms + Pistol (Game 1P Camera)
            state.SetPreviewLighting(PreviewLightingMode.StudioIndoor);
            state.SetUseGame1PCamera(true);
            state.SetFirstPersonWeapon(ViewmodelWeaponKind.Pistols);
            state.SetFirstPersonAction(ViewmodelActionKind.Idle);
            state.ApplyCameraPreset(CameraPreset.FirstPersonArms);
            state.SetPlaybackTime(0.35f);
            if (state.ActiveViewmodelPreview is { } vmp)
            {
                var skel = state.PreviewData?.RetargetedModel?.ViewmodelSkeleton;
                int rIdx = skel is not null ? skel.FindIndex(b => b.Name.Equals("ValveBiped.Bip01_R_Hand", StringComparison.OrdinalIgnoreCase)) : -1;
                int lIdx = skel is not null ? skel.FindIndex(b => b.Name.Equals("ValveBiped.Bip01_L_Hand", StringComparison.OrdinalIgnoreCase)) : -1;
                Vector3 rPos = (rIdx >= 0 && rIdx < vmp.ArmsBoneWorldMatrices.Length) ? vmp.ArmsBoneWorldMatrices[rIdx].Translation : Vector3.Zero;
                Vector3 lPos = (lIdx >= 0 && lIdx < vmp.ArmsBoneWorldMatrices.Length) ? vmp.ArmsBoneWorldMatrices[lIdx].Translation : Vector3.Zero;
                Console.WriteLine($"[verify-diag] 1P: realMdl={vmp.UsedRealL4d2Mdl} gen1P={state.Options.GenerateFirstPersonArms} vmVerts={state.PreviewData?.RetargetedModel?.ViewmodelArmsMesh?.Vertices.Count ?? 0} wVerts={vmp.WeaponMesh?.TriangleVertices.Count ?? 0} rHand={rPos} lHand={lPos} wPos={vmp.WeaponWorldTransform.Translation}");
            }
            else
            {
                Console.WriteLine($"[verify-diag] 1P: ActiveViewmodelPreview=NULL gen1P={state.Options.GenerateFirstPersonArms} skelCount={state.PreviewData?.RetargetedModel?.ViewmodelSkeleton.Count ?? 0}");
            }
            var tile1p = d3dSession.RenderViewportBitmap(state, tileW, tileH, 96.0);
            tiles.Add((tile1p, "3. 1P 第一人称手臂 + 手枪 (实机视角/指尖美甲)"));

            // 4. Bottom-Right: Pistol raised-arm armpit & shoulder sleeve close-up
            state.ApplyCameraPreset(CameraPreset.FullBody);
            state.SetPreviewPose(PreviewPoseKind.Pistol);
            state.SetPreviewLighting(PreviewLightingMode.StudioIndoor);
            state.SetPlaybackTime(0.0f);
            Vector3 rUpperArm = state.FindBonePos("ValveBiped.Bip01_R_UpperArm") ?? new Vector3(0f, -6f, topZ - 14f);
            Vector3 rClavicle = state.FindBonePos("ValveBiped.Bip01_R_Clavicle") ?? new Vector3(0f, -3f, topZ - 13f);
            Vector3 spine4 = state.FindBonePos("ValveBiped.Bip01_Spine4") ?? new Vector3(0f, 0f, topZ - 15f);
            Vector3 armpitTarget = Vector3.Lerp(Vector3.Lerp(spine4, rClavicle, 0.5f), rUpperArm, 0.60f) + new Vector3(1.5f, 0f, -1.5f);
            var tileArmpit = d3dSession.RenderCustomViewBitmap(
                state, tileW, tileH,
                target: armpitTarget,
                yaw: 0.35f, pitch: -0.06f, distance: 22f,
                fovDeg: 32f, includeOverlays: false);
            tiles.Add((tileArmpit, "4. 3P 持枪抬臂右腋窝/肩袖特写 (v0.11.0 零退步)"));

            byte[] gridPng = ComposeLabeledGridPng(cols: 2, rows: 2, tileW: tileW, tileH: tileH, tiles);
            string pngPath = Path.Combine(outputDir, "manikin_v13_core_verify.png");
            File.WriteAllBytes(pngPath, gridPng);

            // Also save ~1920x1440 high-quality JPEG directly for fast inspection
            using var pngMs = new MemoryStream(gridPng);
            var decoder = new PngBitmapDecoder(pngMs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var jpgEncoder = new JpegBitmapEncoder { QualityLevel = 92 };
            jpgEncoder.Frames.Add(BitmapFrame.Create(decoder.Frames[0]));
            string jpgPath = Path.Combine(outputDir, "manikin_v13_core_verify.jpg");
            using (var fs = File.Create(jpgPath))
            {
                jpgEncoder.Save(fs);
            }
            Console.WriteLine($"[verify-diag] wrote {jpgPath} ({decoder.Frames[0].PixelWidth}x{decoder.Frames[0].PixelHeight})");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[verify-diag] failed: {ex}");
            return 1;
        }
    }

    private static void RenderTurnaroundVerificationGrid(
        string outputDir,
        WorkbenchState state,
        OffscreenD3D11Session d3dSession)
    {
        var (visMin, visMax) = state.GetVisibleBounds();
        float topZ = Math.Clamp(visMax.Z, 44f, 88f);
        float minZ = Math.Clamp(visMin.Z, -4f, 8f);
        float height = Math.Max(48f, topZ - minZ);
        float midZ = (topZ + minZ) * 0.5f;
        float fullDist = Math.Max(88f, height * 1.45f);

        state.SetPreviewPose(PreviewPoseKind.BindPose);
        state.SetPreviewLighting(PreviewLightingMode.StudioIndoor);

        Vector3 headPos = state.FindBonePos("ValveBiped.Bip01_Head1") ?? new Vector3(0f, 0f, topZ - 6f);
        Vector3 chestPos = state.FindBonePos("ValveBiped.Bip01_Spine4")
            ?? state.FindBonePos("ValveBiped.Bip01_Spine2")
            ?? new Vector3(0f, 0f, topZ - 15f);
        Vector3 headShoulderTarget = Vector3.Lerp(chestPos, headPos, 0.55f);

        var tiles = new List<(BitmapSource Image, string Caption)>();

        // 1. Front 0°
        var front = d3dSession.RenderCustomViewBitmap(
            state, 720, 720,
            target: new Vector3(0f, 0f, midZ + 1f),
            yaw: 0.0f, pitch: 0.04f, distance: fullDist,
            fovDeg: 36f, includeOverlays: true);
        tiles.Add((front, "1. 正面 0° (A-Pose 接地/整体贴合)"));
        File.WriteAllBytes(Path.Combine(outputDir, "turnaround-front.png"), WicPngCodec.EncodeBitmapSourceToPng(front));

        // 2. Front-Left 45°
        var sideLeft45 = d3dSession.RenderCustomViewBitmap(
            state, 720, 720,
            target: new Vector3(0f, 0f, midZ + 1f),
            yaw: 0.785f, pitch: 0.05f, distance: fullDist,
            fovDeg: 36f, includeOverlays: false);
        tiles.Add((sideLeft45, "2. 左前 45° (袖子/裙摆/侧面贴合)"));
        File.WriteAllBytes(Path.Combine(outputDir, "turnaround-side45.png"), WicPngCodec.EncodeBitmapSourceToPng(sideLeft45));

        // 3. Front-Right 45°
        var sideRight45 = d3dSession.RenderCustomViewBitmap(
            state, 720, 720,
            target: new Vector3(0f, 0f, midZ + 1f),
            yaw: -0.785f, pitch: 0.05f, distance: fullDist,
            fovDeg: 36f, includeOverlays: false);
        tiles.Add((sideRight45, "3. 右前 45° (肩部/袖子/配饰)"));

        // 4. Back 180°
        var back = d3dSession.RenderCustomViewBitmap(
            state, 720, 720,
            target: new Vector3(0f, 0f, midZ + 1f),
            yaw: MathF.PI, pitch: 0.05f, distance: fullDist,
            fovDeg: 36f, includeOverlays: true);
        tiles.Add((back, "4. 背面 180° (后背/发丝/翅膀/裙摆/鞋底)"));
        File.WriteAllBytes(Path.Combine(outputDir, "turnaround-back.png"), WicPngCodec.EncodeBitmapSourceToPng(back));

        // 5. Close-up Head & Shoulders Front
        var headShouldersFront = d3dSession.RenderCustomViewBitmap(
            state, 720, 720,
            target: headShoulderTarget,
            yaw: 0.22f, pitch: 0.04f, distance: 32f,
            fovDeg: 32f, includeOverlays: false);
        tiles.Add((headShouldersFront, "5. 近景头部与双肩正面 (睫毛/领口/肩部无外鼓)"));
        File.WriteAllBytes(Path.Combine(outputDir, "turnaround-head-shoulders.png"), WicPngCodec.EncodeBitmapSourceToPng(headShouldersFront));

        // 6. Close-up Back & Shoulders
        var headShouldersBack = d3dSession.RenderCustomViewBitmap(
            state, 720, 720,
            target: headShoulderTarget,
            yaw: MathF.PI - 0.35f, pitch: 0.06f, distance: 34f,
            fovDeg: 32f, includeOverlays: false);
        tiles.Add((headShouldersBack, "6. 近景后背与肩袖 (领口/蝴蝶结/肩袖贴合)"));

        byte[] gridPng = ComposeLabeledGridPng(cols: 3, rows: 2, tileW: 720, tileH: 720, tiles);
        string gridPath = Path.Combine(outputDir, "e2e-turnaround-grid.png");
        File.WriteAllBytes(gridPath, gridPng);
        Console.WriteLine($"[verify-ui] wrote {gridPath}");
    }

    private static void RenderPistolArmpitVerificationGrid(
        string outputDir,
        WorkbenchState state,
        OffscreenD3D11Session d3dSession)
    {
        var (visMin, visMax) = state.GetVisibleBounds();
        float topZ = Math.Clamp(visMax.Z, 44f, 88f);
        float minZ = Math.Clamp(visMin.Z, -4f, 8f);
        float height = Math.Max(48f, topZ - minZ);
        float midZ = (topZ + minZ) * 0.5f;
        float fullDist = Math.Max(88f, height * 1.45f);

        state.SetPreviewPose(PreviewPoseKind.Pistol);
        state.SetPreviewLighting(PreviewLightingMode.StudioIndoor);

        Vector3 rUpperArm = state.FindBonePos("ValveBiped.Bip01_R_UpperArm") ?? new Vector3(0f, -6f, topZ - 14f);
        Vector3 rClavicle = state.FindBonePos("ValveBiped.Bip01_R_Clavicle") ?? new Vector3(0f, -3f, topZ - 13f);
        Vector3 spine4 = state.FindBonePos("ValveBiped.Bip01_Spine4") ?? new Vector3(0f, 0f, topZ - 15f);
        Vector3 armpitTarget = Vector3.Lerp(Vector3.Lerp(spine4, rClavicle, 0.5f), rUpperArm, 0.60f) + new Vector3(1.5f, 0f, -1.5f);

        // In Source's Idle_Standing_Pistol pose, the survivor aims towards +X (yaw = +PI/2 faces the pistol/face,
        // yaw = 0 faces the survivor's right side/armpit).
        var tiles = new List<(BitmapSource Image, string Caption)>();

        // 1. Pistol Pose Front (aiming towards camera, +90°)
        var pFront = d3dSession.RenderCustomViewBitmap(
            state, 720, 720,
            target: new Vector3(2f, 0f, midZ + 1f),
            yaw: MathF.PI * 0.5f, pitch: 0.04f, distance: fullDist,
            fovDeg: 36f, includeOverlays: true);
        tiles.Add((pFront, "1. 持手枪正面 (双臂前举瞄准)"));
        File.WriteAllBytes(Path.Combine(outputDir, "pistol-front.png"), WicPngCodec.EncodeBitmapSourceToPng(pFront));

        // 2. Pistol Pose Right-3/4 (+40°, showing face, right shoulder & right armpit)
        var pRight34 = d3dSession.RenderCustomViewBitmap(
            state, 720, 720,
            target: new Vector3(2f, -1f, midZ + 4f),
            yaw: 0.70f, pitch: 0.02f, distance: Math.Max(66f, height * 1.10f),
            fovDeg: 35f, includeOverlays: false);
        tiles.Add((pRight34, "2. 持手枪右前3/4 (右腋下与肩袖)"));
        File.WriteAllBytes(Path.Combine(outputDir, "pistol-right-34.png"), WicPngCodec.EncodeBitmapSourceToPng(pRight34));

        // 3. Pistol Pose Right-Side (0° world yaw = survivor right profile)
        var pRightSide = d3dSession.RenderCustomViewBitmap(
            state, 720, 720,
            target: new Vector3(2f, 0f, midZ + 1f),
            yaw: 0.0f, pitch: 0.04f, distance: fullDist,
            fovDeg: 36f, includeOverlays: true);
        tiles.Add((pRightSide, "3. 持手枪右侧面 90° (侧身轮廓与腋下)"));
        File.WriteAllBytes(Path.Combine(outputDir, "pistol-right-side.png"), WicPngCodec.EncodeBitmapSourceToPng(pRightSide));

        // 4. Pistol Pose Right Armpit & Shoulder Close-up (+20°, looking slightly up into right armpit)
        var pArmpitClose = d3dSession.RenderCustomViewBitmap(
            state, 720, 720,
            target: armpitTarget,
            yaw: 0.35f, pitch: -0.06f, distance: 22f,
            fovDeg: 32f, includeOverlays: false);
        tiles.Add((pArmpitClose, "4. 持手枪右腋下/肩部特写 (零露肉穿模验收)"));
        File.WriteAllBytes(Path.Combine(outputDir, "pistol-right-armpit-closeup.png"), WicPngCodec.EncodeBitmapSourceToPng(pArmpitClose));

        byte[] gridPng = ComposeLabeledGridPng(cols: 2, rows: 2, tileW: 720, tileH: 720, tiles);
        string gridPath = Path.Combine(outputDir, "pistol-armpit-grid.png");
        File.WriteAllBytes(gridPath, gridPng);
        Console.WriteLine($"[verify-ui] wrote {gridPath}");
    }

    private static void RenderStage2LightingAndStage1Grid(
        string outputDir,
        WorkbenchState state,
        OffscreenD3D11Session d3dSession)
    {
        var (visMin, visMax) = state.GetVisibleBounds();
        float topZ = Math.Clamp(visMax.Z, 44f, 88f);
        float minZ = Math.Clamp(visMin.Z, -4f, 8f);
        float height = Math.Max(48f, topZ - minZ);
        float midZ = (topZ + minZ) * 0.5f;

        var tiles = new List<(BitmapSource Image, string Caption)>();

        // 1. Indoor Studio Lighting (Bind Pose, feet grounded, default outfit active)
        state.SetPreviewPose(PreviewPoseKind.BindPose);
        state.SetPreviewLighting(PreviewLightingMode.StudioIndoor);
        var t1 = d3dSession.RenderCustomViewBitmap(
            state, 720, 720,
            target: new Vector3(0f, 0f, midZ + 1f),
            yaw: 0.14f, pitch: 0.05f, distance: Math.Max(88f, height * 1.42f),
            fovDeg: 36f, includeOverlays: true);
        tiles.Add((t1, "1. 常规室内棚光 · 基准站姿 (双脚贴地/默认衣服开启)"));

        // 2. Outdoor Strong Sunlight 2.0x Lightwarp (Rifle Pose, zero whiteout)
        state.SetPreviewPose(PreviewPoseKind.Rifle);
        state.SetPreviewLighting(PreviewLightingMode.OutdoorSunlight);
        var t2 = d3dSession.RenderCustomViewBitmap(
            state, 720, 720,
            target: new Vector3(0f, -1f, midZ + 1f),
            yaw: -0.45f, pitch: 0.06f, distance: Math.Max(82f, height * 1.32f),
            fovDeg: 36f, includeOverlays: true);
        tiles.Add((t2, "2. 户外强阳光 2.0x Lightwarp 防过曝 · 持步枪"));

        // 3. Face & Glasses Translucent Lens Close-up under Outdoor Sunlight 2.0x
        state.SetPreviewPose(PreviewPoseKind.BindPose);
        state.SetPreviewLighting(PreviewLightingMode.OutdoorSunlight);
        Vector3 headPos = state.FindBonePos("ValveBiped.Bip01_Head1") ?? new Vector3(0f, 0f, topZ - 6f);
        var t3 = d3dSession.RenderCustomViewBitmap(
            state, 720, 720,
            target: headPos + new Vector3(0f, -1.5f, 1.8f),
            yaw: 0.18f, pitch: 0.02f, distance: 20f,
            fovDeg: 30f, includeOverlays: false);
        tiles.Add((t3, "3. 户外强阳光面部特写 · PSD 半透明镜片与肤色防过曝"));
        File.WriteAllBytes(Path.Combine(outputDir, "closeup-face-glasses-outdoor.png"), WicPngCodec.EncodeBitmapSourceToPng(t3));

        // 4. Right Hand & Wrist DQS Close-up holding Rifle
        state.SetPreviewPose(PreviewPoseKind.Rifle);
        state.SetPreviewLighting(PreviewLightingMode.OutdoorSunlight);
        Vector3 rHand = state.FindBonePos("ValveBiped.Bip01_R_Hand") ?? new Vector3(-8f, -8f, topZ * 0.65f);
        Vector3 wPos = state.FindBonePos("ValveBiped.weapon_bone") ?? rHand;
        var t4 = d3dSession.RenderCustomViewBitmap(
            state, 720, 720,
            target: Vector3.Lerp(rHand, wPos, 0.45f),
            yaw: -0.85f, pitch: 0.14f, distance: 16.5f,
            fovDeg: 30f, includeOverlays: false);
        tiles.Add((t4, "4. 右手手腕 DQS 与五指掌心握把特写 (M16)"));

        byte[] gridPng = ComposeLabeledGridPng(cols: 2, rows: 2, tileW: 720, tileH: 720, tiles);
        string gridPath = Path.Combine(outputDir, "stage2-lighting-and-stage1-grid.png");
        File.WriteAllBytes(gridPath, gridPng);
        Console.WriteLine($"[verify-ui] wrote {gridPath}");
    }

    private static void RenderStage2WeaponCollages(
        string outputDir,
        WorkbenchState state,
        OffscreenD3D11Session d3dSession,
        string? l4d2AssetsRoot)
    {
        string? resolvedModelsRoot = ResolveL4d2ModelsRoot(l4d2AssetsRoot, state.EffectiveL4d2ModelsRoot);
        SourceMdlArchive? animArchive = null;
        if (!string.IsNullOrWhiteSpace(resolvedModelsRoot))
        {
            string animPath = Path.Combine(resolvedModelsRoot, "survivors", "anim_teenangst.mdl");
            if (File.Exists(animPath))
            {
                try { animArchive = SourceMdlArchive.Load(animPath); } catch { /* fallback to embedded */ }
            }
        }

        Console.WriteLine($"[verify-ui] L4D2 models root='{resolvedModelsRoot ?? "(embedded fallback)"}' animArchive={(animArchive is not null ? "loaded" : "embedded")}");

        var (visMin, visMax) = state.GetVisibleBounds();
        float topZ = Math.Clamp(visMax.Z, 44f, 88f);
        float minZ = Math.Clamp(visMin.Z, -4f, 8f);
        float height = Math.Max(48f, topZ - minZ);
        float midZ = (topZ + minZ) * 0.5f;

        state.SetPreviewLighting(PreviewLightingMode.OutdoorSunlight);

        (string Label, string Sequence, PreviewPoseKind FallbackKind, string WeaponRelPath, Vector4 Tint, string? CloseupFile)[] specs =
        [
            ("Pistol 手枪", "Idle_Standing_Pistol", PreviewPoseKind.Pistol, "w_models/weapons/w_pistol_a.mdl", new(0.28f, 0.31f, 0.36f, 1f), "closeup-pistol-hand.png"),
            ("Magnum 马格南", "Idle_Standing_Pistol", PreviewPoseKind.Pistol, "w_models/weapons/w_desert_eagle.mdl", new(0.56f, 0.60f, 0.66f, 1f), null),
            ("M16 步枪", "Idle_Standing_Rifle", PreviewPoseKind.Rifle, "w_models/weapons/w_rifle_m16a2.mdl", new(0.26f, 0.29f, 0.34f, 1f), "closeup-m16-hand.png"),
            ("AK47 步枪", "Idle_Standing_Rifle", PreviewPoseKind.Rifle, "w_models/weapons/w_rifle_ak47.mdl", new(0.46f, 0.32f, 0.22f, 1f), null),
            ("PumpShotgun 霰弹", "Idle_Standing_PumpShotgun", PreviewPoseKind.Shotgun, "w_models/weapons/w_shotgun.mdl", new(0.32f, 0.34f, 0.38f, 1f), null),
            ("SMG Uzi 冲锋枪", "Idle_Standing_SMG", PreviewPoseKind.Rifle, "w_models/weapons/w_smg_uzi.mdl", new(0.24f, 0.27f, 0.32f, 1f), null),
            ("Katana 武士刀", "Idle_Standing_axe", PreviewPoseKind.Melee, "weapons/melee/w_katana.mdl", new(0.76f, 0.80f, 0.86f, 1f), "closeup-katana-hand.png"),
            ("FireAxe 消防斧", "Idle_Standing_axe", PreviewPoseKind.Melee, "weapons/melee/w_fireaxe.mdl", new(0.72f, 0.24f, 0.20f, 1f), null),
            ("Medkit 医疗包", "Idle_Standing_FirstAidKit", PreviewPoseKind.Medkit, "w_models/weapons/w_eq_medkit.mdl", new(0.84f, 0.24f, 0.22f, 1f), null)
        ];

        const int tileW = 540;
        const int tileH = 540;
        var allTiles = new List<(BitmapSource Image, string Caption)>(specs.Length * 3);

        foreach (var spec in specs)
        {
            IReadOnlyDictionary<string, SourceBonePose>? pose = null;
            if (animArchive is not null)
            {
                try { pose = animArchive.EvaluateSequencePose(spec.Sequence, frame: 0); } catch { }
            }
            pose ??= BuiltinPoseLibrary.GetPose(spec.FallbackKind, resolvedModelsRoot);

            SourceWeaponMesh? weaponMesh = null;
            if (!string.IsNullOrWhiteSpace(resolvedModelsRoot))
            {
                string wp = Path.Combine(resolvedModelsRoot, spec.WeaponRelPath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(wp))
                {
                    try { weaponMesh = SourceWeaponMeshLoader.Load(wp); } catch { }
                }
            }
            weaponMesh ??= BuiltinPoseLibrary.BuildProceduralWeaponMesh(spec.FallbackKind);

            state.SetCustomPreviewPose(pose, spec.Sequence, weaponMesh, spec.Tint);

            // Col 1: Full body front (with Z=0 ground grid)
            var frontImg = d3dSession.RenderCustomViewBitmap(
                state, tileW, tileH,
                target: new Vector3(0f, 0f, midZ + 1f),
                yaw: 0.08f, pitch: 0.05f, distance: Math.Max(90f, height * 1.46f),
                fovDeg: 36f, includeOverlays: true);
            allTiles.Add((frontImg, $"{spec.Label} · 正面全身"));

            // Col 2: Right-front 45° aiming view
            var aimImg = d3dSession.RenderCustomViewBitmap(
                state, tileW, tileH,
                target: new Vector3(0f, -2f, midZ + 3f),
                yaw: -0.78f, pitch: 0.10f, distance: Math.Max(72f, height * 1.18f),
                fovDeg: 36f, includeOverlays: false);
            allTiles.Add((aimImg, $"{spec.Label} · 右前45°端枪"));

            // Col 3: Wrist & 5-finger grip close-up (aim at active attachment hand/weapon bone from front-side to avoid hair occlusion)
            string attachBone = weaponMesh?.AttachmentBoneName ?? "ValveBiped.weapon_bone";
            bool isLeftMount = attachBone.Contains("L_weapon", StringComparison.OrdinalIgnoreCase);
            Vector3 handBonePos = state.FindBonePos(isLeftMount ? "ValveBiped.Bip01_L_Hand" : "ValveBiped.Bip01_R_Hand")
                ?? new Vector3(isLeftMount ? 8f : -8f, -8f, topZ * 0.64f);
            Vector3 wPos = state.FindBonePos(attachBone) ?? handBonePos;
            var handImg = d3dSession.RenderCustomViewBitmap(
                state, tileW, tileH,
                target: Vector3.Lerp(handBonePos, wPos, 0.45f),
                yaw: isLeftMount ? 0.55f : -0.58f, pitch: 0.10f, distance: 15.5f,
                fovDeg: 30f, includeOverlays: false);
            allTiles.Add((handImg, $"{spec.Label} · {(isLeftMount ? "左手" : "右手")}腕与握把特写"));

            if (!string.IsNullOrWhiteSpace(spec.CloseupFile))
            {
                File.WriteAllBytes(Path.Combine(outputDir, spec.CloseupFile), WicPngCodec.EncodeBitmapSourceToPng(handImg));
            }
        }

        // Grid 1: First 4 weapons (Pistol, Magnum, M16, AK47) -> 4x3
        byte[] grid1 = ComposeLabeledGridPng(cols: 3, rows: 4, tileW, tileH, allTiles.Take(12).ToList());
        string grid1Path = Path.Combine(outputDir, "stage2-weapons-grid-1.png");
        File.WriteAllBytes(grid1Path, grid1);
        Console.WriteLine($"[verify-ui] wrote {grid1Path}");

        // Grid 2: Remaining 5 weapons (PumpShotgun, SMG Uzi, Katana, FireAxe, Medkit) -> 5x3
        byte[] grid2 = ComposeLabeledGridPng(cols: 3, rows: 5, tileW, tileH, allTiles.Skip(12).ToList());
        string grid2Path = Path.Combine(outputDir, "stage2-weapons-grid-2.png");
        File.WriteAllBytes(grid2Path, grid2);
        Console.WriteLine($"[verify-ui] wrote {grid2Path}");
    }

    private static string? ResolveL4d2ModelsRoot(params string?[] candidates)
    {
        foreach (string? c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c)) continue;
            string[] probes =
            [
                c,
                Path.Combine(c, "models"),
                Path.Combine(c, "left4dead2", "models")
            ];
            foreach (string p in probes)
            {
                if (Directory.Exists(Path.Combine(p, "w_models")) ||
                    File.Exists(Path.Combine(p, "survivors", "anim_teenangst.mdl")))
                {
                    return p;
                }
            }
        }
        return null;
    }

    private static BitmapSource DecodePngBytes(byte[] pngBytes)
    {
        using var ms = new MemoryStream(pngBytes, writable: false);
        var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        frame.Freeze();
        return frame;
    }

    private static byte[] ComposeLabeledGridPng(
        int cols,
        int rows,
        int tileW,
        int tileH,
        IReadOnlyList<(BitmapSource Image, string Caption)> tiles)
    {
        const int captionH = 30;
        const int gap = 4;
        int cellW = tileW;
        int cellH = tileH + captionH;
        int totalW = cols * cellW + (cols + 1) * gap;
        int totalH = rows * cellH + (rows + 1) * gap;

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x0B, 0x0E, 0x12)), null, new Rect(0, 0, totalW, totalH));
            var captionBg = new SolidColorBrush(Color.FromRgb(0x16, 0x1B, 0x22));
            var textBrush = new SolidColorBrush(Color.FromRgb(0xE6, 0xED, 0xF3));
            var typeface = new Typeface(new FontFamily("Microsoft YaHei, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

            for (int i = 0; i < tiles.Count && i < cols * rows; i++)
            {
                int r = i / cols;
                int c = i % cols;
                double x = gap + c * (cellW + gap);
                double y = gap + r * (cellH + gap);

                dc.DrawImage(tiles[i].Image, new Rect(x, y, tileW, tileH));
                dc.DrawRectangle(captionBg, null, new Rect(x, y + tileH, tileW, captionH));

                var ft = new FormattedText(
                    tiles[i].Caption,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    14.0,
                    textBrush,
                    1.0);
                dc.DrawText(ft, new Point(x + 10, y + tileH + (captionH - ft.Height) * 0.5));
            }
        }

        var rtb = new RenderTargetBitmap(totalW, totalH, 96.0, 96.0, PixelFormats.Pbgra32);
        rtb.Render(visual);
        return WicPngCodec.EncodeBitmapSourceToPng(rtb);
    }

    private static AvatarScene BuildProceduralVerificationAvatar()
    {
        var scene = new AvatarScene
        {
            Name = "Manikin_Demo_Avatar",
            SourceFormat = "procedural"
        };

        int AddBone(string name, int parent, Vector3 worldPos, HumanoidBone role, bool spring = false)
        {
            int idx = scene.Bones.Count;
            Vector3 localPos = parent >= 0 ? worldPos - scene.Bones[parent].WorldMatrix.Translation : worldPos;
            scene.Bones.Add(new AvatarBone
            {
                Index = idx,
                ParentIndex = parent,
                Name = name,
                LocalPosition = localPos,
                WorldMatrix = Matrix4x4.CreateTranslation(worldPos),
                HumanoidRole = role,
                IsSpringBone = spring
            });
            return idx;
        }

        int hips = AddBone("Hips", -1, new Vector3(0, 0.90f, 0), HumanoidBone.Hips);
        int spine = AddBone("Spine", hips, new Vector3(0, 1.04f, 0), HumanoidBone.Spine);
        int chest = AddBone("Chest", spine, new Vector3(0, 1.24f, 0), HumanoidBone.Chest);
        int neck = AddBone("Neck", chest, new Vector3(0, 1.38f, 0), HumanoidBone.Neck);
        int head = AddBone("Head", neck, new Vector3(0, 1.50f, 0), HumanoidBone.Head);

        int lSh = AddBone("LeftShoulder", chest, new Vector3(-0.08f, 1.32f, 0), HumanoidBone.LeftShoulder);
        int lUa = AddBone("LeftUpperArm", lSh, new Vector3(-0.18f, 1.30f, 0), HumanoidBone.LeftUpperArm);
        int lLa = AddBone("LeftLowerArm", lUa, new Vector3(-0.42f, 1.30f, 0), HumanoidBone.LeftLowerArm);
        int lHa = AddBone("LeftHand", lLa, new Vector3(-0.64f, 1.30f, 0), HumanoidBone.LeftHand);

        int rSh = AddBone("RightShoulder", chest, new Vector3(0.08f, 1.32f, 0), HumanoidBone.RightShoulder);
        int rUa = AddBone("RightUpperArm", rSh, new Vector3(0.18f, 1.30f, 0), HumanoidBone.RightUpperArm);
        int rLa = AddBone("RightLowerArm", rUa, new Vector3(0.42f, 1.30f, 0), HumanoidBone.RightLowerArm);
        int rHa = AddBone("RightHand", rLa, new Vector3(0.64f, 1.30f, 0), HumanoidBone.RightHand);

        int lTh = AddBone("LeftUpperLeg", hips, new Vector3(-0.09f, 0.86f, 0), HumanoidBone.LeftUpperLeg);
        int lCa = AddBone("LeftLowerLeg", lTh, new Vector3(-0.09f, 0.45f, 0), HumanoidBone.LeftLowerLeg);
        int lFt = AddBone("LeftFoot", lCa, new Vector3(-0.09f, 0.08f, 0.02f), HumanoidBone.LeftFoot);

        int rTh = AddBone("RightUpperLeg", hips, new Vector3(0.09f, 0.86f, 0), HumanoidBone.RightUpperLeg);
        int rCa = AddBone("RightLowerLeg", rTh, new Vector3(0.09f, 0.45f, 0), HumanoidBone.RightLowerLeg);
        int rFt = AddBone("RightFoot", rCa, new Vector3(0.09f, 0.08f, 0.02f), HumanoidBone.RightFoot);

        int hair0 = AddBone("Hair_Back_01", head, new Vector3(0, 1.44f, -0.10f), HumanoidBone.None, spring: true);
        AddBone("Hair_Back_02", hair0, new Vector3(0, 1.24f, -0.12f), HumanoidBone.None, spring: true);

        void AddMat(string name, Vector4 color)
        {
            scene.Materials.Add(new AvatarMaterial
            {
                Index = scene.Materials.Count,
                Name = name,
                BaseColor = color
            });
        }

        AddMat("M_Skin", new Vector4(0.96f, 0.84f, 0.78f, 1f));
        AddMat("M_Hair", new Vector4(0.24f, 0.32f, 0.48f, 1f));
        AddMat("M_Outfit", new Vector4(0.18f, 0.24f, 0.34f, 1f));
        AddMat("M_Accent", new Vector4(0.20f, 0.72f, 0.68f, 1f));

        void AddBoxPart(string name, Vector3 center, Vector3 halfExtents, int boneIdx, int matIdx)
        {
            var part = new AvatarMeshPart { Name = name };
            Vector3 c = center;
            Vector3 e = halfExtents;
            Vector3[] corners =
            [
                c + new Vector3(-e.X, -e.Y,  e.Z), c + new Vector3( e.X, -e.Y,  e.Z),
                c + new Vector3( e.X,  e.Y,  e.Z), c + new Vector3(-e.X,  e.Y,  e.Z),
                c + new Vector3(-e.X, -e.Y, -e.Z), c + new Vector3( e.X, -e.Y, -e.Z),
                c + new Vector3( e.X,  e.Y, -e.Z), c + new Vector3(-e.X,  e.Y, -e.Z)
            ];
            int[][] faces =
            [
                [0, 1, 2, 0, 2, 3], [5, 4, 7, 5, 7, 6],
                [4, 0, 3, 4, 3, 7], [1, 5, 6, 1, 6, 2],
                [3, 2, 6, 3, 6, 7], [4, 5, 1, 4, 1, 0]
            ];
            Vector3[] normals =
            [
                Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitX, Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY
            ];
            for (int f = 0; f < 6; f++)
            {
                for (int k = 0; k < 6; k++)
                {
                    part.Vertices.Add(new AvatarVertex
                    {
                        Position = corners[faces[f][k]],
                        Normal = normals[f],
                        Uv = new Vector2(0.5f, 0.5f),
                        Weights = BoneWeight4.Single(boneIdx)
                    });
                }
            }
            part.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = matIdx, StartVertex = 0, VertexCount = part.Vertices.Count });
            scene.MeshParts.Add(part);
        }

        AddBoxPart("Body", new Vector3(0, 1.12f, 0), new Vector3(0.14f, 0.24f, 0.09f), chest, 0);
        AddBoxPart("Head", new Vector3(0, 1.54f, 0), new Vector3(0.11f, 0.12f, 0.11f), head, 0);
        AddBoxPart("Hair_Front", new Vector3(0, 1.60f, 0.03f), new Vector3(0.12f, 0.08f, 0.11f), head, 1);
        AddBoxPart("Hair_Back", new Vector3(0, 1.38f, -0.10f), new Vector3(0.13f, 0.22f, 0.05f), hair0, 1);
        AddBoxPart("Jacket", new Vector3(0, 1.14f, 0), new Vector3(0.16f, 0.22f, 0.11f), chest, 2);
        AddBoxPart("Skirt", new Vector3(0, 0.80f, 0), new Vector3(0.18f, 0.14f, 0.14f), hips, 2);
        AddBoxPart("Ribbon", new Vector3(0, 1.30f, 0.11f), new Vector3(0.06f, 0.04f, 0.02f), chest, 3);
        AddBoxPart("Kemono_Ear", new Vector3(0, 1.70f, 0), new Vector3(0.10f, 0.05f, 0.04f), head, 1);
        AddBoxPart("Cape", new Vector3(0, 1.10f, -0.13f), new Vector3(0.18f, 0.26f, 0.02f), chest, 2);
        AddBoxPart("Sleeve_L", new Vector3(-0.34f, 1.30f, 0), new Vector3(0.20f, 0.05f, 0.05f), lLa, 2);
        AddBoxPart("Sleeve_R", new Vector3(0.34f, 1.30f, 0), new Vector3(0.20f, 0.05f, 0.05f), rLa, 2);
        AddBoxPart("Shoes_L", new Vector3(-0.09f, 0.07f, 0.02f), new Vector3(0.05f, 0.07f, 0.10f), lFt, 3);
        AddBoxPart("Shoes_R", new Vector3(0.09f, 0.07f, 0.02f), new Vector3(0.05f, 0.07f, 0.10f), rFt, 3);

        return scene;
    }

    /// <summary>
    /// Strictly windowless v0.14.0 True-MDL + Full Animation Catalog offscreen verification harness.
    /// Never calls Window.Show(); renders 6 distinct L4D2 sequences via OffscreenD3D11Session (1024x1024)
    /// plus a 1440x920 offscreen WPF RenderTargetBitmap UI capture.
    /// </summary>
    private static int RunSilentVerifyV14(string vpkPath, string l4d2Dir, string outputDir, string? precompileBundlePath = null)
    {
        try
        {
            Directory.CreateDirectory(outputDir);
            string isolatedProfilePath = Path.Combine(outputDir, ".verify-v14-profile.json");
            if (File.Exists(isolatedProfilePath))
                File.Delete(isolatedProfilePath);

            // Report real sequence counts across all 8 L4D2 survivors from Steam L4D2 directory
            foreach (string survSet in SourceAnimationCatalog.AllSurvivorSets)
            {
                var lib = SourceAnimationCatalog.GetLibrary(survSet, l4d2Dir);
                Console.WriteLine($"[verify-v14] catalog {survSet,-10}: {lib.Sequences.Count,4} sequences (root={lib.ResolvedAssetRoot ?? "none"})");
            }

            using var d3dSession = new OffscreenD3D11Session();

            // Optional Panel A: Pre-compile fast preview from .manikin.zip bundle
            if (!string.IsNullOrWhiteSpace(precompileBundlePath) && File.Exists(precompileBundlePath))
            {
                var preState = new WorkbenchState(profilePathOverride: isolatedProfilePath)
                {
                    ExternalL4d2ModelsRoot = l4d2Dir
                };
                var inferredSurv = CompiledCharacterVpkLoader.InferSurvivorKindFromPath(vpkPath);
                if (inferredSurv is not null)
                    preState.Options.TargetSurvivor = inferredSurv.Value;
                preState.LoadFromFile(precompileBundlePath);
                preState.SetShowHolsteredAttachments(false);
                preState.SelectSequenceByName("Idle_Standing_Rifle", 0.1f, 0f, 0f, autoPlay: false);

                var (pMin, pMax) = preState.GetVisibleBounds();
                float pHeight = Math.Max(40f, pMax.Z - pMin.Z);
                float pMidZ = (pMin.Z + pMax.Z) * 0.5f;
                var pFullTarget = new Vector3(0f, 0f, pMidZ + 1.0f);
                float pFullDist = Math.Max(92f, pHeight * 1.48f);

                var preFullBmp = d3dSession.RenderCustomViewBitmap(preState, 1024, 1024, pFullTarget, 1.45f, 0.05f, pFullDist, 36f);
                File.WriteAllBytes(Path.Combine(outputDir, "00_precompile_full.png"), WicPngCodec.EncodeBitmapSourceToPng(preFullBmp));

                Vector3 pHead = preState.FindBonePos("ValveBiped.Bip01_Head1") ?? new Vector3(0f, 0f, 61.0f);
                Vector3 pNeck = preState.FindBonePos("ValveBiped.Bip01_Neck1") ?? new Vector3(0f, 0f, 56.5f);
                var pFaceTarget = new Vector3(pHead.X, pHead.Y, Math.Clamp(Vector3.Lerp(pNeck, pHead, 0.72f).Z, 55.0f, 66.0f));
                var preFaceBmp = d3dSession.RenderCustomViewBitmap(preState, 1024, 1024, pFaceTarget, 1.52f, 0.03f, 22f, 32f);
                File.WriteAllBytes(Path.Combine(outputDir, "00_precompile_face.png"), WicPngCodec.EncodeBitmapSourceToPng(preFaceBmp));
                Console.WriteLine($"[verify-v14] wrote 00_precompile_full.png & 00_precompile_face.png (tris={preState.VisibleTriangleCount:N0})");
            }

            var state = new WorkbenchState(profilePathOverride: isolatedProfilePath)
            {
                ExternalL4d2ModelsRoot = l4d2Dir,
                SuppressAutoLiveMdlCompile = true
            };
            state.LoadCompiledVpk(vpkPath);

            // Log outward CCW vs CW triangle winding stats on the loaded compiled VPK
            int totalCcw = 0, totalCw = 0;
            if (state.PreviewData?.RetargetedModel is { } rm)
            {
                foreach (var part in rm.MeshParts)
                {
                    var verts = part.Vertices;
                    for (int vi = 0; vi + 2 < verts.Count; vi += 3)
                    {
                        Vector3 fn = Vector3.Cross(verts[vi + 1].Position - verts[vi].Position, verts[vi + 2].Position - verts[vi].Position);
                        if (fn.LengthSquared() < 1e-10f) continue;
                        Vector3 vn = verts[vi].Normal + verts[vi + 1].Normal + verts[vi + 2].Normal;
                        if (vn.LengthSquared() < 1e-10f) continue;
                        if (Vector3.Dot(fn, vn) > 0f) totalCcw++;
                        else totalCw++;
                    }
                }
            }
            double ccwPct = (totalCcw + totalCw) > 0 ? 100.0 * totalCcw / (totalCcw + totalCw) : 0.0;
            Console.WriteLine(
                $"[verify-v14] loaded VPK='{Path.GetFileName(vpkPath)}' survivor={state.Options.TargetSurvivor} " +
                $"lbs={state.PreviewData?.UseLinearBlendSkinning} tris={state.VisibleTriangleCount:N0} " +
                $"bones={state.FinalBoneCount} catalog={state.TotalSequenceCount} winding_CCW={totalCcw}/{totalCcw + totalCw} ({ccwPct:F2}%)");

            var (visMin, visMax) = state.GetVisibleBounds();
            float height = Math.Max(40f, visMax.Z - visMin.Z);
            float midZ = (visMin.Z + visMax.Z) * 0.5f;
            var fullTarget = new Vector3(0f, 0f, midZ + 1.0f);
            float fullDist = Math.Max(92f, height * 1.48f);

            string SelectFirstAvailable(string[] candidates, float normTime, float moveYaw, float bodyPitch)
            {
                foreach (string c in candidates)
                {
                    if (state.SelectSequenceByName(c, normTime, moveYaw, bodyPitch, autoPlay: false))
                        return state.ActiveSequenceName ?? c;
                }
                return state.ActiveSequenceName ?? candidates[0];
            }

            void SaveCustom(string fileName, Vector3 target, float yaw, float pitch, float dist, float fovDeg = 36f)
            {
                var bmp = d3dSession.RenderCustomViewBitmap(state, 1024, 1024, target, yaw, pitch, dist, fovDeg);
                string outPath = Path.Combine(outputDir, fileName);
                File.WriteAllBytes(outPath, WicPngCodec.EncodeBitmapSourceToPng(bmp));
                Console.WriteLine($"[verify-v14] wrote {fileName} (seq={state.ActiveSequenceName}, frame={state.CurrentFrame:F1}/{state.TotalFrames}, yaw={state.MoveYawDeg:F0}, pitch={state.BodyPitchDeg:F0})");
            }

            // 1. Idle_Standing_Rifle (Attachments OFF and ON, front-facing angle matching Master's screenshot)
            SelectFirstAvailable(["Idle_Standing_Rifle", "Idle_Calm_Rifle"], 0.1f, 0f, 0f);
            state.SetShowHolsteredAttachments(false);
            SaveCustom("01b_idle_rifle_noattach.png", fullTarget, yaw: 1.45f, pitch: 0.05f, dist: fullDist);
            state.SetShowHolsteredAttachments(true);
            SaveCustom("01_idle_rifle.png", fullTarget, yaw: 1.45f, pitch: 0.05f, dist: fullDist);

            // 2. Face Closeup in True Compiled MDL mode (Attachments OFF, dead-on front face check)
            state.SetShowHolsteredAttachments(false);
            SelectFirstAvailable(["Idle_Standing_Rifle", "Idle_Calm_Pistol", "Idle_Standing_Pistol"], 0.1f, 0f, 0f);
            Vector3 headPos = state.FindBonePos("ValveBiped.Bip01_Head1") ?? new Vector3(0f, 0f, 61.0f);
            Vector3 neckPos = state.FindBonePos("ValveBiped.Bip01_Neck1") ?? new Vector3(0f, 0f, 56.5f);
            var closeupTarget = new Vector3(headPos.X, headPos.Y, Math.Clamp(Vector3.Lerp(neckPos, headPos, 0.72f).Z, 55.0f, 66.0f));
            SaveCustom("06_closeup_upper.png", closeupTarget, yaw: 1.52f, pitch: 0.03f, dist: 22f, fovDeg: 32f);

            // 3. Offscreen WPF UI captures (WITHOUT Window.Show()) at 1280x820 and 1536x960
            SelectFirstAvailable(["Idle_Standing_Rifle", "Run_Rifle"], 0.1f, 0f, 0f);
            state.ApplyCameraPreset(CameraPreset.FullBody);
            var window = new MainWindow(state, offscreenMode: true);
            byte[] ui1280 = window.CaptureOffscreenPng(1280, 820, d3dSession);
            File.WriteAllBytes(Path.Combine(outputDir, "07_ui_1280x820.png"), ui1280);
            Console.WriteLine($"[verify-v14] wrote 07_ui_1280x820.png ({ui1280.Length:N0} bytes)");

            byte[] ui1536 = window.CaptureOffscreenPng(1536, 960, d3dSession);
            File.WriteAllBytes(Path.Combine(outputDir, "08_ui_1536x960.png"), ui1536);
            Console.WriteLine($"[verify-v14] wrote 08_ui_1536x960.png ({ui1536.Length:N0} bytes)");

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[verify-v14] FAILED: {ex}");
            return 1;
        }
    }

    /// <summary>
    /// Strictly windowless v0.15.0 Live True-MDL + Gravity/Dead-Wall Jiggle + 1P v_arms + Amber Update Topbar
    /// offscreen verification harness. Never calls Window.Show().
    /// </summary>
    private static int RunSilentVerifyV15(string bundlePath, string l4d2Dir, string outputDir)
    {
        try
        {
            Directory.CreateDirectory(outputDir);
            string isolatedProfilePath = Path.Combine(outputDir, ".verify-v15-profile.json");
            if (File.Exists(isolatedProfilePath))
                File.Delete(isolatedProfilePath);

            var state = new WorkbenchState(profilePathOverride: isolatedProfilePath)
            {
                ExternalL4d2ModelsRoot = l4d2Dir,
                SuppressAutoLiveMdlCompile = true
            };
            state.Options.TargetSurvivor = SurvivorKind.Nick;
            state.Options.GenerateFirstPersonArms = true;
            state.LoadFromFile(bundlePath);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool ok = state.CompileLiveTrueMdlNowAsync().GetAwaiter().GetResult();
            sw.Stop();
            if (!ok || state.PreviewData is null)
            {
                Console.Error.WriteLine("[verify-v15] CompileLiveTrueMdlNowAsync returned false or null PreviewData.");
                return 2;
            }

            Console.WriteLine(
                $"[verify-v15] compiled '{Path.GetFileName(bundlePath)}' in {sw.ElapsedMilliseconds}ms " +
                $"survivor={state.Options.TargetSurvivor} lbs={state.PreviewData.UseLinearBlendSkinning} " +
                $"compiledMdl={state.PreviewData.Materials.Any(m => m.IsCompiledVmt)} tris={state.VisibleTriangleCount:N0} " +
                $"bones={state.FinalBoneCount} has1PArms={state.PreviewData.ViewmodelArmsPart is not null} " +
                $"vArmsTris={state.PreviewData.ViewmodelArmsPart?.TriangleCount ?? 0} seqs={state.TotalSequenceCount}");

            using var d3dSession = new OffscreenD3D11Session();
            state.SetShowHolsteredAttachments(false);

            void SaveCustom(string fileName, Vector3 target, float yaw, float pitch, float dist, float fovDeg = 36f)
            {
                var bmp = d3dSession.RenderCustomViewBitmap(state, 900, 900, target, yaw, pitch, dist, fovDeg);
                File.WriteAllBytes(Path.Combine(outputDir, fileName), WicPngCodec.EncodeBitmapSourceToPng(bmp));
                Console.WriteLine($"[verify-v15] wrote {fileName} (seq={state.ActiveSequenceName}, frame={state.CurrentFrame:F1}/{state.TotalFrames})");
            }

            var (visMin, visMax) = state.GetVisibleBounds();
            float height = Math.Max(40f, visMax.Z - visMin.Z);
            float midZ = (visMin.Z + visMax.Z) * 0.5f;
            var fullTarget = new Vector3(0f, 0f, midZ + 1.0f);
            float fullDist = Math.Max(92f, height * 1.48f);

            // 1. 3P Standing Front & Side (Idle_Standing_Rifle, settled jigglebones)
            state.SelectSequenceByName("Idle_Standing_Rifle", 0.1f, 0f, 0f, autoPlay: true);
            for (int step = 0; step < 60; step++)
                state.AdvanceAnimation(1f / 60f);
            state.SetPlaybackPlaying(false);
            SaveCustom("01_3p_standing_front.png", fullTarget, yaw: 1.42f, pitch: 0.05f, dist: fullDist);
            SaveCustom("02_3p_standing_side.png", fullTarget, yaw: 0.35f, pitch: 0.05f, dist: fullDist);

            // 2. Heal_Self_Standing_06 bending-over bandage keyframe (~19.5s in owner's video)
            bool hasHeal = state.SelectSequenceByName("Heal_Self_Standing_06", 0.0f, 0f, 0f, autoPlay: true);
            if (!hasHeal)
                state.SelectSequenceByName("Heal_Self_Standing_01", 0.0f, 0f, 0f, autoPlay: true);
            // Advance smoothly through ~45% of the bend-over animation so gravity & dead-wall settle naturally
            int healSteps = Math.Clamp((int)MathF.Round(state.TotalFrames * 0.45f * (60f / Math.Max(15f, state.CurrentSequenceFps))), 45, 180);
            for (int step = 0; step < healSteps; step++)
                state.AdvanceAnimation(1f / 60f);
            state.SetPlaybackPlaying(false);

            Vector3 healHead = state.FindBonePos("ValveBiped.Bip01_Head1") ?? new Vector3(0f, -6f, 44f);
            Vector3 healTarget = new(healHead.X, healHead.Y, healHead.Z - 4.0f);
            SaveCustom("03_heal_bend_front.png", healTarget, yaw: 1.38f, pitch: 0.10f, dist: 38f, fovDeg: 34f);
            SaveCustom("04_heal_bend_side.png", healTarget, yaw: 0.15f, pitch: 0.06f, dist: 42f, fovDeg: 34f);

            // 3. 1P v_arms First-Person View (Rifle + Medkit with authentic 51 deg L4D2 game camera)
            state.ApplyCameraPreset(CameraPreset.FirstPersonArms);
            state.SetUseGame1PCamera(true);
            state.SetFirstPersonWeapon(ViewmodelWeaponKind.Rifle);
            state.SetFirstPersonAction(ViewmodelActionKind.Idle);
            state.SetPlaybackTime(0.25f);
            var fpRifleBmp = d3dSession.RenderViewportBitmap(state, 900, 675);
            File.WriteAllBytes(Path.Combine(outputDir, "05_1p_arms_rifle.png"), WicPngCodec.EncodeBitmapSourceToPng(fpRifleBmp));
            Console.WriteLine("[verify-v15] wrote 05_1p_arms_rifle.png");

            state.SetFirstPersonWeapon(ViewmodelWeaponKind.Medkit);
            state.SetFirstPersonAction(ViewmodelActionKind.Idle);
            state.SetPlaybackTime(0.25f);
            var fpMedkitBmp = d3dSession.RenderViewportBitmap(state, 900, 675);
            File.WriteAllBytes(Path.Combine(outputDir, "06_1p_arms_medkit.png"), WicPngCodec.EncodeBitmapSourceToPng(fpMedkitBmp));
            Console.WriteLine("[verify-v15] wrote 06_1p_arms_medkit.png");

            // 4. Offscreen WPF Topbar with Amber v0.15.0 Update-Ready Pill (ZERO Window.Show())
            state.ApplyCameraPreset(CameraPreset.FullBody);
            state.SelectSequenceByName("Idle_Standing_Rifle", 0.1f, 0f, 0f, autoPlay: false);
            var window = new MainWindow(state, offscreenMode: true);
            window.ShowUpdateReadyPill("0.15.0");
            byte[] ui1440 = window.CaptureOffscreenPng(1440, 900, d3dSession);
            File.WriteAllBytes(Path.Combine(outputDir, "07_ui_topbar_1440x900.png"), ui1440);
            Console.WriteLine($"[verify-v15] wrote 07_ui_topbar_1440x900.png ({ui1440.Length:N0} bytes)");

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[verify-v15] FAILED: {ex}");
            return 1;
        }
    }

    /// <summary>
    /// Strictly windowless v0.15.1 verification harness:
    /// 1) Loads a real avatar bundle, logs recommended 1P parts (incl. tight arm warmers), compiles True-MDL live preview;
    /// 2) Renders 1P Sniper (v_snip_military), 1P Rifle (v_rifle), 1P free-orbit arms, and 3P standing front;
    /// 3) Compiles a real VPK with Chinese outer filename and Chinese L4N $BodyGroup ("眼罩" 2-opt, "⭐穿搭" 3-opt)
    ///    and verifies compiled .mdl binary mstudiobodyparts_t UTF-8 bytes (E2 AD 90) & nummodels.
    /// Never calls Window.Show().
    /// </summary>
    private static int RunSilentVerifyV151(string bundlePath, string l4d2Dir, string outputDir)
    {
        try
        {
            Directory.CreateDirectory(outputDir);
            string isolatedProfilePath = Path.Combine(outputDir, ".verify-v151-profile.json");
            if (File.Exists(isolatedProfilePath))
                File.Delete(isolatedProfilePath);

            var state = new WorkbenchState(profilePathOverride: isolatedProfilePath)
            {
                ExternalL4d2ModelsRoot = l4d2Dir,
                SuppressAutoLiveMdlCompile = true
            };
            state.Options.TargetSurvivor = SurvivorKind.Rochelle;
            state.Options.GenerateFirstPersonArms = true;
            state.LoadFromFile(bundlePath);

            var rec1P = state.LoadedScene is not null
                ? Manikin.Core.Pipeline.AvatarRetargetPipeline.BuildFirstPersonRecommendedPartNames(state.LoadedScene)
                : [];
            Console.WriteLine($"[verify-v151] loaded '{Path.GetFileName(bundlePath)}' rec1P=[{string.Join(", ", rec1P)}]");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool ok = state.CompileLiveTrueMdlNowAsync().GetAwaiter().GetResult();
            sw.Stop();
            if (!ok || state.PreviewData is null)
            {
                Console.Error.WriteLine("[verify-v151] CompileLiveTrueMdlNowAsync returned false or null PreviewData.");
                return 2;
            }

            Console.WriteLine(
                $"[verify-v151] compiled in {sw.ElapsedMilliseconds}ms survivor={state.Options.TargetSurvivor} " +
                $"tris={state.VisibleTriangleCount:N0} vArmsTris={state.PreviewData.ViewmodelArmsPart?.TriangleCount ?? 0}");

            using var d3dSession = new OffscreenD3D11Session();
            state.SetShowHolsteredAttachments(false);

            // 1. 1P Sniper (v_sniper_military.mdl) in authentic 51 deg L4D2 game camera
            state.ApplyCameraPreset(CameraPreset.FirstPersonArms);
            state.SetUseGame1PCamera(true);
            state.SetFirstPersonWeapon(ViewmodelWeaponKind.Sniper);
            state.SetFirstPersonAction(ViewmodelActionKind.Idle);
            state.SetPlaybackTime(0.25f);
            Log1P("sniper", state);
            var fpSniperBmp = d3dSession.RenderViewportBitmap(state, 960, 540);
            File.WriteAllBytes(Path.Combine(outputDir, "01_1p_sniper_game.png"), WicPngCodec.EncodeBitmapSourceToPng(fpSniperBmp));
            Console.WriteLine("[verify-v151] wrote 01_1p_sniper_game.png");

            // 2. 1P Rifle (v_rifle.mdl) in authentic 51 deg L4D2 game camera
            state.SetFirstPersonWeapon(ViewmodelWeaponKind.Rifle);
            state.SetFirstPersonAction(ViewmodelActionKind.Idle);
            state.SetPlaybackTime(0.25f);
            Log1P("rifle", state);
            var fpRifleBmp = d3dSession.RenderViewportBitmap(state, 960, 540);
            File.WriteAllBytes(Path.Combine(outputDir, "02_1p_rifle_game.png"), WicPngCodec.EncodeBitmapSourceToPng(fpRifleBmp));
            Console.WriteLine("[verify-v151] wrote 02_1p_rifle_game.png");

            // 3. 1P Free-Orbit inspect of v_arms (shows clean mid-upper-arm cut & tight arm warmers)
            state.SetUseGame1PCamera(false);
            state.ApplyCameraPreset(CameraPreset.FirstPersonArms);
            var fpOrbitBmp = d3dSession.RenderViewportBitmap(state, 960, 540);
            File.WriteAllBytes(Path.Combine(outputDir, "03_1p_arms_orbit.png"), WicPngCodec.EncodeBitmapSourceToPng(fpOrbitBmp));
            Console.WriteLine("[verify-v151] wrote 03_1p_arms_orbit.png");

            static void Log1P(string tag, WorkbenchState st)
            {
                if (st.ActiveViewmodelPreview is not { } vmp)
                {
                    Console.WriteLine($"[verify-v151] 1P({tag}): ActiveViewmodelPreview=NULL");
                    return;
                }
                var skel = st.PreviewData?.RetargetedModel?.ViewmodelSkeleton;
                int rIdx = skel is not null ? skel.FindIndex(b => b.Name.Equals("ValveBiped.Bip01_R_Hand", StringComparison.OrdinalIgnoreCase)) : -1;
                int lIdx = skel is not null ? skel.FindIndex(b => b.Name.Equals("ValveBiped.Bip01_L_Hand", StringComparison.OrdinalIgnoreCase)) : -1;
                Vector3 rPos = (rIdx >= 0 && rIdx < vmp.ArmsBoneWorldMatrices.Length) ? vmp.ArmsBoneWorldMatrices[rIdx].Translation : Vector3.Zero;
                Vector3 lPos = (lIdx >= 0 && lIdx < vmp.ArmsBoneWorldMatrices.Length) ? vmp.ArmsBoneWorldMatrices[lIdx].Translation : Vector3.Zero;
                Console.WriteLine($"[verify-v151] 1P({tag}): realMdl={vmp.UsedRealL4d2Mdl} wVerts={vmp.WeaponMesh?.TriangleVertices.Count ?? 0} rHand={rPos} lHand={lPos} wPos={vmp.WeaponWorldTransform.Translation}");
            }

            // 4. 3P Standing Front
            state.ApplyCameraPreset(CameraPreset.FullBody);
            state.SelectSequenceByName("Idle_Standing_Rifle", 0.1f, 0f, 0f, autoPlay: false);
            var (visMin, visMax) = state.GetVisibleBounds();
            float height = Math.Max(40f, visMax.Z - visMin.Z);
            float midZ = (visMin.Z + visMax.Z) * 0.5f;
            var fullBmp = d3dSession.RenderCustomViewBitmap(
                state, 960, 540, new Vector3(0f, 0f, midZ + 1.0f), 1.42f, 0.05f, Math.Max(92f, height * 1.48f), 36f);
            File.WriteAllBytes(Path.Combine(outputDir, "04_3p_standing_front.png"), WicPngCodec.EncodeBitmapSourceToPng(fullBmp));
            Console.WriteLine("[verify-v151] wrote 04_3p_standing_front.png");

            // 5. Real compiler test: Chinese outer VPK name + Chinese L4N $BodyGroup ("眼罩" 2-opt, "⭐穿搭" 3-opt)
            if (state.LoadedScene is not null)
            {
                var scene = state.LoadedScene;
                var activeParts = scene.MeshParts.Where(p => p.DefaultActive && p.Vertices.Count >= 3).ToList();
                if (activeParts.Count >= 4)
                {
                    var exportOpts = state.CreateCompileOptionsSnapshot(autoPortraitPng: null);
                    exportOpts.TargetSurvivor = SurvivorKind.Rochelle;
                    exportOpts.AddonTitle = "信浓运动服1";
                    exportOpts.CustomL4d2RootPath = l4d2Dir;

                    // Pick 3 non-body parts for Chinese L4N $BodyGroup test: 1 single toggle ("眼罩") + 2 grouped ("穿搭" + blank = 3 options -> ⭐穿搭)
                    var nonBody = activeParts.Where(p => !rec1P.Contains(p.Name)).Take(3).ToList();
                    if (nonBody.Count >= 3)
                    {
                        exportOpts.PartModes[nonBody[0].Name] = PartExportMode.BodygroupToggle;
                        exportOpts.PartBodygroupGroups[nonBody[0].Name] = "眼罩";
                        exportOpts.PartBodygroupOptions[nonBody[0].Name] = 1;

                        exportOpts.PartModes[nonBody[1].Name] = PartExportMode.BodygroupToggle;
                        exportOpts.PartBodygroupGroups[nonBody[1].Name] = "穿搭";
                        exportOpts.PartBodygroupOptions[nonBody[1].Name] = 1;

                        exportOpts.PartModes[nonBody[2].Name] = PartExportMode.BodygroupToggle;
                        exportOpts.PartBodygroupGroups[nonBody[2].Name] = "穿搭";
                        exportOpts.PartBodygroupOptions[nonBody[2].Name] = 2;
                        exportOpts.BodygroupIncludeBlankOverrides["穿搭"] = true;
                    }

                    string vpkName = Manikin.Core.Compiler.ManikinConverter.BuildAddonVpkFileName(exportOpts.AddonTitle, exportOpts.TargetSurvivor, scene.Name);
                    string vpkOutPath = Path.Combine(outputDir, vpkName);
                    var report = state.Converter.ConvertToVpk(scene, vpkOutPath, exportOpts);
                    Console.WriteLine($"[verify-v151] VPK compile success={report.Success} compiler={report.CompilerUsed} file='{vpkName}' utf8Bytes={System.Text.Encoding.UTF8.GetByteCount(vpkName)}");
                    if (!report.Success)
                    {
                        Console.Error.WriteLine($"[verify-v151] VPK compile errors: {string.Join("; ", report.Errors)}");
                        return 3;
                    }

                    // Read back compiled .mdl binary mstudiobodyparts_t directly from the produced VPK
                    var vpkEntries = Manikin.Core.SourceEngine.SourceVpkReader.ListEntries(vpkOutPath);
                    string? mdlPath = vpkEntries
                        .FirstOrDefault(f => f.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) &&
                                             f.StartsWith("models/survivors/", StringComparison.OrdinalIgnoreCase) &&
                                             !f.Contains("manikin_prop_", StringComparison.OrdinalIgnoreCase));
                    if (mdlPath is not null && Manikin.Core.SourceEngine.SourceVpkReader.TryReadFromVpk(vpkOutPath, mdlPath, out byte[] mdlBytes))
                    {
                        int bpCount = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(mdlBytes.AsSpan(232, 4));
                        int bpOffset = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(mdlBytes.AsSpan(236, 4));
                        for (int bp = 0; bp < bpCount; bp++)
                        {
                            int bpo = bpOffset + bp * 16;
                            int szNameIdx = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(mdlBytes.AsSpan(bpo, 4));
                            int numModels = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(mdlBytes.AsSpan(bpo + 4, 4));
                            int nameStart = bpo + szNameIdx;
                            int nameLen = 0;
                            while (nameStart + nameLen < mdlBytes.Length && mdlBytes[nameStart + nameLen] != 0) nameLen++;
                            byte[] nameBytes = mdlBytes.AsSpan(nameStart, nameLen).ToArray();
                            string decoded = System.Text.Encoding.UTF8.GetString(nameBytes);
                            string hex = BitConverter.ToString(nameBytes);
                            Console.WriteLine($"[verify-v151] MDL bodypart[{bp}] nummodels={numModels} name='{decoded}' utf8={hex}");
                        }
                    }

                    // Also verify CompiledCharacterVpkLoader decodes UTF-8 bodypart names cleanly
                    var loadedVpk = Manikin.Core.SourceEngine.CompiledCharacterVpkLoader.LoadFromVpk(vpkOutPath);
                    var bgNames = loadedVpk.Parts
                        .Select(p => p.Name)
                        .Distinct()
                        .ToList();
                    Console.WriteLine($"[verify-v151] CompiledCharacterVpkLoader decoded parts=[{string.Join(", ", bgNames)}]");
                }
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[verify-v151] FAILED: {ex}");
            return 1;
        }
    }
}
