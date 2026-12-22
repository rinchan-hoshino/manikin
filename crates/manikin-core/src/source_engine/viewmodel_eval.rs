//! Authentic L4D2 1st-person (`51°` FOV) viewmodel `v_arms` + 5-weapon preview evaluator.
//!
//! 1:1 port of C# `Manikin.Core.SourceEngine.ViewmodelPreviewEvaluator` using `glam::Mat4`
//! column-vector convention (`world = parent * local`, `skin = world * inv_bind`).
//!
//! Evaluates `$bonemerge` rig pairing between survivor `v_arms` skeletons and official L4D2
//! `models/v_models/v_*.mdl` archives (`v_desert_eagle`, `v_pistola`, `v_rifle`, `v_medkit`,
//! `v_sniper_military`), automatic native-Source vs XSI `ValveBiped.Camera` / `attach_camera`
//! basis alignment, and `cl_viewmodelfovsurvivor 51°` camera specification. Requires authentic
//! local L4D2 `pak01_dir.vpk` / `v_*.mdl` assets and never synthesizes procedural placeholder
//! weapons.

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

use glam::{Mat4, Vec3};
use manikin_i18n::{tr, ResolvedLanguage, TrKey};
use once_cell::sync::Lazy;

use crate::diagnostics::SteamLocator;
use crate::math::DualQuaternion;
use crate::models::SmdBone;

use super::compiled_eval::{BoneMergeDiagnostics, CompiledMdlSequenceRouter};
use super::mdl_reader::{SourceBonePose, SourceMdlAnimInfo, SourceMdlArchive};
use super::pose_library::SourceWeaponMesh;
use super::vpk_loader::PreviewSubMesh;
use super::vpk_reader::SourceVpkReader;
use super::weapon_catalog::{LoadedWeaponPropBundle, WeaponMaterialSlot};
use super::weapon_loader::SourceWeaponMeshLoader;

/// 5 canonical L4D2 1st-person viewmodel weapons supported in the 1P viewport inspector.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(u8)]
pub enum ViewmodelWeaponKind {
    DesertEagle = 0,
    Pistols = 1,
    #[default]
    Rifle = 2,
    Medkit = 3,
    Sniper = 4,
}

impl ViewmodelWeaponKind {
    pub const ALL: [ViewmodelWeaponKind; 5] = [
        Self::DesertEagle,
        Self::Pistols,
        Self::Rifle,
        Self::Medkit,
        Self::Sniper,
    ];

    /// Localization key for this 1P weapon kind.
    #[inline]
    pub const fn tr_key(self) -> TrKey {
        match self {
            Self::DesertEagle => TrKey::VmWeaponDesertEagle,
            Self::Pistols => TrKey::VmWeaponPistols,
            Self::Rifle => TrKey::VmWeaponRifle,
            Self::Medkit => TrKey::VmWeaponMedkit,
            Self::Sniper => TrKey::VmWeaponSniper,
        }
    }

    /// Localized display label in `lang` (zero hardcoded UI strings).
    #[inline]
    pub const fn display_name(self, lang: ResolvedLanguage) -> &'static str {
        tr(lang, self.tr_key())
    }

    /// Relative Valve L4D2 viewmodel `.mdl` path inside `pak01_dir.vpk` or `left4dead2/`.
    #[inline]
    pub const fn relative_mdl_path(self) -> &'static str {
        match self {
            Self::DesertEagle => "models/v_models/v_desert_eagle.mdl",
            Self::Pistols => "models/v_models/v_pistola.mdl",
            Self::Rifle => "models/v_models/v_rifle.mdl",
            Self::Medkit => "models/v_models/v_medkit.mdl",
            Self::Sniper => "models/v_models/v_sniper_military.mdl",
        }
    }
}

/// 1st-person viewmodel animation action categories.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(u8)]
pub enum ViewmodelActionKind {
    #[default]
    Idle = 0,
    Deploy = 1,
    Reload = 2,
}

impl ViewmodelActionKind {
    pub const ALL: [ViewmodelActionKind; 3] = [Self::Idle, Self::Deploy, Self::Reload];

    /// Localization key for this 1P action kind.
    #[inline]
    pub const fn tr_key(self) -> TrKey {
        match self {
            Self::Idle => TrKey::VmActionIdle,
            Self::Deploy => TrKey::VmActionDeploy,
            Self::Reload => TrKey::VmActionReload,
        }
    }

    /// Localized display label in `lang`.
    #[inline]
    pub const fn display_name(self, lang: ResolvedLanguage) -> &'static str {
        tr(lang, self.tr_key())
    }
}

