//! Official Left 4 Dead 2 survivor & viewmodel animation catalog with `$includemodel`
//! recursive archive resolution, caching, multilingual search/categorization, and
//! PoseParameter-blended sequence sampling (`move_yaw`, `body_pitch`, `body_yaw`,
//! AimMatrix overlay, and delta-with-base-pose padding).
//!
//! 1:1 port of C# `Manikin.Core.SourceEngine.SourceAnimationCatalog`.

use std::collections::{HashMap, HashSet, VecDeque};
use std::f32::consts::PI;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

use manikin_i18n::{tr, ResolvedLanguage, TrKey};
use once_cell::sync::Lazy;

use crate::diagnostics::SteamLocator;
use crate::embedded::SurvivorCatalog;
use crate::models::SurvivorId;

use super::mdl_reader::{SourceBonePose, SourceMdlArchive, SourceMdlSequenceInfo};
use super::pose_library::{BuiltinPoseLibrary, PreviewPoseKind};
use super::vpk_reader::SourceVpkReader;

/// Recommended world weapon silhouette inferred from an animation sequence name/activity.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(u8)]
pub enum SourceRecommendedWeapon {
    #[default]
    None = 0,
    Rifle = 1,
    Pistol = 2,
    Shotgun = 3,
    Axe = 4,
    Medkit = 5,
}

/// High-level animation sequence category for UI filtering & search.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(u8)]
pub enum SourceAnimationCategory {
    All = 0,
    Curated = 1,
    RiflePrimary = 2,
    PistolSecondary = 3,
    ShotgunHeavy = 4,
    MeleeSwing = 5,
    MedicalItem = 6,
    MovementCrouchJump = 7,
    IncapHangPinned = 8,
    GestureOverlay = 9,
    #[default]
    OtherSequences = 10,
}

impl SourceAnimationCategory {
    pub const ALL: [SourceAnimationCategory; 11] = [
        Self::All,
        Self::Curated,
        Self::RiflePrimary,
        Self::PistolSecondary,
        Self::ShotgunHeavy,
        Self::MeleeSwing,
        Self::MedicalItem,
        Self::MovementCrouchJump,
        Self::IncapHangPinned,
        Self::GestureOverlay,
        Self::OtherSequences,
    ];

    #[inline]
    pub const fn tr_key(self) -> TrKey {
        match self {
            Self::All => TrKey::AnimCatAll,
            Self::Curated => TrKey::AnimCatCurated,
            Self::RiflePrimary => TrKey::AnimCatRiflePrimary,
            Self::PistolSecondary => TrKey::AnimCatPistolSecondary,
            Self::ShotgunHeavy => TrKey::AnimCatShotgunHeavy,
            Self::MeleeSwing => TrKey::AnimCatMeleeSwing,
            Self::MedicalItem => TrKey::AnimCatMedicalItem,
            Self::MovementCrouchJump => TrKey::AnimCatMovementCrouchJump,
            Self::IncapHangPinned => TrKey::AnimCatIncapHangPinned,
            Self::GestureOverlay => TrKey::AnimCatGestureOverlay,
            Self::OtherSequences => TrKey::AnimCatOtherSequences,
        }
    }

    #[inline]
    pub const fn display_name(self, lang: ResolvedLanguage) -> &'static str {
        tr(lang, self.tr_key())
    }

    /// Parses a category from any of its 4 localized display labels or canonical names.
    pub fn from_label(label: &str) -> Option<Self> {
        let trimmed = label.trim();
        if trimmed.is_empty() {
            return None;
        }
        for cat in Self::ALL {
            for lang in ResolvedLanguage::ALL {
                if trimmed.eq_ignore_ascii_case(cat.display_name(lang)) {
                    return Some(cat);
                }
            }
        }
        match trimmed.to_ascii_lowercase().as_str() {
            "all" => Some(Self::All),
            "curated" => Some(Self::Curated),
            "rifle" | "rifleprimary" => Some(Self::RiflePrimary),
            "pistol" | "pistolsecondary" => Some(Self::PistolSecondary),
            "shotgun" | "shotgunheavy" => Some(Self::ShotgunHeavy),
            "melee" | "meleeswing" => Some(Self::MeleeSwing),
            "medical" | "medkit" | "medicalitem" => Some(Self::MedicalItem),
            "movement" | "movementcrouchjump" => Some(Self::MovementCrouchJump),
            "incap" | "incaphangpinned" => Some(Self::IncapHangPinned),
            "gesture" | "gestureoverlay" => Some(Self::GestureOverlay),
            "other" | "othersequences" => Some(Self::OtherSequences),
            _ => None,
        }
    }
}

/// Metadata for a single discovered Source Engine animation sequence.
#[derive(Debug, Clone, PartialEq)]
pub struct SourceAnimationSequenceEntry {
    pub name: String,
    pub activity_name: String,
    pub category: SourceAnimationCategory,
    pub frame_count: i32,
    pub fps: f32,
    pub is_looping: bool,
    pub is_delta: bool,
    pub has_move_yaw_blend: bool,
    pub has_aim_pitch_blend: bool,
    pub recommended_weapon: SourceRecommendedWeapon,
    pub source_file: String,
    pub search_index: String,
}

impl SourceAnimationSequenceEntry {
    #[inline]
    pub fn duration_seconds(&self) -> f32 {
        if self.frame_count <= 1 || self.fps <= 0.01 {
            0.0
        } else {
            (self.frame_count - 1) as f32 / self.fps
        }
    }

    #[inline]
    pub const fn to_fallback_preview_pose_kind(&self) -> PreviewPoseKind {
        match self.recommended_weapon {
            SourceRecommendedWeapon::Pistol => PreviewPoseKind::Pistol,
            SourceRecommendedWeapon::Shotgun => PreviewPoseKind::Shotgun,
            SourceRecommendedWeapon::Axe => PreviewPoseKind::Melee,
            SourceRecommendedWeapon::Medkit => PreviewPoseKind::Medkit,
            SourceRecommendedWeapon::Rifle => PreviewPoseKind::Rifle,
            SourceRecommendedWeapon::None => PreviewPoseKind::BindPose,
        }
    }

    #[inline]
    pub const fn category_display_name(&self, lang: ResolvedLanguage) -> &'static str {
        self.category.display_name(lang)
    }
}

/// Curated inspection preset mapping a high-level posture to prioritized L4D2 sequence names.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SourceInspectionPreset {
    pub id: &'static str,
    pub tr_key: TrKey,
    pub candidate_sequences: &'static [&'static str],
    pub fallback_pose_kind: PreviewPoseKind,
    pub recommended_weapon: SourceRecommendedWeapon,
    pub is_bind_pose: bool,
    pub loop_by_default: bool,
}

impl SourceInspectionPreset {
    #[inline]
    pub const fn display_name(&self, lang: ResolvedLanguage) -> &'static str {
        tr(lang, self.tr_key)
    }
}

/// Metadata describing a sampled animation pose frame.
#[derive(Debug, Clone, PartialEq)]
pub struct SourceAnimationSampleInfo {
    pub resolved_sequence_name: String,
    pub frame_count: i32,
    pub fps: f32,
    pub current_frame: f32,
    pub is_delta_with_base_overlay: bool,
    pub recommended_weapon: SourceRecommendedWeapon,
}

#[derive(Debug, Clone)]
struct SequenceLookupSlot {
    archive: Arc<SourceMdlArchive>,
    sequence_index: usize,
    entry: SourceAnimationSequenceEntry,
}

/// Aggregated animation catalog loaded for a survivor set or root `.mdl` (including resolved
/// `$includemodel` shared animation archives).
#[derive(Debug, Clone)]
pub struct SurvivorAnimationLibrary {
    pub requested_survivor_set: String,
    pub resolved_survivor_set: String,
    pub resolved_asset_root: Option<PathBuf>,
    pub sequences: Vec<SourceAnimationSequenceEntry>,
    pub included_model_paths: Vec<String>,
    lookup: HashMap<String, SequenceLookupSlot>,
    primary_anim_archive: Option<Arc<SourceMdlArchive>>,
}

impl SurvivorAnimationLibrary {
    #[inline]
    pub fn len(&self) -> usize {
        self.sequences.len()
    }

