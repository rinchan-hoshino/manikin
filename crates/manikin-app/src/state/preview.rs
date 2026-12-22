//! Four-dimensional orthogonal preview state (`OrthogonalPreviewState`) uniting:
//! 1. **ViewPersona** (`FirstPerson1P` / `ThirdPerson3P` / `Lobby` / `Incap` + `viewmodel_fov_deg` 51°–75°),
//! 2. **ScenarioFilter** (non-destructive quick filter over the full sequence catalog),
//! 3. **Action / 1,000+ AnimationCatalog** (search, 11 categories, play/pause, `0.1x–1.0x` speed,
//!    `frame_scrubber`, `move_yaw` / `body_pitch` / `body_yaw`), and
//! 4. **Weapon & Prop** (auto-enumerated official L4D2 catalog + arbitrary third-party `.vpk`/`.mdl`
//!    loader with auto-recommended weapon & manual mix-and-match switching).

use std::path::Path;
use std::sync::Arc;

use manikin_core::models::SurvivorId;
use manikin_core::source_engine::{
    BoneMergeDiagnostics, CompiledSequenceRouteError, CompiledSequenceRouteInfo,
    LoadedWeaponPropBundle, PreviewEvaluationStage, SourceAnimationCatalog,
    SourceAnimationCategory, SourceAnimationSampleInfo, SourceAnimationSequenceEntry,
    SourceEngineError, SourceRecommendedWeapon, SurvivorAnimationLibrary, ViewmodelCameraSpec,
    WeaponCatalog, WeaponCatalogEntry, WeaponCategory,
};

/// Minimum playback speed multiplier (`0.1x`).
pub const MIN_PLAYBACK_SPEED: f32 = 0.1;
/// Maximum playback speed multiplier (`1.0x`).
pub const MAX_PLAYBACK_SPEED: f32 = 1.0;

/// Dimension 1: Orthogonal camera / viewing persona.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(u8)]
pub enum ViewPersona {
    FirstPerson1P = 0,
    #[default]
    ThirdPerson3P = 1,
    Lobby = 2,
    Incap = 3,
}

impl ViewPersona {
    pub const ALL: [ViewPersona; 4] = [
        Self::FirstPerson1P,
        Self::ThirdPerson3P,
        Self::Lobby,
        Self::Incap,
    ];

    #[inline]
    pub const fn is_first_person(self) -> bool {
        matches!(self, Self::FirstPerson1P)
    }
}

/// Dimension 2: Pure quick-filter over the full 1,000+ L4D2 sequence catalog.
/// Never truncates or removes sequences from the underlying [`SurvivorAnimationLibrary`].
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(u8)]
pub enum ScenarioFilter {
    #[default]
    All = 0,
    Standing = 1,
    Aiming = 2,
    ItemUse = 3,
    Incap = 4,
    PinnedLedge = 5,
    Melee = 6,
    Movement = 7,
}

impl ScenarioFilter {
    pub const ALL: [ScenarioFilter; 8] = [
        Self::All,
        Self::Standing,
        Self::Aiming,
        Self::ItemUse,
        Self::Incap,
        Self::PinnedLedge,
        Self::Melee,
        Self::Movement,
    ];

    /// Pure predicate checking whether `entry` matches this quick filter.
    pub fn matches_sequence(self, entry: &SourceAnimationSequenceEntry) -> bool {
        if self == Self::All {
            return true;
        }
        let name = entry.name.to_ascii_lowercase();
        let act = entry.activity_name.to_ascii_lowercase();
        match self {
            Self::All => true,
            Self::Standing => {
                name.contains("idle_standing")
                    || name.contains("idle_calm")
                    || name.contains("idle_injured")
                    || name.contains("standing")
            }
            Self::Aiming => {
                name.contains("aim")
                    || name.contains("deploy")
                    || name.contains("reload")
                    || name.contains("shoot")
                    || act.contains("aim")
            }
            Self::ItemUse => {
                entry.category == SourceAnimationCategory::MedicalItem
                    || name.contains("heal_")
                    || name.contains("pills")
                    || name.contains("adrenaline")
                    || name.contains("defib")
                    || name.contains("cola")
                    || name.contains("ammopack")
                    || name.contains("firstaid")
                    || name.contains("medkit")
                    || name.contains("throw")
                    || name.contains("molotov")
                    || name.contains("pipebomb")
            }
            Self::Incap => {
                name.contains("incap")
                    || name.contains("revive")
                    || name.contains("collapse")
                    || name.contains("crawling")
            }
            Self::PinnedLedge => {
                entry.category == SourceAnimationCategory::IncapHangPinned
                    || name.contains("hang")
                    || name.contains("ledge")
                    || name.contains("pounce")
                    || name.contains("charger")
                    || name.contains("jockey")
                    || name.contains("smoker")
                    || name.contains("tongue")
                    || name.contains("pinned")
            }
            Self::Melee => {
                entry.category == SourceAnimationCategory::MeleeSwing
                    || name.contains("melee")
                    || name.contains("axe")
                    || name.contains("katana")
                    || name.contains("shoved")
            }
            Self::Movement => {
                entry.category == SourceAnimationCategory::MovementCrouchJump
                    || name.contains("run_")
                    || name.contains("walk_")
                    || name.contains("crouch")
                    || name.contains("jump")
                    || name.contains("ladder")
            }
        }
    }
}

