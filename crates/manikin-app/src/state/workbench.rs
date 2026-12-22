//! Top-level Manikin desktop workbench state machine (`WorkbenchState`).
//!
//! Unites:
//! - [`WorkspaceProfileStore`] persistence (`workspace-profile.json` + instant 4-language
//!   `Auto/En/ZhCn/ZhTw/Ja` hot-switch + `voice_preset_id`)
//! - [`RetargetOptions`] (including `UniformMedianSurvivorHeight = 64.602209"`)
//! - [`RosterMatrixState`] (8-survivor bindings & named roster presets)
//! - [`PortraitWorkshopState`] (VGUI 4-portrait live RGBA8 studio)
//! - [`ViewportSceneSession`] (raw `AvatarScene` & live-compiled MDL sandbox/VPK preview)
//! - [`VoiceAuditionController`] (8-preset offline/cloud voice audition player)
//! - [`AppUpdaterController`] (pure GitHub Releases auto-updater)
//! - [`BackgroundJobManager`] (`mpsc` async worker queue)

use crate::wgpu_viewport::{CameraPreset, ViewportSceneSession};
use crate::state::jobs::{BackgroundJobManager, JobCommand, JobEvent, JobKind};
use crate::state::portraits::PortraitWorkshopState;
use crate::state::preview::{OrthogonalPreviewState, ViewPersona};
use crate::state::roster::RosterMatrixState;
use crate::state::updater::AppUpdaterController;
use crate::state::voice_audition::VoiceAuditionController;
use manikin_core::compiler::converter_vpk::StandaloneVoiceVpkReport;
use manikin_core::compiler::preview_session::LivePreviewCompileReport;
use manikin_core::compiler::{AvatarInspectResult, ManikinConverter, RosterCompileItem};
use manikin_core::diagnostics::{
    AddonConflictEntry, EnvironmentDoctorReport, L4d2EnvironmentInfo, PreFlightDiagnosticsReport,
};
use manikin_core::embedded::SurvivorCatalog;
use manikin_core::importers::UnityProjectAvatarInfo;
use manikin_core::models::{
    AvatarScene, BatchConversionReport, ConversionReport, RetargetOptions, SurvivorId,
    VoicePresetId, VoiceSelection,
};
use manikin_core::profile::{
    ProfileError, SavedConvertPreset, SurvivorSlotBinding, WorkspaceProfile, WorkspaceProfileStore,
};
use manikin_i18n::{tr, ResolvedLanguage, TrKey, UiLanguage};
use std::path::{Path, PathBuf};

const MAX_BUILD_LOG_LINES: usize = 2000;

/// Tri-state UI mode for the Left Inspector Voice section.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum VoiceSelectionMode {
    #[default]
    Original,
    Preset,
    CustomFolder,
}

impl VoiceSelectionMode {
    pub fn from_selection(selection: &VoiceSelection) -> Self {
        match selection {
            VoiceSelection::Original => Self::Original,
            VoiceSelection::Preset(_) => Self::Preset,
            VoiceSelection::CustomFolder(_) => Self::CustomFolder,
        }
    }
}

/// Top-level Plan A five-mode workspace switcher (`① Assembly` .. `⑤ Export`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum WorkspaceMode {
    #[default]
    Assembly,
    Preview3D,
    Portrait,
    Voice,
    Export,
}

impl WorkspaceMode {
    pub const ALL: [WorkspaceMode; 5] = [
        Self::Assembly,
        Self::Preview3D,
        Self::Portrait,
        Self::Voice,
        Self::Export,
    ];

    #[inline]
    pub const fn tr_key(self) -> TrKey {
        match self {
            Self::Assembly => TrKey::UiModeAssembly,
            Self::Preview3D => TrKey::UiModePreview3d,
            Self::Portrait => TrKey::UiModePortrait,
            Self::Voice => TrKey::UiModeVoice,
            Self::Export => TrKey::UiModeExport,
        }
    }

    #[inline]
    pub const fn badge_number(self) -> &'static str {
        match self {
            Self::Assembly => "1",
            Self::Preview3D => "2",
            Self::Portrait => "3",
            Self::Voice => "4",
            Self::Export => "5",
        }
    }
}

/// Complete stateful workbench controller driving Plan A's 5-mode desktop studio UI.
pub struct WorkbenchState {
    pub profile_path_override: Option<PathBuf>,
    pub profile: WorkspaceProfile,
    pub ui_language: UiLanguage,
    pub resolved_language: ResolvedLanguage,

    pub options: RetargetOptions,
    pub voice_mode: VoiceSelectionMode,
    pub active_survivor: SurvivorId,
    pub workspace_mode: WorkspaceMode,
    pub install_after_export: bool,

    pub roster: RosterMatrixState,
    pub portraits: PortraitWorkshopState,
    pub viewport: ViewportSceneSession,
    pub preview: OrthogonalPreviewState,
    pub voice_audition: VoiceAuditionController,
    pub updater: AppUpdaterController,
    pub jobs: BackgroundJobManager,

