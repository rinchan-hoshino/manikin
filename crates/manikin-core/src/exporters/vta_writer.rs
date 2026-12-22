//! Source Engine MDL v49 Vertex Animation (`.vta`) writer for facial blink & viseme flexes.
//!
//! Frame 0 stores the exact deduplicated base-pose positions and normals of vertices in the target
//! head SMD; subsequent frames store only sparse vertices with non-zero remaining deltas so
//! pre-baked shapes never double-apply.

use std::collections::{BTreeMap, HashMap, HashSet};
use std::fmt::Write as _;
use std::fs;
use std::io;
use std::path::Path;

use glam::Vec3;

use crate::exporters::RetargetedMeshPart;
use crate::models::SmdBone;

/// Single Source QC `flexcontroller` declaration.
#[derive(Debug, Clone, PartialEq)]
pub struct VtaFlexControllerDecl {
    pub group: String,
    pub name: String,
    pub range_min: f32,
    pub range_max: f32,
}

impl VtaFlexControllerDecl {
    pub fn new(group: impl Into<String>, name: impl Into<String>, range_min: f32, range_max: f32) -> Self {
        Self {
            group: group.into(),
            name: name.into(),
            range_min,
            range_max,
        }
    }
}

/// Complete L4D2 FACS controller binding and QC `%flex` rule expression for a canonical flex name.
#[derive(Debug, Clone, PartialEq)]
pub struct VtaFlexControllerBinding {
    pub primary_group: String,
    pub primary_controller_name: String,
    pub controllers: Vec<VtaFlexControllerDecl>,
    pub rule_expression: String,
}

/// Metadata for one exported VTA animation frame (`frame_index >= 1`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VtaFlexFrameInfo {
    pub frame_index: usize,
    pub flex_name: String,
    pub controller_name: String,
    pub controller_group: String,
    pub source_blend_shape_name: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
struct BaseVertexKey {
    px: i64,
    py: i64,
    pz: i64,
    nx: i64,
    ny: i64,
    nz: i64,
}

impl BaseVertexKey {
    fn from(p: Vec3, n: Vec3) -> Self {
        Self {
            px: (p.x as f64 * 100_000.0).round() as i64,
            py: (p.y as f64 * 100_000.0).round() as i64,
            pz: (p.z as f64 * 100_000.0).round() as i64,
            nx: (n.x as f64 * 10_000.0).round() as i64,
            ny: (n.y as f64 * 10_000.0).round() as i64,
            nz: (n.z as f64 * 10_000.0).round() as i64,
        }
    }
}

/// Writes Valve StudioMDL `version 1` `.vta` vertex animation files.
pub struct VtaWriter;

impl VtaWriter {
    pub const MIN_POSITION_DELTA_SQ_INCHES: f32 = 1e-8;
    pub const MIN_NORMAL_DELTA_SQ: f32 = 1e-7;

