//! Cross-platform 3D viewport scene buffers, WGSL studio shaders, 3-pass material batching,
//! CPU skinning & VTA flex deformation, procedural `lightwarp_anime` LUT, and 72" L4D2
//! proportion cage / skeleton / attachment / `$JiggleBone` cone line builders.
//!
//! Kept 100% platform-independent so every uniform buffer layout, shader source, draw-sort
//! invariant, skinning pass, and debug overlay builder is unit-tested on macOS & Windows.

use std::collections::{BTreeMap, HashMap};
use std::f32::consts::TAU;
use std::path::{Path, PathBuf};
use std::sync::Arc;

use bytemuck::{Pod, Zeroable};
use glam::{Mat4, Vec3, Vec4};
use manikin_core::compiler::AvatarPreviewSession;
use manikin_core::exporters::{RetargetedMeshPart, RetargetedVertex};
use manikin_core::models::{
    AvatarScene, ConvertOptions, MaterialAlphaMode, MaterialCullMode, PartExportMode,
    PortraitCameraFramingPreset,
};
use manikin_core::source_engine::{
    AttachmentPreviewEvaluator, AvatarPreviewData, BoneMergeDiagnostics, BuiltinPoseLibrary,
    CompiledCharacterVpkLoader, CompiledMdlSequenceRouter, CompiledSequenceRouteError,
    CompiledSequenceRouteInfo, EvaluatedAttachmentItem, EvaluatedNamedAttachment,
    EvaluatedSkeletonPose, EvaluatedViewmodelPreview, FacialExpressionPreset, FacialFlexPreviewer,
    HolsteredAttachmentSlot, PreviewBone, PreviewEvaluationStage, PreviewMaterial, PreviewPoseKind,
    PreviewSubMesh, PreviewVertex, SourceAnimationCatalog, SourceEngineError,
    SourceJiggleBoneSimulator, SourcePoseEvaluator, SourceWeaponMesh, ViewmodelActionKind,
    ViewmodelCameraSpec, ViewmodelEvaluationResult, ViewmodelPreviewEvaluator, ViewmodelWeaponKind,
    WeaponCatalog, WeaponMaterialSlot, WeaponSource,
};
use serde::{Deserialize, Serialize};

use crate::state::preview::{OrthogonalPreviewState, ViewPersona};
use super::camera::{CameraPreset, OrbitCamera};

/// WGSL anime mesh shader with `$basetexture`, `$lightwarptexture`, `$bumpmap`,
/// procedural/per-material 2x anime lightwarp, single-pass `$color2`/highlight roll-off parity,
/// indoor/outdoor lighting presets, and screen-space derivative normal mapping.
pub const MESH_SHADER_WGSL: &str = include_str!("mesh.wgsl");

/// WGSL unlit line shader for 72" cage, grid, skeleton, `$Attachment` axes, and `$JiggleBone` cones.
pub const LINE_SHADER_WGSL: &str = include_str!("line.wgsl");

/// Fullscreen triangle WGSL shader rendering Manikin's color-pure neutral studio backdrop (`#161718` -> `#141516`).
pub const SKY_GRADIENT_SHADER_WGSL: &str = include_str!("sky.wgsl");

/// Color-pure neutral dark studio viewport sky top color (`#161718`).
pub const STUDIO_SKY_TOP_COLOR: [f32; 4] = [0x16 as f32 / 255.0, 0x17 as f32 / 255.0, 0x18 as f32 / 255.0, 1.0];
/// Color-pure neutral dark studio viewport sky bottom color (`#141516`).
pub const STUDIO_SKY_BOTTOM_COLOR: [f32; 4] = [0x14 as f32 / 255.0, 0x15 as f32 / 255.0, 0x16 as f32 / 255.0, 1.0];
/// Color-pure neutral dark studio clear color (`#141516`, `RGB 20, 21, 22`).
pub const VIEWPORT_CLEAR_COLOR: [f32; 4] = [0x14 as f32 / 255.0, 0x15 as f32 / 255.0, 0x16 as f32 / 255.0, 1.0];
/// Transparent clear color for 512x512 VGUI portrait capture.
pub const PORTRAIT_CLEAR_COLOR: [f32; 4] = [0.0, 0.0, 0.0, 0.0];

/// Interleaved GPU mesh vertex matching `POSITION (12B) + NORMAL (12B) + TEXCOORD0 (8B) = 32B`.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Default, Pod, Zeroable)]
pub struct GpuMeshVertex {
    pub position: [f32; 3],
    pub normal: [f32; 3],
    pub uv: [f32; 2],
}

impl From<PreviewVertex> for GpuMeshVertex {
    #[inline]
    fn from(v: PreviewVertex) -> Self {
        Self {
            position: v.position.to_array(),
            normal: v.normal.to_array(),
            uv: v.uv.to_array(),
        }
    }
}

impl From<&PreviewVertex> for GpuMeshVertex {
    #[inline]
    fn from(v: &PreviewVertex) -> Self {
        Self::from(*v)
    }
}

/// 16-byte aligned uniform buffer for `MESH_SHADER_WGSL` (`224` bytes = `14 * 16`).
#[repr(C, align(16))]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct MeshConstantBuffer {
    pub world_view_proj: [[f32; 4]; 4],
    pub world: [[f32; 4]; 4],
    pub camera_pos: [f32; 4],
    pub base_color: [f32; 4],
    pub params: [f32; 4],
    pub light_params: [f32; 4],
    pub material_flags: [f32; 4],
    pub extra_flags: [f32; 4],
}

impl Default for MeshConstantBuffer {
    fn default() -> Self {
        Self {
            world_view_proj: Mat4::IDENTITY.to_cols_array_2d(),
            world: Mat4::IDENTITY.to_cols_array_2d(),
            camera_pos: [0.0, 0.0, 0.0, 1.0],
            base_color: [1.0, 1.0, 1.0, 1.0],
            params: [0.0; 4],
            light_params: [0.0, 0.0, 0.0, 0.5],
            material_flags: [0.0; 4],
            extra_flags: [0.0; 4],
        }
    }
}

/// 16-byte aligned uniform buffer for `LINE_SHADER_WGSL` (`64` bytes = `4 * 16`).
#[repr(C, align(16))]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct LineConstantBuffer {
    pub world_view_proj: [[f32; 4]; 4],
}

impl Default for LineConstantBuffer {
    fn default() -> Self {
        Self {
            world_view_proj: Mat4::IDENTITY.to_cols_array_2d(),
        }
    }
}

/// 16-byte aligned uniform buffer for `SKY_GRADIENT_SHADER_WGSL` (`32` bytes = `2 * 16`).
#[repr(C, align(16))]
#[derive(Debug, Clone, Copy, PartialEq, Pod, Zeroable)]
pub struct SkyConstantBuffer {
    pub top_color: [f32; 4],
    pub bottom_color: [f32; 4],
}

impl Default for SkyConstantBuffer {
    fn default() -> Self {
        Self {
            top_color: STUDIO_SKY_TOP_COLOR,
            bottom_color: STUDIO_SKY_BOTTOM_COLOR,
        }
    }
}

/// Interleaved GPU line vertex matching `POSITION (12B) + COLOR0 (16B) = 28B`.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Default, Pod, Zeroable)]
pub struct LineVertex {
    pub position: [f32; 3],
    pub color: [f32; 4],
}

impl LineVertex {
    #[inline]
    pub fn new(pos: Vec3, color: Vec4) -> Self {
        Self {
            position: pos.to_array(),
            color: color.to_array(),
        }
    }
}

// Compile-time D3D11 constant buffer & vertex size/alignment assertions.
const _: () = {
    assert!(std::mem::size_of::<GpuMeshVertex>() == 32);
    assert!(std::mem::size_of::<LineVertex>() == 28);
    assert!(std::mem::size_of::<MeshConstantBuffer>() == 224);
    assert!(std::mem::size_of::<MeshConstantBuffer>() % 16 == 0);
    assert!(std::mem::align_of::<MeshConstantBuffer>() >= 16);
    assert!(std::mem::size_of::<LineConstantBuffer>() == 64);
    assert!(std::mem::size_of::<LineConstantBuffer>() % 16 == 0);
    assert!(std::mem::size_of::<SkyConstantBuffer>() == 32);
    assert!(std::mem::size_of::<SkyConstantBuffer>() % 16 == 0);
};

/// Studio lighting preset matching `PreviewLightingMode` in C#.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
pub enum PreviewLightingMode {
    #[default]
    StudioIndoor,
    OutdoorSunlight,
}

/// Source Engine 3-pass render bucket ordering (`Opaque -> AlphaTest -> Translucent`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
#[repr(u8)]
pub enum MaterialRenderPass {
    Opaque = 0,
    AlphaTest = 1,
    Translucent = 2,
}

/// Normalized material classification derived from [`PreviewMaterial`] (1:1 with `UploadMaterials`).
#[derive(Debug, Clone, PartialEq)]
pub struct ResolvedMaterialFlags {
    pub name: String,
    pub base_color: Vec4,
    pub alpha_test: bool,
    pub alpha_mode: MaterialAlphaMode,
    pub alpha_cutoff: f32,
    pub render_queue: i32,
    pub cull_mode: MaterialCullMode,
    pub is_translucent: bool,
    pub is_additive: bool,
    pub is_self_illum: bool,
    pub has_explicit_unity_material: bool,
    pub is_compiled_vmt: bool,
    pub is_outline: bool,
}

