//! 1st-person L4D2 36-bone `v_arms` viewmodel mesh & skeleton retargeting pipeline.
//!
//! Isolates left/right upper-arm, forearm, hand, finger, and sleeve triangles from 3rd-person
//! retargeted meshes while culling head, hair, torso, legs, skirts, and dangling PhysBone
//! accessories, then remaps them via Dual-Quaternion Skinning (DQS) with segment-proportional
//! rest-pose pre-scaling strictly onto the 36 universal L4D2 `ValveBiped` arm/hand/finger bones:
//! - `ValveBiped.Bip01_{L,R}_UpperArm` (folds `L/R_Clavicle`)
//! - `ValveBiped.Bip01_{L,R}_Forearm` (folds `L/R_Ulna`; avoids `_Forearm_driven`/`_Driven_ulna`
//!   so workshop weapon viewmodels without twist helper bones never pull vertices to origin)
//! - `ValveBiped.Bip01_{L,R}_Hand`
//! - `ValveBiped.Bip01_{L,R}_Finger{0..4}{,1,2}` (30 finger phalanges with dorsal `+Y` centering)
//!
//! Post-remap geometry passes invoke the shared 1P geometry refinement stages in [`crate::retarget::cull`]:
//! 1. Forearm-to-hand smooth Hermite/cosine twist weight transition onto universal core bones
//! 2. Glove inner-skin occlusion culling & cuff weight sync
//! 3. Sleeve inner-arm occlusion culling
//! 4. Extreme giant-sleeve (> 4.5" radius) safety flare clamp preserving normal sleeve taper
//! 5. Recessed multi-bone conformal proximal shoulder open-boundary capping

use std::collections::{BTreeMap, HashMap, HashSet, VecDeque};

use glam::{Mat4, Vec3, Vec4};

use crate::exporters::{RetargetedMeshPart, RetargetedSubMesh, RetargetedVertex};
use crate::math::{
    create_from_to_rotation, extract_rotation_matrix, DualQuaternion, METERS_TO_INCHES,
};
use crate::models::{
    AvatarMaterial, AvatarMeshPart, AvatarScene, HumanoidBone, MaterialAlphaMode, PartExportMode,
    SmdBone,
};
use crate::retarget::bones::create_top3_normalized_vertex;
use crate::retarget::cull::{
    build_nearest_humanoid_role_map, cap_proximal_arm_open_boundaries,
    compress_excessive_first_person_sleeve_flare, cull_covered_glove_inner_skin_triangles,
    cull_sleeve_covered_inner_arm_triangles, identify_humanoid_body_skin_candidate_parts,
    is_arm_vertex, is_humanoid_body_skin_candidate_part, sum_weight_on_set, VmArmTriangle,
    DEFAULT_MIN_BODY_SKIN_CANDIDATE_VERTICES,
};
use crate::retarget::dqs::{
    remap_vertex_to_viewmodel_dqs, VmBoneDqsTransform, VmForearmTwistSpec,
};
use crate::retarget::{build_bone_name_map, find_bone_by_name};
use crate::source_engine::is_viewmodel_helper_bone_name;

/// The 36 universal `ValveBiped` arm, hand, and finger bones present in both stock L4D2 and
/// workshop weapon viewmodels. All `v_arms` vertices converge strictly onto these 36 bones.
pub const UNIVERSAL_VM_ARM_BONES: &[&str] = &[
    "ValveBiped.Bip01_L_UpperArm",
    "ValveBiped.Bip01_L_Forearm",
    "ValveBiped.Bip01_L_Hand",
    "ValveBiped.Bip01_L_Finger0",
    "ValveBiped.Bip01_L_Finger01",
    "ValveBiped.Bip01_L_Finger02",
    "ValveBiped.Bip01_L_Finger1",
    "ValveBiped.Bip01_L_Finger11",
    "ValveBiped.Bip01_L_Finger12",
    "ValveBiped.Bip01_L_Finger2",
    "ValveBiped.Bip01_L_Finger21",
    "ValveBiped.Bip01_L_Finger22",
    "ValveBiped.Bip01_L_Finger3",
    "ValveBiped.Bip01_L_Finger31",
    "ValveBiped.Bip01_L_Finger32",
    "ValveBiped.Bip01_L_Finger4",
    "ValveBiped.Bip01_L_Finger41",
    "ValveBiped.Bip01_L_Finger42",
    "ValveBiped.Bip01_R_UpperArm",
    "ValveBiped.Bip01_R_Forearm",
    "ValveBiped.Bip01_R_Hand",
    "ValveBiped.Bip01_R_Finger0",
    "ValveBiped.Bip01_R_Finger01",
    "ValveBiped.Bip01_R_Finger02",
    "ValveBiped.Bip01_R_Finger1",
    "ValveBiped.Bip01_R_Finger11",
    "ValveBiped.Bip01_R_Finger12",
    "ValveBiped.Bip01_R_Finger2",
    "ValveBiped.Bip01_R_Finger21",
    "ValveBiped.Bip01_R_Finger22",
    "ValveBiped.Bip01_R_Finger3",
    "ValveBiped.Bip01_R_Finger31",
    "ValveBiped.Bip01_R_Finger32",
    "ValveBiped.Bip01_R_Finger4",
    "ValveBiped.Bip01_R_Finger41",
    "ValveBiped.Bip01_R_Finger42",
];

/// Returns `true` when `bone_name` is one of the 36 universal `ValveBiped` 1P arm/hand/finger bones.
pub fn is_universal_vm_arm_bone(bone_name: &str) -> bool {
    UNIVERSAL_VM_ARM_BONES
        .iter()
        .any(|candidate| candidate.eq_ignore_ascii_case(bone_name))
}

/// Computes the conformal cross-section radial scale `syz` from longitudinal segment length ratio
/// `sx = len_viewmodel / len_world`.
///
/// Preserves slender character arm proportions when stretching short arms (`sx > 1.0`) to Valve's
/// weapon grip distance by capping radial expansion at `<= 1.04`, while allowing gentle narrowing
/// (`[0.82, 1.0]`) for longer arms (`sx <= 1.0`).
#[inline]
pub fn compute_viewmodel_cross_section_scale(sx: f32) -> f32 {
    if sx <= 1.0 {
        sx.sqrt().clamp(0.82, 1.0)
    } else {
        (1.0 + 0.08 * (sx - 1.0).min(0.5)).min(1.04)
    }
}

/// Computes forearm twist parameters (`Forearm -> Forearm_driven -> Driven_ulna`) in viewmodel
/// bone space for a given side prefix (`"ValveBiped.Bip01_L_"` or `"ValveBiped.Bip01_R_"`).
pub fn build_viewmodel_forearm_twist_spec(
    vm_bones: &[SmdBone],
    vm_by_name: &HashMap<String, usize>,
    side_prefix: &str,
) -> VmForearmTwistSpec {
    let forearm_name = format!("{side_prefix}Forearm");
    let driven_name = format!("{side_prefix}Forearm_driven");
    let ulna_name = format!("{side_prefix}Driven_ulna");
    let hand_name = format!("{side_prefix}Hand");

    let (Some(vm_fa), Some(vm_fd), Some(vm_du), Some(vm_ha)) = (
        find_bone_by_name(vm_bones, vm_by_name, &forearm_name),
        find_bone_by_name(vm_bones, vm_by_name, &driven_name),
        find_bone_by_name(vm_bones, vm_by_name, &ulna_name),
        find_bone_by_name(vm_bones, vm_by_name, &hand_name),
    ) else {
        return VmForearmTwistSpec::default();
    };

    let Some(inv_fa) = try_inverse_mat4(vm_fa.world_matrix) else {
        return VmForearmTwistSpec::default();
    };
    let fa_len = inv_fa
        .transform_point3(vm_ha.world_position())
        .x
        .max(1.0);
    let t1 = (inv_fa.transform_point3(vm_fd.world_position()).x / fa_len).clamp(0.15, 0.55);
    let t2 = (inv_fa.transform_point3(vm_du.world_position()).x / fa_len).clamp(t1 + 0.15, 0.90);

    VmForearmTwistSpec {
        valid: true,
        forearm_id: vm_fa.id,
        forearm_driven_id: vm_fd.id,
        driven_ulna_id: vm_du.id,
        inv_forearm_world: inv_fa,
        forearm_len: fa_len,
        t1,
        t2,
    }
}

