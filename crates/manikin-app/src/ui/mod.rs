//! K-Lab Precision Dark Studio UI foundation (`eframe` + `egui` 0.29 + `egui-wgpu`).
//!
//! - [`theme`]: K-Lab industrial slate color tokens, `2.0px` sharp rounding, 3-tier typography,
//!   and zero-shadow flat studio widgets.
//! - [`fonts`]: 4-language (`en` / `zh-CN` / `zh-TW` / `ja`) Windows/macOS system font loader
//!   (`segoeui.ttf`, `consola.ttf`, `msyh.ttc`, `msjh.ttc`, `YuGothM.ttc`/`meiryo.ttc`) with
//!   active-language-first CJK ordering and TrueType/TTC validation.
//! - [`eframe_app`]: Official cross-platform `eframe::App` host (`EframeStudioHost`) and headless
//!   `wgpu` `--verify-ui` offscreen studio compositor.

pub mod app;
pub mod eframe_app;
pub mod fonts;
pub mod header;
pub mod inspector;
pub mod right_panel;
pub mod roster_rail;
pub mod theme;
pub mod viewport_panel;

use image::ImageFormat;

/// Embedded official K-Lab Bauhaus `4n` multi-resolution `Manikin.ico` bytes (16px..256px PNGs).
pub const APP_ICON_ICO_BYTES: &[u8] = include_bytes!("../../assets/Manikin.ico");

/// Decodes the icon entry from [`APP_ICON_ICO_BYTES`] closest to `preferred_size` (e.g. `64` or
/// `32` for Win32 window titlebar/taskbar icons) into straight `RGBA8` pixel data `(rgba, w, h)`.
pub fn load_app_icon_rgba(preferred_size: u32) -> Result<(Vec<u8>, u32, u32), String> {
    parse_ico_entry_rgba(APP_ICON_ICO_BYTES, preferred_size)
}

/// Opens a native folder picker for selecting a Unity project directory.
pub fn pick_unity_project_folder() -> Option<std::path::PathBuf> {
    rfd::FileDialog::new()
        .set_title("Select Unity Project Folder")
        .pick_folder()
}

/// Opens a native file picker for third-party Left 4 Dead 2 weapon/prop `.vpk` or `.mdl` assets.
pub fn pick_third_party_weapon_file() -> Option<std::path::PathBuf> {
    rfd::FileDialog::new()
        .set_title("Load Third-Party Weapon / Prop (.vpk / .mdl)")
        .add_filter("Source Engine Weapon / Prop", &["vpk", "mdl"])
        .pick_file()
}

/// Opens a native folder picker for selecting an L4D2 game root or export directory.
pub fn pick_directory(title: &str) -> Option<std::path::PathBuf> {
    rfd::FileDialog::new().set_title(title).pick_folder()
}

/// Opens a native save-file dialog for exporting a single `.vpk` add-on.
pub fn pick_vpk_save_path(default_file_name: &str) -> Option<std::path::PathBuf> {
    rfd::FileDialog::new()
        .set_title("Export Left 4 Dead 2 VPK")
        .set_file_name(default_file_name)
        .add_filter("Valve Pak Archive", &["vpk"])
        .save_file()
}

/// Opens a native file picker for a custom VGUI portrait image (`.png`, `.jpg`, `.webp`, `.bmp`, `.tga`).
pub fn pick_portrait_image_file() -> Option<std::path::PathBuf> {
    rfd::FileDialog::new()
        .set_title("Choose Portrait Image")
        .add_filter("Image Files", &["png", "jpg", "jpeg", "webp", "bmp", "tga"])
        .pick_file()
}

/// Opens a native file picker for a tool executable (`Unity.exe`, `nekomdl.exe`, etc.).
pub fn pick_executable_file(title: &str) -> Option<std::path::PathBuf> {
    let dialog = rfd::FileDialog::new().set_title(title);
    #[cfg(target_os = "windows")]
    let dialog = dialog.add_filter("Executable", &["exe"]);
    dialog.pick_file()
}

