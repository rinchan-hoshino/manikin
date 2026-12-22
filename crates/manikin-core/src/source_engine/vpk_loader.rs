//! End-to-end compiled L4D2 survivor character `.vpk` & directory loader.
//!
//! Loads compiled Source Engine survivor packages directly from `.mdl` + `.vvd` +
//! `.dx90.vtx`/`.dx80.vtx`/`.sw.vtx` + `.vmt` + `.vtf` + optional `$proportiontrick`
//! companion `.mdl` + optional compiled 1P `v_arms` `.mdl` into an [`AvatarPreviewData`]
//! with 3-weight LBS skinning, procedural bones (`QuatInterp`/`AxisInterp`/`JiggleBone`),
//! VTF-decoded `RGBA8888` textures, and embedded MDL facial flexes.

use std::collections::{HashMap, HashSet, VecDeque};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Arc;

use glam::{Mat4, Vec2, Vec3, Vec4};

use crate::embedded::SurvivorCatalog;
use crate::exporters::{
    RetargetedFlexChannel, RetargetedMeshPart, RetargetedModel, RetargetedSubMesh, RetargetedVertex,
};
use crate::models::{
    AvatarMaterial, MaterialAlphaMode, MaterialCullMode, PartExportMode, SmdBone, SurvivorId,
    SurvivorTemplateInfo,
};

use super::mdl_reader::{
    parse_mdl_body_parts, parse_skin_ref_table, parse_vvd_lod0_vertices, MdlBodyPartDesc,
    SourceBonePose, SourceMdlArchive, SourceMdlBone, StudioJiggleFlags, VvdSkinnedVertex,
};
use super::vmt_parser::{SourceVmtMaterial, SourceVmtParser};
use super::vpk_reader::SourceVpkReader;
use super::vtf_reader::{DecodedVtfTexture, SourceVtfReader};
use super::SourceEngineError;

/// Survivor model entry discovered inside a compiled L4D2 `.vpk` package.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CompiledSurvivorEntry {
    pub mdl_relative_path: String,
    pub survivor_kind: Option<SurvivorId>,
    pub display_name: String,
}

/// GPU-ready preview vertex (Source Engine Z-up inches, OpenGL V-up UVs).
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct PreviewVertex {
    pub position: Vec3,
    pub normal: Vec3,
    pub uv: Vec2,
}

/// Contiguous vertex range in a [`PreviewMeshPart`] bound to one material index.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct PreviewSubMesh {
    pub material_index: i32,
    pub start_vertex: usize,
    pub vertex_count: usize,
}

/// GPU-ready preview mesh part with bodygroup / submodel metadata.
#[derive(Debug, Clone)]
pub struct PreviewMeshPart {
    pub name: String,
    pub export_mode: PartExportMode,
    pub body_part_index: i32,
    pub body_part_name: String,
    pub sub_model_index: i32,
    pub sub_model_name: String,
    pub default_active: bool,
    pub geometry_version: i32,
    pub vertices: Vec<PreviewVertex>,
    pub sub_meshes: Vec<PreviewSubMesh>,
}

impl PreviewMeshPart {
    #[inline]
    pub fn triangle_count(&self) -> usize {
        self.vertices.len() / 3
    }
}

/// Lightweight skeleton bone summary for viewport bone overlay rendering.
#[derive(Debug, Clone, PartialEq)]
pub struct PreviewBone {
    pub id: i32,
    pub parent_id: i32,
    pub name: String,
    pub world_position: Vec3,
    pub is_jiggle_bone: bool,
    pub is_core_valve_bone: bool,
}

/// GPU-ready preview material carrying decoded `RGBA8888` albedo + optional `$lightwarptexture`.
#[derive(Debug, Clone)]
pub struct PreviewMaterial {
    pub index: i32,
    pub name: String,
    pub base_color: Vec4,
    pub encoded_texture_bytes: Option<Vec<u8>>,
    /// Optional pre-decoded `RGBA8888` pixels (`texture_width * texture_height * 4`) from VTF.
    pub decoded_rgba_bytes: Option<Vec<u8>>,
    pub texture_width: usize,
    pub texture_height: usize,
    pub force_alpha_test: bool,
    pub alpha_mode: MaterialAlphaMode,
    pub alpha_cutoff: f32,
    pub render_queue: i32,
    pub cull_mode: MaterialCullMode,
    pub is_additive: bool,
    pub is_self_illum: bool,
    pub is_compiled_vmt: bool,
    pub lightwarp_texture_path: Option<String>,
    /// Optional pre-decoded `RGBA8888` pixels of `$lightwarptexture`.
    pub lightwarp_rgba_bytes: Option<Vec<u8>>,
    pub lightwarp_width: usize,
    pub lightwarp_height: usize,
    pub bump_map_texture_path: Option<String>,
    pub source_vmt: Option<SourceVmtMaterial>,
    pub has_explicit_unity_material: bool,
}

impl Default for PreviewMaterial {
    fn default() -> Self {
        Self {
            index: 0,
            name: String::new(),
            base_color: Vec4::ONE,
            encoded_texture_bytes: None,
            decoded_rgba_bytes: None,
            texture_width: 0,
            texture_height: 0,
            force_alpha_test: false,
            alpha_mode: MaterialAlphaMode::Opaque,
            alpha_cutoff: 0.5,
            render_queue: -1,
            cull_mode: MaterialCullMode::Off,
            is_additive: false,
            is_self_illum: false,
            is_compiled_vmt: false,
            lightwarp_texture_path: None,
            lightwarp_rgba_bytes: None,
            lightwarp_width: 0,
            lightwarp_height: 0,
            bump_map_texture_path: None,
            source_vmt: None,
            has_explicit_unity_material: false,
        }
    }
}

/// Retargeted or compiled MDL preview bundle ready for 3D viewport rendering & Stage 2D-2 animation.
/// Coordinates are in Source Engine Z-Up Inches (grounded at `Z = 0`, facing `+Y`).
#[derive(Debug, Clone)]
pub struct AvatarPreviewData {
    pub avatar_name: String,
    pub target_survivor: SurvivorId,
    pub parts: Vec<PreviewMeshPart>,
    pub viewmodel_arms_part: Option<PreviewMeshPart>,
    pub bones: Vec<PreviewBone>,
    pub reference_bones: Vec<PreviewBone>,
    pub materials: Vec<PreviewMaterial>,
    pub bounds_min: Vec3,
    pub bounds_max: Vec3,
    pub original_bone_count: usize,
    pub final_bone_count: usize,
    pub total_triangles: usize,
    pub auto_arm_fold_applied_deg: f32,
    pub auto_ground_offset_inches: f32,
    pub auto_height_scale_applied: f32,
    /// When true (compiled true-MDL mode), skinning uses Source-exact 3-weight LBS instead of DQS.
    pub use_linear_blend_skinning: bool,
    pub is_compiled_mdl_preview: bool,
    pub compiled_vpk_path: Option<PathBuf>,
    pub compiled_mdl_relative_path: Option<String>,
    pub compiled_mdl_bones: Option<Vec<SourceMdlBone>>,
    /// Retained parsed compiled `.mdl` archive for 1:1 sequence routing & `$IncludeModel` evaluation.
    pub compiled_mdl_archive: Option<Arc<SourceMdlArchive>>,
    pub proportion_predelta_map: Option<HashMap<String, SourceBonePose>>,
    pub retargeted_model: Option<RetargetedModel>,
    pub warnings: Vec<String>,
}

/// Converts a [`RetargetedMeshPart`] into a GPU-ready [`PreviewMeshPart`].
pub fn build_preview_mesh_part(part: &RetargetedMeshPart, geometry_version: i32) -> PreviewMeshPart {
    let vertices: Vec<PreviewVertex> = part
        .vertices
        .iter()
        .map(|rv| PreviewVertex {
            position: rv.position,
            normal: rv.normal,
            uv: rv.uv,
        })
        .collect();
    let sub_meshes: Vec<PreviewSubMesh> = part
        .sub_meshes
        .iter()
        .map(|sm| PreviewSubMesh {
            material_index: sm.material_index,
            start_vertex: sm.start_vertex,
            vertex_count: sm.vertex_count,
        })
        .collect();

    PreviewMeshPart {
        name: part.name.clone(),
        export_mode: part.export_mode,
        body_part_index: part.body_part_index,
        body_part_name: part.body_part_name.clone(),
        sub_model_index: part.sub_model_index,
        sub_model_name: part.sub_model_name.clone(),
        default_active: part.default_active,
        geometry_version,
        vertices,
        sub_meshes,
    }
}

/// End-to-end compiled L4D2 survivor character `.vpk` and loose directory loader.
pub struct CompiledCharacterVpkLoader;

impl CompiledCharacterVpkLoader {
    /// Lists all compiled L4D2 survivor `.mdl` entries found inside `vpk_path`.
    pub fn list_survivors_in_vpk(vpk_path: &Path) -> Vec<CompiledSurvivorEntry> {
        if !vpk_path.is_file() {
            return Vec::new();
        }
        let entries = SourceVpkReader::list_entries(vpk_path);
        let mut result = Vec::new();
        for entry in entries {
            if !is_survivor_character_mdl(&entry) {
                continue;
            }
            let kind = Self::infer_survivor_kind_from_path(Some(&entry));
            let file_name = Path::new(&entry)
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or(&entry);
            let display_name = match kind {
                Some(k) => format!("{} ({file_name})", SurvivorCatalog::get(k).display_name),
                None => file_name.to_owned(),
            };
            result.push(CompiledSurvivorEntry {
                mdl_relative_path: entry,
                survivor_kind: kind,
                display_name,
            });
        }
        result
    }

