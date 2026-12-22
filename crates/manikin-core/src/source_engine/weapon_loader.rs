//! Source Engine weapon `.mdl` + `.vvd` + `.dx90.vtx`/`.dx80.vtx`/`.sw.vtx` + `.vmt` + `.vtf`
//! geometry and material loader.
//!
//! 1:1 port of C# `Manikin.Core.SourceEngine.SourceWeaponMeshLoader` extended with VPK archive
//! asset resolution and per-submesh `.vmt`/`.vtf` texture decoding via
//! [`SourceVpkReader`], [`SourceMdlArchive`], [`SourceVmtParser`], and [`SourceVtfReader`].

use std::fs;
use std::path::Path;

use glam::{Mat4, Quat, Vec3, Vec4};

use crate::models::{MaterialAlphaMode, MaterialCullMode};

use super::mdl_reader::{
    parse_mdl_body_parts, parse_skin_ref_table, parse_vvd_lod0_vertices, SourceMdlArchive,
};
use super::pose_library::{SourceWeaponMesh, SourceWeaponVertex};
use super::vmt_parser::SourceVmtParser;
use super::vpk_loader::{PreviewMaterial, PreviewSubMesh};
use super::vpk_reader::SourceVpkReader;
use super::vtf_reader::{DecodedVtfTexture, SourceVtfReader};
use super::SourceEngineError;

/// Full loaded L4D2 weapon asset combining geometry, per-material submesh ranges, and
/// decoded `.vmt`/`.vtf` preview materials.
#[derive(Debug, Clone)]
pub struct LoadedWeaponAsset {
    pub mesh: SourceWeaponMesh,
    pub sub_meshes: Vec<PreviewSubMesh>,
    pub materials: Vec<PreviewMaterial>,
    pub warnings: Vec<String>,
}

/// Loads Source Engine world and viewmodel weapon meshes (`.mdl` + `.vvd` + `.dx90.vtx`) at LOD 0
/// into flat triangle lists in `ValveBiped.weapon_bone` local space (inches) or raw model space,
/// plus optional VMT/VTF material & submesh resolution from L4D2 VPK archives or loose directories.
pub struct SourceWeaponMeshLoader;

impl SourceWeaponMeshLoader {
    /// Loads a weapon mesh from a loose `.mdl` file on disk alongside its companion `.vvd` and
    /// `.dx90.vtx` / `.dx80.vtx` / `.sw.vtx` files.
    pub fn load(mdl_path: impl AsRef<Path>) -> Result<SourceWeaponMesh, SourceEngineError> {
        let mdl_path = mdl_path.as_ref();
        let dir = mdl_path.parent().unwrap_or_else(|| Path::new("."));
        let stem = mdl_path
            .file_stem()
            .and_then(|s| s.to_str())
            .ok_or_else(|| {
                SourceEngineError::InvalidData(format!(
                    "Invalid weapon MDL path '{}'.",
                    mdl_path.display()
                ))
            })?;

        let vvd_path = dir.join(format!("{stem}.vvd"));
        let mut vtx_path = dir.join(format!("{stem}.dx90.vtx"));
        if !vtx_path.is_file() {
            vtx_path = dir.join(format!("{stem}.dx80.vtx"));
        }
        if !vtx_path.is_file() {
            vtx_path = dir.join(format!("{stem}.sw.vtx"));
        }

        if !mdl_path.is_file() || !vvd_path.is_file() || !vtx_path.is_file() {
            return Err(SourceEngineError::NotFound(format!(
                "Missing companion VVD/VTX files for '{}'.",
                mdl_path.display()
            )));
        }

        let mdl = fs::read(mdl_path)?;
        let vvd = fs::read(&vvd_path)?;
        let vtx = fs::read(&vtx_path)?;
        Self::parse(stem, &mdl, &vvd, &vtx, false)
    }

    /// Loads a weapon mesh directly from L4D2 VPK archives or loose directories under `l4d2_dir`
    /// given a relative path like `"models/w_models/weapons/w_rifle_m16a2.mdl"`.
    pub fn load_from_vpk(
        l4d2_dir: Option<&Path>,
        rel_mdl_path: &str,
        keep_model_space: bool,
    ) -> Result<SourceWeaponMesh, SourceEngineError> {
        let (stem, mdl, vvd, vtx) = Self::read_weapon_binaries_from_vpk(l4d2_dir, rel_mdl_path)?;
        Self::parse(&stem, &mdl, &vvd, &vtx, keep_model_space)
    }

    /// Loads a full weapon asset (geometry + submeshes + decoded `.vmt`/`.vtf` materials)
    /// from L4D2 VPK archives or loose directories under `l4d2_dir`.
    pub fn load_asset_from_vpk(
        l4d2_dir: Option<&Path>,
        rel_mdl_path: &str,
        keep_model_space: bool,
    ) -> Result<LoadedWeaponAsset, SourceEngineError> {
        let (stem, mdl, vvd, vtx) = Self::read_weapon_binaries_from_vpk(l4d2_dir, rel_mdl_path)?;
        Self::parse_asset(&stem, &mdl, &vvd, &vtx, keep_model_space, |rel| {
            SourceVpkReader::try_read_asset(l4d2_dir, rel)
        })
    }