/// Authentic L4D2 1P viewmodel camera specification (`cl_viewmodelfovsurvivor 51`,
/// eye at Source origin looking along `+X` forward, `+Z` up).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct ViewmodelCameraSpec {
    pub vertical_fov_degrees: f32,
    pub near_plane: f32,
    pub far_plane: f32,
    pub source_eye_position: Vec3,
    pub source_forward: Vec3,
    pub source_up: Vec3,
}

impl ViewmodelCameraSpec {
    /// Minimum authentic L4D2 viewmodel FOV (`cl_viewmodelfovsurvivor 51`).
    pub const MIN_FOV_DEG: f32 = 51.0;
    /// Maximum user-adjustable L4D2 viewmodel FOV (`cl_viewmodelfovsurvivor 75`).
    pub const MAX_FOV_DEG: f32 = 75.0;
    /// Canonical L4D2 survivor 1P viewmodel camera (`51°` vertical FOV, near `0.5"`, far `512"`).
    pub const DEFAULT_L4D2: Self = Self {
        vertical_fov_degrees: 51.0,
        near_plane: 0.5,
        far_plane: 512.0,
        source_eye_position: Vec3::ZERO,
        source_forward: Vec3::X,
        source_up: Vec3::Z,
    };

    /// Creates a [`ViewmodelCameraSpec`] with `vertical_fov_degrees` clamped to `51.0..=75.0`.
    #[inline]
    pub fn with_fov(fov_deg: f32) -> Self {
        let clamped = if fov_deg.is_finite() {
            fov_deg.clamp(Self::MIN_FOV_DEG, Self::MAX_FOV_DEG)
        } else {
            Self::DEFAULT_L4D2.vertical_fov_degrees
        };
        Self {
            vertical_fov_degrees: clamped,
            ..Self::DEFAULT_L4D2
        }
    }

    /// Converts the Source Engine 4:3 horizontal viewmodel FOV (`cl_viewmodelfovsurvivor`,
    /// stored in `vertical_fov_degrees` for legacy field compatibility) into the true vertical
    /// FOV in degrees using Source's official Hor+ formula:
    ///
    /// `vfov = 2 * atan(0.75 * tan(fov_4_3 / 2))`
    ///
    /// Examples: `51° -> 39.367°`, `75° -> 59.840°`.
    #[inline]
    pub fn effective_vertical_fov_degrees(&self) -> f32 {
        let half_rad = self.vertical_fov_degrees.to_radians() * 0.5;
        2.0 * (0.75 * half_rad.tan()).atan().to_degrees()
    }

    /// Returns `(eye, target, up)` in Source Z-Up coordinates (`+X` forward, `+Y` left, `+Z` up).
    #[inline]
    pub fn to_source_camera_basis(self) -> (Vec3, Vec3, Vec3) {
        (
            self.source_eye_position,
            self.source_eye_position + self.source_forward,
            self.source_up,
        )
    }
}

impl Default for ViewmodelCameraSpec {
    fn default() -> Self {
        Self::DEFAULT_L4D2
    }
}

/// Complete evaluated 1st-person viewmodel frame: skinned `v_arms` bone matrices, held weapon
/// mesh & world transform, and `51°` L4D2 camera specification.
#[derive(Debug, Clone)]
pub struct EvaluatedViewmodelPreview {
    pub weapon_kind: ViewmodelWeaponKind,
    pub action_kind: ViewmodelActionKind,
    pub time_seconds: f32,
    pub camera_spec: ViewmodelCameraSpec,
    pub arms_bone_world_matrices: Vec<Mat4>,
    pub arms_bone_skin_matrices: Vec<Mat4>,
    pub arms_bone_skin_dual_quaternions: Vec<DualQuaternion>,
    pub weapon_mesh: Option<SourceWeaponMesh>,
    pub weapon_sub_meshes: Vec<PreviewSubMesh>,
    pub weapon_material_slots: Vec<WeaponMaterialSlot>,
    pub weapon_world_transform: Mat4,
    pub bonemerge_diagnostics: BoneMergeDiagnostics,
}

/// Outcome of evaluating a 1st-person L4D2 viewmodel preview.
#[derive(Debug, Clone)]
pub enum ViewmodelEvaluationResult {
    /// Successfully evaluated `$BoneMerge` `v_arms` skinning and real L4D2 `v_*.mdl` geometry.
    Ready(Box<EvaluatedViewmodelPreview>),
    /// Local Left 4 Dead 2 `pak01_dir.vpk` / `v_*.mdl` assets were not found or incomplete.
    MissingLocalL4d2Assets,
}

impl ViewmodelEvaluationResult {
    /// Converts `Ready(preview)` into `Some(preview)`, or `None` when local L4D2 assets are missing.
    #[inline]
    pub fn into_ready(self) -> Option<EvaluatedViewmodelPreview> {
        match self {
            Self::Ready(eval) => Some(*eval),
            Self::MissingLocalL4d2Assets => None,
        }
    }