    /// Builds `.vta` text and frame metadata in memory. Returns `None` if no valid flex frames exist.
    pub fn build_vta_text(
        bones: &[SmdBone],
        head_part: &RetargetedMeshPart,
        exported_vertex_indices: Option<&[usize]>,
    ) -> Option<(String, Vec<VtaFlexFrameInfo>)> {
        if head_part.vertices.is_empty() || head_part.flex_channels.is_empty() {
            return None;
        }

        // Build deduplicated base vertex table (matching studiomdl's VTA position+normal vertex matching)
        let mut base_positions: Vec<Vec3> = Vec::with_capacity(head_part.vertices.len() / 3 + 16);
        let mut base_normals: Vec<Vec3> = Vec::with_capacity(head_part.vertices.len() / 3 + 16);
        let mut src_vert_to_vta_id: HashMap<usize, usize> =
            HashMap::with_capacity(head_part.vertices.len());
        let mut key_to_vta_id: HashMap<BaseVertexKey, usize> =
            HashMap::with_capacity(head_part.vertices.len() / 2 + 16);

        let mut register_vertex = |src_idx: usize| {
            if src_idx >= head_part.vertices.len() || src_vert_to_vta_id.contains_key(&src_idx) {
                return;
            }
            let v = head_part.vertices[src_idx];
            let key = BaseVertexKey::from(v.position, v.normal);
            let vta_id = *key_to_vta_id.entry(key).or_insert_with(|| {
                let id = base_positions.len();
                base_positions.push(v.position);
                let n = if v.normal.length_squared() > 1e-8 {
                    v.normal.normalize()
                } else {
                    Vec3::Z
                };
                base_normals.push(n);
                id
            });
            src_vert_to_vta_id.insert(src_idx, vta_id);
        };

        if let Some(indices) = exported_vertex_indices {
            for &idx in indices {
                register_vertex(idx);
            }
        } else {
            for idx in 0..head_part.vertices.len() {
                register_vertex(idx);
            }
        }

        if base_positions.is_empty() {
            return None;
        }

        // Build per-frame sparse vertex delta lists
        let mut frame_entries: Vec<(VtaFlexFrameInfo, Vec<(usize, Vec3, Vec3)>)> = Vec::new();
        let mut frames: Vec<VtaFlexFrameInfo> = Vec::new();
        let mut used_flex_names: HashSet<String> = HashSet::new();

        for ch in &head_part.flex_channels {
            if ch.name.trim().is_empty() || ch.vertex_indices.is_empty() {
                continue;
            }
            if !used_flex_names.insert(ch.name.to_ascii_lowercase()) {
                continue;
            }

            let mut per_vta_delta: BTreeMap<usize, (Vec3, Vec3, f32)> = BTreeMap::new();
            let count = ch.vertex_indices.len().min(ch.position_deltas.len());
            for i in 0..count {
                let src_vi = ch.vertex_indices[i];
                let Some(&vta_id) = src_vert_to_vta_id.get(&src_vi) else {
                    continue;
                };

                let dp = ch.position_deltas[i];
                let dn = ch.normal_deltas.get(i).copied().unwrap_or(Vec3::ZERO);
                let pos_mag_sq = dp.length_squared();
                if pos_mag_sq < Self::MIN_POSITION_DELTA_SQ_INCHES
                    && dn.length_squared() < Self::MIN_NORMAL_DELTA_SQ
                {
                    continue;
                }

                let replace = match per_vta_delta.get(&vta_id) {
                    Some(&(_, _, existing_mag_sq)) => pos_mag_sq > existing_mag_sq,
                    None => true,
                };
                if replace {
                    per_vta_delta.insert(vta_id, (dp, dn, pos_mag_sq));
                }
            }

            if per_vta_delta.is_empty() {
                continue;
            }

            let mut deltas: Vec<(usize, Vec3, Vec3)> = Vec::with_capacity(per_vta_delta.len());
            for (vta_id, (dp, dn, _)) in per_vta_delta {
                let target_pos = base_positions[vta_id] + dp;
                let raw_nrm = base_normals[vta_id] + dn;
                let target_nrm = if raw_nrm.length_squared() > 1e-8 {
                    raw_nrm.normalize()
                } else {
                    base_normals[vta_id]
                };
                deltas.push((vta_id, target_pos, target_nrm));
            }

            let frame_idx = frame_entries.len() + 1;
            let binding = Self::resolve_controller_binding(&ch.name);
            let info = VtaFlexFrameInfo {
                frame_index: frame_idx,
                flex_name: ch.name.clone(),
                controller_name: binding.primary_controller_name,
                controller_group: binding.primary_group,
                source_blend_shape_name: ch.source_blend_shape_name.clone(),
            };
            frames.push(info.clone());
            frame_entries.push((info, deltas));
        }

        if frame_entries.is_empty() {
            return None;
        }

        let mut out = String::with_capacity(base_positions.len() * 64 + 1024);
        out.push_str("version 1\n");

        // 1. nodes
        out.push_str("nodes\n");
        for b in bones {
            let _ = writeln!(out, "  {} \"{}\" {}", b.id, b.name, b.parent_id);
        }
        out.push_str("end\n");

        // 2. skeleton
        out.push_str("skeleton\n");
        out.push_str("time 0\n");
        for b in bones {
            let p = b.local_position;
            let r = b.local_rotation_euler;
            let _ = writeln!(
                out,
                "  {} {:.6} {:.6} {:.6} {:.6} {:.6} {:.6}",
                b.id, p.x, p.y, p.z, r.x, r.y, r.z
            );
        }
        for (info, _) in &frame_entries {
            let _ = writeln!(out, "time {}", info.frame_index);
        }
        out.push_str("end\n");

        // 3. vertexanimation
        out.push_str("vertexanimation\n");
        out.push_str("time 0\n");
        for (i, (p, n)) in base_positions.iter().zip(base_normals.iter()).enumerate() {
            let _ = writeln!(
                out,
                "  {} {:.6} {:.6} {:.6} {:.6} {:.6} {:.6}",
                i, p.x, p.y, p.z, n.x, n.y, n.z
            );
        }
        for (info, deltas) in &frame_entries {
            let _ = writeln!(out, "time {}", info.frame_index);
            for &(vta_id, pos, nrm) in deltas {
                let _ = writeln!(
                    out,
                    "  {} {:.6} {:.6} {:.6} {:.6} {:.6} {:.6}",
                    vta_id, pos.x, pos.y, pos.z, nrm.x, nrm.y, nrm.z
                );
            }
        }
        out.push_str("end\n");

        Some((out, frames))
    }

