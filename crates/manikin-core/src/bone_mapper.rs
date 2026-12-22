//! Non-destructive fallback auto-mapper for missing [`AvatarBone::humanoid_role`] entries
//! across major VRChat Booth bases (Plum, Chocolat, Kikyo, Shinano, Manuka), VRoid Studio
//! (`J_Bip_*`), Mixamo/Blender rigs, MMD PMX Japanese skeletons, and common Chinese rig names.
//!
//! Existing authoritative Unity Animator Humanoid mappings are never overwritten.
//! Asset-internal matching lexicons are intentionally kept independent of `manikin-i18n`.

use crate::models::{AvatarScene, HumanoidBone};
use std::collections::{HashMap, HashSet};

const DISALLOWED_TOKENS: &[&str] = &[
    "twist",
    "roll",
    "bend",
    "helper",
    "sec",
    "sode",
    "sleeve",
    "skirt",
    "hair",
    "ribbon",
    "ear",
    "ears",
    "tail",
    "breast",
    "boob",
    "bust",
    "collider",
    "physbone",
    "dynamic",
    "spring",
    "ik",
    "target",
    "pole",
    "end",
    "tip",
    "nub",
    "ex",
    "dummy",
    "proxy",
    "constraint",
    "cancel",
    "wing",
    "cape",
    "collar",
    "tie",
    "scarf",
    "ahoge",
    "bang",
    "bangs",
];

const DISALLOWED_CJK_SUBSTRINGS: &[&str] = &[
    "捩",
    "補助",
    "辅助",
    "先",
    "ダミー",
    "ＩＫ",
    "ＥＸ",
    "髪",
    "头发",
    "スカート",
    "裙",
    "胸",
    "耳",
    "尻尾",
    "尾巴",
    "袖",
    "リボン",
    "丝带",
    "蝴蝶结",
];

const REQUIRED_HUMANOID_BONES: &[HumanoidBone] = &[
    HumanoidBone::Hips,
    HumanoidBone::Spine,
    HumanoidBone::Chest,
    HumanoidBone::Neck,
    HumanoidBone::Head,
    HumanoidBone::LeftUpperLeg,
    HumanoidBone::LeftLowerLeg,
    HumanoidBone::LeftFoot,
    HumanoidBone::RightUpperLeg,
    HumanoidBone::RightLowerLeg,
    HumanoidBone::RightFoot,
    HumanoidBone::LeftUpperArm,
    HumanoidBone::LeftLowerArm,
    HumanoidBone::LeftHand,
    HumanoidBone::RightUpperArm,
    HumanoidBone::RightLowerArm,
    HumanoidBone::RightHand,
];

const SYMMETRIC_PAIRS: &[(HumanoidBone, HumanoidBone)] = &[
    (HumanoidBone::LeftEye, HumanoidBone::RightEye),
    (HumanoidBone::LeftShoulder, HumanoidBone::RightShoulder),
    (HumanoidBone::LeftUpperArm, HumanoidBone::RightUpperArm),
    (HumanoidBone::LeftLowerArm, HumanoidBone::RightLowerArm),
    (HumanoidBone::LeftHand, HumanoidBone::RightHand),
    (HumanoidBone::LeftUpperLeg, HumanoidBone::RightUpperLeg),
    (HumanoidBone::LeftLowerLeg, HumanoidBone::RightLowerLeg),
    (HumanoidBone::LeftFoot, HumanoidBone::RightFoot),
    (HumanoidBone::LeftToes, HumanoidBone::RightToes),
    (
        HumanoidBone::LeftThumbProximal,
        HumanoidBone::RightThumbProximal,
    ),
    (
        HumanoidBone::LeftThumbIntermediate,
        HumanoidBone::RightThumbIntermediate,
    ),
    (
        HumanoidBone::LeftThumbDistal,
        HumanoidBone::RightThumbDistal,
    ),
    (
        HumanoidBone::LeftIndexProximal,
        HumanoidBone::RightIndexProximal,
    ),
    (
        HumanoidBone::LeftIndexIntermediate,
        HumanoidBone::RightIndexIntermediate,
    ),
    (
        HumanoidBone::LeftIndexDistal,
        HumanoidBone::RightIndexDistal,
    ),
    (
        HumanoidBone::LeftMiddleProximal,
        HumanoidBone::RightMiddleProximal,
    ),
    (
        HumanoidBone::LeftMiddleIntermediate,
        HumanoidBone::RightMiddleIntermediate,
    ),
    (
        HumanoidBone::LeftMiddleDistal,
        HumanoidBone::RightMiddleDistal,
    ),
    (
        HumanoidBone::LeftRingProximal,
        HumanoidBone::RightRingProximal,
    ),
    (
        HumanoidBone::LeftRingIntermediate,
        HumanoidBone::RightRingIntermediate,
    ),
    (HumanoidBone::LeftRingDistal, HumanoidBone::RightRingDistal),
    (
        HumanoidBone::LeftLittleProximal,
        HumanoidBone::RightLittleProximal,
    ),
    (
        HumanoidBone::LeftLittleIntermediate,
        HumanoidBone::RightLittleIntermediate,
    ),
    (
        HumanoidBone::LeftLittleDistal,
        HumanoidBone::RightLittleDistal,
    ),
];

