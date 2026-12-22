//! Core shared data models for Manikin: avatar geometry, skeletons, blendshapes, materials,
//! PhysBones, constraints, 8-survivor catalog, retarget/conversion options, VGUI portrait settings,
//! voice preset identifiers, and diagnostic report structures.

use crate::math;
use glam::{Mat4, Quat, Vec2, Vec3, Vec4};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, HashMap, HashSet};
use std::fmt;
use std::path::PathBuf;

/// Standard Unity Humanoid bone roles (54 bones + `None`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
pub enum HumanoidBone {
    #[default]
    None = 0,
    Hips,
    Spine,
    Chest,
    UpperChest,
    Neck,
    Head,
    LeftEye,
    RightEye,
    Jaw,

    LeftUpperLeg,
    LeftLowerLeg,
    LeftFoot,
    LeftToes,
    RightUpperLeg,
    RightLowerLeg,
    RightFoot,
    RightToes,

    LeftShoulder,
    LeftUpperArm,
    LeftLowerArm,
    LeftHand,
    RightShoulder,
    RightUpperArm,
    RightLowerArm,
    RightHand,

    LeftThumbProximal,
    LeftThumbIntermediate,
    LeftThumbDistal,
    LeftIndexProximal,
    LeftIndexIntermediate,
    LeftIndexDistal,
    LeftMiddleProximal,
    LeftMiddleIntermediate,
    LeftMiddleDistal,
    LeftRingProximal,
    LeftRingIntermediate,
    LeftRingDistal,
    LeftLittleProximal,
    LeftLittleIntermediate,
    LeftLittleDistal,

    RightThumbProximal,
    RightThumbIntermediate,
    RightThumbDistal,
    RightIndexProximal,
    RightIndexIntermediate,
    RightIndexDistal,
    RightMiddleProximal,
    RightMiddleIntermediate,
    RightMiddleDistal,
    RightRingProximal,
    RightRingIntermediate,
    RightRingDistal,
    RightLittleProximal,
    RightLittleIntermediate,
    RightLittleDistal,
}

#[derive(Debug, Clone)]
pub struct AvatarBone {
    pub index: i32,
    pub parent_index: i32,
    pub name: String,
    pub local_position: Vec3,
    pub local_rotation: Quat,
    pub local_scale: Vec3,
    pub world_matrix: Mat4,
    pub humanoid_role: HumanoidBone,
    pub is_spring_bone: bool,
}

impl Default for AvatarBone {
    fn default() -> Self {
        Self {
            index: 0,
            parent_index: -1,
            name: String::new(),
            local_position: Vec3::ZERO,
            local_rotation: Quat::IDENTITY,
            local_scale: Vec3::ONE,
            world_matrix: Mat4::IDENTITY,
            humanoid_role: HumanoidBone::None,
            is_spring_bone: false,
        }
    }
}

#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct BoneWeight4 {
    pub bone0: i32,
    pub bone1: i32,
    pub bone2: i32,
    pub bone3: i32,
    pub weight0: f32,
    pub weight1: f32,
    pub weight2: f32,
    pub weight3: f32,
}

impl BoneWeight4 {
    #[inline]
    pub const fn single(bone_index: i32) -> Self {
        Self {
            bone0: bone_index,
            bone1: 0,
            bone2: 0,
            bone3: 0,
            weight0: 1.0,
            weight1: 0.0,
            weight2: 0.0,
            weight3: 0.0,
        }
    }

    #[inline]
    pub const fn pairs(self) -> [(i32, f32); 4] {
        [
            (self.bone0, self.weight0),
            (self.bone1, self.weight1),
            (self.bone2, self.weight2),
            (self.bone3, self.weight3),
        ]
    }
}

#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct AvatarVertex {
    pub position: Vec3,
    pub normal: Vec3,
    pub uv: Vec2,
    pub weights: BoneWeight4,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct AvatarSubMesh {
    pub material_index: i32,
    pub start_vertex: usize,
    pub vertex_count: usize,
}

impl Default for AvatarSubMesh {
    fn default() -> Self {
        Self {
            material_index: -1,
            start_vertex: 0,
            vertex_count: 0,
        }
    }
}

#[derive(Debug, Clone, Default)]
pub struct AvatarBlendShapeChannel {
    pub name: String,
    pub vertex_indices: Vec<i32>,
    pub position_deltas: Vec<Vec3>,
    pub normal_deltas: Vec<Vec3>,
    pub applied_weight: f32,
}

impl AvatarBlendShapeChannel {
    /// Computes the remaining flex position & normal deltas from the current baked base mesh
    /// (`applied_weight = w0`) to full 100% activation: `((100 - w0) / 100) * delta`.
    pub fn compute_remaining_flex_deltas(&self) -> (Vec<Vec3>, Vec<Vec3>) {
        let remaining_scale = ((100.0 - self.applied_weight) * 0.01).clamp(0.0, 1.0);
        let pos = self
            .position_deltas
            .iter()
            .map(|&d| d * remaining_scale)
            .collect();
        let nrm = self
            .normal_deltas
            .iter()
            .map(|&d| d * remaining_scale)
            .collect();
        (pos, nrm)
    }

    pub fn clone_with_reset(&self, reset_weight: bool) -> Self {
        let mut cloned = self.clone();
        if reset_weight {
            cloned.applied_weight = 0.0;
        }
        cloned
    }
}

#[derive(Debug, Clone)]
pub struct AvatarMeshPart {
    pub name: String,
    pub source_node_index: i32,
    pub default_active: bool,
    pub blend_shapes_pre_baked_into_vertices: bool,
    pub vertices: Vec<AvatarVertex>,
    pub sub_meshes: Vec<AvatarSubMesh>,
    pub blend_shapes: Vec<AvatarBlendShapeChannel>,
    pub base_vertices: Vec<AvatarVertex>,
    pub base_sub_meshes: Vec<AvatarSubMesh>,
    pub base_blend_shapes: Vec<AvatarBlendShapeChannel>,
    pub initial_blend_shape_weights: HashMap<String, f32>,
    pub intact_1p_mesh: Option<Box<AvatarMeshPart>>,
}

impl Default for AvatarMeshPart {
    fn default() -> Self {
        Self {
            name: String::new(),
            source_node_index: -1,
            default_active: true,
            blend_shapes_pre_baked_into_vertices: false,
            vertices: Vec::new(),
            sub_meshes: Vec::new(),
            blend_shapes: Vec::new(),
            base_vertices: Vec::new(),
            base_sub_meshes: Vec::new(),
            base_blend_shapes: Vec::new(),
            initial_blend_shape_weights: HashMap::new(),
            intact_1p_mesh: None,
        }
    }
}

impl AvatarMeshPart {
    #[inline]
    pub fn has_base_snapshot(&self) -> bool {
        !self.base_vertices.is_empty()
    }

    #[inline]
    pub fn triangle_count(&self) -> usize {
        self.vertices.len() / 3
    }

    pub fn capture_base_snapshot(&mut self) {
        self.base_vertices = self.vertices.clone();
        self.base_sub_meshes = self.sub_meshes.clone();
        self.base_blend_shapes = self
            .blend_shapes
            .iter()
            .map(|bs| bs.clone_with_reset(true))
            .collect();
    }

    pub fn reset_to_base_snapshot(&mut self) {
        if !self.has_base_snapshot() {
            return;
        }
        self.vertices = self.base_vertices.clone();
        self.sub_meshes = self.base_sub_meshes.clone();
        self.blend_shapes = self
            .base_blend_shapes
            .iter()
            .map(|bs| bs.clone_with_reset(true))
            .collect();
    }

