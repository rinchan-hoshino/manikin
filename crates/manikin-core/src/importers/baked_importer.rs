//! Native zero-dependency importer for Unity NDMF baked avatar bundles (`.manikin` / `.manikin.zip`)
//! exported by `UnityBridge/ManikinBakedExporter.cs` (v23).
//!
//! Also provides [`UnityMaterialAlphaClassifier`] (first-principles alpha mode classification)
//! and deterministic `"MKMB"` v2 writer / `.manikin.zip` packer helpers.

use std::collections::HashSet;
use std::fs::File;
use std::io::{self, Cursor, Read, Seek, Write};
use std::path::Path;

use byteorder::{LittleEndian, ReadBytesExt, WriteBytesExt};
use glam::{Mat4, Quat, Vec2, Vec3, Vec4};
use serde_json::Value;
use thiserror::Error;
use zip::write::SimpleFileOptions;
use zip::{CompressionMethod, ZipArchive, ZipWriter};

use crate::math;
use crate::models::{
    AvatarBlendShapeChannel, AvatarBone, AvatarFacialMapping, AvatarMaterial, AvatarMeshPart,
    AvatarScene, AvatarSubMesh, AvatarTexture, AvatarVertex, BoneConstraintSourceSpec,
    BoneConstraintSpec, BoneConstraintType, BoneWeight4, HumanoidBone, MaterialAlphaMode,
    MaterialCullMode, PhysBoneChainSpec, PhysBoneColliderSpec, RotationConstraintSourceSpec,
    RotationConstraintSpec,
};

