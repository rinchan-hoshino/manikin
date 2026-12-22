//! Source Engine StudioMDL `version 1` SMD exporter.
//!
//! Handles:
//! - Safe per-`$Body` chunking (`4,500` triangles) and per-material DX9 index-buffer chunking
//!   (`8,500` triangles / `14,000` unique vertices) with derived material aliases (`_chunk2`, etc.)
//! - 1..3 bone weight normalization per vertex
//! - Facial-flex head isolation (`head_flex.smd` + `expressions.vta`)
//! - L4N (`left4neko.dll`) `$BodyGroup` grouping with UTF-8 `⭐` multi-option prefix & 48-byte limit
//! - 1P viewmodel arms chunking (`v_arms.smd`, `v_arms_part1.smd`, ...)
//! - Proportion-adaptive 11-hull ragdoll OBB collision mesh (`physics.smd`) with exact 3D SAT separation

use std::collections::{BTreeMap, HashMap, HashSet};
use std::fs::{self, File};
use std::io::{self, BufWriter, Write};
use std::path::Path;

use glam::{Mat4, Vec2, Vec3};

use crate::embedded::BuiltinPoseLibrary;
use crate::exporters::vta_writer::{VtaFlexFrameInfo, VtaWriter};
use crate::exporters::{RetargetedMeshPart, RetargetedModel, RetargetedVertex};
use crate::math;
use crate::models::{
    MaterialCullMode, PartExportMode, RetargetOptions, SmdBone, SmdSkeletonParser, SurvivorId,
};

/// One `$BodyGroup` block emitted into the survivor `.qc`.
#[derive(Debug, Clone)]
pub struct BodygroupDefinition {
    pub name: String,
    pub studio_smd_files: Vec<String>,
    pub include_blank: bool,
}

impl Default for BodygroupDefinition {
    fn default() -> Self {
        Self {
            name: String::new(),
            studio_smd_files: Vec::new(),
            include_blank: true,
        }
    }
}

/// Summary manifest returned by `SmdWriter::export_all` and consumed by `QcGenerator` / VMT emitter.
#[derive(Debug, Clone)]
pub struct SmdExportManifest {
    pub head_flex_smd: Option<String>,
    pub expressions_vta: Option<String>,
    pub flex_frames: Vec<VtaFlexFrameInfo>,
    pub always_visible_chunks: Vec<String>,
    pub bodygroup_smds: Vec<(String, String)>,
    pub bodygroups: Vec<BodygroupDefinition>,
    pub derived_material_aliases: HashMap<String, String>,
    pub reference_smd: String,
    pub proportions_smd: String,
    pub physics_smd: String,
    pub viewmodel_arms_smd: Option<String>,
    pub viewmodel_arms_chunks: Vec<String>,
    pub total_exported_triangles: usize,
    pub max_single_bodygroup_vertices: usize,
    pub warnings: Vec<String>,
}

impl Default for SmdExportManifest {
    fn default() -> Self {
        Self {
            head_flex_smd: None,
            expressions_vta: None,
            flex_frames: Vec::new(),
            always_visible_chunks: Vec::new(),
            bodygroup_smds: Vec::new(),
            bodygroups: Vec::new(),
            derived_material_aliases: HashMap::new(),
            reference_smd: "reference.smd".to_owned(),
            proportions_smd: "a_proportions.smd".to_owned(),
            physics_smd: "physics.smd".to_owned(),
            viewmodel_arms_smd: None,
            viewmodel_arms_chunks: Vec::new(),
            total_exported_triangles: 0,
            max_single_bodygroup_vertices: 0,
            warnings: Vec::new(),
        }
    }
}

impl SmdExportManifest {
    pub fn has_facial_flexes(&self) -> bool {
        self.head_flex_smd
            .as_deref()
            .is_some_and(|s| !s.trim().is_empty())
            && self
                .expressions_vta
                .as_deref()
                .is_some_and(|s| !s.trim().is_empty())
            && !self.flex_frames.is_empty()
    }
}

/// Oriented bounding box (OBB) representing one rigid ragdoll bone hull in `physics.smd`.
#[derive(Debug, Clone)]
pub struct RagdollPhysicsHull {
    pub bone_id: i32,
    pub bone_name: String,
    pub center: Vec3,
    pub axis_x: Vec3,
    pub axis_y: Vec3,
    pub axis_z: Vec3,
    pub half_extents: Vec3,
}

type SmdTriangle = (String, RetargetedVertex, RetargetedVertex, RetargetedVertex);

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
struct VertexKey {
    px: i64,
    py: i64,
    pz: i64,
    nx: i64,
    ny: i64,
    nz: i64,
    u: i64,
    v: i64,
    b0: i32,
    b1: i32,
    b2: i32,
    w0: i32,
    w1: i32,
    w2: i32,
    links: i32,
}

impl VertexKey {
    fn from(v: &RetargetedVertex) -> Self {
        let (links, w0, w1, w2) = v.normalized_weights();
        Self {
            px: (v.position.x as f64 * 1_000_000.0).round() as i64,
            py: (v.position.y as f64 * 1_000_000.0).round() as i64,
            pz: (v.position.z as f64 * 1_000_000.0).round() as i64,
            nx: (v.normal.x as f64 * 1_000_000.0).round() as i64,
            ny: (v.normal.y as f64 * 1_000_000.0).round() as i64,
            nz: (v.normal.z as f64 * 1_000_000.0).round() as i64,
            u: (v.uv.x as f64 * 1_000_000.0).round() as i64,
            v: (v.uv.y as f64 * 1_000_000.0).round() as i64,
            b0: v.bone0,
            b1: if links >= 2 { v.bone1 } else { 0 },
            b2: if links >= 3 { v.bone2 } else { 0 },
            w0: if links == 1 {
                1_000_000
            } else {
                (w0 as f64 * 1_000_000.0).round() as i32
            },
            w1: if links >= 2 {
                (w1 as f64 * 1_000_000.0).round() as i32
            } else {
                0
            },
            w2: if links >= 3 {
                (w2 as f64 * 1_000_000.0).round() as i32
            } else {
                0
            },
            links,
        }
    }
}

struct MaterialChunkState {
    base_material_name: String,
    current_material_name: String,
    chunk_index: usize,
    triangle_count: usize,
    unique_vertices: HashSet<VertexKey>,
}

impl MaterialChunkState {
    fn new(base_material_name: String) -> Self {
        Self {
            current_material_name: base_material_name.clone(),
            base_material_name,
            chunk_index: 1,
            triangle_count: 0,
            unique_vertices: HashSet::new(),
        }
    }
}

/// StudioMDL `version 1` SMD exporter.
pub struct SmdWriter;

impl SmdWriter {
    pub const STUDIO_MDL_MAX_VERTICES_PER_CHUNK: usize = 14_500;

    /// Unconditional safe triangle ceiling per `$Body` `mstudiomodel_t` chunk.
    /// Worst-case unshared vertices = 4,500 * 3 = 13,500 (< half of signed int16 32,767).
    pub const MAX_TRIANGLES_PER_BODY_MODEL_CHUNK: usize = 4_500;

    /// Source Engine DX9 `CMeshDX8::LockIndexBuffer` safe ceiling per material submesh.
    pub const MAX_TRIANGLES_PER_MATERIAL_CHUNK: usize = 8_500;
    pub const MAX_UNIQUE_VERTICES_PER_MATERIAL_CHUNK: usize = 14_000;

    pub const MAX_L4N_BODYGROUP_NAME_UTF8_BYTES: usize = 48;
    pub const L4N_MULTI_OPTION_STAR_PREFIX: &'static str = "\u{2B50}";

    const MAX_DERIVED_MATERIAL_NAME_LENGTH: usize = 48;

