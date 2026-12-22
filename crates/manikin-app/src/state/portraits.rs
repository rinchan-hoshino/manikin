//! VGUI 4-Portrait Workshop state and live RGBA8 preview image generator.
//!
//! Manages the 6 curated backdrop presets + custom RGB hex color, zoom/pan framing controls,
//! custom incap image override, and live RGBA8 preview generation for all 4 L4D2 VGUI slots:
//! - `panel` (`128x128` HUD portrait)
//! - `incap` (`256x128` incapacitated portrait with crimson card & ECG trace)
//! - `lobby` (`256x256` lobby portrait)
//! - `addonimage` (`256x256` Workshop/Addon thumbnail, plus `select` `256x256` vignette)

use crate::wgpu_viewport::png_codec::convert_image_file_to_png_bytes;
use manikin_core::formats::vgui_portrait::{VguiPortraitComposer, VguiPortraitEncodedSet};
use manikin_core::models::{
    PortraitBackgroundPreset, PortraitCameraFramingPreset, PortraitSourceMode, VguiPortraitSettings,
};
use manikin_i18n::{tr, ResolvedLanguage, TrKey};
use std::path::Path;

/// All 6 curated VGUI portrait backdrop presets in UI order.
pub const PORTRAIT_BG_PRESETS: [PortraitBackgroundPreset; 6] = [
    PortraitBackgroundPreset::SurvivalColdSteel,
    PortraitBackgroundPreset::WarmAmberBacklight,
    PortraitBackgroundPreset::DeepTealNightFog,
    PortraitBackgroundPreset::CrimsonAlert,
    PortraitBackgroundPreset::SolidColor,
    PortraitBackgroundPreset::Transparent,
];

/// All 4 3D camera framing presets in UI order.
pub const PORTRAIT_FRAMING_PRESETS: [PortraitCameraFramingPreset; 4] = [
    PortraitCameraFramingPreset::StandardBust,
    PortraitCameraFramingPreset::HeadCloseUp,
    PortraitCameraFramingPreset::ThreeQuarterPortrait,
    PortraitCameraFramingPreset::CurrentViewport,
];

/// Localized label for a [`PortraitBackgroundPreset`].
pub fn portrait_bg_label(lang: ResolvedLanguage, preset: PortraitBackgroundPreset) -> &'static str {
    let key = match preset {
        PortraitBackgroundPreset::SurvivalColdSteel => TrKey::PortraitBgSurvivalColdSteel,
        PortraitBackgroundPreset::WarmAmberBacklight => TrKey::PortraitBgWarmAmberBacklight,
        PortraitBackgroundPreset::DeepTealNightFog => TrKey::PortraitBgDeepTealNightFog,
        PortraitBackgroundPreset::CrimsonAlert => TrKey::PortraitBgCrimsonAlert,
        PortraitBackgroundPreset::SolidColor => TrKey::PortraitBgSolidColor,
        PortraitBackgroundPreset::Transparent => TrKey::PortraitBgTransparent,
    };
    tr(lang, key)
}

/// Localized label for a [`PortraitCameraFramingPreset`].
pub fn portrait_framing_label(
    lang: ResolvedLanguage,
    preset: PortraitCameraFramingPreset,
) -> &'static str {
    let key = match preset {
        PortraitCameraFramingPreset::StandardBust => TrKey::PortraitFrameStandardBust,
        PortraitCameraFramingPreset::HeadCloseUp => TrKey::PortraitFrameHeadCloseUp,
        PortraitCameraFramingPreset::ThreeQuarterPortrait => TrKey::PortraitFrameThreeQuarter,
        PortraitCameraFramingPreset::CurrentViewport => TrKey::PortraitFrameCurrentViewport,
    };
    tr(lang, key)
}

/// Live RGBA8888 preview buffers ready to upload to `egui` textures in the VGUI Portrait Workshop.
#[derive(Debug, Clone)]
pub struct PortraitPreviewRgba {
    pub panel_width: usize,
    pub panel_height: usize,
    pub panel_rgba: Vec<u8>,

    pub incap_width: usize,
    pub incap_height: usize,
    pub incap_rgba: Vec<u8>,

    pub lobby_width: usize,
    pub lobby_height: usize,
    pub lobby_rgba: Vec<u8>,

    pub select_width: usize,
    pub select_height: usize,
    pub select_rgba: Vec<u8>,

