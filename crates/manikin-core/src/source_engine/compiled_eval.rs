//! 1:1 Compiled `.mdl` / `.vvd` / `.vtx` sequence router, `$IncludeModel` chain resolver,
//! `$proportiontrick` predelta applicator, and `$BoneMerge` alignment + diagnostic evaluator.
//!
//! Unlike the pre-compilation [`BuiltinPoseLibrary`] fallback path, [`CompiledMdlSequenceRouter`]
//! evaluates compiled survivor models strictly through the compiled `.mdl`'s own sequence table
//! (`$Sequence` / `$DeclareSequence`) and `$IncludeModel` archive chain. Whenever a requested
//! sequence or activity cannot be routed (or would fall back to the index-0 root A-pose), it
//! returns a structured [`CompiledSequenceRouteError`] rather than silently synthesizing a
//! procedural clip frame.

use std::collections::{HashMap, HashSet, VecDeque};
use std::f32::consts::FRAC_PI_2;
use std::fs;
use std::path::Path;
use std::sync::Arc;

use glam::Mat4;
use thiserror::Error;

use crate::math::DualQuaternion;
use crate::models::SmdBone;

use super::animation_catalog::{
    SourceAnimationCatalog, SourceRecommendedWeapon, SurvivorAnimationLibrary,
};
use super::mdl_reader::{SourceBonePose, SourceMdlArchive, SourceMdlSequenceInfo};
use super::viewmodel_eval::ViewmodelCameraSpec;
use super::vpk_reader::SourceVpkReader;
use super::SourceEngineError;

/// Explicit preview pipeline stage distinguishing pre-compile retarget preview from 1:1
/// compiled `.mdl`/`.vvd`/`.vtx` evaluation.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum PreviewEvaluationStage {
    /// Avatar has not been compiled to `.mdl` yet; previewing retargeted intermediate meshes.
    #[default]
    UncompiledStage,
    /// Previewing compiled `.mdl` + `.vvd` + `.vtx` assets with strict sequence routing.
    CompiledMdlStage,
}

impl PreviewEvaluationStage {
    #[inline]
    pub const fn is_compiled(self) -> bool {
        matches!(self, Self::CompiledMdlStage)
    }
}

/// Structured error returned when a compiled `.mdl` fails to route a sequence or activity.
///
/// Compiled-stage evaluation MUST surface this error instead of silently falling back to
/// procedural clip synthesis.
#[derive(Debug, Clone, PartialEq, Eq, Error)]
pub enum CompiledSequenceRouteError {
    #[error("Compiled MDL archive is not loaded; cannot perform compiled-stage sequence routing.")]
    MissingCompiledArchive,

    #[error("Included model '{include_path}' referenced by '{referenced_by}' could not be resolved.")]
    MissingIncludeModel {
        include_path: String,
        referenced_by: String,
    },

    #[error(
        "Sequence or activity '{requested}' not found in compiled MDL (local={available_local_sequences}, included={available_included_sequences}, missing_includes={}).",
        missing_includes.len()
    )]
    SequenceNotFound {
        requested: String,
        available_local_sequences: usize,
        available_included_sequences: usize,
        missing_includes: Vec<String>,
    },

    #[error(
        "Sequence '{requested}' fell back to root sequence '{root_sequence_name}' (A-pose risk): {reason}"
    )]
    FellBackToRootSequence {
        requested: String,
        root_sequence_name: String,
        reason: String,
    },

    #[error("Sequence '{sequence_name}' in '{source_archive}' has no animation frames to evaluate.")]
    EmptyAnimationFrames {
        sequence_name: String,
        source_archive: String,
    },
}

/// Diagnostic metadata for a successfully routed & evaluated compiled `.mdl` sequence frame.
#[derive(Debug, Clone, PartialEq)]
pub struct CompiledSequenceRouteInfo {
    pub requested_name: String,
    pub resolved_sequence_name: String,
    pub resolved_activity_name: String,
    pub source_archive_name: String,
    pub resolved_via_include: bool,
    pub declared_in_root_mdl: bool,
    pub sequence_index: usize,
    pub frame_count: i32,
    pub fps: f32,
    pub current_frame: f32,
    pub is_delta_with_base_overlay: bool,
    pub proportion_predelta_applied: bool,
    pub recommended_weapon: SourceRecommendedWeapon,
}

/// Diagnostic report for `$BoneMerge` alignment between a survivor `v_arms` skeleton and a
/// weapon/prop `.mdl` skeleton (official or third-party Workshop).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct BoneMergeDiagnostics {
    pub total_arms_bones: usize,
    pub matched_bones: Vec<String>,
    pub missing_bones: Vec<String>,
    /// Subset of `missing_bones` that are known 1P helper/twist bones (e.g. `L_wrist_helper*`,
    /// `thumbroot`, `Driven_ulna`, `Forearm_driven`) which frequently cause near-plane stretching
    /// or black-bar artifacts on third-party Workshop weapons.
    pub missing_helper_bones: Vec<String>,
    pub coverage_ratio: f32,
    pub camera_bone_found: Option<String>,
    /// Bones whose evaluated camera-space forward coordinate (`X`) falls dangerously close to
    /// or behind the viewmodel near clip plane.
    pub near_plane_risk_bones: Vec<String>,
}

impl BoneMergeDiagnostics {
    #[inline]
    pub fn has_missing_helpers(&self) -> bool {
        !self.missing_helper_bones.is_empty()
    }

    #[inline]
    pub fn has_near_plane_risk(&self) -> bool {
        !self.near_plane_risk_bones.is_empty()
    }

    #[inline]
    pub fn is_healthy(&self) -> bool {
        self.coverage_ratio >= 0.75 && self.near_plane_risk_bones.is_empty()
    }
}

/// Result of evaluating `$BoneMerge` rig alignment between survivor `v_arms` and a weapon `.mdl`.
#[derive(Debug, Clone)]
pub struct BoneMergeAlignmentResult {
    pub arms_bone_world_matrices: Vec<Mat4>,
    pub arms_bone_skin_matrices: Vec<Mat4>,
    pub arms_bone_skin_dual_quaternions: Vec<DualQuaternion>,
    pub camera_shift: Mat4,
    pub weapon_world_transform: Mat4,
    pub diagnostics: BoneMergeDiagnostics,
}

/// 1:1 compiled `.mdl` sequence router and evaluator respecting `$Sequence`, `$DeclareSequence`,
/// `$IncludeModel` chains, and `$proportiontrick` predelta offsets.
#[derive(Debug, Clone)]
pub struct CompiledMdlSequenceRouter {
    root_archive: Arc<SourceMdlArchive>,
    included_archives: Vec<(String, Arc<SourceMdlArchive>)>,
    missing_includes: Vec<String>,
    proportion_predelta_map: HashMap<String, SourceBonePose>,
    root_sequence_name: Option<String>,
}