    /// Exports all skeletons, ragdoll physics hulls, body chunks, facial flex head + VTA,
    /// L4N bodygroups, and 1P viewmodel arms SMDs into `output_dir`.
    pub fn export_all(
        model: &RetargetedModel,
        output_dir: &Path,
        material_safe_names: &HashMap<i32, String>,
        split_for_studio_mdl: bool,
        generate_outline: bool,
        outline_width_inches: f32,
    ) -> io::Result<SmdExportManifest> {
        fs::create_dir_all(output_dir)?;
        let mut manifest = SmdExportManifest::default();

        // 1. Build reference skeleton that shares exact bone list with proportion_skeleton
        let mut ref_full_skeleton: Vec<SmdBone> =
            Vec::with_capacity(model.proportion_skeleton.len());
        for i in 0..model.proportion_skeleton.len() {
            if i < model.reference_skeleton.len() {
                ref_full_skeleton.push(model.reference_skeleton[i].clone());
            } else {
                ref_full_skeleton.push(model.proportion_skeleton[i].clone());
            }
        }

        Self::write_skeleton_only_smd(&output_dir.join(&manifest.reference_smd), &ref_full_skeleton)?;
        if model.survivor.kind == SurvivorId::Francis {
            Self::write_posed_skeleton_smd(
                &output_dir.join("idle_axe_mdl.smd"),
                &ref_full_skeleton,
                "melee",
            )?;
        }
        Self::write_skeleton_only_smd(
            &output_dir.join(&manifest.proportions_smd),
            &model.proportion_skeleton,
        )?;
        Self::write_ragdoll_physics_smd(
            &output_dir.join(&manifest.physics_smd),
            &model.proportion_skeleton,
        )?;

        let mut reserved_base_materials: HashSet<String> = material_safe_names
            .values()
            .map(|s| s.to_ascii_lowercase())
            .collect();
        reserved_base_materials.insert("default_mat".to_owned());
        reserved_base_materials.insert("outline_hull".to_owned());

        // 2. AlwaysVisible parts: isolate primary facial-flex head mesh for VTA alignment + chunk remaining body
        let always_visible_indices: Vec<usize> = model
            .mesh_parts
            .iter()
            .enumerate()
            .filter(|(_, p)| p.export_mode == PartExportMode::AlwaysVisible)
            .map(|(idx, _)| idx)
            .collect();

        let flex_head_part_idx: Option<usize> = always_visible_indices
            .iter()
            .copied()
            .filter(|&idx| {
                let p = &model.mesh_parts[idx];
                !p.flex_channels.is_empty() && !p.vertices.is_empty()
            })
            .max_by_key(|&idx| {
                let p = &model.mesh_parts[idx];
                let vert_sum: usize = p.flex_channels.iter().map(|c| c.vertex_indices.len()).sum();
                (p.flex_channels.len(), vert_sum)
            });

        let front_culled_materials: HashSet<i32> = model
            .materials
            .iter()
            .filter(|m| m.cull_mode == MaterialCullMode::Front)
            .map(|m| m.index)
            .collect();

        let mut always_triangles: Vec<SmdTriangle> = Vec::new();
        for part_idx in always_visible_indices {
            let part = &model.mesh_parts[part_idx];
            if Some(part_idx) == flex_head_part_idx {
                export_flex_head_or_fallback(
                    part,
                    &model.proportion_skeleton,
                    output_dir,
                    material_safe_names,
                    split_for_studio_mdl,
                    generate_outline,
                    outline_width_inches,
                    &reserved_base_materials,
                    &mut always_triangles,
                    &mut manifest,
                    &front_culled_materials,
                )?;
            } else {
                collect_triangles(
                    part,
                    material_safe_names,
                    &mut always_triangles,
                    generate_outline,
                    outline_width_inches,
                    &front_culled_materials,
                );
            }
        }

        manifest.total_exported_triangles += always_triangles.len();

        if always_triangles.is_empty() && manifest.head_flex_smd.is_none() {
            let empty_chunk = "body_part0.smd".to_owned();
            Self::write_mesh_smd(
                &output_dir.join(&empty_chunk),
                &model.proportion_skeleton,
                &[],
            )?;
            manifest.always_visible_chunks.push(empty_chunk);
        } else if !always_triangles.is_empty() {
            let max_tris_per_chunk = Self::MAX_TRIANGLES_PER_BODY_MODEL_CHUNK;
            let mut chunk_index = 0usize;
            for slice in always_triangles.chunks(max_tris_per_chunk) {
                let file_name = format!("body_part{chunk_index}.smd");
                chunk_index += 1;
                let chunked_slice = chunk_triangles_by_material(
                    slice,
                    &reserved_base_materials,
                    &mut manifest.derived_material_aliases,
                );
                Self::write_mesh_smd(
                    &output_dir.join(&file_name),
                    &model.proportion_skeleton,
                    &chunked_slice,
                )?;
                manifest.always_visible_chunks.push(file_name);
            }
        }

        // 3. BodygroupToggle parts (max 31 distinct $BodyGroup blocks)
        let mut used_bg_names: HashSet<String> = HashSet::new();
        let mut used_smd_names: HashSet<String> = HashSet::new();
        let mut named_group_buckets: HashMap<String, (String, BTreeMap<i32, Vec<SmdTriangle>>)> =
            HashMap::new();

        enum EmitEntry {
            NamedGroup(String),
            SinglePart(usize),
        }
        let mut emit_order: Vec<EmitEntry> = Vec::new();
        let mut bg_idx = 0usize;

        for (part_idx, part) in model.mesh_parts.iter().enumerate() {
            if part.export_mode != PartExportMode::BodygroupToggle {
                continue;
            }
            if let Some(raw_group) = part
                .bodygroup_group
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
            {
                let key_lower = raw_group.to_ascii_lowercase();
                let opt_idx = part.bodygroup_option_index.clamp(1, 8);
                if !named_group_buckets.contains_key(&key_lower) {
                    named_group_buckets
                        .insert(key_lower.clone(), (raw_group.to_owned(), BTreeMap::new()));
                    emit_order.push(EmitEntry::NamedGroup(key_lower.clone()));
                }
                let (_, options) = named_group_buckets.get_mut(&key_lower).unwrap();
                let opt_tris = options.entry(opt_idx).or_default();
                collect_triangles(
                    part,
                    material_safe_names,
                    opt_tris,
                    generate_outline,
                    outline_width_inches,
                    &front_culled_materials,
                );
            } else {
                emit_order.push(EmitEntry::SinglePart(part_idx));
            }
        }

        let mut allocate_unique_smd_name = |desired_base: &str| -> String {
            let mut candidate = format!("{desired_base}.smd");
            let mut suffix = 1usize;
            while !used_smd_names.insert(candidate.to_ascii_lowercase()) {
                candidate = format!("{desired_base}_{suffix}.smd");
                suffix += 1;
            }
            candidate
        };

        for entry in emit_order {
            match entry {
                EmitEntry::SinglePart(part_idx) => {
                    let part = &model.mesh_parts[part_idx];
                    let mut tris = Vec::new();
                    collect_triangles(
                        part,
                        material_safe_names,
                        &mut tris,
                        generate_outline,
                        outline_width_inches,
                        &front_culled_materials,
                    );
                    if tris.is_empty() {
                        continue;
                    }

                    manifest.total_exported_triangles += tris.len();
                    let bg_verts = tris.len() * 3;
                    if bg_verts > manifest.max_single_bodygroup_vertices {
                        manifest.max_single_bodygroup_vertices = bg_verts;
                    }

                    if split_for_studio_mdl && bg_verts > Self::STUDIO_MDL_MAX_VERTICES_PER_CHUNK {
                        manifest.warnings.push(format!(
                            "L4N bodygroup '{}' has {} triangles ({} corner vertices), which may exceed stock studiomdl single-SMD limit. Consider nekomdl.exe if compilation fails.",
                            part.name,
                            tris.len(),
                            bg_verts
                        ));
                    }

                    let current_bg_index = bg_idx;
                    bg_idx += 1;
                    let safe_part =
                        Self::make_safe_identifier(&part.name, &format!("part_{current_bg_index}"));
                    let smd_name =
                        allocate_unique_smd_name(&format!("bg_{current_bg_index}_{safe_part}"));
                    let chunked_tris = chunk_triangles_by_material(
                        &tris,
                        &reserved_base_materials,
                        &mut manifest.derived_material_aliases,
                    );
                    Self::write_mesh_smd(
                        &output_dir.join(&smd_name),
                        &model.proportion_skeleton,
                        &chunked_tris,
                    )?;

                    let unique_bg = Self::format_l4n_bodygroup_name(
                        Some(&part.name),
                        2,
                        current_bg_index,
                        &mut used_bg_names,
                    );
                    manifest.bodygroup_smds.push((unique_bg.clone(), smd_name.clone()));
                    manifest.bodygroups.push(BodygroupDefinition {
                        name: unique_bg,
                        studio_smd_files: vec![smd_name],
                        include_blank: true,
                    });
                }
                EmitEntry::NamedGroup(key_lower) => {
                    let Some((raw_key, options)) = named_group_buckets.remove(&key_lower) else {
                        continue;
                    };
                    let non_empty_options: Vec<(i32, Vec<SmdTriangle>)> = options
                        .into_iter()
                        .filter(|(_, tris)| !tris.is_empty())
                        .collect();
                    if non_empty_options.is_empty() {
                        continue;
                    }

                    let group_index = manifest.bodygroups.len();
                    let safe_group =
                        Self::make_safe_identifier(&raw_key, &format!("group_{group_index}"));
                    let include_blank = if non_empty_options.len() <= 1 {
                        true
                    } else {
                        model
                            .bodygroup_include_blank_override(&raw_key)
                            .unwrap_or(false)
                    };

                    let total_submodels =
                        non_empty_options.len() + usize::from(include_blank);
                    let unique_group = Self::format_l4n_bodygroup_name(
                        Some(&raw_key),
                        total_submodels,
                        group_index,
                        &mut used_bg_names,
                    );

                    let mut studio_smd_files = Vec::with_capacity(non_empty_options.len());
                    for (opt_idx, tris) in non_empty_options {
                        manifest.total_exported_triangles += tris.len();
                        let bg_verts = tris.len() * 3;
                        if bg_verts > manifest.max_single_bodygroup_vertices {
                            manifest.max_single_bodygroup_vertices = bg_verts;
                        }

                        if split_for_studio_mdl
                            && bg_verts > Self::STUDIO_MDL_MAX_VERTICES_PER_CHUNK
                        {
                            manifest.warnings.push(format!(
                                "L4N bodygroup '{}' option {} has {} triangles ({} corner vertices), which may exceed stock studiomdl single-SMD limit. Consider nekomdl.exe if compilation fails.",
                                unique_group,
                                opt_idx,
                                tris.len(),
                                bg_verts
                            ));
                        }

                        let smd_name =
                            allocate_unique_smd_name(&format!("bg_{safe_group}_opt{opt_idx}"));
                        let chunked_tris = chunk_triangles_by_material(
                            &tris,
                            &reserved_base_materials,
                            &mut manifest.derived_material_aliases,
                        );
                        Self::write_mesh_smd(
                            &output_dir.join(&smd_name),
                            &model.proportion_skeleton,
                            &chunked_tris,
                        )?;

                        studio_smd_files.push(smd_name.clone());
                        manifest
                            .bodygroup_smds
                            .push((unique_group.clone(), smd_name));
                    }

                    manifest.bodygroups.push(BodygroupDefinition {
                        name: unique_group,
                        studio_smd_files,
                        include_blank,
                    });
                }
            }
        }

        let head_part_count = usize::from(manifest.head_flex_smd.is_some());
        let total_bodyparts =
            head_part_count + manifest.always_visible_chunks.len() + manifest.bodygroups.len();
        if total_bodyparts > RetargetOptions::MAX_TOTAL_STUDIO_BODYPARTS {
            manifest.warnings.push(format!(
                "Total bodyparts ({} body chunks + {} L4N bodygroups = {}) exceeds Source MAXSTUDIOBODYPARTS ({}). Use nekomdl.exe or reduce L4N bodygroups.",
                head_part_count + manifest.always_visible_chunks.len(),
                manifest.bodygroups.len(),
                total_bodyparts,
                RetargetOptions::MAX_TOTAL_STUDIO_BODYPARTS
            ));
        }

        // 4. First-person viewmodel arms
        if let Some(vm_mesh) = &model.viewmodel_arms_mesh {
            if !model.viewmodel_skeleton.is_empty() {
                let mut vm_tris = Vec::new();
                collect_triangles(
                    vm_mesh,
                    material_safe_names,
                    &mut vm_tris,
                    false,
                    0.0,
                    &front_culled_materials,
                );
                if !vm_tris.is_empty() {
                    let max_vm_tris = Self::MAX_TRIANGLES_PER_BODY_MODEL_CHUNK;
                    let mut vm_chunk_index = 0usize;
                    for slice in vm_tris.chunks(max_vm_tris) {
                        let vm_file_name = if vm_chunk_index == 0 {
                            "v_arms.smd".to_owned()
                        } else {
                            format!("v_arms_part{vm_chunk_index}.smd")
                        };
                        vm_chunk_index += 1;
                        let chunked_vm_tris = chunk_triangles_by_material(
                            slice,
                            &reserved_base_materials,
                            &mut manifest.derived_material_aliases,
                        );
                        Self::write_mesh_smd(
                            &output_dir.join(&vm_file_name),
                            &model.viewmodel_skeleton,
                            &chunked_vm_tris,
                        )?;
                        manifest.viewmodel_arms_chunks.push(vm_file_name);
                    }
                    manifest.viewmodel_arms_smd = manifest.viewmodel_arms_chunks.first().cloned();
                }
            }
        }

        Ok(manifest)
    }

