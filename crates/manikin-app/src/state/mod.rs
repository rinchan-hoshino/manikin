//! Desktop workbench state machine, 8-survivor roster matrix, VGUI portrait studio,
//! 8-preset voice audition player, pure GitHub Releases auto-updater, and async job queue.

pub mod http;
pub mod jobs;
pub mod portraits;
pub mod preview;
pub mod roster;
pub mod updater;
pub mod voice_audition;
pub mod workbench;

pub use http::{http_get_bytes, http_get_bytes_with_progress, HttpError};
pub use jobs::{BackgroundJobManager, JobCommand, JobEvent, JobKind};
pub use portraits::{
    portrait_bg_label, portrait_framing_label, PortraitPreviewRgba, PortraitWorkshopState,
    PORTRAIT_BG_PRESETS, PORTRAIT_FRAMING_PRESETS,
};
pub use preview::{
    OrthogonalPreviewState, ScenarioFilter, ViewPersona, MAX_PLAYBACK_SPEED, MIN_PLAYBACK_SPEED,
};
pub use roster::{NamedPresetSummary, RosterMatrixState, RosterSlotState, ROSTER_ORDER};
pub use updater::{AppUpdaterController, UpdateConfigJson, UpdaterStatusSnapshot, UpdaterUiState};
pub use voice_audition::{
    preset_i18n_keys, CustomVoiceScanState, VoiceAuditionController, VoiceAuditionStatus,
    VoicePresetDisplayItem, ENV_VOICE_ASSET_DIR,
};
pub use workbench::{VoiceSelectionMode, WorkbenchState, WorkspaceMode};