    /// `addonimage.jpg` preview buffer (`256x256` RGBA8, opaque RGB over studio backdrop).
    pub addonimage_width: usize,
    pub addonimage_height: usize,
    pub addonimage_rgba: Vec<u8>,

    pub revision: u64,
}

/// Stateful VGUI 4-Portrait Workshop controller owned by [`super::WorkbenchState`].
#[derive(Debug, Clone, Default)]
pub struct PortraitWorkshopState {
    pub auto_3d_png: Option<Vec<u8>>,
    pub captured_3d_png: Option<Vec<u8>>,
    pub local_image_png: Option<Vec<u8>>,
    pub custom_panel_png: Option<Vec<u8>>,
    pub custom_incap_png: Option<Vec<u8>>,
    pub custom_rgb: [u8; 3],
    pub auto_3d_capture_needed: bool,
    pub dirty: bool,
    pub preview_revision: u64,
    pub cached_preview: Option<PortraitPreviewRgba>,
}

impl PortraitWorkshopState {
    pub fn new() -> Self {
        Self {
            auto_3d_png: None,
            captured_3d_png: None,
            local_image_png: None,
            custom_panel_png: None,
            custom_incap_png: None,
            custom_rgb: [0x1E, 0x29, 0x3B],
            auto_3d_capture_needed: false,
            dirty: true,
            preview_revision: 0,
            cached_preview: None,
        }
    }

    pub fn mark_dirty(&mut self) {
        self.dirty = true;
    }

    /// Marks that the 3D viewport host should automatically render a fresh 512x512 transparent
    /// default bust portrait into `auto_3d_png` on the next frame.
    pub fn request_auto_3d_capture(&mut self) {
        self.auto_3d_capture_needed = true;
    }

    pub fn set_auto_3d_png(&mut self, png_bytes: Vec<u8>) {
        self.auto_3d_png = if png_bytes.is_empty() {
            None
        } else {
            Some(png_bytes)
        };
        self.auto_3d_capture_needed = false;
        self.dirty = true;
    }

    pub fn set_captured_3d_png(
        &mut self,
        png_bytes: Vec<u8>,
        settings: &mut VguiPortraitSettings,
    ) {
        self.captured_3d_png = if png_bytes.is_empty() {
            None
        } else {
            Some(png_bytes)
        };
        if self.captured_3d_png.is_some() {
            settings.source_mode = PortraitSourceMode::Captured3D;
        }
        self.dirty = true;
    }

    pub fn set_local_image_file(
        &mut self,
        path: &Path,
        settings: &mut VguiPortraitSettings,
    ) -> Result<(), String> {
        let png = convert_image_file_to_png_bytes(path).map_err(|e| e.to_string())?;
        self.local_image_png = Some(png);
        settings.local_image_path = Some(path.display().to_string());
        settings.source_mode = PortraitSourceMode::LocalImage;
        self.dirty = true;
        Ok(())
    }

    /// Restores the main portrait source to the automatic 3D bust capture without wiping
    /// backdrop/framing preferences.
    pub fn restore_auto_3d_main(&mut self, settings: &mut VguiPortraitSettings) {
        self.captured_3d_png = None;
        self.local_image_png = None;
        settings.local_image_path = None;
        settings.source_mode = PortraitSourceMode::Auto3D;
        if self.auto_3d_png.is_none() {
            self.auto_3d_capture_needed = true;
        }
        self.dirty = true;
    }

    pub fn set_custom_panel_image_file(
        &mut self,
        path: &Path,
        settings: &mut VguiPortraitSettings,
    ) -> Result<(), String> {
        let png = convert_image_file_to_png_bytes(path).map_err(|e| e.to_string())?;
        self.custom_panel_png = Some(png);
        settings.custom_panel_image_path = Some(path.display().to_string());
        settings.use_custom_panel_image = true;
        self.dirty = true;
        Ok(())
    }

    pub fn clear_custom_panel_image(&mut self, settings: &mut VguiPortraitSettings) {
        self.custom_panel_png = None;
        settings.custom_panel_image_path = None;
        settings.use_custom_panel_image = false;
        self.dirty = true;
    }

    pub fn set_custom_incap_image_file(
        &mut self,
        path: &Path,
        settings: &mut VguiPortraitSettings,
    ) -> Result<(), String> {
        let png = convert_image_file_to_png_bytes(path).map_err(|e| e.to_string())?;
        self.custom_incap_png = Some(png);
        settings.custom_incap_image_path = Some(path.display().to_string());
        settings.use_custom_incap_image = true;
        self.dirty = true;
        Ok(())
    }