/// Complete four-dimensional orthogonal preview state for `manikin-app`.
#[derive(Debug, Clone)]
pub struct OrthogonalPreviewState {
    // Dimension 1: ViewPersona
    pub persona: ViewPersona,
    pub viewmodel_fov_deg: f32,

    // Dimension 2: ScenarioFilter (pure quick-filter, never truncates underlying catalog)
    pub scenario_filter: ScenarioFilter,

    // Dimension 3: Action / Full 1,000+ AnimationCatalog
    pub animation_library: Option<Arc<SurvivorAnimationLibrary>>,
    pub search_query: String,
    pub category_filter: SourceAnimationCategory,
    pub selected_sequence_name: Option<String>,
    pub is_playing: bool,
    pub playback_speed: f32,
    pub frame_scrubber: f32,
    pub move_yaw_deg: f32,
    pub body_pitch_deg: f32,
    pub body_yaw_deg: f32,
    pub last_sample_info: Option<SourceAnimationSampleInfo>,

    // Dimension 4: Weapon & Prop
    pub weapon_catalog: WeaponCatalog,
    pub weapon_category_filter: Option<WeaponCategory>,
    pub auto_equip_recommended_weapon: bool,
    pub selected_weapon_id: Option<String>,
    pub third_party_weapons: Vec<WeaponCatalogEntry>,
    pub active_weapon_bundle: Option<LoadedWeaponPropBundle>,

    // Evaluation Stage & Diagnostics
    pub evaluation_stage: PreviewEvaluationStage,
    pub last_route_error: Option<CompiledSequenceRouteError>,
    pub last_route_info: Option<CompiledSequenceRouteInfo>,
    pub last_bonemerge_diagnostics: Option<BoneMergeDiagnostics>,
}

impl Default for OrthogonalPreviewState {
    fn default() -> Self {
        Self::new()
    }
}

impl OrthogonalPreviewState {
    pub fn new() -> Self {
        Self {
            persona: ViewPersona::ThirdPerson3P,
            viewmodel_fov_deg: ViewmodelCameraSpec::DEFAULT_L4D2.vertical_fov_degrees,
            scenario_filter: ScenarioFilter::All,
            animation_library: None,
            search_query: String::new(),
            category_filter: SourceAnimationCategory::All,
            selected_sequence_name: None,
            is_playing: true,
            playback_speed: 1.0,
            frame_scrubber: 0.0,
            move_yaw_deg: 0.0,
            body_pitch_deg: 0.0,
            body_yaw_deg: 0.0,
            last_sample_info: None,
            weapon_catalog: WeaponCatalog::new(),
            weapon_category_filter: None,
            auto_equip_recommended_weapon: true,
            selected_weapon_id: None,
            third_party_weapons: Vec::new(),
            active_weapon_bundle: None,
            evaluation_stage: PreviewEvaluationStage::UncompiledStage,
            last_route_error: None,
            last_route_info: None,
            last_bonemerge_diagnostics: None,
        }
    }

    // --- Dimension 1: ViewPersona & 1P FOV ---

    pub fn set_persona(&mut self, persona: ViewPersona) {
        self.persona = persona;
    }