    pub fn clone_for_evaluation(&self) -> Self {
        let mut clone = Self {
            name: self.name.clone(),
            source_node_index: self.source_node_index,
            default_active: self.default_active,
            blend_shapes_pre_baked_into_vertices: !self.has_base_snapshot()
                && self.blend_shapes_pre_baked_into_vertices,
            vertices: if self.has_base_snapshot() {
                self.base_vertices.clone()
            } else {
                self.vertices.clone()
            },
            sub_meshes: if self.has_base_snapshot() {
                self.base_sub_meshes.clone()
            } else {
                self.sub_meshes.clone()
            },
            blend_shapes: if self.has_base_snapshot() {
                self.base_blend_shapes
                    .iter()
                    .map(|bs| bs.clone_with_reset(true))
                    .collect()
            } else {
                self.blend_shapes.clone()
            },
            base_vertices: Vec::new(),
            base_sub_meshes: Vec::new(),
            base_blend_shapes: Vec::new(),
            initial_blend_shape_weights: self.initial_blend_shape_weights.clone(),
            intact_1p_mesh: self
                .intact_1p_mesh
                .as_deref()
                .map(|m| Box::new(m.clone_for_evaluation())),
        };
        // Keep base snapshot clean on evaluation clone
        let _ = &mut clone;
        clone
    }

    fn lookup_initial_weight(&self, name: &str) -> Option<f32> {
        if let Some(&w) = self.initial_blend_shape_weights.get(name) {
            return Some(w);
        }
        self.initial_blend_shape_weights
            .iter()
            .find(|(k, _)| k.eq_ignore_ascii_case(name))
            .map(|(_, &v)| v)
    }

    pub fn bake_initial_blend_shapes(&mut self) -> usize {
        if self.blend_shapes.is_empty() || self.vertices.is_empty() {
            self.blend_shapes_pre_baked_into_vertices = true;
            return 0;
        }

        let mut baked_count = 0usize;
        if !self.blend_shapes_pre_baked_into_vertices {
            for i in 0..self.blend_shapes.len() {
                let ch_name = self.blend_shapes[i].name.clone();
                let target_w = self
                    .lookup_initial_weight(&ch_name)
                    .unwrap_or(self.blend_shapes[i].applied_weight);
                self.blend_shapes[i].applied_weight = 0.0;
                if target_w.abs() > 1e-4 && self.apply_blend_shape_weight_at(i, target_w) {
                    baked_count += 1;
                }
            }
            self.blend_shapes_pre_baked_into_vertices = true;
        } else if !self.initial_blend_shape_weights.is_empty() {
            for i in 0..self.blend_shapes.len() {
                let ch_name = self.blend_shapes[i].name.clone();
                if let Some(target_w) = self.lookup_initial_weight(&ch_name) {
                    if (target_w - self.blend_shapes[i].applied_weight).abs() > 1e-4
                        && self.apply_blend_shape_weight_at(i, target_w)
                    {
                        baked_count += 1;
                    }
                }
            }
        }
        baked_count
    }

    pub fn apply_blend_shape_weight_at(&mut self, index: usize, weight_0_to_100: f32) -> bool {
        if index >= self.blend_shapes.len() || !weight_0_to_100.is_finite() {
            return false;
        }

        let delta_factor = (weight_0_to_100 - self.blend_shapes[index].applied_weight) * 0.01;
        self.blend_shapes[index].applied_weight = weight_0_to_100;

        if delta_factor.abs() < 1e-6 || self.blend_shapes[index].vertex_indices.is_empty() {
            return true;
        }

        let count = self.blend_shapes[index]
            .vertex_indices
            .len()
            .min(self.blend_shapes[index].position_deltas.len());
        let has_normal_deltas = self.blend_shapes[index].normal_deltas.len() >= count;
        let mut max_delta_sq = 0.0f32;
        let mut affected_verts: Option<HashSet<usize>> = if has_normal_deltas {
            None
        } else {
            Some(HashSet::new())
        };

        for i in 0..count {
            let vi = self.blend_shapes[index].vertex_indices[i];
            if vi < 0 || (vi as usize) >= self.vertices.len() {
                continue;
            }
            let vi = vi as usize;
            let dp = self.blend_shapes[index].position_deltas[i] * delta_factor;
            self.vertices[vi].position += dp;
            if has_normal_deltas {
                let n = self.vertices[vi].normal
                    + self.blend_shapes[index].normal_deltas[i] * delta_factor;
                let n_len_sq = n.length_squared();
                if n_len_sq > 1e-10 {
                    self.vertices[vi].normal = n / n_len_sq.sqrt();
                }
            } else {
                let d_sq = dp.length_squared();
                if d_sq > max_delta_sq {
                    max_delta_sq = d_sq;
                }
                if let Some(set) = affected_verts.as_mut() {
                    set.insert(vi);
                }
            }
        }

        if let Some(affected) = affected_verts {
            if !affected.is_empty() && max_delta_sq > 1e-6 {
                self.recalculate_smooth_normals_for_vertices(&affected);
            }
        }
        true
    }

    pub fn apply_blend_shape_weight(&mut self, name: &str, weight_0_to_100: f32) -> bool {
        if name.trim().is_empty() {
            return false;
        }
        if let Some(idx) = self.blend_shapes.iter().position(|c| c.name == name) {
            return self.apply_blend_shape_weight_at(idx, weight_0_to_100);
        }
        if let Some(idx) = self
            .blend_shapes
            .iter()
            .position(|c| c.name.eq_ignore_ascii_case(name))
        {
            return self.apply_blend_shape_weight_at(idx, weight_0_to_100);
        }
        false
    }

    fn recalculate_smooth_normals_for_vertices(&mut self, affected_verts: &HashSet<usize>) {
        #[inline]
        fn quantize_pos(p: Vec3) -> (i32, i32, i32) {
            (
                (p.x * 10000.0).round() as i32,
                (p.y * 10000.0).round() as i32,
                (p.z * 10000.0).round() as i32,
            )
        }

        let mut affected_positions = HashSet::new();
        for &vi in affected_verts {
            if vi < self.vertices.len() {
                affected_positions.insert(quantize_pos(self.vertices[vi].position));
            }
        }
        if affected_positions.is_empty() {
            return;
        }

        let mut accum: HashMap<(i32, i32, i32), Vec3> =
            HashMap::with_capacity(affected_positions.len());
        let tri_count = self.vertices.len() / 3;
        for t in 0..tri_count {
            let i0 = t * 3;
            let v0 = self.vertices[i0];
            let v1 = self.vertices[i0 + 1];
            let v2 = self.vertices[i0 + 2];

            let q0 = quantize_pos(v0.position);
            let q1 = quantize_pos(v1.position);
            let q2 = quantize_pos(v2.position);

            if !affected_positions.contains(&q0)
                && !affected_positions.contains(&q1)
                && !affected_positions.contains(&q2)
            {
                continue;
            }

            let mut face_normal = (v1.position - v0.position).cross(v2.position - v0.position);
            if face_normal.length_squared() <= 1e-14 {
                continue;
            }

            let orig_avg = v0.normal + v1.normal + v2.normal;
            if orig_avg.length_squared() > 1e-10 && face_normal.dot(orig_avg) < 0.0 {
                face_normal = -face_normal;
            }

            for q in [q0, q1, q2] {
                if affected_positions.contains(&q) {
                    *accum.entry(q).or_insert(Vec3::ZERO) += face_normal;
                }
            }
        }

        for &vi in affected_verts {
            if vi >= self.vertices.len() {
                continue;
            }
            let q = quantize_pos(self.vertices[vi].position);
            if let Some(&n) = accum.get(&q) {
                if n.length_squared() > 1e-12 {
                    self.vertices[vi].normal = n.normalize();
                }
            }
        }
    }

