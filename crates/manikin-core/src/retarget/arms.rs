//! Arm, wrist, and 30-phalanx finger pose retargeting, general geometric virtual limb driver
//! binding (Rules A-D), and top-down pose retargeting delta orchestration with Unity/VRC
//! constraint propagation.

use std::collections::{HashMap, HashSet};

use glam::{Mat4, Quat, Vec3};

use crate::math::{
    build_basis_from_x_and_z_hint, create_from_to_rotation, extract_rotation_matrix, DEG_TO_RAD,
    RAD_TO_DEG,
};
use crate::models::{
    AvatarScene, BoneConstraintSourceSpec, BoneConstraintSpec, BoneConstraintType, HumanoidBone,
    PhysBoneColliderSpec, SmdBone,
};
use crate::retarget::bones::resolve_nearest_core_ancestor;
use crate::retarget::dqs::{
    compute_rigid_delta, compute_rigid_delta_from_rotation, is_near_identity_matrix,
    mask_constraint_rotation_axes,
};
use crate::retarget::find_bone_by_name;
use crate::retarget::legs::retarget_leg_chain;

const ENVELOPE_MARGIN_INCHES: f32 = 3.0;

/// Computes the target survivor's reference upper-arm downward drop angle (degrees) from
/// `ValveBiped.Bip01_L_UpperArm -> ValveBiped.Bip01_L_Forearm`.
pub fn compute_reference_arm_drop_degrees(
    ref_skeleton: &[SmdBone],
    ref_name_map: &HashMap<String, usize>,
) -> f32 {
    if let (Some(lu), Some(lf)) = (
        find_bone_by_name(ref_skeleton, ref_name_map, "ValveBiped.Bip01_L_UpperArm"),
        find_bone_by_name(ref_skeleton, ref_name_map, "ValveBiped.Bip01_L_Forearm"),
    ) {
        let v = lf.world_position() - lu.world_position();
        return (-v.z).atan2(v.x.abs().max(0.01)) * RAD_TO_DEG;
    }
    70.0
}

/// Computes the source avatar's bind-pose upper-arm downward drop angle (degrees) from
/// `LeftUpperArm -> LeftLowerArm` in Source Z-up coordinates.
pub fn compute_avatar_arm_drop_degrees(scene: &AvatarScene, world_pos: &[Vec3]) -> f32 {
    let lu = scene
        .bones
        .iter()
        .find(|b| b.humanoid_role == HumanoidBone::LeftUpperArm);
    let lf = scene
        .bones
        .iter()
        .find(|b| b.humanoid_role == HumanoidBone::LeftLowerArm);
    if let (Some(lu), Some(lf)) = (lu, lf) {
        let lu_idx = lu.index as usize;
        let lf_idx = lf.index as usize;
        if lu_idx < world_pos.len() && lf_idx < world_pos.len() {
            let v = world_pos[lf_idx] - world_pos[lu_idx];
            return (-v.z).atan2(v.x.abs().max(0.01)) * RAD_TO_DEG;
        }
    }
    0.0
}

