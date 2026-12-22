//! ValveBiped target skeleton construction, rest-pose hierarchy alignment, unmapped / over-budget
//! bone weight collapsing into nearest mapped ancestor, spine/ulna/skirt weight post-processing,
//! and strict max-3 bone weight pruning & renormalization for Source Engine SMD / StudioMDL.

use std::collections::{HashMap, HashSet};

use glam::Vec3;

use crate::exporters::{
    RetargetedBoneConstraint, RetargetedBoneConstraintSource, RetargetedVertex,
};
use crate::math::{compose_local_matrix, extract_rotation_matrix, METERS_TO_INCHES};
use crate::models::{
    AvatarBone, AvatarScene, BoneConstraintType, HumanoidBone, RetargetOptions, SmdBone,
    SmdSkeletonParser,
};
use crate::retarget::arms::build_virtual_limb_driver_map;
use crate::retarget::{
    build_bone_name_map, find_bone_by_name, humanoid_to_valve_biped, smoothstep,
    RotationConstraintSplit, WeightPostProcessContext, HARD_MAX_BONES,
};

/// Output of building the target proportion skeleton and collapsing auxiliary bones under budget.
#[derive(Debug, Clone)]
pub struct ProportionSkeletonBuildResult {
    pub skeleton: Vec<SmdBone>,
    pub src_to_final_bone: Vec<i32>,
    pub collapsed_count: usize,
    pub warnings: Vec<String>,
}

/// Preserves the complete official ValveBiped survivor reference skeleton (71–79 bones depending
/// on survivor) with intact parent-child hierarchy, while guaranteeing `weapon_bone`,
/// `weapon_bone_Clip`, `L_weapon_bone`, `L_Ulna`, and `R_Ulna` exist with up-to-date world matrices.
pub fn build_clean_core_reference_skeleton(full_ref: &[SmdBone]) -> Vec<SmdBone> {
    let mut sorted_full: Vec<&SmdBone> = full_ref.iter().collect();
    sorted_full.sort_by_key(|b| b.id);

    let mut old_to_new: HashMap<i32, i32> = HashMap::with_capacity(sorted_full.len());
    let mut result: Vec<SmdBone> = Vec::with_capacity(sorted_full.len() + 5);

    for b in sorted_full {
        let new_id = result.len() as i32;
        old_to_new.insert(b.id, new_id);
        let parent_id = if b.parent_id >= 0 {
            old_to_new.get(&b.parent_id).copied().unwrap_or(-1)
        } else {
            -1
        };
        result.push(SmdBone {
            id: new_id,
            name: b.name.clone(),
            parent_id,
            local_position: b.local_position,
            local_rotation_euler: b.local_rotation_euler,
            ..Default::default()
        });
    }

    let ensure_child_bone = |list: &mut Vec<SmdBone>, name: &str, parent_name: &str, local_pos: Vec3| {
        if list.iter().any(|b| b.name.eq_ignore_ascii_case(name)) {
            return;
        }
        let Some(parent_id) = list
            .iter()
            .find(|b| b.name.eq_ignore_ascii_case(parent_name))
            .map(|b| b.id)
        else {
            return;
        };
        let new_id = list.len() as i32;
        list.push(SmdBone {
            id: new_id,
            name: name.to_owned(),
            parent_id,
            local_position: local_pos,
            local_rotation_euler: Vec3::ZERO,
            ..Default::default()
        });
    };

    ensure_child_bone(
        &mut result,
        "ValveBiped.weapon_bone",
        "ValveBiped.Bip01_R_Hand",
        Vec3::ZERO,
    );
    ensure_child_bone(
        &mut result,
        "ValveBiped.weapon_bone_Clip",
        "ValveBiped.weapon_bone",
        Vec3::new(0.0, 0.0, 10.0),
    );
    ensure_child_bone(
        &mut result,
        "ValveBiped.L_weapon_bone",
        "ValveBiped.Bip01_L_Hand",
        Vec3::ZERO,
    );

    let ensure_ulna_bone = |list: &mut Vec<SmdBone>, ulna_name: &str, forearm_name: &str, hand_name: &str| {
        if list.iter().any(|b| b.name.eq_ignore_ascii_case(ulna_name)) {
            return;
        }
        let Some(forearm_id) = list
            .iter()
            .find(|b| b.name.eq_ignore_ascii_case(forearm_name))
            .map(|b| b.id)
        else {
            return;
        };
        let ulna_local_pos = list
            .iter()
            .find(|b| b.name.eq_ignore_ascii_case(hand_name))
            .map(|h| h.local_position * 0.5)
            .unwrap_or(Vec3::new(5.2, 0.0, 0.0));
        let new_id = list.len() as i32;
        list.push(SmdBone {
            id: new_id,
            name: ulna_name.to_owned(),
            parent_id: forearm_id,
            local_position: ulna_local_pos,
            local_rotation_euler: Vec3::ZERO,
            ..Default::default()
        });
    };

    ensure_ulna_bone(
        &mut result,
        "ValveBiped.Bip01_L_Ulna",
        "ValveBiped.Bip01_L_Forearm",
        "ValveBiped.Bip01_L_Hand",
    );
    ensure_ulna_bone(
        &mut result,
        "ValveBiped.Bip01_R_Ulna",
        "ValveBiped.Bip01_R_Forearm",
        "ValveBiped.Bip01_R_Hand",
    );

    SmdSkeletonParser::recompute_world_matrices(&mut result);
    result
}

/// Walks parent pointers from `src_idx` to locate the nearest ancestor inside `core_bone_set`.
pub fn resolve_nearest_core_ancestor(
    scene: &AvatarScene,
    src_idx: usize,
    core_bone_set: &HashSet<usize>,
) -> Option<usize> {
    if src_idx >= scene.bones.len() {
        return None;
    }
    let mut cur = scene.bones[src_idx].parent_index;
    let mut guard = 0usize;
    while cur >= 0 && (cur as usize) < scene.bones.len() && guard < scene.bones.len() {
        guard += 1;
        let cu = cur as usize;
        if core_bone_set.contains(&cu) {
            return Some(cu);
        }
        cur = scene.bones[cu].parent_index;
    }
    None
}

/// Pure topological & Humanoid-role check for facial detail bones (zero bone-name string matching).
/// Identifies Humanoid Eye/Jaw bones, their descendants, and non-spring direct children of Head.
pub fn is_facial_detail_bone(scene: &AvatarScene, bone_idx: usize) -> bool {
    let Some(bone) = scene.bones.get(bone_idx) else {
        return false;
    };
    if matches!(
        bone.humanoid_role,
        HumanoidBone::LeftEye | HumanoidBone::RightEye | HumanoidBone::Jaw
    ) {
        return true;
    }
    if bone.is_spring_bone {
        return false;
    }

    // Descendant of LeftEye / RightEye / Jaw (e.g. eyelid, pupil, tongue, teeth chains)
    let mut cur = bone.parent_index;
    let mut guard = 0usize;
    while cur >= 0 && (cur as usize) < scene.bones.len() && guard < 32 {
        guard += 1;
        let parent_role = scene.bones[cur as usize].humanoid_role;
        if matches!(
            parent_role,
            HumanoidBone::LeftEye | HumanoidBone::RightEye | HumanoidBone::Jaw
        ) {
            return true;
        }
        if parent_role == HumanoidBone::Head {
            break;
        }
        cur = scene.bones[cur as usize].parent_index;
    }

    // Direct non-spring child of Head (e.g. brow, cheek, nose, lip detail bones regardless of naming language)
    if bone.parent_index >= 0 {
        if let Some(parent) = scene.bones.get(bone.parent_index as usize) {
            if parent.humanoid_role == HumanoidBone::Head && !bone.is_spring_bone {
                return true;
            }
        }
    }

    false
}

/// Returns `subset` ordered topologically (parent before child) with deterministic index tie-breaking.
pub fn topological_order(subset: &HashSet<usize>, all_bones: &[AvatarBone]) -> Vec<usize> {
    let mut result = Vec::with_capacity(subset.len());
    let mut visited = HashSet::with_capacity(subset.len());

    fn visit(
        idx: usize,
        subset: &HashSet<usize>,
        all_bones: &[AvatarBone],
        visited: &mut HashSet<usize>,
        result: &mut Vec<usize>,
    ) {
        if !visited.insert(idx) {
            return;
        }
        if let Some(bone) = all_bones.get(idx) {
            if bone.parent_index >= 0 {
                let p = bone.parent_index as usize;
                if subset.contains(&p) {
                    visit(p, subset, all_bones, visited, result);
                }
            }
        }
        result.push(idx);
    }

    let mut sorted: Vec<usize> = subset.iter().copied().collect();
    sorted.sort_unstable();
    for idx in sorted {
        visit(idx, subset, all_bones, &mut visited, &mut result);
    }
    result
}

/// Sanitizes an auxiliary bone name for Source SMD/QC output:
/// - ASCII alphanumeric / `_` / `.` / `-` only, max 48 chars
/// - Rewrites `ValveBiped.` prefix to `Aux_` to avoid colliding with ValveBiped core bones
/// - Appends `_1`, `_2`, ... if already present in `used` (case-insensitive)
pub fn sanitize_bone_name(raw: &str, used: &HashSet<String>) -> String {
    let mut base = String::with_capacity(raw.len().min(48));
    for c in raw.chars().take(48) {
        if c.is_ascii_alphanumeric() || matches!(c, '_' | '.' | '-') {
            base.push(c);
        } else {
            base.push('_');
        }
    }
    if base.is_empty() {
        base.push_str("aux_bone");
    }
    if base.len() >= 11 && base[..11].eq_ignore_ascii_case("ValveBiped.") {
        base = format!("Aux_{}", &base[11..]);
    }

    let mut candidate = base.clone();
    let mut suffix = 1usize;
    while used.iter().any(|u| u.eq_ignore_ascii_case(&candidate)) {
        candidate = format!("{base}_{suffix}");
        suffix += 1;
    }
    candidate
}

/// Normalizes a bone name into its atomic chain prefix (e.g. `skirt_F_01` / `hair.L.002` -> `skirt` / `hair`)
/// for atomic jigglebone chain group budgeting.
pub fn normalize_atomic_chain_prefix(bone_name: &str) -> String {
    let trimmed = bone_name.trim();
    if trimmed.is_empty() {
        return String::new();
    }
    let mut s: Vec<char> = trimmed.to_ascii_lowercase().chars().collect();
    while s.len() > 1 {
        let mut cut = s.len();
        while cut > 0 && (s[cut - 1].is_ascii_digit() || matches!(s[cut - 1], '_' | '.' | '-')) {
            cut -= 1;
        }
        if cut < s.len() {
            s.truncate(cut);
            continue;
        }
        let n = s.len();
        if n >= 3
            && matches!(s[n - 2], '_' | '.' | '-')
            && matches!(s[n - 1], 'l' | 'r' | 'f' | 'b')
        {
            s.truncate(n - 2);
            continue;
        }
        if n >= 4
            && matches!(s[n - 3], '_' | '.' | '-')
            && matches!(s[n - 2], 'f' | 'b')
            && matches!(s[n - 1], 'l' | 'r')
        {
            s.truncate(n - 3);
            continue;
        }
        break;
    }
    let out: String = s.into_iter().collect();
    out.trim_matches(|c| matches!(c, '_' | '.' | '-')).to_owned()
}