impl ResolvedMaterialFlags {
    /// Returns the effective 3-pass render bucket for this material given the global alpha-test toggle.
    #[inline]
    pub fn render_pass(&self, enable_alpha_test_cutout: bool) -> MaterialRenderPass {
        if self.is_translucent || self.is_additive {
            MaterialRenderPass::Translucent
        } else if (self.is_compiled_vmt && self.alpha_test)
            || (enable_alpha_test_cutout && self.alpha_test)
        {
            MaterialRenderPass::AlphaTest
        } else {
            MaterialRenderPass::Opaque
        }
    }

    /// Returns the effective cull mode (matching `ManikinConverter` VMT emission 1:1).
    #[inline]
    pub fn effective_cull_mode(&self) -> MaterialCullMode {
        match self.cull_mode {
            MaterialCullMode::Back => MaterialCullMode::Back,
            MaterialCullMode::Front => MaterialCullMode::Front,
            MaterialCullMode::Off => {
                if self.is_outline {
                    MaterialCullMode::Back
                } else {
                    MaterialCullMode::Off
                }
            }
        }
    }
}

/// Classifies a [`PreviewMaterial`] into normalized GPU shading & pass flags, 1:1 with
/// `Viewport3DRenderer.UploadMaterials`.
pub fn classify_preview_material(
    mat: &PreviewMaterial,
    rgba_for_cutout_probe: Option<&[u8]>,
) -> ResolvedMaterialFlags {
    let mut base_color = mat.base_color;
    if mat.has_explicit_unity_material && mat.alpha_mode == MaterialAlphaMode::Opaque {
        base_color.w = 1.0;
    } else if base_color.w <= 0.005 {
        let fallback_a = if mat.has_explicit_unity_material {
            if mat.alpha_mode == MaterialAlphaMode::Translucent {
                0.0
            } else {
                0.08
            }
        } else {
            1.0
        };
        base_color.w = fallback_a;
    }

    let vmt = mat.source_vmt.as_ref();
    let is_translucent = match vmt {
        Some(v) => v.translucent,
        None => {
            !(mat.has_explicit_unity_material && mat.alpha_mode == MaterialAlphaMode::Opaque)
                && (mat.alpha_mode == MaterialAlphaMode::Translucent
                    || base_color.w < 0.98
                    || (!mat.has_explicit_unity_material && mat.render_queue >= 2600))
        }
    };

    let mut alpha_test = match vmt {
        Some(v) => !is_translucent && v.alpha_test,
        None => !is_translucent && (mat.alpha_mode == MaterialAlphaMode::Cutout || mat.force_alpha_test),
    };

    if !is_translucent && !alpha_test && !mat.has_explicit_unity_material && vmt.is_none() {
        if let Some(rgba) = rgba_for_cutout_probe {
            alpha_test = detect_alpha_cutout(rgba);
        }
    }

    let alpha_cutoff = if let Some(v) = vmt.filter(|v| v.alpha_test) {
        let raw = if v.alpha_test_reference <= 0.0005 {
            0.5
        } else {
            v.alpha_test_reference
        };
        raw.clamp(0.005, 0.98)
    } else if mat.alpha_cutoff <= 0.0005 {
        0.5
    } else {
        mat.alpha_cutoff.clamp(0.005, 0.98)
    };

    let cull_mode = match vmt {
        Some(v) => {
            if v.no_cull {
                MaterialCullMode::Off
            } else {
                MaterialCullMode::Back
            }
        }
        None => mat.cull_mode,
    };

    let is_additive = mat.is_additive || vmt.is_some_and(|v| v.additive);
    let is_self_illum = mat.is_self_illum
        || vmt.is_some_and(|v| v.self_illum || v.shader.eq_ignore_ascii_case("UnlitGeneric"));
    let is_compiled_vmt = mat.is_compiled_vmt || vmt.is_some();
    let is_outline = mat.name.to_ascii_lowercase().contains("outline");

    ResolvedMaterialFlags {
        name: mat.name.clone(),
        base_color,
        alpha_test,
        alpha_mode: mat.alpha_mode,
        alpha_cutoff,
        render_queue: mat.render_queue,
        cull_mode,
        is_translucent,
        is_additive,
        is_self_illum,
        has_explicit_unity_material: mat.has_explicit_unity_material,
        is_compiled_vmt,
        is_outline,
    }
}

/// Samples up to ~8,192 pixels of an `RGBA8888` texture to detect cutout transparency.
pub fn detect_alpha_cutout(rgba: &[u8]) -> bool {
    let total = rgba.len() / 4;
    if total == 0 {
        return false;
    }
    let step = (total / 8192).max(1);
    let mut transparent = 0usize;
    let mut sampled = 0usize;
    let mut i = 0usize;
    while i < total {
        sampled += 1;
        if rgba[i * 4 + 3] < 180 {
            transparent += 1;
        }
        i += step;
    }
    transparent > (sampled / 250).max(2)
}

/// Generates a procedural 1D `lightwarp_anime` `RGBA8888` LUT (`width × 1`, e.g. `256 × 1`)
/// matching `VtfWriter::create_anime_lightwarp_vtf()` and `SampleAnimeLightwarp2x` 1:1:
/// `t <= 0.18 -> RGB(58, 56, 60)`, cubic smoothstep to `RGB(66, 65, 64)` at `t = 1.0`.
pub fn generate_anime_lightwarp_lut_rgba(width: usize) -> Vec<u8> {
    let w = width.max(2);
    let mut out = vec![0u8; w * 4];
    for x in 0..w {
        let t = (x as f32) / ((w - 1) as f32);
        let s = if t > 0.18 {
            let u = ((t - 0.18) / (1.0 - 0.18)).clamp(0.0, 1.0);
            u * u * (3.0 - 2.0 * u)
        } else {
            0.0
        };
        let r = (58.0 + (66.0 - 58.0) * s).round().clamp(0.0, 255.0) as u8;
        let g = (56.0 + (65.0 - 56.0) * s).round().clamp(0.0, 255.0) as u8;
        let b = (60.0 + (64.0 - 60.0) * s).round().clamp(0.0, 255.0) as u8;
        out[x * 4] = r;
        out[x * 4 + 1] = g;
        out[x * 4 + 2] = b;
        out[x * 4 + 3] = 255;
    }
    out
}

/// One sorted draw call emitted by [`build_sorted_draw_list`].
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct DrawCallItem {
    pub pass: MaterialRenderPass,
    pub part_index: usize,
    pub submesh_index: usize,
    pub material_index: i32,
    pub start_vertex: usize,
    pub vertex_count: usize,
    pub render_queue: i32,
    pub view_depth: f32,
    pub is_additive: bool,
}

/// Computes sampled centroids for each submesh (used for back-to-front translucent sorting).
pub fn compute_submesh_centroids(vertices: &[PreviewVertex], sub_meshes: &[PreviewSubMesh]) -> Vec<Vec3> {
    let mut out = Vec::with_capacity(sub_meshes.len());
    for sm in sub_meshes {
        let start = sm.start_vertex.min(vertices.len());
        let end = start.saturating_add(sm.vertex_count).min(vertices.len());
        let count = end - start;
        if count == 0 {
            out.push(Vec3::ZERO);
            continue;
        }
        let step = (count / 512).max(1);
        let mut sum = Vec3::ZERO;
        let mut sampled = 0usize;
        let mut i = start;
        while i < end {
            sum += vertices[i].position;
            sampled += 1;
            i += step;
        }
        out.push(if sampled > 0 {
            sum / sampled as f32
        } else {
            Vec3::ZERO
        });
    }
    out
}