impl CompiledMdlSequenceRouter {
    /// Constructs a router from a parsed compiled character [`SourceMdlArchive`] and a custom
    /// `$IncludeModel` resolver closure returning `(mdl_bytes, optional_ani_bytes)` for a relative
    /// model path (e.g. `"survivors/anim_teenangst.mdl"` or `"models/survivors/anim_teenangst.mdl"`).
    pub fn from_archive_with_resolver<F>(
        root_archive: Arc<SourceMdlArchive>,
        mut resolver: F,
    ) -> Self
    where
        F: FnMut(&str) -> Option<(Vec<u8>, Option<Vec<u8>>)>,
    {
        let root_sequence_name = root_archive.sequences.first().map(|s| s.label.clone());
        let mut included_archives: Vec<(String, Arc<SourceMdlArchive>)> = Vec::new();
        let mut missing_includes: Vec<String> = Vec::new();
        let mut visited: HashSet<String> = HashSet::new();
        let mut queue: VecDeque<String> = VecDeque::new();

        if !root_archive.name.trim().is_empty() {
            visited.insert(normalize_model_rel_path(&root_archive.name).to_ascii_lowercase());
        }
        for inc in &root_archive.include_models {
            let norm = normalize_model_rel_path(inc);
            if !norm.is_empty() && visited.insert(norm.to_ascii_lowercase()) {
                queue.push_back(norm);
            }
        }

        while let Some(rel_path) = queue.pop_front() {
            let without_prefix = rel_path
                .strip_prefix("models/")
                .unwrap_or(&rel_path)
                .to_owned();
            let resolved = resolver(&rel_path).or_else(|| resolver(&without_prefix));
            let Some((mdl_bytes, ani_bytes)) = resolved else {
                missing_includes.push(rel_path);
                continue;
            };
            let Ok(parsed) = SourceMdlArchive::parse(mdl_bytes, ani_bytes) else {
                missing_includes.push(rel_path);
                continue;
            };
            let arc = Arc::new(parsed);
            for child_inc in &arc.include_models {
                let norm_child = normalize_model_rel_path(child_inc);
                if !norm_child.is_empty() && visited.insert(norm_child.to_ascii_lowercase()) {
                    queue.push_back(norm_child);
                }
            }
            included_archives.push((rel_path, arc));
        }

        let proportion_predelta_map =
            extract_proportion_predeltas(&root_archive, &included_archives);

        Self {
            root_archive,
            included_archives,
            missing_includes,
            proportion_predelta_map,
            root_sequence_name,
        }
    }

    /// Constructs a router from a parsed compiled character [`SourceMdlArchive`], resolving
    /// `$IncludeModel` dependencies first from `asset_root` (e.g. live-compile sandbox or VPK
    /// directory) and then from `l4d2_dir` (loose files or official `pak01_dir.vpk` / DLC VPKs).
    pub fn from_archive(
        root_archive: Arc<SourceMdlArchive>,
        asset_root: Option<&Path>,
        l4d2_dir: Option<&Path>,
    ) -> Self {
        Self::from_archive_with_resolver(root_archive, |rel_path| {
            read_mdl_and_ani_from_roots(rel_path, asset_root, l4d2_dir)
        })
    }

    /// Loads a compiled `.mdl` directly from disk and builds its [`CompiledMdlSequenceRouter`].
    pub fn from_compiled_mdl_files(
        mdl_path: &Path,
        asset_root: Option<&Path>,
        l4d2_dir: Option<&Path>,
    ) -> Result<Self, SourceEngineError> {
        let archive = Arc::new(SourceMdlArchive::load(mdl_path, None)?);
        let inferred_root = asset_root.or_else(|| infer_models_parent_root(mdl_path));
        Ok(Self::from_archive(archive, inferred_root, l4d2_dir))
    }

    /// Attaches or overrides the `$proportiontrick` predelta bone map (e.g. when already loaded
    /// by [`super::vpk_loader::CompiledCharacterVpkLoader`]).
    pub fn with_proportion_predeltas(
        mut self,
        predeltas: HashMap<String, SourceBonePose>,
    ) -> Self {
        if !predeltas.is_empty() {
            self.proportion_predelta_map = predeltas;
        }
        self
    }

    #[inline]
    pub fn root_archive(&self) -> &Arc<SourceMdlArchive> {
        &self.root_archive
    }

    #[inline]
    pub fn included_archives(&self) -> &[(String, Arc<SourceMdlArchive>)] {
        &self.included_archives
    }

    #[inline]
    pub fn missing_includes(&self) -> &[String] {
        &self.missing_includes
    }

    #[inline]
    pub fn proportion_predelta_map(&self) -> &HashMap<String, SourceBonePose> {
        &self.proportion_predelta_map
    }

    #[inline]
    pub fn root_sequence_name(&self) -> Option<&str> {
        self.root_sequence_name.as_deref()
    }

    /// Total number of sequences declared across all resolved `$IncludeModel` archives.
    pub fn total_included_sequence_count(&self) -> usize {
        self.included_archives
            .iter()
            .map(|(_, arc)| arc.sequences.len())
            .sum()
    }

    /// Returns the explicit bind pose of the compiled `.mdl` skeleton (with optional
    /// `$proportiontrick` predelta NOT applied, matching raw bind inspection).
    pub fn evaluate_bind_pose(&self) -> HashMap<String, SourceBonePose> {
        self.root_archive.build_bind_pose_map()
    }

    /// Routes and evaluates `sequence_or_activity` strictly through the compiled `.mdl`'s
    /// `$Sequence` / `$DeclareSequence` table and `$IncludeModel` chain.
    ///
    /// Never silently falls back to procedural clip synthesis.
    pub fn evaluate_sequence(
        &self,
        sequence_or_activity: &str,
        normalized_time: f32,
        move_yaw_deg: f32,
        body_pitch_deg: f32,
        body_yaw_deg: f32,
    ) -> Result<(HashMap<String, SourceBonePose>, CompiledSequenceRouteInfo), CompiledSequenceRouteError>
    {
        let requested = sequence_or_activity.trim();
        if requested.is_empty() {
            return Err(CompiledSequenceRouteError::SequenceNotFound {
                requested: String::new(),
                available_local_sequences: self.root_archive.sequences.len(),
                available_included_sequences: self.total_included_sequence_count(),
                missing_includes: self.missing_includes.clone(),
            });
        }

        let clamped_norm = if normalized_time.is_finite() {
            normalized_time.clamp(0.0, 1.0)
        } else {
            0.0
        };
        let pose_params = SourceAnimationCatalog::build_pose_parameter_map(
            move_yaw_deg,
            body_pitch_deg,
            body_yaw_deg,
        );

        // 1. Check root compiled MDL local sequence table (including $DeclareSequence entries).
        let local_match = find_sequence_in_archive(&self.root_archive, requested);
        let declared_in_root_mdl = local_match.is_some();

        if let Some((seq_idx, local_seq)) = local_match {
            let is_declare_stub = is_declare_sequence_stub(&self.root_archive, local_seq);
            let is_root_zero_pose = seq_idx == 0
                && !local_seq.label.eq_ignore_ascii_case(requested)
                && !local_seq.activity_name.eq_ignore_ascii_case(requested);

            if is_root_zero_pose {
                return Err(CompiledSequenceRouteError::FellBackToRootSequence {
                    requested: requested.to_owned(),
                    root_sequence_name: local_seq.label.clone(),
                    reason: "Matched index-0 root sequence only indirectly.".to_owned(),
                });
            }

            if !is_declare_stub {
                // Local sequence carries real animation frames in root_archive.
                let (mut pose, frame_count, fps, current_frame, is_delta_overlay) = self
                    .sample_archive_sequence(
                        &self.root_archive,
                        local_seq,
                        clamped_norm,
                        &pose_params,
                    )?;
                let prop_applied = self.apply_proportion_predelta(&mut pose);
                let rec_weapon =
                    infer_recommended_weapon(&local_seq.label, &local_seq.activity_name);
                return Ok((
                    pose,
                    CompiledSequenceRouteInfo {
                        requested_name: requested.to_owned(),
                        resolved_sequence_name: local_seq.label.clone(),
                        resolved_activity_name: local_seq.activity_name.clone(),
                        source_archive_name: self.root_archive.name.clone(),
                        resolved_via_include: false,
                        declared_in_root_mdl: true,
                        sequence_index: seq_idx,
                        frame_count,
                        fps,
                        current_frame,
                        is_delta_with_base_overlay: is_delta_overlay,
                        proportion_predelta_applied: prop_applied,
                        recommended_weapon: rec_weapon,
                    },
                ));
            }
            // Otherwise it is a $DeclareSequence stub -> MUST resolve in $IncludeModel chain!
        }

        // 2. Resolve through $IncludeModel chain in exact declared order.
        for (inc_path, inc_arc) in &self.included_archives {
            if let Some((inc_seq_idx, inc_seq)) = find_sequence_in_archive(inc_arc, requested) {
                if is_declare_sequence_stub(inc_arc, inc_seq) {
                    continue;
                }
                let (mut pose, frame_count, fps, current_frame, is_delta_overlay) =
                    self.sample_archive_sequence(inc_arc, inc_seq, clamped_norm, &pose_params)?;
                let prop_applied = self.apply_proportion_predelta(&mut pose);
                let rec_weapon = infer_recommended_weapon(&inc_seq.label, &inc_seq.activity_name);
                return Ok((
                    pose,
                    CompiledSequenceRouteInfo {
                        requested_name: requested.to_owned(),
                        resolved_sequence_name: inc_seq.label.clone(),
                        resolved_activity_name: inc_seq.activity_name.clone(),
                        source_archive_name: inc_path.clone(),
                        resolved_via_include: true,
                        declared_in_root_mdl,
                        sequence_index: inc_seq_idx,
                        frame_count,
                        fps,
                        current_frame,
                        is_delta_with_base_overlay: is_delta_overlay,
                        proportion_predelta_applied: prop_applied,
                        recommended_weapon: rec_weapon,
                    },
                ));
            }
        }

        // 3. Explicit diagnostic failure: if it was a $DeclareSequence stub with no backing
        //    included animation, flag it as an A-pose fallback hazard.
        if declared_in_root_mdl {
            let root_name = self
                .root_sequence_name
                .clone()
                .unwrap_or_else(|| "<root_seq_0>".to_owned());
            return Err(CompiledSequenceRouteError::FellBackToRootSequence {
                requested: requested.to_owned(),
                root_sequence_name: root_name,
                reason: format!(
                    "$DeclareSequence '{}' has no backing animation in any resolved $IncludeModel (missing includes: {}).",
                    requested,
                    if self.missing_includes.is_empty() {
                        "none".to_owned()
                    } else {
                        self.missing_includes.join(", ")
                    }
                ),
            });
        }

        Err(CompiledSequenceRouteError::SequenceNotFound {
            requested: requested.to_owned(),
            available_local_sequences: self.root_archive.sequences.len(),
            available_included_sequences: self.total_included_sequence_count(),
            missing_includes: self.missing_includes.clone(),
        })
    }