    /// Removes triangles for which `should_remove_triangle(tri_index)` returns `true`,
    /// compacting vertices, updating sub-meshes, and remapping blendshapes.
    pub fn remove_triangles<F>(&mut self, mut should_remove_triangle: F) -> usize
    where
        F: FnMut(usize) -> bool,
    {
        let tri_count = self.vertices.len() / 3;
        if tri_count == 0 {
            return 0;
        }

        let mut keep_tri = vec![false; tri_count];
        let mut kept_tris = 0usize;
        for (t, keep) in keep_tri.iter_mut().enumerate() {
            if !should_remove_triangle(t) {
                *keep = true;
                kept_tris += 1;
            }
        }

        let removed_tris = tri_count - kept_tris;
        if removed_tris == 0 {
            return 0;
        }

        let mut old_to_new = vec![-1i32; self.vertices.len()];
        let mut new_verts = Vec::with_capacity(kept_tris * 3);
        let mut new_sub_meshes = Vec::with_capacity(self.sub_meshes.len());

        if !self.sub_meshes.is_empty() {
            for sm in &self.sub_meshes {
                let new_start = new_verts.len();
                let sm_tri_start = sm.start_vertex / 3;
                let sm_tri_count = sm.vertex_count / 3;
                let sm_tri_end = (sm_tri_start + sm_tri_count).min(tri_count);
                for t in sm_tri_start..sm_tri_end {
                    if !keep_tri[t] {
                        continue;
                    }
                    let b = t * 3;
                    for c in 0..3 {
                        old_to_new[b + c] = new_verts.len() as i32;
                        new_verts.push(self.vertices[b + c]);
                    }
                }
                let new_count = new_verts.len() - new_start;
                if new_count > 0 {
                    new_sub_meshes.push(AvatarSubMesh {
                        material_index: sm.material_index,
                        start_vertex: new_start,
                        vertex_count: new_count,
                    });
                }
            }
        } else {
            for t in 0..tri_count {
                if !keep_tri[t] {
                    continue;
                }
                let b = t * 3;
                for c in 0..3 {
                    old_to_new[b + c] = new_verts.len() as i32;
                    new_verts.push(self.vertices[b + c]);
                }
            }
        }

        self.vertices = new_verts;
        self.sub_meshes = new_sub_meshes;

        for ch in &mut self.blend_shapes {
            if ch.vertex_indices.is_empty() {
                continue;
            }
            let has_normals = ch.normal_deltas.len() >= ch.vertex_indices.len();
            let len = ch.vertex_indices.len().min(ch.position_deltas.len());
            let mut remapped_idx = Vec::with_capacity(len);
            let mut remapped_pos = Vec::with_capacity(len);
            let mut remapped_nrm = if has_normals {
                Some(Vec::with_capacity(len))
            } else {
                None
            };

            for i in 0..len {
                let old_vi = ch.vertex_indices[i];
                if old_vi < 0 || (old_vi as usize) >= old_to_new.len() {
                    continue;
                }
                let new_vi = old_to_new[old_vi as usize];
                if new_vi < 0 {
                    continue;
                }
                remapped_idx.push(new_vi);
                remapped_pos.push(ch.position_deltas[i]);
                if let Some(nrms) = remapped_nrm.as_mut() {
                    nrms.push(ch.normal_deltas[i]);
                }
            }

            ch.vertex_indices = remapped_idx;
            ch.position_deltas = remapped_pos;
            if let Some(nrms) = remapped_nrm {
                ch.normal_deltas = nrms;
            }
        }

        removed_tris
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct AvatarPackageEntry {
    pub id: String,
    pub display_name: String,
    pub asset_path: String,
    pub kind: String,
    pub score: i32,
}

#[derive(Debug, Clone, Default)]
pub struct AvatarTexture {
    pub name: String,
    pub source_path: String,
    pub encoded_bytes: Vec<u8>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum MaterialAlphaMode {
    #[default]
    Opaque = 0,
    Cutout = 1,
    Translucent = 2,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum MaterialCullMode {
    #[default]
    Off = 0,
    Front = 1,
    Back = 2,
}

#[derive(Debug, Clone)]
pub struct AvatarMaterial {
    pub index: i32,
    pub name: String,
    pub texture_hint: String,
    pub main_texture: Option<AvatarTexture>,
    pub base_color: Vec4,
    pub force_alpha_test: bool,
    pub alpha_mode: MaterialAlphaMode,
    pub alpha_cutoff: f32,
    pub render_queue: i32,
    pub cull_mode: MaterialCullMode,
    pub has_explicit_unity_material: bool,
}

impl Default for AvatarMaterial {
    fn default() -> Self {
        Self {
            index: 0,
            name: String::new(),
            texture_hint: String::new(),
            main_texture: None,
            base_color: Vec4::ONE,
            force_alpha_test: false,
            alpha_mode: MaterialAlphaMode::Opaque,
            alpha_cutoff: 0.5,
            render_queue: -1,
            cull_mode: MaterialCullMode::Off,
            has_explicit_unity_material: false,
        }
    }
}

#[derive(Debug, Clone, Default)]
pub struct SpringBoneChain {
    pub name: String,
    pub bone_indices: Vec<i32>,
}

#[derive(Debug, Clone)]
pub struct PhysBoneChainSpec {
    pub root_bone_index: i32,
    pub ignore_bone_indices: Vec<i32>,
    pub endpoint_position: Vec3,
    pub limit_type: String,
    pub max_angle_x: f32,
    pub max_angle_z: f32,
    pub limit_rotation: Vec3,
    pub pull: f32,
    pub spring: f32,
    pub stiffness: f32,
    pub gravity: f32,
    pub gravity_falloff: f32,
    pub immobile: f32,
    pub radius: f32,
    pub collider_indices: Vec<i32>,
}

impl Default for PhysBoneChainSpec {
    fn default() -> Self {
        Self {
            root_bone_index: -1,
            ignore_bone_indices: Vec::new(),
            endpoint_position: Vec3::ZERO,
            limit_type: "None".to_owned(),
            max_angle_x: 45.0,
            max_angle_z: 0.0,
            limit_rotation: Vec3::ZERO,
            pull: 0.2,
            spring: 0.2,
            stiffness: 0.2,
            gravity: 0.0,
            gravity_falloff: 0.0,
            immobile: 0.0,
            radius: 0.0,
            collider_indices: Vec::new(),
        }
    }
}

#[derive(Debug, Clone)]
pub struct PhysBoneColliderSpec {
    pub index: i32,
    pub bone_index: i32,
    pub human_bone: HumanoidBone,
    pub shape_type: String,
    pub radius: f32,
    pub height: f32,
    pub position: Vec3,
    pub rotation: Quat,
    pub inside_bounds: bool,
}

impl Default for PhysBoneColliderSpec {
    fn default() -> Self {
        Self {
            index: 0,
            bone_index: -1,
            human_bone: HumanoidBone::None,
            shape_type: "Sphere".to_owned(),
            radius: 0.05,
            height: 0.0,
            position: Vec3::ZERO,
            rotation: Quat::IDENTITY,
            inside_bounds: false,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum BoneConstraintType {
    Parent,
    Position,
    #[default]
    Rotation,
    Scale,
    Aim,
}

#[derive(Debug, Clone, Copy, Default)]
pub struct BoneConstraintSourceSpec {
    pub bone_index: i32,
    pub weight: f32,
    pub translation_offset: Vec3,
    pub rotation_offset: Vec3,
}

#[derive(Debug, Clone)]
pub struct BoneConstraintSpec {
    pub kind: BoneConstraintType,
    pub target_bone_index: i32,
    pub global_weight: f32,
    pub locked: bool,
    pub affects_position_x: bool,
    pub affects_position_y: bool,
    pub affects_position_z: bool,
    pub affects_rotation_x: bool,
    pub affects_rotation_y: bool,
    pub affects_rotation_z: bool,
    pub affects_scale_x: bool,
    pub affects_scale_y: bool,
    pub affects_scale_z: bool,
    pub translation_at_rest: Vec3,
    pub rotation_at_rest: Vec3,
    pub scale_at_rest: Vec3,
    pub translation_offset: Vec3,
    pub rotation_offset: Vec3,
    pub scale_offset: Vec3,
    pub aim_vector: Vec3,
    pub up_vector: Vec3,
    pub sources: Vec<BoneConstraintSourceSpec>,
}

impl Default for BoneConstraintSpec {
    fn default() -> Self {
        Self {
            kind: BoneConstraintType::Rotation,
            target_bone_index: -1,
            global_weight: 1.0,
            locked: true,
            affects_position_x: false,
            affects_position_y: false,
            affects_position_z: false,
            affects_rotation_x: false,
            affects_rotation_y: false,
            affects_rotation_z: false,
            affects_scale_x: false,
            affects_scale_y: false,
            affects_scale_z: false,
            translation_at_rest: Vec3::ZERO,
            rotation_at_rest: Vec3::ZERO,
            scale_at_rest: Vec3::ONE,
            translation_offset: Vec3::ZERO,
            rotation_offset: Vec3::ZERO,
            scale_offset: Vec3::ONE,
            aim_vector: Vec3::Z,
            up_vector: Vec3::Y,
            sources: Vec::new(),
        }
    }
}

impl BoneConstraintSpec {
    #[inline]
    pub fn affects_any_position(&self) -> bool {
        self.affects_position_x || self.affects_position_y || self.affects_position_z
    }

    #[inline]
    pub fn affects_any_rotation(&self) -> bool {
        self.affects_rotation_x || self.affects_rotation_y || self.affects_rotation_z
    }
}

#[derive(Debug, Clone, Copy, Default)]
pub struct RotationConstraintSourceSpec {
    pub bone_index: i32,
    pub weight: f32,
}

#[derive(Debug, Clone)]
pub struct RotationConstraintSpec {
    pub target_bone_index: i32,
    pub global_weight: f32,
    pub affects_x: bool,
    pub affects_y: bool,
    pub affects_z: bool,
    pub sources: Vec<RotationConstraintSourceSpec>,
}

impl Default for RotationConstraintSpec {
    fn default() -> Self {
        Self {
            target_bone_index: -1,
            global_weight: 1.0,
            affects_x: true,
            affects_y: true,
            affects_z: true,
            sources: Vec::new(),
        }
    }
}

#[derive(Debug, Clone, Default)]
pub struct AvatarFacialMapping {
    pub viseme_mesh_name: Option<String>,
    pub viseme_blend_shapes: Vec<String>,
    pub eyelids_mesh_name: Option<String>,
    pub blink_blend_shape: Option<String>,
    pub look_up_blend_shape: Option<String>,
    pub look_down_blend_shape: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PhysBoneChainInfo {
    pub root_bone_name: String,
    pub display_name: String,
    pub bone_count: usize,
    pub default_enabled: bool,
}

/// Unified intermediate avatar scene in Right-Handed Y-Up Meters (+X right, +Y up, +Z forward),
/// with OpenGL UV convention (V=0 at bottom, V=1 at top).
#[derive(Debug, Clone)]
pub struct AvatarScene {
    pub name: String,
    pub source_path: String,
    pub source_format: String,
    pub bridge_version: i32,
    pub original_unit_meters: f32,
    pub bones: Vec<AvatarBone>,
    pub mesh_parts: Vec<AvatarMeshPart>,
    pub materials: Vec<AvatarMaterial>,
    pub spring_chains: Vec<SpringBoneChain>,
    pub phys_bones: Vec<PhysBoneChainSpec>,
    pub phys_bone_colliders: Vec<PhysBoneColliderSpec>,
    pub constraints: Vec<BoneConstraintSpec>,
    pub rotation_constraints: Vec<RotationConstraintSpec>,
    pub facial_mapping: Option<AvatarFacialMapping>,
    pub available_entries: Vec<AvatarPackageEntry>,
    pub selected_entry_id: Option<String>,
    pub thumbnail_image_bytes: Option<Vec<u8>>,
    pub diagnostics: Vec<String>,
}

impl Default for AvatarScene {
    fn default() -> Self {
        Self {
            name: "Avatar".to_owned(),
            source_path: String::new(),
            source_format: String::new(),
            bridge_version: 0,
            original_unit_meters: 1.0,
            bones: Vec::new(),
            mesh_parts: Vec::new(),
            materials: Vec::new(),
            spring_chains: Vec::new(),
            phys_bones: Vec::new(),
            phys_bone_colliders: Vec::new(),
            constraints: Vec::new(),
            rotation_constraints: Vec::new(),
            facial_mapping: None,
            available_entries: Vec::new(),
            selected_entry_id: None,
            thumbnail_image_bytes: None,
            diagnostics: Vec::new(),
        }
    }
}

impl AvatarScene {
    pub fn total_triangles(&self) -> usize {
        self.mesh_parts.iter().map(|p| p.triangle_count()).sum()
    }

    pub fn apply_uniform_scale(&mut self, scale: f32) {
        if !scale.is_finite() || scale <= 1e-6 || (scale - 1.0).abs() < 1e-5 {
            return;
        }

        for b in &mut self.bones {
            b.local_position *= scale;
            b.world_matrix.w_axis.x *= scale;
            b.world_matrix.w_axis.y *= scale;
            b.world_matrix.w_axis.z *= scale;
        }

        for pb in &mut self.phys_bones {
            pb.endpoint_position *= scale;
        }

        for col in &mut self.phys_bone_colliders {
            col.position *= scale;
            col.radius *= scale;
            col.height *= scale;
        }

        for con in &mut self.constraints {
            con.translation_at_rest *= scale;
            con.translation_offset *= scale;
            for src in &mut con.sources {
                src.translation_offset *= scale;
            }
        }

        for part in &mut self.mesh_parts {
            for v in &mut part.vertices {
                v.position *= scale;
            }
            for bs in &mut part.blend_shapes {
                for d in &mut bs.position_deltas {
                    *d *= scale;
                }
            }
            for v in &mut part.base_vertices {
                v.position *= scale;
            }
            for bs in &mut part.base_blend_shapes {
                for d in &mut bs.position_deltas {
                    *d *= scale;
                }
            }
            if let Some(intact) = part.intact_1p_mesh.as_mut() {
                for v in &mut intact.vertices {
                    v.position *= scale;
                }
            }
        }
    }
}

/// The 8 playable Left 4 Dead 2 survivors.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Default, Serialize, Deserialize)]
pub enum SurvivorId {
    #[default]
    Zoey,
    Rochelle,
    Nick,
    Ellis,
    Coach,
    Bill,
    Francis,
    Louis,
}

/// Alias matching the original C# `SurvivorKind` enum name.
pub type SurvivorKind = SurvivorId;

impl SurvivorId {
    pub const ALL: [SurvivorId; 8] = [
        SurvivorId::Zoey,
        SurvivorId::Rochelle,
        SurvivorId::Nick,
        SurvivorId::Ellis,
        SurvivorId::Coach,
        SurvivorId::Bill,
        SurvivorId::Francis,
        SurvivorId::Louis,
    ];

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::Zoey => "Zoey",
            Self::Rochelle => "Rochelle",
            Self::Nick => "Nick",
            Self::Ellis => "Ellis",
            Self::Coach => "Coach",
            Self::Bill => "Bill",
            Self::Francis => "Francis",
            Self::Louis => "Louis",
        }
    }

    pub const fn codename(self) -> &'static str {
        match self {
            Self::Zoey => "teenangst",
            Self::Rochelle => "producer",
            Self::Nick => "gambler",
            Self::Ellis => "mechanic",
            Self::Coach => "coach",
            Self::Bill => "namvet",
            Self::Francis => "biker",
            Self::Louis => "manager",
        }
    }

    pub const fn anim_set(self) -> &'static str {
        match self {
            Self::Zoey => "teenangst",
            Self::Rochelle => "producer",
            Self::Nick => "gambler",
            Self::Ellis => "mechanic",
            Self::Coach => "coach",
            Self::Bill => "namvet",
            Self::Francis => "biker",
            // Louis intentionally uses anim_Biker.mdl in stock L4D2
            Self::Louis => "biker",
        }
    }

    pub fn from_name_or_codename(raw: &str) -> Option<Self> {
        match raw.trim().to_ascii_lowercase().as_str() {
            "zoey" | "teenangst" => Some(Self::Zoey),
            "rochelle" | "producer" => Some(Self::Rochelle),
            "nick" | "gambler" => Some(Self::Nick),
            "ellis" | "mechanic" => Some(Self::Ellis),
            "coach" => Some(Self::Coach),
            "bill" | "namvet" => Some(Self::Bill),
            "francis" | "biker" => Some(Self::Francis),
            "louis" | "manager" => Some(Self::Louis),
            _ => None,
        }
    }
}

impl fmt::Display for SurvivorId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.display_name())
    }
}

/// Three-state mesh part export mode.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum PartExportMode {
    #[default]
    AlwaysVisible = 0,
    Hidden = 1,
    BodygroupToggle = 2,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum CompilerKind {
    #[default]
    Auto = 0,
    StudioMdl = 1,
    NekoMdl = 2,
}

/// Curated voice preset identifiers (None + 8 presets).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum VoicePresetId {
    #[default]
    None,
    SoftLoli,
    GenkiGirl,
    CoolGirl,
    MatureSister,
    BrightBoy,
    FreshYouth,
    CalmMale,
    NeutralVoice,
}