/// Builds a strictly ordered 3-pass draw list:
/// 1. Pass 0: `Opaque` (stable part/submesh order)
/// 2. Pass 1: `AlphaTest` (`$alphatest`, stable part/submesh order)
/// 3. Pass 2: `Translucent` / `$additive` (sorted by `render_queue` ASC, then `view_depth` DESC
///    back-to-front, then `part_index` ASC, `submesh_index` ASC).
///
/// Mirrors `Viewport3DRenderer.DrawMeshPass` 1:1 and respects `part_modes` (`Hidden` skipped)
/// and `show_outline` (inverted-hull outline materials skipped when disabled).
pub fn build_sorted_draw_list(
    parts: &[(PartExportMode, &str, &[PreviewSubMesh], &[Vec3])],
    part_mode_overrides: &BTreeMap<String, PartExportMode>,
    materials: &HashMap<i32, ResolvedMaterialFlags>,
    enable_alpha_test_cutout: bool,
    show_outline: bool,
    view_proj: Mat4,
    camera_pos: Vec3,
    ignore_part_visibility: bool,
) -> Vec<DrawCallItem> {
    let mut opaque = Vec::new();
    let mut alpha_test = Vec::new();
    let mut translucent = Vec::new();

    for (p_idx, &(default_mode, name, sub_meshes, centroids)) in parts.iter().enumerate() {
        if !ignore_part_visibility {
            let mode = part_mode_overrides
                .get(name)
                .copied()
                .unwrap_or(default_mode);
            if mode == PartExportMode::Hidden {
                continue;
            }
        }

        for (s_idx, sm) in sub_meshes.iter().enumerate() {
            if sm.vertex_count == 0 {
                continue;
            }
            let mat = materials.get(&sm.material_index);
            if !show_outline {
                if let Some(m) = mat {
                    if m.is_outline || m.cull_mode == MaterialCullMode::Front {
                        continue;
                    }
                }
            }

            let pass = mat
                .map(|m| m.render_pass(enable_alpha_test_cutout))
                .unwrap_or(MaterialRenderPass::Opaque);
            let rq = mat
                .map(|m| if m.render_queue >= 0 { m.render_queue } else { 3000 })
                .unwrap_or(2000);
            let is_additive = mat.is_some_and(|m| m.is_additive);

            let view_depth = if pass == MaterialRenderPass::Translucent {
                let centroid = centroids.get(s_idx).copied().unwrap_or(Vec3::ZERO);
                let clip = view_proj * centroid.extend(1.0);
                if clip.w > 1e-4 {
                    clip.w
                } else {
                    centroid.distance(camera_pos)
                }
            } else {
                0.0
            };

            let item = DrawCallItem {
                pass,
                part_index: p_idx,
                submesh_index: s_idx,
                material_index: sm.material_index,
                start_vertex: sm.start_vertex,
                vertex_count: sm.vertex_count,
                render_queue: rq,
                view_depth,
                is_additive,
            };

            match pass {
                MaterialRenderPass::Opaque => opaque.push(item),
                MaterialRenderPass::AlphaTest => alpha_test.push(item),
                MaterialRenderPass::Translucent => translucent.push(item),
            }
        }
    }

    // Sort translucent draws: RenderQueue ASC, then view_depth DESC (back-to-front), then stable index.
    translucent.sort_by(|a, b| {
        a.render_queue
            .cmp(&b.render_queue)
            .then_with(|| b.view_depth.total_cmp(&a.view_depth))
            .then_with(|| a.part_index.cmp(&b.part_index))
            .then_with(|| a.submesh_index.cmp(&b.submesh_index))
    });

    let mut all = Vec::with_capacity(opaque.len() + alpha_test.len() + translucent.len());
    all.extend(opaque);
    all.extend(alpha_test);
    all.extend(translucent);
    all
}

/// Applies optional VTA facial flex deformation (preset or custom per-channel sliders) and
/// optional skeletal skinning (LBS for compiled true-MDL previews, DQS for pre-compile previews)
/// to a [`RetargetedMeshPart`].
pub fn build_deformed_and_skinned_vertices(
    rp: &RetargetedMeshPart,
    evaluated: Option<&EvaluatedSkeletonPose>,
    expression: FacialExpressionPreset,
    expression_weight: f32,
    custom_flex_weights: Option<&HashMap<String, f32>>,
    use_linear_blend_skinning: bool,
) -> Vec<PreviewVertex> {
    let flex = if !rp.flex_channels.is_empty() {
        if let Some(custom) = custom_flex_weights.filter(|m| !m.is_empty()) {
            Some(FacialFlexPreviewer::evaluate_custom(rp, custom))
        } else if expression != FacialExpressionPreset::None && expression_weight.abs() > 1e-5 {
            Some(FacialFlexPreviewer::evaluate(rp, expression, expression_weight))
        } else {
            None
        }
    } else {
        None
    };

    let has_skin = evaluated.is_some_and(|pose| {
        if use_linear_blend_skinning {
            !pose.bone_skin_matrices.is_empty()
        } else {
            !pose.bone_skin_dual_quaternions.is_empty()
        }
    });

    let mut verts = Vec::with_capacity(rp.vertices.len());
    for (i, rv) in rp.vertices.iter().enumerate() {
        let (base_pos, base_nrm) = match flex.as_ref() {
            Some(f) if i < f.positions.len() && i < f.normals.len() => (f.positions[i], f.normals[i]),
            _ => (rv.position, rv.normal),
        };

        if let (true, Some(pose)) = (has_skin, evaluated) {
            let (pos, nrm) = if flex.is_some() {
                let tmp = RetargetedVertex {
                    position: base_pos,
                    normal: base_nrm,
                    ..*rv
                };
                SourcePoseEvaluator::skin_vertex_with_pose(&tmp, pose, use_linear_blend_skinning)
            } else {
                SourcePoseEvaluator::skin_vertex_with_pose(rv, pose, use_linear_blend_skinning)
            };
            verts.push(PreviewVertex {
                position: pos,
                normal: nrm,
                uv: rv.uv,
            });
        } else {
            verts.push(PreviewVertex {
                position: base_pos,
                normal: base_nrm,
                uv: rv.uv,
            });
        }
    }
    verts
}

/// Skins 1st-person `v_arms` vertices using Source Engine native 3-weight LBS (fallback DQS).
pub fn skin_viewmodel_arms_vertices(
    vm_retargeted: &RetargetedMeshPart,
    vm_eval: &EvaluatedViewmodelPreview,
) -> Vec<PreviewVertex> {
    let use_lbs = !vm_eval.arms_bone_skin_matrices.is_empty();
    let has_dqs = !vm_eval.arms_bone_skin_dual_quaternions.is_empty();
    let mut verts = Vec::with_capacity(vm_retargeted.vertices.len());
    for rv in &vm_retargeted.vertices {
        let (pos, nrm) = if use_lbs {
            SourcePoseEvaluator::skin_vertex_lbs(rv, &vm_eval.arms_bone_skin_matrices)
        } else if has_dqs {
            SourcePoseEvaluator::skin_vertex_dqs(rv, &vm_eval.arms_bone_skin_dual_quaternions)
        } else {
            (rv.position, rv.normal)
        };
        verts.push(PreviewVertex {
            position: pos,
            normal: nrm,
            uv: rv.uv,
        });
    }
    verts
}

/// Parameters for offscreen 3D Portrait Studio photography (1:1 with `Portrait3DCaptureRequest`).
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct Portrait3DCaptureRequest {
    pub framing_preset: PortraitCameraFramingPreset,
    pub include_current_pose_and_expression: bool,
    pub yaw_offset_deg: f32,
    pub pitch_offset_deg: f32,
    pub extra_zoom: f32,
}

impl Default for Portrait3DCaptureRequest {
    fn default() -> Self {
        Self {
            framing_preset: PortraitCameraFramingPreset::StandardBust,
            include_current_pose_and_expression: false,
            yaw_offset_deg: 0.0,
            pitch_offset_deg: 0.0,
            extra_zoom: 1.0,
        }
    }
}

/// Complete rendering state consumed by [`crate::wgpu_viewport::renderer::Viewport3DRenderer`] and
/// cross-platform overlay builders. Designed so Stage 4B `WorkbenchState` can populate or wrap it
/// cleanly with zero circular dependencies.
#[derive(Debug, Clone)]
pub struct ViewportRenderState {
    pub preview_data: Option<AvatarPreviewData>,
    pub empty_reference_bones: Vec<PreviewBone>,
    pub is_compiled_vpk_direct_mode: bool,

    // Revision counters (incremented by state owners to trigger incremental GPU sync)
    pub material_revision: u64,
    pub geometry_revision: u64,
    pub part_geometry_revision: u64,
    pub pose_revision: u64,
    pub visibility_revision: u64,

    // Camera & lighting
    pub camera: OrbitCamera,
    pub active_preset: CameraPreset,
    pub active_lighting: PreviewLightingMode,
    pub use_studio_sky_gradient: bool,

    // Material & display toggles
    pub enable_anime_lightwarp: bool,
    pub enable_alpha_test_cutout: bool,
    pub unlit_self_illum: bool,
    pub generate_first_person_arms: bool,
    pub enable_jiggle_bones: bool,
    pub jiggle_cone_angle_deg: f32,
    pub show_debug_overlays: bool,
    pub show_floor_grid: bool,
    pub show_proportion_cage: bool,
    pub show_skeleton_overlay: bool,
    pub show_attachment_axes: bool,
    pub show_jiggle_cones: bool,
    pub show_holstered_attachments: bool,
    pub show_outline: bool,
    pub wireframe_overlay: bool,

    // Part / $bodygroup visibility overrides
    pub part_modes: BTreeMap<String, PartExportMode>,

    // Live evaluated 3P pose, VTA facial flex, weapons & attachments
    pub evaluation_stage: PreviewEvaluationStage,
    pub viewmodel_fov_deg: f32,
    pub active_evaluated_pose: Option<EvaluatedSkeletonPose>,
    pub active_expression: FacialExpressionPreset,
    pub expression_weight: f32,
    pub custom_flex_weights: HashMap<String, f32>,
    pub active_weapon_mesh: Option<SourceWeaponMesh>,
    pub active_weapon_sub_meshes: Vec<PreviewSubMesh>,
    pub active_weapon_material_slots: Vec<WeaponMaterialSlot>,
    pub active_weapon_tint: Vec4,
    pub active_holstered_attachments: Vec<EvaluatedAttachmentItem>,
    pub active_named_attachments: Vec<EvaluatedNamedAttachment>,

    // Live evaluated 1P viewmodel preview & diagnostics
    pub active_viewmodel_preview: Option<EvaluatedViewmodelPreview>,
    pub active_bonemerge_diagnostics: Option<BoneMergeDiagnostics>,
    pub last_sequence_route_error: Option<CompiledSequenceRouteError>,
    pub last_sequence_route_info: Option<CompiledSequenceRouteInfo>,
    /// Set to `true` when 1P evaluation could not load authentic local L4D2 `pak01_dir.vpk` assets.
    pub viewmodel_missing_local_l4d2: bool,
}