    fn sample_archive_sequence(
        &self,
        archive: &SourceMdlArchive,
        seq: &SourceMdlSequenceInfo,
        clamped_norm: f32,
        pose_params: &HashMap<String, f32>,
    ) -> Result<(HashMap<String, SourceBonePose>, i32, f32, f32, bool), CompiledSequenceRouteError>
    {
        let (frame_count, fps) = sequence_timing(archive, seq);
        if frame_count <= 0 {
            return Err(CompiledSequenceRouteError::EmptyAnimationFrames {
                sequence_name: seq.label.clone(),
                source_archive: archive.name.clone(),
            });
        }
        let current_frame = if frame_count > 1 {
            clamped_norm * (frame_count - 1) as f32
        } else {
            0.0
        };

        if seq.is_delta() {
            let mut base_pose = self.build_standing_base_pose_from_includes();
            let delta_pose = archive.evaluate_sequence_pose_blended(
                seq,
                clamped_norm,
                true,
                Some(pose_params),
                true,
            );
            SourceMdlArchive::apply_delta_overlay(&mut base_pose, &delta_pose, 1.0, None);
            return Ok((base_pose, frame_count, fps, current_frame, true));
        }

        let pose = archive.evaluate_sequence_pose_blended(
            seq,
            clamped_norm,
            true,
            Some(pose_params),
            false,
        );
        Ok((pose, frame_count, fps, current_frame, false))
    }

    fn build_standing_base_pose_from_includes(&self) -> HashMap<String, SourceBonePose> {
        let candidates = [
            "Idle_Standing_Rifle",
            "Idle_Calm_Rifle",
            "Idle_Standing_Pistol",
            "Idle_Standing_SMG",
        ];
        for cand in candidates {
            for (_, arc) in &self.included_archives {
                if let Some((_, seq)) = find_sequence_in_archive(arc, cand) {
                    if !is_declare_sequence_stub(arc, seq) && !seq.is_delta() {
                        return arc.evaluate_sequence_pose_blended(seq, 0.0, true, None, false);
                    }
                }
            }
        }
        self.root_archive.build_bind_pose_map()
    }

    fn apply_proportion_predelta(&self, pose: &mut HashMap<String, SourceBonePose>) -> bool {
        if self.proportion_predelta_map.is_empty() {
            return false;
        }
        SourceMdlArchive::apply_delta_overlay(pose, &self.proportion_predelta_map, 1.0, None);
        true
    }

    /// Inspects `$BoneMerge` bone coverage between a survivor `v_arms` skeleton and a weapon/prop
    /// [`SourceMdlArchive`] without requiring an animated frame.
    pub fn inspect_bonemerge_coverage(
        arms_skeleton: &[SmdBone],
        weapon_archive: &SourceMdlArchive,
    ) -> BoneMergeDiagnostics {
        let weapon_bone_names: HashSet<String> = weapon_archive
            .bones
            .iter()
            .map(|b| b.name.to_ascii_lowercase())
            .collect();

        let camera_bone_found = weapon_archive
            .bones
            .iter()
            .find(|b| {
                b.name.eq_ignore_ascii_case("ValveBiped.Camera")
                    || b.name.eq_ignore_ascii_case("ValveBiped.attach_camera")
            })
            .map(|b| b.name.clone());

        let mut matched_bones = Vec::new();
        let mut missing_bones = Vec::new();
        let mut missing_helper_bones = Vec::new();

        for bone in arms_skeleton {
            let lower = bone.name.to_ascii_lowercase();
            if weapon_bone_names.contains(&lower) {
                matched_bones.push(bone.name.clone());
            } else {
                missing_bones.push(bone.name.clone());
                if is_viewmodel_helper_bone_name(&lower) {
                    missing_helper_bones.push(bone.name.clone());
                }
            }
        }

        let total = arms_skeleton.len();
        let coverage_ratio = if total > 0 {
            matched_bones.len() as f32 / total as f32
        } else {
            1.0
        };

        BoneMergeDiagnostics {
            total_arms_bones: total,
            matched_bones,
            missing_bones,
            missing_helper_bones,
            coverage_ratio,
            camera_bone_found,
            near_plane_risk_bones: Vec::new(),
        }
    }

