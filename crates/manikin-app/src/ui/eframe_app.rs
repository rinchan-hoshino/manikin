//! Official cross-platform `eframe` + `egui-wgpu` + `wgpu` desktop studio host and headless
//! `--verify-ui` 4-language + HiDPI PNG verification runner.

use std::path::{Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::sync::Arc;
use std::time::{Duration, Instant};

use eframe::egui_wgpu;
use eframe::wgpu;
use egui::{ColorImage, Modifiers, Pos2, RawInput, Rect, TextureHandle, TextureOptions, Vec2, ViewportId};
use glam::{Mat4, Quat, Vec2 as GVec2, Vec3 as GVec3};
use manikin_core::compiler::converter::RosterCompileItem;
use manikin_core::compiler::preview_session::LivePreviewCompileCache;
use manikin_core::compiler::ManikinConverter;
use manikin_core::models::{
    AvatarBone, AvatarMaterial, AvatarMeshPart, AvatarScene, AvatarSubMesh, AvatarTexture,
    AvatarVertex, BoneWeight4, HumanoidBone, PhysBoneChainSpec, SurvivorId, VoicePresetId,
    VoiceSelection,
};
use manikin_core::source_engine::ViewmodelWeaponKind;
use manikin_i18n::{ResolvedLanguage, TrKey, UiLanguage};

use crate::state::{
    BackgroundJobManager, JobCommand, ViewPersona, WorkbenchState, WorkspaceMode,
};
use crate::ui::app::{ManikinStudioApp, StudioAction, StudioRenderTextures};
use crate::ui::theme::PANEL_CLEAR_COLOR_F32;
use crate::ui::{
    load_app_icon_rgba, open_folder_in_file_manager, pick_directory, pick_executable_file,
    pick_portrait_image_file, pick_third_party_weapon_file, pick_unity_project_folder,
    pick_vpk_save_path,
};
use crate::wgpu_viewport::renderer::{
    build_device_descriptor, create_headless_wgpu_device, preferred_wgpu_backends,
    readback_rgba8_texture,
};
use crate::wgpu_viewport::{
    rgba_to_png_bytes, save_rgba_png, Portrait3DCaptureRequest, Viewport3DRenderer,
};

const VERIFY_UI_WIDTH: u32 = 1440;
const VERIFY_UI_HEIGHT: u32 = 900;
const VERIFY_COMPACT_WIDTH: u32 = 1280;
const VERIFY_COMPACT_HEIGHT: u32 = 720;

/// Attaches to the parent console process (if any) when `Manikin.exe` runs under
/// `windows_subsystem = "windows"` with CLI arguments so stdout/stderr print cleanly.
#[cfg(target_os = "windows")]
pub fn attach_parent_console_if_present() {
    use windows::Win32::System::Console::{AttachConsole, ATTACH_PARENT_PROCESS};
    unsafe {
        let _ = AttachConsole(ATTACH_PARENT_PROCESS);
    }
}

/// No-op on non-Windows platforms where stdout/stderr remain attached automatically.
#[cfg(not(target_os = "windows"))]
pub fn attach_parent_console_if_present() {}

/// Holds owned `egui::TextureHandle` instances for VGUI portrait previews so their backing
/// textures remain registered in `egui::Context` across frames.
#[derive(Default)]
struct PortraitTextureHandles {
    panel: Option<TextureHandle>,
    incap: Option<TextureHandle>,
    lobby: Option<TextureHandle>,
    select: Option<TextureHandle>,
    addonimage: Option<TextureHandle>,
}

/// Launches the official interactive `eframe` + `wgpu` desktop studio window.
pub fn run_native_window() -> Result<(), String> {
    let mut viewport = egui::ViewportBuilder::default()
        .with_title(format!("Manikin {}", env!("CARGO_PKG_VERSION")))
        .with_inner_size([1440.0, 900.0])
        .with_min_inner_size([1120.0, 720.0])
        .with_drag_and_drop(true);

    if let Ok((rgba, width, height)) = load_app_icon_rgba(64) {
        viewport = viewport.with_icon(Arc::new(egui::IconData {
            rgba,
            width,
            height,
        }));
    }

    let wgpu_options = egui_wgpu::WgpuConfiguration {
        supported_backends: preferred_wgpu_backends(),
        device_descriptor: Arc::new(build_device_descriptor),
        power_preference: wgpu::PowerPreference::HighPerformance,
        ..Default::default()
    };

    let options = eframe::NativeOptions {
        viewport,
        vsync: true,
        multisampling: 0,
        depth_buffer: 0,
        stencil_buffer: 0,
        hardware_acceleration: eframe::HardwareAcceleration::Preferred,
        renderer: eframe::Renderer::Wgpu,
        wgpu_options,
        ..Default::default()
    };

    eframe::run_native(
        "Manikin",
        options,
        Box::new(|cc| Ok(Box::new(EframeStudioHost::new(cc)?))),
    )
    .map_err(|err| format!("eframe native window failed: {err}"))
}

/// Interactive `eframe::App` host uniting `ManikinStudioApp`, the `wgpu` 3D anime viewport,
/// native HiDPI, Win11 dark title bar, drag-and-drop, and `rfd` dialogs.
pub struct EframeStudioHost {
    app: ManikinStudioApp,
    textures: StudioRenderTextures,
    _app_icon_handle: Option<TextureHandle>,
    portrait_handles: PortraitTextureHandles,
    viewport_renderer: Viewport3DRenderer,
    registered_viewport_generation: u64,
    last_frame_time: Instant,
    active_unity_project_dir: Option<PathBuf>,
}

impl EframeStudioHost {
    fn new(cc: &eframe::CreationContext<'_>) -> Result<Self, String> {
        // Enforce K-Lab Precision Dark Studio theme and native Win11 dark title bar.
        cc.egui_ctx.set_theme(egui::Theme::Dark);
        cc.egui_ctx
            .send_viewport_cmd(egui::ViewportCommand::SetTheme(egui::SystemTheme::Dark));

        let render_state = cc
            .wgpu_render_state
            .as_ref()
            .ok_or_else(|| "eframe wgpu RenderState was not initialized".to_owned())?;

        let viewport_renderer = Viewport3DRenderer::new(
            Arc::clone(&render_state.device),
            Arc::clone(&render_state.queue),
        );

        let mut wb = WorkbenchState::new(None);
        wb.updater.cleanup_leftover_files_async();
        wb.trigger_environment_scan();
        wb.updater.check_for_updates_async(false);

        let mut textures = StudioRenderTextures::default();
        let app_icon_handle = load_app_icon_texture(&cc.egui_ctx);
        if let Some(handle) = app_icon_handle.as_ref() {
            textures.app_icon = Some(handle.id());
        }

        Ok(Self {
            app: ManikinStudioApp::new(wb),
            textures,
            _app_icon_handle: app_icon_handle,
            portrait_handles: PortraitTextureHandles::default(),
            viewport_renderer,
            registered_viewport_generation: 0,
            last_frame_time: Instant::now(),
            active_unity_project_dir: None,
        })
    }

    fn handle_dropped_files(&mut self, ctx: &egui::Context) {
        let dropped = ctx.input(|i| i.raw.dropped_files.clone());
        let Some(path) = dropped.into_iter().find_map(|f| f.path) else {
            return;
        };

        if path.is_dir() {
            self.active_unity_project_dir = Some(path.clone());
            self.app.wb.trigger_discover_unity_avatars(path);
            return;
        }

        let ext = path
            .extension()
            .and_then(|s| s.to_str())
            .map(|s| s.to_ascii_lowercase())
            .unwrap_or_default();

        match ext.as_str() {
            "png" | "jpg" | "jpeg" | "webp" | "bmp" | "tga" => {
                let _ = self.app.wb.portraits.set_local_image_file(
                    &path,
                    &mut self.app.wb.options.portrait_settings,
                );
            }
            _ => {
                self.app.wb.trigger_import_avatar(path, None, false);
            }
        }
    }

    fn sync_viewport_native_texture(&mut self, render_state: &egui_wgpu::RenderState) {
        let Some(view) = self.viewport_renderer.egui_texture_view() else {
            return;
        };
        let generation = self.viewport_renderer.target_generation();

        match self.textures.viewport_texture {
            None => {
                let mut renderer = render_state.renderer.write();
                let id = renderer.register_native_texture(
                    &render_state.device,
                    view,
                    wgpu::FilterMode::Linear,
                );
                self.textures.viewport_texture = Some(id);
                self.registered_viewport_generation = generation;
            }
            Some(existing_id) if self.registered_viewport_generation != generation => {
                let mut renderer = render_state.renderer.write();
                renderer.update_egui_texture_from_wgpu_texture(
                    &render_state.device,
                    view,
                    wgpu::FilterMode::Linear,
                    existing_id,
                );
                self.registered_viewport_generation = generation;
            }
            Some(_) => {}
        }
    }

    fn handle_studio_action(&mut self, action: StudioAction) {
        match action {
            StudioAction::OpenUnityProjectDialog => {
                if let Some(dir) = pick_unity_project_folder() {
                    self.active_unity_project_dir = Some(dir.clone());
                    self.app.wb.trigger_discover_unity_avatars(dir);
                }
            }
            StudioAction::ImportSelectedUnityAvatar(entry_id) => {
                if let Some(dir) = self.active_unity_project_dir.clone() {
                    self.app
                        .wb
                        .trigger_import_avatar(dir, Some(entry_id), false);
                }
            }
            StudioAction::LoadThirdPartyWeaponDialog => {
                if let Some(path) = pick_third_party_weapon_file() {
                    let ext = path
                        .extension()
                        .and_then(|s| s.to_str())
                        .map(|s| s.to_ascii_lowercase())
                        .unwrap_or_default();
                    match ext.as_str() {
                        "vpk" => match self.app.wb.preview.register_third_party_vpk(&path) {
                            Ok(entries) => {
                                if let Some(first) = entries.first() {
                                    self.app
                                        .wb
                                        .preview
                                        .select_weapon_manual(Some(first.id.clone()));
                                    self.app.wb.preview.active_weapon_bundle = None;
                                    self.app.wb.viewport.mark_pose_dirty();
                                }
                                self.app.wb.append_log(format!(
                                    "[weapon] Loaded {} third-party model(s) from {}",
                                    entries.len(),
                                    path.display()
                                ));
                            }
                            Err(err) => {
                                self.app.wb.append_log(format!(
                                    "[weapon] Failed to scan {}: {err}",
                                    path.display()
                                ));
                            }
                        },
                        "mdl" => match self.app.wb.preview.register_loose_mdl(&path) {
                            Ok(entry) => {
                                self.app
                                    .wb
                                    .preview
                                    .select_weapon_manual(Some(entry.id.clone()));
                                self.app.wb.preview.active_weapon_bundle = None;
                                self.app.wb.viewport.mark_pose_dirty();
                                self.app.wb.append_log(format!(
                                    "[weapon] Loaded loose MDL: {}",
                                    path.display()
                                ));
                            }
                            Err(err) => {
                                self.app.wb.append_log(format!(
                                    "[weapon] Failed to load {}: {err}",
                                    path.display()
                                ));
                            }
                        },
                        _ => {}
                    }
                }
            }
            StudioAction::Capture3DPortrait => {
                let req = Portrait3DCaptureRequest {
                    framing_preset: self.app.wb.options.portrait_settings.camera_framing_preset,
                    include_current_pose_and_expression: true,
                    ..Default::default()
                };
                if let Ok(png) = self.viewport_renderer.render_vgui_portrait_png(
                    &self.app.wb.viewport.state,
                    &req,
                    512,
                ) {
                    self.app.wb.portraits.set_captured_3d_png(
                        png,
                        &mut self.app.wb.options.portrait_settings,
                    );
                }
            }
            StudioAction::ChooseCustomPortraitImageDialog => {
                if let Some(path) = pick_portrait_image_file() {
                    let _ = self.app.wb.portraits.set_local_image_file(
                        &path,
                        &mut self.app.wb.options.portrait_settings,
                    );
                }
            }
            StudioAction::ChooseCustomPanelPortraitImageDialog => {
                if let Some(path) = pick_portrait_image_file() {
                    let _ = self.app.wb.portraits.set_custom_panel_image_file(
                        &path,
                        &mut self.app.wb.options.portrait_settings,
                    );
                }
            }
            StudioAction::ChooseCustomIncapPortraitImageDialog => {
                if let Some(path) = pick_portrait_image_file() {
                    let _ = self.app.wb.portraits.set_custom_incap_image_file(
                        &path,
                        &mut self.app.wb.options.portrait_settings,
                    );
                }
            }
            StudioAction::ChooseCustomVoiceFolderDialog => {
                let title = self.app.wb.tr(TrKey::UiVoiceCustomChooseFolder).to_owned();
                if let Some(dir) = pick_directory(&title) {
                    self.app.wb.set_custom_voice_dir(Some(dir));
                }
            }
            StudioAction::OpenCustomVoiceFolder(dir) => {
                open_folder_in_file_manager(&dir);
            }
            StudioAction::ExportSingleVpkDialog => {
                let default_name = format!(
                    "manikin_{}.vpk",
                    self.app.wb.active_survivor.codename()
                );
                if let Some(out_path) = pick_vpk_save_path(&default_name) {
                    let install = self.app.wb.install_after_export;
                    self.app.wb.trigger_export_single_vpk(out_path, install);
                }
            }
            StudioAction::ExportAllEightDialog => {
                if let Some(dir) = pick_directory("Select All-8 Survivors Export Folder") {
                    let install = self.app.wb.install_after_export;
                    self.app.wb.trigger_export_all_eight(dir, install);
                }
            }
            StudioAction::InstallToL4d2Addons => {
                let temp_vpk = std::env::temp_dir().join(format!(
                    "manikin_{}.vpk",
                    self.app.wb.active_survivor.codename()
                ));
                self.app.wb.trigger_export_single_vpk(temp_vpk, true);
            }
            StudioAction::ExportRosterBatchDialog => {
                if let Some(dir) = pick_directory("Select Roster Export Folder") {
                    if let Some(active_scene) = self.app.wb.loaded_scene.clone() {
                        let base_opts = self.app.wb.effective_export_options();
                        let bindings = self
                            .app
                            .wb
                            .roster
                            .ordered_enabled_bindings(&mut self.app.wb.profile);
                        let items: Vec<RosterCompileItem> = bindings
                            .into_iter()
                            .map(|b| {
                                let mut opts = base_opts.clone();
                                b.options_preset.apply_to_retarget_options(&mut opts, true);
                                opts.target_survivor = b.survivor;
                                if let Some(custom_dir) = b
                                    .custom_voice_dir
                                    .as_deref()
                                    .map(str::trim)
                                    .filter(|s| !s.is_empty())
                                {
                                    opts.set_voice_selection(VoiceSelection::CustomFolder(
                                        PathBuf::from(custom_dir),
                                    ));
                                } else {
                                    opts.set_voice_selection(VoiceSelection::Preset(
                                        b.voice_preset_id,
                                    ));
                                }
                                let display_name = if !b.avatar_display_name.trim().is_empty() {
                                    b.avatar_display_name
                                } else {
                                    active_scene.name.clone()
                                };
                                RosterCompileItem {
                                    survivor: b.survivor,
                                    scene: active_scene.clone(),
                                    options: opts,
                                    display_name,
                                }
                            })
                            .collect();
                        if !items.is_empty() {
                            let install = self.app.wb.install_after_export;
                            self.app.wb.trigger_export_roster_batch(items, dir, install);
                        }
                    }
                }
            }
            StudioAction::RunPreflightAndConflictScan => {
                self.app.wb.trigger_preflight_analysis();
            }
            StudioAction::BrowseCustomUnityExeDialog => {
                if let Some(path) = pick_executable_file("Locate Unity.exe") {
                    self.app.wb.custom_unity_exe_path = Some(path);
                    self.app.wb.trigger_environment_scan();
                }
            }
            StudioAction::BrowseCustomL4d2RootDialog => {
                if let Some(dir) = pick_directory("Locate Left 4 Dead 2 Folder") {
                    self.app.wb.custom_l4d2_root = Some(dir);
                    manikin_core::source_engine::ViewmodelPreviewEvaluator::invalidate_cache();
                    self.app.wb.sync_preview_catalogs();
                    self.app.wb.viewport.mark_pose_dirty();
                    self.app.wb.trigger_environment_scan();
                }
            }
            StudioAction::BrowseCustomNekomdlDialog => {
                if let Some(path) = pick_executable_file("Locate nekomdl.exe") {
                    self.app.wb.custom_nekomdl_path = Some(path);
                    self.app.wb.trigger_environment_scan();
                }
            }
            StudioAction::ApplyStagedUpdate => {
                let _ = self.app.wb.updater.apply_and_restart();
            }
        }
    }
}

impl eframe::App for EframeStudioHost {
    fn update(&mut self, ctx: &egui::Context, frame: &mut eframe::Frame) {
        let now = Instant::now();
        let dt = (now - self.last_frame_time).as_secs_f32().clamp(0.0, 0.1);
        self.last_frame_time = now;

        self.app.tick(dt);
        self.handle_dropped_files(ctx);

        // 0. Automatically capture a default 512x512 transparent 3D bust portrait whenever a
        //    model finishes loading or survivor switches and auto_3d_capture_needed is set.
        if self.app.wb.portraits.auto_3d_capture_needed && self.app.wb.viewport.state.has_model() {
            let req = Portrait3DCaptureRequest {
                framing_preset: self.app.wb.options.portrait_settings.camera_framing_preset,
                include_current_pose_and_expression: true,
                ..Default::default()
            };
            match self.viewport_renderer.render_vgui_portrait_png(
                &self.app.wb.viewport.state,
                &req,
                512,
            ) {
                Ok(png) => self.app.wb.portraits.set_auto_3d_png(png),
                Err(_) => self.app.wb.portraits.auto_3d_capture_needed = false,
            }
        }

        // 1. Upload any dirty VGUI portrait RGBA images via egui's managed texture loader.
        sync_portrait_textures(ctx, &mut self.app, &mut self.textures, &mut self.portrait_handles);

        // 2. Render 3D viewport at native physical HiDPI pixel resolution and sync wgpu view.
        let prev_vp_rect = self.app.last_viewport_rect_points;
        let ppp = ctx.pixels_per_point().clamp(0.5, 4.0);
        let screen_rect = ctx.screen_rect();
        let max_w = (screen_rect.width() * ppp).round().max(128.0) as u32;
        let max_h = (screen_rect.height() * ppp).round().max(128.0) as u32;
        let (vw, vh) = desired_viewport_pixels(prev_vp_rect, ppp, max_w, max_h);

        if self
            .viewport_renderer
            .render_viewport(&mut self.app.wb.viewport, vw, vh)
            .is_ok()
        {
            if let Some(render_state) = frame.wgpu_render_state() {
                self.sync_viewport_native_texture(render_state);
            }
        }

        // 3. Render the 4-zone Studio UI.
        let frame_out = self.app.render_ui(ctx, &self.textures);

        // 4. Execute any platform/IO actions emitted by panels.
        for action in frame_out.actions {
            self.handle_studio_action(action);
        }

        // 5. Schedule follow-up repaints cleanly (immediate on resize/camera interaction/dirty pose,
        //    60fps while animating or busy, 10Hz idle poll for background worker events).
        if prev_vp_rect != self.app.last_viewport_rect_points
            || frame_out.viewport.camera_interacted
            || self.app.wb.viewport.is_pose_dirty()
        {
            ctx.request_repaint();
        } else if self.app.needs_continuous_redraw() {
            ctx.request_repaint_after(Duration::from_millis(16));
        } else {
            ctx.request_repaint_after(Duration::from_millis(100));
        }
    }

    fn on_exit(&mut self) {
        let _ = self.app.wb.save_profile();
        self.app.wb.updater.try_apply_silently_on_exit();
    }
}

/// Runs cross-platform headless `wgpu` + `egui_wgpu` full-window Plan A studio UI verification:
/// - 4-language (`En`, `ZhCn`, `ZhTw`, `Ja`) smoke frame verification across all 5 workspace modes
/// - 6 GPU-rendered PNG captures:
///   1. Mode ① `Assembly` (`1440×900` or custom `--verify-size`)
///   2. Mode ② `Preview3D` 1P weapon view + 56px bottom strip (`1440×900`)
///   3. Mode ③ `Portrait` 4-slot VGUI studio (`1440×900`)
///   4. Mode ④ `Voice` tri-state voice studio (`1440×900`)
///   5. Mode ⑤ `Export` preflight/env/export studio (`1440×900`)
///   6. 720p compact resolution (`1280×720`, Mode ② `Preview3D` 1P)
///
/// Optional environment overrides (no private paths hardcoded in source):
/// - `MANIKIN_VERIFY_L4D2_ROOT`: custom L4D2 root directory for 1,000+ animation & 1P weapon catalogs
/// - `MANIKIN_VERIFY_CUSTOM_VOICE_DIR`: custom voice folder for Voice mode verification
/// - `MANIKIN_VERIFY_LANG`: `en` | `zh-CN` | `zh-TW` | `ja` (default: `zh-CN`)
pub fn run_verify_ui(
    out_dir: &Path,
    bundle_path: Option<&Path>,
    dpi_scale: f32,
    physical_size: Option<(u32, u32)>,
) -> Result<Vec<PathBuf>, String> {
    let dpi_scale = dpi_scale.clamp(0.5, 4.0);
    let (base_width_px, base_height_px) = match physical_size {
        Some((w, h)) => (w.max(320), h.max(240)),
        None if (dpi_scale - 1.0).abs() > 0.001 => (
            (VERIFY_UI_WIDTH as f32 * dpi_scale).round() as u32,
            (VERIFY_UI_HEIGHT as f32 * dpi_scale).round() as u32,
        ),
        None => (VERIFY_UI_WIDTH, VERIFY_UI_HEIGHT),
    };
    let (compact_width_px, compact_height_px) = (
        (VERIFY_COMPACT_WIDTH as f32 * dpi_scale).round() as u32,
        (VERIFY_COMPACT_HEIGHT as f32 * dpi_scale).round() as u32,
    );

    let capture_lang = match std::env::var("MANIKIN_VERIFY_LANG")
        .unwrap_or_default()
        .trim()
        .to_ascii_lowercase()
        .as_str()
    {
        "en" => UiLanguage::En,
        "zh-tw" | "zhtw" => UiLanguage::ZhTw,
        "ja" | "jp" => UiLanguage::Ja,
        _ => UiLanguage::ZhCn,
    };

    std::fs::create_dir_all(out_dir).map_err(|e| {
        format!(
            "Failed to create verify-ui output dir {}: {e}",
            out_dir.display()
        )
    })?;

    let temp_root = std::env::temp_dir().join(format!("manikin-verify-ui-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&temp_root);
    std::fs::create_dir_all(&temp_root)
        .map_err(|e| format!("Failed to create isolated verify-ui temp dir: {e}"))?;

    let profile_path = temp_root.join("workspace-profile.json");
    let preview_sandbox = temp_root.join("live-preview");

    let (device, queue, _adapter_info) = create_headless_wgpu_device()
        .map_err(|e| format!("Failed to initialize headless wgpu device: {e}"))?;
    let mut viewport_renderer =
        Viewport3DRenderer::new(Arc::clone(&device), Arc::clone(&queue));
    let mut egui_renderer = egui_wgpu::Renderer::new(
        &device,
        wgpu::TextureFormat::Rgba8UnormSrgb,
        None,
        1,
        false,
    );

    let wb = WorkbenchState::new_with_dirs(Some(profile_path), None, None, None);
    let mut app = ManikinStudioApp::new(wb);
    if let Ok(l4d2_root_str) = std::env::var("MANIKIN_VERIFY_L4D2_ROOT") {
        let trimmed = l4d2_root_str.trim();
        if !trimmed.is_empty() {
            app.wb.custom_l4d2_root = Some(PathBuf::from(trimmed));
            manikin_core::source_engine::ViewmodelPreviewEvaluator::invalidate_cache();
        }
    }
    app.wb.select_survivor(SurvivorId::Rochelle);

    let egui_ctx = egui::Context::default();
    egui_ctx.set_theme(egui::Theme::Dark);

    let mut textures = StudioRenderTextures::default();
    let _app_icon_handle = load_app_icon_texture(&egui_ctx);
    if let Some(handle) = _app_icon_handle.as_ref() {
        textures.app_icon = Some(handle.id());
    }
    let mut portrait_handles = PortraitTextureHandles::default();
    let mut registered_viewport_generation = 0u64;

    // 1. Run synchronous Environment Doctor + Bundle/VPK Import (or synthetic scene) + Preflight.
    let mut cache = LivePreviewCompileCache::new();
    let cancel = AtomicBool::new(false);

    let env_events = BackgroundJobManager::run_command_blocking(
        1,
        JobCommand::RunEnvironmentDoctor {
            lang: ResolvedLanguage::En,
            unity_project_path: None,
            custom_unity_exe_path: app.wb.custom_unity_exe_path.clone(),
            custom_l4d2_root: app.wb.custom_l4d2_root.clone(),
            custom_nekomdl_path: app.wb.custom_nekomdl_path.clone(),
            probe_addons_write: false,
        },
        &mut cache,
        &cancel,
    );
    for ev in env_events {
        app.wb.apply_job_event(ev);
    }
    app.wb.sync_preview_catalogs();

    if let Some(path) = bundle_path {
        let is_vpk = path
            .extension()
            .and_then(|s| s.to_str())
            .is_some_and(|ext| ext.eq_ignore_ascii_case("vpk"));
        if is_vpk {
            app.wb
                .viewport
                .load_compiled_vpk(path, None, None)
                .map_err(|e| format!("Failed to load compiled VPK {}: {e}", path.display()))?;
            let companion_scene = build_verify_scene_from_compiled_viewport(path, &app.wb.viewport.state);
            let converter = ManikinConverter::with_language(app.wb.resolved_language);
            let inspect = converter.inspect_scene(&companion_scene);
            app.wb.options.addon_title = companion_scene.name.clone();
            app.wb.loaded_scene = Some(companion_scene.clone());
            app.wb.loaded_source_path = Some(path.to_path_buf());
            app.wb.inspect_result = Some(inspect);
            app.wb.portraits.request_auto_3d_capture();
            app.wb.portraits.mark_dirty();
            app.wb.sync_roster_matrix();

            let opts = app.wb.effective_export_options();
            let addons_dir = app
                .wb
                .env_info
                .as_ref()
                .and_then(|i| i.addons_dir.as_deref().map(PathBuf::from));
            let diag_events = BackgroundJobManager::run_command_blocking(
                2,
                JobCommand::RunPreflightAnalysis {
                    lang: app.wb.resolved_language,
                    scene: companion_scene,
                    options: opts,
                    l4d2_addons_dir: addons_dir,
                    ignore_vpk_path: None,
                },
                &mut cache,
                &cancel,
            );
            for ev in diag_events {
                app.wb.apply_job_event(ev);
            }
        } else {
            let convert_opts = app.wb.effective_export_options();
            let addons_dir = app
                .wb
                .env_info
                .as_ref()
                .and_then(|i| i.addons_dir.as_deref().map(PathBuf::from));
            let import_events = BackgroundJobManager::run_command_blocking(
                2,
                JobCommand::ImportAvatar {
                    lang: ResolvedLanguage::En,
                    input_path: path.to_path_buf(),
                    entry_id: None,
                    custom_unity_exe_path: app.wb.custom_unity_exe_path.clone(),
                    force_rebake: false,
                    options: convert_opts,
                    l4d2_addons_dir: addons_dir,
                },
                &mut cache,
                &cancel,
            );
            for ev in import_events {
                app.wb.apply_job_event(ev);
            }

            // Best-effort live MDL preview compilation when a compiler is available.
            if let Some(scene) = app.wb.loaded_scene.clone() {
                let live_opts = app.wb.effective_export_options();
                let preview_events = BackgroundJobManager::run_command_blocking(
                    3,
                    JobCommand::CompileLivePreview {
                        lang: ResolvedLanguage::En,
                        scene,
                        options: live_opts,
                        sandbox_dir: preview_sandbox,
                    },
                    &mut cache,
                    &cancel,
                );
                for ev in preview_events {
                    app.wb.apply_job_event(ev);
                }
            }
        }
    } else {
        let synthetic = build_verify_synthetic_avatar("KikyoPreview");
        app.wb.load_scene_direct(synthetic, None);
        if let Some(scene) = app.wb.loaded_scene.clone() {
            let opts = app.wb.effective_export_options();
            let addons_dir = app
                .wb
                .env_info
                .as_ref()
                .and_then(|i| i.addons_dir.as_deref().map(PathBuf::from));
            let diag_events = BackgroundJobManager::run_command_blocking(
                2,
                JobCommand::RunPreflightAnalysis {
                    lang: ResolvedLanguage::En,
                    scene,
                    options: opts,
                    l4d2_addons_dir: addons_dir,
                    ignore_vpk_path: None,
                },
                &mut cache,
                &cancel,
            );
            for ev in diag_events {
                app.wb.apply_job_event(ev);
            }
        }
    }

    // Select Rochelle (producer) + MatureSister so staged voice assets show live green badge,
    // or activate a custom voice folder when MANIKIN_VERIFY_CUSTOM_VOICE_DIR is provided.
    app.wb.select_survivor(SurvivorId::Rochelle);
    if let Ok(custom_dir_str) = std::env::var("MANIKIN_VERIFY_CUSTOM_VOICE_DIR") {
        let trimmed = custom_dir_str.trim();
        if !trimmed.is_empty() {
            let custom_dir = PathBuf::from(trimmed);
            app.wb.set_custom_voice_dir(Some(custom_dir.clone()));
            app.wb
                .voice_audition
                .set_custom_scan_sync(&custom_dir, SurvivorId::Rochelle);
        } else {
            app.wb.set_voice_preset(VoicePresetId::MatureSister);
        }
    } else {
        app.wb.set_voice_preset(VoicePresetId::MatureSister);
    }
    app.wb.bind_current_scene_to_active_survivor();
    app.wb.sync_preview_catalogs();

    // Evaluate initial frame via the real interactive tick path and capture authentic 512px 3D portrait.
    app.tick(0.016);
    if app.wb.viewport.state.has_model() {
        let cap_req = Portrait3DCaptureRequest {
            framing_preset: app.wb.options.portrait_settings.camera_framing_preset,
            include_current_pose_and_expression: true,
            ..Default::default()
        };
        if let Ok(png_bytes) =
            viewport_renderer.render_vgui_portrait_png(&app.wb.viewport.state, &cap_req, 512)
        {
            app.wb.portraits.set_auto_3d_png(png_bytes);
        }
    }

    // 2. Run 4-language (En, ZhCn, ZhTw, Ja) smoke verification across all 5 Plan A modes.
    for lang in [
        UiLanguage::En,
        UiLanguage::ZhCn,
        UiLanguage::ZhTw,
        UiLanguage::Ja,
    ] {
        app.wb.set_ui_language(lang);
        for mode in [
            WorkspaceMode::Assembly,
            WorkspaceMode::Preview3D,
            WorkspaceMode::Portrait,
            WorkspaceMode::Voice,
            WorkspaceMode::Export,
        ] {
            app.wb.workspace_mode = mode;
            if mode == WorkspaceMode::Preview3D {
                app.wb.set_view_persona(ViewPersona::FirstPerson1P);
                app.wb.viewport.set_viewmodel_weapon(ViewmodelWeaponKind::Rifle);
            } else {
                app.wb.set_view_persona(ViewPersona::ThirdPerson3P);
            }
            app.tick(0.016);
            sync_portrait_textures(&egui_ctx, &mut app, &mut textures, &mut portrait_handles);
            let raw_input = build_offscreen_raw_input(base_width_px, base_height_px, dpi_scale);
            let full_output = egui_ctx.run(raw_input, |ctx| {
                let _ = app.render_ui(ctx, &textures);
            });
            for (id, delta) in &full_output.textures_delta.set {
                egui_renderer.update_texture(&device, &queue, *id, delta);
            }
            for id in &full_output.textures_delta.free {
                egui_renderer.free_texture(id);
            }
            if full_output.shapes.is_empty() {
                return Err(format!(
                    "4-language smoke verification produced empty UI shapes for {lang:?} / {mode:?}"
                ));
            }
        }
        println!("Smoke OK: {lang:?} (all 5 Plan A modes)");
    }

    // Select an official rifle weapon if available in the preview catalog for 1P weapon shots.
    let rifle_weapon_id = app
        .wb
        .preview
        .filtered_weapons()
        .into_iter()
        .find(|w| w.id.to_ascii_lowercase().contains("rifle"))
        .or_else(|| app.wb.preview.filtered_weapons().into_iter().next())
        .map(|w| w.id.clone());

    // 3. Capture the 6 Plan A verification panels.
    let shots: Vec<(
        &str,
        UiLanguage,
        WorkspaceMode,
        Option<ViewmodelWeaponKind>,
        u32,
        u32,
        f32,
    )> = vec![
        (
            "panel1_assembly_1440x900.png",
            capture_lang,
            WorkspaceMode::Assembly,
            None,
            base_width_px,
            base_height_px,
            dpi_scale,
        ),
        (
            "panel2_preview3d_1p_1440x900.png",
            capture_lang,
            WorkspaceMode::Preview3D,
            Some(ViewmodelWeaponKind::Rifle),
            base_width_px,
            base_height_px,
            dpi_scale,
        ),
        (
            "panel3_portrait_1440x900.png",
            capture_lang,
            WorkspaceMode::Portrait,
            None,
            base_width_px,
            base_height_px,
            dpi_scale,
        ),
        (
            "panel4_voice_1440x900.png",
            capture_lang,
            WorkspaceMode::Voice,
            None,
            base_width_px,
            base_height_px,
            dpi_scale,
        ),
        (
            "panel5_export_1440x900.png",
            capture_lang,
            WorkspaceMode::Export,
            None,
            base_width_px,
            base_height_px,
            dpi_scale,
        ),
        (
            "panel6_compact_720p_1280x720.png",
            capture_lang,
            WorkspaceMode::Preview3D,
            Some(ViewmodelWeaponKind::Rifle),
            compact_width_px,
            compact_height_px,
            dpi_scale,
        ),
    ];

    let mut written = Vec::with_capacity(shots.len());
    for (filename, lang, mode, vm_weapon, shot_w, shot_h, shot_dpi) in shots {
        app.wb.set_ui_language(lang);
        app.wb.workspace_mode = mode;
        if let Some(weapon) = vm_weapon {
            app.wb.set_view_persona(ViewPersona::FirstPerson1P);
            app.wb.viewport.set_viewmodel_weapon(weapon);
            if let Some(ref wid) = rifle_weapon_id {
                app.wb.preview.select_weapon_manual(Some(wid.clone()));
            }
        } else {
            app.wb.set_view_persona(ViewPersona::ThirdPerson3P);
        }

        // Re-run environment doctor and preflight diagnostics in target language when capturing Export mode.
        if mode == WorkspaceMode::Export {
            let env_events = BackgroundJobManager::run_command_blocking(
                9,
                JobCommand::RunEnvironmentDoctor {
                    lang: app.wb.resolved_language,
                    unity_project_path: None,
                    custom_unity_exe_path: app.wb.custom_unity_exe_path.clone(),
                    custom_l4d2_root: app.wb.custom_l4d2_root.clone(),
                    custom_nekomdl_path: app.wb.custom_nekomdl_path.clone(),
                    probe_addons_write: false,
                },
                &mut cache,
                &cancel,
            );
            for ev in env_events {
                app.wb.apply_job_event(ev);
            }
            if let Some(scene) = app.wb.loaded_scene.clone() {
                let opts = app.wb.effective_export_options();
                let addons_dir = app
                    .wb
                    .env_info
                    .as_ref()
                    .and_then(|i| i.addons_dir.as_deref().map(PathBuf::from));
                let diag_events = BackgroundJobManager::run_command_blocking(
                    10,
                    JobCommand::RunPreflightAnalysis {
                        lang: app.wb.resolved_language,
                        scene,
                        options: opts,
                        l4d2_addons_dir: addons_dir,
                        ignore_vpk_path: None,
                    },
                    &mut cache,
                    &cancel,
                );
                for ev in diag_events {
                    app.wb.apply_job_event(ev);
                }
            }
        }

        // Drive pose/viewmodel evaluation strictly through the real interactive tick(0.016) path.
        app.tick(0.016);
        // Reset measured viewport rect when switching resolution/DPI so warmup converges cleanly.
        app.last_viewport_rect_points = None;

        let out_path = out_dir.join(filename);
        render_offscreen_studio_png(
            &device,
            &queue,
            &mut egui_renderer,
            &mut viewport_renderer,
            &egui_ctx,
            &mut app,
            &mut textures,
            &mut portrait_handles,
            &mut registered_viewport_generation,
            shot_w,
            shot_h,
            shot_dpi,
            &out_path,
        )?;
        written.push(out_path);
    }

    let _ = std::fs::remove_dir_all(&temp_root);
    Ok(written)
}

#[allow(clippy::too_many_arguments)]
fn render_offscreen_studio_png(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    egui_renderer: &mut egui_wgpu::Renderer,
    viewport_renderer: &mut Viewport3DRenderer,
    egui_ctx: &egui::Context,
    app: &mut ManikinStudioApp,
    textures: &mut StudioRenderTextures,
    portrait_handles: &mut PortraitTextureHandles,
    registered_viewport_generation: &mut u64,
    width_px: u32,
    height_px: u32,
    dpi_scale: f32,
    out_path: &Path,
) -> Result<(), String> {
    let target_tex = device.create_texture(&wgpu::TextureDescriptor {
        label: Some("manikin_verify_ui_target"),
        size: wgpu::Extent3d {
            width: width_px,
            height: height_px,
            depth_or_array_layers: 1,
        },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format: wgpu::TextureFormat::Rgba8UnormSrgb,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    });
    let target_view = target_tex.create_view(&wgpu::TextureViewDescriptor::default());

    sync_portrait_textures(egui_ctx, app, textures, portrait_handles);

    let clear_color = wgpu::Color {
        r: srgb_to_linear(PANEL_CLEAR_COLOR_F32[0]) as f64,
        g: srgb_to_linear(PANEL_CLEAR_COLOR_F32[1]) as f64,
        b: srgb_to_linear(PANEL_CLEAR_COLOR_F32[2]) as f64,
        a: PANEL_CLEAR_COLOR_F32[3] as f64,
    };

    // Warm up 2 frames so font atlas uploads and HiDPI viewport rect layout converge before capture.
    for frame_idx in 0..3 {
        let (vw, vh) =
            desired_viewport_pixels(app.last_viewport_rect_points, dpi_scale, width_px, height_px);
        viewport_renderer
            .render_viewport(&mut app.wb.viewport, vw, vh)
            .map_err(|e| format!("3D viewport offscreen render failed: {e}"))?;

        if let Some(view) = viewport_renderer.egui_texture_view() {
            let gen = viewport_renderer.target_generation();
            match textures.viewport_texture {
                None => {
                    let id = egui_renderer.register_native_texture(
                        device,
                        view,
                        wgpu::FilterMode::Linear,
                    );
                    textures.viewport_texture = Some(id);
                    *registered_viewport_generation = gen;
                }
                Some(existing_id) if *registered_viewport_generation != gen => {
                    egui_renderer.update_egui_texture_from_wgpu_texture(
                        device,
                        view,
                        wgpu::FilterMode::Linear,
                        existing_id,
                    );
                    *registered_viewport_generation = gen;
                }
                Some(_) => {}
            }
        }

        let raw_input = build_offscreen_raw_input(width_px, height_px, dpi_scale);
        let full_output = egui_ctx.run(raw_input, |ctx| {
            let _ = app.render_ui(ctx, textures);
        });

        for (id, delta) in &full_output.textures_delta.set {
            egui_renderer.update_texture(device, queue, *id, delta);
        }

        let primitives = egui_ctx.tessellate(full_output.shapes, full_output.pixels_per_point);
        let screen_desc = egui_wgpu::ScreenDescriptor {
            size_in_pixels: [width_px, height_px],
            pixels_per_point: full_output.pixels_per_point,
        };

        let mut encoder = device.create_command_encoder(&wgpu::CommandEncoderDescriptor {
            label: Some("manikin_verify_ui_encoder"),
        });
        let extra_cmds =
            egui_renderer.update_buffers(device, queue, &mut encoder, &primitives, &screen_desc);

        {
            let render_pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("manikin_verify_ui_pass"),
                color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                    view: &target_view,
                    resolve_target: None,
                    ops: wgpu::Operations {
                        load: wgpu::LoadOp::Clear(clear_color),
                        store: wgpu::StoreOp::Store,
                    },
                })],
                depth_stencil_attachment: None,
                occlusion_query_set: None,
                timestamp_writes: None,
            });
            let mut render_pass = render_pass.forget_lifetime();
            egui_renderer.render(&mut render_pass, &primitives, &screen_desc);
        }

        queue.submit(extra_cmds.into_iter().chain(std::iter::once(encoder.finish())));

        for id in &full_output.textures_delta.free {
            egui_renderer.free_texture(id);
        }

        if frame_idx == 2 {
            let img = readback_rgba8_texture(device, queue, &target_tex, width_px, height_px)
                .map_err(|e| format!("Offscreen readback failed for {}: {e}", out_path.display()))?;
            save_rgba_png(&img, out_path).map_err(|e| {
                format!("Failed to save verify-ui PNG {}: {e}", out_path.display())
            })?;
        }
    }

    Ok(())
}

