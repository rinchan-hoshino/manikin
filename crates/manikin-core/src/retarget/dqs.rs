//! Dual-Quaternion Skinning (DQS) rest-pose baking and rigid-delta math.
//!
//! Eliminates candy-wrapper volume collapse at wrists, elbows, and shoulders when baking
//! T-pose / A-pose VRChat avatars into ValveBiped's L4D2 reference pose.
//!
//! All matrices follow `glam::Mat4` column-vector convention (`v' = M * v`), which is the exact
//! mathematical transpose of C# `System.Numerics.Matrix4x4` row-vector convention (`v' = v * M`).

use std::collections::HashMap;

use glam::{Mat4, Quat, Vec3};

use crate::exporters::RetargetedVertex;
use crate::math::{extract_rotation_matrix, DualQuaternion};
use crate::models::BoneWeight4;
use crate::retarget::bones::create_top3_normalized_vertex;

/// Blends up to N bone dual quaternions with shortest-path hemisphere consistency anchored to
/// the dominant weight bone.
///
/// Returns `(blended_dq, has_weights)`. When no positive weights reference valid bones in
/// `bone_dqs`, returns `(DualQuaternion::IDENTITY, false)`.
pub fn blend_dual_quaternions(
    weight_pairs: &[(i32, f32)],
    bone_dqs: &[DualQuaternion],
) -> (DualQuaternion, bool) {
    let mut dominant_idx: Option<usize> = None;
    let mut max_w: f32 = 0.0;

    for &(bone, w) in weight_pairs {
        if w > max_w && bone >= 0 {
            let idx = bone as usize;
            if idx < bone_dqs.len() {
                max_w = w;
                dominant_idx = Some(idx);
            }
        }
    }

    let Some(dom) = dominant_idx else {
        return (DualQuaternion::IDENTITY, false);
    };
    if max_w <= 1e-6 {
        return (DualQuaternion::IDENTITY, false);
    }

    let ref_real = bone_dqs[dom].real;
    let mut sum_real = Quat::from_xyzw(0.0, 0.0, 0.0, 0.0);
    let mut sum_dual = Quat::from_xyzw(0.0, 0.0, 0.0, 0.0);
    let mut w_sum = 0.0f32;

    for &(bone, w) in weight_pairs {
        if w <= 1e-6 || bone < 0 {
            continue;
        }
        let idx = bone as usize;
        if idx >= bone_dqs.len() {
            continue;
        }

        let dq = bone_dqs[idx];
        let sign = if ref_real.dot(dq.real) < 0.0 {
            -1.0
        } else {
            1.0
        };
        let ws = w * sign;
        sum_real = Quat::from_xyzw(
            sum_real.x + dq.real.x * ws,
            sum_real.y + dq.real.y * ws,
            sum_real.z + dq.real.z * ws,
            sum_real.w + dq.real.w * ws,
        );
        sum_dual = Quat::from_xyzw(
            sum_dual.x + dq.dual.x * ws,
            sum_dual.y + dq.dual.y * ws,
            sum_dual.z + dq.dual.z * ws,
            sum_dual.w + dq.dual.w * ws,
        );
        w_sum += w;
    }

    if w_sum <= 1e-6 {
        return (DualQuaternion::IDENTITY, false);
    }

    (DualQuaternion::new(sum_real, sum_dual).normalized(), true)
}

/// Computes the world-space rigid delta matrix `M` in column-vector form that maps an oriented
/// bone frame `(orig_rot, orig_pos)` onto `(target_rot, target_pos)`:
/// - `R_delta = target_rot * orig_rot^T`
/// - `t_delta = target_pos - R_delta * orig_pos`
#[inline]
pub fn compute_rigid_delta(
    orig_rot: Mat4,
    orig_pos: Vec3,
    target_rot: Mat4,
    target_pos: Vec3,
) -> Mat4 {
    let r_delta = target_rot * orig_rot.transpose();
    compute_rigid_delta_from_rotation(r_delta, orig_pos, target_pos)
}

/// Computes the world-space rigid delta matrix `M` from an already-composed pure rotation matrix
/// `r_delta` so that `M * orig_pos == target_pos`.
#[inline]
pub fn compute_rigid_delta_from_rotation(r_delta: Mat4, orig_pos: Vec3, target_pos: Vec3) -> Mat4 {
    let r = extract_rotation_matrix(r_delta);
    let rotated_orig = r.transform_vector3(orig_pos);
    let t = target_pos - rotated_orig;
    Mat4::from_cols(r.x_axis, r.y_axis, r.z_axis, t.extend(1.0))
}