    /// Evaluates exact `$BoneMerge` bone alignment transforms for a survivor `v_arms` skeleton
    /// against a weapon/prop [`SourceMdlArchive`] at `weapon_pose`, producing skin matrices,
    /// dual quaternions, weapon root transform, and full [`BoneMergeDiagnostics`] (including
    /// missing helper bones and near-plane clipping risks).
    pub fn evaluate_bonemerge_alignment(
        arms_skeleton: &[SmdBone],
        weapon_archive: &SourceMdlArchive,
        weapon_pose: &HashMap<String, SourceBonePose>,
        camera_spec: ViewmodelCameraSpec,
    ) -> BoneMergeAlignmentResult {
        let mut diagnostics = Self::inspect_bonemerge_coverage(arms_skeleton, weapon_archive);
        let vm_bone_world_by_name = evaluate_archive_world_matrices(weapon_archive, weapon_pose);

        let rz90_rx90 = Mat4::from_rotation_z(FRAC_PI_2) * Mat4::from_rotation_x(FRAC_PI_2);
        let mut camera_shift = Mat4::IDENTITY;

        if let Some(&cam_world) = vm_bone_world_by_name.get("valvebiped.camera") {
            if let Some(inv_cam) = invert_mat4_checked(cam_world) {
                camera_shift = select_best_camera_basis(
                    inv_cam,
                    rz90_rx90,
                    &vm_bone_world_by_name,
                    None,
                );
            }
        } else if let Some(&attach_cam_world) =
            vm_bone_world_by_name.get("valvebiped.attach_camera")
        {
            if let Some(inv_attach_cam) = invert_mat4_checked(attach_cam_world) {
                let attach_basis =
                    rz90_rx90 * Mat4::from_rotation_y(-FRAC_PI_2) * inv_attach_cam;
                camera_shift = select_best_camera_basis(
                    inv_attach_cam,
                    rz90_rx90,
                    &vm_bone_world_by_name,
                    Some(attach_basis),
                );
            }
        }

        let bone_count = arms_skeleton.len();
        let world_mats = resolve_bonemerge_bone_world_matrices(
            arms_skeleton,
            &vm_bone_world_by_name,
            camera_shift,
        );
        let mut skin_mats = vec![Mat4::IDENTITY; bone_count];
        let mut skin_dqs = vec![DualQuaternion::IDENTITY; bone_count];
        let near_threshold = camera_spec.near_plane + 1.0;

        for (i, b) in arms_skeleton.iter().enumerate() {
            let lower = b.name.to_ascii_lowercase();
            let inv_bind = invert_mat4_checked(b.world_matrix).unwrap_or(Mat4::IDENTITY);
            skin_mats[i] = world_mats[i] * inv_bind;
            skin_dqs[i] = DualQuaternion::from_rigid_matrix(skin_mats[i]);

            // Check camera-space forward distance (+X) for near-plane clipping risk on arm/hand bones.
            if lower.contains("forearm")
                || lower.contains("hand")
                || lower.contains("wrist")
                || lower.contains("ulna")
                || lower.contains("upperarm")
            {
                let cam_pos = world_mats[i].w_axis.truncate();
                if cam_pos.x.is_finite() && cam_pos.x < near_threshold {
                    diagnostics.near_plane_risk_bones.push(b.name.clone());
                }
            }
        }

        // Resolve weapon root transform.
        let mut weapon_world = camera_shift;
        let root_bone = weapon_archive
            .bones
            .iter()
            .find(|b| b.name.eq_ignore_ascii_case("ValveBiped.weapon_bone"))
            .or_else(|| {
                weapon_archive
                    .bones
                    .iter()
                    .find(|b| b.name.to_ascii_lowercase().contains("weapon_bone"))
            })
            .or_else(|| {
                weapon_archive
                    .bones
                    .iter()
                    .find(|b| b.name.to_ascii_lowercase().contains("weapon"))
            })
            .or_else(|| {
                weapon_archive
                    .bones
                    .iter()
                    .find(|b| b.name.to_ascii_lowercase().contains("gun"))
            })
            .or_else(|| {
                weapon_archive
                    .bones
                    .iter()
                    .find(|b| b.name.to_ascii_lowercase().contains("root"))
            })
            .or_else(|| weapon_archive.bones.iter().find(|b| b.parent_id < 0));

        if let Some(rb) = root_bone {
            if let Some(&rw) = vm_bone_world_by_name.get(&rb.name.to_ascii_lowercase()) {
                let bind_root = compute_archive_bind_world(weapon_archive, rb.id);
                if let Some(inv_bind_root) = invert_mat4_checked(bind_root) {
                    weapon_world = camera_shift * rw * inv_bind_root;
                }
            }
        }

        BoneMergeAlignmentResult {
            arms_bone_world_matrices: world_mats,
            arms_bone_skin_matrices: skin_mats,
            arms_bone_skin_dual_quaternions: skin_dqs,
            camera_shift,
            weapon_world_transform: weapon_world,
            diagnostics,
        }
    }

    /// Builds a [`SurvivorAnimationLibrary`] reflecting the compiled `.mdl` and its resolved
    /// `$IncludeModel` chain so UI sequence browsers stay 1:1 aligned with the compiled asset.
    pub fn build_animation_library(
        &self,
        survivor_set: &str,
        asset_root: Option<&Path>,
    ) -> SurvivorAnimationLibrary {
        if let Some(root) = asset_root {
            if !self.root_archive.name.trim().is_empty() {
                let lib =
                    SourceAnimationCatalog::load_library_from_mdl(&self.root_archive.name, root);
                if !lib.is_empty() {
                    return lib;
                }
            }
        }
        SourceAnimationCatalog::get_library(survivor_set, asset_root).as_ref().clone()
    }
}

/// Resolves camera-space world matrices for every bone in `arms_skeleton` under `$BoneMerge`
/// against a weapon/prop skeleton's evaluated world matrices (`vm_bone_world_by_name`).
///
/// - Maps parent relationships by `bone.id` (robust against non-contiguous or out-of-order IDs).
/// - Uses topological memoized DFS to propagate the exact relative bind offset
///   `inv(parent_bind) * bone_bind` down any aligned parent chain, guaranteeing rigid skinning
///   continuity when intermediate or child bones are absent from third-party weapons.
/// - Safely anchors orphan or unanchored helper bones (e.g., `wrist_helper*`, `hlp_ulna*`,
///   `Driven_ulna`, `Forearm_driven`, `thumbroot`) onto their side-matched core `Hand` or
///   `Forearm` bone instead of dropping back to a static root matrix near the camera plane.
pub fn resolve_bonemerge_bone_world_matrices(
    arms_skeleton: &[SmdBone],
    vm_bone_world_by_name: &HashMap<String, Mat4>,
    camera_shift: Mat4,
) -> Vec<Mat4> {
    let bone_count = arms_skeleton.len();
    if bone_count == 0 {
        return Vec::new();
    }

    let mut id_to_idx: HashMap<i32, usize> = HashMap::with_capacity(bone_count);
    let mut name_to_idx: HashMap<String, usize> = HashMap::with_capacity(bone_count);
    for (idx, b) in arms_skeleton.iter().enumerate() {
        id_to_idx.entry(b.id).or_insert(idx);
        name_to_idx
            .entry(b.name.to_ascii_lowercase())
            .or_insert(idx);
    }

    let mut resolved: Vec<Option<(Mat4, bool)>> = vec![None; bone_count];
    let mut visiting: Vec<bool> = vec![false; bone_count];

    fn relative_bind_transform(parent: &SmdBone, child: &SmdBone) -> Mat4 {
        if let Some(inv_parent_bind) = invert_mat4_checked(parent.world_matrix) {
            if child.world_matrix.determinant().abs() > 1e-10 && child.world_matrix.is_finite() {
                let rel = inv_parent_bind * child.world_matrix;
                if rel.is_finite() {
                    return rel;
                }
            }
        }
        child.local_matrix
    }

    fn helper_fallback_candidates(lower: &str) -> &'static [&'static str] {
        let is_left =
            lower.contains("_l_") || lower.starts_with("l_") || lower.ends_with("_l");
        let is_right =
            lower.contains("_r_") || lower.starts_with("r_") || lower.ends_with("_r");
        let prefer_hand = lower.contains("wrist")
            || lower.contains("thumb")
            || lower.contains("hand")
            || lower.contains("finger");

        match (is_left, is_right, prefer_hand) {
            (true, false, true) => &[
                "valvebiped.bip01_l_hand",
                "valvebiped.bip01_l_forearm",
                "valvebiped.bip01_l_upperarm",
            ],
            (true, false, false) => &[
                "valvebiped.bip01_l_forearm",
                "valvebiped.bip01_l_hand",
                "valvebiped.bip01_l_upperarm",
            ],
            (false, true, true) => &[
                "valvebiped.bip01_r_hand",
                "valvebiped.bip01_r_forearm",
                "valvebiped.bip01_r_upperarm",
            ],
            (false, true, false) => &[
                "valvebiped.bip01_r_forearm",
                "valvebiped.bip01_r_hand",
                "valvebiped.bip01_r_upperarm",
            ],
            (_, _, true) => &[
                "valvebiped.bip01_l_hand",
                "valvebiped.bip01_r_hand",
                "valvebiped.bip01_l_forearm",
                "valvebiped.bip01_r_forearm",
            ],
            (_, _, false) => &[
                "valvebiped.bip01_l_forearm",
                "valvebiped.bip01_r_forearm",
                "valvebiped.bip01_l_hand",
                "valvebiped.bip01_r_hand",
            ],
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn dfs_resolve(
        idx: usize,
        arms_skeleton: &[SmdBone],
        id_to_idx: &HashMap<i32, usize>,
        name_to_idx: &HashMap<String, usize>,
        vm_bone_world_by_name: &HashMap<String, Mat4>,
        camera_shift: Mat4,
        resolved: &mut [Option<(Mat4, bool)>],
        visiting: &mut [bool],
    ) -> (Mat4, bool) {
        if let Some(entry) = resolved[idx] {
            return entry;
        }

        let b = &arms_skeleton[idx];
        let lower = b.name.to_ascii_lowercase();

        // 1. Direct $BoneMerge match in weapon archive.
        if let Some(&matched_world) = vm_bone_world_by_name.get(&lower) {
            let out = (camera_shift * matched_world, true);
            resolved[idx] = Some(out);
            return out;
        }

        // 2. Propagate along aligned parent chain via inv(parent_bind) * bone_bind.
        visiting[idx] = true;
        let parent_result = if b.parent_id >= 0 {
            id_to_idx
                .get(&b.parent_id)
                .copied()
                .filter(|&p_idx| p_idx != idx && !visiting[p_idx])
                .map(|p_idx| {
                    let (p_world, p_anchored) = dfs_resolve(
                        p_idx,
                        arms_skeleton,
                        id_to_idx,
                        name_to_idx,
                        vm_bone_world_by_name,
                        camera_shift,
                        resolved,
                        visiting,
                    );
                    let rel = relative_bind_transform(&arms_skeleton[p_idx], b);
                    (p_world * rel, p_anchored)
                })
        } else {
            None
        };
        visiting[idx] = false;

        if let Some((world_m, true)) = parent_result {
            let out = (world_m, true);
            resolved[idx] = Some(out);
            return out;
        }

        // 3. Orphan / unanchored bone fallback: anchor onto side-matched core Hand/Forearm
        //    rather than dropping to a static root matrix near the camera near plane.
        for &cand in helper_fallback_candidates(&lower) {
            if let Some(&cand_idx) = name_to_idx.get(cand) {
                if cand_idx != idx && !visiting[cand_idx] {
                    if let Some(&matched_cand) = vm_bone_world_by_name.get(cand) {
                        let anchor_world = camera_shift * matched_cand;
                        let rel = relative_bind_transform(&arms_skeleton[cand_idx], b);
                        let out = (anchor_world * rel, true);
                        resolved[idx] = Some(out);
                        return out;
                    }
                }
            } else if let Some(&matched_cand) = vm_bone_world_by_name.get(cand) {
                let out = (camera_shift * matched_cand, true);
                resolved[idx] = Some(out);
                return out;
            }
        }

        // 4. Last resort when weapon archive contains no matching core arm bones at all.
        let fallback = match parent_result {
            Some((world_m, false)) => (world_m, false),
            _ => (camera_shift * b.local_matrix, false),
        };
        resolved[idx] = Some(fallback);
        fallback
    }

    let mut world_mats = Vec::with_capacity(bone_count);
    for idx in 0..bone_count {
        let (m, _) = dfs_resolve(
            idx,
            arms_skeleton,
            &id_to_idx,
            &name_to_idx,
            vm_bone_world_by_name,
            camera_shift,
            &mut resolved,
            &mut visiting,
        );
        world_mats.push(m);
    }
    world_mats
}

/// Returns `true` for known 1P `v_arms` helper/twist bones that third-party Workshop weapons
/// often omit or rename.
pub fn is_viewmodel_helper_bone_name(lower_name: &str) -> bool {
    lower_name.contains("helper")
        || lower_name.contains("hlp_")
        || lower_name.contains("driven")
        || lower_name.contains("ulna")
        || lower_name.contains("thumbroot")
        || lower_name.contains("twist")
        || lower_name.contains("wrist_helper")
}

fn find_sequence_in_archive<'a>(
    archive: &'a SourceMdlArchive,
    requested: &str,
) -> Option<(usize, &'a SourceMdlSequenceInfo)> {
    // 1. Exact sequence label match
    if let Some((idx, seq)) = archive
        .sequences
        .iter()
        .enumerate()
        .find(|(_, s)| s.label.eq_ignore_ascii_case(requested))
    {
        return Some((idx, seq));
    }
    // 2. Exact activity name match
    if let Some((idx, seq)) = archive
        .sequences
        .iter()
        .enumerate()
        .find(|(_, s)| !s.activity_name.is_empty() && s.activity_name.eq_ignore_ascii_case(requested))
    {
        return Some((idx, seq));
    }
    None
}