impl VoicePresetId {
    pub const ALL: [VoicePresetId; 9] = [
        Self::None,
        Self::SoftLoli,
        Self::GenkiGirl,
        Self::CoolGirl,
        Self::MatureSister,
        Self::BrightBoy,
        Self::FreshYouth,
        Self::CalmMale,
        Self::NeutralVoice,
    ];

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::None => "none",
            Self::SoftLoli => "soft_loli",
            Self::GenkiGirl => "genki_girl",
            Self::CoolGirl => "cool_girl",
            Self::MatureSister => "mature_sister",
            Self::BrightBoy => "bright_boy",
            Self::FreshYouth => "fresh_youth",
            Self::CalmMale => "calm_male",
            Self::NeutralVoice => "neutral_voice",
        }
    }

    pub fn from_id(raw: &str) -> Option<Self> {
        match raw.trim().to_ascii_lowercase().as_str() {
            "" | "none" | "original" => Some(Self::None),
            "soft_loli" | "soft-loli" => Some(Self::SoftLoli),
            "genki_girl" | "genki-girl" => Some(Self::GenkiGirl),
            "cool_girl" | "cool-girl" => Some(Self::CoolGirl),
            "mature_sister" | "mature-sister" => Some(Self::MatureSister),
            "bright_boy" | "bright-boy" => Some(Self::BrightBoy),
            "fresh_youth" | "fresh-youth" => Some(Self::FreshYouth),
            "calm_male" | "calm-male" => Some(Self::CalmMale),
            "neutral_voice" | "neutral-voice" => Some(Self::NeutralVoice),
            _ => None,
        }
    }
}