/// Returns `true` when `m` is within `1e-4` of `Mat4::IDENTITY` in rotation and translation.
#[inline]
pub fn is_near_identity_matrix(m: Mat4) -> bool {
    (m.x_axis.x - 1.0).abs() < 1e-4
        && (m.y_axis.y - 1.0).abs() < 1e-4
        && (m.z_axis.z - 1.0).abs() < 1e-4
        && m.x_axis.y.abs() < 1e-4
        && m.x_axis.z.abs() < 1e-4
        && m.y_axis.x.abs() < 1e-4
        && m.y_axis.z.abs() < 1e-4
        && m.z_axis.x.abs() < 1e-4
        && m.z_axis.y.abs() < 1e-4
        && m.w_axis.x.abs() < 1e-4
        && m.w_axis.y.abs() < 1e-4
        && m.w_axis.z.abs() < 1e-4
}

/// Masks a unit rotation quaternion in Source Z-up axis space so only enabled rotational axes
/// (`affects_x`, `affects_y`, `affects_z`) contribute to the axis-angle rotation vector.
pub fn mask_constraint_rotation_axes(
    mut q: Quat,
    affects_x: bool,
    affects_y: bool,
    affects_z: bool,
) -> Quat {
    if q.w < 0.0 {
        q = -q;
    }
    let imag = Vec3::new(q.x, q.y, q.z);
    let sin_half = imag.length();
    if sin_half < 1e-6 {
        return Quat::IDENTITY;
    }

    let angle = 2.0 * sin_half.atan2(q.w.clamp(-1.0, 1.0));
    let rot_vec = (imag / sin_half) * angle;

    let masked = Vec3::new(
        if affects_x { rot_vec.x } else { 0.0 },
        if affects_y { rot_vec.y } else { 0.0 },
        if affects_z { rot_vec.z } else { 0.0 },
    );
    let masked_angle = masked.length();
    if masked_angle < 1e-6 {
        return Quat::IDENTITY;
    }
    Quat::from_axis_angle(masked / masked_angle, masked_angle)
}

/// Bakes pose retargeting deltas into vertex positions and normals in place using Dual Quaternion
/// Skinning (DQS).
pub fn apply_dqs_to_mesh(
    positions: &mut [Vec3],
    normals: &mut [Vec3],
    weights: &[BoneWeight4],
    bone_dqs: &[DualQuaternion],
) {
    let count = positions.len().min(normals.len()).min(weights.len());
    for i in 0..count {
        let pairs = weights[i].pairs();
        let (blended_dq, has_weights) = blend_dual_quaternions(&pairs, bone_dqs);
        if has_weights {
            positions[i] = blended_dq.transform_point(positions[i]);
            normals[i] = blended_dq.transform_normal(normals[i]);
        }
    }
}

/// Viewmodel bone DQS transform combining per-bone pre-scale with a rigid dual quaternion.
#[derive(Debug, Clone, Copy)]
pub struct VmBoneDqsTransform {
    pub pre_scale_pos_matrix: Mat4,
    pub pre_scale_nrm_matrix: Mat4,
    pub rigid_dq: DualQuaternion,
}

impl Default for VmBoneDqsTransform {
    fn default() -> Self {
        Self {
            pre_scale_pos_matrix: Mat4::IDENTITY,
            pre_scale_nrm_matrix: Mat4::IDENTITY,
            rigid_dq: DualQuaternion::IDENTITY,
        }
    }
}

/// Viewmodel forearm twist specification for first-person arm remapping.
#[derive(Debug, Clone, Copy, Default)]
pub struct VmForearmTwistSpec {
    pub valid: bool,
    pub forearm_id: i32,
    pub forearm_driven_id: i32,
    pub driven_ulna_id: i32,
    pub inv_forearm_world: Mat4,
    pub forearm_len: f32,
    pub t1: f32,
    pub t2: f32,
}