    /// Writes a `.vta` file to disk if valid flex frames exist, returning the exported frame list.
    pub fn write(
        vta_path: &Path,
        bones: &[SmdBone],
        head_part: &RetargetedMeshPart,
        exported_vertex_indices: Option<&[usize]>,
    ) -> io::Result<Vec<VtaFlexFrameInfo>> {
        let Some((text, frames)) = Self::build_vta_text(bones, head_part, exported_vertex_indices)
        else {
            return Ok(Vec::new());
        };
        if let Some(parent) = vta_path.parent() {
            if !parent.as_os_str().is_empty() {
                fs::create_dir_all(parent)?;
            }
        }
        fs::write(vta_path, text.as_bytes())?;
        Ok(frames)
    }

    /// Maps a canonical Manikin facial flex name to authentic L4D2 survivor MDL v49 FACS
    /// `flexcontroller` declarations and Source QC `%flex` rule expressions.
    pub fn resolve_controller_binding(flex_name: &str) -> VtaFlexControllerBinding {
        match flex_name.to_ascii_lowercase().as_str() {
            "blink" => VtaFlexControllerBinding {
                primary_group: "eyelid".to_owned(),
                primary_controller_name: "blink".to_owned(),
                controllers: vec![VtaFlexControllerDecl::new("eyelid", "blink", 0.0, 1.0)],
                rule_expression: "blink".to_owned(),
            },
            "left_lid_closer" => VtaFlexControllerBinding {
                primary_group: "eyelid".to_owned(),
                primary_controller_name: "left_lid_closer".to_owned(),
                controllers: vec![VtaFlexControllerDecl::new(
                    "eyelid",
                    "left_lid_closer",
                    0.0,
                    1.0,
                )],
                rule_expression: "left_lid_closer".to_owned(),
            },
            "right_lid_closer" => VtaFlexControllerBinding {
                primary_group: "eyelid".to_owned(),
                primary_controller_name: "right_lid_closer".to_owned(),
                controllers: vec![VtaFlexControllerDecl::new(
                    "eyelid",
                    "right_lid_closer",
                    0.0,
                    1.0,
                )],
                rule_expression: "right_lid_closer".to_owned(),
            },
            "lid_raiser" => VtaFlexControllerBinding {
                primary_group: "eyelid".to_owned(),
                primary_controller_name: "right_lid_raiser".to_owned(),
                controllers: vec![
                    VtaFlexControllerDecl::new("eyelid", "right_lid_raiser", 0.0, 1.0),
                    VtaFlexControllerDecl::new("eyelid", "left_lid_raiser", 0.0, 1.0),
                ],
                rule_expression: "(right_lid_raiser + left_lid_raiser) * 0.5".to_owned(),
            },
            "lid_droop" => VtaFlexControllerBinding {
                primary_group: "eyelid".to_owned(),
                primary_controller_name: "right_lid_droop".to_owned(),
                controllers: vec![
                    VtaFlexControllerDecl::new("eyelid", "right_lid_droop", 0.0, 1.0),
                    VtaFlexControllerDecl::new("eyelid", "left_lid_droop", 0.0, 1.0),
                ],
                rule_expression: "(right_lid_droop + left_lid_droop) * 0.5".to_owned(),
            },
            "jaw_drop" => VtaFlexControllerBinding {
                primary_group: "phoneme".to_owned(),
                primary_controller_name: "jaw_drop".to_owned(),
                controllers: vec![VtaFlexControllerDecl::new("phoneme", "jaw_drop", 0.0, 1.0)],
                rule_expression: "jaw_drop".to_owned(),
            },
            "lip_part" => VtaFlexControllerBinding {
                primary_group: "phoneme".to_owned(),
                primary_controller_name: "right_part".to_owned(),
                controllers: vec![
                    VtaFlexControllerDecl::new("phoneme", "right_part", 0.0, 1.0),
                    VtaFlexControllerDecl::new("phoneme", "left_part", 0.0, 1.0),
                ],
                rule_expression: "(right_part + left_part) * 0.5".to_owned(),
            },
            "lip_stretch" => VtaFlexControllerBinding {
                primary_group: "phoneme".to_owned(),
                primary_controller_name: "right_stretcher".to_owned(),
                controllers: vec![
                    VtaFlexControllerDecl::new("phoneme", "right_stretcher", 0.0, 1.0),
                    VtaFlexControllerDecl::new("phoneme", "left_stretcher", 0.0, 1.0),
                ],
                rule_expression: "(right_stretcher + left_stretcher) * 0.5".to_owned(),
            },
            "lip_funnel" => VtaFlexControllerBinding {
                primary_group: "phoneme".to_owned(),
                primary_controller_name: "right_funneler".to_owned(),
                controllers: vec![
                    VtaFlexControllerDecl::new("phoneme", "right_funneler", 0.0, 1.0),
                    VtaFlexControllerDecl::new("phoneme", "left_funneler", 0.0, 1.0),
                ],
                rule_expression: "(right_funneler + left_funneler) * 0.5".to_owned(),
            },
            "lip_pucker" => VtaFlexControllerBinding {
                primary_group: "phoneme".to_owned(),
                primary_controller_name: "right_puckerer".to_owned(),
                controllers: vec![
                    VtaFlexControllerDecl::new("phoneme", "right_puckerer", 0.0, 1.0),
                    VtaFlexControllerDecl::new("phoneme", "left_puckerer", 0.0, 1.0),
                ],
                rule_expression: "(right_puckerer + left_puckerer) * 0.5".to_owned(),
            },
            "bite" => VtaFlexControllerBinding {
                primary_group: "phoneme".to_owned(),
                primary_controller_name: "bite".to_owned(),
                controllers: vec![VtaFlexControllerDecl::new("phoneme", "bite", 0.0, 1.0)],
                rule_expression: "bite".to_owned(),
            },
            "presser" => VtaFlexControllerBinding {
                primary_group: "phoneme".to_owned(),
                primary_controller_name: "presser".to_owned(),
                controllers: vec![VtaFlexControllerDecl::new("phoneme", "presser", 0.0, 1.0)],
                rule_expression: "presser".to_owned(),
            },
            "smile" => VtaFlexControllerBinding {
                primary_group: "mouth".to_owned(),
                primary_controller_name: "right_corner_puller".to_owned(),
                controllers: vec![
                    VtaFlexControllerDecl::new("mouth", "right_corner_puller", 0.0, 1.0),
                    VtaFlexControllerDecl::new("mouth", "left_corner_puller", 0.0, 1.0),
                ],
                rule_expression: "(right_corner_puller + left_corner_puller) * 0.5".to_owned(),
            },
            _ => VtaFlexControllerBinding {
                primary_group: "phoneme".to_owned(),
                primary_controller_name: flex_name.to_owned(),
                controllers: vec![VtaFlexControllerDecl::new("phoneme", flex_name, 0.0, 1.0)],
                rule_expression: flex_name.to_owned(),
            },
        }
    }