/// Builds the ValveBiped core proportion skeleton (with exact reference Bone Roll rotations),
/// collapses over-budget auxiliary bones into their nearest mapped/surviving ancestor or virtual
/// limb driver under `max_bone_count` (default `124`), appends surviving auxiliary bones in
/// topological order, and returns the complete `src_to_final_bone` remapping table.
///
/// `active_physbone_indices` is an optional set of source bone indices belonging to enabled
/// PhysBone chains so bone pruning protects active physics chains over static decorative bones.
#[allow(clippy::too_many_arguments)]
pub fn build_core_proportion_skeleton_and_collapse(
    scene: &AvatarScene,
    ref_skeleton: &[SmdBone],
    src_world_pos: &[Vec3],
    src_weight_sum_in: &[f64],
    max_bone_count: usize,
    options: &RetargetOptions,
    active_physbone_indices: Option<&HashSet<usize>>,
) -> ProportionSkeletonBuildResult {
    let max_bones = max_bone_count.clamp(ref_skeleton.len(), HARD_MAX_BONES);
    let mut warnings = Vec::new();
    let ref_name_map = build_bone_name_map(ref_skeleton);
    let mut src_weight_sum = src_weight_sum_in.to_vec();

    let has_upper_chest = scene
        .bones
        .iter()
        .any(|b| b.humanoid_role == HumanoidBone::UpperChest);

    let mut valve_name_to_src_idx: HashMap<String, usize> = HashMap::new();
    let mut src_idx_to_valve_name: HashMap<usize, String> = HashMap::new();
    let mut role_to_bone: HashMap<HumanoidBone, usize> = HashMap::new();

    for (idx, b) in scene.bones.iter().enumerate() {
        if b.humanoid_role == HumanoidBone::None {
            continue;
        }
        role_to_bone.entry(b.humanoid_role).or_insert(idx);

        let valve_name = if !has_upper_chest && b.humanoid_role == HumanoidBone::Chest {
            Some("ValveBiped.Bip01_Spine4")
        } else {
            humanoid_to_valve_biped(b.humanoid_role)
        };

        if let Some(vn) = valve_name {
            let key = vn.to_ascii_lowercase();
            if !valve_name_to_src_idx.contains_key(&key) {
                valve_name_to_src_idx.insert(key, idx);
                src_idx_to_valve_name.insert(idx, vn.to_owned());
            }
        }
    }

    let virtual_core_driver_by_src = build_virtual_limb_driver_map(scene, &role_to_bone);

    let mut all_bone_children: HashMap<usize, Vec<usize>> = HashMap::with_capacity(scene.bones.len());
    for (i, b) in scene.bones.iter().enumerate() {
        if b.parent_index >= 0 && (b.parent_index as usize) < scene.bones.len() {
            all_bone_children
                .entry(b.parent_index as usize)
                .or_default()
                .push(i);
        }
    }

    // Collapse ModularAvatarScaleAdjuster zero-offset leaf "ScaleProxy" nodes into their parent bone
    let constraint_target_set: HashSet<i32> = scene
        .rotation_constraints
        .iter()
        .filter(|rc| rc.target_bone_index >= 0)
        .map(|rc| rc.target_bone_index)
        .collect();
    for i in (0..scene.bones.len()).rev() {
        let b = &scene.bones[i];
        let p = b.parent_index;
        if p < 0 || (p as usize) >= scene.bones.len() {
            continue;
        }
        let pu = p as usize;
        if b.humanoid_role != HumanoidBone::None || b.is_spring_bone {
            continue;
        }
        if all_bone_children.contains_key(&i) || constraint_target_set.contains(&(i as i32)) {
            continue;
        }
        if b.name != "ScaleProxy" {
            continue;
        }
        if src_world_pos[i].distance_squared(src_world_pos[pu]) > 1e-3 {
            continue;
        }
        src_weight_sum[pu] += src_weight_sum[i];
        src_weight_sum[i] = 0.0;
    }

    // Forearm twist / ulna mapping
    let l_fa_src = valve_name_to_src_idx
        .get("valvebiped.bip01_l_forearm")
        .copied();
    let l_ha_src = valve_name_to_src_idx
        .get("valvebiped.bip01_l_hand")
        .copied();
    let r_fa_src = valve_name_to_src_idx
        .get("valvebiped.bip01_r_forearm")
        .copied();
    let r_ha_src = valve_name_to_src_idx
        .get("valvebiped.bip01_r_hand")
        .copied();

    let has_left_forearm_axis = l_fa_src.is_some()
        && l_ha_src.is_some()
        && find_bone_by_name(ref_skeleton, &ref_name_map, "ValveBiped.Bip01_L_Ulna").is_some();
    let has_right_forearm_axis = r_fa_src.is_some()
        && r_ha_src.is_some()
        && find_bone_by_name(ref_skeleton, &ref_name_map, "ValveBiped.Bip01_R_Ulna").is_some();

    let has_any_real_rotation_constraint = !scene.rotation_constraints.is_empty()
        || scene.constraints.iter().any(|c| {
            matches!(
                c.kind,
                BoneConstraintType::Rotation | BoneConstraintType::Parent
            ) && c.affects_any_rotation()
                && c.global_weight > 1e-3
        });

    if has_any_real_rotation_constraint {
        let mut try_map_forearm_twist =
            |target_idx: i32, global_weight: f32, sources: &[(i32, f32)]| {
                if target_idx < 0 || (target_idx as usize) >= scene.bones.len() {
                    return;
                }
                let tu = target_idx as usize;
                if src_idx_to_valve_name.contains_key(&tu) || global_weight <= 1e-3 {
                    return;
                }
                let mut cur = scene.bones[tu].parent_index;
                let mut forearm_side: Option<bool> = None;
                let mut guard = 0usize;
                while cur >= 0 && (cur as usize) < scene.bones.len() && guard < scene.bones.len() {
                    guard += 1;
                    let cu = cur as usize;
                    if let Some(p_valve) = src_idx_to_valve_name.get(&cu) {
                        if p_valve.eq_ignore_ascii_case("ValveBiped.Bip01_L_Forearm") {
                            forearm_side = Some(true);
                        } else if p_valve.eq_ignore_ascii_case("ValveBiped.Bip01_R_Forearm") {
                            forearm_side = Some(false);
                        }
                        break;
                    }
                    cur = scene.bones[cu].parent_index;
                }
                let Some(is_left) = forearm_side else {
                    return;
                };
                if (is_left && !has_left_forearm_axis) || (!is_left && !has_right_forearm_axis) {
                    return;
                }
                let expected_hand_idx = if is_left { l_ha_src } else { r_ha_src };
                let expected_hand_role = if is_left {
                    HumanoidBone::LeftHand
                } else {
                    HumanoidBone::RightHand
                };
                let driven_by_hand = sources.iter().any(|&(s_idx, s_w)| {
                    s_w * global_weight > 1e-2
                        && (Some(s_idx as usize) == expected_hand_idx
                            || (s_idx >= 0
                                && (s_idx as usize) < scene.bones.len()
                                && scene.bones[s_idx as usize].humanoid_role == expected_hand_role))
                });
                if driven_by_hand {
                    src_idx_to_valve_name.insert(
                        tu,
                        if is_left {
                            "ValveBiped.Bip01_L_Ulna".to_owned()
                        } else {
                            "ValveBiped.Bip01_R_Ulna".to_owned()
                        },
                    );
                }
            };

        for rc in &scene.rotation_constraints {
            let pairs: Vec<(i32, f32)> =
                rc.sources.iter().map(|s| (s.bone_index, s.weight)).collect();
            try_map_forearm_twist(rc.target_bone_index, rc.global_weight, &pairs);
        }
        for c in &scene.constraints {
            if matches!(
                c.kind,
                BoneConstraintType::Rotation | BoneConstraintType::Parent
            ) && c.affects_any_rotation()
            {
                let pairs: Vec<(i32, f32)> =
                    c.sources.iter().map(|s| (s.bone_index, s.weight)).collect();
                try_map_forearm_twist(c.target_bone_index, c.global_weight, &pairs);
            }
        }
    } else {
        // Collinear geometric forearm twist bone fallback
        for i in 0..scene.bones.len() {
            if src_idx_to_valve_name.contains_key(&i)
                || scene.bones[i].is_spring_bone
                || src_weight_sum[i] <= 1e-4
            {
                continue;
            }
            let mut cur = scene.bones[i].parent_index;
            let mut forearm_side: Option<bool> = None;
            let mut guard = 0usize;
            while cur >= 0 && (cur as usize) < scene.bones.len() && guard < scene.bones.len() {
                guard += 1;
                let cu = cur as usize;
                if let Some(p_valve) = src_idx_to_valve_name.get(&cu) {
                    if p_valve.eq_ignore_ascii_case("ValveBiped.Bip01_L_Forearm") {
                        forearm_side = Some(true);
                    } else if p_valve.eq_ignore_ascii_case("ValveBiped.Bip01_R_Forearm") {
                        forearm_side = Some(false);
                    }
                    break;
                }
                cur = scene.bones[cu].parent_index;
            }
            let Some(is_left) = forearm_side else {
                continue;
            };
            if (is_left && !has_left_forearm_axis) || (!is_left && !has_right_forearm_axis) {
                continue;
            }
            let (sub_depth, has_spring_desc) =
                measure_non_core_subtree(i, &all_bone_children, &src_idx_to_valve_name, scene);
            if sub_depth > 1 || has_spring_desc {
                continue;
            }
            let fa_pos = src_world_pos[if is_left {
                l_fa_src.unwrap()
            } else {
                r_fa_src.unwrap()
            }];
            let ha_pos = src_world_pos[if is_left {
                l_ha_src.unwrap()
            } else {
                r_ha_src.unwrap()
            }];
            let seg = ha_pos - fa_pos;
            let seg_len_sq = seg.length_squared();
            if seg_len_sq <= 1e-4 {
                continue;
            }
            let rel = src_world_pos[i] - fa_pos;
            let t = rel.dot(seg) / seg_len_sq;
            let perp_dist = (rel - seg * t).length();
            if (-0.05..=0.92).contains(&t) && perp_dist <= 1.2 {
                src_idx_to_valve_name.insert(
                    i,
                    if is_left {
                        "ValveBiped.Bip01_L_Ulna".to_owned()
                    } else {
                        "ValveBiped.Bip01_R_Ulna".to_owned()
                    },
                );
            }
        }
    }

    // Compute world positions for all core ValveBiped bones in proportion skeleton
    let mut core_world_pos: HashMap<String, Vec3> = HashMap::with_capacity(ref_skeleton.len());
    for rb in ref_skeleton {
        let key = rb.name.to_ascii_lowercase();
        if let Some(&src_idx) = valve_name_to_src_idx.get(&key) {
            core_world_pos.insert(key, src_world_pos[src_idx]);
        }
    }

    if !has_upper_chest {
        if let (Some(&pelvis_pos), Some(&sp4)) = (
            core_world_pos.get("valvebiped.bip01_pelvis"),
            core_world_pos.get("valvebiped.bip01_spine4"),
        ) {
            let total_span_z = sp4.z - pelvis_pos.z;
            let sp0 = match core_world_pos.get("valvebiped.bip01_spine").copied() {
                Some(existing)
                    if !(total_span_z > 1e-3 && (existing.z - pelvis_pos.z) < 0.28 * total_span_z) =>
                {
                    existing
                }
                _ => {
                    let interp = pelvis_pos.lerp(sp4, 0.28);
                    core_world_pos.insert("valvebiped.bip01_spine".to_owned(), interp);
                    interp
                }
            };
            core_world_pos.insert("valvebiped.bip01_spine1".to_owned(), sp0.lerp(sp4, 1.0 / 3.0));
            core_world_pos.insert("valvebiped.bip01_spine2".to_owned(), sp0.lerp(sp4, 2.0 / 3.0));
        } else if !core_world_pos.contains_key("valvebiped.bip01_spine4") {
            if let (Some(&sp0_only), Some(&nk_only)) = (
                core_world_pos.get("valvebiped.bip01_spine"),
                core_world_pos.get("valvebiped.bip01_neck1"),
            ) {
                let sp4_est = sp0_only.lerp(nk_only, 0.72);
                core_world_pos.insert("valvebiped.bip01_spine4".to_owned(), sp4_est);
                core_world_pos.insert(
                    "valvebiped.bip01_spine1".to_owned(),
                    sp0_only.lerp(sp4_est, 1.0 / 3.0),
                );
                core_world_pos.insert(
                    "valvebiped.bip01_spine2".to_owned(),
                    sp0_only.lerp(sp4_est, 2.0 / 3.0),
                );
            }
        }
    } else if !core_world_pos.contains_key("valvebiped.bip01_spine1") {
        if let (Some(&sp0), Some(&sp2)) = (
            core_world_pos.get("valvebiped.bip01_spine"),
            core_world_pos.get("valvebiped.bip01_spine2"),
        ) {
            core_world_pos.insert("valvebiped.bip01_spine1".to_owned(), sp0.lerp(sp2, 0.5));
        }
    }

    // Place L/R_Ulna cleanly along avatar Forearm -> Hand using reference axial fraction
    for side in ["l", "r"] {
        let ulna_k = format!("valvebiped.bip01_{side}_ulna");
        let forearm_k = format!("valvebiped.bip01_{side}_forearm");
        let hand_k = format!("valvebiped.bip01_{side}_hand");
        if !core_world_pos.contains_key(&ulna_k) {
            if let (Some(&av_fa), Some(&av_ha), Some(ref_fa), Some(ref_ha), Some(ref_ul)) = (
                core_world_pos.get(&forearm_k),
                core_world_pos.get(&hand_k),
                find_bone_by_name(ref_skeleton, &ref_name_map, &forearm_k),
                find_bone_by_name(ref_skeleton, &ref_name_map, &hand_k),
                find_bone_by_name(ref_skeleton, &ref_name_map, &ulna_k),
            ) {
                let ref_len = ref_fa.world_position().distance(ref_ha.world_position());
                let ref_frac = if ref_len > 1e-3 {
                    (ref_fa.world_position().distance(ref_ul.world_position()) / ref_len)
                        .clamp(0.25, 0.75)
                } else {
                    0.5
                };
                core_world_pos.insert(ulna_k, av_fa.lerp(av_ha, ref_frac));
            }
        }
    }

    // Second pass: fill remaining core bones relative to their parent using scaled reference offset
    let height_ratio = match (
        core_world_pos.get("valvebiped.bip01_head1"),
        find_bone_by_name(ref_skeleton, &ref_name_map, "ValveBiped.Bip01_Head1"),
    ) {
        (Some(&av_head), Some(ref_head)) if ref_head.world_position().z > 10.0 => {
            (av_head.z / ref_head.world_position().z).clamp(0.4, 1.6)
        }
        _ => 1.0,
    };

    for rb in ref_skeleton {
        let key = rb.name.to_ascii_lowercase();
        if core_world_pos.contains_key(&key) {
            continue;
        }
        let pos = if rb.parent_id >= 0 && (rb.parent_id as usize) < ref_skeleton.len() {
            let ref_parent = &ref_skeleton[rb.parent_id as usize];
            let parent_pos = core_world_pos
                .get(&ref_parent.name.to_ascii_lowercase())
                .copied()
                .unwrap_or_else(|| ref_parent.world_position());
            let ref_delta = rb.world_position() - ref_parent.world_position();
            parent_pos + ref_delta * height_ratio
        } else {
            rb.world_position() * height_ratio
        };
        core_world_pos.insert(key, pos);
    }

    // Hand proportion scale for ValveBiped.weapon_bone & L_weapon_bone
    let compute_hand_proportion_scale = |is_left: bool| -> f32 {
        let p = if is_left {
            "valvebiped.bip01_l_"
        } else {
            "valvebiped.bip01_r_"
        };
        let hand_k = format!("{p}hand");
        if let (Some(&av_hand), Some(ref_hand)) = (
            core_world_pos.get(&hand_k),
            find_bone_by_name(ref_skeleton, &ref_name_map, &hand_k),
        ) {
            for kn_suffix in ["finger2", "finger1", "finger3"] {
                let kn_k = format!("{p}{kn_suffix}");
                if valve_name_to_src_idx.contains_key(&kn_k) {
                    if let (Some(&av_kn), Some(ref_kn)) = (
                        core_world_pos.get(&kn_k),
                        find_bone_by_name(ref_skeleton, &ref_name_map, &kn_k),
                    ) {
                        let ref_palm = ref_hand.world_position().distance(ref_kn.world_position());
                        let av_palm = av_hand.distance(av_kn);
                        if ref_palm > 0.5 && av_palm > 0.3 {
                            return (av_palm / ref_palm).clamp(0.65, 1.25);
                        }
                    }
                }
            }
            let forearm_k = format!("{p}forearm");
            if let (Some(&av_fa), Some(ref_fa)) = (
                core_world_pos.get(&forearm_k),
                find_bone_by_name(ref_skeleton, &ref_name_map, &forearm_k),
            ) {
                let ref_len = ref_fa.world_position().distance(ref_hand.world_position());
                let av_len = av_fa.distance(av_hand);
                if ref_len > 1.0 && av_len > 0.5 {
                    return (av_len / ref_len).clamp(0.65, 1.25);
                }
            }
        }
        height_ratio.clamp(0.65, 1.25)
    };

    let right_hand_scale = compute_hand_proportion_scale(false);
    let left_hand_scale = compute_hand_proportion_scale(true);

    // Build core proportion bones with EXACT reference world rotations (Bone Roll aligned!)
    let mut proportion_bones: Vec<SmdBone> = Vec::with_capacity(max_bones);
    let mut core_name_to_final_id: HashMap<String, i32> = HashMap::with_capacity(ref_skeleton.len());

    for (i, rb) in ref_skeleton.iter().enumerate() {
        let key = rb.name.to_ascii_lowercase();
        let w_pos = core_world_pos[&key];

        let (local_pos, local_euler) = if rb.parent_id < 0 {
            (w_pos, rb.local_rotation_euler)
        } else {
            let p_idx = rb.parent_id as usize;
            let parent_bone = &proportion_bones[p_idx];
            let parent_world_rot = extract_rotation_matrix(ref_skeleton[p_idx].world_matrix);
            let inv_parent_rot = parent_world_rot.transpose();

            if rb.name.eq_ignore_ascii_case("ValveBiped.weapon_bone") {
                (
                    rb.local_position * right_hand_scale
                        + inv_parent_rot.transform_vector3(options.weapon_hand_offset),
                    rb.local_rotation_euler,
                )
            } else if rb.name.eq_ignore_ascii_case("ValveBiped.L_weapon_bone")
                || rb.name.eq_ignore_ascii_case("ValveBiped.weapon_bone_Clip2")
                || rb.name.eq_ignore_ascii_case("ValveBiped.weapon_bolt_l")
            {
                (rb.local_position * left_hand_scale, rb.local_rotation_euler)
            } else if rb.name.eq_ignore_ascii_case("ValveBiped.weapon_bone_Clip")
                || rb.name.eq_ignore_ascii_case("ValveBiped.weapon_bone_extra")
                || rb.name.eq_ignore_ascii_case("ValveBiped.weapon_bolt")
                || rb.name.eq_ignore_ascii_case("ValveBiped.weapon_bolt_opposite")
                || rb.name.eq_ignore_ascii_case("ValveBiped.weapon_charger")
                || rb.name.eq_ignore_ascii_case("ValveBiped.weapon_bone_Clip_Bullets")
                || rb.name.eq_ignore_ascii_case("ValveBiped.weapon_bone_Clip2_Bullets")
            {
                (rb.local_position, rb.local_rotation_euler)
            } else {
                let world_delta = w_pos - parent_bone.world_position();
                (
                    inv_parent_rot.transform_vector3(world_delta),
                    rb.local_rotation_euler,
                )
            }
        };

        let local_matrix = compose_local_matrix(local_pos, local_euler);
        let world_matrix = if rb.parent_id < 0 {
            local_matrix
        } else {
            proportion_bones[rb.parent_id as usize].world_matrix * local_matrix
        };

        let pb = SmdBone {
            id: i as i32,
            name: rb.name.clone(),
            parent_id: rb.parent_id,
            local_position: local_pos,
            local_rotation_euler: local_euler,
            local_matrix,
            world_matrix,
            ..Default::default()
        };
        core_name_to_final_id.insert(key, pb.id);
        proportion_bones.push(pb);
    }
    SmdSkeletonParser::recompute_world_matrices(&mut proportion_bones);

    // Compute auxiliary bone lengths
    let mut src_bone_length = vec![0.0f32; scene.bones.len()];
    for i in 0..scene.bones.len() {
        if let Some(kids) = all_bone_children.get(&i) {
            if !kids.is_empty() {
                src_bone_length[i] = kids
                    .iter()
                    .map(|&k| src_world_pos[i].distance(src_world_pos[k]))
                    .fold(0.0f32, f32::max);
                continue;
            }
        }
        let p = scene.bones[i].parent_index;
        if p >= 0 && (p as usize) < scene.bones.len() {
            src_bone_length[i] = src_world_pos[i].distance(src_world_pos[p as usize]);
        }
    }

    // Collect all non-core auxiliary bones that have non-zero skin weight or are ancestors of weighted aux bones
    let mut aux_keep_set: HashSet<usize> = HashSet::new();
    for i in 0..scene.bones.len() {
        if src_idx_to_valve_name.contains_key(&i) {
            continue;
        }
        if src_weight_sum[i] > 1e-4 {
            let mut cur = i as i32;
            let mut guard = 0usize;
            while cur >= 0 && (cur as usize) < scene.bones.len() && guard < scene.bones.len() {
                guard += 1;
                let cu = cur as usize;
                if src_idx_to_valve_name.contains_key(&cu) {
                    break;
                }
                if !aux_keep_set.insert(cu) {
                    break;
                }
                if virtual_core_driver_by_src.contains_key(&cu) {
                    break;
                }
                cur = scene.bones[cu].parent_index;
            }
        }
    }

    // Iterative 8-tier collapse until (core + aux_keep_set) <= max_bones
    let aux_budget = max_bones.saturating_sub(proportion_bones.len());
    let mut collapsed_count = 0usize;
    let has_phys_meta = active_physbone_indices.is_some_and(|s| !s.is_empty());

    while aux_keep_set.len() > aux_budget {
        let mut victim: Option<usize> = None;
        let mut best_tier = usize::MAX;
        let mut best_metric = f64::MAX;

        // Deterministic scan by ascending bone index for reproducible builds
        let mut candidates: Vec<usize> = aux_keep_set.iter().copied().collect();
        candidates.sort_unstable();

        for idx in candidates {
            let has_kept_child = all_bone_children
                .get(&idx)
                .is_some_and(|kids| kids.iter().any(|k| aux_keep_set.contains(k)));
            let is_face = is_facial_detail_bone(scene, idx);
            let is_short_leaf = !has_kept_child && src_bone_length[idx] < 0.8;
            let is_active_phys = has_phys_meta
                && active_physbone_indices.is_some_and(|set| set.contains(&idx));

            let tier = if is_face && !has_kept_child {
                0
            } else if is_face {
                1
            } else if !is_active_phys && is_short_leaf {
                2
            } else if !is_active_phys && !has_kept_child {
                3
            } else if !is_active_phys {
                4
            } else if is_short_leaf {
                5
            } else if !has_kept_child {
                6
            } else {
                7
            };

            let metric = src_weight_sum[idx];
            if tier < best_tier || (tier == best_tier && metric < best_metric) {
                best_tier = tier;
                best_metric = metric;
                victim = Some(idx);
            }
        }

        let Some(v) = victim else {
            break;
        };

        // Collapse victim weight into its virtual limb driver or nearest kept/core ancestor
        let mut parent = virtual_core_driver_by_src
            .get(&v)
            .map(|&d| d as i32)
            .unwrap_or(scene.bones[v].parent_index);
        let mut guard = 0usize;
        while parent >= 0 && (parent as usize) < scene.bones.len() && guard < scene.bones.len() {
            guard += 1;
            let pu = parent as usize;
            if src_idx_to_valve_name.contains_key(&pu) || aux_keep_set.contains(&pu) {
                break;
            }
            parent = virtual_core_driver_by_src
                .get(&pu)
                .map(|&d| d as i32)
                .unwrap_or(scene.bones[pu].parent_index);
        }
        if parent >= 0 && (parent as usize) < src_weight_sum.len() {
            src_weight_sum[parent as usize] += src_weight_sum[v];
        }

        aux_keep_set.remove(&v);
        collapsed_count += 1;
    }

    if collapsed_count > 0 {
        warnings.push(format!(
            "Collapsed {collapsed_count} auxiliary bones to stay within {max_bones}-bone budget."
        ));
    }

    // Build src_to_final_bone mapping table
    let pelvis_final_id = core_name_to_final_id
        .get("valvebiped.bip01_pelvis")
        .copied()
        .unwrap_or(0);
    let mut src_to_final = vec![pelvis_final_id; scene.bones.len()];

    for (&src_idx, valve_name) in &src_idx_to_valve_name {
        if let Some(&fid) = core_name_to_final_id.get(&valve_name.to_ascii_lowercase()) {
            src_to_final[src_idx] = fid;
        }
    }

    // Append surviving auxiliary bones in topological order
    let aux_ordered = topological_order(&aux_keep_set, &scene.bones);
    let mut used_names: HashSet<String> = proportion_bones
        .iter()
        .map(|b| b.name.clone())
        .collect();

    let mut kept_parent_src: HashMap<usize, Option<usize>> = HashMap::with_capacity(aux_ordered.len());
    let mut nearest_core_by_src: HashMap<usize, i32> = HashMap::with_capacity(aux_ordered.len());

    for &idx in &aux_ordered {
        let mut kp = None;
        let mut core_id = pelvis_final_id;

        if let Some(&direct_driver) = virtual_core_driver_by_src.get(&idx) {
            if let Some(d_valve) = src_idx_to_valve_name.get(&direct_driver) {
                if let Some(&dfid) = core_name_to_final_id.get(&d_valve.to_ascii_lowercase()) {
                    core_id = dfid;
                }
            }
        } else {
            let mut cur = scene.bones[idx].parent_index;
            let mut guard = 0usize;
            while cur >= 0 && (cur as usize) < scene.bones.len() && guard < scene.bones.len() {
                guard += 1;
                let cu = cur as usize;
                if let Some(p_valve) = src_idx_to_valve_name.get(&cu) {
                    if let Some(&pfid) = core_name_to_final_id.get(&p_valve.to_ascii_lowercase()) {
                        core_id = pfid;
                        break;
                    }
                }
                if aux_keep_set.contains(&cu) {
                    kp = Some(cu);
                    core_id = nearest_core_by_src
                        .get(&cu)
                        .copied()
                        .unwrap_or(pelvis_final_id);
                    break;
                }
                if let Some(&anc_driver) = virtual_core_driver_by_src.get(&cu) {
                    if let Some(a_valve) = src_idx_to_valve_name.get(&anc_driver) {
                        if let Some(&afid) = core_name_to_final_id.get(&a_valve.to_ascii_lowercase())
                        {
                            core_id = afid;
                            break;
                        }
                    }
                }
                cur = scene.bones[cu].parent_index;
            }
        }
        kept_parent_src.insert(idx, kp);
        nearest_core_by_src.insert(idx, core_id);
    }

    let core_count = ref_skeleton.len() as i32;
    for &src_idx in &aux_ordered {
        let sb = &scene.bones[src_idx];
        let final_parent_id = match kept_parent_src.get(&src_idx).copied().flatten() {
            Some(kp_src) if src_to_final[kp_src] >= core_count => src_to_final[kp_src],
            _ => nearest_core_by_src
                .get(&src_idx)
                .copied()
                .unwrap_or(pelvis_final_id),
        };

        let safe_name = sanitize_bone_name(&sb.name, &used_names);
        used_names.insert(safe_name.clone());

        let parent_bone = &proportion_bones[final_parent_id as usize];
        let parent_world_rot = extract_rotation_matrix(parent_bone.world_matrix);
        let inv_parent_rot = parent_world_rot.transpose();
        let w_pos = src_world_pos[src_idx];
        let local_pos = inv_parent_rot.transform_vector3(w_pos - parent_bone.world_position());
        let local_euler = Vec3::ZERO;
        let local_matrix = compose_local_matrix(local_pos, local_euler);
        let world_matrix = parent_bone.world_matrix * local_matrix;

        let new_id = proportion_bones.len() as i32;
        proportion_bones.push(SmdBone {
            id: new_id,
            name: safe_name,
            parent_id: final_parent_id,
            local_position: local_pos,
            local_rotation_euler: local_euler,
            local_matrix,
            world_matrix,
            ..Default::default()
        });
        src_to_final[src_idx] = new_id;
    }

    // Map any remaining collapsed/unmapped source bones to their virtual limb driver or nearest surviving ancestor
    for i in 0..scene.bones.len() {
        if src_idx_to_valve_name.contains_key(&i) || aux_keep_set.contains(&i) {
            continue;
        }
        let mut cur = i as i32;
        let mut resolved = pelvis_final_id;
        let mut guard = 0usize;
        while cur >= 0 && (cur as usize) < scene.bones.len() && guard < scene.bones.len() {
            guard += 1;
            let cu = cur as usize;
            if let Some(&driver_core) = virtual_core_driver_by_src.get(&cu) {
                if src_idx_to_valve_name.contains_key(&driver_core) {
                    resolved = src_to_final[driver_core];
                    break;
                }
            }
            if cu != i && (src_idx_to_valve_name.contains_key(&cu) || aux_keep_set.contains(&cu)) {
                resolved = src_to_final[cu];
                break;
            }
            cur = scene.bones[cu].parent_index;
        }
        src_to_final[i] = resolved;
    }

    SmdSkeletonParser::recompute_world_matrices(&mut proportion_bones);

    ProportionSkeletonBuildResult {
        skeleton: proportion_bones,
        src_to_final_bone: src_to_final,
        collapsed_count,
        warnings,
    }
}

