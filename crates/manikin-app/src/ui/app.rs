//! Top-level [`ManikinStudioApp`] orchestrator coordinating:
//! - K-Lab Precision Dark Studio theme application (`apply_klab_studio_theme`)
//! - 4-language font chain hot-switching (`apply_studio_fonts`) whenever `resolved_language` changes
//! - Async state polling (`WorkbenchState::poll_events`) & portrait preview regeneration
//! - Plan A 4-zone desktop studio layout (48px Header + 256px Left Preset/Roster Rail +
//!   Right Full-Height Mode Workspace + Center Maximized 3D Viewport Stage)
//! - Clean decoupling of platform actions (`StudioAction`) so macOS headless tests and native
//!   desktop hosts share 100% identical layout and state logic.

use egui::Rect;
use manikin_i18n::ResolvedLanguage;

use crate::state::{ViewPersona, WorkbenchState, WorkspaceMode};
use crate::ui::fonts::apply_studio_fonts;
use crate::ui::header::show_header;
use crate::ui::right_panel::{show_right_panel, RightPanelUiState};
use crate::ui::roster_rail::{show_roster_rail, RosterRailUiState};
use crate::ui::theme::{apply_klab_studio_theme, load_film_grain_texture};
use crate::ui::viewport_panel::{show_viewport_panel, ViewportPanelOutput};

/// GPU/egui texture handles provided by the rendering backend (Win32 D3D11 or headless test).
#[derive(Debug, Clone, Default)]
pub struct StudioRenderTextures {
    pub viewport_texture: Option<egui::TextureId>,
    pub portrait_panel: Option<(egui::TextureId, [usize; 2])>,
    pub portrait_incap: Option<(egui::TextureId, [usize; 2])>,
    pub portrait_lobby: Option<(egui::TextureId, [usize; 2])>,
    pub portrait_select: Option<(egui::TextureId, [usize; 2])>,
    pub portrait_addonimage: Option<(egui::TextureId, [usize; 2])>,
    pub app_icon: Option<egui::TextureId>,
    pub film_grain: Option<egui::TextureId>,
}

/// Platform/IO actions emitted by the cross-platform UI panels for the host runner to execute.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum StudioAction {
    OpenUnityProjectDialog,
    ImportSelectedUnityAvatar(String),
    LoadThirdPartyWeaponDialog,
    Capture3DPortrait,
    ChooseCustomPortraitImageDialog,
    ChooseCustomPanelPortraitImageDialog,
    ChooseCustomIncapPortraitImageDialog,
    ChooseCustomVoiceFolderDialog,
    OpenCustomVoiceFolder(std::path::PathBuf),
    ExportSingleVpkDialog,
    ExportAllEightDialog,
    InstallToL4d2Addons,
    ExportRosterBatchDialog,
    RunPreflightAndConflictScan,
    BrowseCustomUnityExeDialog,
    BrowseCustomL4d2RootDialog,
    BrowseCustomNekomdlDialog,
    ApplyStagedUpdate,
}

/// Per-frame output from [`ManikinStudioApp::render_ui`].
#[derive(Debug, Clone, Default)]
pub struct StudioFrameOutput {
    pub actions: Vec<StudioAction>,
    pub viewport: ViewportPanelOutput,
    pub language_fonts_reloaded: bool,
    pub portrait_preview_revision: Option<u64>,
}

/// Cross-platform Manikin 4-zone desktop studio application controller.
pub struct ManikinStudioApp {
    pub wb: WorkbenchState,
    pub animation_playing: bool,
    pub selected_unity_avatar_idx: usize,
    pub last_viewport_rect_points: Option<Rect>,
    pub roster_rail_ui: RosterRailUiState,
    pub right_panel_ui: RightPanelUiState,
    theme_initialized: bool,
    film_grain_handle: Option<egui::TextureHandle>,
    loaded_font_language: Option<ResolvedLanguage>,
    last_uploaded_portrait_revision: u64,
}

impl ManikinStudioApp {
    /// Creates a new [`ManikinStudioApp`] wrapping the given [`WorkbenchState`].
    pub fn new(wb: WorkbenchState) -> Self {
        Self {
            wb,
            animation_playing: false,
            selected_unity_avatar_idx: 0,
            last_viewport_rect_points: None,
            roster_rail_ui: RosterRailUiState::default(),
            right_panel_ui: RightPanelUiState::default(),
            theme_initialized: false,
            film_grain_handle: None,
            loaded_font_language: None,
            last_uploaded_portrait_revision: 0,
        }
    }

    /// Returns whether the studio needs continuous ~60fps redraws (active animation, playing
    /// voice audition, downloading update, or running background job).
    pub fn needs_continuous_redraw(&self) -> bool {
        self.animation_playing
            || self.wb.is_busy
            || self.wb.voice_audition.is_playing()
            || self.wb.voice_audition.is_downloading()
            || self.wb.voice_audition.is_scanning_custom_folder()
    }

