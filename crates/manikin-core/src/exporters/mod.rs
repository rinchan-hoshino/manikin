//! Source Engine MDL export pipeline:
//! - `RetargetedModel` / `RetargetedMeshPart` / `RetargetedVertex` / `RetargetedFlexChannel` DTOs
//! - `VtaWriter`: Valve `vertexanimation` `.vta` facial blink & viseme flex writer
//! - `SmdWriter`: StudioMDL `version 1` chunked `.smd` exporter (4500/8500 triangle splitting,
//!   3-bone weight normalization, L4N bodygroups, SAT-separated 11-hull ragdoll `physics.smd`)
//! - `QcGenerator`: L4D2 survivor `.qc`, companion `$proportiontrick` + BFS depth-1 shim `.qc`,
//!   and 1P `v_arms` `.qc` generator

pub mod qc_generator;
pub mod smd_writer;
pub mod vta_writer;

use std::collections::{BTreeMap, HashMap};

use glam::{Vec2, Vec3};

use crate::embedded::SurvivorCatalog;
use crate::models::{
    AvatarMaterial, BoneConstraintType, PartExportMode, SmdBone, SurvivorId, SurvivorTemplateInfo,
};
use crate::source_engine::{SourceBonePose, SourceMdlBone};

pub use qc_generator::{QcGenerationResult, QcGenerator, ResolvedAttachment};
pub use smd_writer::{BodygroupDefinition, RagdollPhysicsHull, SmdExportManifest, SmdWriter};
pub use vta_writer::{
    VtaFlexControllerBinding, VtaFlexControllerDecl, VtaFlexFrameInfo, VtaWriter,
};

/// Single retargeted vertex in Source Engine coordinate space (inches, Z-up) with up to 3 bone links.
#[derive(Debug, Clone, Copy, Default)]
pub struct RetargetedVertex {
    pub position: Vec3,
    pub normal: Vec3,
    pub uv: Vec2,
    pub bone0: i32,
    pub bone1: i32,
    pub bone2: i32,
    pub weight0: f32,
    pub weight1: f32,
    pub weight2: f32,
    pub link_count: i32,
}

impl RetargetedVertex {
    /// Returns normalized bone weights `(link_count, w0, w1, w2)` guaranteed to be non-negative and
    /// sum to `1.0` for StudioMDL `version 1` SMD output.
    pub fn normalized_weights(&self) -> (i32, f32, f32, f32) {
        if self.link_count <= 1 {
            return (1, 1.0, 0.0, 0.0);
        }
        if self.link_count == 2 {
            let w0 = if self.weight0.is_finite() {
                self.weight0.max(0.0)
            } else {
                0.0
            };
            let w1 = if self.weight1.is_finite() {
                self.weight1.max(0.0)
            } else {
                0.0
            };
            let sum = w0 + w1;
            if sum > 1e-6 {
                (2, w0 / sum, w1 / sum, 0.0)
            } else {
                (1, 1.0, 0.0, 0.0)
            }
        } else {
            let w0 = if self.weight0.is_finite() {
                self.weight0.max(0.0)
            } else {
                0.0
            };
            let w1 = if self.weight1.is_finite() {
                self.weight1.max(0.0)
            } else {
                0.0
            };
            let w2 = if self.weight2.is_finite() {
                self.weight2.max(0.0)
            } else {
                0.0
            };
            let sum = w0 + w1 + w2;
            if sum > 1e-6 {
                (3, w0 / sum, w1 / sum, w2 / sum)
            } else {
                (1, 1.0, 0.0, 0.0)
            }
        }
    }

    /// Normalizes bone weights in place.
    pub fn normalize_weights_in_place(&mut self) {
        let (links, w0, w1, w2) = self.normalized_weights();
        self.link_count = links;
        self.weight0 = w0;
        self.weight1 = w1;
        self.weight2 = w2;
    }
}

/// Contiguous triangle range inside a `RetargetedMeshPart` bound to one material index.
#[derive(Debug, Clone, Copy, Default)]
pub struct RetargetedSubMesh {
    pub material_index: i32,
    pub start_vertex: usize,
    pub vertex_count: usize,
}

/// Sparse vertex animation delta channel in Source Engine inches for `.vta` facial flex export.
#[derive(Debug, Clone, Default)]
pub struct RetargetedFlexChannel {
    pub name: String,
    pub source_blend_shape_name: String,
    pub vertex_indices: Vec<usize>,
    pub position_deltas: Vec<Vec3>,
    pub normal_deltas: Vec<Vec3>,
}

