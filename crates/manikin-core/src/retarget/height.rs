//! Orientation detection, target L4D2 survivor proportion & height scaling,
//! bounds normalization, and foot/toe ground alignment.

use std::collections::{HashMap, HashSet};

use glam::Vec3;

use crate::embedded::SurvivorCatalog;
use crate::math::meters_y_up_to_source_inches;
use crate::models::{
    AvatarMeshPart, AvatarScene, BoneWeight4, HumanoidBone, PartExportMode, RetargetOptions,
    SmdBone,
};
use crate::retarget::find_bone_by_name;

/// Result of Step 1-2 height scaling, forward orientation detection, and root centering/grounding.
#[derive(Debug, Clone)]
pub struct HeightNormalizationResult {
    /// True when the input avatar faces `-Z` (e.g. VRM 1.0) and must be rotated 180 deg around Y.
    pub flip_180: bool,
    /// Auto-computed uniform scale multiplier to match target survivor (or median `64.602209"`) head height.
    pub auto_uniform_scale: f32,
    /// Effective scale = `auto_uniform_scale * clamp(options.height_scale, 0.25, 3.0)`.
    pub height_scale: f32,
    /// Grounding shift applied before DQS so feet sit cleanly at `Z = ground_offset_inches`.
    pub auto_ground_shift: f32,
    /// Total root translation `(x_shift, y_shift, total_z_shift)` in Source inches.
    pub root_shift: Vec3,
    /// Source bone world positions transformed into Source Z-up inches (with `root_shift` applied).
    pub src_bone_world_pos: Vec3Vec,
}

type Vec3Vec = Vec<Vec3>;

/// Detects whether the input avatar faces `-Z` (e.g. VRM 1.0 or some Blender exports) instead of `+Z`.
pub fn should_flip_forward_180(scene: &AvatarScene) -> bool {
    // Primary check: Left shoulder vs Right shoulder X in Right-Handed Y-Up (+X is character-left when facing +Z)
    let l_arm = scene
        .bones
        .iter()
        .find(|b| b.humanoid_role == HumanoidBone::LeftUpperArm);
    let r_arm = scene
        .bones
        .iter()
        .find(|b| b.humanoid_role == HumanoidBone::RightUpperArm);
    if let (Some(l), Some(r)) = (l_arm, r_arm) {
        let dx = l.world_matrix.w_axis.x - r.world_matrix.w_axis.x;
        if dx.abs() > 0.02 {
            // Facing +Z => character's left arm has positive X > right arm X
            return dx < 0.0;
        }
    }

    // Secondary check: Foot -> Toe Z direction (facing +Z => toe.Z > foot.Z)
    let l_foot = scene
        .bones
        .iter()
        .find(|b| b.humanoid_role == HumanoidBone::LeftFoot);
    let l_toe = scene
        .bones
        .iter()
        .find(|b| b.humanoid_role == HumanoidBone::LeftToes);
    if let (Some(f), Some(t)) = (l_foot, l_toe) {
        let dz = t.world_matrix.w_axis.z - f.world_matrix.w_axis.z;
        if dz.abs() > 0.01 {
            return dz < 0.0;
        }
    }

    false
}

/// Returns `true` if the mesh part has at least one sub-mesh referencing a valid material index.
pub fn has_assigned_material(part: &AvatarMeshPart) -> bool {
    if part.vertices.is_empty() || part.sub_meshes.is_empty() {
        return false;
    }
    part.sub_meshes
        .iter()
        .any(|sm| sm.material_index >= 0 && sm.vertex_count > 0)
}

/// Returns `true` if `part` should participate in floor grounding / height bounds estimation.
pub fn is_grounding_candidate_part(part: &AvatarMeshPart, has_any_materialed_part: bool) -> bool {
    if part.vertices.is_empty() {
        return false;
    }
    if !has_any_materialed_part {
        return true;
    }
    has_assigned_material(part)
}

/// Collects source bone index sets for `(foot_bones, calf_bones)` so grounding anchors on
/// Foot / Toe0 (preventing long tails, capes, or dresses from lifting feet off the floor).
pub fn collect_grounding_limb_bone_sets(scene: &AvatarScene) -> (HashSet<i32>, HashSet<i32>) {
    let mut foot_bones = HashSet::new();
    let mut calf_bones = HashSet::new();
    for (i, bone) in scene.bones.iter().enumerate() {
        match bone.humanoid_role {
            HumanoidBone::LeftFoot
            | HumanoidBone::RightFoot
            | HumanoidBone::LeftToes
            | HumanoidBone::RightToes => {
                foot_bones.insert(i as i32);
            }
            HumanoidBone::LeftLowerLeg | HumanoidBone::RightLowerLeg => {
                calf_bones.insert(i as i32);
            }
            _ => {}
        }
    }
    (foot_bones, calf_bones)
}