#[derive(Debug, Error)]
pub enum BakedImportError {
    #[error("Manikin baked bundle not found: {0}")]
    NotFound(String),
    #[error("I/O error while reading baked bundle: {0}")]
    Io(#[from] io::Error),
    #[error("Zip archive error: {0}")]
    Zip(#[from] zip::result::ZipError),
    #[error("Invalid manifest JSON: {0}")]
    Json(#[from] serde_json::Error),
    #[error("Invalid Manikin baked bundle: {0}")]
    InvalidData(String),
}

/// Native importer for `.manikin` / `.manikin.zip` bundles exported by UnityBridge.
pub struct ManikinBakedImporter;

impl ManikinBakedImporter {
    pub const MANIFEST_FORMAT_TAG: &'static str = "manikin-baked";
    /// Little-endian `"MKMB"` magic (`0x424D4B4D`).
    pub const BINARY_MAGIC: i32 = 0x424D_4B4D;

    pub fn can_import(path: impl AsRef<Path>) -> bool {
        let path = path.as_ref();
        if !path.is_file() {
            return false;
        }
        let lower = path
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or_default()
            .to_ascii_lowercase();
        if lower.ends_with(".manikin") || lower.ends_with(".manikin.zip") {
            return true;
        }
        if !lower.ends_with(".zip") {
            return false;
        }
        Self::is_baked_bundle_zip(path)
    }

    pub fn is_baked_bundle_zip(path: impl AsRef<Path>) -> bool {
        let Ok(file) = File::open(path) else {
            return false;
        };
        let Ok(mut zip) = ZipArchive::new(file) else {
            return false;
        };
        let Ok(mut manifest) = zip.by_name("manifest.json") else {
            return false;
        };
        let mut text = String::new();
        if manifest.read_to_string(&mut text).is_err() {
            return false;
        }
        let Ok(val) = serde_json::from_str::<Value>(&text) else {
            return false;
        };
        val.get("format")
            .and_then(Value::as_str)
            .is_some_and(|fmt| fmt.eq_ignore_ascii_case(Self::MANIFEST_FORMAT_TAG))
    }

    pub fn import(path: impl AsRef<Path>) -> Result<AvatarScene, BakedImportError> {
        let path = path.as_ref();
        if !path.is_file() {
            return Err(BakedImportError::NotFound(path.display().to_string()));
        }
        let file = File::open(path)?;
        Self::import_from_reader(file, &path.display().to_string())
    }

    pub fn import_from_reader<R: Read + Seek>(
        reader: R,
        source_path: &str,
    ) -> Result<AvatarScene, BakedImportError> {
        let mut zip = ZipArchive::new(reader)?;

        let manifest_text = {
            let mut manifest_entry = zip.by_name("manifest.json").map_err(|_| {
                BakedImportError::InvalidData(format!(
                    "Invalid Manikin baked bundle '{source_path}': missing manifest.json."
                ))
            })?;
            let mut buf = String::new();
            manifest_entry.read_to_string(&mut buf)?;
            buf
        };

        let root: Value = serde_json::from_str(&manifest_text)?;
        let format_ok = root
            .get("format")
            .and_then(Value::as_str)
            .is_some_and(|s| s.eq_ignore_ascii_case(Self::MANIFEST_FORMAT_TAG));
        if !format_ok {
            return Err(BakedImportError::InvalidData(format!(
                "Unsupported bundle format in '{source_path}'. Expected '{}'.",
                Self::MANIFEST_FORMAT_TAG
            )));
        }

        let fallback_name = Path::new(source_path)
            .file_stem()
            .and_then(|s| s.to_str())
            .filter(|s| !s.is_empty())
            .unwrap_or("Avatar")
            .to_owned();
        let avatar_name = root
            .get("avatarName")
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(ToOwned::to_owned)
            .unwrap_or(fallback_name);

        let manifest_version = root
            .get("version")
            .and_then(Value::as_i64)
            .map(|v| v as i32)
            .unwrap_or(1);
        let bridge_version = root
            .get("bridgeVersion")
            .and_then(Value::as_i64)
            .map(|v| v as i32)
            .unwrap_or(0);
        let ndmf_processed = root
            .get("ndmfProcessed")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let is_unity_lh = !root
            .get("coordinateSystem")
            .and_then(Value::as_str)
            .is_some_and(|c| c.eq_ignore_ascii_case("RightHandedYUp"));

        let mut scene = AvatarScene {
            name: avatar_name,
            source_path: source_path.to_owned(),
            source_format: if ndmf_processed {
                "VRCSDK 角色预处理".to_owned()
            } else {
                "Unity 已烘焙".to_owned()
            },
            bridge_version,
            ..AvatarScene::default()
        };
        scene.diagnostics.push(format!(
            "Imported Unity baked bundle v{manifest_version} (NDMF={ndmf_processed}, coord={}).",
            if is_unity_lh { "UnityLH" } else { "RH" }
        ));

        // 1. Bones (deterministic Unity HumanBodyBones mapping only, no name guessing)
        if let Some(bones_arr) = root.get("bones").and_then(Value::as_array) {
            for b_elem in bones_arr {
                let index = b_elem
                    .get("index")
                    .and_then(Value::as_i64)
                    .map(|v| v as i32)
                    .unwrap_or(scene.bones.len() as i32);
                let parent_index = b_elem
                    .get("parentIndex")
                    .and_then(Value::as_i64)
                    .map(|v| v as i32)
                    .unwrap_or(-1);
                let name = b_elem
                    .get("name")
                    .and_then(Value::as_str)
                    .map(ToOwned::to_owned)
                    .unwrap_or_else(|| format!("Bone_{index}"));
                let hb_str = b_elem
                    .get("humanoidBone")
                    .and_then(Value::as_str)
                    .unwrap_or_default();
                let is_spring_bone = b_elem
                    .get("isSpringBone")
                    .and_then(Value::as_bool)
                    .unwrap_or(false);

                let mut local_position = read_vec3(b_elem, "localPosition", Vec3::ZERO);
                let mut local_rotation = read_quat(b_elem, "localRotation", Quat::IDENTITY);
                let local_scale = read_vec3(b_elem, "localScale", Vec3::ONE);
                let mut world_pos = read_vec3(b_elem, "worldPosition", local_position);
                let mut world_rot = read_quat(b_elem, "worldRotation", local_rotation);
                let world_scale = read_vec3(b_elem, "worldScale", Vec3::ONE);

                if is_unity_lh {
                    local_position = math::unity_position_to_rh(local_position);
                    local_rotation = math::unity_rotation_to_rh(local_rotation);
                    world_pos = math::unity_position_to_rh(world_pos);
                    world_rot = math::unity_rotation_to_rh(world_rot);
                }

                let world_matrix =
                    Mat4::from_scale_rotation_translation(world_scale, world_rot, world_pos);
                let humanoid_role = parse_unity_humanoid_bone_name(hb_str);

                scene.bones.push(AvatarBone {
                    index,
                    parent_index,
                    name,
                    local_position,
                    local_rotation,
                    local_scale,
                    world_matrix,
                    humanoid_role,
                    is_spring_bone,
                });
            }
        }

        // 2. Materials
        if let Some(mats_arr) = root.get("materials").and_then(Value::as_array) {
            for m_elem in mats_arr {
                let index = m_elem
                    .get("index")
                    .and_then(Value::as_i64)
                    .map(|v| v as i32)
                    .unwrap_or(scene.materials.len() as i32);
                let name = m_elem
                    .get("name")
                    .and_then(Value::as_str)
                    .map(ToOwned::to_owned)
                    .unwrap_or_else(|| format!("Material_{index}"));
                let tex_file = m_elem.get("textureFile").and_then(Value::as_str);
                let base_color = read_vec4(m_elem, "baseColor", Vec4::ONE);
                let force_alpha_test = m_elem
                    .get("forceAlphaTest")
                    .and_then(Value::as_bool)
                    .unwrap_or(false);
                let alpha_mode_str = m_elem
                    .get("alphaMode")
                    .and_then(Value::as_str)
                    .unwrap_or_default();
                let alpha_mode = parse_alpha_mode(alpha_mode_str, force_alpha_test);
                let alpha_cutoff = m_elem
                    .get("alphaCutoff")
                    .and_then(Value::as_f64)
                    .map(|v| (v as f32).clamp(0.0, 1.0))
                    .unwrap_or(0.5);
                let render_queue = m_elem
                    .get("renderQueue")
                    .and_then(Value::as_i64)
                    .map(|v| v as i32)
                    .unwrap_or(-1);
                let cull_mode = parse_cull_mode(m_elem.get("cullMode"));

                let mut main_texture = None;
                if let Some(tf) = tex_file.filter(|s| !s.trim().is_empty()) {
                    if let Ok(mut tex_entry) = zip.by_name(tf) {
                        let mut bytes = Vec::new();
                        if tex_entry.read_to_end(&mut bytes).is_ok() && !bytes.is_empty() {
                            let tex_name = Path::new(tf)
                                .file_stem()
                                .and_then(|s| s.to_str())
                                .unwrap_or(tf)
                                .to_owned();
                            main_texture = Some(AvatarTexture {
                                name: tex_name,
                                source_path: tf.to_owned(),
                                encoded_bytes: bytes,
                            });
                        }
                    }
                }

                // v2 baked PNG already incorporates _Color RGBA + _AlphaMask/_ClippingMask;
                // v1 baked PNG only incorporated _Color RGB so preserve baseColor.w.
                let resolved_color = if main_texture.is_some() {
                    if manifest_version >= 2 {
                        Vec4::ONE
                    } else {
                        Vec4::new(1.0, 1.0, 1.0, base_color.w)
                    }
                } else {
                    base_color
                };

                scene.materials.push(AvatarMaterial {
                    index,
                    name,
                    texture_hint: String::new(),
                    main_texture,
                    base_color: resolved_color,
                    force_alpha_test: force_alpha_test || alpha_mode == MaterialAlphaMode::Cutout,
                    alpha_mode,
                    alpha_cutoff,
                    render_queue,
                    cull_mode,
                    has_explicit_unity_material: true,
                });
            }
        }

        // 3. Meshes
        if let Some(meshes_arr) = root.get("meshes").and_then(Value::as_array) {
            let mut used_names: HashSet<String> = HashSet::new();
            for (mesh_idx, mesh_elem) in meshes_arr.iter().enumerate() {
                let raw_name = mesh_elem
                    .get("name")
                    .and_then(Value::as_str)
                    .unwrap_or("Mesh");
                let base_name = Self::clean_part_display_name(raw_name, &format!("Mesh_{mesh_idx}"));
                let mut m_name = base_name.clone();
                let mut suffix = 1usize;
                while !used_names.insert(m_name.to_ascii_lowercase()) {
                    m_name = format!("{base_name}_{suffix}");
                    suffix += 1;
                }

                let src_node_idx = mesh_elem
                    .get("sourceNodeIndex")
                    .and_then(Value::as_i64)
                    .map(|v| v as i32)
                    .unwrap_or(-1);
                let def_active = mesh_elem
                    .get("defaultActive")
                    .and_then(Value::as_bool)
                    .unwrap_or(true);
                let Some(bin_file) = mesh_elem
                    .get("binaryFile")
                    .and_then(Value::as_str)
                    .filter(|s| !s.trim().is_empty())
                else {
                    continue;
                };

                let bin_bytes = {
                    let Ok(mut bin_entry) = zip.by_name(bin_file) else {
                        continue;
                    };
                    let mut buf = Vec::new();
                    bin_entry.read_to_end(&mut buf)?;
                    buf
                };

                let mut part = Self::read_mesh_binary(
                    &bin_bytes,
                    bin_file,
                    &m_name,
                    src_node_idx,
                    def_active,
                    is_unity_lh,
                )?;

                if let Some(intact_file) = mesh_elem
                    .get("intact1PMeshFile")
                    .and_then(Value::as_str)
                    .filter(|s| !s.trim().is_empty())
                {
                    if let Ok(mut intact_entry) = zip.by_name(intact_file) {
                        let mut intact_bytes = Vec::new();
                        intact_entry.read_to_end(&mut intact_bytes)?;
                        let intact_part = Self::read_mesh_binary(
                            &intact_bytes,
                            intact_file,
                            &format!("{m_name}_intact1p"),
                            src_node_idx,
                            def_active,
                            is_unity_lh,
                        )?;
                        if !intact_part.vertices.is_empty() {
                            part.intact_1p_mesh = Some(Box::new(intact_part));
                        }
                    }
                }

                if !part.vertices.is_empty() {
                    scene.mesh_parts.push(part);
                }
            }
        }

        // 4. PhysBone Colliders (v2)
        if let Some(cols_arr) = root.get("physBoneColliders").and_then(Value::as_array) {
            for c_elem in cols_arr {
                let index = c_elem
                    .get("index")
                    .and_then(Value::as_i64)
                    .map(|v| v as i32)
                    .unwrap_or(scene.phys_bone_colliders.len() as i32);
                let bone_index = c_elem
                    .get("boneIndex")
                    .and_then(Value::as_i64)
                    .map(|v| v as i32)
                    .unwrap_or(-1);
                let hb_str = c_elem
                    .get("humanBone")
                    .and_then(Value::as_str)
                    .unwrap_or_default();
                let shape_type = c_elem
                    .get("shapeType")
                    .and_then(Value::as_str)
                    .unwrap_or("Sphere")
                    .to_owned();
                let radius = c_elem
                    .get("radius")
                    .and_then(Value::as_f64)
                    .map(|v| v as f32)
                    .unwrap_or(0.05);
                let height = c_elem
                    .get("height")
                    .and_then(Value::as_f64)
                    .map(|v| v as f32)
                    .unwrap_or(0.0);
                let mut position = read_vec3(c_elem, "position", Vec3::ZERO);
                let mut rotation = read_quat(c_elem, "rotation", Quat::IDENTITY);
                let inside_bounds = c_elem
                    .get("insideBounds")
                    .and_then(Value::as_bool)
                    .unwrap_or(false);

                if is_unity_lh {
                    position = math::unity_position_to_rh(position);
                    rotation = math::unity_rotation_to_rh(rotation);
                }

                scene.phys_bone_colliders.push(PhysBoneColliderSpec {
                    index,
                    bone_index,
                    human_bone: parse_unity_humanoid_bone_name(hb_str),
                    shape_type,
                    radius,
                    height,
                    position,
                    rotation,
                    inside_bounds,
                });
            }
        }

        // 5. PhysBones (v2)
        if let Some(pbs_arr) = root.get("physBones").and_then(Value::as_array) {
            for pb_elem in pbs_arr {
                let root_bone_index = pb_elem
                    .get("rootBoneIndex")
                    .and_then(Value::as_i64)
                    .map(|v| v as i32)
                    .unwrap_or(-1);
                if root_bone_index < 0 {
                    continue;
                }

                let mut endpoint_position = read_vec3(pb_elem, "endpointPosition", Vec3::ZERO);
                if is_unity_lh {
                    endpoint_position = math::unity_position_to_rh(endpoint_position);
                }

                scene.phys_bones.push(PhysBoneChainSpec {
                    root_bone_index,
                    ignore_bone_indices: read_int_list(pb_elem, "ignoreBoneIndices"),
                    endpoint_position,
                    limit_type: pb_elem
                        .get("limitType")
                        .and_then(Value::as_str)
                        .unwrap_or("None")
                        .to_owned(),
                    max_angle_x: read_f32(pb_elem, "maxAngleX", 45.0),
                    max_angle_z: read_f32(pb_elem, "maxAngleZ", 0.0),
                    limit_rotation: read_vec3(pb_elem, "limitRotation", Vec3::ZERO),
                    pull: read_f32(pb_elem, "pull", 0.2),
                    spring: read_f32(pb_elem, "spring", 0.2),
                    stiffness: read_f32(pb_elem, "stiffness", 0.2),
                    gravity: read_f32(pb_elem, "gravity", 0.0),
                    gravity_falloff: read_f32(pb_elem, "gravityFalloff", 0.0),
                    immobile: read_f32(pb_elem, "immobile", 0.0),
                    radius: read_f32(pb_elem, "radius", 0.0),
                    collider_indices: read_int_list(pb_elem, "colliderIndices"),
                });
            }
        }

        // 6. Full Constraints (v3: Parent, Position, Rotation, Scale, Aim)
        if let Some(cons_arr) = root.get("constraints").and_then(Value::as_array) {
            for c_elem in cons_arr {
                let target_bone_index = c_elem
                    .get("targetBoneIndex")
                    .and_then(Value::as_i64)
                    .map(|v| v as i32)
                    .unwrap_or(-1);
                if target_bone_index < 0 {
                    continue;
                }

                let kind = parse_constraint_type(
                    c_elem
                        .get("type")
                        .and_then(Value::as_str)
                        .unwrap_or("Rotation"),
                );

                let (px, py, pz) = read_bool3(
                    c_elem,
                    "affectsPositionAxes",
                    matches!(kind, BoneConstraintType::Parent | BoneConstraintType::Position),
                );
                let (rx, ry, rz) = read_bool3(
                    c_elem,
                    "affectsRotationAxes",
                    matches!(
                        kind,
                        BoneConstraintType::Parent
                            | BoneConstraintType::Rotation
                            | BoneConstraintType::Aim
                    ),
                );
                let (sx, sy, sz) =
                    read_bool3(c_elem, "affectsScaleAxes", kind == BoneConstraintType::Scale);

                let mut translation_at_rest = read_vec3(c_elem, "translationAtRest", Vec3::ZERO);
                let mut translation_offset = read_vec3(c_elem, "translationOffset", Vec3::ZERO);
                if is_unity_lh {
                    translation_at_rest = math::unity_position_to_rh(translation_at_rest);
                    translation_offset = math::unity_position_to_rh(translation_offset);
                }

                let mut sources = Vec::new();
                if let Some(srcs_arr) = c_elem.get("sources").and_then(Value::as_array) {
                    for s_elem in srcs_arr {
                        let bone_index = s_elem
                            .get("boneIndex")
                            .and_then(Value::as_i64)
                            .map(|v| v as i32)
                            .unwrap_or(-1);
                        if bone_index < 0 {
                            continue;
                        }
                        let weight = read_f32(s_elem, "weight", 1.0);
                        let mut s_pos_off = read_vec3(s_elem, "translationOffset", Vec3::ZERO);
                        if is_unity_lh {
                            s_pos_off = math::unity_position_to_rh(s_pos_off);
                        }
                        let s_rot_off = read_vec3(s_elem, "rotationOffset", Vec3::ZERO);
                        sources.push(BoneConstraintSourceSpec {
                            bone_index,
                            weight,
                            translation_offset: s_pos_off,
                            rotation_offset: s_rot_off,
                        });
                    }
                }

                if !sources.is_empty() {
                    scene.constraints.push(BoneConstraintSpec {
                        kind,
                        target_bone_index,
                        global_weight: read_f32(c_elem, "globalWeight", 1.0),
                        locked: c_elem
                            .get("locked")
                            .and_then(Value::as_bool)
                            .unwrap_or(true),
                        affects_position_x: px,
                        affects_position_y: py,
                        affects_position_z: pz,
                        affects_rotation_x: rx,
                        affects_rotation_y: ry,
                        affects_rotation_z: rz,
                        affects_scale_x: sx,
                        affects_scale_y: sy,
                        affects_scale_z: sz,
                        translation_at_rest,
                        rotation_at_rest: read_vec3(c_elem, "rotationAtRest", Vec3::ZERO),
                        scale_at_rest: read_vec3(c_elem, "scaleAtRest", Vec3::ONE),
                        translation_offset,
                        rotation_offset: read_vec3(c_elem, "rotationOffset", Vec3::ZERO),
                        scale_offset: read_vec3(c_elem, "scaleOffset", Vec3::ONE),
                        aim_vector: read_vec3(c_elem, "aimVector", Vec3::Z),
                        up_vector: read_vec3(c_elem, "upVector", Vec3::Y),
                        sources,
                    });
                }
            }
        }

        // 7. Rotation Constraints (v2 legacy or mirrored from v3)
        if let Some(rcs_arr) = root.get("rotationConstraints").and_then(Value::as_array) {
            for rc_elem in rcs_arr {
                let target_bone_index = rc_elem
                    .get("targetBoneIndex")
                    .and_then(Value::as_i64)
                    .map(|v| v as i32)
                    .unwrap_or(-1);
                if target_bone_index < 0 {
                    continue;
                }
                let (ax, ay, az) = read_bool3(rc_elem, "affectsAxes", true);

                let mut sources = Vec::new();
                if let Some(srcs_arr) = rc_elem.get("sources").and_then(Value::as_array) {
                    for s_elem in srcs_arr {
                        let bone_index = s_elem
                            .get("boneIndex")
                            .and_then(Value::as_i64)
                            .map(|v| v as i32)
                            .unwrap_or(-1);
                        if bone_index >= 0 {
                            sources.push(RotationConstraintSourceSpec {
                                bone_index,
                                weight: read_f32(s_elem, "weight", 1.0),
                            });
                        }
                    }
                }

                if !sources.is_empty() {
                    scene.rotation_constraints.push(RotationConstraintSpec {
                        target_bone_index,
                        global_weight: read_f32(rc_elem, "globalWeight", 1.0),
                        affects_x: ax,
                        affects_y: ay,
                        affects_z: az,
                        sources,
                    });
                }
            }
        }

        // Keep Constraints and RotationConstraints synchronized for both legacy v2 and v3 manifests
        if scene.constraints.is_empty() && !scene.rotation_constraints.is_empty() {
            for rc in &scene.rotation_constraints {
                scene.constraints.push(BoneConstraintSpec {
                    kind: BoneConstraintType::Rotation,
                    target_bone_index: rc.target_bone_index,
                    global_weight: rc.global_weight,
                    affects_rotation_x: rc.affects_x,
                    affects_rotation_y: rc.affects_y,
                    affects_rotation_z: rc.affects_z,
                    sources: rc
                        .sources
                        .iter()
                        .map(|s| BoneConstraintSourceSpec {
                            bone_index: s.bone_index,
                            weight: s.weight,
                            translation_offset: Vec3::ZERO,
                            rotation_offset: Vec3::ZERO,
                        })
                        .collect(),
                    ..BoneConstraintSpec::default()
                });
            }
        } else if scene.rotation_constraints.is_empty() && !scene.constraints.is_empty() {
            for c in &scene.constraints {
                if !matches!(
                    c.kind,
                    BoneConstraintType::Rotation | BoneConstraintType::Parent
                ) || !c.affects_any_rotation()
                {
                    continue;
                }
                scene.rotation_constraints.push(RotationConstraintSpec {
                    target_bone_index: c.target_bone_index,
                    global_weight: c.global_weight,
                    affects_x: c.affects_rotation_x,
                    affects_y: c.affects_rotation_y,
                    affects_z: c.affects_rotation_z,
                    sources: c
                        .sources
                        .iter()
                        .map(|s| RotationConstraintSourceSpec {
                            bone_index: s.bone_index,
                            weight: s.weight,
                        })
                        .collect(),
                });
            }
        }

        // 8. Facial descriptor mapping
        if let Some(facial_obj) = root.get("facial").and_then(Value::as_object) {
            let viseme_blend_shapes = facial_obj
                .get("visemeBlendShapes")
                .and_then(Value::as_array)
                .map(|arr| {
                    arr.iter()
                        .map(|v| v.as_str().unwrap_or_default().to_owned())
                        .collect::<Vec<_>>()
                })
                .unwrap_or_default();
            scene.facial_mapping = Some(AvatarFacialMapping {
                viseme_mesh_name: facial_obj
                    .get("visemeMeshName")
                    .and_then(Value::as_str)
                    .map(ToOwned::to_owned),
                viseme_blend_shapes,
                eyelids_mesh_name: facial_obj
                    .get("eyelidsMeshName")
                    .and_then(Value::as_str)
                    .map(ToOwned::to_owned),
                blink_blend_shape: facial_obj
                    .get("blinkBlendShape")
                    .and_then(Value::as_str)
                    .map(ToOwned::to_owned),
                look_up_blend_shape: facial_obj
                    .get("lookUpBlendShape")
                    .and_then(Value::as_str)
                    .map(ToOwned::to_owned),
                look_down_blend_shape: facial_obj
                    .get("lookDownBlendShape")
                    .and_then(Value::as_str)
                    .map(ToOwned::to_owned),
            });
        }

        // 9. Portrait thumbnail (v3)
        if let Ok(mut thumb_entry) = zip.by_name("thumbnail.png") {
            let mut thumb_bytes = Vec::new();
            if thumb_entry.read_to_end(&mut thumb_bytes).is_ok() && !thumb_bytes.is_empty() {
                scene.thumbnail_image_bytes = Some(thumb_bytes);
            }
        }

        Ok(scene)
    }

    pub fn clean_part_display_name(raw_name: &str, fallback: &str) -> String {
        let mut cleaned = raw_name.trim();
        if cleaned.is_empty() {
            return fallback.to_owned();
        }
        cleaned = cleaned.trim_start_matches('$');
        if let Some(last_dollar) = cleaned.rfind('$') {
            if last_dollar > 0 && last_dollar + 1 < cleaned.len() {
                let tail = &cleaned[last_dollar + 1..];
                if tail.bytes().all(|b| b.is_ascii_digit()) {
                    cleaned = &cleaned[..last_dollar];
                }
            }
        }
        let cleaned = cleaned.trim();
        if cleaned.is_empty() {
            fallback.to_owned()
        } else {
            cleaned.to_owned()
        }
    }

    /// Parses a `"MKMB"` v1 or v2 binary mesh stream into an [`AvatarMeshPart`].
    pub fn read_mesh_binary(
        data: &[u8],
        entry_name: &str,
        part_name: &str,
        source_node_index: i32,
        default_active: bool,
        convert_unity_lh_to_rh: bool,
    ) -> Result<AvatarMeshPart, BakedImportError> {
        let mut cur = Cursor::new(data);

        let magic = cur.read_i32::<LittleEndian>()?;
        if magic != Self::BINARY_MAGIC {
            return Err(BakedImportError::InvalidData(format!(
                "Corrupt mesh binary '{entry_name}' (unexpected magic 0x{magic:08X})."
            )));
        }

        let version = cur.read_i32::<LittleEndian>()?;
        if version != 1 && version != 2 {
            return Err(BakedImportError::InvalidData(format!(
                "Unsupported mesh binary version {version} in '{entry_name}'."
            )));
        }

        let mut vertices_pre_baked = true;
        let mut has_normal_deltas = false;
        if version >= 2 {
            let mesh_flags = cur.read_u8()?;
            vertices_pre_baked = (mesh_flags & 0x01) != 0;
            has_normal_deltas = (mesh_flags & 0x02) != 0;
        }

        let vertex_count = cur.read_i32::<LittleEndian>()?;
        if vertex_count < 0 {
            return Err(BakedImportError::InvalidData(format!(
                "Negative vertex count {vertex_count} in '{entry_name}'."
            )));
        }
        let vertex_count = vertex_count as usize;
        let mut vertices = Vec::with_capacity(vertex_count);
        for _ in 0..vertex_count {
            let mut pos = Vec3::new(
                cur.read_f32::<LittleEndian>()?,
                cur.read_f32::<LittleEndian>()?,
                cur.read_f32::<LittleEndian>()?,
            );
            let mut nrm = Vec3::new(
                cur.read_f32::<LittleEndian>()?,
                cur.read_f32::<LittleEndian>()?,
                cur.read_f32::<LittleEndian>()?,
            );
            let uv = Vec2::new(
                cur.read_f32::<LittleEndian>()?,
                cur.read_f32::<LittleEndian>()?,
            );
            let bone0 = cur.read_i32::<LittleEndian>()?;
            let bone1 = cur.read_i32::<LittleEndian>()?;
            let bone2 = cur.read_i32::<LittleEndian>()?;
            let bone3 = cur.read_i32::<LittleEndian>()?;
            let weight0 = cur.read_f32::<LittleEndian>()?;
            let weight1 = cur.read_f32::<LittleEndian>()?;
            let weight2 = cur.read_f32::<LittleEndian>()?;
            let weight3 = cur.read_f32::<LittleEndian>()?;

            if convert_unity_lh_to_rh {
                pos = math::unity_position_to_rh(pos);
                nrm = math::unity_position_to_rh(nrm);
            }

            vertices.push(AvatarVertex {
                position: pos,
                normal: nrm,
                uv,
                weights: BoneWeight4 {
                    bone0,
                    bone1,
                    bone2,
                    bone3,
                    weight0,
                    weight1,
                    weight2,
                    weight3,
                },
            });
        }

        // Flip triangle winding when mirroring X from Unity LH -> RH
        if convert_unity_lh_to_rh {
            let mut t = 0usize;
            while t + 2 < vertices.len() {
                vertices.swap(t + 1, t + 2);
                t += 3;
            }
        }

        let sub_mesh_count = cur.read_i32::<LittleEndian>()?.max(0) as usize;
        let mut sub_meshes = Vec::with_capacity(sub_mesh_count);
        for _ in 0..sub_mesh_count {
            let material_index = cur.read_i32::<LittleEndian>()?;
            let start_vertex = cur.read_i32::<LittleEndian>()?.max(0) as usize;
            let vertex_count = cur.read_i32::<LittleEndian>()?.max(0) as usize;
            sub_meshes.push(AvatarSubMesh {
                material_index,
                start_vertex,
                vertex_count,
            });
        }

        let bs_count = cur.read_i32::<LittleEndian>()?.max(0) as usize;
        let mut blend_shapes = Vec::with_capacity(bs_count);
        for _ in 0..bs_count {
            let bs_name = read_7bit_string(&mut cur)?;
            let applied_weight = cur.read_f32::<LittleEndian>()?;
            let delta_count = cur.read_i32::<LittleEndian>()?.max(0) as usize;
            let mut vertex_indices = Vec::with_capacity(delta_count);
            let mut position_deltas = Vec::with_capacity(delta_count);
            let mut normal_deltas = if has_normal_deltas {
                Vec::with_capacity(delta_count)
            } else {
                Vec::new()
            };

            for _ in 0..delta_count {
                let mut vi = cur.read_i32::<LittleEndian>()?;
                if convert_unity_lh_to_rh {
                    match vi.rem_euclid(3) {
                        1 => vi += 1,
                        2 => vi -= 1,
                        _ => {}
                    }
                }
                let mut dp = Vec3::new(
                    cur.read_f32::<LittleEndian>()?,
                    cur.read_f32::<LittleEndian>()?,
                    cur.read_f32::<LittleEndian>()?,
                );
                if convert_unity_lh_to_rh {
                    dp = math::unity_position_to_rh(dp);
                }
                vertex_indices.push(vi);
                position_deltas.push(dp);

                if has_normal_deltas {
                    let mut dn = Vec3::new(
                        cur.read_f32::<LittleEndian>()?,
                        cur.read_f32::<LittleEndian>()?,
                        cur.read_f32::<LittleEndian>()?,
                    );
                    if convert_unity_lh_to_rh {
                        dn = math::unity_position_to_rh(dn);
                    }
                    normal_deltas.push(dn);
                }
            }

            blend_shapes.push(AvatarBlendShapeChannel {
                name: bs_name,
                vertex_indices,
                position_deltas,
                normal_deltas,
                applied_weight,
            });
        }

        let mut part = AvatarMeshPart {
            name: part_name.to_owned(),
            source_node_index,
            default_active,
            blend_shapes_pre_baked_into_vertices: vertices_pre_baked,
            vertices,
            sub_meshes,
            blend_shapes,
            ..AvatarMeshPart::default()
        };

        if !part.blend_shapes_pre_baked_into_vertices {
            part.bake_initial_blend_shapes();
        }

        Ok(part)
    }

    /// Serializes an [`AvatarMeshPart`] into the `"MKMB"` v2 binary mesh format
    /// (in the caller's coordinate space; use `coordinateSystem: "RightHandedYUp"` for lossless RH roundtrip).
    pub fn write_mesh_binary_v2(
        part: &AvatarMeshPart,
        vertices_pre_baked: bool,
        include_normal_deltas: bool,
    ) -> Result<Vec<u8>, BakedImportError> {
        let mut buf = Vec::with_capacity(64 + part.vertices.len() * 64);
        buf.write_i32::<LittleEndian>(Self::BINARY_MAGIC)?;
        buf.write_i32::<LittleEndian>(2)?;
        let mut flags = 0u8;
        if vertices_pre_baked {
            flags |= 0x01;
        }
        if include_normal_deltas {
            flags |= 0x02;
        }
        buf.write_u8(flags)?;

        buf.write_i32::<LittleEndian>(part.vertices.len() as i32)?;
        for v in &part.vertices {
            buf.write_f32::<LittleEndian>(v.position.x)?;
            buf.write_f32::<LittleEndian>(v.position.y)?;
            buf.write_f32::<LittleEndian>(v.position.z)?;
            buf.write_f32::<LittleEndian>(v.normal.x)?;
            buf.write_f32::<LittleEndian>(v.normal.y)?;
            buf.write_f32::<LittleEndian>(v.normal.z)?;
            buf.write_f32::<LittleEndian>(v.uv.x)?;
            buf.write_f32::<LittleEndian>(v.uv.y)?;
            buf.write_i32::<LittleEndian>(v.weights.bone0)?;
            buf.write_i32::<LittleEndian>(v.weights.bone1)?;
            buf.write_i32::<LittleEndian>(v.weights.bone2)?;
            buf.write_i32::<LittleEndian>(v.weights.bone3)?;
            buf.write_f32::<LittleEndian>(v.weights.weight0)?;
            buf.write_f32::<LittleEndian>(v.weights.weight1)?;
            buf.write_f32::<LittleEndian>(v.weights.weight2)?;
            buf.write_f32::<LittleEndian>(v.weights.weight3)?;
        }

        buf.write_i32::<LittleEndian>(part.sub_meshes.len() as i32)?;
        for sm in &part.sub_meshes {
            buf.write_i32::<LittleEndian>(sm.material_index)?;
            buf.write_i32::<LittleEndian>(sm.start_vertex as i32)?;
            buf.write_i32::<LittleEndian>(sm.vertex_count as i32)?;
        }

        buf.write_i32::<LittleEndian>(part.blend_shapes.len() as i32)?;
        for bs in &part.blend_shapes {
            write_7bit_string(&mut buf, &bs.name)?;
            buf.write_f32::<LittleEndian>(bs.applied_weight)?;
            let count = bs.vertex_indices.len().min(bs.position_deltas.len());
            buf.write_i32::<LittleEndian>(count as i32)?;
            for i in 0..count {
                buf.write_i32::<LittleEndian>(bs.vertex_indices[i])?;
                let dp = bs.position_deltas[i];
                buf.write_f32::<LittleEndian>(dp.x)?;
                buf.write_f32::<LittleEndian>(dp.y)?;
                buf.write_f32::<LittleEndian>(dp.z)?;
                if include_normal_deltas {
                    let dn = bs.normal_deltas.get(i).copied().unwrap_or(Vec3::ZERO);
                    buf.write_f32::<LittleEndian>(dn.x)?;
                    buf.write_f32::<LittleEndian>(dn.y)?;
                    buf.write_f32::<LittleEndian>(dn.z)?;
                }
            }
        }

        Ok(buf)
    }

    /// Packs a complete `.manikin.zip` bundle (`manifest.json` v3 + `meshes/*.bin` + `textures/*` + optional `thumbnail.png`).
    pub fn pack_bundle_to_path(
        scene: &AvatarScene,
        output_path: impl AsRef<Path>,
        bridge_version: i32,
        ndmf_processed: bool,
    ) -> Result<(), BakedImportError> {
        let output_path = output_path.as_ref();
        if let Some(parent) = output_path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let file = File::create(output_path)?;
        Self::pack_bundle_to_writer(scene, file, bridge_version, ndmf_processed)
    }

    pub fn pack_bundle_to_writer<W: Write + Seek>(
        scene: &AvatarScene,
        writer: W,
        bridge_version: i32,
        ndmf_processed: bool,
    ) -> Result<(), BakedImportError> {
        let mut zip = ZipWriter::new(writer);
        let opts = SimpleFileOptions::default().compression_method(CompressionMethod::Deflated);

        let mut mats_json = Vec::with_capacity(scene.materials.len());
        for (i, mat) in scene.materials.iter().enumerate() {
            let tex_file = if let Some(tex) = &mat.main_texture {
                let rel = format!("textures/mat_{i}.png");
                zip.start_file(&rel, opts)?;
                zip.write_all(&tex.encoded_bytes)?;
                Some(rel)
            } else {
                None
            };
            let alpha_mode = match mat.alpha_mode {
                MaterialAlphaMode::Opaque => "Opaque",
                MaterialAlphaMode::Cutout => "Cutout",
                MaterialAlphaMode::Translucent => "Translucent",
            };
            let cull_mode = match mat.cull_mode {
                MaterialCullMode::Off => "Off",
                MaterialCullMode::Front => "Front",
                MaterialCullMode::Back => "Back",
            };
            mats_json.push(serde_json::json!({
                "index": mat.index,
                "name": mat.name,
                "textureFile": tex_file,
                "baseColor": [mat.base_color.x, mat.base_color.y, mat.base_color.z, mat.base_color.w],
                "forceAlphaTest": mat.force_alpha_test,
                "alphaMode": alpha_mode,
                "alphaCutoff": mat.alpha_cutoff,
                "renderQueue": mat.render_queue,
                "cullMode": cull_mode,
            }));
        }

        let mut meshes_json = Vec::with_capacity(scene.mesh_parts.len());
        for (i, part) in scene.mesh_parts.iter().enumerate() {
            let bin_rel = format!("meshes/part_{i}.bin");
            let has_normals = part
                .blend_shapes
                .iter()
                .any(|bs| !bs.normal_deltas.is_empty());
            let bin_bytes = Self::write_mesh_binary_v2(
                part,
                part.blend_shapes_pre_baked_into_vertices,
                has_normals,
            )?;
            zip.start_file(&bin_rel, opts)?;
            zip.write_all(&bin_bytes)?;

            let intact_rel = if let Some(intact) = &part.intact_1p_mesh {
                let rel = format!("meshes/part_{i}_intact1p.bin");
                let intact_bytes = Self::write_mesh_binary_v2(
                    intact,
                    intact.blend_shapes_pre_baked_into_vertices,
                    false,
                )?;
                zip.start_file(&rel, opts)?;
                zip.write_all(&intact_bytes)?;
                Some(rel)
            } else {
                None
            };

            meshes_json.push(serde_json::json!({
                "name": part.name,
                "sourceNodeIndex": part.source_node_index,
                "defaultActive": part.default_active,
                "binaryFile": bin_rel,
                "intact1PMeshFile": intact_rel,
            }));
        }

        let bones_json: Vec<Value> = scene
            .bones
            .iter()
            .map(|b| {
                let (w_scale, w_rot, w_pos) = b.world_matrix.to_scale_rotation_translation();
                let hb = format!("{:?}", b.humanoid_role);
                serde_json::json!({
                    "index": b.index,
                    "parentIndex": b.parent_index,
                    "name": b.name,
                    "humanoidBone": if b.humanoid_role == HumanoidBone::None { "" } else { hb.as_str() },
                    "isSpringBone": b.is_spring_bone,
                    "localPosition": [b.local_position.x, b.local_position.y, b.local_position.z],
                    "localRotation": [b.local_rotation.x, b.local_rotation.y, b.local_rotation.z, b.local_rotation.w],
                    "localScale": [b.local_scale.x, b.local_scale.y, b.local_scale.z],
                    "worldPosition": [w_pos.x, w_pos.y, w_pos.z],
                    "worldRotation": [w_rot.x, w_rot.y, w_rot.z, w_rot.w],
                    "worldScale": [w_scale.x, w_scale.y, w_scale.z],
                })
            })
            .collect();

        let pbs_json: Vec<Value> = scene
            .phys_bones
            .iter()
            .map(|pb| {
                serde_json::json!({
                    "rootBoneIndex": pb.root_bone_index,
                    "ignoreBoneIndices": pb.ignore_bone_indices,
                    "endpointPosition": [pb.endpoint_position.x, pb.endpoint_position.y, pb.endpoint_position.z],
                    "limitType": pb.limit_type,
                    "maxAngleX": pb.max_angle_x,
                    "maxAngleZ": pb.max_angle_z,
                    "limitRotation": [pb.limit_rotation.x, pb.limit_rotation.y, pb.limit_rotation.z],
                    "pull": pb.pull,
                    "spring": pb.spring,
                    "stiffness": pb.stiffness,
                    "gravity": pb.gravity,
                    "gravityFalloff": pb.gravity_falloff,
                    "immobile": pb.immobile,
                    "radius": pb.radius,
                    "colliderIndices": pb.collider_indices,
                })
            })
            .collect();

        let cols_json: Vec<Value> = scene
            .phys_bone_colliders
            .iter()
            .map(|c| {
                let hb = format!("{:?}", c.human_bone);
                serde_json::json!({
                    "index": c.index,
                    "boneIndex": c.bone_index,
                    "humanBone": if c.human_bone == HumanoidBone::None { "" } else { hb.as_str() },
                    "shapeType": c.shape_type,
                    "radius": c.radius,
                    "height": c.height,
                    "position": [c.position.x, c.position.y, c.position.z],
                    "rotation": [c.rotation.x, c.rotation.y, c.rotation.z, c.rotation.w],
                    "insideBounds": c.inside_bounds,
                })
            })
            .collect();

        let cons_json: Vec<Value> = scene
            .constraints
            .iter()
            .map(|c| {
                let ctype = format!("{:?}", c.kind);
                let srcs: Vec<Value> = c
                    .sources
                    .iter()
                    .map(|s| {
                        serde_json::json!({
                            "boneIndex": s.bone_index,
                            "weight": s.weight,
                            "translationOffset": [s.translation_offset.x, s.translation_offset.y, s.translation_offset.z],
                            "rotationOffset": [s.rotation_offset.x, s.rotation_offset.y, s.rotation_offset.z],
                        })
                    })
                    .collect();
                serde_json::json!({
                    "type": ctype,
                    "targetBoneIndex": c.target_bone_index,
                    "globalWeight": c.global_weight,
                    "locked": c.locked,
                    "affectsPositionAxes": [c.affects_position_x, c.affects_position_y, c.affects_position_z],
                    "affectsRotationAxes": [c.affects_rotation_x, c.affects_rotation_y, c.affects_rotation_z],
                    "affectsScaleAxes": [c.affects_scale_x, c.affects_scale_y, c.affects_scale_z],
                    "translationAtRest": [c.translation_at_rest.x, c.translation_at_rest.y, c.translation_at_rest.z],
                    "rotationAtRest": [c.rotation_at_rest.x, c.rotation_at_rest.y, c.rotation_at_rest.z],
                    "scaleAtRest": [c.scale_at_rest.x, c.scale_at_rest.y, c.scale_at_rest.z],
                    "translationOffset": [c.translation_offset.x, c.translation_offset.y, c.translation_offset.z],
                    "rotationOffset": [c.rotation_offset.x, c.rotation_offset.y, c.rotation_offset.z],
                    "scaleOffset": [c.scale_offset.x, c.scale_offset.y, c.scale_offset.z],
                    "aimVector": [c.aim_vector.x, c.aim_vector.y, c.aim_vector.z],
                    "upVector": [c.up_vector.x, c.up_vector.y, c.up_vector.z],
                    "sources": srcs,
                })
            })
            .collect();

        let facial_json = scene.facial_mapping.as_ref().map(|f| {
            serde_json::json!({
                "visemeMeshName": f.viseme_mesh_name,
                "visemeBlendShapes": f.viseme_blend_shapes,
                "eyelidsMeshName": f.eyelids_mesh_name,
                "blinkBlendShape": f.blink_blend_shape,
                "lookUpBlendShape": f.look_up_blend_shape,
                "lookDownBlendShape": f.look_down_blend_shape,
            })
        });

        let manifest = serde_json::json!({
            "format": Self::MANIFEST_FORMAT_TAG,
            "version": 3,
            "bridgeVersion": bridge_version,
            "avatarName": scene.name,
            "ndmfProcessed": ndmf_processed,
            "coordinateSystem": "RightHandedYUp",
            "bones": bones_json,
            "materials": mats_json,
            "meshes": meshes_json,
            "physBoneColliders": cols_json,
            "physBones": pbs_json,
            "constraints": cons_json,
            "facial": facial_json,
        });

        zip.start_file("manifest.json", opts)?;
        zip.write_all(serde_json::to_string_pretty(&manifest)?.as_bytes())?;

        if let Some(thumb) = &scene.thumbnail_image_bytes {
            zip.start_file("thumbnail.png", opts)?;
            zip.write_all(thumb)?;
        }

        zip.finish()?;
        Ok(())
    }
}

/// Pure-Rust mirror of UnityBridge's first-principles alpha mode classification
/// (`ManikinBakedExporter.ResolveAlphaMode`) for deterministic offline verification.
#[derive(Debug, Clone, Default)]
pub struct MaterialClassificationInput {
    pub shader_name: String,
    pub render_type: String,
    pub render_queue: i32,
    pub base_color_alpha: f32,
    pub has_z_write: bool,
    pub z_write_on: bool,
    pub has_transparent_mode: bool,
    pub transparent_mode: f32,
    pub dst_blend: i32,
    pub std_mode: i32,
    pub alpha_clip: bool,
    pub surface: i32,
    pub has_alpha_mask: bool,
    pub force_translucent_special: bool,
    pub is_explicit_opaque_shader: bool,
}

pub struct UnityMaterialAlphaClassifier;

impl UnityMaterialAlphaClassifier {
    pub fn compute_is_explicit_opaque_shader(input: &MaterialClassificationInput) -> bool {
        if input.force_translucent_special {
            return false;
        }
        if input.is_explicit_opaque_shader {
            return true;
        }

        let transparent_mode = if input.has_transparent_mode {
            input.transparent_mode.round() as i32
        } else {
            -1
        };

        let shader_is_special_alpha = contains_ic(&input.shader_name, "cutout")
            || contains_ic(&input.shader_name, "transparent")
            || contains_ic(&input.shader_name, "alphatest")
            || contains_ic(&input.shader_name, "glass")
            || contains_ic(&input.shader_name, "gem")
            || contains_ic(&input.shader_name, "fakeshadow")
            || contains_ic(&input.shader_name, "fur");

        if input.has_transparent_mode
            && transparent_mode == 0
            && !input.alpha_clip
            && !input.has_alpha_mask
            && !shader_is_special_alpha
        {
            return true;
        }

        if input.std_mode == 0
            && !input.has_alpha_mask
            && !input.alpha_clip
            && !shader_is_special_alpha
        {
            return true;
        }

        if input.surface == 0
            && !input.has_alpha_mask
            && !input.alpha_clip
            && !shader_is_special_alpha
        {
            return true;
        }

        if input.render_queue >= 0
            && input.render_queue < 2450
            && !input.has_alpha_mask
            && !input.alpha_clip
            && !shader_is_special_alpha
            && !contains_ic(&input.shader_name, "outline")
            && !contains_ic(&input.render_type, "cutout")
            && !contains_ic(&input.render_type, "transparent")
        {
            return true;
        }

        false
    }

    pub fn enforce_opaque_alpha(alpha_mode: MaterialAlphaMode, rgba_bytes: &mut [u8]) {
        if alpha_mode != MaterialAlphaMode::Opaque {
            return;
        }
        let mut i = 3usize;
        while i < rgba_bytes.len() {
            rgba_bytes[i] = 255;
            i += 4;
        }
    }

    pub fn normalize_cutout_threshold(cutoff: f32, has_alpha_mask: bool) -> f32 {
        if has_alpha_mask && cutoff < 0.05 {
            return 0.15;
        }
        if cutoff <= 0.0005 {
            0.5
        } else {
            cutoff.clamp(0.005, 0.98)
        }
    }

    pub fn classify(
        input: &MaterialClassificationInput,
        baked_alphas: &[f32],
        alpha_cutoff: &mut f32,
    ) -> MaterialAlphaMode {
        let transparent_mode = if input.has_transparent_mode {
            input.transparent_mode.round() as i32
        } else {
            -1
        };

        let is_explicit_opaque = Self::compute_is_explicit_opaque_shader(input);
        let is_fur_cutout = contains_ic(&input.shader_name, "furcutout");
        let is_fur_non_cutout = !is_fur_cutout && contains_ic(&input.shader_name, "fur");

        let shader_wants_cutout = is_fur_cutout
            || contains_ic(&input.shader_name, "cutout")
            || transparent_mode == 1
            || input.std_mode == 1
            || input.alpha_clip
            || contains_ic(&input.render_type, "cutout");

        let alpha_test_hint = shader_wants_cutout || input.has_alpha_mask;

        let shader_wants_blend = input.force_translucent_special
            || (!is_fur_cutout
                && (contains_ic(&input.shader_name, "transparent")
                    || contains_ic(&input.shader_name, "glass")
                    || contains_ic(&input.shader_name, "gem")
                    || is_fur_non_cutout
                    || transparent_mode >= 2
                    || input.surface == 1
                    || input.dst_blend == 10
                    || input.dst_blend == 1
                    || input.dst_blend >= 5
                    || input.std_mode == 2
                    || input.std_mode == 3
                    || (contains_ic(&input.render_type, "transparent")
                        && !contains_ic(&input.render_type, "cutout"))));

        if is_explicit_opaque {
            return MaterialAlphaMode::Opaque;
        }

        if baked_alphas.is_empty() {
            if input.force_translucent_special {
                return MaterialAlphaMode::Translucent;
            }
            if input.render_queue >= 0 && input.render_queue < 2500 {
                if alpha_test_hint {
                    *alpha_cutoff =
                        Self::normalize_cutout_threshold(*alpha_cutoff, input.has_alpha_mask);
                    return MaterialAlphaMode::Cutout;
                }
                return MaterialAlphaMode::Opaque;
            }
            if input.base_color_alpha < 0.98 {
                return MaterialAlphaMode::Translucent;
            }
            if input.has_transparent_mode && input.transparent_mode < 0.5 {
                if alpha_test_hint {
                    *alpha_cutoff =
                        Self::normalize_cutout_threshold(*alpha_cutoff, input.has_alpha_mask);
                    return MaterialAlphaMode::Cutout;
                }
                return MaterialAlphaMode::Opaque;
            }
            if shader_wants_blend {
                return MaterialAlphaMode::Translucent;
            }
            return MaterialAlphaMode::Opaque;
        }

        let total = baked_alphas.len();
        let step = if total > 65536 { total / 65536 } else { 1 };
        let mut sampled = 0usize;
        let mut transparent_count = 0usize;
        let mut semi_count = 0usize;
        let mut mid_semi_count = 0usize;
        let mut visible_count = 0usize;
        let mut sub250_count = 0usize;
        const ALPHA_250: f32 = 250.0 / 255.0;

        let mut i = 0usize;
        while i < total {
            let a = baked_alphas[i];
            sampled += 1;
            if a < ALPHA_250 {
                sub250_count += 1;
            }
            if a < 0.04 {
                transparent_count += 1;
            } else {
                visible_count += 1;
                if a < 0.96 {
                    semi_count += 1;
                }
                if (0.08..=0.88).contains(&a) {
                    mid_semi_count += 1;
                }
            }
            i += step;
        }

        let cutout_ratio = if sampled > 0 {
            transparent_count as f32 / sampled as f32
        } else {
            0.0
        };
        let semi_ratio = if sampled > 0 {
            semi_count as f32 / sampled as f32
        } else {
            0.0
        };
        let sub250_ratio = if sampled > 0 {
            sub250_count as f32 / sampled as f32
        } else {
            0.0
        };
        let opaque_ratio = if sampled > 0 {
            (sampled - sub250_count) as f32 / sampled as f32
        } else {
            1.0
        };
        let semi_of_visible = if visible_count > 0 {
            semi_count as f32 / visible_count as f32
        } else {
            0.0
        };
        let mid_semi_of_visible = if visible_count > 0 {
            mid_semi_count as f32 / visible_count as f32
        } else {
            0.0
        };
        let visible_ratio = if sampled > 0 {
            visible_count as f32 / sampled as f32
        } else {
            0.0
        };

        if !input.force_translucent_special
            && input.base_color_alpha >= 0.98
            && sub250_ratio < 0.001
        {
            return MaterialAlphaMode::Opaque;
        }

        let is_soft_gradient_overlay = !is_fur_cutout
            && (shader_wants_blend || alpha_test_hint)
            && visible_count >= 16
            && visible_ratio >= 0.0005
            && opaque_ratio < 0.25
            && ((cutout_ratio >= 0.15 && mid_semi_of_visible >= 0.45)
                || (opaque_ratio < 0.05 && mid_semi_of_visible >= 0.70));
        if is_soft_gradient_overlay {
            return MaterialAlphaMode::Translucent;
        }

        if !input.force_translucent_special && input.render_queue >= 0 && input.render_queue < 2500
        {
            if cutout_ratio > 0.0005 || alpha_test_hint {
                *alpha_cutoff =
                    Self::normalize_cutout_threshold(*alpha_cutoff, input.has_alpha_mask);
                return MaterialAlphaMode::Cutout;
            }
            return MaterialAlphaMode::Opaque;
        }

        if !input.force_translucent_special
            && input.base_color_alpha >= 0.98
            && ((input.has_z_write && input.z_write_on && opaque_ratio >= 0.80)
                || (input.has_transparent_mode && input.transparent_mode < 0.5))
        {
            if cutout_ratio > 0.0005 || alpha_test_hint {
                *alpha_cutoff =
                    Self::normalize_cutout_threshold(*alpha_cutoff, input.has_alpha_mask);
                return MaterialAlphaMode::Cutout;
            }
            return MaterialAlphaMode::Opaque;
        }

        if is_fur_cutout || (shader_wants_cutout && !shader_wants_blend) {
            *alpha_cutoff = Self::normalize_cutout_threshold(*alpha_cutoff, input.has_alpha_mask);
            return MaterialAlphaMode::Cutout;
        }

        if shader_wants_blend {
            if input.force_translucent_special
                || input.base_color_alpha < 0.98
                || semi_of_visible >= 0.20
                || semi_ratio >= 0.01
                || (sub250_ratio >= 0.002 && cutout_ratio < 0.002)
            {
                return MaterialAlphaMode::Translucent;
            }
            *alpha_cutoff = Self::normalize_cutout_threshold(*alpha_cutoff, input.has_alpha_mask);
            return MaterialAlphaMode::Cutout;
        }

        if input.base_color_alpha < 0.98 {
            return MaterialAlphaMode::Translucent;
        }

        MaterialAlphaMode::Opaque
    }
}

fn contains_ic(haystack: &str, needle_lower: &str) -> bool {
    haystack.to_ascii_lowercase().contains(needle_lower)
}

/// Reads a C# `BinaryReader.ReadString()` (7-bit LEB128 byte length prefix + UTF-8 bytes).
fn read_7bit_string<R: Read>(r: &mut R) -> Result<String, BakedImportError> {
    let mut len: usize = 0;
    let mut shift: u32 = 0;
    loop {
        if shift >= 35 {
            return Err(BakedImportError::InvalidData(
                "Invalid 7-bit encoded string length in MKMB binary".to_owned(),
            ));
        }
        let b = r.read_u8()?;
        len |= ((b & 0x7F) as usize) << shift;
        if (b & 0x80) == 0 {
            break;
        }
        shift += 7;
    }
    let mut bytes = vec![0u8; len];
    r.read_exact(&mut bytes)?;
    String::from_utf8(bytes).map_err(|e| {
        BakedImportError::InvalidData(format!("Invalid UTF-8 string in MKMB binary: {e}"))
    })
}

/// Writes a C# `BinaryWriter.Write(string)` (7-bit LEB128 byte length prefix + UTF-8 bytes).
fn write_7bit_string<W: Write>(w: &mut W, s: &str) -> io::Result<()> {
    let bytes = s.as_bytes();
    let mut v = bytes.len();
    while v >= 0x80 {
        w.write_u8(((v as u8) & 0x7F) | 0x80)?;
        v >>= 7;
    }
    w.write_u8(v as u8)?;
    w.write_all(bytes)
}

fn parse_unity_humanoid_bone_name(name: &str) -> HumanoidBone {
    let trimmed = name.trim();
    if trimmed.is_empty() {
        return HumanoidBone::None;
    }
    match trimmed.to_ascii_lowercase().as_str() {
        "hips" => HumanoidBone::Hips,
        "spine" => HumanoidBone::Spine,
        "chest" => HumanoidBone::Chest,
        "upperchest" => HumanoidBone::UpperChest,
        "neck" => HumanoidBone::Neck,
        "head" => HumanoidBone::Head,
        "lefteye" => HumanoidBone::LeftEye,
        "righteye" => HumanoidBone::RightEye,
        "jaw" => HumanoidBone::Jaw,
        "leftupperleg" => HumanoidBone::LeftUpperLeg,
        "leftlowerleg" => HumanoidBone::LeftLowerLeg,
        "leftfoot" => HumanoidBone::LeftFoot,
        "lefttoes" => HumanoidBone::LeftToes,
        "rightupperleg" => HumanoidBone::RightUpperLeg,
        "rightlowerleg" => HumanoidBone::RightLowerLeg,
        "rightfoot" => HumanoidBone::RightFoot,
        "righttoes" => HumanoidBone::RightToes,
        "leftshoulder" => HumanoidBone::LeftShoulder,
        "leftupperarm" => HumanoidBone::LeftUpperArm,
        "leftlowerarm" => HumanoidBone::LeftLowerArm,
        "lefthand" => HumanoidBone::LeftHand,
        "rightshoulder" => HumanoidBone::RightShoulder,
        "rightupperarm" => HumanoidBone::RightUpperArm,
        "rightlowerarm" => HumanoidBone::RightLowerArm,
        "righthand" => HumanoidBone::RightHand,
        "leftthumbproximal" => HumanoidBone::LeftThumbProximal,
        "leftthumbintermediate" => HumanoidBone::LeftThumbIntermediate,
        "leftthumbdistal" => HumanoidBone::LeftThumbDistal,
        "leftindexproximal" => HumanoidBone::LeftIndexProximal,
        "leftindexintermediate" => HumanoidBone::LeftIndexIntermediate,
        "leftindexdistal" => HumanoidBone::LeftIndexDistal,
        "leftmiddleproximal" => HumanoidBone::LeftMiddleProximal,
        "leftmiddleintermediate" => HumanoidBone::LeftMiddleIntermediate,
        "leftmiddledistal" => HumanoidBone::LeftMiddleDistal,
        "leftringproximal" => HumanoidBone::LeftRingProximal,
        "leftringintermediate" => HumanoidBone::LeftRingIntermediate,
        "leftringdistal" => HumanoidBone::LeftRingDistal,
        "leftlittleproximal" => HumanoidBone::LeftLittleProximal,
        "leftlittleintermediate" => HumanoidBone::LeftLittleIntermediate,
        "leftlittledistal" => HumanoidBone::LeftLittleDistal,
        "rightthumbproximal" => HumanoidBone::RightThumbProximal,
        "rightthumbintermediate" => HumanoidBone::RightThumbIntermediate,
        "rightthumbdistal" => HumanoidBone::RightThumbDistal,
        "rightindexproximal" => HumanoidBone::RightIndexProximal,
        "rightindexintermediate" => HumanoidBone::RightIndexIntermediate,
        "rightindexdistal" => HumanoidBone::RightIndexDistal,
        "rightmiddleproximal" => HumanoidBone::RightMiddleProximal,
        "rightmiddleintermediate" => HumanoidBone::RightMiddleIntermediate,
        "rightmiddledistal" => HumanoidBone::RightMiddleDistal,
        "rightringproximal" => HumanoidBone::RightRingProximal,
        "rightringintermediate" => HumanoidBone::RightRingIntermediate,
        "rightringdistal" => HumanoidBone::RightRingDistal,
        "rightlittleproximal" => HumanoidBone::RightLittleProximal,
        "rightlittleintermediate" => HumanoidBone::RightLittleIntermediate,
        "rightlittledistal" => HumanoidBone::RightLittleDistal,
        _ => HumanoidBone::None,
    }
}

fn parse_alpha_mode(s: &str, force_alpha_test: bool) -> MaterialAlphaMode {
    let trimmed = s.trim();
    if trimmed.eq_ignore_ascii_case("cutout") {
        MaterialAlphaMode::Cutout
    } else if trimmed.eq_ignore_ascii_case("translucent") {
        MaterialAlphaMode::Translucent
    } else if trimmed.eq_ignore_ascii_case("opaque") {
        MaterialAlphaMode::Opaque
    } else if force_alpha_test {
        MaterialAlphaMode::Cutout
    } else {
        MaterialAlphaMode::Opaque
    }
}

fn parse_cull_mode(val: Option<&Value>) -> MaterialCullMode {
    let Some(v) = val else {
        return MaterialCullMode::Off;
    };
    if let Some(s) = v.as_str() {
        if s.eq_ignore_ascii_case("front") {
            return MaterialCullMode::Front;
        }
        if s.eq_ignore_ascii_case("back") {
            return MaterialCullMode::Back;
        }
        return MaterialCullMode::Off;
    }
    if let Some(n) = v.as_i64() {
        return match n {
            1 => MaterialCullMode::Front,
            2 => MaterialCullMode::Back,
            _ => MaterialCullMode::Off,
        };
    }
    MaterialCullMode::Off
}

fn parse_constraint_type(s: &str) -> BoneConstraintType {
    match s.trim().to_ascii_lowercase().as_str() {
        "parent" => BoneConstraintType::Parent,
        "position" => BoneConstraintType::Position,
        "scale" => BoneConstraintType::Scale,
        "aim" => BoneConstraintType::Aim,
        _ => BoneConstraintType::Rotation,
    }
}

fn read_f32(elem: &Value, key: &str, fallback: f32) -> f32 {
    elem.get(key)
        .and_then(Value::as_f64)
        .map(|v| v as f32)
        .unwrap_or(fallback)
}

fn read_vec3(elem: &Value, key: &str, fallback: Vec3) -> Vec3 {
    let Some(arr) = elem.get(key).and_then(Value::as_array) else {
        return fallback;
    };
    if arr.len() < 3 {
        return fallback;
    }
    Vec3::new(
        arr[0].as_f64().unwrap_or(fallback.x as f64) as f32,
        arr[1].as_f64().unwrap_or(fallback.y as f64) as f32,
        arr[2].as_f64().unwrap_or(fallback.z as f64) as f32,
    )
}

fn read_vec4(elem: &Value, key: &str, fallback: Vec4) -> Vec4 {
    let Some(arr) = elem.get(key).and_then(Value::as_array) else {
        return fallback;
    };
    if arr.len() < 4 {
        return fallback;
    }
    Vec4::new(
        arr[0].as_f64().unwrap_or(fallback.x as f64) as f32,
        arr[1].as_f64().unwrap_or(fallback.y as f64) as f32,
        arr[2].as_f64().unwrap_or(fallback.z as f64) as f32,
        arr[3].as_f64().unwrap_or(fallback.w as f64) as f32,
    )
}

fn read_quat(elem: &Value, key: &str, fallback: Quat) -> Quat {
    let Some(arr) = elem.get(key).and_then(Value::as_array) else {
        return fallback;
    };
    if arr.len() < 4 {
        return fallback;
    }
    let q = Quat::from_xyzw(
        arr[0].as_f64().unwrap_or(0.0) as f32,
        arr[1].as_f64().unwrap_or(0.0) as f32,
        arr[2].as_f64().unwrap_or(0.0) as f32,
        arr[3].as_f64().unwrap_or(1.0) as f32,
    );
    if q.length_squared() > 1e-8 {
        q.normalize()
    } else {
        fallback
    }
}

fn read_bool3(elem: &Value, key: &str, fallback: bool) -> (bool, bool, bool) {
    let Some(arr) = elem.get(key).and_then(Value::as_array) else {
        return (fallback, fallback, fallback);
    };
    if arr.len() < 3 {
        return (fallback, fallback, fallback);
    }
    (
        arr[0].as_bool().unwrap_or(fallback),
        arr[1].as_bool().unwrap_or(fallback),
        arr[2].as_bool().unwrap_or(fallback),
    )
}

fn read_int_list(elem: &Value, key: &str) -> Vec<i32> {
    elem.get(key)
        .and_then(Value::as_array)
        .map(|arr| {
            arr.iter()
                .filter_map(|v| v.as_i64().map(|n| n as i32))
                .collect()
        })
        .unwrap_or_default()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample_scene() -> AvatarScene {
        let mut scene = AvatarScene {
            name: "Kipfel".to_owned(),
            bridge_version: 23,
            ..AvatarScene::default()
        };
        scene.bones.push(AvatarBone {
            index: 0,
            parent_index: -1,
            name: "Hips".to_owned(),
            local_position: Vec3::new(0.0, 0.9, 0.0),
            local_rotation: Quat::IDENTITY,
            local_scale: Vec3::ONE,
            world_matrix: Mat4::from_translation(Vec3::new(0.0, 0.9, 0.0)),
            humanoid_role: HumanoidBone::Hips,
            is_spring_bone: false,
        });
        scene.materials.push(AvatarMaterial {
            index: 0,
            name: "Body_Mat".to_owned(),
            main_texture: Some(AvatarTexture {
                name: "body".to_owned(),
                source_path: "textures/mat_0.png".to_owned(),
                encoded_bytes: vec![0x89, b'P', b'N', b'G', 1, 2, 3, 4],
            }),
            base_color: Vec4::ONE,
            force_alpha_test: true,
            alpha_mode: MaterialAlphaMode::Cutout,
            alpha_cutoff: 0.35,
            render_queue: 2450,
            cull_mode: MaterialCullMode::Back,
            has_explicit_unity_material: true,
            ..AvatarMaterial::default()
        });
        scene.mesh_parts.push(AvatarMeshPart {
            name: "Body".to_owned(),
            source_node_index: 0,
            default_active: true,
            blend_shapes_pre_baked_into_vertices: true,
            vertices: vec![
                AvatarVertex {
                    position: Vec3::new(0.0, 0.0, 0.0),
                    normal: Vec3::Z,
                    uv: Vec2::new(0.0, 0.0),
                    weights: BoneWeight4::single(0),
                },
                AvatarVertex {
                    position: Vec3::new(1.0, 0.0, 0.0),
                    normal: Vec3::Z,
                    uv: Vec2::new(1.0, 0.0),
                    weights: BoneWeight4::single(0),
                },
                AvatarVertex {
                    position: Vec3::new(0.0, 1.0, 0.0),
                    normal: Vec3::Z,
                    uv: Vec2::new(0.0, 1.0),
                    weights: BoneWeight4::single(0),
                },
            ],
            sub_meshes: vec![AvatarSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: 3,
            }],
            blend_shapes: vec![AvatarBlendShapeChannel {
                name: "Blink_L".to_owned(),
                vertex_indices: vec![0, 2],
                position_deltas: vec![Vec3::new(0.0, -0.01, 0.0), Vec3::new(0.0, -0.02, 0.0)],
                normal_deltas: vec![Vec3::new(0.0, 0.0, 0.1), Vec3::new(0.0, 0.0, 0.2)],
                applied_weight: 25.0,
            }],
            ..AvatarMeshPart::default()
        });
        scene.facial_mapping = Some(AvatarFacialMapping {
            viseme_mesh_name: Some("Body".to_owned()),
            viseme_blend_shapes: vec!["sil".to_owned(), "aa".to_owned()],
            eyelids_mesh_name: Some("Body".to_owned()),
            blink_blend_shape: Some("Blink_L".to_owned()),
            look_up_blend_shape: None,
            look_down_blend_shape: None,
        });
        scene.thumbnail_image_bytes = Some(vec![0x89, b'P', b'N', b'G', 9, 8, 7]);
        scene
    }

    #[test]
    fn mkmb_v2_binary_roundtrip_and_lh_winding_flip() {
        let scene = sample_scene();
        let part = &scene.mesh_parts[0];
        let bytes = ManikinBakedImporter::write_mesh_binary_v2(part, true, true).unwrap();

        // RH lossless read
        let rh = ManikinBakedImporter::read_mesh_binary(&bytes, "test.bin", "Body", 0, true, false)
            .unwrap();
        assert_eq!(rh.vertices.len(), 3);
        assert_eq!(rh.blend_shapes.len(), 1);
        assert_eq!(rh.blend_shapes[0].name, "Blink_L");
        assert_eq!(rh.blend_shapes[0].vertex_indices, vec![0, 2]);
        assert_eq!(rh.blend_shapes[0].normal_deltas.len(), 2);

        // Unity LH -> RH read flips X, swaps triangle vertices (1 <-> 2), and remaps blendshape index 2 -> 1
        let lh = ManikinBakedImporter::read_mesh_binary(&bytes, "test.bin", "Body", 0, true, true)
            .unwrap();
        assert!((lh.vertices[2].position.x + 1.0).abs() < 1e-5);
        assert_eq!(lh.blend_shapes[0].vertex_indices, vec![0, 1]);
    }

    #[test]
    fn manikin_zip_bundle_full_roundtrip() {
        let scene = sample_scene();
        let mut cursor = Cursor::new(Vec::new());
        ManikinBakedImporter::pack_bundle_to_writer(&scene, &mut cursor, 23, true).unwrap();
        cursor.set_position(0);

        let loaded =
            ManikinBakedImporter::import_from_reader(cursor, "Kipfel.manikin.zip").unwrap();
        assert_eq!(loaded.name, "Kipfel");
        assert_eq!(loaded.bridge_version, 23);
        assert_eq!(loaded.bones.len(), 1);
        assert_eq!(loaded.bones[0].humanoid_role, HumanoidBone::Hips);
        assert_eq!(loaded.materials.len(), 1);
        assert_eq!(loaded.materials[0].alpha_mode, MaterialAlphaMode::Cutout);
        assert_eq!(loaded.materials[0].cull_mode, MaterialCullMode::Back);
        assert!(loaded.materials[0].main_texture.is_some());
        assert_eq!(loaded.mesh_parts.len(), 1);
        assert_eq!(loaded.mesh_parts[0].vertices.len(), 3);
        assert_eq!(loaded.mesh_parts[0].blend_shapes[0].name, "Blink_L");
        assert_eq!(
            loaded
                .facial_mapping
                .as_ref()
                .and_then(|f| f.blink_blend_shape.as_deref()),
            Some("Blink_L")
        );
        assert_eq!(
            loaded.thumbnail_image_bytes.as_deref(),
            Some(&[0x89, b'P', b'N', b'G', 9, 8, 7][..])
        );
    }

    #[test]
    fn clean_part_display_name_strips_ndmf_dollar_markers() {
        assert_eq!(
            ManikinBakedImporter::clean_part_display_name("$$Hair$12", "Mesh_0"),
            "Hair"
        );
        assert_eq!(
            ManikinBakedImporter::clean_part_display_name("   ", "Mesh_1"),
            "Mesh_1"
        );
    }

    #[test]
    fn alpha_classifier_distinguishes_opaque_cutout_and_soft_overlay() {
        let opaque_in = MaterialClassificationInput {
            shader_name: "lilToon".to_owned(),
            render_queue: 2000,
            base_color_alpha: 1.0,
            has_transparent_mode: true,
            transparent_mode: 0.0,
            ..Default::default()
        };
        let mut cutoff = 0.0;
        assert_eq!(
            UnityMaterialAlphaClassifier::classify(&opaque_in, &[1.0; 64], &mut cutoff),
            MaterialAlphaMode::Opaque
        );

        let soft_overlay = MaterialClassificationInput {
            shader_name: "lilToonTransparent".to_owned(),
            render_queue: 3000,
            base_color_alpha: 1.0,
            has_transparent_mode: true,
            transparent_mode: 2.0,
            ..Default::default()
        };
        let mut alphas = vec![0.0f32; 40];
        alphas.extend(std::iter::repeat(0.45f32).take(60));
        assert_eq!(
            UnityMaterialAlphaClassifier::classify(&soft_overlay, &alphas, &mut cutoff),
            MaterialAlphaMode::Translucent
        );
    }
}