/// Tri-state survivor voice configuration:
/// - `Original`: keep game default survivor voice lines.
/// - `Preset`: bundle one of the 8 curated English voice presets.
/// - `CustomFolder`: scan and transcode a local folder of `.wav`/`.flac`/`.ogg`/`.mp3` clips.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub enum VoiceSelection {
    #[default]
    Original,
    Preset(VoicePresetId),
    CustomFolder(PathBuf),
}

impl VoiceSelection {
    pub fn is_original(&self) -> bool {
        matches!(self, Self::Original)
    }

    pub fn preset_id(&self) -> Option<VoicePresetId> {
        match self {
            Self::Preset(id) if *id != VoicePresetId::None => Some(*id),
            _ => None,
        }
    }

    pub fn custom_folder(&self) -> Option<&std::path::Path> {
        match self {
            Self::CustomFolder(dir) if !dir.as_os_str().is_empty() => Some(dir.as_path()),
            _ => None,
        }
    }
}

/// Source mode for generating all 4 L4D2 survivor VGUI VTF textures.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum PortraitSourceMode {
    #[default]
    Auto3D = 0,
    Captured3D = 1,
    LocalImage = 2,
}

/// Curated L4D2-authentic atmospheric background presets for VGUI portraits.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum PortraitBackgroundPreset {
    #[default]
    SurvivalColdSteel = 0,
    WarmAmberBacklight = 1,
    DeepTealNightFog = 2,
    CrimsonAlert = 3,
    SolidColor = 4,
    Transparent = 5,
}

/// One-click 3D camera framing presets for in-tool portrait photography.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum PortraitCameraFramingPreset {
    #[default]
    StandardBust = 0,
    HeadCloseUp = 1,
    ThreeQuarterPortrait = 2,
    CurrentViewport = 3,
}

/// Per-slot VGUI Portrait Studio settings persisted in `workspace-profile.json`.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct VguiPortraitSettings {
    pub source_mode: PortraitSourceMode,
    pub background_preset: PortraitBackgroundPreset,
    pub custom_background_hex: String,
    pub camera_framing_preset: PortraitCameraFramingPreset,
    pub include_current_pose_and_expression: bool,
    pub local_image_path: Option<String>,
    pub zoom: f32,
    pub pan_x: f32,
    pub pan_y: f32,
    pub use_custom_panel_image: bool,
    pub custom_panel_image_path: Option<String>,
    pub use_custom_incap_image: bool,
    pub custom_incap_image_path: Option<String>,
    pub apply_incap_injured_tint: bool,
}