impl Default for ViewportRenderState {
    fn default() -> Self {
        Self {
            preview_data: None,
            empty_reference_bones: Vec::new(),
            is_compiled_vpk_direct_mode: false,
            material_revision: 0,
            geometry_revision: 0,
            part_geometry_revision: 0,
            pose_revision: 0,
            visibility_revision: 0,
            camera: OrbitCamera::default(),
            active_preset: CameraPreset::FullBody,
            active_lighting: PreviewLightingMode::StudioIndoor,
            use_studio_sky_gradient: true,
            enable_anime_lightwarp: true,
            enable_alpha_test_cutout: true,
            unlit_self_illum: false,
            generate_first_person_arms: true,
            enable_jiggle_bones: true,
            jiggle_cone_angle_deg: 18.0,
            show_debug_overlays: true,
            show_floor_grid: true,
            show_proportion_cage: true,
            show_skeleton_overlay: true,
            show_attachment_axes: true,
            show_jiggle_cones: true,
            show_holstered_attachments: false,
            show_outline: true,
            wireframe_overlay: false,
            part_modes: BTreeMap::new(),
            evaluation_stage: PreviewEvaluationStage::UncompiledStage,
            viewmodel_fov_deg: ViewmodelCameraSpec::DEFAULT_L4D2.vertical_fov_degrees,
            active_evaluated_pose: None,
            active_expression: FacialExpressionPreset::None,
            expression_weight: 1.0,
            custom_flex_weights: HashMap::new(),
            active_weapon_mesh: None,
            active_weapon_sub_meshes: Vec::new(),
            active_weapon_material_slots: Vec::new(),
            active_weapon_tint: Vec4::new(0.32, 0.35, 0.40, 1.0),
            active_holstered_attachments: Vec::new(),
            active_named_attachments: Vec::new(),
            active_viewmodel_preview: None,
            active_bonemerge_diagnostics: None,
            last_sequence_route_error: None,
            last_sequence_route_info: None,
            viewmodel_missing_local_l4d2: false,
        }
    }
}

impl ViewportRenderState {
    /// Returns `true` when a preview model is loaded.
    #[inline]
    pub fn has_model(&self) -> bool {
        self.preview_data.is_some()
    }

    /// Single source of truth for whether the viewport is currently in 1st-person (`51°` FOV)
    /// weapon inspection mode.
    #[inline]
    pub fn is_first_person_camera(&self) -> bool {
        self.active_preset == CameraPreset::FirstPersonArms
    }

    /// Synchronizes rendering flags from [`ConvertOptions`].
    pub fn apply_convert_options(&mut self, options: &ConvertOptions) {
        self.enable_anime_lightwarp = options.enable_anime_lightwarp;
        self.enable_alpha_test_cutout = options.enable_alpha_test_cutout;
        self.unlit_self_illum = options.unlit_self_illum;
        self.generate_first_person_arms = options.generate_first_person_arms;
        self.enable_jiggle_bones = options.enable_jiggle_bones;
        self.jiggle_cone_angle_deg = options.jiggle_cone_angle_deg;
        self.show_outline = options.enable_outline;
        self.part_modes = options.part_modes.clone();
        self.visibility_revision = self.visibility_revision.wrapping_add(1);
    }

    /// Installs a new [`AvatarPreviewData`] and bumps material/geometry revisions.
    pub fn set_preview_data(&mut self, data: AvatarPreviewData, compiled_direct: bool) {
        self.camera.frame_full_body(data.bounds_min, data.bounds_max);
        self.is_compiled_vpk_direct_mode = compiled_direct;
        self.evaluation_stage = if data.is_compiled_mdl_preview || compiled_direct {
            PreviewEvaluationStage::CompiledMdlStage
        } else {
            PreviewEvaluationStage::UncompiledStage
        };
        self.last_sequence_route_error = None;
        self.last_sequence_route_info = None;
        self.active_bonemerge_diagnostics = None;
        self.preview_data = Some(data);
        self.material_revision = self.material_revision.wrapping_add(1);
        self.geometry_revision = self.geometry_revision.wrapping_add(1);
        self.part_geometry_revision = self.part_geometry_revision.wrapping_add(1);
        self.pose_revision = self.pose_revision.wrapping_add(1);
    }

    /// Toggles a `$bodygroup` submodel index inside a compiled or retargeted preview.
    pub fn set_bodygroup_selection(&mut self, body_part_name: &str, active_sub_model_index: i32) {
        let Some(ref preview) = self.preview_data else {
            return;
        };
        for part in &preview.parts {
            if part.body_part_name.eq_ignore_ascii_case(body_part_name) {
                let mode = if part.sub_model_index == active_sub_model_index {
                    PartExportMode::AlwaysVisible
                } else {
                    PartExportMode::Hidden
                };
                self.part_modes.insert(part.name.clone(), mode);
            }
        }
        self.visibility_revision = self.visibility_revision.wrapping_add(1);
    }

    /// Finds a bone's current world-space position (checking the live evaluated pose first, then
    /// bind-pose `preview_data.bones`).
    pub fn find_bone_world_position(&self, bone_name: &str) -> Option<Vec3> {
        if let Some(ref pose) = self.active_evaluated_pose {
            if let Some(m) = pose.get_bone_world(bone_name) {
                return Some(m.w_axis.truncate());
            }
        }
        let preview = self.preview_data.as_ref()?;
        for b in &preview.bones {
            if b.name.eq_ignore_ascii_case(bone_name) {
                return Some(b.world_position);
            }
        }
        None
    }
}

/// High-level live viewport scene session combining:
/// - Raw [`AvatarScene`] retarget preview (`AvatarPreviewSession`) OR compiled VPK/MDL loading
///   (`CompiledCharacterVpkLoader`),
/// - Real-time `SourcePoseEvaluator` + `SourceJiggleBoneSimulator` (`-386.09 in/s²`),
/// - `FacialFlexPreviewer` VTA expression presets & per-channel sliders,
/// - 5-weapon 1P `ViewmodelPreviewEvaluator` (`51°` FOV), and
/// - 3P `AttachmentPreviewEvaluator`.
pub struct ViewportSceneSession {
    pub state: ViewportRenderState,
    raw_session: Option<AvatarPreviewSession>,
    compiled_router: Option<CompiledMdlSequenceRouter>,
    compiled_asset_root: Option<PathBuf>,
    jiggle_sim: SourceJiggleBoneSimulator,
    pose_dirty: bool,
    pub pose_kind: PreviewPoseKind,
    pub pose_time_seconds: f32,
    pub vm_weapon: ViewmodelWeaponKind,
    pub vm_action: ViewmodelActionKind,
    pub vm_time_seconds: f32,
}

impl Default for ViewportSceneSession {
    fn default() -> Self {
        Self::new()
    }
}

impl ViewportSceneSession {
    pub fn new() -> Self {
        Self {
            state: ViewportRenderState::default(),
            raw_session: None,
            compiled_router: None,
            compiled_asset_root: None,
            jiggle_sim: SourceJiggleBoneSimulator::new(),
            pose_dirty: true,
            pose_kind: PreviewPoseKind::BindPose,
            pose_time_seconds: 0.0,
            vm_weapon: ViewmodelWeaponKind::Rifle,
            vm_action: ViewmodelActionKind::Idle,
            vm_time_seconds: 0.0,
        }
    }

    /// Returns the active [`CompiledMdlSequenceRouter`] when in [`PreviewEvaluationStage::CompiledMdlStage`].
    #[inline]
    pub fn compiled_router(&self) -> Option<&CompiledMdlSequenceRouter> {
        self.compiled_router.as_ref()
    }

    /// Explicitly installs a [`CompiledMdlSequenceRouter`] (useful for custom resolvers & tests).
    pub fn set_compiled_router(&mut self, router: Option<CompiledMdlSequenceRouter>) {
        self.compiled_router = router;
        self.pose_dirty = true;
    }

    /// Returns `true` when the viewport is in 1st-person (`51°` FOV) weapon mode.
    #[inline]
    pub fn is_first_person(&self) -> bool {
        self.state.is_first_person_camera()
    }

    /// Returns `true` when a pending state mutation requires an immediate `evaluate_frame` even
    /// while playback is paused (`animation_playing == false`).
    #[inline]
    pub fn is_pose_dirty(&self) -> bool {
        self.pose_dirty
    }

    /// Marks the viewport pose / viewmodel state dirty so the next `tick` evaluates immediately.
    #[inline]
    pub fn mark_pose_dirty(&mut self) {
        self.pose_dirty = true;
    }

    /// Switches the active camera preset using `active_preset` as the single source of truth,
    /// cleaning up 1P viewmodel state when returning to 3P and marking the pose dirty.
    pub fn set_camera_preset(&mut self, preset: CameraPreset) {
        self.state.active_preset = preset;
        if preset != CameraPreset::FirstPersonArms {
            self.state
                .camera
                .apply_preset(preset, self.state.preview_data.as_ref());
            self.state.active_viewmodel_preview = None;
            self.state.viewmodel_missing_local_l4d2 = false;
        }
        self.pose_dirty = true;
    }

    /// Switches between 3P orbit (`FullBody`) and 1P `51°` weapon (`FirstPersonArms`) modes.
    pub fn set_first_person_mode(&mut self, enabled: bool) {
        if enabled {
            self.set_camera_preset(CameraPreset::FirstPersonArms);
        } else {
            self.set_camera_preset(CameraPreset::FullBody);
        }
    }