const FINGER_CHAINS: &[(HumanoidBone, HumanoidBone, HumanoidBone)] = &[
    (
        HumanoidBone::LeftThumbProximal,
        HumanoidBone::LeftThumbIntermediate,
        HumanoidBone::LeftThumbDistal,
    ),
    (
        HumanoidBone::LeftIndexProximal,
        HumanoidBone::LeftIndexIntermediate,
        HumanoidBone::LeftIndexDistal,
    ),
    (
        HumanoidBone::LeftMiddleProximal,
        HumanoidBone::LeftMiddleIntermediate,
        HumanoidBone::LeftMiddleDistal,
    ),
    (
        HumanoidBone::LeftRingProximal,
        HumanoidBone::LeftRingIntermediate,
        HumanoidBone::LeftRingDistal,
    ),
    (
        HumanoidBone::LeftLittleProximal,
        HumanoidBone::LeftLittleIntermediate,
        HumanoidBone::LeftLittleDistal,
    ),
    (
        HumanoidBone::RightThumbProximal,
        HumanoidBone::RightThumbIntermediate,
        HumanoidBone::RightThumbDistal,
    ),
    (
        HumanoidBone::RightIndexProximal,
        HumanoidBone::RightIndexIntermediate,
        HumanoidBone::RightIndexDistal,
    ),
    (
        HumanoidBone::RightMiddleProximal,
        HumanoidBone::RightMiddleIntermediate,
        HumanoidBone::RightMiddleDistal,
    ),
    (
        HumanoidBone::RightRingProximal,
        HumanoidBone::RightRingIntermediate,
        HumanoidBone::RightRingDistal,
    ),
    (
        HumanoidBone::RightLittleProximal,
        HumanoidBone::RightLittleIntermediate,
        HumanoidBone::RightLittleDistal,
    ),
];

/// Summary of humanoid skeleton mapping completeness, symmetry, finger chains, and confidence.
#[derive(Debug, Clone, PartialEq)]
pub struct BoneMappingReport {
    pub mapped_count: usize,
    pub required_mapped_count: usize,
    pub required_total: usize,
    pub complete_finger_chains: usize,
    pub symmetry_score: f32,
    pub confidence_score: f32,
    pub missing_required: Vec<HumanoidBone>,
    pub asymmetric_pairs: Vec<(HumanoidBone, HumanoidBone)>,
}

/// Namespace-style wrapper matching the original C# `HumanoidBoneAutoMapper` class name.
pub struct HumanoidBoneAutoMapper;

impl HumanoidBoneAutoMapper {
    /// Populates missing `AvatarBone::humanoid_role` values on `scene` without overwriting
    /// any role already assigned by Unity's Humanoid Animator.
    /// Returns the number of newly mapped bones.
    pub fn fill_missing_humanoid_roles(scene: &mut AvatarScene) -> usize {
        if scene.bones.is_empty() {
            return 0;
        }

        let mut assigned_roles: HashSet<HumanoidBone> = HashSet::new();
        let mut role_to_bone_id: HashMap<HumanoidBone, i32> = HashMap::new();
        let mut bone_id_to_idx: HashMap<i32, usize> = HashMap::with_capacity(scene.bones.len());
        for (idx, bone) in scene.bones.iter().enumerate() {
            bone_id_to_idx.insert(bone.index, idx);
            if bone.humanoid_role != HumanoidBone::None {
                assigned_roles.insert(bone.humanoid_role);
                role_to_bone_id
                    .entry(bone.humanoid_role)
                    .or_insert(bone.index);
            }
        }

        // Fast-path: all 54 standard humanoid roles are already mapped
        if assigned_roles.len() >= 52 {
            return 0;
        }

        let mut mapped_count = 0usize;

        // Pass 1: Hierarchy-aware deterministic name matching (MMD Japanese, Chinese, VRoid J_Bip_*,
        // Booth/Unity/Blender English). Group unmapped candidates by inferred role and assign in
        // top-down anatomical depth order so secondary prop/accessory/companion armatures (e.g. a
        // held wand or plushie under Hand.R or scene root) can never hijack missing main-body roles.
        let mut candidates_by_role: HashMap<HumanoidBone, Vec<usize>> = HashMap::new();
        for (idx, bone) in scene.bones.iter().enumerate() {
            if bone.humanoid_role != HumanoidBone::None {
                continue;
            }
            let candidate = Self::try_infer_role_from_name(&bone.name);
            if candidate != HumanoidBone::None && !assigned_roles.contains(&candidate) {
                candidates_by_role.entry(candidate).or_default().push(idx);
            }
        }

        let mut roles_to_fill: Vec<HumanoidBone> = candidates_by_role.keys().copied().collect();
        roles_to_fill.sort_by_key(|&role| (anatomical_depth(role), role as u8));

        for role in roles_to_fill {
            if assigned_roles.contains(&role) {
                continue;
            }
            let Some(candidates) = candidates_by_role.get(&role) else {
                continue;
            };

            let mut valid_ancestors: HashSet<HumanoidBone> = HashSet::new();
            let mut nearest_mapped_ancestor: Option<(HumanoidBone, i32)> = None;
            let mut cur_anc = anatomical_parent_role(role);
            while let Some(anc_role) = cur_anc {
                valid_ancestors.insert(anc_role);
                if nearest_mapped_ancestor.is_none() {
                    if let Some(&anc_id) = role_to_bone_id.get(&anc_role) {
                        nearest_mapped_ancestor = Some((anc_role, anc_id));
                    }
                }
                cur_anc = anatomical_parent_role(anc_role);
            }

            let mut best: Option<(bool, usize, usize)> = None;
            for &cand_idx in candidates {
                if scene.bones[cand_idx].humanoid_role != HumanoidBone::None {
                    continue;
                }

                // Walk up parent_index to verify zero cross-branch humanoid pollution and
                // measure hop distance to the nearest mapped anatomical ancestor.
                let mut crossed_foreign_humanoid = false;
                let mut steps_to_expected: Option<usize> = None;
                let mut cur_parent_id = scene.bones[cand_idx].parent_index;
                let mut hops = 0usize;
                while cur_parent_id >= 0 && hops < 256 {
                    hops += 1;
                    let Some(&p_idx) = bone_id_to_idx.get(&cur_parent_id) else {
                        break;
                    };
                    let p_bone = &scene.bones[p_idx];
                    if let Some((_, expected_id)) = nearest_mapped_ancestor {
                        if p_bone.index == expected_id && steps_to_expected.is_none() {
                            steps_to_expected = Some(hops);
                        }
                    }
                    if p_bone.humanoid_role != HumanoidBone::None
                        && !valid_ancestors.contains(&p_bone.humanoid_role)
                    {
                        crossed_foreign_humanoid = true;
                        break;
                    }
                    cur_parent_id = p_bone.parent_index;
                }

                if crossed_foreign_humanoid {
                    continue;
                }

                // Hard containment: whenever a specific non-Hips anatomical ancestor (e.g.
                // LeftFoot for LeftToes, LeftHand for fingers, Head for eyes/jaw) is already
                // mapped, only strict descendants of that ancestor are eligible.
                if let Some((anc_role, _)) = nearest_mapped_ancestor {
                    if anc_role != HumanoidBone::Hips && steps_to_expected.is_none() {
                        continue;
                    }
                }

                let rank = (
                    steps_to_expected.is_none(),
                    steps_to_expected.unwrap_or(usize::MAX),
                    cand_idx,
                );
                if best.is_none_or(|b| rank < b) {
                    best = Some(rank);
                }
            }

            if let Some((_, _, best_idx)) = best {
                scene.bones[best_idx].humanoid_role = role;
                assigned_roles.insert(role);
                role_to_bone_id.insert(role, scene.bones[best_idx].index);
                mapped_count += 1;
            }
        }

        // Pass 2: Hierarchy-assisted finger phalanx completion (if proximal is mapped and its
        // child/grandchild are unmapped non-disallowed bones in a linear chain).
        mapped_count += Self::fill_finger_chains_from_hierarchy(scene, &mut assigned_roles);

        mapped_count
    }

