//! Modular VRChat-to-L4D2 avatar retargeting engine.
//!
//! Submodules:
//! - [`height`]: orientation detection (`flip180`), target L4D2 survivor proportion & eye/floor
//!   height scaling (`MatchReferenceHeight`, `UniformMedianSurvivorHeight = 64.602209"`),
//!   avatar bounds normalization, and toe/heel ground alignment.
//! - [`bones`]: ValveBiped core reference skeleton construction, rest-pose hierarchy alignment,
//!   124-bone budget collapsing into nearest mapped ancestor, spine/ulna/skirt weight post-processing,
//!   and max-3 bone weight pruning & renormalization for Source SMD / StudioMDL.
//! - [`dqs`]: Dual-Quaternion Skinning (DQS) rest-pose baking & rigid-delta deformation math
//!   eliminating candy-wrapper wrist/elbow collapse during T-pose / A-pose retargeting.
//! - [`legs`]: Left/Right Thigh -> Calf -> Foot -> Toe0 alignment to ValveBiped `+X` reference axes
//!   and natural shoe/floor grounding orientation.
//! - [`arms`]: Left/Right UpperArm -> Forearm -> Hand -> 30 finger phalanges alignment to ValveBiped
//!   reference half-grip pose, virtual limb driver binding (Rules A-D), and chained constraint delta
//!   propagation.
//! - [`physbone`]: VRChat PhysBone / legacy SpringBone chain discovery, 3D quaternion limit
//!   projection, analytical collider tangent clipping, geometric skirt-cage detection, and Source
//!   `$jigglebone` stiffness/damping/tip_mass/asymmetric limit & atomic chain-group budget solver.
//! - [`vta`]: Source `.vta` facial flex blendshape retargeting (`VRCAvatarDescriptor` + multilingual
//!   fallback aliases, DQS delta rotation, mouth-opening cap) and anime face/eye concave normal proxy.
//! - [`cull`]: Zero-scale bone subtree triangle sanitization, 5-ray cone occluded inner-body skin
//!   culling with pinhole denoising & 3-ring topological safety erosion, 1st-person viewmodel sleeve
//!   culling / flare compression / proximal boundary capping / glove inner-skin culling, and lateral
//!   upper-arm sleeve weight coherence.
//! - [`viewmodel`]: 1st-person L4D2 36-bone `v_arms` viewmodel mesh & skeleton isolation,
//!   segment-proportional DQS retargeting, dorsal finger centering, and recommended part selection.

pub mod arms;
pub mod bones;
pub mod cull;
pub mod dqs;
pub mod height;
pub mod legs;
pub mod physbone;
pub mod pipeline;
pub mod viewmodel;
pub mod vta;

use std::collections::{HashMap, HashSet};

use glam::Vec3;

use crate::exporters::RetargetedBoneConstraint;
use crate::math::DualQuaternion;
use crate::models::{HumanoidBone, SmdBone, SurvivorTemplateInfo};

/// Default safe maximum bone count for L4D2 StudioMDL (leaving headroom below the 128-bone hard limit).
pub const DEFAULT_MAX_SAFE_BONES: usize = 124;

/// Absolute clamped upper bound accepted from `RetargetOptions::max_bone_count`.
pub const HARD_MAX_BONES: usize = 126;

/// Canonical core ValveBiped + weapon + ulna bone names guaranteed to exist in every survivor
/// reference skeleton (official templates preserve all 71-79 bones, leaving 45-53 auxiliary /
/// `$jigglebone` slots under the 124-bone default budget).
pub const REQUIRED_CORE_VALVE_BONES: &[&str] = &[
    "ValveBiped.Bip01_Pelvis",
    "ValveBiped.Bip01_L_Thigh",
    "ValveBiped.Bip01_L_Calf",
    "ValveBiped.Bip01_L_Foot",
    "ValveBiped.Bip01_L_Toe0",
    "ValveBiped.Bip01_R_Thigh",
    "ValveBiped.Bip01_R_Calf",
    "ValveBiped.Bip01_R_Foot",
    "ValveBiped.Bip01_R_Toe0",
    "ValveBiped.Bip01_Spine",
    "ValveBiped.Bip01_Spine1",
    "ValveBiped.Bip01_Spine2",
    "ValveBiped.Bip01_Spine4",
    "ValveBiped.Bip01_Neck1",
    "ValveBiped.Bip01_Head1",
    "ValveBiped.Bip01_L_Clavicle",
    "ValveBiped.Bip01_L_UpperArm",
    "ValveBiped.Bip01_L_Forearm",
    "ValveBiped.Bip01_L_Ulna",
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
    "ValveBiped.Bip01_R_Clavicle",
    "ValveBiped.Bip01_R_UpperArm",
    "ValveBiped.Bip01_R_Forearm",
    "ValveBiped.Bip01_R_Ulna",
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
    "ValveBiped.weapon_bone",
    "ValveBiped.weapon_bone_Clip",
    "ValveBiped.L_weapon_bone",
];