    /// Advances background job polling, 3D pose/jiggle evaluation, and portrait preview cache.
    pub fn tick(&mut self, dt_seconds: f32) -> bool {
        let mut changed = self.wb.poll_events();
        let l4d2_dir = self.wb.resolved_l4d2_dir();

        // Keep viewport 1P flag and orthogonal preview persona synchronized when either side
        // transitions directly (e.g. via tests or quick view toggles).
        if self.wb.viewport.is_first_person() && !self.wb.preview.persona.is_first_person() {
            self.wb.preview.set_persona(ViewPersona::FirstPerson1P);
        } else if !self.wb.viewport.is_first_person() && self.wb.preview.persona.is_first_person() {
            self.wb.preview.set_persona(ViewPersona::ThirdPerson3P);
        }
        self.wb.preview.is_playing = self.animation_playing;

        let eval_dt = if self.animation_playing {
            dt_seconds.clamp(0.0, 0.1)
        } else {
            0.0
        };
        if self.wb.viewport.state.has_model()
            && (self.animation_playing || self.wb.viewport.is_pose_dirty() || dt_seconds == 0.0)
        {
            self.wb.viewport.evaluate_orthogonal_frame(
                &mut self.wb.preview,
                eval_dt,
                l4d2_dir.as_deref(),
            );
            changed = true;
        }
        changed
    }

    /// Ensures the K-Lab Studio theme and language-appropriate font chain are applied to `ctx`.
    /// Returns `true` if `apply_studio_fonts` was called during this pass.
    pub fn ensure_theme_and_fonts(&mut self, ctx: &egui::Context) -> bool {
        if !self.theme_initialized {
            apply_klab_studio_theme(ctx);
            self.theme_initialized = true;
        }
        if self.film_grain_handle.is_none() {
            self.film_grain_handle = Some(load_film_grain_texture(ctx));
        }

        if self.loaded_font_language != Some(self.wb.resolved_language) {
            apply_studio_fonts(ctx, self.wb.ui_language);
            self.loaded_font_language = Some(self.wb.resolved_language);
            true
        } else {
            false
        }
    }

    /// Returns the latest generated [`crate::state::PortraitPreviewRgba`] if its revision exceeds
    /// the last revision uploaded to the GPU backend.
    pub fn take_dirty_portrait_preview(
        &mut self,
    ) -> Option<&crate::state::PortraitPreviewRgba> {
        let settings = self.wb.options.portrait_settings.clone();
        let preview = self.wb.portraits.ensure_preview_generated(&settings);
        if preview.revision != self.last_uploaded_portrait_revision {
            self.last_uploaded_portrait_revision = preview.revision;
            self.wb.portraits.cached_preview.as_ref()
        } else {
            None
        }
    }

    /// Executes one full 4-zone `egui` layout pass inside `ctx.run(...)`.
    pub fn render_ui(
        &mut self,
        ctx: &egui::Context,
        textures: &StudioRenderTextures,
    ) -> StudioFrameOutput {
        let mut fonts_reloaded = self.ensure_theme_and_fonts(ctx);
        let mut actions = Vec::new();

        // Ensure cached portrait previews stay fresh when Portrait mode is active.
        let portrait_rev = if self.wb.workspace_mode == WorkspaceMode::Portrait {
            let settings = self.wb.options.portrait_settings.clone();
            Some(self.wb.portraits.ensure_preview_generated(&settings).revision)
        } else {
            self.wb.portraits.cached_preview.as_ref().map(|p| p.revision)
        };

        let mut effective_textures = textures.clone();
        if effective_textures.film_grain.is_none() {
            effective_textures.film_grain = self.film_grain_handle.as_ref().map(|h| h.id());
        }

        // 1. Top 48px Plan A Single-Row Mode Bar
        show_header(
            ctx,
            &mut self.wb,
            &effective_textures,
            &mut self.selected_unity_avatar_idx,
            &mut actions,
        );

        // If the user switched UI language in the header, immediately reload fonts before
        // rendering the remaining panels so the next frame already uses the new CJK priority.
        if self.loaded_font_language != Some(self.wb.resolved_language) {
            apply_studio_fonts(ctx, self.wb.ui_language);
            self.loaded_font_language = Some(self.wb.resolved_language);
            fonts_reloaded = true;
        }

        // 2. Left 256px Persistent Preset CRUD & 8-Survivor Roster Rail
        show_roster_rail(
            ctx,
            &mut self.wb,
            &effective_textures,
            &mut self.roster_rail_ui,
        );

        // 3. Right Full-Height Independent Scrollable Mode Workspace
        show_right_panel(
            ctx,
            &mut self.wb,
            &effective_textures,
            &mut self.right_panel_ui,
            &mut actions,
        );

        // 4. Center Maximized Neutral 3D Stage (with conditional 56px Preview3D playback strip)
        let viewport = show_viewport_panel(
            ctx,
            &mut self.wb,
            &effective_textures,
            &mut self.animation_playing,
            &mut actions,
        );
        self.last_viewport_rect_points = viewport.viewport_rect_points;

        StudioFrameOutput {
            actions,
            viewport,
            language_fonts_reloaded: fonts_reloaded,
            portrait_preview_revision: portrait_rev,
        }
    }
}