/// Retargeted mesh part ready for SMD/VTA export (either `AlwaysVisible`, `BodygroupToggle`, or `Excluded`).
#[derive(Debug, Clone)]
pub struct RetargetedMeshPart {
    pub name: String,
    pub export_mode: PartExportMode,
    pub bodygroup_group: Option<String>,
    pub bodygroup_option_index: i32,
    pub body_part_index: i32,
    pub body_part_name: String,
    pub sub_model_index: i32,
    pub sub_model_name: String,
    pub default_active: bool,
    pub vertices: Vec<RetargetedVertex>,
    pub sub_meshes: Vec<RetargetedSubMesh>,
    pub flex_channels: Vec<RetargetedFlexChannel>,
}

impl Default for RetargetedMeshPart {
    fn default() -> Self {
        Self {
            name: String::new(),
            export_mode: PartExportMode::AlwaysVisible,
            bodygroup_group: None,
            bodygroup_option_index: 1,
            body_part_index: -1,
            body_part_name: String::new(),
            sub_model_index: 0,
            sub_model_name: String::new(),
            default_active: true,
            vertices: Vec::new(),
            sub_meshes: Vec::new(),
            flex_channels: Vec::new(),
        }
    }
}

/// Weighted source bone reference for a retargeted Unity/VRC bone constraint.
#[derive(Debug, Clone, Copy, Default)]
pub struct RetargetedBoneConstraintSource {
    pub bone_id: i32,
    pub weight: f32,
}

/// Retargeted bone constraint mapped into ValveBiped / auxiliary skeleton bone IDs.
#[derive(Debug, Clone)]
pub struct RetargetedBoneConstraint {
    pub constraint_type: BoneConstraintType,
    pub target_bone_id: i32,
    pub global_weight: f32,
    pub affects_position_x: bool,
    pub affects_position_y: bool,
    pub affects_position_z: bool,
    pub affects_rotation_x: bool,
    pub affects_rotation_y: bool,
    pub affects_rotation_z: bool,
    pub sources: Vec<RetargetedBoneConstraintSource>,
}

impl Default for RetargetedBoneConstraint {
    fn default() -> Self {
        Self {
            constraint_type: BoneConstraintType::Rotation,
            target_bone_id: -1,
            global_weight: 1.0,
            affects_position_x: false,
            affects_position_y: false,
            affects_position_z: false,
            affects_rotation_x: false,
            affects_rotation_y: false,
            affects_rotation_z: false,
            sources: Vec::new(),
        }
    }
}

/// Complete retargeted survivor model ready for `.smd`, `.vta`, and `.qc` export.
#[derive(Debug, Clone)]
pub struct RetargetedModel {
    pub survivor: SurvivorTemplateInfo,
    pub reference_skeleton: Vec<SmdBone>,
    pub proportion_skeleton: Vec<SmdBone>,
    pub mesh_parts: Vec<RetargetedMeshPart>,
    pub materials: Vec<AvatarMaterial>,
    pub bone_constraints: Vec<RetargetedBoneConstraint>,
    pub bodygroup_include_blank_overrides: BTreeMap<String, bool>,
    pub viewmodel_skeleton: Vec<SmdBone>,
    pub viewmodel_arms_mesh: Option<RetargetedMeshPart>,
    pub procedural_bones: Vec<SourceMdlBone>,
    pub compiled_proportion_deltas: HashMap<String, SourceBonePose>,
    pub original_bone_count: usize,
    pub collapsed_bone_count: usize,
    pub auto_arm_fold_applied_deg: f32,
    pub auto_ground_offset_inches: f32,
    pub auto_height_scale_applied: f32,
    pub warnings: Vec<String>,
}

impl RetargetedModel {
    pub fn new(survivor: SurvivorTemplateInfo) -> Self {
        Self {
            survivor,
            reference_skeleton: Vec::new(),
            proportion_skeleton: Vec::new(),
            mesh_parts: Vec::new(),
            materials: Vec::new(),
            bone_constraints: Vec::new(),
            bodygroup_include_blank_overrides: BTreeMap::new(),
            viewmodel_skeleton: Vec::new(),
            viewmodel_arms_mesh: None,
            procedural_bones: Vec::new(),
            compiled_proportion_deltas: HashMap::new(),
            original_bone_count: 0,
            collapsed_bone_count: 0,
            auto_arm_fold_applied_deg: 0.0,
            auto_ground_offset_inches: 0.0,
            auto_height_scale_applied: 1.0,
            warnings: Vec::new(),
        }
    }

    pub fn for_survivor(kind: SurvivorId) -> Self {
        Self::new(SurvivorCatalog::get(kind).clone())
    }

    /// Case-insensitive lookup in `bodygroup_include_blank_overrides`.
    pub fn bodygroup_include_blank_override(&self, group_name: &str) -> Option<bool> {
        if let Some(&v) = self.bodygroup_include_blank_overrides.get(group_name) {
            return Some(v);
        }
        self.bodygroup_include_blank_overrides
            .iter()
            .find(|(k, _)| k.eq_ignore_ascii_case(group_name))
            .map(|(_, &v)| v)
    }
}