    /// Loads a full weapon asset (geometry + submeshes + optional `.vmt`/`.vtf` materials) from
    /// a loose `.mdl` file on disk, optionally resolving materials from `l4d2_dir` VPKs.
    pub fn load_asset(
        mdl_path: impl AsRef<Path>,
        l4d2_dir: Option<&Path>,
        keep_model_space: bool,
    ) -> Result<LoadedWeaponAsset, SourceEngineError> {
        let mdl_path = mdl_path.as_ref();
        let dir = mdl_path.parent().unwrap_or_else(|| Path::new("."));
        let stem = mdl_path
            .file_stem()
            .and_then(|s| s.to_str())
            .ok_or_else(|| {
                SourceEngineError::InvalidData(format!(
                    "Invalid weapon MDL path '{}'.",
                    mdl_path.display()
                ))
            })?;

        let vvd_path = dir.join(format!("{stem}.vvd"));
        let mut vtx_path = dir.join(format!("{stem}.dx90.vtx"));
        if !vtx_path.is_file() {
            vtx_path = dir.join(format!("{stem}.dx80.vtx"));
        }
        if !vtx_path.is_file() {
            vtx_path = dir.join(format!("{stem}.sw.vtx"));
        }

        if !mdl_path.is_file() || !vvd_path.is_file() || !vtx_path.is_file() {
            return Err(SourceEngineError::NotFound(format!(
                "Missing companion VVD/VTX files for '{}'.",
                mdl_path.display()
            )));
        }

        let mdl = fs::read(mdl_path)?;
        let vvd = fs::read(&vvd_path)?;
        let vtx = fs::read(&vtx_path)?;

        Self::parse_asset(stem, &mdl, &vvd, &vtx, keep_model_space, |rel| {
            let loose = dir.join(rel);
            if loose.is_file() {
                return fs::read(&loose).ok();
            }
            SourceVpkReader::try_read_asset(l4d2_dir, rel)
        })
    }

    /// Parses raw `.mdl`, `.vvd`, and `.vtx` bytes into a flat triangle list [`SourceWeaponMesh`].
    pub fn parse(
        name: &str,
        mdl: &[u8],
        vvd: &[u8],
        vtx: &[u8],
        keep_model_space: bool,
    ) -> Result<SourceWeaponMesh, SourceEngineError> {
        let (mesh, _) = Self::parse_geometry(name, mdl, vvd, vtx, keep_model_space, None)?;
        Ok(mesh)
    }

    /// Parses raw `.mdl`, `.vvd`, and `.vtx` bytes together with `.vmt`/`.vtf` material assets
    /// resolved via `asset_resolver` (relative paths such as `"materials/models/.../foo.vmt"`).
    pub fn parse_asset<F>(
        name: &str,
        mdl: &[u8],
        vvd: &[u8],
        vtx: &[u8],
        keep_model_space: bool,
        asset_resolver: F,
    ) -> Result<LoadedWeaponAsset, SourceEngineError>
    where
        F: Fn(&str) -> Option<Vec<u8>>,
    {
        let archive = SourceMdlArchive::parse(mdl.to_vec(), None)?;
        let skin_ref = if archive.skin_ref_table.is_empty() {
            parse_skin_ref_table(mdl, archive.texture_names.len())
        } else {
            archive.skin_ref_table.clone()
        };

        let (mesh, sub_meshes) =
            Self::parse_geometry(name, mdl, vvd, vtx, keep_model_space, Some(&skin_ref))?;

        let mut materials = Vec::with_capacity(archive.texture_names.len());
        let mut warnings = Vec::new();
        for (idx, tex_name) in archive.texture_names.iter().enumerate() {
            let (mat, warn) = resolve_weapon_material(
                idx as i32,
                tex_name,
                &archive.cd_textures,
                &asset_resolver,
            );
            materials.push(mat);
            if let Some(w) = warn {
                warnings.push(w);
            }
        }

        Ok(LoadedWeaponAsset {
            mesh,
            sub_meshes,
            materials,
            warnings,
        })
    }

    fn read_weapon_binaries_from_vpk(
        l4d2_dir: Option<&Path>,
        rel_mdl_path: &str,
    ) -> Result<(String, Vec<u8>, Vec<u8>, Vec<u8>), SourceEngineError> {
        let normalized = rel_mdl_path.replace('\\', "/");
        let stem_rel = normalized
            .strip_suffix(".mdl")
            .or_else(|| normalized.strip_suffix(".MDL"))
            .unwrap_or(&normalized);
        let name = Path::new(&normalized)
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("weapon")
            .to_owned();

        let mdl = SourceVpkReader::try_read_asset(l4d2_dir, &normalized).ok_or_else(|| {
            SourceEngineError::NotFound(format!("Weapon MDL not found in VPK: '{normalized}'"))
        })?;
        let vvd_rel = format!("{stem_rel}.vvd");
        let vvd = SourceVpkReader::try_read_asset(l4d2_dir, &vvd_rel).ok_or_else(|| {
            SourceEngineError::NotFound(format!("Weapon VVD not found in VPK: '{vvd_rel}'"))
        })?;
        let vtx = SourceVpkReader::try_read_asset(l4d2_dir, &format!("{stem_rel}.dx90.vtx"))
            .or_else(|| SourceVpkReader::try_read_asset(l4d2_dir, &format!("{stem_rel}.dx80.vtx")))
            .or_else(|| SourceVpkReader::try_read_asset(l4d2_dir, &format!("{stem_rel}.sw.vtx")))
            .ok_or_else(|| {
                SourceEngineError::NotFound(format!(
                    "Weapon VTX not found in VPK for '{stem_rel}'"
                ))
            })?;

        Ok((name, mdl, vvd, vtx))
    }