    /// Switches the active 3P built-in pose, resets pose time, and marks the frame dirty.
    pub fn set_pose_kind(&mut self, pose: PreviewPoseKind) {
        self.pose_kind = pose;
        self.pose_time_seconds = 0.0;
        self.pose_dirty = true;
    }

    /// Scrubs the 3P pose timeline to `time_seconds` and marks the frame dirty.
    pub fn set_pose_time(&mut self, time_seconds: f32) {
        self.pose_time_seconds = if time_seconds.is_finite() {
            time_seconds.max(0.0)
        } else {
            0.0
        };
        self.pose_dirty = true;
    }

    /// Switches the active 1P viewmodel weapon, resets 1P action time, and marks the frame dirty.
    pub fn set_viewmodel_weapon(&mut self, weapon: ViewmodelWeaponKind) {
        self.vm_weapon = weapon;
        self.vm_time_seconds = 0.0;
        self.pose_dirty = true;
    }

    /// Switches the active 1P viewmodel action, resets 1P action time, and marks the frame dirty.
    pub fn set_viewmodel_action(&mut self, action: ViewmodelActionKind) {
        self.vm_action = action;
        self.vm_time_seconds = 0.0;
        self.pose_dirty = true;
    }

    /// Scrubs the 1P viewmodel timeline to `time_seconds` and marks the frame dirty.
    pub fn set_viewmodel_time(&mut self, time_seconds: f32) {
        self.vm_time_seconds = if time_seconds.is_finite() {
            time_seconds.max(0.0)
        } else {
            0.0
        };
        self.pose_dirty = true;
    }

    /// Toggles a single part's visibility override, bumps `visibility_revision`, and marks dirty.
    pub fn set_part_visibility(&mut self, part_name: impl Into<String>, mode: PartExportMode) {
        self.state.part_modes.insert(part_name.into(), mode);
        self.state.visibility_revision = self.state.visibility_revision.wrapping_add(1);
        self.pose_dirty = true;
    }

    /// Selects a `$bodygroup` submodel index and marks the frame dirty for immediate update.
    pub fn set_bodygroup_selection(&mut self, body_part_name: &str, active_sub_model_index: i32) {
        self.state
            .set_bodygroup_selection(body_part_name, active_sub_model_index);
        self.pose_dirty = true;
    }

    /// Loads a raw [`AvatarScene`] via [`AvatarPreviewSession`] and builds GPU preview buffers.
    pub fn load_avatar_scene(&mut self, scene: AvatarScene, options: &ConvertOptions) {
        let mut session = AvatarPreviewSession::new(scene);
        let result = session.update_preview(options);
        self.jiggle_sim.reset_to_rest();
        self.compiled_router = None;
        self.compiled_asset_root = None;
        self.state.apply_convert_options(options);
        self.state.set_preview_data(result.preview_data, false);
        self.raw_session = Some(session);
        self.evaluate_frame(0.0, None);
        // Keep dirty so the next interactive tick can re-evaluate with the detected L4D2 root.
        self.pose_dirty = true;
    }

    /// Loads a compiled L4D2 character `.vpk` archive via [`CompiledCharacterVpkLoader`].
    pub fn load_compiled_vpk(
        &mut self,
        vpk_path: &Path,
        mdl_relative_path: Option<&str>,
        external_materials_vpk_path: Option<&Path>,
    ) -> Result<(), SourceEngineError> {
        let preview = CompiledCharacterVpkLoader::load_from_vpk(
            vpk_path,
            mdl_relative_path,
            external_materials_vpk_path,
        )?;
        self.raw_session = None;
        self.compiled_asset_root = vpk_path.parent().map(Path::to_path_buf);
        self.compiled_router = preview.compiled_mdl_archive.as_ref().map(|arc| {
            let router = CompiledMdlSequenceRouter::from_archive(
                Arc::clone(arc),
                self.compiled_asset_root.as_deref(),
                None,
            );
            if let Some(ref predeltas) = preview.proportion_predelta_map {
                router.with_proportion_predeltas(predeltas.clone())
            } else {
                router
            }
        });
        self.jiggle_sim.reset_to_rest();
        self.state.part_modes.clear();
        self.state.set_preview_data(preview, true);
        self.evaluate_frame(0.0, None);
        self.pose_dirty = true;
        Ok(())
    }

    /// Loads a compiled L4D2 character from a loose sandbox directory via
    /// [`CompiledCharacterVpkLoader::load_from_directory`].
    pub fn load_compiled_directory(
        &mut self,
        dir_path: &Path,
        mdl_relative_path: Option<&str>,
    ) -> Result<(), SourceEngineError> {
        let preview = CompiledCharacterVpkLoader::load_from_directory(dir_path, mdl_relative_path)?;
        self.raw_session = None;
        self.compiled_asset_root = Some(dir_path.to_path_buf());
        self.compiled_router = preview.compiled_mdl_archive.as_ref().map(|arc| {
            let router =
                CompiledMdlSequenceRouter::from_archive(Arc::clone(arc), Some(dir_path), None);
            if let Some(ref predeltas) = preview.proportion_predelta_map {
                router.with_proportion_predeltas(predeltas.clone())
            } else {
                router
            }
        });
        self.jiggle_sim.reset_to_rest();
        self.state.part_modes.clear();
        self.state.set_preview_data(preview, true);
        self.evaluate_frame(0.0, None);
        self.pose_dirty = true;
        Ok(())
    }

    /// Loads a compiled L4D2 character directly from `.mdl` / `.vvd` / `.vtx` files on disk and
    /// enters [`PreviewEvaluationStage::CompiledMdlStage`].
    pub fn load_compiled_mdl_files(
        &mut self,
        mdl_path: &Path,
        vvd_path: Option<&Path>,
        vtx_path: Option<&Path>,
        asset_root: Option<&Path>,
        l4d2_dir: Option<&Path>,
    ) -> Result<(), SourceEngineError> {
        let preview = CompiledCharacterVpkLoader::load_from_mdl_files(
            mdl_path,
            vvd_path,
            vtx_path,
            asset_root,
        )?;
        self.raw_session = None;
        self.compiled_asset_root = asset_root
            .map(Path::to_path_buf)
            .or_else(|| mdl_path.parent().map(Path::to_path_buf));
        self.compiled_router = preview.compiled_mdl_archive.as_ref().map(|arc| {
            let router = CompiledMdlSequenceRouter::from_archive(
                Arc::clone(arc),
                self.compiled_asset_root.as_deref(),
                l4d2_dir,
            );
            if let Some(ref predeltas) = preview.proportion_predelta_map {
                router.with_proportion_predeltas(predeltas.clone())
            } else {
                router
            }
        });
        self.jiggle_sim.reset_to_rest();
        self.state.part_modes.clear();
        self.state.set_preview_data(preview, true);
        self.evaluate_frame(0.0, l4d2_dir);
        self.pose_dirty = true;
        Ok(())
    }

    /// Resets the stateful `$JiggleBone` simulator to rest pose.
    pub fn reset_jiggle_physics(&mut self) {
        self.jiggle_sim.reset_to_rest();
        self.pose_dirty = true;
    }

    /// Sets the active facial expression preset & weight and marks pose vertices dirty.
    pub fn set_facial_expression(&mut self, preset: FacialExpressionPreset, weight: f32) {
        self.state.active_expression = preset;
        self.state.expression_weight = weight.clamp(0.0, 1.0);
        self.state.custom_flex_weights.clear();
        self.state.pose_revision = self.state.pose_revision.wrapping_add(1);
        self.pose_dirty = true;
    }

    /// Sets an individual VTA facial flex slider weight (`0.0..=1.0`) and marks pose vertices dirty.
    pub fn set_flex_slider(&mut self, channel_name: impl Into<String>, weight: f32) {
        let key = channel_name.into();
        if weight.abs() <= 1e-5 {
            self.state.custom_flex_weights.remove(&key);
        } else {
            self.state.custom_flex_weights.insert(key, weight.clamp(0.0, 1.0));
        }
        self.state.pose_revision = self.state.pose_revision.wrapping_add(1);
        self.pose_dirty = true;
    }