fn measure_non_core_subtree(
    bone_idx: usize,
    all_bone_children: &HashMap<usize, Vec<usize>>,
    src_idx_to_valve_name: &HashMap<usize, String>,
    scene: &AvatarScene,
) -> (usize, bool) {
    let Some(kids) = all_bone_children.get(&bone_idx) else {
        return (0, false);
    };
    let mut max_depth = 0usize;
    let mut has_spring = false;
    for &k in kids {
        if src_idx_to_valve_name.contains_key(&k) {
            continue;
        }
        if scene.bones[k].is_spring_bone {
            has_spring = true;
        }
        let (cd, cs) =
            measure_non_core_subtree(k, all_bone_children, src_idx_to_valve_name, scene);
        if 1 + cd > max_depth {
            max_depth = 1 + cd;
        }
        if cs {
            has_spring = true;
        }
    }
    (max_depth, has_spring)
}

/// Remaps active Unity/VRC bone constraints onto surviving auxiliary bones in `proportion_skeleton`.
pub fn build_retargeted_bone_constraints(
    scene: &AvatarScene,
    src_to_final_bone: &[i32],
    core_bone_count: usize,
    proportion_skeleton: &[SmdBone],
) -> Vec<RetargetedBoneConstraint> {
    let mut list = Vec::new();
    if scene.constraints.is_empty() || proportion_skeleton.is_empty() {
        return list;
    }

    for con in &scene.constraints {
        if !matches!(
            con.kind,
            BoneConstraintType::Parent | BoneConstraintType::Position | BoneConstraintType::Rotation
        ) {
            continue;
        }
        if con.global_weight <= 1e-3 || con.sources.is_empty() {
            continue;
        }
        if con.target_bone_index < 0 || (con.target_bone_index as usize) >= src_to_final_bone.len()
        {
            continue;
        }
        let target_id = src_to_final_bone[con.target_bone_index as usize];
        if target_id < (core_bone_count as i32) || (target_id as usize) >= proportion_skeleton.len()
        {
            continue;
        }

        let mut merged_sources: HashMap<i32, f32> = HashMap::new();
        for src in &con.sources {
            if src.bone_index < 0
                || (src.bone_index as usize) >= src_to_final_bone.len()
                || src.weight <= 1e-4
            {
                continue;
            }
            let src_id = src_to_final_bone[src.bone_index as usize];
            if src_id < 0 || (src_id as usize) >= proportion_skeleton.len() || src_id == target_id {
                continue;
            }
            *merged_sources.entry(src_id).or_insert(0.0) += src.weight;
        }
        if merged_sources.is_empty() {
            continue;
        }

        let mut sources: Vec<RetargetedBoneConstraintSource> = merged_sources
            .into_iter()
            .map(|(bone_id, weight)| RetargetedBoneConstraintSource { bone_id, weight })
            .collect();
        sources.sort_by_key(|s| s.bone_id);

        list.push(RetargetedBoneConstraint {
            constraint_type: con.kind,
            target_bone_id: target_id,
            global_weight: con.global_weight.clamp(0.0, 1.0),
            affects_position_x: con.affects_position_x,
            affects_position_y: con.affects_position_z,
            affects_position_z: con.affects_position_y,
            affects_rotation_x: con.affects_rotation_x,
            affects_rotation_y: con.affects_rotation_z,
            affects_rotation_z: con.affects_rotation_y,
            sources,
        });
    }

    list
}

