//! Geometry culling, zero-scale subtree sanitization, and 1st-person viewmodel sleeve/glove
//! post-processing for the VRChat-to-L4D2 avatar retargeting pipeline.
//!
//! Responsibilities:
//! - Zero-scale hidden bone subtree triangle removal, weight stripping/renormalization, and
//!   blendshape index remapping ([`sanitize_zero_scale_bone_geometry`], re-exporting
//!   [`detect_zero_scale_bone_subtrees`]).
//! - 5-ray 22-degree cone occluded inner-body skin culling with uniform 3D grid acceleration,
//!   interior pinhole denoising (< 20 tris), and pure 3-ring surface topological safety erosion
//!   ([`identify_humanoid_body_skin_candidate_parts`], [`cull_occluded_body_skin_parts`],
//!   [`cull_occluded_body_skin_triangles`]).
//! - 1st-person viewmodel (`v_arms`) geometry passes: topological shell partitioning
//!   ([`partition_topological_shells`]), sleeve-enclosed inner-arm culling
//!   ([`cull_sleeve_covered_inner_arm_triangles`]), extreme giant-sleeve safety flare clamp
//!   ([`compress_excessive_first_person_sleeve_flare`]), recessed multi-bone conformal proximal
//!   boundary capping ([`cap_proximal_arm_open_boundaries`]), and opaque outer-glove inner-skin
//!   culling & boundary insetting ([`cull_covered_glove_inner_skin_triangles`]).
//! - T-Pose -> A-Pose lateral upper-arm / off-shoulder sleeve straddle weight coherence
//!   ([`build_lateral_sleeve_coherence_context`], [`should_skip_lateral_sleeve_coherence`],
//!   [`apply_lateral_sleeve_coherent_weights`]).

use std::collections::{BTreeMap, HashMap, HashSet, VecDeque};
use std::f32::consts::PI;

use glam::{Vec2, Vec3};

use crate::exporters::RetargetedVertex;
use crate::models::{
    AvatarBlendShapeChannel, AvatarBone, AvatarMaterial, AvatarMeshPart, AvatarScene,
    AvatarSubMesh, AvatarVertex, BoneWeight4, HumanoidBone, MaterialAlphaMode, PartExportMode,
    SmdBone,
};
use crate::retarget::arms::build_virtual_limb_driver_map;
use crate::retarget::bones::create_top3_normalized_vertex;
pub use crate::retarget::physbone::detect_zero_scale_bone_subtrees;
use crate::retarget::{build_bone_name_map, find_bone_by_name};

/// Default minimum vertex count for a mesh part to qualify as a full humanoid body-skin candidate.
pub const DEFAULT_MIN_BODY_SKIN_CANDIDATE_VERTICES: usize = 3000;

/// Single collected 1st-person viewmodel arm triangle in Source Engine inches (Z-up).
#[derive(Debug, Clone, Copy)]
pub struct VmArmTriangle {
    pub material_index: i32,
    pub is_opaque: bool,
    pub is_left: bool,
    pub v0: RetargetedVertex,
    pub v1: RetargetedVertex,
    pub v2: RetargetedVertex,
}

#[derive(Debug, Clone, Copy)]
struct OccluderTri {
    v0: Vec3,
    edge1: Vec3,
    edge2: Vec3,
}

// -------------------------------------------------------------------------
// Zero-scale hidden bone subtree geometry sanitization
// -------------------------------------------------------------------------

#[inline]
fn zero_scale_weight_sum(bw: &BoneWeight4, zero_mask: &[bool]) -> f32 {
    let mut sum = 0.0f32;
    if bw.weight0 > 1e-6 && (bw.bone0 as usize) < zero_mask.len() && zero_mask[bw.bone0 as usize] {
        sum += bw.weight0;
    }
    if bw.weight1 > 1e-6 && (bw.bone1 as usize) < zero_mask.len() && zero_mask[bw.bone1 as usize] {
        sum += bw.weight1;
    }
    if bw.weight2 > 1e-6 && (bw.bone2 as usize) < zero_mask.len() && zero_mask[bw.bone2 as usize] {
        sum += bw.weight2;
    }
    if bw.weight3 > 1e-6 && (bw.bone3 as usize) < zero_mask.len() && zero_mask[bw.bone3 as usize] {
        sum += bw.weight3;
    }
    sum
}

#[inline]
fn strip_and_renormalize_zero_scale_weights(bw: &BoneWeight4, zero_mask: &[bool]) -> BoneWeight4 {
    let mut b0 = bw.bone0;
    let mut b1 = bw.bone1;
    let mut b2 = bw.bone2;
    let mut b3 = bw.bone3;
    let mut w0 = bw.weight0;
    let mut w1 = bw.weight1;
    let mut w2 = bw.weight2;
    let mut w3 = bw.weight3;

    if (b0 as usize) < zero_mask.len() && zero_mask[b0 as usize] {
        b0 = 0;
        w0 = 0.0;
    }
    if (b1 as usize) < zero_mask.len() && zero_mask[b1 as usize] {
        b1 = 0;
        w1 = 0.0;
    }
    if (b2 as usize) < zero_mask.len() && zero_mask[b2 as usize] {
        b2 = 0;
        w2 = 0.0;
    }
    if (b3 as usize) < zero_mask.len() && zero_mask[b3 as usize] {
        b3 = 0;
        w3 = 0.0;
    }

    let rem = w0 + w1 + w2 + w3;
    if rem > 1e-6 {
        let inv = 1.0 / rem;
        w0 *= inv;
        w1 *= inv;
        w2 *= inv;
        w3 *= inv;
    }

    BoneWeight4 {
        bone0: b0,
        bone1: b1,
        bone2: b2,
        bone3: b3,
        weight0: w0,
        weight1: w1,
        weight2: w2,
        weight3: w3,
    }
}

/// Drops triangles where any vertex is `>= 50%` weighted to a zero-scale bone subtree, strips and
/// renormalizes residual `< 50%` zero-scale weights on surviving vertices, compacts `sub_meshes`,
/// and remaps `blend_shapes` vertex indices.
///
/// Returns `None` if no vertex in `part` references a zero-scale bone (fast path without cloning).
pub fn sanitize_zero_scale_bone_geometry(
    part: &AvatarMeshPart,
    is_zero_scale_bone: &[bool],
) -> Option<AvatarMeshPart> {
    if is_zero_scale_bone.is_empty() || part.vertices.len() < 3 {
        return None;
    }
    if !is_zero_scale_bone.iter().any(|&z| z) {
        return None;
    }

    // Fast path: check if any vertex in this part references a zero-scale bone
    let touches_zero_bone = part
        .vertices
        .iter()
        .any(|v| zero_scale_weight_sum(&v.weights, is_zero_scale_bone) > 0.0);
    if !touches_zero_bone {
        return None;
    }

    let vert_count = part.vertices.len();
    let mut cleaned = AvatarMeshPart {
        name: part.name.clone(),
        source_node_index: part.source_node_index,
        default_active: part.default_active,
        blend_shapes_pre_baked_into_vertices: part.blend_shapes_pre_baked_into_vertices,
        intact_1p_mesh: part.intact_1p_mesh.clone(),
        vertices: Vec::with_capacity(vert_count),
        sub_meshes: Vec::with_capacity(part.sub_meshes.len()),
        blend_shapes: Vec::with_capacity(part.blend_shapes.len()),
        ..Default::default()
    };

    let mut old_to_new_vertex = vec![-1i32; vert_count];

    for sm in &part.sub_meshes {
        let new_start = cleaned.vertices.len();
        let start = sm.start_vertex;
        let end = vert_count.min(sm.start_vertex.saturating_add(sm.vertex_count));
        let mut vi = start;
        while vi + 2 < end {
            let mut v0 = part.vertices[vi];
            let mut v1 = part.vertices[vi + 1];
            let mut v2 = part.vertices[vi + 2];

            let z0 = zero_scale_weight_sum(&v0.weights, is_zero_scale_bone);
            let z1 = zero_scale_weight_sum(&v1.weights, is_zero_scale_bone);
            let z2 = zero_scale_weight_sum(&v2.weights, is_zero_scale_bone);

            // Drop any triangle where any vertex is >= 50% weighted to a zero-scale hidden bone subtree
            if z0 >= 0.50 || z1 >= 0.50 || z2 >= 0.50 {
                vi += 3;
                continue;
            }

            if z0 > 0.0 {
                v0.weights = strip_and_renormalize_zero_scale_weights(&v0.weights, is_zero_scale_bone);
            }
            if z1 > 0.0 {
                v1.weights = strip_and_renormalize_zero_scale_weights(&v1.weights, is_zero_scale_bone);
            }
            if z2 > 0.0 {
                v2.weights = strip_and_renormalize_zero_scale_weights(&v2.weights, is_zero_scale_bone);
            }

            let dst_base = cleaned.vertices.len() as i32;
            old_to_new_vertex[vi] = dst_base;
            old_to_new_vertex[vi + 1] = dst_base + 1;
            old_to_new_vertex[vi + 2] = dst_base + 2;
            cleaned.vertices.push(v0);
            cleaned.vertices.push(v1);
            cleaned.vertices.push(v2);

            vi += 3;
        }

        let new_count = cleaned.vertices.len() - new_start;
        if new_count > 0 {
            cleaned.sub_meshes.push(AvatarSubMesh {
                material_index: sm.material_index,
                start_vertex: new_start,
                vertex_count: new_count,
            });
        }
    }

    remap_blend_shapes(&part.blend_shapes, &old_to_new_vertex, &mut cleaned.blend_shapes);
    Some(cleaned)
}

fn remap_blend_shapes(
    source_blend_shapes: &[AvatarBlendShapeChannel],
    old_to_new_vertex: &[i32],
    out: &mut Vec<AvatarBlendShapeChannel>,
) {
    for bs in source_blend_shapes {
        if bs.vertex_indices.is_empty() {
            continue;
        }
        let mut new_indices = Vec::with_capacity(bs.vertex_indices.len());
        let mut new_pos = Vec::with_capacity(bs.vertex_indices.len());
        let mut new_nrm = Vec::with_capacity(bs.vertex_indices.len());
        for (k, &old_vi) in bs.vertex_indices.iter().enumerate() {
            if old_vi < 0 || (old_vi as usize) >= old_to_new_vertex.len() {
                continue;
            }
            let new_vi = old_to_new_vertex[old_vi as usize];
            if new_vi < 0 {
                continue;
            }

            new_indices.push(new_vi);
            new_pos.push(bs.position_deltas.get(k).copied().unwrap_or(Vec3::ZERO));
            new_nrm.push(bs.normal_deltas.get(k).copied().unwrap_or(Vec3::ZERO));
        }

        if !new_indices.is_empty() {
            out.push(AvatarBlendShapeChannel {
                name: bs.name.clone(),
                vertex_indices: new_indices,
                position_deltas: new_pos,
                normal_deltas: new_nrm,
                applied_weight: bs.applied_weight,
            });
        }
    }
}

// -------------------------------------------------------------------------
// 5-Ray Cone Occluded Inner-Body Skin Culling + Pinhole Denoising + 3-Ring Safety Erosion
// -------------------------------------------------------------------------

/// Resolves each source bone to the nearest ancestor (including itself) with a non-`None`
/// `HumanoidBone` role, walking up to 64 hops.
pub fn build_nearest_humanoid_role_map(bones: &[AvatarBone]) -> Vec<HumanoidBone> {
    let mut map = vec![HumanoidBone::None; bones.len()];
    for i in 0..bones.len() {
        let mut cur = i as i32;
        let mut guard = 0usize;
        while cur >= 0 && (cur as usize) < bones.len() && guard < 64 {
            guard += 1;
            let cu = cur as usize;
            if bones[cu].humanoid_role != HumanoidBone::None {
                map[i] = bones[cu].humanoid_role;
                break;
            }
            cur = bones[cu].parent_index;
        }
    }
    map
}

/// Returns `true` when `mat` is strictly opaque (never cutout/translucent or alpha-tested).
#[inline]
pub fn is_strictly_opaque_material(mat: Option<&AvatarMaterial>) -> bool {
    let Some(mat) = mat else {
        return false;
    };
    mat.alpha_mode == MaterialAlphaMode::Opaque
        && !mat.force_alpha_test
        && (mat.has_explicit_unity_material || mat.base_color.w >= 0.98)
}

#[inline]
fn is_torso_role(r: HumanoidBone) -> bool {
    matches!(
        r,
        HumanoidBone::Hips | HumanoidBone::Spine | HumanoidBone::Chest | HumanoidBone::UpperChest
    )
}

#[inline]
fn is_arm_role(r: HumanoidBone) -> bool {
    matches!(
        r,
        HumanoidBone::LeftShoulder
            | HumanoidBone::RightShoulder
            | HumanoidBone::LeftUpperArm
            | HumanoidBone::RightUpperArm
            | HumanoidBone::LeftLowerArm
            | HumanoidBone::RightLowerArm
    )
}

#[inline]
fn is_upper_leg_role(r: HumanoidBone) -> bool {
    matches!(r, HumanoidBone::LeftUpperLeg | HumanoidBone::RightUpperLeg)
}

#[inline]
fn is_lower_leg_or_foot_role(r: HumanoidBone) -> bool {
    matches!(
        r,
        HumanoidBone::LeftLowerLeg
            | HumanoidBone::RightLowerLeg
            | HumanoidBone::LeftFoot
            | HumanoidBone::RightFoot
            | HumanoidBone::LeftToes
            | HumanoidBone::RightToes
    )
}