    /// Writes a skeleton-only SMD file (`reference.smd` / `a_proportions.smd`).
    pub fn write_skeleton_only_smd(path: &Path, bones: &[SmdBone]) -> io::Result<()> {
        let mut w = BufWriter::with_capacity(65_536, File::create(path)?);
        write_header_and_skeleton(&mut w, bones)?;
        w.flush()
    }

    /// Applies an embedded Valve pose (`BuiltinPoseLibrary::global().pose(pose_id)`) onto
    /// `reference_bones`, converting each matched bone's quaternion rotation into Source SMD
    /// XYZ Euler angles while preserving the survivor's reference bone translations.
    pub fn build_posed_skeleton(reference_bones: &[SmdBone], pose_id: &str) -> Vec<SmdBone> {
        let mut posed = reference_bones.to_vec();
        if let Some(pose_map) = BuiltinPoseLibrary::global().pose(pose_id) {
            let lower_map: HashMap<String, _> = pose_map
                .iter()
                .map(|(k, v)| (k.to_ascii_lowercase(), *v))
                .collect();
            for bone in &mut posed {
                if let Some(bone_pose) = lower_map.get(&bone.name.to_ascii_lowercase()) {
                    bone.local_rotation_euler =
                        math::extract_source_euler(Mat4::from_quat(bone_pose.rotation));
                }
            }
            SmdSkeletonParser::recompute_world_matrices(&mut posed);
        }
        posed
    }

    /// Writes a posed skeleton-only SMD file (e.g. Francis `idle_axe_mdl.smd` in `"melee"` pose)
    /// so no root sequence falls back to A-pose `reference.smd`.
    pub fn write_posed_skeleton_smd(
        path: &Path,
        reference_bones: &[SmdBone],
        pose_id: &str,
    ) -> io::Result<()> {
        let posed = Self::build_posed_skeleton(reference_bones, pose_id);
        Self::write_skeleton_only_smd(path, &posed)
    }

    /// Writes a mesh SMD file with `nodes`, `skeleton`, and `triangles`.
    pub fn write_mesh_smd(
        path: &Path,
        bones: &[SmdBone],
        triangles: &[SmdTriangle],
    ) -> io::Result<()> {
        let mut w = BufWriter::with_capacity(65_536, File::create(path)?);
        write_header_and_skeleton(&mut w, bones)?;
        writeln!(w, "triangles")?;
        for (mat_name, v0, v1, v2) in triangles {
            writeln!(w, "{mat_name}")?;
            write_vertex(&mut w, v0)?;
            write_vertex(&mut w, v1)?;
            write_vertex(&mut w, v2)?;
        }
        writeln!(w, "end")?;
        w.flush()
    }

    /// Writes a proportion-adaptive, bind-pose strictly zero-overlap multi-hull ragdoll collision SMD.
    pub fn write_ragdoll_physics_smd(path: &Path, bones: &[SmdBone]) -> io::Result<()> {
        let hulls = Self::build_ragdoll_physics_hulls(bones);
        let mut tris: Vec<SmdTriangle> = Vec::with_capacity(hulls.len() * 12);
        for h in &hulls {
            append_obb_hull(&mut tris, h);
        }
        Self::write_mesh_smd(path, bones, &tris)
    }

