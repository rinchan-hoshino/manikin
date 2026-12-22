//! Backward-compatible atomic JSON persistence for `workspace-profile.json` and cached
//! VGUI portraits, natively supporting `ui_language` and per-slot/global `voice_preset_id`.
//!
//! Defaults to `%LocalAppData%\Manikin\workspace-profile.json` on Windows (or XDG data dir on Unix)
//! with `MANIKIN_PROFILE_PATH` environment variable override and explicit path injection for tests.

use crate::models::{
    PartExportMode, RetargetOptions, SurvivorId, VguiPortraitSettings, VoicePresetId,
    VoiceSelection,
};
use glam::Vec3;
use manikin_i18n::UiLanguage;
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};
use thiserror::Error;

#[derive(Debug, Error)]
pub enum ProfileError {
    #[error("I/O error while accessing workspace profile: {0}")]
    Io(#[from] std::io::Error),
    #[error("JSON error while serializing workspace profile: {0}")]
    Json(#[from] serde_json::Error),
}

fn default_true() -> bool {
    true
}

fn default_jiggle_cone() -> f32 {
    15.0
}

fn default_jiggle_stiffness() -> f32 {
    85.0
}

fn default_jiggle_damping() -> f32 {
    10.0
}

fn default_max_jiggle() -> usize {
    72
}

fn default_height_scale() -> f32 {
    1.0
}

/// Serializable snapshot of all user-tunable [`RetargetOptions`] fields persisted per-avatar
/// and per-survivor slot in `workspace-profile.json`.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct SavedConvertPreset {
    pub addon_title: String,
    #[serde(
        rename = "VoicePresetId",
        alias = "voicePresetId",
        alias = "voice_preset_id",
        default
    )]
    pub voice_preset_id: VoicePresetId,
    #[serde(
        rename = "CustomVoiceDir",
        alias = "customVoiceDir",
        alias = "custom_voice_dir",
        default
    )]
    pub custom_voice_dir: Option<String>,
    pub part_modes: BTreeMap<String, PartExportMode>,
    pub part_bodygroup_groups: BTreeMap<String, String>,
    pub part_bodygroup_options: BTreeMap<String, i32>,
    pub bodygroup_include_blank_overrides: BTreeMap<String, bool>,
    pub first_person_arm_part_overrides: BTreeMap<String, bool>,
    pub phys_bone_chain_overrides: BTreeMap<String, bool>,

    #[serde(default = "default_true")]
    pub enable_jiggle_bones: bool,
    #[serde(default = "default_jiggle_cone")]
    pub jiggle_cone_angle_deg: f32,
    #[serde(default = "default_jiggle_stiffness")]
    pub jiggle_stiffness: f32,
    #[serde(default = "default_jiggle_damping")]
    pub jiggle_damping: f32,
    #[serde(default = "default_max_jiggle")]
    pub max_jiggle_bone_count: usize,

    #[serde(default = "default_true")]
    pub match_reference_height: bool,
    pub uniform_median_survivor_height: bool,
    #[serde(default = "default_true")]
    pub enable_proportion_trick: bool,
    #[serde(default = "default_height_scale")]
    pub height_scale: f32,
    pub ground_offset_inches: f32,
    pub arm_fold_angle_deg: f32,
    pub weapon_hand_offset_x: f32,
    pub weapon_hand_offset_y: f32,
    pub weapon_hand_offset_z: f32,

    pub unlit_self_illum: bool,
    #[serde(default = "default_true")]
    pub enable_anime_lightwarp: bool,
    #[serde(default = "default_true")]
    pub enable_alpha_test_cutout: bool,
    pub enable_outline: bool,
    #[serde(default = "default_true")]
    pub generate_first_person_arms: bool,
    #[serde(default = "default_true")]
    pub generate_vgui_icons: bool,
    pub portrait_settings: VguiPortraitSettings,
}

impl Default for SavedConvertPreset {
    fn default() -> Self {
        Self {
            addon_title: String::new(),
            voice_preset_id: VoicePresetId::None,
            custom_voice_dir: None,
            part_modes: BTreeMap::new(),
            part_bodygroup_groups: BTreeMap::new(),
            part_bodygroup_options: BTreeMap::new(),
            bodygroup_include_blank_overrides: BTreeMap::new(),
            first_person_arm_part_overrides: BTreeMap::new(),
            phys_bone_chain_overrides: BTreeMap::new(),
            enable_jiggle_bones: true,
            jiggle_cone_angle_deg: 15.0,
            jiggle_stiffness: 85.0,
            jiggle_damping: 10.0,
            max_jiggle_bone_count: 72,
            match_reference_height: true,
            uniform_median_survivor_height: false,
            enable_proportion_trick: true,
            height_scale: 1.0,
            ground_offset_inches: 0.0,
            arm_fold_angle_deg: 0.0,
            weapon_hand_offset_x: 0.0,
            weapon_hand_offset_y: 0.0,
            weapon_hand_offset_z: 0.0,
            unlit_self_illum: false,
            enable_anime_lightwarp: true,
            enable_alpha_test_cutout: true,
            enable_outline: false,
            generate_first_person_arms: true,
            generate_vgui_icons: true,
            portrait_settings: VguiPortraitSettings::default(),
        }
    }
}

