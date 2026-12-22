//! Source Engine hierarchical skeletal pose evaluator with `$proportiontrick` predelta
//! composition, analytical Two-Bone IK for left-arm weapon foregrip support, Unity/VRC
//! bone constraints (`Parent`/`Position`/`Rotation`), Valve procedural helper bones
//! (`QuatInterp`/`AxisInterp`), pluggable `$JiggleBone` simulation, DQS/LBS vertex skinning,
//! and rigid weapon mesh mounting.
//!
//! 1:1 port of C# `Manikin.Core.SourceEngine.SourcePoseEvaluator` using `glam::Mat4`
//! column-vector convention (`world = parent * local`, `skin = posed_world * inv_bind`).

use std::collections::HashMap;

use glam::{Mat4, Quat, Vec3, Vec4};

use crate::exporters::{RetargetedBoneConstraint, RetargetedModel, RetargetedVertex};
use crate::math::{create_from_to_rotation, extract_rotation_matrix, DualQuaternion};
use crate::models::{BoneConstraintType, SmdBone};

use super::mdl_reader::{
    SourceBonePose, SourceMdlBone, SourceMdlQuatInterpBone, StudioProcType,
};
use super::pose_library::{
    BuiltinPoseLibrary, PreviewPoseKind, SourceWeaponMesh, SourceWeaponVertex,
};

/// Hook implemented by downstream `SourceJiggleBoneSimulator` (Stage 2D-2b) to step
/// `STUDIO_PROC_JIGGLE` spring-damper bones in-place during [`SourcePoseEvaluator`] evaluation.
pub trait JiggleBoneStepper {
    fn step(
        &mut self,
        bones: &[SmdBone],
        mdl_bones: &[SourceMdlBone],
        local_mats: &mut [Mat4],
        posed_world: &mut [Mat4],
        delta_time_seconds: f32,
    );
}

/// Complete evaluated skeleton pose containing world bone transforms, LBS skinning matrices,
/// DQS dual quaternions, and case-insensitive bone world lookup.
#[derive(Debug, Clone, Default)]
pub struct EvaluatedSkeletonPose {
    pub sequence_name: String,
    pub bone_world_matrices: Vec<Mat4>,
    pub bone_skin_matrices: Vec<Mat4>,
    pub bone_skin_dual_quaternions: Vec<DualQuaternion>,
    pub world_by_bone_name: HashMap<String, Mat4>,
    world_by_bone_lower: HashMap<String, Mat4>,
}

impl EvaluatedSkeletonPose {
    /// Looks up a bone's posed world transform by name (case-insensitive).
    pub fn get_bone_world(&self, bone_name: &str) -> Option<Mat4> {
        self.world_by_bone_name
            .get(bone_name)
            .copied()
            .or_else(|| self.world_by_bone_lower.get(&bone_name.to_ascii_lowercase()).copied())
    }

    /// Returns `ValveBiped.weapon_bone`'s posed world transform if present.
    #[inline]
    pub fn weapon_bone_world(&self) -> Option<Mat4> {
        self.get_bone_world("ValveBiped.weapon_bone")
    }

    /// Returns `ValveBiped.L_weapon_bone`'s posed world transform if present.
    #[inline]
    pub fn left_weapon_bone_world(&self) -> Option<Mat4> {
        self.get_bone_world("ValveBiped.L_weapon_bone")
    }
}

/// Evaluates a [`RetargetedModel`] under a Source Engine animation pose by strictly applying
/// Source's `$proportiontrick` predelta math (`a_proportions = custom_proportions_pose - reference_vanilla`)
/// on top of the animation sequence frame, then computing forward kinematics, left-arm IK,
/// bone constraints, procedural `QuatInterp`/`AxisInterp`, optional jiggle physics, and
/// LBS/DQS skinning matrices.
pub struct SourcePoseEvaluator;

impl SourcePoseEvaluator {
    /// Evaluates a built-in preview pose clip at `time_seconds`.
    pub fn evaluate_clip_pose_at_time(
        model: &RetargetedModel,
        pose_kind: PreviewPoseKind,
        time_seconds: f32,
        l4d2_dir: Option<&std::path::Path>,
        enable_proportion_trick: bool,
    ) -> EvaluatedSkeletonPose {
        let local_poses = BuiltinPoseLibrary::evaluate_clip_pose_at_time(
            model.survivor.kind,
            pose_kind,
            time_seconds,
            l4d2_dir,
        );
        match local_poses {
            Some(poses) if !poses.is_empty() => Self::evaluate_pose(
                model,
                &poses,
                &format!("{}@{time_seconds:.2}s", pose_kind.as_str()),
                enable_proportion_trick,
            ),
            _ => {
                let empty = HashMap::new();
                Self::evaluate_pose(model, &empty, "BindPose", false)
            }
        }
    }

    /// Evaluates `model` under `anim_local_poses` without jiggle bone physics.
    pub fn evaluate_pose(
        model: &RetargetedModel,
        anim_local_poses: &HashMap<String, SourceBonePose>,
        sequence_name: &str,
        enable_proportion_trick: bool,
    ) -> EvaluatedSkeletonPose {
        Self::evaluate_pose_with_jiggle(
            model,
            anim_local_poses,
            sequence_name,
            enable_proportion_trick,
            None,
            0.0,
        )
    }