fn is_declare_sequence_stub(archive: &SourceMdlArchive, seq: &SourceMdlSequenceInfo) -> bool {
    if seq.anim_indices.is_empty() {
        return true;
    }
    let mut has_real_anim = false;
    for &idx in &seq.anim_indices {
        if idx < 0 {
            continue;
        }
        if let Some(anim) = archive.animations.get(idx as usize) {
            if anim.num_frames > 0 && (anim.anim_index != 0 || anim.anim_block > 0 || anim.num_frames > 1) {
                has_real_anim = true;
                break;
            }
        }
    }
    !has_real_anim
}

fn sequence_timing(archive: &SourceMdlArchive, seq: &SourceMdlSequenceInfo) -> (i32, f32) {
    let mut best_frames = 0i32;
    let mut best_fps = 30.0f32;
    for &idx in &seq.anim_indices {
        if idx < 0 {
            continue;
        }
        if let Some(anim) = archive.animations.get(idx as usize) {
            if anim.num_frames > best_frames {
                best_frames = anim.num_frames;
                best_fps = if anim.fps > 0.1 { anim.fps } else { 30.0 };
            }
        }
    }
    (best_frames, best_fps)
}

fn extract_proportion_predeltas(
    root: &SourceMdlArchive,
    included: &[(String, Arc<SourceMdlArchive>)],
) -> HashMap<String, SourceBonePose> {
    let try_extract = |arc: &SourceMdlArchive| -> Option<HashMap<String, SourceBonePose>> {
        let seq = arc.sequences.iter().find(|s| {
            let l = s.label.to_ascii_lowercase();
            (l.contains("proportion") || l == "a_proportions") && (s.is_delta() || s.is_autoplay())
        })?;
        let pose = arc.evaluate_sequence_pose_blended(seq, 0.0, false, None, true);
        if pose.is_empty() {
            None
        } else {
            Some(pose)
        }
    };

    if let Some(map) = try_extract(root) {
        return map;
    }
    for (path, arc) in included {
        if path.to_ascii_lowercase().contains("prop") {
            if let Some(map) = try_extract(arc) {
                return map;
            }
        }
    }
    for (_, arc) in included {
        if let Some(map) = try_extract(arc) {
            return map;
        }
    }
    HashMap::new()
}

fn read_mdl_and_ani_from_roots(
    rel_path: &str,
    asset_root: Option<&Path>,
    l4d2_dir: Option<&Path>,
) -> Option<(Vec<u8>, Option<Vec<u8>>)> {
    let norm = normalize_model_rel_path(rel_path);
    let ani_rel = if norm.to_ascii_lowercase().ends_with(".mdl") {
        format!("{}.ani", &norm[..norm.len() - 4])
    } else {
        format!("{norm}.ani")
    };

    for root_opt in [asset_root, l4d2_dir] {
        let Some(root) = root_opt else {
            continue;
        };
        if let Some(mdl) = SourceVpkReader::try_read_asset(Some(root), &norm) {
            let ani = SourceVpkReader::try_read_asset(Some(root), &ani_rel);
            return Some((mdl, ani));
        }
        let direct = root.join(&norm);
        if direct.is_file() {
            if let Ok(mdl) = fs::read(&direct) {
                let ani_file = direct.with_extension("ani");
                let ani = if ani_file.is_file() {
                    fs::read(&ani_file).ok()
                } else {
                    None
                };
                return Some((mdl, ani));
            }
        }
    }
    None
}

fn infer_models_parent_root(mdl_path: &Path) -> Option<&Path> {
    let mut cur = mdl_path.parent()?;
    loop {
        if cur
            .file_name()
            .and_then(|n| n.to_str())
            .is_some_and(|n| n.eq_ignore_ascii_case("models"))
        {
            return cur.parent();
        }
        cur = match cur.parent() {
            Some(p) => p,
            None => return mdl_path.parent(),
        };
    }
}