impl SavedConvertPreset {
    pub fn from_retarget_options(options: &RetargetOptions) -> Self {
        Self {
            addon_title: options.addon_title.clone(),
            voice_preset_id: options.voice_preset_id,
            custom_voice_dir: options.custom_voice_dir.as_ref().and_then(|p| {
                let trimmed = p.to_string_lossy().trim().to_owned();
                if trimmed.is_empty() {
                    None
                } else {
                    Some(trimmed)
                }
            }),
            part_modes: options.part_modes.clone(),
            part_bodygroup_groups: options.part_bodygroup_groups.clone(),
            part_bodygroup_options: options.part_bodygroup_options.clone(),
            bodygroup_include_blank_overrides: options.bodygroup_include_blank_overrides.clone(),
            first_person_arm_part_overrides: options.first_person_arm_part_overrides.clone(),
            phys_bone_chain_overrides: options.phys_bone_chain_overrides.clone(),
            enable_jiggle_bones: options.enable_jiggle_bones,
            jiggle_cone_angle_deg: options.jiggle_cone_angle_deg,
            jiggle_stiffness: options.jiggle_stiffness,
            jiggle_damping: options.jiggle_damping,
            max_jiggle_bone_count: options.max_jiggle_bone_count,
            match_reference_height: options.match_reference_height,
            uniform_median_survivor_height: options.uniform_median_survivor_height,
            enable_proportion_trick: options.enable_proportion_trick,
            height_scale: options.height_scale,
            ground_offset_inches: options.ground_offset_inches,
            arm_fold_angle_deg: options.arm_fold_angle_deg,
            weapon_hand_offset_x: options.weapon_hand_offset.x,
            weapon_hand_offset_y: options.weapon_hand_offset.y,
            weapon_hand_offset_z: options.weapon_hand_offset.z,
            unlit_self_illum: options.unlit_self_illum,
            enable_anime_lightwarp: options.enable_anime_lightwarp,
            enable_alpha_test_cutout: options.enable_alpha_test_cutout,
            enable_outline: options.enable_outline,
            generate_first_person_arms: options.generate_first_person_arms,
            generate_vgui_icons: options.generate_vgui_icons,
            portrait_settings: options.portrait_settings.clone(),
        }
    }

    pub fn to_retarget_options(
        &self,
        survivor: SurvivorId,
        portrait_bytes: Option<Vec<u8>>,
        incap_portrait_bytes: Option<Vec<u8>>,
    ) -> RetargetOptions {
        let mut opts = RetargetOptions {
            target_survivor: survivor,
            ..Default::default()
        };
        self.apply_to_retarget_options(&mut opts, true);
        opts.custom_vgui_portrait_bytes = portrait_bytes;
        opts.custom_vgui_incap_portrait_bytes = incap_portrait_bytes;
        opts
    }