    /// Evaluates `model` under `anim_local_poses` with an optional [`JiggleBoneStepper`]
    /// (implemented by `SourceJiggleBoneSimulator` in Stage 2D-2b).
    pub fn evaluate_pose_with_jiggle(
        model: &RetargetedModel,
        anim_local_poses: &HashMap<String, SourceBonePose>,
        sequence_name: &str,
        enable_proportion_trick: bool,
        jiggle_simulator: Option<&mut dyn JiggleBoneStepper>,
        delta_time_seconds: f32,
    ) -> EvaluatedSkeletonPose {
        let prop_bones = &model.proportion_skeleton;
        let ref_bones = &model.reference_skeleton;
        let ref_by_name: HashMap<String, &SmdBone> = ref_bones
            .iter()
            .map(|b| (b.name.to_ascii_lowercase(), b))
            .collect();

        let anim_ci: HashMap<String, SourceBonePose> = anim_local_poses
            .iter()
            .map(|(k, &v)| (k.to_ascii_lowercase(), v))
            .collect();

        let compiled_deltas_ci: HashMap<String, SourceBonePose> = model
            .compiled_proportion_deltas
            .iter()
            .map(|(k, &v)| (k.to_ascii_lowercase(), v))
            .collect();
        let has_compiled_deltas = !compiled_deltas_ci.is_empty();

        let count = prop_bones.len();
        let mut local_mats = vec![Mat4::IDENTITY; count];
        let mut posed_world = vec![Mat4::IDENTITY; count];
        let mut skin_matrices = vec![Mat4::IDENTITY; count];
        let mut skin_dqs = vec![DualQuaternion::IDENTITY; count];
        let mut prop_index_by_name: HashMap<String, usize> = HashMap::with_capacity(count);

        for (i, pb) in prop_bones.iter().enumerate() {
            let lower_name = pb.name.to_ascii_lowercase();
            prop_index_by_name.insert(lower_name.clone(), i);

            let local_mat = if let Some(&anim_pose) = anim_ci.get(&lower_name) {
                let mut final_local_pos = anim_pose.local_position;
                let mut final_local_rot = normalize_quat_or_identity(anim_pose.local_rotation);

                if enable_proportion_trick {
                    if has_compiled_deltas {
                        if let Some(&compiled_delta) = compiled_deltas_ci.get(&lower_name) {
                            final_local_pos += compiled_delta.local_position;
                            final_local_rot = normalize_quat_or_identity(
                                final_local_rot * compiled_delta.local_rotation,
                            );
                        }
                    } else if let Some(rb) = ref_by_name.get(&lower_name) {
                        // Source a_proportions predelta:
                        // final_pos = anim_pos + (prop_pos - ref_pos)
                        // final_rot = anim_rot * (conj(ref_rot) * prop_rot)
                        final_local_pos += pb.local_position - rb.local_position;

                        let ref_rot_mat = extract_rotation_matrix(rb.local_matrix);
                        let prop_rot_mat = extract_rotation_matrix(pb.local_matrix);
                        let ref_q = normalize_quat_or_identity(Quat::from_mat4(&ref_rot_mat));
                        let prop_q = normalize_quat_or_identity(Quat::from_mat4(&prop_rot_mat));
                        let delta_q = normalize_quat_or_identity(ref_q.conjugate() * prop_q);
                        final_local_rot = normalize_quat_or_identity(final_local_rot * delta_q);
                    }
                }

                Mat4::from_rotation_translation(final_local_rot, final_local_pos)
            } else {
                // Auxiliary / jiggle bone: preserve its bind-pose local transform relative to parent.
                pb.local_matrix
            };

            local_mats[i] = local_mat;
            posed_world[i] = if pb.parent_id >= 0 && (pb.parent_id as usize) < i {
                posed_world[pb.parent_id as usize] * local_mat
            } else {
                local_mat
            };
        }

        // Two-Bone IK for left arm when holding two-handed weapons (matches vanilla survivor's
        // L_Hand grip on weapon_bone).
        if enable_proportion_trick && !anim_ci.is_empty() {
            Self::apply_left_arm_weapon_two_bone_ik(
                ref_bones,
                prop_bones,
                &prop_index_by_name,
                &anim_ci,
                &mut local_mats,
                &mut posed_world,
            );
        }

        // Evaluate active Unity/VRC bone constraints (Parent, Position, Rotation) in topological order.
        if !model.bone_constraints.is_empty() {
            Self::apply_bone_constraints(
                &model.bone_constraints,
                prop_bones,
                &mut local_mats,
                &mut posed_world,
            );
        }

        // Evaluate Source Engine Procedural Bones (STUDIO_PROC_QUATINTERP & STUDIO_PROC_AXISINTERP)
        // in topological order, matching Valve SDK CalcBoneQuatInterp / CalcBoneAxisInterp.
        if !model.procedural_bones.is_empty() {
            Self::apply_procedural_helper_bones(
                &model.procedural_bones,
                prop_bones,
                &mut local_mats,
                &mut posed_world,
            );
        }

        // Evaluate Source Engine JiggleBone (STUDIO_PROC_JIGGLE = 5) spring-damper physics if supplied.
        if let Some(sim) = jiggle_simulator {
            sim.step(
                prop_bones,
                &model.procedural_bones,
                &mut local_mats,
                &mut posed_world,
                delta_time_seconds,
            );
        }

        let mut world_by_bone_name = HashMap::with_capacity(count);
        let mut world_by_bone_lower = HashMap::with_capacity(count);
        for (i, pb) in prop_bones.iter().enumerate() {
            let inv_bind = invert_mat4_checked(pb.world_matrix).unwrap_or(Mat4::IDENTITY);
            skin_matrices[i] = posed_world[i] * inv_bind;
            skin_dqs[i] = DualQuaternion::from_rigid_matrix(skin_matrices[i]);
            world_by_bone_name.insert(pb.name.clone(), posed_world[i]);
            world_by_bone_lower.insert(pb.name.to_ascii_lowercase(), posed_world[i]);
        }

        EvaluatedSkeletonPose {
            sequence_name: sequence_name.to_owned(),
            bone_world_matrices: posed_world,
            bone_skin_matrices: skin_matrices,
            bone_skin_dual_quaternions: skin_dqs,
            world_by_bone_name,
            world_by_bone_lower,
        }
    }

    /// Converts a Valve 3×4 row-major `poseToBone` inverse bind matrix into a column-vector
    /// [`glam::Mat4`] compatible with `skin = bone_world * pose_to_bone`.
    #[inline]
    pub fn pose_to_bone_to_mat4(m: &[f32; 12]) -> Mat4 {
        Mat4::from_cols(
            Vec4::new(m[0], m[4], m[8], 0.0),
            Vec4::new(m[1], m[5], m[9], 0.0),
            Vec4::new(m[2], m[6], m[10], 0.0),
            Vec4::new(m[3], m[7], m[11], 1.0),
        )
    }

    /// Computes a skinning matrix palette directly via `world[i] * pose_to_bone[i]` from raw
    /// [`SourceMdlBone`] inverse-bind matrices (used by compiled viewmodel/attachment pipelines).
    pub fn compute_skin_palette_from_pose_to_bone(
        mdl_bones: &[SourceMdlBone],
        bone_world_matrices: &[Mat4],
    ) -> Vec<Mat4> {
        let count = mdl_bones.len().min(bone_world_matrices.len());
        let mut palette = Vec::with_capacity(count);
        for i in 0..count {
            let p2b = Self::pose_to_bone_to_mat4(&mdl_bones[i].pose_to_bone);
            palette.push(bone_world_matrices[i] * p2b);
        }
        palette
    }