    pub fn set_viewmodel_fov(&mut self, fov_deg: f32) {
        self.viewmodel_fov_deg = if fov_deg.is_finite() {
            fov_deg.clamp(
                ViewmodelCameraSpec::MIN_FOV_DEG,
                ViewmodelCameraSpec::MAX_FOV_DEG,
            )
        } else {
            ViewmodelCameraSpec::DEFAULT_L4D2.vertical_fov_degrees
        };
    }

    #[inline]
    pub fn viewmodel_camera_spec(&self) -> ViewmodelCameraSpec {
        ViewmodelCameraSpec::with_fov(self.viewmodel_fov_deg)
    }

    // --- Dimension 2: ScenarioFilter ---

    pub fn set_scenario_filter(&mut self, filter: ScenarioFilter) {
        self.scenario_filter = filter;
    }

    // --- Dimension 3: Action / 1,000+ AnimationCatalog ---

    pub fn load_animation_library(&mut self, survivor: SurvivorId, l4d2_dir: Option<&Path>) {
        let lib = SourceAnimationCatalog::get_library_for_survivor(survivor, l4d2_dir);
        self.animation_library = Some(lib);
    }

    pub fn set_animation_library(&mut self, library: Arc<SurvivorAnimationLibrary>) {
        self.animation_library = Some(library);
    }

    pub fn set_search_query(&mut self, query: impl Into<String>) {
        self.search_query = query.into();
    }

    pub fn set_category_filter(&mut self, category: SourceAnimationCategory) {
        self.category_filter = category;
    }

    pub fn select_sequence(&mut self, sequence_name: Option<String>) {
        self.selected_sequence_name = sequence_name;
        self.frame_scrubber = 0.0;
        self.last_route_error = None;
    }

    pub fn set_playing(&mut self, playing: bool) {
        self.is_playing = playing;
    }

    pub fn set_playback_speed(&mut self, speed: f32) {
        self.playback_speed = if speed.is_finite() {
            speed.clamp(MIN_PLAYBACK_SPEED, MAX_PLAYBACK_SPEED)
        } else {
            1.0
        };
    }

    pub fn set_frame_scrubber(&mut self, normalized_frame: f32) {
        self.frame_scrubber = if normalized_frame.is_finite() {
            normalized_frame.clamp(0.0, 1.0)
        } else {
            0.0
        };
    }

    pub fn set_pose_blend_params(
        &mut self,
        move_yaw_deg: f32,
        body_pitch_deg: f32,
        body_yaw_deg: f32,
    ) {
        self.move_yaw_deg = if move_yaw_deg.is_finite() {
            move_yaw_deg.clamp(-180.0, 180.0)
        } else {
            0.0
        };
        self.body_pitch_deg = if body_pitch_deg.is_finite() {
            body_pitch_deg.clamp(-90.0, 90.0)
        } else {
            0.0
        };
        self.body_yaw_deg = if body_yaw_deg.is_finite() {
            body_yaw_deg.clamp(-90.0, 90.0)
        } else {
            0.0
        };
    }

    /// Advances `frame_scrubber` by `dt_seconds` scaled by `playback_speed` when playing.
    pub fn advance_playback(&mut self, dt_seconds: f32, duration_seconds: f32, is_looping: bool) {
        if !self.is_playing || !dt_seconds.is_finite() || dt_seconds <= 0.0 {
            return;
        }
        if !duration_seconds.is_finite() || duration_seconds <= 1e-4 {
            return;
        }
        let delta_norm = (dt_seconds * self.playback_speed) / duration_seconds;
        let next = self.frame_scrubber + delta_norm;
        self.frame_scrubber = if is_looping {
            next.rem_euclid(1.0)
        } else {
            next.clamp(0.0, 1.0)
        };
    }

    /// Total sequence count in the loaded underlying [`SurvivorAnimationLibrary`] (unfiltered).
    #[inline]
    pub fn total_sequence_count(&self) -> usize {
        self.animation_library.as_ref().map_or(0, |l| l.len())
    }

    /// Returns sequences matching the combined `category_filter`, `search_query`, and
    /// `scenario_filter` without ever mutating or truncating the underlying library.
    pub fn filtered_sequences(&self) -> Vec<&SourceAnimationSequenceEntry> {
        let Some(ref lib) = self.animation_library else {
            return Vec::new();
        };
        let by_cat_and_search = SourceAnimationCatalog::filter_sequences(
            lib,
            Some(self.search_query.as_str()),
            Some(self.category_filter),
        );
        by_cat_and_search
            .into_iter()
            .filter(|entry| self.scenario_filter.matches_sequence(entry))
            .collect()
    }