    fn parse_geometry(
        name: &str,
        mdl: &[u8],
        vvd: &[u8],
        vtx: &[u8],
        keep_model_space: bool,
        skin_ref: Option<&[i16]>,
    ) -> Result<(SourceWeaponMesh, Vec<PreviewSubMesh>), SourceEngineError> {
        // 1. Parse VVD (IDSV v4) using mdl_reader::parse_vvd_lod0_vertices
        let vvd_verts = parse_vvd_lod0_vertices(vvd)?;

        // 1b. Parse MDL bones to compute EF_BONEMERGE inverse bind transform for weapon attachment
        // bone (VVD vertices live in weapon bind-pose world space; transforming by Inv(bindWorld)
        // brings them into ValveBiped.weapon_bone / ValveBiped.L_weapon_bone local space).
        let (attach_bone_name, inv_attach_bind) = if keep_model_space {
            ("ValveBiped.weapon_bone".to_owned(), Mat4::IDENTITY)
        } else {
            resolve_weapon_attachment_inverse_bind(mdl)
        };

        let mut raw_verts: Vec<SourceWeaponVertex> = Vec::with_capacity(vvd_verts.len());
        let apply_inv = inv_attach_bind != Mat4::IDENTITY;
        for v in &vvd_verts {
            let (pos, nrm) = if apply_inv {
                let p = inv_attach_bind.transform_point3(v.position);
                let raw_n = inv_attach_bind.transform_vector3(v.normal);
                let len_sq = raw_n.length_squared();
                let n = if len_sq > 1e-8 && len_sq.is_finite() {
                    raw_n / len_sq.sqrt()
                } else {
                    v.normal
                };
                (p, n)
            } else {
                let len_sq = v.normal.length_squared();
                let n = if len_sq > 1e-8 && len_sq.is_finite() {
                    v.normal / len_sq.sqrt()
                } else {
                    Vec3::Z
                };
                (v.position, n)
            };
            raw_verts.push(SourceWeaponVertex::new(pos, nrm, v.uv));
        }

        // 2. Parse MDL bodyparts -> default model 0 -> per-mesh vertex offsets & material indices
        let body_parts = parse_mdl_body_parts(mdl, &[]);

        // 3. Parse VTX (v7) triangle indices at LOD 0
        if vtx.len() < 36 {
            return Err(SourceEngineError::InvalidData(format!(
                "VTX buffer too short ({} bytes) for '{name}'.",
                vtx.len()
            )));
        }

        let mut mesh = SourceWeaponMesh {
            name: name.to_owned(),
            attachment_bone_name: attach_bone_name,
            triangle_vertices: Vec::new(),
            bounds_min: Vec3::ZERO,
            bounds_max: Vec3::ZERO,
        };
        let mut sub_meshes = Vec::new();
        let mut min_b = Vec3::splat(f32::INFINITY);
        let mut max_b = Vec3::splat(f32::NEG_INFINITY);

        let vtx_bp_count = read_i32_le(vtx, 28)?;
        let vtx_bp_offset = read_i32_le(vtx, 32)?;
        if vtx_bp_count < 0 || vtx_bp_offset < 0 {
            return Ok((mesh, sub_meshes));
        }

        for bp in 0..(vtx_bp_count as usize) {
            let Some(vbo) = (vtx_bp_offset as usize).checked_add(bp.saturating_mul(8)) else {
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

            // Default model 0
            let Some(vmo) = checked_rel_offset(vbo, model_off, vtx.len()) else {
                continue;
            };
            if vmo + 8 > vtx.len() {
                continue;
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
            let Some(meshes_base) = checked_rel_offset(vlo, mesh_off, vtx.len()) else {
                continue;
            };

            let mdl_model0 = body_parts.get(bp).and_then(|bpd| bpd.models.first());

            for m in 0..(num_meshes as usize) {
                let Some(vmeo) = meshes_base.checked_add(m.saturating_mul(9)) else {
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

                let mdl_mesh = mdl_model0.and_then(|mm| mm.meshes.get(m));
                let mesh_base_vert = mdl_mesh.map(|mm| mm.base_vertex_offset).unwrap_or(0);
                let raw_mat = mdl_mesh.map(|mm| mm.material_index).unwrap_or(0);
                let mat_idx = if let Some(sr) = skin_ref {
                    if raw_mat >= 0 && (raw_mat as usize) < sr.len() {
                        sr[raw_mat as usize] as i32
                    } else {
                        raw_mat
                    }
                } else {
                    raw_mat
                };

                let sg_count = (num_strip_groups as usize).min(4096);
                let sg_stride = detect_strip_group_stride(vtx, vmeo, sg_off, sg_count);
                let Some(sg_base) = checked_rel_offset(vmeo, sg_off, vtx.len()) else {
                    continue;
                };

                let sub_start = mesh.triangle_vertices.len();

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

                    let mut emit_tri = |i0: u16, i1: u16, i2: u16| {
                        if (i0 as usize) >= nv || (i1 as usize) >= nv || (i2 as usize) >= nv {
                            return;
                        }
                        let v0 = mesh_base_vert
                            .saturating_add(read_u16_le(vtx, verts_start + (i0 as usize) * 9 + 4) as usize);
                        let v1 = mesh_base_vert
                            .saturating_add(read_u16_le(vtx, verts_start + (i1 as usize) * 9 + 4) as usize);
                        let v2 = mesh_base_vert
                            .saturating_add(read_u16_le(vtx, verts_start + (i2 as usize) * 9 + 4) as usize);
                        if v0 >= raw_verts.len() || v1 >= raw_verts.len() || v2 >= raw_verts.len() {
                            return;
                        }
                        // Source .dx90.vtx stores Direct3D9 clockwise (CW) front-face winding;
                        // flip (v0, v1, v2) -> (v0, v2, v1) to match Manikin's CCW convention.
                        add_tri_vertex(&mut mesh, raw_verts[v0], &mut min_b, &mut max_b);
                        add_tri_vertex(&mut mesh, raw_verts[v2], &mut min_b, &mut max_b);
                        add_tri_vertex(&mut mesh, raw_verts[v1], &mut min_b, &mut max_b);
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
                                                let a = read_u16_le(
                                                    vtx,
                                                    indices_start + (s_idx_off + k) * 2,
                                                );
                                                let b = read_u16_le(
                                                    vtx,
                                                    indices_start + (s_idx_off + k + 1) * 2,
                                                );
                                                let c = read_u16_le(
                                                    vtx,
                                                    indices_start + (s_idx_off + k + 2) * 2,
                                                );
                                                if a == b || b == c || a == c {
                                                    continue;
                                                }
                                                if (k & 1) == 0 {
                                                    emit_tri(a, b, c);
                                                } else {
                                                    emit_tri(a, c, b);
                                                }
                                            }
                                        } else {
                                            let mut k = 0;
                                            while k + 2 < s_num_idx {
                                                let a = read_u16_le(
                                                    vtx,
                                                    indices_start + (s_idx_off + k) * 2,
                                                );
                                                let b = read_u16_le(
                                                    vtx,
                                                    indices_start + (s_idx_off + k + 1) * 2,
                                                );
                                                let c = read_u16_le(
                                                    vtx,
                                                    indices_start + (s_idx_off + k + 2) * 2,
                                                );
                                                emit_tri(a, b, c);
                                                k += 3;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if !parsed_strips {
                        let mut idx = 0usize;
                        while idx + 2 < ni {
                            let i0 = read_u16_le(vtx, indices_start + idx * 2);
                            let i1 = read_u16_le(vtx, indices_start + (idx + 1) * 2);
                            let i2 = read_u16_le(vtx, indices_start + (idx + 2) * 2);
                            emit_tri(i0, i1, i2);
                            idx += 3;
                        }
                    }
                }

                let sub_count = mesh.triangle_vertices.len() - sub_start;
                if sub_count > 0 {
                    sub_meshes.push(PreviewSubMesh {
                        material_index: mat_idx,
                        start_vertex: sub_start,
                        vertex_count: sub_count,
                    });
                }
            }
        }

        mesh.bounds_min = if min_b.x.is_infinite() {
            Vec3::ZERO
        } else {
            min_b
        };
        mesh.bounds_max = if max_b.x.is_infinite() {
            Vec3::ZERO
        } else {
            max_b
        };

        Ok((mesh, sub_meshes))
    }
}

fn add_tri_vertex(
    mesh: &mut SourceWeaponMesh,
    v: SourceWeaponVertex,
    min_b: &mut Vec3,
    max_b: &mut Vec3,
) {
    mesh.triangle_vertices.push(v);
    *min_b = min_b.min(v.position);
    *max_b = max_b.max(v.position);
}

fn resolve_weapon_attachment_inverse_bind(mdl: &[u8]) -> (String, Mat4) {
    if mdl.len() < 164 {
        return ("ValveBiped.weapon_bone".to_owned(), Mat4::IDENTITY);
    }

    let bone_count = read_i32_le(mdl, 156).unwrap_or(0);
    let bone_offset = read_i32_le(mdl, 160).unwrap_or(0);
    if bone_count <= 0
        || bone_offset <= 0
        || (bone_offset as usize).saturating_add(216) > mdl.len()
    {
        return ("ValveBiped.weapon_bone".to_owned(), Mat4::IDENTITY);
    }

    let count = (bone_count as usize).min(128);
    let mut names = vec![String::new(); count];
    let mut world_mats = vec![Mat4::IDENTITY; count];

    for i in 0..count {
        let bo = (bone_offset as usize) + i * 216;
        if bo + 216 > mdl.len() {
            break;
        }
        let sz_name_idx = read_i32_le(mdl, bo).unwrap_or(0);
        let parent = read_i32_le(mdl, bo + 4).unwrap_or(-1);
        if let Some(name_off) = checked_rel_offset(bo, sz_name_idx, mdl.len()) {
            names[i] = read_null_terminated_ascii(mdl, name_off, 128);
        }

        let pos = Vec3::new(
            read_f32_le(mdl, bo + 32),
            read_f32_le(mdl, bo + 36),
            read_f32_le(mdl, bo + 40),
        );
        let raw_q = Quat::from_xyzw(
            read_f32_le(mdl, bo + 44),
            read_f32_le(mdl, bo + 48),
            read_f32_le(mdl, bo + 52),
            read_f32_le(mdl, bo + 56),
        );
        let q = if raw_q.length_squared() > 1e-8 && raw_q.is_finite() {
            raw_q.normalize()
        } else {
            Quat::IDENTITY
        };

        let local = Mat4::from_rotation_translation(q, pos);
        // Column-vector convention: world = parent * local
        world_mats[i] = if parent >= 0 && (parent as usize) < i {
            world_mats[parent as usize] * local
        } else {
            local
        };
    }

    // Priority: ValveBiped.weapon_bone -> ValveBiped.L_weapon_bone -> ValveBiped.Bip01_R_Hand -> bone 0
    let preferred = [
        "ValveBiped.weapon_bone",
        "ValveBiped.L_weapon_bone",
        "ValveBiped.Bip01_R_Hand",
    ];
    let mut chosen: Option<usize> = None;
    for pref in preferred {
        if let Some(idx) = names.iter().position(|n| n.eq_ignore_ascii_case(pref)) {
            chosen = Some(idx);
            break;
        }
    }
    let chosen = chosen.unwrap_or(0);
    let chosen_name = if names[chosen].trim().is_empty() {
        "ValveBiped.weapon_bone".to_owned()
    } else {
        names[chosen].clone()
    };

    let det = world_mats[chosen].determinant();
    let inv_bind = if det.is_finite() && det.abs() > 1e-10 {
        let inv = world_mats[chosen].inverse();
        if inv.is_finite() {
            inv
        } else {
            Mat4::IDENTITY
        }
    } else {
        Mat4::IDENTITY
    };
    (chosen_name, inv_bind)
}

fn resolve_weapon_material<F>(
    index: i32,
    tex_name: &str,
    cd_textures: &[String],
    asset_resolver: &F,
) -> (PreviewMaterial, Option<String>)
where
    F: Fn(&str) -> Option<Vec<u8>>,
{
    let clean_tex = tex_name
        .trim()
        .replace('\\', "/")
        .trim_start_matches('/')
        .to_owned();

    let mut vmt_bytes = None;
    for cd in cd_textures {
        let clean_cd = cd
            .trim()
            .replace('\\', "/")
            .trim_matches('/')
            .to_owned();
        let candidate = if clean_cd.is_empty() {
            format!("materials/{clean_tex}.vmt")
        } else {
            format!("materials/{clean_cd}/{clean_tex}.vmt")
        };
        if let Some(bytes) = asset_resolver(&candidate) {
            vmt_bytes = Some(bytes);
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
                        warn = Some(format!("Failed to decode weapon VTF '{base_tex}.vtf': {err}"));
                    }
                }
            }
        }
    }