/// Builds the weight post-processing context (spine Bernstein targets, forearm->ulna twist split
/// ratios, leg collider clearance, skirt bone set, and shoulder/sleeve RotationConstraint splits).
pub fn build_weight_post_process_context(
    scene: &AvatarScene,
    proportion_skeleton: &[SmdBone],
    src_to_final_bone: &[i32],
    core_bone_count: usize,
    skirt_thigh_blend: bool,
    height_scale: f32,
) -> WeightPostProcessContext {
    let name_map = build_bone_name_map(proportion_skeleton);
    let get_id = |name: &str| -> i32 {
        find_bone_by_name(proportion_skeleton, &name_map, name)
            .map(|b| b.id)
            .unwrap_or(-1)
    };

    let pelvis_id = get_id("ValveBiped.Bip01_Pelvis").max(0);
    let spine_id = get_id("ValveBiped.Bip01_Spine");
    let spine1_id = get_id("ValveBiped.Bip01_Spine1");
    let spine2_id = get_id("ValveBiped.Bip01_Spine2");
    let spine4_id = get_id("ValveBiped.Bip01_Spine4");
    let l_thigh_id = get_id("ValveBiped.Bip01_L_Thigh");
    let r_thigh_id = get_id("ValveBiped.Bip01_R_Thigh");
    let l_calf_id = get_id("ValveBiped.Bip01_L_Calf");
    let r_calf_id = get_id("ValveBiped.Bip01_R_Calf");
    let l_forearm_id = get_id("ValveBiped.Bip01_L_Forearm");
    let r_forearm_id = get_id("ValveBiped.Bip01_R_Forearm");
    let l_ulna_id = get_id("ValveBiped.Bip01_L_Ulna");
    let r_ulna_id = get_id("ValveBiped.Bip01_R_Ulna");
    let l_hand_id = get_id("ValveBiped.Bip01_L_Hand");
    let r_hand_id = get_id("ValveBiped.Bip01_R_Hand");

    // Forearm -> Ulna twist split ratios from Unity RotationConstraints
    let mut left_ulna_twist_ratio = 0.55f32;
    let mut right_ulna_twist_ratio = 0.55f32;
    let mut has_real_left_forearm_constraint = false;
    let mut has_real_right_forearm_constraint = false;

    if !scene.rotation_constraints.is_empty() || !scene.constraints.is_empty() {
        let mut max_left = 0.0f32;
        let mut max_right = 0.0f32;

        let mut inspect_forearm_constraint =
            |target_idx: i32, global_weight: f32, sources: &[(i32, f32)]| {
                if target_idx < 0
                    || (target_idx as usize) >= scene.bones.len()
                    || global_weight <= 1e-3
                {
                    return;
                }
                let mut cur = scene.bones[target_idx as usize].parent_index;
                let mut forearm_role = HumanoidBone::None;
                let mut guard = 0usize;
                while cur >= 0 && (cur as usize) < scene.bones.len() && guard < scene.bones.len() {
                    guard += 1;
                    let role = scene.bones[cur as usize].humanoid_role;
                    if role != HumanoidBone::None {
                        if matches!(
                            role,
                            HumanoidBone::LeftLowerArm | HumanoidBone::RightLowerArm
                        ) {
                            forearm_role = role;
                        }
                        break;
                    }
                    cur = scene.bones[cur as usize].parent_index;
                }
                if forearm_role == HumanoidBone::None {
                    return;
                }
                let expected_hand = if forearm_role == HumanoidBone::LeftLowerArm {
                    HumanoidBone::LeftHand
                } else {
                    HumanoidBone::RightHand
                };
                for &(s_idx, s_w) in sources {
                    if s_idx >= 0
                        && (s_idx as usize) < scene.bones.len()
                        && scene.bones[s_idx as usize].humanoid_role == expected_hand
                    {
                        let eff = (s_w * global_weight).clamp(0.0, 1.0);
                        if forearm_role == HumanoidBone::LeftLowerArm {
                            max_left = max_left.max(eff);
                            has_real_left_forearm_constraint = true;
                        } else {
                            max_right = max_right.max(eff);
                            has_real_right_forearm_constraint = true;
                        }
                    }
                }
            };

        for rc in &scene.rotation_constraints {
            let pairs: Vec<(i32, f32)> =
                rc.sources.iter().map(|s| (s.bone_index, s.weight)).collect();
            inspect_forearm_constraint(rc.target_bone_index, rc.global_weight, &pairs);
        }
        for c in &scene.constraints {
            if matches!(
                c.kind,
                BoneConstraintType::Rotation | BoneConstraintType::Parent
            ) && c.affects_any_rotation()
            {
                let pairs: Vec<(i32, f32)> =
                    c.sources.iter().map(|s| (s.bone_index, s.weight)).collect();
                inspect_forearm_constraint(c.target_bone_index, c.global_weight, &pairs);
            }
        }
        if max_left > 1e-2 {
            left_ulna_twist_ratio = max_left.clamp(0.15, 0.90);
        }
        if max_right > 1e-2 {
            right_ulna_twist_ratio = max_right.clamp(0.15, 0.90);
        }
    }

    // Thigh collider clearance radius from PhysBoneColliders
    let mut leg_collider_clearance_inches = 3.4f32;
    if !scene.phys_bone_colliders.is_empty() {
        let mut max_leg_radius_inches = 0.0f32;
        for col in &scene.phys_bone_colliders {
            let mut role = col.human_bone;
            if role == HumanoidBone::None
                && col.bone_index >= 0
                && (col.bone_index as usize) < scene.bones.len()
            {
                role = scene.bones[col.bone_index as usize].humanoid_role;
            }
            if matches!(
                role,
                HumanoidBone::LeftUpperLeg | HumanoidBone::RightUpperLeg
            ) {
                let r_inches = col.radius * METERS_TO_INCHES * height_scale;
                if r_inches > max_leg_radius_inches {
                    max_leg_radius_inches = r_inches;
                }
            }
        }
        if max_leg_radius_inches > 0.5 {
            leg_collider_clearance_inches = (max_leg_radius_inches + 0.8).clamp(2.6, 6.5);
        }
    }

    let core_ids: HashSet<i32> = proportion_skeleton
        .iter()
        .filter(|b| b.name.len() >= 11 && b.name[..11].eq_ignore_ascii_case("ValveBiped."))
        .map(|b| b.id)
        .collect();

    let mut pelvis_skirt_or_jiggle = HashSet::new();
    for b in proportion_skeleton {
        if core_ids.contains(&b.id) {
            continue;
        }
        let mut in_skirt_chain = b.is_skirt_bone;
        let mut cur = b.parent_id;
        let mut guard = 0usize;
        while !in_skirt_chain
            && cur >= 0
            && (cur as usize) < proportion_skeleton.len()
            && !core_ids.contains(&cur)
            && guard < proportion_skeleton.len()
        {
            guard += 1;
            if proportion_skeleton[cur as usize].is_skirt_bone {
                in_skirt_chain = true;
            }
            cur = proportion_skeleton[cur as usize].parent_id;
        }
        if in_skirt_chain {
            pelvis_skirt_or_jiggle.insert(b.id);
        }
    }

    // Build non-spring explicit RotationConstraint shoulder/sleeve weight split tables
    let mut rot_split_by_final: HashMap<i32, RotationConstraintSplit> = HashMap::new();
    let mut rot_split_by_collapsed_src: HashMap<i32, RotationConstraintSplit> = HashMap::new();

    if !scene.rotation_constraints.is_empty() || !scene.constraints.is_empty() {
        let upper_arm_or_torso_core_ids: HashSet<i32> = [
            "ValveBiped.Bip01_Spine2",
            "ValveBiped.Bip01_Spine4",
            "ValveBiped.Bip01_L_Clavicle",
            "ValveBiped.Bip01_R_Clavicle",
            "ValveBiped.Bip01_L_UpperArm",
            "ValveBiped.Bip01_R_UpperArm",
            "ValveBiped.Bip01_L_Forearm",
            "ValveBiped.Bip01_R_Forearm",
            "ValveBiped.Bip01_L_Hand",
            "ValveBiped.Bip01_R_Hand",
        ]
        .iter()
        .map(|n| get_id(n))
        .filter(|&id| id >= 0)
        .collect();

        let resolve_final_core_driver = |src_bone_idx: i32| -> i32 {
            if src_bone_idx < 0 || (src_bone_idx as usize) >= src_to_final_bone.len() {
                return -1;
            }
            let mut cur = src_to_final_bone[src_bone_idx as usize];
            let mut guard = 0usize;
            while cur >= 0
                && (cur as usize) < proportion_skeleton.len()
                && guard < proportion_skeleton.len()
            {
                guard += 1;
                if core_ids.contains(&cur) {
                    return cur;
                }
                cur = proportion_skeleton[cur as usize].parent_id;
            }
            -1
        };

        let mut inspect_shoulder_sleeve =
            |target_src_idx: i32, global_weight: f32, sources: &[(i32, f32)]| {
                if target_src_idx < 0
                    || (target_src_idx as usize) >= scene.bones.len()
                    || (target_src_idx as usize) >= src_to_final_bone.len()
                    || global_weight <= 1e-3
                {
                    return;
                }
                let target_src_bone = &scene.bones[target_src_idx as usize];
                if target_src_bone.humanoid_role != HumanoidBone::None
                    || target_src_bone.is_spring_bone
                {
                    return;
                }
                let target_final_id = src_to_final_bone[target_src_idx as usize];
                if target_final_id < 0 || (target_final_id as usize) >= proportion_skeleton.len() {
                    return;
                }
                if target_final_id >= (core_bone_count as i32)
                    && proportion_skeleton[target_final_id as usize].is_jiggle_bone
                {
                    return;
                }
                let parent_core_id = if target_src_bone.parent_index >= 0 {
                    resolve_final_core_driver(target_src_bone.parent_index)
                } else {
                    -1
                };
                if parent_core_id < 0 || !upper_arm_or_torso_core_ids.contains(&parent_core_id) {
                    return;
                }

                let mut best_source_core_id = -1;
                let mut best_source_eff_w = 0.0f32;
                for &(src_idx, src_w) in sources {
                    if src_idx < 0 || (src_idx as usize) >= scene.bones.len() || src_w <= 1e-3 {
                        continue;
                    }
                    let s_core = resolve_final_core_driver(src_idx);
                    if s_core < 0
                        || s_core == parent_core_id
                        || !upper_arm_or_torso_core_ids.contains(&s_core)
                    {
                        continue;
                    }
                    let is_forearm_to_hand = (parent_core_id == l_forearm_id && s_core == l_hand_id)
                        || (parent_core_id == r_forearm_id && s_core == r_hand_id);
                    if is_forearm_to_hand {
                        continue;
                    }
                    let eff_w = (global_weight * src_w).clamp(0.0, 1.0);
                    if eff_w > best_source_eff_w {
                        best_source_eff_w = eff_w;
                        best_source_core_id = s_core;
                    }
                }
                if best_source_core_id < 0 || best_source_eff_w < 0.05 {
                    return;
                }
                let split = RotationConstraintSplit {
                    parent_core_id,
                    source_core_id: best_source_core_id,
                    source_ratio: best_source_eff_w,
                };
                if target_final_id >= (core_bone_count as i32) {
                    rot_split_by_final.insert(target_final_id, split);
                } else {
                    rot_split_by_collapsed_src.insert(target_src_idx, split);
                }
            };

        for rc in &scene.rotation_constraints {
            let pairs: Vec<(i32, f32)> =
                rc.sources.iter().map(|s| (s.bone_index, s.weight)).collect();
            inspect_shoulder_sleeve(rc.target_bone_index, rc.global_weight, &pairs);
        }
        for c in &scene.constraints {
            if c.kind == BoneConstraintType::Rotation && c.affects_any_rotation() {
                let pairs: Vec<(i32, f32)> =
                    c.sources.iter().map(|s| (s.bone_index, s.weight)).collect();
                inspect_shoulder_sleeve(c.target_bone_index, c.global_weight, &pairs);
            }
        }
    }

    let get_z = |id: i32| -> f32 {
        if id >= 0 && (id as usize) < proportion_skeleton.len() {
            proportion_skeleton[id as usize].world_position().z
        } else {
            0.0
        }
    };

    WeightPostProcessContext {
        core_bone_count,
        skirt_thigh_blend,
        has_upper_chest: scene
            .bones
            .iter()
            .any(|b| b.humanoid_role == HumanoidBone::UpperChest),
        has_real_left_forearm_constraint,
        has_real_right_forearm_constraint,
        pelvis_id,
        spine_id,
        spine1_id,
        spine2_id,
        spine4_id,
        pelvis_z: get_z(pelvis_id),
        spine_z: get_z(spine_id),
        spine2_z: get_z(spine2_id),
        spine4_z: get_z(spine4_id),
        left_thigh_id: l_thigh_id,
        right_thigh_id: r_thigh_id,
        left_calf_id: l_calf_id,
        right_calf_id: r_calf_id,
        left_forearm_id: l_forearm_id,
        right_forearm_id: r_forearm_id,
        left_ulna_id: l_ulna_id,
        right_ulna_id: r_ulna_id,
        left_hand_id: l_hand_id,
        right_hand_id: r_hand_id,
        left_ulna_twist_ratio,
        right_ulna_twist_ratio,
        leg_collider_clearance_inches,
        pelvis_skirt_or_jiggle_bone_ids: pelvis_skirt_or_jiggle,
        rotation_constraint_final_bone_splits: rot_split_by_final,
        rotation_constraint_collapsed_src_splits: rot_split_by_collapsed_src,
    }
}

