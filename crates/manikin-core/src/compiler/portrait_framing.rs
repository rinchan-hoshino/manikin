//! Pure bind-pose camera framing calculation for L4D2 VGUI portraits
//! (512x512 1:1 transparent-cutout bust composited into 128x128 standing panel,
//! 256x128 2:1 incap card, 256x256 lobby/select cards, and 256x256 addonimage).
//!
//! Anchors strictly to `ValveBiped.Bip01_Head1` and head-weighted vertices in BindPose so
//! tall rabbit ears, floating halos, or active weapon/crouch preview poses never corrupt framing.

use std::collections::HashMap;

use glam::Vec3;
use serde::{Deserialize, Serialize};

use crate::exporters::RetargetedVertex;
use crate::models::PartExportMode;
use crate::source_engine::AvatarPreviewData;

/// Computed orthographic/perspective bust camera framing in Source Engine Z-up inches.
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct VguiPortraitCameraFrame {
    pub target: Vec3,
    pub distance: f32,
    pub fov_deg: f32,
    pub head_min_z: f32,
    pub head_max_z: f32,
    pub frame_top_z: f32,
    pub top_square_bottom_z: f32,
    pub frame_bottom_z: f32,
}

/// Bind-pose VGUI portrait framing calculator.
pub struct VguiPortraitFraming;

impl VguiPortraitFraming {
    pub const HEAD_BONE_NAME: &'static str = "ValveBiped.Bip01_Head1";
    pub const DEFAULT_FOV_DEG: f32 = 26.0;
    pub const TOP_HEADROOM_FRACTION: f32 = 0.14;

    /// Computes a deterministic bind-pose portrait camera frame anchored to `ValveBiped.Bip01_Head1`.
    pub fn compute_bind_pose_frame(
        preview_data: &AvatarPreviewData,
        part_modes: Option<&HashMap<String, PartExportMode>>,
        width: i32,
        height: i32,
        fov_deg: f32,
    ) -> VguiPortraitCameraFrame {
        let head_pos = find_bind_pose_bone_position(preview_data, Self::HEAD_BONE_NAME)
            .unwrap_or_else(|| Vec3::new(0.0, 0.0, preview_data.bounds_max.z.clamp(44.0, 84.0) - 8.0));

        let mut head_z_samples: Vec<f32> = Vec::with_capacity(256);
        let mut sum_x: f64 = 0.0;
        let mut count_x: usize = 0;

        if let Some(ref retargeted) = preview_data.retargeted_model {
            let head_bone_id = retargeted
                .proportion_skeleton
                .iter()
                .find(|b| b.name.eq_ignore_ascii_case(Self::HEAD_BONE_NAME))
                .map(|b| b.id)
                .unwrap_or(-1);

            if head_bone_id >= 0 {
                for part in &retargeted.mesh_parts {
                    let mode = part_modes
                        .and_then(|m| m.get(&part.name).copied())
                        .unwrap_or(part.export_mode);
                    if mode == PartExportMode::Hidden {
                        continue;
                    }

                    for v in &part.vertices {
                        if get_weight_for_bone(v, head_bone_id) < 0.50 {
                            continue;
                        }

                        let dx = v.position.x - head_pos.x;
                        let dy = v.position.y - head_pos.y;
                        // Reject distant props/tall rabbit ears/halos even if weighted to Head1.
                        if dx * dx + dy * dy > 8.5 * 8.5 {
                            continue;
                        }
                        if v.position.z < head_pos.z - 4.0 || v.position.z > head_pos.z + 14.0 {
                            continue;
                        }

                        head_z_samples.push(v.position.z);
                        sum_x += f64::from(v.position.x);
                        count_x += 1;
                    }
                }
            }
        }

        let head_min_z;
        let head_max_z;
        let mut target_x = head_pos.x;

        if head_z_samples.len() >= 12 {
            head_z_samples.sort_by(|a, b| a.total_cmp(b));
            let last_idx = (head_z_samples.len() - 1) as f32;
            let p03 = head_z_samples[(last_idx * 0.03).floor() as usize];
            let p94 = head_z_samples[(last_idx * 0.94).floor() as usize];
            head_min_z = p03.clamp(head_pos.z - 3.5, head_pos.z + 1.5);
            head_max_z = p94.clamp(head_pos.z + 6.0, head_pos.z + 11.5);
            if count_x > 0 {
                let avg_x = (sum_x / count_x as f64) as f32;
                target_x = avg_x.clamp(head_pos.x - 1.5, head_pos.x + 1.5);
            }
        } else {
            head_min_z = head_pos.z - 1.2;
            head_max_z = head_pos.z + 8.5;
        }

        let head_height = (head_max_z - head_min_z).clamp(6.5, 12.5);
        // Bottom of top 1:1 square sits at clavicle / upper chest (~45% of head height below chin).
        let clavicle_z = (head_min_z - head_height * 0.45).clamp(head_pos.z - 9.0, head_min_z - 2.4);

        let content_height = (head_max_z - clavicle_z).max(9.0);
        // Reserve ~14% headroom above skull crown for cat ears / bangs while keeping facial features centered.
        let top_square_span_z =
            (content_height / (1.0 - Self::TOP_HEADROOM_FRACTION)).clamp(12.5, 20.5);
        let frame_top_z = head_max_z + top_square_span_z * Self::TOP_HEADROOM_FRACTION;
        let top_square_bottom_z = frame_top_z - top_square_span_z;

        let aspect = (width as f32 / height.max(1) as f32).clamp(0.25, 2.0);
        let total_span_z = if aspect < 1.0 {
            top_square_span_z / aspect
        } else {
            top_square_span_z
        };

        let frame_bottom_z = frame_top_z - total_span_z;
        let center_z = frame_top_z - total_span_z * 0.5;

        let fov_rad = std::f32::consts::PI * fov_deg / 180.0;
        // Add +4.5" depth compensation because facial geometry sits in front of the Head1 bone pivot.
        let distance = (total_span_z * 0.5) / (fov_rad * 0.5).tan() + 4.5;

        VguiPortraitCameraFrame {
            target: Vec3::new(target_x, head_pos.y, center_z),
            distance,
            fov_deg,
            head_min_z,
            head_max_z,
            frame_top_z,
            top_square_bottom_z,
            frame_bottom_z,
        }
    }
}