/// Returns `true` if the vertex has `>= 0.45` cumulative skin weight on bones inside `bone_set`.
pub fn is_vertex_weighted_to_set(weights: &BoneWeight4, bone_set: &HashSet<i32>) -> bool {
    if bone_set.is_empty() {
        return false;
    }
    let mut sum = 0.0f32;
    if weights.weight0 > 1e-5 && bone_set.contains(&weights.bone0) {
        sum += weights.weight0;
    }
    if weights.weight1 > 1e-5 && bone_set.contains(&weights.bone1) {
        sum += weights.weight1;
    }
    if weights.weight2 > 1e-5 && bone_set.contains(&weights.bone2) {
        sum += weights.weight2;
    }
    if weights.weight3 > 1e-5 && bone_set.contains(&weights.bone3) {
        sum += weights.weight3;
    }
    sum >= 0.45
}

/// Computes the grounding minimum Z (in Source inches) from already-transformed mesh parts,
/// prioritizing Foot/Toe0 weighted non-degenerate triangles, then Calf weighted triangles,
/// then all non-degenerate triangles, then raw vertices.
pub fn compute_grounding_min_z(
    parts: &[(&AvatarMeshPart, &[Vec3])],
    has_any_materialed_part: bool,
    foot_src_bones: &HashSet<i32>,
    calf_src_bones: &HashSet<i32>,
) -> f32 {
    let mut foot_min_z = f32::INFINITY;
    let mut calf_min_z = f32::INFINITY;
    let mut all_non_deg_min_z = f32::INFINITY;

    for &(part, pos) in parts {
        if !is_grounding_candidate_part(part, has_any_materialed_part) {
            continue;
        }
        let tri_count = part.vertices.len().min(pos.len()) / 3;
        for t in 0..tri_count {
            let i0 = t * 3;
            let p0 = pos[i0];
            let p1 = pos[i0 + 1];
            let p2 = pos[i0 + 2];
            if (p1 - p0).cross(p2 - p0).length_squared() <= 1e-8 {
                continue;
            }

            for c in 0..3 {
                let vi = i0 + c;
                let z = pos[vi].z;
                if z < all_non_deg_min_z {
                    all_non_deg_min_z = z;
                }
                let w = &part.vertices[vi].weights;
                if is_vertex_weighted_to_set(w, foot_src_bones) {
                    if z < foot_min_z {
                        foot_min_z = z;
                    }
                } else if is_vertex_weighted_to_set(w, calf_src_bones) && z < calf_min_z {
                    calf_min_z = z;
                }
            }
        }
    }

    if foot_min_z.is_finite() {
        return foot_min_z;
    }
    if calf_min_z.is_finite() {
        return calf_min_z;
    }
    if all_non_deg_min_z.is_finite() {
        return all_non_deg_min_z;
    }

    let mut raw_min_z = f32::INFINITY;
    for &(_, pos) in parts {
        for p in pos {
            if p.z < raw_min_z {
                raw_min_z = p.z;
            }
        }
    }
    raw_min_z
}