/// Opens a directory in the operating system's native file manager.
pub fn open_folder_in_file_manager(path: &std::path::Path) {
    if !path.is_dir() {
        return;
    }
    #[cfg(target_os = "windows")]
    {
        let _ = std::process::Command::new("explorer").arg(path).spawn();
    }
    #[cfg(target_os = "macos")]
    {
        let _ = std::process::Command::new("open").arg(path).spawn();
    }
    #[cfg(all(unix, not(target_os = "macos")))]
    {
        let _ = std::process::Command::new("xdg-open").arg(path).spawn();
    }
}

/// Parses an ICO buffer containing PNG-encoded icon frames and decodes the entry closest to
/// `preferred_size`.
pub fn parse_ico_entry_rgba(
    ico_bytes: &[u8],
    preferred_size: u32,
) -> Result<(Vec<u8>, u32, u32), String> {
    if ico_bytes.len() < 6 {
        return Err("ICO buffer is shorter than 6-byte header".to_owned());
    }
    let reserved = u16::from_le_bytes([ico_bytes[0], ico_bytes[1]]);
    let ico_type = u16::from_le_bytes([ico_bytes[2], ico_bytes[3]]);
    let count = u16::from_le_bytes([ico_bytes[4], ico_bytes[5]]) as usize;
    if reserved != 0 || ico_type != 1 || count == 0 {
        return Err(format!(
            "Invalid ICO header (reserved={reserved}, type={ico_type}, count={count})"
        ));
    }

    let mut best: Option<(u32, usize, usize)> = None;
    for idx in 0..count {
        let dir_off = 6 + idx * 16;
        let entry = ico_bytes
            .get(dir_off..dir_off + 16)
            .ok_or_else(|| format!("Truncated ICO directory entry {idx}"))?;
        let raw_w = entry[0] as u32;
        let dim = if raw_w == 0 { 256 } else { raw_w };
        let byte_len = u32::from_le_bytes([entry[8], entry[9], entry[10], entry[11]]) as usize;
        let offset = u32::from_le_bytes([entry[12], entry[13], entry[14], entry[15]]) as usize;
        let dist = dim.abs_diff(preferred_size);
        match best {
            Some((best_dist, _, _)) if best_dist <= dist => {}
            _ => best = Some((dist, offset, byte_len)),
        }
    }

    let (_, offset, byte_len) =
        best.ok_or_else(|| "ICO archive contains no icon frames".to_owned())?;
    let end = offset
        .checked_add(byte_len)
        .ok_or_else(|| "ICO entry offset overflow".to_owned())?;
    let frame = ico_bytes
        .get(offset..end)
        .ok_or_else(|| "ICO frame points past end of buffer".to_owned())?;

    let img = image::load_from_memory_with_format(frame, ImageFormat::Png)
        .map_err(|err| format!("Failed to decode PNG icon frame: {err}"))?
        .to_rgba8();
    let (w, h) = img.dimensions();
    Ok((img.into_raw(), w, h))
}

pub use app::{ManikinStudioApp, StudioAction, StudioRenderTextures};
pub use fonts::{
    apply_studio_fonts, load_studio_fonts_for_language, load_studio_fonts_from_dir,
    validate_font_data,
};
pub use theme::{
    apply_klab_studio_theme, build_klab_studio_style, primary_button, secondary_button,
    studio_card_frame, studio_panel_frame, FONT_SIZE_BODY, FONT_SIZE_HEADING, FONT_SIZE_SMALL,
    STUDIO_ROUNDING,
};

pub use eframe_app::{run_native_window, run_verify_ui, EframeStudioHost};

#[cfg(test)]
mod tests {
    use super::*;
    use manikin_i18n::{tr, ResolvedLanguage, TrKey};

    #[test]
    fn embedded_manikin_ico_decodes_cleanly() {
        let (rgba_64, w64, h64) = load_app_icon_rgba(64).expect("decode 64x64 app icon");
        assert_eq!((w64, h64), (64, 64));
        assert_eq!(rgba_64.len(), 64 * 64 * 4);
        assert!(rgba_64.iter().any(|&b| b > 0));

        let (rgba_256, w256, h256) = load_app_icon_rgba(256).expect("decode 256x256 app icon");
        assert_eq!((w256, h256), (256, 256));
        assert_eq!(rgba_256.len(), 256 * 256 * 4);
    }

