//! Source Engine `.vta` facial flex blendshape retargeting and anime face/eye concave normal proxy.
//!
//! Translates VRChat `VRCAvatarDescriptor` eyelid/viseme mappings and multilingual fallback aliases
//! (English & Japanese) into canonical L4D2 FACS flex channels (`blink`, `jaw_drop`, `lip_part`,
//! `lip_stretch`, `lip_funnel`, `lip_pucker`, `bite`, `presser`, `smile`, etc.) with DQS delta
//! rotation and mouth-opening displacement clamping.

use std::collections::{HashMap, HashSet};

use glam::Vec3;

use crate::exporters::RetargetedFlexChannel;
use crate::math::{meters_y_up_to_source_inches, DualQuaternion};
use crate::models::{
    AvatarBlendShapeChannel, AvatarFacialMapping, AvatarMeshPart, AvatarScene, HumanoidBone,
    SmdBone,
};
use crate::retarget::bones::is_facial_detail_bone;
use crate::retarget::dqs::blend_dual_quaternions;
use crate::retarget::{smoothstep, FaceNormalProxyContext};

/// Multilingual fallback aliases mapping common VRChat / MMD / VRM blendshape names onto
/// canonical L4D2 FACS flex channel names.
pub const FACIAL_FLEX_FALLBACK_ALIASES: &[(&str, &[&str])] = &[
    (
        "blink",
        &[
            "blink",
            "vrc.blink",
            "blink_both",
            "eye_blink",
            "eyes_blink",
            "eye_close",
            "eyes_close",
            "eyes_closed",
            "close_eyes",
            "fcl_eye_close",
            "まばたき",
            "目閉じ",
            "両目閉じ",
        ],
    ),
    (
        "left_lid_closer",
        &[
            "blink_left",
            "blink_l",
            "wink_left",
            "wink_l",
            "eye_close_l",
            "eye_close_left",
            "fcl_eye_close_l",
            "left_lid_closer",
            "leftlid",
            "ウィンク左",
            "ウインク左",
            "左目閉じ",
        ],
    ),
    (
        "right_lid_closer",
        &[
            "blink_right",
            "blink_r",
            "wink_right",
            "wink_r",
            "eye_close_r",
            "eye_close_right",
            "fcl_eye_close_r",
            "right_lid_closer",
            "rightlid",
            "ウィンク右",
            "ウインク右",
            "右目閉じ",
        ],
    ),
    (
        "lid_raiser",
        &[
            "look_up",
            "lookup",
            "eyes_up",
            "eye_lookup",
            "vrc.lookup",
            "lid_raiser",
            "eye_wide",
        ],
    ),
    (
        "lid_droop",
        &[
            "look_down",
            "lookdown",
            "eyes_down",
            "eye_lookdown",
            "vrc.lookdown",
            "lid_droop",
        ],
    ),
    (
        "jaw_drop",
        &[
            "vrc.v_aa",
            "v_aa",
            "viseme_aa",
            "mouth_a",
            "mth_a",
            "fcl_mth_a",
            "jaw_drop",
            "mouth_open",
            "aa",
            "a",
            "あ",
        ],
    ),
    (
        "lip_part",
        &[
            "vrc.v_e",
            "v_e",
            "viseme_e",
            "mouth_e",
            "mth_e",
            "fcl_mth_e",
            "e",
            "え",
        ],
    ),
    (
        "lip_stretch",
        &[
            "vrc.v_ih",
            "v_ih",
            "viseme_ih",
            "mouth_i",
            "mth_i",
            "fcl_mth_i",
            "ih",
            "i",
            "い",
        ],
    ),
    (
        "lip_funnel",
        &[
            "vrc.v_oh",
            "v_oh",
            "viseme_oh",
            "mouth_o",
            "mth_o",
            "fcl_mth_o",
            "oh",
            "o",
            "お",
        ],
    ),
    (
        "lip_pucker",
        &[
            "vrc.v_ou",
            "v_ou",
            "viseme_ou",
            "mouth_u",
            "mth_u",
            "fcl_mth_u",
            "ou",
            "u",
            "う",
        ],
    ),
    (
        "bite",
        &[
            "vrc.v_ff",
            "v_ff",
            "viseme_ff",
            "vrc.v_th",
            "v_th",
            "viseme_th",
            "bite",
        ],
    ),
    (
        "presser",
        &["vrc.v_pp", "v_pp", "viseme_pp", "presser", "mouth_close"],
    ),
    (
        "smile",
        &[
            "smile",
            "happy",
            "joy",
            "laugh",
            "fcl_all_joy",
            "fcl_mth_joy",
            "fcl_mth_fun",
            "笑い",
            "笑顔",
            "にっこり",
        ],
    ),
];

/// Strips Unity/Blender blendshape group prefixes separated by `.` (e.g. `Face.Blink` -> `Blink`),
/// while preserving the canonical `vrc.` namespace prefix (e.g. `vrc.v_aa` stays `vrc.v_aa`).
pub fn strip_blend_shape_group_prefix(name: &str) -> String {
    let mut trimmed = name.trim();
    if let Some(dot_idx) = trimmed.rfind('.') {
        if dot_idx > 0 && dot_idx < trimmed.len() - 1 {
            let prefix = &trimmed[..dot_idx];
            if !prefix.eq_ignore_ascii_case("vrc") {
                trimmed = &trimmed[dot_idx + 1..];
            }
        }
    }
    trimmed.trim().to_owned()
}