/// Builds the 1st-person `v_arms` [`RetargetedMeshPart`] by isolating arm/hand/finger/sleeve
/// triangles from `parts` (or `preferred_bare_body_parts` when non-empty), remapping them via
/// segment-proportional DQS strictly onto the 36 universal `ValveBiped` bones in
/// `viewmodel_skeleton`, and applying glove/sleeve culling, flare compression, and proximal cuff
/// boundary capping.
pub fn build_first_person_arms_mesh(
    parts: &[RetargetedMeshPart],
    world_skeleton: &[SmdBone],
    viewmodel_skeleton: &[SmdBone],
    materials: Option<&[AvatarMaterial]>,
    preferred_bare_body_parts: Option<&[RetargetedMeshPart]>,
) -> Option<RetargetedMeshPart> {
    if world_skeleton.is_empty() || viewmodel_skeleton.is_empty() {
        return None;
    }

    let world_by_name = build_bone_name_map(world_skeleton);
    let vm_by_name = build_bone_name_map(viewmodel_skeleton);
    let mut world_id_to_idx: HashMap<i32, usize> = HashMap::with_capacity(world_skeleton.len());
    for (idx, b) in world_skeleton.iter().enumerate() {
        world_id_to_idx.entry(b.id).or_insert(idx);
    }

    let mut arm_bone_ids: HashSet<i32> = HashSet::new();
    let mut strict_arm_bone_ids: HashSet<i32> = HashSet::new();
    let mut clavicle_bone_ids: HashSet<i32> = HashSet::new();
    let mut distal_arm_bone_ids: HashSet<i32> = HashSet::new();
    let mut world_to_vm_bone: HashMap<i32, i32> = HashMap::new();
    let mut world_to_vm_dqs: HashMap<i32, VmBoneDqsTransform> = HashMap::new();
    let mut bone_scale_x_cache: HashMap<String, (f32, f32)> = HashMap::new();

    // First pass: map strictly the 36 universal ValveBiped arm/hand/finger bones (UpperArm,
    // Forearm, Hand, Finger*) with segment-proportional rest-pose pre-scaling + SE(3) rigid DQS
    // alignment. Clavicle and helper bones are folded in the Second pass reusing their target
    // core bone's DQS transform so Clavicle rest/animation deltas never offset UpperArm geometry.
    for wb in world_skeleton {
        let lower = wb.name.to_ascii_lowercase();
        // Never bind visible v_arms geometry onto non-core helper/twist bones that third-party
        // Workshop weapons frequently omit or rename.
        if is_viewmodel_helper_bone_name(&lower) || !is_universal_vm_arm_bone(&wb.name) {
            continue;
        }
        let is_upper_arm = lower.contains("_upperarm");
        let is_forearm = lower.contains("_forearm");
        let is_hand = lower.contains("_hand");
        let is_finger = lower.contains("_finger");

        if !is_upper_arm && !is_forearm && !is_hand && !is_finger {
            continue;
        }
        let Some(vmb) = find_bone_by_name(viewmodel_skeleton, &vm_by_name, &wb.name) else {
            continue;
        };
        if !is_universal_vm_arm_bone(&vmb.name) {
            continue;
        }
        let target_vm_bone_id = vmb.id;

        arm_bone_ids.insert(wb.id);
        strict_arm_bone_ids.insert(wb.id);
        if is_forearm || is_hand || is_finger {
            distal_arm_bone_ids.insert(wb.id);
        }
        world_to_vm_bone.insert(wb.id, target_vm_bone_id);

        let inv_wb = try_inverse_mat4(wb.world_matrix).unwrap_or(Mat4::IDENTITY);
        let inv_vmb = try_inverse_mat4(vmb.world_matrix).unwrap_or(Mat4::IDENTITY);
        let wb_rot = extract_rotation_matrix(wb.world_matrix);
        let inv_wb_rot = wb_rot.transpose();

        let mut local_scale_pos = Mat4::IDENTITY;
        let mut local_scale_nrm = Mat4::IDENTITY;
        let mut r_align = Mat4::IDENTITY;

        if is_hand {
            let prefix_len = wb.name.len().saturating_sub("Hand".len());
            let side_prefix = &wb.name[..prefix_len];
            let mut num_x = 0.0f32;
            let mut den_x = 0.0f32;
            let mut num_y = 0.0f32;
            let mut den_y = 0.0f32;
            let mut num_z = 0.0f32;
            let mut den_z = 0.0f32;

            for f in 0..=4 {
                let f_name = format!("{side_prefix}Finger{f}");
                if let (Some(wb_f), Some(vm_f)) = (
                    find_bone_by_name(world_skeleton, &world_by_name, &f_name),
                    find_bone_by_name(viewmodel_skeleton, &vm_by_name, &f_name),
                ) {
                    let pw = inv_wb.transform_point3(wb_f.world_position());
                    let pv = inv_vmb.transform_point3(vm_f.world_position());
                    if pw.x.abs() > 0.15 && pw.x * pv.x > 0.0 {
                        num_x += pw.x * pv.x;
                        den_x += pw.x * pw.x;
                    }
                    if pw.y.abs() > 0.15 && pw.y * pv.y > 0.0 {
                        num_y += pw.y * pv.y;
                        den_y += pw.y * pw.y;
                    }
                    if pw.z.abs() > 0.15 && pw.z * pv.z > 0.0 {
                        num_z += pw.z * pv.z;
                        den_z += pw.z * pw.z;
                    }
                }
            }

            let forearm_key = format!("{side_prefix}Forearm").to_ascii_lowercase();
            let fallback_scale = bone_scale_x_cache
                .get(&forearm_key)
                .map(|&(sx, _)| sx)
                .unwrap_or(1.0);
            let sx = if den_x > 0.1 && num_x > 0.0 {
                (num_x / den_x).clamp(0.60, 1.65)
            } else {
                fallback_scale.clamp(0.60, 1.65)
            };
            let sz = if den_z > 0.1 && num_z > 0.0 {
                (num_z / den_z).clamp(0.60, 1.65)
            } else {
                sx
            };
            let sy = if den_y > 0.1 && num_y > 0.0 {
                (num_y / den_y).clamp(0.60, 1.65)
            } else {
                (0.5 * (sx + sz)).clamp(0.60, 1.65)
            };

            local_scale_pos = Mat4::from_scale(Vec3::new(sx, sy, sz));
            local_scale_nrm = Mat4::from_scale(Vec3::new(1.0 / sx, 1.0 / sy, 1.0 / sz));
        } else if let Some(child_name) = get_primary_arm_child_name(&wb.name) {
            if let (Some(wb_child), Some(vm_child)) = (
                find_bone_by_name(world_skeleton, &world_by_name, &child_name),
                find_bone_by_name(viewmodel_skeleton, &vm_by_name, &child_name),
            ) {
                let p_w = inv_wb.transform_point3(wb_child.world_position());
                let p_v = inv_vmb.transform_point3(vm_child.world_position());
                let len_w = p_w.length();
                let len_v = p_v.length();
                if len_w > 0.05 && len_v > 0.05 {
                    let sx = (len_v / len_w).clamp(0.55, 1.85);
                    let syz = compute_viewmodel_cross_section_scale(sx);
                    bone_scale_x_cache.insert(lower.clone(), (sx, syz));

                    let q_align = create_from_to_rotation(p_w, p_v);
                    r_align = Mat4::from_quat(q_align);
                    let axis_w = p_w / len_w;
                    local_scale_pos = build_axis_scale_matrix(axis_w, sx, syz);
                    local_scale_nrm = build_axis_scale_matrix(axis_w, 1.0 / sx, 1.0 / syz);
                }
            }
        } else if let Some(parent_finger) = get_distal_tip_parent_name(&wb.name) {
            if let Some(&(sx, syz)) = bone_scale_x_cache.get(&parent_finger.to_ascii_lowercase()) {
                local_scale_pos = Mat4::from_scale(Vec3::new(sx, syz, syz));
                local_scale_nrm = Mat4::from_scale(Vec3::new(1.0 / sx, 1.0 / syz, 1.0 / syz));
            }
        }

        // Column-vector exact factorization matching C#'s row-vector:
        //   scaled = pre_scale_pos * v = (wb.world_matrix * local_scale_pos * inv_wb) * v
        //   vm_pos = rigid_mat * scaled = (vmb.world_matrix * r_align * inv_wb) * scaled
        // Separates positive rest-space scale from pure rigid SE(3) DQS so wrist/elbow/finger
        // twists preserve volume without candy-wrapper collapse.
        let pre_scale_pos = wb.world_matrix * local_scale_pos * inv_wb;
        let pre_scale_nrm = wb_rot * local_scale_nrm * inv_wb_rot;
        let rigid_mat = vmb.world_matrix * r_align * inv_wb;
        world_to_vm_dqs.insert(
            wb.id,
            VmBoneDqsTransform {
                pre_scale_pos_matrix: pre_scale_pos,
                pre_scale_nrm_matrix: pre_scale_nrm,
                rigid_dq: DualQuaternion::from_rigid_matrix(rigid_mat),
            },
        );
    }

    // First-pass B: Data-driven dorsal centering for non-thumb fingers (Finger1..4).
    // Measures each finger chain's palmar bias in viewmodel bone-local Y and lifts along dorsal +Y
    // so fingertips wrap cleanly outside L4D2 1P weapon grips.
    {
        let mut wb_id_to_chain: HashMap<i32, (&'static str, Mat4)> = HashMap::new();
        for wb in world_skeleton {
            let Some(chain_key) = get_non_thumb_finger_chain_key(&wb.name) else {
                continue;
            };
            if !world_to_vm_dqs.contains_key(&wb.id) {
                continue;
            }
            let Some(vmb) = find_bone_by_name(viewmodel_skeleton, &vm_by_name, &wb.name) else {
                continue;
            };
            if let Some(inv_vmb) = try_inverse_mat4(vmb.world_matrix) {
                wb_id_to_chain.insert(wb.id, (chain_key, inv_vmb));
            }
        }

        if !wb_id_to_chain.is_empty() {
            let mut chain_y_sum: HashMap<&'static str, (f32, usize)> = HashMap::new();
            let sample_source_parts = match preferred_bare_body_parts {
                Some(bare) if !bare.is_empty() => bare,
                _ => parts,
            };
            for part in sample_source_parts {
                if part.export_mode == PartExportMode::Hidden {
                    continue;
                }
                for v in &part.vertices {
                    if v.weight0 < 0.5 {
                        continue;
                    }
                    let Some(&(chain_key, inv_vmb)) = wb_id_to_chain.get(&v.bone0) else {
                        continue;
                    };
                    let Some(&dqs) = world_to_vm_dqs.get(&v.bone0) else {
                        continue;
                    };
                    let scaled = dqs.pre_scale_pos_matrix.transform_point3(v.position);
                    let vm_pos = dqs.rigid_dq.transform_point(scaled);
                    let local_vm = inv_vmb.transform_point3(vm_pos);
                    let entry = chain_y_sum.entry(chain_key).or_insert((0.0, 0));
                    entry.0 += local_vm.y;
                    entry.1 += 1;
                }
            }

            for wb in world_skeleton {
                let Some(&(chain_key, _)) = wb_id_to_chain.get(&wb.id) else {
                    continue;
                };
                let Some(&(sum_y, count)) = chain_y_sum.get(chain_key) else {
                    continue;
                };
                if count < 6 {
                    continue;
                }
                let mean_local_y = sum_y / count as f32;
                if mean_local_y >= -0.02 {
                    continue;
                }

                let lower = wb.name.to_ascii_lowercase();
                let is_proximal = lower.ends_with("finger1")
                    || lower.ends_with("finger2")
                    || lower.ends_with("finger3")
                    || lower.ends_with("finger4");
                let full_shift = (-mean_local_y + 0.06).clamp(0.0, 0.24);
                let shift_y = if is_proximal {
                    full_shift * 0.5
                } else {
                    full_shift
                };

                if shift_y > 1e-4 {
                    if let Some(vmb) = find_bone_by_name(viewmodel_skeleton, &vm_by_name, &wb.name)
                    {
                        if let Some(&old_dqs) = world_to_vm_dqs.get(&wb.id) {
                            let world_dorsal_offset =
                                vmb.world_matrix.transform_vector3(Vec3::new(0.0, shift_y, 0.0));
                            let shifted_dq = DualQuaternion::from_rotation_translation(
                                old_dqs.rigid_dq.real,
                                old_dqs.rigid_dq.extract_translation() + world_dorsal_offset,
                            );
                            world_to_vm_dqs.insert(
                                wb.id,
                                VmBoneDqsTransform {
                                    pre_scale_pos_matrix: old_dqs.pre_scale_pos_matrix,
                                    pre_scale_nrm_matrix: old_dqs.pre_scale_nrm_matrix,
                                    rigid_dq: shifted_dq,
                                },
                            );
                        }
                    }
                }
            }
        }
    }

    // Second pass: fold L/R_Clavicle into L/R_UpperArm reusing UpperArm's DQS transform (never
    // vm_Clavicle.world_matrix), and fold `_Ulna` plus all non-core forearm/wrist/thumb helper
    // bones directly into universal `ValveBiped` core arm bones (`Forearm` or `Hand`) so
    // third-party Workshop weapons lacking helper bones or applying aggressive clavicle twists
    // never pull vertices toward the near plane or origin.
    for wb in world_skeleton {
        if world_to_vm_bone.contains_key(&wb.id) {
            continue;
        }
        let lower = wb.name.to_ascii_lowercase();
        if lower.contains("_clavicle") {
            let upper_name = replace_ascii_case_insensitive(&wb.name, "_Clavicle", "_UpperArm");
            let (Some(wb_upper), Some(vm_upper)) = (
                find_bone_by_name(world_skeleton, &world_by_name, &upper_name),
                find_bone_by_name(viewmodel_skeleton, &vm_by_name, &upper_name),
            ) else {
                continue;
            };
            if !is_universal_vm_arm_bone(&vm_upper.name) {
                continue;
            }
            let Some(&upper_dqs) = world_to_vm_dqs.get(&wb_upper.id) else {
                continue;
            };
            arm_bone_ids.insert(wb.id);
            clavicle_bone_ids.insert(wb.id);
            world_to_vm_bone.insert(wb.id, vm_upper.id);
            world_to_vm_dqs.insert(wb.id, upper_dqs);
            continue;
        }
        if !is_viewmodel_helper_bone_name(&lower) {
            continue;
        }
        let is_left_helper = lower.contains("_l_") || lower.ends_with("_l");
        let is_right_helper = lower.contains("_r_") || lower.ends_with("_r");
        if !is_left_helper && !is_right_helper {
            continue;
        }
        let side_prefix = if is_left_helper {
            "ValveBiped.Bip01_L_"
        } else {
            "ValveBiped.Bip01_R_"
        };
        let target_suffix = if lower.contains("wrist_helper") || lower.contains("thumbroot") {
            "Hand"
        } else {
            "Forearm"
        };
        let target_name = format!("{side_prefix}{target_suffix}");
        let fallback_forearm = format!("{side_prefix}Forearm");
        let (wb_target, vm_target) = match (
            find_bone_by_name(world_skeleton, &world_by_name, &target_name),
            find_bone_by_name(viewmodel_skeleton, &vm_by_name, &target_name),
        ) {
            (Some(w), Some(v)) => (w, v),
            _ => match (
                find_bone_by_name(world_skeleton, &world_by_name, &fallback_forearm),
                find_bone_by_name(viewmodel_skeleton, &vm_by_name, &fallback_forearm),
            ) {
                (Some(w), Some(v)) => (w, v),
                _ => continue,
            },
        };
        let Some(&target_dqs) = world_to_vm_dqs.get(&wb_target.id) else {
            continue;
        };

        arm_bone_ids.insert(wb.id);
        strict_arm_bone_ids.insert(wb.id);
        distal_arm_bone_ids.insert(wb.id);
        world_to_vm_bone.insert(wb.id, vm_target.id);
        world_to_vm_dqs.insert(wb.id, target_dqs);
    }

    if strict_arm_bone_ids.is_empty() {
        return None;
    }

    // Precompute left/right arm bone segments in upright world space for Pass 3 radial filtering
    // and proximal shoulder axial clipping.
    let w_l_upper = find_bone_by_name(world_skeleton, &world_by_name, "ValveBiped.Bip01_L_UpperArm");
    let w_l_forearm =
        find_bone_by_name(world_skeleton, &world_by_name, "ValveBiped.Bip01_L_Forearm");
    let w_l_hand = find_bone_by_name(world_skeleton, &world_by_name, "ValveBiped.Bip01_L_Hand");
    let w_r_upper = find_bone_by_name(world_skeleton, &world_by_name, "ValveBiped.Bip01_R_UpperArm");
    let w_r_forearm =
        find_bone_by_name(world_skeleton, &world_by_name, "ValveBiped.Bip01_R_Forearm");
    let w_r_hand = find_bone_by_name(world_skeleton, &world_by_name, "ValveBiped.Bip01_R_Hand");

    let min_dist_to_arm_segments = |pt: Vec3, is_left_side: bool| -> f32 {
        let mut best = f32::INFINITY;
        if is_left_side {
            if let (Some(u), Some(f)) = (w_l_upper, w_l_forearm) {
                best = best.min(
                    pt.distance(closest_point_on_segment(pt, u.world_position(), f.world_position())),
                );
            }
            if let (Some(f), Some(h)) = (w_l_forearm, w_l_hand) {
                best = best.min(
                    pt.distance(closest_point_on_segment(pt, f.world_position(), h.world_position())),
                );
            }
        } else {
            if let (Some(u), Some(f)) = (w_r_upper, w_r_forearm) {
                best = best.min(
                    pt.distance(closest_point_on_segment(pt, u.world_position(), f.world_position())),
                );
            }
            if let (Some(f), Some(h)) = (w_r_forearm, w_r_hand) {
                best = best.min(
                    pt.distance(closest_point_on_segment(pt, f.world_position(), h.world_position())),
                );
            }
        }
        best
    };

    let has_l_axis = match (w_l_upper, w_l_forearm) {
        (Some(u), Some(f)) => f.world_position().distance_squared(u.world_position()) > 1e-4,
        _ => false,
    };
    let l_upper_pos = if has_l_axis {
        w_l_upper.map(SmdBone::world_position).unwrap_or(Vec3::ZERO)
    } else {
        Vec3::ZERO
    };
    let l_forearm_pos = if has_l_axis {
        w_l_forearm.map(SmdBone::world_position).unwrap_or(Vec3::ZERO)
    } else {
        Vec3::ZERO
    };
    let l_hand_pos = w_l_hand.map(SmdBone::world_position).unwrap_or(l_forearm_pos);
    let l_upper_len = if has_l_axis {
        l_forearm_pos.distance(l_upper_pos)
    } else {
        1.0
    };
    let l_upper_dir = if has_l_axis {
        (l_forearm_pos - l_upper_pos) / l_upper_len
    } else {
        Vec3::X
    };

    let has_r_axis = match (w_r_upper, w_r_forearm) {
        (Some(u), Some(f)) => f.world_position().distance_squared(u.world_position()) > 1e-4,
        _ => false,
    };
    let r_upper_pos = if has_r_axis {
        w_r_upper.map(SmdBone::world_position).unwrap_or(Vec3::ZERO)
    } else {
        Vec3::ZERO
    };
    let r_forearm_pos = if has_r_axis {
        w_r_forearm.map(SmdBone::world_position).unwrap_or(Vec3::ZERO)
    } else {
        Vec3::ZERO
    };
    let r_hand_pos = w_r_hand.map(SmdBone::world_position).unwrap_or(r_forearm_pos);
    let r_upper_len = if has_r_axis {
        r_forearm_pos.distance(r_upper_pos)
    } else {
        1.0
    };
    let r_upper_dir = if has_r_axis {
        (r_forearm_pos - r_upper_pos) / r_upper_len
    } else {
        Vec3::X
    };

    let core_arm_bone_ids: HashSet<i32> = strict_arm_bone_ids.clone();

    // Third pass: map only tight non-PhysBone auxiliary children under UpperArm / Forearm / Ulna /
    // Hand / Finger* (within 2.75" of the arm bone axis and strictly distal to UpperArm t >= 0.0;
    // exclude VRCPhysBone chains, behind-shoulder pauldrons/capes, and tags/ribbons).
    for wb in world_skeleton {
        if world_to_vm_bone.contains_key(&wb.id) {
            continue;
        }
        if wb.is_from_vrc_phys_bone || wb.has_phys_bone_spec || wb.is_jiggle_bone {
            continue;
        }

        let mut blocked_by_phys_bone = false;
        let mut core_ancestor_id: Option<i32> = None;
        let mut cur = wb.parent_id;
        let mut hops = 0usize;
        while cur >= 0 && hops <= world_skeleton.len() {
            hops += 1;
            if core_arm_bone_ids.contains(&cur) {
                core_ancestor_id = Some(cur);
                break;
            }
            let Some(&anc_idx) = world_id_to_idx.get(&cur) else {
                break;
            };
            let anc = &world_skeleton[anc_idx];
            if anc.is_from_vrc_phys_bone || anc.has_phys_bone_spec || anc.is_jiggle_bone {
                blocked_by_phys_bone = true;
                break;
            }
            if anc.name.to_ascii_lowercase().contains("_clavicle") {
                // Stop at Clavicle so collar/necklace bones never leak into 1P arms
                break;
            }
            cur = anc.parent_id;
        }

        if blocked_by_phys_bone {
            continue;
        }
        let Some(anc_id) = core_ancestor_id else {
            continue;
        };
        let Some(&vmb_id) = world_to_vm_bone.get(&anc_id) else {
            continue;
        };
        let Some(&anc_dqs) = world_to_vm_dqs.get(&anc_id) else {
            continue;
        };
        let Some(&anc_idx) = world_id_to_idx.get(&anc_id) else {
            continue;
        };

        let is_left_aux = world_skeleton[anc_idx]
            .name
            .to_ascii_lowercase()
            .contains("_l_");
        let aux_t = if is_left_aux {
            has_l_axis.then(|| (wb.world_position() - l_upper_pos).dot(l_upper_dir) / l_upper_len)
        } else {
            has_r_axis.then(|| (wb.world_position() - r_upper_pos).dot(r_upper_dir) / r_upper_len)
        };
        if aux_t.is_some_and(|t| t < 0.0) {
            continue;
        }
        let radial_dist = min_dist_to_arm_segments(wb.world_position(), is_left_aux);
        if radial_dist.is_finite() && radial_dist > 2.75 {
            continue;
        }

        arm_bone_ids.insert(wb.id);
        strict_arm_bone_ids.insert(wb.id);
        if distal_arm_bone_ids.contains(&anc_id) {
            distal_arm_bone_ids.insert(wb.id);
        }
        world_to_vm_bone.insert(wb.id, vmb_id);
        world_to_vm_dqs.insert(wb.id, anc_dqs);
    }

    // Build torso/neck/head exclusion set (Pelvis/Spine*/Chest/Neck*/Head*, excluding Clavicle)
    // so cross-chest/back triangles with > 35% torso/head weight are dropped before DQS remapping.
    let mut torso_head_bone_ids: HashSet<i32> = HashSet::new();
    for wb in world_skeleton {
        if arm_bone_ids.contains(&wb.id) {
            continue;
        }
        let lower = wb.name.to_ascii_lowercase();
        if lower.contains("_pelvis")
            || lower.contains("_spine")
            || lower.contains("_chest")
            || lower.contains("_neck")
            || lower.contains("_head")
        {
            torso_head_bone_ids.insert(wb.id);
        }
    }
    for wb in world_skeleton {
        if arm_bone_ids.contains(&wb.id) || torso_head_bone_ids.contains(&wb.id) {
            continue;
        }
        let mut cur = wb.parent_id;
        let mut hops = 0usize;
        while cur >= 0 && hops <= world_skeleton.len() {
            hops += 1;
            if arm_bone_ids.contains(&cur) {
                break;
            }
            if torso_head_bone_ids.contains(&cur) {
                torso_head_bone_ids.insert(wb.id);
                break;
            }
            let Some(&p_idx) = world_id_to_idx.get(&cur) else {
                break;
            };
            cur = world_skeleton[p_idx].parent_id;
        }
    }

    let mut left_world_arm_ids: HashSet<i32> = HashSet::new();
    let mut right_world_arm_ids: HashSet<i32> = HashSet::new();
    for &id in &arm_bone_ids {
        let Some(&idx) = world_id_to_idx.get(&id) else {
            continue;
        };
        let lower = world_skeleton[idx].name.to_ascii_lowercase();
        if lower.contains("_l_") {
            left_world_arm_ids.insert(id);
        } else if lower.contains("_r_") {
            right_world_arm_ids.insert(id);
        } else {
            let mut cur = world_skeleton[idx].parent_id;
            let mut hops = 0usize;
            while cur >= 0 && hops <= world_skeleton.len() {
                hops += 1;
                let Some(&p_idx) = world_id_to_idx.get(&cur) else {
                    break;
                };
                let p_lower = world_skeleton[p_idx].name.to_ascii_lowercase();
                if p_lower.contains("_l_") {
                    left_world_arm_ids.insert(id);
                    break;
                }
                if p_lower.contains("_r_") {
                    right_world_arm_ids.insert(id);
                    break;
                }
                cur = world_skeleton[p_idx].parent_id;
            }
        }
    }

    let is_proximal_shoulder_vertex = |v: &RetargetedVertex, is_left_side: bool| -> bool {
        if sum_weight_on_set(v, &distal_arm_bone_ids) >= 0.35 {
            return false;
        }
        if is_left_side {
            if !has_l_axis {
                return false;
            }
            let t = (v.position - l_upper_pos).dot(l_upper_dir) / l_upper_len;
            if t >= 0.02 {
                return false;
            }
            let d_upper_sq = v.position.distance_squared(l_upper_pos);
            let d_forearm_sq = v.position.distance_squared(l_forearm_pos);
            let d_hand_sq = if w_l_hand.is_some() {
                v.position.distance_squared(l_hand_pos)
            } else {
                f32::INFINITY
            };
            d_upper_sq < d_forearm_sq && d_upper_sq < d_hand_sq
        } else {
            if !has_r_axis {
                return false;
            }
            let t = (v.position - r_upper_pos).dot(r_upper_dir) / r_upper_len;
            if t >= 0.02 {
                return false;
            }
            let d_upper_sq = v.position.distance_squared(r_upper_pos);
            let d_forearm_sq = v.position.distance_squared(r_forearm_pos);
            let d_hand_sq = if w_r_hand.is_some() {
                v.position.distance_squared(r_hand_pos)
            } else {
                f32::INFINITY
            };
            d_upper_sq < d_forearm_sq && d_upper_sq < d_hand_sq
        }
    };

    // Spatial bounds preventing stray hip/skirt triangles from leaking into v_arms
    let pelvis_z = find_bone_by_name(world_skeleton, &world_by_name, "ValveBiped.Bip01_Pelvis")
        .map(|b| b.world_position().z)
        .unwrap_or(0.0);
    let mut distal_world_positions: Vec<Vec3> = Vec::with_capacity(distal_arm_bone_ids.len());
    let mut min_distal_bone_z = f32::INFINITY;
    for &id in &distal_arm_bone_ids {
        if let Some(&idx) = world_id_to_idx.get(&id) {
            let p = world_skeleton[idx].world_position();
            distal_world_positions.push(p);
            if p.z < min_distal_bone_z {
                min_distal_bone_z = p.z;
            }
        }
    }

    // Precompute viewmodel forearm twist specs
    let left_vm_forearm =
        build_viewmodel_forearm_twist_spec(viewmodel_skeleton, &vm_by_name, "ValveBiped.Bip01_L_");
    let right_vm_forearm =
        build_viewmodel_forearm_twist_spec(viewmodel_skeleton, &vm_by_name, "ValveBiped.Bip01_R_");

    // Build side, distal, and hand/finger sets in viewmodel bone space for post-DQS
    // anti-occlusion guard and glove/sleeve/cap stages.
    let mut left_vm_ids: HashSet<i32> = HashSet::new();
    let mut right_vm_ids: HashSet<i32> = HashSet::new();
    let mut left_distal_vm_ids: HashSet<i32> = HashSet::new();
    let mut right_distal_vm_ids: HashSet<i32> = HashSet::new();
    let mut hand_finger_vm_ids: HashSet<i32> = HashSet::new();
    for vmb in viewmodel_skeleton {
        let lower = vmb.name.to_ascii_lowercase();
        let is_l = lower.contains("_l_");
        let is_r = lower.contains("_r_");
        if !is_l && !is_r {
            continue;
        }
        if is_l {
            left_vm_ids.insert(vmb.id);
        } else {
            right_vm_ids.insert(vmb.id);
        }

        if lower.contains("_hand") || lower.contains("_finger") {
            hand_finger_vm_ids.insert(vmb.id);
        }

        let is_distal = lower.contains("_hand")
            || lower.contains("_finger")
            || lower.contains("_driven_ulna");
        if is_distal {
            if is_l {
                left_distal_vm_ids.insert(vmb.id);
            } else {
                right_distal_vm_ids.insert(vmb.id);
            }
        }
    }

    // Viewmodel-space upper-arm and forearm axes for post-DQS anti-occlusion guard
    let build_vm_side_axes = |prefix: &str| -> Option<(Vec3, Vec3, f32, Vec3, Vec3, f32)> {
        let vm_u = find_bone_by_name(viewmodel_skeleton, &vm_by_name, &format!("{prefix}UpperArm"))?;
        let vm_f = find_bone_by_name(viewmodel_skeleton, &vm_by_name, &format!("{prefix}Forearm"))?;
        let vm_h = find_bone_by_name(viewmodel_skeleton, &vm_by_name, &format!("{prefix}Hand"))?;
        let u_pos = vm_u.world_position();
        let f_pos = vm_f.world_position();
        let u_raw = f_pos - u_pos;
        let f_raw = vm_h.world_position() - f_pos;
        let u_len = u_raw.length();
        let f_len = f_raw.length();
        if u_len < 1e-3 || f_len < 1e-3 {
            return None;
        }
        Some((u_pos, u_raw / u_len, u_len, f_pos, f_raw / f_len, f_len))
    };
    let left_vm_axes = build_vm_side_axes("ValveBiped.Bip01_L_");
    let right_vm_axes = build_vm_side_axes("ValveBiped.Bip01_R_");

    let source_parts = match preferred_bare_body_parts {
        Some(bare) if !bare.is_empty() => bare,
        _ => parts,
    };

    let mut collected_tris: Vec<VmArmTriangle> = Vec::new();
    for part in source_parts {
        if part.export_mode == PartExportMode::Hidden {
            continue;
        }
        for sm in &part.sub_meshes {
            let mat = materials.and_then(|mats| {
                usize::try_from(sm.material_index)
                    .ok()
                    .and_then(|idx| mats.get(idx))
            });
            let is_opaque = is_viewmodel_material_opaque(mat);

            let end = part
                .vertices
                .len()
                .min(sm.start_vertex.saturating_add(sm.vertex_count));
            let mut i = sm.start_vertex;
            while i + 2 < end {
                let v0 = &part.vertices[i];
                let v1 = &part.vertices[i + 1];
                let v2 = &part.vertices[i + 2];
                i += 3;

                if sum_weight_on_set(v0, &torso_head_bone_ids) > 0.15
                    || sum_weight_on_set(v1, &torso_head_bone_ids) > 0.15
                    || sum_weight_on_set(v2, &torso_head_bone_ids) > 0.15
                {
                    continue;
                }

                if sum_weight_on_set(v0, &clavicle_bone_ids) > 0.45
                    || sum_weight_on_set(v1, &clavicle_bone_ids) > 0.45
                    || sum_weight_on_set(v2, &clavicle_bone_ids) > 0.45
                {
                    continue;
                }

                if !is_arm_vertex(v0, &arm_bone_ids, &strict_arm_bone_ids)
                    || !is_arm_vertex(v1, &arm_bone_ids, &strict_arm_bone_ids)
                    || !is_arm_vertex(v2, &arm_bone_ids, &strict_arm_bone_ids)
                {
                    continue;
                }

                // Behind-shoulder axial clip along UpperArm -> Forearm
                let l_world_w = sum_weight_on_set(v0, &left_world_arm_ids)
                    + sum_weight_on_set(v1, &left_world_arm_ids)
                    + sum_weight_on_set(v2, &left_world_arm_ids);
                let r_world_w = sum_weight_on_set(v0, &right_world_arm_ids)
                    + sum_weight_on_set(v1, &right_world_arm_ids)
                    + sum_weight_on_set(v2, &right_world_arm_ids);
                let is_left_world = l_world_w >= r_world_w;
                if is_proximal_shoulder_vertex(v0, is_left_world)
                    || is_proximal_shoulder_vertex(v1, is_left_world)
                    || is_proximal_shoulder_vertex(v2, is_left_world)
                {
                    continue;
                }

                // Spatial filter in upright world space before remapping:
                // block skirt/hip triangles carrying stray arm weights while preserving A-pose hands.
                let centroid = (v0.position + v1.position + v2.position) * (1.0 / 3.0);
                if centroid.z < pelvis_z + 2.0 {
                    let has_distal_weight = sum_weight_on_set(v0, &distal_arm_bone_ids) >= 0.45
                        || sum_weight_on_set(v1, &distal_arm_bone_ids) >= 0.45
                        || sum_weight_on_set(v2, &distal_arm_bone_ids) >= 0.45;
                    if !has_distal_weight || centroid.z < min_distal_bone_z - 3.5 {
                        continue;
                    }

                    let mut min_dist_sq = f32::INFINITY;
                    for &dp in &distal_world_positions {
                        let d_sq = centroid.distance_squared(dp);
                        if d_sq < min_dist_sq {
                            min_dist_sq = d_sq;
                        }
                    }
                    if min_dist_sq > 6.5 * 6.5 {
                        continue;
                    }
                }

                let rv0 = remap_vertex_to_viewmodel_dqs(
                    v0,
                    &world_to_vm_bone,
                    &world_to_vm_dqs,
                    &left_vm_forearm,
                    &right_vm_forearm,
                );
                let rv1 = remap_vertex_to_viewmodel_dqs(
                    v1,
                    &world_to_vm_bone,
                    &world_to_vm_dqs,
                    &left_vm_forearm,
                    &right_vm_forearm,
                );
                let rv2 = remap_vertex_to_viewmodel_dqs(
                    v2,
                    &world_to_vm_bone,
                    &world_to_vm_dqs,
                    &left_vm_forearm,
                    &right_vm_forearm,
                );

                let l_w = sum_weight_on_set(&rv0, &left_vm_ids)
                    + sum_weight_on_set(&rv1, &left_vm_ids)
                    + sum_weight_on_set(&rv2, &left_vm_ids);
                let r_w = sum_weight_on_set(&rv0, &right_vm_ids)
                    + sum_weight_on_set(&rv1, &right_vm_ids)
                    + sum_weight_on_set(&rv2, &right_vm_ids);
                let is_left = l_w >= r_w;

                // Post-DQS view-space geometric anti-occlusion guard:
                // 1. Discard triangles with any non-distal vertex behind vm_UpperArm (t < -0.02)
                //    so behind-shoulder sleeves/deltoids never sweep into the 51-deg near plane.
                // 2. Discard triangles with any non-hand/finger vertex (hand_finger_w < 0.25)
                //    hanging past the wrist (t_vm_forearm > 1.12), trimming furisode/long cuffs.
                let vm_axes = if is_left { left_vm_axes } else { right_vm_axes };
                if let Some((u_pos, u_axis, u_len, f_pos, f_axis, f_len)) = vm_axes {
                    let side_distal_ids = if is_left {
                        &left_distal_vm_ids
                    } else {
                        &right_distal_vm_ids
                    };
                    let violates_vm_bounds = [&rv0, &rv1, &rv2].into_iter().any(|rv| {
                        let t_vm_upper = (rv.position - u_pos).dot(u_axis) / u_len;
                        if sum_weight_on_set(rv, side_distal_ids) < 0.35 && t_vm_upper < -0.02 {
                            return true;
                        }
                        let t_vm_forearm = (rv.position - f_pos).dot(f_axis) / f_len;
                        sum_weight_on_set(rv, &hand_finger_vm_ids) < 0.25 && t_vm_forearm > 1.12
                    });
                    if violates_vm_bounds {
                        continue;
                    }
                }

                collected_tris.push(VmArmTriangle {
                    material_index: sm.material_index,
                    is_opaque,
                    is_left,
                    v0: rv0,
                    v1: rv1,
                    v2: rv2,
                });
            }
        }
    }

    if collected_tris.is_empty() {
        return None;
    }

    // 0. Smooth cosine/Hermite forearm-to-hand twist transition strictly on universal core bones
    //    (Forearm -> Hand) to eliminate mid-forearm twist kinks/pinching under 1P weapon pronation.
    smooth_viewmodel_forearm_twist_weights(&mut collected_tris, viewmodel_skeleton);

    // 1. Glove inner-skin occlusion culling & cuff weight sync on distal wrist/hand/finger region
    let final_tris =
        cull_covered_glove_inner_skin_triangles(collected_tris, &left_distal_vm_ids, &right_distal_vm_ids);

    // 2. Sleeve inner-skin occlusion culling along upper/forearm
    let mut final_tris = cull_sleeve_covered_inner_arm_triangles(final_tris, viewmodel_skeleton);

    // 3. Extreme giant-sleeve (> 4.5" radius) safety clamp preserving normal sleeve taper
    compress_excessive_first_person_sleeve_flare(&mut final_tris, viewmodel_skeleton);

    // 4. Recessed multi-bone conformal proximal shoulder open-boundary capping
    cap_proximal_arm_open_boundaries(
        &mut final_tris,
        viewmodel_skeleton,
        &left_distal_vm_ids,
        &right_distal_vm_ids,
    );

    // Deterministic submesh grouping by material index
    let mut tris_by_mat: BTreeMap<i32, Vec<RetargetedVertex>> = BTreeMap::new();
    for tri in final_tris {
        let bucket = tris_by_mat.entry(tri.material_index).or_default();
        bucket.push(tri.v0);
        bucket.push(tri.v1);
        bucket.push(tri.v2);
    }

    let mut vm_part = RetargetedMeshPart {
        name: "v_arms".to_owned(),
        export_mode: PartExportMode::AlwaysVisible,
        ..RetargetedMeshPart::default()
    };

    for (mat_idx, verts) in tris_by_mat {
        if verts.is_empty() {
            continue;
        }
        let start = vm_part.vertices.len();
        let count = verts.len();
        vm_part.vertices.extend(verts);
        vm_part.sub_meshes.push(RetargetedSubMesh {
            material_index: mat_idx,
            start_vertex: start,
            vertex_count: count,
        });
    }

    if vm_part.vertices.is_empty() {
        None
    } else {
        Some(vm_part)
    }
}

/// Computes the default recommended set of mesh part names to include in 1st-person viewmodel
/// arms (`v_arms`): humanoid bare body/hand meshes plus tight non-PhysBone arm warmers/gloves
/// (`>= 85%` arm/finger weight, `< 2%` torso/head/leg weight, `< 20%` PhysBone weight, 95th-pct
/// radial distance `<= 3.2"`), falling back to any forearm/hand-weighted part when no monolithic
/// humanoid body mesh is present.
pub fn build_first_person_recommended_part_names(scene: &AvatarScene) -> HashSet<String> {
    let mut recommended: HashSet<String> = HashSet::new();
    let mut recommended_ci: HashSet<String> = HashSet::new();
    if scene.bones.is_empty() || scene.mesh_parts.is_empty() {
        return recommended;
    }

    let nearest_role = build_nearest_humanoid_role_map(&scene.bones);
    let has_any_active = scene
        .mesh_parts
        .iter()
        .any(|p| p.default_active && p.vertices.len() >= 3);

    let mut eval_parts: Vec<(&AvatarMeshPart, PartExportMode)> =
        Vec::with_capacity(scene.mesh_parts.len());
    let mut total_scene_verts = 0usize;
    for p in &scene.mesh_parts {
        total_scene_verts += p.vertices.len();
        let mode = if !has_any_active || p.default_active {
            PartExportMode::AlwaysVisible
        } else {
            PartExportMode::Hidden
        };
        eval_parts.push((p, mode));
    }

    let mut body_skin_indices = identify_humanoid_body_skin_candidate_parts(
        scene,
        &eval_parts,
        DEFAULT_MIN_BODY_SKIN_CANDIDATE_VERTICES,
    );
    if body_skin_indices.is_empty() && total_scene_verts < 12_000 {
        body_skin_indices = identify_humanoid_body_skin_candidate_parts(scene, &eval_parts, 0);
    }

    for &idx in &body_skin_indices {
        let bp = &scene.mesh_parts[idx];
        if has_significant_forearm_or_hand_weights(bp, &nearest_role) {
            if recommended_ci.insert(bp.name.to_ascii_lowercase()) {
                recommended.insert(bp.name.clone());
            }
        }
    }

    add_tight_arm_warmer_and_glove_recommendations(
        scene,
        &nearest_role,
        &mut recommended,
        &mut recommended_ci,
    );

    if !recommended.is_empty() {
        let min_verts = if total_scene_verts < 12_000 {
            0
        } else {
            DEFAULT_MIN_BODY_SKIN_CANDIDATE_VERTICES
        };
        for p in &scene.mesh_parts {
            if !p.default_active
                && is_humanoid_body_skin_candidate_part(p, &nearest_role, min_verts)
                && has_significant_forearm_or_hand_weights(p, &nearest_role)
                && recommended_ci.insert(p.name.to_ascii_lowercase())
            {
                recommended.insert(p.name.clone());
            }
        }
        return recommended;
    }

    // Fallback when no monolithic humanoid body mesh is present
    for p in &scene.mesh_parts {
        if has_significant_forearm_or_hand_weights(p, &nearest_role)
            && recommended_ci.insert(p.name.to_ascii_lowercase())
        {
            recommended.insert(p.name.clone());
        }
    }

    recommended
}

/// Single-source-of-truth default recommendation for whether `part` should be included in
/// first-person viewmodel arms (`v_arms`).
pub fn recommend_include_in_first_person_arms(scene: &AvatarScene, part: &AvatarMeshPart) -> bool {
    if part.vertices.len() < 3 || scene.bones.is_empty() {
        return false;
    }
    let recommended = build_first_person_recommended_part_names(scene);
    contains_name_ci(&recommended, &part.name)
}

/// Case-insensitive membership test on a part-name `HashSet`.
#[inline]
pub fn contains_name_ci(names: &HashSet<String>, target: &str) -> bool {
    names.contains(target) || names.iter().any(|n| n.eq_ignore_ascii_case(target))
}

/// Returns `true` when any non-body-skin part included in 1P carries significant upper/forearm
/// sleeve coverage, indicating that external sleeves/arm-warmers are covering the arms in 1P.
///
/// Each element of `included_1p_entries` is `(original_part, is_body_skin_part)`.
pub fn has_external_arm_covering_part_in_1p(
    scene: &AvatarScene,
    included_1p_entries: &[(&AvatarMeshPart, bool)],
) -> bool {
    if scene.bones.is_empty() || included_1p_entries.is_empty() {
        return false;
    }

    let nearest_role = build_nearest_humanoid_role_map(&scene.bones);

    for &(part, is_body_skin_part) in included_1p_entries {
        if is_body_skin_part || part.vertices.len() < 3 {
            continue;
        }

        let mut sleeve_verts = 0usize;
        for v in &part.vertices {
            let mut arm_segment_weight = 0.0f32;
            for (b, w) in v.weights.pairs() {
                if w <= 1e-5 || b < 0 {
                    continue;
                }
                let Some(&role) = nearest_role.get(b as usize) else {
                    continue;
                };
                if matches!(
                    role,
                    HumanoidBone::LeftUpperArm
                        | HumanoidBone::RightUpperArm
                        | HumanoidBone::LeftLowerArm
                        | HumanoidBone::RightLowerArm
                ) {
                    arm_segment_weight += w;
                }
            }
            if arm_segment_weight >= 0.25 {
                sleeve_verts += 1;
            }
        }

        let threshold = if part.vertices.len() < 200 { 3 } else { 30 };
        if sleeve_verts >= threshold {
            return true;
        }
    }

    false
}

/// Resolves the mesh source to use for 1st-person viewmodel arm generation: prefers the
/// pre-preprocess intact bare-arm snapshot (`intact_1p_mesh`) for bare body skin parts whenever
/// no external sleeve/arm-warmer is active in 1P; otherwise uses `original_part`.
pub fn resolve_first_person_source_mesh<'a>(
    original_part: &'a AvatarMeshPart,
    is_body_skin_part: bool,
    has_external_arm_covering_part_in_1p: bool,
) -> &'a AvatarMeshPart {
    if is_body_skin_part && !has_external_arm_covering_part_in_1p {
        if let Some(intact) = original_part.intact_1p_mesh.as_deref() {
            if !intact.vertices.is_empty() {
                return intact;
            }
        }
    }
    original_part
}