    #[test]
    fn all_studio_ui_tr_keys_have_natural_english_with_zero_cjk() {
        let ui_keys = [
            TrKey::UiHeaderOpenUnityProject,
            TrKey::UiHeaderRosterMatrix,
            TrKey::UiHeaderCheckUpdates,
            TrKey::UiHeaderUpdateNow,
            TrKey::UiLabelHeightMode,
            TrKey::UiHeightModeMatchSurvivor,
            TrKey::UiHeightModeUniformMedian,
            TrKey::UiHeightModeCustomScale,
            TrKey::UiLabelOutlineWidth,
            TrKey::UiOptExport1pVArms,
            TrKey::UiOptCullHiddenBody,
            TrKey::UiVoiceBtnAudition,
            TrKey::UiVoiceStatusBundledIntoVpk,
            TrKey::UiVoiceStatusPlaying,
            TrKey::UiVoiceStatusError,
            TrKey::UiSectionAddonMetadata,
            TrKey::UiLabelAddonVersion,
            TrKey::UiViewportMode3pOrbit,
            TrKey::UiViewportMode1pWeapon,
            TrKey::UiViewportWeaponLabel,
            TrKey::UiViewportActionLabel,
            TrKey::UiViewportLightingStudioIndoor,
            TrKey::UiViewportLightingOutdoor,
            TrKey::UiViewportToggleCage72,
            TrKey::UiViewportToggleSkeleton,
            TrKey::UiViewportToggleAttachments,
            TrKey::UiViewportToggleJiggleCones,
            TrKey::UiViewportToggleWireframe,
            TrKey::UiViewportResetView,
            TrKey::UiViewportFocusHead,
            TrKey::UiViewportAnimCategory,
            TrKey::UiViewportAnimSearchPlaceholder,
            TrKey::UiViewportAnimSequence,
            TrKey::UiViewportAnimSpeed,
            TrKey::UiViewportBodygroups,
            TrKey::UiViewportFacialFlexesVta,
            TrKey::UiViewportEmptyHint,
            TrKey::UiTabVguiPortraits,
            TrKey::UiTabDiagnosticsConflicts,
            TrKey::UiTabEnvironment,
            TrKey::UiTabBuildLog,
            TrKey::UiPortraitBackdropPreset,
            TrKey::UiPortraitCustomColor,
            TrKey::UiPortraitResetFraming,
            TrKey::UiPortraitRestoreAuto3d,
            TrKey::UiPortraitReplaceHudPanel,
            TrKey::UiPortraitFollowMain,
            TrKey::UiPortraitReplaceIncap,
            TrKey::UiPortraitClearOverride,
            TrKey::UiPortraitSlotHudPanel,
            TrKey::UiPortraitSlotIncap,
            TrKey::UiPortraitSlotLobby,
            TrKey::UiPortraitSlotAddonThumbnail,
            TrKey::UiDiagPreflightSummary,
            TrKey::UiDiagEmptyHint,
            TrKey::UiDiagScanConflictsBtn,
            TrKey::UiEnvPathUnity,
            TrKey::UiEnvPathL4d2,
            TrKey::UiEnvPathNekomdl,
            TrKey::UiEnvPathBrowse,
            TrKey::UiEnvPathAutoDetected,
            TrKey::UiLogCopyBtn,
            TrKey::UiLogClearBtn,
            TrKey::UiLogEmptyHint,
            TrKey::UiFooterExportRoster,
            TrKey::UiFooterReady,
            TrKey::UiFooterWorking,
            TrKey::UiRosterSaveToSlot,
            TrKey::UiRosterActivePreset,
            TrKey::UiRosterUnsavedHint,
            TrKey::UiRosterIncludeInBatch,
            TrKey::UiRosterEmptySlot,
            TrKey::UiVoiceModeOriginal,
            TrKey::UiVoiceModePreset,
            TrKey::UiVoiceModeCustomFolder,
            TrKey::UiVoiceCustomChooseFolder,
            TrKey::UiVoiceCustomOpenFolder,
            TrKey::UiVoiceCustomClearFolder,
            TrKey::UiVoiceCustomNoFolderSelected,
            TrKey::UiVoiceCustomScanning,
            TrKey::UiVoiceCustomScanSummary,
            TrKey::UiVoiceCustomEmptyWarning,
            TrKey::UiVoiceCustomFallbackHint,
            TrKey::UiVoiceCustomBtnAudition,
            TrKey::UiVoiceCustomStatusBundled,
        ];

        for key in ui_keys {
            let en = tr(ResolvedLanguage::En, key);
            assert!(!en.trim().is_empty(), "{key:?} empty in en");
            assert!(
                !en.chars().any(|c| matches!(
                    c as u32,
                    0x3000..=0x303F
                        | 0x3040..=0x30FF
                        | 0x3400..=0x4DBF
                        | 0x4E00..=0x9FFF
                        | 0xF900..=0xFAFF
                        | 0xFF00..=0xFFEF
                )),
                "{key:?} English text contains CJK: {en:?}"
            );
            // Natural Sentence case: never shout whole labels in ALL CAPS.
            let alpha_count = en.chars().filter(|c| c.is_ascii_alphabetic()).count();
            let lower_count = en.chars().filter(|c| c.is_ascii_lowercase()).count();
            if alpha_count >= 5 {
                assert!(
                    lower_count > 0,
                    "{key:?} English text appears to be ALL CAPS: {en:?}"
                );
            }
            for lang in ResolvedLanguage::ALL {
                assert!(
                    !tr(lang, key).trim().is_empty(),
                    "{key:?} empty in {lang:?}"
                );
            }
        }
    }