    /// Evaluates mapping completeness, left/right symmetry, finger chains, and overall confidence.
    pub fn analyze_mapping(scene: &AvatarScene) -> BoneMappingReport {
        let mut present: HashSet<HumanoidBone> = HashSet::new();
        for bone in &scene.bones {
            if bone.humanoid_role != HumanoidBone::None {
                present.insert(bone.humanoid_role);
            }
        }

        let mut missing_required = Vec::new();
        for &req in REQUIRED_HUMANOID_BONES {
            if !present.contains(&req) {
                missing_required.push(req);
            }
        }
        let required_total = REQUIRED_HUMANOID_BONES.len();
        let required_mapped_count = required_total - missing_required.len();

        let mut paired_checked = 0usize;
        let mut paired_balanced = 0usize;
        let mut asymmetric_pairs = Vec::new();
        for &(left, right) in SYMMETRIC_PAIRS {
            let has_l = present.contains(&left);
            let has_r = present.contains(&right);
            if has_l || has_r {
                paired_checked += 1;
                if has_l && has_r {
                    paired_balanced += 1;
                } else {
                    asymmetric_pairs.push((left, right));
                }
            }
        }

        let symmetry_score = if paired_checked == 0 {
            1.0
        } else {
            paired_balanced as f32 / paired_checked as f32
        };

        let complete_finger_chains = FINGER_CHAINS
            .iter()
            .filter(|&&(p, i, d)| present.contains(&p) && present.contains(&i) && present.contains(&d))
            .count();

        let required_ratio = required_mapped_count as f32 / required_total as f32;
        let finger_ratio = complete_finger_chains as f32 / FINGER_CHAINS.len() as f32;
        let confidence_score =
            (0.65 * required_ratio + 0.20 * symmetry_score + 0.15 * finger_ratio).clamp(0.0, 1.0);

        BoneMappingReport {
            mapped_count: present.len(),
            required_mapped_count,
            required_total,
            complete_finger_chains,
            symmetry_score,
            confidence_score,
            missing_required,
            asymmetric_pairs,
        }
    }