    pub fn clear_custom_incap_image(&mut self, settings: &mut VguiPortraitSettings) {
        self.custom_incap_png = None;
        settings.custom_incap_image_path = None;
        settings.use_custom_incap_image = false;
        self.dirty = true;
    }

    pub fn set_background_preset(
        &mut self,
        preset: PortraitBackgroundPreset,
        settings: &mut VguiPortraitSettings,
    ) {
        if settings.background_preset != preset {
            settings.background_preset = preset;
            self.dirty = true;
        }
    }

    pub fn set_custom_rgb(&mut self, rgb: [u8; 3], settings: &mut VguiPortraitSettings) {
        self.custom_rgb = rgb;
        settings.custom_background_hex = format!("#{:02X}{:02X}{:02X}", rgb[0], rgb[1], rgb[2]);
        settings.background_preset = PortraitBackgroundPreset::SolidColor;
        self.dirty = true;
    }

    pub fn sync_custom_rgb_from_settings(&mut self, settings: &VguiPortraitSettings) {
        if let Some((r, g, b)) =
            VguiPortraitSettings::try_parse_hex_rgb(Some(&settings.custom_background_hex))
        {
            self.custom_rgb = [r, g, b];
        }
    }

    pub fn set_framing(
        &mut self,
        zoom: f32,
        pan_x: f32,
        pan_y: f32,
        settings: &mut VguiPortraitSettings,
    ) {
        settings.zoom = zoom.clamp(0.5, 3.0);
        settings.pan_x = pan_x.clamp(-1.0, 1.0);
        settings.pan_y = pan_y.clamp(-1.0, 1.0);
        self.dirty = true;
    }

    /// Resets zoom/pan framing to defaults without discarding captured/local source images.
    pub fn reset_framing(&mut self, settings: &mut VguiPortraitSettings) {
        settings.zoom = 1.0;
        settings.pan_x = 0.0;
        settings.pan_y = 0.0;
        self.dirty = true;
    }

    /// Resets the entire portrait studio to Auto 3D default settings.
    pub fn reset_to_auto_default(&mut self, settings: &mut VguiPortraitSettings) {
        *settings = VguiPortraitSettings::default();
        self.captured_3d_png = None;
        self.local_image_png = None;
        self.custom_panel_png = None;
        self.custom_incap_png = None;
        self.custom_rgb = [0x1E, 0x29, 0x3B];
        self.dirty = true;
    }

    /// Resolves effective main portrait source PNG bytes according to `settings.source_mode`.
    pub fn resolve_main_source_bytes(&mut self, settings: &VguiPortraitSettings) -> Option<Vec<u8>> {
        match settings.source_mode {
            PortraitSourceMode::LocalImage => {
                if let Some(bytes) = self.local_image_png.as_ref().filter(|b| !b.is_empty()) {
                    return Some(bytes.clone());
                }
                if let Some(path) = settings
                    .local_image_path
                    .as_deref()
                    .filter(|s| !s.trim().is_empty())
                {
                    if let Ok(png) = convert_image_file_to_png_bytes(Path::new(path)) {
                        self.local_image_png = Some(png.clone());
                        return Some(png);
                    }
                }
            }
            PortraitSourceMode::Captured3D => {
                if let Some(bytes) = self.captured_3d_png.as_ref().filter(|b| !b.is_empty()) {
                    return Some(bytes.clone());
                }
            }
            PortraitSourceMode::Auto3D => {}
        }
        self.auto_3d_png.clone()
    }

    /// Resolves effective custom HUD panel source PNG bytes when `use_custom_panel_image` is enabled.
    pub fn resolve_panel_source_bytes(
        &mut self,
        settings: &VguiPortraitSettings,
    ) -> Option<Vec<u8>> {
        if !settings.use_custom_panel_image {
            return None;
        }
        if let Some(bytes) = self.custom_panel_png.as_ref().filter(|b| !b.is_empty()) {
            return Some(bytes.clone());
        }
        if let Some(path) = settings
            .custom_panel_image_path
            .as_deref()
            .filter(|s| !s.trim().is_empty())
        {
            if let Ok(png) = convert_image_file_to_png_bytes(Path::new(path)) {
                self.custom_panel_png = Some(png.clone());
                return Some(png);
            }
        }
        None
    }