    #[test]
    fn tri_state_voice_mode_and_custom_folder_scan_transitions() {
        use crate::state::{CustomVoiceScanState, VoiceSelectionMode, WorkbenchState};
        use manikin_core::audio::wav_vdat::WavVdatCodec;
        use manikin_core::models::{SurvivorId, VoicePresetId, VoiceSelection};

        let tmp = std::env::temp_dir().join(format!(
            "manikin_ui_voice_mode_test_{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&tmp);
        std::fs::create_dir_all(&tmp).expect("create temp voice dir");

        let profile_path = tmp.join("workspace-profile.json");
        let voice_dir = tmp.join("custom_zoey");
        std::fs::create_dir_all(&voice_dir).expect("create custom voice dir");

        let samples: Vec<f32> = (0..1024).map(|n| (n as f32 * 0.05).sin() * 0.3).collect();
        let wav_bytes = WavVdatCodec::encode_pcm16_mono_wav(&samples, 44_100, None, None).0;
        std::fs::write(voice_dir.join("hurrah01.wav"), &wav_bytes).expect("write wav");

        let mut wb = WorkbenchState::new_with_dirs(Some(profile_path), None, None, None);
        wb.select_survivor(SurvivorId::Zoey);
        assert_eq!(wb.voice_mode, VoiceSelectionMode::Original);
        assert_eq!(wb.options.voice_selection(), VoiceSelection::Original);

        wb.set_voice_mode(VoiceSelectionMode::Preset);
        assert_eq!(wb.voice_mode, VoiceSelectionMode::Preset);
        assert_ne!(wb.options.voice_preset_id, VoicePresetId::None);

        wb.set_custom_voice_dir(Some(voice_dir.clone()));
        assert_eq!(wb.voice_mode, VoiceSelectionMode::CustomFolder);
        assert_eq!(
            wb.options.voice_selection(),
            VoiceSelection::CustomFolder(voice_dir.clone())
        );
        assert_eq!(wb.options.voice_preset_id, VoicePresetId::None);

        wb.voice_audition
            .set_custom_scan_sync(&voice_dir, SurvivorId::Zoey);
        match wb.voice_audition.custom_scan_state() {
            CustomVoiceScanState::Ready(scan) => {
                assert_eq!(scan.entries.len(), 1);
                assert_eq!(scan.wav_count, 1);
            }
            other => panic!("expected Ready scan state, got: {other:?}"),
        }

        wb.set_custom_voice_dir(None);
        assert_eq!(wb.options.voice_selection(), VoiceSelection::Original);
        assert_eq!(wb.voice_mode, VoiceSelectionMode::CustomFolder);

        wb.set_voice_mode(VoiceSelectionMode::Original);
        assert_eq!(wb.voice_mode, VoiceSelectionMode::Original);
        assert_eq!(wb.options.voice_selection(), VoiceSelection::Original);

        let _ = std::fs::remove_dir_all(&tmp);
    }
}