impl Default for VguiPortraitSettings {
    fn default() -> Self {
        Self {
            source_mode: PortraitSourceMode::Auto3D,
            background_preset: PortraitBackgroundPreset::SurvivalColdSteel,
            custom_background_hex: "#1E293B".to_owned(),
            camera_framing_preset: PortraitCameraFramingPreset::StandardBust,
            include_current_pose_and_expression: true,
            local_image_path: None,
            zoom: 1.0,
            pan_x: 0.0,
            pan_y: 0.0,
            use_custom_panel_image: false,
            custom_panel_image_path: None,
            use_custom_incap_image: false,
            custom_incap_image_path: None,
            apply_incap_injured_tint: true,
        }
    }
}

impl VguiPortraitSettings {
    pub fn is_default(&self) -> bool {
        self.source_mode == PortraitSourceMode::Auto3D
            && self.background_preset == PortraitBackgroundPreset::SurvivalColdSteel
            && !self.use_custom_panel_image
            && !self.use_custom_incap_image
            && self.apply_incap_injured_tint
            && (self.zoom - 1.0).abs() <= 1e-3
            && self.pan_x.abs() <= 1e-3
            && self.pan_y.abs() <= 1e-3
    }

    pub fn normalize_hex_color(raw: Option<&str>, fallback: &str) -> String {
        let Some(raw) = raw else {
            return fallback.to_owned();
        };
        let s = raw.trim().strip_prefix('#').unwrap_or(raw.trim());
        if s.len() == 3 && s.bytes().all(|b| b.is_ascii_hexdigit()) {
            let b = s.as_bytes();
            let expanded = [b[0], b[0], b[1], b[1], b[2], b[2]];
            return format!(
                "#{}",
                std::str::from_utf8(&expanded)
                    .unwrap_or("")
                    .to_ascii_uppercase()
            );
        }
        if s.len() == 6 && s.bytes().all(|b| b.is_ascii_hexdigit()) {
            return format!("#{}", s.to_ascii_uppercase());
        }
        fallback.to_owned()
    }

    pub fn try_parse_hex_rgb(raw: Option<&str>) -> Option<(u8, u8, u8)> {
        let norm = Self::normalize_hex_color(raw, "");
        if norm.len() == 7 && norm.starts_with('#') {
            let r = u8::from_str_radix(&norm[1..3], 16).ok()?;
            let g = u8::from_str_radix(&norm[3..5], 16).ok()?;
            let b = u8::from_str_radix(&norm[5..7], 16).ok()?;
            return Some((r, g, b));
        }
        None
    }
}

/// Full conversion & retargeting options shared across Core, CLI, and Desktop App.
#[derive(Debug, Clone)]
pub struct RetargetOptions {
    pub target_survivor: SurvivorId,
    pub addon_title: String,
    pub addon_author: String,
    pub addon_description: String,
    pub model_namespace: String,
    pub voice_preset_id: VoicePresetId,
    pub custom_voice_dir: Option<PathBuf>,
    pub embed_voice_in_vpk: bool,

    pub part_modes: BTreeMap<String, PartExportMode>,
    pub part_bodygroup_groups: BTreeMap<String, String>,
    pub part_bodygroup_options: BTreeMap<String, i32>,
    pub bodygroup_include_blank_overrides: BTreeMap<String, bool>,
    pub first_person_arm_part_overrides: BTreeMap<String, bool>,
    pub phys_bone_chain_overrides: BTreeMap<String, bool>,

    pub match_reference_height: bool,
    pub uniform_median_survivor_height: bool,
    pub height_scale: f32,
    pub ground_offset_inches: f32,
    pub arm_fold_angle_deg: f32,
    pub weapon_hand_offset: Vec3,
    pub enable_proportion_trick: bool,
    pub enable_jiggle_bones: bool,
    pub jiggle_cone_angle_deg: f32,
    pub jiggle_stiffness: f32,
    pub jiggle_damping: f32,
    pub max_jiggle_bone_count: usize,
    pub skirt_thigh_blend: bool,
    pub unlit_self_illum: bool,
    pub enable_anime_lightwarp: bool,
    pub enable_alpha_test_cutout: bool,
    pub enable_outline: bool,
    pub outline_width_inches: f32,
    pub generate_first_person_arms: bool,
    pub generate_vgui_icons: bool,

    pub max_texture_size: u32,
    pub compress_textures: bool,
    pub max_bone_count: usize,

    pub preferred_compiler: CompilerKind,
    pub custom_l4d2_root_path: Option<String>,
    pub custom_compiler_path: Option<String>,
    pub custom_nekomdl_path: Option<String>,
    pub custom_vgui_portrait_path: Option<String>,
    pub custom_vgui_portrait_bytes: Option<Vec<u8>>,
    pub custom_vgui_panel_portrait_path: Option<String>,
    pub custom_vgui_panel_portrait_bytes: Option<Vec<u8>>,
    pub custom_vgui_incap_portrait_path: Option<String>,
    pub custom_vgui_incap_portrait_bytes: Option<Vec<u8>>,
    pub portrait_settings: VguiPortraitSettings,
    pub keep_working_directory: bool,
    pub working_directory_override: Option<String>,
    pub skip_compile: bool,
    pub voice_cache_dir_override: Option<String>,
    pub voice_pack_zip_override: Option<String>,
    pub verify_voice_pack_hash: bool,
}

/// Alias matching the original C# `ConvertOptions` class name.
pub type ConvertOptions = RetargetOptions;

impl RetargetOptions {
    pub const MAX_L4N_BODYGROUPS: usize = 31;
    pub const MAX_TOTAL_STUDIO_BODYPARTS: usize = 32;
    pub const STUDIO_MDL_SAFE_TRIANGLE_LIMIT: usize = 42_000;
    pub const UNIFORM_MEDIAN_SURVIVOR_HEAD_Z: f32 = 64.602_21;

    /// Clones this options struct with an overridden `target_survivor`.
    pub fn clone_with_survivor(&self, survivor: SurvivorId) -> Self {
        let mut cloned = self.clone();
        cloned.target_survivor = survivor;
        cloned
    }

    /// Resolves the canonical tri-state [`VoiceSelection`] from `custom_voice_dir` and
    /// `voice_preset_id` (custom folder takes precedence if non-empty).
    pub fn voice_selection(&self) -> VoiceSelection {
        if let Some(dir) = self
            .custom_voice_dir
            .as_ref()
            .filter(|p| !p.as_os_str().is_empty())
        {
            VoiceSelection::CustomFolder(dir.clone())
        } else if self.voice_preset_id != VoicePresetId::None {
            VoiceSelection::Preset(self.voice_preset_id)
        } else {
            VoiceSelection::Original
        }
    }

    /// Sets the tri-state [`VoiceSelection`], clearing any mutually exclusive voice fields.
    pub fn set_voice_selection(&mut self, selection: VoiceSelection) {
        match selection {
            VoiceSelection::Original => {
                self.voice_preset_id = VoicePresetId::None;
                self.custom_voice_dir = None;
            }
            VoiceSelection::Preset(VoicePresetId::None) => {
                self.voice_preset_id = VoicePresetId::None;
                self.custom_voice_dir = None;
            }
            VoiceSelection::Preset(id) => {
                self.voice_preset_id = id;
                self.custom_voice_dir = None;
            }
            VoiceSelection::CustomFolder(dir) => {
                self.voice_preset_id = VoicePresetId::None;
                self.custom_voice_dir = if dir.as_os_str().is_empty() {
                    None
                } else {
                    Some(dir)
                };
            }
        }
    }

