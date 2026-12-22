//! Lightweight Source Engine StudioMDL v48/v49 (`.mdl`), `.ani`, and `.vvd` binary reader.
//!
//! Supports full skeleton/procedural-bone parsing (`QuatInterp`, `AxisInterp`, `JiggleBone`),
//! attachments, bone controllers, hitboxes, textures/cdmaterials, bodyparts/models/meshes/flexes,
//! flex controllers & rules, pose parameters, sequences/animations, and both `STUDIO_FRAMEANIM`
//! (v49) and legacy RLE (`mstudio_rle_anim_t`) animation evaluation with 2D PoseParameter bilinear
//! blending and `STUDIO_DELTA` overlay support.

use std::collections::HashMap;
use std::fs;
use std::path::Path;

use glam::{Mat4, Quat, Vec2, Vec3};

use super::SourceEngineError;

/// Valve `mstudiobone_t::proctype` constants.
pub struct StudioProcType;

impl StudioProcType {
    pub const NONE: i32 = 0;
    pub const AXIS_INTERP: i32 = 1;
    pub const QUAT_INTERP: i32 = 2;
    pub const AIM_AT_BONE: i32 = 3;
    pub const AIM_AT_ATTACH: i32 = 4;
    pub const JIGGLE: i32 = 5;
}

/// Bitflags for `mstudiojigglebone_t::flags`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct StudioJiggleFlags(pub i32);

impl StudioJiggleFlags {
    pub const NONE: Self = Self(0);
    pub const IS_FLEXIBLE: Self = Self(0x01);
    pub const IS_RIGID: Self = Self(0x02);
    pub const HAS_YAW_CONSTRAINT: Self = Self(0x04);
    pub const HAS_PITCH_CONSTRAINT: Self = Self(0x08);
    pub const HAS_ANGLE_CONSTRAINT: Self = Self(0x10);
    pub const HAS_LENGTH_CONSTRAINT: Self = Self(0x20);
    pub const HAS_BASE_SPRING: Self = Self(0x40);

    #[inline]
    pub const fn bits(self) -> i32 {
        self.0
    }