fn build_offscreen_raw_input(width_px: u32, height_px: u32, native_ppp: f32) -> RawInput {
    let native_ppp = native_ppp.clamp(0.5, 4.0);
    let screen_size_pts = Vec2::new(
        width_px.max(1) as f32 / native_ppp,
        height_px.max(1) as f32 / native_ppp,
    );
    let mut raw_input = RawInput {
        screen_rect: Some(Rect::from_min_size(Pos2::ZERO, screen_size_pts)),
        max_texture_side: Some(8192),
        predicted_dt: 1.0 / 60.0,
        modifiers: Modifiers::default(),
        ..Default::default()
    };
    if let Some(vp) = raw_input.viewports.get_mut(&ViewportId::ROOT) {
        vp.native_pixels_per_point = Some(native_ppp);
    }
    raw_input
}

fn desired_viewport_pixels(rect: Option<Rect>, ppp: f32, max_w: u32, max_h: u32) -> (u32, u32) {
    let cap_w = max_w.clamp(128, 4096);
    let cap_h = max_h.clamp(128, 4096);
    match rect {
        Some(r) => (
            ((r.width() * ppp).round() as u32).clamp(128, cap_w),
            ((r.height() * ppp).round() as u32).clamp(128, cap_h),
        ),
        None => (
            ((1200.0 * ppp).round() as u32).clamp(128, cap_w),
            ((600.0 * ppp).round() as u32).clamp(128, cap_h),
        ),
    }
}