/// Computes `(min_z, max_z)` in Source inches directly from source bind-pose mesh parts,
/// prioritizing Foot/Toe0 weighted vertices for `min_z`.
pub fn compute_grounding_min_max_z_from_source(
    parts: &[&AvatarMeshPart],
    has_any_materialed_part: bool,
    height_scale: f32,
    flip_180: bool,
    foot_src_bones: &HashSet<i32>,
    calf_src_bones: &HashSet<i32>,
) -> (f32, f32) {
    let mut foot_min_z = f32::INFINITY;
    let mut calf_min_z = f32::INFINITY;
    let mut all_non_deg_min_z = f32::INFINITY;
    let mut all_non_deg_max_z = f32::NEG_INFINITY;

    for &part in parts {
        if !is_grounding_candidate_part(part, has_any_materialed_part) {
            continue;
        }
        let tri_count = part.vertices.len() / 3;
        for t in 0..tri_count {
            let i0 = t * 3;
            let p0 = meters_y_up_to_source_inches(part.vertices[i0].position, height_scale, flip_180);
            let p1 = meters_y_up_to_source_inches(
                part.vertices[i0 + 1].position,
                height_scale,
                flip_180,
            );
            let p2 = meters_y_up_to_source_inches(
                part.vertices[i0 + 2].position,
                height_scale,
                flip_180,
            );
            if (p1 - p0).cross(p2 - p0).length_squared() <= 1e-8 {
                continue;
            }

            let pts = [p0, p1, p2];
            for (c, pt) in pts.iter().enumerate() {
                let vi = i0 + c;
                let z = pt.z;
                if z < all_non_deg_min_z {
                    all_non_deg_min_z = z;
                }
                if z > all_non_deg_max_z {
                    all_non_deg_max_z = z;
                }
                let w = &part.vertices[vi].weights;
                if is_vertex_weighted_to_set(w, foot_src_bones) {
                    if z < foot_min_z {
                        foot_min_z = z;
                    }
                } else if is_vertex_weighted_to_set(w, calf_src_bones) && z < calf_min_z {
                    calf_min_z = z;
                }
            }
        }
    }

    let chosen_min_z = if foot_min_z.is_finite() {
        foot_min_z
    } else if calf_min_z.is_finite() {
        calf_min_z
    } else {
        all_non_deg_min_z
    };

    if chosen_min_z.is_finite() {
        return (chosen_min_z, all_non_deg_max_z);
    }

    let mut raw_min_z = f32::INFINITY;
    let mut raw_max_z = f32::NEG_INFINITY;
    for &part in parts {
        for v in &part.vertices {
            let z = meters_y_up_to_source_inches(v.position, height_scale, flip_180).z;
            if z < raw_min_z {
                raw_min_z = z;
            }
            if z > raw_max_z {
                raw_max_z = z;
            }
        }
    }
    (raw_min_z, raw_max_z)
}

/// Computes minimum Z across all non-degenerate triangles in `positions`.
pub fn compute_non_degenerate_min_z(positions: &[Vec3]) -> f32 {
    let mut min_z = f32::INFINITY;
    let tri_count = positions.len() / 3;
    for t in 0..tri_count {
        let i0 = t * 3;
        let p0 = positions[i0];
        let p1 = positions[i0 + 1];
        let p2 = positions[i0 + 2];
        if (p1 - p0).cross(p2 - p0).length_squared() <= 1e-8 {
            continue;
        }
        min_z = min_z.min(p0.z).min(p1.z).min(p2.z);
    }
    min_z
}

/// Computes `(min_z, max_z)` across all non-degenerate triangles of a source mesh part in Source inches.
pub fn compute_non_degenerate_min_max_z_from_source(
    part: &AvatarMeshPart,
    height_scale: f32,
    flip_180: bool,
) -> (f32, f32) {
    let mut min_z = f32::INFINITY;
    let mut max_z = f32::NEG_INFINITY;
    let tri_count = part.vertices.len() / 3;
    for t in 0..tri_count {
        let i0 = t * 3;
        let p0 = meters_y_up_to_source_inches(part.vertices[i0].position, height_scale, flip_180);
        let p1 = meters_y_up_to_source_inches(
            part.vertices[i0 + 1].position,
            height_scale,
            flip_180,
        );
        let p2 = meters_y_up_to_source_inches(
            part.vertices[i0 + 2].position,
            height_scale,
            flip_180,
        );
        if (p1 - p0).cross(p2 - p0).length_squared() <= 1e-8 {
            continue;
        }
        min_z = min_z.min(p0.z).min(p1.z).min(p2.z);
        max_z = max_z.max(p0.z).max(p1.z).max(p2.z);
    }
    (min_z, max_z)
}