    /// Evaluates Valve SDK `STUDIO_PROC_QUATINTERP` (2) and `STUDIO_PROC_AXISINTERP` (1)
    /// procedural helper bones (e.g. `ValveBiped.Bip01_L/R_Ulna`, `Wrist`, `Elbow`, `Knee`,
    /// `Bicep`, `hlp_*`) in topological parent-child order.
    pub fn apply_procedural_helper_bones(
        mdl_bones: &[SourceMdlBone],
        prop_bones: &[SmdBone],
        local_mats: &mut [Mat4],
        posed_world: &mut [Mat4],
    ) {
        let count = mdl_bones
            .len()
            .min(prop_bones.len())
            .min(local_mats.len())
            .min(posed_world.len());

        for i in 0..count {
            let mb = &mdl_bones[i];
            if mb.proc_type == StudioProcType::QUAT_INTERP {
                let Some(ref qi) = mb.quat_interp else {
                    continue;
                };
                if qi.triggers.is_empty() {
                    continue;
                }
                if qi.control_bone_id < 0 || (qi.control_bone_id as usize) >= count {
                    continue;
                }
                let ctrl = qi.control_bone_id as usize;
                let ctrl_rot = extract_rotation_matrix(local_mats[ctrl]);
                let q_ctrl = normalize_quat_or_identity(Quat::from_mat4(&ctrl_rot));

                let (pos, rot) =
                    Self::evaluate_quat_interp(qi, q_ctrl, mb.local_position, mb.local_quaternion);
                let lm = Mat4::from_rotation_translation(normalize_quat_or_identity(rot), pos);
                local_mats[i] = lm;

                let pid = prop_bones[i].parent_id;
                posed_world[i] = if pid >= 0 && (pid as usize) < i {
                    posed_world[pid as usize] * lm
                } else {
                    lm
                };
                Self::propagate_descendants(prop_bones, local_mats, posed_world, i);
            } else if mb.proc_type == StudioProcType::AXIS_INTERP {
                let Some(ref ai) = mb.axis_interp else {
                    continue;
                };
                if ai.control_bone_id < 0 || (ai.control_bone_id as usize) >= count {
                    continue;
                }
                let ctrl = ai.control_bone_id as usize;
                let ctrl_rot = extract_rotation_matrix(local_mats[ctrl]);
                // Column-vector convention: columns 0/1/2 are images of local +X/+Y/+Z
                // (transpose of C# row-vector rows 0/1/2).
                let axis_vec = match ai.axis {
                    0 => ctrl_rot.x_axis.truncate(),
                    1 => ctrl_rot.y_axis.truncate(),
                    _ => ctrl_rot.z_axis.truncate(),
                };

                let w = [
                    axis_vec.x.max(0.0),
                    (-axis_vec.x).max(0.0),
                    axis_vec.y.max(0.0),
                    (-axis_vec.y).max(0.0),
                    axis_vec.z.max(0.0),
                    (-axis_vec.z).max(0.0),
                ];

                let total: f32 = w.iter().sum();
                if total <= 1e-6 {
                    continue;
                }

                let mut pos_accum = Vec3::ZERO;
                let mut q_accum = Vec4::ZERO;
                let mut ref_q = Quat::IDENTITY;
                let mut has_ref = false;

                for k in 0..6 {
                    let wk = w[k] / total;
                    if wk <= 1e-6 {
                        continue;
                    }
                    pos_accum += ai.pos[k] * wk;
                    let qk = ai.quat[k];
                    if !has_ref {
                        ref_q = qk;
                        q_accum = quat_to_vec4(qk) * wk;
                        has_ref = true;
                    } else {
                        let sign = if ref_q.dot(qk) < 0.0 { -1.0 } else { 1.0 };
                        q_accum += quat_to_vec4(qk) * (sign * wk);
                    }
                }

                let final_q = if q_accum.length_squared() > 1e-10 {
                    vec4_to_quat(q_accum).normalize()
                } else {
                    normalize_quat_or_identity(mb.local_quaternion)
                };
                let lm = Mat4::from_rotation_translation(final_q, pos_accum);
                local_mats[i] = lm;

                let pid = prop_bones[i].parent_id;
                posed_world[i] = if pid >= 0 && (pid as usize) < i {
                    posed_world[pid as usize] * lm
                } else {
                    lm
                };
                Self::propagate_descendants(prop_bones, local_mats, posed_world, i);
            }
        }
    }

    /// Pure Valve SDK `CalcBoneQuatInterp` math: blends trigger `(pos, quat)` pairs weighted by
    /// `max(0, 1 - 2 * acos(|dot(q_control, trigger)|) * inv_tolerance)`.
    pub fn evaluate_quat_interp(
        qi: &SourceMdlQuatInterpBone,
        control_local_rot: Quat,
        base_pos: Vec3,
        base_quat: Quat,
    ) -> (Vec3, Quat) {
        let mut pos_accum = Vec3::ZERO;
        let mut q_accum = Vec4::ZERO;
        let mut ref_q = Quat::IDENTITY;
        let mut has_ref = false;
        let mut total_weight = 0.0_f32;

        for trig in &qi.triggers {
            let dot = control_local_rot.dot(trig.trigger).abs().clamp(0.0, 1.0);
            let angle = 2.0 * dot.acos();
            let w = 1.0 - angle * trig.inv_tolerance;
            if w <= 0.0 {
                continue;
            }

            pos_accum += trig.pos * w;
            if !has_ref {
                ref_q = trig.quat;
                q_accum = quat_to_vec4(trig.quat) * w;
                has_ref = true;
            } else {
                let sign = if ref_q.dot(trig.quat) < 0.0 { -1.0 } else { 1.0 };
                q_accum += quat_to_vec4(trig.quat) * (sign * w);
            }
            total_weight += w;
        }

        if total_weight <= 1e-6 {
            return (base_pos, normalize_quat_or_identity(base_quat));
        }

        if total_weight < 1.0 {
            let rem = 1.0 - total_weight;
            pos_accum += base_pos * rem;
            let sign = if ref_q.dot(base_quat) < 0.0 { -1.0 } else { 1.0 };
            q_accum += quat_to_vec4(base_quat) * (sign * rem);
        } else {
            pos_accum /= total_weight;
        }

        let final_q = if q_accum.length_squared() > 1e-10 {
            vec4_to_quat(q_accum).normalize()
        } else {
            normalize_quat_or_identity(base_quat)
        };
        (pos_accum, final_q)
    }

    fn apply_left_arm_weapon_two_bone_ik(
        ref_bones: &[SmdBone],
        prop_bones: &[SmdBone],
        prop_index_by_name: &HashMap<String, usize>,
        anim_ci: &HashMap<String, SourceBonePose>,
        local_mats: &mut [Mat4],
        posed_world: &mut [Mat4],
    ) {
        if ref_bones.is_empty() {
            return;
        }
        let Some(&upper_idx) = prop_index_by_name.get("valvebiped.bip01_l_upperarm") else {
            return;
        };
        let Some(&lower_idx) = prop_index_by_name.get("valvebiped.bip01_l_forearm") else {
            return;
        };
        let Some(&hand_idx) = prop_index_by_name.get("valvebiped.bip01_l_hand") else {
            return;
        };
        let Some(&weapon_idx) = prop_index_by_name.get("valvebiped.weapon_bone") else {
            return;
        };

        // Evaluate vanilla survivor's world transforms for this animation frame.
        let mut vanilla_world = vec![Mat4::IDENTITY; ref_bones.len()];
        let mut ref_l_hand_idx: Option<usize> = None;
        let mut ref_weapon_idx: Option<usize> = None;

        for (i, rb) in ref_bones.iter().enumerate() {
            let lm = if let Some(&ap) = anim_ci.get(&rb.name.to_ascii_lowercase()) {
                Mat4::from_rotation_translation(
                    normalize_quat_or_identity(ap.local_rotation),
                    ap.local_position,
                )
            } else {
                rb.local_matrix
            };

            vanilla_world[i] = if rb.parent_id >= 0 && (rb.parent_id as usize) < i {
                vanilla_world[rb.parent_id as usize] * lm
            } else {
                lm
            };

            if rb.name.eq_ignore_ascii_case("ValveBiped.Bip01_L_Hand") {
                ref_l_hand_idx = Some(i);
            } else if rb.name.eq_ignore_ascii_case("ValveBiped.weapon_bone") {
                ref_weapon_idx = Some(i);
            }
        }

        let (Some(ref_l_hand_idx), Some(ref_weapon_idx)) = (ref_l_hand_idx, ref_weapon_idx) else {
            return;
        };
        let Some(inv_vanilla_weapon) = invert_mat4_checked(vanilla_world[ref_weapon_idx]) else {
            return;
        };

        // Check vanilla L_Hand distance to weapon_bone grip (< 18" indicates two-handed weapon grip).
        let vanilla_l_hand_in_weapon = inv_vanilla_weapon
            .transform_point3(vanilla_world[ref_l_hand_idx].w_axis.truncate());
        let vanilla_dist = vanilla_l_hand_in_weapon.length();
        if !(0.05..18.0).contains(&vanilla_dist) {
            return;
        }

        // Target L_Hand position in avatar's posed weapon_bone world space.
        let target_pos = posed_world[weapon_idx].transform_point3(vanilla_l_hand_in_weapon);

        let pos_a = posed_world[upper_idx].w_axis.truncate();
        let pos_b = posed_world[lower_idx].w_axis.truncate();
        let pos_c = posed_world[hand_idx].w_axis.truncate();

        let len1 = pos_a.distance(pos_b);
        let len2 = pos_b.distance(pos_c);
        if len1 < 0.5 || len2 < 0.5 {
            return;
        }

        let to_target = target_pos - pos_a;
        let raw_dist = to_target.length();
        if raw_dist < 1e-4 {
            return;
        }

        let min_dist = (len1 - len2).abs() + 0.1;
        let max_dist = (len1 + len2) * 0.995;
        let d = raw_dist.clamp(min_dist, max_dist);
        let dir_at = to_target / raw_dist;

        // Pole vector: blend current elbow bend plane with natural downward-outward physiological
        // left-elbow bend.
        let cur_bend = (pos_b - pos_a) - (pos_b - pos_a).dot(dir_at) * dir_at;
        let mut natural_hint = Vec3::new(0.45, 0.25, -0.85);
        natural_hint -= natural_hint.dot(dir_at) * dir_at;

        let mut pole = if cur_bend.length_squared() > 1e-4 {
            cur_bend.normalize() * 0.65
        } else {
            Vec3::ZERO
        } + if natural_hint.length_squared() > 1e-4 {
            natural_hint.normalize() * 0.35
        } else {
            Vec3::ZERO
        };
        pole -= pole.dot(dir_at) * dir_at;
        if pole.length_squared() <= 1e-6 {
            pole = dir_at.cross(Vec3::Z);
            if pole.length_squared() <= 1e-6 {
                pole = dir_at.cross(Vec3::X);
            }
        }
        let pole = pole.normalize();

        let cos_alpha =
            ((len1 * len1 + d * d - len2 * len2) / (2.0 * len1 * d)).clamp(-1.0, 1.0);
        let sin_alpha = (1.0 - cos_alpha * cos_alpha).max(0.0).sqrt();
        let new_b = pos_a + (dir_at * cos_alpha + pole * sin_alpha) * len1;
        let new_c = pos_a + dir_at * d;

        // 1. Rotate UpperArm to aim current (B - A) onto (newB - A)
        let q_upper_world = create_from_to_rotation(pos_b - pos_a, new_b - pos_a);
        Self::apply_world_rotation_to_bone_and_propagate(
            prop_bones,
            local_mats,
            posed_world,
            upper_idx,
            q_upper_world,
        );

        // 2. Rotate Forearm to aim updated (C' - newB) onto (newC - newB)
        let cur_b = posed_world[lower_idx].w_axis.truncate();
        let cur_c = posed_world[hand_idx].w_axis.truncate();
        let q_lower_world = create_from_to_rotation(cur_c - cur_b, new_c - cur_b);
        Self::apply_world_rotation_to_bone_and_propagate(
            prop_bones,
            local_mats,
            posed_world,
            lower_idx,
            q_lower_world,
        );
    }