    /// Returns the currently selected [`SourceAnimationSequenceEntry`], if present in the library.
    pub fn active_sequence_entry(&self) -> Option<&SourceAnimationSequenceEntry> {
        let name = self.selected_sequence_name.as_deref()?;
        self.animation_library.as_ref()?.find_entry(name)
    }

    // --- Dimension 4: Weapon & Prop ---

    pub fn refresh_official_weapons(&mut self, l4d2_dir: Option<&Path>) {
        let mut scanned = WeaponCatalog::scan_l4d2_official(l4d2_dir);
        for custom in &self.third_party_weapons {
            scanned.upsert_entry(custom.clone());
        }
        self.weapon_catalog = scanned;
    }

    pub fn register_third_party_vpk(
        &mut self,
        vpk_path: &Path,
    ) -> Result<Vec<WeaponCatalogEntry>, SourceEngineError> {
        let discovered = WeaponCatalog::scan_third_party_vpk(vpk_path)?;
        for entry in &discovered {
            if !self
                .third_party_weapons
                .iter()
                .any(|e| e.id.eq_ignore_ascii_case(&entry.id))
            {
                self.third_party_weapons.push(entry.clone());
            }
            self.weapon_catalog.upsert_entry(entry.clone());
        }
        Ok(discovered)
    }

    pub fn register_loose_mdl(
        &mut self,
        mdl_path: &Path,
    ) -> Result<WeaponCatalogEntry, SourceEngineError> {
        let entry = WeaponCatalog::entry_from_loose_mdl(mdl_path)?;
        if !self
            .third_party_weapons
            .iter()
            .any(|e| e.id.eq_ignore_ascii_case(&entry.id))
        {
            self.third_party_weapons.push(entry.clone());
        }
        self.weapon_catalog.upsert_entry(entry.clone());
        Ok(entry)
    }

    /// Manually selects a weapon by catalog ID (switches off auto-equip so user can mix-and-match).
    pub fn select_weapon_manual(&mut self, weapon_id: Option<String>) {
        self.auto_equip_recommended_weapon = false;
        self.selected_weapon_id = weapon_id;
    }

    /// Enables or disables automatic weapon recommendation based on the active animation sequence.
    pub fn set_auto_equip_recommended_weapon(&mut self, enabled: bool) {
        self.auto_equip_recommended_weapon = enabled;
    }

    /// Resolves the effective weapon catalog entry honoring either manual selection or
    /// auto-recommendation from the currently selected animation sequence.
    pub fn resolve_effective_weapon_entry(&self) -> Option<&WeaponCatalogEntry> {
        if !self.auto_equip_recommended_weapon {
            return self
                .selected_weapon_id
                .as_deref()
                .and_then(|id| self.weapon_catalog.find_by_id(id));
        }

        if let Some(seq_entry) = self.active_sequence_entry() {
            if seq_entry.recommended_weapon != SourceRecommendedWeapon::None {
                if let Some(rec) = self
                    .weapon_catalog
                    .recommend_for_hint(seq_entry.recommended_weapon)
                {
                    return Some(rec);
                }
            }
        }

        self.selected_weapon_id
            .as_deref()
            .and_then(|id| self.weapon_catalog.find_by_id(id))
    }