    pub fn apply_to_retarget_options(
        &self,
        options: &mut RetargetOptions,
        replace_part_maps: bool,
    ) {
        if !self.addon_title.trim().is_empty() {
            options.addon_title = self.addon_title.clone();
        }
        if let Some(custom_dir) = normalize_optional_dir(&self.custom_voice_dir) {
            options.set_voice_selection(VoiceSelection::CustomFolder(PathBuf::from(custom_dir)));
        } else {
            options.set_voice_selection(VoiceSelection::Preset(self.voice_preset_id));
        }
        options.enable_jiggle_bones = self.enable_jiggle_bones;
        options.jiggle_cone_angle_deg = self.jiggle_cone_angle_deg;
        options.jiggle_stiffness = self.jiggle_stiffness;
        options.jiggle_damping = self.jiggle_damping;
        options.max_jiggle_bone_count = if self.max_jiggle_bone_count > 0 {
            self.max_jiggle_bone_count
        } else {
            56
        };
        options.match_reference_height = self.match_reference_height;
        options.uniform_median_survivor_height = self.uniform_median_survivor_height;
        options.enable_proportion_trick = self.enable_proportion_trick;
        options.height_scale = if self.height_scale > 0.1 && self.height_scale < 10.0 {
            self.height_scale
        } else {
            1.0
        };
        options.ground_offset_inches = self.ground_offset_inches;
        options.arm_fold_angle_deg = self.arm_fold_angle_deg;
        options.weapon_hand_offset = Vec3::new(
            self.weapon_hand_offset_x,
            self.weapon_hand_offset_y,
            self.weapon_hand_offset_z,
        );
        options.unlit_self_illum = self.unlit_self_illum;
        options.enable_anime_lightwarp = self.enable_anime_lightwarp;
        options.enable_alpha_test_cutout = self.enable_alpha_test_cutout;
        options.enable_outline = self.enable_outline;
        options.generate_first_person_arms = self.generate_first_person_arms;
        options.generate_vgui_icons = self.generate_vgui_icons;
        options.portrait_settings = self.portrait_settings.clone();

        if replace_part_maps {
            options.part_modes.clear();
            options.part_bodygroup_groups.clear();
            options.part_bodygroup_options.clear();
            options.bodygroup_include_blank_overrides.clear();
            options.first_person_arm_part_overrides.clear();
            options.phys_bone_chain_overrides.clear();
        }

        for (k, v) in &self.part_modes {
            options.part_modes.insert(k.clone(), *v);
        }
        for (k, v) in &self.part_bodygroup_groups {
            options.part_bodygroup_groups.insert(k.clone(), v.clone());
        }
        for (k, v) in &self.part_bodygroup_options {
            options.part_bodygroup_options.insert(k.clone(), *v);
        }
        for (k, v) in &self.bodygroup_include_blank_overrides {
            options
                .bodygroup_include_blank_overrides
                .insert(k.clone(), *v);
        }
        for (k, v) in &self.first_person_arm_part_overrides {
            options
                .first_person_arm_part_overrides
                .insert(k.clone(), *v);
        }
        for (k, v) in &self.phys_bone_chain_overrides {
            options.phys_bone_chain_overrides.insert(k.clone(), *v);
        }
    }

    pub fn content_equals(&self, other: &Self) -> bool {
        let feq = |a: f32, b: f32| (a - b).abs() <= 1e-4;
        if self.addon_title.trim() != other.addon_title.trim()
            || self.voice_preset_id != other.voice_preset_id
            || normalize_optional_dir(&self.custom_voice_dir)
                != normalize_optional_dir(&other.custom_voice_dir)
            || self.enable_jiggle_bones != other.enable_jiggle_bones
            || !feq(self.jiggle_cone_angle_deg, other.jiggle_cone_angle_deg)
            || !feq(self.jiggle_stiffness, other.jiggle_stiffness)
            || !feq(self.jiggle_damping, other.jiggle_damping)
            || self.max_jiggle_bone_count != other.max_jiggle_bone_count
            || self.match_reference_height != other.match_reference_height
            || self.uniform_median_survivor_height != other.uniform_median_survivor_height
            || self.enable_proportion_trick != other.enable_proportion_trick
            || !feq(self.height_scale, other.height_scale)
            || !feq(self.ground_offset_inches, other.ground_offset_inches)
            || !feq(self.arm_fold_angle_deg, other.arm_fold_angle_deg)
            || !feq(self.weapon_hand_offset_x, other.weapon_hand_offset_x)
            || !feq(self.weapon_hand_offset_y, other.weapon_hand_offset_y)
            || !feq(self.weapon_hand_offset_z, other.weapon_hand_offset_z)
            || self.unlit_self_illum != other.unlit_self_illum
            || self.enable_anime_lightwarp != other.enable_anime_lightwarp
            || self.enable_alpha_test_cutout != other.enable_alpha_test_cutout
            || self.enable_outline != other.enable_outline
            || self.generate_first_person_arms != other.generate_first_person_arms
            || self.generate_vgui_icons != other.generate_vgui_icons
        {
            return false;
        }

        portrait_settings_equals(&self.portrait_settings, &other.portrait_settings)
            && self.part_modes == other.part_modes
            && self.part_bodygroup_groups == other.part_bodygroup_groups
            && self.part_bodygroup_options == other.part_bodygroup_options
            && self.bodygroup_include_blank_overrides == other.bodygroup_include_blank_overrides
            && self.first_person_arm_part_overrides == other.first_person_arm_part_overrides
            && self.phys_bone_chain_overrides == other.phys_bone_chain_overrides
    }
}

fn portrait_settings_equals(a: &VguiPortraitSettings, b: &VguiPortraitSettings) -> bool {
    let feq = |x: f32, y: f32| (x - y).abs() <= 1e-3;
    let seq = |x: Option<&str>, y: Option<&str>| {
        x.unwrap_or("")
            .trim()
            .eq_ignore_ascii_case(y.unwrap_or("").trim())
    };
    a.source_mode == b.source_mode
        && a.background_preset == b.background_preset
        && seq(Some(&a.custom_background_hex), Some(&b.custom_background_hex))
        && a.camera_framing_preset == b.camera_framing_preset
        && a.include_current_pose_and_expression == b.include_current_pose_and_expression
        && seq(a.local_image_path.as_deref(), b.local_image_path.as_deref())
        && feq(a.zoom, b.zoom)
        && feq(a.pan_x, b.pan_x)
        && feq(a.pan_y, b.pan_y)
        && a.use_custom_incap_image == b.use_custom_incap_image
        && seq(
            a.custom_incap_image_path.as_deref(),
            b.custom_incap_image_path.as_deref(),
        )
        && a.apply_incap_injured_tint == b.apply_incap_injured_tint
}