// -------------------------------------------------------------------------
// Internal helpers
// -------------------------------------------------------------------------

/// Distributes a smooth C1 cosine weight transition between `Forearm` and `Hand` along the distal
/// forearm (`t in [0.30, 0.98]`), preventing abrupt mid-forearm pronation kinks/pinching without
/// relying on non-core helper bones (`wrist_helper*`, `hlp_ulna*`, `Driven_ulna`, `Forearm_driven`).
fn smooth_viewmodel_forearm_twist_weights(
    triangles: &mut [VmArmTriangle],
    vm_bones: &[SmdBone],
) {
    if triangles.is_empty() || vm_bones.is_empty() {
        return;
    }

    let vm_by_name = build_bone_name_map(vm_bones);
    let mut finger_vm_ids: HashSet<i32> = HashSet::new();
    for b in vm_bones {
        if b.name.to_ascii_lowercase().contains("_finger") {
            finger_vm_ids.insert(b.id);
        }
    }

    let build_side = |prefix: &str| -> Option<(i32, i32, Vec3, Vec3, f32)> {
        let fa = find_bone_by_name(vm_bones, &vm_by_name, &format!("{prefix}Forearm"))?;
        let ha = find_bone_by_name(vm_bones, &vm_by_name, &format!("{prefix}Hand"))?;
        let f_pos = fa.world_position();
        let axis_raw = ha.world_position() - f_pos;
        let f_len = axis_raw.length();
        if f_len < 1e-3 {
            return None;
        }
        Some((fa.id, ha.id, f_pos, axis_raw / f_len, f_len))
    };

    let left_spec = build_side("ValveBiped.Bip01_L_");
    let right_spec = build_side("ValveBiped.Bip01_R_");
    if left_spec.is_none() && right_spec.is_none() {
        return;
    }

    let smooth_vertex =
        |v: RetargetedVertex, spec: (i32, i32, Vec3, Vec3, f32)| -> RetargetedVertex {
            let (fa_id, ha_id, f_pos, f_axis, f_len) = spec;
            if sum_weight_on_set(&v, &finger_vm_ids) > 0.05 {
                return v;
            }

            let t = (v.position - f_pos).dot(f_axis) / f_len;
            if t <= 0.30 || t >= 0.98 {
                return v;
            }

            let mut accum: HashMap<i32, f32> = HashMap::with_capacity(4);
            let links = v.link_count.clamp(1, 3);
            for k in 0..links {
                let (b, w) = match k {
                    0 => (v.bone0, v.weight0),
                    1 => (v.bone1, v.weight1),
                    _ => (v.bone2, v.weight2),
                };
                if w > 1e-6 {
                    *accum.entry(b).or_insert(0.0) += w;
                }
            }

            let w_fa = accum.get(&fa_id).copied().unwrap_or(0.0);
            let w_ha = accum.get(&ha_id).copied().unwrap_or(0.0);
            let w_pair = w_fa + w_ha;
            if w_pair < 0.50 {
                return v;
            }

            let u = ((t - 0.30) / 0.68).clamp(0.0, 1.0);
            let cosine_h = 0.5 - 0.5 * (std::f32::consts::PI * u).cos();
            let target_hand_frac = cosine_h * 0.85;
            let orig_hand_frac = (w_ha / w_pair).clamp(0.0, 1.0);
            let blended_hand_frac = (orig_hand_frac * 0.35 + target_hand_frac * 0.65).clamp(0.0, 0.92);

            let new_ha = w_pair * blended_hand_frac;
            let new_fa = (w_pair - new_ha).max(0.0);
            if new_fa > 1e-5 {
                accum.insert(fa_id, new_fa);
            } else {
                accum.remove(&fa_id);
            }
            if new_ha > 1e-5 {
                accum.insert(ha_id, new_ha);
            } else {
                accum.remove(&ha_id);
            }

            create_top3_normalized_vertex(v.position, v.normal, v.uv, &accum, fa_id)
        };

    for tri in triangles.iter_mut() {
        let Some(spec) = (if tri.is_left { left_spec } else { right_spec }) else {
            continue;
        };
        tri.v0 = smooth_vertex(tri.v0, spec);
        tri.v1 = smooth_vertex(tri.v1, spec);
        tri.v2 = smooth_vertex(tri.v2, spec);
    }
}