    fn apply_bone_constraints(
        constraints: &[RetargetedBoneConstraint],
        prop_bones: &[SmdBone],
        local_mats: &mut [Mat4],
        posed_world: &mut [Mat4],
    ) {
        let count = prop_bones.len();
        if count == 0 || constraints.is_empty() {
            return;
        }

        let mut ordered: Vec<&RetargetedBoneConstraint> = constraints
            .iter()
            .filter(|c| {
                c.global_weight > 1e-3
                    && c.target_bone_id >= 0
                    && (c.target_bone_id as usize) < count
                    && !c.sources.is_empty()
                    && matches!(
                        c.constraint_type,
                        BoneConstraintType::Parent
                            | BoneConstraintType::Position
                            | BoneConstraintType::Rotation
                    )
            })
            .collect();
        ordered.sort_by_key(|c| c.target_bone_id);

        for con in ordered {
            let target_id = con.target_bone_id as usize;
            let gw = con.global_weight.clamp(0.0, 1.0);
            let target_bind = prop_bones[target_id].world_matrix;
            let current_world = posed_world[target_id];
            let current_pos = current_world.w_axis.truncate();
            let current_rot =
                normalize_quat_or_identity(Quat::from_mat4(&extract_rotation_matrix(current_world)));

            let mut target_pos = current_pos;
            let mut target_rot = current_rot;
            let mut apply_pos = false;
            let mut apply_rot = false;

            match con.constraint_type {
                BoneConstraintType::Parent => {
                    let mut pos_accum = Vec3::ZERO;
                    let mut rot_accum = Vec4::ZERO;
                    let mut ref_q = Quat::IDENTITY;
                    let mut has_ref_q = false;
                    let mut weight_sum = 0.0_f32;

                    for src in &con.sources {
                        if src.bone_id < 0 || (src.bone_id as usize) >= count || src.weight <= 1e-5
                        {
                            continue;
                        }
                        let src_id = src.bone_id as usize;
                        let Some(inv_src_bind) =
                            invert_mat4_checked(prop_bones[src_id].world_matrix)
                        else {
                            continue;
                        };

                        // Column-vector equivalent of C# `targetBind * invSrcBind * posedWorld[src]`
                        let driven = posed_world[src_id] * inv_src_bind * target_bind;
                        let driven_q = normalize_quat_or_identity(Quat::from_mat4(
                            &extract_rotation_matrix(driven),
                        ));
                        pos_accum += driven.w_axis.truncate() * src.weight;

                        if !has_ref_q {
                            ref_q = driven_q;
                            rot_accum = quat_to_vec4(driven_q) * src.weight;
                            has_ref_q = true;
                        } else {
                            let sign = if ref_q.dot(driven_q) < 0.0 { -1.0 } else { 1.0 };
                            rot_accum += quat_to_vec4(driven_q) * (sign * src.weight);
                        }
                        weight_sum += src.weight;
                    }

                    if weight_sum <= 1e-5 {
                        continue;
                    }

                    let ideal_pos = pos_accum / weight_sum;
                    let ideal_rot = if rot_accum.length_squared() > 1e-10 {
                        vec4_to_quat(rot_accum).normalize()
                    } else {
                        current_rot
                    };

                    if con.affects_position_x || con.affects_position_y || con.affects_position_z {
                        target_pos = Vec3::new(
                            if con.affects_position_x {
                                lerp_f32(current_pos.x, ideal_pos.x, gw)
                            } else {
                                current_pos.x
                            },
                            if con.affects_position_y {
                                lerp_f32(current_pos.y, ideal_pos.y, gw)
                            } else {
                                current_pos.y
                            },
                            if con.affects_position_z {
                                lerp_f32(current_pos.z, ideal_pos.z, gw)
                            } else {
                                current_pos.z
                            },
                        );
                        apply_pos = true;
                    }
                    if con.affects_rotation_x || con.affects_rotation_y || con.affects_rotation_z {
                        target_rot = slerp_shortest(current_rot, ideal_rot, gw);
                        apply_rot = true;
                    }
                }
                BoneConstraintType::Position => {
                    let mut pos_accum = Vec3::ZERO;
                    let mut weight_sum = 0.0_f32;
                    for src in &con.sources {
                        if src.bone_id < 0 || (src.bone_id as usize) >= count || src.weight <= 1e-5
                        {
                            continue;
                        }
                        let src_id = src.bone_id as usize;
                        let delta = posed_world[src_id].w_axis.truncate()
                            - prop_bones[src_id].world_matrix.w_axis.truncate();
                        pos_accum += (target_bind.w_axis.truncate() + delta) * src.weight;
                        weight_sum += src.weight;
                    }
                    if weight_sum <= 1e-5 {
                        continue;
                    }

                    let ideal_pos = pos_accum / weight_sum;
                    if con.affects_position_x || con.affects_position_y || con.affects_position_z {
                        target_pos = Vec3::new(
                            if con.affects_position_x {
                                lerp_f32(current_pos.x, ideal_pos.x, gw)
                            } else {
                                current_pos.x
                            },
                            if con.affects_position_y {
                                lerp_f32(current_pos.y, ideal_pos.y, gw)
                            } else {
                                current_pos.y
                            },
                            if con.affects_position_z {
                                lerp_f32(current_pos.z, ideal_pos.z, gw)
                            } else {
                                current_pos.z
                            },
                        );
                        apply_pos = true;
                    }
                }
                BoneConstraintType::Rotation => {
                    let target_bind_rot_mat = extract_rotation_matrix(target_bind);
                    let mut rot_accum = Vec4::ZERO;
                    let mut ref_q = Quat::IDENTITY;
                    let mut has_ref_q = false;
                    let mut weight_sum = 0.0_f32;

                    for src in &con.sources {
                        if src.bone_id < 0 || (src.bone_id as usize) >= count || src.weight <= 1e-5
                        {
                            continue;
                        }
                        let src_id = src.bone_id as usize;
                        let src_bind_rot = extract_rotation_matrix(prop_bones[src_id].world_matrix);
                        let src_posed_rot = extract_rotation_matrix(posed_world[src_id]);
                        // Column-vector equivalent of C# `Transpose(srcBindRot) * srcPosedRot`
                        // and `targetBindRotMat * worldDeltaRot`.
                        let world_delta_rot = src_posed_rot * src_bind_rot.transpose();
                        let ideal_rot_mat = world_delta_rot * target_bind_rot_mat;
                        let driven_q = normalize_quat_or_identity(Quat::from_mat4(&ideal_rot_mat));

                        if !has_ref_q {
                            ref_q = driven_q;
                            rot_accum = quat_to_vec4(driven_q) * src.weight;
                            has_ref_q = true;
                        } else {
                            let sign = if ref_q.dot(driven_q) < 0.0 { -1.0 } else { 1.0 };
                            rot_accum += quat_to_vec4(driven_q) * (sign * src.weight);
                        }
                        weight_sum += src.weight;
                    }
                    if weight_sum <= 1e-5 {
                        continue;
                    }

                    let ideal_rot = if rot_accum.length_squared() > 1e-10 {
                        vec4_to_quat(rot_accum).normalize()
                    } else {
                        current_rot
                    };
                    if con.affects_rotation_x || con.affects_rotation_y || con.affects_rotation_z {
                        target_rot = slerp_shortest(current_rot, ideal_rot, gw);
                        apply_rot = true;
                    }
                }
                _ => continue,
            }

            if !apply_pos && !apply_rot {
                continue;
            }

            let updated_world =
                Mat4::from_rotation_translation(normalize_quat_or_identity(target_rot), target_pos);
            posed_world[target_id] = updated_world;

            let pid = prop_bones[target_id].parent_id;
            if pid >= 0 && (pid as usize) < count {
                if let Some(inv_parent) = invert_mat4_checked(posed_world[pid as usize]) {
                    local_mats[target_id] = inv_parent * posed_world[target_id];
                } else {
                    local_mats[target_id] = posed_world[target_id];
                }
            } else {
                local_mats[target_id] = posed_world[target_id];
            }

            Self::propagate_descendants(prop_bones, local_mats, posed_world, target_id);
        }
    }