/// Binding of a single survivor slot in a roster preset.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct SurvivorSlotBinding {
    pub survivor: SurvivorId,
    pub source_path: String,
    pub avatar_entry_id: Option<String>,
    pub avatar_display_name: String,
    pub options_preset: SavedConvertPreset,
    pub cached_portrait_path: Option<String>,
    pub cached_incap_portrait_path: Option<String>,
    /// Optional per-slot voice preset override (synced with `options_preset.voice_preset_id`).
    #[serde(
        rename = "VoicePresetId",
        alias = "voicePresetId",
        alias = "voice_preset_id",
        default
    )]
    pub voice_preset_id: VoicePresetId,
    /// Optional per-slot custom voice folder override (synced with `options_preset.custom_voice_dir`).
    #[serde(
        rename = "CustomVoiceDir",
        alias = "customVoiceDir",
        alias = "custom_voice_dir",
        default
    )]
    pub custom_voice_dir: Option<String>,
}

/// Alias for [`SurvivorSlotBinding`].
pub type SurvivorRosterSlot = SurvivorSlotBinding;

/// Named multi-survivor roster preset.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct NamedRosterPreset {
    pub id: String,
    pub name: String,
    pub updated_at_utc: String,
    pub bindings: BTreeMap<SurvivorId, SurvivorSlotBinding>,
}

impl Default for NamedRosterPreset {
    fn default() -> Self {
        Self {
            id: generate_short_id(),
            name: WorkspaceProfile::DEFAULT_PRESET_NAME.to_owned(),
            updated_at_utc: utc_timestamp_rfc3339(),
            bindings: BTreeMap::new(),
        }
    }
}

impl NamedRosterPreset {
    pub fn duplicate(&self, new_id: Option<&str>, new_name: Option<&str>) -> Self {
        Self {
            id: new_id
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(ToOwned::to_owned)
                .unwrap_or_else(generate_short_id),
            name: new_name
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(ToOwned::to_owned)
                .unwrap_or_else(|| self.name.clone()),
            updated_at_utc: utc_timestamp_rfc3339(),
            bindings: self.bindings.clone(),
        }
    }
}

/// Persistent workspace profile stored in `workspace-profile.json`.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct WorkspaceProfile {
    #[serde(
        rename = "UiLanguage",
        alias = "uiLanguage",
        alias = "ui_language",
        default
    )]
    pub ui_language: UiLanguage,
    #[serde(
        rename = "VoicePresetId",
        alias = "voicePresetId",
        alias = "voice_preset_id",
        default
    )]
    pub voice_preset_id: VoicePresetId,
    #[serde(
        rename = "CustomVoiceDir",
        alias = "customVoiceDir",
        alias = "custom_voice_dir",
        default
    )]
    pub custom_voice_dir: Option<String>,
    pub last_output_directory: Option<String>,
    pub last_unity_project_path: Option<String>,
    pub last_selected_survivor: SurvivorId,
    pub avatar_presets: BTreeMap<String, SavedConvertPreset>,
    pub presets: Vec<NamedRosterPreset>,
    pub active_preset_id: String,
    /// Legacy v0.11/v0.12 top-level bindings kept in sync with the active preset for
    /// lossless backward migration and compatibility.
    #[serde(rename = "SurvivorBindings")]
    pub survivor_bindings: BTreeMap<SurvivorId, SurvivorSlotBinding>,
}

impl Default for WorkspaceProfile {
    fn default() -> Self {
        Self {
            ui_language: UiLanguage::Auto,
            voice_preset_id: VoicePresetId::None,
            custom_voice_dir: None,
            last_output_directory: None,
            last_unity_project_path: None,
            last_selected_survivor: SurvivorId::Zoey,
            avatar_presets: BTreeMap::new(),
            presets: Vec::new(),
            active_preset_id: String::new(),
            survivor_bindings: BTreeMap::new(),
        }
    }
}

impl WorkspaceProfile {
    pub const DEFAULT_PRESET_NAME: &'static str = "Default";

    pub fn create_default() -> Self {
        let mut profile = Self::default();
        profile.ensure_presets_initialized();
        profile
    }