fn normalize_model_rel_path(raw: &str) -> String {
    let clean = raw
        .trim()
        .replace('\\', "/")
        .trim_start_matches('/')
        .to_owned();
    if clean.is_empty() {
        return clean;
    }
    let with_prefix = if clean.len() >= 7 && clean[..7].eq_ignore_ascii_case("models/") {
        clean
    } else {
        format!("models/{clean}")
    };
    if with_prefix.to_ascii_lowercase().ends_with(".mdl") {
        with_prefix
    } else {
        format!("{with_prefix}.mdl")
    }
}

fn infer_recommended_weapon(seq_label: &str, activity: &str) -> SourceRecommendedWeapon {
    let combined = format!(
        "{} {}",
        seq_label.to_ascii_lowercase(),
        activity.to_ascii_lowercase()
    );
    if combined.contains("medkit")
        || combined.contains("firstaid")
        || combined.contains("heal_")
        || combined.contains("pills")
        || combined.contains("adrenaline")
        || combined.contains("defib")
        || combined.contains("cola")
        || combined.contains("ammopack")
    {
        SourceRecommendedWeapon::Medkit
    } else if combined.contains("melee")
        || combined.contains("axe")
        || combined.contains("katana")
        || combined.contains("frying")
        || combined.contains("bat")
        || combined.contains("chainsaw")
        || combined.contains("guitar")
    {
        SourceRecommendedWeapon::Axe
    } else if combined.contains("shotgun") || combined.contains("pump") || combined.contains("autoshotgun") {
        SourceRecommendedWeapon::Shotgun
    } else if combined.contains("pistol") || combined.contains("elites") || combined.contains("magnum") {
        SourceRecommendedWeapon::Pistol
    } else if combined.contains("rifle")
        || combined.contains("smg")
        || combined.contains("sniper")
        || combined.contains("grenade_launcher")
        || combined.contains("m60")
    {
        SourceRecommendedWeapon::Rifle
    } else {
        SourceRecommendedWeapon::None
    }
}

fn evaluate_archive_world_matrices(
    archive: &SourceMdlArchive,
    pose: &HashMap<String, SourceBonePose>,
) -> HashMap<String, Mat4> {
    let mut pose_ci: HashMap<String, SourceBonePose> = HashMap::with_capacity(pose.len());
    for (k, &v) in pose {
        pose_ci.insert(k.to_ascii_lowercase(), v);
    }

    let n = archive.bones.len();
    let mut worlds = vec![Mat4::IDENTITY; n];
    let mut by_name = HashMap::with_capacity(n);

    for (i, bone) in archive.bones.iter().enumerate() {
        let lower = bone.name.to_ascii_lowercase();
        let (pos, rot) = if let Some(bp) = pose_ci.get(&lower) {
            let q = if bp.local_rotation.length_squared() > 1e-8 && bp.local_rotation.is_finite() {
                bp.local_rotation.normalize()
            } else {
                glam::Quat::IDENTITY
            };
            (bp.local_position, q)
        } else {
            let q = if bone.local_quaternion.length_squared() > 1e-8
                && bone.local_quaternion.is_finite()
            {
                bone.local_quaternion.normalize()
            } else {
                glam::Quat::IDENTITY
            };
            (bone.local_position, q)
        };
        let local = Mat4::from_rotation_translation(rot, pos);
        worlds[i] = if bone.parent_id >= 0 && (bone.parent_id as usize) < i {
            worlds[bone.parent_id as usize] * local
        } else {
            local
        };
        by_name.insert(lower, worlds[i]);
    }
    by_name
}

fn compute_archive_bind_world(archive: &SourceMdlArchive, bone_id: i32) -> Mat4 {
    let mut chain = Vec::new();
    let mut cur = bone_id;
    let mut guard = 0;
    while cur >= 0 && (cur as usize) < archive.bones.len() && guard < 128 {
        chain.push(cur as usize);
        cur = archive.bones[cur as usize].parent_id;
        guard += 1;
    }
    chain.reverse();
    let mut world = Mat4::IDENTITY;
    for idx in chain {
        let b = &archive.bones[idx];
        let q = if b.local_quaternion.length_squared() > 1e-8 && b.local_quaternion.is_finite() {
            b.local_quaternion.normalize()
        } else {
            glam::Quat::IDENTITY
        };
        world *= Mat4::from_rotation_translation(q, b.local_position);
    }
    world
}

fn select_best_camera_basis(
    inv_cam: Mat4,
    rz90_rx90: Mat4,
    vm_bone_world_by_name: &HashMap<String, Mat4>,
    extra_candidate: Option<Mat4>,
) -> Mat4 {
    let legacy_basis = rz90_rx90 * inv_cam;
    let (Some(&raw_r_hand), Some(&raw_l_hand)) = (
        vm_bone_world_by_name.get("valvebiped.bip01_r_hand"),
        vm_bone_world_by_name.get("valvebiped.bip01_l_hand"),
    ) else {
        return extra_candidate.unwrap_or(legacy_basis);
    };

    let mut candidates = Vec::with_capacity(3);
    if let Some(ex) = extra_candidate {
        candidates.push(ex);
    }
    candidates.push(inv_cam);
    candidates.push(legacy_basis);

    let mut best = candidates[0];
    let mut best_score = f32::NEG_INFINITY;
    for cand in candidates {
        let r_pos = (cand * raw_r_hand).w_axis.truncate();
        let l_pos = (cand * raw_l_hand).w_axis.truncate();
        let mid = (r_pos + l_pos) * 0.5;
        let mut score = mid.x * 2.0 + (l_pos.y - r_pos.y) * 1.5 - mid.z * 1.0;
        if mid.x > 4.0 && mid.z < 2.0 && r_pos.y <= l_pos.y + 1.5 {
            score += 100.0;
        }
        if score > best_score {
            best_score = score;
            best = cand;
        }
    }
    best
}

fn invert_mat4_checked(m: Mat4) -> Option<Mat4> {
    let det = m.determinant();
    if !det.is_finite() || det.abs() < 1e-10 {
        return None;
    }
    let inv = m.inverse();
    inv.is_finite().then_some(inv)
}

#[cfg(test)]
mod tests {
    use super::*;
    use glam::{Quat, Vec3};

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

    /// Builds a minimal StudioMDL v49 binary with named bones, sequences, and `$IncludeModel` entries.
    /// Each sequence tuple is `(label, activity, seq_flags, num_frames, fps)`.
    /// Using `num_frames == 1` with `anim_index == 0` and `anim_block == 0` mimics a
    /// `$DeclareSequence` stub; `num_frames > 1` produces a real multi-frame animation.
    fn build_synthetic_mdl(
        model_name: &str,
        bones: &[(&str, i32, Vec3)],
        sequences: &[(&str, &str, i32, i32, f32)],
        include_models: &[&str],
    ) -> Vec<u8> {
        let header_size = 408usize;
        let bone_size = 216usize;
        let anim_size = 100usize;
        let seq_size = 212usize;
        let inc_size = 8usize;

        let bones_off = header_size;
        let anims_off = bones_off + bones.len() * bone_size;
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

        let bone_name_offs: Vec<usize> = bones.iter().map(|(n, ..)| alloc_str(n)).collect();
        let anim_name_offs: Vec<usize> = sequences
            .iter()
            .map(|(label, ..)| alloc_str(&format!("a_{label}")))
            .collect();
        let seq_label_offs: Vec<usize> = sequences.iter().map(|(l, ..)| alloc_str(l)).collect();
        let seq_act_offs: Vec<usize> = sequences.iter().map(|(_, a, ..)| alloc_str(a)).collect();
        let inc_name_offs: Vec<usize> = include_models.iter().map(|s| alloc_str(s)).collect();

        let total_len = strings_off + strings_pool.len();
        let mut buf = vec![0u8; total_len];

        buf[0..4].copy_from_slice(b"IDST");
        write_i32_le(&mut buf, 4, 49);
        write_cstr(&mut buf, 12, model_name);
        write_i32_le(&mut buf, 76, total_len as i32);
        write_i32_le(&mut buf, 156, bones.len() as i32);
        write_i32_le(&mut buf, 160, bones_off as i32);
        write_i32_le(&mut buf, 180, sequences.len() as i32);
        write_i32_le(&mut buf, 184, anims_off as i32);
        write_i32_le(&mut buf, 188, sequences.len() as i32);
        write_i32_le(&mut buf, 192, seqs_off as i32);
        write_i32_le(&mut buf, 336, include_models.len() as i32);
        write_i32_le(&mut buf, 340, incs_off as i32);

        for (i, &(_, parent_id, pos)) in bones.iter().enumerate() {
            let bo = bones_off + i * bone_size;
            write_i32_le(&mut buf, bo, (bone_name_offs[i] - bo) as i32);
            write_i32_le(&mut buf, bo + 4, parent_id);
            write_f32_le(&mut buf, bo + 32, pos.x);
            write_f32_le(&mut buf, bo + 36, pos.y);
            write_f32_le(&mut buf, bo + 40, pos.z);
            write_f32_le(&mut buf, bo + 44, 0.0);
            write_f32_le(&mut buf, bo + 48, 0.0);
            write_f32_le(&mut buf, bo + 52, 0.0);
            write_f32_le(&mut buf, bo + 56, 1.0);
        }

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

        for (i, &name_off) in inc_name_offs.iter().enumerate() {
            let io = incs_off + i * inc_size;
            write_i32_le(&mut buf, io, 0);
            write_i32_le(&mut buf, io + 4, (name_off - io) as i32);
        }

        buf[strings_off..].copy_from_slice(&strings_pool);
        buf
    }