fn find_bind_pose_bone_position(preview_data: &AvatarPreviewData, bone_name: &str) -> Option<Vec3> {
    for b in &preview_data.bones {
        if b.name.eq_ignore_ascii_case(bone_name) {
            return Some(b.world_position);
        }
    }

    if let Some(ref retargeted) = preview_data.retargeted_model {
        for b in &retargeted.proportion_skeleton {
            if b.name.eq_ignore_ascii_case(bone_name) {
                return Some(b.world_position());
            }
        }
    }

    None
}

fn get_weight_for_bone(v: &RetargetedVertex, bone_id: i32) -> f32 {
    let mut sum = 0.0_f32;
    if v.link_count >= 1 && v.bone0 == bone_id {
        sum += v.weight0;
    }
    if v.link_count >= 2 && v.bone1 == bone_id {
        sum += v.weight1;
    }
    if v.link_count >= 3 && v.bone2 == bone_id {
        sum += v.weight2;
    }
    sum
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::embedded::SurvivorCatalog;
    use crate::exporters::{RetargetedMeshPart, RetargetedModel};
    use crate::models::{SmdBone, SurvivorId};
    use crate::source_engine::PreviewBone;

    fn make_base_preview(head_z: f32) -> AvatarPreviewData {
        AvatarPreviewData {
            avatar_name: "Test".to_owned(),
            target_survivor: SurvivorId::Zoey,
            parts: Vec::new(),
            viewmodel_arms_part: None,
            bones: vec![PreviewBone {
                id: 0,
                name: VguiPortraitFraming::HEAD_BONE_NAME.to_owned(),
                parent_id: -1,
                world_position: Vec3::new(0.0, 0.5, head_z),
                is_jiggle_bone: false,
                is_core_valve_bone: true,
            }],
            reference_bones: Vec::new(),
            materials: Vec::new(),
            bounds_min: Vec3::new(-12.0, -8.0, 0.0),
            bounds_max: Vec3::new(12.0, 8.0, head_z + 9.0),
            original_bone_count: 1,
            final_bone_count: 1,
            total_triangles: 0,
            auto_arm_fold_applied_deg: 0.0,
            auto_ground_offset_inches: 0.0,
            auto_height_scale_applied: 1.0,
            use_linear_blend_skinning: false,
            is_compiled_mdl_preview: false,
            compiled_vpk_path: None,
            compiled_mdl_relative_path: None,
            compiled_mdl_bones: None,
            compiled_mdl_archive: None,
            proportion_predelta_map: None,
            retargeted_model: None,
            warnings: Vec::new(),
        }
    }

    #[test]
    fn computes_fallback_frame_when_no_retargeted_vertices() {
        let preview = make_base_preview(58.0);
        let frame = VguiPortraitFraming::compute_bind_pose_frame(
            &preview,
            None,
            512,
            512,
            VguiPortraitFraming::DEFAULT_FOV_DEG,
        );
        assert!((frame.head_min_z - 56.8).abs() < 1e-4);
        assert!((frame.head_max_z - 66.5).abs() < 1e-4);
        assert!(frame.distance > 30.0);
        assert!((frame.frame_bottom_z - frame.top_square_bottom_z).abs() < 1e-4);
    }

    #[test]
    fn uses_head_weighted_quantiles_and_rejects_distant_props() {
        let mut preview = make_base_preview(58.0);
        let mut model = RetargetedModel::new(SurvivorCatalog::get(SurvivorId::Zoey).clone());
        model.proportion_skeleton.push(SmdBone {
            id: 7,
            name: VguiPortraitFraming::HEAD_BONE_NAME.to_owned(),
            parent_id: -1,
            local_position: Vec3::new(0.0, 0.5, 58.0),
            world_matrix: glam::Mat4::from_translation(Vec3::new(0.0, 0.5, 58.0)),
            ..Default::default()
        });

        let mut part = RetargetedMeshPart {
            name: "Face".to_owned(),
            ..Default::default()
        };
        for i in 0..20 {
            let z = 56.0 + (i as f32) * 0.5; // 56.0 .. 65.5
            part.vertices.push(RetargetedVertex {
                position: Vec3::new(0.4, 0.5, z),
                bone0: 7,
                weight0: 1.0,
                link_count: 1,
                ..Default::default()
            });
        }
        // Tall rabbit ear / floating halo outside filter bounds should be ignored.
        part.vertices.push(RetargetedVertex {
            position: Vec3::new(0.0, 0.5, 85.0),
            bone0: 7,
            weight0: 1.0,
            link_count: 1,
            ..Default::default()
        });
        model.mesh_parts.push(part);
        preview.retargeted_model = Some(model);

        let frame = VguiPortraitFraming::compute_bind_pose_frame(
            &preview,
            None,
            256,
            512,
            VguiPortraitFraming::DEFAULT_FOV_DEG,
        );
        assert!((frame.target.x - 0.4).abs() < 1e-3);
        assert!(frame.head_max_z <= 69.5);
        // Tall portrait aspect (0.5) expands total vertical span downward from frame_top_z.
        assert!(frame.frame_bottom_z < frame.top_square_bottom_z);
    }
}
