//! L4D2 compiler toolchain, Steam locator, VGUI portrait framing, live preview session,
//! VPK packaging helpers, and high-level `ManikinConverter` facade:
//! - [`steam_locator`]: Cross-drive Steam, L4D2, `pak01_dir.vpk`, `studiomdl.exe`, `vpk.exe`, and `nekomdl.exe` locator
//! - [`model_compiler`]: Isolated Source Engine MDL compiler runner (`gameinfo.txt` sandbox + stdout/stderr capture)
//! - [`portrait_framing`]: Bind-pose `ValveBiped.Bip01_Head1` VGUI portrait camera framing calculator
//! - [`preview_session`]: Stateful O(1) live-preview retarget cache and pose/jiggle/flex/attachment/viewmodel evaluation facade
//! - [`converter_vpk`]: Addon VPK filename formatting, installation, `addonlist.txt` updating, and preset voice pack bundling
//! - [`converter`]: High-level `ManikinConverter` facade (inspect, preflight, preview, single/8-pack/roster VPK conversion, live-preview incremental compile)

pub mod converter;
pub mod converter_vpk;
pub mod model_compiler;
pub mod portrait_framing;
pub mod preview_session;
pub mod steam_locator;

pub use converter::{
    AvatarInspectResult, AvatarMaterialSummary, AvatarPartSummary, ManikinConverter,
    ResolvedCompiler, RosterCompileItem, SharedMaterialBundle, SharedVguiPortraits, ALL_SURVIVORS,
};
pub use converter_vpk::{
    build_addon_vpk_file_name, build_standalone_custom_voice_vpk, build_standalone_voice_vpk,
    build_standalone_voice_vpk_from_clips, clean_original_vpk_stem, copy_directory_recursive,
    inject_sound_content_flag, install_vpk_to_addons, resolve_voice_pack_zip,
    sanitize_base_file_name, stage_custom_voice_folder_into_directory,
    stage_voice_pack_into_directory, stage_voice_pack_result_into_directory,
    update_addon_list_txt, ResolvedVoicePack, StagedVoicePackResult, StandaloneVoiceVpkReport,
    VoicePackResolveOutcome, MAX_ADDON_VPK_FILE_NAME_BYTES,
};
pub use model_compiler::{ModelCompileResult, ModelCompiler, EXPECTED_MODEL_EXTENSIONS};
pub use portrait_framing::{VguiPortraitCameraFrame, VguiPortraitFraming};
pub use preview_session::{
    build_preview_materials, AvatarPreviewSession, CachedVtfEntry, ConversionProgress,
    LivePreviewCompileCache, LivePreviewCompileReport, PreviewUpdateResult,
};
pub use steam_locator::{L4d2EnvironmentInfo, SteamLocator};
