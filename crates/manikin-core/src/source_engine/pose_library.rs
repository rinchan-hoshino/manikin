//! Built-in official Valve L4D2 preview poses, multi-frame clip evaluation,
//! procedural locomotion/breathing synthesis, and procedural fallback weapon meshes.
//!
//! 1:1 port of C# `Manikin.Core.SourceEngine.BuiltinPoseLibrary`.

use std::collections::{HashMap, HashSet};
use std::f32::consts::{PI, TAU};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

use glam::{Mat4, Quat, Vec2, Vec3};
use manikin_i18n::{tr, ResolvedLanguage, TrKey};
use once_cell::sync::Lazy;

use crate::diagnostics::SteamLocator;
use crate::embedded::{BuiltinPoseLibrary as EmbeddedPoseLibrary, SurvivorCatalog};
use crate::models::{SmdBone, SurvivorId};

use super::mdl_reader::{SourceBonePose, SourceMdlAnimInfo, SourceMdlArchive};
use super::vpk_reader::SourceVpkReader;

/// Built-in L4D2 preview poses available in the 3D viewport and portrait studio.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(u8)]
pub enum PreviewPoseKind {
    #[default]
    BindPose = 0,
    Pistol = 1,
    Rifle = 2,
    Shotgun = 3,
    Melee = 4,
    Medkit = 5,
    CrouchRifle = 6,
    Run = 7,
    WalkPistol = 8,
}

impl PreviewPoseKind {
    pub const ALL: [PreviewPoseKind; 9] = [
        Self::BindPose,
        Self::Pistol,
        Self::Rifle,
        Self::Shotgun,
        Self::Melee,
        Self::Medkit,
        Self::CrouchRifle,
        Self::Run,
        Self::WalkPistol,
    ];

    /// Embedded JSON key in `l4d2_preview_poses.json`, or `None` for `BindPose`.
    #[inline]
    pub const fn embedded_key(self) -> Option<&'static str> {
        match self {
            Self::BindPose => None,
            Self::Pistol | Self::WalkPistol => Some("pistol"),
            Self::Rifle => Some("rifle"),
            Self::Shotgun => Some("shotgun"),
            Self::Melee => Some("melee"),
            Self::Medkit => Some("medkit"),
            Self::CrouchRifle => Some("crouch_rifle"),
            Self::Run => Some("run_rifle"),
        }
    }

    /// Localization key for this built-in preview pose.
    #[inline]
    pub const fn tr_key(self) -> TrKey {
        match self {
            Self::BindPose => TrKey::PoseBindPose,
            Self::Pistol => TrKey::PosePistol,
            Self::Rifle => TrKey::PoseRifle,
            Self::Shotgun => TrKey::PoseShotgun,
            Self::Melee => TrKey::PoseMelee,
            Self::Medkit => TrKey::PoseMedkit,
            Self::CrouchRifle => TrKey::PoseCrouchRifle,
            Self::Run => TrKey::PoseRunRifle,
            Self::WalkPistol => TrKey::PoseWalkPistol,
        }
    }

    /// Localized display label in `lang`.
    #[inline]
    pub const fn display_name(self, lang: ResolvedLanguage) -> &'static str {
        tr(lang, self.tr_key())
    }

    /// Canonical identifier string matching the C# enum name.
    #[inline]
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::BindPose => "BindPose",
            Self::Pistol => "Pistol",
            Self::Rifle => "Rifle",
            Self::Shotgun => "Shotgun",
            Self::Melee => "Melee",
            Self::Medkit => "Medkit",
            Self::CrouchRifle => "CrouchRifle",
            Self::Run => "Run",
            Self::WalkPistol => "WalkPistol",
        }
    }
}

/// Single vertex in a world-space or weapon-bone-local [`SourceWeaponMesh`].
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct SourceWeaponVertex {
    pub position: Vec3,
    pub normal: Vec3,
    pub uv: Vec2,
}

impl SourceWeaponVertex {
    #[inline]
    pub const fn new(position: Vec3, normal: Vec3, uv: Vec2) -> Self {
        Self {
            position,
            normal,
            uv,
        }
    }
}

/// Flat triangle list representing a world weapon mesh (`w_*.mdl` or procedural fallback)
/// in `ValveBiped.weapon_bone` (or `ValveBiped.L_weapon_bone`) local space (inches).
#[derive(Debug, Clone, PartialEq)]
pub struct SourceWeaponMesh {
    pub name: String,
    pub attachment_bone_name: String,
    pub triangle_vertices: Vec<SourceWeaponVertex>,
    pub bounds_min: Vec3,
    pub bounds_max: Vec3,
}

impl Default for SourceWeaponMesh {
    fn default() -> Self {
        Self {
            name: String::new(),
            attachment_bone_name: "ValveBiped.weapon_bone".to_owned(),
            triangle_vertices: Vec::new(),
            bounds_min: Vec3::ZERO,
            bounds_max: Vec3::ZERO,
        }
    }
}

impl SourceWeaponMesh {
    #[inline]
    pub fn center(&self) -> Vec3 {
        (self.bounds_min + self.bounds_max) * 0.5
    }

    #[inline]
    pub fn triangle_count(&self) -> usize {
        self.triangle_vertices.len() / 3
    }
}

static ANIM_ARCHIVE_CACHE: Lazy<Mutex<HashMap<String, Option<Arc<SourceMdlArchive>>>>> =
    Lazy::new(|| Mutex::new(HashMap::new()));

static AUTO_DETECTED_L4D2_ROOT: Lazy<Option<PathBuf>> = Lazy::new(|| {
    let env = SteamLocator::locate(None, None);
    env.l4d2_root_path.map(PathBuf::from).filter(|p| p.is_dir())
});

/// Built-in official Valve L4D2 standing, crouching, and running weapon poses
/// (embedded compact keyframes + live L4D2 archive sampling) and procedural fallback weapon meshes.
pub struct BuiltinPoseLibrary;