/// Retargets one arm chain (`UpperArm -> Forearm -> Hand -> 15 finger phalanges`) top-down onto
/// ValveBiped's reference pose with optional `user_arm_fold_angle_deg` (`[-35, +35]` deg).
#[allow(clippy::too_many_arguments)]
pub fn retarget_arm_chain(
    is_left: bool,
    role_to_bone: &HashMap<HumanoidBone, usize>,
    children_map: &HashMap<usize, Vec<usize>>,
    world_pos: &[Vec3],
    ref_skeleton: &[SmdBone],
    ref_name_map: &HashMap<String, usize>,
    user_arm_fold_angle_deg: f32,
    mesh_min: Vec3,
    mesh_max: Vec3,
    deltas: &mut [Mat4],
    retargeted_bones: &mut HashSet<usize>,
    warnings: Option<&mut Vec<String>>,
) {
    let (upper_role, lower_role, hand_role, side_prefix) = if is_left {
        (
            HumanoidBone::LeftUpperArm,
            HumanoidBone::LeftLowerArm,
            HumanoidBone::LeftHand,
            "ValveBiped.Bip01_L_",
        )
    } else {
        (
            HumanoidBone::RightUpperArm,
            HumanoidBone::RightLowerArm,
            HumanoidBone::RightHand,
            "ValveBiped.Bip01_R_",
        )
    };

    let Some(&upper_idx) = role_to_bone.get(&upper_role) else {
        return;
    };
    let Some(ref_upper) =
        find_bone_by_name(ref_skeleton, ref_name_map, &format!("{side_prefix}UpperArm"))
    else {
        return;
    };

    let upper_orig_pos = world_pos[upper_idx];
    let has_envelope = mesh_min.x.is_finite() && mesh_max.x.is_finite();
    let pivot_in_bounds = !has_envelope
        || (upper_orig_pos.x >= mesh_min.x - ENVELOPE_MARGIN_INCHES
            && upper_orig_pos.x <= mesh_max.x + ENVELOPE_MARGIN_INCHES
            && upper_orig_pos.z >= mesh_min.z - ENVELOPE_MARGIN_INCHES
            && upper_orig_pos.z <= mesh_max.z + ENVELOPE_MARGIN_INCHES);
    if !pivot_in_bounds {
        if let Some(w) = warnings {
            w.push(format!(
                "Skipped {} retarget because bone pivot ({:.1}, {:.1}) fell outside mesh envelope.",
                if is_left {
                    "LeftUpperArm"
                } else {
                    "RightUpperArm"
                },
                upper_orig_pos.x,
                upper_orig_pos.z
            ));
        }
        return;
    }

    let user_fold_rad = user_arm_fold_angle_deg.clamp(-35.0, 35.0) * DEG_TO_RAD;
    let user_fold_rot = if user_fold_rad.abs() > 1e-5 {
        Mat4::from_rotation_y(if is_left {
            user_fold_rad
        } else {
            -user_fold_rad
        })
    } else {
        Mat4::IDENTITY
    };

    let lower_idx_opt = role_to_bone.get(&lower_role).copied();
    let hand_idx_opt = role_to_bone.get(&hand_role).copied();

    // 1. UpperArm swing-only minimum-arc rotation (avoids artificial arm roll twist that flips sleeves / weapon_bone)
    let upper_dir = match lower_idx_opt {
        Some(li) if world_pos[li].distance_squared(upper_orig_pos) > 1e-5 => {
            (world_pos[li] - upper_orig_pos).normalize()
        }
        _ => {
            if is_left {
                Vec3::X
            } else {
                -Vec3::X
            }
        }
    };
    let ref_upper_rot = user_fold_rot * extract_rotation_matrix(ref_upper.world_matrix);
    let mut target_upper_dir = ref_upper_rot.x_axis.truncate();
    if lower_idx_opt.is_some() {
        if let Some(ref_lower_for_dir) =
            find_bone_by_name(ref_skeleton, ref_name_map, &format!("{side_prefix}Forearm"))
        {
            if ref_lower_for_dir
                .world_position()
                .distance_squared(ref_upper.world_position())
                > 1e-5
            {
                target_upper_dir = user_fold_rot
                    .transform_vector3(
                        ref_lower_for_dir.world_position() - ref_upper.world_position(),
                    )
                    .normalize();
            }
        }
    }
    let upper_swing_q = create_from_to_rotation(upper_dir, target_upper_dir);
    let upper_delta_rot = Mat4::from_quat(upper_swing_q);
    let upper_target_pos = upper_orig_pos;

    deltas[upper_idx] =
        compute_rigid_delta_from_rotation(upper_delta_rot, upper_orig_pos, upper_target_pos);
    retargeted_bones.insert(upper_idx);

    let (Some(lower_idx), Some(ref_lower)) = (
        lower_idx_opt,
        find_bone_by_name(ref_skeleton, ref_name_map, &format!("{side_prefix}Forearm")),
    ) else {
        return;
    };

    // 2. Forearm swing-only minimum-arc rotation on top of UpperArm swing
    let lower_orig_pos = world_pos[lower_idx];
    let lower_dir = match hand_idx_opt {
        Some(hi) if world_pos[hi].distance_squared(lower_orig_pos) > 1e-5 => {
            (world_pos[hi] - lower_orig_pos).normalize()
        }
        _ => upper_dir,
    };
    let ref_lower_rot = user_fold_rot * extract_rotation_matrix(ref_lower.world_matrix);
    let mut target_lower_dir = ref_lower_rot.x_axis.truncate();
    if hand_idx_opt.is_some() {
        if let Some(ref_hand_for_dir) =
            find_bone_by_name(ref_skeleton, ref_name_map, &format!("{side_prefix}Hand"))
        {
            if ref_hand_for_dir
                .world_position()
                .distance_squared(ref_lower.world_position())
                > 1e-5
            {
                target_lower_dir = user_fold_rot
                    .transform_vector3(
                        ref_hand_for_dir.world_position() - ref_lower.world_position(),
                    )
                    .normalize();
            }
        }
    }
    let lower_dir_after_upper = upper_delta_rot.transform_vector3(lower_dir);
    let lower_swing_q = create_from_to_rotation(lower_dir_after_upper, target_lower_dir);
    let lower_delta_rot = Mat4::from_quat(lower_swing_q) * upper_delta_rot;
    let lower_target_pos =
        upper_target_pos + upper_delta_rot.transform_vector3(lower_orig_pos - upper_orig_pos);

    deltas[lower_idx] =
        compute_rigid_delta_from_rotation(lower_delta_rot, lower_orig_pos, lower_target_pos);
    retargeted_bones.insert(lower_idx);

    let (Some(hand_idx), Some(ref_hand)) = (
        hand_idx_opt,
        find_bone_by_name(ref_skeleton, ref_name_map, &format!("{side_prefix}Hand")),
    ) else {
        return;
    };

    // 3. Hand anatomical basis (+X wrist -> middle/avg finger knuckle, +Z across knuckles matching ValveBiped palm)
    let hand_orig_pos = world_pos[hand_idx];
    let (idx_role, mid_role, ring_role, pinky_role) = if is_left {
        (
            HumanoidBone::LeftIndexProximal,
            HumanoidBone::LeftMiddleProximal,
            HumanoidBone::LeftRingProximal,
            HumanoidBone::LeftLittleProximal,
        )
    } else {
        (
            HumanoidBone::RightIndexProximal,
            HumanoidBone::RightMiddleProximal,
            HumanoidBone::RightRingProximal,
            HumanoidBone::RightLittleProximal,
        )
    };

    let idx_bone = role_to_bone.get(&idx_role).copied();
    let mid_bone = role_to_bone.get(&mid_role).copied();
    let ring_bone = role_to_bone.get(&ring_role).copied();
    let pinky_bone = role_to_bone.get(&pinky_role).copied();

    let mut hand_x = lower_dir;
    if let Some(mb) = mid_bone {
        if world_pos[mb].distance_squared(hand_orig_pos) > 1e-5 {
            hand_x = (world_pos[mb] - hand_orig_pos).normalize();
        }
    } else {
        let mut knuckle_avg = Vec3::ZERO;
        let mut k_count = 0;
        for b_opt in [idx_bone, ring_bone, pinky_bone] {
            if let Some(b) = b_opt {
                knuckle_avg += world_pos[b];
                k_count += 1;
            }
        }
        if k_count > 0 {
            let diff = (knuckle_avg / k_count as f32) - hand_orig_pos;
            if diff.length_squared() > 1e-5 {
                hand_x = diff.normalize();
            }
        }
    }

    // ValveBiped Left Hand +Z points pinky -> index; Right Hand +Z points index -> pinky
    let mut hand_z_hint = if is_left { -Vec3::Y } else { Vec3::Y };
    if let (Some(ib), Some(pb)) = (idx_bone, pinky_bone) {
        if world_pos[ib].distance_squared(world_pos[pb]) > 1e-5 {
            hand_z_hint = if is_left {
                world_pos[ib] - world_pos[pb]
            } else {
                world_pos[pb] - world_pos[ib]
            };
        }
    } else if let (Some(ib), Some(rb)) = (idx_bone, ring_bone) {
        if world_pos[ib].distance_squared(world_pos[rb]) > 1e-5 {
            hand_z_hint = if is_left {
                world_pos[ib] - world_pos[rb]
            } else {
                world_pos[rb] - world_pos[ib]
            };
        }
    } else if let (Some(ib), Some(mb)) = (idx_bone, mid_bone) {
        if world_pos[ib].distance_squared(world_pos[mb]) > 1e-5 {
            hand_z_hint = if is_left {
                world_pos[ib] - world_pos[mb]
            } else {
                world_pos[mb] - world_pos[ib]
            };
        }
    }

    let hand_orig_rot = build_basis_from_x_and_z_hint(hand_x, hand_z_hint);
    let hand_target_rot = user_fold_rot * extract_rotation_matrix(ref_hand.world_matrix);
    let hand_target_pos =
        lower_target_pos + lower_delta_rot.transform_vector3(hand_orig_pos - lower_orig_pos);

    deltas[hand_idx] = compute_rigid_delta(
        hand_orig_rot,
        hand_orig_pos,
        hand_target_rot,
        hand_target_pos,
    );
    retargeted_bones.insert(hand_idx);

    let hand_orig_y = hand_orig_rot.y_axis.truncate();
    let hand_orig_z = hand_orig_rot.z_axis.truncate();

    // 4. All 5 fingers (15 phalanges per hand, 30 total) retargeted top-down to reference natural half-grip curl
    let finger_chains: [(HumanoidBone, HumanoidBone, HumanoidBone, &str, bool); 5] = if is_left {
        [
            (
                HumanoidBone::LeftThumbProximal,
                HumanoidBone::LeftThumbIntermediate,
                HumanoidBone::LeftThumbDistal,
                "Finger0",
                true,
            ),
            (
                HumanoidBone::LeftIndexProximal,
                HumanoidBone::LeftIndexIntermediate,
                HumanoidBone::LeftIndexDistal,
                "Finger1",
                false,
            ),
            (
                HumanoidBone::LeftMiddleProximal,
                HumanoidBone::LeftMiddleIntermediate,
                HumanoidBone::LeftMiddleDistal,
                "Finger2",
                false,
            ),
            (
                HumanoidBone::LeftRingProximal,
                HumanoidBone::LeftRingIntermediate,
                HumanoidBone::LeftRingDistal,
                "Finger3",
                false,
            ),
            (
                HumanoidBone::LeftLittleProximal,
                HumanoidBone::LeftLittleIntermediate,
                HumanoidBone::LeftLittleDistal,
                "Finger4",
                false,
            ),
        ]
    } else {
        [
            (
                HumanoidBone::RightThumbProximal,
                HumanoidBone::RightThumbIntermediate,
                HumanoidBone::RightThumbDistal,
                "Finger0",
                true,
            ),
            (
                HumanoidBone::RightIndexProximal,
                HumanoidBone::RightIndexIntermediate,
                HumanoidBone::RightIndexDistal,
                "Finger1",
                false,
            ),
            (
                HumanoidBone::RightMiddleProximal,
                HumanoidBone::RightMiddleIntermediate,
                HumanoidBone::RightMiddleDistal,
                "Finger2",
                false,
            ),
            (
                HumanoidBone::RightRingProximal,
                HumanoidBone::RightRingIntermediate,
                HumanoidBone::RightRingDistal,
                "Finger3",
                false,
            ),
            (
                HumanoidBone::RightLittleProximal,
                HumanoidBone::RightLittleIntermediate,
                HumanoidBone::RightLittleDistal,
                "Finger4",
                false,
            ),
        ]
    };

    for (p0, p1, p2, valve_prefix, is_thumb) in finger_chains {
        let roles = [p0, p1, p2];
        let valve_names = [
            format!("{side_prefix}{valve_prefix}"),
            format!("{side_prefix}{valve_prefix}1"),
            format!("{side_prefix}{valve_prefix}2"),
        ];

        let mut parent_orig_rot = hand_orig_rot;
        let mut parent_orig_pos = hand_orig_pos;
        let mut parent_target_rot = hand_target_rot;
        let mut parent_target_pos = hand_target_pos;
        let mut z_hint = if is_thumb {
            if is_left {
                -hand_orig_y
            } else {
                hand_orig_y
            }
        } else {
            hand_orig_z
        };
        let mut prev_x = hand_x;

        for j in 0..3 {
            let Some(&f_idx) = role_to_bone.get(&roles[j]) else {
                break;
            };
            let Some(ref_finger) = find_bone_by_name(ref_skeleton, ref_name_map, &valve_names[j])
            else {
                break;
            };

            let f_orig_pos = world_pos[f_idx];
            let mut f_x = prev_x;

            if j + 1 < 3 {
                if let Some(&next_idx) = role_to_bone.get(&roles[j + 1]) {
                    if world_pos[next_idx].distance_squared(f_orig_pos) > 1e-6 {
                        f_x = (world_pos[next_idx] - f_orig_pos).normalize();
                    }
                }
            } else if j == 2 {
                if let Some(tip_kids) = children_map.get(&f_idx) {
                    if let Some(&tip_idx) = tip_kids.first() {
                        if world_pos[tip_idx].distance_squared(f_orig_pos) > 1e-6 {
                            f_x = (world_pos[tip_idx] - f_orig_pos).normalize();
                        }
                    }
                }
            }
            if j == 0
                && is_thumb
                && f_x == prev_x
                && f_orig_pos.distance_squared(hand_orig_pos) > 1e-6
            {
                f_x = (f_orig_pos - hand_orig_pos).normalize();
            }

            let f_orig_rot = build_basis_from_x_and_z_hint(f_x, z_hint);
            let f_target_rot = user_fold_rot * extract_rotation_matrix(ref_finger.world_matrix);
            let f_local_in_parent = parent_orig_rot
                .transpose()
                .transform_vector3(f_orig_pos - parent_orig_pos);
            let f_target_pos =
                parent_target_pos + parent_target_rot.transform_vector3(f_local_in_parent);

            deltas[f_idx] = compute_rigid_delta(f_orig_rot, f_orig_pos, f_target_rot, f_target_pos);
            retargeted_bones.insert(f_idx);

            parent_orig_rot = f_orig_rot;
            parent_orig_pos = f_orig_pos;
            parent_target_rot = f_target_rot;
            parent_target_pos = f_target_pos;
            z_hint = f_orig_rot.z_axis.truncate();
            prev_x = f_x;
        }
    }
}