/// Builds retargeted Source Engine `.vta` facial flex channels from `source_part`'s blendshapes.
///
/// 1. Matches explicit `VRCAvatarDescriptor` eyelid & 15-viseme slots (preferring standard visemes
///    over `.FT` / `_FT` face-tracking variants when available).
/// 2. Falls back to [`FACIAL_FLEX_FALLBACK_ALIASES`] for any remaining unassigned canonical channels.
/// 3. Subtracts already-baked `applied_weight`, converts remaining deltas into Source Z-Up inches,
///    rotates them by each vertex's blended DQS real quaternion, and caps excessive mouth-opening
///    displacements to ~3.2% of head height.
pub fn build_retargeted_flex_channels(
    source_part: &AvatarMeshPart,
    facial_mapping: Option<&AvatarFacialMapping>,
    bone_retarget_dqs: &[DualQuaternion],
    height_scale: f32,
    flip_180: bool,
) -> Vec<RetargetedFlexChannel> {
    let mut result = Vec::new();
    if source_part.blend_shapes.is_empty() || source_part.vertices.is_empty() {
        return result;
    }

    // Index source blendshapes by exact name, case-insensitive name, and stripped group prefix
    let mut by_exact_name: HashMap<&str, &AvatarBlendShapeChannel> = HashMap::new();
    let mut by_ignore_case: HashMap<String, &AvatarBlendShapeChannel> = HashMap::new();
    let mut by_stripped_prefix: HashMap<String, &AvatarBlendShapeChannel> = HashMap::new();

    for ch in &source_part.blend_shapes {
        if ch.name.trim().is_empty() {
            continue;
        }
        by_exact_name.entry(ch.name.as_str()).or_insert(ch);
        by_ignore_case.entry(ch.name.to_lowercase()).or_insert(ch);
        let stripped = strip_blend_shape_group_prefix(&ch.name);
        if !stripped.is_empty() {
            by_stripped_prefix
                .entry(stripped.to_lowercase())
                .or_insert(ch);
        }
    }

    let find_channel = |name: Option<&str>| -> Option<&AvatarBlendShapeChannel> {
        let name = name?;
        if name.trim().is_empty() {
            return None;
        }
        if let Some(&exact) = by_exact_name.get(name) {
            return Some(exact);
        }
        if let Some(&ic) = by_ignore_case.get(&name.to_lowercase()) {
            return Some(ic);
        }
        let stripped = strip_blend_shape_group_prefix(name);
        if !stripped.is_empty() {
            if let Some(&sp) = by_stripped_prefix.get(&stripped.to_lowercase()) {
                return Some(sp);
            }
        }
        None
    };

    // Prefer standard VRChat visemes (e.g. vrc.v_aa, vrc.v_oh) over extreme face-tracking .FT variants
    // (e.g. vrc.v_aa.FT) whenever the standard non-FT shape exists on the mesh.
    let find_preferred_viseme_channel = |name: Option<&str>| -> Option<&AvatarBlendShapeChannel> {
        let trimmed = name?.trim();
        if trimmed.is_empty() {
            return None;
        }
        if trimmed.len() > 3 {
            let suffix = &trimmed[trimmed.len() - 3..];
            if suffix.eq_ignore_ascii_case(".FT") || suffix.eq_ignore_ascii_case("_FT") {
                let base_name = &trimmed[..trimmed.len() - 3];
                if let Some(standard) = find_channel(Some(base_name)) {
                    return Some(standard);
                }
            }
        }
        find_channel(Some(trimmed))
    };

    let mut selected_pairs: Vec<(&'static str, &AvatarBlendShapeChannel)> = Vec::new();
    let mut assigned_canonical: HashSet<String> = HashSet::new();

    fn try_assign<'a>(
        canonical_name: &'static str,
        ch: Option<&'a AvatarBlendShapeChannel>,
        assigned_canonical: &mut HashSet<String>,
        selected_pairs: &mut Vec<(&'static str, &'a AvatarBlendShapeChannel)>,
    ) -> bool {
        let Some(ch) = ch else {
            return false;
        };
        let key = canonical_name.to_ascii_lowercase();
        if assigned_canonical.insert(key) {
            selected_pairs.push((canonical_name, ch));
            true
        } else {
            false
        }
    }

    // 1. Priority: explicit VRCAvatarDescriptor FacialMapping (visemes & eyelids)
    if let Some(fm) = facial_mapping {
        let eyelids_mesh_matches = fm
            .eyelids_mesh_name
            .as_deref()
            .is_none_or(|n| n.trim().is_empty() || n.eq_ignore_ascii_case(&source_part.name));
        if eyelids_mesh_matches {
            try_assign(
                "blink",
                find_channel(fm.blink_blend_shape.as_deref()),
                &mut assigned_canonical,
                &mut selected_pairs,
            );
            try_assign(
                "lid_raiser",
                find_channel(fm.look_up_blend_shape.as_deref()),
                &mut assigned_canonical,
                &mut selected_pairs,
            );
            try_assign(
                "lid_droop",
                find_channel(fm.look_down_blend_shape.as_deref()),
                &mut assigned_canonical,
                &mut selected_pairs,
            );
        }

        let viseme_mesh_matches = fm
            .viseme_mesh_name
            .as_deref()
            .is_none_or(|n| n.trim().is_empty() || n.eq_ignore_ascii_case(&source_part.name));
        if viseme_mesh_matches && !fm.viseme_blend_shapes.is_empty() {
            let visemes = &fm.viseme_blend_shapes;
            // Standard VRChat 15 visemes: 0:sil, 1:PP, 2:FF, 3:TH, 4:DD, 5:kk, 6:CH, 7:SS, 8:nn, 9:RR, 10:aa, 11:E, 12:ih, 13:oh, 14:ou
            if let Some(v) = visemes.get(10) {
                try_assign(
                    "jaw_drop",
                    find_preferred_viseme_channel(Some(v.as_str())),
                    &mut assigned_canonical,
                    &mut selected_pairs,
                );
            }
            if let Some(v) = visemes.get(11) {
                try_assign(
                    "lip_part",
                    find_preferred_viseme_channel(Some(v.as_str())),
                    &mut assigned_canonical,
                    &mut selected_pairs,
                );
            }
            if let Some(v) = visemes.get(12) {
                try_assign(
                    "lip_stretch",
                    find_preferred_viseme_channel(Some(v.as_str())),
                    &mut assigned_canonical,
                    &mut selected_pairs,
                );
            }
            if let Some(v) = visemes.get(13) {
                try_assign(
                    "lip_funnel",
                    find_preferred_viseme_channel(Some(v.as_str())),
                    &mut assigned_canonical,
                    &mut selected_pairs,
                );
            }
            if let Some(v) = visemes.get(14) {
                try_assign(
                    "lip_pucker",
                    find_preferred_viseme_channel(Some(v.as_str())),
                    &mut assigned_canonical,
                    &mut selected_pairs,
                );
            }
            if let Some(v) = visemes.get(2) {
                try_assign(
                    "bite",
                    find_preferred_viseme_channel(Some(v.as_str())),
                    &mut assigned_canonical,
                    &mut selected_pairs,
                );
            }
            if let Some(v) = visemes.get(3) {
                try_assign(
                    "bite",
                    find_preferred_viseme_channel(Some(v.as_str())),
                    &mut assigned_canonical,
                    &mut selected_pairs,
                );
            }
            if let Some(v) = visemes.get(1) {
                try_assign(
                    "presser",
                    find_preferred_viseme_channel(Some(v.as_str())),
                    &mut assigned_canonical,
                    &mut selected_pairs,
                );
            }
        }
    }

    // 2. Gentle fallback matching for common blink/wink/viseme/smile names on unassigned canonical channels
    for &(canonical_name, aliases) in FACIAL_FLEX_FALLBACK_ALIASES {
        if assigned_canonical.contains(&canonical_name.to_ascii_lowercase()) {
            continue;
        }
        let mut matched = None;
        for &alias in aliases {
            if let Some(ch) = find_channel(Some(alias)) {
                matched = Some(ch);
                break;
            }
        }
        if let Some(ch) = matched {
            try_assign(
                canonical_name,
                Some(ch),
                &mut assigned_canonical,
                &mut selected_pairs,
            );
        }
    }

    if selected_pairs.is_empty() {
        return result;
    }

    // 3. Transform remaining deltas (post pre-bake subtraction) into Source Z-Up Inches + DQS orientation
    const MIN_POS_DELTA_SQ: f32 = 1e-8;
    const MIN_NRM_DELTA_SQ: f32 = 1e-7;

    for (canonical_name, ch) in selected_pairs {
        let (rem_pos, rem_nrm) = ch.compute_remaining_flex_deltas();
        let count = ch.vertex_indices.len().min(rem_pos.len());
        if count == 0 {
            continue;
        }

        let mut out_indices = Vec::with_capacity(count);
        let mut out_pos = Vec::with_capacity(count);
        let mut out_nrm = Vec::with_capacity(count);

        for i in 0..count {
            let vi_i32 = ch.vertex_indices[i];
            if vi_i32 < 0 || (vi_i32 as usize) >= source_part.vertices.len() {
                continue;
            }
            let vi = vi_i32 as usize;

            let mut dp_src = meters_y_up_to_source_inches(rem_pos[i], height_scale, flip_180);
            let dn_raw = rem_nrm.get(i).copied().unwrap_or(Vec3::ZERO);
            let dnx = if flip_180 { -dn_raw.x } else { dn_raw.x };
            let dnz = if flip_180 { -dn_raw.z } else { dn_raw.z };
            let mut dn_src = Vec3::new(dnx, -dnz, dn_raw.y);

            if dp_src.length_squared() < MIN_POS_DELTA_SQ
                && dn_src.length_squared() < MIN_NRM_DELTA_SQ
            {
                continue;
            }

            if !bone_retarget_dqs.is_empty() {
                let weight_pairs = source_part.vertices[vi].weights.pairs();
                let (blended_dq, has_weights) =
                    blend_dual_quaternions(&weight_pairs, bone_retarget_dqs);
                if has_weights {
                    dp_src = blended_dq.real * dp_src;
                    dn_src = blended_dq.real * dn_src;
                }
            }

            if dp_src.length_squared() < MIN_POS_DELTA_SQ
                && dn_src.length_squared() < MIN_NRM_DELTA_SQ
            {
                continue;
            }

            out_indices.push(vi);
            out_pos.push(dp_src);
            out_nrm.push(dn_src);
        }

        if out_indices.is_empty() {
            continue;
        }

        // Cap maximum downward / mouth-opening flex displacement to a natural proportion of head size
        // (~3.2% of head height, ~0.16..0.28 in) so L4D2 speech/hurt flexes never stretch the mouth unnaturally wide.
        let is_mouth_opening_channel = matches!(
            canonical_name,
            "jaw_drop" | "lip_part" | "lip_funnel" | "lip_pucker" | "lip_stretch"
        );
        if is_mouth_opening_channel {
            let estimated_head_height_inches = 8.0 * height_scale.clamp(0.5, 2.0);
            let max_downward_cap = (estimated_head_height_inches * 0.032).clamp(0.16, 0.28);
            let max_mag_cap = max_downward_cap * 1.15;
            let mut max_downward = 0.0f32;
            let mut max_mag = 0.0f32;
            for p in &out_pos {
                let down = -p.z;
                if down > max_downward {
                    max_downward = down;
                }
                let mag = p.length();
                if mag > max_mag {
                    max_mag = mag;
                }
            }

            let mut scale = 1.0f32;
            if max_downward > max_downward_cap {
                scale = scale.min(max_downward_cap / max_downward);
            }
            if max_mag > max_mag_cap {
                scale = scale.min(max_mag_cap / max_mag);
            }

            if scale < 0.999 {
                for p in &mut out_pos {
                    *p *= scale;
                }
                for n in &mut out_nrm {
                    *n *= scale;
                }
            }
        }

        result.push(RetargetedFlexChannel {
            name: canonical_name.to_owned(),
            source_blend_shape_name: ch.name.clone(),
            vertex_indices: out_indices,
            position_deltas: out_pos,
            normal_deltas: out_nrm,
        });
    }

    result
}