    #[inline]
    pub fn is_empty(&self) -> bool {
        self.sequences.is_empty()
    }

    /// Looks up a sequence entry by case-insensitive exact name.
    pub fn find_entry(&self, sequence_name: &str) -> Option<&SourceAnimationSequenceEntry> {
        self.lookup
            .get(&sequence_name.to_ascii_lowercase())
            .map(|slot| &slot.entry)
    }

    /// Primary survivor animation archive (`anim_*.mdl`), if loaded.
    #[inline]
    pub fn primary_anim_archive(&self) -> Option<&Arc<SourceMdlArchive>> {
        self.primary_anim_archive.as_ref()
    }
}

const STUDIO_ANIM_DELTA: i32 = 0x0004;

static CURATED_SEQUENCE_NAME_SET: Lazy<HashSet<String>> = Lazy::new(|| {
    SourceAnimationCatalog::CURATED_PRESETS
        .iter()
        .flat_map(|p| p.candidate_sequences.iter())
        .map(|s| s.to_ascii_lowercase())
        .collect()
});

static LIBRARY_CACHE: Lazy<Mutex<HashMap<String, Arc<SurvivorAnimationLibrary>>>> =
    Lazy::new(|| Mutex::new(HashMap::new()));

static AUTO_DETECTED_L4D2_ROOT: Lazy<Option<PathBuf>> = Lazy::new(|| {
    let env = SteamLocator::locate(None, None);
    if let Some(root) = env.l4d2_root_path {
        let path = PathBuf::from(root);
        if path.is_dir() {
            return Some(path);
        }
    }

    for dir in enumerate_dev_asset_roots() {
        if dir.is_dir() {
            return Some(dir);
        }
    }

    None
});

/// Auto-discovers, aggregates, and caches the full official Left 4 Dead 2 survivor & viewmodel
/// animation library across `survivor_*.mdl`, `anim_*.mdl+.ani`, `gestures_*.mdl+.ani`,
/// `anim_gestures.mdl`, and any transitively referenced `$includemodel` archives.
pub struct SourceAnimationCatalog;

impl SourceAnimationCatalog {
    pub const ALL_SURVIVOR_SETS: [&'static str; 8] = [
        "producer",
        "gambler",
        "coach",
        "mechanic",
        "teenangst",
        "namvet",
        "biker",
        "manager",
    ];

    pub const ALL_CATEGORIES: [SourceAnimationCategory; 11] = SourceAnimationCategory::ALL;

    pub const CURATED_PRESETS: [SourceInspectionPreset; 12] = [
        SourceInspectionPreset {
            id: "bindpose",
            tr_key: TrKey::AnimPresetBindPose,
            candidate_sequences: &[],
            fallback_pose_kind: PreviewPoseKind::BindPose,
            recommended_weapon: SourceRecommendedWeapon::None,
            is_bind_pose: true,
            loop_by_default: false,
        },
        SourceInspectionPreset {
            id: "idle_rifle",
            tr_key: TrKey::AnimPresetIdleRifle,
            candidate_sequences: &["Idle_Standing_Rifle", "Idle_Calm_Rifle"],
            fallback_pose_kind: PreviewPoseKind::Rifle,
            recommended_weapon: SourceRecommendedWeapon::Rifle,
            is_bind_pose: false,
            loop_by_default: true,
        },
        SourceInspectionPreset {
            id: "run_rifle",
            tr_key: TrKey::AnimPresetRunRifle,
            candidate_sequences: &["Run_Rifle", "Walk_Rifle"],
            fallback_pose_kind: PreviewPoseKind::Run,
            recommended_weapon: SourceRecommendedWeapon::Rifle,
            is_bind_pose: false,
            loop_by_default: true,
        },
        SourceInspectionPreset {
            id: "crouch_rifle",
            tr_key: TrKey::AnimPresetCrouchRifle,
            candidate_sequences: &["Idle_Crouching_Rifle", "CrouchWalk_Rifle"],
            fallback_pose_kind: PreviewPoseKind::CrouchRifle,
            recommended_weapon: SourceRecommendedWeapon::Rifle,
            is_bind_pose: false,
            loop_by_default: true,
        },
        SourceInspectionPreset {
            id: "idle_pistol",
            tr_key: TrKey::AnimPresetIdlePistol,
            candidate_sequences: &["Idle_Standing_Pistol", "Idle_Calm_Pistol"],
            fallback_pose_kind: PreviewPoseKind::Pistol,
            recommended_weapon: SourceRecommendedWeapon::Pistol,
            is_bind_pose: false,
            loop_by_default: true,
        },
        SourceInspectionPreset {
            id: "idle_shotgun",
            tr_key: TrKey::AnimPresetIdleShotgun,
            candidate_sequences: &[
                "Idle_Standing_PumpShotgun",
                "Idle_Standing_Shotgun",
                "Idle_Standing_AutoShotgun",
            ],
            fallback_pose_kind: PreviewPoseKind::Shotgun,
            recommended_weapon: SourceRecommendedWeapon::Shotgun,
            is_bind_pose: false,
            loop_by_default: true,
        },
        SourceInspectionPreset {
            id: "melee_axe",
            tr_key: TrKey::AnimPresetMeleeAxe,
            candidate_sequences: &[
                "Melee_Sweep_Axe_01",
                "Melee_Sweep_Axe",
                "Idle_Standing_axe",
                "Idle_Standing_katana",
            ],
            fallback_pose_kind: PreviewPoseKind::Melee,
            recommended_weapon: SourceRecommendedWeapon::Axe,
            is_bind_pose: false,
            loop_by_default: true,
        },
        SourceInspectionPreset {
            id: "heal_self",
            tr_key: TrKey::AnimPresetHealSelf,
            candidate_sequences: &[
                "Heal_Self_Standing",
                "Heal_Self_Standing_06",
                "Heal_Self_Crouching_01",
                "Idle_Standing_FirstAidKit",
            ],
            fallback_pose_kind: PreviewPoseKind::Medkit,
            recommended_weapon: SourceRecommendedWeapon::Medkit,
            is_bind_pose: false,
            loop_by_default: true,
        },
        SourceInspectionPreset {
            id: "heal_friend",
            tr_key: TrKey::AnimPresetHealFriend,
            candidate_sequences: &[
                "Heal_Incap_Standing",
                "Heal_Incap_Standing_03",
                "Heal_Friend_Standing",
                "Heal_Incap_Crouching",
            ],
            fallback_pose_kind: PreviewPoseKind::Medkit,
            recommended_weapon: SourceRecommendedWeapon::Medkit,
            is_bind_pose: false,
            loop_by_default: true,
        },
        SourceInspectionPreset {
            id: "incap",
            tr_key: TrKey::AnimPresetIncap,
            candidate_sequences: &[
                "Idle_Incap_Pistol",
                "Idle_Incap_Elites",
                "Idle_Incap",
                "Collapse_to_Incap",
            ],
            fallback_pose_kind: PreviewPoseKind::Pistol,
            recommended_weapon: SourceRecommendedWeapon::Pistol,
            is_bind_pose: false,
            loop_by_default: true,
        },
        SourceInspectionPreset {
            id: "hang",
            tr_key: TrKey::AnimPresetHang,
            candidate_sequences: &[
                "Idle_Incap_Hanging1",
                "Idle_Incap_Hanging2",
                "Idle_Incap_Hanging3",
                "Ledge_Grab",
            ],
            fallback_pose_kind: PreviewPoseKind::BindPose,
            recommended_weapon: SourceRecommendedWeapon::None,
            is_bind_pose: false,
            loop_by_default: true,
        },
        SourceInspectionPreset {
            id: "pinned",
            tr_key: TrKey::AnimPresetPinned,
            candidate_sequences: &[
                "Idle_Charged",
                "Idle_Pounced",
                "Idle_Tongued_choking_ground",
                "Idle_Jockeyed",
            ],
            fallback_pose_kind: PreviewPoseKind::BindPose,
            recommended_weapon: SourceRecommendedWeapon::None,
            is_bind_pose: false,
            loop_by_default: true,
        },
    ];