    pub fn build_live_preview_cache_signature(&self) -> String {
        let parts_key = self
            .part_modes
            .iter()
            .map(|(k, v)| format!("{}:{}", k.to_ascii_lowercase(), *v as i32))
            .collect::<Vec<_>>()
            .join("|");
        let fp_key = self
            .first_person_arm_part_overrides
            .iter()
            .map(|(k, v)| format!("{}:{}", k.to_ascii_lowercase(), if *v { '1' } else { '0' }))
            .collect::<Vec<_>>()
            .join("|");
        let jiggle_key = self
            .phys_bone_chain_overrides
            .iter()
            .map(|(k, v)| format!("{}:{}", k.to_ascii_lowercase(), if *v { '1' } else { '0' }))
            .collect::<Vec<_>>()
            .join("|");
        format!(
            "{:?}|{}|{}|{:.3}|{:.2}|{:.1}|{:.2}|{}|{}|{:.1}|{:.1}|{:.1}|{}|{}|{}|{}|{}|{}|{}|{}",
            self.target_survivor,
            self.match_reference_height,
            self.uniform_median_survivor_height,
            self.height_scale,
            self.ground_offset_inches,
            self.arm_fold_angle_deg,
            self.weapon_hand_offset.y,
            self.enable_proportion_trick,
            self.enable_jiggle_bones,
            self.jiggle_cone_angle_deg,
            self.jiggle_stiffness,
            self.jiggle_damping,
            self.unlit_self_illum,
            self.enable_anime_lightwarp,
            self.enable_alpha_test_cutout,
            self.enable_outline,
            self.generate_first_person_arms,
            parts_key,
            fp_key,
            jiggle_key
        )
    }
}