/// Applies per-vertex weight post-processing:
/// 0. RotationConstraint shoulder/sleeve split redistribution
/// 1. Smooth cubic/quadratic Bernstein spine weight subdivision
/// 2. Forearm -> Ulna axial twist transfer
/// 3. Boneless dead-skirt gentle thigh sharing
/// 4. Midline hem cap cross-leg weight damper
pub fn apply_vertex_weight_post_processing(
    v_pos: Vec3,
    v_nrm: Vec3,
    accum: &mut HashMap<i32, f32>,
    proportion_skeleton: &[SmdBone],
    ctx: &WeightPostProcessContext,
) {
    // 0. RotationConstraint shoulder/sleeve weight split
    if !ctx.rotation_constraint_final_bone_splits.is_empty() {
        let mut pending: Vec<(i32, RotationConstraintSplit, f32)> = Vec::new();
        for (&b_id, &bw) in accum.iter() {
            if bw > 1e-6 {
                if let Some(&split) = ctx.rotation_constraint_final_bone_splits.get(&b_id) {
                    pending.push((b_id, split, bw));
                }
            }
        }
        for (target_id, split, w) in pending {
            accum.remove(&target_id);
            let w_src = w * split.source_ratio;
            let w_par = w - w_src;
            if w_par > 1e-6 {
                *accum.entry(split.parent_core_id).or_insert(0.0) += w_par;
            }
            if w_src > 1e-6 {
                *accum.entry(split.source_core_id).or_insert(0.0) += w_src;
            }
        }
    }

    let core_limit = ctx.core_bone_count as i32;
    let non_core_weight: f32 = accum
        .iter()
        .filter(|(&b_id, &bw)| bw > 1e-6 && b_id >= core_limit)
        .map(|(_, &bw)| bw)
        .sum();

    // 1. Smooth Bernstein spine weight subdivision
    if non_core_weight <= 1e-3 {
        if !ctx.has_upper_chest {
            if ctx.spine_id >= 0 && ctx.spine1_id >= 0 && ctx.spine2_id >= 0 && ctx.spine4_id >= 0 {
                let w_s = accum.get(&ctx.spine_id).copied().unwrap_or(0.0);
                let w_c = accum.get(&ctx.spine4_id).copied().unwrap_or(0.0);
                let w_tot = w_s + w_c;
                let w_pelvis = accum.get(&ctx.pelvis_id).copied().unwrap_or(0.0);
                if w_tot > 1e-4
                    && (w_tot + w_pelvis) >= 0.35
                    && v_pos.z >= ctx.pelvis_z - 1.0
                    && v_pos.z <= ctx.spine4_z + 1.5
                {
                    let both_weighted = w_s > 1e-3 && w_c > 1e-3;
                    let inside_span = v_pos.z > ctx.spine_z + 0.15
                        && v_pos.z < ctx.spine4_z - 0.15
                        && w_tot >= 0.45;
                    if both_weighted || inside_span {
                        let u_w = w_c / w_tot;
                        let u_z = ((v_pos.z - ctx.spine_z)
                            / (ctx.spine4_z - ctx.spine_z).max(1.0))
                        .clamp(0.0, 1.0);
                        let mut u = if both_weighted {
                            0.65 * u_w + 0.35 * u_z
                        } else {
                            u_z
                        };
                        if v_pos.z > ctx.spine_z + 0.25 && v_pos.z < ctx.spine4_z - 0.25 {
                            u = u.clamp(0.04, 0.96);
                        }
                        let om = 1.0 - u;
                        accum.insert(ctx.spine_id, w_tot * om * om * om);
                        *accum.entry(ctx.spine1_id).or_insert(0.0) += w_tot * 3.0 * u * om * om;
                        *accum.entry(ctx.spine2_id).or_insert(0.0) += w_tot * 3.0 * u * u * om;
                        accum.insert(ctx.spine4_id, w_tot * u * u * u);
                    }
                }
            }
        } else if ctx.spine_id >= 0 && ctx.spine1_id >= 0 && ctx.spine2_id >= 0 {
            let w_s = accum.get(&ctx.spine_id).copied().unwrap_or(0.0);
            let w_s2 = accum.get(&ctx.spine2_id).copied().unwrap_or(0.0);
            let w_tot = w_s + w_s2;
            let w_pelvis = accum.get(&ctx.pelvis_id).copied().unwrap_or(0.0);
            if w_tot > 1e-4
                && (w_tot + w_pelvis) >= 0.35
                && v_pos.z >= ctx.pelvis_z - 1.0
                && v_pos.z <= ctx.spine2_z + 1.5
            {
                let both_weighted = w_s > 1e-3 && w_s2 > 1e-3;
                let inside_span = v_pos.z > ctx.spine_z + 0.25
                    && v_pos.z < ctx.spine2_z - 0.25
                    && w_tot >= 0.45;
                if both_weighted || inside_span {
                    let u_w = w_s2 / w_tot;
                    let u_z = ((v_pos.z - ctx.spine_z)
                        / (ctx.spine2_z - ctx.spine_z).max(1.0))
                    .clamp(0.0, 1.0);
                    let mut u = if both_weighted {
                        0.65 * u_w + 0.35 * u_z
                    } else {
                        u_z
                    };
                    if v_pos.z > ctx.spine_z + 0.25 && v_pos.z < ctx.spine2_z - 0.25 {
                        u = u.clamp(0.04, 0.96);
                    }
                    let om = 1.0 - u;
                    accum.insert(ctx.spine_id, w_tot * om * om);
                    *accum.entry(ctx.spine1_id).or_insert(0.0) += w_tot * 2.0 * u * om;
                    accum.insert(ctx.spine2_id, w_tot * u * u);
                }
            }
        }
    }

    // 2. Forearm -> Ulna twist transfer
    if non_core_weight <= 1e-3 {
        if !ctx.has_real_left_forearm_constraint {
            apply_forearm_to_ulna_transfer(
                v_pos,
                accum,
                proportion_skeleton,
                ctx.left_forearm_id,
                ctx.left_ulna_id,
                ctx.left_hand_id,
                ctx.left_ulna_twist_ratio,
            );
        }
        if !ctx.has_real_right_forearm_constraint {
            apply_forearm_to_ulna_transfer(
                v_pos,
                accum,
                proportion_skeleton,
                ctx.right_forearm_id,
                ctx.right_ulna_id,
                ctx.right_hand_id,
                ctx.right_ulna_twist_ratio,
            );
        }
    }

    // 3. Gentle thigh sharing ONLY for boneless dead skirts bound strictly to core Pelvis/Spine
    if non_core_weight <= 1e-4
        && ctx.skirt_thigh_blend
        && ctx.left_thigh_id >= 0
        && ctx.right_thigh_id >= 0
        && ctx.pelvis_id >= 0
        && (ctx.pelvis_id as usize) < proportion_skeleton.len()
    {
        let pelvis_pos = proportion_skeleton[ctx.pelvis_id as usize].world_position();
        let pelvis_z = pelvis_pos.z;
        if v_pos.z < pelvis_z - 0.35 && v_pos.z > pelvis_z - 20.0 {
            let l_thigh_pos = proportion_skeleton[ctx.left_thigh_id as usize].world_position();
            let r_thigh_pos = proportion_skeleton[ctx.right_thigh_id as usize].world_position();
            let l_calf_pos = (ctx.left_calf_id >= 0)
                .then(|| proportion_skeleton[ctx.left_calf_id as usize].world_position());
            let r_calf_pos = (ctx.right_calf_id >= 0)
                .then(|| proportion_skeleton[ctx.right_calf_id as usize].world_position());
            let l_axis = compute_thigh_center_at_z(l_thigh_pos, l_calf_pos, v_pos.z);
            let r_axis = compute_thigh_center_at_z(r_thigh_pos, r_calf_pos, v_pos.z);

            let r_left = (v_pos.x - l_axis.x).hypot(v_pos.y - l_axis.y);
            let r_right = (v_pos.x - r_axis.x).hypot(v_pos.y - r_axis.y);
            let r_thigh = r_left.min(r_right);

            let mut total_w = 0.0f32;
            let mut pelvis_or_spine_w = 0.0f32;
            let mut leg_w = 0.0f32;
            for (&b_id, &bw) in accum.iter() {
                if bw <= 1e-6 {
                    continue;
                }
                total_w += bw;
                if b_id == ctx.pelvis_id || b_id == ctx.spine_id {
                    pelvis_or_spine_w += bw;
                }
                if b_id == ctx.left_thigh_id
                    || b_id == ctx.right_thigh_id
                    || b_id == ctx.left_calf_id
                    || b_id == ctx.right_calf_id
                {
                    leg_w += bw;
                }
            }

            let thigh_z = 0.5 * (l_thigh_pos.z + r_thigh_pos.z);
            if total_w > 1e-4
                && r_thigh < 6.5
                && v_pos.z < thigh_z - 1.2
                && v_pos.z >= pelvis_z - 18.0
                && (pelvis_or_spine_w / total_w) >= 0.70
                && (leg_w / total_w) < 0.25
            {
                let depth_t = smoothstep(1.2, 5.0, thigh_z - v_pos.z);
                if depth_t > 1e-4 {
                    let frac = ((r_thigh - 2.6) / 3.4).clamp(0.0, 1.0);
                    let gentle_follow = 0.50 + (0.32 - 0.50) * frac;
                    let thigh_weight = (depth_t * gentle_follow).clamp(0.0, 0.55);

                    let w_l = smoothstep(-1.6, 1.6, v_pos.x);
                    let w_r = 1.0 - w_l;

                    let scale = (1.0 - thigh_weight) / total_w;
                    for val in accum.values_mut() {
                        *val *= scale;
                    }
                    if w_l > 1e-5 {
                        *accum.entry(ctx.left_thigh_id).or_insert(0.0) += thigh_weight * w_l;
                    }
                    if w_r > 1e-5 {
                        *accum.entry(ctx.right_thigh_id).or_insert(0.0) += thigh_weight * w_r;
                    }
                }
            }
        }
    }

    // 4. Midline hem cap cross-leg weight damper
    if non_core_weight <= 1e-4
        && ctx.left_thigh_id >= 0
        && ctx.right_thigh_id >= 0
        && ctx.pelvis_id >= 0
        && (ctx.pelvis_id as usize) < proportion_skeleton.len()
    {
        let l_thigh_pos = proportion_skeleton[ctx.left_thigh_id as usize].world_position();
        let r_thigh_pos = proportion_skeleton[ctx.right_thigh_id as usize].world_position();
        let thigh_z = 0.5 * (l_thigh_pos.z + r_thigh_pos.z);
        let thigh_half_span = (0.5 * (l_thigh_pos.x - r_thigh_pos.x).abs()).max(1.8);
        let abs_x = v_pos.x.abs();

        if v_pos.z < thigh_z - 1.5
            && v_pos.z >= proportion_skeleton[ctx.pelvis_id as usize].world_position().z - 18.0
            && abs_x < thigh_half_span * 1.15
            && v_nrm.z < -0.62
        {
            let w_l = accum.get(&ctx.left_thigh_id).copied().unwrap_or(0.0);
            let w_r = accum.get(&ctx.right_thigh_id).copied().unwrap_or(0.0);
            let leg_sum = w_l + w_r;
            if leg_sum > 0.30 {
                let center_t = 1.0 - smoothstep(thigh_half_span * 0.20, thigh_half_span * 1.15, abs_x);
                let damp_factor = (center_t * 0.85).max(0.72);
                let to_pelvis = leg_sum * damp_factor;
                let remain_leg = leg_sum - to_pelvis;

                let sym_l = smoothstep(-thigh_half_span * 1.1, thigh_half_span * 1.1, v_pos.x);
                let sym_r = 1.0 - sym_l;
                let orig_l_frac = w_l / leg_sum;
                let orig_r_frac = w_r / leg_sum;
                let sym_blend = center_t.max(0.65);
                let final_l_frac = orig_l_frac + (sym_l - orig_l_frac) * sym_blend;
                let final_r_frac = orig_r_frac + (sym_r - orig_r_frac) * sym_blend;

                accum.insert(ctx.left_thigh_id, remain_leg * final_l_frac);
                accum.insert(ctx.right_thigh_id, remain_leg * final_r_frac);
                *accum.entry(ctx.pelvis_id).or_insert(0.0) += to_pelvis;
            }
        }
    }
}