/// Builds the anime face & eye spherical normal proxy context from the retargeted proportion
/// skeleton, source bone world positions, and per-part retargeted vertex positions.
pub fn build_face_normal_proxy_context<'a, I>(
    scene: &AvatarScene,
    proportion_skeleton: &[SmdBone],
    src_bone_world_pos: &[Vec3],
    src_to_final_bone: &[i32],
    part_positions: I,
) -> FaceNormalProxyContext
where
    I: IntoIterator<Item = (&'a AvatarMeshPart, &'a [Vec3])>,
{
    let Some(head_final_id) = proportion_skeleton
        .iter()
        .find(|b| b.name.eq_ignore_ascii_case("ValveBiped.Bip01_Head1"))
        .map(|b| b.id)
    else {
        return FaceNormalProxyContext::default();
    };

    let mut eye_src_bones: HashSet<i32> = HashSet::new();
    let mut facial_detail_src_bones: HashSet<i32> = HashSet::new();
    let mut spring_or_phys_src_bones: HashSet<i32> = HashSet::new();

    let mut src_children: HashMap<usize, Vec<usize>> = HashMap::new();
    for (i, b) in scene.bones.iter().enumerate() {
        if b.parent_index >= 0 && (b.parent_index as usize) < scene.bones.len() {
            src_children
                .entry(b.parent_index as usize)
                .or_default()
                .push(i);
        }
    }

    if !scene.phys_bones.is_empty() {
        for pb in &scene.phys_bones {
            let lim_type = pb.limit_type.as_str();
            let has_explicit_limit = lim_type.eq_ignore_ascii_case("Angle")
                || lim_type.eq_ignore_ascii_case("Hinge")
                || lim_type.eq_ignore_ascii_case("Polar");
            if has_explicit_limit && pb.max_angle_x.max(pb.max_angle_z) < 1.0 {
                continue;
            }
            if pb.root_bone_index < 0 || (pb.root_bone_index as usize) >= scene.bones.len() {
                continue;
            }
            let ignore_set: HashSet<i32> = pb.ignore_bone_indices.iter().copied().collect();
            if ignore_set.contains(&pb.root_bone_index) {
                continue;
            }

            let mut visited = HashSet::new();
            let mut stack = vec![pb.root_bone_index as usize];
            while let Some(b_idx) = stack.pop() {
                if !visited.insert(b_idx) || ignore_set.contains(&(b_idx as i32)) {
                    continue;
                }
                spring_or_phys_src_bones.insert(b_idx as i32);
                if let Some(kids) = src_children.get(&b_idx) {
                    for &k in kids {
                        if !ignore_set.contains(&(k as i32)) {
                            stack.push(k);
                        }
                    }
                }
            }
        }
    }

    let mut left_eye_src: Option<usize> = None;
    let mut right_eye_src: Option<usize> = None;
    for (i, b) in scene.bones.iter().enumerate() {
        let i_i32 = i as i32;
        if b.is_spring_bone {
            spring_or_phys_src_bones.insert(i_i32);
        }

        if b.humanoid_role == HumanoidBone::LeftEye {
            left_eye_src = Some(i);
            eye_src_bones.insert(i_i32);
            facial_detail_src_bones.insert(i_i32);
        } else if b.humanoid_role == HumanoidBone::RightEye {
            right_eye_src = Some(i);
            eye_src_bones.insert(i_i32);
            facial_detail_src_bones.insert(i_i32);
        } else if b.humanoid_role == HumanoidBone::Jaw {
            facial_detail_src_bones.insert(i_i32);
        } else if !spring_or_phys_src_bones.contains(&i_i32) && is_facial_detail_bone(scene, i) {
            facial_detail_src_bones.insert(i_i32);
        }
    }

    let head_bone_pos = proportion_skeleton[head_final_id as usize].world_position();
    let (has_eye_bones, left_eye_pos, right_eye_pos) = match (left_eye_src, right_eye_src) {
        (Some(le), Some(re)) if le < src_bone_world_pos.len() && re < src_bone_world_pos.len() => {
            (true, src_bone_world_pos[le], src_bone_world_pos[re])
        }
        _ => (false, Vec3::ZERO, Vec3::ZERO),
    };

    let mut any_part_has_face_signals = false;
    let mut head_min = Vec3::splat(f32::INFINITY);
    let mut head_max = Vec3::splat(f32::NEG_INFINITY);
    let mut head_vert_count = 0usize;

    for (part, positions) in part_positions {
        if !part.blend_shapes.is_empty() {
            any_part_has_face_signals = true;
        }

        let count = part.vertices.len().min(positions.len());
        for i in 0..count {
            let pairs = part.vertices[i].weights.pairs();
            let mut rigid_head_w = 0.0f32;
            for (sb, w) in pairs {
                if w <= 1e-6 || sb < 0 || (sb as usize) >= scene.bones.len() {
                    continue;
                }
                let sbu = sb as usize;
                let role = scene.bones[sbu].humanoid_role;
                if matches!(
                    role,
                    HumanoidBone::LeftEye | HumanoidBone::RightEye | HumanoidBone::Jaw
                ) {
                    any_part_has_face_signals = true;
                }
                if !spring_or_phys_src_bones.contains(&sb)
                    && sbu < src_to_final_bone.len()
                    && src_to_final_bone[sbu] == head_final_id
                {
                    rigid_head_w += w;
                }
            }

            if rigid_head_w >= 0.5 {
                let p = positions[i];
                if (p.x - head_bone_pos.x).abs() <= 6.5
                    && (p.y - head_bone_pos.y).abs() <= 6.5
                    && p.z >= head_bone_pos.z - 1.5
                    && p.z <= head_bone_pos.z + 11.0
                {
                    head_min = head_min.min(p);
                    head_max = head_max.max(p);
                    head_vert_count += 1;
                }
            }
        }
    }

    let mut eye_disc_radius = 1.0f32;
    let (head_center, head_radius) = if has_eye_bones {
        let eye_mid = 0.5 * (left_eye_pos + right_eye_pos);
        let inter_eye = left_eye_pos.distance(right_eye_pos);
        let hr = (inter_eye * 1.45).clamp(3.2, 6.0);
        // Source forward is -Y, so skull sphere center sits behind the eyes along +Y
        let hc = Vec3::new(eye_mid.x, eye_mid.y + hr * 0.65, eye_mid.z - hr * 0.08);
        eye_disc_radius = (inter_eye * 0.44).clamp(0.75, 1.8);
        (hc, hr)
    } else if head_vert_count >= 4 {
        let span_x = head_max.x - head_min.x;
        let hr = (if span_x > 1.0 { span_x * 0.5 } else { 4.2 }).clamp(3.2, 5.8);
        let center_z = head_bone_pos.z + ((head_max.z - head_bone_pos.z) * 0.48).clamp(2.0, 5.5);
        let hc = Vec3::new(
            head_bone_pos.x,
            0.5 * (head_min.y + head_max.y) + 0.1 * hr,
            center_z,
        );
        (hc, hr)
    } else {
        (
            Vec3::new(head_bone_pos.x, head_bone_pos.y + 0.4, head_bone_pos.z + 3.0),
            4.2,
        )
    };

    FaceNormalProxyContext {
        enabled: true,
        head_final_id,
        head_sphere_center: head_center,
        head_radius,
        has_eye_bones,
        left_eye_pos,
        right_eye_pos,
        eye_disc_radius,
        any_scene_part_has_face_signals: any_part_has_face_signals,
        eye_src_bones,
        facial_detail_src_bones,
        spring_or_phys_src_bones,
    }
}

