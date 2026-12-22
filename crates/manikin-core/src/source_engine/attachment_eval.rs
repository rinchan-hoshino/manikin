//! Source Engine 3P `$Attachment` world transform & holstered weapon/prop evaluator.
//!
//! 1:1 port of C# `Manikin.Core.SourceEngine.AttachmentPreviewEvaluator` using `glam::Mat4`
//! column-vector convention (`world = parent * local`).
//!
//! Evaluates exact in-game holstered weapon/item attachment world transforms and meshes using
//! [`QcGenerator::resolve_adaptive_attachments`], compiled [`SourceMdlAttachment`] records,
//! and the current posed 3P [`EvaluatedSkeletonPose`].

use std::collections::HashMap;
use std::path::Path;

use glam::{Mat4, Quat, Vec2, Vec3, Vec4};
use manikin_i18n::{tr, ResolvedLanguage, TrKey};

use crate::exporters::{QcGenerator, ResolvedAttachment, RetargetedModel};
use crate::math::DEG_TO_RAD;

use super::mdl_reader::{SourceMdlArchive, SourceMdlAttachment};
use super::pose_evaluator::EvaluatedSkeletonPose;
use super::pose_library::{BuiltinPoseLibrary, PreviewPoseKind, SourceWeaponMesh, SourceWeaponVertex};

/// Standard L4D2 3P survivor holstered equipment attachment slots.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
#[repr(u8)]
pub enum HolsteredAttachmentSlot {
    Pistol = 0,
    PrimaryRifle = 1,
    Medkit = 2,
    Pills = 3,
    Molotov = 4,
}

impl HolsteredAttachmentSlot {
    pub const ALL: [HolsteredAttachmentSlot; 5] = [
        Self::Pistol,
        Self::PrimaryRifle,
        Self::Medkit,
        Self::Pills,
        Self::Molotov,
    ];

    /// Source QC `$Attachment` name corresponding to this slot.
    #[inline]
    pub const fn attachment_name(self) -> &'static str {
        match self {
            Self::Pistol => "pistol",
            Self::PrimaryRifle => "primary",
            Self::Medkit => "medkit",
            Self::Pills => "pills",
            Self::Molotov => "molotov",
        }
    }

    /// Localization key for this holstered attachment slot.
    #[inline]
    pub const fn tr_key(self) -> TrKey {
        match self {
            Self::Pistol => TrKey::AttachmentSlotPistol,
            Self::PrimaryRifle => TrKey::AttachmentSlotPrimaryRifle,
            Self::Medkit => TrKey::AttachmentSlotMedkit,
            Self::Pills => TrKey::AttachmentSlotPills,
            Self::Molotov => TrKey::AttachmentSlotMolotov,
        }
    }

    /// Localized display label in `lang`.
    #[inline]
    pub const fn display_name(self, lang: ResolvedLanguage) -> &'static str {
        tr(lang, self.tr_key())
    }
}

/// Evaluated 3P holstered attachment item ready for viewport rendering or collision checks.
#[derive(Debug, Clone)]
pub struct EvaluatedAttachmentItem {
    pub slot: HolsteredAttachmentSlot,
    pub attachment_name: String,
    pub parent_bone_name: String,
    pub local_offset: Vec3,
    pub rotate_angles_degrees: Vec3,
    pub world_matrix: Mat4,
    pub mesh: Option<SourceWeaponMesh>,
}

impl EvaluatedAttachmentItem {
    /// Returns the attachment world-space origin (inches).
    #[inline]
    pub fn world_position(&self) -> Vec3 {
        self.world_matrix.w_axis.truncate()
    }
}

/// Evaluated generic `$Attachment` world transform (from QC macros or compiled MDL records).
#[derive(Debug, Clone, PartialEq)]
pub struct EvaluatedNamedAttachment {
    pub attachment_name: String,
    pub parent_bone_name: String,
    pub world_matrix: Mat4,
}

impl EvaluatedNamedAttachment {
    #[inline]
    pub fn world_position(&self) -> Vec3 {
        self.world_matrix.w_axis.truncate()
    }
}

/// Evaluates exact in-game holstered weapon/item attachment world transforms and meshes
/// using survivor `OfficialAttachmentMacros`, [`QcGenerator::resolve_adaptive_attachments`],
/// compiled [`SourceMdlAttachment`] records, and the current posed 3P skeleton matrices.
pub struct AttachmentPreviewEvaluator;