    /// Loads a compiled L4D2 character `.vpk` (optionally paired with an external `*materials*.vpk`)
    /// into a ready-to-preview [`AvatarPreviewData`].
    pub fn load_from_vpk(
        vpk_path: &Path,
        mdl_relative_path: Option<&str>,
        external_materials_vpk_path: Option<&Path>,
    ) -> Result<AvatarPreviewData, SourceEngineError> {
        if !vpk_path.is_file() {
            return Err(SourceEngineError::NotFound(format!(
                "Compiled VPK not found: '{}'",
                vpk_path.display()
            )));
        }

        let survivors = Self::list_survivors_in_vpk(vpk_path);
        let all_vpk_entries = SourceVpkReader::list_entries(vpk_path);
        let mut target_mdl = if let Some(explicit) = mdl_relative_path.filter(|s| !s.trim().is_empty())
        {
            explicit.replace('\\', "/").trim_start_matches('/').to_owned()
        } else if let Some(first) = survivors.first() {
            first.mdl_relative_path.clone()
        } else {
            all_vpk_entries
                .iter()
                .find(|e| {
                    let lower = e.to_ascii_lowercase();
                    lower.ends_with(".mdl")
                        && !lower.contains("manikin_prop_")
                        && !lower.contains("v_arms")
                })
                .cloned()
                .ok_or_else(|| {
                    SourceEngineError::InvalidData(format!(
                        "No character .mdl found inside VPK '{}'",
                        vpk_path.display()
                    ))
                })?
        };

        let mut vpk_search_list: Vec<PathBuf> = vec![vpk_path.to_path_buf()];
        if let Some(ext_mat) = external_materials_vpk_path.filter(|p| p.is_file()) {
            vpk_search_list.push(ext_mat.to_path_buf());
        } else if let Some(dir) = vpk_path.parent().filter(|d| d.is_dir()) {
            if let Ok(rd) = fs::read_dir(dir) {
                for entry in rd.flatten() {
                    let p = entry.path();
                    if !p.is_file() || p == vpk_path {
                        continue;
                    }
                    let fname = p
                        .file_name()
                        .and_then(|s| s.to_str())
                        .unwrap_or("")
                        .to_ascii_lowercase();
                    if fname.contains("materials") && fname.ends_with(".vpk") {
                        vpk_search_list.push(p);
                    }
                }
            }
        }

        let resolve_from_vpks = |rel_path: &str| -> Option<Vec<u8>> {
            let norm = rel_path.replace('\\', "/");
            let norm = norm.trim_start_matches('/');
            for vp in &vpk_search_list {
                if let Some(bytes) = SourceVpkReader::try_read_from_vpk(vp, norm) {
                    return Some(bytes);
                }
            }
            None
        };

        if resolve_from_vpks(&target_mdl).is_none()
            && !starts_with_ignore_ascii_case(&target_mdl, "models/")
            && resolve_from_vpks(&format!("models/{target_mdl}")).is_some()
        {
            target_mdl = format!("models/{target_mdl}");
        }

        let stem = strip_extension_4(&target_mdl)?;
        let mdl_bytes = resolve_from_vpks(&target_mdl).ok_or_else(|| {
            SourceEngineError::NotFound(format!(
                "MDL '{target_mdl}' not found inside '{}'",
                vpk_path.display()
            ))
        })?;
        let vvd_bytes = resolve_from_vpks(&format!("{stem}.vvd")).ok_or_else(|| {
            SourceEngineError::NotFound(format!(
                "VVD '{stem}.vvd' not found inside '{}'",
                vpk_path.display()
            ))
        })?;
        let vtx_bytes = resolve_from_vpks(&format!("{stem}.dx90.vtx"))
            .or_else(|| resolve_from_vpks(&format!("{stem}.dx80.vtx")))
            .or_else(|| resolve_from_vpks(&format!("{stem}.sw.vtx")))
            .ok_or_else(|| {
                SourceEngineError::NotFound(format!(
                    "VTX '{stem}.dx90.vtx' not found inside '{}'",
                    vpk_path.display()
                ))
            })?;

        let kind = Self::infer_survivor_kind_from_path(Some(&target_mdl));
        let avatar_name = vpk_path
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("compiled_vpk")
            .to_owned();

        Self::parse_compiled_character(
            &avatar_name,
            mdl_bytes,
            &vvd_bytes,
            &vtx_bytes,
            &resolve_from_vpks,
            kind,
            Some(vpk_path),
            Some(&target_mdl),
            Some(&all_vpk_entries),
        )
    }

    /// Loads a compiled L4D2 character from a loose directory tree (e.g. live-preview compile sandbox).
    pub fn load_from_directory(
        root_dir: &Path,
        mdl_relative_path: Option<&str>,
    ) -> Result<AvatarPreviewData, SourceEngineError> {
        if !root_dir.is_dir() {
            return Err(SourceEngineError::NotFound(format!(
                "Compiled character directory not found: '{}'",
                root_dir.display()
            )));
        }

        let mut all_rel_files = collect_relative_files(root_dir)?;
        all_rel_files.sort_by(|a, b| a.to_ascii_lowercase().cmp(&b.to_ascii_lowercase()));

        let mut target_mdl = if let Some(explicit) = mdl_relative_path.filter(|s| !s.trim().is_empty())
        {
            explicit.replace('\\', "/").trim_start_matches('/').to_owned()
        } else {
            all_rel_files
                .iter()
                .find(|f| is_survivor_character_mdl(f))
                .or_else(|| {
                    all_rel_files.iter().find(|e| {
                        let lower = e.to_ascii_lowercase();
                        lower.ends_with(".mdl")
                            && !lower.contains("manikin_prop_")
                            && !lower.contains("v_arms")
                    })
                })
                .cloned()
                .ok_or_else(|| {
                    SourceEngineError::NotFound(format!(
                        "No character .mdl found under '{}'",
                        root_dir.display()
                    ))
                })?
        };

        let ci_index: HashMap<String, String> = all_rel_files
            .iter()
            .map(|f| (f.to_ascii_lowercase(), f.clone()))
            .collect();

        let resolve_from_dir = |rel_path: &str| -> Option<Vec<u8>> {
            let norm = rel_path.replace('\\', "/");
            let norm = norm.trim_start_matches('/');
            let full = root_dir.join(norm);
            if full.is_file() {
                if let Ok(b) = fs::read(&full) {
                    return Some(b);
                }
            }
            if let Some(matched) = ci_index.get(&norm.to_ascii_lowercase()) {
                let match_full = root_dir.join(matched);
                if match_full.is_file() {
                    return fs::read(&match_full).ok();
                }
            }
            None
        };

        if resolve_from_dir(&target_mdl).is_none()
            && !starts_with_ignore_ascii_case(&target_mdl, "models/")
            && resolve_from_dir(&format!("models/{target_mdl}")).is_some()
        {
            target_mdl = format!("models/{target_mdl}");
        }

        let stem = strip_extension_4(&target_mdl)?;
        let mdl_bytes = resolve_from_dir(&target_mdl).ok_or_else(|| {
            SourceEngineError::NotFound(format!(
                "MDL '{target_mdl}' not found under '{}'",
                root_dir.display()
            ))
        })?;
        let vvd_bytes = resolve_from_dir(&format!("{stem}.vvd")).ok_or_else(|| {
            SourceEngineError::NotFound(format!(
                "VVD '{stem}.vvd' not found under '{}'",
                root_dir.display()
            ))
        })?;
        let vtx_bytes = resolve_from_dir(&format!("{stem}.dx90.vtx"))
            .or_else(|| resolve_from_dir(&format!("{stem}.dx80.vtx")))
            .or_else(|| resolve_from_dir(&format!("{stem}.sw.vtx")))
            .ok_or_else(|| {
                SourceEngineError::NotFound(format!(
                    "VTX '{stem}.dx90.vtx' not found under '{}'",
                    root_dir.display()
                ))
            })?;

        let kind = Self::infer_survivor_kind_from_path(Some(&target_mdl));
        let display_name = Path::new(&target_mdl)
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("compiled_mdl")
            .to_owned();

        Self::parse_compiled_character(
            &display_name,
            mdl_bytes,
            &vvd_bytes,
            &vtx_bytes,
            &resolve_from_dir,
            kind,
            None,
            Some(&target_mdl),
            Some(&all_rel_files),
        )
    }

    /// Loads a compiled L4D2 character directly from an `.mdl` file on disk (plus companion
    /// `.vvd` and `.dx90.vtx`/`.dx80.vtx`/`.sw.vtx`), resolving materials and companion
    /// `$IncludeModel`/`$proportiontrick` assets from `asset_root` or inferred parent directory.
    pub fn load_from_mdl_files(
        mdl_path: &Path,
        vvd_path: Option<&Path>,
        vtx_path: Option<&Path>,
        asset_root: Option<&Path>,
    ) -> Result<AvatarPreviewData, SourceEngineError> {
        if !mdl_path.is_file() {
            return Err(SourceEngineError::NotFound(format!(
                "Compiled MDL not found: '{}'",
                mdl_path.display()
            )));
        }
        let dir = mdl_path.parent().unwrap_or_else(|| Path::new("."));
        let stem = mdl_path
            .file_stem()
            .and_then(|s| s.to_str())
            .ok_or_else(|| {
                SourceEngineError::InvalidData(format!(
                    "Invalid MDL file path '{}'",
                    mdl_path.display()
                ))
            })?;

        let resolved_vvd = vvd_path
            .map(Path::to_path_buf)
            .unwrap_or_else(|| dir.join(format!("{stem}.vvd")));
        let resolved_vtx = vtx_path.map(Path::to_path_buf).unwrap_or_else(|| {
            let dx90 = dir.join(format!("{stem}.dx90.vtx"));
            if dx90.is_file() {
                return dx90;
            }
            let dx80 = dir.join(format!("{stem}.dx80.vtx"));
            if dx80.is_file() {
                return dx80;
            }
            dir.join(format!("{stem}.sw.vtx"))
        });

        if !resolved_vvd.is_file() {
            return Err(SourceEngineError::NotFound(format!(
                "Companion VVD not found: '{}'",
                resolved_vvd.display()
            )));
        }
        if !resolved_vtx.is_file() {
            return Err(SourceEngineError::NotFound(format!(
                "Companion VTX not found: '{}'",
                resolved_vtx.display()
            )));
        }

        let mdl_bytes = fs::read(mdl_path)?;
        let vvd_bytes = fs::read(&resolved_vvd)?;
        let vtx_bytes = fs::read(&resolved_vtx)?;

        // Walk up to find a `models` parent root if asset_root was not explicitly given.
        let inferred_root: Option<PathBuf> = asset_root.map(Path::to_path_buf).or_else(|| {
            let mut cur = mdl_path.parent()?;
            loop {
                if cur
                    .file_name()
                    .and_then(|n| n.to_str())
                    .is_some_and(|n| n.eq_ignore_ascii_case("models"))
                {
                    return cur.parent().map(Path::to_path_buf);
                }
                cur = match cur.parent() {
                    Some(p) => p,
                    None => return Some(dir.to_path_buf()),
                };
            }
        });

        let resolve_from_fs = |rel_path: &str| -> Option<Vec<u8>> {
            let norm = rel_path.replace('\\', "/");
            let norm = norm.trim_start_matches('/');
            if let Some(ref root) = inferred_root {
                let p = root.join(norm);
                if p.is_file() {
                    return fs::read(&p).ok();
                }
                if let Some(bytes) = SourceVpkReader::try_read_asset(Some(root.as_path()), norm) {
                    return Some(bytes);
                }
            }
            let direct = dir.join(norm);
            if direct.is_file() {
                return fs::read(&direct).ok();
            }
            if let Some(file_name) = Path::new(norm).file_name() {
                let sibling = dir.join(file_name);
                if sibling.is_file() {
                    return fs::read(&sibling).ok();
                }
            }
            None
        };

        let rel_hint = inferred_root
            .as_ref()
            .and_then(|r| mdl_path.strip_prefix(r).ok())
            .map(|p| p.to_string_lossy().replace('\\', "/"));
        let kind = Self::infer_survivor_kind_from_path(
            rel_hint.as_deref().or_else(|| mdl_path.to_str()),
        );

        Self::parse_compiled_character(
            stem,
            mdl_bytes,
            &vvd_bytes,
            &vtx_bytes,
            &resolve_from_fs,
            kind,
            None,
            rel_hint.as_deref(),
            None,
        )
    }