/// Computes forward orientation (`flip_180`), target L4D2 survivor proportion & height scaling
/// (`MatchReferenceHeight` and `UniformMedianSurvivorHeight = 64.602209"`), source bone world
/// positions in Source Z-up inches, Pelvis X/Y centering, and floor Z grounding shift.
pub fn compute_height_scale_and_root_shift(
    scene: &AvatarScene,
    ref_skeleton: &[SmdBone],
    ref_name_map: &HashMap<String, usize>,
    options: &RetargetOptions,
) -> HeightNormalizationResult {
    let flip_180 = should_flip_forward_180(scene);
    let (foot_src_bones, calf_src_bones) = collect_grounding_limb_bone_sets(scene);

    let user_height_scale = options.height_scale.clamp(0.25, 3.0);
    let mut auto_uniform_scale = 1.0f32;

    // Collect visible parts according to options.part_modes (case-insensitive fallback)
    let mut height_candidate_parts: Vec<&AvatarMeshPart> = Vec::with_capacity(scene.mesh_parts.len());
    for part in &scene.mesh_parts {
        let mode = lookup_part_mode(options, part);
        if mode == PartExportMode::Hidden {
            continue;
        }
        height_candidate_parts.push(part);
    }

    let has_any_materialed = height_candidate_parts
        .iter()
        .any(|p| has_assigned_material(p));

    if options.match_reference_height {
        let default_parts: Vec<&AvatarMeshPart> = height_candidate_parts
            .iter()
            .copied()
            .filter(|p| p.default_active)
            .collect();
        let target_parts: &[&AvatarMeshPart] = if !default_parts.is_empty() {
            &default_parts
        } else {
            &height_candidate_parts
        };

        let (mut raw_min_z, mut raw_max_z) = compute_grounding_min_max_z_from_source(
            target_parts,
            has_any_materialed,
            1.0,
            flip_180,
            &foot_src_bones,
            &calf_src_bones,
        );
        if !raw_min_z.is_finite() && target_parts.len() != height_candidate_parts.len() {
            (raw_min_z, raw_max_z) = compute_grounding_min_max_z_from_source(
                &height_candidate_parts,
                has_any_materialed,
                1.0,
                flip_180,
                &foot_src_bones,
                &calf_src_bones,
            );
        }

        if !raw_min_z.is_finite() && !scene.bones.is_empty() {
            for b in &scene.bones {
                let bz =
                    meters_y_up_to_source_inches(b.world_matrix.w_axis.truncate(), 1.0, flip_180).z;
                if bz < raw_min_z {
                    raw_min_z = bz;
                }
                if bz > raw_max_z {
                    raw_max_z = bz;
                }
            }
        }

        if raw_min_z.is_finite() {
            let head_bone = scene
                .bones
                .iter()
                .find(|b| b.humanoid_role == HumanoidBone::Head);
            let mut src_head_height = if let Some(hb) = head_bone {
                meters_y_up_to_source_inches(hb.world_matrix.w_axis.truncate(), 1.0, flip_180).z
                    - raw_min_z
            } else {
                raw_max_z - raw_min_z
            };
            if src_head_height <= 1e-3 {
                src_head_height = raw_max_z - raw_min_z;
            }

            let ref_head_z = if options.uniform_median_survivor_height {
                SurvivorCatalog::median_reference_head_height_z()
            } else {
                find_bone_by_name(ref_skeleton, ref_name_map, "ValveBiped.Bip01_Head1")
                    .map(|b| b.world_position().z)
                    .filter(|&z| z > 1.0)
                    .unwrap_or(66.0)
            };

            if src_head_height > 1e-3 {
                auto_uniform_scale = (ref_head_z / src_head_height).clamp(0.4, 2.5);
            }
        }
    }

    let height_scale = auto_uniform_scale * user_height_scale;
    let mut src_bone_world_pos: Vec<Vec3> = scene
        .bones
        .iter()
        .map(|b| {
            meters_y_up_to_source_inches(b.world_matrix.w_axis.truncate(), height_scale, flip_180)
        })
        .collect();

    // Estimate pre-DQS grounding minZ directly from visible parts at effective height_scale
    let (mut min_z, _) = compute_grounding_min_max_z_from_source(
        &height_candidate_parts,
        has_any_materialed,
        height_scale,
        flip_180,
        &foot_src_bones,
        &calf_src_bones,
    );
    if !min_z.is_finite() {
        min_z = src_bone_world_pos
            .iter()
            .map(|p| p.z)
            .fold(f32::INFINITY, f32::min);
    }
    if !min_z.is_finite() {
        min_z = 0.0;
    }

    let auto_ground_shift = -min_z;
    let total_z_shift = auto_ground_shift + options.ground_offset_inches;

    // Center Pelvis X to 0 and align Pelvis Y to ValveBiped.Bip01_Pelvis Y
    let hips_bone = scene
        .bones
        .iter()
        .enumerate()
        .find(|(_, b)| b.humanoid_role == HumanoidBone::Hips)
        .map(|(i, _)| i);
    let x_shift = hips_bone.map(|i| -src_bone_world_pos[i].x).unwrap_or(0.0);
    let y_shift = match (
        hips_bone,
        find_bone_by_name(ref_skeleton, ref_name_map, "ValveBiped.Bip01_Pelvis"),
    ) {
        (Some(i), Some(ref_pelvis)) => ref_pelvis.world_position().y - src_bone_world_pos[i].y,
        _ => 0.0,
    };

    let root_shift = Vec3::new(x_shift, y_shift, total_z_shift);
    for p in &mut src_bone_world_pos {
        *p += root_shift;
    }

    HeightNormalizationResult {
        flip_180,
        auto_uniform_scale,
        height_scale,
        auto_ground_shift,
        root_shift,
        src_bone_world_pos,
    }
}