    /// Attempts to infer a [`HumanoidBone`] role from a single bone name.
    /// Returns [`HumanoidBone::None`] for secondary/twist/helper/unknown bones.
    pub fn try_infer_role_from_name(raw_name: &str) -> HumanoidBone {
        let trimmed = raw_name.trim();
        if trimmed.is_empty() {
            return HumanoidBone::None;
        }

        // 1. MMD PMX Japanese & common Chinese bone names (normalize full-width digits)
        let cjk_role = try_infer_cjk_role(trimmed);
        if cjk_role != HumanoidBone::None {
            return cjk_role;
        }

        let lower_trimmed = trimmed.to_lowercase();
        for &bad in DISALLOWED_CJK_SUBSTRINGS {
            if lower_trimmed.contains(bad) {
                return HumanoidBone::None;
            }
        }

        // Strip common rig prefixes (Mixamo, VRoid, Unity Armature)
        let mut clean = trimmed;
        if let Some(rest) = strip_prefix_ignore_ascii_case(clean, "mixamorig:") {
            clean = rest;
        } else if let Some(rest) = strip_prefix_ignore_ascii_case(clean, "mixamorig") {
            if let Some(first) = rest.chars().next() {
                if !first.is_alphabetic() {
                    clean = rest.trim_start_matches(['_', '-', ':', '.']);
                }
            }
        }

        // VRoid eye bones (`J_Adj_L_FaceEye` / `J_Adj_R_FaceEye`)
        if clean.eq_ignore_ascii_case("J_Adj_L_FaceEye") {
            return HumanoidBone::LeftEye;
        }
        if clean.eq_ignore_ascii_case("J_Adj_R_FaceEye") {
            return HumanoidBone::RightEye;
        }

        // Reject VRoid J_Sec_* / J_Opt_* / J_Adj_* secondary/optional bones immediately
        if starts_with_ignore_ascii_case(clean, "J_Sec_")
            || starts_with_ignore_ascii_case(clean, "J_Opt_")
            || starts_with_ignore_ascii_case(clean, "J_Adj_")
        {
            return HumanoidBone::None;
        }

        if let Some(rest) = strip_prefix_ignore_ascii_case(clean, "J_Bip_") {
            clean = rest;
        }

        let tokens = tokenize_bone_name(clean);
        if tokens.is_empty() {
            return HumanoidBone::None;
        }

        // Reject helper/twist/secondary bones
        for tok in &tokens {
            let lower = tok.to_ascii_lowercase();
            if DISALLOWED_TOKENS.contains(&lower.as_str()) {
                return HumanoidBone::None;
            }
        }

        // Extract side (Left = -1, Right = +1, Center/None = 0)
        let mut side = 0i8;
        let mut core: Vec<String> = Vec::with_capacity(tokens.len());
        let last_idx = tokens.len() - 1;
        for (i, t) in tokens.iter().enumerate() {
            let is_edge = i == 0 || i == last_idx;
            if t.eq_ignore_ascii_case("left") || (is_edge && t.eq_ignore_ascii_case("l")) {
                side = -1;
                continue;
            }
            if t.eq_ignore_ascii_case("right") || (is_edge && t.eq_ignore_ascii_case("r")) {
                side = 1;
                continue;
            }
            if is_edge && t.eq_ignore_ascii_case("c") {
                continue;
            }
            core.push(t.to_ascii_lowercase());
        }

        if core.is_empty() {
            return HumanoidBone::None;
        }

        let joined = core.join("_");

        // Center torso / head bones
        if side == 0 {
            return match joined.as_str() {
                "hips" | "hip" | "pelvis" | "root_hips" => HumanoidBone::Hips,
                "spine" | "spine_0" | "spine_1" => HumanoidBone::Spine,
                "chest" | "spine_2" => HumanoidBone::Chest,
                "upper_chest" | "upperchest" | "chest_upper" | "spine_3" | "spine_4" => {
                    HumanoidBone::UpperChest
                }
                "neck" | "neck_1" => HumanoidBone::Neck,
                "head" | "head_1" => HumanoidBone::Head,
                "jaw" => HumanoidBone::Jaw,
                _ => HumanoidBone::None,
            };
        }

        let is_left = side < 0;

        // Fingers (check before limbs so "thumb"/"index" etc. resolve cleanly)
        let finger = try_infer_finger_role(&core, is_left);
        if finger != HumanoidBone::None {
            return finger;
        }

        // Limbs & Eyes
        match joined.as_str() {
            "eye" | "face_eye" | "eyeball" => {
                if is_left {
                    HumanoidBone::LeftEye
                } else {
                    HumanoidBone::RightEye
                }
            }
            "shoulder" | "clavicle" | "collar" => {
                if is_left {
                    HumanoidBone::LeftShoulder
                } else {
                    HumanoidBone::RightShoulder
                }
            }
            "upper_arm" | "upperarm" | "arm" | "arm_upper" => {
                if is_left {
                    HumanoidBone::LeftUpperArm
                } else {
                    HumanoidBone::RightUpperArm
                }
            }
            "lower_arm" | "lowerarm" | "fore_arm" | "forearm" | "elbow" => {
                if is_left {
                    HumanoidBone::LeftLowerArm
                } else {
                    HumanoidBone::RightLowerArm
                }
            }
            "hand" | "wrist" => {
                if is_left {
                    HumanoidBone::LeftHand
                } else {
                    HumanoidBone::RightHand
                }
            }
            "upper_leg" | "upperleg" | "thigh" | "leg" | "leg_upper" => {
                if is_left {
                    HumanoidBone::LeftUpperLeg
                } else {
                    HumanoidBone::RightUpperLeg
                }
            }
            "lower_leg" | "lowerleg" | "calf" | "shin" | "knee" => {
                if is_left {
                    HumanoidBone::LeftLowerLeg
                } else {
                    HumanoidBone::RightLowerLeg
                }
            }
            "foot" | "ankle" => {
                if is_left {
                    HumanoidBone::LeftFoot
                } else {
                    HumanoidBone::RightFoot
                }
            }
            "toe" | "toes" | "toe_base" | "toebase" | "toe_0" | "ball" => {
                if is_left {
                    HumanoidBone::LeftToes
                } else {
                    HumanoidBone::RightToes
                }
            }
            _ => HumanoidBone::None,
        }
    }

    fn fill_finger_chains_from_hierarchy(
        scene: &mut AvatarScene,
        assigned_roles: &mut HashSet<HumanoidBone>,
    ) -> usize {
        let mut mapped = 0usize;

        for &(prox_role, inter_role, dist_role) in FINGER_CHAINS {
            let prox_idx = scene
                .bones
                .iter()
                .position(|b| b.humanoid_role == prox_role);
            let Some(prox_idx) = prox_idx else {
                continue;
            };
            let prox_bone_id = scene.bones[prox_idx].index;

            let inter_idx = if let Some(existing) = scene
                .bones
                .iter()
                .position(|b| b.humanoid_role == inter_role)
            {
                Some(existing)
            } else if !assigned_roles.contains(&inter_role) {
                let candidate = find_single_clean_child(scene, prox_bone_id);
                if let Some(ci) = candidate {
                    scene.bones[ci].humanoid_role = inter_role;
                    assigned_roles.insert(inter_role);
                    mapped += 1;
                    Some(ci)
                } else {
                    None
                }
            } else {
                None
            };

            if let Some(ii) = inter_idx {
                if !assigned_roles.contains(&dist_role) {
                    let inter_bone_id = scene.bones[ii].index;
                    if let Some(di) = find_single_clean_child(scene, inter_bone_id) {
                        scene.bones[di].humanoid_role = dist_role;
                        assigned_roles.insert(dist_role);
                        mapped += 1;
                    }
                }
            }
        }

        mapped
    }
}