    fn make_smd_bone(id: i32, name: &str, parent_id: i32, pos: Vec3) -> SmdBone {
        let local_matrix = Mat4::from_translation(pos);
        SmdBone {
            id,
            name: name.to_owned(),
            parent_id,
            local_position: pos,
            local_matrix,
            world_matrix: local_matrix,
            ..Default::default()
        }
    }

    #[test]
    fn compiled_router_resolves_local_and_includemodel_sequences_with_proportion_predelta() {
        let bones = [
            ("ValveBiped.Bip01_Pelvis", -1, Vec3::new(0.0, 0.0, 38.0)),
            ("ValveBiped.Bip01_Spine", 0, Vec3::new(0.0, 0.0, 6.0)),
        ];

        // Root MDL declares a local multi-frame sequence (`Idle_Standing_Rifle`) plus two
        // `$DeclareSequence` stubs (`Run_Rifle`, `Heal_Self_Standing_06`) backed by `$IncludeModel`.
        let root_mdl = build_synthetic_mdl(
            "survivors/survivor_teenangst.mdl",
            &bones,
            &[
                ("ragdoll", "ACT_DIERAGDOLL", 0, 1, 30.0),
                ("Idle_Standing_Rifle", "ACT_IDLE_RIFLE", 1, 30, 30.0),
                ("Run_Rifle", "", 0, 1, 30.0),
                ("Heal_Self_Standing_06", "", 0, 1, 30.0),
            ],
            &["survivors/anim_teenangst.mdl"],
        );

        let include_mdl = build_synthetic_mdl(
            "survivors/anim_teenangst.mdl",
            &bones,
            &[
                ("Run_Rifle", "ACT_RUN_RIFLE", 1, 24, 30.0),
                ("Heal_Self_Standing_06", "ACT_HEAL_SELF", 0, 45, 30.0),
            ],
            &[],
        );

        let root_arc = Arc::new(SourceMdlArchive::parse(root_mdl, None).unwrap());
        let mut predeltas = HashMap::new();
        predeltas.insert(
            "ValveBiped.Bip01_Pelvis".to_owned(),
            SourceBonePose {
                local_position: Vec3::new(0.0, 0.0, -2.5),
                local_rotation: Quat::IDENTITY,
            },
        );

        let router = CompiledMdlSequenceRouter::from_archive_with_resolver(root_arc, |rel| {
            if rel.eq_ignore_ascii_case("models/survivors/anim_teenangst.mdl")
                || rel.eq_ignore_ascii_case("survivors/anim_teenangst.mdl")
            {
                Some((include_mdl.clone(), None))
            } else {
                None
            }
        })
        .with_proportion_predeltas(predeltas);

        assert!(router.missing_includes().is_empty());
        assert_eq!(router.total_included_sequence_count(), 2);

        // 1. Local multi-frame sequence routes without include fallback
        let (local_pose, local_info) = router
            .evaluate_sequence("Idle_Standing_Rifle", 0.5, 0.0, 0.0, 0.0)
            .expect("local sequence must route");
        assert!(!local_info.resolved_via_include);
        assert!(local_info.declared_in_root_mdl);
        assert_eq!(local_info.frame_count, 30);
        assert!(local_info.proportion_predelta_applied);
        assert_eq!(local_info.recommended_weapon, SourceRecommendedWeapon::Rifle);
        assert!(!local_pose.is_empty());

        // 2. `$DeclareSequence` stub routes strictly through `$IncludeModel`
        let (_, inc_info) = router
            .evaluate_sequence("Run_Rifle", 0.25, 0.0, 0.0, 0.0)
            .expect("included sequence must route");
        assert!(inc_info.resolved_via_include);
        assert!(inc_info.declared_in_root_mdl);
        assert_eq!(inc_info.resolved_sequence_name, "Run_Rifle");
        assert_eq!(inc_info.frame_count, 24);
        assert_eq!(inc_info.recommended_weapon, SourceRecommendedWeapon::Rifle);

        // 3. Activity name lookup also routes through `$IncludeModel`
        let (_, act_info) = router
            .evaluate_sequence("ACT_HEAL_SELF", 0.0, 0.0, 0.0, 0.0)
            .expect("activity lookup must route");
        assert!(act_info.resolved_via_include);
        assert_eq!(act_info.resolved_sequence_name, "Heal_Self_Standing_06");
        assert_eq!(act_info.recommended_weapon, SourceRecommendedWeapon::Medkit);
    }

    #[test]
    fn compiled_router_returns_explicit_errors_instead_of_silent_fallback() {
        let bones = [("ValveBiped.Bip01_Pelvis", -1, Vec3::new(0.0, 0.0, 38.0))];
        let root_mdl = build_synthetic_mdl(
            "survivors/survivor_biker.mdl",
            &bones,
            &[
                ("ragdoll", "ACT_DIERAGDOLL", 0, 1, 30.0),
                // `$DeclareSequence` stub whose include archive is missing
                ("Idle_Standing_Pistol", "", 0, 1, 30.0),
            ],
            &["survivors/anim_biker_missing.mdl"],
        );

        let root_arc = Arc::new(SourceMdlArchive::parse(root_mdl, None).unwrap());
        let router = CompiledMdlSequenceRouter::from_archive_with_resolver(root_arc, |_| None);
        assert_eq!(
            router.missing_includes(),
            &["models/survivors/anim_biker_missing.mdl".to_owned()]
        );

        // 1. `$DeclareSequence` stub with missing include -> explicit `FellBackToRootSequence`
        let err_stub = router
            .evaluate_sequence("Idle_Standing_Pistol", 0.0, 0.0, 0.0, 0.0)
            .expect_err("unbacked $DeclareSequence stub must error, never synthesize");
        match err_stub {
            CompiledSequenceRouteError::FellBackToRootSequence {
                requested,
                root_sequence_name,
                reason,
            } => {
                assert_eq!(requested, "Idle_Standing_Pistol");
                assert_eq!(root_sequence_name, "ragdoll");
                assert!(reason.contains("anim_biker_missing.mdl"));
            }
            other => panic!("expected FellBackToRootSequence, got {other:?}"),
        }

        // 2. Unknown sequence -> explicit `SequenceNotFound` with missing_includes populated
        let err_missing = router
            .evaluate_sequence("Totally_Unknown_Action", 0.0, 0.0, 0.0, 0.0)
            .expect_err("unknown sequence must error");
        match err_missing {
            CompiledSequenceRouteError::SequenceNotFound {
                requested,
                available_local_sequences,
                available_included_sequences,
                missing_includes,
            } => {
                assert_eq!(requested, "Totally_Unknown_Action");
                assert_eq!(available_local_sequences, 2);
                assert_eq!(available_included_sequences, 0);
                assert_eq!(missing_includes.len(), 1);
            }
            other => panic!("expected SequenceNotFound, got {other:?}"),
        }

        // 3. Empty sequence name -> explicit `SequenceNotFound`
        assert!(matches!(
            router.evaluate_sequence("   ", 0.0, 0.0, 0.0, 0.0),
            Err(CompiledSequenceRouteError::SequenceNotFound { .. })
        ));
    }