fn load_app_icon_texture(ctx: &egui::Context) -> Option<TextureHandle> {
    let (rgba, w, h) = load_app_icon_rgba(64).ok()?;
    let img = ColorImage::from_rgba_unmultiplied([w as usize, h as usize], &rgba);
    Some(ctx.load_texture("manikin_app_icon", img, TextureOptions::LINEAR))
}

fn sync_portrait_textures(
    ctx: &egui::Context,
    app: &mut ManikinStudioApp,
    textures: &mut StudioRenderTextures,
    handles: &mut PortraitTextureHandles,
) {
    let Some(preview) = app.take_dirty_portrait_preview().cloned() else {
        return;
    };

    let upload = |name: &str, w: usize, h: usize, rgba: &[u8]| -> Option<TextureHandle> {
        if w == 0 || h == 0 || rgba.len() != w * h * 4 {
            return None;
        }
        let img = ColorImage::from_rgba_unmultiplied([w, h], rgba);
        Some(ctx.load_texture(name, img, TextureOptions::LINEAR))
    };

    if let Some(h) = upload(
        "manikin_portrait_panel",
        preview.panel_width,
        preview.panel_height,
        &preview.panel_rgba,
    ) {
        textures.portrait_panel = Some((h.id(), [preview.panel_width, preview.panel_height]));
        handles.panel = Some(h);
    }
    if let Some(h) = upload(
        "manikin_portrait_incap",
        preview.incap_width,
        preview.incap_height,
        &preview.incap_rgba,
    ) {
        textures.portrait_incap = Some((h.id(), [preview.incap_width, preview.incap_height]));
        handles.incap = Some(h);
    }
    if let Some(h) = upload(
        "manikin_portrait_lobby",
        preview.lobby_width,
        preview.lobby_height,
        &preview.lobby_rgba,
    ) {
        textures.portrait_lobby = Some((h.id(), [preview.lobby_width, preview.lobby_height]));
        handles.lobby = Some(h);
    }
    if let Some(h) = upload(
        "manikin_portrait_select",
        preview.select_width,
        preview.select_height,
        &preview.select_rgba,
    ) {
        textures.portrait_select = Some((h.id(), [preview.select_width, preview.select_height]));
        handles.select = Some(h);
    }
    if let Some(h) = upload(
        "manikin_portrait_addonimage",
        preview.addonimage_width,
        preview.addonimage_height,
        &preview.addonimage_rgba,
    ) {
        textures.portrait_addonimage = Some((
            h.id(),
            [preview.addonimage_width, preview.addonimage_height],
        ));
        handles.addonimage = Some(h);
    }
}