    /// Returns `true` when evaluation could not proceed due to missing local L4D2 assets.
    #[inline]
    pub fn is_missing_local_l4d2_assets(&self) -> bool {
        matches!(self, Self::MissingLocalL4d2Assets)
    }
}

#[derive(Clone)]
struct CachedViewmodelAsset {
    archive: Arc<SourceMdlArchive>,
    mesh: Option<SourceWeaponMesh>,
    sub_meshes: Vec<PreviewSubMesh>,
    material_slots: Vec<WeaponMaterialSlot>,
}

static ASSET_CACHE: Lazy<Mutex<HashMap<String, Option<CachedViewmodelAsset>>>> =
    Lazy::new(|| Mutex::new(HashMap::new()));

static AUTO_DETECTED_L4D2_ROOT: Lazy<Option<PathBuf>> = Lazy::new(|| {
    let env = SteamLocator::locate(None, None);
    env.l4d2_root_path.map(PathBuf::from).filter(|p| p.is_dir())
});

/// Evaluates authentic L4D2 1P viewmodel poses (`v_arms` `$bonemerge` skinning + held 1P weapon
/// mesh + exact `cl_viewmodelfovsurvivor 51°` camera spec) strictly from real local L4D2
/// `pak01_dir.vpk` or loose `v_*.mdl` assets.
pub struct ViewmodelPreviewEvaluator;