/// Maps a Unity `HumanoidBone` role onto its canonical ValveBiped bone name.
pub const fn humanoid_to_valve_biped(role: HumanoidBone) -> Option<&'static str> {
    match role {
        HumanoidBone::Hips => Some("ValveBiped.Bip01_Pelvis"),
        HumanoidBone::Spine => Some("ValveBiped.Bip01_Spine"),
        HumanoidBone::Chest => Some("ValveBiped.Bip01_Spine2"),
        HumanoidBone::UpperChest => Some("ValveBiped.Bip01_Spine4"),
        HumanoidBone::Neck => Some("ValveBiped.Bip01_Neck1"),
        HumanoidBone::Head => Some("ValveBiped.Bip01_Head1"),
        HumanoidBone::LeftUpperLeg => Some("ValveBiped.Bip01_L_Thigh"),
        HumanoidBone::LeftLowerLeg => Some("ValveBiped.Bip01_L_Calf"),
        HumanoidBone::LeftFoot => Some("ValveBiped.Bip01_L_Foot"),
        HumanoidBone::LeftToes => Some("ValveBiped.Bip01_L_Toe0"),
        HumanoidBone::RightUpperLeg => Some("ValveBiped.Bip01_R_Thigh"),
        HumanoidBone::RightLowerLeg => Some("ValveBiped.Bip01_R_Calf"),
        HumanoidBone::RightFoot => Some("ValveBiped.Bip01_R_Foot"),
        HumanoidBone::RightToes => Some("ValveBiped.Bip01_R_Toe0"),
        HumanoidBone::LeftShoulder => Some("ValveBiped.Bip01_L_Clavicle"),
        HumanoidBone::LeftUpperArm => Some("ValveBiped.Bip01_L_UpperArm"),
        HumanoidBone::LeftLowerArm => Some("ValveBiped.Bip01_L_Forearm"),
        HumanoidBone::LeftHand => Some("ValveBiped.Bip01_L_Hand"),
        HumanoidBone::RightShoulder => Some("ValveBiped.Bip01_R_Clavicle"),
        HumanoidBone::RightUpperArm => Some("ValveBiped.Bip01_R_UpperArm"),
        HumanoidBone::RightLowerArm => Some("ValveBiped.Bip01_R_Forearm"),
        HumanoidBone::RightHand => Some("ValveBiped.Bip01_R_Hand"),
        HumanoidBone::LeftThumbProximal => Some("ValveBiped.Bip01_L_Finger0"),
        HumanoidBone::LeftThumbIntermediate => Some("ValveBiped.Bip01_L_Finger01"),
        HumanoidBone::LeftThumbDistal => Some("ValveBiped.Bip01_L_Finger02"),
        HumanoidBone::LeftIndexProximal => Some("ValveBiped.Bip01_L_Finger1"),
        HumanoidBone::LeftIndexIntermediate => Some("ValveBiped.Bip01_L_Finger11"),
        HumanoidBone::LeftIndexDistal => Some("ValveBiped.Bip01_L_Finger12"),
        HumanoidBone::LeftMiddleProximal => Some("ValveBiped.Bip01_L_Finger2"),
        HumanoidBone::LeftMiddleIntermediate => Some("ValveBiped.Bip01_L_Finger21"),
        HumanoidBone::LeftMiddleDistal => Some("ValveBiped.Bip01_L_Finger22"),
        HumanoidBone::LeftRingProximal => Some("ValveBiped.Bip01_L_Finger3"),
        HumanoidBone::LeftRingIntermediate => Some("ValveBiped.Bip01_L_Finger31"),
        HumanoidBone::LeftRingDistal => Some("ValveBiped.Bip01_L_Finger32"),
        HumanoidBone::LeftLittleProximal => Some("ValveBiped.Bip01_L_Finger4"),
        HumanoidBone::LeftLittleIntermediate => Some("ValveBiped.Bip01_L_Finger41"),
        HumanoidBone::LeftLittleDistal => Some("ValveBiped.Bip01_L_Finger42"),
        HumanoidBone::RightThumbProximal => Some("ValveBiped.Bip01_R_Finger0"),
        HumanoidBone::RightThumbIntermediate => Some("ValveBiped.Bip01_R_Finger01"),
        HumanoidBone::RightThumbDistal => Some("ValveBiped.Bip01_R_Finger02"),
        HumanoidBone::RightIndexProximal => Some("ValveBiped.Bip01_R_Finger1"),
        HumanoidBone::RightIndexIntermediate => Some("ValveBiped.Bip01_R_Finger11"),
        HumanoidBone::RightIndexDistal => Some("ValveBiped.Bip01_R_Finger12"),
        HumanoidBone::RightMiddleProximal => Some("ValveBiped.Bip01_R_Finger2"),
        HumanoidBone::RightMiddleIntermediate => Some("ValveBiped.Bip01_R_Finger21"),
        HumanoidBone::RightMiddleDistal => Some("ValveBiped.Bip01_R_Finger22"),
        HumanoidBone::RightRingProximal => Some("ValveBiped.Bip01_R_Finger3"),
        HumanoidBone::RightRingIntermediate => Some("ValveBiped.Bip01_R_Finger31"),
        HumanoidBone::RightRingDistal => Some("ValveBiped.Bip01_R_Finger32"),
        HumanoidBone::RightLittleProximal => Some("ValveBiped.Bip01_R_Finger4"),
        HumanoidBone::RightLittleIntermediate => Some("ValveBiped.Bip01_R_Finger41"),
        HumanoidBone::RightLittleDistal => Some("ValveBiped.Bip01_R_Finger42"),
        _ => None,
    }
}