    /// Computes proportion-adaptive ragdoll OBB hulls for the 11 standard ValveBiped ragdoll bones
    /// and enforces strict pairwise 3D OBB SAT separation in bind pose across any body scale.
    pub fn build_ragdoll_physics_hulls(bones: &[SmdBone]) -> Vec<RagdollPhysicsHull> {
        if bones.is_empty() {
            return Vec::new();
        }

        let owned_bones: Vec<SmdBone>;
        let bones_ref: &[SmdBone] = if bones[0].world_matrix.w_axis.w == 0.0 {
            let mut copy = bones.to_vec();
            SmdSkeletonParser::recompute_world_matrices(&mut copy);
            owned_bones = copy;
            &owned_bones
        } else {
            bones
        };

        let mut by_name: HashMap<String, &SmdBone> = HashMap::with_capacity(bones_ref.len());
        for b in bones_ref {
            by_name.insert(b.name.to_ascii_lowercase(), b);
        }
        let get_bone = |name: &str| -> Option<&SmdBone> {
            by_name.get(&name.to_ascii_lowercase()).copied()
        };

        // Estimate overall proportion scale relative to ~57" foot-to-head ValveBiped skeleton
        let mut skel_height = 57.0f32;
        if let Some(head_b) = get_bone("ValveBiped.Bip01_Head1") {
            let foot_z = if let (Some(lf), Some(rf)) = (
                get_bone("ValveBiped.Bip01_L_Foot"),
                get_bone("ValveBiped.Bip01_R_Foot"),
            ) {
                lf.world_position().z.min(rf.world_position().z)
            } else if let Some(pel) = get_bone("ValveBiped.Bip01_Pelvis") {
                (pel.world_position().z - 35.0).max(0.0)
            } else {
                0.0
            };
            let h = head_b.world_position().z - foot_z;
            if h > 10.0 {
                skel_height = h;
            }
        }
        let scale = (skel_height / 57.0).clamp(0.45, 1.45);

        let thigh_spacing = if let (Some(lt), Some(rt)) = (
            get_bone("ValveBiped.Bip01_L_Thigh"),
            get_bone("ValveBiped.Bip01_R_Thigh"),
        ) {
            lt.world_position().distance(rt.world_position())
        } else {
            6.8 * scale
        };
        let calf_spacing = if let (Some(lc), Some(rc)) = (
            get_bone("ValveBiped.Bip01_L_Calf"),
            get_bone("ValveBiped.Bip01_R_Calf"),
        ) {
            lc.world_position().distance(rc.world_position())
        } else {
            6.4 * scale
        };
        let shoulder_spacing = if let (Some(lua), Some(rua)) = (
            get_bone("ValveBiped.Bip01_L_UpperArm"),
            get_bone("ValveBiped.Bip01_R_UpperArm"),
        ) {
            lua.world_position().distance(rua.world_position())
        } else {
            10.5 * scale
        };

        let mut hulls: Vec<RagdollPhysicsHull> = Vec::with_capacity(11);

        // 1. Pelvis
        if let Some(pelvis) = get_bone("ValveBiped.Bip01_Pelvis") {
            let p0 = pelvis.world_position();
            let p1 = if let Some(s1) = get_bone("ValveBiped.Bip01_Spine1")
                .filter(|s1| p0.distance(s1.world_position()) >= 2.4 * scale)
            {
                s1.world_position()
            } else if let Some(s2) = get_bone("ValveBiped.Bip01_Spine2") {
                p0.lerp(s2.world_position(), 0.45)
            } else {
                p0 + Vec3::new(0.0, 0.0, 5.5 * scale)
            };
            let seg_len = p0.distance(p1);
            let pel_w = (3.4 * scale).min(0.48 * thigh_spacing + 0.6 * scale).clamp(1.6, 4.4);
            let pel_d = (2.8 * scale).clamp(1.3, 3.6);
            hulls.push(make_segment_obb(
                pelvis,
                p0,
                p1,
                (0.45 * scale).max(0.14 * seg_len),
                (0.45 * scale).max(0.14 * seg_len),
                pel_w,
                pel_d,
            ));
        }

        // 2. Spine2
        let est_upper_arm_radius = (1.65 * scale).clamp(0.70, 2.0);
        if let Some(spine2) = get_bone("ValveBiped.Bip01_Spine2") {
            let p0 = spine2.world_position();
            let p1 = get_bone("ValveBiped.Bip01_Neck1")
                .map(|n| n.world_position())
                .unwrap_or_else(|| p0 + Vec3::new(0.0, 0.0, 9.5 * scale));
            let seg_len = p0.distance(p1);
            let max_chest_w = (0.5 * shoulder_spacing - est_upper_arm_radius - 0.65 * scale).max(1.2);
            let chest_w = (3.8 * scale).min(max_chest_w).clamp(1.2, 4.2);
            let chest_d = (3.1 * scale).clamp(1.4, 4.0);
            hulls.push(make_segment_obb(
                spine2,
                p0,
                p1,
                (0.70 * scale).max(0.12 * seg_len),
                (0.85 * scale).max(0.18 * seg_len),
                chest_w,
                chest_d,
            ));
        }

        // 3. Head1
        if let Some(head) = get_bone("ValveBiped.Bip01_Head1") {
            let p0 = head.world_position();
            let head_h = (7.0 * scale).clamp(3.8, 9.5);
            let head_r = (2.8 * scale).clamp(1.5, 3.6);
            hulls.push(make_segment_obb(
                head,
                p0,
                p0 + Vec3::new(0.0, 0.0, head_h),
                (0.65 * scale).max(0.14 * head_h),
                0.35 * scale,
                head_r,
                head_r,
            ));
        }

        // 4-11. Arms and Legs
        #[allow(clippy::too_many_arguments)]
        let mut add_limb_hull = |bone_name: &str,
                                 child_name: &str,
                                 base_radius: f32,
                                 max_radius: f32,
                                 start_frac: f32,
                                 end_frac: f32,
                                 min_gap_start: f32,
                                 min_gap_end: f32,
                                 max_inter_gap: f32| {
            let Some(b) = get_bone(bone_name) else {
                return;
            };
            let p0 = b.world_position();
            let mut p1 = get_bone(child_name)
                .map(|c| c.world_position())
                .unwrap_or_else(|| p0 + Vec3::new(0.0, 0.0, -8.0 * scale));
            let mut len = p0.distance(p1);
            if len < 1.5 {
                p1 = p0 + Vec3::new(0.0, 0.0, -4.0 * scale);
                len = p0.distance(p1);
            }
            let r = (base_radius * scale)
                .min((0.16 * len).min(max_inter_gap))
                .clamp(0.25, max_radius);
            hulls.push(make_segment_obb(
                b,
                p0,
                p1,
                (min_gap_start * scale).max(start_frac * len),
                (min_gap_end * scale).max(end_frac * len),
                r,
                r,
            ));
        };

        add_limb_hull("ValveBiped.Bip01_L_UpperArm", "ValveBiped.Bip01_L_Forearm", 1.75, 2.1, 0.22, 0.14, 1.05, 0.70, 3.0);
        add_limb_hull("ValveBiped.Bip01_L_Forearm", "ValveBiped.Bip01_L_Hand", 1.45, 1.8, 0.14, 0.10, 0.70, 0.45, 3.0);
        add_limb_hull("ValveBiped.Bip01_R_UpperArm", "ValveBiped.Bip01_R_Forearm", 1.75, 2.1, 0.22, 0.14, 1.05, 0.70, 3.0);
        add_limb_hull("ValveBiped.Bip01_R_Forearm", "ValveBiped.Bip01_R_Hand", 1.45, 1.8, 0.14, 0.10, 0.70, 0.45, 3.0);

        let max_thigh_r = (0.38 * thigh_spacing - 0.18 * scale).max(0.25);
        let max_calf_r = (0.38 * calf_spacing - 0.18 * scale).max(0.25);
        add_limb_hull("ValveBiped.Bip01_L_Thigh", "ValveBiped.Bip01_L_Calf", 2.25, 2.6, 0.19, 0.14, 1.15, 0.80, max_thigh_r);
        add_limb_hull("ValveBiped.Bip01_L_Calf", "ValveBiped.Bip01_L_Foot", 1.80, 2.1, 0.14, 0.10, 0.80, 0.50, max_calf_r);
        add_limb_hull("ValveBiped.Bip01_R_Thigh", "ValveBiped.Bip01_R_Calf", 2.25, 2.6, 0.19, 0.14, 1.15, 0.80, max_thigh_r);
        add_limb_hull("ValveBiped.Bip01_R_Calf", "ValveBiped.Bip01_R_Foot", 1.80, 2.1, 0.14, 0.10, 0.80, 0.50, max_calf_r);

        // Exact 3D OBB SAT iterative separation guarantee
        let target_gap = (0.25 * scale).max(0.18);
        const MIN_EXTENT: f32 = 0.20;
        for _ in 0..40 {
            let mut any_adjusted = false;
            for i in 0..hulls.len() {
                for j in (i + 1)..hulls.len() {
                    let (gap, sep_axis) = Self::compute_obb_sat_separation(&hulls[i], &hulls[j]);
                    if gap >= target_gap {
                        continue;
                    }
                    let needed = (target_gap - gap) + 0.04;
                    hulls[i] = shrink_hull_away_along_axis(&hulls[i], sep_axis, needed * 0.52, MIN_EXTENT);
                    hulls[j] = shrink_hull_away_along_axis(&hulls[j], -sep_axis, needed * 0.52, MIN_EXTENT);
                    any_adjusted = true;
                }
            }
            if !any_adjusted {
                break;
            }
        }

        hulls
    }