    if vtf.is_none() {
        for cd in cd_textures {
            let normalized_cd = cd.trim().replace('\\', "/");
            let clean_cd = normalized_cd.trim_matches('/');
            let candidate = if clean_cd.is_empty() {
                format!("materials/{clean_tex}.vtf")
            } else {
                format!("materials/{clean_cd}/{clean_tex}.vtf")
            };
            if let Some(vtf_bytes) = asset_resolver(&candidate) {
                if let Ok(decoded) = SourceVtfReader::decode(&vtf_bytes) {
                    vtf = Some(decoded);
                    break;
                }
            }
        }
    }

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

    let (alpha_mode, alpha_cutoff, force_alpha_test, cull_mode, base_color, is_additive, is_self_illum) =
        if let Some(ref pv) = vmt {
            let mode = if pv.translucent {
                MaterialAlphaMode::Translucent
            } else if pv.alpha_test {
                MaterialAlphaMode::Cutout
            } else {
                MaterialAlphaMode::Opaque
            };
            let cull = if pv.no_cull {
                MaterialCullMode::Off
            } else {
                MaterialCullMode::Back
            };
            (
                mode,
                pv.alpha_test_reference,
                pv.alpha_test,
                cull,
                Vec4::new(pv.color2.x, pv.color2.y, pv.color2.z, pv.alpha),
                pv.additive,
                pv.self_illum,
            )
        } else {
            (
                MaterialAlphaMode::Opaque,
                0.5,
                false,
                MaterialCullMode::Back,
                Vec4::ONE,
                false,
                false,
            )
        };