#[inline]
fn try_inverse_mat4(m: Mat4) -> Option<Mat4> {
    if m.determinant().abs() > 1e-12 {
        let inv = m.inverse();
        if inv.is_finite() {
            return Some(inv);
        }
    }
    None
}

#[inline]
fn is_viewmodel_material_opaque(mat: Option<&AvatarMaterial>) -> bool {
    let Some(mat) = mat else {
        return true;
    };
    mat.alpha_mode == MaterialAlphaMode::Opaque
        && !mat.force_alpha_test
        && (mat.has_explicit_unity_material || mat.base_color.w >= 0.98)
}

#[inline]
fn closest_point_on_segment(p: Vec3, a: Vec3, b: Vec3) -> Vec3 {
    let ab = b - a;
    let len_sq = ab.length_squared();
    if len_sq <= 1e-8 {
        return a;
    }
    let t = ((p - a).dot(ab) / len_sq).clamp(0.0, 1.0);
    a + ab * t
}

fn build_axis_scale_matrix(unit_axis: Vec3, sx: f32, syz: f32) -> Mat4 {
    let d = sx - syz;
    let ux = unit_axis.x;
    let uy = unit_axis.y;
    let uz = unit_axis.z;
    // Symmetric matrix: syz * I + (sx - syz) * (u * u^T)
    Mat4::from_cols(
        Vec4::new(syz + d * ux * ux, d * uy * ux, d * uz * ux, 0.0),
        Vec4::new(d * ux * uy, syz + d * uy * uy, d * uz * uy, 0.0),
        Vec4::new(d * ux * uz, d * uy * uz, syz + d * uz * uz, 0.0),
        Vec4::W,
    )
}