impl ViewmodelPreviewEvaluator {
    /// Returns the localized display label for a 1P weapon kind.
    #[inline]
    pub const fn get_display_name(
        kind: ViewmodelWeaponKind,
        lang: ResolvedLanguage,
    ) -> &'static str {
        kind.display_name(lang)
    }

    /// Returns the relative Valve `.mdl` path for `kind`.
    #[inline]
    pub const fn get_viewmodel_relative_mdl_path(kind: ViewmodelWeaponKind) -> &'static str {
        kind.relative_mdl_path()
    }

    /// Clears the cached viewmodel `.mdl` archives and meshes (useful in tests or asset reloads).
    pub fn invalidate_cache() {
        if let Ok(mut guard) = ASSET_CACHE.lock() {
            guard.clear();
        }
    }

    /// Evaluates a 1st-person viewmodel pose for `viewmodel_skeleton` (`v_arms`) at `time_seconds`.
    /// Returns [`ViewmodelEvaluationResult::MissingLocalL4d2Assets`] whenever authentic local L4D2
    /// `pak01_dir.vpk` / `v_*.mdl` assets cannot be loaded (never falls back to procedural boxes).
    pub fn evaluate(
        viewmodel_skeleton: &[SmdBone],
        weapon_kind: ViewmodelWeaponKind,
        action_kind: ViewmodelActionKind,
        time_seconds: f32,
        l4d2_dir: Option<&Path>,
    ) -> ViewmodelEvaluationResult {
        let t = if time_seconds.is_finite() {
            time_seconds.max(0.0)
        } else {
            0.0
        };

        if let Some(asset) = Self::try_load_viewmodel_asset(weapon_kind, l4d2_dir) {
            if let Some(mut eval) = Self::evaluate_with_archive(
                viewmodel_skeleton,
                &asset.archive,
                asset.mesh,
                weapon_kind,
                action_kind,
                t,
            ) {
                eval.weapon_sub_meshes = asset.sub_meshes;
                eval.weapon_material_slots = asset.material_slots;
                return ViewmodelEvaluationResult::Ready(Box::new(eval));
            }
        }

        ViewmodelEvaluationResult::MissingLocalL4d2Assets
    }

    /// Evaluates a 1st-person viewmodel pose for any loaded official or third-party
    /// [`LoadedWeaponPropBundle`] with configurable `fov_deg` (`51.0..=75.0`), preserving all
    /// [`WeaponMaterialSlot`]s, [`PreviewSubMesh`] ranges, and [`BoneMergeDiagnostics`].
    pub fn evaluate_weapon_bundle(
        viewmodel_skeleton: &[SmdBone],
        bundle: &LoadedWeaponPropBundle,
        action_kind: ViewmodelActionKind,
        time_seconds: f32,
        fov_deg: f32,
    ) -> Option<EvaluatedViewmodelPreview> {
        let t = if time_seconds.is_finite() {
            time_seconds.max(0.0)
        } else {
            0.0
        };
        let camera_spec = ViewmodelCameraSpec::with_fov(fov_deg);

        let anim = Self::resolve_action_animation(&bundle.mdl_archive, action_kind);
        let vm_pose = match anim {
            Some(a) if a.num_frames > 0 => {
                Self::evaluate_interpolated_animation(&bundle.mdl_archive, a, t)
            }
            _ => {
                if bundle.mdl_archive.bones.is_empty() {
                    return None;
                }
                bundle.mdl_archive.build_bind_pose_map()
            }
        };
        if vm_pose.is_empty() {
            return None;
        }
        if bundle.mesh.triangle_vertices.is_empty() {
            return None;
        }

        let alignment = CompiledMdlSequenceRouter::evaluate_bonemerge_alignment(
            viewmodel_skeleton,
            &bundle.mdl_archive,
            &vm_pose,
            camera_spec,
        );

        Some(EvaluatedViewmodelPreview {
            weapon_kind: ViewmodelWeaponKind::Rifle,
            action_kind,
            time_seconds: t,
            camera_spec,
            arms_bone_world_matrices: alignment.arms_bone_world_matrices,
            arms_bone_skin_matrices: alignment.arms_bone_skin_matrices,
            arms_bone_skin_dual_quaternions: alignment.arms_bone_skin_dual_quaternions,
            weapon_mesh: Some(bundle.mesh.clone()),
            weapon_sub_meshes: bundle.sub_meshes.clone(),
            weapon_material_slots: bundle.material_slots.clone(),
            weapon_world_transform: alignment.weapon_world_transform,
            bonemerge_diagnostics: alignment.diagnostics,
        })
    }

    /// Evaluates `$bonemerge` rig pairing, `ValveBiped.Camera` / `attach_camera` basis selection,
    /// weapon root transform, and `v_arms` skinning matrices directly against a parsed
    /// [`SourceMdlArchive`] (used by [`Self::evaluate`] and direct unit tests).
    pub fn evaluate_with_archive(
        viewmodel_skeleton: &[SmdBone],
        archive: &SourceMdlArchive,
        weapon_mesh: Option<SourceWeaponMesh>,
        weapon_kind: ViewmodelWeaponKind,
        action_kind: ViewmodelActionKind,
        time_seconds: f32,
    ) -> Option<EvaluatedViewmodelPreview> {
        let t = if time_seconds.is_finite() {
            time_seconds.max(0.0)
        } else {
            0.0
        };

        let anim = Self::resolve_action_animation(archive, action_kind);
        let vm_pose = match anim {
            Some(a) if a.num_frames > 0 => Self::evaluate_interpolated_animation(archive, a, t),
            _ => {
                // If an archive has bones (e.g., synthetic bind-pose rig) but no frames, fall back
                // to its bind pose if non-empty; otherwise return None to signal missing assets.
                if archive.bones.is_empty() {
                    return None;
                }
                archive.build_bind_pose_map()
            }
        };
        if vm_pose.is_empty() {
            return None;
        }

        let resolved_weapon_mesh = weapon_mesh.filter(|m| !m.triangle_vertices.is_empty())?;
        let camera_spec = ViewmodelCameraSpec::DEFAULT_L4D2;
        let alignment = CompiledMdlSequenceRouter::evaluate_bonemerge_alignment(
            viewmodel_skeleton,
            archive,
            &vm_pose,
            camera_spec,
        );

        Some(EvaluatedViewmodelPreview {
            weapon_kind,
            action_kind,
            time_seconds: t,
            camera_spec,
            arms_bone_world_matrices: alignment.arms_bone_world_matrices,
            arms_bone_skin_matrices: alignment.arms_bone_skin_matrices,
            arms_bone_skin_dual_quaternions: alignment.arms_bone_skin_dual_quaternions,
            weapon_mesh: Some(resolved_weapon_mesh),
            weapon_sub_meshes: Vec::new(),
            weapon_material_slots: Vec::new(),
            weapon_world_transform: alignment.weapon_world_transform,
            bonemerge_diagnostics: alignment.diagnostics,
        })
    }

    fn try_load_viewmodel_asset(
        kind: ViewmodelWeaponKind,
        l4d2_dir: Option<&Path>,
    ) -> Option<CachedViewmodelAsset> {
        let root = normalize_l4d2_root(l4d2_dir).or_else(|| AUTO_DETECTED_L4D2_ROOT.clone())?;
        let rel_mdl = kind.relative_mdl_path();
        let cache_key = format!(
            "{}|{}",
            root.to_string_lossy().to_ascii_lowercase(),
            rel_mdl
        );

        if let Ok(guard) = ASSET_CACHE.lock() {
            if let Some(cached) = guard.get(&cache_key) {
                return cached.clone();
            }
        }

        let loaded = (|| -> Option<CachedViewmodelAsset> {
            let mut active_root = root.clone();
            let mdl_bytes = match SourceVpkReader::try_read_asset(Some(active_root.as_path()), rel_mdl) {
                Some(bytes) => bytes,
                None => {
                    let fallback_root = AUTO_DETECTED_L4D2_ROOT.as_ref()?;
                    if fallback_root
                        .to_string_lossy()
                        .eq_ignore_ascii_case(&active_root.to_string_lossy())
                    {
                        return None;
                    }
                    active_root = fallback_root.clone();
                    SourceVpkReader::try_read_asset(Some(active_root.as_path()), rel_mdl)?
                }
            };

            let stem_rel = rel_mdl.strip_suffix(".mdl").unwrap_or(rel_mdl);
            let ani_bytes = SourceVpkReader::try_read_asset(
                Some(active_root.as_path()),
                &format!("{stem_rel}.ani"),
            )
            .filter(|b| !b.is_empty());

            let archive = SourceMdlArchive::parse(mdl_bytes.clone(), ani_bytes).ok()?;
            let (mesh, sub_meshes, material_slots) = if let (Some(vvd_bytes), Some(vtx_bytes)) = (
                SourceVpkReader::try_read_asset(
                    Some(active_root.as_path()),
                    &format!("{stem_rel}.vvd"),
                ),
                SourceVpkReader::try_read_asset(
                    Some(active_root.as_path()),
                    &format!("{stem_rel}.dx90.vtx"),
                )
                .or_else(|| {
                    SourceVpkReader::try_read_asset(
                        Some(active_root.as_path()),
                        &format!("{stem_rel}.dx80.vtx"),
                    )
                }),
            ) {
                let stem_name = Path::new(rel_mdl)
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .unwrap_or("viewmodel");
                match SourceWeaponMeshLoader::parse_asset(
                    stem_name,
                    &mdl_bytes,
                    &vvd_bytes,
                    &vtx_bytes,
                    true,
                    |rel| SourceVpkReader::try_read_asset(Some(active_root.as_path()), rel),
                ) {
                    Ok(asset) => {
                        let slots = asset
                            .materials
                            .iter()
                            .map(|pm| WeaponMaterialSlot::from_preview_material(pm, None))
                            .collect();
                        (Some(asset.mesh), asset.sub_meshes, slots)
                    }
                    Err(_) => (None, Vec::new(), Vec::new()),
                }
            } else {
                (None, Vec::new(), Vec::new())
            };

            Some(CachedViewmodelAsset {
                archive: Arc::new(archive),
                mesh,
                sub_meshes,
                material_slots,
            })
        })();

        if let Ok(mut guard) = ASSET_CACHE.lock() {
            guard.insert(cache_key, loaded.clone());
        }
        loaded
    }

    fn resolve_action_animation(
        archive: &SourceMdlArchive,
        action: ViewmodelActionKind,
    ) -> Option<&SourceMdlAnimInfo> {
        let keywords: &[&str] = match action {
            ViewmodelActionKind::Deploy => &["deploy", "draw", "raise"],
            ViewmodelActionKind::Reload => &["reload", "reload_empty", "idle"],
            ViewmodelActionKind::Idle => &["idle", "idle_raw", "idle_01"],
        };

        for &kw in keywords {
            let seq = archive
                .sequences
                .iter()
                .find(|s| s.label.eq_ignore_ascii_case(kw))
                .or_else(|| {
                    archive.sequences.iter().find(|s| {
                        let lower = s.label.to_ascii_lowercase();
                        lower.contains(kw) && !lower.contains("layer") && !s.is_delta()
                    })
                });
            if let Some(seq) = seq {
                if let Some(&idx) = seq.anim_indices.first() {
                    if idx >= 0 {
                        if let Some(anim) = archive.animations.get(idx as usize) {
                            return Some(anim);
                        }
                    }
                }
            }
        }

        archive.animations.iter().find(|a| a.num_frames > 0)
    }

    fn evaluate_interpolated_animation(
        archive: &SourceMdlArchive,
        anim: &SourceMdlAnimInfo,
        time_seconds: f32,
    ) -> HashMap<String, SourceBonePose> {
        if anim.num_frames <= 1 {
            return archive.evaluate_animation_pose(anim, 0);
        }

        let fps = if anim.fps > 1.0 { anim.fps } else { 30.0 };
        let span = (anim.num_frames - 1).max(1) as f32;
        let raw_frame = (time_seconds * fps) % span;
        let f0 = raw_frame.floor() as i32;
        let f1 = (f0 + 1) % anim.num_frames;
        let alpha = raw_frame - f0 as f32;

        let p0 = archive.evaluate_animation_pose(anim, f0);
        if alpha <= 1e-4 || f0 == f1 {
            return p0;
        }

        let p1 = archive.evaluate_animation_pose(anim, f1);
        SourceMdlArchive::interpolate_poses(&p0, &p1, alpha)
    }
}