fn find_single_clean_child(scene: &AvatarScene, parent_bone_id: i32) -> Option<usize> {
    let mut found: Option<usize> = None;
    for (idx, b) in scene.bones.iter().enumerate() {
        if b.parent_index != parent_bone_id || b.humanoid_role != HumanoidBone::None {
            continue;
        }
        if is_disallowed_bone_name(&b.name) {
            continue;
        }
        if found.is_some() {
            // Ambiguous branching — do not guess
            return None;
        }
        found = Some(idx);
    }
    found
}

fn is_disallowed_bone_name(name: &str) -> bool {
    let lower = name.to_lowercase();
    if DISALLOWED_CJK_SUBSTRINGS
        .iter()
        .any(|&bad| lower.contains(bad))
    {
        return true;
    }
    let tokens = tokenize_bone_name(name);
    tokens
        .iter()
        .any(|t| DISALLOWED_TOKENS.contains(&t.to_ascii_lowercase().as_str()))
}

fn try_infer_finger_role(core: &[String], is_left: bool) -> HumanoidBone {
    let mut finger_kind: i8 = -1; // 0=Thumb, 1=Index, 2=Middle, 3=Ring, 4=Little
    let mut phalanx: i8 = -1; // 1=Proximal, 2=Intermediate, 3=Distal

    for tok in core {
        match tok.as_str() {
            "thumb" => finger_kind = 0,
            "index" => finger_kind = 1,
            "middle" | "mid" => finger_kind = 2,
            "ring" => finger_kind = 3,
            "little" | "pinky" => finger_kind = 4,
            "proximal" | "prox" | "metacarpal" | "1" => phalanx = 1,
            "intermediate" | "inter" | "medial" | "2" => phalanx = 2,
            "distal" | "dist" | "3" => phalanx = 3,
            "0" => {
                // 0-indexed thumb (e.g., Thumb_0 -> Proximal)
                if finger_kind == 0 {
                    phalanx = 1;
                }
            }
            _ => {}
        }
    }

    if finger_kind < 0 || !(1..=3).contains(&phalanx) {
        return HumanoidBone::None;
    }

    match (is_left, finger_kind, phalanx) {
        (true, 0, 1) => HumanoidBone::LeftThumbProximal,
        (true, 0, 2) => HumanoidBone::LeftThumbIntermediate,
        (true, 0, 3) => HumanoidBone::LeftThumbDistal,
        (true, 1, 1) => HumanoidBone::LeftIndexProximal,
        (true, 1, 2) => HumanoidBone::LeftIndexIntermediate,
        (true, 1, 3) => HumanoidBone::LeftIndexDistal,
        (true, 2, 1) => HumanoidBone::LeftMiddleProximal,
        (true, 2, 2) => HumanoidBone::LeftMiddleIntermediate,
        (true, 2, 3) => HumanoidBone::LeftMiddleDistal,
        (true, 3, 1) => HumanoidBone::LeftRingProximal,
        (true, 3, 2) => HumanoidBone::LeftRingIntermediate,
        (true, 3, 3) => HumanoidBone::LeftRingDistal,
        (true, 4, 1) => HumanoidBone::LeftLittleProximal,
        (true, 4, 2) => HumanoidBone::LeftLittleIntermediate,
        (true, 4, 3) => HumanoidBone::LeftLittleDistal,
        (false, 0, 1) => HumanoidBone::RightThumbProximal,
        (false, 0, 2) => HumanoidBone::RightThumbIntermediate,
        (false, 0, 3) => HumanoidBone::RightThumbDistal,
        (false, 1, 1) => HumanoidBone::RightIndexProximal,
        (false, 1, 2) => HumanoidBone::RightIndexIntermediate,
        (false, 1, 3) => HumanoidBone::RightIndexDistal,
        (false, 2, 1) => HumanoidBone::RightMiddleProximal,
        (false, 2, 2) => HumanoidBone::RightMiddleIntermediate,
        (false, 2, 3) => HumanoidBone::RightMiddleDistal,
        (false, 3, 1) => HumanoidBone::RightRingProximal,
        (false, 3, 2) => HumanoidBone::RightRingIntermediate,
        (false, 3, 3) => HumanoidBone::RightRingDistal,
        (false, 4, 1) => HumanoidBone::RightLittleProximal,
        (false, 4, 2) => HumanoidBone::RightLittleIntermediate,
        (false, 4, 3) => HumanoidBone::RightLittleDistal,
        _ => HumanoidBone::None,
    }
}