/// Post-retarget foot grounding calibration: shifts bone and mesh Z so the lowest valid
/// foot/shoe vertex sits cleanly at `Z = ground_offset_inches`. Returns the applied `delta_z`.
pub fn calibrate_post_retarget_grounding(
    scene: &AvatarScene,
    src_bone_world_pos: &mut [Vec3],
    active_parts: &mut [(&AvatarMeshPart, Vec<Vec3>)],
    ground_offset_inches: f32,
) -> f32 {
    if active_parts.is_empty() {
        return 0.0;
    }
    let (foot_src_bones, calf_src_bones) = collect_grounding_limb_bone_sets(scene);
    let has_any_materialed = active_parts
        .iter()
        .any(|(part, _)| has_assigned_material(part));
    let refs: Vec<(&AvatarMeshPart, &[Vec3])> = active_parts
        .iter()
        .map(|(part, pos)| (*part, pos.as_slice()))
        .collect();
    let post_min_z = compute_grounding_min_z(
        &refs,
        has_any_materialed,
        &foot_src_bones,
        &calf_src_bones,
    );
    if !post_min_z.is_finite() {
        return 0.0;
    }

    let post_ground_delta = ground_offset_inches - post_min_z;
    if post_ground_delta.abs() <= 1e-4 {
        return 0.0;
    }

    let z_adjust = Vec3::new(0.0, 0.0, post_ground_delta);
    for p in src_bone_world_pos.iter_mut() {
        *p += z_adjust;
    }
    for (_, pos) in active_parts.iter_mut() {
        for p in pos.iter_mut() {
            *p += z_adjust;
        }
    }
    post_ground_delta
}