fn normalize_l4d2_root(dir: Option<&Path>) -> Option<PathBuf> {
    let dir = dir?;
    if dir.as_os_str().is_empty() {
        return None;
    }
    let mut cur = dir.to_path_buf();
    if cur
        .file_name()
        .and_then(|s| s.to_str())
        .is_some_and(|s| s.eq_ignore_ascii_case("models"))
    {
        if let Some(p) = cur.parent() {
            cur = p.to_path_buf();
        }
    }
    if cur
        .file_name()
        .and_then(|s| s.to_str())
        .is_some_and(|s| s.eq_ignore_ascii_case("left4dead2"))
    {
        if let Some(p) = cur.parent() {
            cur = p.to_path_buf();
        }
    }
    Some(cur)
}

#[cfg(test)]
mod tests {
    use super::*;
    use glam::Quat;
    use crate::models::{SmdSkeletonParser, SurvivorId};
    use crate::source_engine::{SourceMdlBone, StudioProcType};

    fn make_mdl_bone(id: i32, name: &str, parent_id: i32, pos: Vec3, rot: Quat) -> SourceMdlBone {
        SourceMdlBone {
            id,
            name: name.to_owned(),
            parent_id,
            local_position: pos,
            local_quaternion: rot,
            local_euler: Vec3::ZERO,
            pos_scale: Vec3::ONE,
            rot_scale: Vec3::ONE,
            pose_to_bone: [1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0],
            q_alignment: Quat::IDENTITY,
            flags: 0,
            proc_type: StudioProcType::NONE,
            quat_interp: None,
            axis_interp: None,
            jiggle_bone: None,
        }
    }