/// Hermite smoothstep interpolation in `[0, 1]`.
#[inline]
pub fn smoothstep(edge0: f32, edge1: f32, x: f32) -> f32 {
    let denom = edge1 - edge0;
    if denom.abs() <= 1e-8 {
        return if x >= edge1 { 1.0 } else { 0.0 };
    }
    let t = ((x - edge0) / denom).clamp(0.0, 1.0);
    t * t * (3.0 - 2.0 * t)
}

/// Rotation-constraint bone split entry redirecting a rigid helper bone's weight between its parent
/// core driver and its constraint source core driver.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct RotationConstraintSplit {
    pub parent_core_id: i32,
    pub source_core_id: i32,
    pub source_ratio: f32,
}

/// Per-vertex weight post-processing parameters computed once from the proportion skeleton.
#[derive(Debug, Clone)]
pub struct WeightPostProcessContext {
    pub core_bone_count: usize,
    pub skirt_thigh_blend: bool,
    pub has_upper_chest: bool,
    pub has_real_left_forearm_constraint: bool,
    pub has_real_right_forearm_constraint: bool,
    pub pelvis_id: i32,
    pub spine_id: i32,
    pub spine1_id: i32,
    pub spine2_id: i32,
    pub spine4_id: i32,
    pub pelvis_z: f32,
    pub spine_z: f32,
    pub spine2_z: f32,
    pub spine4_z: f32,
    pub left_thigh_id: i32,
    pub right_thigh_id: i32,
    pub left_calf_id: i32,
    pub right_calf_id: i32,
    pub left_forearm_id: i32,
    pub right_forearm_id: i32,
    pub left_ulna_id: i32,
    pub right_ulna_id: i32,
    pub left_hand_id: i32,
    pub right_hand_id: i32,
    pub left_ulna_twist_ratio: f32,
    pub right_ulna_twist_ratio: f32,
    pub leg_collider_clearance_inches: f32,
    pub pelvis_skirt_or_jiggle_bone_ids: HashSet<i32>,
    pub rotation_constraint_final_bone_splits: HashMap<i32, RotationConstraintSplit>,
    pub rotation_constraint_collapsed_src_splits: HashMap<i32, RotationConstraintSplit>,
}