    pub loaded_scene: Option<AvatarScene>,
    pub loaded_source_path: Option<PathBuf>,
    pub loaded_entry_id: Option<String>,
    pub inspect_result: Option<AvatarInspectResult>,
    pub unity_project_avatars: Vec<UnityProjectAvatarInfo>,

    pub preflight_report: Option<PreFlightDiagnosticsReport>,
    pub addon_conflicts: Vec<AddonConflictEntry>,
    pub env_report: Option<EnvironmentDoctorReport>,
    pub env_info: Option<L4d2EnvironmentInfo>,

    pub last_conversion_report: Option<ConversionReport>,
    pub last_batch_report: Option<BatchConversionReport>,
    pub last_voice_vpk_report: Option<StandaloneVoiceVpkReport>,
    pub last_live_preview_report: Option<LivePreviewCompileReport>,

    pub custom_unity_exe_path: Option<PathBuf>,
    pub custom_l4d2_root: Option<PathBuf>,
    pub custom_nekomdl_path: Option<PathBuf>,

    pub progress_percent: i32,
    pub progress_stage: String,
    pub status_message: String,
    pub build_log: Vec<String>,
    pub is_busy: bool,
    pub active_job_kind: Option<JobKind>,
}

impl Default for WorkbenchState {
    fn default() -> Self {
        Self::new(None)
    }
}

impl WorkbenchState {
    /// Creates a new [`WorkbenchState`] loading `workspace-profile.json` from `profile_path_override`
    /// (or `%LocalAppData%\Manikin\workspace-profile.json` by default).
    pub fn new(profile_path_override: Option<PathBuf>) -> Self {
        Self::new_with_dirs(profile_path_override, None, None, None)
    }

    /// Creates a [`WorkbenchState`] with explicit directory overrides (ideal for tests & isolated runs).
    pub fn new_with_dirs(
        profile_path_override: Option<PathBuf>,
        voice_cache_dir: Option<PathBuf>,
        voice_asset_dir: Option<PathBuf>,
        app_dir: Option<PathBuf>,
    ) -> Self {
        let mut profile = WorkspaceProfileStore::load(profile_path_override.as_deref());
        let ui_language = profile.ui_language;
        let resolved_language = ui_language.resolve();
        let active_survivor = profile.last_selected_survivor;

        let mut options = RetargetOptions {
            target_survivor: active_survivor,
            voice_preset_id: profile.voice_preset_id,
            custom_voice_dir: profile
                .custom_voice_dir
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(PathBuf::from),
            ..Default::default()
        };
        if let Some(binding) = profile
            .get_active_preset()
            .bindings
            .get(&active_survivor)
            .cloned()
        {
            binding.options_preset.apply_to_retarget_options(&mut options, true);
            if let Some(custom_dir) = binding
                .custom_voice_dir
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
            {
                options.set_voice_selection(VoiceSelection::CustomFolder(PathBuf::from(custom_dir)));
            } else if binding.voice_preset_id != VoicePresetId::None {
                options.set_voice_selection(VoiceSelection::Preset(binding.voice_preset_id));
            }
        }
        let voice_mode = VoiceSelectionMode::from_selection(&options.voice_selection());

        let mut roster = RosterMatrixState::new();
        roster.sync_from_profile(&mut profile, active_survivor, false);

        let mut portraits = PortraitWorkshopState::new();
        portraits.sync_custom_rgb_from_settings(&options.portrait_settings);

        let mut voice_audition = VoiceAuditionController::new(voice_cache_dir, voice_asset_dir);
        if let Some(ref custom_dir) = options.custom_voice_dir {
            voice_audition.scan_custom_folder_async(custom_dir.clone(), active_survivor);
        }

        Self {
            profile_path_override,
            profile,
            ui_language,
            resolved_language,
            options,
            voice_mode,
            active_survivor,
            workspace_mode: WorkspaceMode::Assembly,
            install_after_export: false,
            roster,
            portraits,
            viewport: ViewportSceneSession::new(),
            preview: OrthogonalPreviewState::new(),
            voice_audition,
            updater: AppUpdaterController::new(app_dir, None),
            jobs: BackgroundJobManager::new(),
            loaded_scene: None,
            loaded_source_path: None,
            loaded_entry_id: None,
            inspect_result: None,
            unity_project_avatars: Vec::new(),
            preflight_report: None,
            addon_conflicts: Vec::new(),
            env_report: None,
            env_info: None,
            last_conversion_report: None,
            last_batch_report: None,
            last_voice_vpk_report: None,
            last_live_preview_report: None,
            custom_unity_exe_path: None,
            custom_l4d2_root: None,
            custom_nekomdl_path: None,
            progress_percent: 0,
            progress_stage: String::new(),
            status_message: String::new(),
            build_log: Vec::new(),
            is_busy: false,
            active_job_kind: None,
        }
    }