/// Builds per-source-bone rigid delta transforms `M_i` (in column-vector `glam::Mat4` form) for
/// top-down anatomical pose retargeting:
/// - Left & Right arms (`UpperArm -> Forearm -> Hand -> 30 finger phalanges`)
/// - Left & Right legs (`UpperLeg -> LowerLeg -> Foot -> Toe0`)
/// - Virtual limb driver & nearest retargeted ancestor propagation for unmapped bones
/// - 2-pass Unity/VRC Constraint (`Position` / `Parent` / `Rotation`) delta propagation
#[allow(clippy::too_many_arguments)]
pub fn build_top_down_pose_retarget_deltas(
    scene: &AvatarScene,
    world_pos: &[Vec3],
    ref_skeleton: &[SmdBone],
    ref_name_map: &HashMap<String, usize>,
    user_arm_fold_angle_deg: f32,
    mesh_min: Vec3,
    mesh_max: Vec3,
    mut warnings: Option<&mut Vec<String>>,
) -> Vec<Mat4> {
    let bone_count = scene.bones.len();
    let mut deltas = vec![Mat4::IDENTITY; bone_count];
    if bone_count == 0 {
        return deltas;
    }

    let mut role_to_bone: HashMap<HumanoidBone, usize> = HashMap::new();
    let mut children_map: HashMap<usize, Vec<usize>> = HashMap::new();
    for (idx, b) in scene.bones.iter().enumerate() {
        if b.humanoid_role != HumanoidBone::None {
            role_to_bone.entry(b.humanoid_role).or_insert(idx);
        }
        if b.parent_index >= 0 && (b.parent_index as usize) < bone_count {
            children_map
                .entry(b.parent_index as usize)
                .or_default()
                .push(idx);
        }
    }

    let mut retargeted_bones = HashSet::new();
    retarget_arm_chain(
        true,
        &role_to_bone,
        &children_map,
        world_pos,
        ref_skeleton,
        ref_name_map,
        user_arm_fold_angle_deg,
        mesh_min,
        mesh_max,
        &mut deltas,
        &mut retargeted_bones,
        warnings.as_deref_mut(),
    );
    retarget_arm_chain(
        false,
        &role_to_bone,
        &children_map,
        world_pos,
        ref_skeleton,
        ref_name_map,
        user_arm_fold_angle_deg,
        mesh_min,
        mesh_max,
        &mut deltas,
        &mut retargeted_bones,
        warnings,
    );
    retarget_leg_chain(
        true,
        &role_to_bone,
        world_pos,
        ref_skeleton,
        ref_name_map,
        mesh_min,
        mesh_max,
        &mut deltas,
        &mut retargeted_bones,
    );
    retarget_leg_chain(
        false,
        &role_to_bone,
        world_pos,
        ref_skeleton,
        ref_name_map,
        mesh_min,
        mesh_max,
        &mut deltas,
        &mut retargeted_bones,
    );

    // General geometric virtual limb driver map (co-located sleeve/TwistCancel siblings + parallel outfit limbs)
    let virtual_core_driver_by_src = build_virtual_limb_driver_map(scene, &role_to_bone);

    // Propagate nearest retargeted ancestor or virtual core driver delta to unmapped bones
    for i in 0..bone_count {
        if retargeted_bones.contains(&i) {
            continue;
        }
        let mut cur: i32 = i as i32;
        let mut guard = 0usize;
        while cur >= 0 && (cur as usize) < bone_count && guard < bone_count {
            guard += 1;
            let cu = cur as usize;
            if let Some(&driver_core_idx) = virtual_core_driver_by_src.get(&cu) {
                if retargeted_bones.contains(&driver_core_idx) {
                    deltas[i] = deltas[driver_core_idx];
                    break;
                }
            }
            if cu != i && retargeted_bones.contains(&cu) {
                deltas[i] = deltas[cu];
                break;
            }
            cur = scene.bones[cu].parent_index;
        }
    }

    // Stage 2: Propagate Unity/VRC Constraints (Position / Parent / Rotation) for any bone NOT already
    // retargeted directly by arm/leg chains (2 passes handle chained constraints).
    if !scene.constraints.is_empty() || !scene.rotation_constraints.is_empty() {
        let mut unified_constraints: Vec<BoneConstraintSpec> =
            Vec::with_capacity(scene.constraints.len() + scene.rotation_constraints.len());
        let mut covered_targets = HashSet::new();

        for con in &scene.constraints {
            if !matches!(
                con.kind,
                BoneConstraintType::Position
                    | BoneConstraintType::Parent
                    | BoneConstraintType::Rotation
            ) {
                continue;
            }
            if con.global_weight <= 1e-4 || con.sources.is_empty() {
                continue;
            }
            unified_constraints.push(con.clone());
            covered_targets.insert(con.target_bone_index);
        }
        for rc in &scene.rotation_constraints {
            if covered_targets.contains(&rc.target_bone_index) {
                continue;
            }
            if rc.global_weight <= 1e-4 || rc.sources.is_empty() {
                continue;
            }
            unified_constraints.push(BoneConstraintSpec {
                kind: BoneConstraintType::Rotation,
                target_bone_index: rc.target_bone_index,
                global_weight: rc.global_weight,
                affects_position_x: false,
                affects_position_y: false,
                affects_position_z: false,
                affects_rotation_x: rc.affects_x,
                affects_rotation_y: rc.affects_y,
                affects_rotation_z: rc.affects_z,
                sources: rc
                    .sources
                    .iter()
                    .map(|s| BoneConstraintSourceSpec {
                        bone_index: s.bone_index,
                        weight: s.weight,
                        translation_offset: Vec3::ZERO,
                        rotation_offset: Vec3::ZERO,
                    })
                    .collect(),
                ..Default::default()
            });
        }

        let mut constraint_driven = HashSet::new();
        for _pass in 0..2 {
            let mut newly_driven = HashSet::new();
            for con in &unified_constraints {
                if con.target_bone_index < 0 || (con.target_bone_index as usize) >= bone_count {
                    continue;
                }
                let target_idx = con.target_bone_index as usize;
                if retargeted_bones.contains(&target_idx) || constraint_driven.contains(&target_idx)
                {
                    continue;
                }
                if !is_near_identity_matrix(deltas[target_idx]) {
                    continue;
                }

                let global_w = con.global_weight.clamp(0.0, 1.0);
                let mut any_source_moved = false;

                if con.kind == BoneConstraintType::Position {
                    if !con.affects_any_position() {
                        continue;
                    }
                    let mut delta_accum = Vec3::ZERO;
                    let mut weight_sum = 0.0f32;
                    for src in &con.sources {
                        if src.bone_index < 0
                            || (src.bone_index as usize) >= deltas.len()
                            || src.weight <= 1e-4
                        {
                            continue;
                        }
                        let s_idx = src.bone_index as usize;
                        let src_delta = deltas[s_idx];
                        if !is_near_identity_matrix(src_delta) {
                            any_source_moved = true;
                        }
                        let moved_pos = src_delta.transform_point3(world_pos[s_idx]);
                        delta_accum += (moved_pos - world_pos[s_idx]) * src.weight;
                        weight_sum += src.weight;
                    }
                    if !any_source_moved || weight_sum <= 1e-4 {
                        continue;
                    }
                    let avg_delta = delta_accum / weight_sum;
                    // Map Unity Y-up constraint axis mask (X, Y-up, Z-fwd) -> Source Z-up (X, Y-fwd, Z-up)
                    let shift = Vec3::new(
                        if con.affects_position_x {
                            avg_delta.x * global_w
                        } else {
                            0.0
                        },
                        if con.affects_position_z {
                            avg_delta.y * global_w
                        } else {
                            0.0
                        },
                        if con.affects_position_y {
                            avg_delta.z * global_w
                        } else {
                            0.0
                        },
                    );
                    if shift.length_squared() <= 1e-8 {
                        continue;
                    }
                    deltas[target_idx] = Mat4::from_translation(shift);
                    newly_driven.insert(target_idx);
                    constraint_driven.insert(target_idx);
                    continue;
                }

                // Rotation or Parent constraint
                let mut q_accum = Quat::from_xyzw(0.0, 0.0, 0.0, 0.0);
                let mut q_ref = Quat::IDENTITY;
                let mut has_ref = false;
                let mut pos_accum = Vec3::ZERO;
                let mut weight_sum_rp = 0.0f32;

                // Map Unity Y-up axis mask -> Source Z-up axis mask
                let rot_x = con.affects_rotation_x;
                let rot_y = con.affects_rotation_z;
                let rot_z = con.affects_rotation_y;

                for src in &con.sources {
                    if src.bone_index < 0
                        || (src.bone_index as usize) >= deltas.len()
                        || src.weight <= 1e-4
                    {
                        continue;
                    }
                    let s_idx = src.bone_index as usize;
                    let src_delta = deltas[s_idx];
                    if !is_near_identity_matrix(src_delta) {
                        any_source_moved = true;
                    }

                    if con.kind == BoneConstraintType::Parent
                        && con.affects_any_position()
                    {
                        let driven_pos = src_delta.transform_point3(world_pos[target_idx]);
                        pos_accum += driven_pos * src.weight;
                    }

                    if con.affects_any_rotation() {
                        let src_rot_mat = extract_rotation_matrix(src_delta);
                        let mut q_src = Quat::from_mat4(&src_rot_mat).normalize();
                        if !(rot_x && rot_y && rot_z) {
                            q_src = mask_constraint_rotation_axes(q_src, rot_x, rot_y, rot_z);
                        }

                        if !has_ref {
                            q_ref = q_src;
                            has_ref = true;
                        } else if q_ref.dot(q_src) < 0.0 {
                            q_src = -q_src;
                        }

                        q_accum = Quat::from_xyzw(
                            q_accum.x + q_src.x * src.weight,
                            q_accum.y + q_src.y * src.weight,
                            q_accum.z + q_src.z * src.weight,
                            q_accum.w + q_src.w * src.weight,
                        );
                    }
                    weight_sum_rp += src.weight;
                }

                if !any_source_moved || weight_sum_rp <= 1e-4 {
                    continue;
                }

                let mut q_final = Quat::IDENTITY;
                if con.affects_any_rotation() && q_accum.length_squared() > 1e-8 {
                    let q_avg = q_accum.normalize();
                    q_final = Quat::IDENTITY.slerp(q_avg, global_w);
                }

                let mut target_pos = world_pos[target_idx];
                if con.kind == BoneConstraintType::Parent && con.affects_any_position() {
                    let ideal_pos = pos_accum / weight_sum_rp;
                    target_pos = Vec3::new(
                        if con.affects_position_x {
                            target_pos.x + (ideal_pos.x - target_pos.x) * global_w
                        } else {
                            target_pos.x
                        },
                        if con.affects_position_z {
                            target_pos.y + (ideal_pos.y - target_pos.y) * global_w
                        } else {
                            target_pos.y
                        },
                        if con.affects_position_y {
                            target_pos.z + (ideal_pos.z - target_pos.z) * global_w
                        } else {
                            target_pos.z
                        },
                    );
                }

                let r_delta = Mat4::from_quat(q_final);
                let final_delta =
                    compute_rigid_delta_from_rotation(r_delta, world_pos[target_idx], target_pos);
                if is_near_identity_matrix(final_delta) {
                    continue;
                }

                deltas[target_idx] = final_delta;
                newly_driven.insert(target_idx);
                constraint_driven.insert(target_idx);
            }

            if newly_driven.is_empty() {
                break;
            }

            // Propagate newly computed constraint deltas down to un-retargeted identity descendants
            for i in 0..bone_count {
                if retargeted_bones.contains(&i) || constraint_driven.contains(&i) {
                    continue;
                }
                if !is_near_identity_matrix(deltas[i]) {
                    continue;
                }
                let mut cur = scene.bones[i].parent_index;
                let mut guard = 0usize;
                while cur >= 0 && (cur as usize) < bone_count && guard < bone_count {
                    guard += 1;
                    let cu = cur as usize;
                    if newly_driven.contains(&cu) {
                        deltas[i] = deltas[cu];
                        break;
                    }
                    if retargeted_bones.contains(&cu) || constraint_driven.contains(&cu) {
                        break;
                    }
                    cur = scene.bones[cu].parent_index;
                }
            }
        }
    }

    deltas
}