impl Default for WeightPostProcessContext {
    fn default() -> Self {
        Self {
            core_bone_count: 0,
            skirt_thigh_blend: true,
            has_upper_chest: false,
            has_real_left_forearm_constraint: false,
            has_real_right_forearm_constraint: false,
            pelvis_id: 0,
            spine_id: -1,
            spine1_id: -1,
            spine2_id: -1,
            spine4_id: -1,
            pelvis_z: 0.0,
            spine_z: 0.0,
            spine2_z: 0.0,
            spine4_z: 0.0,
            left_thigh_id: -1,
            right_thigh_id: -1,
            left_calf_id: -1,
            right_calf_id: -1,
            left_forearm_id: -1,
            right_forearm_id: -1,
            left_ulna_id: -1,
            right_ulna_id: -1,
            left_hand_id: -1,
            right_hand_id: -1,
            left_ulna_twist_ratio: 0.55,
            right_ulna_twist_ratio: 0.55,
            leg_collider_clearance_inches: 3.4,
            pelvis_skirt_or_jiggle_bone_ids: HashSet::new(),
            rotation_constraint_final_bone_splits: HashMap::new(),
            rotation_constraint_collapsed_src_splits: HashMap::new(),
        }
    }
}

/// Optional anime face/eye normal spherical proxy context.
#[derive(Debug, Clone, Default)]
pub struct FaceNormalProxyContext {
    pub enabled: bool,
    pub head_final_id: i32,
    pub head_sphere_center: Vec3,
    pub head_radius: f32,
    pub has_eye_bones: bool,
    pub left_eye_pos: Vec3,
    pub right_eye_pos: Vec3,
    pub eye_disc_radius: f32,
    pub any_scene_part_has_face_signals: bool,
    pub eye_src_bones: HashSet<i32>,
    pub facial_detail_src_bones: HashSet<i32>,
    pub spring_or_phys_src_bones: HashSet<i32>,
}

/// Compiled retargeting context shared across per-part retargeting and live preview passes.
#[derive(Debug, Clone)]
pub struct CompiledRetargetContext {
    pub survivor: SurvivorTemplateInfo,
    pub flip_180: bool,
    pub auto_uniform_scale: f32,
    pub height_scale: f32,
    pub auto_arm_fold_applied_deg: f32,
    pub auto_ground_offset_inches: f32,
    pub pre_dqs_root_shift: Vec3,
    pub post_ground_delta: f32,
    pub bone_retarget_dqs: Vec<DualQuaternion>,
    pub lateral_sleeve_coherence: Option<LateralSleeveCoherenceContext>,
    pub reference_skeleton: Vec<SmdBone>,
    pub proportion_skeleton: Vec<SmdBone>,
    pub src_to_final_bone: Vec<i32>,
    pub zero_scale_bones: Vec<bool>,
    pub collapsed_bone_count: usize,
    pub original_bone_count: usize,
    pub viewmodel_skeleton: Vec<SmdBone>,
    pub bone_constraints: Vec<RetargetedBoneConstraint>,
    pub warnings: Vec<String>,
    pub weight_post_process: WeightPostProcessContext,
    pub face_normal_proxy: FaceNormalProxyContext,
}

/// Build case-insensitive name lookup map for a slice of `SmdBone`s.
pub fn build_bone_name_map(bones: &[SmdBone]) -> HashMap<String, usize> {
    let mut map = HashMap::with_capacity(bones.len());
    for (idx, b) in bones.iter().enumerate() {
        map.entry(b.name.to_ascii_lowercase()).or_insert(idx);
    }
    map
}