impl Default for RetargetOptions {
    fn default() -> Self {
        Self {
            target_survivor: SurvivorId::Zoey,
            addon_title: String::new(),
            addon_author: "Manikin".to_owned(),
            addon_description: "Converted from VRChat avatar using Manikin.".to_owned(),
            model_namespace: String::new(),
            voice_preset_id: VoicePresetId::None,
            custom_voice_dir: None,
            embed_voice_in_vpk: true,
            part_modes: BTreeMap::new(),
            part_bodygroup_groups: BTreeMap::new(),
            part_bodygroup_options: BTreeMap::new(),
            bodygroup_include_blank_overrides: BTreeMap::new(),
            first_person_arm_part_overrides: BTreeMap::new(),
            phys_bone_chain_overrides: BTreeMap::new(),
            match_reference_height: true,
            uniform_median_survivor_height: false,
            height_scale: 1.0,
            ground_offset_inches: 0.0,
            arm_fold_angle_deg: 0.0,
            weapon_hand_offset: Vec3::ZERO,
            enable_proportion_trick: true,
            enable_jiggle_bones: true,
            jiggle_cone_angle_deg: 15.0,
            jiggle_stiffness: 85.0,
            jiggle_damping: 10.0,
            max_jiggle_bone_count: 72,
            skirt_thigh_blend: true,
            unlit_self_illum: false,
            enable_anime_lightwarp: true,
            enable_alpha_test_cutout: true,
            enable_outline: false,
            outline_width_inches: 0.08,
            generate_first_person_arms: true,
            generate_vgui_icons: true,
            max_texture_size: 1024,
            compress_textures: true,
            max_bone_count: 124,
            preferred_compiler: CompilerKind::Auto,
            custom_l4d2_root_path: None,
            custom_compiler_path: None,
            custom_nekomdl_path: None,
            custom_vgui_portrait_path: None,
            custom_vgui_portrait_bytes: None,
            custom_vgui_panel_portrait_path: None,
            custom_vgui_panel_portrait_bytes: None,
            custom_vgui_incap_portrait_path: None,
            custom_vgui_incap_portrait_bytes: None,
            portrait_settings: VguiPortraitSettings::default(),
            keep_working_directory: false,
            working_directory_override: None,
            skip_compile: false,
            voice_cache_dir_override: None,
            voice_pack_zip_override: None,
            verify_voice_pack_hash: true,
        }
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct ConversionReport {
    pub success: bool,
    pub output_vpk_path: String,
    pub working_directory: String,
    pub compiler_used: String,
    pub target_survivor: SurvivorId,
    pub original_bone_count: usize,
    pub final_bone_count: usize,
    pub collapsed_bone_count: usize,
    pub jiggle_bone_count: usize,
    pub exported_triangle_count: usize,
    pub exported_mesh_chunks: usize,
    pub exported_bodygroups: usize,
    pub exported_texture_count: usize,
    pub auto_arm_fold_applied_deg: f32,
    pub auto_ground_offset_inches: f32,
    pub auto_height_scale_applied: f32,
    pub generated_first_person_arms: bool,
    #[serde(default)]
    pub skipped_compile: bool,
    #[serde(default)]
    pub voice_preset_bundled: Option<VoicePresetId>,
    #[serde(default)]
    pub custom_voice_dir_bundled: Option<String>,
    #[serde(default)]
    pub bundled_voice_clip_count: usize,
    pub warnings: Vec<String>,
    pub errors: Vec<String>,
    pub compiler_log: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct BatchConversionReport {
    pub output_directory: String,
    pub base_file_name: String,
    pub working_directory: String,
    pub reports: Vec<ConversionReport>,
    pub warnings: Vec<String>,
    pub errors: Vec<String>,
}

impl BatchConversionReport {
    pub fn all_succeeded(&self) -> bool {
        !self.reports.is_empty() && self.reports.iter().all(|r| r.success)
    }

    pub fn succeeded_count(&self) -> usize {
        self.reports.iter().filter(|r| r.success).count()
    }
}

// --- Diagnostics & Environment Doctor models ---

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum DiagnosticSeverity {
    Info,
    Warning,
    Error,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DiagnosticItem {
    pub code: String,
    pub severity: DiagnosticSeverity,
    pub message: String,
    pub detail: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct AvatarDiagnosticsReport {
    pub items: Vec<DiagnosticItem>,
    pub total_triangles: usize,
    pub active_triangles: usize,
    pub total_bones: usize,
    pub mapped_humanoid_bones: usize,
    pub phys_bone_chain_count: usize,
    pub missing_texture_count: usize,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum EnvCheckStatus {
    Pass,
    Warn,
    Fail,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct EnvCheckItem {
    pub id: String,
    pub status: EnvCheckStatus,
    pub title: String,
    pub detail: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct EnvironmentDoctorReport {
    pub checks: Vec<EnvCheckItem>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AddonConflictItem {
    pub survivor: SurvivorId,
    pub addon_name: String,
    pub addon_path: String,
    pub conflicting_model_path: String,
    pub is_workshop: bool,
}

// --- SMD Skeleton & Survivor Template Catalog ---

#[derive(Debug, Clone)]
pub struct SmdBone {
    pub id: i32,
    pub name: String,
    pub parent_id: i32,
    pub local_position: Vec3,
    /// Source SMD Euler radians `(rx, ry, rz)`.
    pub local_rotation_euler: Vec3,
    pub local_matrix: Mat4,
    pub world_matrix: Mat4,
    pub is_jiggle_bone: bool,
    pub is_from_vrc_phys_bone: bool,
    pub is_front_hair_bone: bool,
    pub is_skirt_bone: bool,
    pub jiggle_length_inches: f32,
    pub has_phys_bone_spec: bool,
    pub phys_bone_stiffness: f32,
    pub phys_bone_damping: f32,
    pub phys_bone_angle_limit_deg: f32,
    pub phys_bone_yaw_limit_deg: f32,
    pub phys_bone_tip_mass: f32,
    pub has_asymmetric_pitch_constraint: bool,
    pub phys_bone_min_pitch_deg: f32,
    pub phys_bone_max_pitch_deg: f32,
    pub has_asymmetric_yaw_constraint: bool,
    pub phys_bone_min_yaw_deg: f32,
    pub phys_bone_max_yaw_deg: f32,
    pub phys_bone_pitch_bounce: f32,
    pub phys_bone_yaw_bounce: f32,
    pub phys_bone_pitch_friction: f32,
    pub phys_bone_yaw_friction: f32,
}

impl Default for SmdBone {
    fn default() -> Self {
        Self {
            id: 0,
            name: String::new(),
            parent_id: -1,
            local_position: Vec3::ZERO,
            local_rotation_euler: Vec3::ZERO,
            local_matrix: Mat4::IDENTITY,
            world_matrix: Mat4::IDENTITY,
            is_jiggle_bone: false,
            is_from_vrc_phys_bone: false,
            is_front_hair_bone: false,
            is_skirt_bone: false,
            jiggle_length_inches: 6.0,
            has_phys_bone_spec: false,
            phys_bone_stiffness: 80.0,
            phys_bone_damping: 10.0,
            phys_bone_angle_limit_deg: 18.0,
            phys_bone_yaw_limit_deg: 18.0,
            phys_bone_tip_mass: 10.0,
            has_asymmetric_pitch_constraint: false,
            phys_bone_min_pitch_deg: -18.0,
            phys_bone_max_pitch_deg: 18.0,
            has_asymmetric_yaw_constraint: false,
            phys_bone_min_yaw_deg: -18.0,
            phys_bone_max_yaw_deg: 18.0,
            phys_bone_pitch_bounce: 0.0,
            phys_bone_yaw_bounce: 0.0,
            phys_bone_pitch_friction: 0.0,
            phys_bone_yaw_friction: 0.0,
        }
    }
}

impl SmdBone {
    #[inline]
    pub fn world_position(&self) -> Vec3 {
        self.world_matrix.w_axis.truncate()
    }
}

pub struct SmdSkeletonParser;

impl SmdSkeletonParser {
    pub fn parse(smd_content: &str) -> Vec<SmdBone> {
        let mut bones: BTreeMap<i32, SmdBone> = BTreeMap::new();
        let mut section = 0u8; // 1 = nodes, 2 = skeleton
        let mut in_time0 = false;

        for raw in smd_content.lines() {
            let line = raw.trim();
            if line.is_empty() || line.starts_with("//") {
                continue;
            }
            if line.eq_ignore_ascii_case("nodes") {
                section = 1;
                continue;
            }
            if line.eq_ignore_ascii_case("skeleton") {
                section = 2;
                in_time0 = false;
                continue;
            }
            if line.eq_ignore_ascii_case("end") {
                section = 0;
                in_time0 = false;
                continue;
            }

            if section == 1 {
                if let (Some(q1), Some(q2)) = (line.find('"'), line.rfind('"')) {
                    if q1 > 0 && q2 > q1 {
                        if let (Ok(id), Ok(parent_id)) = (
                            line[..q1].trim().parse::<i32>(),
                            line[q2 + 1..].trim().parse::<i32>(),
                        ) {
                            bones.insert(
                                id,
                                SmdBone {
                                    id,
                                    name: line[q1 + 1..q2].to_owned(),
                                    parent_id,
                                    ..Default::default()
                                },
                            );
                        }
                    }
                }
            } else if section == 2 {
                if line.len() >= 4 && line[..4].eq_ignore_ascii_case("time") {
                    let mut parts = line.split_whitespace();
                    let _ = parts.next();
                    in_time0 = parts.next() == Some("0");
                    continue;
                }
                if !in_time0 {
                    continue;
                }
                let tok: Vec<&str> = line.split_whitespace().collect();
                if tok.len() >= 7 {
                    if let Ok(id) = tok[0].parse::<i32>() {
                        if let Some(b) = bones.get_mut(&id) {
                            if let (Ok(px), Ok(py), Ok(pz), Ok(rx), Ok(ry), Ok(rz)) = (
                                tok[1].parse::<f32>(),
                                tok[2].parse::<f32>(),
                                tok[3].parse::<f32>(),
                                tok[4].parse::<f32>(),
                                tok[5].parse::<f32>(),
                                tok[6].parse::<f32>(),
                            ) {
                                b.local_position = Vec3::new(px, py, pz);
                                b.local_rotation_euler = Vec3::new(rx, ry, rz);
                            }
                        }
                    }
                }
            }
        }

        let mut ordered: Vec<SmdBone> = bones.into_values().collect();
        Self::recompute_world_matrices(&mut ordered);
        ordered
    }

    pub fn recompute_world_matrices(bones: &mut [SmdBone]) {
        let mut world_by_id: HashMap<i32, Mat4> = HashMap::with_capacity(bones.len());
        for b in bones.iter_mut() {
            b.local_matrix = math::compose_local_matrix(b.local_position, b.local_rotation_euler);
            let world = if b.parent_id >= 0 {
                if let Some(&parent_world) = world_by_id.get(&b.parent_id) {
                    parent_world * b.local_matrix
                } else {
                    b.local_matrix
                }
            } else {
                b.local_matrix
            };
            b.world_matrix = world;
            world_by_id.insert(b.id, world);
        }
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct AttachmentTemplate {
    pub name: String,
    pub bone_name: String,
    pub local_offset: Vec3,
    pub rotate_angles: Vec3,
}

#[derive(Debug, Clone)]
pub struct SurvivorTemplateInfo {
    pub kind: SurvivorId,
    pub display_name: &'static str,
    pub codename: &'static str,
    pub anim_set: &'static str,
    pub model_path: &'static str,
    pub v_arms_model_path: &'static str,
    pub vgui_panel_name: &'static str,
    pub vgui_incap_name: &'static str,
    pub vgui_lobby_name: &'static str,
    pub vgui_select_name: &'static str,
    pub attachments: Vec<&'static str>,
}

impl AttachmentTemplate {
    pub fn parse_macro(macro_line: &str) -> Option<Self> {
        let q1 = macro_line.find('"')?;
        let q2 = macro_line[q1 + 1..].find('"')? + q1 + 1;
        let q3 = macro_line[q2 + 1..].find('"')? + q2 + 1;
        let q4 = macro_line[q3 + 1..].find('"')? + q3 + 1;

        let name = macro_line[q1 + 1..q2].to_owned();
        let bone_name = macro_line[q3 + 1..q4].to_owned();
        let tokens: Vec<&str> = macro_line[q4 + 1..].split_whitespace().collect();
        if tokens.len() < 7 || !tokens[3].eq_ignore_ascii_case("rotate") {
            return None;
        }
        let ox = tokens[0].parse::<f32>().ok()?;
        let oy = tokens[1].parse::<f32>().ok()?;
        let oz = tokens[2].parse::<f32>().ok()?;
        let rx = tokens[4].parse::<f32>().ok()?;
        let ry = tokens[5].parse::<f32>().ok()?;
        let rz = tokens[6].parse::<f32>().ok()?;

        Some(Self {
            name,
            bone_name,
            local_offset: Vec3::new(ox, oy, oz),
            rotate_angles: Vec3::new(rx, ry, rz),
        })
    }
}