    /// Computes exact 3D OBB Separating Axis Theorem (SAT) signed distance between two hulls.
    /// Positive value = strictly separated by that distance (inches); `<= 0` = touching/overlapping.
    pub fn compute_obb_sat_separation(a: &RagdollPhysicsHull, b: &RagdollPhysicsHull) -> (f32, Vec3) {
        let d = b.center - a.center;
        let axes_a = [a.axis_x, a.axis_y, a.axis_z];
        let axes_b = [b.axis_x, b.axis_y, b.axis_z];

        let mut max_gap = f32::NEG_INFINITY;
        let mut best_axis = if d.length_squared() > 1e-8 {
            d.normalize()
        } else {
            Vec3::Z
        };

        let mut test_axis = |raw_axis: Vec3| {
            let len_sq = raw_axis.length_squared();
            if len_sq < 1e-8 {
                return;
            }
            let l = raw_axis / len_sq.sqrt();
            let proj_a = a.half_extents.x * a.axis_x.dot(l).abs()
                + a.half_extents.y * a.axis_y.dot(l).abs()
                + a.half_extents.z * a.axis_z.dot(l).abs();
            let proj_b = b.half_extents.x * b.axis_x.dot(l).abs()
                + b.half_extents.y * b.axis_y.dot(l).abs()
                + b.half_extents.z * b.axis_z.dot(l).abs();
            let dist = d.dot(l).abs();
            let gap = dist - (proj_a + proj_b);
            if gap > max_gap {
                max_gap = gap;
                best_axis = if d.dot(l) >= 0.0 { l } else { -l };
            }
        };

        for ax in axes_a {
            test_axis(ax);
        }
        for bx in axes_b {
            test_axis(bx);
        }
        for ax in axes_a {
            for bx in axes_b {
                test_axis(ax.cross(bx));
            }
        }

        (max_gap, best_axis)
    }

    /// Formats a QC `$BodyGroup` display name for Left4Neko (`left4neko.dll` v2.51.0):
    /// preserves readable Unicode, strips QC-unsafe chars, enforces leading `⭐` when
    /// `total_submodels > 2`, truncates at UTF-8 char boundaries to `<= 48` bytes, and deduplicates
    /// case-insensitively against `used_names` (stored lowercase in `used_names`).
    pub fn format_l4n_bodygroup_name(
        raw_name: Option<&str>,
        total_submodels: usize,
        fallback_index: usize,
        used_names: &mut HashSet<String>,
    ) -> String {
        let mut cleaned = String::new();
        if let Some(raw) = raw_name {
            let mut prev_space = false;
            for ch in raw.chars() {
                let v = ch as u32;
                if v < 0x20 || v == 0x7F || ch == '"' || ch == '\'' || ch == '\\' {
                    continue;
                }
                if ch.is_whitespace() {
                    if !prev_space && !cleaned.is_empty() {
                        cleaned.push(' ');
                        prev_space = true;
                    }
                    continue;
                }
                cleaned.push(ch);
                prev_space = false;
            }
        }

        let mut cleaned = cleaned.trim().to_owned();
        while let Some(rest) = cleaned.strip_prefix(Self::L4N_MULTI_OPTION_STAR_PREFIX) {
            cleaned = rest.trim_start().to_owned();
        }
        if cleaned.is_empty() {
            cleaned = format!("part_{fallback_index}");
        }

        let prefix = if total_submodels > 2 {
            Self::L4N_MULTI_OPTION_STAR_PREFIX
        } else {
            ""
        };
        let prefix_bytes = prefix.len();

        let build_candidate = |core: &str, suffix: &str| -> String {
            let suffix_bytes = suffix.len();
            let max_core_bytes = Self::MAX_L4N_BODYGROUP_NAME_UTF8_BYTES
                .saturating_sub(prefix_bytes + suffix_bytes)
                .max(1);
            let truncated_raw = truncate_utf8_by_char(core, max_core_bytes);
            let truncated_core = truncated_raw.trim_end();
            let core_final = if truncated_core.is_empty() {
                "p"
            } else {
                truncated_core
            };
            format!("{prefix}{core_final}{suffix}")
        };

        let mut candidate = build_candidate(&cleaned, "");
        let mut dup_index = 2usize;
        while !used_names.insert(candidate.to_lowercase()) {
            candidate = build_candidate(&cleaned, &format!("_{dup_index}"));
            dup_index += 1;
        }
        candidate
    }