/// Remaps a 3rd-person `RetargetedVertex` into the 1st-person viewmodel arm skeleton via DQS
/// blending with per-bone pre-scaling and strict Top-3 weight normalization.
pub fn remap_vertex_to_viewmodel_dqs(
    v: &RetargetedVertex,
    world_to_vm_bone: &HashMap<i32, i32>,
    world_to_vm_dqs: &HashMap<i32, VmBoneDqsTransform>,
    _left_forearm: &VmForearmTwistSpec,
    _right_forearm: &VmForearmTwistSpec,
) -> RetargetedVertex {
    let mut accum: HashMap<i32, f32> = HashMap::with_capacity(6);
    let mut valid_links = [(0i32, 0.0f32); 3];
    let mut valid_count = 0usize;
    let mut w_sum = 0.0f32;

    let link_count = v.link_count.clamp(1, 3);
    for k in 0..link_count {
        let (b, w) = match k {
            0 => (v.bone0, v.weight0),
            1 => (v.bone1, v.weight1),
            _ => (v.bone2, v.weight2),
        };
        if w <= 1e-6 {
            continue;
        }
        let Some(&vb) = world_to_vm_bone.get(&b) else {
            continue;
        };
        if !world_to_vm_dqs.contains_key(&b) {
            continue;
        }
        *accum.entry(vb).or_insert(0.0) += w;
        valid_links[valid_count] = (b, w);
        valid_count += 1;
        w_sum += w;
    }

    let (pos, nrm) = if valid_count > 0 && w_sum > 1e-6 {
        let inv_w = 1.0 / w_sum;
        let mut scaled_pos = Vec3::ZERO;
        let mut scaled_nrm = Vec3::ZERO;
        let mut sum_real = Quat::from_xyzw(0.0, 0.0, 0.0, 0.0);
        let mut sum_dual = Quat::from_xyzw(0.0, 0.0, 0.0, 0.0);
        let mut ref_real = Quat::IDENTITY;
        let mut has_ref = false;

        for &(bone_id, weight) in &valid_links[..valid_count] {
            let wn = weight * inv_w;
            let dqs_t = world_to_vm_dqs[&bone_id];
            scaled_pos += dqs_t.pre_scale_pos_matrix.transform_point3(v.position) * wn;
            scaled_nrm += dqs_t.pre_scale_nrm_matrix.transform_vector3(v.normal) * wn;

            let mut qr = dqs_t.rigid_dq.real;
            let mut qd = dqs_t.rigid_dq.dual;
            if !has_ref {
                ref_real = qr;
                has_ref = true;
            } else if qr.dot(ref_real) < 0.0 {
                qr = -qr;
                qd = -qd;
            }

            sum_real = Quat::from_xyzw(
                sum_real.x + qr.x * wn,
                sum_real.y + qr.y * wn,
                sum_real.z + qr.z * wn,
                sum_real.w + qr.w * wn,
            );
            sum_dual = Quat::from_xyzw(
                sum_dual.x + qd.x * wn,
                sum_dual.y + qd.y * wn,
                sum_dual.z + qd.z * wn,
                sum_dual.w + qd.w * wn,
            );
        }

        let blended_dq = DualQuaternion::new(sum_real, sum_dual).normalized();
        let pos = blended_dq.transform_point(scaled_pos);
        let base_nrm = if scaled_nrm.length_squared() > 1e-8 {
            scaled_nrm.normalize()
        } else {
            Vec3::Z
        };
        let nrm = blended_dq.transform_normal(base_nrm);
        (pos, nrm)
    } else {
        (v.position, v.normal)
    };

    let fallback = accum.keys().copied().min().unwrap_or(0);
    create_top3_normalized_vertex(pos, nrm, v.uv, &accum, fallback)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::math::{build_basis_from_x_and_z_hint, DEG_TO_RAD};

    fn assert_vec3_near(a: Vec3, b: Vec3, eps: f32) {
        assert!(
            (a - b).length() <= eps,
            "expected {a:?} near {b:?} (diff={})",
            (a - b).length()
        );
    }

    #[test]
    fn rigid_delta_maps_origin_frame_exactly_to_target_frame() {
        let orig_rot = build_basis_from_x_and_z_hint(Vec3::X, Vec3::Z);
        let orig_pos = Vec3::new(10.0, 2.0, 48.0);

        let target_rot = build_basis_from_x_and_z_hint(
            Vec3::new(0.5, -0.3, -0.8).normalize(),
            Vec3::new(0.1, 0.9, -0.2).normalize(),
        );
        let target_pos = Vec3::new(12.0, -4.0, 40.0);

        let delta = compute_rigid_delta(orig_rot, orig_pos, target_rot, target_pos);
        assert_vec3_near(delta.transform_point3(orig_pos), target_pos, 1e-4);

        let mapped_x = delta.transform_vector3(orig_rot.x_axis.truncate());
        let mapped_y = delta.transform_vector3(orig_rot.y_axis.truncate());
        let mapped_z = delta.transform_vector3(orig_rot.z_axis.truncate());
        assert_vec3_near(mapped_x, target_rot.x_axis.truncate(), 1e-4);
        assert_vec3_near(mapped_y, target_rot.y_axis.truncate(), 1e-4);
        assert_vec3_near(mapped_z, target_rot.z_axis.truncate(), 1e-4);

        // DualQuaternion built from the same rigid matrix must agree identically
        let dq = DualQuaternion::from_rigid_matrix(delta);
        assert_vec3_near(dq.transform_point(orig_pos + Vec3::new(1.0, 2.0, -3.0)), delta.transform_point3(orig_pos + Vec3::new(1.0, 2.0, -3.0)), 1e-4);
    }

    #[test]
    fn dqs_prevents_candy_wrapper_volume_collapse_under_twist() {
        // Forearm stays fixed along +X, hand twists 160 deg around +X at wrist pivot (10, 0, 0).
        // A ring of vertices at the midpoint (50/50 weights) with radius R=2.0 around the X axis:
        // Linear Blend Skinning collapses radius to R*cos(80 deg) = 0.347 (83% collapse!).
        // DQS must preserve radius = 2.0 (100% volume preservation)!
        let twist_rad = 160.0 * DEG_TO_RAD;
        let m_forearm = Mat4::IDENTITY;
        let m_hand = Mat4::from_rotation_x(twist_rad);

        let bone_dqs = [
            DualQuaternion::from_rigid_matrix(m_forearm),
            DualQuaternion::from_rigid_matrix(m_hand),
        ];

        let radius = 2.0f32;
        let p = Vec3::new(10.0, radius, 0.0);
        let n = Vec3::Y;

        // Compare LBS vs DQS at 50/50 weight
        let lbs_p = m_forearm.transform_point3(p) * 0.5 + m_hand.transform_point3(p) * 0.5;
        let lbs_radius = (lbs_p.y.hypot(lbs_p.z)).abs();
        assert!(lbs_radius < 0.4, "LBS should suffer severe collapse: {lbs_radius}");

        let (dq, has_w) = blend_dual_quaternions(&[(0, 0.5), (1, 0.5)], &bone_dqs);
        assert!(has_w);
        let dqs_p = dq.transform_point(p);
        let dqs_radius = dqs_p.y.hypot(dqs_p.z);
        assert!(
            (dqs_radius - radius).abs() < 1e-4,
            "DQS must preserve cylindrical wrist radius (expected {radius}, got {dqs_radius})"
        );
        // Angle should be exactly half-twist (80 deg)
        let angle_deg = dqs_p.z.atan2(dqs_p.y).to_degrees();
        assert!((angle_deg - 80.0).abs() < 1e-2, "expected 80 deg, got {angle_deg}");

        let dqs_n = dq.transform_normal(n);
        assert!((dqs_n.length() - 1.0).abs() < 1e-5);
    }

    #[test]
    fn dqs_hemisphere_sign_flip_takes_shortest_arc() {
        // Negating q2 (-q2 represents the exact same rotation as q2) must yield the exact same blend!
        let dq0 = DualQuaternion::from_rotation_translation(Quat::IDENTITY, Vec3::ZERO);
        let q1 = Quat::from_rotation_z(60.0 * DEG_TO_RAD);
        let dq1_pos = DualQuaternion::from_rotation_translation(q1, Vec3::new(2.0, 0.0, 0.0));
        let dq1_neg = DualQuaternion::new(-dq1_pos.real, -dq1_pos.dual);

        let (b_pos, ok1) = blend_dual_quaternions(&[(0, 0.6), (1, 0.4)], &[dq0, dq1_pos]);
        let (b_neg, ok2) = blend_dual_quaternions(&[(0, 0.6), (1, 0.4)], &[dq0, dq1_neg]);
        assert!(ok1 && ok2);

        let probe = Vec3::new(3.0, -1.5, 4.0);
        assert_vec3_near(b_pos.transform_point(probe), b_neg.transform_point(probe), 1e-4);
    }

    #[test]
    fn mask_constraint_rotation_axes_isolates_selected_axes() {
        let q = Quat::from_axis_angle(Vec3::new(1.0, 1.0, 1.0).normalize(), 60.0 * DEG_TO_RAD);
        let only_z = mask_constraint_rotation_axes(q, false, false, true);
        let (axis, angle) = only_z.to_axis_angle();
        assert!(axis.x.abs() < 1e-5 && axis.y.abs() < 1e-5 && axis.z.abs() > 0.999);
        assert!(angle > 0.1);

        let none = mask_constraint_rotation_axes(q, false, false, false);
        assert!(none.abs_diff_eq(Quat::IDENTITY, 1e-5));
    }
}