    fn propagate_descendants(
        prop_bones: &[SmdBone],
        local_mats: &[Mat4],
        posed_world: &mut [Mat4],
        root_idx: usize,
    ) {
        let count = prop_bones.len().min(local_mats.len()).min(posed_world.len());
        if root_idx >= count {
            return;
        }
        let mut dirty = vec![false; count];
        dirty[root_idx] = true;
        for i in (root_idx + 1)..count {
            let pid = prop_bones[i].parent_id;
            if pid >= 0 && (pid as usize) < count && dirty[pid as usize] {
                posed_world[i] = posed_world[pid as usize] * local_mats[i];
                dirty[i] = true;
            }
        }
    }

    fn apply_world_rotation_to_bone(
        prop_bones: &[SmdBone],
        local_mats: &mut [Mat4],
        posed_world: &mut [Mat4],
        bone_idx: usize,
        world_delta_rot: Quat,
    ) {
        let delta_mat = Mat4::from_quat(normalize_quat_or_identity(world_delta_rot));
        let pos = posed_world[bone_idx].w_axis.truncate();
        // Column-vector convention: left-multiply world delta rotation onto existing world rotation.
        let rot_part = delta_mat * extract_rotation_matrix(posed_world[bone_idx]);
        posed_world[bone_idx] = Mat4::from_cols(
            rot_part.x_axis,
            rot_part.y_axis,
            rot_part.z_axis,
            pos.extend(1.0),
        );

        let pid = prop_bones[bone_idx].parent_id;
        if pid >= 0 && (pid as usize) < posed_world.len() {
            if let Some(inv_parent) = invert_mat4_checked(posed_world[pid as usize]) {
                local_mats[bone_idx] = inv_parent * posed_world[bone_idx];
            } else {
                local_mats[bone_idx] = posed_world[bone_idx];
            }
        } else {
            local_mats[bone_idx] = posed_world[bone_idx];
        }
    }

    fn apply_world_rotation_to_bone_and_propagate(
        prop_bones: &[SmdBone],
        local_mats: &mut [Mat4],
        posed_world: &mut [Mat4],
        root_idx: usize,
        world_delta_rot: Quat,
    ) {
        Self::apply_world_rotation_to_bone(
            prop_bones,
            local_mats,
            posed_world,
            root_idx,
            world_delta_rot,
        );
        Self::propagate_descendants(prop_bones, local_mats, posed_world, root_idx);
    }

    /// Transforms a single [`RetargetedVertex`] by the evaluated pose using Dual Quaternion
    /// Skinning (DQS).
    pub fn skin_vertex_dqs(v: &RetargetedVertex, skin_dqs: &[DualQuaternion]) -> (Vec3, Vec3) {
        if v.bone0 < 0 || (v.bone0 as usize) >= skin_dqs.len() {
            return (v.position, v.normal);
        }

        let dq0 = skin_dqs[v.bone0 as usize];
        let ref_real = dq0.real;
        let mut sum_real = quat_to_vec4(dq0.real) * v.weight0;
        let mut sum_dual = quat_to_vec4(dq0.dual) * v.weight0;

        if v.link_count >= 2 && v.weight1 > 1e-6 && v.bone1 >= 0 && (v.bone1 as usize) < skin_dqs.len()
        {
            let dq1 = skin_dqs[v.bone1 as usize];
            let s1 = if ref_real.dot(dq1.real) < 0.0 {
                -v.weight1
            } else {
                v.weight1
            };
            sum_real += quat_to_vec4(dq1.real) * s1;
            sum_dual += quat_to_vec4(dq1.dual) * s1;
        }

        if v.link_count >= 3 && v.weight2 > 1e-6 && v.bone2 >= 0 && (v.bone2 as usize) < skin_dqs.len()
        {
            let dq2 = skin_dqs[v.bone2 as usize];
            let s2 = if ref_real.dot(dq2.real) < 0.0 {
                -v.weight2
            } else {
                v.weight2
            };
            sum_real += quat_to_vec4(dq2.real) * s2;
            sum_dual += quat_to_vec4(dq2.dual) * s2;
        }

        let blended =
            DualQuaternion::new(vec4_to_quat(sum_real), vec4_to_quat(sum_dual)).normalized();
        (blended.transform_point(v.position), blended.transform_normal(v.normal))
    }