    pub fn make_safe_identifier(raw: &str, fallback: &str) -> String {
        if raw.trim().is_empty() {
            return fallback.to_owned();
        }
        let mut sb = String::with_capacity(raw.len());
        for ch in raw.chars() {
            if ch.is_ascii_alphanumeric() || ch == '_' {
                sb.push(ch.to_ascii_lowercase());
            } else if matches!(ch, '-' | ' ' | '.') {
                sb.push('_');
            }
        }
        let s = sb.trim_matches('_');
        if s.is_empty() {
            return fallback.to_owned();
        }
        let prefixed = if s.as_bytes()[0].is_ascii_digit() {
            format!("p_{s}")
        } else {
            s.to_owned()
        };
        if prefixed.len() > 32 {
            prefixed[..32].to_owned()
        } else {
            prefixed
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn export_flex_head_or_fallback(
    part: &RetargetedMeshPart,
    bones: &[SmdBone],
    output_dir: &Path,
    material_safe_names: &HashMap<i32, String>,
    split_for_studio_mdl: bool,
    generate_outline: bool,
    outline_width_inches: f32,
    reserved_base_materials: &HashSet<String>,
    always_triangles: &mut Vec<SmdTriangle>,
    manifest: &mut SmdExportManifest,
    front_culled_materials: &HashSet<i32>,
) -> io::Result<()> {
    let mut flex_vertex_set: HashSet<usize> = HashSet::new();
    for ch in &part.flex_channels {
        for &vi in &ch.vertex_indices {
            flex_vertex_set.insert(vi);
        }
    }

    if flex_vertex_set.is_empty() {
        collect_triangles(
            part,
            material_safe_names,
            always_triangles,
            generate_outline,
            outline_width_inches,
            front_culled_materials,
        );
        return Ok(());
    }

    let mut total_base_verts = 0usize;
    let mut flex_submesh_set: HashSet<usize> = HashSet::new();
    let mut flex_submesh_tris = 0usize;

    for (sm_idx, sm) in part.sub_meshes.iter().enumerate() {
        if front_culled_materials.contains(&sm.material_index) {
            continue;
        }
        let end = (sm.start_vertex + sm.vertex_count).min(part.vertices.len());
        let valid = end.saturating_sub(sm.start_vertex);
        let sm_tris = valid / 3;
        total_base_verts += sm_tris * 3;

        let sm_has_flex = (sm.start_vertex..end).any(|i| flex_vertex_set.contains(&i));
        if sm_has_flex {
            flex_submesh_set.insert(sm_idx);
            flex_submesh_tris += sm_tris;
        }
    }

    let needs_spill = total_base_verts > SmdWriter::MAX_TRIANGLES_PER_BODY_MODEL_CHUNK * 3;
    let isolate_flex_submeshes_only =
        needs_spill && flex_submesh_tris <= SmdWriter::MAX_TRIANGLES_PER_MATERIAL_CHUNK;
    let isolate_flex_triangles_only = needs_spill && !isolate_flex_submeshes_only;
    let allow_outline = generate_outline
        && outline_width_inches > 0.005
        && part.flex_channels.is_empty()
        && !is_outline_excluded_part(&part.name);

    let mut head_flex_tris: Vec<SmdTriangle> = Vec::new();
    let mut head_exported_vert_indices: Vec<usize> = Vec::new();

    for (sm_idx, sm) in part.sub_meshes.iter().enumerate() {
        if front_culled_materials.contains(&sm.material_index) {
            continue;
        }
        let mat_name = resolve_submesh_material_name(sm.material_index, material_safe_names);
        let mat_excluded = is_outline_excluded_part(&mat_name);
        let sm_in_flex = flex_submesh_set.contains(&sm_idx);
        let end = (sm.start_vertex + sm.vertex_count).min(part.vertices.len());
        let mut i = sm.start_vertex;
        while i + 2 < end {
            let v0 = part.vertices[i];
            let v1 = part.vertices[i + 1];
            let v2 = part.vertices[i + 2];

            let keep_in_head_flex = !needs_spill
                || (isolate_flex_submeshes_only && sm_in_flex)
                || (isolate_flex_triangles_only
                    && (flex_vertex_set.contains(&i)
                        || flex_vertex_set.contains(&(i + 1))
                        || flex_vertex_set.contains(&(i + 2))));

            if keep_in_head_flex {
                head_flex_tris.push((mat_name.clone(), v0, v1, v2));
                head_exported_vert_indices.push(i);
                head_exported_vert_indices.push(i + 1);
                head_exported_vert_indices.push(i + 2);
            } else {
                always_triangles.push((mat_name.clone(), v0, v1, v2));
            }

            if allow_outline && !mat_excluded {
                always_triangles.push((
                    "outline_hull".to_owned(),
                    extrude_outline_vertex(v0, outline_width_inches),
                    extrude_outline_vertex(v2, outline_width_inches),
                    extrude_outline_vertex(v1, outline_width_inches),
                ));
            }
            i += 3;
        }
    }

    if head_flex_tris.is_empty() {
        return Ok(());
    }

    let vta_name = "expressions.vta".to_owned();
    let vta_path = output_dir.join(&vta_name);
    let frames = VtaWriter::write(&vta_path, bones, part, Some(&head_exported_vert_indices))?;
    if frames.is_empty() {
        always_triangles.extend(head_flex_tris);
        return Ok(());
    }

    let head_smd_name = "head_flex.smd".to_owned();
    let chunked_head_tris = chunk_triangles_by_material(
        &head_flex_tris,
        reserved_base_materials,
        &mut manifest.derived_material_aliases,
    );
    SmdWriter::write_mesh_smd(&output_dir.join(&head_smd_name), bones, &chunked_head_tris)?;

    manifest.head_flex_smd = Some(head_smd_name.clone());
    manifest.expressions_vta = Some(vta_name);
    manifest.flex_frames.extend(frames);
    manifest.total_exported_triangles += head_flex_tris.len();

    if split_for_studio_mdl && head_flex_tris.len() * 3 > SmdWriter::STUDIO_MDL_MAX_VERTICES_PER_CHUNK
    {
        manifest.warnings.push(format!(
            "Facial flex head SMD '{}' has {} triangles ({} corner vertices), which may exceed stock studiomdl single-SMD limit. Consider nekomdl.exe if compilation fails.",
            head_smd_name,
            head_flex_tris.len(),
            head_flex_tris.len() * 3
        ));
    }

    Ok(())
}

fn resolve_submesh_material_name(
    material_index: i32,
    material_safe_names: &HashMap<i32, String>,
) -> String {
    material_safe_names
        .get(&material_index)
        .cloned()
        .unwrap_or_else(|| "default_mat".to_owned())
}

fn collect_triangles(
    part: &RetargetedMeshPart,
    material_safe_names: &HashMap<i32, String>,
    target: &mut Vec<SmdTriangle>,
    generate_outline: bool,
    outline_width_inches: f32,
    front_culled_materials: &HashSet<i32>,
) {
    let allow_outline = generate_outline
        && outline_width_inches > 0.005
        && part.flex_channels.is_empty()
        && !is_outline_excluded_part(&part.name);

    for sm in &part.sub_meshes {
        if front_culled_materials.contains(&sm.material_index) {
            continue;
        }
        let mat_name = resolve_submesh_material_name(sm.material_index, material_safe_names);
        let mat_excluded = is_outline_excluded_part(&mat_name);
        let end = (sm.start_vertex + sm.vertex_count).min(part.vertices.len());
        let mut i = sm.start_vertex;
        while i + 2 < end {
            let v0 = part.vertices[i];
            let v1 = part.vertices[i + 1];
            let v2 = part.vertices[i + 2];
            target.push((mat_name.clone(), v0, v1, v2));
            if allow_outline && !mat_excluded {
                target.push((
                    "outline_hull".to_owned(),
                    extrude_outline_vertex(v0, outline_width_inches),
                    extrude_outline_vertex(v2, outline_width_inches),
                    extrude_outline_vertex(v1, outline_width_inches),
                ));
            }
            i += 3;
        }
    }
}

fn is_outline_excluded_part(name: &str) -> bool {
    let lower = name.to_ascii_lowercase();
    const KEYWORDS: &[&str] = &[
        "eye", "lash", "brow", "mouth", "teeth", "tongue", "blush", "face", "head", "skin",
        "nose", "cheek", "lip", "ear",
    ];
    KEYWORDS.iter().any(|kw| lower.contains(kw))
}

fn extrude_outline_vertex(v: RetargetedVertex, width: f32) -> RetargetedVertex {
    let n = if v.normal.length_squared() > 1e-6 {
        v.normal.normalize()
    } else {
        Vec3::Z
    };
    RetargetedVertex {
        position: v.position + n * width,
        normal: -n,
        ..v
    }
}

fn write_header_and_skeleton<W: Write>(w: &mut W, bones: &[SmdBone]) -> io::Result<()> {
    writeln!(w, "version 1")?;
    writeln!(w, "nodes")?;
    for b in bones {
        writeln!(w, "  {} \"{}\" {}", b.id, b.name, b.parent_id)?;
    }
    writeln!(w, "end")?;
    writeln!(w, "skeleton")?;
    writeln!(w, "  time 0")?;
    for b in bones {
        let p = b.local_position;
        let r = b.local_rotation_euler;
        writeln!(
            w,
            "    {} {:.6} {:.6} {:.6} {:.6} {:.6} {:.6}",
            b.id, p.x, p.y, p.z, r.x, r.y, r.z
        )?;
    }
    writeln!(w, "end")
}

fn write_vertex<W: Write>(w: &mut W, v: &RetargetedVertex) -> io::Result<()> {
    let (links, w0, w1, w2) = v.normalized_weights();
    let p = v.position;
    let n = v.normal;
    let uv = v.uv;
    if links <= 1 {
        writeln!(
            w,
            "  {} {:.6} {:.6} {:.6} {:.6} {:.6} {:.6} {:.6} {:.6} 1 {} 1.000000",
            v.bone0, p.x, p.y, p.z, n.x, n.y, n.z, uv.x, uv.y, v.bone0
        )
    } else if links == 2 {
        writeln!(
            w,
            "  {} {:.6} {:.6} {:.6} {:.6} {:.6} {:.6} {:.6} {:.6} 2 {} {:.6} {} {:.6}",
            v.bone0, p.x, p.y, p.z, n.x, n.y, n.z, uv.x, uv.y, v.bone0, w0, v.bone1, w1
        )
    } else {
        writeln!(
            w,
            "  {} {:.6} {:.6} {:.6} {:.6} {:.6} {:.6} {:.6} {:.6} 3 {} {:.6} {} {:.6} {} {:.6}",
            v.bone0,
            p.x,
            p.y,
            p.z,
            n.x,
            n.y,
            n.z,
            uv.x,
            uv.y,
            v.bone0,
            w0,
            v.bone1,
            w1,
            v.bone2,
            w2
        )
    }
}

fn make_segment_obb(
    bone: &SmdBone,
    p0: Vec3,
    p1: Vec3,
    mut inset_start: f32,
    mut inset_end: f32,
    half_width_x: f32,
    half_depth_y: f32,
) -> RagdollPhysicsHull {
    let delta = p1 - p0;
    let len = delta.length();
    let seg_dir = if len > 1e-4 { delta / len } else { Vec3::Z };

    let max_inset = (len - 1.0).max(0.0);
    let total_inset = inset_start + inset_end;
    if total_inset > max_inset && total_inset > 1e-5 {
        let ratio = max_inset / total_inset;
        inset_start *= ratio;
        inset_end *= ratio;
    }

    let a = p0 + seg_dir * inset_start;
    let b = p1 - seg_dir * inset_end;
    let center = 0.5 * (a + b);
    let seg_vec = b - a;

    // In column-vector glam::Mat4 (exact transpose of C# Matrix4x4), the bone's local X/Y/Z axes
    // in world space are columns x_axis, y_axis, z_axis of extract_rotation_matrix(world_matrix).
    let rot = math::extract_rotation_matrix(bone.world_matrix);
    let mut bx = rot.x_axis.truncate();
    let mut by = rot.y_axis.truncate();
    let mut bz = rot.z_axis.truncate();

    if bx.length_squared() < 1e-6 || by.length_squared() < 1e-6 || bz.length_squared() < 1e-6 {
        let ref_lateral = if seg_dir.dot(Vec3::X).abs() < 0.85 {
            Vec3::X
        } else {
            Vec3::Y
        };
        by = seg_dir.cross(ref_lateral).normalize();
        bx = by.cross(seg_dir).normalize();
        bz = seg_dir;
    } else {
        bx = bx.normalize();
        by = by.normalize();
        bz = bz.normalize();
        if bx.cross(by).dot(bz) < 0.0 {
            bz = -bz;
        }
    }

    let dot_x = seg_dir.dot(bx).abs();
    let dot_y = seg_dir.dot(by).abs();
    let dot_z = seg_dir.dot(bz).abs();

    let w_half = half_width_x.max(0.25);
    let d_half = half_depth_y.max(0.25);

    let (hx, hy, hz) = if dot_x >= dot_y && dot_x >= dot_z {
        let hx = (0.5 * seg_vec.dot(bx).abs()).max(0.45);
        if by.dot(Vec3::X).abs() >= bz.dot(Vec3::X).abs() {
            (hx, w_half, d_half)
        } else {
            (hx, d_half, w_half)
        }
    } else if dot_y >= dot_z {
        let hy = (0.5 * seg_vec.dot(by).abs()).max(0.45);
        if bx.dot(Vec3::X).abs() >= bz.dot(Vec3::X).abs() {
            (w_half, hy, d_half)
        } else {
            (d_half, hy, w_half)
        }
    } else {
        let hz = (0.5 * seg_vec.dot(bz).abs()).max(0.45);
        if bx.dot(Vec3::X).abs() >= by.dot(Vec3::X).abs() {
            (w_half, d_half, hz)
        } else {
            (d_half, w_half, hz)
        }
    };

    RagdollPhysicsHull {
        bone_id: bone.id,
        bone_name: bone.name.clone(),
        center,
        axis_x: bx,
        axis_y: by,
        axis_z: bz,
        half_extents: Vec3::new(hx, hy, hz),
    }
}

fn shrink_hull_away_along_axis(
    h: &RagdollPhysicsHull,
    toward_neighbor_dir: Vec3,
    trim_distance: f32,
    min_half_extent: f32,
) -> RagdollPhysicsHull {
    let axes = [h.axis_x, h.axis_y, h.axis_z];
    let mut extents = [h.half_extents.x, h.half_extents.y, h.half_extents.z];
    let dots = [
        h.axis_x.dot(toward_neighbor_dir),
        h.axis_y.dot(toward_neighbor_dir),
        h.axis_z.dot(toward_neighbor_dir),
    ];

    let mut order = [0usize, 1, 2];
    if dots[order[1]].abs() > dots[order[0]].abs() {
        order.swap(0, 1);
    }
    if dots[order[2]].abs() > dots[order[1]].abs() {
        order.swap(1, 2);
    }
    if dots[order[1]].abs() > dots[order[0]].abs() {
        order.swap(0, 1);
    }

    let mut center = h.center;
    let mut remaining = trim_distance;

    for idx in order {
        if remaining <= 1e-4 {
            break;
        }
        let abs_dot = dots[idx].abs();
        if abs_dot < 0.15 {
            continue;
        }
        let max_face_trim = ((extents[idx] - min_half_extent) * 2.0).max(0.0);
        if max_face_trim <= 1e-5 {
            continue;
        }
        let req_face_trim = remaining / abs_dot;
        let applied_face_trim = req_face_trim.min(max_face_trim);
        let half_trim = applied_face_trim * 0.5;
        let sign = if dots[idx] >= 0.0 { 1.0 } else { -1.0 };

        extents[idx] = (extents[idx] - half_trim).max(min_half_extent);
        center -= axes[idx] * (sign * half_trim);
        remaining -= applied_face_trim * abs_dot;
    }

    RagdollPhysicsHull {
        center,
        half_extents: Vec3::new(extents[0], extents[1], extents[2]),
        ..h.clone()
    }
}

fn append_obb_hull(tris: &mut Vec<SmdTriangle>, h: &RagdollPhysicsHull) {
    let u = h.axis_x * h.half_extents.x;
    let v = h.axis_y * h.half_extents.y;
    let w = h.axis_z * h.half_extents.z;
    let a = h.center - w;
    let b = h.center + w;

    let c = [
        a - u - v,
        a + u - v,
        a + u + v,
        a - u + v,
        b - u - v,
        b + u - v,
        b + u + v,
        b - u + v,
    ];

    const FACES: [[usize; 3]; 12] = [
        [0, 2, 1],
        [0, 3, 2],
        [4, 5, 6],
        [4, 6, 7],
        [0, 1, 5],
        [0, 5, 4],
        [1, 2, 6],
        [1, 6, 5],
        [2, 3, 7],
        [2, 7, 6],
        [3, 0, 4],
        [3, 4, 7],
    ];

    for face in FACES {
        let p0 = c[face[0]];
        let p1 = c[face[1]];
        let p2 = c[face[2]];
        let raw_n = (p1 - p0).cross(p2 - p0);
        let n = if raw_n.length_squared() > 1e-8 {
            raw_n.normalize()
        } else {
            Vec3::Z
        };
        let mk = |p: Vec3| RetargetedVertex {
            position: p,
            normal: n,
            uv: Vec2::ZERO,
            bone0: h.bone_id,
            bone1: 0,
            bone2: 0,
            weight0: 1.0,
            weight1: 0.0,
            weight2: 0.0,
            link_count: 1,
        };
        tris.push(("phys".to_owned(), mk(p0), mk(p1), mk(p2)));
    }
}

fn chunk_triangles_by_material(
    triangles: &[SmdTriangle],
    reserved_base_materials: &HashSet<String>,
    derived_material_aliases: &mut HashMap<String, String>,
) -> Vec<SmdTriangle> {
    let mut states: HashMap<String, MaterialChunkState> = HashMap::new();
    let mut result: Vec<SmdTriangle> = Vec::with_capacity(triangles.len());

    for (base_mat_name, v0, v1, v2) in triangles {
        let key = base_mat_name.to_ascii_lowercase();
        let state = states
            .entry(key)
            .or_insert_with(|| MaterialChunkState::new(base_mat_name.clone()));

        let k0 = VertexKey::from(v0);
        let k1 = VertexKey::from(v1);
        let k2 = VertexKey::from(v2);

        let mut added_verts = 0usize;
        if !state.unique_vertices.contains(&k0) {
            added_verts += 1;
        }
        if k1 != k0 && !state.unique_vertices.contains(&k1) {
            added_verts += 1;
        }
        if k2 != k0 && k2 != k1 && !state.unique_vertices.contains(&k2) {
            added_verts += 1;
        }

        if state.triangle_count > 0
            && (state.triangle_count + 1 > SmdWriter::MAX_TRIANGLES_PER_MATERIAL_CHUNK
                || state.unique_vertices.len() + added_verts
                    > SmdWriter::MAX_UNIQUE_VERTICES_PER_MATERIAL_CHUNK)
        {
            state.chunk_index += 1;
            state.triangle_count = 0;
            state.unique_vertices.clear();
            state.current_material_name = build_derived_material_name(
                &state.base_material_name,
                state.chunk_index,
                reserved_base_materials,
                derived_material_aliases,
            );
            derived_material_aliases.insert(
                state.current_material_name.clone(),
                state.base_material_name.clone(),
            );
        }

        state.triangle_count += 1;
        state.unique_vertices.insert(k0);
        state.unique_vertices.insert(k1);
        state.unique_vertices.insert(k2);
        result.push((state.current_material_name.clone(), *v0, *v1, *v2));
    }

    result
}

fn build_derived_material_name(
    base_material_name: &str,
    chunk_index: usize,
    reserved_base_materials: &HashSet<String>,
    derived_material_aliases: &HashMap<String, String>,
) -> String {
    let safe_base = SmdWriter::make_safe_identifier(base_material_name, "mat");
    let suffix = format!("_chunk{chunk_index}");
    let prefix = if safe_base.len() + suffix.len() > SmdWriter::MAX_DERIVED_MATERIAL_NAME_LENGTH {
        &safe_base[..SmdWriter::MAX_DERIVED_MATERIAL_NAME_LENGTH
            .saturating_sub(suffix.len())
            .max(1)]
    } else {
        &safe_base
    };
    let mut candidate = format!("{prefix}{suffix}");

    let is_conflict = |cand: &str, aliases: &HashMap<String, String>| -> bool {
        if reserved_base_materials.contains(&cand.to_ascii_lowercase()) {
            return true;
        }
        aliases
            .iter()
            .find(|(k, _)| k.eq_ignore_ascii_case(cand))
            .is_some_and(|(_, existing_base)| !existing_base.eq_ignore_ascii_case(base_material_name))
    };

    let mut disambig = 1usize;
    while is_conflict(&candidate, derived_material_aliases) {
        let alt_suffix = format!("_chunk{chunk_index}_{disambig}");
        disambig += 1;
        let alt_prefix =
            if safe_base.len() + alt_suffix.len() > SmdWriter::MAX_DERIVED_MATERIAL_NAME_LENGTH {
                &safe_base[..SmdWriter::MAX_DERIVED_MATERIAL_NAME_LENGTH
                    .saturating_sub(alt_suffix.len())
                    .max(1)]
            } else {
                &safe_base
            };
        candidate = format!("{alt_prefix}{alt_suffix}");
    }

    candidate
}

fn truncate_utf8_by_char(text: &str, max_utf8_bytes: usize) -> String {
    if text.is_empty() || max_utf8_bytes == 0 {
        return String::new();
    }
    let mut out = String::with_capacity(text.len().min(max_utf8_bytes));
    let mut used = 0usize;
    for ch in text.chars() {
        let len = ch.len_utf8();
        if used + len > max_utf8_bytes {
            break;
        }
        out.push(ch);
        used += len;
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::embedded::SurvivorCatalog;
    use crate::exporters::RetargetedSubMesh;
    use crate::models::SurvivorId;

    fn make_dummy_triangle(idx: usize, bone_id: i32) -> [RetargetedVertex; 3] {
        let base = idx as f32 * 0.01;
        let mk = |dx: f32, dy: f32| RetargetedVertex {
            position: Vec3::new(base + dx, dy, 10.0),
            normal: Vec3::Z,
            uv: Vec2::new(dx, dy),
            bone0: bone_id,
            bone1: bone_id + 1,
            bone2: bone_id + 2,
            weight0: 2.0, // intentionally unnormalized -> should normalize to 0.5 / 0.25 / 0.25
            weight1: 1.0,
            weight2: 1.0,
            link_count: 3,
        };
        [mk(0.0, 0.0), mk(0.1, 0.0), mk(0.0, 0.1)]
    }

    #[test]
    fn smd_writer_splits_body_chunks_at_4500_tris_and_normalizes_weights() {
        let temp_dir = std::env::temp_dir().join(format!(
            "manikin_smd_chunk_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&temp_dir);

        let mut model = RetargetedModel::for_survivor(SurvivorId::Zoey);
        model.reference_skeleton = SurvivorCatalog::load_reference_skeleton(SurvivorId::Zoey);
        model.proportion_skeleton = model.reference_skeleton.clone();

        // 5,000 triangles -> splits into body_part0.smd (4,500) + body_part1.smd (500)
        let mut part = RetargetedMeshPart::default();
        part.name = "Dress".to_owned();
        part.vertices.reserve(5_000 * 3);
        for i in 0..5_000 {
            part.vertices.extend_from_slice(&make_dummy_triangle(i, 0));
        }
        part.sub_meshes.push(RetargetedSubMesh {
            material_index: 0,
            start_vertex: 0,
            vertex_count: 5_000 * 3,
        });
        model.mesh_parts.push(part);

        let mut mat_names = HashMap::new();
        mat_names.insert(0, "dress_mat".to_owned());

        let manifest = SmdWriter::export_all(&model, &temp_dir, &mat_names, true, false, 0.0)
            .expect("export smd");
        assert_eq!(manifest.always_visible_chunks.len(), 2);
        assert_eq!(manifest.always_visible_chunks[0], "body_part0.smd");
        assert_eq!(manifest.always_visible_chunks[1], "body_part1.smd");
        assert_eq!(manifest.total_exported_triangles, 5_000);

        let part0 = fs::read_to_string(temp_dir.join("body_part0.smd")).unwrap();
        assert!(part0.starts_with("version 1\n"));
        // Verify weights (2, 1, 1) normalized to 0.500000, 0.250000, 0.250000
        assert!(part0.contains("3 0 0.500000 1 0.250000 2 0.250000"));

        let _ = fs::remove_dir_all(&temp_dir);
    }

    #[test]
    fn smd_material_chunking_splits_at_8500_triangles() {
        let mut tris = Vec::with_capacity(9_000);
        for i in 0..9_000 {
            let v = RetargetedVertex {
                position: Vec3::new((i % 20) as f32, (i / 20) as f32, 0.0),
                normal: Vec3::Z,
                bone0: 0,
                weight0: 1.0,
                link_count: 1,
                ..Default::default()
            };
            tris.push(("body_mat".to_owned(), v, v, v));
        }

        let mut reserved = HashSet::new();
        reserved.insert("body_mat".to_owned());
        let mut aliases = HashMap::new();
        let chunked = chunk_triangles_by_material(&tris, &reserved, &mut aliases);
        assert_eq!(chunked.len(), 9_000);
        assert_eq!(chunked[0].0, "body_mat");
        assert_eq!(chunked[8_499].0, "body_mat");
        assert_eq!(chunked[8_500].0, "body_mat_chunk2");
        assert_eq!(aliases.get("body_mat_chunk2").map(String::as_str), Some("body_mat"));
    }

    #[test]
    fn ragdoll_physics_hulls_have_strict_sat_separation_across_all_8_survivors() {
        for kind in SurvivorId::ALL {
            let bones = SurvivorCatalog::load_reference_skeleton(kind);
            let hulls = SmdWriter::build_ragdoll_physics_hulls(&bones);
            assert_eq!(hulls.len(), 11, "expected 11 ragdoll hulls for {kind:?}");
            for i in 0..hulls.len() {
                for j in (i + 1)..hulls.len() {
                    let (gap, _) = SmdWriter::compute_obb_sat_separation(&hulls[i], &hulls[j]);
                    assert!(
                        gap > 0.05,
                        "{kind:?}: hulls {} and {} overlap/touch (gap={gap})",
                        hulls[i].bone_name,
                        hulls[j].bone_name
                    );
                }
            }
        }
    }

    #[test]
    fn l4n_bodygroup_name_enforces_star_prefix_and_48_byte_limit() {
        let mut used = HashSet::new();
        let single = SmdWriter::format_l4n_bodygroup_name(Some("⭐帽子"), 2, 0, &mut used);
        assert_eq!(single, "帽子");

        let multi = SmdWriter::format_l4n_bodygroup_name(Some("发型切换"), 3, 1, &mut used);
        assert!(multi.starts_with(SmdWriter::L4N_MULTI_OPTION_STAR_PREFIX));
        assert!(multi.len() <= SmdWriter::MAX_L4N_BODYGROUP_NAME_UTF8_BYTES);

        let long = SmdWriter::format_l4n_bodygroup_name(Some(&"超长中文饰品名称".repeat(4)), 4, 2, &mut used);
        assert!(long.starts_with(SmdWriter::L4N_MULTI_OPTION_STAR_PREFIX));
        assert!(long.len() <= SmdWriter::MAX_L4N_BODYGROUP_NAME_UTF8_BYTES);
    }
}