/// General geometric virtual limb driver binding (zero hardcoded asset/bone names).
///
/// Detects:
/// - Rule A: Co-located limb siblings (TwistCancel / Sode / Sleeve / Roll bones parented to
///   Shoulder at UpperArm pivot, or UpperArm at LowerArm pivot) whose geometry extends along limb.
/// - Rule B: Unmerged parallel outfit limb chains whose pivot and child / weighted vertex span
///   align tightly with a core humanoid limb segment.
/// - Rule C: Cross-hierarchy active Parent/Position constraint reparenting (`global_weight > 0.5`).
/// - Rule D: Shoulder/Sleeve PhysBone universal arm-tracking (InsideBounds arm colliders and
///   spatial lateral upper-arm/deltoid sleeve zone detection).
///
/// Returns a map: `non_core_bone_idx -> target_core_humanoid_bone_idx`.
pub fn build_virtual_limb_driver_map(
    scene: &AvatarScene,
    role_to_bone: &HashMap<HumanoidBone, usize>,
) -> HashMap<usize, usize> {
    let mut result: HashMap<usize, usize> = HashMap::new();
    let mut best_dist_by_src: HashMap<usize, f32> = HashMap::new();
    let bone_count = scene.bones.len();
    if bone_count == 0 || role_to_bone.is_empty() {
        return result;
    }

    let mut core_bone_set = HashSet::new();
    let mut children_map: HashMap<usize, Vec<usize>> = HashMap::with_capacity(bone_count);
    let mut bone_pos = vec![Vec3::ZERO; bone_count];
    for (i, b) in scene.bones.iter().enumerate() {
        bone_pos[i] = b.world_matrix.w_axis.truncate();
        if b.humanoid_role != HumanoidBone::None {
            core_bone_set.insert(i);
        }
        if b.parent_index >= 0 && (b.parent_index as usize) < bone_count {
            children_map
                .entry(b.parent_index as usize)
                .or_default()
                .push(i);
        }
    }

    // Accumulate per-bone skin-weighted vertex centroids in scene bind-pose meters
    let mut bone_weight_sum = vec![0.0f64; bone_count];
    let mut bone_weighted_pos_sum = vec![Vec3::ZERO; bone_count];
    for part in &scene.mesh_parts {
        for vert in &part.vertices {
            for (b_idx, w) in vert.weights.pairs() {
                if b_idx >= 0 && (b_idx as usize) < bone_count && w > 1e-5 {
                    let bi = b_idx as usize;
                    bone_weight_sum[bi] += w as f64;
                    bone_weighted_pos_sum[bi] += vert.position * w;
                }
            }
        }
    }

    let try_get_bone_geometry_centroid = |bone_idx: usize| -> Option<(Vec3, bool)> {
        if bone_weight_sum[bone_idx] > 1e-4 {
            return Some((
                bone_weighted_pos_sum[bone_idx] / (bone_weight_sum[bone_idx] as f32),
                true,
            ));
        }

        // Fall back to non-core subtree weighted vertex centroid or child bone centroid
        let mut sub_weight = 0.0f64;
        let mut sub_pos = Vec3::ZERO;
        let mut stack = Vec::new();
        if let Some(direct_kids) = children_map.get(&bone_idx) {
            for &k in direct_kids {
                if !core_bone_set.contains(&k) {
                    stack.push(k);
                }
            }
        }
        while let Some(cur) = stack.pop() {
            if bone_weight_sum[cur] > 1e-4 {
                sub_weight += bone_weight_sum[cur];
                sub_pos += bone_weighted_pos_sum[cur];
            }
            if let Some(ck) = children_map.get(&cur) {
                for &k in ck {
                    if !core_bone_set.contains(&k) {
                        stack.push(k);
                    }
                }
            }
        }
        if sub_weight > 1e-4 {
            return Some((sub_pos / (sub_weight as f32), false));
        }

        if let Some(kids) = children_map.get(&bone_idx) {
            let mut child_sum = Vec3::ZERO;
            let mut count = 0usize;
            for &k in kids {
                if core_bone_set.contains(&k) {
                    continue;
                }
                child_sum += bone_pos[k];
                count += 1;
            }
            if count > 0 {
                return Some((child_sum / (count as f32), false));
            }
        }
        None
    };

    let is_descendant_or_self = |bone_idx: usize, ancestor_idx: usize| -> bool {
        let mut cur = bone_idx as i32;
        let mut guard = 0usize;
        while cur >= 0 && (cur as usize) < bone_count && guard < bone_count {
            guard += 1;
            if cur as usize == ancestor_idx {
                return true;
            }
            cur = scene.bones[cur as usize].parent_index;
        }
        false
    };

    let torso_mid_x = role_to_bone
        .get(&HumanoidBone::Hips)
        .or_else(|| role_to_bone.get(&HumanoidBone::Chest))
        .or_else(|| role_to_bone.get(&HumanoidBone::Spine))
        .map(|&idx| bone_pos[idx].x)
        .unwrap_or(0.0);

    struct LimbSeg {
        parent_idx: i32,
        core_idx: usize,
        distal_pos: Vec3,
        distal_idx: Option<usize>,
        is_arm: bool,
    }

    let mut segments: Vec<LimbSeg> = Vec::with_capacity(10);
    let try_add_segment = |segments: &mut Vec<LimbSeg>,
                           parent_role: HumanoidBone,
                           core_role: HumanoidBone,
                           distal_role: HumanoidBone,
                           is_arm: bool| {
        let (Some(&core_idx), Some(&distal_idx)) =
            (role_to_bone.get(&core_role), role_to_bone.get(&distal_role))
        else {
            return;
        };
        let parent_idx = role_to_bone
            .get(&parent_role)
            .map(|&p| p as i32)
            .unwrap_or(scene.bones[core_idx].parent_index);
        segments.push(LimbSeg {
            parent_idx,
            core_idx,
            distal_pos: bone_pos[distal_idx],
            distal_idx: Some(distal_idx),
            is_arm,
        });
    };

    let try_add_hand_segment = |segments: &mut Vec<LimbSeg>, is_left: bool| {
        let (lower_role, hand_role, mid_role, fingers) = if is_left {
            (
                HumanoidBone::LeftLowerArm,
                HumanoidBone::LeftHand,
                HumanoidBone::LeftMiddleProximal,
                [
                    HumanoidBone::LeftIndexProximal,
                    HumanoidBone::LeftRingProximal,
                    HumanoidBone::LeftLittleProximal,
                ],
            )
        } else {
            (
                HumanoidBone::RightLowerArm,
                HumanoidBone::RightHand,
                HumanoidBone::RightMiddleProximal,
                [
                    HumanoidBone::RightIndexProximal,
                    HumanoidBone::RightRingProximal,
                    HumanoidBone::RightLittleProximal,
                ],
            )
        };
        let Some(&hand_idx) = role_to_bone.get(&hand_role) else {
            return;
        };
        let parent_idx = role_to_bone
            .get(&lower_role)
            .map(|&l| l as i32)
            .unwrap_or(scene.bones[hand_idx].parent_index);
        let hand_pos = bone_pos[hand_idx];

        let distal_pos = if let Some(&mid_idx) = role_to_bone.get(&mid_role) {
            if bone_pos[mid_idx].distance_squared(hand_pos) > 1e-5 {
                bone_pos[mid_idx]
            } else {
                return;
            }
        } else {
            let mut sum = Vec3::ZERO;
            let mut cnt = 0usize;
            for fr in fingers {
                if let Some(&f_idx) = role_to_bone.get(&fr) {
                    sum += bone_pos[f_idx];
                    cnt += 1;
                }
            }
            if cnt > 0 {
                sum / (cnt as f32)
            } else if parent_idx >= 0
                && hand_pos.distance_squared(bone_pos[parent_idx as usize]) > 1e-5
            {
                hand_pos + (hand_pos - bone_pos[parent_idx as usize]).normalize() * 0.08
            } else {
                return;
            }
        };

        segments.push(LimbSeg {
            parent_idx,
            core_idx: hand_idx,
            distal_pos,
            distal_idx: None,
            is_arm: true,
        });
    };

    try_add_segment(
        &mut segments,
        HumanoidBone::LeftShoulder,
        HumanoidBone::LeftUpperArm,
        HumanoidBone::LeftLowerArm,
        true,
    );
    try_add_segment(
        &mut segments,
        HumanoidBone::LeftUpperArm,
        HumanoidBone::LeftLowerArm,
        HumanoidBone::LeftHand,
        true,
    );
    try_add_hand_segment(&mut segments, true);
    try_add_segment(
        &mut segments,
        HumanoidBone::RightShoulder,
        HumanoidBone::RightUpperArm,
        HumanoidBone::RightLowerArm,
        true,
    );
    try_add_segment(
        &mut segments,
        HumanoidBone::RightUpperArm,
        HumanoidBone::RightLowerArm,
        HumanoidBone::RightHand,
        true,
    );
    try_add_hand_segment(&mut segments, false);
    try_add_segment(
        &mut segments,
        HumanoidBone::Hips,
        HumanoidBone::LeftUpperLeg,
        HumanoidBone::LeftLowerLeg,
        false,
    );
    try_add_segment(
        &mut segments,
        HumanoidBone::LeftUpperLeg,
        HumanoidBone::LeftLowerLeg,
        HumanoidBone::LeftFoot,
        false,
    );
    try_add_segment(
        &mut segments,
        HumanoidBone::Hips,
        HumanoidBone::RightUpperLeg,
        HumanoidBone::RightLowerLeg,
        false,
    );
    try_add_segment(
        &mut segments,
        HumanoidBone::RightUpperLeg,
        HumanoidBone::RightLowerLeg,
        HumanoidBone::RightFoot,
        false,
    );

    let record_mapping = |result: &mut HashMap<usize, usize>,
                          best_dist_by_src: &mut HashMap<usize, f32>,
                          src_bone: usize,
                          driver_core: usize,
                          dist: f32| {
        let should_update = best_dist_by_src
            .get(&src_bone)
            .map(|&prev| dist < prev)
            .unwrap_or(true);
        if should_update {
            result.insert(src_bone, driver_core);
            best_dist_by_src.insert(src_bone, dist);
        }
    };

    // Rule A: Co-located limb sibling (TwistCancel / Sode / Sleeve / Roll)
    for seg in &segments {
        if seg.parent_idx < 0 || (seg.parent_idx as usize) >= bone_count {
            continue;
        }
        let parent_u = seg.parent_idx as usize;
        let c_pos = bone_pos[seg.core_idx];
        let p_pos = bone_pos[parent_u];
        let limb_vec = seg.distal_pos - c_pos;
        let limb_len = limb_vec.length();
        if limb_len < 0.02 {
            continue;
        }
        let limb_dir = limb_vec / limb_len;
        let max_co_loc_dist = (limb_len * 0.10).max(0.018);

        for b in 0..bone_count {
            if core_bone_set.contains(&b) || is_descendant_or_self(b, seg.core_idx) {
                continue;
            }
            let b_parent = scene.bones[b].parent_index;
            let mut under_p = b_parent == seg.parent_idx;
            if !under_p && b_parent >= 0 && (b_parent as usize) < bone_count {
                let bpu = b_parent as usize;
                if !core_bone_set.contains(&bpu) && scene.bones[bpu].parent_index == seg.parent_idx
                {
                    let bp_pos = bone_pos[bpu];
                    if bp_pos.distance(p_pos) <= 0.015 || bp_pos.distance(c_pos) <= 0.015 {
                        under_p = true;
                    }
                }
            }
            if !under_p {
                continue;
            }

            let dist = bone_pos[b].distance(c_pos);
            if dist > max_co_loc_dist {
                continue;
            }

            let Some((centroid, _)) = try_get_bone_geometry_centroid(b) else {
                continue;
            };
            let rel_centroid = centroid - c_pos;
            let proj = rel_centroid.dot(limb_dir);
            if proj <= limb_len * 0.08 {
                continue;
            }

            let rel_len = rel_centroid.length();
            if seg.is_arm && limb_dir.y.abs() < 0.65 && rel_len > 1e-4 {
                let cos_align = proj / rel_len;
                if cos_align < 0.30 {
                    continue;
                }
            }

            record_mapping(&mut result, &mut best_dist_by_src, b, seg.core_idx, dist);
        }
    }

    // Rule B: Unmerged parallel outfit limb chains
    for seg in &segments {
        let Some(distal_idx) = seg.distal_idx else {
            continue;
        };
        let c_pos = bone_pos[seg.core_idx];
        let limb_vec = seg.distal_pos - c_pos;
        let limb_len = limb_vec.length();
        if limb_len < 0.04 {
            continue;
        }
        let limb_dir = limb_vec / limb_len;
        let max_pivot_dist = (limb_len * 0.16).max(0.032);
        let max_distal_dist = (limb_len * 0.22).max(0.045);
        let core_side_x = c_pos.x - torso_mid_x;

        for b in 0..bone_count {
            if core_bone_set.contains(&b) || result.contains_key(&b) {
                continue;
            }
            if is_descendant_or_self(b, seg.core_idx) || is_descendant_or_self(seg.core_idx, b) {
                continue;
            }

            let b_pos = bone_pos[b];
            let dist = b_pos.distance(c_pos);
            if dist > max_pivot_dist {
                continue;
            }

            // Strict same L/R hemisphere guard
            if core_side_x.abs() > 0.02 && (b_pos.x - torso_mid_x) * core_side_x <= 0.0 {
                continue;
            }

            let mut matched_by_child = false;
            if let Some(kids) = children_map.get(&b) {
                for &b_child in kids {
                    if core_bone_set.contains(&b_child) {
                        continue;
                    }
                    let child_pos = bone_pos[b_child];
                    let child_vec = child_pos - b_pos;
                    let child_len = child_vec.length();
                    if child_len < limb_len * 0.35 {
                        continue;
                    }
                    let cos_child = (child_vec / child_len).dot(limb_dir);
                    let distal_err = child_pos.distance(seg.distal_pos);
                    if cos_child >= 0.70 && distal_err <= max_distal_dist {
                        matched_by_child = true;
                        record_mapping(&mut result, &mut best_dist_by_src, b, seg.core_idx, dist);
                        if !result.contains_key(&b_child)
                            && matches!(
                                scene.bones[distal_idx].humanoid_role,
                                HumanoidBone::LeftHand
                                    | HumanoidBone::RightHand
                                    | HumanoidBone::LeftFoot
                                    | HumanoidBone::RightFoot
                            )
                        {
                            record_mapping(&mut result, &mut best_dist_by_src, b_child, distal_idx, distal_err);
                        }
                        break;
                    }
                }
            }
            if matched_by_child {
                continue;
            }

            // Single-bone parallel sleeve check via weighted vertex span alignment
            if bone_weight_sum[b] > 1e-4 {
                if let Some((v_centroid, true)) = try_get_bone_geometry_centroid(b) {
                    let v_off = v_centroid - b_pos;
                    let v_len = v_off.length();
                    if v_len > limb_len * 0.12 {
                        let cos_vert = (v_off / v_len).dot(limb_dir);
                        let downward_torso_ambiguity =
                            seg.is_arm && limb_dir.y.abs() < 0.65 && v_off.y < -v_len * 0.65;
                        if cos_vert >= 0.75 && !downward_torso_ambiguity {
                            record_mapping(&mut result, &mut best_dist_by_src, b, seg.core_idx, dist);
                        }
                    }
                }
            }
        }
    }

    let resolve_core_driver = |src_idx: usize, cur_map: &HashMap<usize, usize>| -> Option<usize> {
        let mut cur = src_idx as i32;
        let mut guard = 0usize;
        while cur >= 0 && (cur as usize) < bone_count && guard < bone_count {
            guard += 1;
            let cu = cur as usize;
            if core_bone_set.contains(&cu) {
                return Some(cu);
            }
            if let Some(&v_drv) = cur_map.get(&cu) {
                cur = v_drv as i32;
            } else {
                cur = scene.bones[cu].parent_index;
            }
        }
        None
    };

    // Rule C: Cross-hierarchy Constraint Reparenting
    for con in &scene.constraints {
        if !matches!(
            con.kind,
            BoneConstraintType::Parent | BoneConstraintType::Position
        ) {
            continue;
        }
        if con.global_weight <= 0.5 || con.sources.is_empty() {
            continue;
        }
        if con.target_bone_index < 0 || (con.target_bone_index as usize) >= bone_count {
            continue;
        }
        let target_idx = con.target_bone_index as usize;
        if core_bone_set.contains(&target_idx) {
            continue;
        }

        let mut primary_src: Option<&BoneConstraintSourceSpec> = None;
        for src in &con.sources {
            if src.bone_index < 0 || (src.bone_index as usize) >= bone_count {
                continue;
            }
            if src.weight > 0.5 && primary_src.map(|p| src.weight > p.weight).unwrap_or(true) {
                primary_src = Some(src);
            }
        }
        let Some(ps) = primary_src else {
            continue;
        };
        let Some(core_driver) = resolve_core_driver(ps.bone_index as usize, &result) else {
            continue;
        };
        if is_descendant_or_self(core_driver, target_idx) {
            continue;
        }
        result.insert(target_idx, core_driver);
        best_dist_by_src.insert(target_idx, 0.0);
    }

    // Rule D: Shoulder/Sleeve PhysBone universal arm-tracking
    if !scene.phys_bones.is_empty() {
        let mut colliders_by_id: HashMap<i32, &PhysBoneColliderSpec> =
            HashMap::with_capacity(scene.phys_bone_colliders.len() * 2);
        for (ci, col) in scene.phys_bone_colliders.iter().enumerate() {
            colliders_by_id.insert(col.index, col);
            colliders_by_id.entry(ci as i32).or_insert(col);
        }

        let left_arm = role_to_bone
            .get(&HumanoidBone::LeftUpperArm)
            .copied()
            .zip(role_to_bone.get(&HumanoidBone::LeftLowerArm).copied());
        let right_arm = role_to_bone
            .get(&HumanoidBone::RightUpperArm)
            .copied()
            .zip(role_to_bone.get(&HumanoidBone::RightLowerArm).copied());

        for pb in &scene.phys_bones {
            if pb.root_bone_index < 0 || (pb.root_bone_index as usize) >= bone_count {
                continue;
            }
            let root_idx = pb.root_bone_index as usize;
            if core_bone_set.contains(&root_idx) || result.contains_key(&root_idx) {
                continue;
            }
            let Some(root_core_idx) = resolve_nearest_core_ancestor(scene, root_idx, &core_bone_set)
            else {
                continue;
            };
            let root_core_role = scene.bones[root_core_idx].humanoid_role;
            if !is_rule_d_eligible_root_core_role(root_core_role) {
                continue;
            }

            let mut best_driver_core: Option<usize> = None;
            let mut best_driver_dist = f32::INFINITY;

            // Priority 1: Explicit InsideBounds == true arm collider
            for &col_id in &pb.collider_indices {
                let Some(&col) = colliders_by_id.get(&col_id) else {
                    continue;
                };
                if !col.inside_bounds {
                    continue;
                }
                let Some(col_core_idx) =
                    resolve_collider_core_bone(scene, col, role_to_bone, &core_bone_set)
                else {
                    continue;
                };
                if col_core_idx == root_core_idx {
                    continue;
                }
                let col_core_role = scene.bones[col_core_idx].humanoid_role;
                if !is_rule_d_compatible_arm_collider_role(root_core_role, col_core_role) {
                    continue;
                }
                if is_descendant_or_self(col_core_idx, root_idx) {
                    continue;
                }

                let d = bone_pos[root_idx].distance(bone_pos[col_core_idx]);
                if d < best_driver_dist {
                    best_driver_dist = d;
                    best_driver_core = Some(col_core_idx);
                }
            }

            // Priority 2: Spatial lateral upper-arm/deltoid sleeve zone
            if best_driver_core.is_none()
                && matches!(
                    root_core_role,
                    HumanoidBone::Chest
                        | HumanoidBone::UpperChest
                        | HumanoidBone::LeftShoulder
                        | HumanoidBone::RightShoulder
                )
            {
                let root_pos = bone_pos[root_idx];
                let chain_pos = try_get_bone_geometry_centroid(root_idx)
                    .map(|(c, _)| c)
                    .unwrap_or(root_pos);

                if root_core_role != HumanoidBone::RightShoulder {
                    if let Some((lu, ll)) = left_arm {
                        if !is_descendant_or_self(lu, root_idx) {
                            if let Some(ld) = try_match_lateral_upper_arm_sleeve_zone(
                                root_pos,
                                chain_pos,
                                torso_mid_x,
                                lu,
                                ll,
                                &bone_pos,
                            ) {
                                best_driver_core = Some(ld);
                            }
                        }
                    }
                }
                if best_driver_core.is_none() && root_core_role != HumanoidBone::LeftShoulder {
                    if let Some((ru, rl)) = right_arm {
                        if !is_descendant_or_self(ru, root_idx) {
                            if let Some(rd) = try_match_lateral_upper_arm_sleeve_zone(
                                root_pos,
                                chain_pos,
                                torso_mid_x,
                                ru,
                                rl,
                                &bone_pos,
                            ) {
                                best_driver_core = Some(rd);
                            }
                        }
                    }
                }
            }

            if let Some(driver) = best_driver_core {
                result.insert(root_idx, driver);
                best_dist_by_src.insert(root_idx, 0.0);
            }
        }
    }

    result
}