    /// Maps a [`SurvivorId`] to its Valve L4D2 animation set name (e.g. `Zoey` -> `"teenangst"`).
    #[inline]
    pub fn normalize_survivor_set_for(survivor: SurvivorId) -> &'static str {
        SurvivorCatalog::get(survivor).anim_set
    }

    /// Normalizes a survivor name, model prefix (`survivor_*`), or anim prefix (`anim_*`) into its
    /// canonical L4D2 animation set identifier.
    pub fn normalize_survivor_set(survivor_set: Option<&str>) -> String {
        let Some(raw) = survivor_set else {
            return "teenangst".to_owned();
        };
        let trimmed = raw.trim().to_ascii_lowercase();
        if trimmed.is_empty() {
            return "teenangst".to_owned();
        }
        let stripped = trimmed
            .strip_prefix("survivor_")
            .unwrap_or(&trimmed);
        let stripped = stripped
            .strip_prefix("anim_")
            .unwrap_or(stripped);

        match stripped {
            "zoey" | "teenangst" => "teenangst".to_owned(),
            "bill" | "namvet" => "namvet".to_owned(),
            "francis" | "biker" => "biker".to_owned(),
            "louis" | "manager" => "manager".to_owned(),
            "rochelle" | "producer" => "producer".to_owned(),
            "nick" | "gambler" => "gambler".to_owned(),
            "coach" => "coach".to_owned(),
            "ellis" | "mechanic" => "mechanic".to_owned(),
            other => other.to_owned(),
        }
    }

    /// Loads (or retrieves from cache) the full survivor animation library for `survivor`.
    pub fn get_library_for_survivor(
        survivor: SurvivorId,
        l4d2_dir: Option<&Path>,
    ) -> Arc<SurvivorAnimationLibrary> {
        Self::get_library(Self::normalize_survivor_set_for(survivor), l4d2_dir)
    }

    /// Loads (or retrieves from cache) the full animation library for `survivor_set`.
    pub fn get_library(
        survivor_set: &str,
        l4d2_dir: Option<&Path>,
    ) -> Arc<SurvivorAnimationLibrary> {
        let normalized_set = Self::normalize_survivor_set(Some(survivor_set));
        let root_key = match l4d2_dir {
            Some(p) if !p.as_os_str().is_empty() => p.to_string_lossy().trim().to_ascii_lowercase(),
            _ => "<auto>".to_owned(),
        };
        let cache_key = format!("{root_key}|{normalized_set}");

        if let Ok(guard) = LIBRARY_CACHE.lock() {
            if let Some(cached) = guard.get(&cache_key) {
                return Arc::clone(cached);
            }
        }

        let built = Arc::new(Self::build_library(&normalized_set, l4d2_dir));
        if let Ok(mut guard) = LIBRARY_CACHE.lock() {
            guard.insert(cache_key, Arc::clone(&built));
        }
        built
    }

    /// Builds an uncached animation library starting from any root `.mdl` (e.g. a survivor
    /// `models/survivors/survivor_*.mdl` or 1P viewmodel `models/v_models/v_*.mdl`) and
    /// recursively resolving all `$includemodel` shared animation archives from loose files or
    /// game VPKs under `asset_root`.
    pub fn load_library_from_mdl(
        root_mdl_rel_path: &str,
        asset_root: &Path,
    ) -> SurvivorAnimationLibrary {
        let roots = vec![asset_root.to_path_buf()];
        let initial_paths = vec![normalize_model_rel_path(root_mdl_rel_path)];
        let (lookup, mut ordered_entries, included_models, resolved_root, primary_archive, _) =
            Self::load_archives_with_includes(&roots, &initial_paths);

        Self::sort_entries(&mut ordered_entries);

        let stem = Path::new(root_mdl_rel_path)
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("custom")
            .to_owned();

        SurvivorAnimationLibrary {
            requested_survivor_set: stem.clone(),
            resolved_survivor_set: stem,
            resolved_asset_root: resolved_root,
            sequences: ordered_entries,
            included_model_paths: included_models,
            lookup,
            primary_anim_archive: primary_archive,
        }
    }

    /// Clears the in-memory cached animation libraries.
    pub fn invalidate_cache() {
        if let Ok(mut guard) = LIBRARY_CACHE.lock() {
            guard.clear();
        }
    }

    /// Searches a survivor's sequence catalog by typed [`SourceAnimationCategory`] and free-text
    /// query (matches English sequence name, activity name, and localized category/keywords).
    pub fn filter_sequences<'a>(
        library: &'a SurvivorAnimationLibrary,
        search_query: Option<&str>,
        category: Option<SourceAnimationCategory>,
    ) -> Vec<&'a SourceAnimationSequenceEntry> {
        let tokens: Vec<String> = search_query
            .unwrap_or_default()
            .trim()
            .to_ascii_lowercase()
            .split(|c: char| matches!(c, ' ' | '\t' | ',' | '，'))
            .filter(|t| !t.is_empty())
            .map(str::to_owned)
            .collect();

        library
            .sequences
            .iter()
            .filter(|entry| match category {
                None | Some(SourceAnimationCategory::All) => true,
                Some(SourceAnimationCategory::Curated) => {
                    entry.category == SourceAnimationCategory::Curated
                        || CURATED_SEQUENCE_NAME_SET.contains(&entry.name.to_ascii_lowercase())
                }
                Some(target) => entry.category == target,
            })
            .filter(|entry| {
                tokens
                    .iter()
                    .all(|tok| entry.search_index.contains(tok.as_str()))
            })
            .collect()
    }

    /// Convenience overload matching C#'s string-based category filtering (accepts any localized
    /// label such as `"全部"`, `"All"`, `"步枪/主武器"`, etc.).
    pub fn filter_sequences_by_label<'a>(
        library: &'a SurvivorAnimationLibrary,
        search_query: Option<&str>,
        category_label: Option<&str>,
    ) -> Vec<&'a SourceAnimationSequenceEntry> {
        let parsed_cat = category_label.and_then(SourceAnimationCategory::from_label);
        Self::filter_sequences(library, search_query, parsed_cat)
    }

    /// Resolves a curated preset to an actual sequence available in `library` (or `None` for
    /// `BindPose` / unavailable sequences).
    pub fn resolve_preset_sequence<'a>(
        library: &'a SurvivorAnimationLibrary,
        preset: &SourceInspectionPreset,
    ) -> Option<&'a SourceAnimationSequenceEntry> {
        if preset.is_bind_pose {
            return None;
        }

        for &candidate in preset.candidate_sequences {
            if let Some(slot) = library.lookup.get(&candidate.to_ascii_lowercase()) {
                return Some(&slot.entry);
            }
        }

        // Substring fallback if exact name differs slightly across L4D1/L4D2 survivor sets.
        for &candidate in preset.candidate_sequences {
            let needle = candidate.to_ascii_lowercase();
            if let Some(partial) = library
                .sequences
                .iter()
                .find(|s| s.name.to_ascii_lowercase().contains(&needle))
            {
                return Some(partial);
            }
        }

        None
    }

    /// Samples a named sequence for a [`SurvivorId`] at `normalized_time` (`0.0..=1.0`) with
    /// optional `move_yaw`, `body_pitch`, and `body_yaw` pose parameters.
    pub fn sample_sequence_pose_for_survivor(
        survivor: SurvivorId,
        sequence_name: &str,
        normalized_time: f32,
        move_yaw_deg: f32,
        body_pitch_deg: f32,
        body_yaw_deg: f32,
        l4d2_dir: Option<&Path>,
    ) -> Option<(HashMap<String, SourceBonePose>, SourceAnimationSampleInfo)> {
        Self::sample_sequence_pose(
            Self::normalize_survivor_set_for(survivor),
            sequence_name,
            normalized_time,
            move_yaw_deg,
            body_pitch_deg,
            body_yaw_deg,
            l4d2_dir,
        )
    }

    /// Samples a named sequence for `survivor_set` using the cached library.
    pub fn sample_sequence_pose(
        survivor_set: &str,
        sequence_name: &str,
        normalized_time: f32,
        move_yaw_deg: f32,
        body_pitch_deg: f32,
        body_yaw_deg: f32,
        l4d2_dir: Option<&Path>,
    ) -> Option<(HashMap<String, SourceBonePose>, SourceAnimationSampleInfo)> {
        if sequence_name.trim().is_empty() || sequence_name.eq_ignore_ascii_case("BindPose") {
            return None;
        }
        let lib = Self::get_library(survivor_set, l4d2_dir);
        Self::sample_sequence_pose_from_library(
            &lib,
            sequence_name,
            normalized_time,
            move_yaw_deg,
            body_pitch_deg,
            body_yaw_deg,
        )
    }

    /// Samples a named sequence directly from an already-loaded [`SurvivorAnimationLibrary`].
    pub fn sample_sequence_pose_from_library(
        lib: &SurvivorAnimationLibrary,
        sequence_name: &str,
        normalized_time: f32,
        move_yaw_deg: f32,
        body_pitch_deg: f32,
        body_yaw_deg: f32,
    ) -> Option<(HashMap<String, SourceBonePose>, SourceAnimationSampleInfo)> {
        if sequence_name.trim().is_empty() || sequence_name.eq_ignore_ascii_case("BindPose") {
            return None;
        }

        let slot = lib
            .lookup
            .get(&sequence_name.to_ascii_lowercase())
            .or_else(|| {
                let needle = sequence_name.to_ascii_lowercase();
                lib.sequences
                    .iter()
                    .find(|s| {
                        s.name.eq_ignore_ascii_case(sequence_name)
                            || s.name.to_ascii_lowercase().contains(&needle)
                    })
                    .and_then(|m| lib.lookup.get(&m.name.to_ascii_lowercase()))
            })?;

        let seq = slot.archive.sequences.get(slot.sequence_index)?;
        let entry = &slot.entry;
        let clamped_norm = if normalized_time.is_finite() {
            normalized_time.clamp(0.0, 1.0)
        } else {
            0.0
        };
        let current_frame = if entry.frame_count > 1 {
            clamped_norm * (entry.frame_count - 1) as f32
        } else {
            0.0
        };

        let pose_params = Self::build_pose_parameter_map(move_yaw_deg, body_pitch_deg, body_yaw_deg);

        if entry.is_delta {
            // Pure upper-body Aim_* / Gesture_* delta sequence:
            // Pad onto a standing idle base pose so the lower body never collapses to T-Pose!
            let mut base_pose = Self::build_standing_base_pose(lib, entry.recommended_weapon);
            let delta_pose = slot.archive.evaluate_sequence_pose_blended(
                seq,
                clamped_norm,
                true,
                Some(&pose_params),
                true,
            );
            SourceMdlArchive::apply_delta_overlay(&mut base_pose, &delta_pose, 1.0, None);
            let info = SourceAnimationSampleInfo {
                resolved_sequence_name: entry.name.clone(),
                frame_count: entry.frame_count,
                fps: entry.fps,
                current_frame,
                is_delta_with_base_overlay: true,
                recommended_weapon: entry.recommended_weapon,
            };
            return Some((base_pose, info));
        }

        let mut pose = slot.archive.evaluate_sequence_pose_blended(
            seq,
            clamped_norm,
            true,
            Some(&pose_params),
            false,
        );

        // If user adjusted body_pitch / body_yaw on a non-delta sequence that doesn't natively
        // blend aim pitch, smoothly overlay the matching AimMatrix_* delta.
        if !entry.has_aim_pitch_blend
            && (body_pitch_deg.abs() > 0.5 || body_yaw_deg.abs() > 0.5)
        {
            Self::try_apply_matching_aim_matrix_overlay(
                lib,
                entry.recommended_weapon,
                &pose_params,
                &mut pose,
            );
        }

        let info = SourceAnimationSampleInfo {
            resolved_sequence_name: entry.name.clone(),
            frame_count: entry.frame_count,
            fps: entry.fps,
            current_frame,
            is_delta_with_base_overlay: false,
            recommended_weapon: entry.recommended_weapon,
        };
        Some((pose, info))
    }

    /// Constructs the Source Engine pose parameter map (`move_yaw`, `move_x`, `move_y`,
    /// `body_pitch`, `body_yaw`, `aim_pitch`, `aim_yaw`, `head_pitch`, `head_yaw`).
    pub fn build_pose_parameter_map(
        move_yaw_deg: f32,
        body_pitch_deg: f32,
        body_yaw_deg: f32,
    ) -> HashMap<String, f32> {
        let yaw_clamped = if move_yaw_deg.is_finite() {
            move_yaw_deg.clamp(-180.0, 180.0)
        } else {
            0.0
        };
        let pitch_clamped = if body_pitch_deg.is_finite() {
            body_pitch_deg.clamp(-90.0, 90.0)
        } else {
            0.0
        };
        let body_yaw_clamped = if body_yaw_deg.is_finite() {
            body_yaw_deg.clamp(-90.0, 90.0)
        } else {
            0.0
        };

        let rad = yaw_clamped * (PI / 180.0);
        // Source L4D2 locomotion convention:
        // move_yaw = 0° => forward North (move_x = +1, move_y = 0)
        // move_yaw = +90° => strafe right East (move_x = 0, move_y = +1)
        // move_yaw = -90° => strafe left West (move_x = 0, move_y = -1)
        // move_yaw = ±180° => backward South (move_x = -1, move_y = 0)
        let move_x = rad.cos();
        let move_y = rad.sin();

        HashMap::from([
            ("move_yaw".to_owned(), yaw_clamped),
            ("move_x".to_owned(), move_x),
            ("move_y".to_owned(), move_y),
            ("body_pitch".to_owned(), pitch_clamped),
            ("body_yaw".to_owned(), body_yaw_clamped),
            ("aim_pitch".to_owned(), pitch_clamped),
            ("aim_yaw".to_owned(), body_yaw_clamped),
            ("head_pitch".to_owned(), pitch_clamped * 0.5),
            ("head_yaw".to_owned(), body_yaw_clamped * 0.5),
        ])
    }

    /// Infers the matching world weapon silhouette from a sequence's label & activity name.
    pub fn infer_recommended_weapon(
        sequence_name: &str,
        activity_name: &str,
    ) -> SourceRecommendedWeapon {
        let combined = format!("{sequence_name} {activity_name}").to_ascii_lowercase();

        if contains_any_lower(
            &combined,
            &[
                "firstaidkit",
                "medkit",
                "heal_self",
                "heal_friend",
                "heal_incap",
                "defib",
                "pills",
                "adrenaline",
                "grenade",
                "molotov",
                "pipebomb",
                "gascan",
                "o2",
                "cola",
            ],
        ) {
            return SourceRecommendedWeapon::Medkit;
        }

        if contains_any_lower(
            &combined,
            &[
                "axe", "katana", "melee", "bat", "crowbar", "guitar", "machete", "pan", "tonfa",
                "golf", "chainsaw", "shovel", "pitchfork", "knife",
            ],
        ) {
            return SourceRecommendedWeapon::Axe;
        }

        if contains_any_lower(
            &combined,
            &["shotgun", "pumpshotgun", "autoshotgun", "spas", "chrome"],
        ) {
            return SourceRecommendedWeapon::Shotgun;
        }

        if contains_any_lower(
            &combined,
            &["pistol", "elites", "magnum", "deagle", "dual"],
        ) {
            return SourceRecommendedWeapon::Pistol;
        }

        if contains_any_lower(
            &combined,
            &[
                "rifle",
                "ak47",
                "m16",
                "scar",
                "sg552",
                "smg",
                "uzi",
                "mp5",
                "sniper",
                "hunting",
                "awp",
                "scout",
                "m60",
                "grenadelauncher",
                "minigun",
            ],
        ) {
            return SourceRecommendedWeapon::Rifle;
        }

        SourceRecommendedWeapon::None
    }

    /// Classifies a sequence into one of the 11 [`SourceAnimationCategory`] buckets.
    pub fn classify_category(
        sequence_name: &str,
        activity_name: &str,
        is_delta: bool,
        weapon: SourceRecommendedWeapon,
    ) -> SourceAnimationCategory {
        if CURATED_SEQUENCE_NAME_SET.contains(&sequence_name.to_ascii_lowercase()) {
            return SourceAnimationCategory::Curated;
        }

        let combined = format!("{sequence_name} {activity_name}").to_ascii_lowercase();

        if contains_any_lower(
            &combined,
            &[
                "incap", "hang", "ledge", "pounced", "charged", "tongued", "jockey", "dragged",
                "stagger", "flinch", "death", "die", "collapse", "getup", "pinned", "struggle",
            ],
        ) {
            return SourceAnimationCategory::IncapHangPinned;
        }

        if is_delta
            || contains_any_lower(
                &combined,
                &[
                    "gesture", "aimmatrix", "aim_", "fidget", "look", "nod", "wave", "point",
                    "taunt", "vomit", "cough", "laugh",
                ],
            )
        {
            return SourceAnimationCategory::GestureOverlay;
        }

        if weapon == SourceRecommendedWeapon::Medkit {
            return SourceAnimationCategory::MedicalItem;
        }

        if weapon == SourceRecommendedWeapon::Axe {
            return SourceAnimationCategory::MeleeSwing;
        }

        if contains_any_lower(
            &combined,
            &[
                "run_", "walk_", "crouch", "jump", "fall", "land", "ladder", "swim", "climb",
                "vault", "turn", "move",
            ],
        ) {
            return SourceAnimationCategory::MovementCrouchJump;
        }

        match weapon {
            SourceRecommendedWeapon::Shotgun => SourceAnimationCategory::ShotgunHeavy,
            SourceRecommendedWeapon::Pistol => SourceAnimationCategory::PistolSecondary,
            SourceRecommendedWeapon::Rifle => SourceAnimationCategory::RiflePrimary,
            _ => SourceAnimationCategory::OtherSequences,
        }
    }

    fn build_library(requested_set: &str, explicit_l4d2_dir: Option<&Path>) -> SurvivorAnimationLibrary {
        let candidate_roots = enumerate_candidate_asset_roots(explicit_l4d2_dir);

        let sets_to_try: Vec<&str> = if requested_set.eq_ignore_ascii_case("teenangst") {
            vec![requested_set]
        } else {
            vec![requested_set, "teenangst"]
        };

        let mut resolved_set = requested_set.to_owned();
        let mut resolved_root: Option<PathBuf> = None;
        let mut primary_anim_archive: Option<Arc<SourceMdlArchive>> = None;
        let mut final_lookup: HashMap<String, SequenceLookupSlot> = HashMap::new();
        let mut final_entries: Vec<SourceAnimationSequenceEntry> = Vec::new();
        let mut final_includes: Vec<String> = Vec::new();

        for try_set in sets_to_try {
            let seed_mdls = vec![
                format!("models/survivors/anim_{try_set}.mdl"),
                format!("models/survivors/gestures_{try_set}.mdl"),
                format!("models/survivors/survivor_{try_set}.mdl"),
                "models/survivors/anim_gestures.mdl".to_owned(),
            ];

            let (lookup, entries, includes, hit_root, primary_arch, loaded_count) =
                Self::load_archives_with_includes(&candidate_roots, &seed_mdls);

            if loaded_count > 0 {
                resolved_set = try_set.to_owned();
                resolved_root = hit_root;
                primary_anim_archive = primary_arch;
                final_lookup = lookup;
                final_entries = entries;
                final_includes = includes;
                break;
            }
        }

        Self::sort_entries(&mut final_entries);

        SurvivorAnimationLibrary {
            requested_survivor_set: requested_set.to_owned(),
            resolved_survivor_set: resolved_set,
            resolved_asset_root: resolved_root,
            sequences: final_entries,
            included_model_paths: final_includes,
            lookup: final_lookup,
            primary_anim_archive,
        }
    }

    #[allow(clippy::type_complexity)]
    fn load_archives_with_includes(
        roots: &[PathBuf],
        seed_rel_mdls: &[String],
    ) -> (
        HashMap<String, SequenceLookupSlot>,
        Vec<SourceAnimationSequenceEntry>,
        Vec<String>,
        Option<PathBuf>,
        Option<Arc<SourceMdlArchive>>,
        usize,
    ) {
        let mut lookup: HashMap<String, SequenceLookupSlot> = HashMap::new();
        let mut ordered_entries: Vec<SourceAnimationSequenceEntry> = Vec::with_capacity(1024);
        let mut included_models: Vec<String> = Vec::new();
        let mut visited: HashSet<String> = HashSet::new();
        let mut queue: VecDeque<(String, bool)> = VecDeque::new();

        for rel in seed_rel_mdls {
            queue.push_back((normalize_model_rel_path(rel), false));
        }

        let mut resolved_root: Option<PathBuf> = None;
        let mut primary_anim_archive: Option<Arc<SourceMdlArchive>> = None;
        let mut loaded_files = 0usize;

        while let Some((rel_mdl, is_from_include)) = queue.pop_front() {
            let norm_key = rel_mdl.to_ascii_lowercase();
            if !visited.insert(norm_key) {
                continue;
            }

            let Some((archive, hit_root)) = Self::try_load_archive_across_roots(roots, &rel_mdl)
            else {
                continue;
            };

            let archive = Arc::new(archive);
            loaded_files += 1;
            if resolved_root.is_none() {
                resolved_root = Some(hit_root);
            }
            if is_from_include {
                included_models.push(rel_mdl.clone());
            }
            if primary_anim_archive.is_none()
                && rel_mdl.to_ascii_lowercase().contains("anim_")
            {
                primary_anim_archive = Some(Arc::clone(&archive));
            }

            let source_file_name = Path::new(&rel_mdl)
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or(&rel_mdl)
                .to_owned();

            for (seq_idx, seq) in archive.sequences.iter().enumerate() {
                if seq.label.trim().is_empty() {
                    continue;
                }
                let seq_key = seq.label.to_ascii_lowercase();
                if lookup.contains_key(&seq_key) {
                    continue;
                }

                let entry = Self::build_sequence_entry(&archive, seq, &source_file_name);
                ordered_entries.push(entry.clone());
                lookup.insert(
                    seq_key,
                    SequenceLookupSlot {
                        archive: Arc::clone(&archive),
                        sequence_index: seq_idx,
                        entry,
                    },
                );
            }

            // Recursively enqueue `$includemodel` shared animation archives (skipping Manikin
            // `$proportiontrick` delta shims which are handled by CompiledCharacterVpkLoader).
            for inc in &archive.include_models {
                let inc_rel = normalize_model_rel_path(inc);
                let inc_lower = inc_rel.to_ascii_lowercase();
                if inc_lower.contains("manikin_prop_") {
                    continue;
                }
                if !visited.contains(&inc_lower) {
                    queue.push_back((inc_rel, true));
                }
            }
        }

        (
            lookup,
            ordered_entries,
            included_models,
            resolved_root,
            primary_anim_archive,
            loaded_files,
        )
    }

    fn sort_entries(entries: &mut [SourceAnimationSequenceEntry]) {
        entries.sort_by(|a, b| {
            let a_curated = CURATED_SEQUENCE_NAME_SET.contains(&a.name.to_ascii_lowercase());
            let b_curated = CURATED_SEQUENCE_NAME_SET.contains(&b.name.to_ascii_lowercase());
            b_curated
                .cmp(&a_curated)
                .then_with(|| a.name.to_ascii_lowercase().cmp(&b.name.to_ascii_lowercase()))
        });
    }

    fn try_load_archive_across_roots(
        roots: &[PathBuf],
        rel_mdl: &str,
    ) -> Option<(SourceMdlArchive, PathBuf)> {
        let rel_ani = change_extension_rel_path(rel_mdl, "ani");

        for root in roots {
            let Some(mdl_bytes) = SourceVpkReader::try_read_asset(Some(root.as_path()), rel_mdl) else {
                continue;
            };
            if mdl_bytes.len() < 64 {
                continue;
            }
            let ani_bytes =
                SourceVpkReader::try_read_asset(Some(root.as_path()), &rel_ani).filter(|b| !b.is_empty());

            if let Ok(archive) = SourceMdlArchive::parse(mdl_bytes, ani_bytes) {
                return Some((archive, root.clone()));
            }
        }

        None
    }

    fn build_sequence_entry(
        archive: &SourceMdlArchive,
        seq: &SourceMdlSequenceInfo,
        source_file_name: &str,
    ) -> SourceAnimationSequenceEntry {
        let mut max_frames = 1_i32;
        let mut fps = 30.0_f32;
        let mut anim_delta = false;
        let mut found_any_anim = false;

        for &anim_idx in &seq.anim_indices {
            if anim_idx < 0 {
                continue;
            }
            let Some(anim) = archive.animations.get(anim_idx as usize) else {
                continue;
            };
            if anim.num_frames > max_frames {
                max_frames = anim.num_frames;
            }
            if !found_any_anim && anim.fps > 0.1 {
                fps = anim.fps;
                found_any_anim = true;
            }
            if (anim.flags & STUDIO_ANIM_DELTA) != 0 {
                anim_delta = true;
            }
        }

        let has_move_yaw = Self::sequence_uses_pose_param(archive, seq, &["move_yaw", "move_x", "move_y"]);
        let has_aim_pitch = Self::sequence_uses_pose_param(
            archive,
            seq,
            &["body_pitch", "body_yaw", "aim_pitch", "aim_yaw"],
        );

        let lower_label = seq.label.to_ascii_lowercase();
        let lower_file = source_file_name.to_ascii_lowercase();
        let is_delta = seq.is_delta()
            || anim_delta
            || lower_label.starts_with("aimmatrix")
            || lower_label.starts_with("aim_")
            || lower_label.starts_with("gesture_")
            || lower_label.starts_with("g_")
            || lower_file.starts_with("gestures_");

        let weapon = Self::infer_recommended_weapon(&seq.label, &seq.activity_name);
        let category = Self::classify_category(&seq.label, &seq.activity_name, is_delta, weapon);
        let search_index = Self::build_multilingual_search_index(
            &seq.label,
            &seq.activity_name,
            category,
            weapon,
        );

        SourceAnimationSequenceEntry {
            name: seq.label.clone(),
            activity_name: seq.activity_name.clone(),
            category,
            frame_count: max_frames,
            fps,
            is_looping: seq.is_looping(),
            is_delta,
            has_move_yaw_blend: has_move_yaw,
            has_aim_pitch_blend: has_aim_pitch,
            recommended_weapon: weapon,
            source_file: source_file_name.to_owned(),
            search_index,
        }
    }

    fn sequence_uses_pose_param(
        archive: &SourceMdlArchive,
        seq: &SourceMdlSequenceInfo,
        names: &[&str],
    ) -> bool {
        let matches = |idx: i32| -> bool {
            if idx < 0 {
                return false;
            }
            let Some(pp) = archive.pose_parameters.get(idx as usize) else {
                return false;
            };
            names.iter().any(|&t| pp.name.eq_ignore_ascii_case(t))
        };
        matches(seq.param_index_0) || matches(seq.param_index_1)
    }

    fn build_standing_base_pose(
        lib: &SurvivorAnimationLibrary,
        weapon: SourceRecommendedWeapon,
    ) -> HashMap<String, SourceBonePose> {
        let base_candidates: &[&str] = match weapon {
            SourceRecommendedWeapon::Pistol => &[
                "Idle_Standing_Pistol",
                "Idle_Calm_Pistol",
                "Idle_Standing_Rifle",
            ],
            SourceRecommendedWeapon::Shotgun => &[
                "Idle_Standing_PumpShotgun",
                "Idle_Standing_Shotgun",
                "Idle_Standing_Rifle",
            ],
            SourceRecommendedWeapon::Axe => &[
                "Idle_Standing_axe",
                "Idle_Standing_katana",
                "Idle_Standing_Rifle",
            ],
            SourceRecommendedWeapon::Medkit => {
                &["Idle_Standing_FirstAidKit", "Idle_Standing_Rifle"]
            }
            _ => &[
                "Idle_Standing_Rifle",
                "Idle_Calm_Rifle",
                "Idle_Standing_Pistol",
            ],
        };

        for &name in base_candidates {
            if let Some(slot) = lib.lookup.get(&name.to_ascii_lowercase()) {
                if !slot.entry.is_delta {
                    if let Some(seq) = slot.archive.sequences.get(slot.sequence_index) {
                        return slot.archive.evaluate_sequence_pose_blended(
                            seq,
                            0.0,
                            true,
                            None,
                            false,
                        );
                    }
                }
            }
        }

        // Fallback to embedded standing rifle pose
        if let Some(embedded) = BuiltinPoseLibrary::get_pose(PreviewPoseKind::Rifle, None) {
            return embedded;
        }

        if let Some(ref primary) = lib.primary_anim_archive {
            return primary.build_bind_pose_map();
        }

        HashMap::new()
    }

    fn try_apply_matching_aim_matrix_overlay(
        lib: &SurvivorAnimationLibrary,
        weapon: SourceRecommendedWeapon,
        pose_params: &HashMap<String, f32>,
        base_pose: &mut HashMap<String, SourceBonePose>,
    ) {
        let weapon_tokens: &[&str] = match weapon {
            SourceRecommendedWeapon::Pistol => &["pistol", "elites", "rifle"],
            SourceRecommendedWeapon::Shotgun => &["pumpshotgun", "shotgun", "rifle"],
            SourceRecommendedWeapon::Axe => &["axe", "melee", "rifle"],
            SourceRecommendedWeapon::Medkit => &["firstaidkit", "medkit", "rifle"],
            _ => &["rifle", "pistol"],
        };

        let mut picked: Option<&SourceAnimationSequenceEntry> = None;
        for &token in weapon_tokens {
            picked = lib.sequences.iter().find(|s| {
                let lower = s.name.to_ascii_lowercase();
                s.has_aim_pitch_blend
                    && lower.contains("aimmatrix")
                    && lower.contains(token)
                    && !lower.contains("crouch")
                    && !lower.contains("incap")
            });
            if picked.is_some() {
                break;
            }
        }

        if picked.is_none() {
            picked = lib
                .sequences
                .iter()
                .find(|s| s.has_aim_pitch_blend && s.name.to_ascii_lowercase().contains("aimmatrix"));
        }
        if picked.is_none() {
            picked = lib.sequences.iter().find(|s| s.has_aim_pitch_blend);
        }

        let Some(entry) = picked else {
            return;
        };
        let Some(slot) = lib.lookup.get(&entry.name.to_ascii_lowercase()) else {
            return;
        };
        let Some(seq) = slot.archive.sequences.get(slot.sequence_index) else {
            return;
        };

        let delta = slot.archive.evaluate_sequence_pose_blended(
            seq,
            0.0,
            true,
            Some(pose_params),
            true,
        );
        SourceMdlArchive::apply_delta_overlay(base_pose, &delta, 1.0, None);
    }

    fn build_multilingual_search_index(
        seq_name: &str,
        activity_name: &str,
        category: SourceAnimationCategory,
        weapon: SourceRecommendedWeapon,
    ) -> String {
        let mut tags: Vec<&str> = Vec::with_capacity(20);
        tags.push(seq_name);
        if !activity_name.is_empty() {
            tags.push(activity_name);
        }
        for lang in ResolvedLanguage::ALL {
            tags.push(category.display_name(lang));
        }

        let lower = seq_name.to_ascii_lowercase();
        if lower.contains("crouch") {
            tags.push("蹲 下蹲 蹲姿 しゃがみ");
        }
        if lower.contains("run") {
            tags.push("跑 奔跑 跑步 ダッシュ 走る");
        }
        if lower.contains("walk") {
            tags.push("走 行走 歩き");
        }
        if lower.contains("jump") {
            tags.push("跳 跳跃 ジャンプ");
        }
        if lower.contains("idle") {
            tags.push("待机 站立 待機");
        }
        if lower.contains("reload") {
            tags.push("换弹 装填 リロード");
        }
        if lower.contains("shoot") || lower.contains("fire") {
            tags.push("开火 射击 射撃");
        }
        if lower.contains("heal") {
            tags.push("打包 治疗 医疗 扶队友 回復 蘇生");
        }
        if lower.contains("incap") {
            tags.push("倒地 躺姿 ダウン");
        }
        if lower.contains("hang") || lower.contains("ledge") {
            tags.push("挂边 悬崖 崖掴まり");
        }
        if lower.contains("ladder") {
            tags.push("爬梯 梯子 はしご");
        }

        match weapon {
            SourceRecommendedWeapon::Rifle => tags.push("步枪 冲锋枪 狙击 ライフル"),
            SourceRecommendedWeapon::Pistol => tags.push("手枪 双枪 沙鹰 ピストル"),
            SourceRecommendedWeapon::Shotgun => tags.push("霰弹 喷子 ショットガン"),
            SourceRecommendedWeapon::Axe => tags.push("近战 斧头 武士刀 挥砍 近接"),
            SourceRecommendedWeapon::Medkit => tags.push("医疗包 药丸 道具 救急キット"),
            SourceRecommendedWeapon::None => {}
        }

        tags.join(" ").to_ascii_lowercase()
    }
}