impl BuiltinPoseLibrary {
    /// Returns the localized display label for a built-in preview pose.
    #[inline]
    pub const fn get_display_name(kind: PreviewPoseKind, lang: ResolvedLanguage) -> &'static str {
        kind.display_name(lang)
    }

    /// Clears the cached survivor animation `.mdl` archives (useful in tests or asset reloads).
    pub fn invalidate_cache() {
        if let Ok(mut guard) = ANIM_ARCHIVE_CACHE.lock() {
            guard.clear();
        }
    }

    /// Returns a static bone-name -> local [`SourceBonePose`] map for `kind`.
    ///
    /// Returns `None` for [`PreviewPoseKind::BindPose`].
    /// If `external_l4d2_models_root` contains `survivors/anim_teenangst.mdl`, attempts to sample
    /// the live Valve sequence first before falling back to embedded official keyframes.
    pub fn get_pose(
        kind: PreviewPoseKind,
        external_l4d2_models_root: Option<&Path>,
    ) -> Option<HashMap<String, SourceBonePose>> {
        let key = kind.embedded_key()?;

        if let Some(root) = external_l4d2_models_root {
            if !root.as_os_str().is_empty() {
                let anim_path = root.join("survivors").join("anim_teenangst.mdl");
                if anim_path.is_file() {
                    if let Ok(archive) = SourceMdlArchive::load(&anim_path, None) {
                        if kind == PreviewPoseKind::Run {
                            if let Some(run_seq) = archive.find_sequence("Run_Rifle") {
                                if let Some(run_n_anim) = run_seq
                                    .anim_indices
                                    .iter()
                                    .filter_map(|&idx| {
                                        if idx >= 0 {
                                            archive.animations.get(idx as usize)
                                        } else {
                                            None
                                        }
                                    })
                                    .find(|a| a.name.eq_ignore_ascii_case("a_Run_RifleN"))
                                {
                                    let frame = 31.min((run_n_anim.num_frames - 1).max(0));
                                    return Some(archive.evaluate_animation_pose(run_n_anim, frame));
                                }
                            }
                        }

                        let seq = match kind {
                            PreviewPoseKind::Pistol | PreviewPoseKind::WalkPistol => {
                                "Idle_Standing_Pistol"
                            }
                            PreviewPoseKind::Rifle => "Idle_Standing_Rifle",
                            PreviewPoseKind::Shotgun => "Idle_Standing_PumpShotgun",
                            PreviewPoseKind::Melee => "Idle_Standing_axe",
                            PreviewPoseKind::Medkit => "Idle_Standing_FirstAidKit",
                            PreviewPoseKind::CrouchRifle => "Idle_Crouching_Rifle",
                            PreviewPoseKind::Run => "Run_Rifle",
                            PreviewPoseKind::BindPose => unreachable!(),
                        };
                        if let Ok(pose) = archive.evaluate_sequence_pose(seq, 0) {
                            return Some(pose);
                        }
                    }
                }
            }
        }

        let embedded = EmbeddedPoseLibrary::global().pose(key)?;
        let mut out = HashMap::with_capacity(embedded.len());
        for (bone_name, bp) in embedded {
            out.insert(bone_name.clone(), SourceBonePose::new(bp.position, bp.rotation));
        }
        Some(out)
    }

    /// Evaluates a continuous multi-frame L4D2 sequence pose at `time_seconds`.
    ///
    /// When L4D2 assets (loose or `pak01_dir.vpk`) are available, samples and smoothly interpolates
    /// frames from the survivor's official `anim_*.mdl` sequence loop. Otherwise synthesizes smooth
    /// procedural breathing / walk-bob / run-stride / self-heal cycles around the embedded official
    /// keyframes.
    pub fn evaluate_clip_pose_at_time(
        survivor: SurvivorId,
        pose_kind: PreviewPoseKind,
        time_seconds: f32,
        l4d2_dir: Option<&Path>,
    ) -> Option<HashMap<String, SourceBonePose>> {
        if pose_kind == PreviewPoseKind::BindPose {
            return None;
        }

        let t = if time_seconds.is_finite() {
            time_seconds.max(0.0)
        } else {
            0.0
        };

        // 1. Try authentic multi-frame L4D2 anim_<animSet>.mdl sequence from loose files or VPK.
        if let Some(archive) = Self::try_load_survivor_anim_archive(survivor, l4d2_dir) {
            if let Some(anim) = Self::resolve_clip_animation(&archive, pose_kind) {
                if anim.num_frames > 0 {
                    let mut sampled_pose = if anim.num_frames == 1 {
                        archive.evaluate_animation_pose(anim, 0)
                    } else {
                        let fps = if anim.fps > 1.0 { anim.fps } else { 30.0 };
                        let span = (anim.num_frames - 1).max(1) as f32;
                        let raw_frame = (t * fps) % span;
                        let f0 = raw_frame.floor() as i32;
                        let f1 = (f0 + 1) % anim.num_frames;
                        let alpha = raw_frame - f0 as f32;

                        let pose0 = archive.evaluate_animation_pose(anim, f0);
                        if alpha <= 1e-4 || f0 == f1 {
                            pose0
                        } else {
                            let pose1 = archive.evaluate_animation_pose(anim, f1);
                            SourceMdlArchive::interpolate_poses(&pose0, &pose1, alpha)
                        }
                    };

                    if pose_kind == PreviewPoseKind::WalkPistol {
                        let pistol_upper = Self::resolve_clip_animation(
                            &archive,
                            PreviewPoseKind::Pistol,
                        )
                        .filter(|a| a.num_frames > 0)
                        .map(|a| archive.evaluate_animation_pose(a, 0))
                        .or_else(|| Self::get_pose(PreviewPoseKind::Pistol, None));

                        if let Some(upper) = pistol_upper {
                            sampled_pose = Self::overlay_upper_body_pose(&sampled_pose, &upper);
                        }
                    }

                    return Some(sampled_pose);
                }
            }
        }

        // 2. Fallback: smooth procedural breathing / walk-bob / run-stride / heal cycle
        // around embedded official keyframes.
        let base_pose = Self::get_pose(pose_kind, None)?;
        if base_pose.is_empty() {
            return None;
        }
        Some(Self::synthesize_procedural_clip_frame(&base_pose, pose_kind, t))
    }

    /// Applies an optional local bone pose override map onto a topological preview skeleton and
    /// computes world transform matrices (`world = parent * local`).
    pub fn apply_pose_to_skeleton(
        skeleton: &[SmdBone],
        pose: Option<&HashMap<String, SourceBonePose>>,
    ) -> Vec<Mat4> {
        let pose_ci: Option<HashMap<String, SourceBonePose>> = pose.map(|map| {
            map.iter()
                .map(|(k, &v)| (k.to_ascii_lowercase(), v))
                .collect()
        });

        let mut world = Vec::with_capacity(skeleton.len());
        for (i, bone) in skeleton.iter().enumerate() {
            let local = if let Some(ref map) = pose_ci {
                if let Some(bp) = map.get(&bone.name.to_ascii_lowercase()) {
                    let q = normalize_quat_or_identity(bp.local_rotation);
                    Mat4::from_rotation_translation(q, bp.local_position)
                } else {
                    bone.local_matrix
                }
            } else {
                bone.local_matrix
            };

            let w = if bone.parent_id >= 0 && (bone.parent_id as usize) < i {
                world[bone.parent_id as usize] * local
            } else {
                local
            };
            world.push(w);
        }
        world
    }

    /// Resolves candidate L4D2 weapon model directories from an explicit root, auto-detected Steam
    /// installation, and `MANIKIN_DEV_L4D2_ASSETS_DIR`.
    pub fn enumerate_candidate_model_roots(explicit_root: Option<&Path>) -> Vec<PathBuf> {
        let mut seen: HashSet<String> = HashSet::new();
        let mut roots: Vec<PathBuf> = Vec::new();

        let mut push_if_dir = |candidate: PathBuf| {
            let key = candidate.to_string_lossy().to_ascii_lowercase();
            if seen.insert(key) && candidate.is_dir() {
                roots.push(candidate);
            }
        };

        let mut expand_root = |root: &Path| {
            push_if_dir(root.to_path_buf());
            push_if_dir(root.join("models"));
            push_if_dir(root.join("left4dead2").join("models"));
            push_if_dir(root.join("left4dead2_dlc1").join("models"));
            push_if_dir(root.join("left4dead2_dlc2").join("models"));
            push_if_dir(root.join("left4dead2_dlc3").join("models"));
        };

        if let Some(root) = explicit_root {
            if !root.as_os_str().is_empty() {
                expand_root(root);
            }
        }

        if let Some(ref steam_root) = *AUTO_DETECTED_L4D2_ROOT {
            expand_root(steam_root);
        }

        if let Ok(dev_root_str) = std::env::var("MANIKIN_DEV_L4D2_ASSETS_DIR") {
            let trimmed = dev_root_str.trim();
            if !trimmed.is_empty() {
                let dev_root = PathBuf::from(trimmed);
                expand_root(&dev_root);
                push_if_dir(dev_root.join("l4d2-assets").join("models"));
                push_if_dir(dev_root.join("l4d2_pak01_extract").join("models"));
            }
        }

        roots
    }

    /// Returns the relative Valve weapon `.mdl` path corresponding to `kind`, if any.
    #[inline]
    pub const fn weapon_relative_mdl_path(kind: PreviewPoseKind) -> Option<&'static str> {
        match kind {
            PreviewPoseKind::Pistol | PreviewPoseKind::WalkPistol => {
                Some("w_models/weapons/w_pistol_a.mdl")
            }
            PreviewPoseKind::Rifle | PreviewPoseKind::CrouchRifle | PreviewPoseKind::Run => {
                Some("w_models/weapons/w_rifle_m16a2.mdl")
            }
            PreviewPoseKind::Shotgun => Some("w_models/weapons/w_shotgun.mdl"),
            PreviewPoseKind::Melee => Some("weapons/melee/w_katana.mdl"),
            PreviewPoseKind::Medkit => Some("w_models/weapons/w_eq_medkit.mdl"),
            PreviewPoseKind::BindPose => None,
        }
    }

    /// Returns a weapon mesh for `kind`, trying an external `.mdl` loader hook across candidate
    /// L4D2 model roots before falling back to [`Self::build_procedural_weapon_mesh`].
    pub fn get_weapon_mesh_with_loader<F>(
        kind: PreviewPoseKind,
        external_l4d2_models_root: Option<&Path>,
        mut external_loader: F,
    ) -> Option<SourceWeaponMesh>
    where
        F: FnMut(&Path) -> Option<SourceWeaponMesh>,
    {
        if kind == PreviewPoseKind::BindPose {
            return None;
        }

        if let Some(rel_path) = Self::weapon_relative_mdl_path(kind) {
            for root in Self::enumerate_candidate_model_roots(external_l4d2_models_root) {
                let full_path = root.join(rel_path);
                if full_path.is_file() {
                    if let Some(loaded) = external_loader(&full_path) {
                        return Some(loaded);
                    }
                }
            }
        }

        Some(Self::build_procedural_weapon_mesh(kind))
    }

    /// Returns a weapon mesh for `kind` (`None` for [`PreviewPoseKind::BindPose`]), attempting
    /// to load the real L4D2 `w_*.mdl` from loose files or VPK archives under
    /// `external_l4d2_models_root` via [`super::weapon_loader::SourceWeaponMeshLoader`] before
    /// falling back to [`Self::build_procedural_weapon_mesh`].
    pub fn get_weapon_mesh(
        kind: PreviewPoseKind,
        external_l4d2_models_root: Option<&Path>,
    ) -> Option<SourceWeaponMesh> {
        if kind == PreviewPoseKind::BindPose {
            return None;
        }
        if let Some(root) = external_l4d2_models_root {
            if !root.as_os_str().is_empty() {
                if let Some(rel_path) = Self::weapon_relative_mdl_path(kind) {
                    if let Some(loaded) = Self::get_weapon_mesh_with_loader(
                        kind,
                        Some(root),
                        |p| super::weapon_loader::SourceWeaponMeshLoader::load(p).ok(),
                    ) {
                        if !loaded.name.starts_with("procedural_") {
                            return Some(loaded);
                        }
                    }
                    if let Ok(loaded) = super::weapon_loader::SourceWeaponMeshLoader::load_from_vpk(
                        Some(root),
                        &format!("models/{rel_path}"),
                        false,
                    ) {
                        if !loaded.triangle_vertices.is_empty() {
                            return Some(loaded);
                        }
                    }
                }
            }
        }
        Some(Self::build_procedural_weapon_mesh(kind))
    }

    /// Procedural fallback weapon geometry matching exact L4D2 `w_*.mdl` dimensions and axes in
    /// `ValveBiped.weapon_bone` local space:
    /// - Firearms: `+Z` = barrel forward, `+Y` = up (slide/sights), `+X` = width, `(0,0,0)` = right-palm grip origin.
    /// - Melee (Katana/FireAxe): `+Y` = blade/shaft length, `+Z` = edge depth, `(0,0,0)` = grip origin.
    /// - Medkit: `+X` = case width across both hands, `+Y` = height, `+Z` = thickness.
    pub fn build_procedural_weapon_mesh(kind: PreviewPoseKind) -> SourceWeaponMesh {
        Self::build_procedural_weapon_mesh_with_hint(Some(kind.as_str()), kind)
    }

    /// Procedural fallback weapon geometry for all 10 L4D2 weapon silhouettes (`pistol`, `magnum`,
    /// `rifle`, `ak47`, `smg`, `sniper`, `shotgun`, `katana`, `fireaxe`, `medkit`) in exact
    /// `ValveBiped.weapon_bone` (or `ValveBiped.L_weapon_bone` for `fireaxe`) local space.
    pub fn build_procedural_weapon_mesh_with_hint(
        weapon_hint: Option<&str>,
        fallback_kind: PreviewPoseKind,
    ) -> SourceWeaponMesh {
        let hint = weapon_hint.unwrap_or_default().to_ascii_lowercase();
        let resolved_key = if hint.contains("desert_eagle") || hint.contains("magnum") {
            "magnum"
        } else if hint.contains("pistol") {
            "pistol"
        } else if hint.contains("ak47") {
            "ak47"
        } else if hint.contains("smg") || hint.contains("uzi") {
            "smg"
        } else if hint.contains("sniper") || hint.contains("mini14") {
            "sniper"
        } else if hint.contains("shotgun") || hint.contains("autoshot") {
            "shotgun"
        } else if hint.contains("fireaxe") || hint.contains("axe") {
            "fireaxe"
        } else if hint.contains("katana") {
            "katana"
        } else if hint.contains("medkit") {
            "medkit"
        } else if hint.contains("rifle") || hint.contains("m16") {
            "rifle"
        } else {
            match fallback_kind {
                PreviewPoseKind::Pistol | PreviewPoseKind::WalkPistol => "pistol",
                PreviewPoseKind::Rifle | PreviewPoseKind::CrouchRifle | PreviewPoseKind::Run => {
                    "rifle"
                }
                PreviewPoseKind::Shotgun => "shotgun",
                PreviewPoseKind::Melee => "katana",
                PreviewPoseKind::Medkit => "medkit",
                PreviewPoseKind::BindPose => "rifle",
            }
        };

        let mut mesh = SourceWeaponMesh {
            name: format!("procedural_{resolved_key}"),
            attachment_bone_name: if resolved_key == "fireaxe" {
                "ValveBiped.L_weapon_bone".to_owned()
            } else {
                "ValveBiped.weapon_bone".to_owned()
            },
            triangle_vertices: Vec::new(),
            bounds_min: Vec3::ZERO,
            bounds_max: Vec3::ZERO,
        };

        let mut min_b = Vec3::splat(f32::INFINITY);
        let mut max_b = Vec3::splat(f32::NEG_INFINITY);

        let mut add_box = |b_min: Vec3, b_max: Vec3| {
            let p000 = Vec3::new(b_min.x, b_min.y, b_min.z);
            let p100 = Vec3::new(b_max.x, b_min.y, b_min.z);
            let p110 = Vec3::new(b_max.x, b_max.y, b_min.z);
            let p010 = Vec3::new(b_min.x, b_max.y, b_min.z);
            let p001 = Vec3::new(b_min.x, b_min.y, b_max.z);
            let p101 = Vec3::new(b_max.x, b_min.y, b_max.z);
            let p111 = Vec3::new(b_max.x, b_max.y, b_max.z);
            let p011 = Vec3::new(b_min.x, b_max.y, b_max.z);

            let mut quad = |a: Vec3, b: Vec3, c: Vec3, d: Vec3, n: Vec3| {
                mesh.triangle_vertices
                    .push(SourceWeaponVertex::new(a, n, Vec2::ZERO));
                mesh.triangle_vertices
                    .push(SourceWeaponVertex::new(b, n, Vec2::X));
                mesh.triangle_vertices
                    .push(SourceWeaponVertex::new(c, n, Vec2::ONE));
                mesh.triangle_vertices
                    .push(SourceWeaponVertex::new(a, n, Vec2::ZERO));
                mesh.triangle_vertices
                    .push(SourceWeaponVertex::new(c, n, Vec2::ONE));
                mesh.triangle_vertices
                    .push(SourceWeaponVertex::new(d, n, Vec2::Y));
            };

            quad(p001, p101, p111, p011, Vec3::Z);
            quad(p010, p110, p100, p000, -Vec3::Z);
            quad(p000, p100, p101, p001, -Vec3::Y);
            quad(p110, p010, p011, p111, Vec3::Y);
            quad(p100, p110, p111, p101, Vec3::X);
            quad(p010, p000, p001, p011, -Vec3::X);

            min_b = min_b.min(b_min);
            max_b = max_b.max(b_max);
        };

        match resolved_key {
            "pistol" => {
                // Exact w_pistol_a local space: +Z barrel forward, +Y up, grip centered at (0,0,0)
                add_box(Vec3::new(-0.58, -3.70, -1.15), Vec3::new(0.58, 0.75, 1.20)); // Grip
                add_box(Vec3::new(-0.24, -1.05, 1.20), Vec3::new(0.24, 0.55, 2.85)); // Trigger guard
                add_box(Vec3::new(-0.68, 0.65, -1.30), Vec3::new(0.68, 2.45, 7.65)); // Slide & frame
                add_box(Vec3::new(-0.34, 1.15, 7.65), Vec3::new(0.34, 1.95, 7.90)); // Muzzle tip
                add_box(Vec3::new(-0.14, 2.45, 6.95), Vec3::new(0.14, 2.75, 7.50)); // Front sight
            }
            "magnum" => {
                // Exact w_desert_eagle local space: heavier & longer +Z slide
                add_box(Vec3::new(-0.62, -3.35, -1.35), Vec3::new(0.62, 0.85, 1.25)); // Grip
                add_box(Vec3::new(-0.26, -1.00, 1.25), Vec3::new(0.26, 0.60, 3.10)); // Trigger guard
                add_box(Vec3::new(-0.70, 0.75, -2.05), Vec3::new(0.70, 2.80, 9.75)); // Heavy slide
                add_box(Vec3::new(-0.16, 2.80, 8.95), Vec3::new(0.16, 3.10, 9.60)); // Front sight
            }
            "rifle" => {
                // Exact w_rifle_m16a2 local space: +Z barrel forward [-11..+28.5], +Y up, grip at (0,0,0)
                add_box(Vec3::new(-0.62, -3.20, -1.15), Vec3::new(0.62, 0.80, 1.35)); // Pistol grip
                add_box(
                    Vec3::new(-0.82, -2.35, -10.95),
                    Vec3::new(0.82, 2.25, -1.15),
                ); // Buttstock
                add_box(Vec3::new(-1.02, 0.05, -1.15), Vec3::new(1.02, 3.35, 8.20)); // Receiver
                add_box(Vec3::new(-0.50, 3.35, -0.35), Vec3::new(0.50, 5.55, 6.80)); // Carry handle
                add_box(Vec3::new(-0.52, -4.55, 4.30), Vec3::new(0.52, 0.20, 7.10)); // Magazine
                add_box(Vec3::new(-0.96, 0.65, 8.20), Vec3::new(0.96, 2.85, 18.60)); // Handguard
                add_box(Vec3::new(-0.40, 1.25, 18.60), Vec3::new(0.40, 2.10, 28.55)); // Barrel & flash hider
                add_box(Vec3::new(-0.22, 2.10, 19.10), Vec3::new(0.22, 4.55, 20.80)); // Front sight triangle
            }
            "ak47" => {
                // Exact w_rifle_ak47 local space: +Z barrel forward [-12.2..+26.5], curved mag
                add_box(Vec3::new(-0.62, -3.20, -1.10), Vec3::new(0.62, 0.75, 1.30)); // Grip
                add_box(
                    Vec3::new(-0.80, -2.85, -12.20),
                    Vec3::new(0.80, 1.90, -1.10),
                ); // Wooden stock
                add_box(Vec3::new(-1.00, 0.00, -1.10), Vec3::new(1.00, 3.20, 8.40)); // Receiver
                add_box(Vec3::new(-0.52, -6.30, 4.60), Vec3::new(0.52, 0.10, 7.60)); // Banana magazine
                add_box(Vec3::new(-0.90, 0.55, 8.40), Vec3::new(0.90, 2.75, 17.50)); // Handguard
                add_box(Vec3::new(-0.38, 1.15, 17.50), Vec3::new(0.38, 2.00, 26.55)); // Barrel
                add_box(Vec3::new(-0.22, 2.00, 24.40), Vec3::new(0.22, 3.85, 25.60)); // Front sight
            }
            "smg" => {
                // Exact w_smg_uzi local space: compact +Z [-6..+12.6]
                add_box(Vec3::new(-0.65, -3.50, -1.20), Vec3::new(0.65, 0.85, 1.45)); // Grip
                add_box(
                    Vec3::new(-0.48, -6.30, -0.80),
                    Vec3::new(0.48, -3.50, 1.10),
                ); // Extended mag
                add_box(Vec3::new(-1.05, 0.65, -6.00), Vec3::new(1.05, 3.70, 8.40)); // Compact receiver
                add_box(Vec3::new(-0.36, 1.55, 8.40), Vec3::new(0.36, 2.35, 12.65)); // Short barrel
            }
            "sniper" => {
                // Exact w_sniper_mini14 local space: +Z [-10.3..+27.5] + top scope
                add_box(Vec3::new(-0.62, -2.65, -1.10), Vec3::new(0.62, 0.75, 1.30)); // Grip
                add_box(
                    Vec3::new(-0.82, -2.35, -10.35),
                    Vec3::new(0.82, 2.10, -1.10),
                ); // Stock
                add_box(Vec3::new(-0.98, 0.05, -1.10), Vec3::new(0.98, 3.10, 16.80)); // Receiver & forend
                add_box(Vec3::new(-0.55, 3.55, 0.20), Vec3::new(0.55, 5.45, 11.40)); // Optical scope
                add_box(Vec3::new(-0.36, 1.25, 16.80), Vec3::new(0.36, 2.05, 27.55)); // Long barrel
            }
            "shotgun" => {
                // Exact w_shotgun local space: +Z barrel forward [-13..+28], pump at Z~13.7
                add_box(
                    Vec3::new(-0.82, -3.15, -13.00),
                    Vec3::new(0.82, 1.95, -0.45),
                ); // Stock & wrist grip
                add_box(Vec3::new(-0.92, -0.35, -0.45), Vec3::new(0.92, 3.15, 8.60)); // Receiver
                add_box(Vec3::new(-0.98, -0.25, 9.80), Vec3::new(0.98, 2.05, 18.20)); // Pump forend
                add_box(Vec3::new(-0.46, 1.45, 8.60), Vec3::new(0.46, 2.75, 28.05)); // Top barrel
                add_box(Vec3::new(-0.42, 0.30, 8.60), Vec3::new(0.42, 1.35, 23.50)); // Underbarrel mag tube
            }
            "katana" => {
                // Exact w_katana local space: +Y blade length [-9..+29.6]
                add_box(Vec3::new(-0.52, -9.00, -0.72), Vec3::new(0.52, 1.20, 0.72)); // Hilt
                add_box(Vec3::new(-1.30, 1.20, -1.65), Vec3::new(1.30, 1.95, 1.65)); // Tsuba guard
                add_box(Vec3::new(-0.18, 1.95, -0.78), Vec3::new(0.18, 29.60, 0.78)); // Blade
            }
            "fireaxe" => {
                // Exact w_fireaxe local space (L_weapon_bone): +Y shaft [-8.7..+31.5], +Z axe head
                add_box(
                    Vec3::new(-0.58, -8.65, -0.95),
                    Vec3::new(0.58, 31.50, 0.95),
                ); // Wooden handle
                add_box(
                    Vec3::new(-0.62, 24.40, -6.50),
                    Vec3::new(0.62, 31.70, 8.40),
                ); // Steel axe head & pick
            }
            "medkit" => {
                // Exact w_eq_medkit local space: +X width [+0.5..+12.0] across both hands
                add_box(Vec3::new(0.55, -3.65, -2.75), Vec3::new(11.95, 4.40, 2.70)); // Main first-aid case
                add_box(Vec3::new(4.10, 4.40, -0.75), Vec3::new(8.40, 5.20, 0.75)); // Top carry handle
            }
            _ => {}
        }

        mesh.bounds_min = if min_b.x.is_infinite() {
            Vec3::ZERO
        } else {
            min_b
        };
        mesh.bounds_max = if max_b.x.is_infinite() {
            Vec3::ZERO
        } else {
            max_b
        };
        mesh
    }

    fn try_load_survivor_anim_archive(
        survivor: SurvivorId,
        l4d2_dir: Option<&Path>,
    ) -> Option<Arc<SourceMdlArchive>> {
        let root_owned: PathBuf = match l4d2_dir {
            Some(p) if !p.as_os_str().is_empty() => p.to_path_buf(),
            _ => AUTO_DETECTED_L4D2_ROOT.clone()?,
        };

        let info = SurvivorCatalog::get(survivor);
        let cache_key = format!(
            "{}|{}",
            root_owned.to_string_lossy().to_ascii_lowercase(),
            info.anim_set
        );

        if let Ok(guard) = ANIM_ARCHIVE_CACHE.lock() {
            if let Some(cached) = guard.get(&cache_key) {
                return cached.clone();
            }
        }

        let rel_mdl = format!("models/survivors/anim_{}.mdl", info.anim_set);
        let rel_ani = format!("models/survivors/anim_{}.ani", info.anim_set);

        let loaded = SourceVpkReader::try_read_asset(Some(root_owned.as_path()), &rel_mdl).and_then(|mdl_bytes| {
            let ani_bytes = SourceVpkReader::try_read_asset(Some(root_owned.as_path()), &rel_ani)
                .filter(|b| !b.is_empty());
            SourceMdlArchive::parse(mdl_bytes, ani_bytes).ok().map(Arc::new)
        });

        if let Ok(mut guard) = ANIM_ARCHIVE_CACHE.lock() {
            guard.insert(cache_key, loaded.clone());
        }
        loaded
    }

    fn resolve_clip_animation(
        archive: &SourceMdlArchive,
        kind: PreviewPoseKind,
    ) -> Option<&SourceMdlAnimInfo> {
        let candidate_seqs: &[&str] = match kind {
            PreviewPoseKind::Pistol => &["Idle_Standing_Pistol"],
            PreviewPoseKind::WalkPistol => &["Walk_Pistol", "Idle_Standing_Pistol"],
            PreviewPoseKind::Rifle => &["Idle_Standing_Rifle"],
            PreviewPoseKind::Shotgun => &["Idle_Standing_PumpShotgun", "Idle_Standing_Shotgun"],
            PreviewPoseKind::Melee => &[
                "Idle_Standing_axe",
                "Idle_Standing_katana",
                "Idle_Standing_Frying_Pan",
            ],
            PreviewPoseKind::Medkit => &["Heal_Self_Standing_06", "Idle_Standing_FirstAidKit"],
            PreviewPoseKind::CrouchRifle => &["Idle_Crouching_Rifle"],
            PreviewPoseKind::Run => &["Run_Rifle"],
            PreviewPoseKind::BindPose => &["Idle_Standing_Pistol"],
        };

        let preferred_anim_name: Option<&str> = match kind {
            PreviewPoseKind::Run => Some("a_Run_RifleN"),
            PreviewPoseKind::WalkPistol => Some("a_Walk_PistolN"),
            _ => None,
        };

        for &seq_name in candidate_seqs {
            let Some(seq) = archive.find_sequence(seq_name) else {
                continue;
            };
            if seq.anim_indices.is_empty() {
                continue;
            }

            if let Some(pref_name) = preferred_anim_name {
                if let Some(pref) = seq
                    .anim_indices
                    .iter()
                    .filter_map(|&idx| {
                        if idx >= 0 {
                            archive.animations.get(idx as usize)
                        } else {
                            None
                        }
                    })
                    .find(|a| a.name.eq_ignore_ascii_case(pref_name))
                {
                    return Some(pref);
                }
            }

            // L4D2 3x3 directional locomotion blendspace layout is [NW, N, NE, W, C, E, SW, S, SE].
            // Pick pure forward North (index 1) instead of diagonal NW (index 0) for WalkPistol / Run.
            if matches!(kind, PreviewPoseKind::WalkPistol | PreviewPoseKind::Run)
                && seq.anim_indices.len() >= 9
            {
                let north_idx = seq.anim_indices[1];
                if north_idx >= 0 {
                    if let Some(a) = archive.animations.get(north_idx as usize) {
                        return Some(a);
                    }
                }
            }

            let idx = seq.anim_indices[0];
            if idx >= 0 {
                if let Some(a) = archive.animations.get(idx as usize) {
                    return Some(a);
                }
            }
        }

        None
    }

    /// Overlays upper-body weapon-holding bones from `upper_pose` onto `lower_pose`.
    pub fn overlay_upper_body_pose(
        lower_pose: &HashMap<String, SourceBonePose>,
        upper_pose: &HashMap<String, SourceBonePose>,
    ) -> HashMap<String, SourceBonePose> {
        let mut merged = lower_pose.clone();
        let lower_keys: HashMap<String, String> = merged
            .keys()
            .map(|k| (k.to_ascii_lowercase(), k.clone()))
            .collect();

        for (bone_name, &up) in upper_pose {
            if Self::is_upper_body_weapon_hold_bone(bone_name) {
                let target_key = lower_keys
                    .get(&bone_name.to_ascii_lowercase())
                    .cloned()
                    .unwrap_or_else(|| bone_name.clone());
                merged.insert(target_key, up);
            }
        }
        merged
    }

    pub fn is_upper_body_weapon_hold_bone(bone_name: &str) -> bool {
        let lower = bone_name.to_ascii_lowercase();
        lower.contains("spine2")
            || lower.contains("spine4")
            || lower.contains("neck")
            || lower.contains("head")
            || lower.contains("clavicle")
            || lower.contains("upperarm")
            || lower.contains("forearm")
            || lower.contains("_hand")
            || lower.contains("_finger")
            || lower.contains("weapon_bone")
    }

    /// Synthesizes a smooth procedural breathing / locomotion / self-heal cycle around `base_pose`.
    pub fn synthesize_procedural_clip_frame(
        base_pose: &HashMap<String, SourceBonePose>,
        kind: PreviewPoseKind,
        time_seconds: f32,
    ) -> HashMap<String, SourceBonePose> {
        let mut result = HashMap::with_capacity(base_pose.len());
        let is_locomotion = matches!(kind, PreviewPoseKind::WalkPistol | PreviewPoseKind::Run);
        let cycle_hz = match kind {
            PreviewPoseKind::Run => 1.55_f32,
            PreviewPoseKind::WalkPistol => 1.05_f32,
            _ => 0.35_f32,
        };
        let phase = time_seconds * TAU * cycle_hz;
        let sin_p = phase.sin();
        let cos_p = phase.cos();
        let double_bob = sin_p.abs();

        for (bone_name, &bp) in base_pose {
            let mut pos = bp.local_position;
            let mut rot = bp.local_rotation;

            if is_locomotion {
                let (stride_deg, knee_deg, bob_inches) = if kind == PreviewPoseKind::Run {
                    (24.0_f32, 28.0_f32, 1.25_f32)
                } else {
                    (15.0_f32, 16.0_f32, 0.65_f32)
                };

                if bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_Pelvis") {
                    pos += Vec3::new(0.0, 0.0, (double_bob - 0.5) * bob_inches);
                    rot = normalize_quat_or_identity(
                        rot * Quat::from_axis_angle(Vec3::X, sin_p * 0.045),
                    );
                } else if bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_L_Thigh") {
                    rot = normalize_quat_or_identity(
                        rot * Quat::from_axis_angle(Vec3::Z, sin_p * stride_deg * (PI / 180.0)),
                    );
                } else if bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_R_Thigh") {
                    rot = normalize_quat_or_identity(
                        rot * Quat::from_axis_angle(Vec3::Z, -sin_p * stride_deg * (PI / 180.0)),
                    );
                } else if bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_L_Calf") {
                    let bend = (-cos_p).max(0.0) * knee_deg * (PI / 180.0);
                    rot = normalize_quat_or_identity(rot * Quat::from_axis_angle(Vec3::Z, bend));
                } else if bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_R_Calf") {
                    let bend = cos_p.max(0.0) * knee_deg * (PI / 180.0);
                    rot = normalize_quat_or_identity(rot * Quat::from_axis_angle(Vec3::Z, bend));
                } else if bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_Spine2") {
                    rot = normalize_quat_or_identity(
                        rot * Quat::from_axis_angle(Vec3::X, -sin_p * 0.06),
                    );
                }
            } else if kind == PreviewPoseKind::Medkit {
                if bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_Spine2") {
                    rot = normalize_quat_or_identity(
                        rot * Quat::from_axis_angle(Vec3::Z, 0.04 + 0.03 * sin_p),
                    );
                } else if bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_R_Forearm") {
                    rot = normalize_quat_or_identity(
                        rot * Quat::from_axis_angle(Vec3::Z, 0.10 * sin_p),
                    );
                } else if bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_L_Forearm") {
                    rot = normalize_quat_or_identity(
                        rot * Quat::from_axis_angle(Vec3::Z, -0.08 * cos_p),
                    );
                }
            } else {
                // Idle breathing cycle
                if bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_Spine2") {
                    rot = normalize_quat_or_identity(
                        rot * Quat::from_axis_angle(Vec3::Z, 0.022 * sin_p),
                    );
                } else if bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_Spine4") {
                    rot = normalize_quat_or_identity(
                        rot * Quat::from_axis_angle(Vec3::Z, 0.018 * sin_p),
                    );
                } else if bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_Head1") {
                    rot = normalize_quat_or_identity(
                        rot * Quat::from_axis_angle(Vec3::X, 0.020 * cos_p),
                    );
                }
            }

            result.insert(bone_name.clone(), SourceBonePose::new(pos, rot));
        }

        result
    }
}