fn try_match_lateral_upper_arm_sleeve_zone(
    root_pos: Vec3,
    chain_pos: Vec3,
    torso_mid_x: f32,
    upper_idx: usize,
    lower_idx: usize,
    all_bone_pos: &[Vec3],
) -> Option<usize> {
    let upper_pos = all_bone_pos[upper_idx];
    let lower_pos = all_bone_pos[lower_idx];
    let side_delta = upper_pos.x - torso_mid_x;
    let shoulder_half_width = side_delta.abs();
    let arm_len = upper_pos.distance(lower_pos);
    if shoulder_half_width < 0.03 || arm_len < 0.06 {
        return None;
    }

    let side_sign = if side_delta >= 0.0 { 1.0 } else { -1.0 };
    let lat_root = (root_pos.x - torso_mid_x) * side_sign;
    let lat_chain = (chain_pos.x - torso_mid_x) * side_sign;

    let laterally_on_sleeve = lat_root >= shoulder_half_width * 0.72
        || (lat_chain >= shoulder_half_width * 0.88 && lat_root >= shoulder_half_width * 0.55);
    if !laterally_on_sleeve {
        return None;
    }

    let min_arm_y = upper_pos.y.min(lower_pos.y);
    let max_arm_y = upper_pos.y.max(lower_pos.y);
    if root_pos.y < min_arm_y - arm_len * 0.75 || root_pos.y > max_arm_y + arm_len * 0.35 {
        return None;
    }
    if (root_pos.z - upper_pos.z).abs() > arm_len * 0.55 {
        return None;
    }

    let arm_vec = lower_pos - upper_pos;
    let arm_len_sq = arm_vec.length_squared();
    if arm_len_sq < 1e-6 {
        return None;
    }

    let t_root = (root_pos - upper_pos).dot(arm_vec) / arm_len_sq;
    let t_chain = (chain_pos - upper_pos).dot(arm_vec) / arm_len_sq;
    if !(-0.30..=1.15).contains(&t_root) || !(-0.25..=1.25).contains(&t_chain) {
        return None;
    }

    let proj_root = upper_pos + arm_vec * t_root.clamp(0.0, 1.0);
    let proj_chain = upper_pos + arm_vec * t_chain.clamp(0.0, 1.0);
    if root_pos.distance(proj_root) > arm_len * 0.60
        || chain_pos.distance(proj_chain) > arm_len * 0.70
    {
        return None;
    }

    Some(if t_chain > 0.68 { lower_idx } else { upper_idx })
}