    /// Returns all weapons matching `weapon_category_filter` (or all catalog weapons if `None`).
    pub fn filtered_weapons(&self) -> Vec<&WeaponCatalogEntry> {
        self.weapon_catalog
            .entries_by_category(self.weapon_category_filter)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use std::path::PathBuf;

    use manikin_core::source_engine::WeaponSource;

    fn unique_temp_dir(tag: &str) -> PathBuf {
        let mut p = std::env::temp_dir();
        let pid = std::process::id();
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        p.push(format!("manikin_preview_state_{tag}_{pid}_{nanos}"));
        fs::create_dir_all(&p).unwrap();
        p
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

    /// Builds a minimal StudioMDL v49 file with named sequences for loading via
    /// `SourceAnimationCatalog::load_library_from_mdl`.
    fn build_synthetic_anim_mdl(
        model_name: &str,
        sequences: &[(&str, &str, i32, i32, f32)],
    ) -> Vec<u8> {
        let header_size = 408usize;
        let bone_size = 216usize;
        let anim_size = 100usize;
        let seq_size = 212usize;

        let bones_off = header_size;
        let anims_off = bones_off + bone_size;
        let seqs_off = anims_off + sequences.len() * anim_size;
        let seq_anim_idx_off = seqs_off + sequences.len() * seq_size;
        let strings_off = seq_anim_idx_off + sequences.len() * 4;

        let mut strings_pool = Vec::<u8>::new();
        let mut alloc_str = |s: &str| -> usize {
            let off = strings_off + strings_pool.len();
            strings_pool.extend_from_slice(s.as_bytes());
            strings_pool.push(0);
            off
        };

        let bone_name_off = alloc_str("ValveBiped.Bip01_Pelvis");
        let anim_name_offs: Vec<usize> = sequences
            .iter()
            .map(|(label, ..)| alloc_str(&format!("a_{label}")))
            .collect();
        let seq_label_offs: Vec<usize> = sequences.iter().map(|(l, ..)| alloc_str(l)).collect();
        let seq_act_offs: Vec<usize> = sequences.iter().map(|(_, a, ..)| alloc_str(a)).collect();

        let total_len = strings_off + strings_pool.len();
        let mut buf = vec![0u8; total_len];

        buf[0..4].copy_from_slice(b"IDST");
        write_i32_le(&mut buf, 4, 49);
        write_cstr(&mut buf, 12, model_name);
        write_i32_le(&mut buf, 76, total_len as i32);
        write_i32_le(&mut buf, 156, 1);
        write_i32_le(&mut buf, 160, bones_off as i32);
        write_i32_le(&mut buf, 180, sequences.len() as i32);
        write_i32_le(&mut buf, 184, anims_off as i32);
        write_i32_le(&mut buf, 188, sequences.len() as i32);
        write_i32_le(&mut buf, 192, seqs_off as i32);

        write_i32_le(&mut buf, bones_off, (bone_name_off - bones_off) as i32);
        write_i32_le(&mut buf, bones_off + 4, -1);
        write_f32_le(&mut buf, bones_off + 56, 1.0);

        for (i, &(_, _, seq_flags, num_frames, fps)) in sequences.iter().enumerate() {
            let ao = anims_off + i * anim_size;
            write_i32_le(&mut buf, ao + 4, (anim_name_offs[i] - ao) as i32);
            write_f32_le(&mut buf, ao + 8, fps);
            let a_flags = 0x0020 | if (seq_flags & 0x0004) != 0 { 0x0004 } else { 0 };
            write_i32_le(&mut buf, ao + 12, a_flags);
            write_i32_le(&mut buf, ao + 16, num_frames);
        }

        for (i, &(_, _, seq_flags, _, _)) in sequences.iter().enumerate() {
            let so = seqs_off + i * seq_size;
            let anim_idx_table = seq_anim_idx_off + i * 4;
            write_i32_le(&mut buf, so + 4, (seq_label_offs[i] - so) as i32);
            write_i32_le(&mut buf, so + 8, (seq_act_offs[i] - so) as i32);
            write_i32_le(&mut buf, so + 12, seq_flags);
            write_i32_le(&mut buf, so + 60, (anim_idx_table - so) as i32);
            write_i32_le(&mut buf, so + 68, 1);
            write_i32_le(&mut buf, so + 72, 1);
            write_i32_le(&mut buf, so + 76, -1);
            write_i32_le(&mut buf, so + 80, -1);
            buf[anim_idx_table..anim_idx_table + 2].copy_from_slice(&(i as i16).to_le_bytes());
        }

        buf[strings_off..].copy_from_slice(&strings_pool);
        buf
    }

    fn make_weapon_entry(id: &str, cat: WeaponCategory) -> WeaponCatalogEntry {
        WeaponCatalogEntry {
            id: id.to_owned(),
            display_name: id.to_owned(),
            category: cat,
            is_viewmodel_1p: false,
            world_mdl_path: Some(format!("models/w_models/weapons/w_{id}.mdl")),
            viewmodel_mdl_path: None,
            source: WeaponSource::OfficialL4d2Vpk {
                vpk_path: None,
                relative_mdl_path: format!("models/w_models/weapons/w_{id}.mdl"),
            },
        }
    }

    #[test]
    fn view_persona_fov_and_playback_speed_clamping() {
        let mut state = OrthogonalPreviewState::new();
        assert_eq!(ViewPersona::ALL.len(), 4);
        assert_eq!(state.persona, ViewPersona::ThirdPerson3P);
        assert!(!state.persona.is_first_person());
        assert!((state.viewmodel_fov_deg - 51.0).abs() < 1e-4);

        state.set_persona(ViewPersona::FirstPerson1P);
        assert!(state.persona.is_first_person());

        // viewmodelfov clamped strictly to 51.0..=75.0 with NaN/Inf fallback to 51.0
        state.set_viewmodel_fov(30.0);
        assert!((state.viewmodel_fov_deg - 51.0).abs() < 1e-4);
        state.set_viewmodel_fov(68.5);
        assert!((state.viewmodel_fov_deg - 68.5).abs() < 1e-4);
        assert!((state.viewmodel_camera_spec().vertical_fov_degrees - 68.5).abs() < 1e-4);
        state.set_viewmodel_fov(120.0);
        assert!((state.viewmodel_fov_deg - 75.0).abs() < 1e-4);
        state.set_viewmodel_fov(f32::NAN);
        assert!((state.viewmodel_fov_deg - 51.0).abs() < 1e-4);

        // Playback speed clamped strictly to 0.1x..=1.0x
        state.set_playback_speed(0.01);
        assert!((state.playback_speed - MIN_PLAYBACK_SPEED).abs() < 1e-5);
        state.set_playback_speed(0.5);
        assert!((state.playback_speed - 0.5).abs() < 1e-5);
        state.set_playback_speed(4.0);
        assert!((state.playback_speed - MAX_PLAYBACK_SPEED).abs() < 1e-5);
        state.set_playback_speed(f32::INFINITY);
        assert!((state.playback_speed - 1.0).abs() < 1e-5);

        // advance_playback scales by playback_speed and honors looping vs clamped & pause
        state.set_playback_speed(0.5);
        state.set_frame_scrubber(0.0);
        state.advance_playback(1.0, 2.0, true);
        assert!((state.frame_scrubber - 0.25).abs() < 1e-4);
        state.advance_playback(4.0, 2.0, true); // wraps around 1.0
        assert!((state.frame_scrubber - 0.25).abs() < 1e-4);
        state.advance_playback(4.0, 2.0, false); // clamps at 1.0 when non-looping
        assert!((state.frame_scrubber - 1.0).abs() < 1e-4);

        state.set_playing(false);
        state.set_frame_scrubber(0.3);
        state.advance_playback(1.0, 2.0, true);
        assert!((state.frame_scrubber - 0.3).abs() < 1e-4);
    }

    #[test]
    fn animation_catalog_eleven_categories_search_scenario_filter_and_weapon_equip() {
        assert_eq!(SourceAnimationCategory::ALL.len(), 11);
        assert_eq!(ScenarioFilter::ALL.len(), 8);

        let dir = unique_temp_dir("catalog_preview");
        let surv_dir = dir.join("models").join("survivors");
        fs::create_dir_all(&surv_dir).unwrap();

        let mdl_bytes = build_synthetic_anim_mdl(
            "survivors/anim_test.mdl",
            &[
                ("Idle_Standing_Rifle", "ACT_IDLE_RIFLE", 1, 30, 30.0),
                ("Reload_Standing_Rifle", "ACT_RELOAD_RIFLE", 0, 28, 30.0),
                ("Idle_Standing_Pistol", "ACT_IDLE_PISTOL", 1, 30, 30.0),
                ("Idle_Standing_PumpShotgun", "ACT_IDLE_SHOTGUN", 1, 30, 30.0),
                ("Melee_Sweep_Axe", "ACT_MELEE_SWEEP", 0, 20, 30.0),
                ("Heal_Self_Standing_06", "ACT_HEAL_SELF", 0, 40, 30.0),
                ("Run_Rifle", "ACT_RUN_RIFLE", 1, 24, 30.0),
                ("Idle_Incap_Pistol", "ACT_INCAP", 1, 30, 30.0),
                ("Hang_Idle", "ACT_LEDGE_HANG", 1, 30, 30.0),
                ("g_Wave", "ACT_GESTURE_WAVE", 4, 15, 30.0),
                ("Aim_Rifle_Stand", "ACT_AIM_RIFLE", 0, 10, 30.0),
                ("Custom_Misc_Pose", "ACT_MISC", 0, 10, 30.0),
            ],
        );
        fs::write(surv_dir.join("anim_test.mdl"), mdl_bytes).unwrap();

        let lib = SourceAnimationCatalog::load_library_from_mdl(
            "models/survivors/anim_test.mdl",
            &dir,
        );
        assert_eq!(lib.len(), 12);

        let mut state = OrthogonalPreviewState::new();
        state.set_animation_library(Arc::new(lib));
        assert_eq!(state.total_sequence_count(), 12);

        // ScenarioFilter is non-destructive: underlying total_sequence_count never drops
        state.set_scenario_filter(ScenarioFilter::Melee);
        let melee_only = state.filtered_sequences();
        assert_eq!(melee_only.len(), 1);
        assert_eq!(melee_only[0].name, "Melee_Sweep_Axe");
        assert_eq!(state.total_sequence_count(), 12);

        state.set_scenario_filter(ScenarioFilter::Incap);
        assert!(state
            .filtered_sequences()
            .iter()
            .any(|e| e.name == "Idle_Incap_Pistol"));

        state.set_scenario_filter(ScenarioFilter::PinnedLedge);
        assert!(state
            .filtered_sequences()
            .iter()
            .any(|e| e.name == "Hang_Idle"));

        state.set_scenario_filter(ScenarioFilter::ItemUse);
        assert!(state
            .filtered_sequences()
            .iter()
            .any(|e| e.name == "Heal_Self_Standing_06"));

        state.set_scenario_filter(ScenarioFilter::Aiming);
        assert!(state
            .filtered_sequences()
            .iter()
            .any(|e| e.name == "Aim_Rifle_Stand"));

        // Category + keyword search over full catalog (Curated + RiflePrimary)
        state.set_scenario_filter(ScenarioFilter::All);
        state.set_category_filter(SourceAnimationCategory::Curated);
        state.set_search_query("rifle");
        let curated_rifle = state.filtered_sequences();
        assert!(curated_rifle.iter().any(|e| e.name == "Idle_Standing_Rifle"));

        state.set_category_filter(SourceAnimationCategory::RiflePrimary);
        state.set_search_query("reload");
        let rifle_reload = state.filtered_sequences();
        assert_eq!(rifle_reload.len(), 1);
        assert_eq!(rifle_reload[0].name, "Reload_Standing_Rifle");

        // Auto-equip recommended weapon vs manual mix-and-match switching
        state.set_category_filter(SourceAnimationCategory::All);
        state.set_search_query("");
        state
            .weapon_catalog
            .upsert_entry(make_weapon_entry("rifle_m16a2", WeaponCategory::Rifle));
        state
            .weapon_catalog
            .upsert_entry(make_weapon_entry("medkit", WeaponCategory::MedicalItem));
        state
            .weapon_catalog
            .upsert_entry(make_weapon_entry("katana", WeaponCategory::Melee));

        assert!(state.auto_equip_recommended_weapon);
        state.select_sequence(Some("Idle_Standing_Rifle".to_owned()));
        assert_eq!(
            state.resolve_effective_weapon_entry().map(|w| w.id.as_str()),
            Some("rifle_m16a2")
        );

        state.select_sequence(Some("Heal_Self_Standing_06".to_owned()));
        assert_eq!(
            state.resolve_effective_weapon_entry().map(|w| w.id.as_str()),
            Some("medkit")
        );

        // Manual override disables auto-equip and locks chosen weapon (mix-and-match)
        state.select_weapon_manual(Some("katana".to_owned()));
        assert!(!state.auto_equip_recommended_weapon);
        assert_eq!(
            state.resolve_effective_weapon_entry().map(|w| w.id.as_str()),
            Some("katana")
        );

        // Re-enabling auto-equip restores sequence-recommended weapon
        state.set_auto_equip_recommended_weapon(true);
        assert_eq!(
            state.resolve_effective_weapon_entry().map(|w| w.id.as_str()),
            Some("medkit")
        );

        let _ = fs::remove_dir_all(&dir);
    }
}