    /// Transforms a single [`RetargetedVertex`] by the evaluated pose using strict Source Engine
    /// 3-weight Linear Blend Skinning (`w0*M[b0] + w1*M[b1] + w2*M[b2]`).
    /// Matches Valve studio render shader skinning 1:1 for True-MDL compiled previews.
    pub fn skin_vertex_lbs(v: &RetargetedVertex, skin_matrices: &[Mat4]) -> (Vec3, Vec3) {
        if v.bone0 < 0 || (v.bone0 as usize) >= skin_matrices.len() {
            return (v.position, v.normal);
        }

        let w0 = v.weight0;
        let mut m = scale_mat4(skin_matrices[v.bone0 as usize], w0);
        let mut total_w = w0;

        if v.link_count >= 2
            && v.weight1 > 1e-6
            && v.bone1 >= 0
            && (v.bone1 as usize) < skin_matrices.len()
        {
            m = add_mat4(m, scale_mat4(skin_matrices[v.bone1 as usize], v.weight1));
            total_w += v.weight1;
        }

        if v.link_count >= 3
            && v.weight2 > 1e-6
            && v.bone2 >= 0
            && (v.bone2 as usize) < skin_matrices.len()
        {
            m = add_mat4(m, scale_mat4(skin_matrices[v.bone2 as usize], v.weight2));
            total_w += v.weight2;
        }

        if total_w > 1e-6 && (total_w - 1.0).abs() > 1e-4 {
            m = scale_mat4(m, 1.0 / total_w);
        }

        let pos = m.transform_point3(v.position);
        let raw_norm = m.transform_vector3(v.normal);
        let n_len_sq = raw_norm.length_squared();
        let norm = if n_len_sq > 1e-10 && n_len_sq.is_finite() {
            raw_norm / n_len_sq.sqrt()
        } else {
            v.normal
        };

        (pos, norm)
    }

    /// Unified vertex skinning entry point dispatching between Source-accurate 3-weight LBS
    /// (compiled True-MDL previews) and DQS (pre-compile previews).
    #[inline]
    pub fn skin_vertex(
        v: &RetargetedVertex,
        skin_matrices: &[Mat4],
        skin_dqs: &[DualQuaternion],
        use_lbs: bool,
    ) -> (Vec3, Vec3) {
        if use_lbs {
            Self::skin_vertex_lbs(v, skin_matrices)
        } else {
            Self::skin_vertex_dqs(v, skin_dqs)
        }
    }

    /// Unified vertex skinning entry point taking an [`EvaluatedSkeletonPose`].
    #[inline]
    pub fn skin_vertex_with_pose(
        v: &RetargetedVertex,
        pose: &EvaluatedSkeletonPose,
        use_lbs: bool,
    ) -> (Vec3, Vec3) {
        Self::skin_vertex(
            v,
            &pose.bone_skin_matrices,
            &pose.bone_skin_dual_quaternions,
            use_lbs,
        )
    }