    /// Ensures at least one valid roster preset exists, migrates legacy `SurvivorBindings`
    /// when `Presets` is empty, deduplicates IDs, and keeps `survivor_bindings` synced with
    /// the active preset.
    pub fn ensure_presets_initialized(&mut self) -> &mut NamedRosterPreset {
        if self.presets.is_empty() {
            let mut migrated = BTreeMap::new();
            for (&survivor, slot) in &self.survivor_bindings {
                let mut cloned = slot.clone();
                cloned.survivor = survivor;
                sync_slot_voice(&mut cloned);
                migrated.insert(survivor, cloned);
            }
            let initial = NamedRosterPreset {
                id: generate_short_id(),
                name: Self::DEFAULT_PRESET_NAME.to_owned(),
                updated_at_utc: utc_timestamp_rfc3339(),
                bindings: migrated.clone(),
            };
            self.active_preset_id = initial.id.clone();
            self.survivor_bindings = migrated;
            self.presets.push(initial);
            return &mut self.presets[0];
        }

        let mut seen_ids: HashSet<String> = HashSet::new();
        for (i, preset) in self.presets.iter_mut().enumerate() {
            let trimmed_id = preset.id.trim().to_owned();
            if trimmed_id.is_empty() || !seen_ids.insert(trimmed_id.to_ascii_lowercase()) {
                let mut next_id = generate_short_id();
                while !seen_ids.insert(next_id.to_ascii_lowercase()) {
                    next_id = generate_short_id();
                }
                preset.id = next_id;
            } else {
                preset.id = trimmed_id;
            }

            if preset.name.trim().is_empty() {
                preset.name = if i == 0 {
                    Self::DEFAULT_PRESET_NAME.to_owned()
                } else {
                    format!("Preset {}", i + 1)
                };
            } else {
                preset.name = preset.name.trim().to_owned();
            }

            for (&survivor, slot) in preset.bindings.iter_mut() {
                slot.survivor = survivor;
                sync_slot_voice(slot);
            }
        }

        let active_idx = self
            .presets
            .iter()
            .position(|p| p.id.eq_ignore_ascii_case(&self.active_preset_id))
            .unwrap_or(0);
        self.active_preset_id = self.presets[active_idx].id.clone();
        self.survivor_bindings = self.presets[active_idx].bindings.clone();
        &mut self.presets[active_idx]
    }

    pub fn get_active_preset(&mut self) -> &mut NamedRosterPreset {
        self.ensure_presets_initialized()
    }

    pub fn select_preset(&mut self, preset_id: &str) -> bool {
        self.ensure_presets_initialized();
        let trimmed = preset_id.trim();
        if trimmed.is_empty() {
            return false;
        }
        if let Some(idx) = self
            .presets
            .iter()
            .position(|p| p.id.eq_ignore_ascii_case(trimmed))
        {
            self.active_preset_id = self.presets[idx].id.clone();
            self.survivor_bindings = self.presets[idx].bindings.clone();
            true
        } else {
            false
        }
    }

    pub fn create_preset(&mut self, name: Option<&str>) -> &mut NamedRosterPreset {
        self.ensure_presets_initialized();
        let resolved_name = name
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(ToOwned::to_owned)
            .unwrap_or_else(|| self.generate_next_preset_name());

        let created = NamedRosterPreset {
            id: generate_short_id(),
            name: resolved_name,
            updated_at_utc: utc_timestamp_rfc3339(),
            bindings: BTreeMap::new(),
        };
        self.active_preset_id = created.id.clone();
        self.survivor_bindings.clear();
        self.presets.push(created);
        self.presets.last_mut().expect("just pushed")
    }

    pub fn duplicate_active_preset(&mut self, name: Option<&str>) -> &mut NamedRosterPreset {
        let active_clone = self.ensure_presets_initialized().clone();
        let resolved_name = name
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(ToOwned::to_owned)
            .unwrap_or_else(|| self.generate_duplicate_preset_name(&active_clone.name));

        let copy = active_clone.duplicate(None, Some(&resolved_name));
        self.active_preset_id = copy.id.clone();
        self.survivor_bindings = copy.bindings.clone();
        self.presets.push(copy);
        self.presets.last_mut().expect("just pushed")
    }

    pub fn rename_active_preset(&mut self, new_name: &str) -> bool {
        let trimmed = new_name.trim();
        if trimmed.is_empty() {
            return false;
        }
        let active = self.ensure_presets_initialized();
        active.name = trimmed.to_owned();
        active.updated_at_utc = utc_timestamp_rfc3339();
        true
    }

    pub fn delete_active_preset(&mut self) -> &mut NamedRosterPreset {
        let active_id = self.ensure_presets_initialized().id.clone();
        if self.presets.len() <= 1 {
            let active = &mut self.presets[0];
            active.name = Self::DEFAULT_PRESET_NAME.to_owned();
            active.bindings.clear();
            active.updated_at_utc = utc_timestamp_rfc3339();
            self.active_preset_id = active.id.clone();
            self.survivor_bindings.clear();
            return &mut self.presets[0];
        }

        let idx = self
            .presets
            .iter()
            .position(|p| p.id.eq_ignore_ascii_case(&active_id))
            .unwrap_or(0);
        self.presets.remove(idx);
        let next_idx = idx.min(self.presets.len() - 1);
        self.active_preset_id = self.presets[next_idx].id.clone();
        self.survivor_bindings = self.presets[next_idx].bindings.clone();
        &mut self.presets[next_idx]
    }