fn try_infer_cjk_role(raw: &str) -> HumanoidBone {
    let mut s = String::with_capacity(raw.len());
    for c in raw.chars() {
        if ('０'..='９').contains(&c) {
            let digit = (c as u32 - '０' as u32) as u8;
            s.push((b'0' + digit) as char);
        } else if !c.is_whitespace() {
            s.push(c);
        }
    }

    match s.as_str() {
        // MMD Japanese & common Chinese torso/head
        "下半身" | "腰" | "骨盆" | "盆骨" | "臀部" => HumanoidBone::Hips,
        "上半身" | "脊柱" | "脊椎" => HumanoidBone::Spine,
        "上半身2" | "脊柱2" | "胸部" => HumanoidBone::Chest,
        "上半身3" | "脊柱3" | "上胸" => HumanoidBone::UpperChest,
        "首" | "颈" | "脖子" | "颈部" => HumanoidBone::Neck,
        "頭" | "头" | "头部" => HumanoidBone::Head,
        "左目" | "左眼" => HumanoidBone::LeftEye,
        "右目" | "右眼" => HumanoidBone::RightEye,
        "顎" | "下巴" => HumanoidBone::Jaw,

        // Limbs (JP + CN)
        "左肩" | "左锁骨" => HumanoidBone::LeftShoulder,
        "右肩" | "右锁骨" => HumanoidBone::RightShoulder,
        "左腕" | "左上臂" | "左大臂" => HumanoidBone::LeftUpperArm,
        "右腕" | "右上臂" | "右大臂" => HumanoidBone::RightUpperArm,
        "左ひじ" | "左肘" | "左前臂" | "左小臂" => HumanoidBone::LeftLowerArm,
        "右ひじ" | "右肘" | "右前臂" | "右小臂" => HumanoidBone::RightLowerArm,
        "左手首" | "左手" | "左手腕" => HumanoidBone::LeftHand,
        "右手首" | "右手" | "右手腕" => HumanoidBone::RightHand,
        "左足" | "左大腿" => HumanoidBone::LeftUpperLeg,
        "右足" | "右大腿" => HumanoidBone::RightUpperLeg,
        "左ひざ" | "左膝" | "左小腿" => HumanoidBone::LeftLowerLeg,
        "右ひざ" | "右膝" | "右小腿" => HumanoidBone::RightLowerLeg,
        "左足首" | "左脚" | "左脚踝" => HumanoidBone::LeftFoot,
        "右足首" | "右脚" | "右脚踝" => HumanoidBone::RightFoot,
        "左つま先" | "左脚趾" | "左脚尖" => HumanoidBone::LeftToes,
        "右つま先" | "右脚趾" | "右脚尖" => HumanoidBone::RightToes,

        // MMD Left fingers (JP + CN)
        "左親指0" | "左拇指1" | "左大拇指1" => HumanoidBone::LeftThumbProximal,
        "左親指1" | "左拇指2" | "左大拇指2" => HumanoidBone::LeftThumbIntermediate,
        "左親指2" | "左拇指3" | "左大拇指3" => HumanoidBone::LeftThumbDistal,
        "左人指1" | "左人差指1" | "左食指1" => HumanoidBone::LeftIndexProximal,
        "左人指2" | "左人差指2" | "左食指2" => HumanoidBone::LeftIndexIntermediate,
        "左人指3" | "左人差指3" | "左食指3" => HumanoidBone::LeftIndexDistal,
        "左中指1" => HumanoidBone::LeftMiddleProximal,
        "左中指2" => HumanoidBone::LeftMiddleIntermediate,
        "左中指3" => HumanoidBone::LeftMiddleDistal,
        "左薬指1" | "左无名指1" => HumanoidBone::LeftRingProximal,
        "左薬指2" | "左无名指2" => HumanoidBone::LeftRingIntermediate,
        "左薬指3" | "左无名指3" => HumanoidBone::LeftRingDistal,
        "左小指1" => HumanoidBone::LeftLittleProximal,
        "左小指2" => HumanoidBone::LeftLittleIntermediate,
        "左小指3" => HumanoidBone::LeftLittleDistal,

        // MMD Right fingers (JP + CN)
        "右親指0" | "右拇指1" | "右大拇指1" => HumanoidBone::RightThumbProximal,
        "右親指1" | "右拇指2" | "右大拇指2" => HumanoidBone::RightThumbIntermediate,
        "右親指2" | "右拇指3" | "右大拇指3" => HumanoidBone::RightThumbDistal,
        "右人指1" | "右人差指1" | "右食指1" => HumanoidBone::RightIndexProximal,
        "右人指2" | "右人差指2" | "右食指2" => HumanoidBone::RightIndexIntermediate,
        "右人指3" | "右人差指3" | "右食指3" => HumanoidBone::RightIndexDistal,
        "右中指1" => HumanoidBone::RightMiddleProximal,
        "右中指2" => HumanoidBone::RightMiddleIntermediate,
        "右中指3" => HumanoidBone::RightMiddleDistal,
        "右薬指1" | "右无名指1" => HumanoidBone::RightRingProximal,
        "右薬指2" | "右无名指2" => HumanoidBone::RightRingIntermediate,
        "右薬指3" | "右无名指3" => HumanoidBone::RightRingDistal,
        "右小指1" => HumanoidBone::RightLittleProximal,
        "右小指2" => HumanoidBone::RightLittleIntermediate,
        "右小指3" => HumanoidBone::RightLittleDistal,

        _ => HumanoidBone::None,
    }
}

fn tokenize_bone_name(name: &str) -> Vec<String> {
    let mut tokens = Vec::with_capacity(6);
    let mut current = String::new();

    for c in name.chars() {
        if matches!(c, '_' | '-' | '.' | ' ' | ':' | '/' | '\\') {
            flush_token(&mut tokens, &mut current);
            continue;
        }

        if let Some(prev) = current.chars().last() {
            let prev_is_digit = prev.is_ascii_digit();
            let cur_is_digit = c.is_ascii_digit();
            let camel_boundary = prev.is_lowercase() && c.is_uppercase();
            let digit_boundary = prev_is_digit != cur_is_digit;

            if camel_boundary || digit_boundary {
                flush_token(&mut tokens, &mut current);
            }
        }

        current.push(c);
    }

    flush_token(&mut tokens, &mut current);
    tokens
}

fn flush_token(tokens: &mut Vec<String>, current: &mut String) {
    if !current.is_empty() {
        tokens.push(std::mem::take(current));
    }
}

fn starts_with_ignore_ascii_case(s: &str, prefix: &str) -> bool {
    s.len() >= prefix.len()
        && s.is_char_boundary(prefix.len())
        && s[..prefix.len()].eq_ignore_ascii_case(prefix)
}