    /// Advances 3P skeletal animation + `$JiggleBone` physics OR 1P 51° viewmodel weapon pose
    /// for `delta_time_seconds`, updating `self.state` and bumping `pose_revision`.
    pub fn evaluate_frame(&mut self, delta_time_seconds: f32, l4d2_dir: Option<&Path>) {
        let dt = if delta_time_seconds.is_finite() {
            delta_time_seconds.max(0.0)
        } else {
            0.0
        };
        let Some(ref preview) = self.state.preview_data else {
            self.pose_dirty = false;
            return;
        };
        let Some(ref retargeted) = preview.retargeted_model else {
            self.pose_dirty = false;
            return;
        };

        if self.state.is_first_person_camera() {
            self.vm_time_seconds += dt;
            match ViewmodelPreviewEvaluator::evaluate(
                &retargeted.viewmodel_skeleton,
                self.vm_weapon,
                self.vm_action,
                self.vm_time_seconds,
                l4d2_dir,
            ) {
                ViewmodelEvaluationResult::Ready(mut vm_eval) => {
                    vm_eval.camera_spec =
                        ViewmodelCameraSpec::with_fov(self.state.viewmodel_fov_deg);
                    self.state.active_weapon_sub_meshes = vm_eval.weapon_sub_meshes.clone();
                    self.state.active_weapon_material_slots = vm_eval.weapon_material_slots.clone();
                    self.state.active_bonemerge_diagnostics =
                        Some(vm_eval.bonemerge_diagnostics.clone());
                    self.state.active_viewmodel_preview = Some(*vm_eval);
                    self.state.viewmodel_missing_local_l4d2 = false;
                }
                ViewmodelEvaluationResult::MissingLocalL4d2Assets => {
                    self.state.active_viewmodel_preview = None;
                    self.state.active_weapon_sub_meshes.clear();
                    self.state.active_weapon_material_slots.clear();
                    self.state.active_bonemerge_diagnostics = None;
                    self.state.viewmodel_missing_local_l4d2 = true;
                }
            }
            self.state.pose_revision = self.state.pose_revision.wrapping_add(1);
            self.pose_dirty = false;
            return;
        }

        // Thoroughly clear any previous 1P viewmodel state when evaluating 3P.
        self.state.active_viewmodel_preview = None;
        self.state.viewmodel_missing_local_l4d2 = false;
        self.pose_time_seconds += dt;
        let pose = if self.pose_kind == PreviewPoseKind::BindPose {
            self.state.last_sequence_route_error = None;
            self.state.last_sequence_route_info = None;
            let empty = HashMap::new();
            SourcePoseEvaluator::evaluate_pose_with_jiggle(
                retargeted,
                &empty,
                "BindPose",
                false,
                if self.state.enable_jiggle_bones {
                    Some(&mut self.jiggle_sim)
                } else {
                    None
                },
                dt,
            )
        } else if self.state.evaluation_stage.is_compiled() {
            // CompiledMdlStage: strictly route through CompiledMdlSequenceRouter, NEVER silently
            // synthesize procedural clip frames!
            let seq_name = preview_pose_kind_to_sequence_name(self.pose_kind);
            if let Some(ref router) = self.compiled_router {
                match router.evaluate_sequence(
                    seq_name,
                    (self.pose_time_seconds % 2.0) / 2.0,
                    0.0,
                    0.0,
                    0.0,
                ) {
                    Ok((local_poses, route_info)) => {
                        self.state.last_sequence_route_error = None;
                        self.state.last_sequence_route_info = Some(route_info);
                        SourcePoseEvaluator::evaluate_pose_with_jiggle(
                            retargeted,
                            &local_poses,
                            seq_name,
                            true,
                            if self.state.enable_jiggle_bones {
                                Some(&mut self.jiggle_sim)
                            } else {
                                None
                            },
                            dt,
                        )
                    }
                    Err(route_err) => {
                        self.state.last_sequence_route_error = Some(route_err);
                        self.state.last_sequence_route_info = None;
                        let empty = HashMap::new();
                        SourcePoseEvaluator::evaluate_pose_with_jiggle(
                            retargeted,
                            &empty,
                            "RouteErrorBindPose",
                            false,
                            None,
                            0.0,
                        )
                    }
                }
            } else {
                self.state.last_sequence_route_error =
                    Some(CompiledSequenceRouteError::MissingCompiledArchive);
                self.state.last_sequence_route_info = None;
                let empty = HashMap::new();
                SourcePoseEvaluator::evaluate_pose_with_jiggle(
                    retargeted,
                    &empty,
                    "MissingCompiledArchive",
                    false,
                    None,
                    0.0,
                )
            }
        } else {
            self.state.last_sequence_route_error = None;
            self.state.last_sequence_route_info = None;
            let local_poses = BuiltinPoseLibrary::evaluate_clip_pose_at_time(
                retargeted.survivor.kind,
                self.pose_kind,
                self.pose_time_seconds,
                l4d2_dir,
            )
            .unwrap_or_default();
            SourcePoseEvaluator::evaluate_pose_with_jiggle(
                retargeted,
                &local_poses,
                self.pose_kind.as_str(),
                true,
                if self.state.enable_jiggle_bones {
                    Some(&mut self.jiggle_sim)
                } else {
                    None
                },
                dt,
            )
        };

        self.state.active_weapon_mesh =
            BuiltinPoseLibrary::get_weapon_mesh(self.pose_kind, l4d2_dir);
        self.state.active_named_attachments =
            AttachmentPreviewEvaluator::evaluate_all_adaptive_attachments(retargeted, &pose);
        if self.state.show_holstered_attachments {
            self.state.active_holstered_attachments =
                AttachmentPreviewEvaluator::evaluate_holstered_attachments(
                    retargeted,
                    &pose,
                    l4d2_dir,
                    None,
                );
        } else {
            self.state.active_holstered_attachments.clear();
        }

        self.state.active_evaluated_pose = Some(pose);
        self.state.pose_revision = self.state.pose_revision.wrapping_add(1);
        self.pose_dirty = false;
    }