/// Transfers distal forearm skin weight smoothly onto `ValveBiped.Bip01_{L,R}_Ulna` to avoid
/// wrist twist collapse during 3rd-person animations.
pub fn apply_forearm_to_ulna_transfer(
    v_pos: Vec3,
    accum: &mut HashMap<i32, f32>,
    proportion_skeleton: &[SmdBone],
    forearm_id: i32,
    ulna_id: i32,
    hand_id: i32,
    twist_ratio: f32,
) {
    if forearm_id < 0 || ulna_id < 0 || hand_id < 0 {
        return;
    }
    if accum.get(&ulna_id).copied().unwrap_or(0.0) > 1e-4 {
        return;
    }
    let Some(&w_forearm) = accum.get(&forearm_id) else {
        return;
    };
    if w_forearm <= 1e-4 {
        return;
    }

    let forearm_pos = proportion_skeleton[forearm_id as usize].world_position();
    let hand_pos = proportion_skeleton[hand_id as usize].world_position();
    let seg = hand_pos - forearm_pos;
    let seg_len_sq = seg.length_squared();
    if seg_len_sq <= 1e-4 {
        return;
    }

    let axial_t = ((v_pos - forearm_pos).dot(seg) / seg_len_sq).clamp(0.0, 1.0);
    let transfer = w_forearm * smoothstep(0.25, 0.88, axial_t) * twist_ratio.clamp(0.1, 0.95);
    if transfer > 1e-5 {
        accum.insert(forearm_id, w_forearm - transfer);
        *accum.entry(ulna_id).or_insert(0.0) += transfer;
    }
}