#[inline]
fn srgb_to_linear(c: f32) -> f32 {
    if c <= 0.04045 {
        c / 12.92
    } else {
        ((c + 0.055) / 1.055).powf(2.4)
    }
}

fn build_verify_scene_from_compiled_viewport(
    vpk_path: &Path,
    vp_state: &crate::wgpu_viewport::ViewportRenderState,
) -> AvatarScene {
    let display_name = vpk_path
        .file_stem()
        .and_then(|s| s.to_str())
        .filter(|s| !s.trim().is_empty())
        .unwrap_or("CompiledAvatar");
    let mut scene = build_verify_synthetic_avatar(display_name);
    scene.source_format = "CompiledVpk".to_owned();

    if let Some(retargeted) = vp_state
        .preview_data
        .as_ref()
        .and_then(|d| d.retargeted_model.as_ref())
    {
        if !retargeted.mesh_parts.is_empty() {
            scene.mesh_parts.clear();
            let template_verts = vec![
                AvatarVertex {
                    position: GVec3::new(-0.18, 0.0, 0.0),
                    normal: GVec3::Z,
                    uv: GVec2::new(0.0, 0.0),
                    weights: BoneWeight4::single(0),
                },
                AvatarVertex {
                    position: GVec3::new(0.18, 0.0, 0.0),
                    normal: GVec3::Z,
                    uv: GVec2::new(1.0, 0.0),
                    weights: BoneWeight4::single(0),
                },
                AvatarVertex {
                    position: GVec3::new(0.0, 1.60, 0.0),
                    normal: GVec3::Z,
                    uv: GVec2::new(0.5, 1.0),
                    weights: BoneWeight4::single(4),
                },
            ];
            for part in &retargeted.mesh_parts {
                let tri_count = part.vertices.len() / 3;
                let part_verts = if tri_count > 0 {
                    template_verts.clone()
                } else {
                    Vec::new()
                };
                scene.mesh_parts.push(AvatarMeshPart {
                    name: part.name.clone(),
                    default_active: part.default_active,
                    vertices: part_verts,
                    sub_meshes: vec![AvatarSubMesh {
                        material_index: 0,
                        start_vertex: 0,
                        vertex_count: if tri_count > 0 { 3 } else { 0 },
                    }],
                    ..Default::default()
                });
            }
        }

        if !retargeted.procedural_bones.is_empty() {
            let mut seen = std::collections::HashSet::new();
            for jb in &retargeted.procedural_bones {
                let bone_name = jb.name.trim();
                if bone_name.is_empty() || !seen.insert(bone_name.to_owned()) {
                    continue;
                }
                let bone_idx = scene.bones.len() as i32;
                scene.bones.push(AvatarBone {
                    index: bone_idx,
                    parent_index: 4,
                    name: bone_name.to_owned(),
                    local_position: GVec3::new(0.0, -0.08, -0.05),
                    local_rotation: Quat::IDENTITY,
                    local_scale: GVec3::ONE,
                    world_matrix: Mat4::from_translation(GVec3::new(0.0, 1.48, -0.05)),
                    humanoid_role: HumanoidBone::None,
                    is_spring_bone: true,
                });
                scene.phys_bones.push(PhysBoneChainSpec {
                    root_bone_index: bone_idx,
                    max_angle_x: 35.0,
                    max_angle_z: 35.0,
                    ..Default::default()
                });
                if scene.phys_bones.len() >= 12 {
                    break;
                }
            }
        }
    }

    scene
}