    /// Synchronizes `survivor_bindings` from the currently active preset (call before saving
    /// if the active preset's bindings were mutated).
    pub fn sync_legacy_bindings_from_active(&mut self) {
        let _ = self.ensure_presets_initialized();
    }

    pub fn make_avatar_key(source_path: Option<&str>, avatar_entry_id: Option<&str>) -> String {
        let entry = avatar_entry_id.unwrap_or("").trim();
        let Some(src) = source_path.map(str::trim).filter(|s| !s.is_empty()) else {
            return format!("::{entry}");
        };
        let normalized = src.trim_end_matches(['/', '\\']);
        format!("{normalized}::{entry}")
    }

    fn generate_next_preset_name(&self) -> String {
        let existing: HashSet<String> = self
            .presets
            .iter()
            .map(|p| p.name.trim().to_ascii_lowercase())
            .collect();
        let mut n = (self.presets.len() + 1).max(2);
        while existing.contains(&format!("preset {n}")) {
            n += 1;
        }
        format!("Preset {n}")
    }

    fn generate_duplicate_preset_name(&self, source_name: &str) -> String {
        let existing: HashSet<String> = self
            .presets
            .iter()
            .map(|p| p.name.trim().to_ascii_lowercase())
            .collect();
        let base = if source_name.trim().is_empty() {
            Self::DEFAULT_PRESET_NAME
        } else {
            source_name.trim()
        };
        let candidate = format!("{base} Copy");
        if !existing.contains(&candidate.to_ascii_lowercase()) {
            return candidate;
        }
        let mut n = 2usize;
        while existing.contains(&format!("{base} Copy {n}").to_ascii_lowercase()) {
            n += 1;
        }
        format!("{base} Copy {n}")
    }
}

fn normalize_optional_dir(dir: &Option<String>) -> Option<String> {
    dir.as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(ToOwned::to_owned)
}

fn sync_slot_voice(slot: &mut SurvivorSlotBinding) {
    let slot_dir = normalize_optional_dir(&slot.custom_voice_dir);
    let preset_dir = normalize_optional_dir(&slot.options_preset.custom_voice_dir);
    let resolved_dir = slot_dir.or(preset_dir);
    if let Some(dir) = resolved_dir {
        slot.custom_voice_dir = Some(dir.clone());
        slot.options_preset.custom_voice_dir = Some(dir);
        slot.voice_preset_id = VoicePresetId::None;
        slot.options_preset.voice_preset_id = VoicePresetId::None;
        return;
    }

    slot.custom_voice_dir = None;
    slot.options_preset.custom_voice_dir = None;
    if slot.voice_preset_id == VoicePresetId::None
        && slot.options_preset.voice_preset_id != VoicePresetId::None
    {
        slot.voice_preset_id = slot.options_preset.voice_preset_id;
    } else if slot.options_preset.voice_preset_id == VoicePresetId::None
        && slot.voice_preset_id != VoicePresetId::None
    {
        slot.options_preset.voice_preset_id = slot.voice_preset_id;
    }
}

/// Atomic JSON persistence store for [`WorkspaceProfile`] and cached VGUI portraits.
pub struct WorkspaceProfileStore;

impl WorkspaceProfileStore {
    pub const PROFILE_PATH_ENV_VAR: &'static str = "MANIKIN_PROFILE_PATH";

    pub fn get_profile_path(override_path: Option<&Path>) -> PathBuf {
        if let Some(p) = override_path {
            if !p.as_os_str().is_empty() {
                return p.to_path_buf();
            }
        }

        if let Ok(env_path) = std::env::var(Self::PROFILE_PATH_ENV_VAR) {
            let trimmed = env_path.trim();
            if !trimmed.is_empty() {
                return PathBuf::from(trimmed);
            }
        }

        let base = default_local_app_data_dir();
        base.join("Manikin").join("workspace-profile.json")
    }

    pub fn get_portraits_directory(profile_path_override: Option<&Path>) -> PathBuf {
        let profile_path = Self::get_profile_path(profile_path_override);
        let dir = profile_path
            .parent()
            .map(Path::to_path_buf)
            .unwrap_or_else(std::env::temp_dir);
        dir.join("portraits")
    }