fn enumerate_dev_asset_roots() -> Vec<PathBuf> {
    let Ok(dev_root_str) = std::env::var("MANIKIN_DEV_L4D2_ASSETS_DIR") else {
        return Vec::new();
    };
    let trimmed = dev_root_str.trim();
    if trimmed.is_empty() {
        return Vec::new();
    }
    let dev_root = PathBuf::from(trimmed);
    vec![
        dev_root.clone(),
        dev_root
            .join("l4d2")
            .join("vrc2l4d2")
            .join("source")
            .join("official"),
        dev_root.join("l4d2-assets"),
        dev_root.join("l4d2_pak01_extract"),
    ]
}

fn enumerate_candidate_asset_roots(explicit_dir: Option<&Path>) -> Vec<PathBuf> {
    let mut seen: HashSet<String> = HashSet::new();
    let mut roots: Vec<PathBuf> = Vec::new();

    let mut push_if_dir = |candidate: PathBuf| {
        let key = candidate.to_string_lossy().to_ascii_lowercase();
        if seen.insert(key) && candidate.is_dir() {
            roots.push(candidate);
        }
    };

    if let Some(dir) = explicit_dir {
        if !dir.as_os_str().is_empty() {
            push_if_dir(dir.to_path_buf());
        }
    }

    if let Some(ref auto_root) = *AUTO_DETECTED_L4D2_ROOT {
        push_if_dir(auto_root.clone());
    }

    for dir in enumerate_dev_asset_roots() {
        push_if_dir(dir);
    }

    roots
}