    #[test]
    fn camera_spec_matches_l4d2_51_degree_fov_and_all_five_weapons_localize() {
        let cam = ViewmodelCameraSpec::DEFAULT_L4D2;
        assert!((cam.vertical_fov_degrees - 51.0).abs() < 1e-5);
        assert!(
            (cam.effective_vertical_fov_degrees() - 39.367474).abs() < 0.02,
            "51° Hor+ 4:3 FOV must convert to ~39.37° vertical FOV, got {}",
            cam.effective_vertical_fov_degrees()
        );
        let cam_75 = ViewmodelCameraSpec::with_fov(75.0);
        assert!(
            (cam_75.effective_vertical_fov_degrees() - 59.840443).abs() < 0.02,
            "75° Hor+ 4:3 FOV must convert to ~59.84° vertical FOV, got {}",
            cam_75.effective_vertical_fov_degrees()
        );
        let (eye, target, up) = cam.to_source_camera_basis();
        assert_eq!(eye, Vec3::ZERO);
        assert_eq!(target, Vec3::X);
        assert_eq!(up, Vec3::Z);

        for kind in ViewmodelWeaponKind::ALL {
            assert!(kind.relative_mdl_path().starts_with("models/v_models/v_"));
            assert!(kind.relative_mdl_path().ends_with(".mdl"));
            for lang in ResolvedLanguage::ALL {
                assert!(!kind.display_name(lang).trim().is_empty());
            }
            let en = kind.display_name(ResolvedLanguage::En);
            assert!(en.chars().all(|c| (c as u32) < 0x3000));
        }

        for action in ViewmodelActionKind::ALL {
            for lang in ResolvedLanguage::ALL {
                assert!(!action.display_name(lang).trim().is_empty());
            }
        }
    }