    pub fn load(profile_path_override: Option<&Path>) -> WorkspaceProfile {
        let path = Self::get_profile_path(profile_path_override);
        let Ok(json) = std::fs::read_to_string(&path) else {
            return WorkspaceProfile::create_default();
        };

        // Strip UTF-8 BOM if present (common in Windows-edited JSON files)
        let clean_json = json.strip_prefix('\u{feff}').unwrap_or(&json);
        let Ok(mut loaded) = serde_json::from_str::<WorkspaceProfile>(clean_json) else {
            return WorkspaceProfile::create_default();
        };

        loaded.ensure_presets_initialized();
        loaded
    }

    pub fn save_atomic(
        profile: &mut WorkspaceProfile,
        profile_path_override: Option<&Path>,
    ) -> Result<(), ProfileError> {
        profile.ensure_presets_initialized();
        let path = Self::get_profile_path(profile_path_override);
        if let Some(dir) = path.parent() {
            if !dir.as_os_str().is_empty() {
                std::fs::create_dir_all(dir)?;
            }
        }

        let json = serde_json::to_string_pretty(profile)?;
        let tmp_name = format!(
            "{}.tmp.{}",
            path.file_name()
                .and_then(|n| n.to_str())
                .unwrap_or("workspace-profile.json"),
            generate_short_id()
        );
        let tmp_path = path.with_file_name(tmp_name);
        std::fs::write(&tmp_path, json.as_bytes())?;
        atomic_replace_file(&tmp_path, &path)?;
        Ok(())
    }

    pub fn save_cached_portrait(
        survivor: SurvivorId,
        png_bytes: &[u8],
        profile_path_override: Option<&Path>,
        preset_id: Option<&str>,
    ) -> Option<PathBuf> {
        save_cached_portrait_inner(survivor, png_bytes, profile_path_override, preset_id, false)
    }

    pub fn save_cached_incap_portrait(
        survivor: SurvivorId,
        png_bytes: &[u8],
        profile_path_override: Option<&Path>,
        preset_id: Option<&str>,
    ) -> Option<PathBuf> {
        save_cached_portrait_inner(survivor, png_bytes, profile_path_override, preset_id, true)
    }
}

fn save_cached_portrait_inner(
    survivor: SurvivorId,
    png_bytes: &[u8],
    profile_path_override: Option<&Path>,
    preset_id: Option<&str>,
    incap: bool,
) -> Option<PathBuf> {
    if png_bytes.is_empty() {
        return None;
    }
    let portraits_dir = WorkspaceProfileStore::get_portraits_directory(profile_path_override);
    std::fs::create_dir_all(&portraits_dir).ok()?;

    let safe_preset = sanitize_file_token(preset_id.unwrap_or(""));
    let surv_lower = survivor.display_name().to_ascii_lowercase();
    let suffix = if incap { "_incap.png" } else { ".png" };
    let file_name = if safe_preset.is_empty() {
        format!("{surv_lower}{suffix}")
    } else {
        format!("{safe_preset}_{surv_lower}{suffix}")
    };

    let dest = portraits_dir.join(&file_name);
    let tmp = portraits_dir.join(format!("{file_name}.tmp.{}", generate_short_id()));
    std::fs::write(&tmp, png_bytes).ok()?;
    atomic_replace_file(&tmp, &dest).ok()?;
    Some(dest)
}

fn sanitize_file_token(raw: &str) -> String {
    raw.trim()
        .chars()
        .filter(|&c| c.is_ascii_alphanumeric() || c == '_' || c == '-')
        .collect()
}

pub(crate) fn default_local_app_data_dir() -> PathBuf {
    #[cfg(target_os = "windows")]
    {
        if let Ok(local) = std::env::var("LOCALAPPDATA") {
            if !local.trim().is_empty() {
                return PathBuf::from(local.trim());
            }
        }
    }
    if let Ok(xdg) = std::env::var("XDG_DATA_HOME") {
        if !xdg.trim().is_empty() {
            return PathBuf::from(xdg.trim());
        }
    }
    if let Ok(home) = std::env::var("HOME") {
        if !home.trim().is_empty() {
            return PathBuf::from(home.trim()).join(".local").join("share");
        }
    }
    std::env::temp_dir()
}

fn atomic_replace_file(tmp: &Path, dest: &Path) -> std::io::Result<()> {
    #[cfg(target_os = "windows")]
    {
        if dest.exists() {
            let _ = std::fs::remove_file(dest);
        }
    }
    std::fs::rename(tmp, dest)
}

static ID_COUNTER: AtomicU64 = AtomicU64::new(1);

fn generate_short_id() -> String {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos() as u64)
        .unwrap_or(0);
    let seq = ID_COUNTER.fetch_add(1, Ordering::Relaxed);
    let mixed = nanos ^ (seq.wrapping_mul(0x9E37_79B9_7F4A_7C15));
    format!("{mixed:012x}")[..12].to_owned()
}