    let (tex_w, tex_h, decoded_rgba) = match vtf {
        Some(t) => (t.width, t.height, Some(t.rgba_bytes)),
        None => (0, 0, None),
    };
    let (lw_w, lw_h, lw_rgba) = match lightwarp_vtf {
        Some(t) => (t.width, t.height, Some(t.rgba_bytes)),
        None => (0, 0, None),
    };

    let pm = PreviewMaterial {
        index,
        name: clean_tex,
        base_color,
        encoded_texture_bytes: None,
        decoded_rgba_bytes: decoded_rgba,
        texture_width: tex_w,
        texture_height: tex_h,
        force_alpha_test,
        alpha_mode,
        alpha_cutoff,
        render_queue: match alpha_mode {
            MaterialAlphaMode::Opaque => 2000,
            MaterialAlphaMode::Cutout => 2450,
            MaterialAlphaMode::Translucent => 3000,
        },
        cull_mode,
        is_additive,
        is_self_illum,
        is_compiled_vmt: vmt.is_some(),
        lightwarp_texture_path: vmt.as_ref().and_then(|v| v.lightwarp_texture.clone()),
        lightwarp_rgba_bytes: lw_rgba,
        lightwarp_width: lw_w,
        lightwarp_height: lw_h,
        bump_map_texture_path: vmt.as_ref().and_then(|v| v.bump_map.clone()),
        source_vmt: vmt,
        has_explicit_unity_material: false,
    };