fn compute_thigh_center_at_z(thigh_pos: Vec3, calf_pos: Option<Vec3>, z: f32) -> Vec3 {
    let Some(cp) = calf_pos else {
        return Vec3::new(thigh_pos.x, thigh_pos.y, z);
    };
    let dz = thigh_pos.z - cp.z;
    if dz.abs() <= 1e-3 {
        return Vec3::new(thigh_pos.x, thigh_pos.y, z);
    }
    let t = ((thigh_pos.z - z) / dz).clamp(0.0, 1.0);
    thigh_pos.lerp(cp, t)
}

/// Prunes an arbitrary per-bone weight map to at most 3 links (`<= 3` per vertex for Source Engine
/// SMD / StudioMDL) and renormalizes active weights strictly to `1.0`.
pub fn create_top3_normalized_vertex(
    pos: Vec3,
    nrm: Vec3,
    uv: glam::Vec2,
    weights: &HashMap<i32, f32>,
    fallback_bone: i32,
) -> RetargetedVertex {
    let mut b0 = fallback_bone;
    let mut b1 = 0i32;
    let mut b2 = 0i32;
    let mut w0 = 0.0f32;
    let mut w1 = 0.0f32;
    let mut w2 = 0.0f32;

    // Sort by bone id on ties so selection is deterministic across hash seeds
    let mut entries: Vec<(i32, f32)> = weights
        .iter()
        .filter(|(_, &w)| w > 1e-6 && w.is_finite())
        .map(|(&b, &w)| (b, w))
        .collect();
    entries.sort_by(|a, b| {
        b.1.partial_cmp(&a.1)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then_with(|| a.0.cmp(&b.0))
    });

    for (b, w) in entries.into_iter().take(3) {
        if w > w0 {
            b2 = b1;
            w2 = w1;
            b1 = b0;
            w1 = w0;
            b0 = b;
            w0 = w;
        } else if w > w1 {
            b2 = b1;
            w2 = w1;
            b1 = b;
            w1 = w;
        } else if w > w2 {
            b2 = b;
            w2 = w;
        }
    }

    let sum = w0 + w1 + w2;
    if sum <= 1e-6 {
        return RetargetedVertex {
            position: pos,
            normal: nrm,
            uv,
            bone0: fallback_bone,
            bone1: 0,
            bone2: 0,
            weight0: 1.0,
            weight1: 0.0,
            weight2: 0.0,
            link_count: 1,
        };
    }

    w0 /= sum;
    w1 /= sum;
    w2 /= sum;

    let mut links = 1;
    if w1 > 1e-5 {
        links = 2;
    }
    if w2 > 1e-5 {
        links = 3;
    }

    if links == 1 {
        w0 = 1.0;
        w1 = 0.0;
        w2 = 0.0;
    } else if links == 2 {
        let s2 = w0 + w1;
        w0 /= s2;
        w1 = 1.0 - w0;
        w2 = 0.0;
    } else {
        let s3 = w0 + w1 + w2;
        w0 /= s3;
        w1 /= s3;
        w2 = (1.0 - w0 - w1).max(0.0);
    }

    RetargetedVertex {
        position: pos,
        normal: nrm,
        uv,
        bone0: b0,
        bone1: b1,
        bone2: b2,
        weight0: w0,
        weight1: w1,
        weight2: w2,
        link_count: links,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::embedded::SurvivorCatalog;
    use crate::models::SurvivorId;
    use glam::Vec2;

    #[test]
    fn clean_core_reference_skeleton_preserves_full_official_bones_and_hierarchy() {
        for survivor in SurvivorId::ALL {
            let full = SurvivorCatalog::load_reference_skeleton(survivor);
            let core = build_clean_core_reference_skeleton(&full);
            let expected_count = match survivor {
                SurvivorId::Zoey => 72,
                SurvivorId::Rochelle => 77,
                SurvivorId::Coach => 79,
                SurvivorId::Nick
                | SurvivorId::Ellis
                | SurvivorId::Bill
                | SurvivorId::Francis
                | SurvivorId::Louis => 71,
            };
            assert_eq!(
                core.len(),
                expected_count,
                "{survivor:?} must preserve exact official bone count"
            );
            assert_eq!(
                core.len(),
                full.len(),
                "{survivor:?} must preserve 100% of official reference bones without loss"
            );

            let full_by_id: HashMap<i32, &SmdBone> = full.iter().map(|b| (b.id, b)).collect();
            let core_by_id: HashMap<i32, &SmdBone> = core.iter().map(|b| (b.id, b)).collect();
            let core_by_name: HashMap<String, &SmdBone> = core
                .iter()
                .map(|b| (b.name.to_ascii_lowercase(), b))
                .collect();

            for orig in &full {
                let key = orig.name.to_ascii_lowercase();
                let preserved = core_by_name
                    .get(&key)
                    .unwrap_or_else(|| panic!("{survivor:?} lost official bone {}", orig.name));
                let orig_parent_name = if orig.parent_id >= 0 {
                    full_by_id.get(&orig.parent_id).map(|p| p.name.as_str())
                } else {
                    None
                };
                let preserved_parent_name = if preserved.parent_id >= 0 {
                    core_by_id.get(&preserved.parent_id).map(|p| p.name.as_str())
                } else {
                    None
                };
                assert_eq!(
                    preserved_parent_name, orig_parent_name,
                    "{survivor:?} parent mismatch for bone {}",
                    orig.name
                );
            }

            for required in [
                "valvebiped.bip01_pelvis",
                "valvebiped.bip01_head1",
                "valvebiped.bip01_l_ulna",
                "valvebiped.bip01_r_ulna",
                "valvebiped.weapon_bone",
                "valvebiped.weapon_bone_clip",
                "valvebiped.l_weapon_bone",
            ] {
                assert!(
                    core_by_name.contains_key(required),
                    "{survivor:?} missing required core bone {required}"
                );
            }
        }
    }

    #[test]
    fn top3_weight_pruning_enforces_max_3_links_and_unit_sum() {
        let mut weights = HashMap::new();
        weights.insert(1, 0.15);
        weights.insert(5, 0.40);
        weights.insert(9, 0.25);
        weights.insert(12, 0.12);
        weights.insert(20, 0.08);

        let v = create_top3_normalized_vertex(Vec3::ZERO, Vec3::Z, Vec2::ZERO, &weights, 0);
        assert_eq!(v.link_count, 3);
        assert_eq!(v.bone0, 5);
        assert_eq!(v.bone1, 9);
        assert_eq!(v.bone2, 1);
        let sum = v.weight0 + v.weight1 + v.weight2;
        assert!((sum - 1.0).abs() < 1e-6, "sum must be 1.0, got {sum}");
        assert!((v.weight0 - 0.50).abs() < 1e-5); // 0.40 / (0.40 + 0.25 + 0.15)
        assert!((v.weight1 - 0.3125).abs() < 1e-5);
        assert!((v.weight2 - 0.1875).abs() < 1e-5);

        // Empty weights must fall back to fallback_bone with weight 1.0
        let empty = HashMap::new();
        let vf = create_top3_normalized_vertex(Vec3::ZERO, Vec3::Z, Vec2::ZERO, &empty, 7);
        assert_eq!(vf.link_count, 1);
        assert_eq!(vf.bone0, 7);
        assert_eq!(vf.weight0, 1.0);
    }

    #[test]
    fn skeleton_collapses_over_budget_aux_bones_to_nearest_ancestor_protecting_physbones() {
        let full = SurvivorCatalog::load_reference_skeleton(SurvivorId::Zoey);
        let ref_skel = build_clean_core_reference_skeleton(&full);

        let mut scene = AvatarScene::default();
        let mut src_pos = Vec::new();
        let mut src_weights = Vec::new();

        // Core Hips (0), Spine (1), Chest (2), Head (3)
        let core_specs = [
            (0, -1, "Hips", HumanoidBone::Hips, Vec3::new(0.0, 0.0, 36.0)),
            (1, 0, "Spine", HumanoidBone::Spine, Vec3::new(0.0, 0.0, 42.0)),
            (2, 1, "Chest", HumanoidBone::Chest, Vec3::new(0.0, 0.0, 50.0)),
            (3, 2, "Head", HumanoidBone::Head, Vec3::new(0.0, 0.0, 62.0)),
        ];
        for (idx, p, name, role, pos) in core_specs {
            scene.bones.push(AvatarBone {
                index: idx,
                parent_index: p,
                name: name.into(),
                humanoid_role: role,
                ..Default::default()
            });
            src_pos.push(pos);
            src_weights.push(50.0);
        }

        // Add 2 facial detail bones under Head (tier 0: should be dropped first!)
        for k in 0..2 {
            let idx = scene.bones.len() as i32;
            scene.bones.push(AvatarBone {
                index: idx,
                parent_index: 3,
                name: format!("CheekDetail_{k}"),
                humanoid_role: HumanoidBone::None,
                is_spring_bone: false,
                ..Default::default()
            });
            src_pos.push(Vec3::new(1.0, -2.0, 63.0 + k as f32 * 0.2));
            src_weights.push(10.0);
        }

        // Add 2 PhysBone hair bones under Head (protected tier 6/7!)
        let mut active_phys = HashSet::new();
        for k in 0..2 {
            let idx = scene.bones.len() as i32;
            let parent = if k == 0 { 3 } else { idx - 1 };
            scene.bones.push(AvatarBone {
                index: idx,
                parent_index: parent,
                name: format!("HairTail_{k}"),
                humanoid_role: HumanoidBone::None,
                is_spring_bone: true,
                ..Default::default()
            });
            src_pos.push(Vec3::new(0.0, 3.0 + k as f32 * 2.0, 60.0 - k as f32 * 4.0));
            src_weights.push(5.0);
            active_phys.insert(idx as usize);
        }

        // Allow only 2 auxiliary bones beyond core ref_skel
        let budget = ref_skel.len() + 2;
        let opts = RetargetOptions::default();
        let res = build_core_proportion_skeleton_and_collapse(
            &scene,
            &ref_skel,
            &src_pos,
            &src_weights,
            budget,
            &opts,
            Some(&active_phys),
        );

        assert_eq!(res.skeleton.len(), budget);
        assert_eq!(res.collapsed_count, 2);

        let head_final_id = res.src_to_final_bone[3];
        // Both dropped CheekDetail bones (4, 5) must collapse cleanly into Head's final bone id
        assert_eq!(res.src_to_final_bone[4], head_final_id);
        assert_eq!(res.src_to_final_bone[5], head_final_id);

        // Both active PhysBone hair bones (6, 7) must survive as dedicated auxiliary bones >= ref_skel.len()
        assert!(res.src_to_final_bone[6] >= ref_skel.len() as i32);
        assert!(res.src_to_final_bone[7] >= ref_skel.len() as i32);
        assert_eq!(
            res.skeleton[res.src_to_final_bone[7] as usize].parent_id,
            res.src_to_final_bone[6]
        );
    }

    #[test]
    fn spine_bernstein_and_forearm_ulna_post_processing_conserve_weight_sum() {
        let full = SurvivorCatalog::load_reference_skeleton(SurvivorId::Zoey);
        let core = build_clean_core_reference_skeleton(&full);
        let scene = AvatarScene::default();
        let src_to_final = Vec::new();
        let ctx = build_weight_post_process_context(&scene, &core, &src_to_final, core.len(), false, 1.0);

        // Spine Bernstein subdivision without UpperChest (cubic across Spine, Spine1, Spine2, Spine4)
        let mid_z = 0.5 * (ctx.spine_z + ctx.spine4_z);
        let mut accum = HashMap::new();
        accum.insert(ctx.spine_id, 0.5);
        accum.insert(ctx.spine4_id, 0.5);
        apply_vertex_weight_post_processing(Vec3::new(0.0, 0.0, mid_z), Vec3::Y, &mut accum, &core, &ctx);

        let total: f32 = accum.values().sum();
        assert!((total - 1.0).abs() < 1e-5, "spine Bernstein must conserve weight: {total}");
        assert!(accum.get(&ctx.spine1_id).copied().unwrap_or(0.0) > 0.2);
        assert!(accum.get(&ctx.spine2_id).copied().unwrap_or(0.0) > 0.2);

        // Forearm -> Ulna twist transfer near wrist (t ~ 0.8)
        let fa_pos = core[ctx.left_forearm_id as usize].world_position();
        let ha_pos = core[ctx.left_hand_id as usize].world_position();
        let wrist_near = fa_pos.lerp(ha_pos, 0.8);
        let mut arm_accum = HashMap::new();
        arm_accum.insert(ctx.left_forearm_id, 1.0);
        apply_vertex_weight_post_processing(wrist_near, Vec3::Z, &mut arm_accum, &core, &ctx);
        let arm_total: f32 = arm_accum.values().sum();
        assert!((arm_total - 1.0).abs() < 1e-5);
        assert!(
            arm_accum.get(&ctx.left_ulna_id).copied().unwrap_or(0.0) > 0.25,
            "distal forearm vertex should transfer twist weight to Ulna"
        );
    }
}