fn replace_ascii_case_insensitive(haystack: &str, needle: &str, replacement: &str) -> String {
    let lower_h = haystack.to_ascii_lowercase();
    let lower_n = needle.to_ascii_lowercase();
    if let Some(pos) = lower_h.find(&lower_n) {
        let mut out = String::with_capacity(haystack.len() + replacement.len());
        out.push_str(&haystack[..pos]);
        out.push_str(replacement);
        out.push_str(&haystack[pos + needle.len()..]);
        out
    } else {
        haystack.to_owned()
    }
}

fn get_primary_arm_child_name(bone_name: &str) -> Option<String> {
    let lower = bone_name.to_ascii_lowercase();
    if lower.ends_with("_upperarm") {
        let prefix = &bone_name[..bone_name.len() - "_upperarm".len()];
        return Some(format!("{prefix}_Forearm"));
    }
    if lower.ends_with("_forearm") {
        let prefix = &bone_name[..bone_name.len() - "_forearm".len()];
        return Some(format!("{prefix}_Hand"));
    }
    for f in 0..=4 {
        let prox = format!("_finger{f}");
        if lower.ends_with(&prox) {
            return Some(format!("{bone_name}1"));
        }
        let mid = format!("_finger{f}1");
        if lower.ends_with(&mid) {
            let stem = &bone_name[..bone_name.len() - 1];
            return Some(format!("{stem}2"));
        }
    }
    None
}

fn get_distal_tip_parent_name(bone_name: &str) -> Option<String> {
    let lower = bone_name.to_ascii_lowercase();
    for f in 0..=4 {
        let dist = format!("_finger{f}2");
        if lower.ends_with(&dist) {
            let stem = &bone_name[..bone_name.len() - 1];
            return Some(format!("{stem}1"));
        }
    }
    None
}

fn get_non_thumb_finger_chain_key(bone_name: &str) -> Option<&'static str> {
    let lower = bone_name.to_ascii_lowercase();
    const CHAINS: [(&str, [&str; 3]); 8] = [
        ("L_Finger1", ["_l_finger1", "_l_finger11", "_l_finger12"]),
        ("L_Finger2", ["_l_finger2", "_l_finger21", "_l_finger22"]),
        ("L_Finger3", ["_l_finger3", "_l_finger31", "_l_finger32"]),
        ("L_Finger4", ["_l_finger4", "_l_finger41", "_l_finger42"]),
        ("R_Finger1", ["_r_finger1", "_r_finger11", "_r_finger12"]),
        ("R_Finger2", ["_r_finger2", "_r_finger21", "_r_finger22"]),
        ("R_Finger3", ["_r_finger3", "_r_finger31", "_r_finger32"]),
        ("R_Finger4", ["_r_finger4", "_r_finger41", "_r_finger42"]),
    ];
    for &(key, suffixes) in &CHAINS {
        if suffixes.iter().any(|s| lower.ends_with(s)) {
            return Some(key);
        }
    }
    None
}

#[inline]
fn is_finger_role(r: HumanoidBone) -> bool {
    matches!(
        r,
        HumanoidBone::LeftThumbProximal
            | HumanoidBone::LeftThumbIntermediate
            | HumanoidBone::LeftThumbDistal
            | HumanoidBone::LeftIndexProximal
            | HumanoidBone::LeftIndexIntermediate
            | HumanoidBone::LeftIndexDistal
            | HumanoidBone::LeftMiddleProximal
            | HumanoidBone::LeftMiddleIntermediate
            | HumanoidBone::LeftMiddleDistal
            | HumanoidBone::LeftRingProximal
            | HumanoidBone::LeftRingIntermediate
            | HumanoidBone::LeftRingDistal
            | HumanoidBone::LeftLittleProximal
            | HumanoidBone::LeftLittleIntermediate
            | HumanoidBone::LeftLittleDistal
            | HumanoidBone::RightThumbProximal
            | HumanoidBone::RightThumbIntermediate
            | HumanoidBone::RightThumbDistal
            | HumanoidBone::RightIndexProximal
            | HumanoidBone::RightIndexIntermediate
            | HumanoidBone::RightIndexDistal
            | HumanoidBone::RightMiddleProximal
            | HumanoidBone::RightMiddleIntermediate
            | HumanoidBone::RightMiddleDistal
            | HumanoidBone::RightRingProximal
            | HumanoidBone::RightRingIntermediate
            | HumanoidBone::RightRingDistal
            | HumanoidBone::RightLittleProximal
            | HumanoidBone::RightLittleIntermediate
            | HumanoidBone::RightLittleDistal
    )
}

#[inline]
fn is_forearm_or_hand_role(r: HumanoidBone) -> bool {
    matches!(
        r,
        HumanoidBone::LeftLowerArm
            | HumanoidBone::RightLowerArm
            | HumanoidBone::LeftHand
            | HumanoidBone::RightHand
    ) || is_finger_role(r)
}

#[inline]
fn is_strict_arm_or_finger_role(r: HumanoidBone) -> bool {
    matches!(
        r,
        HumanoidBone::LeftUpperArm
            | HumanoidBone::RightUpperArm
            | HumanoidBone::LeftLowerArm
            | HumanoidBone::RightLowerArm
            | HumanoidBone::LeftHand
            | HumanoidBone::RightHand
    ) || is_finger_role(r)
}

#[inline]
fn is_torso_head_or_leg_role(r: HumanoidBone) -> bool {
    matches!(
        r,
        HumanoidBone::Hips
            | HumanoidBone::Spine
            | HumanoidBone::Chest
            | HumanoidBone::UpperChest
            | HumanoidBone::Neck
            | HumanoidBone::Head
            | HumanoidBone::LeftEye
            | HumanoidBone::RightEye
            | HumanoidBone::Jaw
            | HumanoidBone::LeftShoulder
            | HumanoidBone::RightShoulder
            | HumanoidBone::LeftUpperLeg
            | HumanoidBone::RightUpperLeg
            | HumanoidBone::LeftLowerLeg
            | HumanoidBone::RightLowerLeg
            | HumanoidBone::LeftFoot
            | HumanoidBone::RightFoot
            | HumanoidBone::LeftToes
            | HumanoidBone::RightToes
    )
}

fn has_significant_forearm_or_hand_weights(
    part: &AvatarMeshPart,
    nearest_role: &[HumanoidBone],
) -> bool {
    if part.vertices.len() < 3 || nearest_role.is_empty() {
        return false;
    }

    let step = (part.vertices.len() / 4000).max(1);
    let mut sampled = 0usize;
    let mut distal_verts = 0usize;
    let mut i = 0usize;
    while i < part.vertices.len() {
        sampled += 1;
        let mut w_sum = 0.0f32;
        for (b, w) in part.vertices[i].weights.pairs() {
            if w > 1e-5 && b >= 0 {
                if let Some(&role) = nearest_role.get(b as usize) {
                    if is_forearm_or_hand_role(role) {
                        w_sum += w;
                    }
                }
            }
        }
        if w_sum >= 0.25 {
            distal_verts += 1;
        }
        i += step;
    }

    distal_verts >= 6 || (sampled > 0 && (distal_verts as f32 / sampled as f32) >= 0.02)
}