/// Returns `true` if `part` has facial blendshapes or skinning weights to Humanoid eye bones.
pub fn has_part_face_signals(part: &AvatarMeshPart, ctx: &FaceNormalProxyContext) -> bool {
    if !ctx.enabled {
        return false;
    }
    if !part.blend_shapes.is_empty() {
        return true;
    }
    if ctx.eye_src_bones.is_empty() && ctx.facial_detail_src_bones.is_empty() {
        return false;
    }

    for v in &part.vertices {
        for (sb, w) in v.weights.pairs() {
            if w <= 0.01 || sb < 0 {
                continue;
            }
            if ctx.eye_src_bones.contains(&sb) {
                return true;
            }
        }
    }
    false
}

/// Preserves 100% of artist/Unity native smooth vertex normals; only computes a geometric triangle
/// normal fallback when the input normal is degenerate (near-zero length).
pub fn resolve_preserved_or_geometric_normal(
    positions: &[Vec3],
    vertex_index: usize,
    raw_normal: Vec3,
) -> Vec3 {
    if raw_normal.length_squared() > 1e-10 {
        return raw_normal.normalize();
    }

    let tri_base = (vertex_index / 3) * 3;
    if tri_base + 2 < positions.len() {
        let face =
            (positions[tri_base + 1] - positions[tri_base]).cross(positions[tri_base + 2] - positions[tri_base]);
        if face.length_squared() > 1e-12 {
            return face.normalize();
        }
    }

    Vec3::Z
}