#[inline]
fn normalize_quat_or_identity(q: Quat) -> Quat {
    let len_sq = q.length_squared();
    if len_sq > 1e-12 && len_sq.is_finite() {
        q / len_sq.sqrt()
    } else {
        Quat::IDENTITY
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn preview_pose_kinds_enumerate_and_localize_across_all_languages() {
        assert_eq!(PreviewPoseKind::ALL.len(), 9);
        for kind in PreviewPoseKind::ALL {
            for lang in ResolvedLanguage::ALL {
                let label = BuiltinPoseLibrary::get_display_name(kind, lang);
                assert!(!label.trim().is_empty(), "empty label for {kind:?}/{lang:?}");
            }
            let en_label = kind.display_name(ResolvedLanguage::En);
            assert!(
                en_label.is_ascii(),
                "English pose label for {kind:?} should be pure ASCII: {en_label}"
            );
        }
    }

    #[test]
    fn embedded_builtin_poses_load_for_every_non_bind_pose() {
        assert!(BuiltinPoseLibrary::get_pose(PreviewPoseKind::BindPose, None).is_none());
        for kind in PreviewPoseKind::ALL {
            if kind == PreviewPoseKind::BindPose {
                continue;
            }
            let pose = BuiltinPoseLibrary::get_pose(kind, None)
                .unwrap_or_else(|| panic!("expected embedded pose for {kind:?}"));
            assert!(
                pose.len() >= 10,
                "expected populated bone map for {kind:?}, got {}",
                pose.len()
            );
            assert!(
                pose.keys()
                    .any(|k| k.eq_ignore_ascii_case("ValveBiped.Bip01_Pelvis")),
                "expected ValveBiped.Bip01_Pelvis in {kind:?}"
            );
        }
    }

    #[test]
    fn procedural_clip_evaluation_animates_over_time() {
        // Use a non-existent directory so it exercises deterministic procedural fallback.
        let missing = Path::new("/nonexistent_manikin_test_l4d2_dir");
        assert!(BuiltinPoseLibrary::evaluate_clip_pose_at_time(
            SurvivorId::Zoey,
            PreviewPoseKind::BindPose,
            0.25,
            Some(missing),
        )
        .is_none());

        let run_t0 = BuiltinPoseLibrary::evaluate_clip_pose_at_time(
            SurvivorId::Zoey,
            PreviewPoseKind::Run,
            0.0,
            Some(missing),
        )
        .expect("run t0");
        let run_t1 = BuiltinPoseLibrary::evaluate_clip_pose_at_time(
            SurvivorId::Zoey,
            PreviewPoseKind::Run,
            0.16,
            Some(missing),
        )
        .expect("run t1");

        let pelvis0 = run_t0
            .iter()
            .find(|(k, _)| k.eq_ignore_ascii_case("ValveBiped.Bip01_Pelvis"))
            .map(|(_, v)| *v)
            .expect("pelvis t0");
        let pelvis1 = run_t1
            .iter()
            .find(|(k, _)| k.eq_ignore_ascii_case("ValveBiped.Bip01_Pelvis"))
            .map(|(_, v)| *v)
            .expect("pelvis t1");
        assert!(
            (pelvis0.local_position - pelvis1.local_position).length() > 0.05,
            "expected run cycle pelvis bob over time"
        );
    }

    #[test]
    fn procedural_weapon_meshes_cover_all_ten_silhouettes() {
        let hints = [
            ("pistol", "ValveBiped.weapon_bone"),
            ("desert_eagle", "ValveBiped.weapon_bone"),
            ("rifle_m16", "ValveBiped.weapon_bone"),
            ("ak47", "ValveBiped.weapon_bone"),
            ("smg_uzi", "ValveBiped.weapon_bone"),
            ("sniper_mini14", "ValveBiped.weapon_bone"),
            ("shotgun", "ValveBiped.weapon_bone"),
            ("katana", "ValveBiped.weapon_bone"),
            ("fireaxe", "ValveBiped.L_weapon_bone"),
            ("medkit", "ValveBiped.weapon_bone"),
        ];
        for (hint, expected_bone) in hints {
            let mesh = BuiltinPoseLibrary::build_procedural_weapon_mesh_with_hint(
                Some(hint),
                PreviewPoseKind::Rifle,
            );
            assert_eq!(mesh.attachment_bone_name, expected_bone);
            assert!(
                mesh.triangle_count() >= 24,
                "expected boxes for {hint}, got {} tris",
                mesh.triangle_count()
            );
            assert!(mesh.bounds_max.x > mesh.bounds_min.x);
            assert!(mesh.bounds_max.y > mesh.bounds_min.y);
            assert!(mesh.bounds_max.z > mesh.bounds_min.z);
        }
    }

    #[test]
    fn apply_pose_to_skeleton_overrides_matching_bones_hierarchically() {
        let skel = SurvivorCatalog::load_reference_skeleton(SurvivorId::Zoey);
        let rest_world = BuiltinPoseLibrary::apply_pose_to_skeleton(&skel, None);
        assert_eq!(rest_world.len(), skel.len());

        let rifle_pose = BuiltinPoseLibrary::get_pose(PreviewPoseKind::Rifle, None).unwrap();
        let posed_world = BuiltinPoseLibrary::apply_pose_to_skeleton(&skel, Some(&rifle_pose));
        assert_eq!(posed_world.len(), skel.len());

        let r_hand_idx = skel
            .iter()
            .position(|b| b.name.eq_ignore_ascii_case("ValveBiped.Bip01_R_Hand"))
            .expect("R_Hand bone");
        let delta = (posed_world[r_hand_idx].w_axis.truncate()
            - rest_world[r_hand_idx].w_axis.truncate())
        .length();
        assert!(
            delta > 1.0,
            "expected Rifle pose to move right hand noticeably (delta={delta})"
        );
    }
}