    #[test]
    fn bonemerge_diagnostics_detects_missing_helpers_and_near_plane_risk() {
        let arms_skeleton = vec![
            make_smd_bone(0, "ValveBiped.Bip01_R_Forearm", -1, Vec3::new(0.0, -4.0, -4.0)),
            make_smd_bone(1, "ValveBiped.Bip01_R_Hand", 0, Vec3::new(10.0, -3.0, -3.0)),
            make_smd_bone(2, "ValveBiped.Bip01_L_Hand", -1, Vec3::new(10.0, 3.0, -3.0)),
            make_smd_bone(3, "L_wrist_helper", 2, Vec3::new(1.0, 0.0, 0.0)),
            make_smd_bone(4, "thumbroot", 1, Vec3::new(1.0, 0.0, 0.0)),
            make_smd_bone(5, "Driven_ulna", 0, Vec3::new(2.0, 0.0, 0.0)),
        ];

        // Third-party weapon has Camera, weapon_bone, and hands, but omits all 3 helper bones
        // and places R_Forearm dangerously close to camera near plane (X = 0.2 < 0.5 + 1.0).
        let weapon_mdl = build_synthetic_mdl(
            "v_models/v_custom_rifle.mdl",
            &[
                ("ValveBiped.Camera", -1, Vec3::ZERO),
                ("ValveBiped.weapon_bone", 0, Vec3::new(14.0, -2.0, -3.0)),
                ("ValveBiped.Bip01_R_Forearm", 0, Vec3::new(0.2, -4.0, -4.0)),
                ("ValveBiped.Bip01_R_Hand", 0, Vec3::new(12.0, -3.0, -3.0)),
                ("ValveBiped.Bip01_L_Hand", 0, Vec3::new(12.0, 3.0, -3.0)),
            ],
            &[("idle", "ACT_VM_IDLE", 1, 10, 30.0)],
            &[],
        );
        let weapon_arc = SourceMdlArchive::parse(weapon_mdl, None).unwrap();

        let cov = CompiledMdlSequenceRouter::inspect_bonemerge_coverage(&arms_skeleton, &weapon_arc);
        assert_eq!(cov.total_arms_bones, 6);
        assert_eq!(cov.matched_bones.len(), 3);
        assert_eq!(cov.missing_bones.len(), 3);
        assert_eq!(cov.missing_helper_bones.len(), 3);
        assert!(cov.has_missing_helpers());
        assert_eq!(cov.camera_bone_found.as_deref(), Some("ValveBiped.Camera"));
        assert!((cov.coverage_ratio - 0.5).abs() < 1e-4);
        assert!(!cov.is_healthy());

        let aligned = CompiledMdlSequenceRouter::evaluate_bonemerge_alignment(
            &arms_skeleton,
            &weapon_arc,
            &HashMap::new(),
            ViewmodelCameraSpec::DEFAULT_L4D2,
        );
        assert_eq!(aligned.arms_bone_world_matrices.len(), arms_skeleton.len());
        assert_eq!(aligned.arms_bone_skin_matrices.len(), arms_skeleton.len());
        assert_eq!(
            aligned.arms_bone_skin_dual_quaternions.len(),
            arms_skeleton.len()
        );
        assert!(aligned.diagnostics.has_missing_helpers());
        assert!(aligned.diagnostics.has_near_plane_risk());
        assert!(aligned
            .diagnostics
            .near_plane_risk_bones
            .iter()
            .any(|b| b == "ValveBiped.Bip01_R_Forearm"));
    }

    #[test]
    fn third_party_weapon_missing_all_helper_bones_anchors_helpers_safely_with_zero_near_plane_risk()
    {
        use crate::embedded::SurvivorCatalog;
        use crate::models::SurvivorId;
        use crate::retarget::viewmodel::UNIVERSAL_VM_ARM_BONES;

        for survivor in [SurvivorId::Nick, SurvivorId::Rochelle] {
            let mut arms_skeleton = SurvivorCatalog::load_viewmodel_skeleton(survivor);
            // Also append an orphan helper bone (parent_id = -1) at L_Hand's bind pose to verify
            // side-aware core Hand/Forearm fallback.
            let orphan_id = arms_skeleton.iter().map(|b| b.id).max().unwrap_or(0) + 1;
            let l_hand_bind = arms_skeleton
                .iter()
                .find(|b| b.name.eq_ignore_ascii_case("ValveBiped.Bip01_L_Hand"))
                .unwrap()
                .world_matrix;
            arms_skeleton.push(SmdBone {
                id: orphan_id,
                name: "ValveBiped.Bip01_L_wrist_helper_orphan".to_owned(),
                parent_id: -1,
                local_position: l_hand_bind.w_axis.truncate(),
                local_matrix: l_hand_bind,
                world_matrix: l_hand_bind,
                ..Default::default()
            });

            // Simulate a stripped third-party Workshop weapon MDL containing ONLY Camera, weapon_bone,
            // and the 36 universal core ValveBiped arm/finger bones (zero helper/ulna/driven/thumbroot bones).
            let mut weapon_bones: Vec<(&str, i32, Vec3)> = vec![
                ("ValveBiped.Camera", -1, Vec3::ZERO),
                ("ValveBiped.weapon_bone", 0, Vec3::new(16.0, -2.0, -4.0)),
            ];
            for &core_name in UNIVERSAL_VM_ARM_BONES {
                let lower = core_name.to_ascii_lowercase();
                let is_left = lower.contains("_l_");
                let y = if is_left { 5.0 } else { -5.0 };
                let x = if lower.contains("upperarm") {
                    6.0
                } else if lower.contains("forearm") {
                    12.0
                } else if lower.contains("hand") {
                    18.0
                } else {
                    20.0
                };
                weapon_bones.push((core_name, 0, Vec3::new(x, y, -4.5)));
            }

            let weapon_mdl = build_synthetic_mdl(
                "v_models/v_workshop_stripped.mdl",
                &weapon_bones,
                &[("idle", "ACT_VM_IDLE", 1, 10, 30.0)],
                &[],
            );
            let weapon_arc = SourceMdlArchive::parse(weapon_mdl, None).unwrap();

            let aligned = CompiledMdlSequenceRouter::evaluate_bonemerge_alignment(
                &arms_skeleton,
                &weapon_arc,
                &HashMap::new(),
                ViewmodelCameraSpec::DEFAULT_L4D2,
            );

            assert!(
                aligned.diagnostics.has_missing_helpers(),
                "{survivor:?} skeleton should report stripped helper bones in diagnostics"
            );
            assert!(
                aligned.diagnostics.near_plane_risk_bones.is_empty(),
                "{survivor:?} stripped third-party weapon must have ZERO near-plane risk bones, got {:?}",
                aligned.diagnostics.near_plane_risk_bones
            );
            for (i, mat) in aligned.arms_bone_world_matrices.iter().enumerate() {
                assert!(
                    mat.is_finite(),
                    "bone {} world matrix must be finite",
                    arms_skeleton[i].name
                );
                let skin = aligned.arms_bone_skin_matrices[i];
                assert!(
                    skin.is_finite(),
                    "bone {} skin matrix must be finite",
                    arms_skeleton[i].name
                );
            }
            // Orphan left wrist helper must anchor near L_Hand (X ~ 18, Y ~ 5), never at origin (0,0,0)
            let orphan_pos = aligned
                .arms_bone_world_matrices
                .last()
                .unwrap()
                .w_axis
                .truncate();
            assert!(
                orphan_pos.x > 10.0 && orphan_pos.y > 0.0,
                "orphan L wrist helper must anchor to core L_Hand in front of camera, got {orphan_pos:?}"
            );
        }
    }
}