    #[test]
    fn bonemerge_rig_pairing_and_camera_basis_selection_work_with_archive() {
        // Load real embedded Zoey 1P v_arms skeleton
        let vm_bones =
            SmdSkeletonParser::parse(crate::embedded::viewmodel_skeleton_smd(SurvivorId::Zoey));
        assert!(!vm_bones.is_empty());

        // Construct a synthetic v_rifle archive in native Source camera basis (+X forward, +Y left, +Z up)
        let mut mdl = vec![0u8; 408];
        mdl[0..4].copy_from_slice(b"IDST");
        mdl[4..8].copy_from_slice(&48i32.to_le_bytes());
        let mdl_len = mdl.len() as i32;
        mdl[76..80].copy_from_slice(&mdl_len.to_le_bytes());
        let mut archive = SourceMdlArchive::parse(mdl, None).unwrap();
        archive.bones = vec![
            make_mdl_bone(0, "ValveBiped.Camera", -1, Vec3::new(0.0, 0.0, 64.0), Quat::IDENTITY),
            make_mdl_bone(1, "ValveBiped.Bip01_R_Hand", 0, Vec3::new(14.0, -5.0, -5.0), Quat::IDENTITY),
            make_mdl_bone(2, "ValveBiped.Bip01_L_Hand", 0, Vec3::new(18.0, 4.0, -4.0), Quat::IDENTITY),
            make_mdl_bone(3, "ValveBiped.weapon_bone", 1, Vec3::new(2.0, 0.0, 1.0), Quat::IDENTITY),
        ];

        let fake_real_weapon_mesh = SourceWeaponMesh {
            name: "v_rifle".to_owned(),
            attachment_bone_name: "ValveBiped.weapon_bone".to_owned(),
            triangle_vertices: vec![
                crate::source_engine::SourceWeaponVertex {
                    position: Vec3::new(0.0, 0.0, 0.0),
                    normal: Vec3::Z,
                    uv: glam::Vec2::ZERO,
                },
                crate::source_engine::SourceWeaponVertex {
                    position: Vec3::new(1.0, 0.0, 0.0),
                    normal: Vec3::Z,
                    uv: glam::Vec2::X,
                },
                crate::source_engine::SourceWeaponVertex {
                    position: Vec3::new(0.0, 1.0, 0.0),
                    normal: Vec3::Z,
                    uv: glam::Vec2::Y,
                },
            ],
            bounds_min: Vec3::ZERO,
            bounds_max: Vec3::new(1.0, 1.0, 0.0),
        };

        let eval = ViewmodelPreviewEvaluator::evaluate_with_archive(
            &vm_bones,
            &archive,
            Some(fake_real_weapon_mesh),
            ViewmodelWeaponKind::Rifle,
            ViewmodelActionKind::Idle,
            0.0,
        )
        .expect("evaluate_with_archive should succeed with real weapon mesh");

        assert!((eval.camera_spec.vertical_fov_degrees - 51.0).abs() < 1e-5);
        assert_eq!(eval.arms_bone_world_matrices.len(), vm_bones.len());
        assert_eq!(eval.arms_bone_skin_matrices.len(), vm_bones.len());
        assert_eq!(eval.arms_bone_skin_dual_quaternions.len(), vm_bones.len());

        // Verify $bonemerge placed R_Hand and L_Hand cleanly in front of the +X camera (Z < 0, L.y > R.y)
        let r_idx = vm_bones
            .iter()
            .position(|b| b.name.eq_ignore_ascii_case("ValveBiped.Bip01_R_Hand"))
            .unwrap();
        let l_idx = vm_bones
            .iter()
            .position(|b| b.name.eq_ignore_ascii_case("ValveBiped.Bip01_L_Hand"))
            .unwrap();
        let r_pos = eval.arms_bone_world_matrices[r_idx].w_axis.truncate();
        let l_pos = eval.arms_bone_world_matrices[l_idx].w_axis.truncate();
        assert!((r_pos - Vec3::new(14.0, -5.0, -5.0)).length() < 1e-4, "r_pos={r_pos:?}");
        assert!((l_pos - Vec3::new(18.0, 4.0, -4.0)).length() < 1e-4, "l_pos={l_pos:?}");
        let mesh = eval.weapon_mesh.as_ref().expect("real weapon mesh preserved");
        assert_eq!(mesh.name, "v_rifle");
        assert!(!mesh.name.starts_with("procedural_"));

        // Without a real weapon mesh, evaluate_with_archive must return None rather than
        // synthesizing a procedural_* placeholder box.
        assert!(
            ViewmodelPreviewEvaluator::evaluate_with_archive(
                &vm_bones,
                &archive,
                None,
                ViewmodelWeaponKind::Rifle,
                ViewmodelActionKind::Idle,
                0.0,
            )
            .is_none(),
            "evaluate_with_archive must never synthesize procedural_* placeholder meshes"
        );
    }