    #[inline]
    pub const fn contains(self, other: Self) -> bool {
        (self.0 & other.0) == other.0
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SourceMdlQuatInterpTrigger {
    pub inv_tolerance: f32,
    pub trigger: Quat,
    pub pos: Vec3,
    pub quat: Quat,
}

#[derive(Debug, Clone, PartialEq)]
pub struct SourceMdlQuatInterpBone {
    pub control_bone_id: i32,
    pub triggers: Vec<SourceMdlQuatInterpTrigger>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct SourceMdlAxisInterpBone {
    pub control_bone_id: i32,
    /// `0 = X`, `1 = Y`, `2 = Z`.
    pub axis: i32,
    pub pos: [Vec3; 6],
    pub quat: [Quat; 6],
}

#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct SourceMdlJiggleBone {
    pub flags: StudioJiggleFlags,
    pub length: f32,
    pub tip_mass: f32,
    pub yaw_stiffness: f32,
    pub yaw_damping: f32,
    pub pitch_stiffness: f32,
    pub pitch_damping: f32,
    pub along_stiffness: f32,
    pub along_damping: f32,
    pub angle_limit: f32,
    pub min_yaw: f32,
    pub max_yaw: f32,
    pub yaw_friction: f32,
    pub yaw_bounce: f32,
    pub min_pitch: f32,
    pub max_pitch: f32,
    pub pitch_friction: f32,
    pub pitch_bounce: f32,
    pub base_mass: f32,
    pub base_stiffness: f32,
    pub base_damping: f32,
    pub base_min_left: f32,
    pub base_max_left: f32,
    pub base_left_friction: f32,
    pub base_min_up: f32,
    pub base_max_up: f32,
    pub base_up_friction: f32,
    pub base_min_forward: f32,
    pub base_max_forward: f32,
    pub base_forward_friction: f32,
}

#[derive(Debug, Clone, PartialEq)]
pub struct SourceMdlPoseParam {
    pub index: usize,
    pub name: String,
    pub flags: i32,
    pub start: f32,
    pub end: f32,
    pub loop_range: f32,
}

#[derive(Debug, Clone, PartialEq)]
pub struct SourceMdlFlexController {
    pub index: usize,
    pub kind: String,
    pub name: String,
    pub min: f32,
    pub max: f32,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SourceMdlFlexOp {
    pub op: i32,
    pub index: i32,
    pub value: f32,
}

#[derive(Debug, Clone, PartialEq)]
pub struct SourceMdlFlexRule {
    pub flex: i32,
    pub ops: Vec<SourceMdlFlexOp>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct SourceMdlAttachment {
    pub index: usize,
    pub name: String,
    pub flags: u32,
    pub local_bone: i32,
    /// Valve 3×4 row-major attachment local transform matrix.
    pub local: [f32; 12],
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SourceMdlBoneController {
    pub index: usize,
    pub bone: i32,
    pub kind: i32,
    pub start: f32,
    pub end: f32,
    pub rest: i32,
    pub input_field: i32,
}

#[derive(Debug, Clone, PartialEq)]
pub struct SourceMdlHitbox {
    pub bone: i32,
    pub group: i32,
    pub bbmin: Vec3,
    pub bbmax: Vec3,
    pub name: String,
}

#[derive(Debug, Clone, PartialEq)]
pub struct SourceMdlHitboxSet {
    pub name: String,
    pub hitboxes: Vec<SourceMdlHitbox>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct SourceMdlBone {
    pub id: i32,
    pub name: String,
    pub parent_id: i32,
    pub local_position: Vec3,
    pub local_quaternion: Quat,
    pub local_euler: Vec3,
    pub pos_scale: Vec3,
    pub rot_scale: Vec3,
    /// Valve `poseToBone` 3×4 row-major inverse bind matrix.
    pub pose_to_bone: [f32; 12],
    pub q_alignment: Quat,
    pub flags: i32,
    pub proc_type: i32,
    pub quat_interp: Option<SourceMdlQuatInterpBone>,
    pub axis_interp: Option<SourceMdlAxisInterpBone>,
    pub jiggle_bone: Option<SourceMdlJiggleBone>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct SourceMdlSequenceInfo {
    pub index: usize,
    pub label: String,
    pub activity_name: String,
    pub flags: i32,
    pub group_size_x: i32,
    pub group_size_y: i32,
    pub param_index_0: i32,
    pub param_index_1: i32,
    pub param_start_0: f32,
    pub param_start_1: f32,
    pub param_end_0: f32,
    pub param_end_1: f32,
    pub anim_indices: Vec<i16>,
    pub bone_weights: Vec<f32>,
}

impl SourceMdlSequenceInfo {
    pub const FLAG_LOOPING: i32 = 0x0001;
    pub const FLAG_DELTA: i32 = 0x0004;
    pub const FLAG_AUTOPLAY: i32 = 0x0008;
    pub const FLAG_POST: i32 = 0x0010;
    pub const FLAG_PREDELTA: i32 = 0x0004;

    #[inline]
    pub fn is_looping(&self) -> bool {
        (self.flags & Self::FLAG_LOOPING) != 0
    }

    #[inline]
    pub fn is_delta(&self) -> bool {
        (self.flags & Self::FLAG_DELTA) != 0
    }

    #[inline]
    pub fn is_autoplay(&self) -> bool {
        (self.flags & Self::FLAG_AUTOPLAY) != 0
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct SourceMdlAnimInfo {
    pub index: usize,
    pub name: String,
    pub fps: f32,
    pub flags: i32,
    pub num_frames: i32,
    pub anim_block: i32,
    pub anim_index: i32,
    pub section_index: i32,
    pub section_frames: i32,
    pub struct_offset: usize,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SourceBonePose {
    pub local_position: Vec3,
    pub local_rotation: Quat,
}

impl Default for SourceBonePose {
    fn default() -> Self {
        Self {
            local_position: Vec3::ZERO,
            local_rotation: Quat::IDENTITY,
        }
    }
}

impl SourceBonePose {
    #[inline]
    pub const fn new(local_position: Vec3, local_rotation: Quat) -> Self {
        Self {
            local_position,
            local_rotation,
        }
    }
}

/// Skinned LOD0 vertex read from a Valve `.vvd` (`IDSV`) vertex data file.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct VvdSkinnedVertex {
    pub position: Vec3,
    pub normal: Vec3,
    pub uv: Vec2,
    pub bone0: u8,
    pub bone1: u8,
    pub bone2: u8,
    pub num_bones: u8,
    pub weight0: f32,
    pub weight1: f32,
    pub weight2: f32,
}

/// Single sparse vertex delta inside an MDL embedded facial flex block.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct MdlFlexVertAnim {
    pub local_vertex_index: u16,
    pub pos_delta: Vec3,
    pub normal_delta: Vec3,
}

#[derive(Debug, Clone, PartialEq)]
pub struct MdlFlexBlock {
    pub flex_desc_index: i32,
    pub flex_name: String,
    pub vert_anims: Vec<MdlFlexVertAnim>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct MdlMeshDesc {
    pub material_index: i32,
    pub num_vertices: i32,
    pub base_vertex_offset: usize,
    pub flex_blocks: Vec<MdlFlexBlock>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct MdlModelDesc {
    pub name: String,
    pub meshes: Vec<MdlMeshDesc>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct MdlBodyPartDesc {
    pub name: String,
    pub models: Vec<MdlModelDesc>,
}

// Animation & per-bone track flags matching Valve studio.h
const STUDIO_ANIM_DELTA: i32 = 0x0004;
const STUDIO_ANIM_ALLZEROS: i32 = 0x0020;
const STUDIO_FRAMEANIM: i32 = 0x0040;

const FRAME_RAWPOS: u8 = 0x01;
const FRAME_RAWROT: u8 = 0x02;
const FRAME_ANIMPOS: u8 = 0x04;
const FRAME_ANIMROT: u8 = 0x08;
const FRAME_FULLANIMPOS: u8 = 0x10;
const FRAME_CONST_POS2: u8 = 0x20;
const FRAME_CONST_ROT2: u8 = 0x40;
const FRAME_ANIM_ROT2: u8 = 0x80;

const RLE_RAWPOS: u8 = 0x01;
const RLE_RAWROT: u8 = 0x02;
const RLE_ANIMPOS: u8 = 0x04;
const RLE_ANIMROT: u8 = 0x08;
const RLE_DELTA: u8 = 0x10;
const RLE_RAWROT2: u8 = 0x20;

/// Parsed Source Engine MDL v48/v49 (+ optional companion `.ani`) archive.
#[derive(Debug, Clone)]
pub struct SourceMdlArchive {
    mdl: Vec<u8>,
    ani: Option<Vec<u8>>,
    anim_blocks: Vec<(i32, i32)>,
    pub version: i32,
    pub name: String,
    pub bones: Vec<SourceMdlBone>,
    pub attachments: Vec<SourceMdlAttachment>,
    pub bone_controllers: Vec<SourceMdlBoneController>,
    pub hitbox_sets: Vec<SourceMdlHitboxSet>,
    pub sequences: Vec<SourceMdlSequenceInfo>,
    pub animations: Vec<SourceMdlAnimInfo>,
    pub pose_parameters: Vec<SourceMdlPoseParam>,
    pub include_models: Vec<String>,
    pub texture_names: Vec<String>,
    pub cd_textures: Vec<String>,
    pub skin_ref_table: Vec<i16>,
    pub body_parts: Vec<MdlBodyPartDesc>,
    pub flex_descriptions: Vec<String>,
    pub flex_controllers: Vec<SourceMdlFlexController>,
    pub flex_rules: Vec<SourceMdlFlexRule>,
}

impl SourceMdlArchive {
    /// Loads an `.mdl` (and optional companion `.ani`) from disk.
    pub fn load(
        mdl_path: impl AsRef<Path>,
        ani_path: Option<&Path>,
    ) -> Result<Self, SourceEngineError> {
        let mdl_path = mdl_path.as_ref();
        let mdl = fs::read(mdl_path)?;
        let ani = if let Some(ap) = ani_path {
            if ap.is_file() {
                Some(fs::read(ap)?)
            } else {
                None
            }
        } else {
            let companion = mdl_path.with_extension("ani");
            if companion.is_file() {
                Some(fs::read(companion)?)
            } else {
                None
            }
        };
        Self::parse(mdl, ani)
    }

    /// Parses raw `.mdl` (and optional `.ani`) bytes into a [`SourceMdlArchive`].
    pub fn parse(mdl: Vec<u8>, ani: Option<Vec<u8>>) -> Result<Self, SourceEngineError> {
        if mdl.len() < 408 {
            return Err(SourceEngineError::InvalidData(format!(
                "MDL file too small ({} bytes, need >= 408)",
                mdl.len()
            )));
        }

        if &mdl[0..4] != b"IDST" {
            let magic = String::from_utf8_lossy(&mdl[0..4]);
            return Err(SourceEngineError::InvalidData(format!(
                "Invalid MDL magic '{magic}'"
            )));
        }

        let version = read_i32_le(&mdl, 4)?;
        let name = read_cstr_ascii(&mdl, 12, 64);

        let bone_count = read_i32_le(&mdl, 156)?;
        let bone_offset = read_i32_le(&mdl, 160)?;
        let local_anim_count = read_i32_le(&mdl, 180)?;
        let local_anim_offset = read_i32_le(&mdl, 184)?;
        let local_seq_count = read_i32_le(&mdl, 188)?;
        let local_seq_offset = read_i32_le(&mdl, 192)?;

        let num_anim_blocks = read_i32_le(&mdl, 352)?;
        let anim_block_offset = read_i32_le(&mdl, 356)?;

        let mut anim_blocks = Vec::new();
        if num_anim_blocks > 0 && anim_block_offset > 0 {
            let count = (num_anim_blocks as usize).min(4096);
            if let Some(end) = checked_offset_end(anim_block_offset, count, 8, mdl.len()) {
                let base = anim_block_offset as usize;
                if end <= mdl.len() {
                    anim_blocks.reserve(count);
                    for i in 0..count {
                        let o = base + i * 8;
                        anim_blocks.push((read_i32_le(&mdl, o)?, read_i32_le(&mdl, o + 4)?));
                    }
                }
            }
        }

        // Bones (mstudiobone_t = 216 bytes)
        let mut bones = Vec::new();
        if bone_count > 0 && bone_offset > 0 {
            let count = (bone_count as usize).min(2048);
            bones.reserve(count);
            for i in 0..count {
                let Some(bo) = checked_elem_offset(bone_offset, i, 216, mdl.len()) else {
                    break;
                };
                let sz_name_idx = read_i32_le(&mdl, bo)?;
                let parent = read_i32_le(&mdl, bo + 4)?;
                let b_name = checked_rel_offset(bo, sz_name_idx, mdl.len())
                    .map(|o| read_cstr_ascii(&mdl, o, 128))
                    .unwrap_or_default();

                let pos = read_vec3(&mdl, bo + 32)?;
                let raw_q = read_quat(&mdl, bo + 44)?;
                let local_quat = normalize_quat_or_identity(raw_q);
                let euler = read_vec3(&mdl, bo + 60)?;
                let pos_scale = read_vec3(&mdl, bo + 72)?;
                let rot_scale = read_vec3(&mdl, bo + 84)?;

                let mut pose_to_bone = [0.0f32; 12];
                for (k, slot) in pose_to_bone.iter_mut().enumerate() {
                    *slot = read_f32_le(&mdl, bo + 96 + k * 4)?;
                }
                let q_alignment = normalize_quat_or_identity(read_quat(&mdl, bo + 144)?);
                let flags = read_i32_le(&mdl, bo + 160)?;
                let proc_type = read_i32_le(&mdl, bo + 164)?;
                let proc_index = read_i32_le(&mdl, bo + 168)?;

                let mut quat_interp = None;
                let mut axis_interp = None;
                let mut jiggle_bone = None;

                if proc_type != StudioProcType::NONE && proc_index > 0 {
                    if let Some(po) = checked_rel_offset(bo, proc_index, mdl.len()) {
                        if proc_type == StudioProcType::QUAT_INTERP && po + 12 <= mdl.len() {
                            let control = read_i32_le(&mdl, po)?;
                            let num_triggers = read_i32_le(&mdl, po + 4)?;
                            let trigger_index = read_i32_le(&mdl, po + 8)?;
                            if num_triggers > 0 && num_triggers <= 128 {
                                if let Some(trig_start) =
                                    checked_rel_offset(po, trigger_index, mdl.len())
                                {
                                    let nt = num_triggers as usize;
                                    if trig_start
                                        .checked_add(nt * 48)
                                        .is_some_and(|e| e <= mdl.len())
                                    {
                                        let mut triggers = Vec::with_capacity(nt);
                                        for t in 0..nt {
                                            let to = trig_start + t * 48;
                                            let inv_tol = read_f32_le(&mdl, to)?;
                                            let trig_q =
                                                normalize_quat_or_identity(read_quat(&mdl, to + 4)?);
                                            let t_pos = read_vec3(&mdl, to + 20)?;
                                            let t_quat = normalize_quat_or_identity(read_quat(
                                                &mdl,
                                                to + 32,
                                            )?);
                                            triggers.push(SourceMdlQuatInterpTrigger {
                                                inv_tolerance: inv_tol,
                                                trigger: trig_q,
                                                pos: t_pos,
                                                quat: t_quat,
                                            });
                                        }
                                        quat_interp = Some(SourceMdlQuatInterpBone {
                                            control_bone_id: control,
                                            triggers,
                                        });
                                    }
                                }
                            }
                        } else if proc_type == StudioProcType::AXIS_INTERP && po + 176 <= mdl.len() {
                            let control = read_i32_le(&mdl, po)?;
                            let axis = read_i32_le(&mdl, po + 4)?;
                            let mut a_pos = [Vec3::ZERO; 6];
                            let mut a_quat = [Quat::IDENTITY; 6];
                            for k in 0..6 {
                                a_pos[k] = read_vec3(&mdl, po + 8 + k * 12)?;
                                a_quat[k] =
                                    normalize_quat_or_identity(read_quat(&mdl, po + 80 + k * 16)?);
                            }
                            axis_interp = Some(SourceMdlAxisInterpBone {
                                control_bone_id: control,
                                axis,
                                pos: a_pos,
                                quat: a_quat,
                            });
                        } else if proc_type == StudioProcType::JIGGLE && po + 72 <= mdl.len() {
                            let has_base = po + 120 <= mdl.len();
                            jiggle_bone = Some(SourceMdlJiggleBone {
                                flags: StudioJiggleFlags(read_i32_le(&mdl, po)?),
                                length: read_f32_le(&mdl, po + 4)?,
                                tip_mass: read_f32_le(&mdl, po + 8)?,
                                yaw_stiffness: read_f32_le(&mdl, po + 12)?,
                                yaw_damping: read_f32_le(&mdl, po + 16)?,
                                pitch_stiffness: read_f32_le(&mdl, po + 20)?,
                                pitch_damping: read_f32_le(&mdl, po + 24)?,
                                along_stiffness: read_f32_le(&mdl, po + 28)?,
                                along_damping: read_f32_le(&mdl, po + 32)?,
                                angle_limit: read_f32_le(&mdl, po + 36)?,
                                min_yaw: read_f32_le(&mdl, po + 40)?,
                                max_yaw: read_f32_le(&mdl, po + 44)?,
                                yaw_friction: read_f32_le(&mdl, po + 48)?,
                                yaw_bounce: read_f32_le(&mdl, po + 52)?,
                                min_pitch: read_f32_le(&mdl, po + 56)?,
                                max_pitch: read_f32_le(&mdl, po + 60)?,
                                pitch_friction: read_f32_le(&mdl, po + 64)?,
                                pitch_bounce: read_f32_le(&mdl, po + 68)?,
                                base_mass: if has_base { read_f32_le(&mdl, po + 72)? } else { 0.0 },
                                base_stiffness: if has_base { read_f32_le(&mdl, po + 76)? } else { 0.0 },
                                base_damping: if has_base { read_f32_le(&mdl, po + 80)? } else { 0.0 },
                                base_min_left: if has_base { read_f32_le(&mdl, po + 84)? } else { 0.0 },
                                base_max_left: if has_base { read_f32_le(&mdl, po + 88)? } else { 0.0 },
                                base_left_friction: if has_base { read_f32_le(&mdl, po + 92)? } else { 0.0 },
                                base_min_up: if has_base { read_f32_le(&mdl, po + 96)? } else { 0.0 },
                                base_max_up: if has_base { read_f32_le(&mdl, po + 100)? } else { 0.0 },
                                base_up_friction: if has_base { read_f32_le(&mdl, po + 104)? } else { 0.0 },
                                base_min_forward: if has_base { read_f32_le(&mdl, po + 108)? } else { 0.0 },
                                base_max_forward: if has_base { read_f32_le(&mdl, po + 112)? } else { 0.0 },
                                base_forward_friction: if has_base { read_f32_le(&mdl, po + 116)? } else { 0.0 },
                            });
                        }
                    }
                }

                bones.push(SourceMdlBone {
                    id: i as i32,
                    name: b_name,
                    parent_id: parent,
                    local_position: pos,
                    local_quaternion: local_quat,
                    local_euler: euler,
                    pos_scale,
                    rot_scale,
                    pose_to_bone,
                    q_alignment,
                    flags,
                    proc_type,
                    quat_interp,
                    axis_interp,
                    jiggle_bone,
                });
            }
        }

        // Bone controllers (offset 164/168, mstudiobonecontroller_t = 56 bytes)
        let mut bone_controllers = Vec::new();
        let num_bc = read_i32_le(&mdl, 164)?;
        let bc_off = read_i32_le(&mdl, 168)?;
        if num_bc > 0 && bc_off > 0 {
            let count = (num_bc as usize).min(256);
            for i in 0..count {
                let Some(co) = checked_elem_offset(bc_off, i, 56, mdl.len()) else {
                    break;
                };
                bone_controllers.push(SourceMdlBoneController {
                    index: i,
                    bone: read_i32_le(&mdl, co)?,
                    kind: read_i32_le(&mdl, co + 4)?,
                    start: read_f32_le(&mdl, co + 8)?,
                    end: read_f32_le(&mdl, co + 12)?,
                    rest: read_i32_le(&mdl, co + 16)?,
                    input_field: read_i32_le(&mdl, co + 20)?,
                });
            }
        }

        // Hitbox sets (offset 172/176, mstudiohitboxset_t = 12 bytes, mstudiobbox_t = 68 bytes)
        let mut hitbox_sets = Vec::new();
        let num_hs = read_i32_le(&mdl, 172)?;
        let hs_off = read_i32_le(&mdl, 176)?;
        if num_hs > 0 && hs_off > 0 {
            let count = (num_hs as usize).min(128);
            for i in 0..count {
                let Some(ho) = checked_elem_offset(hs_off, i, 12, mdl.len()) else {
                    break;
                };
                let sz_idx = read_i32_le(&mdl, ho)?;
                let num_boxes = read_i32_le(&mdl, ho + 4)?;
                let box_idx = read_i32_le(&mdl, ho + 8)?;
                let set_name = checked_rel_offset(ho, sz_idx, mdl.len())
                    .filter(|_| sz_idx > 0)
                    .map(|o| read_cstr_ascii(&mdl, o, 128))
                    .unwrap_or_else(|| format!("hitboxset_{i}"));

                let mut hitboxes = Vec::new();
                if num_boxes > 0 && box_idx > 0 {
                    if let Some(box_base) = checked_rel_offset(ho, box_idx, mdl.len()) {
                        let bcount = (num_boxes as usize).min(512);
                        for b in 0..bcount {
                            let Some(bo) = box_base.checked_add(b * 68) else {
                                break;
                            };
                            if bo + 68 > mdl.len() {
                                break;
                            }
                            let b_name_idx = read_i32_le(&mdl, bo + 32)?;
                            let b_name = checked_rel_offset(bo, b_name_idx, mdl.len())
                                .filter(|_| b_name_idx > 0)
                                .map(|o| read_cstr_ascii(&mdl, o, 128))
                                .unwrap_or_default();
                            hitboxes.push(SourceMdlHitbox {
                                bone: read_i32_le(&mdl, bo)?,
                                group: read_i32_le(&mdl, bo + 4)?,
                                bbmin: read_vec3(&mdl, bo + 8)?,
                                bbmax: read_vec3(&mdl, bo + 20)?,
                                name: b_name,
                            });
                        }
                    }
                }
                hitbox_sets.push(SourceMdlHitboxSet {
                    name: set_name,
                    hitboxes,
                });
            }
        }

        // Local animations (mstudioanimdesc_t = 100 bytes)
        let mut animations = Vec::new();
        if local_anim_count > 0 && local_anim_offset > 0 {
            let count = (local_anim_count as usize).min(16384);
            animations.reserve(count);
            for i in 0..count {
                let Some(ao) = checked_elem_offset(local_anim_offset, i, 100, mdl.len()) else {
                    break;
                };
                let sz_name_idx = read_i32_le(&mdl, ao + 4)?;
                let fps = read_f32_le(&mdl, ao + 8)?;
                let flags = read_i32_le(&mdl, ao + 12)?;
                let num_frames = read_i32_le(&mdl, ao + 16)?;
                let anim_block = read_i32_le(&mdl, ao + 52)?;
                let anim_index = read_i32_le(&mdl, ao + 56)?;
                let section_index = read_i32_le(&mdl, ao + 80)?;
                let section_frames = read_i32_le(&mdl, ao + 84)?;

                let a_name = if sz_name_idx > 0 {
                    checked_rel_offset(ao, sz_name_idx, mdl.len())
                        .map(|o| read_cstr_ascii(&mdl, o, 128))
                        .unwrap_or_else(|| format!("anim_{i}"))
                } else {
                    format!("anim_{i}")
                };

                animations.push(SourceMdlAnimInfo {
                    index: i,
                    name: a_name,
                    fps,
                    flags,
                    num_frames,
                    anim_block,
                    anim_index,
                    section_index,
                    section_frames,
                    struct_offset: ao,
                });
            }
        }

        // Local sequences (mstudioseqdesc_t = 212 bytes)
        let mut sequences = Vec::new();
        if local_seq_count > 0 && local_seq_offset > 0 {
            let count = (local_seq_count as usize).min(16384);
            sequences.reserve(count);
            for i in 0..count {
                let Some(so) = checked_elem_offset(local_seq_offset, i, 212, mdl.len()) else {
                    break;
                };
                let sz_label_idx = read_i32_le(&mdl, so + 4)?;
                let sz_act_idx = read_i32_le(&mdl, so + 8)?;
                let flags = read_i32_le(&mdl, so + 12)?;
                let anim_index_index = read_i32_le(&mdl, so + 60)?;
                let group_x = read_i32_le(&mdl, so + 68)?;
                let group_y = read_i32_le(&mdl, so + 72)?;
                let param_idx_0 = read_i32_le(&mdl, so + 76)?;
                let param_idx_1 = read_i32_le(&mdl, so + 80)?;
                let param_start_0 = read_f32_le(&mdl, so + 84)?;
                let param_start_1 = read_f32_le(&mdl, so + 88)?;
                let param_end_0 = read_f32_le(&mdl, so + 92)?;
                let param_end_1 = read_f32_le(&mdl, so + 96)?;
                let weight_list_idx = read_i32_le(&mdl, so + 112)?;

                let label = if sz_label_idx > 0 {
                    checked_rel_offset(so, sz_label_idx, mdl.len())
                        .map(|o| read_cstr_ascii(&mdl, o, 128))
                        .unwrap_or_else(|| format!("seq_{i}"))
                } else {
                    format!("seq_{i}")
                };
                let activity = if sz_act_idx > 0 {
                    checked_rel_offset(so, sz_act_idx, mdl.len())
                        .map(|o| read_cstr_ascii(&mdl, o, 128))
                        .unwrap_or_default()
                } else {
                    String::new()
                };

                let total_anims = group_x
                    .saturating_mul(group_y)
                    .clamp(0, 256) as usize;
                let mut anim_ids = vec![0i16; total_anims];
                if total_anims > 0 {
                    if let Some(tbl_off) = checked_rel_offset(so, anim_index_index, mdl.len()) {
                        if tbl_off
                            .checked_add(total_anims * 2)
                            .is_some_and(|e| e <= mdl.len())
                        {
                            for (k, slot) in anim_ids.iter_mut().enumerate() {
                                *slot = read_i16_le(&mdl, tbl_off + k * 2)?;
                            }
                        }
                    }
                }

                let mut bone_weights = Vec::new();
                if weight_list_idx > 0 && !bones.is_empty() {
                    if let Some(w_off) = checked_rel_offset(so, weight_list_idx, mdl.len()) {
                        if w_off
                            .checked_add(bones.len() * 4)
                            .is_some_and(|e| e <= mdl.len())
                        {
                            bone_weights.reserve(bones.len());
                            for b in 0..bones.len() {
                                bone_weights.push(read_f32_le(&mdl, w_off + b * 4)?);
                            }
                        }
                    }
                }

                sequences.push(SourceMdlSequenceInfo {
                    index: i,
                    label,
                    activity_name: activity,
                    flags,
                    group_size_x: group_x,
                    group_size_y: group_y,
                    param_index_0: param_idx_0,
                    param_index_1: param_idx_1,
                    param_start_0,
                    param_start_1,
                    param_end_0,
                    param_end_1,
                    anim_indices: anim_ids,
                    bone_weights,
                });
            }
        }

        // Attachments (offset 240/244, mstudioattachment_t = 92 bytes)
        let mut attachments = Vec::new();
        let num_att = read_i32_le(&mdl, 240)?;
        let att_off = read_i32_le(&mdl, 244)?;
        if num_att > 0 && att_off > 0 {
            let count = (num_att as usize).min(512);
            for i in 0..count {
                let Some(ao) = checked_elem_offset(att_off, i, 92, mdl.len()) else {
                    break;
                };
                let sz_idx = read_i32_le(&mdl, ao)?;
                let att_name = checked_rel_offset(ao, sz_idx, mdl.len())
                    .filter(|_| sz_idx > 0)
                    .map(|o| read_cstr_ascii(&mdl, o, 128))
                    .unwrap_or_else(|| format!("attachment_{i}"));
                let flags = read_u32_le(&mdl, ao + 4)?;
                let local_bone = read_i32_le(&mdl, ao + 8)?;
                let mut local = [0.0f32; 12];
                for (k, slot) in local.iter_mut().enumerate() {
                    *slot = read_f32_le(&mdl, ao + 12 + k * 4)?;
                }
                attachments.push(SourceMdlAttachment {
                    index: i,
                    name: att_name,
                    flags,
                    local_bone,
                    local,
                });
            }
        }

        // Pose parameters (offset 300/304, mstudioposeparamdesc_t = 20 bytes)
        let mut pose_parameters = Vec::new();
        let num_pp = read_i32_le(&mdl, 300)?;
        let pp_off = read_i32_le(&mdl, 304)?;
        if num_pp > 0 && num_pp <= 128 && pp_off > 0 {
            let count = num_pp as usize;
            pose_parameters.reserve(count);
            for i in 0..count {
                let Some(po) = checked_elem_offset(pp_off, i, 20, mdl.len()) else {
                    break;
                };
                let sz_idx = read_i32_le(&mdl, po)?;
                let pp_name = if sz_idx > 0 {
                    checked_rel_offset(po, sz_idx, mdl.len())
                        .map(|o| read_cstr_ascii(&mdl, o, 128))
                        .unwrap_or_else(|| format!("param_{i}"))
                } else {
                    format!("param_{i}")
                };
                pose_parameters.push(SourceMdlPoseParam {
                    index: i,
                    name: pp_name,
                    flags: read_i32_le(&mdl, po + 4)?,
                    start: read_f32_le(&mdl, po + 8)?,
                    end: read_f32_le(&mdl, po + 12)?,
                    loop_range: read_f32_le(&mdl, po + 16)?,
                });
            }
        }

        // Include models (offset 336/340, mstudiomodelgroup_t = 8 bytes)
        let mut include_models = Vec::new();
        let num_inc = read_i32_le(&mdl, 336)?;
        let inc_off = read_i32_le(&mdl, 340)?;
        if num_inc > 0 && num_inc <= 128 && inc_off > 0 {
            let count = num_inc as usize;
            for i in 0..count {
                let Some(io) = checked_elem_offset(inc_off, i, 8, mdl.len()) else {
                    break;
                };
                let sz_idx = read_i32_le(&mdl, io + 4)?;
                if sz_idx > 0 {
                    if let Some(o) = checked_rel_offset(io, sz_idx, mdl.len()) {
                        let inc_name = read_cstr_ascii(&mdl, o, 260);
                        if !inc_name.trim().is_empty() {
                            include_models.push(inc_name.replace('\\', "/"));
                        }
                    }
                }
            }
        }

        // Textures (offset 204/208, mstudiotexture_t = 64 bytes)
        let mut texture_names = Vec::new();
        let num_tex = read_i32_le(&mdl, 204)?;
        let tex_off = read_i32_le(&mdl, 208)?;
        if num_tex > 0 && num_tex <= 512 && tex_off > 0 {
            let count = num_tex as usize;
            texture_names.reserve(count);
            for i in 0..count {
                let Some(to) = checked_elem_offset(tex_off, i, 64, mdl.len()) else {
                    break;
                };
                let sz_idx = read_i32_le(&mdl, to)?;
                let t_name = if sz_idx > 0 {
                    checked_rel_offset(to, sz_idx, mdl.len())
                        .map(|o| read_cstr_ascii(&mdl, o, 260).replace('\\', "/"))
                        .unwrap_or_else(|| format!("material_{i}"))
                } else {
                    format!("material_{i}")
                };
                texture_names.push(t_name);
            }
        }

        // CD textures (offset 212/216, array of i32 offsets relative to MDL start)
        let mut cd_textures = Vec::new();
        let num_cd = read_i32_le(&mdl, 212)?;
        let cd_off = read_i32_le(&mdl, 216)?;
        if num_cd > 0 && num_cd <= 128 && cd_off > 0 {
            let count = num_cd as usize;
            cd_textures.reserve(count);
            for i in 0..count {
                let Some(co) = checked_elem_offset(cd_off, i, 4, mdl.len()) else {
                    break;
                };
                let str_off = read_i32_le(&mdl, co)?;
                if str_off >= 0 && (str_off as usize) < mdl.len() {
                    cd_textures.push(
                        read_cstr_ascii(&mdl, str_off as usize, 260).replace('\\', "/"),
                    );
                }
            }
        }

        // Flex descriptions (offset 260/264, mstudioflexdesc_t = 4 bytes)
        let mut flex_descriptions = Vec::new();
        let num_fd = read_i32_le(&mdl, 260)?;
        let fd_off = read_i32_le(&mdl, 264)?;
        if num_fd > 0 && num_fd <= 1024 && fd_off > 0 {
            let count = num_fd as usize;
            flex_descriptions.reserve(count);
            for i in 0..count {
                let Some(fo) = checked_elem_offset(fd_off, i, 4, mdl.len()) else {
                    break;
                };
                let sz_idx = read_i32_le(&mdl, fo)?;
                let f_name = if sz_idx > 0 {
                    checked_rel_offset(fo, sz_idx, mdl.len())
                        .map(|o| read_cstr_ascii(&mdl, o, 128))
                        .unwrap_or_else(|| format!("flex_{i}"))
                } else {
                    format!("flex_{i}")
                };
                flex_descriptions.push(f_name);
            }
        }

        // Flex controllers (offset 268/272, mstudioflexcontroller_t = 20 bytes)
        let mut flex_controllers = Vec::new();
        let num_fc = read_i32_le(&mdl, 268)?;
        let fc_off = read_i32_le(&mdl, 272)?;
        if num_fc > 0 && num_fc <= 512 && fc_off > 0 {
            let count = num_fc as usize;
            flex_controllers.reserve(count);
            for i in 0..count {
                let Some(fo) = checked_elem_offset(fc_off, i, 20, mdl.len()) else {
                    break;
                };
                let sz_type_idx = read_i32_le(&mdl, fo)?;
                let sz_name_idx = read_i32_le(&mdl, fo + 4)?;
                let f_type = if sz_type_idx > 0 {
                    checked_rel_offset(fo, sz_type_idx, mdl.len())
                        .map(|o| read_cstr_ascii(&mdl, o, 128))
                        .unwrap_or_else(|| "default".to_owned())
                } else {
                    "default".to_owned()
                };
                let f_name = if sz_name_idx > 0 {
                    checked_rel_offset(fo, sz_name_idx, mdl.len())
                        .map(|o| read_cstr_ascii(&mdl, o, 128))
                        .unwrap_or_else(|| format!("ctrl_{i}"))
                } else {
                    format!("ctrl_{i}")
                };
                flex_controllers.push(SourceMdlFlexController {
                    index: i,
                    kind: f_type,
                    name: f_name,
                    min: read_f32_le(&mdl, fo + 12)?,
                    max: read_f32_le(&mdl, fo + 16)?,
                });
            }
        }

        // Flex rules (offset 276/280, mstudioflexrule_t = 12 bytes, mstudioflexop_t = 8 bytes)
        let mut flex_rules = Vec::new();
        let num_fr = read_i32_le(&mdl, 276)?;
        let fr_off = read_i32_le(&mdl, 280)?;
        if num_fr > 0 && num_fr <= 2048 && fr_off > 0 {
            let count = num_fr as usize;
            for i in 0..count {
                let Some(ro) = checked_elem_offset(fr_off, i, 12, mdl.len()) else {
                    break;
                };
                let flex = read_i32_le(&mdl, ro)?;
                let num_ops = read_i32_le(&mdl, ro + 4)?;
                let op_idx = read_i32_le(&mdl, ro + 8)?;
                let mut ops = Vec::new();
                if num_ops > 0 && num_ops <= 1024 && op_idx > 0 {
                    if let Some(op_base) = checked_rel_offset(ro, op_idx, mdl.len()) {
                        let oc = num_ops as usize;
                        if op_base.checked_add(oc * 8).is_some_and(|e| e <= mdl.len()) {
                            ops.reserve(oc);
                            for k in 0..oc {
                                let oo = op_base + k * 8;
                                let op = read_i32_le(&mdl, oo)?;
                                let idx_val = read_i32_le(&mdl, oo + 4)?;
                                let flt_val = read_f32_le(&mdl, oo + 4)?;
                                ops.push(SourceMdlFlexOp {
                                    op,
                                    index: idx_val,
                                    value: flt_val,
                                });
                            }
                        }
                    }
                }
                flex_rules.push(SourceMdlFlexRule { flex, ops });
            }
        }

        let skin_ref_table = parse_skin_ref_table(&mdl, texture_names.len());
        let body_parts = parse_mdl_body_parts(&mdl, &flex_descriptions);

        Ok(Self {
            mdl,
            ani,
            anim_blocks,
            version,
            name,
            bones,
            attachments,
            bone_controllers,
            hitbox_sets,
            sequences,
            animations,
            pose_parameters,
            include_models,
            texture_names,
            cd_textures,
            skin_ref_table,
            body_parts,
            flex_descriptions,
            flex_controllers,
            flex_rules,
        })
    }

    /// Raw `.mdl` byte buffer backing this archive.
    #[inline]
    pub fn raw_mdl_bytes(&self) -> &[u8] {
        &self.mdl
    }

    /// Finds a sequence by exact case-insensitive label match, falling back to substring match.
    pub fn find_sequence(&self, sequence_name: &str) -> Option<&SourceMdlSequenceInfo> {
        if let Some(exact) = self
            .sequences
            .iter()
            .find(|s| s.label.eq_ignore_ascii_case(sequence_name))
        {
            return Some(exact);
        }
        let needle = sequence_name.to_ascii_lowercase();
        self.sequences
            .iter()
            .find(|s| s.label.to_ascii_lowercase().contains(&needle))
    }

    /// Returns the center cell primary animation of `seq`.
    pub fn get_primary_animation(&self, seq: &SourceMdlSequenceInfo) -> Option<&SourceMdlAnimInfo> {
        if seq.anim_indices.is_empty() {
            return None;
        }
        let cx = (seq.group_size_x / 2).max(0) as usize;
        let cy = (seq.group_size_y / 2).max(0) as usize;
        let gx = seq.group_size_x.max(1) as usize;
        let cell = (cy.saturating_mul(gx).saturating_add(cx)).min(seq.anim_indices.len() - 1);
        let anim_idx = seq.anim_indices[cell];
        if anim_idx < 0 {
            return None;
        }
        self.animations.get(anim_idx as usize)
    }

    /// Evaluates a named sequence at an integer frame and returns bone-name -> local `(Position, Rotation)`.
    pub fn evaluate_sequence_pose(
        &self,
        sequence_name: &str,
        frame: i32,
    ) -> Result<HashMap<String, SourceBonePose>, SourceEngineError> {
        let seq = self.find_sequence(sequence_name).ok_or_else(|| {
            SourceEngineError::NotFound(format!(
                "Sequence '{sequence_name}' not found in MDL '{}'",
                self.name
            ))
        })?;
        match self.get_primary_animation(seq) {
            Some(anim) => Ok(self.evaluate_animation_pose(anim, frame)),
            None => Ok(self.build_bind_pose_map()),
        }
    }

    /// Evaluates a sequence with full 2D PoseParameter bilinear blending (e.g. `move_x`/`move_y`
    /// 9-way run, `body_yaw`/`body_pitch` aim matrices) and sub-frame linear/slerp interpolation.
    pub fn evaluate_sequence_pose_blended(
        &self,
        seq: &SourceMdlSequenceInfo,
        normalized_cycle_or_frame: f32,
        is_normalized_cycle: bool,
        pose_params: Option<&HashMap<String, f32>>,
        return_raw_delta: bool,
    ) -> HashMap<String, SourceBonePose> {
        if seq.anim_indices.is_empty() || seq.group_size_x <= 0 || seq.group_size_y <= 0 {
            return if return_raw_delta {
                self.build_zero_delta_map()
            } else {
                self.build_bind_pose_map()
            };
        }

        let gx = seq.group_size_x.max(1) as usize;
        let gy = seq.group_size_y.max(1) as usize;

        let u = self.resolve_blend_param(
            seq.param_index_0,
            seq.param_start_0,
            seq.param_end_0,
            gx,
            pose_params,
        );
        let v = self.resolve_blend_param(
            seq.param_index_1,
            seq.param_start_1,
            seq.param_end_1,
            gy,
            pose_params,
        );

        let fx = u * (gx - 1) as f32;
        let fy = v * (gy - 1) as f32;
        let x0 = (fx.floor() as isize).clamp(0, (gx - 1) as isize) as usize;
        let x1 = (x0 + 1).min(gx - 1);
        let y0 = (fy.floor() as isize).clamp(0, (gy - 1) as isize) as usize;
        let y1 = (y0 + 1).min(gy - 1);
        let tx = fx - x0 as f32;
        let ty = fy - y0 as f32;

        let sample_cell = |cx: usize, cy: usize| -> HashMap<String, SourceBonePose> {
            let idx = (cy * gx + cx).min(seq.anim_indices.len() - 1);
            let anim_idx = seq.anim_indices[idx];
            if anim_idx < 0 || (anim_idx as usize) >= self.animations.len() {
                return if return_raw_delta {
                    self.build_zero_delta_map()
                } else {
                    self.build_bind_pose_map()
                };
            }
            self.evaluate_animation_at_float_frame(
                &self.animations[anim_idx as usize],
                normalized_cycle_or_frame,
                is_normalized_cycle,
                return_raw_delta,
            )
        };

        let p00 = sample_cell(x0, y0);
        if x0 == x1 && y0 == y1 {
            return p00;
        }

        let top = if x0 == x1 {
            p00
        } else {
            Self::interpolate_poses(&p00, &sample_cell(x1, y0), tx)
        };

        if y0 == y1 {
            return top;
        }

        let bottom = if x0 == x1 {
            sample_cell(x0, y1)
        } else {
            Self::interpolate_poses(&sample_cell(x0, y1), &sample_cell(x1, y1), tx)
        };

        Self::interpolate_poses(&top, &bottom, ty)
    }

    fn resolve_blend_param(
        &self,
        param_idx: i32,
        param_start: f32,
        param_end: f32,
        group_size: usize,
        pose_params: Option<&HashMap<String, f32>>,
    ) -> f32 {
        if group_size <= 1 {
            return 0.0;
        }
        let Some(params) = pose_params else {
            return 0.5;
        };
        if param_idx < 0 || (param_idx as usize) >= self.pose_parameters.len() {
            return 0.5;
        }
        let pp = &self.pose_parameters[param_idx as usize];
        let val_opt = params.get(&pp.name).copied().or_else(|| {
            params
                .iter()
                .find(|(k, _)| k.eq_ignore_ascii_case(&pp.name))
                .map(|(_, &v)| v)
        });
        let Some(mut val) = val_opt else {
            return 0.5;
        };

        let span = param_end - param_start;
        if span.abs() < 1e-6 {
            return 0.5;
        }

        if pp.loop_range > 1e-4 {
            let min_p = param_start.min(param_end);
            let max_p = param_start.max(param_end);
            let mut guard = 0;
            while val < min_p && guard < 16 {
                val += pp.loop_range;
                guard += 1;
            }
            guard = 0;
            while val > max_p && guard < 16 {
                val -= pp.loop_range;
                guard += 1;
            }
        }

        ((val - param_start) / span).clamp(0.0, 1.0)
    }

    /// Evaluates an animation at a fractional frame or normalized cycle `[0.0, 1.0]`.
    pub fn evaluate_animation_at_float_frame(
        &self,
        anim: &SourceMdlAnimInfo,
        cycle_or_frame: f32,
        is_normalized_cycle: bool,
        return_raw_delta: bool,
    ) -> HashMap<String, SourceBonePose> {
        if anim.num_frames <= 1 {
            return self.evaluate_animation_pose_core(anim, 0, return_raw_delta);
        }

        let max_frame = anim.num_frames - 1;
        let raw_frame = if is_normalized_cycle {
            cycle_or_frame.clamp(0.0, 1.0) * max_frame as f32
        } else {
            cycle_or_frame.clamp(0.0, max_frame as f32)
        };
        let f0 = (raw_frame.floor() as i32).clamp(0, max_frame);
        let f1 = (f0 + 1).clamp(0, max_frame);
        let alpha = raw_frame - f0 as f32;

        let p0 = self.evaluate_animation_pose_core(anim, f0, return_raw_delta);
        if alpha <= 1e-4 || f0 == f1 {
            return p0;
        }

        let p1 = self.evaluate_animation_pose_core(anim, f1, return_raw_delta);
        Self::interpolate_poses(&p0, &p1, alpha)
    }

    pub fn evaluate_animation_pose(
        &self,
        anim: &SourceMdlAnimInfo,
        frame: i32,
    ) -> HashMap<String, SourceBonePose> {
        self.evaluate_animation_pose_core(anim, frame, false)
    }

    pub fn evaluate_animation_delta(
        &self,
        anim: &SourceMdlAnimInfo,
        frame: i32,
    ) -> HashMap<String, SourceBonePose> {
        self.evaluate_animation_pose_core(anim, frame, true)
    }

    fn evaluate_animation_pose_core(
        &self,
        anim: &SourceMdlAnimInfo,
        frame: i32,
        return_raw_delta: bool,
    ) -> HashMap<String, SourceBonePose> {
        let is_delta = (anim.flags & STUDIO_ANIM_DELTA) != 0;
        let mut result: Vec<SourceBonePose> = self
            .bones
            .iter()
            .map(|b| {
                if return_raw_delta {
                    SourceBonePose::new(Vec3::ZERO, Quat::IDENTITY)
                } else {
                    SourceBonePose::new(b.local_position, b.local_quaternion)
                }
            })
            .collect();

        if (anim.flags & STUDIO_ANIM_ALLZEROS) != 0 || anim.num_frames <= 0 {
            return self.to_name_map(&result);
        }

        let clamped_frame = frame.clamp(0, (anim.num_frames - 1).max(0));
        let mut anim_block = anim.anim_block;
        let mut anim_offset = anim.anim_index;
        let mut local_frame = clamped_frame;

        if anim.section_frames > 0 && anim.section_index != 0 {
            let section = clamped_frame / anim.section_frames;
            local_frame = clamped_frame - section * anim.section_frames;
            if let Some(sec_base) =
                checked_rel_offset(anim.struct_offset, anim.section_index, self.mdl.len())
            {
                if let Some(sec_off) = sec_base.checked_add((section as usize).saturating_mul(8)) {
                    if sec_off + 8 <= self.mdl.len() {
                        anim_block = read_i32_le(&self.mdl, sec_off).unwrap_or(anim_block);
                        anim_offset = read_i32_le(&self.mdl, sec_off + 4).unwrap_or(anim_offset);
                    }
                }
            }
        }

        let (buf, base_ptr): (&[u8], usize) = if anim_block == 0 {
            let Some(bp) = checked_rel_offset(anim.struct_offset, anim_offset, self.mdl.len())
            else {
                return self.to_name_map(&result);
            };
            (&self.mdl, bp)
        } else {
            let Some(ani_buf) = self.ani.as_deref() else {
                return self.to_name_map(&result);
            };
            if anim_block < 0 || (anim_block as usize) >= self.anim_blocks.len() {
                return self.to_name_map(&result);
            }
            let block_start = self.anim_blocks[anim_block as usize].0;
            if block_start < 0 {
                return self.to_name_map(&result);
            }
            let Some(bp) = checked_rel_offset(block_start as usize, anim_offset, ani_buf.len())
            else {
                return self.to_name_map(&result);
            };
            (ani_buf, bp)
        };

        if base_ptr >= buf.len() {
            return self.to_name_map(&result);
        }

        if (anim.flags & STUDIO_FRAMEANIM) != 0 {
            self.decode_frame_anim(
                buf,
                base_ptr,
                local_frame,
                is_delta,
                return_raw_delta,
                &mut result,
            );
        } else {
            self.decode_rle_anim(
                buf,
                base_ptr,
                local_frame,
                is_delta,
                return_raw_delta,
                &mut result,
            );
        }

        self.to_name_map(&result)
    }

    /// Linearly interpolates positions and slerps rotations between two bone pose maps.
    pub fn interpolate_poses(
        a: &HashMap<String, SourceBonePose>,
        b: &HashMap<String, SourceBonePose>,
        t: f32,
    ) -> HashMap<String, SourceBonePose> {
        let alpha = t.clamp(0.0, 1.0);
        let b_ci: HashMap<String, SourceBonePose> = b
            .iter()
            .map(|(k, &v)| (k.to_ascii_lowercase(), v))
            .collect();

        let mut blended = HashMap::with_capacity(a.len());
        for (bone_name, &pa) in a {
            let pb_opt = b
                .get(bone_name)
                .copied()
                .or_else(|| b_ci.get(&bone_name.to_ascii_lowercase()).copied());
            if let Some(pb) = pb_opt {
                let pos = pa.local_position.lerp(pb.local_position, alpha);
                // Ensure shortest-arc slerp (matching System.Numerics.Quaternion.Slerp)
                let mut qb = pb.local_rotation;
                if pa.local_rotation.dot(qb) < 0.0 {
                    qb = -qb;
                }
                let rot = normalize_quat_or_identity(pa.local_rotation.slerp(qb, alpha));
                blended.insert(bone_name.clone(), SourceBonePose::new(pos, rot));
            } else {
                blended.insert(bone_name.clone(), pa);
            }
        }
        blended
    }

    /// Applies a `STUDIO_DELTA` overlay (e.g. AimMatrix, Gesture, or `$proportiontrick` predelta)
    /// additively onto `base_pose`.
    pub fn apply_delta_overlay(
        base_pose: &mut HashMap<String, SourceBonePose>,
        delta_pose: &HashMap<String, SourceBonePose>,
        weight: f32,
        bone_weights: Option<&HashMap<String, f32>>,
    ) {
        let gw = weight.clamp(0.0, 1.0);
        if gw <= 1e-5 {
            return;
        }

        let base_ci_keys: HashMap<String, String> = base_pose
            .keys()
            .map(|k| (k.to_ascii_lowercase(), k.clone()))
            .collect();
        let weights_ci: Option<HashMap<String, f32>> = bone_weights.map(|bw| {
            bw.iter()
                .map(|(k, &v)| (k.to_ascii_lowercase(), v))
                .collect()
        });

        for (bone_name, &delta) in delta_pose {
            let lower = bone_name.to_ascii_lowercase();
            let Some(actual_key) = base_ci_keys.get(&lower) else {
                continue;
            };
            let Some(&cur) = base_pose.get(actual_key) else {
                continue;
            };

            let mut w = gw;
            if let Some(ref wmap) = weights_ci {
                if let Some(&bw) = wmap.get(&lower) {
                    w *= bw.clamp(0.0, 1.0);
                }
            }
            if w <= 1e-5 {
                continue;
            }

            let new_pos = cur.local_position + delta.local_position * w;
            let scaled_delta_rot = if w >= 0.9999 {
                delta.local_rotation
            } else {
                let mut target = delta.local_rotation;
                if Quat::IDENTITY.dot(target) < 0.0 {
                    target = -target;
                }
                Quat::IDENTITY.slerp(target, w)
            };
            let new_rot = normalize_quat_or_identity(cur.local_rotation * scaled_delta_rot);
            base_pose.insert(actual_key.clone(), SourceBonePose::new(new_pos, new_rot));
        }
    }

    fn decode_frame_anim(
        &self,
        buf: &[u8],
        base_ptr: usize,
        local_frame: i32,
        is_delta: bool,
        return_raw_delta: bool,
        poses: &mut [SourceBonePose],
    ) {
        let Some(flags_end) = base_ptr
            .checked_add(24)
            .and_then(|v| v.checked_add(self.bones.len()))
        else {
            return;
        };
        if flags_end > buf.len() {
            return;
        }

        let Ok(constants_offset) = read_i32_le(buf, base_ptr) else {
            return;
        };
        let Ok(frame_offset) = read_i32_le(buf, base_ptr + 4) else {
            return;
        };
        let Ok(frame_length) = read_i32_le(buf, base_ptr + 8) else {
            return;
        };

        let flags_ptr = base_ptr + 24;
        let mut const_ptr = checked_rel_offset(base_ptr, constants_offset, buf.len());
        let frame_delta = (local_frame as i64).saturating_mul(frame_length as i64);
        let mut frame_ptr = (base_ptr as i64)
            .checked_add(frame_offset as i64)
            .and_then(|v| v.checked_add(frame_delta))
            .and_then(|v| usize::try_from(v).ok())
            .filter(|&p| p <= buf.len());

        for (i, bone) in self.bones.iter().enumerate() {
            let f = buf[flags_ptr + i];
            let mut pos = if is_delta {
                Vec3::ZERO
            } else {
                bone.local_position
            };
            let mut rot = if is_delta {
                Quat::IDENTITY
            } else {
                bone.local_quaternion
            };

            // Constants stream order: CONST_ROT2 (6B) / RAWROT (6B), then RAWPOS (6B) / CONST_POS2 (12B)
            if (f & FRAME_CONST_ROT2) != 0 {
                if let Some(cp) = const_ptr.filter(|&p| p + 6 <= buf.len()) {
                    rot = Self::decode_quaternion48s(buf, cp);
                    const_ptr = Some(cp + 6);
                }
            }
            if (f & FRAME_RAWROT) != 0 {
                if let Some(cp) = const_ptr.filter(|&p| p + 6 <= buf.len()) {
                    rot = Self::decode_quaternion48(buf, cp);
                    const_ptr = Some(cp + 6);
                }
            }
            if (f & FRAME_RAWPOS) != 0 {
                if let Some(cp) = const_ptr.filter(|&p| p + 6 <= buf.len()) {
                    pos = Self::decode_vector48(buf, cp);
                    const_ptr = Some(cp + 6);
                }
            }
            if (f & FRAME_CONST_POS2) != 0 {
                if let Some(cp) = const_ptr.filter(|&p| p + 12 <= buf.len()) {
                    if let Ok(v) = read_vec3(buf, cp) {
                        pos = v;
                    }
                    const_ptr = Some(cp + 12);
                }
            }

            // Per-frame stream order: ANIM_ROT2 (6B) / ANIMROT (6B), then ANIMPOS (6B) / FULLANIMPOS (12B)
            if (f & FRAME_ANIM_ROT2) != 0 {
                if let Some(fp) = frame_ptr.filter(|&p| p + 6 <= buf.len()) {
                    rot = Self::decode_quaternion48s(buf, fp);
                    frame_ptr = Some(fp + 6);
                }
            }
            if (f & FRAME_ANIMROT) != 0 {
                if let Some(fp) = frame_ptr.filter(|&p| p + 6 <= buf.len()) {
                    rot = Self::decode_quaternion48(buf, fp);
                    frame_ptr = Some(fp + 6);
                }
            }
            if (f & FRAME_ANIMPOS) != 0 {
                if let Some(fp) = frame_ptr.filter(|&p| p + 6 <= buf.len()) {
                    pos = Self::decode_vector48(buf, fp);
                    frame_ptr = Some(fp + 6);
                }
            }
            if (f & FRAME_FULLANIMPOS) != 0 {
                if let Some(fp) = frame_ptr.filter(|&p| p + 12 <= buf.len()) {
                    if let Ok(v) = read_vec3(buf, fp) {
                        pos = v;
                    }
                    frame_ptr = Some(fp + 12);
                }
            }

            if is_delta && !return_raw_delta {
                pos = bone.local_position + pos;
                rot = normalize_quat_or_identity(bone.local_quaternion * rot);
            } else if !is_delta && return_raw_delta {
                pos -= bone.local_position;
                rot = normalize_quat_or_identity(bone.local_quaternion.conjugate() * rot);
            }

            poses[i] = SourceBonePose::new(pos, rot);
        }
    }

    fn decode_rle_anim(
        &self,
        buf: &[u8],
        base_ptr: usize,
        local_frame: i32,
        is_delta: bool,
        return_raw_delta: bool,
        poses: &mut [SourceBonePose],
    ) {
        let mut ptr = base_ptr;
        let max_iters = self.bones.len() + 4;
        for _ in 0..max_iters {
            if ptr + 4 > buf.len() {
                break;
            }
            let bone_id = buf[ptr] as usize;
            let flags = buf[ptr + 1];
            let next_offset = read_i16_le(buf, ptr + 2).unwrap_or(0);

            if bone_id == 255 {
                break;
            }
            if bone_id < self.bones.len() {
                let bone = &self.bones[bone_id];
                let mut data_ptr = ptr + 4;
                let bone_delta = is_delta || (flags & RLE_DELTA) != 0;
                let mut pos = if bone_delta {
                    Vec3::ZERO
                } else {
                    bone.local_position
                };
                let mut rot = if bone_delta {
                    Quat::IDENTITY
                } else {
                    bone.local_quaternion
                };

                if (flags & RLE_RAWROT2) != 0 && data_ptr + 8 <= buf.len() {
                    rot = Self::decode_quaternion64(buf, data_ptr);
                    data_ptr += 8;
                } else if (flags & RLE_RAWROT) != 0 && data_ptr + 6 <= buf.len() {
                    rot = Self::decode_quaternion48(buf, data_ptr);
                    data_ptr += 6;
                } else if (flags & RLE_ANIMROT) != 0 && data_ptr + 6 <= buf.len() {
                    let euler = if bone_delta {
                        Vec3::ZERO
                    } else {
                        bone.local_euler
                    };
                    let rx = euler.x
                        + read_rle_track(buf, data_ptr, 0, local_frame) * bone.rot_scale.x;
                    let ry = euler.y
                        + read_rle_track(buf, data_ptr, 1, local_frame) * bone.rot_scale.y;
                    let rz = euler.z
                        + read_rle_track(buf, data_ptr, 2, local_frame) * bone.rot_scale.z;
                    // Column-vector Rz * Ry * Rx is exact transpose of C# row-vector Rx * Ry * Rz
                    let rot_mat =
                        Mat4::from_rotation_z(rz) * Mat4::from_rotation_y(ry) * Mat4::from_rotation_x(rx);
                    rot = normalize_quat_or_identity(Quat::from_mat4(&rot_mat));
                    data_ptr += 6;
                }

                if (flags & RLE_RAWPOS) != 0 && data_ptr + 6 <= buf.len() {
                    pos = Self::decode_vector48(buf, data_ptr);
                } else if (flags & RLE_ANIMPOS) != 0 && data_ptr + 6 <= buf.len() {
                    let px = pos.x
                        + read_rle_track(buf, data_ptr, 0, local_frame) * bone.pos_scale.x;
                    let py = pos.y
                        + read_rle_track(buf, data_ptr, 1, local_frame) * bone.pos_scale.y;
                    let pz = pos.z
                        + read_rle_track(buf, data_ptr, 2, local_frame) * bone.pos_scale.z;
                    pos = Vec3::new(px, py, pz);
                }

                if bone_delta && !return_raw_delta {
                    pos = bone.local_position + pos;
                    rot = normalize_quat_or_identity(bone.local_quaternion * rot);
                } else if !bone_delta && return_raw_delta {
                    pos -= bone.local_position;
                    rot = normalize_quat_or_identity(bone.local_quaternion.conjugate() * rot);
                }

                poses[bone_id] = SourceBonePose::new(pos, rot);
            }

            if next_offset <= 0 {
                break;
            }
            let Some(next_ptr) = ptr.checked_add(next_offset as usize) else {
                break;
            };
            ptr = next_ptr;
        }
    }

    /// Decodes Valve Source MDL v49 `Quaternion48S` (3 × `u16` smallest-three encoding).
    pub fn decode_quaternion48s(buf: &[u8], offset: usize) -> Quat {
        if offset + 6 > buf.len() {
            return Quat::IDENTITY;
        }
        let w0 = u16::from_le_bytes([buf[offset], buf[offset + 1]]);
        let w1 = u16::from_le_bytes([buf[offset + 2], buf[offset + 3]]);
        let w2 = u16::from_le_bytes([buf[offset + 4], buf[offset + 5]]);

        const SCALE: f32 = 1.0 / (1.414_213_5 * 16384.0);
        let a = ((w0 & 0x7FFF) as i32 - 16384) as f32 * SCALE;
        let b = ((w1 & 0x7FFF) as i32 - 16384) as f32 * SCALE;
        let c = ((w2 & 0x7FFF) as i32 - 16384) as f32 * SCALE;

        let missing = (((w0 >> 15) & 1) << 1) | ((w1 >> 15) & 1);
        let neg = ((w2 >> 15) & 1) != 0;

        let rem = (1.0 - a * a - b * b - c * c).max(0.0);
        let d = rem.sqrt() * if neg { -1.0 } else { 1.0 };

        let q = match missing {
            0 => Quat::from_xyzw(a, b, c, d),
            1 => Quat::from_xyzw(d, a, b, c),
            2 => Quat::from_xyzw(c, d, a, b),
            _ => Quat::from_xyzw(b, c, d, a),
        };
        normalize_quat_or_identity(q)
    }

    /// Decodes Valve `Quaternion48` (6 bytes).
    pub fn decode_quaternion48(buf: &[u8], offset: usize) -> Quat {
        if offset + 6 > buf.len() {
            return Quat::IDENTITY;
        }
        let x_bits = u16::from_le_bytes([buf[offset], buf[offset + 1]]);
        let y_bits = u16::from_le_bytes([buf[offset + 2], buf[offset + 3]]);
        let z_bits = u16::from_le_bytes([buf[offset + 4], buf[offset + 5]]);

        let x = (x_bits as i32 - 32768) as f32 * (1.0 / 32768.0);
        let y = (y_bits as i32 - 32768) as f32 * (1.0 / 32768.0);
        let z = ((z_bits & 0x7FFF) as i32 - 16384) as f32 * (1.0 / 16384.0);
        let mut w = (1.0 - x * x - y * y - z * z).max(0.0).sqrt();
        if (z_bits & 0x8000) != 0 {
            w = -w;
        }
        normalize_quat_or_identity(Quat::from_xyzw(x, y, z, w))
    }

    /// Decodes Valve `Quaternion64` (8 bytes, 21 bits per XYZ + 1 sign bit for W).
    pub fn decode_quaternion64(buf: &[u8], offset: usize) -> Quat {
        if offset + 8 > buf.len() {
            return Quat::IDENTITY;
        }
        let bits = u64::from_le_bytes([
            buf[offset],
            buf[offset + 1],
            buf[offset + 2],
            buf[offset + 3],
            buf[offset + 4],
            buf[offset + 5],
            buf[offset + 6],
            buf[offset + 7],
        ]);
        let xi = (bits & 0x1F_FFFF) as i32;
        let yi = ((bits >> 21) & 0x1F_FFFF) as i32;
        let zi = ((bits >> 42) & 0x1F_FFFF) as i32;
        let w_neg = ((bits >> 63) & 1) != 0;

        let x = (xi - 1_048_576) as f32 * (1.0 / 1_048_576.5);
        let y = (yi - 1_048_576) as f32 * (1.0 / 1_048_576.5);
        let z = (zi - 1_048_576) as f32 * (1.0 / 1_048_576.5);
        let mut w = (1.0 - x * x - y * y - z * z).max(0.0).sqrt();
        if w_neg {
            w = -w;
        }
        normalize_quat_or_identity(Quat::from_xyzw(x, y, z, w))
    }

    /// Decodes Valve `Vector48` (3 × IEEE 754 binary16 floats).
    pub fn decode_vector48(buf: &[u8], offset: usize) -> Vec3 {
        if offset + 6 > buf.len() {
            return Vec3::ZERO;
        }
        let hx = u16::from_le_bytes([buf[offset], buf[offset + 1]]);
        let hy = u16::from_le_bytes([buf[offset + 2], buf[offset + 3]]);
        let hz = u16::from_le_bytes([buf[offset + 4], buf[offset + 5]]);
        Vec3::new(
            f16_bits_to_f32(hx),
            f16_bits_to_f32(hy),
            f16_bits_to_f32(hz),
        )
    }

    pub fn build_bind_pose_map(&self) -> HashMap<String, SourceBonePose> {
        self.bones
            .iter()
            .map(|b| {
                (
                    b.name.clone(),
                    SourceBonePose::new(b.local_position, b.local_quaternion),
                )
            })
            .collect()
    }

    pub fn build_zero_delta_map(&self) -> HashMap<String, SourceBonePose> {
        self.bones
            .iter()
            .map(|b| {
                (
                    b.name.clone(),
                    SourceBonePose::new(Vec3::ZERO, Quat::IDENTITY),
                )
            })
            .collect()
    }

    fn to_name_map(&self, poses: &[SourceBonePose]) -> HashMap<String, SourceBonePose> {
        self.bones
            .iter()
            .zip(poses.iter())
            .map(|(b, &p)| (b.name.clone(), p))
            .collect()
    }
}

/// Parses skin family 0 material indirection table from an MDL buffer.
pub fn parse_skin_ref_table(mdl: &[u8], texture_count: usize) -> Vec<i16> {
    if mdl.len() >= 232 {
        let num_skin_ref = read_i32_le(mdl, 220).unwrap_or(0);
        let skin_index = read_i32_le(mdl, 228).unwrap_or(0);
        if num_skin_ref > 0 && skin_index > 0 {
            let count = (num_skin_ref as usize).min(4096);
            if let Some(end) = checked_offset_end(skin_index, count, 2, mdl.len()) {
                if end <= mdl.len() {
                    let base = skin_index as usize;
                    let mut table = Vec::with_capacity(count);
                    for i in 0..count {
                        table.push(read_i16_le(mdl, base + i * 2).unwrap_or(i as i16));
                    }
                    return table;
                }
            }
        }
    }

    (0..texture_count).map(|i| i as i16).collect()
}

/// Parses MDL `mstudiobodyparts_t` -> `mstudiomodel_t` -> `mstudiomesh_t` + embedded `mstudioflex_t`.
pub fn parse_mdl_body_parts(mdl: &[u8], flex_descs: &[String]) -> Vec<MdlBodyPartDesc> {
    let mut result = Vec::new();
    if mdl.len() < 240 {
        return result;
    }
    let bp_count = read_i32_le(mdl, 232).unwrap_or(0);
    let bp_offset = read_i32_le(mdl, 236).unwrap_or(0);
    if bp_count <= 0 || bp_offset <= 0 {
        return result;
    }

    let bp_cap = (bp_count as usize).min(256);
    for bp in 0..bp_cap {
        let Some(bpo) = checked_elem_offset(bp_offset, bp, 16, mdl.len()) else {
            break;
        };
        let sz_name_idx = read_i32_le(mdl, bpo).unwrap_or(0);
        let num_models = read_i32_le(mdl, bpo + 4).unwrap_or(0);
        let model_idx = read_i32_le(mdl, bpo + 12).unwrap_or(0);
        let bp_name = if sz_name_idx > 0 {
            checked_rel_offset(bpo, sz_name_idx, mdl.len())
                .map(|o| read_cstr_utf8(mdl, o, 128))
                .unwrap_or_else(|| format!("bodypart_{bp}"))
        } else {
            format!("bodypart_{bp}")
        };

        let mut models = Vec::new();
        if num_models > 0 {
            if let Some(models_base) = checked_rel_offset(bpo, model_idx, mdl.len()) {
                let m_cap = (num_models as usize).min(256);
                for m_idx in 0..m_cap {
                    let Some(mo) = models_base.checked_add(m_idx * 148) else {
                        break;
                    };
                    if mo + 148 > mdl.len() {
                        break;
                    }
                    let model_name_raw = read_cstr_utf8(mdl, mo, 64);
                    let num_meshes = read_i32_le(mdl, mo + 72).unwrap_or(0);
                    let mesh_idx = read_i32_le(mdl, mo + 76).unwrap_or(0);
                    let vert_idx_bytes = read_i32_le(mdl, mo + 84).unwrap_or(0);
                    let model_vert_base = if vert_idx_bytes >= 0 {
                        (vert_idx_bytes as usize) / 48
                    } else {
                        0
                    };

                    let model_name = if model_name_raw.trim().is_empty() {
                        bp_name.clone()
                    } else {
                        model_name_raw
                    };

                    let mut meshes = Vec::new();
                    if num_meshes > 0 {
                        if let Some(meshes_base) = checked_rel_offset(mo, mesh_idx, mdl.len()) {
                            let me_cap = (num_meshes as usize).min(512);
                            for m in 0..me_cap {
                                let Some(meo) = meshes_base.checked_add(m * 116) else {
                                    break;
                                };
                                if meo + 32 > mdl.len() {
                                    break;
                                }

                                let material = read_i32_le(mdl, meo).unwrap_or(0);
                                let num_vertices = read_i32_le(mdl, meo + 8).unwrap_or(0);
                                let vertex_offset = read_i32_le(mdl, meo + 12).unwrap_or(0);
                                let num_flexes = read_i32_le(mdl, meo + 16).unwrap_or(0);
                                let flex_index = read_i32_le(mdl, meo + 20).unwrap_or(0);

                                let base_vertex_offset = if vertex_offset >= 0 {
                                    model_vert_base.saturating_add(vertex_offset as usize)
                                } else {
                                    model_vert_base
                                };

                                let mut flex_blocks = Vec::new();
                                if num_flexes > 0 && flex_index != 0 {
                                    if let Some(flex_base) =
                                        checked_rel_offset(meo, flex_index, mdl.len())
                                    {
                                        let f_cap = (num_flexes as usize).min(1024);
                                        for f in 0..f_cap {
                                            let Some(fo) = flex_base.checked_add(f * 60) else {
                                                break;
                                            };
                                            if fo + 36 > mdl.len() {
                                                break;
                                            }
                                            let flex_desc_id = read_i32_le(mdl, fo).unwrap_or(0);
                                            let num_flex_verts =
                                                read_i32_le(mdl, fo + 20).unwrap_or(0);
                                            let vert_index =
                                                read_i32_le(mdl, fo + 24).unwrap_or(0);
                                            let vert_anim_type = mdl[fo + 32];
                                            let stride: usize =
                                                if vert_anim_type == 1 { 18 } else { 16 };
                                            if num_flex_verts <= 0 {
                                                continue;
                                            }
                                            let nfv = num_flex_verts as usize;
                                            let Some(va_start) =
                                                checked_rel_offset(fo, vert_index, mdl.len())
                                            else {
                                                continue;
                                            };
                                            let Some(va_end) = nfv
                                                .checked_mul(stride)
                                                .and_then(|sz| va_start.checked_add(sz))
                                            else {
                                                continue;
                                            };
                                            if va_end > mdl.len() {
                                                continue;
                                            }

                                            let mut vert_anims = Vec::with_capacity(nfv);
                                            for k in 0..nfv {
                                                let vao = va_start + k * stride;
                                                let local_idx =
                                                    u16::from_le_bytes([mdl[vao], mdl[vao + 1]]);
                                                let dp = Vec3::new(
                                                    f16_bits_to_f32(u16::from_le_bytes([
                                                        mdl[vao + 4],
                                                        mdl[vao + 5],
                                                    ])),
                                                    f16_bits_to_f32(u16::from_le_bytes([
                                                        mdl[vao + 6],
                                                        mdl[vao + 7],
                                                    ])),
                                                    f16_bits_to_f32(u16::from_le_bytes([
                                                        mdl[vao + 8],
                                                        mdl[vao + 9],
                                                    ])),
                                                );
                                                let dn = Vec3::new(
                                                    f16_bits_to_f32(u16::from_le_bytes([
                                                        mdl[vao + 10],
                                                        mdl[vao + 11],
                                                    ])),
                                                    f16_bits_to_f32(u16::from_le_bytes([
                                                        mdl[vao + 12],
                                                        mdl[vao + 13],
                                                    ])),
                                                    f16_bits_to_f32(u16::from_le_bytes([
                                                        mdl[vao + 14],
                                                        mdl[vao + 15],
                                                    ])),
                                                );
                                                vert_anims.push(MdlFlexVertAnim {
                                                    local_vertex_index: local_idx,
                                                    pos_delta: dp,
                                                    normal_delta: dn,
                                                });
                                            }

                                            let f_name = if flex_desc_id >= 0
                                                && (flex_desc_id as usize) < flex_descs.len()
                                            {
                                                flex_descs[flex_desc_id as usize].clone()
                                            } else {
                                                format!("flex_{flex_desc_id}")
                                            };
                                            flex_blocks.push(MdlFlexBlock {
                                                flex_desc_index: flex_desc_id,
                                                flex_name: f_name,
                                                vert_anims,
                                            });
                                        }
                                    }
                                }

                                meshes.push(MdlMeshDesc {
                                    material_index: material,
                                    num_vertices,
                                    base_vertex_offset,
                                    flex_blocks,
                                });
                            }
                        }
                    }

                    models.push(MdlModelDesc {
                        name: model_name,
                        meshes,
                    });
                }
            }
        }

        result.push(MdlBodyPartDesc {
            name: bp_name,
            models,
        });
    }

    result
}

/// Parses a Valve `.vvd` (`IDSV`) file into LOD0 skinned vertices, applying the LOD fixup table
/// when present and converting DirectX V-down UVs to OpenGL V-up (`1.0 - v`).
pub fn parse_vvd_lod0_vertices(vvd: &[u8]) -> Result<Vec<VvdSkinnedVertex>, SourceEngineError> {
    if vvd.len() < 64 || &vvd[0..4] != b"IDSV" {
        return Err(SourceEngineError::InvalidData(
            "Invalid VVD header (expected IDSV)".to_owned(),
        ));
    }

    let lod0_vert_count = read_i32_le(vvd, 16)?;
    let num_fixups = read_i32_le(vvd, 48)?;
    let fixup_start = read_i32_le(vvd, 52)?;
    let vert_data_start = read_i32_le(vvd, 56)?;

    if lod0_vert_count < 0 {
        return Err(SourceEngineError::InvalidData(format!(
            "Negative VVD LOD0 vertex count: {lod0_vert_count}"
        )));
    }
    let vert_count = lod0_vert_count as usize;
    // Cap against absurd corrupt vertex counts (a 48-byte vertex cannot outnumber 16x file bytes)
    let max_plausible = (vvd.len() / 48).saturating_add(1).saturating_mul(16).max(65536);
    if vert_count > max_plausible {
        return Err(SourceEngineError::BoundsOverflow(format!(
            "VVD LOD0 vertex count {vert_count} exceeds plausible bound for {} bytes",
            vvd.len()
        )));
    }

    let default_vert = VvdSkinnedVertex {
        position: Vec3::ZERO,
        normal: Vec3::Z,
        uv: Vec2::ZERO,
        bone0: 0,
        bone1: 0,
        bone2: 0,
        num_bones: 1,
        weight0: 1.0,
        weight1: 0.0,
        weight2: 0.0,
    };
    let mut verts = vec![default_vert; vert_count];

    if num_fixups > 0 && fixup_start > 0 {
        let mut dst = 0usize;
        let fixup_cap = (num_fixups as usize).min(vvd.len() / 12 + 1);
        for f in 0..fixup_cap {
            let Some(fo) = checked_elem_offset(fixup_start, f, 12, vvd.len()) else {
                break;
            };
            let lod = read_i32_le(vvd, fo)?;
            let src_id = read_i32_le(vvd, fo + 4)?;
            let count = read_i32_le(vvd, fo + 8)?;
            if lod < 0 || src_id < 0 || count <= 0 {
                continue;
            }
            for k in 0..(count as usize) {
                if dst >= verts.len() {
                    break;
                }
                let raw_off = (vert_data_start as i64)
                    .checked_add(((src_id as i64) + (k as i64)).saturating_mul(48));
                verts[dst] = match raw_off.and_then(|o| usize::try_from(o).ok()) {
                    Some(off) => read_vvd_vertex(vvd, off),
                    None => default_vert,
                };
                dst += 1;
            }
        }
    } else if vert_data_start >= 0 {
        let base = vert_data_start as usize;
        for (i, slot) in verts.iter_mut().enumerate() {
            let off = base.checked_add(i.saturating_mul(48));
            *slot = match off {
                Some(o) => read_vvd_vertex(vvd, o),
                None => default_vert,
            };
        }
    }

    Ok(verts)
}

fn read_vvd_vertex(vvd: &[u8], offset: usize) -> VvdSkinnedVertex {
    let default_vert = VvdSkinnedVertex {
        position: Vec3::ZERO,
        normal: Vec3::Z,
        uv: Vec2::ZERO,
        bone0: 0,
        bone1: 0,
        bone2: 0,
        num_bones: 1,
        weight0: 1.0,
        weight1: 0.0,
        weight2: 0.0,
    };
    let Some(end) = offset.checked_add(48) else {
        return default_vert;
    };
    if end > vvd.len() {
        return default_vert;
    }

    let w0 = read_f32_le(vvd, offset).unwrap_or(1.0);
    let w1 = read_f32_le(vvd, offset + 4).unwrap_or(0.0);
    let w2 = read_f32_le(vvd, offset + 8).unwrap_or(0.0);
    let b0 = vvd[offset + 12];
    let b1 = vvd[offset + 13];
    let b2 = vvd[offset + 14];
    let num_bones = vvd[offset + 15].clamp(1, 3);

    let pos = read_vec3(vvd, offset + 16).unwrap_or(Vec3::ZERO);
    let raw_nrm = read_vec3(vvd, offset + 28).unwrap_or(Vec3::Z);
    let nrm = if raw_nrm.length_squared() > 1e-8 {
        raw_nrm.normalize()
    } else {
        Vec3::Z
    };
    let u = read_f32_le(vvd, offset + 40).unwrap_or(0.0);
    let v = 1.0 - read_f32_le(vvd, offset + 44).unwrap_or(0.0);

    VvdSkinnedVertex {
        position: pos,
        normal: nrm,
        uv: Vec2::new(u, v),
        bone0: b0,
        bone1: b1,
        bone2: b2,
        num_bones,
        weight0: w0,
        weight1: w1,
        weight2: w2,
    }
}

/// Converts IEEE 754 binary16 (half-precision float) bit representation to `f32`.
#[inline]
pub fn f16_bits_to_f32(bits: u16) -> f32 {
    let sign = ((bits >> 15) as u32) << 31;
    let exp = ((bits >> 10) & 0x1F) as u32;
    let mant = (bits & 0x03FF) as u32;

    let f32_bits = if exp == 0 {
        if mant == 0 {
            sign
        } else {
            let mut m = mant;
            let mut e: u32 = 127 - 14;
            while (m & 0x0400) == 0 {
                m <<= 1;
                e -= 1;
            }
            m &= 0x03FF;
            sign | (e << 23) | (m << 13)
        }
    } else if exp == 0x1F {
        sign | (0xFF << 23) | (mant << 13)
    } else {
        sign | ((exp + (127 - 15)) << 23) | (mant << 13)
    };

    f32::from_bits(f32_bits)
}

fn read_rle_track(buf: &[u8], value_ptr_table: usize, axis: usize, frame: i32) -> f32 {
    let Ok(rel_offset) = read_i16_le(buf, value_ptr_table + axis * 2) else {
        return 0.0;
    };
    if rel_offset == 0 {
        return 0.0;
    }
    let Some(mut ptr) = checked_rel_offset(value_ptr_table, rel_offset as i32, buf.len()) else {
        return 0.0;
    };
    if ptr + 2 > buf.len() {
        return 0.0;
    }

    let mut k = frame.max(0);
    for _ in 0..4096 {
        if ptr + 2 > buf.len() {
            break;
        }
        let valid = buf[ptr] as i32;
        let total = buf[ptr + 1] as i32;
        if total == 0 {
            return 0.0;
        }
        if k < total {
            let idx = k.min((valid - 1).max(0)) as usize;
            let Some(val_ptr) = ptr.checked_add(2 + idx * 2) else {
                return 0.0;
            };
            return if val_ptr + 2 <= buf.len() {
                read_i16_le(buf, val_ptr).unwrap_or(0) as f32
            } else {
                0.0
            };
        }
        k -= total;
        let Some(next_ptr) = ptr.checked_add(2 + (valid as usize) * 2) else {
            return 0.0;
        };
        ptr = next_ptr;
    }
    0.0
}

#[inline]
fn normalize_quat_or_identity(q: Quat) -> Quat {
    if q.is_finite() && q.length_squared() > 1e-8 {
        q.normalize()
    } else {
        Quat::IDENTITY
    }
}

#[inline]
fn checked_rel_offset(base: usize, rel: i32, len: usize) -> Option<usize> {
    let v = (base as i64).checked_add(rel as i64)?;
    let u = usize::try_from(v).ok()?;
    (u <= len).then_some(u)
}

#[inline]
fn checked_elem_offset(base: i32, index: usize, stride: usize, len: usize) -> Option<usize> {
    if base < 0 {
        return None;
    }
    let off = (base as usize).checked_add(index.checked_mul(stride)?)?;
    let end = off.checked_add(stride)?;
    (end <= len).then_some(off)
}

#[inline]
fn checked_offset_end(base: i32, count: usize, stride: usize, len: usize) -> Option<usize> {
    if base < 0 {
        return None;
    }
    let bytes = count.checked_mul(stride)?;
    let end = (base as usize).checked_add(bytes)?;
    (end <= len).then_some(end)
}

#[inline]
fn read_u32_le(buf: &[u8], off: usize) -> Result<u32, SourceEngineError> {
    let end = off
        .checked_add(4)
        .ok_or_else(|| SourceEngineError::BoundsOverflow("u32 offset overflow".to_owned()))?;
    if end > buf.len() {
        return Err(SourceEngineError::BoundsOverflow(format!(
            "u32 read out of bounds at {off}"
        )));
    }
    Ok(u32::from_le_bytes([
        buf[off],
        buf[off + 1],
        buf[off + 2],
        buf[off + 3],
    ]))
}

#[inline]
fn read_i32_le(buf: &[u8], off: usize) -> Result<i32, SourceEngineError> {
    Ok(read_u32_le(buf, off)? as i32)
}

#[inline]
fn read_i16_le(buf: &[u8], off: usize) -> Result<i16, SourceEngineError> {
    let end = off
        .checked_add(2)
        .ok_or_else(|| SourceEngineError::BoundsOverflow("i16 offset overflow".to_owned()))?;
    if end > buf.len() {
        return Err(SourceEngineError::BoundsOverflow(format!(
            "i16 read out of bounds at {off}"
        )));
    }
    Ok(i16::from_le_bytes([buf[off], buf[off + 1]]))
}

#[inline]
fn read_f32_le(buf: &[u8], off: usize) -> Result<f32, SourceEngineError> {
    Ok(f32::from_bits(read_u32_le(buf, off)?))
}

#[inline]
fn read_vec3(buf: &[u8], off: usize) -> Result<Vec3, SourceEngineError> {
    Ok(Vec3::new(
        read_f32_le(buf, off)?,
        read_f32_le(buf, off + 4)?,
        read_f32_le(buf, off + 8)?,
    ))
}

#[inline]
fn read_quat(buf: &[u8], off: usize) -> Result<Quat, SourceEngineError> {
    Ok(Quat::from_xyzw(
        read_f32_le(buf, off)?,
        read_f32_le(buf, off + 4)?,
        read_f32_le(buf, off + 8)?,
        read_f32_le(buf, off + 12)?,
    ))
}

fn read_cstr_ascii(buf: &[u8], offset: usize, max_len: usize) -> String {
    if offset >= buf.len() {
        return String::new();
    }
    let end = buf.len().min(offset.saturating_add(max_len));
    let slice = &buf[offset..end];
    let len = slice.iter().position(|&b| b == 0).unwrap_or(slice.len());
    String::from_utf8_lossy(&slice[..len]).into_owned()
}

fn read_cstr_utf8(buf: &[u8], offset: usize, max_len: usize) -> String {
    read_cstr_ascii(buf, offset, max_len)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn f16_bits_to_f32_covers_normals_subnormals_zero_inf() {
        assert_eq!(f16_bits_to_f32(0x0000), 0.0);
        assert_eq!(f16_bits_to_f32(0x3C00), 1.0);
        assert_eq!(f16_bits_to_f32(0xBC00), -1.0);
        assert_eq!(f16_bits_to_f32(0x3800), 0.5);
        assert!((f16_bits_to_f32(0x0001) - 2.0f32.powi(-24)).abs() < 1e-12);
        assert!(f16_bits_to_f32(0x7C00).is_infinite());
        assert!(f16_bits_to_f32(0x7E00).is_nan());
    }

    #[test]
    fn parses_synthetic_mdl_with_jigglebone_sequence_and_vvd_fixup() {
        // Build a valid minimal StudioMDL v49 buffer with:
        // - 2 bones: Pelvis (0) + Hair_Jiggle (1, parent 0, JiggleBone 120B proc data)
        // - 1 texture + 1 cdtexture
        // - 1 local animation (STUDIO_FRAMEANIM, 1 frame, FULLANIMPOS on bone 1)
        // - 1 local sequence referencing anim 0
        let mut mdl = vec![0u8; 4096];
        mdl[0..4].copy_from_slice(b"IDST");
        mdl[4..8].copy_from_slice(&49i32.to_le_bytes());
        mdl[12..25].copy_from_slice(b"test_char.mdl");

        let bone_off = 512usize;
        let jiggle_off = bone_off + 2 * 216;
        let anim_off = jiggle_off + 128;
        let frame_anim_off = anim_off + 128;
        let seq_off = frame_anim_off + 128;
        let seq_anim_tbl_off = seq_off + 224;
        let tex_off = seq_anim_tbl_off + 16;
        let cd_off = tex_off + 64;
        let str_off = cd_off + 16;

        // Write header counts & offsets
        mdl[156..160].copy_from_slice(&2i32.to_le_bytes());
        mdl[160..164].copy_from_slice(&(bone_off as i32).to_le_bytes());
        mdl[180..184].copy_from_slice(&1i32.to_le_bytes());
        mdl[184..188].copy_from_slice(&(anim_off as i32).to_le_bytes());
        mdl[188..192].copy_from_slice(&1i32.to_le_bytes());
        mdl[192..196].copy_from_slice(&(seq_off as i32).to_le_bytes());
        mdl[204..208].copy_from_slice(&1i32.to_le_bytes());
        mdl[208..212].copy_from_slice(&(tex_off as i32).to_le_bytes());
        mdl[212..216].copy_from_slice(&1i32.to_le_bytes());
        mdl[216..220].copy_from_slice(&(cd_off as i32).to_le_bytes());

        // Strings
        let write_str = |buf: &mut [u8], pos: usize, s: &[u8]| -> usize {
            buf[pos..pos + s.len()].copy_from_slice(s);
            buf[pos + s.len()] = 0;
            pos + s.len() + 1
        };
        let mut cursor = str_off;
        let s_pelvis = cursor;
        cursor = write_str(&mut mdl, cursor, b"ValveBiped.Bip01_Pelvis");
        let s_hair = cursor;
        cursor = write_str(&mut mdl, cursor, b"Hair_Jiggle");
        let s_anim = cursor;
        cursor = write_str(&mut mdl, cursor, b"a_idle");
        let s_seq = cursor;
        cursor = write_str(&mut mdl, cursor, b"idle_standing");
        let s_tex = cursor;
        cursor = write_str(&mut mdl, cursor, b"body_mat");
        let s_cd = cursor;
        let _ = write_str(&mut mdl, cursor, b"models/survivors/test/");

        // Bone 0: Pelvis
        let b0 = bone_off;
        mdl[b0..b0 + 4].copy_from_slice(&((s_pelvis - b0) as i32).to_le_bytes());
        mdl[b0 + 4..b0 + 8].copy_from_slice(&(-1i32).to_le_bytes());
        mdl[b0 + 32..b0 + 36].copy_from_slice(&0.0f32.to_le_bytes());
        mdl[b0 + 36..b0 + 40].copy_from_slice(&0.0f32.to_le_bytes());
        mdl[b0 + 40..b0 + 44].copy_from_slice(&36.0f32.to_le_bytes());
        mdl[b0 + 56..b0 + 60].copy_from_slice(&1.0f32.to_le_bytes()); // quat w=1

        // Bone 1: Hair_Jiggle with JiggleBone proc
        let b1 = bone_off + 216;
        mdl[b1..b1 + 4].copy_from_slice(&((s_hair - b1) as i32).to_le_bytes());
        mdl[b1 + 4..b1 + 8].copy_from_slice(&0i32.to_le_bytes());
        mdl[b1 + 32..b1 + 36].copy_from_slice(&2.0f32.to_le_bytes());
        mdl[b1 + 56..b1 + 60].copy_from_slice(&1.0f32.to_le_bytes());
        mdl[b1 + 164..b1 + 168].copy_from_slice(&StudioProcType::JIGGLE.to_le_bytes());
        mdl[b1 + 168..b1 + 172].copy_from_slice(&((jiggle_off - b1) as i32).to_le_bytes());

        // JiggleBone struct
        mdl[jiggle_off..jiggle_off + 4].copy_from_slice(
            &(StudioJiggleFlags::IS_FLEXIBLE.bits() | StudioJiggleFlags::HAS_PITCH_CONSTRAINT.bits())
                .to_le_bytes(),
        );
        mdl[jiggle_off + 4..jiggle_off + 8].copy_from_slice(&8.5f32.to_le_bytes()); // length
        mdl[jiggle_off + 8..jiggle_off + 12].copy_from_slice(&12.0f32.to_le_bytes()); // tip_mass
        mdl[jiggle_off + 12..jiggle_off + 16].copy_from_slice(&95.0f32.to_le_bytes()); // yaw_stiffness
        mdl[jiggle_off + 56..jiggle_off + 60].copy_from_slice(&(-0.35f32).to_le_bytes()); // min_pitch
        mdl[jiggle_off + 60..jiggle_off + 64].copy_from_slice(&0.55f32.to_le_bytes()); // max_pitch

        // Local anim 0 (STUDIO_FRAMEANIM)
        mdl[anim_off + 4..anim_off + 8].copy_from_slice(&((s_anim - anim_off) as i32).to_le_bytes());
        mdl[anim_off + 8..anim_off + 12].copy_from_slice(&30.0f32.to_le_bytes());
        mdl[anim_off + 12..anim_off + 16].copy_from_slice(&STUDIO_FRAMEANIM.to_le_bytes());
        mdl[anim_off + 16..anim_off + 20].copy_from_slice(&1i32.to_le_bytes());
        mdl[anim_off + 56..anim_off + 60]
            .copy_from_slice(&((frame_anim_off - anim_off) as i32).to_le_bytes());

        // FrameAnim data: bone 1 has FULLANIMPOS = (5, 6, 7)
        mdl[frame_anim_off..frame_anim_off + 4].copy_from_slice(&32i32.to_le_bytes()); // const off
        mdl[frame_anim_off + 4..frame_anim_off + 8].copy_from_slice(&32i32.to_le_bytes()); // frame off
        mdl[frame_anim_off + 8..frame_anim_off + 12].copy_from_slice(&12i32.to_le_bytes()); // frame len
        mdl[frame_anim_off + 24] = 0; // bone 0 flags
        mdl[frame_anim_off + 25] = FRAME_FULLANIMPOS; // bone 1 flags
        let fp = frame_anim_off + 32;
        mdl[fp..fp + 4].copy_from_slice(&5.0f32.to_le_bytes());
        mdl[fp + 4..fp + 8].copy_from_slice(&6.0f32.to_le_bytes());
        mdl[fp + 8..fp + 12].copy_from_slice(&7.0f32.to_le_bytes());

        // Local sequence 0
        mdl[seq_off + 4..seq_off + 8].copy_from_slice(&((s_seq - seq_off) as i32).to_le_bytes());
        mdl[seq_off + 12..seq_off + 16]
            .copy_from_slice(&SourceMdlSequenceInfo::FLAG_LOOPING.to_le_bytes());
        mdl[seq_off + 60..seq_off + 64]
            .copy_from_slice(&((seq_anim_tbl_off - seq_off) as i32).to_le_bytes());
        mdl[seq_off + 68..seq_off + 72].copy_from_slice(&1i32.to_le_bytes());
        mdl[seq_off + 72..seq_off + 76].copy_from_slice(&1i32.to_le_bytes());
        mdl[seq_anim_tbl_off..seq_anim_tbl_off + 2].copy_from_slice(&0i16.to_le_bytes());

        // Texture + CDTexture
        mdl[tex_off..tex_off + 4].copy_from_slice(&((s_tex - tex_off) as i32).to_le_bytes());
        mdl[cd_off..cd_off + 4].copy_from_slice(&(s_cd as i32).to_le_bytes());

        let arc = SourceMdlArchive::parse(mdl, None).unwrap();
        assert_eq!(arc.version, 49);
        assert_eq!(arc.name, "test_char.mdl");
        assert_eq!(arc.bones.len(), 2);
        let jb = arc.bones[1].jiggle_bone.expect("jigglebone parsed");
        assert!(jb.flags.contains(StudioJiggleFlags::HAS_PITCH_CONSTRAINT));
        assert!((jb.length - 8.5).abs() < 1e-5);
        assert!((jb.min_pitch - (-0.35)).abs() < 1e-5);
        assert!((jb.max_pitch - 0.55).abs() < 1e-5);
        assert_eq!(arc.texture_names, vec!["body_mat"]);
        assert_eq!(arc.cd_textures, vec!["models/survivors/test/"]);

        let pose = arc.evaluate_sequence_pose("idle_standing", 0).unwrap();
        assert_eq!(pose["ValveBiped.Bip01_Pelvis"].local_position, Vec3::new(0.0, 0.0, 36.0));
        assert_eq!(pose["Hair_Jiggle"].local_position, Vec3::new(5.0, 6.0, 7.0));

        // Synthetic VVD with fixup table reordering vertex 1 before vertex 0
        let mut vvd = vec![0u8; 64 + 24 + 2 * 48];
        vvd[0..4].copy_from_slice(b"IDSV");
        vvd[16..20].copy_from_slice(&2i32.to_le_bytes()); // lod0 count
        vvd[48..52].copy_from_slice(&2i32.to_le_bytes()); // 2 fixups
        vvd[52..56].copy_from_slice(&64i32.to_le_bytes()); // fixup table start
        vvd[56..60].copy_from_slice(&88i32.to_le_bytes()); // vert data start
        // Fixup 0: lod=0, src=1, count=1
        vvd[64..68].copy_from_slice(&0i32.to_le_bytes());
        vvd[68..72].copy_from_slice(&1i32.to_le_bytes());
        vvd[72..76].copy_from_slice(&1i32.to_le_bytes());
        // Fixup 1: lod=0, src=0, count=1
        vvd[76..80].copy_from_slice(&0i32.to_le_bytes());
        vvd[80..84].copy_from_slice(&0i32.to_le_bytes());
        vvd[84..88].copy_from_slice(&1i32.to_le_bytes());
        // Vertex 0 at offset 88: pos=(1,2,3), uv=(0.25, 0.2) -> V-up 0.8
        let v0 = 88;
        vvd[v0..v0 + 4].copy_from_slice(&1.0f32.to_le_bytes());
        vvd[v0 + 15] = 1;
        vvd[v0 + 16..v0 + 20].copy_from_slice(&1.0f32.to_le_bytes());
        vvd[v0 + 20..v0 + 24].copy_from_slice(&2.0f32.to_le_bytes());
        vvd[v0 + 24..v0 + 28].copy_from_slice(&3.0f32.to_le_bytes());
        vvd[v0 + 40..v0 + 44].copy_from_slice(&0.25f32.to_le_bytes());
        vvd[v0 + 44..v0 + 48].copy_from_slice(&0.2f32.to_le_bytes());
        // Vertex 1 at offset 136: pos=(9,8,7)
        let v1 = 136;
        vvd[v1..v1 + 4].copy_from_slice(&1.0f32.to_le_bytes());
        vvd[v1 + 15] = 1;
        vvd[v1 + 16..v1 + 20].copy_from_slice(&9.0f32.to_le_bytes());
        vvd[v1 + 20..v1 + 24].copy_from_slice(&8.0f32.to_le_bytes());
        vvd[v1 + 24..v1 + 28].copy_from_slice(&7.0f32.to_le_bytes());

        let verts = parse_vvd_lod0_vertices(&vvd).unwrap();
        assert_eq!(verts.len(), 2);
        assert_eq!(verts[0].position, Vec3::new(9.0, 8.0, 7.0));
        assert_eq!(verts[1].position, Vec3::new(1.0, 2.0, 3.0));
        assert!((verts[1].uv.y - 0.8).abs() < 1e-5);
    }

    #[test]
    fn rejects_malformed_mdl_and_vvd_safely() {
        assert!(SourceMdlArchive::parse(vec![0u8; 64], None).is_err());
        assert!(parse_vvd_lod0_vertices(&[0u8; 16]).is_err());

        // Huge corrupted counts in MDL header must never panic
        let mut corrupt = vec![0u8; 408];
        corrupt[0..4].copy_from_slice(b"IDST");
        corrupt[4..8].copy_from_slice(&49i32.to_le_bytes());
        corrupt[156..160].copy_from_slice(&i32::MAX.to_le_bytes());
        corrupt[160..164].copy_from_slice(&i32::MAX.to_le_bytes());
        let arc = SourceMdlArchive::parse(corrupt, None).unwrap();
        assert!(arc.bones.is_empty());
    }
}