fn anatomical_parent_role(role: HumanoidBone) -> Option<HumanoidBone> {
    use HumanoidBone::*;
    match role {
        None | Hips => Option::None,
        Spine => Some(Hips),
        Chest => Some(Spine),
        UpperChest => Some(Chest),
        Neck => Some(UpperChest),
        Head => Some(Neck),
        LeftEye | RightEye | Jaw => Some(Head),

        LeftUpperLeg => Some(Hips),
        LeftLowerLeg => Some(LeftUpperLeg),
        LeftFoot => Some(LeftLowerLeg),
        LeftToes => Some(LeftFoot),

        RightUpperLeg => Some(Hips),
        RightLowerLeg => Some(RightUpperLeg),
        RightFoot => Some(RightLowerLeg),
        RightToes => Some(RightFoot),

        LeftShoulder => Some(UpperChest),
        LeftUpperArm => Some(LeftShoulder),
        LeftLowerArm => Some(LeftUpperArm),
        LeftHand => Some(LeftLowerArm),

        RightShoulder => Some(UpperChest),
        RightUpperArm => Some(RightShoulder),
        RightLowerArm => Some(RightUpperArm),
        RightHand => Some(RightLowerArm),

        LeftThumbProximal | LeftIndexProximal | LeftMiddleProximal | LeftRingProximal
        | LeftLittleProximal => Some(LeftHand),
        LeftThumbIntermediate => Some(LeftThumbProximal),
        LeftThumbDistal => Some(LeftThumbIntermediate),
        LeftIndexIntermediate => Some(LeftIndexProximal),
        LeftIndexDistal => Some(LeftIndexIntermediate),
        LeftMiddleIntermediate => Some(LeftMiddleProximal),
        LeftMiddleDistal => Some(LeftMiddleIntermediate),
        LeftRingIntermediate => Some(LeftRingProximal),
        LeftRingDistal => Some(LeftRingIntermediate),
        LeftLittleIntermediate => Some(LeftLittleProximal),
        LeftLittleDistal => Some(LeftLittleIntermediate),

        RightThumbProximal | RightIndexProximal | RightMiddleProximal | RightRingProximal
        | RightLittleProximal => Some(RightHand),
        RightThumbIntermediate => Some(RightThumbProximal),
        RightThumbDistal => Some(RightThumbIntermediate),
        RightIndexIntermediate => Some(RightIndexProximal),
        RightIndexDistal => Some(RightIndexIntermediate),
        RightMiddleIntermediate => Some(RightMiddleProximal),
        RightMiddleDistal => Some(RightMiddleIntermediate),
        RightRingIntermediate => Some(RightRingProximal),
        RightRingDistal => Some(RightRingIntermediate),
        RightLittleIntermediate => Some(RightLittleProximal),
        RightLittleDistal => Some(RightLittleIntermediate),
    }
}

fn anatomical_depth(role: HumanoidBone) -> u8 {
    let mut depth = 0u8;
    let mut cur = anatomical_parent_role(role);
    while let Some(parent) = cur {
        depth += 1;
        cur = anatomical_parent_role(parent);
    }
    depth
}