    (pm, warn)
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
            if nv < 0 || ni < 0 || nv > 500_000 || ni > 2_000_000 {
                return false;
            }
            if nv > 0 {
                let Some(vs) = checked_rel_offset(sgo, vo, vtx.len()) else {
                    return false;
                };
                if vs
                    .checked_add((nv as usize).saturating_mul(9))
                    .is_none_or(|e| e > vtx.len())
                {
                    return false;
                }
            }
            if ni > 0 {
                let Some(is) = checked_rel_offset(sgo, io, vtx.len()) else {
                    return false;
                };
                if is
                    .checked_add((ni as usize).saturating_mul(2))
                    .is_none_or(|e| e > vtx.len())
                {
                    return false;
                }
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

#[inline]
fn checked_rel_offset(base: usize, rel: i32, limit: usize) -> Option<usize> {
    let abs = base as isize + rel as isize;
    if abs < 0 || (abs as usize) > limit {
        None
    } else {
        Some(abs as usize)
    }
}

#[inline]
fn read_i32_le(buf: &[u8], offset: usize) -> Result<i32, SourceEngineError> {
    let slice = buf
        .get(offset..offset + 4)
        .ok_or_else(|| SourceEngineError::BoundsOverflow(format!("i32 OOB at {offset}")))?;
    Ok(i32::from_le_bytes(slice.try_into().unwrap()))
}

#[inline]
fn read_u16_le(buf: &[u8], offset: usize) -> u16 {
    u16::from_le_bytes([buf[offset], buf[offset + 1]])
}

#[inline]
fn read_f32_le(buf: &[u8], offset: usize) -> f32 {
    f32::from_le_bytes([
        buf[offset],
        buf[offset + 1],
        buf[offset + 2],
        buf[offset + 3],
    ])
}

fn read_null_terminated_ascii(buf: &[u8], offset: usize, max_len: usize) -> String {
    if offset >= buf.len() {
        return String::new();
    }
    let end = buf.len().min(offset + max_len);
    let mut len = 0;
    while offset + len < end && buf[offset + len] != 0 {
        len += 1;
    }
    String::from_utf8_lossy(&buf[offset..offset + len]).into_owned()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::formats::vtf_writer::VtfWriter;
    use glam::Vec2;

    fn write_i32(buf: &mut [u8], off: usize, v: i32) {
        buf[off..off + 4].copy_from_slice(&v.to_le_bytes());
    }

    fn write_u16(buf: &mut [u8], off: usize, v: u16) {
        buf[off..off + 2].copy_from_slice(&v.to_le_bytes());
    }

    fn write_f32(buf: &mut [u8], off: usize, v: f32) {
        buf[off..off + 4].copy_from_slice(&v.to_le_bytes());
    }

    /// Builds a minimal synthetic MDL + VVD + DX90.VTX weapon bundle with 1 bone
    /// (`ValveBiped.weapon_bone` translated by `bone_offset`), 1 material, and 1 triangle.
    fn build_synthetic_weapon_bundle(bone_offset: Vec3) -> (Vec<u8>, Vec<u8>, Vec<u8>) {
        // --- MDL ---
        // Header (408) + 1 bone (216) + bone name + 1 texture (64) + tex name +
        // 1 cdtex ptr (4) + cdtex str + skinref (2) + 1 bodypart (16) + 1 model (148) + 1 mesh (116)
        let mut mdl = vec![0u8; 1024];
        mdl[0..4].copy_from_slice(b"IDST");
        write_i32(&mut mdl, 4, 48); // version

        // Bone at offset 408
        let bone_off = 408;
        write_i32(&mut mdl, 156, 1); // numbones
        write_i32(&mut mdl, 160, bone_off as i32);
        let bone_name_off = 624;
        let bone_name = b"ValveBiped.weapon_bone\0";
        mdl[bone_name_off..bone_name_off + bone_name.len()].copy_from_slice(bone_name);
        write_i32(&mut mdl, bone_off, (bone_name_off - bone_off) as i32);
        write_i32(&mut mdl, bone_off + 4, -1); // parent
        write_f32(&mut mdl, bone_off + 32, bone_offset.x);
        write_f32(&mut mdl, bone_off + 36, bone_offset.y);
        write_f32(&mut mdl, bone_off + 40, bone_offset.z);
        write_f32(&mut mdl, bone_off + 44, 0.0);
        write_f32(&mut mdl, bone_off + 48, 0.0);
        write_f32(&mut mdl, bone_off + 52, 0.0);
        write_f32(&mut mdl, bone_off + 56, 1.0); // identity quat

        // Texture at offset 660 (64 bytes)
        let tex_off = 660;
        let tex_name_off = 724;
        let tex_name = b"w_rifle_body\0";
        mdl[tex_name_off..tex_name_off + tex_name.len()].copy_from_slice(tex_name);
        write_i32(&mut mdl, 204, 1); // numtextures
        write_i32(&mut mdl, 208, tex_off as i32);
        write_i32(&mut mdl, tex_off, (tex_name_off - tex_off) as i32);

        // cdtexture at offset 740
        let cd_off = 740;
        let cd_str_off = 744;
        let cd_str = b"models/weapons/\0";
        mdl[cd_str_off..cd_str_off + cd_str.len()].copy_from_slice(cd_str);
        write_i32(&mut mdl, 212, 1); // numcdtextures
        write_i32(&mut mdl, 216, cd_off as i32);
        write_i32(&mut mdl, cd_off, cd_str_off as i32);

        // skinref at offset 764
        let skin_off = 764;
        write_i32(&mut mdl, 220, 1); // numskinref
        write_i32(&mut mdl, 224, 1); // numskinfamilies
        write_i32(&mut mdl, 228, skin_off as i32);
        write_u16(&mut mdl, skin_off, 0);

        // Bodypart at offset 768 (16 bytes) -> Model at 784 (148 bytes) -> Mesh at 932 (116 bytes)
        mdl.resize(1100, 0);
        let bp_off = 768;
        let model_off = 784;
        let mesh_off = 932;
        write_i32(&mut mdl, 232, 1); // numbodyparts
        write_i32(&mut mdl, 236, bp_off as i32);
        write_i32(&mut mdl, bp_off + 4, 1); // nummodels
        write_i32(&mut mdl, bp_off + 12, (model_off - bp_off) as i32);
        write_i32(&mut mdl, model_off + 72, 1); // nummeshes
        write_i32(&mut mdl, model_off + 76, (mesh_off - model_off) as i32);
        write_i32(&mut mdl, model_off + 84, 0); // vertexindex
        write_i32(&mut mdl, mesh_off, 0); // material index 0
        write_i32(&mut mdl, mesh_off + 16, 0); // vertexoffset 0

        let mdl_len = mdl.len() as i32;
        write_i32(&mut mdl, 76, mdl_len);

        // --- VVD ---
        // Header (64 bytes) + 3 vertices (3 * 48 = 144 bytes)
        let mut vvd = vec![0u8; 64 + 3 * 48];
        vvd[0..4].copy_from_slice(b"IDSV");
        write_i32(&mut vvd, 4, 4); // version
        write_i32(&mut vvd, 12, 1); // numLODs
        write_i32(&mut vvd, 16, 3); // numLODVertexes[0]
        write_i32(&mut vvd, 48, 0); // numFixups
        write_i32(&mut vvd, 52, 0); // fixupTableStart
        write_i32(&mut vvd, 56, 64); // vertexDataStart

        let verts = [
            (bone_offset + Vec3::new(0.0, 0.0, 0.0), Vec3::Z, Vec2::new(0.0, 0.0)),
            (bone_offset + Vec3::new(0.0, 1.0, 0.0), Vec3::Z, Vec2::new(1.0, 0.0)),
            (bone_offset + Vec3::new(0.0, 0.0, 10.0), Vec3::Z, Vec2::new(0.0, 1.0)),
        ];
        for (i, (p, n, uv)) in verts.iter().enumerate() {
            let vo = 64 + i * 48;
            write_f32(&mut vvd, vo, 1.0); // weight[0]
            vvd[vo + 15] = 1; // numbones
            write_f32(&mut vvd, vo + 16, p.x);
            write_f32(&mut vvd, vo + 20, p.y);
            write_f32(&mut vvd, vo + 24, p.z);
            write_f32(&mut vvd, vo + 28, n.x);
            write_f32(&mut vvd, vo + 32, n.y);
            write_f32(&mut vvd, vo + 36, n.z);
            write_f32(&mut vvd, vo + 40, uv.x);
            write_f32(&mut vvd, vo + 44, uv.y);
        }

        // --- VTX ---
        // Header (36) + BP (8) + Model (8) + LOD (12) + Mesh (9) + SG (25) + 3 VtxVerts (27) + 3 Indices (6)
        let bp_v = 36;
        let mod_v = bp_v + 8;
        let lod_v = mod_v + 8;
        let mesh_v = lod_v + 12;
        let sg_v = mesh_v + 9;
        let verts_v = sg_v + 25;
        let idx_v = verts_v + 3 * 9;
        let mut vtx = vec![0u8; idx_v + 6];
        write_i32(&mut vtx, 0, 7); // version
        write_i32(&mut vtx, 28, 1); // numBodyParts
        write_i32(&mut vtx, 32, bp_v as i32);
        write_i32(&mut vtx, bp_v, 1); // numModels
        write_i32(&mut vtx, bp_v + 4, (mod_v - bp_v) as i32);
        write_i32(&mut vtx, mod_v, 1); // numLODs
        write_i32(&mut vtx, mod_v + 4, (lod_v - mod_v) as i32);
        write_i32(&mut vtx, lod_v, 1); // numMeshes
        write_i32(&mut vtx, lod_v + 4, (mesh_v - lod_v) as i32);
        write_i32(&mut vtx, mesh_v, 1); // numStripGroups
        write_i32(&mut vtx, mesh_v + 4, (sg_v - mesh_v) as i32);
        write_i32(&mut vtx, sg_v, 3); // numVerts
        write_i32(&mut vtx, sg_v + 4, (verts_v - sg_v) as i32);
        write_i32(&mut vtx, sg_v + 8, 3); // numIndices
        write_i32(&mut vtx, sg_v + 12, (idx_v - sg_v) as i32);
        for i in 0..3 {
            write_u16(&mut vtx, verts_v + i * 9 + 4, i as u16); // origMeshVertID
            write_u16(&mut vtx, idx_v + i * 2, i as u16);
        }

        (mdl, vvd, vtx)
    }

    #[test]
    fn parse_weapon_mesh_transforms_into_weapon_bone_local_space_and_flips_winding() {
        let bone_offset = Vec3::new(10.0, -5.0, 42.0);
        let (mdl, vvd, vtx) = build_synthetic_weapon_bundle(bone_offset);

        let local_mesh =
            SourceWeaponMeshLoader::parse("w_test_rifle", &mdl, &vvd, &vtx, false).unwrap();
        assert_eq!(local_mesh.attachment_bone_name, "ValveBiped.weapon_bone");
        assert_eq!(local_mesh.triangle_vertices.len(), 3);
        // Winding flipped (0, 1, 2) -> (0, 2, 1), and bone_offset subtracted via invBind
        assert!((local_mesh.triangle_vertices[0].position - Vec3::ZERO).length() < 1e-4);
        assert!(
            (local_mesh.triangle_vertices[1].position - Vec3::new(0.0, 0.0, 10.0)).length() < 1e-4
        );
        assert!(
            (local_mesh.triangle_vertices[2].position - Vec3::new(0.0, 1.0, 0.0)).length() < 1e-4
        );
        assert!((local_mesh.bounds_min - Vec3::ZERO).length() < 1e-4);
        assert!((local_mesh.bounds_max - Vec3::new(0.0, 1.0, 10.0)).length() < 1e-4);

        // keep_model_space = true preserves world/bind-space coordinates
        let world_mesh =
            SourceWeaponMeshLoader::parse("w_test_rifle", &mdl, &vvd, &vtx, true).unwrap();
        assert!((world_mesh.triangle_vertices[0].position - bone_offset).length() < 1e-4);
    }

    #[test]
    fn parse_weapon_asset_resolves_vmt_and_vtf_materials_and_submeshes() {
        let (mdl, vvd, vtx) = build_synthetic_weapon_bundle(Vec3::ZERO);
        let vmt_text = br#"VertexLitGeneric { "$basetexture" "models/weapons/w_rifle_albedo" "$alphatest" "1" "$nocull" "1" }"#;
        let rgba = vec![
            255, 64, 32, 255, 255, 64, 32, 255, 255, 64, 32, 255, 255, 64, 32, 255,
        ];
        let vtf_bytes = VtfWriter::encode_rgba(
            &rgba,
            2,
            2,
            &crate::formats::vtf_writer::VtfEncodeOptions {
                force_uncompressed: true,
                require_alpha_channel: true,
                generate_mipmaps: false,
                ..Default::default()
            },
        )
        .vtf_bytes;

        let asset = SourceWeaponMeshLoader::parse_asset(
            "w_test_rifle",
            &mdl,
            &vvd,
            &vtx,
            false,
            |rel| {
                if rel.eq_ignore_ascii_case("materials/models/weapons/w_rifle_body.vmt") {
                    Some(vmt_text.to_vec())
                } else if rel.eq_ignore_ascii_case("materials/models/weapons/w_rifle_albedo.vtf") {
                    Some(vtf_bytes.clone())
                } else {
                    None
                }
            },
        )
        .unwrap();

        assert_eq!(asset.sub_meshes.len(), 1);
        assert_eq!(asset.sub_meshes[0].material_index, 0);
        assert_eq!(asset.sub_meshes[0].vertex_count, 3);
        assert_eq!(asset.materials.len(), 1);
        assert!(asset.materials[0].is_compiled_vmt);
        assert_eq!(asset.materials[0].alpha_mode, MaterialAlphaMode::Cutout);
        assert_eq!(asset.materials[0].cull_mode, MaterialCullMode::Off);
        assert_eq!(asset.materials[0].texture_width, 2);
        assert_eq!(asset.materials[0].texture_height, 2);
        let px = asset.materials[0].decoded_rgba_bytes.as_ref().unwrap();
        assert_eq!(px[0], 255);
        assert_eq!(px[1], 64);
        assert_eq!(px[2], 32);
    }
}