    /// Rigidly mounts a [`SourceWeaponMesh`] onto `ValveBiped.weapon_bone` (or an explicit
    /// attachment world matrix) and returns world-space triangle vertices.
    pub fn mount_weapon_mesh(
        weapon: &SourceWeaponMesh,
        mount_world: Mat4,
    ) -> Vec<SourceWeaponVertex> {
        let mut output = Vec::with_capacity(weapon.triangle_vertices.len());
        for v in &weapon.triangle_vertices {
            let p = mount_world.transform_point3(v.position);
            let mut n = mount_world.transform_vector3(v.normal);
            let n_len_sq = n.length_squared();
            if n_len_sq > 1e-8 && n_len_sq.is_finite() {
                n /= n_len_sq.sqrt();
            }
            output.push(SourceWeaponVertex::new(p, n, v.uv));
        }
        output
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

#[inline]
fn slerp_shortest(a: Quat, b: Quat, t: f32) -> Quat {
    let a = normalize_quat_or_identity(a);
    let mut b = normalize_quat_or_identity(b);
    if a.dot(b) < 0.0 {
        b = -b;
    }
    normalize_quat_or_identity(a.slerp(b, t.clamp(0.0, 1.0)))
}

#[inline]
fn quat_to_vec4(q: Quat) -> Vec4 {
    Vec4::new(q.x, q.y, q.z, q.w)
}

#[inline]
fn vec4_to_quat(v: Vec4) -> Quat {
    Quat::from_xyzw(v.x, v.y, v.z, v.w)
}

#[inline]
fn lerp_f32(a: f32, b: f32, t: f32) -> f32 {
    a + (b - a) * t
}

#[inline]
fn invert_mat4_checked(m: Mat4) -> Option<Mat4> {
    let det = m.determinant();
    if !det.is_finite() || det.abs() < 1e-10 {
        None
    } else {
        let inv = m.inverse();
        if inv.is_finite() {
            Some(inv)
        } else {
            None
        }
    }
}

#[inline]
fn scale_mat4(m: Mat4, s: f32) -> Mat4 {
    Mat4::from_cols(m.x_axis * s, m.y_axis * s, m.z_axis * s, m.w_axis * s)
}

#[inline]
fn add_mat4(a: Mat4, b: Mat4) -> Mat4 {
    Mat4::from_cols(
        a.x_axis + b.x_axis,
        a.y_axis + b.y_axis,
        a.z_axis + b.z_axis,
        a.w_axis + b.w_axis,
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::f32::consts::FRAC_PI_2;

    use crate::exporters::RetargetedBoneConstraintSource;
    use crate::models::SurvivorId;
    use crate::source_engine::{
        SourceMdlAxisInterpBone, SourceMdlQuatInterpTrigger,
    };

    fn make_smd_bone(
        id: i32,
        name: &str,
        parent_id: i32,
        local_pos: Vec3,
        local_rot: Quat,
        parent_world: Mat4,
    ) -> SmdBone {
        let local_matrix = Mat4::from_rotation_translation(local_rot, local_pos);
        let world_matrix = if parent_id >= 0 {
            parent_world * local_matrix
        } else {
            local_matrix
        };
        SmdBone {
            id,
            name: name.to_owned(),
            parent_id,
            local_position: local_pos,
            local_rotation_euler: Vec3::ZERO,
            local_matrix,
            world_matrix,
            ..Default::default()
        }
    }

    fn build_three_bone_chain(
        root_pos: Vec3,
        child_offset: Vec3,
        tip_offset: Vec3,
    ) -> Vec<SmdBone> {
        let b0 = make_smd_bone(0, "Root", -1, root_pos, Quat::IDENTITY, Mat4::IDENTITY);
        let b1 = make_smd_bone(1, "Mid", 0, child_offset, Quat::IDENTITY, b0.world_matrix);
        let b2 = make_smd_bone(2, "Tip", 1, tip_offset, Quat::IDENTITY, b1.world_matrix);
        vec![b0, b1, b2]
    }

    fn assert_vec3_near(a: Vec3, b: Vec3, eps: f32) {
        assert!(
            (a - b).length() <= eps,
            "expected {a:?} near {b:?} (diff={})",
            (a - b).length()
        );
    }

    fn assert_mat4_near(a: Mat4, b: Mat4, eps: f32) {
        for col in 0..4 {
            let diff = (a.col(col) - b.col(col)).length();
            assert!(
                diff <= eps,
                "mat4 column {col} mismatch: a={a:?}, b={b:?}, diff={diff}"
            );
        }
    }

    #[test]
    fn rest_pose_produces_identity_skinning_matrices_and_dqs() {
        let mut model = RetargetedModel::for_survivor(SurvivorId::Zoey);
        let chain = build_three_bone_chain(
            Vec3::new(0.0, 0.0, 36.0),
            Vec3::new(0.0, 0.0, 12.0),
            Vec3::new(10.0, 0.0, 0.0),
        );
        model.reference_skeleton = chain.clone();
        model.proportion_skeleton = chain.clone();

        let empty_poses = HashMap::new();
        let evaluated = SourcePoseEvaluator::evaluate_pose(&model, &empty_poses, "BindPose", false);

        assert_eq!(evaluated.bone_world_matrices.len(), 3);
        for i in 0..3 {
            assert_mat4_near(evaluated.bone_skin_matrices[i], Mat4::IDENTITY, 1e-5);
            assert_mat4_near(evaluated.bone_world_matrices[i], chain[i].world_matrix, 1e-5);
        }

        // Skinning a vertex in bind pose leaves it unchanged for both LBS and DQS
        let v = RetargetedVertex {
            position: Vec3::new(5.0, 1.0, 48.0),
            normal: Vec3::Y,
            uv: glam::Vec2::ZERO,
            bone0: 1,
            bone1: 2,
            bone2: 0,
            weight0: 0.6,
            weight1: 0.4,
            weight2: 0.0,
            link_count: 2,
        };
        let (p_lbs, n_lbs) = SourcePoseEvaluator::skin_vertex_with_pose(&v, &evaluated, true);
        let (p_dqs, n_dqs) = SourcePoseEvaluator::skin_vertex_with_pose(&v, &evaluated, false);
        assert_vec3_near(p_lbs, v.position, 1e-4);
        assert_vec3_near(n_lbs, v.normal, 1e-4);
        assert_vec3_near(p_dqs, v.position, 1e-4);
        assert_vec3_near(n_dqs, v.normal, 1e-4);
    }

    #[test]
    fn animated_hierarchy_and_proportion_predelta_match_exact_world_transforms() {
        let mut model = RetargetedModel::for_survivor(SurvivorId::Zoey);
        // Reference skeleton: Mid at +10 Z, Tip at +10 X
        model.reference_skeleton = build_three_bone_chain(
            Vec3::new(0.0, 0.0, 30.0),
            Vec3::new(0.0, 0.0, 10.0),
            Vec3::new(10.0, 0.0, 0.0),
        );
        // Proportion skeleton (shorter/custom avatar): Mid at +8 Z, Tip at +7 X
        model.proportion_skeleton = build_three_bone_chain(
            Vec3::new(0.0, 0.0, 26.0),
            Vec3::new(0.0, 0.0, 8.0),
            Vec3::new(7.0, 0.0, 0.0),
        );

        // Animation rotates Mid by +90° around Z (keeping vanilla local positions)
        let rot_z90 = Quat::from_rotation_z(FRAC_PI_2);
        let anim = HashMap::from([
            (
                "Root".to_owned(),
                SourceBonePose::new(Vec3::new(0.0, 0.0, 30.0), Quat::IDENTITY),
            ),
            (
                "Mid".to_owned(),
                SourceBonePose::new(Vec3::new(0.0, 0.0, 10.0), rot_z90),
            ),
            (
                "Tip".to_owned(),
                SourceBonePose::new(Vec3::new(10.0, 0.0, 0.0), Quat::IDENTITY),
            ),
        ]);

        // With proportion trick enabled:
        // Root world = (0, 0, 26)
        // Mid world = (0, 0, 26 + 8) = (0, 0, 34) with +90° Z rotation
        // Tip local = (7, 0, 0), rotated +90° Z => world offset (0, 7, 0) => Tip world = (0, 7, 34)
        let posed = SourcePoseEvaluator::evaluate_pose(&model, &anim, "TestAnim", true);
        assert_vec3_near(
            posed.get_bone_world("Root").unwrap().w_axis.truncate(),
            Vec3::new(0.0, 0.0, 26.0),
            1e-4,
        );
        assert_vec3_near(
            posed.get_bone_world("Mid").unwrap().w_axis.truncate(),
            Vec3::new(0.0, 0.0, 34.0),
            1e-4,
        );
        assert_vec3_near(
            posed.get_bone_world("Tip").unwrap().w_axis.truncate(),
            Vec3::new(0.0, 7.0, 34.0),
            1e-4,
        );

        // A vertex rigidly bound to Tip at bind-pose Tip world (7, 0, 34) moves to (0, 7, 34).
        let v = RetargetedVertex {
            position: Vec3::new(7.0, 0.0, 34.0),
            normal: Vec3::X,
            uv: glam::Vec2::ZERO,
            bone0: 2,
            weight0: 1.0,
            link_count: 1,
            ..Default::default()
        };
        let (p_lbs, n_lbs) = SourcePoseEvaluator::skin_vertex_with_pose(&v, &posed, true);
        let (p_dqs, n_dqs) = SourcePoseEvaluator::skin_vertex_with_pose(&v, &posed, false);
        assert_vec3_near(p_lbs, Vec3::new(0.0, 7.0, 34.0), 1e-4);
        assert_vec3_near(n_lbs, Vec3::Y, 1e-4);
        assert_vec3_near(p_dqs, Vec3::new(0.0, 7.0, 34.0), 1e-4);
        assert_vec3_near(n_dqs, Vec3::Y, 1e-4);

        // Verify compiled_proportion_deltas path matches identically
        let mut compiled_model = model.clone();
        compiled_model.compiled_proportion_deltas = HashMap::from([
            (
                "Root".to_owned(),
                SourceBonePose::new(Vec3::new(0.0, 0.0, -4.0), Quat::IDENTITY),
            ),
            (
                "Mid".to_owned(),
                SourceBonePose::new(Vec3::new(0.0, 0.0, -2.0), Quat::IDENTITY),
            ),
            (
                "Tip".to_owned(),
                SourceBonePose::new(Vec3::new(-3.0, 0.0, 0.0), Quat::IDENTITY),
            ),
        ]);
        let posed_compiled =
            SourcePoseEvaluator::evaluate_pose(&compiled_model, &anim, "CompiledProp", true);
        assert_vec3_near(
            posed_compiled.get_bone_world("Tip").unwrap().w_axis.truncate(),
            Vec3::new(0.0, 7.0, 34.0),
            1e-4,
        );
    }

    #[test]
    fn procedural_quat_interp_and_axis_interp_evaluate_accurately() {
        let mut model = RetargetedModel::for_survivor(SurvivorId::Zoey);
        let b0 = make_smd_bone(0, "Control", -1, Vec3::ZERO, Quat::IDENTITY, Mat4::IDENTITY);
        let b1 = make_smd_bone(
            1,
            "HelperQuat",
            0,
            Vec3::new(1.0, 0.0, 0.0),
            Quat::IDENTITY,
            b0.world_matrix,
        );
        let b2 = make_smd_bone(
            2,
            "HelperAxis",
            0,
            Vec3::new(0.0, 1.0, 0.0),
            Quat::IDENTITY,
            b0.world_matrix,
        );
        model.proportion_skeleton = vec![b0, b1, b2];
        model.reference_skeleton = model.proportion_skeleton.clone();

        let trig_rot = Quat::from_rotation_z(FRAC_PI_2);
        let helper_target_rot = Quat::from_rotation_z(FRAC_PI_2 * 0.5);

        let make_mdl_bone = |id: i32, name: &str, parent_id: i32| SourceMdlBone {
            id,
            name: name.to_owned(),
            parent_id,
            local_position: Vec3::ZERO,
            local_quaternion: Quat::IDENTITY,
            local_euler: Vec3::ZERO,
            pos_scale: Vec3::ONE,
            rot_scale: Vec3::ONE,
            pose_to_bone: [
                1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0,
            ],
            q_alignment: Quat::IDENTITY,
            flags: 0,
            proc_type: StudioProcType::NONE,
            quat_interp: None,
            axis_interp: None,
            jiggle_bone: None,
        };

        let m0 = make_mdl_bone(0, "Control", -1);
        let mut m1 = make_mdl_bone(1, "HelperQuat", 0);
        m1.proc_type = StudioProcType::QUAT_INTERP;
        m1.local_position = Vec3::new(1.0, 0.0, 0.0);
        m1.quat_interp = Some(SourceMdlQuatInterpBone {
            control_bone_id: 0,
            triggers: vec![SourceMdlQuatInterpTrigger {
                inv_tolerance: 1.0 / 0.5,
                trigger: trig_rot,
                pos: Vec3::new(2.0, 3.0, 0.0),
                quat: helper_target_rot,
            }],
        });

        let mut m2 = make_mdl_bone(2, "HelperAxis", 0);
        m2.proc_type = StudioProcType::AXIS_INTERP;
        m2.axis_interp = Some(SourceMdlAxisInterpBone {
            control_bone_id: 0,
            axis: 0, // +X axis of Control: when Control rotates +90° Z, its +X axis points +Y -> weight[2] = 1.0
            pos: [
                Vec3::ZERO,
                Vec3::ZERO,
                Vec3::new(0.0, 5.0, 2.0), // index 2 = +Y
                Vec3::ZERO,
                Vec3::ZERO,
                Vec3::ZERO,
            ],
            quat: [Quat::IDENTITY; 6],
        });

        model.procedural_bones = vec![m0, m1, m2];

        let anim = HashMap::from([("Control".to_owned(), SourceBonePose::new(Vec3::ZERO, trig_rot))]);
        let evaluated = SourcePoseEvaluator::evaluate_pose(&model, &anim, "ProcTest", false);

        // HelperQuat local pos is (2, 3, 0); Control rotated +90° Z maps (2, 3, 0) -> (-3, 2, 0).
        assert_vec3_near(
            evaluated.bone_world_matrices[1].w_axis.truncate(),
            Vec3::new(-3.0, 2.0, 0.0),
            1e-4,
        );
        // HelperAxis local pos is (0, 5, 2); Control rotated +90° Z maps (0, 5, 2) -> (-5, 0, 2).
        assert_vec3_near(
            evaluated.bone_world_matrices[2].w_axis.truncate(),
            Vec3::new(-5.0, 0.0, 2.0),
            1e-4,
        );
    }

    #[test]
    fn parent_constraint_and_jiggle_stepper_hook_integrate_cleanly() {
        struct OffsetStepper(Vec3);
        impl JiggleBoneStepper for OffsetStepper {
            fn step(
                &mut self,
                _bones: &[SmdBone],
                _mdl_bones: &[SourceMdlBone],
                _local_mats: &mut [Mat4],
                posed_world: &mut [Mat4],
                _dt: f32,
            ) {
                if let Some(last) = posed_world.last_mut() {
                    last.w_axis += self.0.extend(0.0);
                }
            }
        }

        let mut model = RetargetedModel::for_survivor(SurvivorId::Zoey);
        let driver = make_smd_bone(0, "Driver", -1, Vec3::ZERO, Quat::IDENTITY, Mat4::IDENTITY);
        let driven = make_smd_bone(
            1,
            "Driven",
            -1,
            Vec3::new(2.0, 0.0, 0.0),
            Quat::IDENTITY,
            Mat4::IDENTITY,
        );
        model.proportion_skeleton = vec![driver, driven];
        model.reference_skeleton = model.proportion_skeleton.clone();
        model.bone_constraints.push(RetargetedBoneConstraint {
            constraint_type: BoneConstraintType::Parent,
            target_bone_id: 1,
            global_weight: 1.0,
            affects_position_x: true,
            affects_position_y: true,
            affects_position_z: true,
            affects_rotation_x: true,
            affects_rotation_y: true,
            affects_rotation_z: true,
            sources: vec![RetargetedBoneConstraintSource {
                bone_id: 0,
                weight: 1.0,
            }],
        });

        let anim = HashMap::from([(
            "Driver".to_owned(),
            SourceBonePose::new(Vec3::new(0.0, 10.0, 0.0), Quat::from_rotation_z(FRAC_PI_2)),
        )]);

        let mut stepper = OffsetStepper(Vec3::new(0.0, 0.0, -1.5));
        let evaluated = SourcePoseEvaluator::evaluate_pose_with_jiggle(
            &model,
            &anim,
            "ConstraintAndJiggle",
            false,
            Some(&mut stepper),
            1.0 / 60.0,
        );

        // Parent constraint moves Driven from (2,0,0) rotated +90° Z around Driver + (0,10,0) => (0,12,0),
        // then jiggle stepper offsets Z by -1.5 => (0, 12, -1.5).
        assert_vec3_near(
            evaluated.bone_world_matrices[1].w_axis.truncate(),
            Vec3::new(0.0, 12.0, -1.5),
            1e-4,
        );
    }

    #[test]
    fn pose_to_bone_palette_and_weapon_mounting_work() {
        let m = Mat4::from_rotation_translation(
            Quat::from_rotation_z(FRAC_PI_2),
            Vec3::new(5.0, -3.0, 40.0),
        );
        let inv = m.inverse();
        let p2b = [
            inv.x_axis.x,
            inv.y_axis.x,
            inv.z_axis.x,
            inv.w_axis.x,
            inv.x_axis.y,
            inv.y_axis.y,
            inv.z_axis.y,
            inv.w_axis.y,
            inv.x_axis.z,
            inv.y_axis.z,
            inv.z_axis.z,
            inv.w_axis.z,
        ];
        let mdl_bone = SourceMdlBone {
            id: 0,
            name: "ValveBiped.weapon_bone".to_owned(),
            parent_id: -1,
            local_position: Vec3::ZERO,
            local_quaternion: Quat::IDENTITY,
            local_euler: Vec3::ZERO,
            pos_scale: Vec3::ONE,
            rot_scale: Vec3::ONE,
            pose_to_bone: p2b,
            q_alignment: Quat::IDENTITY,
            flags: 0,
            proc_type: 0,
            quat_interp: None,
            axis_interp: None,
            jiggle_bone: None,
        };

        let palette = SourcePoseEvaluator::compute_skin_palette_from_pose_to_bone(&[mdl_bone], &[m]);
        assert_mat4_near(palette[0], Mat4::IDENTITY, 1e-5);

        let pistol = BuiltinPoseLibrary::build_procedural_weapon_mesh(PreviewPoseKind::Pistol);
        let mounted = SourcePoseEvaluator::mount_weapon_mesh(&pistol, m);
        assert_eq!(mounted.len(), pistol.triangle_vertices.len());
        assert_vec3_near(
            mounted[0].position,
            m.transform_point3(pistol.triangle_vertices[0].position),
            1e-4,
        );
    }
}