/// Refined anime face & eye concave normal proxy (zero mesh/material name hardcoding):
/// - Remaps recessed eyeball/sclera concave-bowl normals strongly (88%) toward soft forward-upward
///   `(-Y, +Z ~ +0.18)` so eye sockets never fall into dark shadow under overhead or flashlight lighting.
/// - Applies a gentle forward-dome uplift floor to core front-hemisphere facial skin inside the head
///   ellipsoid while preserving artist smooth shading and leaving spring hair, helmets, hoods, and
///   body geometry untouched.
pub fn remap_anime_face_or_eye_normal(
    pos: Vec3,
    raw_normal: Vec3,
    src_weights: &[(i32, f32)],
    src_to_final_bone: &[i32],
    part_has_face_signals: bool,
    ctx: &FaceNormalProxyContext,
) -> Vec3 {
    let n0 = if raw_normal.length_squared() > 1e-10 {
        raw_normal.normalize()
    } else {
        Vec3::Z
    };
    if !ctx.enabled {
        return n0;
    }
    if ctx.any_scene_part_has_face_signals && !part_has_face_signals {
        return n0;
    }

    let mut eye_weight = 0.0f32;
    let mut facial_detail_weight = 0.0f32;
    let mut rigid_head_weight = 0.0f32;
    let mut spring_weight = 0.0f32;

    for &(sb, w) in src_weights {
        if w <= 1e-6 || sb < 0 {
            continue;
        }
        if ctx.spring_or_phys_src_bones.contains(&sb) {
            spring_weight += w;
            continue;
        }
        if ctx.eye_src_bones.contains(&sb) {
            eye_weight += w;
        }
        if ctx.facial_detail_src_bones.contains(&sb) {
            facial_detail_weight += w;
        }
        if (sb as usize) < src_to_final_bone.len()
            && src_to_final_bone[sb as usize] == ctx.head_final_id
        {
            rigid_head_weight += w;
        }
    }

    // Never distort dynamic hair strands, kemono ears, or hat-strap PhysBones
    if spring_weight >= 0.25 {
        return n0;
    }

    let rel = pos - ctx.head_sphere_center;

    // 1. Eye / sclera concave bowl vertices: blend 88% toward forward-upward (-Y + +Z~0.18)
    let is_eye_bone_vert = eye_weight >= 0.25;
    let is_in_eye_socket = ctx.has_eye_bones
        && rel.y < -0.20 * ctx.head_radius
        && n0.y < 0.25
        && (pos.distance(ctx.left_eye_pos) <= ctx.eye_disc_radius
            || pos.distance(ctx.right_eye_pos) <= ctx.eye_disc_radius);

    if is_eye_bone_vert || (rigid_head_weight >= 0.50 && is_in_eye_socket) {
        let side_sign = if (pos.x - ctx.head_sphere_center.x) >= 0.0 {
            1.0
        } else {
            -1.0
        };
        let eye_target = Vec3::new(0.10 * side_sign, -0.978, 0.18).normalize();
        let blended_eye = n0.lerp(eye_target, 0.88);
        return if blended_eye.length_squared() > 1e-10 {
            blended_eye.normalize()
        } else {
            eye_target
        };
    }

    // 2. Core front-hemisphere facial skin inside head ellipsoid: gentle forward uplift floor
    if facial_detail_weight < 0.25 && rigid_head_weight < 0.50 {
        return n0;
    }
    if n0.y >= 0.25 {
        return n0;
    }
    if !part_has_face_signals && n0.y >= -0.25 {
        return n0;
    }

    let r = ctx.head_radius.max(2.5);
    if rel.y >= -0.12 * r || rel.y <= -1.35 * r {
        return n0;
    }
    if rel.x.abs() > 0.92 * r || rel.z < -0.95 * r || rel.z > 0.95 * r {
        return n0;
    }

    let ex = rel.x / (0.92 * r);
    let ey = rel.y / (1.35 * r);
    let ez = rel.z / (0.98 * r);
    let e_dist = (ex * ex + ey * ey + ez * ez).sqrt();
    let max_e_dist = if part_has_face_signals { 1.05 } else { 0.92 };
    if e_dist > max_e_dist {
        return n0;
    }

    let radial_dir = if rel.length_squared() > 1e-6 {
        rel.normalize()
    } else {
        Vec3::new(0.0, -1.0, 0.0)
    };
    let dome_n = Vec3::new(0.0, -1.0, 0.08).lerp(radial_dir, 0.45).normalize();
    let edge_fade = 1.0 - smoothstep(max_e_dist - 0.25, max_e_dist, e_dist);
    let blend = 0.45 * edge_fade;
    let blended = n0.lerp(dome_n, blend);
    if blended.length_squared() > 1e-10 {
        blended.normalize()
    } else {
        dome_n
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::{AvatarBone, AvatarVertex, BoneWeight4, SmdSkeletonParser};
    use glam::{Mat4, Quat};

    #[test]
    fn strip_blend_shape_group_prefix_keeps_vrc_and_strips_others() {
        assert_eq!(strip_blend_shape_group_prefix("vrc.v_aa"), "vrc.v_aa");
        assert_eq!(strip_blend_shape_group_prefix("VRC.blink"), "VRC.blink");
        assert_eq!(strip_blend_shape_group_prefix("Face.Blink"), "Blink");
        assert_eq!(strip_blend_shape_group_prefix("Group.Sub.笑顔"), "笑顔");
        assert_eq!(strip_blend_shape_group_prefix("  simple  "), "simple");
    }

    #[test]
    fn build_retargeted_flex_channels_prefers_non_ft_viseme_and_caps_jaw_drop() {
        let mut part = AvatarMeshPart::default();
        part.name = "Body".to_owned();
        part.vertices = vec![
            AvatarVertex {
                position: Vec3::new(0.0, 1.5, 0.05),
                normal: Vec3::new(0.0, 0.0, 1.0),
                weights: BoneWeight4::single(0),
                ..Default::default()
            },
            AvatarVertex {
                position: Vec3::new(0.02, 1.5, 0.05),
                normal: Vec3::new(0.0, 0.0, 1.0),
                weights: BoneWeight4::single(0),
                ..Default::default()
            },
        ];

        // Provide both vrc.v_aa (standard) and vrc.v_aa.FT (face tracking), plus a Japanese blink alias
        part.blend_shapes = vec![
            AvatarBlendShapeChannel {
                name: "vrc.v_aa".to_owned(),
                vertex_indices: vec![0],
                // Huge 5 cm downward delta (~1.97") to verify mouth-opening cap clamps to <= 0.256"
                position_deltas: vec![Vec3::new(0.0, -0.05, 0.0)],
                normal_deltas: vec![Vec3::ZERO],
                applied_weight: 0.0,
            },
            AvatarBlendShapeChannel {
                name: "vrc.v_aa.FT".to_owned(),
                vertex_indices: vec![0],
                position_deltas: vec![Vec3::new(0.0, -0.09, 0.0)],
                normal_deltas: vec![Vec3::ZERO],
                applied_weight: 0.0,
            },
            AvatarBlendShapeChannel {
                name: "Face.まばたき".to_owned(),
                vertex_indices: vec![1],
                position_deltas: vec![Vec3::new(0.0, -0.01, 0.0)],
                normal_deltas: vec![Vec3::ZERO],
                applied_weight: 50.0, // Half pre-baked -> remaining delta should be 50%
            },
        ];

        let mut visemes = vec![String::new(); 15];
        visemes[10] = "vrc.v_aa.FT".to_owned();
        let mapping = AvatarFacialMapping {
            viseme_mesh_name: Some("Body".to_owned()),
            viseme_blend_shapes: visemes,
            ..Default::default()
        };

        let dqs = vec![DualQuaternion::IDENTITY];
        let channels = build_retargeted_flex_channels(&part, Some(&mapping), &dqs, 1.0, false);

        assert_eq!(channels.len(), 2);
        let jaw = channels.iter().find(|c| c.name == "jaw_drop").expect("jaw_drop");
        assert_eq!(
            jaw.source_blend_shape_name, "vrc.v_aa",
            "should prefer standard vrc.v_aa over vrc.v_aa.FT"
        );
        // Estimated head height = 8.0", cap = 8.0 * 0.032 = 0.256"
        assert!(
            (-jaw.position_deltas[0].z - 0.256).abs() < 1e-3,
            "expected downward jaw_drop capped to 0.256\", got {}",
            -jaw.position_deltas[0].z
        );

        let blink = channels.iter().find(|c| c.name == "blink").expect("blink");
        assert_eq!(blink.source_blend_shape_name, "Face.まばたき");
        // 0.01m * 39.37008 * 0.5 remaining = 0.19685"
        let expected_blink = 0.01 * 39.37008 * 0.5;
        assert!(
            (-blink.position_deltas[0].z - expected_blink).abs() < 1e-3,
            "expected half-remaining blink delta {expected_blink}, got {}",
            -blink.position_deltas[0].z
        );
    }

    #[test]
    fn build_retargeted_flex_channels_rotates_deltas_by_dqs_real_quaternion() {
        let mut part = AvatarMeshPart::default();
        part.name = "Face".to_owned();
        part.vertices = vec![AvatarVertex {
            position: Vec3::ZERO,
            normal: Vec3::Z,
            weights: BoneWeight4::single(0),
            ..Default::default()
        }];
        part.blend_shapes = vec![AvatarBlendShapeChannel {
            name: "Blink".to_owned(),
            vertex_indices: vec![0],
            position_deltas: vec![Vec3::new(0.01, 0.0, 0.0)],
            normal_deltas: vec![Vec3::new(0.0, 0.0, 1.0)],
            applied_weight: 0.0,
        }];

        // Rotate +90 deg around Source +Z: +X -> +Y, -Y -> +X
        let rot = Quat::from_rotation_z(std::f32::consts::FRAC_PI_2);
        let dqs = vec![DualQuaternion::from_rotation_translation(rot, Vec3::new(10.0, 20.0, 30.0))];

        let channels = build_retargeted_flex_channels(&part, None, &dqs, 1.0, false);
        assert_eq!(channels.len(), 1);
        let dp = channels[0].position_deltas[0];
        let dn = channels[0].normal_deltas[0];
        // Source delta before rot was (+0.3937, 0, 0) -> after +90 deg Z rot -> (0, +0.3937, 0)
        assert!(dp.x.abs() < 1e-3);
        assert!((dp.y - 0.3937008).abs() < 1e-3);
        // Normal delta raw (0, 0, 1) -> Source (0, -1, 0) -> after +90 deg Z rot -> (+1, 0, 0)
        assert!((dn.x - 1.0).abs() < 1e-4);
        assert!(dn.y.abs() < 1e-4);
    }

    #[test]
    fn face_normal_proxy_uplifts_recessed_eye_and_protects_spring_hair() {
        let mut scene = AvatarScene::default();
        scene.bones = vec![
            AvatarBone {
                index: 0,
                parent_index: -1,
                name: "Head".to_owned(),
                world_matrix: Mat4::from_translation(Vec3::new(0.0, 1.5, 0.0)),
                humanoid_role: HumanoidBone::Head,
                ..Default::default()
            },
            AvatarBone {
                index: 1,
                parent_index: 0,
                name: "Eye_L".to_owned(),
                world_matrix: Mat4::from_translation(Vec3::new(0.03, 1.58, 0.08)),
                humanoid_role: HumanoidBone::LeftEye,
                ..Default::default()
            },
            AvatarBone {
                index: 2,
                parent_index: 0,
                name: "Eye_R".to_owned(),
                world_matrix: Mat4::from_translation(Vec3::new(-0.03, 1.58, 0.08)),
                humanoid_role: HumanoidBone::RightEye,
                ..Default::default()
            },
            AvatarBone {
                index: 3,
                parent_index: 0,
                name: "HairFront".to_owned(),
                world_matrix: Mat4::from_translation(Vec3::new(0.0, 1.62, 0.09)),
                is_spring_bone: true,
                ..Default::default()
            },
        ];

        let mut skel = vec![SmdBone {
            id: 0,
            name: "ValveBiped.Bip01_Head1".to_owned(),
            parent_id: -1,
            local_position: Vec3::new(0.0, 0.0, 60.0),
            ..Default::default()
        }];
        SmdSkeletonParser::recompute_world_matrices(&mut skel);

        let src_world_pos = vec![
            Vec3::new(0.0, 0.0, 60.0),
            Vec3::new(1.2, -3.2, 63.0),
            Vec3::new(-1.2, -3.2, 63.0),
            Vec3::new(0.0, -3.5, 64.5),
        ];
        let src_to_final = vec![0, 0, 0, 0];

        let mut face_part = AvatarMeshPart::default();
        face_part.vertices = vec![AvatarVertex {
            position: Vec3::ZERO,
            normal: Vec3::Y,
            weights: BoneWeight4::single(1),
            ..Default::default()
        }];
        let face_positions = vec![Vec3::new(1.2, -3.2, 63.0)];

        let ctx = build_face_normal_proxy_context(
            &scene,
            &skel,
            &src_world_pos,
            &src_to_final,
            std::iter::once((&face_part, face_positions.as_slice())),
        );
        assert!(ctx.enabled);
        assert!(ctx.has_eye_bones);
        assert!(has_part_face_signals(&face_part, &ctx));

        // 1. Recessed downward-pointing eye normal should be lifted strongly toward (-Y, +Z~0.18)
        let recessed_eye_n = Vec3::new(0.0, -0.3, -0.95).normalize();
        let remapped_eye = remap_anime_face_or_eye_normal(
            Vec3::new(1.2, -3.2, 63.0),
            recessed_eye_n,
            &[(1, 1.0)],
            &src_to_final,
            true,
            &ctx,
        );
        assert!(
            remapped_eye.y < -0.85 && remapped_eye.z > 0.0,
            "recessed eye normal should uplift forward-upward, got {:?}",
            remapped_eye
        );

        // 2. Spring hair bone vertex MUST be left 100% untouched
        let hair_n = Vec3::new(0.4, -0.2, -0.89).normalize();
        let remapped_hair = remap_anime_face_or_eye_normal(
            Vec3::new(0.0, -3.5, 64.5),
            hair_n,
            &[(3, 1.0)],
            &src_to_final,
            true,
            &ctx,
        );
        assert!(
            (remapped_hair - hair_n).length() < 1e-5,
            "spring hair normal must remain untouched"
        );
    }
}