    #[test]
    fn evaluate_returns_missing_local_l4d2_assets_without_procedural_fallback() {
        ViewmodelPreviewEvaluator::invalidate_cache();
        let vm_bones =
            SmdSkeletonParser::parse(crate::embedded::viewmodel_skeleton_smd(SurvivorId::Zoey));
        let empty_dir = std::env::temp_dir().join(format!(
            "manikin-test-no-l4d2-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&empty_dir);
        std::fs::create_dir_all(&empty_dir).unwrap();

        for kind in ViewmodelWeaponKind::ALL {
            for action in ViewmodelActionKind::ALL {
                let result = ViewmodelPreviewEvaluator::evaluate(
                    &vm_bones,
                    kind,
                    action,
                    0.35,
                    Some(empty_dir.as_path()),
                );
                if AUTO_DETECTED_L4D2_ROOT.is_none() {
                    assert!(
                        result.is_missing_local_l4d2_assets(),
                        "expected MissingLocalL4d2Assets for {kind:?}/{action:?} when no L4D2 is present"
                    );
                } else if let ViewmodelEvaluationResult::Ready(eval) = result {
                    let mesh = eval.weapon_mesh.as_ref().expect("ready 1P must have real mesh");
                    assert!(
                        !mesh.name.starts_with("procedural_"),
                        "1P preview must never emit procedural_* placeholder mesh"
                    );
                }
            }
        }

        let _ = std::fs::remove_dir_all(&empty_dir);
    }

    #[test]
    fn evaluate_with_archive_populates_near_plane_risk_and_handles_stripped_third_party_weapon() {
        let vm_bones =
            SmdSkeletonParser::parse(crate::embedded::viewmodel_skeleton_smd(SurvivorId::Nick));
        let mut mdl = vec![0u8; 408];
        mdl[0..4].copy_from_slice(b"IDST");
        mdl[4..8].copy_from_slice(&48i32.to_le_bytes());
        let mdl_len = mdl.len() as i32;
        mdl[76..80].copy_from_slice(&mdl_len.to_le_bytes());
        let mut archive = SourceMdlArchive::parse(mdl, None).unwrap();
        // Stripped third-party weapon with only Camera, weapon_bone, and core UpperArm/Forearm/Hand
        // (zero helper bones), all safely in front of the camera near plane.
        archive.bones = vec![
            make_mdl_bone(0, "ValveBiped.Camera", -1, Vec3::ZERO, Quat::IDENTITY),
            make_mdl_bone(1, "ValveBiped.Bip01_L_UpperArm", 0, Vec3::new(6.0, 6.0, -5.0), Quat::IDENTITY),
            make_mdl_bone(2, "ValveBiped.Bip01_L_Forearm", 0, Vec3::new(12.0, 5.0, -4.5), Quat::IDENTITY),
            make_mdl_bone(3, "ValveBiped.Bip01_L_Hand", 0, Vec3::new(18.0, 4.0, -4.0), Quat::IDENTITY),
            make_mdl_bone(4, "ValveBiped.Bip01_R_UpperArm", 0, Vec3::new(6.0, -6.0, -5.0), Quat::IDENTITY),
            make_mdl_bone(5, "ValveBiped.Bip01_R_Forearm", 0, Vec3::new(11.0, -5.0, -4.5), Quat::IDENTITY),
            make_mdl_bone(6, "ValveBiped.Bip01_R_Hand", 0, Vec3::new(15.0, -4.0, -4.5), Quat::IDENTITY),
            make_mdl_bone(7, "ValveBiped.weapon_bone", 6, Vec3::new(2.0, 0.0, 1.0), Quat::IDENTITY),
        ];

        let weapon_mesh = SourceWeaponMesh {
            name: "v_workshop_rifle".to_owned(),
            attachment_bone_name: "ValveBiped.weapon_bone".to_owned(),
            triangle_vertices: vec![
                crate::source_engine::SourceWeaponVertex {
                    position: Vec3::ZERO,
                    normal: Vec3::Z,
                    uv: glam::Vec2::ZERO,
                },
                crate::source_engine::SourceWeaponVertex {
                    position: Vec3::X,
                    normal: Vec3::Z,
                    uv: glam::Vec2::X,
                },
                crate::source_engine::SourceWeaponVertex {
                    position: Vec3::Y,
                    normal: Vec3::Z,
                    uv: glam::Vec2::Y,
                },
            ],
            bounds_min: Vec3::ZERO,
            bounds_max: Vec3::new(1.0, 1.0, 0.0),
        };

        let eval = ViewmodelPreviewEvaluator::evaluate_with_archive(
            &vm_bones,
            &archive,
            Some(weapon_mesh.clone()),
            ViewmodelWeaponKind::Rifle,
            ViewmodelActionKind::Idle,
            0.0,
        )
        .expect("stripped third-party weapon must evaluate cleanly");

        assert!(eval.bonemerge_diagnostics.has_missing_helpers());
        assert!(
            eval.bonemerge_diagnostics.near_plane_risk_bones.is_empty(),
            "safe stripped third-party weapon should have zero near-plane risk bones, got {:?}",
            eval.bonemerge_diagnostics.near_plane_risk_bones
        );

        // Now move L_Forearm behind the near-plane threshold (X = 0.2 < 1.5) and confirm diagnostics catch it.
        archive.bones[2].local_position = Vec3::new(0.2, 5.0, -4.5);
        let eval_risk = ViewmodelPreviewEvaluator::evaluate_with_archive(
            &vm_bones,
            &archive,
            Some(weapon_mesh),
            ViewmodelWeaponKind::Rifle,
            ViewmodelActionKind::Idle,
            0.0,
        )
        .unwrap();
        assert!(
            eval_risk
                .bonemerge_diagnostics
                .near_plane_risk_bones
                .iter()
                .any(|b| b.eq_ignore_ascii_case("ValveBiped.Bip01_L_Forearm")),
            "evaluate_with_archive must populate near_plane_risk_bones when an arm bone approaches the near plane"
        );
    }
}