impl AttachmentPreviewEvaluator {
    /// Returns the Source QC `$Attachment` name for `slot`.
    #[inline]
    pub const fn get_attachment_name(slot: HolsteredAttachmentSlot) -> &'static str {
        slot.attachment_name()
    }

    /// Exact Source Engine world-weapon idle rotation (`RAWROT2 quat=(0.5, 0.5, 0.5, 0.5)`,
    /// verified directly from L4D2 `w_pistol_a.mdl`, `w_rifle_m16a2.mdl`, and `w_eq_medkit.mdl`):
    /// maps `ValveBiped.weapon_bone` local axes (`+Z` barrel, `+Y` top, `+X` right)
    /// into holstered `$Attachment` space (`+X` barrel/down-thigh, `+Z` top, `+Y` outward/side).
    #[inline]
    pub fn weapon_bone_to_attachment_rotation() -> Mat4 {
        Mat4::from_quat(Quat::from_xyzw(0.5, 0.5, 0.5, 0.5))
    }

    /// Evaluates holstered weapon/item attachment transforms and meshes for `slots`
    /// (defaults to all 5 [`HolsteredAttachmentSlot::ALL`] when `slots` is `None` or empty).
    pub fn evaluate_holstered_attachments(
        model: &RetargetedModel,
        posed_skeleton: &EvaluatedSkeletonPose,
        l4d2_dir: Option<&Path>,
        slots: Option<&[HolsteredAttachmentSlot]>,
    ) -> Vec<EvaluatedAttachmentItem> {
        let resolved = QcGenerator::resolve_adaptive_attachments(model);
        let by_name: HashMap<String, ResolvedAttachment> = resolved
            .into_iter()
            .map(|att| (att.name.to_ascii_lowercase(), att))
            .collect();

        let requested: &[HolsteredAttachmentSlot] = match slots {
            Some(s) if !s.is_empty() => s,
            _ => &HolsteredAttachmentSlot::ALL,
        };

        let mut results = Vec::with_capacity(requested.len());
        let weapon_rot = Self::weapon_bone_to_attachment_rotation();

        for &slot in requested {
            let att_name = slot.attachment_name();
            let Some(att) = by_name.get(att_name) else {
                continue;
            };
            let Some(bone_world) = posed_skeleton.get_bone_world(&att.bone_name) else {
                continue;
            };

            let local_att_mat =
                Self::create_source_attachment_local_matrix(att.local_offset, att.rotate_angles);
            let is_weapon_bone_mesh = matches!(
                slot,
                HolsteredAttachmentSlot::Pistol
                    | HolsteredAttachmentSlot::PrimaryRifle
                    | HolsteredAttachmentSlot::Medkit
            );

            // Column-vector counterpart of C# `WeaponBoneToAttachmentRotation * localAttMat * boneWorld`:
            // transforms weapon-bone vertex -> attachment space -> bone local -> world space.
            let world_mat = if is_weapon_bone_mesh {
                bone_world * local_att_mat * weapon_rot
            } else {
                bone_world * local_att_mat
            };

            results.push(EvaluatedAttachmentItem {
                slot,
                attachment_name: att.name.clone(),
                parent_bone_name: att.bone_name.clone(),
                local_offset: att.local_offset,
                rotate_angles_degrees: att.rotate_angles,
                world_matrix: world_mat,
                mesh: Self::resolve_slot_mesh(slot, l4d2_dir),
            });
        }

        results
    }

    /// Evaluates every adaptive `$Attachment` resolved for `model` into world space.
    pub fn evaluate_all_adaptive_attachments(
        model: &RetargetedModel,
        posed_skeleton: &EvaluatedSkeletonPose,
    ) -> Vec<EvaluatedNamedAttachment> {
        let resolved = QcGenerator::resolve_adaptive_attachments(model);
        let mut out = Vec::with_capacity(resolved.len());
        for att in resolved {
            let Some(bone_world) = posed_skeleton.get_bone_world(&att.bone_name) else {
                continue;
            };
            let local_att_mat =
                Self::create_source_attachment_local_matrix(att.local_offset, att.rotate_angles);
            out.push(EvaluatedNamedAttachment {
                attachment_name: att.name,
                parent_bone_name: att.bone_name,
                world_matrix: bone_world * local_att_mat,
            });
        }
        out
    }

    /// Evaluates all compiled binary `mstudioattachment_t` records from a [`SourceMdlArchive`]
    /// against `posed_skeleton`.
    pub fn evaluate_mdl_attachments(
        archive: &SourceMdlArchive,
        posed_skeleton: &EvaluatedSkeletonPose,
    ) -> Vec<EvaluatedNamedAttachment> {
        let mut out = Vec::with_capacity(archive.attachments.len());
        for att in &archive.attachments {
            let Some(bone_name) = archive
                .bones
                .get(att.local_bone as usize)
                .map(|b| b.name.as_str())
            else {
                continue;
            };
            let Some(bone_world) = posed_skeleton.get_bone_world(bone_name) else {
                continue;
            };
            let local_att = Self::mdl_attachment_local_to_mat4(att);
            out.push(EvaluatedNamedAttachment {
                attachment_name: att.name.clone(),
                parent_bone_name: bone_name.to_owned(),
                world_matrix: bone_world * local_att,
            });
        }
        out
    }

    /// Converts a compiled Valve 3×4 row-major `mstudioattachment_t::local` matrix into
    /// a column-vector [`Mat4`].
    #[inline]
    pub fn mdl_attachment_local_to_mat4(att: &SourceMdlAttachment) -> Mat4 {
        let m = &att.local;
        Mat4::from_cols(
            Vec4::new(m[0], m[4], m[8], 0.0),
            Vec4::new(m[1], m[5], m[9], 0.0),
            Vec4::new(m[2], m[6], m[10], 0.0),
            Vec4::new(m[3], m[7], m[11], 1.0),
        )
    }

    /// Converts Source QC `$Attachment` local offset + `"rotate pitch yaw roll"` (degrees)
    /// into a column-vector local transform matrix (matching Valve `AngleMatrix(QAngle) + SetOrigin`).
    pub fn create_source_attachment_local_matrix(
        local_offset: Vec3,
        rotate_degrees: Vec3,
    ) -> Mat4 {
        // Source QC rotate is QAngle(pitch=Y, yaw=Z, roll=X) in degrees.
        let pitch = rotate_degrees.x * DEG_TO_RAD;
        let yaw = rotate_degrees.y * DEG_TO_RAD;
        let roll = rotate_degrees.z * DEG_TO_RAD;

        // Valve AngleMatrix: R = Rz(yaw) * Ry(pitch) * Rx(roll) in column-vector math.
        let rot =
            Mat4::from_rotation_z(yaw) * Mat4::from_rotation_y(pitch) * Mat4::from_rotation_x(roll);

        Mat4::from_cols(
            rot.x_axis,
            rot.y_axis,
            rot.z_axis,
            local_offset.extend(1.0),
        )
    }

    fn resolve_slot_mesh(
        slot: HolsteredAttachmentSlot,
        l4d2_dir: Option<&Path>,
    ) -> Option<SourceWeaponMesh> {
        match slot {
            HolsteredAttachmentSlot::Pistol => {
                BuiltinPoseLibrary::get_weapon_mesh(PreviewPoseKind::Pistol, l4d2_dir)
            }
            HolsteredAttachmentSlot::PrimaryRifle => {
                BuiltinPoseLibrary::get_weapon_mesh(PreviewPoseKind::Rifle, l4d2_dir)
            }
            HolsteredAttachmentSlot::Medkit => {
                BuiltinPoseLibrary::get_weapon_mesh(PreviewPoseKind::Medkit, l4d2_dir)
            }
            HolsteredAttachmentSlot::Pills => {
                Some(Self::build_procedural_prop_box("pills", Vec3::new(1.6, 1.6, 3.6)))
            }
            HolsteredAttachmentSlot::Molotov => {
                Some(Self::build_procedural_prop_box("molotov", Vec3::new(2.2, 2.2, 8.0)))
            }
        }
    }

    /// Builds a centered axis-aligned procedural prop box mesh for pills/molotov slots.
    pub fn build_procedural_prop_box(name: &str, size: Vec3) -> SourceWeaponMesh {
        let h = size * 0.5;
        let mut mesh = SourceWeaponMesh {
            name: name.to_owned(),
            attachment_bone_name: "ValveBiped.weapon_bone".to_owned(),
            triangle_vertices: Vec::with_capacity(36),
            bounds_min: -h,
            bounds_max: h,
        };

        let mut add_quad = |a: Vec3, b: Vec3, c: Vec3, d: Vec3, n: Vec3| {
            mesh.triangle_vertices
                .push(SourceWeaponVertex::new(a, n, Vec2::ZERO));
            mesh.triangle_vertices
                .push(SourceWeaponVertex::new(b, n, Vec2::X));
            mesh.triangle_vertices
                .push(SourceWeaponVertex::new(c, n, Vec2::ONE));
            mesh.triangle_vertices
                .push(SourceWeaponVertex::new(a, n, Vec2::ZERO));
            mesh.triangle_vertices
                .push(SourceWeaponVertex::new(c, n, Vec2::ONE));
            mesh.triangle_vertices
                .push(SourceWeaponVertex::new(d, n, Vec2::Y));
        };

        let p000 = Vec3::new(-h.x, -h.y, -h.z);
        let p100 = Vec3::new(h.x, -h.y, -h.z);
        let p110 = Vec3::new(h.x, h.y, -h.z);
        let p010 = Vec3::new(-h.x, h.y, -h.z);
        let p001 = Vec3::new(-h.x, -h.y, h.z);
        let p101 = Vec3::new(h.x, -h.y, h.z);
        let p111 = Vec3::new(h.x, h.y, h.z);
        let p011 = Vec3::new(-h.x, h.y, h.z);

        add_quad(p001, p101, p111, p011, Vec3::Z);
        add_quad(p000, p010, p110, p100, -Vec3::Z);
        add_quad(p100, p110, p111, p101, Vec3::X);
        add_quad(p000, p001, p011, p010, -Vec3::X);
        add_quad(p010, p011, p111, p110, Vec3::Y);
        add_quad(p000, p100, p101, p001, -Vec3::Y);
        mesh
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::{SmdSkeletonParser, SurvivorId};
    use crate::source_engine::SourcePoseEvaluator;

    fn assert_vec3_near(a: Vec3, b: Vec3, eps: f32) {
        assert!(
            (a - b).length() <= eps,
            "expected {a:?} near {b:?} (diff={})",
            (a - b).length()
        );
    }

    #[test]
    fn weapon_bone_to_attachment_rotation_maps_source_axes_exactly() {
        let r = AttachmentPreviewEvaluator::weapon_bone_to_attachment_rotation();
        // +Z barrel -> +X attachment, +Y top -> +Z attachment, +X right -> +Y attachment
        assert_vec3_near(r.transform_vector3(Vec3::Z), Vec3::X, 1e-5);
        assert_vec3_near(r.transform_vector3(Vec3::Y), Vec3::Z, 1e-5);
        assert_vec3_near(r.transform_vector3(Vec3::X), Vec3::Y, 1e-5);
        assert!((r.determinant() - 1.0).abs() < 1e-5);
    }

    #[test]
    fn source_attachment_local_matrix_matches_valve_qangle_order() {
        // Yaw +90 deg around Z, zero pitch/roll, offset (1, 2, 3):
        // local +X -> +Y, local +Y -> -X, local +Z -> +Z
        let m = AttachmentPreviewEvaluator::create_source_attachment_local_matrix(
            Vec3::new(1.0, 2.0, 3.0),
            Vec3::new(0.0, 90.0, 0.0),
        );
        assert_vec3_near(m.w_axis.truncate(), Vec3::new(1.0, 2.0, 3.0), 1e-5);
        assert_vec3_near(m.transform_vector3(Vec3::X), Vec3::Y, 1e-5);
        assert_vec3_near(m.transform_vector3(Vec3::Y), -Vec3::X, 1e-5);
        assert_vec3_near(m.transform_vector3(Vec3::Z), Vec3::Z, 1e-5);

        // Pitch +90 deg around Y: local +X -> -Z, local +Z -> +X
        let m_pitch = AttachmentPreviewEvaluator::create_source_attachment_local_matrix(
            Vec3::ZERO,
            Vec3::new(90.0, 0.0, 0.0),
        );
        assert_vec3_near(m_pitch.transform_vector3(Vec3::X), -Vec3::Z, 1e-5);
        assert_vec3_near(m_pitch.transform_vector3(Vec3::Z), Vec3::X, 1e-5);
    }

    #[test]
    fn evaluate_holstered_attachments_resolves_all_five_slots_for_survivor() {
        let mut model = RetargetedModel::for_survivor(SurvivorId::Zoey);
        let ref_bones =
            SmdSkeletonParser::parse(crate::embedded::reference_skeleton_smd(SurvivorId::Zoey));
        model.reference_skeleton = ref_bones.clone();
        model.proportion_skeleton = ref_bones;

        let empty = HashMap::new();
        let posed = SourcePoseEvaluator::evaluate_pose(&model, &empty, "BindPose", false);
        let items = AttachmentPreviewEvaluator::evaluate_holstered_attachments(
            &model,
            &posed,
            None,
            None,
        );

        assert_eq!(items.len(), 5, "expected all 5 holstered attachment slots");
        for item in &items {
            assert!(item.world_position().is_finite());
            assert!(
                item.world_position().z > 10.0 && item.world_position().z < 75.0,
                "holstered slot {:?} out of survivor height range: {:?}",
                item.slot,
                item.world_position()
            );
            let mesh = item.mesh.as_ref().expect("slot mesh should be present");
            assert!(
                mesh.triangle_vertices.len() >= 36,
                "slot {:?} mesh too small: {}",
                item.slot,
                mesh.triangle_vertices.len()
            );
        }

        // Verify all 4 languages have non-empty labels for every slot
        for slot in HolsteredAttachmentSlot::ALL {
            for lang in ResolvedLanguage::ALL {
                assert!(!slot.display_name(lang).trim().is_empty());
            }
        }
    }
}