fn normalize_model_rel_path(raw: &str) -> String {
    let cleaned = raw
        .trim()
        .replace('\\', "/")
        .trim_start_matches('/')
        .to_owned();
    if cleaned.to_ascii_lowercase().starts_with("models/") {
        cleaned
    } else {
        format!("models/{cleaned}")
    }
}

fn change_extension_rel_path(rel_path: &str, new_ext: &str) -> String {
    let normalized = rel_path.replace('\\', "/");
    if let Some(dot_idx) = normalized.rfind('.') {
        let slash_idx = normalized.rfind('/').unwrap_or(0);
        if dot_idx > slash_idx {
            return format!("{}.{}", &normalized[..dot_idx], new_ext);
        }
    }
    format!("{normalized}.{new_ext}")
}

#[inline]
fn contains_any_lower(haystack_lower: &str, needles_lower: &[&str]) -> bool {
    needles_lower.iter().any(|&n| haystack_lower.contains(n))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn unique_temp_dir(tag: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        let dir = std::env::temp_dir().join(format!("manikin_anim_cat_{tag}_{nanos}"));
        fs::create_dir_all(&dir).expect("create temp dir");
        dir
    }

    fn write_i32_le(buf: &mut [u8], off: usize, v: i32) {
        buf[off..off + 4].copy_from_slice(&v.to_le_bytes());
    }

    fn write_f32_le(buf: &mut [u8], off: usize, v: f32) {
        buf[off..off + 4].copy_from_slice(&v.to_le_bytes());
    }

    fn write_cstr(buf: &mut [u8], off: usize, s: &str) {
        let b = s.as_bytes();
        buf[off..off + b.len()].copy_from_slice(b);
        buf[off + b.len()] = 0;
    }

    /// Builds a minimal valid StudioMDL v49 binary with bones, sequences (single-anim RLE/all-zeros),
    /// and optional `$includemodel` entries.
    fn build_synthetic_mdl(
        model_name: &str,
        bone_names: &[&str],
        sequences: &[(&str, &str, i32, i32, f32)], // (label, activity, seq_flags, num_frames, fps)
        include_models: &[&str],
    ) -> Vec<u8> {
        // Layout:
        // 0..408: studiohdr_t
        // bones: 216 bytes each
        // anims: 100 bytes each (STUDIO_ANIM_ALLZEROS = 0x20 so decoding is self-contained)
        // seqs:  212 bytes each + 2-byte anim_index table right after
        // include_models: 8 bytes each (szlabelindex, szfilenameindex)
        // strings pool
        let header_size = 408usize;
        let bone_size = 216usize;
        let anim_size = 100usize;
        let seq_size = 212usize;
        let inc_size = 8usize;

        let bones_off = header_size;
        let anims_off = bones_off + bone_names.len() * bone_size;
        let seqs_off = anims_off + sequences.len() * anim_size;
        let seq_anim_idx_off = seqs_off + sequences.len() * seq_size;
        let incs_off = seq_anim_idx_off + sequences.len() * 4;
        let strings_off = incs_off + include_models.len() * inc_size;

        let mut strings_pool = Vec::<u8>::new();
        let mut alloc_str = |s: &str| -> usize {
            let off = strings_off + strings_pool.len();
            strings_pool.extend_from_slice(s.as_bytes());
            strings_pool.push(0);
            off
        };

        let bone_name_offs: Vec<usize> = bone_names.iter().map(|s| alloc_str(s)).collect();
        let anim_name_offs: Vec<usize> = sequences
            .iter()
            .map(|(label, ..)| alloc_str(&format!("a_{label}")))
            .collect();
        let seq_label_offs: Vec<usize> = sequences.iter().map(|(label, ..)| alloc_str(label)).collect();
        let seq_act_offs: Vec<usize> = sequences.iter().map(|(_, act, ..)| alloc_str(act)).collect();
        let inc_name_offs: Vec<usize> = include_models.iter().map(|s| alloc_str(s)).collect();

        let total_len = strings_off + strings_pool.len();
        let mut buf = vec![0u8; total_len];

        // Header
        buf[0..4].copy_from_slice(b"IDST");
        write_i32_le(&mut buf, 4, 49);
        write_cstr(&mut buf, 12, model_name);
        write_i32_le(&mut buf, 76, total_len as i32);
        write_i32_le(&mut buf, 156, bone_names.len() as i32);
        write_i32_le(&mut buf, 160, bones_off as i32);
        write_i32_le(&mut buf, 180, sequences.len() as i32);
        write_i32_le(&mut buf, 184, anims_off as i32);
        write_i32_le(&mut buf, 188, sequences.len() as i32);
        write_i32_le(&mut buf, 192, seqs_off as i32);
        write_i32_le(&mut buf, 336, include_models.len() as i32);
        write_i32_le(&mut buf, 340, incs_off as i32);

        // Bones
        for (i, &name_off) in bone_name_offs.iter().enumerate() {
            let bo = bones_off + i * bone_size;
            write_i32_le(&mut buf, bo, (name_off - bo) as i32);
            write_i32_le(&mut buf, bo + 4, if i == 0 { -1 } else { (i - 1) as i32 });
            // local position = (0, 0, i * 10)
            write_f32_le(&mut buf, bo + 32, 0.0);
            write_f32_le(&mut buf, bo + 36, 0.0);
            write_f32_le(&mut buf, bo + 40, (i as f32) * 10.0);
            // local quat = identity (0, 0, 0, 1)
            write_f32_le(&mut buf, bo + 44, 0.0);
            write_f32_le(&mut buf, bo + 48, 0.0);
            write_f32_le(&mut buf, bo + 52, 0.0);
            write_f32_le(&mut buf, bo + 56, 1.0);
        }

        // Animations (all-zeros flag 0x20, or delta 0x04 | 0x20)
        for (i, &(_, _, seq_flags, num_frames, fps)) in sequences.iter().enumerate() {
            let ao = anims_off + i * anim_size;
            write_i32_le(&mut buf, ao + 4, (anim_name_offs[i] - ao) as i32);
            write_f32_le(&mut buf, ao + 8, fps);
            let a_flags = 0x0020 | if (seq_flags & 0x0004) != 0 { 0x0004 } else { 0 };
            write_i32_le(&mut buf, ao + 12, a_flags);
            write_i32_le(&mut buf, ao + 16, num_frames);
        }

        // Sequences
        for (i, &(_, _, seq_flags, _, _)) in sequences.iter().enumerate() {
            let so = seqs_off + i * seq_size;
            let anim_idx_table = seq_anim_idx_off + i * 4;
            write_i32_le(&mut buf, so + 4, (seq_label_offs[i] - so) as i32);
            write_i32_le(&mut buf, so + 8, (seq_act_offs[i] - so) as i32);
            write_i32_le(&mut buf, so + 12, seq_flags);
            write_i32_le(&mut buf, so + 60, (anim_idx_table - so) as i32); // animindexindex
            write_i32_le(&mut buf, so + 68, 1); // groupsize_x
            write_i32_le(&mut buf, so + 72, 1); // groupsize_y
            write_i32_le(&mut buf, so + 76, -1); // paramindex[0]
            write_i32_le(&mut buf, so + 80, -1); // paramindex[1]
            // anim index i as i16
            buf[anim_idx_table..anim_idx_table + 2].copy_from_slice(&(i as i16).to_le_bytes());
        }

        // Include models
        for (i, &name_off) in inc_name_offs.iter().enumerate() {
            let io = incs_off + i * inc_size;
            write_i32_le(&mut buf, io, 0);
            write_i32_le(&mut buf, io + 4, (name_off - io) as i32);
        }

        // Strings pool
        buf[strings_off..].copy_from_slice(&strings_pool);
        buf
    }

    #[test]
    fn categories_and_curated_presets_localize_in_all_four_languages() {
        assert_eq!(SourceAnimationCatalog::ALL_CATEGORIES.len(), 11);
        assert_eq!(SourceAnimationCatalog::CURATED_PRESETS.len(), 12);
        for cat in SourceAnimationCatalog::ALL_CATEGORIES {
            for lang in ResolvedLanguage::ALL {
                let s = cat.display_name(lang);
                assert!(!s.is_empty());
                assert_eq!(SourceAnimationCategory::from_label(s), Some(cat));
            }
            assert!(cat.display_name(ResolvedLanguage::En).is_ascii());
        }
        for preset in SourceAnimationCatalog::CURATED_PRESETS {
            for lang in ResolvedLanguage::ALL {
                assert!(!preset.display_name(lang).is_empty());
            }
            assert!(preset.display_name(ResolvedLanguage::En).is_ascii());
        }
    }

    #[test]
    fn survivor_set_normalization_handles_names_and_prefixes() {
        assert_eq!(SourceAnimationCatalog::normalize_survivor_set(Some("Zoey")), "teenangst");
        assert_eq!(
            SourceAnimationCatalog::normalize_survivor_set(Some("survivor_producer")),
            "producer"
        );
        assert_eq!(
            SourceAnimationCatalog::normalize_survivor_set(Some("anim_mechanic")),
            "mechanic"
        );
        assert_eq!(SourceAnimationCatalog::normalize_survivor_set(None), "teenangst");
    }

    #[test]
    fn synthetic_includemodel_discovery_categorization_and_sampling() {
        let dir = unique_temp_dir("include_discovery");
        let surv_dir = dir.join("left4dead2").join("models").join("survivors");
        fs::create_dir_all(&surv_dir).unwrap();

        let bones = ["ValveBiped.Bip01_Pelvis", "ValveBiped.Bip01_Spine2"];

        // Root survivor MDL includes shared anim_shared.mdl and gestures_shared.mdl
        let root_mdl = build_synthetic_mdl(
            "survivors/survivor_teenangst.mdl",
            &bones,
            &[("ragdoll", "ACT_DIERAGDOLL", 0, 1, 30.0)],
            &[
                "survivors/anim_shared.mdl",
                "survivors/gestures_shared.mdl",
            ],
        );
        let shared_anim = build_synthetic_mdl(
            "survivors/anim_shared.mdl",
            &bones,
            &[
                ("Idle_Standing_Rifle", "ACT_IDLE_RIFLE", 0x0001, 45, 30.0),
                ("Run_Rifle", "ACT_RUN_RIFLE", 0x0001, 24, 30.0),
                ("Idle_Crouching_Rifle", "ACT_CROUCHIDLE_RIFLE", 0x0001, 30, 30.0),
                ("Idle_Standing_Pistol", "ACT_IDLE_PISTOL", 0x0001, 40, 30.0),
                ("Melee_Sweep_Axe_01", "ACT_MELEE_SWEEP", 0, 18, 30.0),
                ("Heal_Self_Standing", "ACT_HEAL_SELF", 0, 60, 30.0),
            ],
            &["survivors/anim_shared.mdl"], // intentional self-cycle to verify visited guard
        );
        let shared_gestures = build_synthetic_mdl(
            "survivors/gestures_shared.mdl",
            &bones,
            &[("Gesture_Wave", "ACT_GESTURE_WAVE", 0x0004, 20, 24.0)],
            &[],
        );

        fs::write(surv_dir.join("survivor_teenangst.mdl"), &root_mdl).unwrap();
        fs::write(surv_dir.join("anim_shared.mdl"), &shared_anim).unwrap();
        fs::write(surv_dir.join("gestures_shared.mdl"), &shared_gestures).unwrap();

        SourceAnimationCatalog::invalidate_cache();
        let lib = SourceAnimationCatalog::get_library_for_survivor(SurvivorId::Zoey, Some(&dir));

        assert_eq!(lib.resolved_survivor_set, "teenangst");
        assert_eq!(lib.included_model_paths.len(), 2);
        assert_eq!(lib.len(), 8);

        // Verify metadata & categorization
        let run_entry = lib.find_entry("Run_Rifle").expect("Run_Rifle");
        assert_eq!(run_entry.frame_count, 24);
        assert!((run_entry.fps - 30.0).abs() < 1e-4);
        assert!(run_entry.is_looping);
        assert_eq!(run_entry.recommended_weapon, SourceRecommendedWeapon::Rifle);
        assert_eq!(run_entry.category, SourceAnimationCategory::Curated);

        let gesture = lib.find_entry("Gesture_Wave").expect("Gesture_Wave");
        assert!(gesture.is_delta);
        assert_eq!(gesture.category, SourceAnimationCategory::GestureOverlay);
        assert!((gesture.fps - 24.0).abs() < 1e-4);

        // Verify filtering (English, Chinese, and category)
        let rifle_hits = SourceAnimationCatalog::filter_sequences(
            &lib,
            Some("步枪"),
            Some(SourceAnimationCategory::All),
        );
        assert!(rifle_hits.iter().any(|e| e.name == "Idle_Standing_Rifle"));
        assert!(rifle_hits.iter().any(|e| e.name == "Run_Rifle"));

        let gesture_hits = SourceAnimationCatalog::filter_sequences(
            &lib,
            None,
            Some(SourceAnimationCategory::GestureOverlay),
        );
        assert_eq!(gesture_hits.len(), 1);
        assert_eq!(gesture_hits[0].name, "Gesture_Wave");

        // Verify curated preset resolution
        let preset = &SourceAnimationCatalog::CURATED_PRESETS[2]; // run_rifle
        let resolved = SourceAnimationCatalog::resolve_preset_sequence(&lib, preset).unwrap();
        assert_eq!(resolved.name, "Run_Rifle");

        // Verify delta sampling pads onto standing base pose instead of empty/bind-zero
        let (delta_pose, info) = SourceAnimationCatalog::sample_sequence_pose_from_library(
            &lib,
            "Gesture_Wave",
            0.5,
            0.0,
            0.0,
            0.0,
        )
        .expect("sample delta sequence");
        assert!(info.is_delta_with_base_overlay);
        assert_eq!(info.frame_count, 20);
        assert!((info.current_frame - 9.5).abs() < 1e-3);
        assert!(delta_pose.contains_key("ValveBiped.Bip01_Pelvis"));

        // Verify direct root MDL `$includemodel` loading (e.g. viewmodel or custom MDL)
        let vm_lib = SourceAnimationCatalog::load_library_from_mdl(
            "models/survivors/survivor_teenangst.mdl",
            &dir,
        );
        assert_eq!(vm_lib.len(), 8);
        assert_eq!(vm_lib.included_model_paths.len(), 2);

        let _ = fs::remove_dir_all(&dir);
    }
}