fn strip_prefix_ignore_ascii_case<'a>(s: &'a str, prefix: &str) -> Option<&'a str> {
    if starts_with_ignore_ascii_case(s, prefix) {
        Some(&s[prefix.len()..])
    } else {
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::AvatarBone;

    #[test]
    fn maps_vroid_mixamo_mmd_and_chinese_names() {
        assert_eq!(
            HumanoidBoneAutoMapper::try_infer_role_from_name("J_Bip_C_Hips"),
            HumanoidBone::Hips
        );
        assert_eq!(
            HumanoidBoneAutoMapper::try_infer_role_from_name("J_Bip_L_UpperArm"),
            HumanoidBone::LeftUpperArm
        );
        assert_eq!(
            HumanoidBoneAutoMapper::try_infer_role_from_name("J_Adj_R_FaceEye"),
            HumanoidBone::RightEye
        );
        assert_eq!(
            HumanoidBoneAutoMapper::try_infer_role_from_name("J_Sec_L_Bust1"),
            HumanoidBone::None
        );
        assert_eq!(
            HumanoidBoneAutoMapper::try_infer_role_from_name("mixamorig:RightForeArm"),
            HumanoidBone::RightLowerArm
        );
        assert_eq!(
            HumanoidBoneAutoMapper::try_infer_role_from_name("mixamorig1:LeftHandIndex2"),
            HumanoidBone::LeftIndexIntermediate
        );
        assert_eq!(
            HumanoidBoneAutoMapper::try_infer_role_from_name("LeftIndex2"),
            HumanoidBone::LeftIndexIntermediate
        );
        assert_eq!(
            HumanoidBoneAutoMapper::try_infer_role_from_name("左親指０"),
            HumanoidBone::LeftThumbProximal
        );
        assert_eq!(
            HumanoidBoneAutoMapper::try_infer_role_from_name("上半身２"),
            HumanoidBone::Chest
        );
        assert_eq!(
            HumanoidBoneAutoMapper::try_infer_role_from_name("左大臂"),
            HumanoidBone::LeftUpperArm
        );
        assert_eq!(
            HumanoidBoneAutoMapper::try_infer_role_from_name("Arm_Twist_L"),
            HumanoidBone::None
        );
        assert_eq!(
            HumanoidBoneAutoMapper::try_infer_role_from_name("左腕捩"),
            HumanoidBone::None
        );
    }

    #[test]
    fn preserves_existing_unity_roles_and_completes_finger_chain() {
        let mut scene = AvatarScene::default();
        scene.bones = vec![
            AvatarBone {
                index: 0,
                parent_index: -1,
                name: "Hips".into(),
                humanoid_role: HumanoidBone::Hips,
                ..Default::default()
            },
            AvatarBone {
                index: 1,
                parent_index: 0,
                name: "Spine".into(),
                ..Default::default()
            },
            AvatarBone {
                index: 2,
                parent_index: 1,
                name: "Chest".into(),
                ..Default::default()
            },
            AvatarBone {
                index: 3,
                parent_index: 2,
                name: "LeftIndex1".into(),
                ..Default::default()
            },
            AvatarBone {
                index: 4,
                parent_index: 3,
                name: "FingerBoneA".into(),
                ..Default::default()
            },
            AvatarBone {
                index: 5,
                parent_index: 4,
                name: "FingerBoneB".into(),
                ..Default::default()
            },
            AvatarBone {
                index: 6,
                parent_index: 5,
                name: "FingerBoneB_end".into(),
                ..Default::default()
            },
        ];

        let mapped = HumanoidBoneAutoMapper::fill_missing_humanoid_roles(&mut scene);
        assert_eq!(mapped, 5);
        assert_eq!(scene.bones[0].humanoid_role, HumanoidBone::Hips);
        assert_eq!(scene.bones[1].humanoid_role, HumanoidBone::Spine);
        assert_eq!(scene.bones[2].humanoid_role, HumanoidBone::Chest);
        assert_eq!(scene.bones[3].humanoid_role, HumanoidBone::LeftIndexProximal);
        assert_eq!(
            scene.bones[4].humanoid_role,
            HumanoidBone::LeftIndexIntermediate
        );
        assert_eq!(scene.bones[5].humanoid_role, HumanoidBone::LeftIndexDistal);
        assert_eq!(scene.bones[6].humanoid_role, HumanoidBone::None);

        let report = HumanoidBoneAutoMapper::analyze_mapping(&scene);
        assert_eq!(report.complete_finger_chains, 1);
        assert!(report.symmetry_score < 1.0); // left index without right index
        assert!(!report.asymmetric_pairs.is_empty());
    }

    #[test]
    fn rejects_prop_armature_toe_bones_and_picks_real_foot_children() {
        // Reproduces VRChat avatars carrying a held prop/wand/plushie with its own sub-armature
        // under Hand.R whose Toe.L / Toe.R appear earlier in DFS bone order than the real foot children.
        let mut scene = AvatarScene::default();
        scene.bones = vec![
            AvatarBone { index: 0, parent_index: -1, name: "Hips".into(), humanoid_role: HumanoidBone::Hips, ..Default::default() },
            AvatarBone { index: 1, parent_index: 0, name: "Chest".into(), humanoid_role: HumanoidBone::Chest, ..Default::default() },
            AvatarBone { index: 2, parent_index: 1, name: "Hand.R".into(), humanoid_role: HumanoidBone::RightHand, ..Default::default() },
            // Secondary prop armature under Hand.R (earlier indices than main legs)
            AvatarBone { index: 3, parent_index: 2, name: "Prop_Armature".into(), ..Default::default() },
            AvatarBone { index: 4, parent_index: 3, name: "foot.L".into(), ..Default::default() },
            AvatarBone { index: 5, parent_index: 4, name: "Toe.L".into(), ..Default::default() },
            AvatarBone { index: 6, parent_index: 3, name: "foot.R".into(), ..Default::default() },
            AvatarBone { index: 7, parent_index: 6, name: "Toe.R".into(), ..Default::default() },
            // Real main legs (Unity mapped LeftFoot/RightFoot, omitted LeftToes/RightToes)
            AvatarBone { index: 8, parent_index: 0, name: "foot.L".into(), humanoid_role: HumanoidBone::LeftFoot, ..Default::default() },
            AvatarBone { index: 9, parent_index: 8, name: "Toe.L".into(), ..Default::default() },
            AvatarBone { index: 10, parent_index: 0, name: "foot.R".into(), humanoid_role: HumanoidBone::RightFoot, ..Default::default() },
            AvatarBone { index: 11, parent_index: 10, name: "Toe.R".into(), ..Default::default() },
        ];

        let mapped = HumanoidBoneAutoMapper::fill_missing_humanoid_roles(&mut scene);
        assert_eq!(mapped, 2);
        assert_eq!(scene.bones[5].humanoid_role, HumanoidBone::None, "prop Toe.L must not hijack LeftToes");
        assert_eq!(scene.bones[7].humanoid_role, HumanoidBone::None, "prop Toe.R must not hijack RightToes");
        assert_eq!(scene.bones[9].humanoid_role, HumanoidBone::LeftToes, "real child of LeftFoot must be mapped");
        assert_eq!(scene.bones[11].humanoid_role, HumanoidBone::RightToes, "real child of RightFoot must be mapped");
    }

    #[test]
    fn rejects_root_sibling_companion_armature_when_real_foot_has_no_toes() {
        let mut scene = AvatarScene::default();
        scene.bones = vec![
            // Root-level companion plushie armature (not under any main humanoid bone)
            AvatarBone { index: 0, parent_index: -1, name: "Companion_Root".into(), ..Default::default() },
            AvatarBone { index: 1, parent_index: 0, name: "Toe.L".into(), ..Default::default() },
            // Main avatar with LeftFoot mapped, but no Toe.L child
            AvatarBone { index: 2, parent_index: -1, name: "Hips".into(), humanoid_role: HumanoidBone::Hips, ..Default::default() },
            AvatarBone { index: 3, parent_index: 2, name: "LeftFoot".into(), humanoid_role: HumanoidBone::LeftFoot, ..Default::default() },
        ];

        let mapped = HumanoidBoneAutoMapper::fill_missing_humanoid_roles(&mut scene);
        assert_eq!(mapped, 0);
        assert_eq!(scene.bones[1].humanoid_role, HumanoidBone::None);
    }
}