    /// Looks up a localized UI string in the currently resolved language.
    #[inline]
    pub fn tr(&self, key: TrKey) -> &'static str {
        tr(self.resolved_language, key)
    }

    /// Returns `true` when authentic local Left 4 Dead 2 `pak01_dir.vpk` / `v_*.mdl` assets
    /// are available for real 1st-person viewmodel preview.
    #[inline]
    pub fn has_valid_l4d2_1p(&self) -> bool {
        if self.viewport.state.active_viewmodel_preview.is_some() {
            return true;
        }
        if self.viewport.state.viewmodel_missing_local_l4d2 {
            return false;
        }
        self.env_info
            .as_ref()
            .is_some_and(|info| info.has_pak01_dir_vpk())
    }

    /// Hot-switches the UI language (`Auto/En/ZhCn/ZhTw/Ja`) instantaneously and persists it
    /// to `workspace-profile.json`.
    pub fn set_ui_language(&mut self, lang: UiLanguage) {
        self.ui_language = lang;
        self.resolved_language = lang.resolve();
        self.profile.ui_language = lang;
        let _ = self.save_profile();
    }

    /// Updates the active voice preset (`"none"` or one of the 8 curated presets), syncing
    /// `RetargetOptions`, `WorkspaceProfile`, and the currently selected bound roster slot.
    pub fn set_voice_preset(&mut self, preset: VoicePresetId) {
        self.options
            .set_voice_selection(VoiceSelection::Preset(preset));
        self.voice_mode = if preset == VoicePresetId::None {
            VoiceSelectionMode::Original
        } else {
            VoiceSelectionMode::Preset
        };
        self.profile.voice_preset_id = preset;
        self.profile.custom_voice_dir = None;
        self.voice_audition.clear_custom_scan();
        self.roster
            .set_slot_voice_override(&mut self.profile, self.active_survivor, preset);
        let _ = self.save_profile();
    }

    /// Updates or clears the active custom voice folder, syncing `RetargetOptions`,
    /// `WorkspaceProfile`, the active roster slot, and triggering an asynchronous folder scan.
    pub fn set_custom_voice_dir(&mut self, dir: Option<PathBuf>) {
        let normalized = dir.filter(|p| !p.as_os_str().is_empty());
        match normalized {
            Some(path) => {
                let path_str = path.display().to_string();
                self.options
                    .set_voice_selection(VoiceSelection::CustomFolder(path.clone()));
                self.voice_mode = VoiceSelectionMode::CustomFolder;
                self.profile.voice_preset_id = VoicePresetId::None;
                self.profile.custom_voice_dir = Some(path_str.clone());
                self.roster.set_slot_custom_voice_dir(
                    &mut self.profile,
                    self.active_survivor,
                    Some(path_str),
                );
                self.voice_audition
                    .scan_custom_folder_async(path, self.active_survivor);
            }
            None => {
                self.options.custom_voice_dir = None;
                self.profile.custom_voice_dir = None;
                self.voice_audition.stop_playback();
                self.voice_audition.clear_custom_scan();
                self.roster.set_slot_custom_voice_dir(
                    &mut self.profile,
                    self.active_survivor,
                    None,
                );
            }
        }
        let _ = self.save_profile();
    }

    /// Switches the tri-state Voice selector tab in the Left Inspector.
    pub fn set_voice_mode(&mut self, mode: VoiceSelectionMode) {
        if self.voice_mode == mode {
            return;
        }
        self.voice_audition.stop_playback();
        match mode {
            VoiceSelectionMode::Original => {
                self.set_voice_preset(VoicePresetId::None);
            }
            VoiceSelectionMode::Preset => {
                let target_preset = if self.options.voice_preset_id != VoicePresetId::None {
                    self.options.voice_preset_id
                } else {
                    VoicePresetId::SoftLoli
                };
                self.set_voice_preset(target_preset);
            }
            VoiceSelectionMode::CustomFolder => {
                self.voice_mode = VoiceSelectionMode::CustomFolder;
                if self.options.voice_preset_id != VoicePresetId::None {
                    self.options.voice_preset_id = VoicePresetId::None;
                    self.profile.voice_preset_id = VoicePresetId::None;
                }
                if let Some(ref dir) = self.options.custom_voice_dir {
                    self.voice_audition
                        .scan_custom_folder_async(dir.clone(), self.active_survivor);
                }
            }
        }
    }

    /// Toggles the unified 8-survivor median head height (`64.602209"`).
    pub fn set_uniform_median_survivor_height(&mut self, enabled: bool) {
        self.options.uniform_median_survivor_height = enabled;
        self.sync_roster_matrix();
    }

    /// Returns the effective target head height in Source inches (`64.602209"` when
    /// `uniform_median_survivor_height` is enabled, otherwise the active survivor's reference height).
    pub fn effective_target_head_height_inches(&self) -> f32 {
        if self.options.uniform_median_survivor_height {
            SurvivorCatalog::median_reference_head_height_z()
        } else {
            SurvivorCatalog::load_reference_skeleton(self.active_survivor)
                .iter()
                .find(|b| b.name.eq_ignore_ascii_case("ValveBiped.Bip01_Head1"))
                .map(|b| b.world_position().z)
                .unwrap_or(RetargetOptions::UNIFORM_MEDIAN_SURVIVOR_HEAD_Z)
        }
    }

    /// Switches the active L4D2 survivor slot, syncing `RetargetOptions` and `RosterMatrixState`.
    pub fn select_survivor(&mut self, survivor: SurvivorId) {
        self.active_survivor = survivor;
        self.options.target_survivor = survivor;
        self.profile.last_selected_survivor = survivor;

        if let Some(binding) = self
            .profile
            .get_active_preset()
            .bindings
            .get(&survivor)
            .cloned()
        {
            binding
                .options_preset
                .apply_to_retarget_options(&mut self.options, true);
            if let Some(custom_dir) = binding
                .custom_voice_dir
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
            {
                self.options
                    .set_voice_selection(VoiceSelection::CustomFolder(PathBuf::from(custom_dir)));
            } else if binding.voice_preset_id != VoicePresetId::None {
                self.options
                    .set_voice_selection(VoiceSelection::Preset(binding.voice_preset_id));
            }
            self.voice_mode =
                VoiceSelectionMode::from_selection(&self.options.voice_selection());
            self.portraits
                .sync_custom_rgb_from_settings(&self.options.portrait_settings);
            self.portraits.mark_dirty();
        }
        if let Some(ref custom_dir) = self.options.custom_voice_dir {
            self.voice_audition
                .scan_custom_folder_async(custom_dir.clone(), survivor);
        }
        if self.viewport.state.has_model() {
            self.portraits.request_auto_3d_capture();
        }
        let l4d2_dir = self.resolved_l4d2_dir();
        self.preview
            .load_animation_library(survivor, l4d2_dir.as_deref());
        self.sync_roster_matrix();
    }

    /// Switches the active [`ViewPersona`] (`3P` / `1P` / `Lobby` / `Incap`), keeping both
    /// `OrthogonalPreviewState` and `ViewportSceneSession` camera truth synchronized.
    pub fn set_view_persona(&mut self, persona: ViewPersona) {
        self.preview.set_persona(persona);
        match persona {
            ViewPersona::FirstPerson1P => {
                self.viewport.set_first_person_mode(true);
            }
            ViewPersona::ThirdPerson3P => {
                self.viewport.set_first_person_mode(false);
                self.viewport.set_camera_preset(CameraPreset::FullBody);
            }
            ViewPersona::Lobby => {
                self.viewport.set_first_person_mode(false);
                self.viewport.set_camera_preset(CameraPreset::ThreeQuarter);
            }
            ViewPersona::Incap => {
                self.viewport.set_first_person_mode(false);
                self.viewport.set_camera_preset(CameraPreset::ThreeQuarter);
            }
        }
        self.viewport.mark_pose_dirty();
    }

    /// Resolves the effective L4D2 game directory (`custom_l4d2_root` or detected `env_info`).
    pub fn resolved_l4d2_dir(&self) -> Option<PathBuf> {
        self.custom_l4d2_root.clone().or_else(|| {
            self.env_info
                .as_ref()
                .and_then(|i| i.left4dead2_game_dir.as_deref())
                .filter(|s| !s.trim().is_empty())
                .map(PathBuf::from)
        })
    }

    /// Refreshes the 1,000+ L4D2 animation catalog & official weapon catalog for the active survivor.
    pub fn sync_preview_catalogs(&mut self) {
        let l4d2_dir = self.resolved_l4d2_dir();
        self.preview
            .load_animation_library(self.active_survivor, l4d2_dir.as_deref());
        self.preview.refresh_official_weapons(l4d2_dir.as_deref());
    }

    /// Selects an existing roster preset by ID, re-syncing the 8-survivor matrix & active survivor.
    pub fn select_preset(&mut self, preset_id: &str) -> bool {
        if self.profile.select_preset(preset_id) {
            self.profile.sync_legacy_bindings_from_active();
            self.select_survivor(self.active_survivor);
            let _ = self.save_profile();
            true
        } else {
            false
        }
    }

    /// Creates a new empty roster preset and switches to it.
    pub fn create_preset(&mut self, name: Option<&str>) {
        self.profile.create_preset(name);
        self.profile.sync_legacy_bindings_from_active();
        self.sync_roster_matrix();
        let _ = self.save_profile();
    }

    /// Duplicates the currently active roster preset and switches to the copy.
    pub fn duplicate_active_preset(&mut self) {
        self.profile.duplicate_active_preset(None);
        self.profile.sync_legacy_bindings_from_active();
        self.sync_roster_matrix();
        let _ = self.save_profile();
    }

    /// Renames the currently active roster preset.
    pub fn rename_active_preset(&mut self, new_name: &str) -> bool {
        if self.profile.rename_active_preset(new_name) {
            self.profile.sync_legacy_bindings_from_active();
            self.sync_roster_matrix();
            let _ = self.save_profile();
            true
        } else {
            false
        }
    }

    /// Deletes the currently active roster preset (resetting to Default if it was the last one).
    pub fn delete_active_preset(&mut self) {
        self.profile.delete_active_preset();
        self.profile.sync_legacy_bindings_from_active();
        self.select_survivor(self.active_survivor);
        let _ = self.save_profile();
    }

    /// Binds the currently loaded avatar scene + current [`RetargetOptions`] snapshot to
    /// `self.active_survivor` inside the active roster preset and persists `workspace-profile.json`.
    pub fn bind_current_scene_to_active_survivor(&mut self) -> bool {
        let Some(source_path) = self.loaded_source_path.as_ref() else {
            return false;
        };
        let avatar_display_name = if !self.options.addon_title.trim().is_empty() {
            self.options.addon_title.trim().to_owned()
        } else if let Some(scene) = self.loaded_scene.as_ref() {
            scene.name.clone()
        } else {
            source_path
                .file_stem()
                .and_then(|s| s.to_str())
                .unwrap_or("Avatar")
                .to_owned()
        };

        let snapshot = SavedConvertPreset::from_retarget_options(&self.options);
        let binding = SurvivorSlotBinding {
            survivor: self.active_survivor,
            source_path: source_path.display().to_string(),
            avatar_entry_id: self.loaded_entry_id.clone(),
            avatar_display_name,
            voice_preset_id: self.options.voice_preset_id,
            custom_voice_dir: self
                .options
                .custom_voice_dir
                .as_ref()
                .map(|p| p.display().to_string()),
            cached_portrait_path: None,
            cached_incap_portrait_path: None,
            options_preset: snapshot,
        };
        self.profile
            .get_active_preset()
            .bindings
            .insert(self.active_survivor, binding);
        self.profile.sync_legacy_bindings_from_active();
        self.sync_roster_matrix();
        let _ = self.save_profile();
        true
    }

    /// Removes the binding for `survivor` from the active roster preset and persists the profile.
    pub fn unbind_survivor(&mut self, survivor: SurvivorId) -> bool {
        let removed = self
            .profile
            .get_active_preset()
            .bindings
            .remove(&survivor)
            .is_some();
        if removed {
            self.profile.sync_legacy_bindings_from_active();
            self.sync_roster_matrix();
            let _ = self.save_profile();
        }
        removed
    }

    /// Re-synchronizes [`RosterMatrixState`] (and active-slot dirty flag) from `self.profile`.
    pub fn sync_roster_matrix(&mut self) {
        let active_dirty = self
            .profile
            .get_active_preset()
            .bindings
            .get(&self.active_survivor)
            .map(|binding| {
                let current_src = self.loaded_source_path.as_ref().map(|p| p.display().to_string());
                let snapshot = SavedConvertPreset::from_retarget_options(&self.options);
                RosterMatrixState::is_binding_dirty(
                    binding,
                    current_src.as_deref(),
                    self.loaded_entry_id.as_deref(),
                    &snapshot,
                )
            })
            .unwrap_or(false);

        self.roster
            .sync_from_profile(&mut self.profile, self.active_survivor, active_dirty);
    }

    /// Atomically persists `self.profile` to `workspace-profile.json`.
    pub fn save_profile(&mut self) -> Result<(), ProfileError> {
        WorkspaceProfileStore::save_atomic(&mut self.profile, self.profile_path_override.as_deref())
    }

    /// Loads an already-parsed [`AvatarScene`] directly into the workbench & 3D viewport session.
    pub fn load_scene_direct(&mut self, scene: AvatarScene, source_path: Option<PathBuf>) {
        let converter = ManikinConverter::with_language(self.resolved_language);
        let inspect = converter.inspect_scene(&scene);
        if self.options.addon_title.trim().is_empty() {
            self.options.addon_title = scene.name.clone();
        }
        self.viewport.load_avatar_scene(scene.clone(), &self.options);
        self.loaded_scene = Some(scene);
        self.loaded_source_path = source_path;
        self.inspect_result = Some(inspect);
        self.jobs.clear_live_preview_cache();
        if self.options.portrait_settings.source_mode
            == manikin_core::models::PortraitSourceMode::Captured3D
        {
            self.options.portrait_settings.source_mode =
                manikin_core::models::PortraitSourceMode::Auto3D;
            self.portraits.captured_3d_png = None;
        }
        self.portraits.request_auto_3d_capture();
        self.portraits.mark_dirty();
        self.sync_roster_matrix();
    }

    /// Triggers an asynchronous 6-check [`EnvironmentDoctor`] scan.
    pub fn trigger_environment_scan(&mut self) -> u64 {
        let unity_project_path = self
            .profile
            .last_unity_project_path
            .as_deref()
            .filter(|s| !s.trim().is_empty())
            .map(PathBuf::from);
        let cmd = JobCommand::RunEnvironmentDoctor {
            lang: self.resolved_language,
            unity_project_path,
            custom_unity_exe_path: self.custom_unity_exe_path.clone(),
            custom_l4d2_root: self.custom_l4d2_root.clone(),
            custom_nekomdl_path: self.custom_nekomdl_path.clone(),
            probe_addons_write: true,
        };
        self.submit_job(cmd)
    }

    /// Triggers fast YAML avatar discovery inside a Unity project directory.
    pub fn trigger_discover_unity_avatars(&mut self, project_path: PathBuf) -> u64 {
        self.profile.last_unity_project_path = Some(project_path.display().to_string());
        let _ = self.save_profile();
        self.submit_job(JobCommand::DiscoverUnityAvatars { project_path })
    }

    /// Triggers asynchronous import + inspection + preflight diagnostics for a `.manikin.zip`,
    /// `manifest.json`, or Unity project directory.
    pub fn trigger_import_avatar(
        &mut self,
        input_path: PathBuf,
        entry_id: Option<String>,
        force_rebake: bool,
    ) -> u64 {
        self.loaded_entry_id = entry_id.clone();
        let l4d2_addons_dir = self.resolved_addons_dir();
        let cmd = JobCommand::ImportAvatar {
            lang: self.resolved_language,
            input_path,
            entry_id,
            custom_unity_exe_path: self.custom_unity_exe_path.clone(),
            force_rebake,
            options: self.effective_export_options(),
            l4d2_addons_dir,
        };
        self.submit_job(cmd)
    }

    /// Triggers asynchronous preflight diagnostics + L4D2 addon conflict scan on the loaded scene.
    pub fn trigger_preflight_analysis(&mut self) -> Option<u64> {
        let scene = self.loaded_scene.clone()?;
        let cmd = JobCommand::RunPreflightAnalysis {
            lang: self.resolved_language,
            scene,
            options: self.effective_export_options(),
            l4d2_addons_dir: self.resolved_addons_dir(),
            ignore_vpk_path: None,
        };
        Some(self.submit_job(cmd))
    }

    /// Triggers incremental live-preview MDL compilation into `sandbox_dir`.
    pub fn trigger_live_preview_compile(&mut self, sandbox_dir: PathBuf) -> Option<u64> {
        let scene = self.loaded_scene.clone()?;
        let cmd = JobCommand::CompileLivePreview {
            lang: self.resolved_language,
            scene,
            options: self.effective_export_options(),
            sandbox_dir,
        };
        Some(self.submit_job(cmd))
    }

    /// Triggers single-survivor `.vpk` export (and optional L4D2 `addons/` installation).
    pub fn trigger_export_single_vpk(
        &mut self,
        output_vpk_path: PathBuf,
        install_to_addons: bool,
    ) -> Option<u64> {
        let scene = self.loaded_scene.clone()?;
        if let Some(parent) = output_vpk_path.parent() {
            self.profile.last_output_directory = Some(parent.display().to_string());
            let _ = self.save_profile();
        }
        let cmd = JobCommand::ConvertSingleVpk {
            lang: self.resolved_language,
            scene,
            output_vpk_path,
            options: self.effective_export_options(),
            install_to_addons,
        };
        Some(self.submit_job(cmd))
    }

    /// Triggers 1-click all-8 survivors `.vpk` pack export for the currently loaded avatar.
    pub fn trigger_export_all_eight(
        &mut self,
        output_dir: PathBuf,
        install_to_addons: bool,
    ) -> Option<u64> {
        let scene = self.loaded_scene.clone()?;
        self.profile.last_output_directory = Some(output_dir.display().to_string());
        let _ = self.save_profile();
        let base_file_name = (!scene.name.trim().is_empty()).then(|| scene.name.clone());
        let cmd = JobCommand::ConvertAllEight {
            lang: self.resolved_language,
            scene,
            output_dir,
            base_file_name,
            options: self.effective_export_options(),
            install_to_addons,
        };
        Some(self.submit_job(cmd))
    }

    /// Triggers multi-survivor Roster batch `.vpk` export for `items`.
    pub fn trigger_export_roster_batch(
        &mut self,
        items: Vec<RosterCompileItem>,
        output_dir: PathBuf,
        install_to_addons: bool,
    ) -> u64 {
        self.profile.last_output_directory = Some(output_dir.display().to_string());
        let _ = self.save_profile();
        let cmd = JobCommand::ConvertRosterBatch {
            lang: self.resolved_language,
            items,
            output_dir,
            install_to_addons,
        };
        self.submit_job(cmd)
    }

    /// Triggers standalone voice-only `.vpk` export for the active survivor's preset or custom
    /// voice folder.
    pub fn trigger_export_standalone_voice_vpk(
        &mut self,
        output_vpk_path: PathBuf,
        install_to_addons: bool,
    ) -> Option<u64> {
        let (preset, custom_voice_dir, voice_pack_zip_override) = match self.options.voice_selection()
        {
            VoiceSelection::Original => return None,
            VoiceSelection::Preset(preset_id) => {
                let zip_override = self
                    .voice_audition
                    .resolve_local_pack_path(preset_id, self.active_survivor)
                    .map(|p| p.display().to_string())
                    .or_else(|| self.options.voice_pack_zip_override.clone());
                (preset_id, None, zip_override)
            }
            VoiceSelection::CustomFolder(dir) => (VoicePresetId::None, Some(dir), None),
        };
        let cmd = JobCommand::ExportStandaloneVoiceVpk {
            lang: self.resolved_language,
            survivor: self.active_survivor,
            preset,
            custom_voice_dir,
            output_vpk_path,
            title: (!self.options.addon_title.trim().is_empty())
                .then(|| self.options.addon_title.clone()),
            voice_pack_zip_override,
            voice_cache_dir_override: Some(self.voice_audition.cache_dir().display().to_string()),
            verify_hash: self.options.verify_voice_pack_hash,
            install_to_addons,
            custom_l4d2_root: self.custom_l4d2_root.as_ref().map(|p| p.display().to_string()),
        };
        Some(self.submit_job(cmd))
    }

    /// Triggers asynchronous installation of an existing `.vpk` into L4D2 `addons/`.
    pub fn trigger_install_vpk(&mut self, vpk_path: PathBuf, overwrite: bool) -> u64 {
        let cmd = JobCommand::InstallVpkToAddons {
            lang: self.resolved_language,
            vpk_path,
            custom_l4d2_root: self.custom_l4d2_root.as_ref().map(|p| p.display().to_string()),
            overwrite,
        };
        self.submit_job(cmd)
    }

    /// Builds a cloned [`RetargetOptions`] enriched with current portrait PNG bytes, voice cache
    /// overrides, and custom tool paths for export/compile jobs.
    pub fn effective_export_options(&mut self) -> RetargetOptions {
        let mut opts = self.options.clone();
        opts.target_survivor = self.active_survivor;
        opts.custom_l4d2_root_path = self
            .custom_l4d2_root
            .as_ref()
            .map(|p| p.display().to_string())
            .or(opts.custom_l4d2_root_path);
        opts.custom_nekomdl_path = self
            .custom_nekomdl_path
            .as_ref()
            .map(|p| p.display().to_string())
            .or(opts.custom_nekomdl_path);
        opts.voice_cache_dir_override = Some(self.voice_audition.cache_dir().display().to_string());
        if opts.voice_preset_id != VoicePresetId::None && opts.voice_pack_zip_override.is_none() {
            opts.voice_pack_zip_override = self
                .voice_audition
                .resolve_local_pack_path(opts.voice_preset_id, self.active_survivor)
                .map(|p| p.display().to_string());
        }
        opts.custom_vgui_portrait_bytes = self
            .portraits
            .resolve_main_source_bytes(&opts.portrait_settings);
        opts.custom_vgui_panel_portrait_bytes = self
            .portraits
            .resolve_panel_source_bytes(&opts.portrait_settings);
        opts.custom_vgui_incap_portrait_bytes = self
            .portraits
            .resolve_incap_source_bytes(&opts.portrait_settings);
        opts
    }

    /// Polls all asynchronous controllers (`jobs`, `voice_audition`, `updater`) once per frame.
    /// Returns `true` if any state changed and the UI should repaint.
    pub fn poll_events(&mut self) -> bool {
        let mut changed = false;

        for evt in self.jobs.poll() {
            self.apply_job_event(evt);
            changed = true;
        }
        if self.voice_audition.poll() {
            changed = true;
        }
        if self.updater.poll() {
            changed = true;
        }
        changed
    }

    /// Applies a single [`JobEvent`] to `self` (also useful in deterministic tests).
    pub fn apply_job_event(&mut self, event: JobEvent) {
        match event {
            JobEvent::Started { kind, .. } => {
                self.is_busy = true;
                self.active_job_kind = Some(kind);
                self.progress_percent = 0;
            }
            JobEvent::Progress {
                stage,
                percent,
                message,
                ..
            } => {
                self.progress_stage = stage;
                self.progress_percent = percent.clamp(0, 100);
                self.status_message = message;
            }
            JobEvent::LogLine { line, .. } => {
                self.append_log(line);
            }
            JobEvent::EnvironmentDoctorReady {
                report, env_info, ..
            } => {
                // Keep footer status dynamically localized from `self.env_report` on render
                // rather than caching a single-language `report.headline` snapshot.
                self.status_message.clear();
                self.env_report = Some(report);
                self.env_info = Some(env_info);
                manikin_core::source_engine::ViewmodelPreviewEvaluator::invalidate_cache();
                self.sync_preview_catalogs();
                self.viewport.mark_pose_dirty();
                self.finish_job();
            }
            JobEvent::UnityAvatarsDiscovered { avatars, .. } => {
                self.unity_project_avatars = avatars;
                self.finish_job();
            }
            JobEvent::AvatarImported {
                input_path,
                scene,
                inspect,
                preflight,
                conflicts,
                ..
            } => {
                let scene_val = *scene;
                if self.options.addon_title.trim().is_empty() {
                    self.options.addon_title = scene_val.name.clone();
                }
                self.viewport
                    .load_avatar_scene(scene_val.clone(), &self.options);
                self.loaded_scene = Some(scene_val);
                self.loaded_source_path = Some(input_path);
                self.inspect_result = Some(inspect);
                self.preflight_report = Some(preflight);
                self.addon_conflicts = conflicts;
                self.jobs.clear_live_preview_cache();
                if self.options.portrait_settings.source_mode
                    == manikin_core::models::PortraitSourceMode::Captured3D
                {
                    self.options.portrait_settings.source_mode =
                        manikin_core::models::PortraitSourceMode::Auto3D;
                    self.portraits.captured_3d_png = None;
                }
                self.portraits.request_auto_3d_capture();
                self.portraits.mark_dirty();
                self.sync_roster_matrix();
                self.finish_job();
            }
            JobEvent::PreflightAnalysisReady {
                preflight,
                conflicts,
                ..
            } => {
                self.preflight_report = Some(preflight);
                self.addon_conflicts = conflicts;
                self.finish_job();
            }
            JobEvent::LivePreviewCompiled { report, .. } => {
                if report.success && !report.sandbox_directory.is_empty() {
                    let dir = Path::new(&report.sandbox_directory);
                    let mdl_rel = (!report.main_mdl_relative_path.is_empty())
                        .then_some(report.main_mdl_relative_path.as_str());
                    if let Err(err) = self.viewport.load_compiled_directory(dir, mdl_rel) {
                        self.append_log(format!("Live preview MDL load failed: {err}"));
                    } else {
                        self.portraits.request_auto_3d_capture();
                    }
                }
                self.last_live_preview_report = Some(report);
                self.finish_job();
            }
            JobEvent::SingleVpkCompleted {
                report,
                installed_path,
                ..
            } => {
                if let Some(dest) = installed_path {
                    self.status_message = format!("Installed: {}", dest.display());
                } else if report.success {
                    self.status_message = report.output_vpk_path.clone();
                } else if let Some(first_err) = report.errors.first() {
                    self.status_message = first_err.clone();
                }
                self.last_conversion_report = Some(report);
                self.finish_job();
            }
            JobEvent::RosterBatchCompleted { report, .. } => {
                self.status_message = format!(
                    "Roster export: {}/{} succeeded",
                    report.succeeded_count(),
                    report.reports.len()
                );
                self.last_batch_report = Some(report);
                self.finish_job();
            }
            JobEvent::StandaloneVoiceVpkCompleted {
                report,
                installed_path,
                ..
            } => {
                if let Some(dest) = installed_path {
                    self.status_message = format!("Voice VPK installed: {}", dest.display());
                } else if report.success {
                    self.status_message = report.output_vpk_path.clone();
                } else if let Some(first_err) = report.errors.first() {
                    self.status_message = first_err.clone();
                }
                self.last_voice_vpk_report = Some(report);
                self.finish_job();
            }
            JobEvent::VpkInstalled { dest_path, .. } => {
                self.status_message = format!("Installed: {}", dest_path.display());
                self.finish_job();
            }
            JobEvent::Failed { error, .. } => {
                self.status_message = error.clone();
                self.append_log(format!("ERROR: {error}"));
                self.finish_job();
            }
        }
    }

    pub fn append_log(&mut self, line: impl Into<String>) {
        let text = line.into();
        if text.trim().is_empty() {
            return;
        }
        if self.build_log.len() >= MAX_BUILD_LOG_LINES {
            let drain_count = self.build_log.len() - MAX_BUILD_LOG_LINES + 1;
            self.build_log.drain(0..drain_count);
        }
        self.build_log.push(text);
    }

    fn submit_job(&mut self, cmd: JobCommand) -> u64 {
        self.is_busy = true;
        self.active_job_kind = Some(cmd.kind());
        self.jobs.submit(cmd)
    }

    fn finish_job(&mut self) {
        self.is_busy = self.jobs.is_busy();
        self.active_job_kind = self.jobs.active_job().map(|(_, k)| k);
    }

    fn resolved_addons_dir(&self) -> Option<PathBuf> {
        self.env_info
            .as_ref()
            .and_then(|info| info.addons_dir.as_deref())
            .filter(|s| !s.trim().is_empty())
            .map(PathBuf::from)
    }
}