    /// Parses a compiled character directly from `.mdl`, `.vvd`, `.vtx` byte buffers and an
    /// asset resolver callback for `.vmt`/`.vtf`/companion `.mdl`/`v_arms` lookups.
    #[allow(clippy::too_many_arguments)]
    pub fn parse_compiled_character<F>(
        display_name: &str,
        mdl_bytes: Vec<u8>,
        vvd_bytes: &[u8],
        vtx_bytes: &[u8],
        asset_resolver: &F,
        survivor_kind: Option<SurvivorId>,
        vpk_path: Option<&Path>,
        mdl_relative_path: Option<&str>,
        known_archive_paths: Option<&[String]>,
    ) -> Result<AvatarPreviewData, SourceEngineError>
    where
        F: Fn(&str) -> Option<Vec<u8>>,
    {
        let mdl = SourceMdlArchive::parse(mdl_bytes, None)?;
        let resolved_survivor_kind = survivor_kind
            .or_else(|| {
                Self::infer_survivor_kind_from_path(Some(mdl_relative_path.unwrap_or(&mdl.name)))
            })
            .unwrap_or(SurvivorId::Zoey);
        let survivor_info = SurvivorCatalog::get(resolved_survivor_kind).clone();

        // 1. Parse VVD LOD0 vertices
        let vvd_verts = parse_vvd_lod0_vertices(vvd_bytes)?;

        // 2. Skin family 0 table & MDL bodyparts/models/meshes/flexes
        let skin_ref_table = &mdl.skin_ref_table;
        let body_parts = &mdl.body_parts;

        // 3. Resolve materials (.vmt + .vtf -> decoded RGBA8888)
        let mut warnings = Vec::new();
        let mut preview_materials = Vec::with_capacity(mdl.texture_names.len());
        let mut avatar_materials = Vec::with_capacity(mdl.texture_names.len());
        for (t, tex_name) in mdl.texture_names.iter().enumerate() {
            let (pm, am, warn) = resolve_material(t as i32, tex_name, &mdl.cd_textures, asset_resolver);
            preview_materials.push(pm);
            avatar_materials.push(am);
            if let Some(w) = warn {
                warnings.push(w);
            }
        }

        // 4. Parse VTX LOD0 strips -> RetargetedMeshParts + PreviewMeshParts
        let mut retargeted_parts = Vec::new();
        let mut preview_parts = Vec::new();
        let mut bounds_min = Vec3::splat(f32::INFINITY);
        let mut bounds_max = Vec3::splat(f32::NEG_INFINITY);
        let mut total_triangles = 0usize;

        parse_vtx_geometry(
            vtx_bytes,
            body_parts,
            &vvd_verts,
            skin_ref_table,
            &mut retargeted_parts,
            &mut preview_parts,
            &mut bounds_min,
            &mut bounds_max,
            &mut total_triangles,
        )?;

        if bounds_min.x.is_infinite() {
            bounds_min = Vec3::ZERO;
            bounds_max = Vec3::new(16.0, 16.0, 64.0);
        }

        // 5. Build SmdBone skeleton from MDL bones
        let prop_skeleton = build_smd_bones_from_mdl(&mdl.bones);
        let ref_skeleton = SurvivorCatalog::load_reference_skeleton(resolved_survivor_kind);

        // 6. Resolve optional $proportiontrick companion MDL
        let proportion_deltas =
            try_resolve_proportion_predeltas(&mdl, asset_resolver, known_archive_paths, &mut warnings);

        // 7. Resolve optional compiled 1P v_arms
        let (viewmodel_arms_mesh, viewmodel_arms_preview_part, viewmodel_skeleton) =
            try_load_compiled_viewmodel_arms(
                &survivor_info,
                asset_resolver,
                known_archive_paths,
                &mut preview_materials,
                &mut avatar_materials,
                &mut warnings,
            );

        let mut retargeted_model = RetargetedModel::new(survivor_info);
        retargeted_model.original_bone_count = mdl.bones.len();
        retargeted_model.collapsed_bone_count = mdl.bones.len();
        retargeted_model.reference_skeleton = ref_skeleton.clone();
        retargeted_model.proportion_skeleton = prop_skeleton.clone();
        if let Some(vm_skel) = viewmodel_skeleton {
            if !vm_skel.is_empty() {
                retargeted_model.viewmodel_skeleton = vm_skel;
            }
        }
        retargeted_model.viewmodel_arms_mesh = viewmodel_arms_mesh;
        retargeted_model.mesh_parts = retargeted_parts;
        retargeted_model.materials = avatar_materials;
        retargeted_model.procedural_bones = mdl.bones.clone();
        retargeted_model.compiled_proportion_deltas = proportion_deltas.clone();
        retargeted_model.warnings = warnings.clone();

        let ref_names: HashSet<String> = ref_skeleton
            .iter()
            .map(|b| b.name.to_ascii_lowercase())
            .collect();
        let bones: Vec<PreviewBone> = prop_skeleton
            .iter()
            .map(|b| PreviewBone {
                id: b.id,
                parent_id: b.parent_id,
                name: b.name.clone(),
                world_position: b.world_position(),
                is_jiggle_bone: b.is_jiggle_bone,
                is_core_valve_bone: ref_names.contains(&b.name.to_ascii_lowercase()),
            })
            .collect();
        let reference_bones: Vec<PreviewBone> = ref_skeleton
            .iter()
            .map(|rb| PreviewBone {
                id: rb.id,
                parent_id: rb.parent_id,
                name: rb.name.clone(),
                world_position: rb.world_position(),
                is_jiggle_bone: false,
                is_core_valve_bone: true,
            })
            .collect();

        Ok(AvatarPreviewData {
            avatar_name: display_name.to_owned(),
            target_survivor: resolved_survivor_kind,
            parts: preview_parts,
            viewmodel_arms_part: viewmodel_arms_preview_part,
            bones,
            reference_bones,
            materials: preview_materials,
            bounds_min,
            bounds_max,
            original_bone_count: mdl.bones.len(),
            final_bone_count: mdl.bones.len(),
            total_triangles,
            auto_arm_fold_applied_deg: 0.0,
            auto_ground_offset_inches: 0.0,
            auto_height_scale_applied: 1.0,
            use_linear_blend_skinning: true,
            is_compiled_mdl_preview: true,
            compiled_vpk_path: vpk_path.map(Path::to_path_buf),
            compiled_mdl_relative_path: Some(
                mdl_relative_path
                    .map(str::to_owned)
                    .unwrap_or_else(|| mdl.name.clone()),
            ),
            compiled_mdl_bones: Some(mdl.bones.clone()),
            compiled_mdl_archive: Some(Arc::new(mdl)),
            proportion_predelta_map: (!proportion_deltas.is_empty()).then_some(proportion_deltas),
            retargeted_model: Some(retargeted_model),
            warnings,
        })
    }

    /// Infers the L4D2 survivor identity from a model path or filename (case-insensitive).
    pub fn infer_survivor_kind_from_path(path: Option<&str>) -> Option<SurvivorId> {
        let lower = path?.trim().to_ascii_lowercase();
        if lower.is_empty() {
            return None;
        }
        if lower.contains("teenangst") || lower.contains("zoey") {
            return Some(SurvivorId::Zoey);
        }
        if lower.contains("producer") || lower.contains("rochelle") {
            return Some(SurvivorId::Rochelle);
        }
        if lower.contains("gambler") || lower.contains("nick") {
            return Some(SurvivorId::Nick);
        }
        if lower.contains("mechanic") || lower.contains("ellis") {
            return Some(SurvivorId::Ellis);
        }
        if lower.contains("coach") {
            return Some(SurvivorId::Coach);
        }
        if lower.contains("namvet") || lower.contains("bill") {
            return Some(SurvivorId::Bill);
        }
        if lower.contains("biker") || lower.contains("francis") {
            return Some(SurvivorId::Francis);
        }
        if lower.contains("manager") || lower.contains("louis") {
            return Some(SurvivorId::Louis);
        }
        None
    }
}