fn utc_timestamp_rfc3339() -> String {
    let secs = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs())
        .unwrap_or(0);
    format!("{secs}")
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_profile_path(name: &str) -> PathBuf {
        let dir = std::env::temp_dir()
            .join("manikin-profile-tests")
            .join(format!("{name}_{}", generate_short_id()));
        dir.join("workspace-profile.json")
    }

    #[test]
    fn migrates_legacy_csharp_profile_losslessly() {
        let legacy_json = r#"{
  "LastOutputDirectory": "C:\\Games\\L4D2\\addons",
  "LastUnityProjectPath": "D:\\VRChat\\MyAvatar",
  "LastSelectedSurvivor": "Rochelle",
  "SurvivorBindings": {
    "Zoey": {
      "Survivor": "Zoey",
      "SourcePath": "D:\\VRChat\\MyAvatar",
      "AvatarDisplayName": "Rin",
      "OptionsPreset": {
        "AddonTitle": "Rin Zoey",
        "HeightScale": 1.05,
        "PartModes": {
          "Body": "AlwaysVisible",
          "Hat": "BodygroupToggle"
        }
      }
    }
  }
}"#;
        let path = temp_profile_path("legacy_migration");
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(&path, legacy_json).unwrap();

        let profile = WorkspaceProfileStore::load(Some(&path));
        assert_eq!(profile.ui_language, UiLanguage::Auto);
        assert_eq!(profile.voice_preset_id, VoicePresetId::None);
        assert_eq!(profile.last_selected_survivor, SurvivorId::Rochelle);
        assert_eq!(profile.presets.len(), 1);
        let zoey = profile.presets[0]
            .bindings
            .get(&SurvivorId::Zoey)
            .expect("Zoey binding migrated");
        assert_eq!(zoey.avatar_display_name, "Rin");
        assert_eq!(zoey.options_preset.addon_title, "Rin Zoey");
        assert_eq!(
            zoey.options_preset.part_modes.get("Hat"),
            Some(&PartExportMode::BodygroupToggle)
        );
        let _ = std::fs::remove_dir_all(path.parent().unwrap());
    }

    #[test]
    fn roundtrips_ui_language_and_voice_preset_atomically() {
        let path = temp_profile_path("roundtrip");
        let mut profile = WorkspaceProfile::create_default();
        profile.ui_language = UiLanguage::Ja;
        profile.voice_preset_id = VoicePresetId::SoftLoli;

        let mut slot = SurvivorSlotBinding {
            survivor: SurvivorId::Zoey,
            avatar_display_name: "Kikyo".into(),
            voice_preset_id: VoicePresetId::GenkiGirl,
            ..Default::default()
        };
        slot.options_preset.voice_preset_id = VoicePresetId::GenkiGirl;
        profile
            .get_active_preset()
            .bindings
            .insert(SurvivorId::Zoey, slot);

        let mut custom_slot = SurvivorSlotBinding {
            survivor: SurvivorId::Ellis,
            avatar_display_name: "CustomVoiceAvatar".into(),
            custom_voice_dir: Some("/voices/ellis_custom".into()),
            ..Default::default()
        };
        custom_slot.options_preset.custom_voice_dir = Some("/voices/ellis_custom".into());
        profile
            .get_active_preset()
            .bindings
            .insert(SurvivorId::Ellis, custom_slot);

        WorkspaceProfileStore::save_atomic(&mut profile, Some(&path)).unwrap();
        let reloaded = WorkspaceProfileStore::load(Some(&path));

        assert_eq!(reloaded.ui_language, UiLanguage::Ja);
        assert_eq!(reloaded.voice_preset_id, VoicePresetId::SoftLoli);
        let zoey = reloaded.survivor_bindings.get(&SurvivorId::Zoey).unwrap();
        assert_eq!(zoey.voice_preset_id, VoicePresetId::GenkiGirl);
        assert_eq!(zoey.options_preset.voice_preset_id, VoicePresetId::GenkiGirl);
        assert_eq!(zoey.custom_voice_dir, None);
        let ellis = reloaded.survivor_bindings.get(&SurvivorId::Ellis).unwrap();
        assert_eq!(
            ellis.custom_voice_dir.as_deref(),
            Some("/voices/ellis_custom")
        );
        assert_eq!(
            ellis.options_preset.custom_voice_dir.as_deref(),
            Some("/voices/ellis_custom")
        );
        assert_eq!(ellis.voice_preset_id, VoicePresetId::None);

        let portrait_path = WorkspaceProfileStore::save_cached_portrait(
            SurvivorId::Zoey,
            b"\x89PNG\r\n\x1a\n",
            Some(&path),
            Some(&reloaded.active_preset_id),
        )
        .expect("portrait saved");
        assert!(portrait_path.exists());
        let _ = std::fs::remove_dir_all(path.parent().unwrap());
    }
}