    /// Evaluates a single frame driven by the four-dimensional [`OrthogonalPreviewState`]:
    /// supports `ViewPersona` (`1P`/`3P`/`Lobby`/`Incap`), configurable `viewmodel_fov_deg`
    /// (`51°–75°`), full 1,000+ `AnimationCatalog` sequences with `move_yaw`/`body_pitch`/`body_yaw`,
    /// strict [`PreviewEvaluationStage::CompiledMdlStage`] routing (zero procedural fallback), and
    /// official or third-party `.vpk`/`.mdl` weapon bundles with [`WeaponMaterialSlot`]s.
    pub fn evaluate_orthogonal_frame(
        &mut self,
        preview_state: &mut OrthogonalPreviewState,
        delta_time_seconds: f32,
        l4d2_dir: Option<&Path>,
    ) {
        let dt = if delta_time_seconds.is_finite() {
            delta_time_seconds.max(0.0)
        } else {
            0.0
        };
        preview_state.evaluation_stage = self.state.evaluation_stage;
        self.state.viewmodel_fov_deg = preview_state.viewmodel_fov_deg;

        let Some(ref preview) = self.state.preview_data else {
            self.pose_dirty = false;
            return;
        };
        let Some(ref retargeted) = preview.retargeted_model else {
            self.pose_dirty = false;
            return;
        };

        // Load effective weapon bundle if one is selected or recommended.
        if let Some(entry) = preview_state.resolve_effective_weapon_entry().cloned() {
            let needs_load = preview_state
                .active_weapon_bundle
                .as_ref()
                .is_none_or(|b| !b.entry.id.eq_ignore_ascii_case(&entry.id));
            if needs_load {
                let prefer_1p = preview_state.persona.is_first_person();
                let arms_opt = (!retargeted.viewmodel_skeleton.is_empty())
                    .then_some(retargeted.viewmodel_skeleton.as_slice());
                let loaded = match &entry.source {
                    WeaponSource::OfficialL4d2Vpk { .. } => WeaponCatalog::load_official_weapon(
                        l4d2_dir,
                        &entry,
                        prefer_1p,
                        prefer_1p,
                        arms_opt,
                    ),
                    WeaponSource::ThirdPartyVpk {
                        vpk_path,
                        relative_mdl_path,
                    } => WeaponCatalog::load_weapon_from_third_party_vpk(
                        vpk_path,
                        Some(relative_mdl_path.as_str()),
                        l4d2_dir,
                        prefer_1p,
                        arms_opt,
                    ),
                    WeaponSource::LooseMdl { mdl_path } => {
                        WeaponCatalog::load_weapon_from_loose_mdl(
                            mdl_path, l4d2_dir, prefer_1p, arms_opt,
                        )
                    }
                };
                if let Ok(bundle) = loaded {
                    preview_state.last_bonemerge_diagnostics = bundle.bonemerge_diagnostics.clone();
                    preview_state.active_weapon_bundle = Some(bundle);
                }
            }
        }

        // Dimension 1: FirstPerson1P
        if preview_state.persona == ViewPersona::FirstPerson1P {
            self.state.active_preset = CameraPreset::FirstPersonArms;
            self.vm_time_seconds += dt * preview_state.playback_speed;
            if let Some(ref bundle) = preview_state.active_weapon_bundle {
                if let Some(vm_eval) = ViewmodelPreviewEvaluator::evaluate_weapon_bundle(
                    &retargeted.viewmodel_skeleton,
                    bundle,
                    self.vm_action,
                    self.vm_time_seconds,
                    preview_state.viewmodel_fov_deg,
                ) {
                    preview_state.last_bonemerge_diagnostics =
                        Some(vm_eval.bonemerge_diagnostics.clone());
                    self.state.active_weapon_mesh = vm_eval.weapon_mesh.clone();
                    self.state.active_weapon_sub_meshes = vm_eval.weapon_sub_meshes.clone();
                    self.state.active_weapon_material_slots = vm_eval.weapon_material_slots.clone();
                    self.state.active_bonemerge_diagnostics =
                        Some(vm_eval.bonemerge_diagnostics.clone());
                    self.state.active_viewmodel_preview = Some(vm_eval);
                    self.state.viewmodel_missing_local_l4d2 = false;
                    self.state.pose_revision = self.state.pose_revision.wrapping_add(1);
                    self.pose_dirty = false;
                    return;
                }
            }
            self.evaluate_frame(dt * preview_state.playback_speed, l4d2_dir);
            return;
        }

        // 3P / Lobby / Incap
        if self.state.active_preset == CameraPreset::FirstPersonArms {
            let next_preset = match preview_state.persona {
                ViewPersona::ThirdPerson3P => CameraPreset::FullBody,
                ViewPersona::Lobby | ViewPersona::Incap => CameraPreset::ThreeQuarter,
                ViewPersona::FirstPerson1P => CameraPreset::FirstPersonArms,
            };
            self.state.active_preset = next_preset;
            self.state
                .camera
                .apply_preset(next_preset, self.state.preview_data.as_ref());
        }
        self.state.active_viewmodel_preview = None;
        self.state.viewmodel_missing_local_l4d2 = false;

        if let Some(entry) = preview_state.active_sequence_entry().cloned() {
            preview_state.advance_playback(dt, entry.duration_seconds(), entry.is_looping);
        }

        let selected_seq = preview_state.selected_sequence_name.clone();
        let pose = match selected_seq.as_deref() {
            None | Some("") | Some("BindPose") => {
                preview_state.last_route_error = None;
                preview_state.last_route_info = None;
                self.state.last_sequence_route_error = None;
                self.state.last_sequence_route_info = None;
                let empty = HashMap::new();
                SourcePoseEvaluator::evaluate_pose_with_jiggle(
                    retargeted,
                    &empty,
                    "BindPose",
                    false,
                    if self.state.enable_jiggle_bones {
                        Some(&mut self.jiggle_sim)
                    } else {
                        None
                    },
                    dt,
                )
            }
            Some(seq_name) if self.state.evaluation_stage.is_compiled() => {
                // CompiledMdlStage: strict routing with zero silent procedural fallback!
                if let Some(ref router) = self.compiled_router {
                    match router.evaluate_sequence(
                        seq_name,
                        preview_state.frame_scrubber,
                        preview_state.move_yaw_deg,
                        preview_state.body_pitch_deg,
                        preview_state.body_yaw_deg,
                    ) {
                        Ok((local_poses, route_info)) => {
                            preview_state.last_route_error = None;
                            preview_state.last_route_info = Some(route_info.clone());
                            self.state.last_sequence_route_error = None;
                            self.state.last_sequence_route_info = Some(route_info);
                            SourcePoseEvaluator::evaluate_pose_with_jiggle(
                                retargeted,
                                &local_poses,
                                seq_name,
                                true,
                                if self.state.enable_jiggle_bones {
                                    Some(&mut self.jiggle_sim)
                                } else {
                                    None
                                },
                                dt,
                            )
                        }
                        Err(err) => {
                            preview_state.last_route_error = Some(err.clone());
                            preview_state.last_route_info = None;
                            self.state.last_sequence_route_error = Some(err);
                            self.state.last_sequence_route_info = None;
                            let empty = HashMap::new();
                            SourcePoseEvaluator::evaluate_pose_with_jiggle(
                                retargeted,
                                &empty,
                                "RouteErrorBindPose",
                                false,
                                None,
                                0.0,
                            )
                        }
                    }
                } else {
                    let err = CompiledSequenceRouteError::MissingCompiledArchive;
                    preview_state.last_route_error = Some(err.clone());
                    preview_state.last_route_info = None;
                    self.state.last_sequence_route_error = Some(err);
                    self.state.last_sequence_route_info = None;
                    let empty = HashMap::new();
                    SourcePoseEvaluator::evaluate_pose_with_jiggle(
                        retargeted,
                        &empty,
                        "MissingCompiledArchive",
                        false,
                        None,
                        0.0,
                    )
                }
            }
            Some(seq_name) => {
                // UncompiledStage: sample from full 1,000+ AnimationCatalog library
                let sampled = preview_state
                    .animation_library
                    .as_ref()
                    .and_then(|lib| {
                        SourceAnimationCatalog::sample_sequence_pose_from_library(
                            lib,
                            seq_name,
                            preview_state.frame_scrubber,
                            preview_state.move_yaw_deg,
                            preview_state.body_pitch_deg,
                            preview_state.body_yaw_deg,
                        )
                    })
                    .or_else(|| {
                        SourceAnimationCatalog::sample_sequence_pose_for_survivor(
                            retargeted.survivor.kind,
                            seq_name,
                            preview_state.frame_scrubber,
                            preview_state.move_yaw_deg,
                            preview_state.body_pitch_deg,
                            preview_state.body_yaw_deg,
                            l4d2_dir,
                        )
                    });
                if let Some((local_poses, info)) = sampled {
                    preview_state.last_sample_info = Some(info);
                    SourcePoseEvaluator::evaluate_pose_with_jiggle(
                        retargeted,
                        &local_poses,
                        seq_name,
                        true,
                        if self.state.enable_jiggle_bones {
                            Some(&mut self.jiggle_sim)
                        } else {
                            None
                        },
                        dt,
                    )
                } else {
                    let empty = HashMap::new();
                    SourcePoseEvaluator::evaluate_pose_with_jiggle(
                        retargeted,
                        &empty,
                        seq_name,
                        false,
                        None,
                        0.0,
                    )
                }
            }
        };

        if let Some(ref bundle) = preview_state.active_weapon_bundle {
            self.state.active_weapon_mesh = Some(bundle.mesh.clone());
            self.state.active_weapon_sub_meshes = bundle.sub_meshes.clone();
            self.state.active_weapon_material_slots = bundle.material_slots.clone();
            self.state.active_bonemerge_diagnostics = bundle.bonemerge_diagnostics.clone();
        } else {
            self.state.active_weapon_mesh = None;
            self.state.active_weapon_sub_meshes.clear();
            self.state.active_weapon_material_slots.clear();
        }

        self.state.active_named_attachments =
            AttachmentPreviewEvaluator::evaluate_all_adaptive_attachments(retargeted, &pose);
        self.state.active_evaluated_pose = Some(pose);
        self.state.pose_revision = self.state.pose_revision.wrapping_add(1);
        self.pose_dirty = false;
    }

    /// Returns a reference to the underlying raw `AvatarPreviewSession`, if loaded from an `AvatarScene`.
    #[inline]
    pub fn raw_session(&self) -> Option<&AvatarPreviewSession> {
        self.raw_session.as_ref()
    }
}

/// Returns the standardized tint color for a holstered 3P attachment slot.
#[inline]
pub fn get_attachment_tint(slot: HolsteredAttachmentSlot) -> Vec4 {
    match slot {
        HolsteredAttachmentSlot::Pistol => Vec4::new(0.36, 0.39, 0.45, 1.0),
        HolsteredAttachmentSlot::PrimaryRifle => Vec4::new(0.28, 0.31, 0.36, 1.0),
        HolsteredAttachmentSlot::Medkit => Vec4::new(0.84, 0.24, 0.22, 1.0),
        HolsteredAttachmentSlot::Pills => Vec4::new(0.88, 0.78, 0.52, 1.0),
        HolsteredAttachmentSlot::Molotov => Vec4::new(0.64, 0.50, 0.26, 1.0),
    }
}

/// Builds background overlay line vertices:
/// - Ground plane grid at `Z = 0` (`-48"..+48"`, step `6"`, colored X/Y axes)
/// - Standard L4D2 `72"` Survivor proportion cage (`[-13..13, -13..13, 0..72]`)
/// - `64"` eye-level tick marks & `72"` crown tick marks
/// - Target survivor reference skeleton (excluding finger/attachment noise)
pub fn build_floor_and_reference_lines(state: &ViewportRenderState) -> Vec<LineVertex> {
    let mut lines = Vec::with_capacity(1024);

    if state.show_floor_grid {
        let minor_grid = Vec4::new(0.14, 0.18, 0.24, 0.65);
        let major_grid = Vec4::new(0.20, 0.26, 0.35, 0.85);
        let axis_x = Vec4::new(0.55, 0.26, 0.28, 0.75);
        let axis_y = Vec4::new(0.20, 0.62, 0.56, 0.75);

        let mut i = -48;
        while i <= 48 {
            let fi = i as f32;
            let cx = if i == 0 {
                axis_y
            } else if i % 24 == 0 {
                major_grid
            } else {
                minor_grid
            };
            let cy = if i == 0 {
                axis_x
            } else if i % 24 == 0 {
                major_grid
            } else {
                minor_grid
            };

            add_seg(&mut lines, Vec3::new(fi, -48.0, 0.0), Vec3::new(fi, 48.0, 0.0), cx);
            add_seg(&mut lines, Vec3::new(-48.0, fi, 0.0), Vec3::new(48.0, fi, 0.0), cy);
            i += 6;
        }
    }

    if !state.show_debug_overlays {
        return lines;
    }

    if state.show_proportion_cage {
        // Standard L4D2 72" Survivor BBox (-13..13, -13..13, 0..72)
        let cage_color = Vec4::new(0.26, 0.54, 0.66, 0.42);
        let top_ring_color = Vec4::new(0.18, 0.83, 0.75, 0.68);
        add_wire_box(
            &mut lines,
            Vec3::new(-13.0, -13.0, 0.0),
            Vec3::new(13.0, 13.0, 72.0),
            cage_color,
            top_ring_color,
        );

        // 64" Eye height subtle tick on left/right edges
        let eye_tick_color = Vec4::new(0.26, 0.54, 0.66, 0.55);
        add_seg(
            &mut lines,
            Vec3::new(-15.0, 0.0, 64.0),
            Vec3::new(-13.0, 0.0, 64.0),
            eye_tick_color,
        );
        add_seg(
            &mut lines,
            Vec3::new(13.0, 0.0, 64.0),
            Vec3::new(15.0, 0.0, 64.0),
            eye_tick_color,
        );

        // 72" crown measurement tick
        add_seg(
            &mut lines,
            Vec3::new(-16.0, 0.0, 72.0),
            Vec3::new(-13.0, 0.0, 72.0),
            top_ring_color,
        );
        add_seg(
            &mut lines,
            Vec3::new(13.0, 0.0, 72.0),
            Vec3::new(16.0, 0.0, 72.0),
            top_ring_color,
        );
    }

    if state.show_skeleton_overlay {
        let ref_bones: &[PreviewBone] = match state.preview_data.as_ref() {
            Some(p) => &p.reference_bones,
            None => &state.empty_reference_bones,
        };

        if !ref_bones.is_empty() {
            let mut by_id: HashMap<i32, &PreviewBone> = HashMap::with_capacity(ref_bones.len());
            for b in ref_bones {
                by_id.insert(b.id, b);
            }

            let skel_color = Vec4::new(0.28, 0.66, 0.82, if state.has_model() { 0.46 } else { 0.65 });
            for b in ref_bones {
                let lower = b.name.to_ascii_lowercase();
                if lower.contains("finger") || lower.contains("attachment") {
                    continue;
                }
                if b.parent_id >= 0 {
                    if let Some(parent) = by_id.get(&b.parent_id) {
                        add_seg(&mut lines, parent.world_position, b.world_position, skel_color);
                    }
                }
            }
        }
    }

    lines
}