fn lookup_part_mode(options: &RetargetOptions, part: &AvatarMeshPart) -> PartExportMode {
    if let Some(&m) = options.part_modes.get(&part.name) {
        return m;
    }
    for (k, &v) in &options.part_modes {
        if k.eq_ignore_ascii_case(&part.name) {
            return v;
        }
    }
    if part.default_active {
        PartExportMode::AlwaysVisible
    } else {
        PartExportMode::Hidden
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::{AvatarBone, AvatarSubMesh, AvatarVertex, SurvivorId};
    use crate::retarget::{build_bone_name_map, build_clean_core_reference_skeleton};
    use glam::Mat4;

    fn make_test_scene(facing_minus_z: bool, head_y_meters: f32, has_tail_below_floor: bool) -> AvatarScene {
        let mut scene = AvatarScene::default();
        let sign = if facing_minus_z { -1.0 } else { 1.0 };

        scene.bones = vec![
            AvatarBone {
                index: 0,
                parent_index: -1,
                name: "Hips".into(),
                world_matrix: Mat4::from_translation(Vec3::new(0.10, 0.90, 0.05)),
                humanoid_role: HumanoidBone::Hips,
                ..Default::default()
            },
            AvatarBone {
                index: 1,
                parent_index: 0,
                name: "Head".into(),
                world_matrix: Mat4::from_translation(Vec3::new(0.10, head_y_meters, 0.05)),
                humanoid_role: HumanoidBone::Head,
                ..Default::default()
            },
            AvatarBone {
                index: 2,
                parent_index: 0,
                name: "LeftUpperArm".into(),
                world_matrix: Mat4::from_translation(Vec3::new(0.10 + 0.20 * sign, 1.35, 0.05)),
                humanoid_role: HumanoidBone::LeftUpperArm,
                ..Default::default()
            },
            AvatarBone {
                index: 3,
                parent_index: 0,
                name: "RightUpperArm".into(),
                world_matrix: Mat4::from_translation(Vec3::new(0.10 - 0.20 * sign, 1.35, 0.05)),
                humanoid_role: HumanoidBone::RightUpperArm,
                ..Default::default()
            },
            AvatarBone {
                index: 4,
                parent_index: 0,
                name: "LeftFoot".into(),
                world_matrix: Mat4::from_translation(Vec3::new(0.20, 0.05, 0.05)),
                humanoid_role: HumanoidBone::LeftFoot,
                ..Default::default()
            },
            AvatarBone {
                index: 5,
                parent_index: 0,
                name: "Tail".into(),
                world_matrix: Mat4::from_translation(Vec3::new(0.10, -0.30, -0.40)),
                humanoid_role: HumanoidBone::None,
                ..Default::default()
            },
        ];

        let mut verts = vec![
            // Foot triangle resting at y = 0.02m
            AvatarVertex {
                position: Vec3::new(0.15, 0.02, 0.0),
                weights: BoneWeight4::single(4),
                ..Default::default()
            },
            AvatarVertex {
                position: Vec3::new(0.25, 0.02, 0.10),
                weights: BoneWeight4::single(4),
                ..Default::default()
            },
            AvatarVertex {
                position: Vec3::new(0.20, 0.08, 0.05),
                weights: BoneWeight4::single(4),
                ..Default::default()
            },
            // Head crown triangle at y = head_y_meters + 0.10
            AvatarVertex {
                position: Vec3::new(0.05, head_y_meters + 0.10, 0.0),
                weights: BoneWeight4::single(1),
                ..Default::default()
            },
            AvatarVertex {
                position: Vec3::new(0.15, head_y_meters + 0.10, 0.0),
                weights: BoneWeight4::single(1),
                ..Default::default()
            },
            AvatarVertex {
                position: Vec3::new(0.10, head_y_meters, 0.05),
                weights: BoneWeight4::single(1),
                ..Default::default()
            },
        ];

        if has_tail_below_floor {
            // Long tail dipping to y = -0.35m (weighted to Tail bone 5, NOT Foot!)
            verts.extend([
                AvatarVertex {
                    position: Vec3::new(0.0, -0.35, -0.40),
                    weights: BoneWeight4::single(5),
                    ..Default::default()
                },
                AvatarVertex {
                    position: Vec3::new(0.1, -0.35, -0.45),
                    weights: BoneWeight4::single(5),
                    ..Default::default()
                },
                AvatarVertex {
                    position: Vec3::new(0.05, -0.20, -0.35),
                    weights: BoneWeight4::single(5),
                    ..Default::default()
                },
            ]);
        }

        let vcount = verts.len();
        scene.mesh_parts.push(AvatarMeshPart {
            name: "Body".into(),
            default_active: true,
            vertices: verts,
            sub_meshes: vec![AvatarSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: vcount,
            }],
            ..Default::default()
        });
        scene
    }

    #[test]
    fn detects_forward_orientation_flip180() {
        let normal = make_test_scene(false, 1.50, false);
        assert!(!should_flip_forward_180(&normal));

        let vrm1 = make_test_scene(true, 1.50, false);
        assert!(should_flip_forward_180(&vrm1));
    }

    #[test]
    fn uniform_median_height_and_foot_anchored_grounding_ignore_dragging_tail() {
        let scene = make_test_scene(false, 1.40, true);
        let full_ref = SurvivorCatalog::load_reference_skeleton(SurvivorId::Zoey);
        let core_ref = build_clean_core_reference_skeleton(&full_ref);
        let ref_map = build_bone_name_map(&core_ref);

        let mut opts = RetargetOptions::default();
        opts.match_reference_height = true;
        opts.uniform_median_survivor_height = true;
        opts.height_scale = 1.0;

        let res = compute_height_scale_and_root_shift(&scene, &core_ref, &ref_map, &opts);
        assert!(!res.flip_180);

        // Head height above foot (1.40 - 0.02 = 1.38m) must scale precisely to median head Z (~64.6022")
        let expected_median = SurvivorCatalog::median_reference_head_height_z();
        assert!((expected_median - 64.602_21).abs() < 0.05);
        assert!(
            (res.src_bone_world_pos[1].z - expected_median).abs() < 0.25,
            "head Z should match median survivor height ({expected_median}), got {}",
            res.src_bone_world_pos[1].z
        );

        // Hips X must be centered at 0
        assert!(res.src_bone_world_pos[0].x.abs() < 1e-4);

        // Foot min Z (0.02m) after root_shift must sit at Z = 0 (not lifted by tail at -0.35m)
        let foot_v_z =
            meters_y_up_to_source_inches(scene.mesh_parts[0].vertices[0].position, res.height_scale, res.flip_180).z
                + res.root_shift.z;
        assert!(foot_v_z.abs() < 1e-4, "foot should sit on floor Z=0, got {foot_v_z}");
    }
}