fn is_rule_d_eligible_root_core_role(role: HumanoidBone) -> bool {
    matches!(
        role,
        HumanoidBone::Chest
            | HumanoidBone::UpperChest
            | HumanoidBone::LeftShoulder
            | HumanoidBone::RightShoulder
            | HumanoidBone::LeftUpperArm
            | HumanoidBone::RightUpperArm
    )
}

fn is_rule_d_compatible_arm_collider_role(
    root_core_role: HumanoidBone,
    col_core_role: HumanoidBone,
) -> bool {
    let col_is_left = matches!(
        col_core_role,
        HumanoidBone::LeftUpperArm | HumanoidBone::LeftLowerArm | HumanoidBone::LeftHand
    );
    let col_is_right = matches!(
        col_core_role,
        HumanoidBone::RightUpperArm | HumanoidBone::RightLowerArm | HumanoidBone::RightHand
    );
    if !col_is_left && !col_is_right {
        return false;
    }

    match root_core_role {
        HumanoidBone::LeftShoulder | HumanoidBone::LeftUpperArm => col_is_left,
        HumanoidBone::RightShoulder | HumanoidBone::RightUpperArm => col_is_right,
        HumanoidBone::Chest | HumanoidBone::UpperChest => true,
        _ => false,
    }
}

fn resolve_collider_core_bone(
    scene: &AvatarScene,
    col: &PhysBoneColliderSpec,
    role_to_bone: &HashMap<HumanoidBone, usize>,
    core_bone_set: &HashSet<usize>,
) -> Option<usize> {
    if col.bone_index >= 0 && (col.bone_index as usize) < scene.bones.len() {
        let mut cur = col.bone_index;
        let mut guard = 0usize;
        while cur >= 0 && (cur as usize) < scene.bones.len() && guard < scene.bones.len() {
            guard += 1;
            let cu = cur as usize;
            if core_bone_set.contains(&cu) {
                return Some(cu);
            }
            cur = scene.bones[cu].parent_index;
        }
    }
    if col.human_bone != HumanoidBone::None {
        return role_to_bone.get(&col.human_bone).copied();
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::embedded::SurvivorCatalog;
    use crate::models::{AvatarBone, AvatarMeshPart, AvatarVertex, BoneWeight4, SurvivorId};
    use crate::retarget::{build_bone_name_map, build_clean_core_reference_skeleton};

    #[test]
    fn arm_and_finger_retarget_folds_t_pose_onto_valvebiped_reference() {
        let full_ref = SurvivorCatalog::load_reference_skeleton(SurvivorId::Zoey);
        let ref_skel = build_clean_core_reference_skeleton(&full_ref);
        let ref_map = build_bone_name_map(&ref_skel);

        // T-pose left arm extending strictly along +X in Source Z-up inches
        let mut scene = AvatarScene::default();
        let bones_spec = [
            (0, -1, "Hips", HumanoidBone::Hips, Vec3::new(0.0, 0.0, 36.0)),
            (
                1,
                0,
                "L_Shoulder",
                HumanoidBone::LeftShoulder,
                Vec3::new(2.0, 0.0, 52.0),
            ),
            (
                2,
                1,
                "L_UpperArm",
                HumanoidBone::LeftUpperArm,
                Vec3::new(6.0, 0.0, 52.0),
            ),
            (
                3,
                2,
                "L_LowerArm",
                HumanoidBone::LeftLowerArm,
                Vec3::new(16.0, 0.0, 52.0),
            ),
            (
                4,
                3,
                "L_Hand",
                HumanoidBone::LeftHand,
                Vec3::new(26.0, 0.0, 52.0),
            ),
            (
                5,
                4,
                "L_Index1",
                HumanoidBone::LeftIndexProximal,
                Vec3::new(29.0, -1.0, 52.0),
            ),
            (
                6,
                5,
                "L_Index2",
                HumanoidBone::LeftIndexIntermediate,
                Vec3::new(30.5, -1.0, 52.0),
            ),
            (
                7,
                6,
                "L_Index3",
                HumanoidBone::LeftIndexDistal,
                Vec3::new(31.5, -1.0, 52.0),
            ),
            (
                8,
                4,
                "L_Pinky1",
                HumanoidBone::LeftLittleProximal,
                Vec3::new(29.0, 1.0, 52.0),
            ),
            // Co-located TwistCancel sleeve sibling under LeftShoulder at LeftUpperArm pivot (Rule A)
            (
                9,
                1,
                "L_SleeveTwistCancel",
                HumanoidBone::None,
                Vec3::new(6.0, 0.0, 52.0),
            ),
        ];

        let mut world_pos = Vec::new();
        for (idx, parent, name, role, pos) in bones_spec {
            // Convert inches to approximate RH Y-up meters for bind-pose Rule A check
            let pos_m = Vec3::new(pos.x / 39.37008, pos.z / 39.37008, -pos.y / 39.37008);
            scene.bones.push(AvatarBone {
                index: idx,
                parent_index: parent,
                name: name.into(),
                world_matrix: Mat4::from_translation(pos_m),
                humanoid_role: role,
                ..Default::default()
            });
            world_pos.push(pos);
        }

        // Give sleeve bone 9 vertices extending along the left upper arm so Rule A binds it to LeftUpperArm (2)
        scene.mesh_parts.push(AvatarMeshPart {
            name: "Sleeve".into(),
            vertices: vec![AvatarVertex {
                position: Vec3::new(11.0 / 39.37008, 52.0 / 39.37008, 0.0),
                weights: BoneWeight4::single(9),
                ..Default::default()
            }],
            ..Default::default()
        });

        let avatar_drop = compute_avatar_arm_drop_degrees(&scene, &world_pos);
        assert!(avatar_drop.abs() < 1e-3, "T-pose arm drop should be ~0 deg");

        let ref_drop = compute_reference_arm_drop_degrees(&ref_skel, &ref_map);
        assert!(
            ref_drop > 30.0,
            "ValveBiped reference arm drop should be substantial (>30 deg), got {ref_drop}"
        );

        let deltas = build_top_down_pose_retarget_deltas(
            &scene,
            &world_pos,
            &ref_skel,
            &ref_map,
            0.0,
            Vec3::splat(f32::INFINITY),
            Vec3::splat(f32::NEG_INFINITY),
            None,
        );

        // UpperArm -> LowerArm direction after retarget must match ValveBiped reference
        let new_ua = deltas[2].transform_point3(world_pos[2]);
        let new_la = deltas[2].transform_point3(world_pos[3]);
        let ref_ua = find_bone_by_name(&ref_skel, &ref_map, "ValveBiped.Bip01_L_UpperArm").unwrap();
        let ref_la = find_bone_by_name(&ref_skel, &ref_map, "ValveBiped.Bip01_L_Forearm").unwrap();
        let actual_dir = (new_la - new_ua).normalize();
        let expected_dir = (ref_la.world_position() - ref_ua.world_position()).normalize();
        assert!(
            actual_dir.dot(expected_dir) > 0.999,
            "retargeted UpperArm must match reference: {actual_dir:?} vs {expected_dir:?}"
        );

        // Co-located sleeve sibling (bone 9) must inherit UpperArm's delta via Rule A virtual driver!
        let sleeve_delta_diff = (deltas[9].w_axis - deltas[2].w_axis).length();
        assert!(
            sleeve_delta_diff < 1e-4,
            "co-located sleeve sibling must inherit LeftUpperArm delta"
        );

        // Finger phalanx 5 (Index1) must be retargeted (non-identity) and stay rigidly attached to Hand
        assert!(!is_near_identity_matrix(deltas[5]));
        let new_hand = deltas[4].transform_point3(world_pos[4]);
        let new_idx1 = deltas[5].transform_point3(world_pos[5]);
        let orig_dist = world_pos[5].distance(world_pos[4]);
        let new_dist = new_idx1.distance(new_hand);
        assert!(
            (orig_dist - new_dist).abs() < 1e-3,
            "finger knuckle length must be preserved: {orig_dist} vs {new_dist}"
        );
    }
}