/// Look up a bone in `bones` using a lowercased `name_map`.
#[inline]
pub fn find_bone_by_name<'a>(
    bones: &'a [SmdBone],
    name_map: &HashMap<String, usize>,
    name: &str,
) -> Option<&'a SmdBone> {
    name_map
        .get(&name.to_ascii_lowercase())
        .and_then(|&idx| bones.get(idx))
}

pub use arms::{
    build_top_down_pose_retarget_deltas, build_virtual_limb_driver_map,
    compute_avatar_arm_drop_degrees, compute_reference_arm_drop_degrees, retarget_arm_chain,
};
pub use bones::{
    apply_forearm_to_ulna_transfer, apply_vertex_weight_post_processing,
    build_clean_core_reference_skeleton, build_core_proportion_skeleton_and_collapse,
    build_retargeted_bone_constraints, build_weight_post_process_context,
    create_top3_normalized_vertex, is_facial_detail_bone, normalize_atomic_chain_prefix,
    resolve_nearest_core_ancestor, sanitize_bone_name, topological_order,
    ProportionSkeletonBuildResult,
};
pub use cull::{
    apply_lateral_sleeve_coherent_weights, build_lateral_sleeve_coherence_context,
    build_nearest_humanoid_role_map, cap_proximal_arm_open_boundaries, closest_point_on_triangle,
    compress_excessive_first_person_sleeve_flare, cull_covered_glove_inner_skin_triangles,
    cull_occluded_body_skin_parts, cull_occluded_body_skin_triangles,
    cull_sleeve_covered_inner_arm_triangles, identify_humanoid_body_skin_candidate_parts,
    is_arm_vertex, is_humanoid_body_skin_candidate_part, is_strictly_opaque_material,
    partition_topological_shells, sanitize_zero_scale_bone_geometry,
    should_skip_lateral_sleeve_coherence, sum_weight_on_set, LateralSleeveCoherenceContext,
    VmArmTriangle, DEFAULT_MIN_BODY_SKIN_CANDIDATE_VERTICES,
};
pub use dqs::{
    apply_dqs_to_mesh, blend_dual_quaternions, compute_rigid_delta,
    compute_rigid_delta_from_rotation, is_near_identity_matrix, mask_constraint_rotation_axes,
    remap_vertex_to_viewmodel_dqs, VmBoneDqsTransform, VmForearmTwistSpec,
};
pub use height::{
    calibrate_post_retarget_grounding, collect_grounding_limb_bone_sets, compute_grounding_min_z,
    compute_grounding_min_max_z_from_source, compute_height_scale_and_root_shift,
    compute_non_degenerate_min_max_z_from_source, compute_non_degenerate_min_z,
    has_assigned_material, is_grounding_candidate_part, is_vertex_weighted_to_set,
    should_flip_forward_180, HeightNormalizationResult,
};
pub use legs::retarget_leg_chain;
pub use physbone::{
    apply_physbone_jiggle_to_proportion_skeleton, build_solid_colliders_and_repulsors,
    clean_physbone_display_name, collect_active_physbone_indices, detect_geometric_skirt_cage_bones,
    detect_zero_scale_bone_subtrees, evaluate_physbone_chains_internal, inspect_physbone_chains,
    is_lower_body_core_bone_name, is_upward_or_crown_head_accessory, lookup_physbone_chain_override,
    project_physbone_limits_to_source_frame, EvaluatedPhysBoneSrcMeta, PhysBoneJiggleSolveResult,
    ProjectedPhysBoneLimits, SolidColliderCapsule,
};
pub use pipeline::{format_retarget_summary, AvatarRetargetPipeline};
pub use viewmodel::{
    build_first_person_arms_mesh, build_first_person_recommended_part_names,
    build_viewmodel_forearm_twist_spec, contains_name_ci, has_external_arm_covering_part_in_1p,
    is_universal_vm_arm_bone, recommend_include_in_first_person_arms,
    resolve_first_person_source_mesh, UNIVERSAL_VM_ARM_BONES,
};
pub use vta::{
    build_face_normal_proxy_context, build_retargeted_flex_channels, has_part_face_signals,
    remap_anime_face_or_eye_normal, resolve_preserved_or_geometric_normal,
    strip_blend_shape_group_prefix, FACIAL_FLEX_FALLBACK_ALIASES,
};