    pub fn resolve_controller_group(flex_name: &str) -> String {
        Self::resolve_controller_binding(flex_name).primary_group
    }

    /// Resolves the QC `%flex` rule expression while applying standard Source Engine mutual-exclusion
    /// damping against `jaw_drop` when secondary mouth visemes coexist.
    pub fn resolve_rule_expression(
        flex_name: &str,
        present_flex_names: Option<&HashSet<String>>,
    ) -> String {
        let binding = Self::resolve_controller_binding(flex_name);
        let has_jaw_drop = present_flex_names
            .map(|set| set.iter().any(|n| n.eq_ignore_ascii_case("jaw_drop")))
            .unwrap_or(false);
        if has_jaw_drop
            && matches!(
                flex_name.to_ascii_lowercase().as_str(),
                "lip_part" | "lip_funnel" | "lip_pucker" | "lip_stretch"
            )
        {
            return format!("({}) * (1 - jaw_drop)", binding.rule_expression);
        }
        binding.rule_expression
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::exporters::{RetargetedFlexChannel, RetargetedSubMesh, RetargetedVertex};

    #[test]
    fn vta_writer_deduplicates_base_vertices_and_writes_sparse_frames() {
        let bones = vec![SmdBone {
            id: 0,
            name: "ValveBiped.Bip01_Head1".to_owned(),
            parent_id: -1,
            local_position: Vec3::new(0.0, 0.0, 64.0),
            ..Default::default()
        }];

        // Vertices 0 and 1 are duplicates; vertex 2 is distinct
        let v0 = RetargetedVertex {
            position: Vec3::new(1.0, -2.0, 65.0),
            normal: Vec3::new(0.0, -1.0, 0.0),
            bone0: 0,
            weight0: 1.0,
            link_count: 1,
            ..Default::default()
        };
        let v2 = RetargetedVertex {
            position: Vec3::new(-1.0, -2.0, 65.0),
            normal: Vec3::new(0.0, -1.0, 0.0),
            bone0: 0,
            weight0: 1.0,
            link_count: 1,
            ..Default::default()
        };

        let mut head = RetargetedMeshPart::default();
        head.name = "Body".to_owned();
        head.vertices = vec![v0, v0, v2];
        head.sub_meshes.push(RetargetedSubMesh {
            material_index: 0,
            start_vertex: 0,
            vertex_count: 3,
        });
        head.flex_channels.push(RetargetedFlexChannel {
            name: "blink".to_owned(),
            source_blend_shape_name: "Blink".to_owned(),
            vertex_indices: vec![0, 2],
            position_deltas: vec![Vec3::new(0.0, 0.0, -0.25), Vec3::ZERO], // vertex 2 zero delta -> omitted
            normal_deltas: vec![Vec3::ZERO, Vec3::ZERO],
        });
        head.flex_channels.push(RetargetedFlexChannel {
            name: "jaw_drop".to_owned(),
            source_blend_shape_name: "vrc.v_aa".to_owned(),
            vertex_indices: vec![2],
            position_deltas: vec![Vec3::new(0.0, 0.0, -0.50)],
            normal_deltas: vec![Vec3::ZERO],
        });

        let (text, frames) =
            VtaWriter::build_vta_text(&bones, &head, None).expect("vta text should be generated");
        assert_eq!(frames.len(), 2);
        assert_eq!(frames[0].frame_index, 1);
        assert_eq!(frames[0].flex_name, "blink");
        assert_eq!(frames[1].frame_index, 2);
        assert_eq!(frames[1].flex_name, "jaw_drop");

        assert!(text.starts_with("version 1\n"));
        assert!(text.contains("vertexanimation\ntime 0\n"));
        // Deduplicated base table has only 2 entries (0 and 1), not 3
        let va_section = text.split("vertexanimation\n").nth(1).unwrap();
        let time0_block = va_section.split("time 1\n").next().unwrap();
        let base_lines: Vec<&str> = time0_block
            .lines()
            .filter(|l| l.starts_with("  "))
            .collect();
        assert_eq!(base_lines.len(), 2);
        assert!(text.contains("time 1\n  0 1.000000 -2.000000 64.750000"));
        assert!(text.contains("time 2\n  1 -1.000000 -2.000000 64.500000"));
    }

    #[test]
    fn vta_rule_expression_applies_jaw_drop_damping() {
        let mut present = HashSet::new();
        present.insert("jaw_drop".to_owned());
        present.insert("lip_part".to_owned());
        present.insert("blink".to_owned());

        assert_eq!(
            VtaWriter::resolve_rule_expression("lip_part", Some(&present)),
            "((right_part + left_part) * 0.5) * (1 - jaw_drop)"
        );
        assert_eq!(
            VtaWriter::resolve_rule_expression("blink", Some(&present)),
            "blink"
        );
        assert_eq!(
            VtaWriter::resolve_rule_expression("lip_part", None),
            "(right_part + left_part) * 0.5"
        );
    }
}