fn add_tight_arm_warmer_and_glove_recommendations(
    scene: &AvatarScene,
    nearest_role: &[HumanoidBone],
    recommended: &mut HashSet<String>,
    recommended_ci: &mut HashSet<String>,
) {
    let find_role_pos = |role: HumanoidBone| -> Option<Vec3> {
        scene
            .bones
            .iter()
            .find(|b| b.humanoid_role == role)
            .map(|b| b.world_matrix.w_axis.truncate())
    };

    let l_upper = find_role_pos(HumanoidBone::LeftUpperArm);
    let l_lower = find_role_pos(HumanoidBone::LeftLowerArm);
    let l_hand = find_role_pos(HumanoidBone::LeftHand);
    let r_upper = find_role_pos(HumanoidBone::RightUpperArm);
    let r_lower = find_role_pos(HumanoidBone::RightLowerArm);
    let r_hand = find_role_pos(HumanoidBone::RightHand);

    let mut arm_segments: Vec<(Vec3, Vec3)> = Vec::with_capacity(4);
    if let (Some(a), Some(b)) = (l_upper, l_lower) {
        arm_segments.push((a, b));
    }
    if let (Some(a), Some(b)) = (l_lower, l_hand) {
        arm_segments.push((a, b));
    }
    if let (Some(a), Some(b)) = (r_upper, r_lower) {
        arm_segments.push((a, b));
    }
    if let (Some(a), Some(b)) = (r_lower, r_hand) {
        arm_segments.push((a, b));
    }
    if arm_segments.is_empty() {
        return;
    }

    // Collect non-humanoid VRCPhysBone subtree bone indices
    let mut phys_bone_indices: HashSet<usize> = HashSet::new();
    if !scene.phys_bones.is_empty() {
        let mut children: HashMap<usize, Vec<usize>> = HashMap::new();
        for (i, b) in scene.bones.iter().enumerate() {
            if b.parent_index >= 0 {
                children
                    .entry(b.parent_index as usize)
                    .or_default()
                    .push(i);
            }
        }

        let mut queue: VecDeque<usize> = VecDeque::new();
        for pb in &scene.phys_bones {
            if pb.root_bone_index < 0 || (pb.root_bone_index as usize) >= scene.bones.len() {
                continue;
            }
            let ignore_set: Option<HashSet<usize>> = if pb.ignore_bone_indices.is_empty() {
                None
            } else {
                Some(
                    pb.ignore_bone_indices
                        .iter()
                        .filter_map(|&idx| usize::try_from(idx).ok())
                        .collect(),
                )
            };
            queue.push_back(pb.root_bone_index as usize);
            while let Some(cur) = queue.pop_front() {
                if ignore_set.as_ref().is_some_and(|s| s.contains(&cur)) {
                    continue;
                }
                if scene.bones[cur].humanoid_role == HumanoidBone::None
                    && phys_bone_indices.insert(cur)
                {
                    if let Some(kids) = children.get(&cur) {
                        for &kid in kids {
                            queue.push_back(kid);
                        }
                    }
                }
            }
        }
    }

    let mut radial_dists: Vec<f32> = Vec::with_capacity(256);
    for p in &scene.mesh_parts {
        let name_lower = p.name.to_ascii_lowercase();
        if !p.default_active || p.vertices.len() < 3 || recommended_ci.contains(&name_lower) {
            continue;
        }
        if p.source_node_index >= 0 && phys_bone_indices.contains(&(p.source_node_index as usize)) {
            continue;
        }
        if !has_significant_forearm_or_hand_weights(p, nearest_role) {
            continue;
        }

        let step = (p.vertices.len() / 2000).max(1);
        let mut sampled = 0usize;
        let mut total_arm_weight = 0.0f32;
        let mut total_torso_head_leg_weight = 0.0f32;
        let mut total_phys_bone_weight = 0.0f32;
        let mut total_weight = 0.0f32;
        radial_dists.clear();

        let mut i = 0usize;
        while i < p.vertices.len() {
            sampled += 1;
            let v = &p.vertices[i];
            for (b_idx, w) in v.weights.pairs() {
                if w <= 1e-5 || b_idx < 0 {
                    continue;
                }
                let idx = b_idx as usize;
                let Some(&role) = nearest_role.get(idx) else {
                    continue;
                };
                total_weight += w;
                if phys_bone_indices.contains(&idx) {
                    total_phys_bone_weight += w;
                }
                if is_strict_arm_or_finger_role(role) {
                    total_arm_weight += w;
                } else if is_torso_head_or_leg_role(role) {
                    total_torso_head_leg_weight += w;
                }
            }

            let mut best_dist = f32::INFINITY;
            for &(a, b) in &arm_segments {
                let d = v
                    .position
                    .distance(closest_point_on_segment(v.position, a, b));
                if d < best_dist {
                    best_dist = d;
                }
            }
            radial_dists.push(best_dist * METERS_TO_INCHES);
            i += step;
        }

        if sampled == 0 || total_weight <= 1e-4 || radial_dists.is_empty() {
            continue;
        }

        let arm_share = total_arm_weight / total_weight;
        let torso_head_leg_share = total_torso_head_leg_weight / total_weight;
        let phys_bone_share = total_phys_bone_weight / total_weight;
        if arm_share < 0.85 || torso_head_leg_share >= 0.02 || phys_bone_share >= 0.20 {
            continue;
        }

        radial_dists.sort_by(|a, b| a.total_cmp(b));
        let p95_idx = (((radial_dists.len() - 1) as f32 * 0.95).floor() as usize)
            .min(radial_dists.len() - 1);
        if radial_dists[p95_idx] <= 3.2 {
            recommended_ci.insert(name_lower);
            recommended.insert(p.name.clone());
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::embedded::SurvivorCatalog;
    use crate::models::{AvatarBone, AvatarSubMesh, AvatarVertex, BoneWeight4, SurvivorId};
    use crate::retarget::bones::build_clean_core_reference_skeleton;
    use glam::Vec2;

    fn make_vm_bone_id_set(vm_skel: &[SmdBone]) -> HashSet<i32> {
        vm_skel
            .iter()
            .filter(|b| is_universal_vm_arm_bone(&b.name))
            .map(|b| b.id)
            .collect()
    }

    fn push_box_ring_tris(
        verts: &mut Vec<RetargetedVertex>,
        center: Vec3,
        radius: f32,
        bone_id: i32,
    ) {
        let p0 = center + Vec3::new(-radius, -radius, 0.0);
        let p1 = center + Vec3::new(radius, -radius, 0.0);
        let p2 = center + Vec3::new(radius, radius, 0.0);
        let p3 = center + Vec3::new(-radius, radius, 0.0);
        let mk = |pos: Vec3| RetargetedVertex {
            position: pos,
            normal: Vec3::Z,
            uv: Vec2::new(0.5, 0.5),
            link_count: 1,
            bone0: bone_id,
            weight0: 1.0,
            ..RetargetedVertex::default()
        };
        verts.extend_from_slice(&[mk(p0), mk(p1), mk(p2), mk(p0), mk(p2), mk(p3)]);
    }

    #[test]
    fn universal_vm_arm_bones_has_exact_36_unique_entries_present_in_all_survivors() {
        assert_eq!(UNIVERSAL_VM_ARM_BONES.len(), 36);
        let unique: HashSet<String> = UNIVERSAL_VM_ARM_BONES
            .iter()
            .map(|s| s.to_ascii_lowercase())
            .collect();
        assert_eq!(unique.len(), 36);

        for survivor in SurvivorId::ALL {
            let vm_skel = SurvivorCatalog::load_viewmodel_skeleton(survivor);
            let vm_map = build_bone_name_map(&vm_skel);
            for &bone_name in UNIVERSAL_VM_ARM_BONES {
                assert!(
                    find_bone_by_name(&vm_skel, &vm_map, bone_name).is_some(),
                    "missing universal 1P bone {bone_name} in {survivor:?}"
                );
            }
            let spec_l =
                build_viewmodel_forearm_twist_spec(&vm_skel, &vm_map, "ValveBiped.Bip01_L_");
            let spec_r =
                build_viewmodel_forearm_twist_spec(&vm_skel, &vm_map, "ValveBiped.Bip01_R_");
            assert!(spec_l.forearm_len >= 1.0 || !spec_l.valid);
            assert!(spec_r.forearm_len >= 1.0 || !spec_r.valid);
        }
    }

    #[test]
    fn build_first_person_arms_isolates_arms_folds_clavicle_and_ulna_and_culls_head_torso_legs() {
        let full_ref = SurvivorCatalog::load_reference_skeleton(SurvivorId::Zoey);
        let world_skel = build_clean_core_reference_skeleton(&full_ref);
        let world_map = build_bone_name_map(&world_skel);
        let vm_skel = SurvivorCatalog::load_viewmodel_skeleton(SurvivorId::Zoey);
        let valid_36_ids = make_vm_bone_id_set(&vm_skel);

        let bone_of = |name: &str| {
            find_bone_by_name(&world_skel, &world_map, name)
                .unwrap_or_else(|| panic!("missing {name}"))
        };

        let head = bone_of("ValveBiped.Bip01_Head1");
        let spine2 = bone_of("ValveBiped.Bip01_Spine2");
        let l_thigh = bone_of("ValveBiped.Bip01_L_Thigh");
        let l_clav = bone_of("ValveBiped.Bip01_L_Clavicle");
        let l_upper = bone_of("ValveBiped.Bip01_L_UpperArm");
        let l_forearm = bone_of("ValveBiped.Bip01_L_Forearm");
        let l_ulna = bone_of("ValveBiped.Bip01_L_Ulna");
        let l_hand = bone_of("ValveBiped.Bip01_L_Hand");
        let l_finger1 = bone_of("ValveBiped.Bip01_L_Finger1");
        let r_upper = bone_of("ValveBiped.Bip01_R_UpperArm");
        let r_forearm = bone_of("ValveBiped.Bip01_R_Forearm");
        let r_hand = bone_of("ValveBiped.Bip01_R_Hand");

        let mut verts = Vec::new();
        // Non-arm regions (must be 100% culled)
        push_box_ring_tris(&mut verts, head.world_position(), 2.0, head.id);
        push_box_ring_tris(&mut verts, spine2.world_position(), 3.0, spine2.id);
        push_box_ring_tris(&mut verts, l_thigh.world_position(), 2.0, l_thigh.id);

        // Cross-chest triangle with 50% torso weight + 50% UpperArm (must be culled: > 0.35 torso)
        let chest_arm_pos = (spine2.world_position() + l_upper.world_position()) * 0.5;
        let mk_mixed = |offset: Vec3| RetargetedVertex {
            position: chest_arm_pos + offset,
            normal: Vec3::Y,
            uv: Vec2::new(0.5, 0.5),
            link_count: 2,
            bone0: spine2.id,
            weight0: 0.50,
            bone1: l_upper.id,
            weight1: 0.50,
            ..RetargetedVertex::default()
        };
        verts.extend_from_slice(&[
            mk_mixed(Vec3::new(0.0, 0.0, 0.0)),
            mk_mixed(Vec3::new(1.0, 0.0, 0.0)),
            mk_mixed(Vec3::new(0.0, 0.0, 1.0)),
        ]);

        // Genuine arm, ulna, hand, finger, and clavicle-blended upper-arm triangles (must survive)
        let l_mid_upper = l_upper.world_position().lerp(l_forearm.world_position(), 0.5);
        push_box_ring_tris(&mut verts, l_mid_upper, 1.0, l_upper.id);
        push_box_ring_tris(&mut verts, l_forearm.world_position(), 0.9, l_forearm.id);
        push_box_ring_tris(&mut verts, l_ulna.world_position(), 0.8, l_ulna.id);
        push_box_ring_tris(&mut verts, l_hand.world_position(), 0.6, l_hand.id);
        push_box_ring_tris(&mut verts, l_finger1.world_position(), 0.25, l_finger1.id);

        // Clavicle + UpperArm blended triangle (0.40 Clavicle + 0.60 UpperArm -> folds into UpperArm)
        let mk_clav_blend = |offset: Vec3| RetargetedVertex {
            position: l_mid_upper + offset,
            normal: Vec3::Z,
            uv: Vec2::new(0.5, 0.5),
            link_count: 2,
            bone0: l_upper.id,
            weight0: 0.60,
            bone1: l_clav.id,
            weight1: 0.40,
            ..RetargetedVertex::default()
        };
        verts.extend_from_slice(&[
            mk_clav_blend(Vec3::new(0.0, 0.0, 0.0)),
            mk_clav_blend(Vec3::new(0.8, 0.0, 0.0)),
            mk_clav_blend(Vec3::new(0.0, 0.8, 0.0)),
        ]);

        let r_mid_upper = r_upper.world_position().lerp(r_forearm.world_position(), 0.5);
        push_box_ring_tris(&mut verts, r_mid_upper, 1.0, r_upper.id);
        push_box_ring_tris(&mut verts, r_forearm.world_position(), 0.9, r_forearm.id);
        push_box_ring_tris(&mut verts, r_hand.world_position(), 0.6, r_hand.id);

        let part = RetargetedMeshPart {
            name: "Body".to_owned(),
            export_mode: PartExportMode::AlwaysVisible,
            sub_meshes: vec![RetargetedSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: verts.len(),
            }],
            vertices: verts,
            ..RetargetedMeshPart::default()
        };

        let vm_part = build_first_person_arms_mesh(&[part], &world_skel, &vm_skel, None, None)
            .expect("expected non-empty v_arms mesh");
        assert_eq!(vm_part.name, "v_arms");
        assert_eq!(vm_part.vertices.len() % 3, 0);
        // 8 genuine arm/hand/finger quads (48 verts) + 1 clavicle-blended tri (3 verts) = 51 verts
        // (plus optional boundary cap if closed loop existed; none here since open quads)
        assert!(
            vm_part.vertices.len() >= 51,
            "expected all genuine arm/hand/finger triangles preserved, got {} verts",
            vm_part.vertices.len()
        );

        let mut used_bones = HashSet::new();
        for v in &vm_part.vertices {
            assert!(v.position.is_finite(), "non-finite position");
            assert!(v.normal.is_finite(), "non-finite normal");
            assert!((1..=3).contains(&v.link_count), "invalid link_count {}", v.link_count);
            let mut w_sum = v.weight0;
            assert!(
                valid_36_ids.contains(&v.bone0),
                "bone0 {} is outside 36 universal v_arms bones",
                v.bone0
            );
            used_bones.insert(v.bone0);
            if v.link_count >= 2 {
                w_sum += v.weight1;
                assert!(valid_36_ids.contains(&v.bone1));
                used_bones.insert(v.bone1);
            }
            if v.link_count >= 3 {
                w_sum += v.weight2;
                assert!(valid_36_ids.contains(&v.bone2));
                used_bones.insert(v.bone2);
            }
            assert!(
                (w_sum - 1.0).abs() <= 1e-4,
                "vertex weight sum must equal 1.0, got {w_sum}"
            );
        }

        // Verify Clavicle and Ulna were strictly folded away (not in valid_36_ids, already asserted)
        // and both L/R UpperArm, Forearm, Hand, and Finger1 are present.
        let vm_map = build_bone_name_map(&vm_skel);
        for expected_name in [
            "ValveBiped.Bip01_L_UpperArm",
            "ValveBiped.Bip01_L_Forearm",
            "ValveBiped.Bip01_L_Hand",
            "ValveBiped.Bip01_L_Finger1",
            "ValveBiped.Bip01_R_UpperArm",
            "ValveBiped.Bip01_R_Forearm",
            "ValveBiped.Bip01_R_Hand",
        ] {
            let id = find_bone_by_name(&vm_skel, &vm_map, expected_name).unwrap().id;
            assert!(
                used_bones.contains(&id),
                "expected {expected_name} (id={id}) in v_arms bindings"
            );
        }
    }

    #[test]
    fn resolve_first_person_source_mesh_prefers_intact_bare_arms_only_when_uncovered() {
        let intact = AvatarMeshPart {
            name: "Body_intact1p".to_owned(),
            vertices: vec![AvatarVertex::default(); 6],
            ..AvatarMeshPart::default()
        };
        let orig = AvatarMeshPart {
            name: "Body".to_owned(),
            vertices: vec![AvatarVertex::default(); 3],
            intact_1p_mesh: Some(Box::new(intact)),
            ..AvatarMeshPart::default()
        };

        let picked_bare = resolve_first_person_source_mesh(&orig, true, false);
        assert_eq!(picked_bare.name, "Body_intact1p");

        let picked_covered = resolve_first_person_source_mesh(&orig, true, true);
        assert_eq!(picked_covered.name, "Body");

        let picked_non_body = resolve_first_person_source_mesh(&orig, false, false);
        assert_eq!(picked_non_body.name, "Body");
    }

    #[test]
    fn recommended_parts_include_body_and_tight_gloves_but_exclude_wide_jacket() {
        let mut scene = AvatarScene {
            name: "Test1PRecommend".to_owned(),
            ..AvatarScene::default()
        };
        let add_bone = |bones: &mut Vec<AvatarBone>,
                        idx: i32,
                        parent: i32,
                        name: &str,
                        pos: Vec3,
                        role: HumanoidBone| {
            bones.push(AvatarBone {
                index: idx,
                parent_index: parent,
                name: name.to_owned(),
                world_matrix: Mat4::from_translation(pos),
                humanoid_role: role,
                ..AvatarBone::default()
            });
        };
        add_bone(&mut scene.bones, 0, -1, "Hips", Vec3::new(0.0, 0.90, 0.0), HumanoidBone::Hips);
        add_bone(&mut scene.bones, 1, 0, "Spine", Vec3::new(0.0, 1.05, 0.0), HumanoidBone::Spine);
        add_bone(&mut scene.bones, 2, 1, "Chest", Vec3::new(0.0, 1.25, 0.0), HumanoidBone::Chest);
        add_bone(&mut scene.bones, 3, 2, "Head", Vec3::new(0.0, 1.55, 0.0), HumanoidBone::Head);
        add_bone(&mut scene.bones, 4, 2, "L_UpperArm", Vec3::new(-0.18, 1.32, 0.0), HumanoidBone::LeftUpperArm);
        add_bone(&mut scene.bones, 5, 4, "L_LowerArm", Vec3::new(-0.42, 1.32, 0.0), HumanoidBone::LeftLowerArm);
        add_bone(&mut scene.bones, 6, 5, "L_Hand", Vec3::new(-0.64, 1.32, 0.0), HumanoidBone::LeftHand);
        add_bone(&mut scene.bones, 7, 2, "R_UpperArm", Vec3::new(0.18, 1.32, 0.0), HumanoidBone::RightUpperArm);
        add_bone(&mut scene.bones, 8, 7, "R_LowerArm", Vec3::new(0.42, 1.32, 0.0), HumanoidBone::RightLowerArm);
        add_bone(&mut scene.bones, 9, 8, "R_Hand", Vec3::new(0.64, 1.32, 0.0), HumanoidBone::RightHand);
        add_bone(&mut scene.bones, 10, 0, "L_UpperLeg", Vec3::new(-0.10, 0.85, 0.0), HumanoidBone::LeftUpperLeg);
        add_bone(&mut scene.bones, 11, 10, "L_LowerLeg", Vec3::new(-0.10, 0.45, 0.0), HumanoidBone::LeftLowerLeg);
        add_bone(&mut scene.bones, 12, 0, "R_UpperLeg", Vec3::new(0.10, 0.85, 0.0), HumanoidBone::RightUpperLeg);
        add_bone(&mut scene.bones, 13, 12, "R_LowerLeg", Vec3::new(0.10, 0.45, 0.0), HumanoidBone::RightLowerLeg);

        let mk_vert = |pos: Vec3, b: i32| AvatarVertex {
            position: pos,
            normal: Vec3::Z,
            uv: Vec2::ZERO,
            weights: BoneWeight4::single(b),
        };

        // Full humanoid body mesh spanning torso + arms + forearms/hands + lower legs
        let mut body_verts = Vec::new();
        for &(pos, b) in &[
            (Vec3::new(0.0, 0.90, 0.0), 0),
            (Vec3::new(0.0, 1.25, 0.0), 2),
            (Vec3::new(-0.45, 1.32, 0.0), 5),
            (Vec3::new(-0.64, 1.32, 0.0), 6),
            (Vec3::new(0.45, 1.32, 0.0), 8),
            (Vec3::new(0.64, 1.32, 0.0), 9),
            (Vec3::new(-0.10, 0.45, 0.0), 11),
            (Vec3::new(0.10, 0.45, 0.0), 13),
        ] {
            for _ in 0..9 {
                body_verts.push(mk_vert(pos, b));
            }
        }
        scene.mesh_parts.push(AvatarMeshPart {
            name: "Body".to_owned(),
            default_active: true,
            sub_meshes: vec![AvatarSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: body_verts.len(),
            }],
            vertices: body_verts,
            ..AvatarMeshPart::default()
        });

        // Tight forearm sleeve/glove within 0.03m (~1.18") of LeftLowerArm->LeftHand, 100% arm weight
        let glove_verts = vec![mk_vert(Vec3::new(-0.55, 1.35, 0.0), 5); 18];
        scene.mesh_parts.push(AvatarMeshPart {
            name: "TightGloves".to_owned(),
            default_active: true,
            sub_meshes: vec![AvatarSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: glove_verts.len(),
            }],
            vertices: glove_verts,
            ..AvatarMeshPart::default()
        });

        // Wide jacket spanning chest + wide sleeves (torso weight >= 50%) -> must NOT be recommended
        let mut jacket_verts = vec![mk_vert(Vec3::new(0.0, 1.25, 0.05), 2); 18];
        jacket_verts.extend(vec![mk_vert(Vec3::new(-0.42, 1.15, 0.0), 5); 18]);
        scene.mesh_parts.push(AvatarMeshPart {
            name: "WideJacket".to_owned(),
            default_active: true,
            sub_meshes: vec![AvatarSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: jacket_verts.len(),
            }],
            vertices: jacket_verts,
            ..AvatarMeshPart::default()
        });

        let rec = build_first_person_recommended_part_names(&scene);
        assert!(contains_name_ci(&rec, "Body"), "Body should be recommended: {rec:?}");
        assert!(
            contains_name_ci(&rec, "TightGloves"),
            "TightGloves should be recommended: {rec:?}"
        );
        assert!(
            !contains_name_ci(&rec, "WideJacket"),
            "WideJacket should NOT be recommended: {rec:?}"
        );
    }

    #[test]
    fn short_arm_cross_section_scale_caps_at_1_04_and_v_arms_has_zero_helper_bone_weights() {
        // 1. Conformal cross-section radial scale hard cap: syz <= 1.04 for any short-arm stretch sx > 1.0
        for sx in [1.01f32, 1.15, 1.35, 1.60, 1.85, 2.50] {
            let syz = compute_viewmodel_cross_section_scale(sx);
            assert!(
                (1.0..=1.04 + 1e-6).contains(&syz),
                "short-arm sx={sx} must cap syz in [1.0, 1.04], got {syz}"
            );
        }
        for sx in [0.55f32, 0.75, 0.90, 1.0] {
            let syz = compute_viewmodel_cross_section_scale(sx);
            assert!(
                (0.82 - 1e-6..=1.0 + 1e-6).contains(&syz),
                "long-arm sx={sx} must keep syz in [0.82, 1.0], got {syz}"
            );
        }

        // 2. Output v_arms mesh must have strictly 0.0 total weight on any non-core helper bone
        //    (Nick/Rochelle wrist_helper*, hlp_ulna*, Driven_ulna, Forearm_driven, thumbroot).
        for survivor in [SurvivorId::Nick, SurvivorId::Rochelle] {
            let full_ref = SurvivorCatalog::load_reference_skeleton(survivor);
            let mut world_skel = build_clean_core_reference_skeleton(&full_ref);
            let world_map = build_bone_name_map(&world_skel);
            let l_forearm = find_bone_by_name(&world_skel, &world_map, "ValveBiped.Bip01_L_Forearm")
                .unwrap()
                .clone();
            let l_hand = find_bone_by_name(&world_skel, &world_map, "ValveBiped.Bip01_L_Hand")
                .unwrap()
                .clone();

            // Inject synthetic helper bones into world_skel to verify they are folded onto core bones.
            let next_id = world_skel.iter().map(|b| b.id).max().unwrap_or(0) + 1;
            let helper_names = [
                "ValveBiped.Bip01_L_wrist_helper1",
                "hlp_ulna01_L",
                "ValveBiped.Bip01_L_Forearm_driven",
                "ValveBiped.Bip01_L_Driven_ulna",
                "ValveBiped.Bip01_L_thumbroot",
            ];
            let mut helper_world_ids = Vec::new();
            for (k, h_name) in helper_names.iter().enumerate() {
                let id = next_id + k as i32;
                let mut hb = l_forearm.clone();
                hb.id = id;
                hb.parent_id = l_forearm.id;
                hb.name = (*h_name).to_owned();
                world_skel.push(hb);
                helper_world_ids.push(id);
            }

            let vm_skel = SurvivorCatalog::load_viewmodel_skeleton(survivor);
            let helper_vm_ids: HashSet<i32> = vm_skel
                .iter()
                .filter(|b| is_viewmodel_helper_bone_name(&b.name.to_ascii_lowercase()))
                .map(|b| b.id)
                .collect();

            let mut verts = Vec::new();
            let mid_forearm = l_forearm.world_position().lerp(l_hand.world_position(), 0.65);
            push_box_ring_tris(&mut verts, mid_forearm, 0.9, l_forearm.id);
            push_box_ring_tris(&mut verts, l_hand.world_position(), 0.6, l_hand.id);
            for &hid in &helper_world_ids {
                push_box_ring_tris(&mut verts, mid_forearm, 0.85, hid);
            }

            let part = RetargetedMeshPart {
                name: "Body".to_owned(),
                export_mode: PartExportMode::AlwaysVisible,
                sub_meshes: vec![RetargetedSubMesh {
                    material_index: 0,
                    start_vertex: 0,
                    vertex_count: verts.len(),
                }],
                vertices: verts,
                ..RetargetedMeshPart::default()
            };

            let vm_part = build_first_person_arms_mesh(&[part], &world_skel, &vm_skel, None, None)
                .expect("expected non-empty v_arms mesh");
            let mut helper_weight_sum = 0.0f32;
            for v in &vm_part.vertices {
                let links = v.link_count.clamp(1, 3);
                for k in 0..links {
                    let (b, w) = match k {
                        0 => (v.bone0, v.weight0),
                        1 => (v.bone1, v.weight1),
                        _ => (v.bone2, v.weight2),
                    };
                    if helper_vm_ids.contains(&b) {
                        helper_weight_sum += w;
                    }
                }
            }
            assert!(
                helper_weight_sum.abs() <= 1e-6,
                "{survivor:?} v_arms output must have 0.0 total weight on non-core helper bones, got {helper_weight_sum}"
            );
        }
    }

    #[test]
    fn custom_animated_katana_and_awp_prevent_1p_occlusion_clavicle_leak_and_wrist_capping() {
        use crate::exporters::{QcGenerator, RetargetedModel};
        use crate::source_engine::{
            SourceMdlArchive, SourceMdlBone, SourceWeaponMesh, SourceWeaponVertex, StudioProcType,
            ViewmodelActionKind, ViewmodelPreviewEvaluator, ViewmodelWeaponKind,
        };
        use glam::Quat;

        fn push_tube_along_axis(
            verts: &mut Vec<RetargetedVertex>,
            origin: Vec3,
            axis: Vec3,
            t0: f32,
            t1: f32,
            seg_len: f32,
            radius: f32,
            sides: usize,
            bone_id: i32,
        ) {
            let ref_up = if axis.z.abs() < 0.9 { Vec3::Z } else { Vec3::Y };
            let u = axis.cross(ref_up).normalize();
            let v = axis.cross(u).normalize();
            let mk = |pos: Vec3, nrm: Vec3| RetargetedVertex {
                position: pos,
                normal: nrm,
                uv: Vec2::new(0.5, 0.5),
                link_count: 1,
                bone0: bone_id,
                weight0: 1.0,
                ..RetargetedVertex::default()
            };
            let c0 = origin + axis * (t0 * seg_len);
            let c1 = origin + axis * (t1 * seg_len);
            for i in 0..sides {
                let a0 = (i as f32 / sides as f32) * std::f32::consts::TAU;
                let a1 = (((i + 1) % sides) as f32 / sides as f32) * std::f32::consts::TAU;
                let d0 = u * a0.cos() + v * a0.sin();
                let d1 = u * a1.cos() + v * a1.sin();
                let p00 = mk(c0 + d0 * radius, d0);
                let p01 = mk(c0 + d1 * radius, d1);
                let p10 = mk(c1 + d0 * radius, d0);
                let p11 = mk(c1 + d1 * radius, d1);
                verts.extend_from_slice(&[p00, p10, p11, p00, p11, p01]);
            }
        }

        fn make_mdl_bone(
            id: i32,
            name: &str,
            parent_id: i32,
            pos: Vec3,
            rot: Quat,
        ) -> SourceMdlBone {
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

        fn build_custom_weapon_archive(
            clavicle_twist_l: Quat,
            clavicle_twist_r: Quat,
            l_upper_pos: Vec3,
            l_upper_rot: Quat,
            l_forearm_pos: Vec3,
            l_forearm_rot: Quat,
            l_hand_pos: Vec3,
            l_hand_rot: Quat,
            r_upper_pos: Vec3,
            r_upper_rot: Quat,
            r_forearm_pos: Vec3,
            r_forearm_rot: Quat,
            r_hand_pos: Vec3,
            r_hand_rot: Quat,
        ) -> SourceMdlArchive {
            let mut mdl = vec![0u8; 408];
            mdl[0..4].copy_from_slice(b"IDST");
            mdl[4..8].copy_from_slice(&48i32.to_le_bytes());
            let mdl_len = mdl.len() as i32;
            mdl[76..80].copy_from_slice(&mdl_len.to_le_bytes());
            let mut archive = SourceMdlArchive::parse(mdl, None).unwrap();

            // Custom-animated third-party weapon with aggressive Clavicle rotation/offset
            // plus raised UpperArm/Forearm/Hand in front of the 51-deg camera.
            archive.bones = vec![
                make_mdl_bone(0, "ValveBiped.Camera", -1, Vec3::ZERO, Quat::IDENTITY),
                make_mdl_bone(
                    1,
                    "ValveBiped.Bip01_L_Clavicle",
                    0,
                    Vec3::new(0.1, 1.5, 0.2),
                    clavicle_twist_l,
                ),
                make_mdl_bone(2, "ValveBiped.Bip01_L_UpperArm", 0, l_upper_pos, l_upper_rot),
                make_mdl_bone(
                    3,
                    "ValveBiped.Bip01_L_Forearm",
                    0,
                    l_forearm_pos,
                    l_forearm_rot,
                ),
                make_mdl_bone(4, "ValveBiped.Bip01_L_Hand", 0, l_hand_pos, l_hand_rot),
                make_mdl_bone(
                    5,
                    "ValveBiped.Bip01_R_Clavicle",
                    0,
                    Vec3::new(0.1, -1.5, 0.2),
                    clavicle_twist_r,
                ),
                make_mdl_bone(6, "ValveBiped.Bip01_R_UpperArm", 0, r_upper_pos, r_upper_rot),
                make_mdl_bone(
                    7,
                    "ValveBiped.Bip01_R_Forearm",
                    0,
                    r_forearm_pos,
                    r_forearm_rot,
                ),
                make_mdl_bone(8, "ValveBiped.Bip01_R_Hand", 0, r_hand_pos, r_hand_rot),
                make_mdl_bone(
                    9,
                    "ValveBiped.weapon_bone",
                    8,
                    Vec3::new(2.0, 0.0, 0.5),
                    Quat::IDENTITY,
                ),
            ];
            archive
        }

        let dummy_weapon_mesh = SourceWeaponMesh {
            name: "v_custom_workshop_weapon".to_owned(),
            attachment_bone_name: "ValveBiped.weapon_bone".to_owned(),
            triangle_vertices: vec![
                SourceWeaponVertex {
                    position: Vec3::ZERO,
                    normal: Vec3::Z,
                    uv: Vec2::ZERO,
                },
                SourceWeaponVertex {
                    position: Vec3::X,
                    normal: Vec3::Z,
                    uv: Vec2::X,
                },
                SourceWeaponVertex {
                    position: Vec3::Y,
                    normal: Vec3::Z,
                    uv: Vec2::Y,
                },
            ],
            bounds_min: Vec3::ZERO,
            bounds_max: Vec3::new(1.0, 1.0, 0.0),
        };

        for survivor in [SurvivorId::Zoey, SurvivorId::Rochelle] {
            let full_ref = SurvivorCatalog::load_reference_skeleton(survivor);
            let mut world_skel = build_clean_core_reference_skeleton(&full_ref);
            let world_map = build_bone_name_map(&world_skel);
            let vm_skel = SurvivorCatalog::load_viewmodel_skeleton(survivor);
            let valid_36_ids = make_vm_bone_id_set(&vm_skel);

            let bone_of = |name: &str| {
                find_bone_by_name(&world_skel, &world_map, name)
                    .unwrap_or_else(|| panic!("missing {name}"))
                    .clone()
            };

            let spine2 = bone_of("ValveBiped.Bip01_Spine2");
            let l_clav = bone_of("ValveBiped.Bip01_L_Clavicle");
            let l_upper = bone_of("ValveBiped.Bip01_L_UpperArm");
            let l_forearm = bone_of("ValveBiped.Bip01_L_Forearm");
            let l_hand = bone_of("ValveBiped.Bip01_L_Hand");
            let l_finger1 = bone_of("ValveBiped.Bip01_L_Finger1");
            let r_upper = bone_of("ValveBiped.Bip01_R_UpperArm");
            let r_forearm = bone_of("ValveBiped.Bip01_R_Forearm");
            let r_hand = bone_of("ValveBiped.Bip01_R_Hand");

            let l_u_vec = l_forearm.world_position() - l_upper.world_position();
            let l_u_len = l_u_vec.length();
            let l_u_axis = l_u_vec / l_u_len;
            let l_f_vec = l_hand.world_position() - l_forearm.world_position();
            let l_f_len = l_f_vec.length();
            let l_f_axis = l_f_vec / l_f_len;

            let r_u_vec = r_forearm.world_position() - r_upper.world_position();
            let r_u_len = r_u_vec.length();
            let r_u_axis = r_u_vec / r_u_len;

            // Inject behind-shoulder aux pauldron bone (t = -0.15) and wide aux bone (radial = 3.2")
            let next_id = world_skel.iter().map(|b| b.id).max().unwrap_or(0) + 1;
            let mut aux_behind = l_upper.clone();
            aux_behind.id = next_id;
            aux_behind.parent_id = l_upper.id;
            aux_behind.name = "Aux_Pauldron_Behind_L".to_owned();
            aux_behind.world_matrix =
                Mat4::from_translation(l_upper.world_position() - l_u_axis * (0.15 * l_u_len));
            let mut aux_wide = l_upper.clone();
            aux_wide.id = next_id + 1;
            aux_wide.parent_id = l_upper.id;
            aux_wide.name = "Aux_WideCape_L".to_owned();
            let aux_perp = if l_u_axis.x.abs() < 0.9 {
                l_u_axis.cross(Vec3::X).normalize()
            } else {
                l_u_axis.cross(Vec3::Y).normalize()
            };
            aux_wide.world_matrix = Mat4::from_translation(
                l_upper.world_position() + l_u_axis * (0.5 * l_u_len) + aux_perp * 3.2,
            );
            world_skel.push(aux_behind.clone());
            world_skel.push(aux_wide.clone());

            let mut verts = Vec::new();
            let mut sub_meshes = Vec::new();
            let mut push_sub =
                |mat_idx: i32, verts: &mut Vec<RetargetedVertex>, f: &mut dyn FnMut(&mut Vec<RetargetedVertex>)| {
                    let start = verts.len();
                    f(verts);
                    let count = verts.len() - start;
                    sub_meshes.push(RetargetedSubMesh {
                        material_index: mat_idx,
                        start_vertex: start,
                        vertex_count: count,
                    });
                };

            // Mat 0: Valid core arm/hand/finger geometry + valid 0.60 UpperArm + 0.40 Clavicle blend
            push_sub(0, &mut verts, &mut |v| {
                let l_mid = l_upper.world_position() + l_u_axis * (0.5 * l_u_len);
                let r_mid = r_upper.world_position() + r_u_axis * (0.5 * r_u_len);
                push_box_ring_tris(v, l_mid, 1.0, l_upper.id);
                push_box_ring_tris(v, l_forearm.world_position(), 0.9, l_forearm.id);
                push_box_ring_tris(v, l_hand.world_position(), 0.6, l_hand.id);
                push_box_ring_tris(v, l_finger1.world_position(), 0.25, l_finger1.id);
                push_box_ring_tris(v, r_mid, 1.0, r_upper.id);
                push_box_ring_tris(v, r_forearm.world_position(), 0.9, r_forearm.id);
                push_box_ring_tris(v, r_hand.world_position(), 0.6, r_hand.id);

                let mk_valid_clav = |off: Vec3| RetargetedVertex {
                    position: l_mid + off,
                    normal: Vec3::Z,
                    uv: Vec2::new(0.5, 0.5),
                    link_count: 2,
                    bone0: l_upper.id,
                    weight0: 0.60,
                    bone1: l_clav.id,
                    weight1: 0.40,
                    ..RetargetedVertex::default()
                };
                v.extend_from_slice(&[
                    mk_valid_clav(Vec3::ZERO),
                    mk_valid_clav(Vec3::new(0.6, 0.0, 0.0)),
                    mk_valid_clav(Vec3::new(0.0, 0.6, 0.0)),
                ]);
            });

            // Mat 1: Proximal open sleeve tube (t = 0.08..0.45) -> MUST be kept and proximally capped
            push_sub(1, &mut verts, &mut |v| {
                push_tube_along_axis(
                    v,
                    l_upper.world_position(),
                    l_u_axis,
                    0.08,
                    0.45,
                    l_u_len,
                    1.8,
                    12,
                    l_upper.id,
                );
            });

            // Mat 2: Distal wrist cuff tube (t_forearm = 0.70..1.05) -> MUST be kept with ZERO wrist cap
            let distal_cuff_orig_verts = 12 * 6;
            push_sub(2, &mut verts, &mut |v| {
                push_tube_along_axis(
                    v,
                    l_forearm.world_position(),
                    l_f_axis,
                    0.70,
                    1.05,
                    l_f_len,
                    1.5,
                    12,
                    l_forearm.id,
                );
            });

            // Mat 10 (FORBIDDEN): Clavicle/Spine-dominated armpit/shoulder vertices
            push_sub(10, &mut verts, &mut |v| {
                let p = l_upper.world_position() + l_u_axis * (0.25 * l_u_len);
                let mk_spine_clav = |off: Vec3| RetargetedVertex {
                    position: p + off,
                    normal: Vec3::Z,
                    uv: Vec2::new(0.5, 0.5),
                    link_count: 3,
                    bone0: spine2.id,
                    weight0: 0.35,
                    bone1: l_clav.id,
                    weight1: 0.40,
                    bone2: l_upper.id,
                    weight2: 0.25,
                    ..RetargetedVertex::default()
                };
                v.extend_from_slice(&[
                    mk_spine_clav(Vec3::ZERO),
                    mk_spine_clav(Vec3::new(0.8, 0.0, 0.0)),
                    mk_spine_clav(Vec3::new(0.0, 0.8, 0.0)),
                ]);
                let mk_clav_dom = |off: Vec3| RetargetedVertex {
                    position: p + off,
                    normal: Vec3::Z,
                    uv: Vec2::new(0.5, 0.5),
                    link_count: 2,
                    bone0: l_clav.id,
                    weight0: 0.55,
                    bone1: l_upper.id,
                    weight1: 0.45,
                    ..RetargetedVertex::default()
                };
                v.extend_from_slice(&[
                    mk_clav_dom(Vec3::ZERO),
                    mk_clav_dom(Vec3::new(0.8, 0.0, 0.0)),
                    mk_clav_dom(Vec3::new(0.0, 0.8, 0.0)),
                ]);
            });

            // Mat 11 (FORBIDDEN): Behind-shoulder deltoid/collar lever arm (t = -0.25, 100% UpperArm)
            push_sub(11, &mut verts, &mut |v| {
                let behind_pos = l_upper.world_position() - l_u_axis * (0.25 * l_u_len);
                push_box_ring_tris(v, behind_pos, 1.2, l_upper.id);
            });

            // Mat 12 (FORBIDDEN): Long hanging furisode sleeve past wrist (t_forearm = 1.35, Forearm-weighted)
            push_sub(12, &mut verts, &mut |v| {
                let furisode_pos = l_forearm.world_position() + l_f_axis * (1.35 * l_f_len);
                push_box_ring_tris(v, furisode_pos, 2.0, l_forearm.id);
            });

            // Mat 13 (FORBIDDEN): Behind-shoulder & >2.75" wide non-PhysBone auxiliary bones
            push_sub(13, &mut verts, &mut |v| {
                push_box_ring_tris(v, aux_behind.world_position(), 0.8, aux_behind.id);
                push_box_ring_tris(v, aux_wide.world_position(), 0.8, aux_wide.id);
            });

            let part = RetargetedMeshPart {
                name: "VrcAvatarBody".to_owned(),
                export_mode: PartExportMode::AlwaysVisible,
                sub_meshes,
                vertices: verts,
                ..RetargetedMeshPart::default()
            };

            let vm_part = build_first_person_arms_mesh(&[part], &world_skel, &vm_skel, None, None)
                .expect("expected non-empty v_arms mesh");

            // Assertion 1: Zero non-universal bone weights & exact 36 universal $BoneMerge in QC
            for v in &vm_part.vertices {
                assert!(valid_36_ids.contains(&v.bone0));
                if v.link_count >= 2 {
                    assert!(valid_36_ids.contains(&v.bone1));
                }
                if v.link_count >= 3 {
                    assert!(valid_36_ids.contains(&v.bone2));
                }
            }

            let mut model = RetargetedModel::for_survivor(survivor);
            model.viewmodel_skeleton = vm_skel.clone();
            let vm_qc = QcGenerator::build_viewmodel_qc_text(
                &model,
                &["v_arms.smd".to_owned()],
                "models/manikin/test/",
            );
            let bonemerge_bones: Vec<&str> = vm_qc
                .lines()
                .filter_map(|l| l.strip_prefix("$BoneMerge \"").map(|r| r.trim_end_matches('"')))
                .collect();
            assert_eq!(
                bonemerge_bones.len(),
                36,
                "{survivor:?} v_arms QC must emit exactly 36 $BoneMerge bones, got {}",
                bonemerge_bones.len()
            );
            for b in &bonemerge_bones {
                assert!(
                    is_universal_vm_arm_bone(b),
                    "{survivor:?} v_arms QC leaked non-arm $BoneMerge '{b}'"
                );
            }

            // Assertion 2: Forbidden meshes (mats 10..=13) 100% culled, distal cuff (mat 2) NOT capped
            let mat_vert_count = |mat_idx: i32| -> usize {
                vm_part
                    .sub_meshes
                    .iter()
                    .filter(|sm| sm.material_index == mat_idx)
                    .map(|sm| sm.vertex_count)
                    .sum()
            };
            assert_eq!(mat_vert_count(10), 0, "Clavicle/Spine-dominated shoulder tris must be culled");
            assert_eq!(mat_vert_count(11), 0, "Behind-shoulder lever-arm tris must be culled");
            assert_eq!(mat_vert_count(12), 0, "Over-long hanging furisode sleeve tris must be culled");
            assert_eq!(mat_vert_count(13), 0, "Behind/wide aux-bone tris must be culled");
            assert!(
                mat_vert_count(1) > 12 * 6,
                "Proximal open sleeve rim (mat 1) should be capped"
            );
            assert_eq!(
                mat_vert_count(2),
                distal_cuff_orig_verts,
                "Distal wrist cuff (mat 2) must NOT receive erroneous proximal cap triangles"
            );

            // Assertion 3: Skin every output vertex under Katana diagonal slash & AWP cheek-weld
            // custom-animated third-party weapons and verify zero intrusion into 51-deg near-clip
            // or central sightline occlusion zone.
            let scenarios = [
                (
                    "Katana diagonal slash",
                    build_custom_weapon_archive(
                        Quat::from_euler(glam::EulerRot::XYZ, 1.1, -0.9, 1.3),
                        Quat::from_euler(glam::EulerRot::XYZ, -1.2, 0.8, -1.1),
                        Vec3::new(7.5, 7.0, -5.5),
                        Quat::from_rotation_z(-0.35),
                        Vec3::new(13.5, 5.0, -3.5),
                        Quat::from_rotation_z(-0.20),
                        Vec3::new(18.5, 2.5, -2.5),
                        Quat::IDENTITY,
                        Vec3::new(7.0, -7.5, -4.0),
                        Quat::from_rotation_y(-0.35),
                        Vec3::new(13.0, -5.5, -1.5),
                        Quat::from_rotation_y(-0.25),
                        Vec3::new(18.0, -2.0, -1.0),
                        Quat::IDENTITY,
                    ),
                ),
                (
                    "AWP cheek-weld aim",
                    build_custom_weapon_archive(
                        Quat::from_euler(glam::EulerRot::XYZ, 0.9, 1.2, -0.8),
                        Quat::from_euler(glam::EulerRot::XYZ, -1.0, -1.1, 0.9),
                        Vec3::new(7.0, 6.5, -5.0),
                        Quat::from_rotation_z(-0.25),
                        Vec3::new(13.5, 4.0, -4.5),
                        Quat::from_rotation_z(-0.15),
                        Vec3::new(19.0, 2.0, -4.0),
                        Quat::IDENTITY,
                        Vec3::new(6.5, -6.5, -5.0),
                        Quat::from_rotation_z(0.20),
                        Vec3::new(12.5, -4.5, -4.5),
                        Quat::from_rotation_z(0.10),
                        Vec3::new(16.5, -3.0, -4.0),
                        Quat::IDENTITY,
                    ),
                ),
            ];

            let mut vm_id_to_slot: HashMap<i32, usize> = HashMap::new();
            for (idx, b) in vm_skel.iter().enumerate() {
                vm_id_to_slot.insert(b.id, idx);
            }

            for (label, archive) in scenarios {
                let eval = ViewmodelPreviewEvaluator::evaluate_with_archive(
                    &vm_skel,
                    &archive,
                    Some(dummy_weapon_mesh.clone()),
                    ViewmodelWeaponKind::Rifle,
                    ViewmodelActionKind::Idle,
                    0.0,
                )
                .unwrap_or_else(|| panic!("{label} must evaluate cleanly"));

                let center_cone_tan = 15.0f32.to_radians().tan();
                for v in &vm_part.vertices {
                    let links = v.link_count.clamp(1, 3);
                    let mut skinned = Vec3::ZERO;
                    for k in 0..links {
                        let (b, w) = match k {
                            0 => (v.bone0, v.weight0),
                            1 => (v.bone1, v.weight1),
                            _ => (v.bone2, v.weight2),
                        };
                        let slot = vm_id_to_slot[&b];
                        skinned += eval.arms_bone_skin_matrices[slot].transform_point3(v.position) * w;
                    }
                    assert!(
                        skinned.is_finite(),
                        "{survivor:?} {label}: non-finite skinned vertex {skinned:?}"
                    );
                    assert!(
                        skinned.x >= eval.camera_spec.near_plane,
                        "{survivor:?} {label}: 1P arm vertex intruded behind camera near plane: {skinned:?}"
                    );
                    let in_center_cone = skinned.x < 5.0
                        && skinned.y.abs() < skinned.x * center_cone_tan
                        && skinned.z.abs() < skinned.x * center_cone_tan;
                    assert!(
                        !in_center_cone,
                        "{survivor:?} {label}: 1P arm vertex occluded central 51-deg sightline: {skinned:?}"
                    );
                }
            }
        }
    }
}