fn build_verify_synthetic_avatar(name: &str) -> AvatarScene {
    let mut scene = AvatarScene {
        name: name.to_owned(),
        source_format: "ManikinBaked".to_owned(),
        ..Default::default()
    };

    let bone_specs: &[(i32, &str, HumanoidBone, GVec3)] = &[
        (-1, "Hips", HumanoidBone::Hips, GVec3::new(0.0, 0.90, 0.0)),
        (0, "Spine", HumanoidBone::Spine, GVec3::new(0.0, 1.05, 0.0)),
        (1, "Chest", HumanoidBone::Chest, GVec3::new(0.0, 1.25, 0.0)),
        (2, "Neck", HumanoidBone::Neck, GVec3::new(0.0, 1.42, 0.0)),
        (3, "Head", HumanoidBone::Head, GVec3::new(0.0, 1.56, 0.0)),
        (
            0,
            "LeftUpperLeg",
            HumanoidBone::LeftUpperLeg,
            GVec3::new(0.10, 0.86, 0.0),
        ),
        (
            5,
            "LeftLowerLeg",
            HumanoidBone::LeftLowerLeg,
            GVec3::new(0.10, 0.45, 0.0),
        ),
        (
            6,
            "LeftFoot",
            HumanoidBone::LeftFoot,
            GVec3::new(0.10, 0.05, 0.0),
        ),
        (
            0,
            "RightUpperLeg",
            HumanoidBone::RightUpperLeg,
            GVec3::new(-0.10, 0.86, 0.0),
        ),
        (
            8,
            "RightLowerLeg",
            HumanoidBone::RightLowerLeg,
            GVec3::new(-0.10, 0.45, 0.0),
        ),
        (
            9,
            "RightFoot",
            HumanoidBone::RightFoot,
            GVec3::new(-0.10, 0.05, 0.0),
        ),
        (
            2,
            "LeftUpperArm",
            HumanoidBone::LeftUpperArm,
            GVec3::new(0.18, 1.36, 0.0),
        ),
        (
            11,
            "LeftLowerArm",
            HumanoidBone::LeftLowerArm,
            GVec3::new(0.42, 1.36, 0.0),
        ),
        (
            12,
            "LeftHand",
            HumanoidBone::LeftHand,
            GVec3::new(0.64, 1.36, 0.0),
        ),
        (
            2,
            "RightUpperArm",
            HumanoidBone::RightUpperArm,
            GVec3::new(-0.18, 1.36, 0.0),
        ),
        (
            14,
            "RightLowerArm",
            HumanoidBone::RightLowerArm,
            GVec3::new(-0.42, 1.36, 0.0),
        ),
        (
            15,
            "RightHand",
            HumanoidBone::RightHand,
            GVec3::new(-0.64, 1.36, 0.0),
        ),
    ];

    for (idx, &(parent, bname, role, world_pos)) in bone_specs.iter().enumerate() {
        let local_pos = if parent >= 0 {
            world_pos - bone_specs[parent as usize].3
        } else {
            world_pos
        };
        scene.bones.push(AvatarBone {
            index: idx as i32,
            parent_index: parent,
            name: bname.to_owned(),
            local_position: local_pos,
            local_rotation: Quat::IDENTITY,
            local_scale: GVec3::ONE,
            world_matrix: Mat4::from_translation(world_pos),
            humanoid_role: role,
            is_spring_bone: false,
        });
    }

    let tex_rgba = vec![225u8, 195, 175, 255].repeat(16);
    let png_bytes = rgba_to_png_bytes(&tex_rgba, 4, 4).unwrap_or_default();
    scene.materials.push(AvatarMaterial {
        index: 0,
        name: "StudioBody".to_owned(),
        texture_hint: "body.png".to_owned(),
        main_texture: Some(AvatarTexture {
            name: "body.png".to_owned(),
            source_path: "textures/body.png".to_owned(),
            encoded_bytes: png_bytes,
        }),
        ..Default::default()
    });

    let verts = vec![
        AvatarVertex {
            position: GVec3::new(-0.18, 0.0, 0.0),
            normal: GVec3::Z,
            uv: GVec2::new(0.0, 0.0),
            weights: BoneWeight4::single(0),
        },
        AvatarVertex {
            position: GVec3::new(0.18, 0.0, 0.0),
            normal: GVec3::Z,
            uv: GVec2::new(1.0, 0.0),
            weights: BoneWeight4::single(0),
        },
        AvatarVertex {
            position: GVec3::new(0.0, 1.60, 0.0),
            normal: GVec3::Z,
            uv: GVec2::new(0.5, 1.0),
            weights: BoneWeight4::single(4),
        },
    ];
    scene.mesh_parts.push(AvatarMeshPart {
        name: "Body".to_owned(),
        default_active: true,
        vertices: verts,
        sub_meshes: vec![AvatarSubMesh {
            material_index: 0,
            start_vertex: 0,
            vertex_count: 3,
        }],
        ..Default::default()
    });

    scene
}