#[inline]
fn is_hand_or_finger_role(r: HumanoidBone) -> bool {
    matches!(
        r,
        HumanoidBone::LeftHand
            | HumanoidBone::RightHand
            | HumanoidBone::LeftThumbProximal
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
fn is_head_role(r: HumanoidBone) -> bool {
    matches!(
        r,
        HumanoidBone::Head | HumanoidBone::Jaw | HumanoidBone::LeftEye | HumanoidBone::RightEye
    )
}

#[inline]
fn is_protected_body_skin_role(r: HumanoidBone) -> bool {
    is_head_role(r)
        || is_hand_or_finger_role(r)
        || matches!(
            r,
            HumanoidBone::LeftFoot
                | HumanoidBone::RightFoot
                | HumanoidBone::LeftToes
                | HumanoidBone::RightToes
        )
}

#[inline]
fn is_protected_body_skin_vertex(weights: &BoneWeight4, nearest_role: &[HumanoidBone]) -> bool {
    let mut protected_w = 0.0f32;
    let mut neck_w = 0.0f32;
    for (b_idx, w) in weights.pairs() {
        if w <= 1e-5 || b_idx < 0 || (b_idx as usize) >= nearest_role.len() {
            continue;
        }
        let r = nearest_role[b_idx as usize];
        if is_protected_body_skin_role(r) {
            protected_w += w;
        } else if r == HumanoidBone::Neck {
            neck_w += w;
        }
    }
    protected_w > 0.05 || neck_w > 0.35
}

#[inline]
fn is_head_dominated_triangle(
    w0: &BoneWeight4,
    w1: &BoneWeight4,
    w2: &BoneWeight4,
    nearest_role: &[HumanoidBone],
) -> bool {
    let head_weight = |bw: &BoneWeight4| -> f32 {
        let mut s = 0.0f32;
        for (b_idx, w) in bw.pairs() {
            if b_idx >= 0
                && (b_idx as usize) < nearest_role.len()
                && is_head_role(nearest_role[b_idx as usize])
            {
                s += w;
            }
        }
        s
    };
    head_weight(w0) + head_weight(w1) + head_weight(w2) > 1.5
}

/// Pure skinning-weight check replacing material-name heuristics: returns `true` when a submesh is
/// dominated by Head/Eye/Jaw/Neck vertices or spring/PhysBone accessory bones rather than
/// torso/limb body skin.
fn is_non_body_skin_submesh_by_weights(
    verts: &[AvatarVertex],
    sm: &AvatarSubMesh,
    nearest_role: &[HumanoidBone],
    bones: &[AvatarBone],
) -> bool {
    let start = sm.start_vertex;
    let end = verts.len().min(sm.start_vertex.saturating_add(sm.vertex_count));
    if end <= start {
        return true;
    }
    let total = end - start;

    let mut head_verts = 0usize;
    let mut spring_verts = 0usize;
    for v in &verts[start..end] {
        let mut head_w = 0.0f32;
        let mut spring_w = 0.0f32;
        for (b, w) in v.weights.pairs() {
            if w <= 1e-5 || b < 0 || (b as usize) >= nearest_role.len() {
                continue;
            }
            let bu = b as usize;
            let r = nearest_role[bu];
            if is_head_role(r) || r == HumanoidBone::Neck {
                head_w += w;
            }
            if bu < bones.len() && bones[bu].is_spring_bone {
                spring_w += w;
            }
        }
        if head_w >= 0.45 {
            head_verts += 1;
        }
        if spring_w >= 0.50 {
            spring_verts += 1;
        }
    }

    (head_verts as f32 / total as f32) >= 0.40 || (spring_verts as f32 / total as f32) >= 0.50
}

pub fn is_humanoid_body_skin_candidate_part(
    part: &AvatarMeshPart,
    nearest_role: &[HumanoidBone],
    min_candidate_vertices: usize,
) -> bool {
    if part.vertices.len() <= min_candidate_vertices {
        return false;
    }

    let mut has_torso = false;
    let mut has_arm = false;
    let mut has_lower_leg_or_foot = false;

    let step = (part.vertices.len() / 6000).max(1);
    let mut i = 0usize;
    while i < part.vertices.len() {
        for (b_idx, w) in part.vertices[i].weights.pairs() {
            if w < 0.10 || b_idx < 0 || (b_idx as usize) >= nearest_role.len() {
                continue;
            }
            let r = nearest_role[b_idx as usize];
            if is_torso_role(r) {
                has_torso = true;
            } else if is_arm_role(r) {
                has_arm = true;
            } else if is_lower_leg_or_foot_role(r) {
                has_lower_leg_or_foot = true;
            }
        }
        if has_torso && has_arm && has_lower_leg_or_foot {
            return true;
        }
        i += step;
    }

    has_torso && has_arm && has_lower_leg_or_foot
}

fn is_opaque_clothing_occluder_part(
    scene: &AvatarScene,
    part: &AvatarMeshPart,
    nearest_role: &[HumanoidBone],
) -> bool {
    let has_opaque_submesh = part.sub_meshes.iter().any(|sm| {
        let mat = scene.materials.iter().find(|m| m.index == sm.material_index);
        is_strictly_opaque_material(mat)
    });
    if !has_opaque_submesh {
        return false;
    }

    let mut total_w = 0.0f32;
    let mut torso_or_limb_w = 0.0f32;
    let mut head_w = 0.0f32;
    let step = (part.vertices.len() / 4000).max(1);
    let mut i = 0usize;
    while i < part.vertices.len() {
        for (b_idx, w) in part.vertices[i].weights.pairs() {
            if w <= 1e-5 || b_idx < 0 || (b_idx as usize) >= nearest_role.len() {
                continue;
            }
            total_w += w;
            let r = nearest_role[b_idx as usize];
            if is_torso_role(r) || is_arm_role(r) || is_upper_leg_role(r) || is_lower_leg_or_foot_role(r)
            {
                torso_or_limb_w += w;
            } else if is_head_role(r) {
                head_w += w;
            }
        }
        i += step;
    }

    total_w > 1e-3 && torso_or_limb_w >= total_w * 0.25 && head_w < total_w * 0.45
}

#[inline]
fn ray_intersects_triangle_two_sided(
    origin: Vec3,
    dir: Vec3,
    tri: &OccluderTri,
    min_dist: f32,
    max_dist: f32,
) -> bool {
    let h = dir.cross(tri.edge2);
    let a = tri.edge1.dot(h);
    if a.abs() < 1e-8 {
        return false;
    }

    let f = 1.0 / a;
    let s = origin - tri.v0;
    let u = f * s.dot(h);
    if !(-1e-4..=1.0001).contains(&u) {
        return false;
    }

    let q = s.cross(tri.edge1);
    let v = f * dir.dot(q);
    if v < -1e-4 || u + v > 1.0001 {
        return false;
    }

    let t = f * tri.edge2.dot(q);
    t >= min_dist && t <= max_dist
}

/// Identifies indices (into `parts`) of `AlwaysVisible` full-body humanoid skin candidate meshes.
pub fn identify_humanoid_body_skin_candidate_parts(
    scene: &AvatarScene,
    parts: &[(&AvatarMeshPart, PartExportMode)],
    min_candidate_vertices: usize,
) -> HashSet<usize> {
    let mut result = HashSet::new();
    if scene.bones.is_empty() || parts.is_empty() {
        return result;
    }

    let nearest_humanoid_role = build_nearest_humanoid_role_map(&scene.bones);
    for (i, &(part, mode)) in parts.iter().enumerate() {
        if mode != PartExportMode::AlwaysVisible || part.vertices.len() < 3 {
            continue;
        }
        if is_humanoid_body_skin_candidate_part(part, &nearest_humanoid_role, min_candidate_vertices)
        {
            result.insert(i);
        }
    }
    result
}

/// Evaluates all `AlwaysVisible` full-body humanoid skin candidate parts against sibling
/// `AlwaysVisible` opaque clothing occluders, returning a map from original index in `parts` to
/// the newly filtered `AvatarMeshPart` for every part that had triangles culled.
pub fn cull_occluded_body_skin_parts(
    scene: &AvatarScene,
    parts: &[(&AvatarMeshPart, PartExportMode)],
    min_candidate_vertices: usize,
) -> HashMap<usize, AvatarMeshPart> {
    let mut result = HashMap::new();
    if scene.bones.is_empty() || parts.len() < 2 {
        return result;
    }

    let nearest_humanoid_role = build_nearest_humanoid_role_map(&scene.bones);
    let always_visible_indices: Vec<usize> = parts
        .iter()
        .enumerate()
        .filter(|&(_, &(part, mode))| mode == PartExportMode::AlwaysVisible && part.vertices.len() >= 3)
        .map(|(idx, _)| idx)
        .collect();

    if always_visible_indices.len() < 2 {
        return result;
    }

    for &i in &always_visible_indices {
        let candidate = parts[i].0;
        if !is_humanoid_body_skin_candidate_part(
            candidate,
            &nearest_humanoid_role,
            min_candidate_vertices,
        ) {
            continue;
        }

        let mut occluder_parts = Vec::with_capacity(always_visible_indices.len() - 1);
        for &j in &always_visible_indices {
            if j == i {
                continue;
            }
            let other = parts[j].0;
            if is_opaque_clothing_occluder_part(scene, other, &nearest_humanoid_role) {
                occluder_parts.push(other);
            }
        }

        if occluder_parts.is_empty() {
            continue;
        }

        if let Some(culled) = cull_occluded_body_skin_triangles(
            scene,
            candidate,
            &occluder_parts,
            Some(&nearest_humanoid_role),
        ) {
            result.insert(i, culled);
        }
    }

    result
}

/// Culls occluded inner-body skin triangles on `body_part` that are covered by opaque clothing
/// triangles from `occluder_parts` using a 5-ray 22-degree cone query, interior pinhole denoising
/// (`< 20` connected triangles), and 3-ring surface topological safety erosion.
///
/// Returns `None` if no triangles are removed (or if all triangles would be removed).
pub fn cull_occluded_body_skin_triangles(
    scene: &AvatarScene,
    body_part: &AvatarMeshPart,
    occluder_parts: &[&AvatarMeshPart],
    precomputed_nearest_role: Option<&[HumanoidBone]>,
) -> Option<AvatarMeshPart> {
    let vert_count = body_part.vertices.len();
    let tri_count = vert_count / 3;
    if tri_count == 0 || occluder_parts.is_empty() || scene.bones.is_empty() {
        return None;
    }

    let owned_roles;
    let nearest_role: &[HumanoidBone] = match precomputed_nearest_role {
        Some(r) => r,
        None => {
            owned_roles = build_nearest_humanoid_role_map(&scene.bones);
            &owned_roles
        }
    };

    // 1. Collect opaque clothing occluder triangles and index into a uniform 3D spatial grid (cell_size = 0.04m)
    const CELL_SIZE: f32 = 0.04;
    const INV_CELL_SIZE: f32 = 1.0 / CELL_SIZE;
    const RAY_ORIGIN_OFFSET: f32 = 0.0004;
    const MIN_RAY_DIST: f32 = 0.0002;
    const MAX_RAY_DIST: f32 = 0.08;
    const COS_CONE: f32 = 0.92718385; // cos(22 deg)
    const SIN_CONE: f32 = 0.37460659; // sin(22 deg)
    const PINHOLE_MAX_TRIS: usize = 20;
    const SAFETY_RINGS: usize = 3;

    let mut occluder_tris: Vec<OccluderTri> = Vec::with_capacity(4096);
    let mut grid: HashMap<(i32, i32, i32), Vec<usize>> = HashMap::with_capacity(4096);
    let mut mat_by_index: HashMap<i32, &AvatarMaterial> = HashMap::with_capacity(scene.materials.len());
    for m in &scene.materials {
        mat_by_index.insert(m.index, m);
    }

    for &o_part in occluder_parts {
        let o_verts = &o_part.vertices;
        for sm in &o_part.sub_meshes {
            let mat = mat_by_index.get(&sm.material_index).copied();
            if !is_strictly_opaque_material(mat) {
                continue;
            }

            let start = sm.start_vertex;
            let end = o_verts.len().min(sm.start_vertex.saturating_add(sm.vertex_count));
            let mut vi = start;
            while vi + 2 < end {
                let v0 = o_verts[vi];
                let v1 = o_verts[vi + 1];
                let v2 = o_verts[vi + 2];

                // Never let head/hair-weighted triangles act as body clothing occluders
                if is_head_dominated_triangle(&v0.weights, &v1.weights, &v2.weights, nearest_role) {
                    vi += 3;
                    continue;
                }

                let e1 = v1.position - v0.position;
                let e2 = v2.position - v0.position;
                if e1.cross(e2).length_squared() <= 1e-12 {
                    vi += 3;
                    continue;
                }

                let ot_id = occluder_tris.len();
                occluder_tris.push(OccluderTri {
                    v0: v0.position,
                    edge1: e1,
                    edge2: e2,
                });

                let mn = v0.position.min(v1.position.min(v2.position));
                let mx = v0.position.max(v1.position.max(v2.position));
                let x0 = (mn.x * INV_CELL_SIZE).floor() as i32;
                let x1 = (mx.x * INV_CELL_SIZE).floor() as i32;
                let y0 = (mn.y * INV_CELL_SIZE).floor() as i32;
                let y1 = (mx.y * INV_CELL_SIZE).floor() as i32;
                let z0 = (mn.z * INV_CELL_SIZE).floor() as i32;
                let z1 = (mx.z * INV_CELL_SIZE).floor() as i32;

                for gx in x0..=x1 {
                    for gy in y0..=y1 {
                        for gz in z0..=z1 {
                            grid.entry((gx, gy, gz)).or_default().push(ot_id);
                        }
                    }
                }

                vi += 3;
            }
        }
    }

    if occluder_tris.is_empty() {
        return None;
    }

    // 2. Identify eligible skin submesh triangles on the candidate body mesh using pure skinning-weight
    //    anatomy (zero material-name string heuristics): exclude submeshes dominated by Head/Face/Eye or spring bones.
    let mut tri_eligible = vec![false; tri_count];
    let body_verts = &body_part.vertices;
    for sm in &body_part.sub_meshes {
        let mat = mat_by_index.get(&sm.material_index).copied();
        if !is_strictly_opaque_material(mat)
            || is_non_body_skin_submesh_by_weights(body_verts, sm, nearest_role, &scene.bones)
        {
            continue;
        }

        let start = sm.start_vertex;
        let end = body_verts.len().min(sm.start_vertex.saturating_add(sm.vertex_count));
        let mut vi = start;
        while vi + 2 < end {
            let t = vi / 3;
            if t < tri_count {
                tri_eligible[t] = true;
            }
            vi += 3;
        }
    }

    // 3. Evaluate 5-ray cone occlusion on each eligible, non-protected body skin triangle
    let mut raw_covered = vec![false; tri_count];
    let mut protected_tri = vec![false; tri_count];
    let mut raw_covered_count = 0usize;

    let mut tested_mark = vec![0u32; occluder_tris.len()];
    let mut ray_stamp = 0u32;

    let mut ray_hits_occluder = |origin: Vec3, dir: Vec3| -> bool {
        ray_stamp = ray_stamp.wrapping_add(1);
        if ray_stamp == 0 {
            tested_mark.fill(0);
            ray_stamp = 1;
        }
        let end_pt = origin + dir * MAX_RAY_DIST;
        let mn = origin.min(end_pt);
        let mx = origin.max(end_pt);
        let x0 = (mn.x * INV_CELL_SIZE).floor() as i32;
        let x1 = (mx.x * INV_CELL_SIZE).floor() as i32;
        let y0 = (mn.y * INV_CELL_SIZE).floor() as i32;
        let y1 = (mx.y * INV_CELL_SIZE).floor() as i32;
        let z0 = (mn.z * INV_CELL_SIZE).floor() as i32;
        let z1 = (mx.z * INV_CELL_SIZE).floor() as i32;

        for gx in x0..=x1 {
            for gy in y0..=y1 {
                for gz in z0..=z1 {
                    let Some(bucket) = grid.get(&(gx, gy, gz)) else {
                        continue;
                    };
                    for &ot_id in bucket {
                        if tested_mark[ot_id] == ray_stamp {
                            continue;
                        }
                        tested_mark[ot_id] = ray_stamp;

                        if ray_intersects_triangle_two_sided(
                            origin,
                            dir,
                            &occluder_tris[ot_id],
                            MIN_RAY_DIST,
                            MAX_RAY_DIST,
                        ) {
                            return true;
                        }
                    }
                }
            }
        }
        false
    };

    for t in 0..tri_count {
        if !tri_eligible[t] {
            continue;
        }

        let vi = t * 3;
        let v0 = body_verts[vi];
        let v1 = body_verts[vi + 1];
        let v2 = body_verts[vi + 2];

        // Absolute protection zone: head/jaw/eyes/hands/fingers/feet/toes > 0.05 or neck > 0.35
        if is_protected_body_skin_vertex(&v0.weights, nearest_role)
            || is_protected_body_skin_vertex(&v1.weights, nearest_role)
            || is_protected_body_skin_vertex(&v2.weights, nearest_role)
        {
            protected_tri[t] = true;
            continue;
        }

        let c = (v0.position + v1.position + v2.position) * (1.0 / 3.0);
        let geo_n = (v1.position - v0.position).cross(v2.position - v0.position);
        let geo_len_sq = geo_n.length_squared();
        let avg_vert_n = v0.normal + v1.normal + v2.normal;
        let mut n = if geo_len_sq > 1e-12 {
            let mut gn = geo_n / geo_len_sq.sqrt();
            if avg_vert_n.length_squared() > 1e-8 && gn.dot(avg_vert_n) < 0.0 {
                gn = -gn;
            }
            gn
        } else if avg_vert_n.length_squared() > 1e-8 {
            avg_vert_n.normalize()
        } else {
            continue;
        };
        if !n.is_finite() {
            continue;
        }
        n = n.normalize_or_zero();
        if n == Vec3::ZERO {
            continue;
        }

        let origin = c + n * RAY_ORIGIN_OFFSET;
        if !ray_hits_occluder(origin, n) {
            continue;
        }

        let up_ref = if n.y.abs() < 0.9 { Vec3::Y } else { Vec3::X };
        let u = up_ref.cross(n).normalize();
        let v = n.cross(u);

        let mut side_hits = 0u32;
        if ray_hits_occluder(origin, (COS_CONE * n + SIN_CONE * u).normalize()) {
            side_hits += 1;
        }
        if ray_hits_occluder(origin, (COS_CONE * n - SIN_CONE * u).normalize()) {
            side_hits += 1;
        }
        if ray_hits_occluder(origin, (COS_CONE * n + SIN_CONE * v).normalize()) {
            side_hits += 1;
        }
        if side_hits < 1 {
            continue; // Cannot reach >= 2 even if 4th hits
        }
        if ray_hits_occluder(origin, (COS_CONE * n - SIN_CONE * v).normalize()) {
            side_hits += 1;
        }

        if side_hits >= 2 {
            raw_covered[t] = true;
            raw_covered_count += 1;
        }
    }

    if raw_covered_count == 0 {
        return None;
    }

    // 4. Build welded vertex adjacency graph for pinhole denoising & pure 3-ring topological safety erosion
    let mut vert_to_tris: HashMap<(i32, i32, i32), Vec<usize>> = HashMap::with_capacity(tri_count);
    let mut tri_welded_verts = vec![(0i32, 0i32, 0i32); tri_count * 3];
    for t in 0..tri_count {
        let vi = t * 3;
        for c in 0..3 {
            let p = body_verts[vi + c].position;
            let key = (
                (p.x * 2000.0).round() as i32,
                (p.y * 2000.0).round() as i32,
                (p.z * 2000.0).round() as i32,
            );
            tri_welded_verts[vi + c] = key;
            vert_to_tris.entry(key).or_default().push(t);
        }
    }

    // 4a. Interior pinhole denoising: small isolated !raw_covered pockets (< 20 connected triangles,
    //     touching covered clothing area and containing no protected/ineligible triangles) caused by
    //     grazing rays in concave armpit/shoulder creases are folded back into raw_covered so safety
    //     erosion never expands a 1-2 triangle crease miss into a visible skin patch.
    let mut comp_visited = vec![false; tri_count];
    let mut comp_queue: VecDeque<usize> = VecDeque::with_capacity(64);
    let mut comp_members: Vec<usize> = Vec::with_capacity(64);
    for t in 0..tri_count {
        if raw_covered[t] || comp_visited[t] {
            continue;
        }

        comp_members.clear();
        comp_queue.clear();
        comp_visited[t] = true;
        comp_queue.push_back(t);
        let mut has_protected_or_ineligible = false;
        let mut touches_covered = false;

        while let Some(cur) = comp_queue.pop_front() {
            comp_members.push(cur);
            if !tri_eligible[cur] || protected_tri[cur] {
                has_protected_or_ineligible = true;
            }

            let base_idx = cur * 3;
            for c in 0..3 {
                let Some(neighbors) = vert_to_tris.get(&tri_welded_verts[base_idx + c]) else {
                    continue;
                };
                for &nb in neighbors {
                    if raw_covered[nb] {
                        touches_covered = true;
                        continue;
                    }
                    if !comp_visited[nb] {
                        comp_visited[nb] = true;
                        comp_queue.push_back(nb);
                    }
                }
            }
        }

        if touches_covered && !has_protected_or_ineligible && comp_members.len() < PINHOLE_MAX_TRIS
        {
            for &m in &comp_members {
                raw_covered[m] = true;
            }
        }
    }

    // 4b. Pure 3-ring surface topological safety erosion from true exposed regions (no cross-space Euclidean jumps)
    let mut keep_tri = vec![false; tri_count];
    let mut bfs_queue: VecDeque<(usize, usize)> = VecDeque::with_capacity(tri_count);
    for t in 0..tri_count {
        if !raw_covered[t] {
            keep_tri[t] = true;
            bfs_queue.push_back((t, 0));
        }
    }

    while let Some((cur_tri, hop)) = bfs_queue.pop_front() {
        let next_hop = hop + 1;
        if next_hop > SAFETY_RINGS {
            continue;
        }

        let base_idx = cur_tri * 3;
        for c in 0..3 {
            let Some(neighbors) = vert_to_tris.get(&tri_welded_verts[base_idx + c]) else {
                continue;
            };
            for &nb in neighbors {
                if keep_tri[nb] {
                    continue;
                }
                keep_tri[nb] = true;
                bfs_queue.push_back((nb, next_hop));
            }
        }
    }

    let kept_tri_count = keep_tri.iter().filter(|&&k| k).count();
    if kept_tri_count == tri_count || kept_tri_count == 0 {
        return None;
    }

    // 5. Build non-destructive filtered AvatarMeshPart with compacted SubMeshes and remapped BlendShapes
    let mut filtered = AvatarMeshPart {
        name: body_part.name.clone(),
        source_node_index: body_part.source_node_index,
        default_active: body_part.default_active,
        blend_shapes_pre_baked_into_vertices: body_part.blend_shapes_pre_baked_into_vertices,
        vertices: Vec::with_capacity(kept_tri_count * 3),
        sub_meshes: Vec::with_capacity(body_part.sub_meshes.len()),
        blend_shapes: Vec::with_capacity(body_part.blend_shapes.len()),
        ..Default::default()
    };

    let mut old_to_new_vertex = vec![-1i32; vert_count];

    for sm in &body_part.sub_meshes {
        let new_start = filtered.vertices.len();
        let start = sm.start_vertex;
        let end = vert_count.min(sm.start_vertex.saturating_add(sm.vertex_count));
        let mut vi = start;
        while vi + 2 < end {
            let t = vi / 3;
            if t >= tri_count || !keep_tri[t] {
                vi += 3;
                continue;
            }

            let dst_base = filtered.vertices.len() as i32;
            old_to_new_vertex[vi] = dst_base;
            old_to_new_vertex[vi + 1] = dst_base + 1;
            old_to_new_vertex[vi + 2] = dst_base + 2;
            filtered.vertices.push(body_verts[vi]);
            filtered.vertices.push(body_verts[vi + 1]);
            filtered.vertices.push(body_verts[vi + 2]);
            vi += 3;
        }

        let new_count = filtered.vertices.len() - new_start;
        if new_count > 0 {
            filtered.sub_meshes.push(AvatarSubMesh {
                material_index: sm.material_index,
                start_vertex: new_start,
                vertex_count: new_count,
            });
        }
    }

    remap_blend_shapes(
        &body_part.blend_shapes,
        &old_to_new_vertex,
        &mut filtered.blend_shapes,
    );

    Some(filtered)
}

// -------------------------------------------------------------------------
// 1st-Person Viewmodel (`v_arms`) Sleeve & Glove Geometry Passes
// -------------------------------------------------------------------------

/// Sums the skinning weights of `v` on all bones contained in `bone_ids`.
#[inline]
pub fn sum_weight_on_set(v: &RetargetedVertex, bone_ids: &HashSet<i32>) -> f32 {
    let mut sum = 0.0f32;
    if bone_ids.contains(&v.bone0) {
        sum += v.weight0;
    }
    if v.link_count >= 2 && bone_ids.contains(&v.bone1) {
        sum += v.weight1;
    }
    if v.link_count >= 3 && bone_ids.contains(&v.bone2) {
        sum += v.weight2;
    }
    sum
}

/// Returns `true` when `v` has `>= 0.50` total weight on `arm_bones` and `>= 0.50` on
/// `strict_arm_bones` (excluding clavicle/torso/head-dominated shoulder vertices).
#[inline]
pub fn is_arm_vertex(
    v: &RetargetedVertex,
    arm_bones: &HashSet<i32>,
    strict_arm_bones: &HashSet<i32>,
) -> bool {
    let arm_w = sum_weight_on_set(v, arm_bones);
    if arm_w < 0.50 {
        return false;
    }
    let strict_w = sum_weight_on_set(v, strict_arm_bones);
    strict_w >= 0.50
}

/// Partitions `triangles` into connected topological shells using Union-Find with `0.002"` spatial
/// vertex welding, returning `(tri_shell_ids, shell_areas)` in square inches.
pub fn partition_topological_shells(triangles: &[VmArmTriangle]) -> (Vec<usize>, Vec<f32>) {
    let n = triangles.len();
    if n == 0 {
        return (Vec::new(), Vec::new());
    }

    let mut parent: Vec<usize> = (0..n).collect();
    let mut rank = vec![0u8; n];

    fn find(parent: &mut [usize], mut x: usize) -> usize {
        while parent[x] != x {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }
        x
    }

    fn union(parent: &mut [usize], rank: &mut [u8], a: usize, b: usize) {
        let ra = find(parent, a);
        let rb = find(parent, b);
        if ra == rb {
            return;
        }
        if rank[ra] < rank[rb] {
            parent[ra] = rb;
        } else if rank[ra] > rank[rb] {
            parent[rb] = ra;
        } else {
            parent[rb] = ra;
            rank[ra] += 1;
        }
    }

    const WELD_EPS: f32 = 0.002;
    const WELD_EPS_SQ: f32 = WELD_EPS * WELD_EPS;
    const INV_CELL: f32 = 1.0 / WELD_EPS;

    let mut weld_grid: HashMap<(i32, i32, i32), Vec<(Vec3, usize)>> = HashMap::with_capacity(n * 2);

    let mut register_vertex = |pos: Vec3, tri_idx: usize| {
        let cx = (pos.x * INV_CELL).floor() as i32;
        let cy = (pos.y * INV_CELL).floor() as i32;
        let cz = (pos.z * INV_CELL).floor() as i32;

        let mut matched_tri: Option<usize> = None;
        'search: for dx in -1..=1 {
            for dy in -1..=1 {
                for dz in -1..=1 {
                    let Some(bucket) = weld_grid.get(&(cx + dx, cy + dy, cz + dz)) else {
                        continue;
                    };
                    for &(b_pos, b_tri) in bucket {
                        if pos.distance_squared(b_pos) <= WELD_EPS_SQ {
                            matched_tri = Some(b_tri);
                            break 'search;
                        }
                    }
                }
            }
        }

        if let Some(m_tri) = matched_tri {
            union(&mut parent, &mut rank, tri_idx, m_tri);
        } else {
            weld_grid
                .entry((cx, cy, cz))
                .or_default()
                .push((pos, tri_idx));
        }
    };

    for (i, t) in triangles.iter().enumerate() {
        register_vertex(t.v0.position, i);
        register_vertex(t.v1.position, i);
        register_vertex(t.v2.position, i);
    }

    let mut root_to_shell: HashMap<usize, usize> = HashMap::new();
    let mut tri_shell_ids = vec![0usize; n];
    let mut shell_areas: Vec<f32> = Vec::new();

    for (i, t) in triangles.iter().enumerate() {
        let r = find(&mut parent, i);
        let sid = *root_to_shell.entry(r).or_insert_with(|| {
            let id = shell_areas.len();
            shell_areas.push(0.0);
            id
        });
        tri_shell_ids[i] = sid;

        let area = 0.5 * (t.v1.position - t.v0.position).cross(t.v2.position - t.v0.position).length();
        shell_areas[sid] += area;
    }

    (tri_shell_ids, shell_areas)
}

#[inline]
fn build_ortho_basis(axis: Vec3) -> (Vec3, Vec3) {
    let up = if axis.z.abs() < 0.9 { Vec3::Z } else { Vec3::X };
    let u = up.cross(axis).normalize();
    let v = axis.cross(u);
    (u, v)
}

/// Culls inner-shell arm skin triangles enclosed inside a wider opaque outer 1P sleeve shell
/// (`>= 6/12` angular sectors = `>= 180°` wrap) along upper-arm and forearm axial slices while
/// keeping hands/fingers and wrist cuffs intact.
pub fn cull_sleeve_covered_inner_arm_triangles(
    triangles: Vec<VmArmTriangle>,
    vm_bones: &[SmdBone],
) -> Vec<VmArmTriangle> {
    if triangles.is_empty() {
        return triangles;
    }

    let (tri_shell_ids, shell_areas) = partition_topological_shells(&triangles);
    if shell_areas.len() <= 1 {
        return triangles;
    }

    let vm_name_map = build_bone_name_map(vm_bones);

    // Collect Hand/Finger bone IDs so exposed hands/fingers are never touched by sleeve culling
    let mut hand_finger_vm_ids: HashSet<i32> = HashSet::new();
    for vmb in vm_bones {
        let lower = vmb.name.to_ascii_lowercase();
        if lower.contains("_hand") || lower.contains("_finger") {
            hand_finger_vm_ids.insert(vmb.id);
        }
    }

    const UPPER_SLICES: usize = 15; // t in [-0.45, 1.05]
    const FOREARM_SLICES: usize = 9; // t in [0.00, 0.88] (keeps wrist/cuff transition intact)
    const TOTAL_SLICES: usize = UPPER_SLICES + FOREARM_SLICES;
    const SECTOR_COUNT: usize = 12;
    const MIN_SLEEVE_SHELL_AREA: f32 = 2.0;
    const MAX_SLEEVE_RADIUS: f32 = 6.5;

    let mut keep = vec![true; triangles.len()];
    let mut culled_count = 0usize;

    for is_left in [true, false] {
        let side_prefix = if is_left {
            "ValveBiped.Bip01_L_"
        } else {
            "ValveBiped.Bip01_R_"
        };
        let (Some(vm_upper), Some(vm_forearm), Some(vm_hand)) = (
            find_bone_by_name(vm_bones, &vm_name_map, &format!("{side_prefix}UpperArm")),
            find_bone_by_name(vm_bones, &vm_name_map, &format!("{side_prefix}Forearm")),
            find_bone_by_name(vm_bones, &vm_name_map, &format!("{side_prefix}Hand")),
        ) else {
            continue;
        };

        let u_pos = vm_upper.world_position();
        let f_pos = vm_forearm.world_position();
        let h_pos = vm_hand.world_position();
        let u_axis_raw = f_pos - u_pos;
        let f_axis_raw = h_pos - f_pos;
        let u_len = u_axis_raw.length();
        let f_len = f_axis_raw.length();
        if u_len < 1e-3 || f_len < 1e-3 {
            continue;
        }

        let u_axis = u_axis_raw / u_len;
        let f_axis = f_axis_raw / f_len;
        let (u_basis_x, u_basis_y) = build_ortho_basis(u_axis);
        let (f_basis_x, f_basis_y) = build_ortho_basis(f_axis);

        let project_to_arm_slice = |pt: Vec3| -> Option<(usize, usize, f32)> {
            // Project onto both segments and pick the closer valid one
            let t_u = (pt - u_pos).dot(u_axis) / u_len;
            let perp_u = (pt - u_pos) - (t_u * u_len) * u_axis;
            let r_u = perp_u.length();
            let valid_u = (-0.45..=1.05).contains(&t_u) && r_u <= MAX_SLEEVE_RADIUS;

            let t_f = (pt - f_pos).dot(f_axis) / f_len;
            let perp_f = (pt - f_pos) - (t_f * f_len) * f_axis;
            let r_f = perp_f.length();
            let valid_f = (0.0..=0.88).contains(&t_f) && r_f <= MAX_SLEEVE_RADIUS;

            if !valid_u && !valid_f {
                return None;
            }

            let use_upper = valid_u && (!valid_f || (t_u <= 0.98 && r_u <= r_f + 0.15));
            if use_upper {
                let s = (((t_u + 0.45) / 1.50) * UPPER_SLICES as f32)
                    .floor()
                    .clamp(0.0, (UPPER_SLICES - 1) as f32) as usize;
                let ang = perp_u.dot(u_basis_y).atan2(perp_u.dot(u_basis_x));
                let sec = (((ang + PI) / (2.0 * PI)) * SECTOR_COUNT as f32)
                    .floor()
                    .clamp(0.0, (SECTOR_COUNT - 1) as f32) as usize;
                Some((s, sec, r_u))
            } else {
                let s = ((t_f / 0.88) * FOREARM_SLICES as f32)
                    .floor()
                    .clamp(0.0, (FOREARM_SLICES - 1) as f32) as usize;
                let ang = perp_f.dot(f_basis_y).atan2(perp_f.dot(f_basis_x));
                let sec = (((ang + PI) / (2.0 * PI)) * SECTOR_COUNT as f32)
                    .floor()
                    .clamp(0.0, (SECTOR_COUNT - 1) as f32) as usize;
                Some((UPPER_SLICES + s, sec, r_f))
            }
        };

        // Per-slice, per-shell sector coverage bitmask & radial statistics
        let mut slice_shell_stats: Vec<BTreeMap<usize, (u32, f32, usize)>> =
            vec![BTreeMap::new(); TOTAL_SLICES];
        let mut slice_sector_max_r = [[0.0f32; SECTOR_COUNT]; TOTAL_SLICES];
        let mut slice_sector_outer_shell: [[Option<usize>; SECTOR_COUNT]; TOTAL_SLICES] =
            [[None; SECTOR_COUNT]; TOTAL_SLICES];

        for (i, tri) in triangles.iter().enumerate() {
            if tri.is_left != is_left || !tri.is_opaque {
                continue;
            }
            let sid = tri_shell_ids[i];
            if shell_areas[sid] < MIN_SLEEVE_SHELL_AREA {
                continue;
            }

            let c = (tri.v0.position + tri.v1.position + tri.v2.position) * (1.0 / 3.0);
            let Some((s_idx, sec_idx, r)) = project_to_arm_slice(c) else {
                continue;
            };

            let entry = slice_shell_stats[s_idx].entry(sid).or_insert((0, 0.0, 0));
            entry.0 |= 1u32 << sec_idx;
            entry.1 += r;
            entry.2 += 1;

            if r > slice_sector_max_r[s_idx][sec_idx] {
                slice_sector_max_r[s_idx][sec_idx] = r;
                slice_sector_outer_shell[s_idx][sec_idx] = Some(sid);
            }
        }

        // Identify slices that have a genuinely enclosing outer sleeve shell (>= 6/12 sectors = >= 180 deg wrap)
        let mut slice_enclosing_outer_shell: [Option<usize>; TOTAL_SLICES] = [None; TOTAL_SLICES];
        let mut slice_outer_mean_r = [0.0f32; TOTAL_SLICES];

        for s in 0..TOTAL_SLICES {
            let mut best_shell: Option<usize> = None;
            let mut best_mean_r = 0.0f32;
            for (&sid, &(sector_mask, sum_r, count)) in &slice_shell_stats[s] {
                if sector_mask.count_ones() < 6 {
                    continue;
                }
                let mean_r = sum_r / count as f32;
                if mean_r > best_mean_r {
                    best_mean_r = mean_r;
                    best_shell = Some(sid);
                }
            }
            slice_enclosing_outer_shell[s] = best_shell;
            slice_outer_mean_r[s] = best_mean_r;
        }

        // Cull inner-shell arm triangles enclosed inside a wider enclosing outer sleeve
        for (i, tri) in triangles.iter().enumerate() {
            if !keep[i] || tri.is_left != is_left {
                continue;
            }

            if sum_weight_on_set(&tri.v0, &hand_finger_vm_ids) >= 0.25
                || sum_weight_on_set(&tri.v1, &hand_finger_vm_ids) >= 0.25
                || sum_weight_on_set(&tri.v2, &hand_finger_vm_ids) >= 0.25
            {
                continue;
            }

            let c = (tri.v0.position + tri.v1.position + tri.v2.position) * (1.0 / 3.0);
            let Some((s_idx, sec_idx, r)) = project_to_arm_slice(c) else {
                continue;
            };

            let Some(outer_sid) = slice_enclosing_outer_shell[s_idx] else {
                continue;
            };
            if outer_sid == tri_shell_ids[i] {
                continue;
            }

            let ref_outer_r = if slice_sector_outer_shell[s_idx][sec_idx] == Some(outer_sid) {
                slice_sector_max_r[s_idx][sec_idx]
            } else {
                slice_outer_mean_r[s_idx]
            };

            if r < ref_outer_r - 0.06 {
                keep[i] = false;
                culled_count += 1;
            }
        }
    }

    if culled_count == 0 {
        return triangles;
    }

    let mut result = Vec::with_capacity(triangles.len() - culled_count);
    for (i, tri) in triangles.into_iter().enumerate() {
        if keep[i] {
            result.push(tri);
        }
    }
    result
}

/// Applies a wide safety-only soft radial clamp strictly to extreme oversized sleeves exceeding
/// physical 1P near-clip / weapon-clipping clearance (`> 4.50"` on forearm, `> 4.75"` on upper
/// arm). Normal arms, hoodies, and natural sleeve cuffs (`<= 4.50"`) as well as all fingers are
/// left 100% untouched.
pub fn compress_excessive_first_person_sleeve_flare(
    triangles: &mut [VmArmTriangle],
    vm_bones: &[SmdBone],
) {
    if triangles.is_empty() {
        return;
    }

    let vm_name_map = build_bone_name_map(vm_bones);
    let mut finger_vm_ids: HashSet<i32> = HashSet::new();
    let mut distal_non_finger_vm_ids: HashSet<i32> = HashSet::new();
    for vmb in vm_bones {
        let lower = vmb.name.to_ascii_lowercase();
        if lower.contains("_finger") {
            finger_vm_ids.insert(vmb.id);
        } else if lower.contains("_forearm")
            || lower.contains("_hand")
            || lower.contains("_driven_ulna")
        {
            distal_non_finger_vm_ids.insert(vmb.id);
        }
    }

    const FOREARM_SOFT_RADIUS: f32 = 4.50;
    const FOREARM_MAX_RADIUS: f32 = 5.75;
    const UPPER_ARM_SOFT_RADIUS: f32 = 4.75;
    const UPPER_ARM_MAX_RADIUS: f32 = 6.00;

    let get_side_axes = |prefix: &str| -> Option<(Vec3, Vec3, f32, Vec3, Vec3, f32)> {
        let vm_u = find_bone_by_name(vm_bones, &vm_name_map, &format!("{prefix}UpperArm"))?;
        let vm_f = find_bone_by_name(vm_bones, &vm_name_map, &format!("{prefix}Forearm"))?;
        let vm_h = find_bone_by_name(vm_bones, &vm_name_map, &format!("{prefix}Hand"))?;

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

    let left_axes = get_side_axes("ValveBiped.Bip01_L_");
    let right_axes = get_side_axes("ValveBiped.Bip01_R_");
    if left_axes.is_none() && right_axes.is_none() {
        return;
    }

    let compress_vertex =
        |v: RetargetedVertex, axes: (Vec3, Vec3, f32, Vec3, Vec3, f32)| -> RetargetedVertex {
            let (u_pos, u_axis, u_len, f_pos, f_axis, f_len) = axes;
            // Never distort finger geometry
            if sum_weight_on_set(&v, &finger_vm_ids) >= 0.15 {
                return v;
            }

            let t_u = ((v.position - u_pos).dot(u_axis) / u_len).clamp(-0.35, 1.0);
            let p_u = u_pos + u_axis * (t_u * u_len);
            let d_u = v.position - p_u;
            let r_u = d_u.length();

            let t_f = ((v.position - f_pos).dot(f_axis) / f_len).clamp(0.0, 1.35);
            let p_f = f_pos + f_axis * (t_f * f_len);
            let d_f = v.position - p_f;
            let r_f = d_f.length();

            let prefer_forearm =
                sum_weight_on_set(&v, &distal_non_finger_vm_ids) >= 0.50 || r_f <= r_u;
            let (axis_pt, radial, r, r_soft, r_max) = if prefer_forearm {
                (p_f, d_f, r_f, FOREARM_SOFT_RADIUS, FOREARM_MAX_RADIUS)
            } else {
                (p_u, d_u, r_u, UPPER_ARM_SOFT_RADIUS, UPPER_ARM_MAX_RADIUS)
            };

            if r <= r_soft || r < 1e-5 {
                return v;
            }

            let span = r_max - r_soft;
            let new_r = r_soft + span * ((r - r_soft) / span).tanh();
            let new_pos = axis_pt + radial * (new_r / r);

            RetargetedVertex {
                position: new_pos,
                ..v
            }
        };

    for tri in triangles.iter_mut() {
        let axes = if tri.is_left { left_axes } else { right_axes };
        let Some(axes) = axes else {
            continue;
        };
        tri.v0 = compress_vertex(tri.v0, axes);
        tri.v1 = compress_vertex(tri.v1, axes);
        tri.v2 = compress_vertex(tri.v2, axes);
    }
}

/// Closes genuine closed proximal upper-arm/shoulder open-boundary loops on each side of the 1P
/// viewmodel mesh using a flush conformal cap:
/// - 1 inset bevel ring (`inset = 0.55`) + 1 arc-length-weighted center lying flush on Newell's
///   best-fit plane of the boundary loop (zero concave funnel backface-culling at oblique wide
///   FOVs, zero outward protrusion/spike)
/// - Preserves exact boundary vertex skinning weights along the outer seam so elbow flexion never
///   shears/tears the cap away from the arm boundary rim, while inheriting the boundary loop's
///   arc-length-weighted multi-bone blend at the center
/// - Enforces outward winding (`dot(loop_outward_normal) >= 0`) on every cap triangle
/// - Inherits the adjacent arm/sleeve shell's own `material_index` and interior UVs (no black
///   `v_arms_cuff_cap` patch).
pub fn cap_proximal_arm_open_boundaries(
    triangles: &mut Vec<VmArmTriangle>,
    vm_bones: &[SmdBone],
    left_distal_vm_ids: &HashSet<i32>,
    right_distal_vm_ids: &HashSet<i32>,
) {
    if triangles.is_empty() {
        return;
    }

    #[inline]
    fn quantize_pos(p: Vec3) -> (i32, i32, i32) {
        (
            (p.x * 200.0).round() as i32,
            (p.y * 200.0).round() as i32,
            (p.z * 200.0).round() as i32,
        )
    }

    #[inline]
    fn accumulate_vertex_weights(dst: &mut HashMap<i32, f32>, src: &RetargetedVertex, scale: f32) {
        let links = src.link_count.clamp(1, 3);
        for k in 0..links {
            let (b, w) = match k {
                0 => (src.bone0, src.weight0),
                1 => (src.bone1, src.weight1),
                _ => (src.bone2, src.weight2),
            };
            if w > 1e-6 {
                *dst.entry(b).or_insert(0.0) += w * scale;
            }
        }
    }

    #[inline]
    fn clone_with_cap_normal_and_uv(
        src: RetargetedVertex,
        cap_outward: Vec3,
        ref_uv: Vec2,
    ) -> RetargetedVertex {
        let blended = src.normal * 0.65 + cap_outward * 0.35;
        let nrm = if blended.length_squared() > 1e-8 {
            blended.normalize()
        } else {
            cap_outward
        };
        // CRITICAL: Preserve exact boundary vertex skinning weights on the cap's outer seam
        // so elbow flexion never shears/tears the cap away from the arm boundary rim.
        RetargetedVertex {
            normal: nrm,
            uv: ref_uv,
            ..src
        }
    }

    let vm_name_map = build_bone_name_map(vm_bones);
    let mut cap_tris_to_add: Vec<VmArmTriangle> = Vec::new();

    for is_left in [true, false] {
        let side_prefix = if is_left {
            "ValveBiped.Bip01_L_"
        } else {
            "ValveBiped.Bip01_R_"
        };
        let (Some(vm_upper), Some(vm_forearm)) = (
            find_bone_by_name(vm_bones, &vm_name_map, &format!("{side_prefix}UpperArm")),
            find_bone_by_name(vm_bones, &vm_name_map, &format!("{side_prefix}Forearm")),
        ) else {
            continue;
        };

        let upper_pos = vm_upper.world_position();
        let axis_raw = vm_forearm.world_position() - upper_pos;
        let upper_len = axis_raw.length();
        if upper_len < 1e-3 {
            continue;
        }

        let axis = axis_raw / upper_len;
        let cap_outward_normal = -axis;
        let distal_ids = if is_left {
            left_distal_vm_ids
        } else {
            right_distal_vm_ids
        };

        // Group opaque triangles on this side by material so each arm/sleeve tube is capped with its own material & UVs
        let mut tris_by_mat: BTreeMap<i32, Vec<VmArmTriangle>> = BTreeMap::new();
        for &tri in triangles.iter() {
            if tri.is_left != is_left || !tri.is_opaque {
                continue;
            }
            tris_by_mat.entry(tri.material_index).or_default().push(tri);
        }

        let mut side_candidates: Vec<(f32, Vec<VmArmTriangle>)> = Vec::new();

        for (mat_idx, mat_tris) in tris_by_mat {
            if mat_tris.len() < 3 {
                continue;
            }

            type PosKey = (i32, i32, i32);
            let mut half_edge_counts: BTreeMap<(PosKey, PosKey), usize> = BTreeMap::new();
            let mut half_edge_samples: HashMap<
                (PosKey, PosKey),
                (RetargetedVertex, RetargetedVertex, Vec2),
            > = HashMap::with_capacity(mat_tris.len() * 3);

            let mut record_half_edge =
                |va: RetargetedVertex, vb: RetargetedVertex, vc: RetargetedVertex| {
                    let ka = quantize_pos(va.position);
                    let kb = quantize_pos(vb.position);
                    if ka == kb {
                        return;
                    }
                    let key = (ka, kb);
                    *half_edge_counts.entry(key).or_insert(0) += 1;
                    half_edge_samples
                        .entry(key)
                        .or_insert_with(|| (va, vb, (va.uv + vb.uv + vc.uv) * (1.0 / 3.0)));
                };

            for t in &mat_tris {
                record_half_edge(t.v0, t.v1, t.v2);
                record_half_edge(t.v1, t.v2, t.v0);
                record_half_edge(t.v2, t.v0, t.v1);
            }

            // Collect open boundary edges strictly in the proximal upper-arm shoulder region
            // (never elbow, wrist, or forearm cuffs)
            struct BoundaryEdge {
                ka: PosKey,
                kb: PosKey,
                va: RetargetedVertex,
                vb: RetargetedVertex,
                tri_center_uv: Vec2,
            }

            let mut proximal_boundary_edges: Vec<BoundaryEdge> = Vec::new();
            for (&(ka, kb), &count) in &half_edge_counts {
                let rev_count = half_edge_counts.get(&(kb, ka)).copied().unwrap_or(0);
                if count <= rev_count {
                    continue;
                }

                let (va, vb, tri_center_uv) = half_edge_samples[&(ka, kb)];
                let t_a = (va.position - upper_pos).dot(axis) / upper_len;
                let t_b = (vb.position - upper_pos).dot(axis) / upper_len;
                if t_a >= 0.35 || t_b >= 0.35 {
                    continue;
                }

                if sum_weight_on_set(&va, distal_ids) >= 0.5
                    || sum_weight_on_set(&vb, distal_ids) >= 0.5
                {
                    continue;
                }
                if (va.bone0 == vm_forearm.id && va.weight0 >= 0.5)
                    || (vb.bone0 == vm_forearm.id && vb.weight0 >= 0.5)
                {
                    continue;
                }

                proximal_boundary_edges.push(BoundaryEdge {
                    ka,
                    kb,
                    va,
                    vb,
                    tri_center_uv,
                });
            }

            if proximal_boundary_edges.len() < 3 {
                continue;
            }

            // Partition proximal boundary edges into connected components
            let mut adj: HashMap<PosKey, Vec<usize>> =
                HashMap::with_capacity(proximal_boundary_edges.len() * 2);
            for (ei, e) in proximal_boundary_edges.iter().enumerate() {
                adj.entry(e.ka).or_default().push(ei);
                adj.entry(e.kb).or_default().push(ei);
            }

            let mut visited = vec![false; proximal_boundary_edges.len()];
            let mut queue: VecDeque<usize> = VecDeque::new();
            let mut component: Vec<usize> = Vec::new();

            for start in 0..proximal_boundary_edges.len() {
                if visited[start] {
                    continue;
                }
                component.clear();
                visited[start] = true;
                queue.push_back(start);

                while let Some(cur) = queue.pop_front() {
                    component.push(cur);
                    let ce = &proximal_boundary_edges[cur];
                    if let Some(nbs) = adj.get(&ce.ka) {
                        for &nb in nbs {
                            if !visited[nb] {
                                visited[nb] = true;
                                queue.push_back(nb);
                            }
                        }
                    }
                    if let Some(nbs) = adj.get(&ce.kb) {
                        for &nb in nbs {
                            if !visited[nb] {
                                visited[nb] = true;
                                queue.push_back(nb);
                            }
                        }
                    }
                }

                if component.len() < 3 {
                    continue;
                }

                // Verify genuine closed proximal boundary loop (reject open slits or UV-edge fragments)
                let mut unique_verts: HashMap<PosKey, RetargetedVertex> =
                    HashMap::with_capacity(component.len());
                let mut vert_degrees: HashMap<PosKey, usize> =
                    HashMap::with_capacity(component.len());
                for &ei in &component {
                    let e = &proximal_boundary_edges[ei];
                    unique_verts.entry(e.ka).or_insert(e.va);
                    unique_verts.entry(e.kb).or_insert(e.vb);
                    *vert_degrees.entry(e.ka).or_insert(0) += 1;
                    *vert_degrees.entry(e.kb).or_insert(0) += 1;
                }
                if unique_verts.len() < 3 {
                    continue;
                }
                let closed_vert_count = vert_degrees.values().filter(|&&d| d >= 2).count();
                if (closed_vert_count as f32 / unique_verts.len() as f32) < 0.80 {
                    continue;
                }

                // Compute component centroid, average radial distance, and arc-length-weighted
                // multi-bone skinning weights.
                let mut sum_pos = Vec3::ZERO;
                let mut sum_nrm = Vec3::ZERO;
                let mut sum_radial = 0.0f32;
                for v in unique_verts.values() {
                    sum_pos += v.position;
                    sum_nrm += v.normal;
                    let rel = v.position - upper_pos;
                    let perp = rel - rel.dot(axis) * axis;
                    sum_radial += perp.length();
                }
                let inv_n = 1.0 / unique_verts.len() as f32;
                let avg_radial = sum_radial * inv_n;
                if avg_radial < 0.35 {
                    continue;
                }

                let mut loop_bone_weights: HashMap<i32, f32> = HashMap::with_capacity(6);
                for &ei in &component {
                    let e = &proximal_boundary_edges[ei];
                    let edge_len = e.va.position.distance(e.vb.position).max(1e-4);
                    accumulate_vertex_weights(&mut loop_bone_weights, &e.va, 0.5 * edge_len);
                    accumulate_vertex_weights(&mut loop_bone_weights, &e.vb, 0.5 * edge_len);
                }

                // Compute Newell's best-fit plane normal for this boundary loop (oriented outward
                // toward -axis) so oblique shoulder cuts are capped flush along their true cut
                // plane rather than recessed into a concave funnel (which gets backface-culled on
                // single-sided materials at oblique 75° wide-FOV camera angles).
                let loop_centroid = sum_pos * inv_n;
                let mut newell_nrm = Vec3::ZERO;
                for &ei in &component {
                    let e = &proximal_boundary_edges[ei];
                    newell_nrm += (e.vb.position - loop_centroid).cross(e.va.position - loop_centroid);
                }
                let loop_outward_normal = if newell_nrm.length_squared() > 1e-8 {
                    let n = newell_nrm.normalize();
                    if n.dot(cap_outward_normal) < 0.0 {
                        -n
                    } else {
                        n
                    }
                } else {
                    cap_outward_normal
                };

                // Flush conformal cap lying strictly on the boundary cut plane (zero inward
                // concave funnel that could backface-cull at oblique 75° FOV, and zero outward
                // protrusion/spike).
                let center_pos = loop_centroid;

                let avg_nrm = sum_nrm * inv_n + loop_outward_normal * 0.65;
                let center_nrm = if avg_nrm.length_squared() > 1e-8 {
                    avg_nrm.normalize()
                } else {
                    loop_outward_normal
                };

                // Pick a clean interior UV from this boundary loop (nudged 2% toward its adjacent
                // face centroid to avoid UV-island edge bleed) on the shell's own material.
                let mut cap_ref_uv = Vec2::ZERO;
                let mut found_ref_uv = false;
                let mut best_front_score = f32::NEG_INFINITY;
                for &ei in &component {
                    let e = &proximal_boundary_edges[ei];
                    if e.va.uv.distance_squared(e.vb.uv) >= 0.04 {
                        continue;
                    }
                    let edge_mid_uv = (e.va.uv + e.vb.uv) * 0.5;
                    let edge_dir = (e.va.position + e.vb.position) * 0.5 - loop_centroid;
                    let score = edge_dir.x - (if is_left { edge_dir.y } else { -edge_dir.y }) * 0.5;
                    if !found_ref_uv || score > best_front_score {
                        best_front_score = score;
                        cap_ref_uv = edge_mid_uv.lerp(e.tri_center_uv, 0.02);
                        found_ref_uv = true;
                    }
                }
                if !found_ref_uv {
                    let first_edge = &proximal_boundary_edges[component[0]];
                    cap_ref_uv = first_edge.va.uv.lerp(first_edge.tri_center_uv, 0.02);
                }

                let cap_center = create_top3_normalized_vertex(
                    center_pos,
                    center_nrm,
                    cap_ref_uv,
                    &loop_bone_weights,
                    vm_upper.id,
                );

                // Radial inset factor 0.55: moves 45% toward loop centroid flush on the boundary
                // plane so every bevel triangle stays front-facing at oblique wide FOVs with zero
                // outward protrusion.
                const INSET_RADIAL_KEEP: f32 = 0.55;
                let make_inset_vertex = |v_bound: RetargetedVertex| -> RetargetedVertex {
                    let inset_pos = loop_centroid.lerp(v_bound.position, INSET_RADIAL_KEEP);
                    let radial_out = v_bound.position - loop_centroid;
                    let bevel_nrm_raw = if radial_out.length_squared() > 1e-8 {
                        loop_outward_normal * 0.80 + radial_out.normalize() * 0.20
                    } else {
                        loop_outward_normal
                    };
                    let bevel_nrm = if bevel_nrm_raw.length_squared() > 1e-8 {
                        bevel_nrm_raw.normalize()
                    } else {
                        loop_outward_normal
                    };
                    // Blend boundary vertex weights with loop-centroid weights so the inset ring
                    // smoothly transitions from the seam to the cap center without introducing
                    // foreign distal-bone shear.
                    let mut accum: HashMap<i32, f32> = HashMap::with_capacity(6);
                    accumulate_vertex_weights(&mut accum, &v_bound, 0.75);
                    let total_loop_w: f32 = loop_bone_weights.values().copied().sum();
                    if total_loop_w > 1e-6 {
                        let scale = 0.25 / total_loop_w;
                        for (&b, &w) in &loop_bone_weights {
                            *accum.entry(b).or_insert(0.0) += w * scale;
                        }
                    }
                    create_top3_normalized_vertex(
                        inset_pos,
                        bevel_nrm,
                        cap_ref_uv,
                        &accum,
                        vm_upper.id,
                    )
                };

                let mut comp_cap_tris = Vec::with_capacity(component.len() * 3);
                for &ei in &component {
                    let e = &proximal_boundary_edges[ei];
                    let vb_cap =
                        clone_with_cap_normal_and_uv(e.vb, loop_outward_normal, cap_ref_uv);
                    let va_cap =
                        clone_with_cap_normal_and_uv(e.va, loop_outward_normal, cap_ref_uv);
                    let vb_in = make_inset_vertex(e.vb);
                    let va_in = make_inset_vertex(e.va);

                    // Outer recessed bevel strip (2 triangles) + inner recessed fan (1 triangle),
                    // preserving exact manifold outward (-axis) winding.
                    let bevel_tri_1 = (vb_cap, va_cap, va_in);
                    let bevel_tri_2 = (vb_cap, va_in, vb_in);
                    let center_tri = (vb_in, va_in, cap_center);

                    for (v0, mut v1, mut v2) in [bevel_tri_1, bevel_tri_2, center_tri] {
                        let face_n = (v1.position - v0.position).cross(v2.position - v0.position);
                        if face_n.length_squared() > 1e-8 {
                            if face_n.dot(loop_outward_normal) < 0.0 {
                                std::mem::swap(&mut v1, &mut v2);
                            }
                            comp_cap_tris.push(VmArmTriangle {
                                material_index: mat_idx,
                                is_opaque: true,
                                is_left,
                                v0,
                                v1,
                                v2,
                            });
                        }
                    }
                }

                if !comp_cap_tris.is_empty() {
                    side_candidates.push((avg_radial, comp_cap_tris));
                }
            }
        }

        if !side_candidates.is_empty() {
            // Cap only the outermost visible proximal shell on each side (never cap an inner skin tube
            // enclosed by a wider 1P sleeve, which could otherwise poke flesh through the sleeve).
            let max_radial = side_candidates
                .iter()
                .map(|(r, _)| *r)
                .fold(0.0f32, f32::max);
            for (avg_r, tris) in side_candidates {
                if avg_r >= max_radial - 0.20 {
                    cap_tris_to_add.extend(tris);
                }
            }
        }
    }

    if !cap_tris_to_add.is_empty() {
        triangles.extend(cap_tris_to_add);
    }
}

/// Computes the closest point `q` on triangle `(a, b, c)` to point `p` together with barycentric
/// coordinates `(b0, b1, b2)` (Ericson, *Real-Time Collision Detection*).
pub fn closest_point_on_triangle(p: Vec3, a: Vec3, b: Vec3, c: Vec3) -> (Vec3, f32, f32, f32) {
    let ab = b - a;
    let ac = c - a;
    let ap = p - a;
    let d1 = ab.dot(ap);
    let d2 = ac.dot(ap);
    if d1 <= 0.0 && d2 <= 0.0 {
        return (a, 1.0, 0.0, 0.0);
    }

    let bp = p - b;
    let d3 = ab.dot(bp);
    let d4 = ac.dot(bp);
    if d3 >= 0.0 && d4 <= d3 {
        return (b, 0.0, 1.0, 0.0);
    }

    let vc = d1 * d4 - d3 * d2;
    if vc <= 0.0 && d1 >= 0.0 && d3 <= 0.0 {
        let v = d1 / (d1 - d3).max(1e-8);
        return (a + v * ab, 1.0 - v, v, 0.0);
    }

    let cp = p - c;
    let d5 = ab.dot(cp);
    let d6 = ac.dot(cp);
    if d6 >= 0.0 && d5 <= d6 {
        return (c, 0.0, 0.0, 1.0);
    }

    let vb = d5 * d2 - d1 * d6;
    if vb <= 0.0 && d2 >= 0.0 && d6 <= 0.0 {
        let w = d2 / (d2 - d6).max(1e-8);
        return (a + w * ac, 1.0 - w, 0.0, w);
    }

    let va = d3 * d6 - d5 * d4;
    if va <= 0.0 && (d4 - d3) >= 0.0 && (d5 - d6) >= 0.0 {
        let w = (d4 - d3) / ((d4 - d3) + (d5 - d6)).max(1e-8);
        return (b + w * (c - b), 0.0, 1.0 - w, w);
    }

    let denom = 1.0 / (va + vb + vc).max(1e-8);
    let v_coord = vb * denom;
    let w_coord = vc * denom;
    let b0 = 1.0 - v_coord - w_coord;
    (a + ab * v_coord + ac * w_coord, b0, v_coord, w_coord)
}

/// Culls inner hand/finger skin triangles strictly enclosed inside a separate opaque outer glove
/// shell (`signed_dist in [0.004", 0.38"]`) and insets + blends boundary vertices (`0.75 * outer +
/// 0.25 * inner`) on partially covered glove-cuff triangles.
pub fn cull_covered_glove_inner_skin_triangles(
    triangles: Vec<VmArmTriangle>,
    left_distal_vm_ids: &HashSet<i32>,
    right_distal_vm_ids: &HashSet<i32>,
) -> Vec<VmArmTriangle> {
    const MIN_SIGNED_DIST: f32 = 0.004;
    const MAX_SIGNED_DIST: f32 = 0.38;
    const MAX_TANGENTIAL_DIST: f32 = 0.12;
    const MAX_TANGENTIAL_DIST_SQ: f32 = MAX_TANGENTIAL_DIST * MAX_TANGENTIAL_DIST;
    const MAX_COVER_DIST: f32 = 0.42;
    const MAX_COVER_DIST_SQ: f32 = MAX_COVER_DIST * MAX_COVER_DIST;
    const MIN_NORMAL_DOT: f32 = 0.42;
    const MIN_OUTER_SHELL_AREA: f32 = 0.8; // sq inches; blocks tiny rings/buttons from culling skin
    const CELL_SIZE: f32 = 0.50;

    if triangles.is_empty() {
        return triangles;
    }

    // 1. Pure topological shell flood-fill (Union-Find with 0.002" spatial vertex welding).
    //    Works identically even when skin and gloves are merged into one mesh + one atlas material.
    let (tri_shell_ids, shell_areas) = partition_topological_shells(&triangles);
    if shell_areas.len() <= 1 {
        return triangles;
    }

    let mut left_outer_tri_indices = Vec::new();
    let mut right_outer_tri_indices = Vec::new();

    for (i, tri) in triangles.iter().enumerate() {
        if !tri.is_opaque {
            continue;
        }
        if shell_areas[tri_shell_ids[i]] < MIN_OUTER_SHELL_AREA {
            continue;
        }

        let distal_set = if tri.is_left {
            left_distal_vm_ids
        } else {
            right_distal_vm_ids
        };
        let touches_distal = sum_weight_on_set(&tri.v0, distal_set) >= 0.20
            || sum_weight_on_set(&tri.v1, distal_set) >= 0.20
            || sum_weight_on_set(&tri.v2, distal_set) >= 0.20;
        if !touches_distal {
            continue;
        }

        if tri.is_left {
            left_outer_tri_indices.push(i);
        } else {
            right_outer_tri_indices.push(i);
        }
    }

    if left_outer_tri_indices.is_empty() && right_outer_tri_indices.is_empty() {
        return triangles;
    }

    let build_spatial_grid = |outer_tri_indices: &[usize]| -> HashMap<(i32, i32, i32), Vec<usize>> {
        let mut grid: HashMap<(i32, i32, i32), Vec<usize>> = HashMap::new();
        let pad = Vec3::splat(MAX_COVER_DIST);
        for &tri_idx in outer_tri_indices {
            let t = triangles[tri_idx];
            let mn = t.v0.position.min(t.v1.position.min(t.v2.position)) - pad;
            let mx = t.v0.position.max(t.v1.position.max(t.v2.position)) + pad;
            let x0 = (mn.x / CELL_SIZE).floor() as i32;
            let x1 = (mx.x / CELL_SIZE).floor() as i32;
            let y0 = (mn.y / CELL_SIZE).floor() as i32;
            let y1 = (mx.y / CELL_SIZE).floor() as i32;
            let z0 = (mn.z / CELL_SIZE).floor() as i32;
            let z1 = (mx.z / CELL_SIZE).floor() as i32;
            for x in x0..=x1 {
                for y in y0..=y1 {
                    for z in z0..=z1 {
                        grid.entry((x, y, z)).or_default().push(tri_idx);
                    }
                }
            }
        }
        grid
    };

    let left_grid = if !left_outer_tri_indices.is_empty() {
        Some(build_spatial_grid(&left_outer_tri_indices))
    } else {
        None
    };
    let right_grid = if !right_outer_tri_indices.is_empty() {
        Some(build_spatial_grid(&right_outer_tri_indices))
    } else {
        None
    };

    let find_outer_shell_cover =
        |p_pos: Vec3,
         p_nrm: Vec3,
         my_shell_id: usize,
         grid: Option<&HashMap<(i32, i32, i32), Vec<usize>>>|
         -> Option<RetargetedVertex> {
            let grid = grid?;
            let cell = (
                (p_pos.x / CELL_SIZE).floor() as i32,
                (p_pos.y / CELL_SIZE).floor() as i32,
                (p_pos.z / CELL_SIZE).floor() as i32,
            );
            let candidates = grid.get(&cell)?;

            let mut best_dist_sq = MAX_COVER_DIST_SQ;
            let mut nearest_outer_vert: Option<RetargetedVertex> = None;

            for &ot_idx in candidates {
                if tri_shell_ids[ot_idx] == my_shell_id {
                    continue;
                }

                let ot = triangles[ot_idx];
                let (q_pos, b0, b1, b2) = closest_point_on_triangle(
                    p_pos,
                    ot.v0.position,
                    ot.v1.position,
                    ot.v2.position,
                );
                let delta = q_pos - p_pos;
                let dist_sq = delta.length_squared();
                if dist_sq > best_dist_sq {
                    continue;
                }

                // Strictly outside along outward normal: outer gloves have signed_dist < 0 relative to inner skin,
                // so outer shells can never be mistakenly culled by inner shells.
                let signed_dist = delta.dot(p_nrm);
                if !(MIN_SIGNED_DIST..=MAX_SIGNED_DIST).contains(&signed_dist) {
                    continue;
                }

                let tangential = delta - signed_dist * p_nrm;
                if tangential.length_squared() > MAX_TANGENTIAL_DIST_SQ {
                    continue;
                }

                let mut q_nrm = b0 * ot.v0.normal + b1 * ot.v1.normal + b2 * ot.v2.normal;
                if q_nrm.length_squared() <= 1e-8 {
                    q_nrm = (ot.v1.position - ot.v0.position).cross(ot.v2.position - ot.v0.position);
                }
                if q_nrm.length_squared() <= 1e-8 {
                    continue;
                }
                q_nrm = q_nrm.normalize();

                if q_nrm.dot(p_nrm) < MIN_NORMAL_DOT {
                    continue;
                }

                best_dist_sq = dist_sq;
                nearest_outer_vert = Some(if b0 >= b1 && b0 >= b2 {
                    ot.v0
                } else if b1 >= b2 {
                    ot.v1
                } else {
                    ot.v2
                });
            }

            nearest_outer_vert
        };

    #[inline]
    fn safe_unit_normal(n: Vec3, fallback: Vec3) -> Vec3 {
        if n.length_squared() > 1e-8 {
            n.normalize()
        } else if fallback.length_squared() > 1e-8 {
            fallback.normalize()
        } else {
            Vec3::Z
        }
    }

    fn inset_and_blend_boundary_vertex(
        inner_vert: RetargetedVertex,
        outer_vert: RetargetedVertex,
    ) -> RetargetedVertex {
        let nrm = if inner_vert.normal.length_squared() > 1e-8 {
            inner_vert.normal.normalize()
        } else {
            Vec3::Z
        };
        let pos = inner_vert.position - 0.03 * nrm;

        let mut accum: HashMap<i32, f32> = HashMap::with_capacity(6);
        let mut add_vert = |rv: RetargetedVertex, scale: f32| {
            *accum.entry(rv.bone0).or_insert(0.0) += rv.weight0 * scale;
            if rv.link_count >= 2 && rv.weight1 > 1e-6 {
                *accum.entry(rv.bone1).or_insert(0.0) += rv.weight1 * scale;
            }
            if rv.link_count >= 3 && rv.weight2 > 1e-6 {
                *accum.entry(rv.bone2).or_insert(0.0) += rv.weight2 * scale;
            }
        };
        add_vert(outer_vert, 0.75);
        add_vert(inner_vert, 0.25);
        create_top3_normalized_vertex(pos, inner_vert.normal, inner_vert.uv, &accum, outer_vert.bone0)
    }

    let mut output = Vec::with_capacity(triangles.len());
    for (i, tri) in triangles.iter().copied().enumerate() {
        let distal_set = if tri.is_left {
            left_distal_vm_ids
        } else {
            right_distal_vm_ids
        };
        let is_distal_tri = sum_weight_on_set(&tri.v0, distal_set) >= 0.30
            || sum_weight_on_set(&tri.v1, distal_set) >= 0.30
            || sum_weight_on_set(&tri.v2, distal_set) >= 0.30;

        if !is_distal_tri {
            output.push(tri);
            continue;
        }

        let my_shell_id = tri_shell_ids[i];
        let grid = if tri.is_left {
            left_grid.as_ref()
        } else {
            right_grid.as_ref()
        };
        let face_nrm = (tri.v1.position - tri.v0.position).cross(tri.v2.position - tri.v0.position);

        let n0 = safe_unit_normal(tri.v0.normal, face_nrm);
        let n1 = safe_unit_normal(tri.v1.normal, face_nrm);
        let n2 = safe_unit_normal(tri.v2.normal, face_nrm);

        let g0 = find_outer_shell_cover(tri.v0.position, n0, my_shell_id, grid);
        let g1 = find_outer_shell_cover(tri.v1.position, n1, my_shell_id, grid);
        let g2 = find_outer_shell_cover(tri.v2.position, n2, my_shell_id, grid);

        if g0.is_some() && g1.is_some() && g2.is_some() {
            let centroid_pos = (tri.v0.position + tri.v1.position + tri.v2.position) * (1.0 / 3.0);
            let centroid_nrm = safe_unit_normal(n0 + n1 + n2, face_nrm);
            if find_outer_shell_cover(centroid_pos, centroid_nrm, my_shell_id, grid).is_some() {
                continue; // All 3 vertices + centroid strictly enclosed by an opaque outer shell -> cull
            }
        }

        if g0.is_some() || g1.is_some() || g2.is_some() {
            let nv0 = match g0 {
                Some(outer) => inset_and_blend_boundary_vertex(tri.v0, outer),
                None => tri.v0,
            };
            let nv1 = match g1 {
                Some(outer) => inset_and_blend_boundary_vertex(tri.v1, outer),
                None => tri.v1,
            };
            let nv2 = match g2 {
                Some(outer) => inset_and_blend_boundary_vertex(tri.v2, outer),
                None => tri.v2,
            };
            output.push(VmArmTriangle {
                v0: nv0,
                v1: nv1,
                v2: nv2,
                ..tri
            });
        } else {
            output.push(tri);
        }
    }

    output
}

// -------------------------------------------------------------------------
// Lateral Upper-Arm / Off-Shoulder Sleeve Straddle Coherence (T-Pose -> A-Pose)
// -------------------------------------------------------------------------

/// Precomputed pre-DQS T-pose arm axes and bone classification sets used by
/// [`apply_lateral_sleeve_coherent_weights`].
#[derive(Debug, Clone)]
pub struct LateralSleeveCoherenceContext {
    pub left_upper_arm_src_idx: i32,
    pub right_upper_arm_src_idx: i32,
    pub left_upper_pos: Vec3,
    pub left_lower_pos: Vec3,
    pub right_upper_pos: Vec3,
    pub right_lower_pos: Vec3,
    pub torso_or_clavicle_src_bones: HashSet<i32>,
    pub left_arm_src_bones: HashSet<i32>,
    pub right_arm_src_bones: HashSet<i32>,
}

impl Default for LateralSleeveCoherenceContext {
    fn default() -> Self {
        Self {
            left_upper_arm_src_idx: -1,
            right_upper_arm_src_idx: -1,
            left_upper_pos: Vec3::ZERO,
            left_lower_pos: Vec3::ZERO,
            right_upper_pos: Vec3::ZERO,
            right_lower_pos: Vec3::ZERO,
            torso_or_clavicle_src_bones: HashSet::new(),
            left_arm_src_bones: HashSet::new(),
            right_arm_src_bones: HashSet::new(),
        }
    }
}

#[inline]
fn is_left_arm_role(role: HumanoidBone) -> bool {
    matches!(
        role,
        HumanoidBone::LeftUpperArm
            | HumanoidBone::LeftLowerArm
            | HumanoidBone::LeftHand
            | HumanoidBone::LeftThumbProximal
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
    )
}

#[inline]
fn is_right_arm_role(role: HumanoidBone) -> bool {
    matches!(
        role,
        HumanoidBone::RightUpperArm
            | HumanoidBone::RightLowerArm
            | HumanoidBone::RightHand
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

/// Builds a [`LateralSleeveCoherenceContext`] from the scene bone hierarchy and pre-DQS world bone
/// positions in Source inches. Returns `None` if neither left nor right upper/lower arm bones exist.
pub fn build_lateral_sleeve_coherence_context(
    scene: &AvatarScene,
    pre_dqs_bone_world_pos: &[Vec3],
) -> Option<LateralSleeveCoherenceContext> {
    let bone_count = scene.bones.len();
    if bone_count == 0 || pre_dqs_bone_world_pos.len() < bone_count {
        return None;
    }

    let mut role_to_bone: HashMap<HumanoidBone, usize> = HashMap::new();
    for (i, b) in scene.bones.iter().enumerate() {
        if b.humanoid_role != HumanoidBone::None {
            role_to_bone.entry(b.humanoid_role).or_insert(i);
        }
    }

    let l_pair = role_to_bone
        .get(&HumanoidBone::LeftUpperArm)
        .copied()
        .zip(role_to_bone.get(&HumanoidBone::LeftLowerArm).copied());
    let r_pair = role_to_bone
        .get(&HumanoidBone::RightUpperArm)
        .copied()
        .zip(role_to_bone.get(&HumanoidBone::RightLowerArm).copied());
    if l_pair.is_none() && r_pair.is_none() {
        return None;
    }

    let virtual_drivers = build_virtual_limb_driver_map(scene, &role_to_bone);
    let mut torso_set = HashSet::new();
    let mut left_arm_set = HashSet::new();
    let mut right_arm_set = HashSet::new();

    let resolve_effective_core_role = |b_idx: usize| -> HumanoidBone {
        let mut cur = b_idx as i32;
        let mut guard = 0usize;
        while cur >= 0 && (cur as usize) < bone_count && guard < bone_count {
            guard += 1;
            let cu = cur as usize;
            let role = scene.bones[cu].humanoid_role;
            if role != HumanoidBone::None {
                return role;
            }
            if let Some(&v_driver) = virtual_drivers.get(&cu) {
                if v_driver != cu {
                    cur = v_driver as i32;
                    continue;
                }
            }
            cur = scene.bones[cu].parent_index;
        }
        HumanoidBone::None
    };

    for i in 0..bone_count {
        let eff = resolve_effective_core_role(i);
        if matches!(
            eff,
            HumanoidBone::Spine
                | HumanoidBone::Chest
                | HumanoidBone::UpperChest
                | HumanoidBone::LeftShoulder
                | HumanoidBone::RightShoulder
        ) {
            torso_set.insert(i as i32);
        } else if is_left_arm_role(eff) {
            left_arm_set.insert(i as i32);
        } else if is_right_arm_role(eff) {
            right_arm_set.insert(i as i32);
        }
    }

    Some(LateralSleeveCoherenceContext {
        left_upper_arm_src_idx: l_pair.map_or(-1, |(u, _)| u as i32),
        right_upper_arm_src_idx: r_pair.map_or(-1, |(u, _)| u as i32),
        left_upper_pos: l_pair.map_or(Vec3::ZERO, |(u, _)| pre_dqs_bone_world_pos[u]),
        left_lower_pos: l_pair.map_or(Vec3::ZERO, |(_, l)| pre_dqs_bone_world_pos[l]),
        right_upper_pos: r_pair.map_or(Vec3::ZERO, |(u, _)| pre_dqs_bone_world_pos[u]),
        right_lower_pos: r_pair.map_or(Vec3::ZERO, |(_, l)| pre_dqs_bone_world_pos[l]),
        torso_or_clavicle_src_bones: torso_set,
        left_arm_src_bones: left_arm_set,
        right_arm_src_bones: right_arm_set,
    })
}

/// Pure skinning-weight & anatomical-coverage check (zero mesh-name or BlendShape-count heuristics).
/// Skips base humanoid skin / head / full-body meshes that cover Head/Neck, Hands/Fingers, or Feet,
/// while enabling lateral sleeve coherence on shoulder/arm-spanning garments regardless of mesh name.
pub fn should_skip_lateral_sleeve_coherence(part: &AvatarMeshPart, scene: &AvatarScene) -> bool {
    if part.vertices.is_empty() || scene.bones.is_empty() {
        return true;
    }

    let nearest_role = build_nearest_humanoid_role_map(&scene.bones);
    let vert_count = part.vertices.len();
    let mut arm_verts = 0usize;
    let mut head_neck_verts = 0usize;
    let mut hand_finger_verts = 0usize;
    let mut foot_toe_verts = 0usize;
    let mut torso_verts = 0usize;

    for v in &part.vertices {
        let mut arm_w = 0.0f32;
        let mut head_w = 0.0f32;
        let mut hand_w = 0.0f32;
        let mut foot_w = 0.0f32;
        let mut torso_w = 0.0f32;
        for (b, w) in v.weights.pairs() {
            if w <= 1e-5 || b < 0 || (b as usize) >= nearest_role.len() {
                continue;
            }
            let r = nearest_role[b as usize];
            if is_arm_role(r) {
                arm_w += w;
            } else if is_head_role(r) || r == HumanoidBone::Neck {
                head_w += w;
            } else if is_hand_or_finger_role(r) {
                hand_w += w;
            } else if matches!(
                r,
                HumanoidBone::LeftFoot
                    | HumanoidBone::RightFoot
                    | HumanoidBone::LeftToes
                    | HumanoidBone::RightToes
            ) {
                foot_w += w;
            } else if is_torso_role(r) {
                torso_w += w;
            }
        }

        if arm_w >= 0.20 {
            arm_verts += 1;
        }
        if head_w >= 0.35 {
            head_neck_verts += 1;
        }
        if hand_w >= 0.35 {
            hand_finger_verts += 1;
        }
        if foot_w >= 0.35 {
            foot_toe_verts += 1;
        }
        if torso_w >= 0.25 {
            torso_verts += 1;
        }
    }

    let inv = 1.0 / vert_count as f32;
    let arm_ratio = arm_verts as f32 * inv;
    let head_ratio = head_neck_verts as f32 * inv;
    let hand_ratio = hand_finger_verts as f32 * inv;
    let foot_ratio = foot_toe_verts as f32 * inv;
    let torso_ratio = torso_verts as f32 * inv;

    // No meaningful shoulder/arm coverage -> sleeve coherence has no purpose on this mesh
    if arm_ratio < 0.04 {
        return true;
    }

    // Head/face mesh or full naked humanoid base body spanning head/hands/feet + torso -> skip
    if head_ratio >= 0.12 {
        return true;
    }
    if torso_ratio >= 0.10 && (hand_ratio >= 0.04 || foot_ratio >= 0.04) {
        return true;
    }
    if hand_ratio >= 0.15 || foot_ratio >= 0.15 {
        return true;
    }

    false
}

#[inline]
fn sign_zero(x: f32) -> f32 {
    if x > 0.0 {
        1.0
    } else if x < 0.0 {
        -1.0
    } else {
        0.0
    }
}

/// Transfers torso/clavicle weight onto the matching `UpperArm` bone for outboard lateral sleeve
/// vertices straddling torso and arm during T-Pose -> A-Pose folding, with C1 smoothstep falloff
/// along lateral X, axial `t`, radial `r`, and existing arm weight `w_arm`.
pub fn apply_lateral_sleeve_coherent_weights(
    weight_pairs: &mut [(i32, f32)],
    pre_dqs_pos_src: Vec3,
    ctx: &LateralSleeveCoherenceContext,
) {
    let mut w_torso = 0.0f32;
    let mut w_left = 0.0f32;
    let mut w_right = 0.0f32;

    for &(b, w) in weight_pairs.iter() {
        if w <= 1e-6 || b < 0 {
            continue;
        }
        if ctx.torso_or_clavicle_src_bones.contains(&b) {
            w_torso += w;
        } else if ctx.left_arm_src_bones.contains(&b) {
            w_left += w;
        } else if ctx.right_arm_src_bones.contains(&b) {
            w_right += w;
        }
    }

    if w_torso <= 0.05 || (w_left <= 0.05 && w_right <= 0.05) {
        return;
    }

    let is_left = w_left >= w_right;
    let upper_idx = if is_left {
        ctx.left_upper_arm_src_idx
    } else {
        ctx.right_upper_arm_src_idx
    };
    if upper_idx < 0 {
        return;
    }

    let (upper_pos, lower_pos) = if is_left {
        (ctx.left_upper_pos, ctx.left_lower_pos)
    } else {
        (ctx.right_upper_pos, ctx.right_lower_pos)
    };
    let arm_vec = lower_pos - upper_pos;
    let arm_len = arm_vec.length();
    if arm_len < 1.0 {
        return;
    }

    // Strict T-Pose-space outboard lateral X gate:
    // In pre-DQS VRChat T-Pose space (Source inches), X is the lateral left/right axis.
    // Ribcage/torso vertices lie inboard of UpperArm_T.X (|X_tpose| <= |UpperArm_T.X|) and must
    // suffer 0.0 weight modification so raising the arm never pulls ribcage skin through a dress.
    let dx_arm = lower_pos.x - upper_pos.x;
    let side_sign = if dx_arm.abs() > 1e-3 {
        sign_zero(dx_arm)
    } else {
        sign_zero(upper_pos.x)
    };
    let mut lateral_ramp = 1.0f32;
    if side_sign != 0.0 {
        let lateral_past_shoulder = (pre_dqs_pos_src.x - upper_pos.x) * side_sign;
        let lateral_margin = (arm_len * 0.08).max(0.5);
        if lateral_past_shoulder <= lateral_margin {
            return;
        }
        let lat_u = ((lateral_past_shoulder - lateral_margin) / (arm_len * 0.25).max(1.0))
            .clamp(0.0, 1.0);
        lateral_ramp = lat_u * lat_u * (3.0 - 2.0 * lat_u);
    }

    let t = (pre_dqs_pos_src - upper_pos).dot(arm_vec) / (arm_len * arm_len);
    if t <= 0.12 || t > 1.30 {
        return;
    }

    let proj = upper_pos + t.clamp(0.0, 1.15) * arm_vec;
    let r = pre_dqs_pos_src.distance(proj);
    let r_outer = (arm_len * 0.55).max(4.5);
    if r >= r_outer {
        return;
    }

    // Smooth C1 falloff along all boundaries (outboard lateral X, axial t_tpose, radial r, and wArm)
    // so there is never a hard step cliff that rips adjacent sleeve/cardigan/collar vertices apart.
    let u = ((t - 0.12) / 0.30).clamp(0.0, 1.0);
    let mut axial_ramp = u * u * (3.0 - 2.0 * u);
    if t > 1.05 {
        let t_out = ((1.30 - t) / 0.25).clamp(0.0, 1.0);
        axial_ramp *= t_out * t_out * (3.0 - 2.0 * t_out);
    }

    let r_inner = r_outer * 0.55;
    let r_u = ((r_outer - r) / (r_outer - r_inner).max(1e-4)).clamp(0.0, 1.0);
    let radial_ramp = r_u * r_u * (3.0 - 2.0 * r_u);

    let w_arm = if is_left { w_left } else { w_right };
    let w_arm_u = ((w_arm - 0.05) / 0.30).clamp(0.0, 1.0);
    let w_arm_ramp = w_arm_u * w_arm_u * (3.0 - 2.0 * w_arm_u);

    let alpha = lateral_ramp * axial_ramp * radial_ramp * w_arm_ramp;
    if alpha <= 1e-4 {
        return;
    }

    let mut transferred = 0.0f32;
    let mut existing_upper_slot: Option<usize> = None;

    for (k, slot) in weight_pairs.iter_mut().enumerate() {
        let (b, w) = *slot;
        if b == upper_idx && w > 0.0 {
            existing_upper_slot = Some(k);
        }

        if w > 1e-6 && b >= 0 && ctx.torso_or_clavicle_src_bones.contains(&b) {
            let take = w * alpha;
            transferred += take;
            let rem = w - take;
            *slot = if rem > 1e-5 { (b, rem) } else { (0, 0.0) };
        }
    }

    if transferred <= 1e-5 {
        return;
    }

    if let Some(slot_idx) = existing_upper_slot {
        weight_pairs[slot_idx] = (upper_idx, weight_pairs[slot_idx].1 + transferred);
    } else {
        let mut empty_slot: Option<usize> = None;
        let mut best_fallback_slot: Option<usize> = None;
        let mut smallest_weight = f32::INFINITY;
        for (k, &(_, w)) in weight_pairs.iter().enumerate() {
            if w <= 1e-6 {
                empty_slot = Some(k);
                break;
            }
            if w < smallest_weight {
                smallest_weight = w;
                best_fallback_slot = Some(k);
            }
        }

        if let Some(es) = empty_slot {
            weight_pairs[es] = (upper_idx, transferred);
        } else if let Some(fb) = best_fallback_slot {
            // Merge into the smallest slot (or transfer to an existing arm slot on the same side)
            let arm_set = if is_left {
                &ctx.left_arm_src_bones
            } else {
                &ctx.right_arm_src_bones
            };
            let arm_slot = weight_pairs
                .iter()
                .position(|&(b, w)| w > 1e-6 && arm_set.contains(&b));
            if let Some(a_idx) = arm_slot {
                weight_pairs[a_idx] = (weight_pairs[a_idx].0, weight_pairs[a_idx].1 + transferred);
            } else {
                weight_pairs[fb] = (upper_idx, weight_pairs[fb].1 + transferred);
            }
        }
    }

    let sum: f32 = weight_pairs
        .iter()
        .filter(|&&(_, w)| w > 0.0)
        .map(|&(_, w)| w)
        .sum();
    if sum > 1e-6 {
        let inv = 1.0 / sum;
        for slot in weight_pairs.iter_mut() {
            if slot.1 > 0.0 {
                slot.1 *= inv;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use glam::Mat4;

    fn make_bone(
        index: i32,
        parent_index: i32,
        name: &str,
        role: HumanoidBone,
        scale: Vec3,
    ) -> AvatarBone {
        AvatarBone {
            index,
            parent_index,
            name: name.to_owned(),
            local_scale: scale,
            humanoid_role: role,
            ..Default::default()
        }
    }

    fn make_vertex(pos: Vec3, nrm: Vec3, weights: BoneWeight4) -> AvatarVertex {
        AvatarVertex {
            position: pos,
            normal: nrm,
            uv: Vec2::new(0.25, 0.25),
            weights,
        }
    }

    fn make_vm_bone(id: i32, parent_id: i32, name: &str, world_pos: Vec3) -> SmdBone {
        SmdBone {
            id,
            name: name.to_owned(),
            parent_id,
            world_matrix: Mat4::from_translation(world_pos),
            ..Default::default()
        }
    }

    fn make_retargeted_vert(pos: Vec3, nrm: Vec3, uv: Vec2, bone0: i32) -> RetargetedVertex {
        RetargetedVertex {
            position: pos,
            normal: nrm,
            uv,
            bone0,
            weight0: 1.0,
            link_count: 1,
            ..Default::default()
        }
    }

    /// Generates an open cylindrical tube of `VmArmTriangle`s centered along the X axis
    /// from `x_start` to `x_end`, with `rings` axial segments and `segs` radial segments.
    fn make_x_tube_triangles(
        material_index: i32,
        is_opaque: bool,
        is_left: bool,
        x_start: f32,
        x_end: f32,
        radius: f32,
        rings: usize,
        segs: usize,
        bone_id: i32,
    ) -> Vec<VmArmTriangle> {
        let mut tris = Vec::with_capacity(rings * segs * 2);
        for r in 0..rings {
            let x0 = x_start + (x_end - x_start) * (r as f32 / rings as f32);
            let x1 = x_start + (x_end - x_start) * ((r + 1) as f32 / rings as f32);
            for s in 0..segs {
                let a0 = (s as f32 / segs as f32) * 2.0 * PI;
                let a1 = (((s + 1) % segs) as f32 / segs as f32) * 2.0 * PI;
                let n0 = Vec3::new(0.0, a0.cos(), a0.sin());
                let n1 = Vec3::new(0.0, a1.cos(), a1.sin());
                let p00 = Vec3::new(x0, radius * n0.y, radius * n0.z);
                let p10 = Vec3::new(x1, radius * n0.y, radius * n0.z);
                let p11 = Vec3::new(x1, radius * n1.y, radius * n1.z);
                let p01 = Vec3::new(x0, radius * n1.y, radius * n1.z);

                let u0 = s as f32 / segs as f32;
                let u1 = (s + 1) as f32 / segs as f32;
                let v0_uv = r as f32 / rings as f32;
                let v1_uv = (r + 1) as f32 / rings as f32;

                let rv00 = make_retargeted_vert(p00, n0, Vec2::new(u0, v0_uv), bone_id);
                let rv10 = make_retargeted_vert(p10, n0, Vec2::new(u0, v1_uv), bone_id);
                let rv11 = make_retargeted_vert(p11, n1, Vec2::new(u1, v1_uv), bone_id);
                let rv01 = make_retargeted_vert(p01, n1, Vec2::new(u1, v0_uv), bone_id);

                // Outward-facing winding around +X axis: (p00 -> p01 -> p11) has outward normal +r
                tris.push(VmArmTriangle {
                    material_index,
                    is_opaque,
                    is_left,
                    v0: rv00,
                    v1: rv01,
                    v2: rv11,
                });
                tris.push(VmArmTriangle {
                    material_index,
                    is_opaque,
                    is_left,
                    v0: rv00,
                    v1: rv11,
                    v2: rv10,
                });
            }
        }
        tris
    }

    #[test]
    fn zero_scale_sanitization_drops_hidden_tris_renormalizes_partial_and_remaps_blendshapes() {
        let bones = vec![
            make_bone(0, -1, "Hips", HumanoidBone::Hips, Vec3::ONE),
            make_bone(1, 0, "HiddenPropRoot", HumanoidBone::None, Vec3::ZERO),
            make_bone(2, 1, "HiddenPropChild", HumanoidBone::None, Vec3::ONE),
        ];
        let zero_mask = detect_zero_scale_bone_subtrees(&bones);
        assert_eq!(zero_mask, vec![false, true, true]);

        let part = AvatarMeshPart {
            name: "Outfit".to_owned(),
            vertices: vec![
                // Tri 0: weighted 100% to child of zero-scale bone -> must be dropped
                make_vertex(Vec3::new(0.0, 0.0, 0.0), Vec3::Z, BoneWeight4::single(2)),
                make_vertex(Vec3::new(1.0, 0.0, 0.0), Vec3::Z, BoneWeight4::single(2)),
                make_vertex(Vec3::new(0.0, 1.0, 0.0), Vec3::Z, BoneWeight4::single(2)),
                // Tri 1: partial 20% zero-scale weight + 80% hips -> kept, stripped & renormalized to 1.0 hips
                make_vertex(
                    Vec3::new(2.0, 0.0, 0.0),
                    Vec3::Z,
                    BoneWeight4 {
                        bone0: 0,
                        bone1: 2,
                        weight0: 0.8,
                        weight1: 0.2,
                        ..Default::default()
                    },
                ),
                make_vertex(Vec3::new(3.0, 0.0, 0.0), Vec3::Z, BoneWeight4::single(0)),
                make_vertex(Vec3::new(2.0, 1.0, 0.0), Vec3::Z, BoneWeight4::single(0)),
            ],
            sub_meshes: vec![AvatarSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: 6,
            }],
            blend_shapes: vec![AvatarBlendShapeChannel {
                name: "Shrink".to_owned(),
                vertex_indices: vec![1, 3, 5],
                position_deltas: vec![Vec3::X, Vec3::Y, Vec3::Z],
                normal_deltas: vec![Vec3::ZERO, Vec3::X, Vec3::Y],
                applied_weight: 25.0,
            }],
            ..Default::default()
        };

        let cleaned = sanitize_zero_scale_bone_geometry(&part, &zero_mask)
            .expect("should sanitize triangles touching zero-scale bones");
        assert_eq!(cleaned.vertices.len(), 3);
        assert_eq!(cleaned.sub_meshes.len(), 1);
        assert_eq!(cleaned.sub_meshes[0].start_vertex, 0);
        assert_eq!(cleaned.sub_meshes[0].vertex_count, 3);

        // Partial weight on surviving vertex 0 (was old vertex 3) was stripped & renormalized to 1.0
        let w = cleaned.vertices[0].weights;
        assert_eq!(w.bone0, 0);
        assert!((w.weight0 - 1.0).abs() < 1e-5);
        assert_eq!(w.weight1, 0.0);

        // Blendshape vertex indices remapped: old 1 dropped, old 3 -> 0, old 5 -> 2
        assert_eq!(cleaned.blend_shapes.len(), 1);
        assert_eq!(cleaned.blend_shapes[0].vertex_indices, vec![0, 2]);
        assert_eq!(cleaned.blend_shapes[0].position_deltas, vec![Vec3::Y, Vec3::Z]);
        assert_eq!(cleaned.blend_shapes[0].applied_weight, 25.0);

        // Fast path: already-clean mesh returns None
        assert!(sanitize_zero_scale_bone_geometry(&cleaned, &zero_mask).is_none());
    }

    #[test]
    fn occluded_body_skin_culling_culls_covered_interior_preserves_3ring_margin_and_protected_head() {
        let bones = vec![
            make_bone(0, -1, "Hips", HumanoidBone::Hips, Vec3::ONE),
            make_bone(1, 0, "Chest", HumanoidBone::Chest, Vec3::ONE),
            make_bone(2, 1, "Head", HumanoidBone::Head, Vec3::ONE),
            make_bone(3, 1, "L_UpperArm", HumanoidBone::LeftUpperArm, Vec3::ONE),
            make_bone(4, 0, "L_LowerLeg", HumanoidBone::LeftLowerLeg, Vec3::ONE),
        ];

        let mut scene = AvatarScene::default();
        scene.bones = bones;
        scene.materials = vec![
            AvatarMaterial {
                index: 0,
                name: "BodySkin".to_owned(),
                alpha_mode: MaterialAlphaMode::Opaque,
                has_explicit_unity_material: true,
                ..Default::default()
            },
            AvatarMaterial {
                index: 1,
                name: "JacketOpaque".to_owned(),
                alpha_mode: MaterialAlphaMode::Opaque,
                has_explicit_unity_material: true,
                ..Default::default()
            },
            AvatarMaterial {
                index: 2,
                name: "SheerLace".to_owned(),
                alpha_mode: MaterialAlphaMode::Translucent,
                has_explicit_unity_material: true,
                ..Default::default()
            },
        ];

        // Build a 12x12 flat torso skin grid at z = 0 facing +Z (each cell = 0.02m -> 0.24m x 0.24m)
        // Row y=0..12: row 11 is weighted to Head (protected!), rows 0..11 weighted to Chest.
        // Also add 1 arm triangle & 1 lower-leg triangle so the body part passes candidate detection.
        let nx = 12usize;
        let ny = 12usize;
        let cell = 0.02f32;
        let mut body_verts = Vec::with_capacity(nx * ny * 6 + 6);
        for iy in 0..ny {
            for ix in 0..nx {
                let x0 = ix as f32 * cell;
                let x1 = (ix + 1) as f32 * cell;
                let y0 = iy as f32 * cell;
                let y1 = (iy + 1) as f32 * cell;
                let bw = if iy == ny - 1 {
                    BoneWeight4::single(2) // Head (protected)
                } else {
                    BoneWeight4::single(1) // Chest
                };
                let p00 = make_vertex(Vec3::new(x0, y0, 0.0), Vec3::Z, bw);
                let p10 = make_vertex(Vec3::new(x1, y0, 0.0), Vec3::Z, bw);
                let p11 = make_vertex(Vec3::new(x1, y1, 0.0), Vec3::Z, bw);
                let p01 = make_vertex(Vec3::new(x0, y1, 0.0), Vec3::Z, bw);
                body_verts.extend_from_slice(&[p00, p10, p11, p00, p11, p01]);
            }
        }
        // Extra arm & leg triangles far away so candidate check sees torso + arm + lower leg
        body_verts.extend_from_slice(&[
            make_vertex(Vec3::new(1.0, 0.0, 0.0), Vec3::Z, BoneWeight4::single(3)),
            make_vertex(Vec3::new(1.02, 0.0, 0.0), Vec3::Z, BoneWeight4::single(3)),
            make_vertex(Vec3::new(1.0, 0.02, 0.0), Vec3::Z, BoneWeight4::single(3)),
            make_vertex(Vec3::new(2.0, 0.0, 0.0), Vec3::Z, BoneWeight4::single(4)),
            make_vertex(Vec3::new(2.02, 0.0, 0.0), Vec3::Z, BoneWeight4::single(4)),
            make_vertex(Vec3::new(2.0, 0.02, 0.0), Vec3::Z, BoneWeight4::single(4)),
        ]);

        let body_part = AvatarMeshPart {
            name: "Body".to_owned(),
            sub_meshes: vec![AvatarSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: body_verts.len(),
            }],
            vertices: body_verts,
            ..Default::default()
        };

        // Opaque jacket quad hovering at z = 0.01m covering the ENTIRE grid including the head row,
        // with a tiny 1-cell pinhole gap at (ix=5, iy=5) to test pinhole denoising!
        let mut jacket_verts = Vec::new();
        for iy in 0..ny {
            for ix in 0..nx {
                if ix == 5 && iy == 5 {
                    continue; // Tiny 2-tri pinhole inside covered jacket
                }
                let x0 = ix as f32 * cell - 0.001;
                let x1 = (ix + 1) as f32 * cell + 0.001;
                let y0 = iy as f32 * cell - 0.001;
                let y1 = (iy + 1) as f32 * cell + 0.001;
                let bw = BoneWeight4::single(1);
                let p00 = make_vertex(Vec3::new(x0, y0, 0.01), Vec3::Z, bw);
                let p10 = make_vertex(Vec3::new(x1, y0, 0.01), Vec3::Z, bw);
                let p11 = make_vertex(Vec3::new(x1, y1, 0.01), Vec3::Z, bw);
                let p01 = make_vertex(Vec3::new(x0, y1, 0.01), Vec3::Z, bw);
                jacket_verts.extend_from_slice(&[p00, p10, p11, p00, p11, p01]);
            }
        }
        // Extend jacket overhang outside grid border except at the top (so border x=0/11, y=0 are covered)
        let pad_quad = |x0: f32, x1: f32, y0: f32, y1: f32, dst: &mut Vec<AvatarVertex>| {
            let bw = BoneWeight4::single(1);
            let p00 = make_vertex(Vec3::new(x0, y0, 0.01), Vec3::Z, bw);
            let p10 = make_vertex(Vec3::new(x1, y0, 0.01), Vec3::Z, bw);
            let p11 = make_vertex(Vec3::new(x1, y1, 0.01), Vec3::Z, bw);
            let p01 = make_vertex(Vec3::new(x0, y1, 0.01), Vec3::Z, bw);
            dst.extend_from_slice(&[p00, p10, p11, p00, p11, p01]);
        };
        pad_quad(-0.10, 0.34, -0.10, 0.002, &mut jacket_verts);
        pad_quad(-0.10, 0.002, -0.10, 0.34, &mut jacket_verts);
        pad_quad(0.238, 0.34, -0.10, 0.34, &mut jacket_verts);

        let jacket_part = AvatarMeshPart {
            name: "Jacket".to_owned(),
            sub_meshes: vec![AvatarSubMesh {
                material_index: 1,
                start_vertex: 0,
                vertex_count: jacket_verts.len(),
            }],
            vertices: jacket_verts,
            ..Default::default()
        };

        // Also test a translucent clothing part -> must NOT cull anything
        let lace_part = AvatarMeshPart {
            name: "Lace".to_owned(),
            sub_meshes: vec![AvatarSubMesh {
                material_index: 2,
                start_vertex: 0,
                vertex_count: jacket_part.vertices.len(),
            }],
            vertices: jacket_part.vertices.clone(),
            ..Default::default()
        };
        assert!(
            cull_occluded_body_skin_triangles(&scene, &body_part, &[&lace_part], None).is_none(),
            "translucent mesh must never occlude body skin"
        );

        let parts = vec![
            (&body_part, PartExportMode::AlwaysVisible),
            (&jacket_part, PartExportMode::AlwaysVisible),
        ];
        let candidates = identify_humanoid_body_skin_candidate_parts(&scene, &parts, 100);
        assert!(candidates.contains(&0));
        assert!(!candidates.contains(&1));

        let culled_map = cull_occluded_body_skin_parts(&scene, &parts, 100);
        let culled_body = culled_map
            .get(&0)
            .expect("body skin should have deep interior torso tris culled");

        assert!(
            culled_body.triangle_count() < body_part.triangle_count(),
            "covered interior torso triangles should be culled"
        );

        // Head row (iy == 11 -> y >= 0.22) must be 100% preserved despite being under the jacket
        let head_tris_before = body_part
            .vertices
            .chunks_exact(3)
            .filter(|tri| tri[0].weights.bone0 == 2)
            .count();
        let head_tris_after = culled_body
            .vertices
            .chunks_exact(3)
            .filter(|tri| tri[0].weights.bone0 == 2)
            .count();
        assert_eq!(head_tris_after, head_tris_before);

        // Deep interior torso row iy=2 (y in [0.04, 0.06], far from head row iy=11) should be culled,
        // and the pinhole at (5,5) should have been denoised & culled rather than expanding a patch.
        let iy5_ix5_kept = culled_body.vertices.chunks_exact(3).any(|tri| {
            let c = (tri[0].position + tri[1].position + tri[2].position) / 3.0;
            c.x > 5.0 * cell && c.x < 6.0 * cell && c.y > 5.0 * cell && c.y < 6.0 * cell
        });
        assert!(
            !iy5_ix5_kept,
            "interior 2-tri pinhole should be denoised and culled"
        );

        // 3-ring safety erosion around head row iy=11 keeps row iy=9 (2 rings away from iy=11)
        let iy9_kept = culled_body.vertices.chunks_exact(3).any(|tri| {
            let c = (tri[0].position + tri[1].position + tri[2].position) / 3.0;
            c.y > 9.0 * cell && c.y < 10.0 * cell
        });
        assert!(
            iy9_kept,
            "3-ring topological safety erosion must preserve border rings adjacent to exposed/protected head"
        );
    }

    #[test]
    fn vm_sleeve_culling_flare_compression_and_proximal_capping_work_end_to_end() {
        let vm_bones = vec![
            make_vm_bone(0, -1, "ValveBiped.Bip01_L_UpperArm", Vec3::new(0.0, 0.0, 0.0)),
            make_vm_bone(1, 0, "ValveBiped.Bip01_L_Forearm", Vec3::new(10.0, 0.0, 0.0)),
            make_vm_bone(2, 1, "ValveBiped.Bip01_L_Hand", Vec3::new(20.0, 0.0, 0.0)),
            make_vm_bone(3, 2, "ValveBiped.Bip01_L_Finger1", Vec3::new(23.0, 0.0, 0.0)),
        ];

        // Concentric inner arm skin tube (radius 1.1") + outer opaque sleeve tube (radius 2.0")
        let inner_arm = make_x_tube_triangles(0, true, true, 0.0, 18.0, 1.1, 10, 16, 0);
        let outer_sleeve = make_x_tube_triangles(1, true, true, 0.0, 17.0, 2.0, 10, 16, 0);
        // Exposed hand triangle weighted to Hand bone -> must never be culled
        let hand_tri = VmArmTriangle {
            material_index: 0,
            is_opaque: true,
            is_left: true,
            v0: make_retargeted_vert(Vec3::new(19.0, 0.5, 0.0), Vec3::Y, Vec2::ZERO, 2),
            v1: make_retargeted_vert(Vec3::new(20.0, 0.5, 0.0), Vec3::Y, Vec2::X, 2),
            v2: make_retargeted_vert(Vec3::new(19.5, 0.5, 0.8), Vec3::Y, Vec2::Y, 2),
        };

        let mut all_tris = Vec::new();
        all_tris.extend_from_slice(&inner_arm);
        all_tris.extend_from_slice(&outer_sleeve);
        all_tris.push(hand_tri);

        // 1. Topological shell partition identifies 3 distinct shells (inner, outer, hand)
        let (shell_ids, shell_areas) = partition_topological_shells(&all_tris);
        assert_eq!(shell_areas.len(), 3);
        assert_ne!(shell_ids[0], shell_ids[inner_arm.len()]);

        // 2. Sleeve culling removes enclosed inner arm triangles while keeping outer sleeve & hand
        let after_sleeve = cull_sleeve_covered_inner_arm_triangles(all_tris, &vm_bones);
        let remaining_inner = after_sleeve.iter().filter(|t| t.material_index == 0 && t.v0.bone0 == 0).count();
        let remaining_outer = after_sleeve.iter().filter(|t| t.material_index == 1).count();
        let remaining_hand = after_sleeve.iter().filter(|t| t.v0.bone0 == 2).count();
        assert!(
            remaining_inner < inner_arm.len() / 2,
            "majority of sleeve-enclosed inner arm triangles should be culled (remaining={remaining_inner})"
        );
        assert_eq!(remaining_outer, outer_sleeve.len());
        assert_eq!(remaining_hand, 1);

        // 3. Extreme giant-sleeve safety clamp preserves normal forearm/hoodie cuffs (no tanh cylinder flattening)
        //    and only clamps extreme > 4.5" sleeves into (4.50, 5.75), leaving fingers untouched.
        let mut flare_tris = vec![
            VmArmTriangle {
                material_index: 1,
                is_opaque: true,
                is_left: true,
                v0: make_retargeted_vert(Vec3::new(15.0, 3.2, 0.0), Vec3::Y, Vec2::ZERO, 1), // normal hoodie cuff r=3.2 -> untouched
                v1: make_retargeted_vert(Vec3::new(15.0, 7.5, 0.0), Vec3::Y, Vec2::ZERO, 1), // giant bell sleeve r=7.5 -> clamped into (4.50, 5.75)
                v2: make_retargeted_vert(Vec3::new(22.0, 7.5, 0.0), Vec3::Y, Vec2::ZERO, 3), // finger r=7.5 -> untouched
            },
        ];
        compress_excessive_first_person_sleeve_flare(&mut flare_tris, &vm_bones);
        assert!(
            (flare_tris[0].v0.position.y - 3.2).abs() < 1e-5,
            "normal forearm/hoodie cuff (r=3.2) must not be flattened by tanh, got {}",
            flare_tris[0].v0.position.y
        );
        assert!(
            flare_tris[0].v1.position.y > 4.50 && flare_tris[0].v1.position.y < 5.75,
            "extreme giant sleeve (r=7.5) should soft-clamp into (4.50, 5.75), got {}",
            flare_tris[0].v1.position.y
        );
        assert!(
            (flare_tris[0].v2.position.y - 7.5).abs() < 1e-5,
            "finger-weighted vertex must never be compressed"
        );

        // 4. Recessed multi-bone conformal proximal boundary capping closes only the outermost proximal shell at x=0
        let mut cap_input = Vec::new();
        cap_input.extend_from_slice(&make_x_tube_triangles(0, true, true, 0.0, 8.0, 1.1, 4, 12, 0));
        cap_input.extend_from_slice(&make_x_tube_triangles(1, true, true, 0.0, 8.0, 2.0, 4, 12, 0));
        let before_cap = cap_input.len();
        let left_distal: HashSet<i32> = [2, 3].into_iter().collect();
        let right_distal: HashSet<i32> = HashSet::new();
        cap_proximal_arm_open_boundaries(&mut cap_input, &vm_bones, &left_distal, &right_distal);

        let added = &cap_input[before_cap..];
        assert_eq!(
            added.len(),
            36,
            "outer 12-gon proximal ring should emit 12 * 3 = 36 recessed bevel+fan cap triangles"
        );
        assert!(
            added.iter().all(|t| t.material_index == 1),
            "only the outermost sleeve shell (mat 1, inheriting adjacent material with zero v_arms_cuff_cap) should be capped"
        );
        for t in added {
            // Every cap triangle normal should face proximally (-X)
            let fnrm = (t.v1.position - t.v0.position).cross(t.v2.position - t.v0.position);
            assert!(
                fnrm.x < 0.0,
                "proximal cap winding must face outward (-X), got {:?}",
                fnrm
            );
            // Every cap vertex must preserve exact UpperArm boundary seam weights (never inject
            // foreign Forearm shear onto a 100% UpperArm shoulder rim) and lie flush on the
            // boundary plane (x in [-1e-4, 1e-4], no outward -X spike, radial <= 2.0).
            for v in [t.v0, t.v1, t.v2] {
                assert!(
                    v.bone0 == 0 && (v.weight0 - 1.0).abs() < 1e-5,
                    "proximal cap on pure-UpperArm rim must preserve exact UpperArm seam weights without injecting Forearm shear, got bone0={} w0={} link_count={}",
                    v.bone0,
                    v.weight0,
                    v.link_count
                );
                assert!(
                    v.position.x >= -1e-4 && v.position.x <= 1e-4,
                    "proximal cap vertex must lie flush on boundary plane without outward -X spike or inward funnel, got x={}",
                    v.position.x
                );
                let radial = (v.position.y * v.position.y + v.position.z * v.position.z).sqrt();
                assert!(
                    radial <= 2.0 + 1e-3,
                    "proximal cap vertex must stay inside sleeve radius 2.0, got r={radial}"
                );
            }
        }
    }

    #[test]
    fn proximal_cap_handles_uv_seam_split_vertices_enforces_outward_winding_and_preserves_seam_weights() {
        let vm_bones = vec![
            make_vm_bone(0, -1, "ValveBiped.Bip01_L_UpperArm", Vec3::new(0.0, 0.0, 0.0)),
            make_vm_bone(1, 0, "ValveBiped.Bip01_L_Forearm", Vec3::new(10.0, 0.0, 0.0)),
            make_vm_bone(2, 1, "ValveBiped.Bip01_L_Hand", Vec3::new(20.0, 0.0, 0.0)),
        ];

        // Build an oblique proximal upper-arm cylinder (x slanted across [-0.5, 1.5]) with an
        // explicit UV seam at theta = 0 / 2pi (same 3D coordinates, disjoint UV.x = 0.0 vs 1.0).
        // Half the rim is 100% UpperArm; no vertex has Forearm weight, so the cap must stay
        // 100% seam-coherent with UpperArm (zero Forearm shear) and close all 16 edges.
        let segs = 16usize;
        let radius = 1.6f32;
        let mut tris = Vec::new();
        for s in 0..segs {
            let a0 = (s as f32 / segs as f32) * 2.0 * PI;
            let a1 = ((s + 1) as f32 / segs as f32) * 2.0 * PI;
            let u0 = s as f32 / segs as f32;
            let u1 = (s + 1) as f32 / segs as f32; // distinct at seam: 0.0 vs 1.0

            let p0_prox = Vec3::new(0.5 + 0.8 * a0.cos(), radius * a0.cos(), radius * a0.sin());
            let p1_prox = Vec3::new(0.5 + 0.8 * a1.cos(), radius * a1.cos(), radius * a1.sin());
            let p0_dist = Vec3::new(5.5, radius * a0.cos(), radius * a0.sin());
            let p1_dist = Vec3::new(5.5, radius * a1.cos(), radius * a1.sin());

            let n0 = Vec3::new(0.0, a0.cos(), a0.sin()).normalize();
            let n1 = Vec3::new(0.0, a1.cos(), a1.sin()).normalize();

            let v00 = make_retargeted_vert(p0_prox, n0, Vec2::new(u0, 0.0), 0);
            let v10 = make_retargeted_vert(p1_prox, n1, Vec2::new(u1, 0.0), 0);
            let v01 = make_retargeted_vert(p0_dist, n0, Vec2::new(u0, 0.5), 0);
            let v11 = make_retargeted_vert(p1_dist, n1, Vec2::new(u1, 0.5), 0);

            tris.push(VmArmTriangle {
                material_index: 5,
                is_opaque: true,
                is_left: true,
                v0: v00,
                v1: v01,
                v2: v11,
            });
            tris.push(VmArmTriangle {
                material_index: 5,
                is_opaque: true,
                is_left: true,
                v0: v00,
                v1: v11,
                v2: v10,
            });
        }

        let before = tris.len();
        let left_distal: HashSet<i32> = [2].into_iter().collect();
        let right_distal: HashSet<i32> = HashSet::new();
        cap_proximal_arm_open_boundaries(&mut tris, &vm_bones, &left_distal, &right_distal);

        let added = &tris[before..];
        assert_eq!(
            added.len(),
            segs * 3,
            "UV-seam split 16-gon oblique shoulder loop must close completely with 16 * 3 = 48 cap triangles"
        );

        // Oblique plane normal points roughly (-1, 0.5, 0) normalized; verify every cap triangle
        // faces outward along the oblique cut plane (zero flipped/backface-culled triangles) and
        // preserves exact UpperArm seam weights (zero Forearm shear injection).
        let expected_plane_outward = Vec3::new(-1.0, 0.5, 0.0).normalize();
        for t in added {
            let fnrm = (t.v1.position - t.v0.position).cross(t.v2.position - t.v0.position);
            assert!(
                fnrm.dot(expected_plane_outward) > 0.0,
                "every oblique cap triangle must have outward winding along loop plane normal, got fnrm={fnrm:?}"
            );
            for v in [t.v0, t.v1, t.v2] {
                assert_eq!(v.bone0, 0);
                assert!(
                    (v.weight0 - 1.0).abs() < 1e-5 && v.link_count == 1,
                    "cap must preserve pure-UpperArm seam weights without injecting Forearm shear, got bone0={} w0={} link_count={}",
                    v.bone0,
                    v.weight0,
                    v.link_count
                );
            }
        }
    }

    #[test]
    fn glove_inner_skin_culling_culls_enclosed_skin_and_insets_boundary_without_culling_glove() {
        let left_distal: HashSet<i32> = [2].into_iter().collect();
        let right_distal: HashSet<i32> = HashSet::new();

        // Outer opaque glove patch at z = 0.15 facing +Z covering x in [0, 3], y in [0, 3] (area = 9 sq in >= 0.8)
        let glove_quad = |x0: f32, x1: f32, y0: f32, y1: f32| -> [VmArmTriangle; 2] {
            let v00 = make_retargeted_vert(Vec3::new(x0, y0, 0.15), Vec3::Z, Vec2::ZERO, 2);
            let v10 = make_retargeted_vert(Vec3::new(x1, y0, 0.15), Vec3::Z, Vec2::X, 2);
            let v11 = make_retargeted_vert(Vec3::new(x1, y1, 0.15), Vec3::Z, Vec2::ONE, 2);
            let v01 = make_retargeted_vert(Vec3::new(x0, y1, 0.15), Vec3::Z, Vec2::Y, 2);
            [
                VmArmTriangle {
                    material_index: 1,
                    is_opaque: true,
                    is_left: true,
                    v0: v00,
                    v1: v10,
                    v2: v11,
                },
                VmArmTriangle {
                    material_index: 1,
                    is_opaque: true,
                    is_left: true,
                    v0: v00,
                    v1: v11,
                    v2: v01,
                },
            ]
        };

        // Inner skin triangle strictly enclosed under the glove at z = 0.0 (signedDist = 0.15 in [0.004, 0.38])
        let covered_skin = VmArmTriangle {
            material_index: 0,
            is_opaque: true,
            is_left: true,
            v0: make_retargeted_vert(Vec3::new(1.0, 1.0, 0.0), Vec3::Z, Vec2::ZERO, 2),
            v1: make_retargeted_vert(Vec3::new(2.0, 1.0, 0.0), Vec3::Z, Vec2::X, 2),
            v2: make_retargeted_vert(Vec3::new(1.5, 2.0, 0.0), Vec3::Z, Vec2::Y, 2),
        };

        // Boundary skin triangle: v0 under glove (x=2.8), v1 & v2 exposed outside (x=4.5)
        let boundary_skin = VmArmTriangle {
            material_index: 0,
            is_opaque: true,
            is_left: true,
            v0: make_retargeted_vert(Vec3::new(2.8, 1.5, 0.0), Vec3::Z, Vec2::ZERO, 2),
            v1: make_retargeted_vert(Vec3::new(4.5, 1.0, 0.0), Vec3::Z, Vec2::X, 2),
            v2: make_retargeted_vert(Vec3::new(4.5, 2.0, 0.0), Vec3::Z, Vec2::Y, 2),
        };

        let mut tris = Vec::new();
        tris.extend_from_slice(&glove_quad(0.0, 3.0, 0.0, 3.0));
        tris.push(covered_skin);
        tris.push(boundary_skin);

        let result = cull_covered_glove_inner_skin_triangles(tris, &left_distal, &right_distal);
        // Glove triangles (2) must survive; covered_skin must be culled; boundary_skin survives with v0 inset by -0.03 along Z
        assert_eq!(result.len(), 3);
        assert_eq!(result.iter().filter(|t| t.material_index == 1).count(), 2);
        let surviving_skin = result
            .iter()
            .find(|t| t.material_index == 0)
            .expect("boundary skin triangle should survive");
        assert!(
            (surviving_skin.v0.position.z - (-0.03)).abs() < 1e-4,
            "covered boundary vertex should be inset by -0.03 along normal, got {}",
            surviving_skin.v0.position.z
        );
        assert!(
            surviving_skin.v1.position.z.abs() < 1e-5,
            "uncovered boundary vertex should remain untouched"
        );
    }

    #[test]
    fn lateral_sleeve_coherence_transfers_outboard_torso_weight_and_protects_inboard_ribcage() {
        let mut scene = AvatarScene::default();
        scene.bones = vec![
            make_bone(0, -1, "Chest", HumanoidBone::Chest, Vec3::ONE),
            make_bone(1, 0, "L_UpperArm", HumanoidBone::LeftUpperArm, Vec3::ONE),
            make_bone(2, 1, "L_LowerArm", HumanoidBone::LeftLowerArm, Vec3::ONE),
            make_bone(3, 0, "Head", HumanoidBone::Head, Vec3::ONE),
        ];

        let pre_dqs_pos = vec![
            Vec3::new(0.0, 0.0, 45.0),
            Vec3::new(6.0, 0.0, 50.0),  // Left upper arm shoulder at X = +6
            Vec3::new(16.0, 0.0, 50.0), // Left elbow at X = +16 (armLen = 10)
            Vec3::new(0.0, 0.0, 60.0),
        ];

        let ctx = build_lateral_sleeve_coherence_context(&scene, &pre_dqs_pos)
            .expect("should build lateral sleeve coherence context");

        // Garment mesh spanning chest + arm (no head/hand/foot) -> should NOT skip
        let cardigan = AvatarMeshPart {
            name: "Cardigan".to_owned(),
            vertices: vec![
                make_vertex(Vec3::ZERO, Vec3::Z, BoneWeight4::single(0)),
                make_vertex(Vec3::ZERO, Vec3::Z, BoneWeight4::single(1)),
            ],
            ..Default::default()
        };
        assert!(!should_skip_lateral_sleeve_coherence(&cardigan, &scene));

        // Mesh with >= 12% head coverage -> must skip
        let head_body = AvatarMeshPart {
            name: "Body".to_owned(),
            vertices: vec![
                make_vertex(Vec3::ZERO, Vec3::Z, BoneWeight4::single(3)),
                make_vertex(Vec3::ZERO, Vec3::Z, BoneWeight4::single(1)),
            ],
            ..Default::default()
        };
        assert!(should_skip_lateral_sleeve_coherence(&head_body, &scene));

        // 1. Inboard ribcage vertex (X = 4.0 < shoulder X = 6.0) -> strictly 0.0 weight change
        let mut rib_weights = [(0, 0.6), (1, 0.4), (0, 0.0), (0, 0.0)];
        apply_lateral_sleeve_coherent_weights(&mut rib_weights, Vec3::new(4.0, 0.0, 49.0), &ctx);
        assert!((rib_weights[0].1 - 0.6).abs() < 1e-6);
        assert!((rib_weights[1].1 - 0.4).abs() < 1e-6);

        // 2. Outboard sleeve vertex (X = 11.0 -> t = 0.5, lateral_past_shoulder = 5.0) -> transfers torso weight to UpperArm
        let mut sleeve_weights = [(0, 0.6), (1, 0.4), (0, 0.0), (0, 0.0)];
        apply_lateral_sleeve_coherent_weights(
            &mut sleeve_weights,
            Vec3::new(11.0, 0.5, 50.0),
            &ctx,
        );
        assert!(
            sleeve_weights[1].1 > 0.95,
            "outboard lateral sleeve vertex should transfer torso weight to LeftUpperArm, got {:?}",
            sleeve_weights
        );
        let weight_sum: f32 = sleeve_weights.iter().map(|&(_, w)| w).sum();
        assert!((weight_sum - 1.0).abs() < 1e-5);
    }
}