/// Builds foreground guide overlay line vertices:
/// 1. `ValveBiped.weapon_bone` right-hand gun crosshair + aim vector (when no weapon mesh mounted)
/// 2. Evaluated `$Attachment` RGB coordinate axes (`X` red, `Y` green, `Z` blue)
/// 3. `$JiggleBone` chain-root anti-clipping wire cones reflecting `jiggle_cone_angle_deg`
pub fn build_foreground_guide_lines(state: &ViewportRenderState) -> Vec<LineVertex> {
    let mut lines = Vec::with_capacity(512);
    let Some(ref preview) = state.preview_data else {
        return lines;
    };

    let mut by_id: HashMap<i32, &PreviewBone> = HashMap::with_capacity(preview.bones.len());
    for b in &preview.bones {
        by_id.insert(b.id, b);
    }

    // 1. weapon_bone crosshair + forward barrel guide
    if state.active_weapon_mesh.is_none() {
        if let Some(p) = state.find_bone_world_position("ValveBiped.weapon_bone") {
            let amber = Vec4::new(0.96, 0.62, 0.04, 0.96);
            let teal = Vec4::new(0.18, 0.83, 0.75, 0.92);
            let r = 2.4_f32;

            add_seg(&mut lines, p - Vec3::X * r, p + Vec3::X * r, amber);
            add_seg(&mut lines, p - Vec3::Z * r, p + Vec3::Z * r, amber);
            add_seg(&mut lines, p - Vec3::Y * r, p + Vec3::Y * r, amber);

            // Forward barrel guide (-Y is character forward in Source)
            add_seg(&mut lines, p, p + Vec3::new(0.0, -8.5, 0.0), teal);

            // Diamond around grip point
            let d = r * 0.7;
            add_seg(&mut lines, p + Vec3::new(d, 0.0, 0.0), p + Vec3::new(0.0, 0.0, d), amber);
            add_seg(&mut lines, p + Vec3::new(0.0, 0.0, d), p + Vec3::new(-d, 0.0, 0.0), amber);
            add_seg(&mut lines, p + Vec3::new(-d, 0.0, 0.0), p + Vec3::new(0.0, 0.0, -d), amber);
            add_seg(&mut lines, p + Vec3::new(0.0, 0.0, -d), p + Vec3::new(d, 0.0, 0.0), amber);
        }
    }

    // 2. Named $Attachment coordinate axes
    if state.show_attachment_axes {
        let axis_len = 2.2_f32;
        let red = Vec4::new(0.95, 0.30, 0.30, 0.90);
        let green = Vec4::new(0.25, 0.88, 0.48, 0.90);
        let blue = Vec4::new(0.31, 0.66, 1.00, 0.90);
        for att in &state.active_named_attachments {
            let origin = att.world_matrix.w_axis.truncate();
            let ax = att.world_matrix.x_axis.truncate().normalize_or_zero() * axis_len;
            let ay = att.world_matrix.y_axis.truncate().normalize_or_zero() * axis_len;
            let az = att.world_matrix.z_axis.truncate().normalize_or_zero() * axis_len;
            add_seg(&mut lines, origin, origin + ax, red);
            add_seg(&mut lines, origin, origin + ay, green);
            add_seg(&mut lines, origin, origin + az, blue);
        }
    }

    // 3. Jigglebone anti-clipping wire cones (chain roots only, max 14 cones)
    if state.show_jiggle_cones {
        let cone_deg = if state.enable_jiggle_bones {
            state.jiggle_cone_angle_deg
        } else {
            0.0
        };
        if cone_deg > 0.5 {
            let cone_rad = cone_deg.clamp(1.0, 35.0).to_radians();
            let cone_color = Vec4::new(0.18, 0.83, 0.75, 0.45);
            let mut drawn_cones = 0usize;

            for b in &preview.bones {
                if !b.is_jiggle_bone {
                    continue;
                }
                if b.parent_id >= 0 {
                    if let Some(parent) = by_id.get(&b.parent_id) {
                        if parent.is_jiggle_bone {
                            continue;
                        }
                    }
                }

                let mut axis = -Vec3::Z;
                if let Some(child) = preview.bones.iter().find(|c| c.parent_id == b.id) {
                    let d = child.world_position - b.world_position;
                    if d.length_squared() > 0.05 {
                        axis = d.normalize();
                    }
                }

                add_wire_cone(&mut lines, b.world_position, axis, 6.5, cone_rad, 8, cone_color);
                drawn_cones += 1;
                if drawn_cones >= 14 {
                    break;
                }
            }
        }
    }

    lines
}

fn add_wire_box(lines: &mut Vec<LineVertex>, min: Vec3, max: Vec3, color: Vec4, top_color: Vec4) {
    let p000 = Vec3::new(min.x, min.y, min.z);
    let p100 = Vec3::new(max.x, min.y, min.z);
    let p110 = Vec3::new(max.x, max.y, min.z);
    let p010 = Vec3::new(min.x, max.y, min.z);

    let p001 = Vec3::new(min.x, min.y, max.z);
    let p101 = Vec3::new(max.x, min.y, max.z);
    let p111 = Vec3::new(max.x, max.y, max.z);
    let p011 = Vec3::new(min.x, max.y, max.z);

    // Bottom ring
    add_seg(lines, p000, p100, color);
    add_seg(lines, p100, p110, color);
    add_seg(lines, p110, p010, color);
    add_seg(lines, p010, p000, color);

    // Top 72" ring
    add_seg(lines, p001, p101, top_color);
    add_seg(lines, p101, p111, top_color);
    add_seg(lines, p111, p011, top_color);
    add_seg(lines, p011, p001, top_color);

    // Vertical posts
    add_seg(lines, p000, p001, color);
    add_seg(lines, p100, p101, color);
    add_seg(lines, p110, p111, color);
    add_seg(lines, p010, p011, color);
}

fn add_wire_cone(
    lines: &mut Vec<LineVertex>,
    apex: Vec3,
    axis_dir: Vec3,
    length: f32,
    half_angle_rad: f32,
    segments: usize,
    color: Vec4,
) {
    let axis = axis_dir.normalize_or_zero();
    if axis.length_squared() < 1e-6 || segments < 3 {
        return;
    }
    let up = if axis.dot(Vec3::Z).abs() > 0.92 {
        Vec3::X
    } else {
        Vec3::Z
    };
    let u = axis.cross(up).normalize();
    let v = axis.cross(u).normalize();
    let radius = length * half_angle_rad.tan();
    let base_center = apex + axis * length;

    let mut prev = Vec3::ZERO;
    for i in 0..=segments {
        let a = (i as f32) * (TAU / segments as f32);
        let rim = base_center + (u * a.cos() + v * a.sin()) * radius;
        if i > 0 {
            add_seg(lines, prev, rim, color);
        }
        if i < segments && i % 2 == 0 {
            add_seg(lines, apex, rim, color);
        }
        prev = rim;
    }
}

#[inline]
fn add_seg(lines: &mut Vec<LineVertex>, a: Vec3, b: Vec3, color: Vec4) {
    lines.push(LineVertex::new(a, color));
    lines.push(LineVertex::new(b, color));
}

/// Maps a built-in [`PreviewPoseKind`] to its canonical L4D2 survivor sequence label for
/// strict [`CompiledMdlSequenceRouter`] lookup.
#[inline]
fn preview_pose_kind_to_sequence_name(kind: PreviewPoseKind) -> &'static str {
    match kind {
        PreviewPoseKind::BindPose => "BindPose",
        PreviewPoseKind::Pistol => "Idle_Standing_Pistol",
        PreviewPoseKind::Rifle => "Idle_Standing_Rifle",
        PreviewPoseKind::Shotgun => "Idle_Standing_PumpShotgun",
        PreviewPoseKind::Melee => "Idle_Standing_axe",
        PreviewPoseKind::Medkit => "Idle_Standing_FirstAidKit",
        PreviewPoseKind::CrouchRifle => "Idle_Crouching_Rifle",
        PreviewPoseKind::Run => "Run_Rifle",
        PreviewPoseKind::WalkPistol => "Walk_Pistol",
    }
}