    /// Resolves effective custom incap source PNG bytes when `use_custom_incap_image` is enabled.
    pub fn resolve_incap_source_bytes(
        &mut self,
        settings: &VguiPortraitSettings,
    ) -> Option<Vec<u8>> {
        if !settings.use_custom_incap_image {
            return None;
        }
        if let Some(bytes) = self.custom_incap_png.as_ref().filter(|b| !b.is_empty()) {
            return Some(bytes.clone());
        }
        if let Some(path) = settings
            .custom_incap_image_path
            .as_deref()
            .filter(|s| !s.trim().is_empty())
        {
            if let Ok(png) = convert_image_file_to_png_bytes(Path::new(path)) {
                self.custom_incap_png = Some(png.clone());
                return Some(png);
            }
        }
        None
    }

    /// Re-composes all 4 VGUI preview RGBA8 buffers (`panel`, `incap`, `lobby`, `select`,
    /// `addonimage`) via [`VguiPortraitComposer`] if dirty or not yet generated.
    pub fn ensure_preview_generated(
        &mut self,
        settings: &VguiPortraitSettings,
    ) -> &PortraitPreviewRgba {
        if self.dirty || self.cached_preview.is_none() {
            let main_bytes = self.resolve_main_source_bytes(settings);
            let panel_bytes = self.resolve_panel_source_bytes(settings);
            let incap_bytes = self.resolve_incap_source_bytes(settings);
            let slots = VguiPortraitComposer::compose_all_four_slots_with_overrides(
                main_bytes.as_deref(),
                panel_bytes.as_deref(),
                incap_bytes.as_deref(),
                Some(settings),
            );
            // addonimage.jpg is opaque RGB flattened from lobby_rgba over dark studio matte.
            let mut addonimage_rgba = slots.lobby_rgba.clone();
            for px in addonimage_rgba.chunks_exact_mut(4) {
                let a = px[3] as f32 / 255.0;
                px[0] = ((px[0] as f32) * a + 16.0 * (1.0 - a)).round().clamp(0.0, 255.0) as u8;
                px[1] = ((px[1] as f32) * a + 20.0 * (1.0 - a)).round().clamp(0.0, 255.0) as u8;
                px[2] = ((px[2] as f32) * a + 28.0 * (1.0 - a)).round().clamp(0.0, 255.0) as u8;
                px[3] = 255;
            }

            self.preview_revision = self.preview_revision.wrapping_add(1);
            self.cached_preview = Some(PortraitPreviewRgba {
                panel_width: VguiPortraitComposer::PANEL_SIZE,
                panel_height: VguiPortraitComposer::PANEL_SIZE,
                panel_rgba: slots.panel_rgba,
                incap_width: VguiPortraitComposer::INCAP_WIDTH,
                incap_height: VguiPortraitComposer::INCAP_HEIGHT,
                incap_rgba: slots.incap_rgba,
                lobby_width: VguiPortraitComposer::LOBBY_SIZE,
                lobby_height: VguiPortraitComposer::LOBBY_SIZE,
                lobby_rgba: slots.lobby_rgba,
                select_width: VguiPortraitComposer::SELECT_SIZE,
                select_height: VguiPortraitComposer::SELECT_SIZE,
                select_rgba: slots.select_rgba,
                addonimage_width: VguiPortraitComposer::LOBBY_SIZE,
                addonimage_height: VguiPortraitComposer::LOBBY_SIZE,
                addonimage_rgba,
                revision: self.preview_revision,
            });
            self.dirty = false;
        }
        self.cached_preview
            .as_ref()
            .expect("portrait preview just generated")
    }

    /// Encodes all 4 VGUI `.vtf` textures plus `addonimage.jpg` for export.
    pub fn encode_all_for_export(
        &mut self,
        settings: &VguiPortraitSettings,
    ) -> VguiPortraitEncodedSet {
        let main_bytes = self.resolve_main_source_bytes(settings);
        let panel_bytes = self.resolve_panel_source_bytes(settings);
        let incap_bytes = self.resolve_incap_source_bytes(settings);
        VguiPortraitComposer::compose_and_encode_all_with_overrides(
            main_bytes.as_deref(),
            panel_bytes.as_deref(),
            incap_bytes.as_deref(),
            Some(settings),
        )
    }
}