#[allow(clippy::too_many_arguments)]
fn parse_vtx_geometry(
    vtx: &[u8],
    mdl_body_parts: &[MdlBodyPartDesc],
    vvd_verts: &[VvdSkinnedVertex],
    skin_ref_table: &[i16],
    retargeted_parts: &mut Vec<RetargetedMeshPart>,
    preview_parts: &mut Vec<PreviewMeshPart>,
    bounds_min: &mut Vec3,
    bounds_max: &mut Vec3,
    total_triangles: &mut usize,
) -> Result<(), SourceEngineError> {
    if vtx.len() < 36 {
        return Err(SourceEngineError::InvalidData(format!(
            "VTX file too small ({} bytes, need >= 36)",
            vtx.len()
        )));
    }

    let vtx_bp_count = read_i32_le(vtx, 28)?;
    let vtx_bp_offset = read_i32_le(vtx, 32)?;
    if vtx_bp_count <= 0 || vtx_bp_offset < 0 {
        return Ok(());
    }

    let mut used_part_names: HashSet<String> = HashSet::new();
    let bp_cap = (vtx_bp_count as usize).min(256);

    for bp in 0..bp_cap {
        let Some(vbo) = (vtx_bp_offset as usize).checked_add(bp * 8) else {
            break;
        };
        if vbo + 8 > vtx.len() {
            break;
        }
        let num_models = read_i32_le(vtx, vbo)?;
        let model_off = read_i32_le(vtx, vbo + 4)?;
        if num_models <= 0 {
            continue;
        }

        let mdl_bp = mdl_body_parts.get(bp);
        let bp_name = mdl_bp
            .filter(|b| !b.name.trim().is_empty())
            .map(|b| b.name.clone())
            .unwrap_or_else(|| format!("bodypart_{bp}"));
        let is_toggle_bodygroup = num_models > 1;

        let Some(models_base) = checked_rel_offset(vbo, model_off, vtx.len()) else {
            continue;
        };
        let m_cap = (num_models as usize).min(256);

        // Default body = 0: only SubModelIndex == 0 is active; alternate submodels start Hidden.
        for m_idx in 0..m_cap {
            let Some(vmo) = models_base.checked_add(m_idx * 8) else {
                break;
            };
            if vmo + 8 > vtx.len() {
                break;
            }
            let num_lods = read_i32_le(vtx, vmo)?;
            let lod_off = read_i32_le(vtx, vmo + 4)?;
            if num_lods <= 0 {
                continue;
            }

            // LOD 0
            let Some(vlo) = checked_rel_offset(vmo, lod_off, vtx.len()) else {
                continue;
            };
            if vlo + 12 > vtx.len() {
                continue;
            }
            let num_meshes = read_i32_le(vtx, vlo)?;
            let mesh_off = read_i32_le(vtx, vlo + 4)?;
            if num_meshes <= 0 {
                continue;
            }

            let mdl_model = mdl_bp.and_then(|b| b.models.get(m_idx));
            let sub_model_name = mdl_model
                .filter(|m| !m.name.trim().is_empty())
                .map(|m| {
                    Path::new(&m.name)
                        .file_stem()
                        .and_then(|s| s.to_str())
                        .unwrap_or(&m.name)
                        .to_owned()
                })
                .unwrap_or_else(|| {
                    if is_toggle_bodygroup {
                        format!("{bp_name}_opt{m_idx}")
                    } else {
                        bp_name.clone()
                    }
                });

            let mut part_name = sub_model_name.clone();
            if !used_part_names.insert(part_name.to_ascii_lowercase()) {
                part_name = format!("{sub_model_name}_bp{bp}_{m_idx}");
                used_part_names.insert(part_name.to_ascii_lowercase());
            }

            let mut part = RetargetedMeshPart {
                name: part_name,
                export_mode: if m_idx == 0 {
                    PartExportMode::AlwaysVisible
                } else {
                    PartExportMode::Hidden
                },
                bodygroup_group: is_toggle_bodygroup.then(|| bp_name.clone()),
                bodygroup_option_index: m_idx as i32,
                body_part_index: bp as i32,
                body_part_name: bp_name.clone(),
                sub_model_index: m_idx as i32,
                sub_model_name,
                default_active: m_idx == 0,
                vertices: Vec::new(),
                sub_meshes: Vec::new(),
                flex_channels: Vec::new(),
            };

            let mut mesh_local_to_part_verts: HashMap<(usize, u16), Vec<usize>> = HashMap::new();
            let Some(meshes_base) = checked_rel_offset(vlo, mesh_off, vtx.len()) else {
                continue;
            };
            let me_cap = (num_meshes as usize).min(512);

            for m in 0..me_cap {
                let Some(vmeo) = meshes_base.checked_add(m * 9) else {
                    break;
                };
                if vmeo + 9 > vtx.len() {
                    break;
                }
                let num_strip_groups = read_i32_le(vtx, vmeo)?;
                let sg_off = read_i32_le(vtx, vmeo + 4)?;
                if num_strip_groups <= 0 {
                    continue;
                }

                let mdl_mesh = mdl_model.and_then(|mm| mm.meshes.get(m));
                let mesh_base_vert = mdl_mesh.map(|mm| mm.base_vertex_offset).unwrap_or(0);
                let raw_mat = mdl_mesh.map(|mm| mm.material_index).unwrap_or(0);
                let mat_idx = if raw_mat >= 0 && (raw_mat as usize) < skin_ref_table.len() {
                    skin_ref_table[raw_mat as usize] as i32
                } else {
                    raw_mat
                };

                let sg_count = (num_strip_groups as usize).min(4096);
                let sg_stride = detect_strip_group_stride(vtx, vmeo, sg_off, sg_count);
                let sub_mesh_start = part.vertices.len();

                let Some(sg_base) = checked_rel_offset(vmeo, sg_off, vtx.len()) else {
                    continue;
                };

                for sg in 0..sg_count {
                    let Some(sgo) = sg_base.checked_add(sg * sg_stride) else {
                        break;
                    };
                    if sgo + 25 > vtx.len() {
                        break;
                    }

                    let num_verts = read_i32_le(vtx, sgo)?;
                    let vert_off = read_i32_le(vtx, sgo + 4)?;
                    let num_indices = read_i32_le(vtx, sgo + 8)?;
                    let idx_off = read_i32_le(vtx, sgo + 12)?;
                    let num_strips = read_i32_le(vtx, sgo + 16)?;
                    let strip_off = read_i32_le(vtx, sgo + 20)?;

                    if num_verts <= 0 || num_indices < 3 {
                        continue;
                    }
                    let nv = num_verts as usize;
                    let ni = num_indices as usize;
                    let Some(verts_start) = checked_rel_offset(sgo, vert_off, vtx.len()) else {
                        continue;
                    };
                    let Some(indices_start) = checked_rel_offset(sgo, idx_off, vtx.len()) else {
                        continue;
                    };
                    if verts_start
                        .checked_add(nv.saturating_mul(9))
                        .is_none_or(|e| e > vtx.len())
                        || indices_start
                            .checked_add(ni.saturating_mul(2))
                            .is_none_or(|e| e > vtx.len())
                    {
                        continue;
                    }

                    let has_flexes = mdl_mesh.is_some_and(|mm| !mm.flex_blocks.is_empty());

                    let mut emit_triangle = |i0: u16, i1: u16, i2: u16| {
                        if (i0 as usize) >= nv || (i1 as usize) >= nv || (i2 as usize) >= nv {
                            return;
                        }
                        let orig0 = read_u16_unchecked(vtx, verts_start + (i0 as usize) * 9 + 4);
                        let orig1 = read_u16_unchecked(vtx, verts_start + (i1 as usize) * 9 + 4);
                        let orig2 = read_u16_unchecked(vtx, verts_start + (i2 as usize) * 9 + 4);

                        let v0 = mesh_base_vert.saturating_add(orig0 as usize);
                        let v1 = mesh_base_vert.saturating_add(orig1 as usize);
                        let v2 = mesh_base_vert.saturating_add(orig2 as usize);
                        if v0 >= vvd_verts.len() || v1 >= vvd_verts.len() || v2 >= vvd_verts.len() {
                            return;
                        }

                        let p0 = part.vertices.len();
                        // Flip CW (Direct3D9 VTX) -> CCW (RH viewport) and keep flex mapping synced.
                        part.vertices.push(to_retargeted_vertex(vvd_verts[v0]));
                        part.vertices.push(to_retargeted_vertex(vvd_verts[v2]));
                        part.vertices.push(to_retargeted_vertex(vvd_verts[v1]));

                        if has_flexes {
                            mesh_local_to_part_verts.entry((m, orig0)).or_default().push(p0);
                            mesh_local_to_part_verts
                                .entry((m, orig2))
                                .or_default()
                                .push(p0 + 1);
                            mesh_local_to_part_verts
                                .entry((m, orig1))
                                .or_default()
                                .push(p0 + 2);
                        }
                    };

                    let mut parsed_strips = false;
                    if num_strips > 0 && strip_off > 0 {
                        let strip_stride = if sg_stride == 33 { 35 } else { 27 };
                        let ns = (num_strips as usize).min(4096);
                        if let Some(first_strip) = checked_rel_offset(sgo, strip_off, vtx.len()) {
                            if first_strip
                                .checked_add(ns.saturating_mul(strip_stride))
                                .is_some_and(|e| e <= vtx.len())
                            {
                                let mut all_valid = true;
                                for st in 0..ns {
                                    let sto = first_strip + st * strip_stride;
                                    let s_num_idx = read_i32_le(vtx, sto).unwrap_or(-1);
                                    let s_idx_off = read_i32_le(vtx, sto + 4).unwrap_or(-1);
                                    if s_num_idx < 3
                                        || s_idx_off < 0
                                        || (s_idx_off as usize)
                                            .checked_add(s_num_idx as usize)
                                            .is_none_or(|e| e > ni)
                                    {
                                        all_valid = false;
                                        break;
                                    }
                                }

                                if all_valid {
                                    parsed_strips = true;
                                    for st in 0..ns {
                                        let sto = first_strip + st * strip_stride;
                                        let s_num_idx = read_i32_le(vtx, sto)? as usize;
                                        let s_idx_off = read_i32_le(vtx, sto + 4)? as usize;
                                        let s_flags = vtx[sto + 18];
                                        let is_tri_strip =
                                            (s_flags & 0x02) != 0 && (s_flags & 0x01) == 0;

                                        if is_tri_strip {
                                            for k in 0..s_num_idx.saturating_sub(2) {
                                                let a = read_u16_unchecked(
                                                    vtx,
                                                    indices_start + (s_idx_off + k) * 2,
                                                );
                                                let b = read_u16_unchecked(
                                                    vtx,
                                                    indices_start + (s_idx_off + k + 1) * 2,
                                                );
                                                let c = read_u16_unchecked(
                                                    vtx,
                                                    indices_start + (s_idx_off + k + 2) * 2,
                                                );
                                                if a == b || b == c || a == c {
                                                    continue;
                                                }
                                                if (k & 1) == 0 {
                                                    emit_triangle(a, b, c);
                                                } else {
                                                    emit_triangle(a, c, b);
                                                }
                                            }
                                        } else {
                                            let mut k = 0;
                                            while k + 2 < s_num_idx {
                                                let a = read_u16_unchecked(
                                                    vtx,
                                                    indices_start + (s_idx_off + k) * 2,
                                                );
                                                let b = read_u16_unchecked(
                                                    vtx,
                                                    indices_start + (s_idx_off + k + 1) * 2,
                                                );
                                                let c = read_u16_unchecked(
                                                    vtx,
                                                    indices_start + (s_idx_off + k + 2) * 2,
                                                );
                                                emit_triangle(a, b, c);
                                                k += 3;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if !parsed_strips {
                        let mut idx = 0;
                        while idx + 2 < ni {
                            let i0 = read_u16_unchecked(vtx, indices_start + idx * 2);
                            let i1 = read_u16_unchecked(vtx, indices_start + (idx + 1) * 2);
                            let i2 = read_u16_unchecked(vtx, indices_start + (idx + 2) * 2);
                            emit_triangle(i0, i1, i2);
                            idx += 3;
                        }
                    }
                }

                let sub_vert_count = part.vertices.len() - sub_mesh_start;
                if sub_vert_count > 0 {
                    part.sub_meshes.push(RetargetedSubMesh {
                        material_index: mat_idx,
                        start_vertex: sub_mesh_start,
                        vertex_count: sub_vert_count,
                    });
                }
            }

            if part.vertices.is_empty() {
                continue;
            }

            // Assemble embedded MDL facial flex channels onto this RetargetedMeshPart
            if let Some(mm) = mdl_model {
                if !mesh_local_to_part_verts.is_empty() {
                    let mut flex_accum: HashMap<String, (String, Vec<usize>, Vec<Vec3>, Vec<Vec3>)> =
                        HashMap::new();
                    for (m, mesh) in mm.meshes.iter().enumerate() {
                        for fb in &mesh.flex_blocks {
                            let key = fb.flex_name.to_ascii_lowercase();
                            let bucket = flex_accum.entry(key).or_insert_with(|| {
                                (fb.flex_name.clone(), Vec::new(), Vec::new(), Vec::new())
                            });
                            for va in &fb.vert_anims {
                                if let Some(flat_indices) =
                                    mesh_local_to_part_verts.get(&(m, va.local_vertex_index))
                                {
                                    for &flat_idx in flat_indices {
                                        bucket.1.push(flat_idx);
                                        bucket.2.push(va.pos_delta);
                                        bucket.3.push(va.normal_delta);
                                    }
                                }
                            }
                        }
                    }
                    let mut channels: Vec<RetargetedFlexChannel> = flex_accum
                        .into_values()
                        .filter(|(_, indices, _, _)| !indices.is_empty())
                        .map(|(f_name, indices, dp, dn)| RetargetedFlexChannel {
                            source_blend_shape_name: f_name.clone(),
                            name: f_name,
                            vertex_indices: indices,
                            position_deltas: dp,
                            normal_deltas: dn,
                        })
                        .collect();
                    channels.sort_by(|a, b| a.name.cmp(&b.name));
                    part.flex_channels = channels;
                }
            }

            let p_part = build_preview_mesh_part(&part, 1);
            if part.default_active {
                for v in &p_part.vertices {
                    *bounds_min = bounds_min.min(v.position);
                    *bounds_max = bounds_max.max(v.position);
                }
                *total_triangles += p_part.triangle_count();
            }

            retargeted_parts.push(part);
            preview_parts.push(p_part);
        }
    }

    Ok(())
}

fn detect_strip_group_stride(vtx: &[u8], vmeo: usize, sg_off: i32, num_strip_groups: usize) -> usize {
    if num_strip_groups <= 1 {
        return 25;
    }

    let is_valid = |stride: usize| -> bool {
        let Some(base) = checked_rel_offset(vmeo, sg_off, vtx.len()) else {
            return false;
        };
        for sg in 0..num_strip_groups {
            let Some(sgo) = base.checked_add(sg * stride) else {
                return false;
            };
            if sgo + 25 > vtx.len() {
                return false;
            }
            let Ok(nv) = read_i32_le(vtx, sgo) else {
                return false;
            };
            let Ok(vo) = read_i32_le(vtx, sgo + 4) else {
                return false;
            };
            let Ok(ni) = read_i32_le(vtx, sgo + 8) else {
                return false;
            };
            let Ok(io) = read_i32_le(vtx, sgo + 12) else {
                return false;
            };
            if nv <= 0 || nv > 65536 || ni <= 0 || ni > 1_000_000 {
                return false;
            }
            let Some(vs) = checked_rel_offset(sgo, vo, vtx.len()) else {
                return false;
            };
            let Some(is_) = checked_rel_offset(sgo, io, vtx.len()) else {
                return false;
            };
            if vs
                .checked_add((nv as usize) * 9)
                .is_none_or(|e| e > vtx.len())
            {
                return false;
            }
            if is_
                .checked_add((ni as usize) * 2)
                .is_none_or(|e| e > vtx.len())
            {
                return false;
            }
        }
        true
    };

    if is_valid(25) {
        25
    } else if is_valid(33) {
        33
    } else {
        25
    }
}

fn to_retargeted_vertex(v: VvdSkinnedVertex) -> RetargetedVertex {
    let mut w0 = v.weight0;
    let mut w1 = if v.num_bones >= 2 { v.weight1 } else { 0.0 };
    let mut w2 = if v.num_bones >= 3 { v.weight2 } else { 0.0 };
    let sum = w0 + w1 + w2;
    if sum > 1e-6 && (sum - 1.0).abs() > 1e-3 {
        w0 /= sum;
        w1 /= sum;
        w2 /= sum;
    }

    RetargetedVertex {
        position: v.position,
        normal: v.normal,
        uv: v.uv,
        bone0: v.bone0 as i32,
        bone1: v.bone1 as i32,
        bone2: v.bone2 as i32,
        weight0: w0,
        weight1: w1,
        weight2: w2,
        link_count: v.num_bones as i32,
    }
}

fn resolve_material<F>(
    index: i32,
    texture_name: &str,
    cd_textures: &[String],
    asset_resolver: &F,
) -> (PreviewMaterial, AvatarMaterial, Option<String>)
where
    F: Fn(&str) -> Option<Vec<u8>>,
{
    let mut clean_tex = texture_name.replace('\\', "/");
    while clean_tex.starts_with('/') {
        clean_tex.remove(0);
    }
    if clean_tex.len() >= 4 && clean_tex[clean_tex.len() - 4..].eq_ignore_ascii_case(".vmt") {
        clean_tex.truncate(clean_tex.len() - 4);
    }

    let mut vmt_bytes = None;
    for cd in cd_textures {
        let clean_cd = cd.replace('\\', "/");
        let clean_cd = clean_cd.trim_matches('/');
        let candidate = if clean_cd.is_empty() {
            format!("materials/{clean_tex}.vmt")
        } else {
            format!("materials/{clean_cd}/{clean_tex}.vmt")
        };
        if let Some(b) = asset_resolver(&candidate) {
            vmt_bytes = Some(b);
            break;
        }
    }
    if vmt_bytes.is_none() {
        vmt_bytes = asset_resolver(&format!("materials/{clean_tex}.vmt"));
    }

    let vmt = vmt_bytes.as_deref().map(SourceVmtParser::parse_bytes);
    let mut vtf: Option<DecodedVtfTexture> = None;
    let mut warn: Option<String> = None;

    if let Some(ref parsed_vmt) = vmt {
        if let Some(ref base_tex) = parsed_vmt.base_texture {
            if let Some(vtf_bytes) = asset_resolver(&format!("materials/{base_tex}.vtf")) {
                match SourceVtfReader::decode(&vtf_bytes) {
                    Ok(decoded) => vtf = Some(decoded),
                    Err(err) => {
                        warn = Some(format!("Failed to decode VTF '{base_tex}.vtf': {err}"));
                    }
                }
            } else {
                warn = Some(format!(
                    "VTF texture 'materials/{base_tex}.vtf' not found in package."
                ));
            }
        }
    } else {
        // Direct VTF match by material name if VMT is missing
        for cd in cd_textures {
            let clean_cd = cd.replace('\\', "/");
            let clean_cd = clean_cd.trim_matches('/');
            let candidate = if clean_cd.is_empty() {
                format!("materials/{clean_tex}.vtf")
            } else {
                format!("materials/{clean_cd}/{clean_tex}.vtf")
            };
            if let Some(vtf_bytes) = asset_resolver(&candidate) {
                match SourceVtfReader::decode(&vtf_bytes) {
                    Ok(decoded) => {
                        vtf = Some(decoded);
                        break;
                    }
                    Err(err) => {
                        warn = Some(format!("Failed to decode fallback VTF '{candidate}': {err}"));
                        break;
                    }
                }
            }
        }
    }

    let alpha_mode = match vmt.as_ref() {
        None => MaterialAlphaMode::Opaque,
        Some(m) if m.translucent => MaterialAlphaMode::Translucent,
        Some(m) if m.alpha_test => MaterialAlphaMode::Cutout,
        Some(_) => MaterialAlphaMode::Opaque,
    };
    let cull_mode = if vmt.as_ref().is_some_and(|m| m.no_cull) {
        MaterialCullMode::Off
    } else {
        MaterialCullMode::Back
    };
    let base_color = vmt
        .as_ref()
        .map(|m| Vec4::new(m.color2.x, m.color2.y, m.color2.z, m.alpha))
        .unwrap_or(Vec4::ONE);
    let is_self_illum = vmt
        .as_ref()
        .is_some_and(|m| m.self_illum || m.shader.eq_ignore_ascii_case("UnlitGeneric"));

    let mut lightwarp_vtf: Option<DecodedVtfTexture> = None;
    if let Some(ref parsed_vmt) = vmt {
        if let Some(ref lw_path) = parsed_vmt.lightwarp_texture {
            if let Some(lw_bytes) = asset_resolver(&format!("materials/{lw_path}.vtf")) {
                if let Ok(decoded) = SourceVtfReader::decode(&lw_bytes) {
                    lightwarp_vtf = Some(decoded);
                }
            }
        }
    }

    let alpha_cutoff = vmt.as_ref().map(|m| m.alpha_test_reference).unwrap_or(0.5);
    let force_alpha_test = vmt.as_ref().is_some_and(|m| m.alpha_test);

    let pm = PreviewMaterial {
        index,
        name: texture_name.to_owned(),
        base_color,
        encoded_texture_bytes: None,
        decoded_rgba_bytes: vtf.as_ref().map(|t| t.rgba_bytes.clone()),
        texture_width: vtf.as_ref().map(|t| t.width).unwrap_or(0),
        texture_height: vtf.as_ref().map(|t| t.height).unwrap_or(0),
        force_alpha_test,
        alpha_mode,
        alpha_cutoff,
        render_queue: -1,
        cull_mode,
        is_additive: vmt.as_ref().is_some_and(|m| m.additive),
        is_self_illum,
        is_compiled_vmt: true,
        lightwarp_texture_path: vmt.as_ref().and_then(|m| m.lightwarp_texture.clone()),
        lightwarp_rgba_bytes: lightwarp_vtf.as_ref().map(|t| t.rgba_bytes.clone()),
        lightwarp_width: lightwarp_vtf.as_ref().map(|t| t.width).unwrap_or(0),
        lightwarp_height: lightwarp_vtf.as_ref().map(|t| t.height).unwrap_or(0),
        bump_map_texture_path: vmt.as_ref().and_then(|m| m.bump_map.clone()),
        has_explicit_unity_material: vmt.is_some(),
        source_vmt: vmt,
    };

    let am = AvatarMaterial {
        index,
        name: texture_name.to_owned(),
        base_color,
        alpha_mode,
        alpha_cutoff,
        cull_mode,
        force_alpha_test,
        ..Default::default()
    };

    (pm, am, warn)
}

fn build_smd_bones_from_mdl(mdl_bones: &[SourceMdlBone]) -> Vec<SmdBone> {
    const RAD_TO_DEG: f32 = 180.0 / std::f32::consts::PI;
    let mut result: Vec<SmdBone> = Vec::with_capacity(mdl_bones.len());

    for (i, mb) in mdl_bones.iter().enumerate() {
        let local = Mat4::from_rotation_translation(mb.local_quaternion, mb.local_position);
        let world = if mb.parent_id >= 0 && (mb.parent_id as usize) < i {
            result[mb.parent_id as usize].world_matrix * local
        } else {
            local
        };

        let jb = mb.jiggle_bone.as_ref();
        let has_asym_pitch =
            jb.is_some_and(|j| j.flags.contains(StudioJiggleFlags::HAS_PITCH_CONSTRAINT));
        let has_asym_yaw =
            jb.is_some_and(|j| j.flags.contains(StudioJiggleFlags::HAS_YAW_CONSTRAINT));

        result.push(SmdBone {
            id: mb.id,
            name: mb.name.clone(),
            parent_id: mb.parent_id,
            local_position: mb.local_position,
            local_rotation_euler: mb.local_euler,
            local_matrix: local,
            world_matrix: world,
            is_jiggle_bone: jb.is_some(),
            has_phys_bone_spec: jb.is_some(),
            jiggle_length_inches: jb.filter(|j| j.length > 0.1).map(|j| j.length).unwrap_or(6.0),
            phys_bone_stiffness: jb.map(|j| j.yaw_stiffness).unwrap_or(80.0),
            phys_bone_damping: jb.map(|j| j.yaw_damping).unwrap_or(10.0),
            phys_bone_angle_limit_deg: jb.map(|j| j.angle_limit * RAD_TO_DEG).unwrap_or(18.0),
            phys_bone_yaw_limit_deg: jb
                .map(|j| j.min_yaw.abs().max(j.max_yaw.abs()) * RAD_TO_DEG)
                .unwrap_or(18.0),
            phys_bone_tip_mass: jb.map(|j| j.tip_mass).unwrap_or(10.0),
            has_asymmetric_pitch_constraint: has_asym_pitch,
            phys_bone_min_pitch_deg: jb.map(|j| j.min_pitch * RAD_TO_DEG).unwrap_or(-18.0),
            phys_bone_max_pitch_deg: jb.map(|j| j.max_pitch * RAD_TO_DEG).unwrap_or(18.0),
            has_asymmetric_yaw_constraint: has_asym_yaw,
            phys_bone_min_yaw_deg: jb.map(|j| j.min_yaw * RAD_TO_DEG).unwrap_or(-18.0),
            phys_bone_max_yaw_deg: jb.map(|j| j.max_yaw * RAD_TO_DEG).unwrap_or(18.0),
            phys_bone_pitch_bounce: jb.map(|j| j.pitch_bounce).unwrap_or(0.0),
            phys_bone_yaw_bounce: jb.map(|j| j.yaw_bounce).unwrap_or(0.0),
            phys_bone_pitch_friction: jb.map(|j| j.pitch_friction).unwrap_or(0.0),
            phys_bone_yaw_friction: jb.map(|j| j.yaw_friction).unwrap_or(0.0),
            ..Default::default()
        });
    }

    result
}

fn try_resolve_proportion_predeltas<F>(
    root_mdl: &SourceMdlArchive,
    asset_resolver: &F,
    known_archive_paths: Option<&[String]>,
    warnings: &mut Vec<String>,
) -> HashMap<String, SourceBonePose>
where
    F: Fn(&str) -> Option<Vec<u8>>,
{
    if let Some(root_delta) = try_extract_proportion_delta_from_archive(root_mdl) {
        return root_delta;
    }

    let mut visited: HashSet<String> = HashSet::new();
    let mut queue: VecDeque<String> = VecDeque::new();

    for inc in &root_mdl.include_models {
        let norm = normalize_model_rel_path(inc);
        let lower = norm.to_ascii_lowercase();
        if lower.contains("manikin_prop_") || lower.contains("prop_") {
            queue.push_back(norm);
        }
    }

    if let Some(paths) = known_archive_paths {
        for p in paths {
            let lower = p.to_ascii_lowercase();
            if lower.ends_with(".mdl")
                && lower.contains("manikin_prop_")
                && !lower.contains("manikin_prop_shim_")
            {
                queue.push_back(p.clone());
            }
        }
    }

    while let Some(rel) = queue.pop_front() {
        if !visited.insert(rel.to_ascii_lowercase()) {
            continue;
        }
        let Some(bytes) = asset_resolver(&rel) else {
            continue;
        };

        match SourceMdlArchive::parse(bytes, None) {
            Ok(comp_mdl) => {
                if let Some(delta) = try_extract_proportion_delta_from_archive(&comp_mdl) {
                    return delta;
                }
                for child_inc in &comp_mdl.include_models {
                    let child_norm = normalize_model_rel_path(child_inc);
                    if !visited.contains(&child_norm.to_ascii_lowercase()) {
                        queue.push_back(child_norm);
                    }
                }
            }
            Err(err) => {
                warnings.push(format!("Failed to parse proportion companion '{rel}': {err}"));
            }
        }
    }

    HashMap::new()
}

fn try_load_compiled_viewmodel_arms<F>(
    survivor_info: &SurvivorTemplateInfo,
    asset_resolver: &F,
    known_archive_paths: Option<&[String]>,
    preview_materials: &mut Vec<PreviewMaterial>,
    avatar_materials: &mut Vec<AvatarMaterial>,
    warnings: &mut Vec<String>,
) -> (
    Option<RetargetedMeshPart>,
    Option<PreviewMeshPart>,
    Option<Vec<SmdBone>>,
)
where
    F: Fn(&str) -> Option<Vec<u8>>,
{
    let mut candidates: Vec<String> = Vec::new();
    if !survivor_info.v_arms_model_path.trim().is_empty() {
        let norm_vm = normalize_model_rel_path(survivor_info.v_arms_model_path);
        let file_name = Path::new(&norm_vm)
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or(&norm_vm)
            .to_owned();
        candidates.push(norm_vm);
        candidates.push(format!("models/v_models/arms/{file_name}"));
    }

    if let Some(paths) = known_archive_paths {
        for p in paths {
            let lower = p.to_ascii_lowercase();
            if lower.ends_with(".mdl")
                && lower.contains("v_arms")
                && !candidates.iter().any(|c| c.eq_ignore_ascii_case(p))
            {
                candidates.push(p.clone());
            }
        }
    }

    let mut found: Option<(String, Vec<u8>)> = None;
    for cand in candidates {
        if let Some(b) = asset_resolver(&cand) {
            if b.len() >= 408 {
                found = Some((cand, b));
                break;
            }
        }
    }

    let Some((found_mdl_path, vm_mdl_bytes)) = found else {
        return (None, None, None);
    };
    let Ok(stem) = strip_extension_4(&found_mdl_path) else {
        return (None, None, None);
    };
    let Some(vm_vvd_bytes) = asset_resolver(&format!("{stem}.vvd")) else {
        return (None, None, None);
    };
    let Some(vm_vtx_bytes) = asset_resolver(&format!("{stem}.dx90.vtx"))
        .or_else(|| asset_resolver(&format!("{stem}.dx80.vtx")))
        .or_else(|| asset_resolver(&format!("{stem}.sw.vtx")))
    else {
        return (None, None, None);
    };

    let result = (|| -> Result<
        (Option<RetargetedMeshPart>, Option<PreviewMeshPart>, Option<Vec<SmdBone>>),
        SourceEngineError,
    > {
        let vm_mdl = SourceMdlArchive::parse(vm_mdl_bytes, None)?;
        let vm_vvd_verts = parse_vvd_lod0_vertices(&vm_vvd_bytes)?;
        let vm_skin_ref = parse_skin_ref_table(vm_mdl.raw_mdl_bytes(), vm_mdl.texture_names.len());
        let vm_body_parts = parse_mdl_body_parts(vm_mdl.raw_mdl_bytes(), &vm_mdl.flex_descriptions);

        let mat_base_offset = preview_materials.len() as i32;
        for (t, tex_name) in vm_mdl.texture_names.iter().enumerate() {
            let (pm, am, warn) = resolve_material(
                mat_base_offset + t as i32,
                tex_name,
                &vm_mdl.cd_textures,
                asset_resolver,
            );
            preview_materials.push(pm);
            avatar_materials.push(am);
            if let Some(w) = warn {
                warnings.push(format!("[v_arms] {w}"));
            }
        }

        let mut vm_retargeted_parts = Vec::new();
        let mut vm_preview_parts = Vec::new();
        let mut dummy_min = Vec3::splat(f32::INFINITY);
        let mut dummy_max = Vec3::splat(f32::NEG_INFINITY);
        let mut dummy_tris = 0usize;
        parse_vtx_geometry(
            &vm_vtx_bytes,
            &vm_body_parts,
            &vm_vvd_verts,
            &vm_skin_ref,
            &mut vm_retargeted_parts,
            &mut vm_preview_parts,
            &mut dummy_min,
            &mut dummy_max,
            &mut dummy_tris,
        )?;

        let mut merged = RetargetedMeshPart {
            name: "v_arms".to_owned(),
            export_mode: PartExportMode::AlwaysVisible,
            default_active: true,
            ..Default::default()
        };
        for rp in vm_retargeted_parts {
            if !rp.default_active || rp.vertices.is_empty() {
                continue;
            }
            let v_base = merged.vertices.len();
            merged.vertices.extend_from_slice(&rp.vertices);
            for sm in rp.sub_meshes {
                merged.sub_meshes.push(RetargetedSubMesh {
                    material_index: mat_base_offset + sm.material_index,
                    start_vertex: v_base + sm.start_vertex,
                    vertex_count: sm.vertex_count,
                });
            }
        }

        if merged.vertices.is_empty() {
            return Ok((None, None, None));
        }

        let vm_skeleton = build_smd_bones_from_mdl(&vm_mdl.bones);
        let vm_preview = build_preview_mesh_part(&merged, 1);
        Ok((Some(merged), Some(vm_preview), Some(vm_skeleton)))
    })();

    match result {
        Ok(triple) => triple,
        Err(err) => {
            warnings.push(format!(
                "Failed to load compiled 1P viewmodel arms '{found_mdl_path}': {err}"
            ));
            (None, None, None)
        }
    }
}

fn try_extract_proportion_delta_from_archive(
    mdl: &SourceMdlArchive,
) -> Option<HashMap<String, SourceBonePose>> {
    let prop_seq = mdl.sequences.iter().find(|s| {
        (s.is_autoplay() && s.is_delta())
            || (s.label.to_ascii_lowercase().contains("proportion") && s.is_delta())
    })?;

    let delta_map = mdl.evaluate_sequence_pose_blended(prop_seq, 0.0, false, None, true);
    (!delta_map.is_empty()).then_some(delta_map)
}

fn normalize_model_rel_path(raw: &str) -> String {
    let s = raw.replace('\\', "/");
    let s = s.trim_start_matches('/');
    if starts_with_ignore_ascii_case(s, "models/") {
        s.to_owned()
    } else {
        format!("models/{s}")
    }
}

fn is_survivor_character_mdl(rel_path: &str) -> bool {
    let norm = rel_path.replace('\\', "/");
    let lower = norm.trim_start_matches('/').to_ascii_lowercase();
    lower.starts_with("models/survivors/survivor_")
        && lower.ends_with(".mdl")
        && !lower.ends_with("_light.mdl")
}

fn starts_with_ignore_ascii_case(s: &str, prefix: &str) -> bool {
    s.len() >= prefix.len() && s[..prefix.len()].eq_ignore_ascii_case(prefix)
}

fn strip_extension_4(path: &str) -> Result<&str, SourceEngineError> {
    if path.len() < 4 {
        return Err(SourceEngineError::InvalidData(format!(
            "Invalid model path '{path}'"
        )));
    }
    Ok(&path[..path.len() - 4])
}

fn collect_relative_files(root_dir: &Path) -> Result<Vec<String>, SourceEngineError> {
    let mut out = Vec::new();
    let mut stack = vec![root_dir.to_path_buf()];
    while let Some(dir) = stack.pop() {
        for entry in fs::read_dir(&dir)? {
            let entry = entry?;
            let path = entry.path();
            if path.is_dir() {
                stack.push(path);
            } else if path.is_file() {
                if let Ok(rel) = path.strip_prefix(root_dir) {
                    out.push(rel.to_string_lossy().replace('\\', "/"));
                }
            }
        }
    }
    Ok(out)
}

#[inline]
fn checked_rel_offset(base: usize, rel: i32, len: usize) -> Option<usize> {
    let v = (base as i64).checked_add(rel as i64)?;
    let u = usize::try_from(v).ok()?;
    (u <= len).then_some(u)
}

#[inline]
fn read_i32_le(buf: &[u8], off: usize) -> Result<i32, SourceEngineError> {
    let end = off
        .checked_add(4)
        .ok_or_else(|| SourceEngineError::BoundsOverflow("VTX i32 offset overflow".to_owned()))?;
    if end > buf.len() {
        return Err(SourceEngineError::BoundsOverflow(format!(
            "VTX i32 read out of bounds at {off}"
        )));
    }
    Ok(i32::from_le_bytes([
        buf[off],
        buf[off + 1],
        buf[off + 2],
        buf[off + 3],
    ]))
}

#[inline]
fn read_u16_unchecked(buf: &[u8], off: usize) -> u16 {
    u16::from_le_bytes([buf[off], buf[off + 1]])
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::formats::{VpkFileEntry, VpkWriter, VtfEncodeOptions, VtfWriter};

    /// Builds a minimal valid synthetic MDL + VVD + DX90.VTX triple with 1 triangle, 1 bone,
    /// 2 submodels (testing default submodel 0 = AlwaysVisible, submodel 1 = Hidden), and 1 material.
    fn build_synthetic_compiled_model(
        mdl_name: &str,
        mat_name: &str,
        cd_dir: &str,
    ) -> (Vec<u8>, Vec<u8>, Vec<u8>) {
        // --- 1. MDL ---
        let mut mdl = vec![0u8; 4096];
        mdl[0..4].copy_from_slice(b"IDST");
        mdl[4..8].copy_from_slice(&49i32.to_le_bytes());
        let name_bytes = mdl_name.as_bytes();
        let copy_len = name_bytes.len().min(63);
        mdl[12..12 + copy_len].copy_from_slice(&name_bytes[..copy_len]);

        let bone_off = 512usize;
        let tex_off = 768usize;
        let cd_off = 864usize;
        let bp_off = 896usize;
        let model_off = 928usize; // 2 * 148 = 296 -> 1224
        let mesh0_off = 1248usize; // 116 bytes
        let mesh1_off = 1392usize; // 116 bytes
        let str_off = 1600usize;

        mdl[156..160].copy_from_slice(&1i32.to_le_bytes());
        mdl[160..164].copy_from_slice(&(bone_off as i32).to_le_bytes());
        mdl[204..208].copy_from_slice(&1i32.to_le_bytes());
        mdl[208..212].copy_from_slice(&(tex_off as i32).to_le_bytes());
        mdl[212..216].copy_from_slice(&1i32.to_le_bytes());
        mdl[216..220].copy_from_slice(&(cd_off as i32).to_le_bytes());
        mdl[232..236].copy_from_slice(&1i32.to_le_bytes()); // 1 bodypart
        mdl[236..240].copy_from_slice(&(bp_off as i32).to_le_bytes());

        let write_str = |buf: &mut [u8], pos: usize, s: &[u8]| -> usize {
            buf[pos..pos + s.len()].copy_from_slice(s);
            buf[pos + s.len()] = 0;
            pos + s.len() + 1
        };
        let mut cur = str_off;
        let s_bone = cur;
        cur = write_str(&mut mdl, cur, b"ValveBiped.Bip01_Pelvis");
        let s_tex = cur;
        cur = write_str(&mut mdl, cur, mat_name.as_bytes());
        let s_cd = cur;
        cur = write_str(&mut mdl, cur, cd_dir.as_bytes());
        let s_bp = cur;
        let _ = write_str(&mut mdl, cur, b"outfit");

        // Bone 0
        mdl[bone_off..bone_off + 4].copy_from_slice(&((s_bone - bone_off) as i32).to_le_bytes());
        mdl[bone_off + 4..bone_off + 8].copy_from_slice(&(-1i32).to_le_bytes());
        mdl[bone_off + 56..bone_off + 60].copy_from_slice(&1.0f32.to_le_bytes());

        // Texture & CDTexture
        mdl[tex_off..tex_off + 4].copy_from_slice(&((s_tex - tex_off) as i32).to_le_bytes());
        mdl[cd_off..cd_off + 4].copy_from_slice(&(s_cd as i32).to_le_bytes());

        // Bodypart 0 with 2 submodels
        mdl[bp_off..bp_off + 4].copy_from_slice(&((s_bp - bp_off) as i32).to_le_bytes());
        mdl[bp_off + 4..bp_off + 8].copy_from_slice(&2i32.to_le_bytes());
        mdl[bp_off + 12..bp_off + 16].copy_from_slice(&((model_off - bp_off) as i32).to_le_bytes());

        // Model 0 ("body_default")
        mdl[model_off..model_off + 12].copy_from_slice(b"body_default");
        mdl[model_off + 72..model_off + 76].copy_from_slice(&1i32.to_le_bytes());
        mdl[model_off + 76..model_off + 80]
            .copy_from_slice(&((mesh0_off - model_off) as i32).to_le_bytes());
        mdl[model_off + 84..model_off + 88].copy_from_slice(&0i32.to_le_bytes());

        // Model 1 ("body_alt")
        let m1 = model_off + 148;
        mdl[m1..m1 + 8].copy_from_slice(b"body_alt");
        mdl[m1 + 72..m1 + 76].copy_from_slice(&1i32.to_le_bytes());
        mdl[m1 + 76..m1 + 80].copy_from_slice(&((mesh1_off - m1) as i32).to_le_bytes());
        mdl[m1 + 84..m1 + 88].copy_from_slice(&(3i32 * 48).to_le_bytes()); // base vertex 3

        // Mesh 0 & Mesh 1 (material 0, 3 vertices each)
        mdl[mesh0_off..mesh0_off + 4].copy_from_slice(&0i32.to_le_bytes());
        mdl[mesh0_off + 8..mesh0_off + 12].copy_from_slice(&3i32.to_le_bytes());
        mdl[mesh1_off..mesh1_off + 4].copy_from_slice(&0i32.to_le_bytes());
        mdl[mesh1_off + 8..mesh1_off + 12].copy_from_slice(&3i32.to_le_bytes());

        // --- 2. VVD (6 vertices: 3 for submodel 0, 3 for submodel 1) ---
        let mut vvd = vec![0u8; 64 + 6 * 48];
        vvd[0..4].copy_from_slice(b"IDSV");
        vvd[16..20].copy_from_slice(&6i32.to_le_bytes());
        vvd[56..60].copy_from_slice(&64i32.to_le_bytes());

        // Triangle in XY plane facing +Z with CW winding in VTX so CCW flip matches +Z normal
        let coords = [
            (0.0f32, 0.0f32, 10.0f32),
            (0.0, 4.0, 10.0),
            (4.0, 0.0, 10.0),
            (0.0, 0.0, 20.0),
            (0.0, 4.0, 20.0),
            (4.0, 0.0, 20.0),
        ];
        for (i, (x, y, z)) in coords.iter().enumerate() {
            let o = 64 + i * 48;
            vvd[o..o + 4].copy_from_slice(&1.0f32.to_le_bytes());
            vvd[o + 15] = 1;
            vvd[o + 16..o + 20].copy_from_slice(&x.to_le_bytes());
            vvd[o + 20..o + 24].copy_from_slice(&y.to_le_bytes());
            vvd[o + 24..o + 28].copy_from_slice(&z.to_le_bytes());
            vvd[o + 36..o + 40].copy_from_slice(&1.0f32.to_le_bytes()); // normal +Z
        }

        // --- 3. DX90.VTX (1 bodypart -> 2 models -> 1 LOD -> 1 mesh -> 1 strip group -> 1 tri-list strip) ---
        let mut vtx = vec![0u8; 1024];
        vtx[0..4].copy_from_slice(&7i32.to_le_bytes()); // version 7
        vtx[28..32].copy_from_slice(&1i32.to_le_bytes()); // 1 bodypart
        vtx[32..36].copy_from_slice(&36i32.to_le_bytes()); // bp offset

        let vbo = 36usize;
        let vmo0 = 44usize;
        let vmo1 = 52usize;
        vtx[vbo..vbo + 4].copy_from_slice(&2i32.to_le_bytes());
        vtx[vbo + 4..vbo + 8].copy_from_slice(&((vmo0 - vbo) as i32).to_le_bytes());

        let write_submodel_vtx = |vtx: &mut [u8], vmo: usize, base: usize| {
            let vlo = base;
            let vmeo = base + 12;
            let sgo = base + 24;
            let verts = base + 56; // 3 * 9 = 27 bytes
            let indices = base + 88; // 3 * 2 = 6 bytes
            let strip = base + 96; // 27 bytes

            vtx[vmo..vmo + 4].copy_from_slice(&1i32.to_le_bytes());
            vtx[vmo + 4..vmo + 8].copy_from_slice(&((vlo - vmo) as i32).to_le_bytes());

            vtx[vlo..vlo + 4].copy_from_slice(&1i32.to_le_bytes());
            vtx[vlo + 4..vlo + 8].copy_from_slice(&((vmeo - vlo) as i32).to_le_bytes());

            vtx[vmeo..vmeo + 4].copy_from_slice(&1i32.to_le_bytes());
            vtx[vmeo + 4..vmeo + 8].copy_from_slice(&((sgo - vmeo) as i32).to_le_bytes());

            vtx[sgo..sgo + 4].copy_from_slice(&3i32.to_le_bytes()); // numVerts
            vtx[sgo + 4..sgo + 8].copy_from_slice(&((verts - sgo) as i32).to_le_bytes());
            vtx[sgo + 8..sgo + 12].copy_from_slice(&3i32.to_le_bytes()); // numIndices
            vtx[sgo + 12..sgo + 16].copy_from_slice(&((indices - sgo) as i32).to_le_bytes());
            vtx[sgo + 16..sgo + 20].copy_from_slice(&1i32.to_le_bytes()); // numStrips
            vtx[sgo + 20..sgo + 24].copy_from_slice(&((strip - sgo) as i32).to_le_bytes());

            for k in 0u16..3 {
                let vo = verts + (k as usize) * 9;
                vtx[vo + 4..vo + 6].copy_from_slice(&k.to_le_bytes());
                vtx[indices + (k as usize) * 2..indices + (k as usize) * 2 + 2]
                    .copy_from_slice(&k.to_le_bytes());
            }

            vtx[strip..strip + 4].copy_from_slice(&3i32.to_le_bytes()); // sNumIdx
            vtx[strip + 4..strip + 8].copy_from_slice(&0i32.to_le_bytes()); // sIdxOff
            vtx[strip + 18] = 0x01; // STRIP_IS_TRILIST
        };

        write_submodel_vtx(&mut vtx, vmo0, 64);
        write_submodel_vtx(&mut vtx, vmo1, 224);

        (mdl, vvd, vtx)
    }

    #[test]
    fn loads_compiled_survivor_vpk_end_to_end_with_v_arms_and_vtf() {
        let (world_mdl, world_vvd, world_vtx) = build_synthetic_compiled_model(
            "survivors/survivor_teenangst.mdl",
            "zoey_body",
            "models/survivors/zoey/",
        );
        let (arms_mdl, arms_vvd, arms_vtx) = build_synthetic_compiled_model(
            "weapons/arms/v_arms_zoey_new.mdl",
            "zoey_body",
            "models/survivors/zoey/",
        );

        let rgba_4x4 = vec![230, 180, 160, 255].repeat(16);
        let vtf_enc = VtfWriter::encode_rgba(
            &rgba_4x4,
            4,
            4,
            &VtfEncodeOptions {
                force_uncompressed: true,
                generate_mipmaps: false,
                ..Default::default()
            },
        );
        let vmt_bytes = br#"
        "VertexLitGeneric"
        {
            "$basetexture" "models/survivors/zoey/zoey_body"
            "$color2" "[0.94 0.94 0.94]"
            "$nocull" "1"
        }
        "#
        .to_vec();

        let entries = vec![
            VpkFileEntry::new("models/survivors/survivor_teenangst.mdl", world_mdl),
            VpkFileEntry::new("models/survivors/survivor_teenangst.vvd", world_vvd),
            VpkFileEntry::new("models/survivors/survivor_teenangst.dx90.vtx", world_vtx),
            VpkFileEntry::new("models/weapons/arms/v_arms_zoey_new.mdl", arms_mdl),
            VpkFileEntry::new("models/weapons/arms/v_arms_zoey_new.vvd", arms_vvd),
            VpkFileEntry::new("models/weapons/arms/v_arms_zoey_new.dx90.vtx", arms_vtx),
            VpkFileEntry::new("materials/models/survivors/zoey/zoey_body.vmt", vmt_bytes),
            VpkFileEntry::new(
                "materials/models/survivors/zoey/zoey_body.vtf",
                vtf_enc.vtf_bytes,
            ),
        ];

        let mut dir = std::env::temp_dir();
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        dir.push(format!("manikin_vpk_loader_e2e_{}_{nanos}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let vpk_path = dir.join("zoey_compiled.vpk");
        VpkWriter::write(&entries, &vpk_path).unwrap();

        let listed = CompiledCharacterVpkLoader::list_survivors_in_vpk(&vpk_path);
        assert_eq!(listed.len(), 1);
        assert_eq!(listed[0].survivor_kind, Some(SurvivorId::Zoey));

        let preview = CompiledCharacterVpkLoader::load_from_vpk(&vpk_path, None, None).unwrap();
        assert_eq!(preview.target_survivor, SurvivorId::Zoey);
        assert!(preview.is_compiled_mdl_preview);
        assert!(preview.use_linear_blend_skinning);
        assert_eq!(preview.parts.len(), 2);
        assert_eq!(preview.parts[0].export_mode, PartExportMode::AlwaysVisible);
        assert!(preview.parts[0].default_active);
        assert_eq!(preview.parts[1].export_mode, PartExportMode::Hidden);
        assert!(!preview.parts[1].default_active);
        assert_eq!(preview.total_triangles, 1); // only default-active submodel 0 counted

        // Verify CCW outward winding after CW->CCW flip matches +Z vertex normal
        let v0 = preview.parts[0].vertices[0].position;
        let v1 = preview.parts[0].vertices[1].position;
        let v2 = preview.parts[0].vertices[2].position;
        let face_n = (v1 - v0).cross(v2 - v0);
        assert!(face_n.z > 0.0, "Expected +Z CCW winding, got {face_n:?}");

        // Verify decoded VTF RGBA8888 texture + VMT flags
        assert!(!preview.materials.is_empty());
        let mat0 = &preview.materials[0];
        assert_eq!(mat0.texture_width, 4);
        assert_eq!(mat0.texture_height, 4);
        assert_eq!(mat0.cull_mode, MaterialCullMode::Off);
        assert_eq!(
            &mat0.decoded_rgba_bytes.as_ref().unwrap()[0..4],
            &[230, 180, 160, 255]
        );

        // Verify 1P v_arms loaded and material index offset applied
        let vm = preview
            .viewmodel_arms_part
            .as_ref()
            .expect("1P v_arms must be loaded");
        assert_eq!(vm.name, "v_arms");
        assert_eq!(vm.triangle_count(), 1);
        assert_eq!(vm.sub_meshes[0].material_index, 1);
        assert!(preview.warnings.is_empty(), "warnings: {:?}", preview.warnings);

        SourceVpkReader::invalidate_cache(&vpk_path);
        let _ = fs::remove_dir_all(&dir);
    }
}
