//! Source Engine & Unity coordinate-space math, Euler/matrix/quaternion conversions,
//! and Dual Quaternion Skinning (DQS).
//!
//! Note on matrix convention:
//! C# `System.Numerics.Matrix4x4` uses row-vector convention (`v' = v * M`, `world = local * parent`).
//! Rust `glam::Mat4` uses column-vector convention (`v' = M * v`, `world = parent * local`).
//! Every `glam::Mat4` produced here is the exact mathematical transpose of its C# `Matrix4x4`
//! counterpart, so transforming any point/vector yields bit-for-bit identical geometric results.

use glam::{Mat4, Quat, Vec3, Vec4};

pub const METERS_TO_INCHES: f32 = 39.370_08;
pub const DEG_TO_RAD: f32 = std::f32::consts::PI / 180.0;
pub const RAD_TO_DEG: f32 = 180.0 / std::f32::consts::PI;

/// Converts a Unity Left-Handed Y-Up position or direction vector (+X right, +Y up, +Z forward)
/// into Right-Handed Y-Up (-X right, +Y up, +Z forward).
#[inline]
pub fn unity_position_to_rh(pos_lh: Vec3) -> Vec3 {
    Vec3::new(-pos_lh.x, pos_lh.y, pos_lh.z)
}

/// Converts a Unity Left-Handed Y-Up quaternion into Right-Handed Y-Up.
#[inline]
pub fn unity_rotation_to_rh(rot_lh: Quat) -> Quat {
    let q = Quat::from_xyzw(rot_lh.x, -rot_lh.y, -rot_lh.z, rot_lh.w);
    if q.length_squared() > 1e-8 {
        q.normalize()
    } else {
        Quat::IDENTITY
    }
}

/// Converts Right-Handed Y-Up Meters (+X left/right, +Y up, +Z forward)
/// into Source Right-Handed Z-Up Inches (+X character-left, -Y character-forward, +Z up).
/// Preserves handedness (det = +1).
#[inline]
pub fn meters_y_up_to_source_inches(p: Vec3, scale_factor: f32, flip_forward_180: bool) -> Vec3 {
    let s = METERS_TO_INCHES * scale_factor;
    let x = if flip_forward_180 { -p.x } else { p.x };
    let z = if flip_forward_180 { -p.z } else { p.z };
    Vec3::new(x * s, -z * s, p.y * s)
}

#[inline]
pub fn direction_y_up_to_source(d: Vec3, flip_forward_180: bool) -> Vec3 {
    let x = if flip_forward_180 { -d.x } else { d.x };
    let z = if flip_forward_180 { -d.z } else { d.z };
    let v = Vec3::new(x, -z, d.y);
    let len_sq = v.length_squared();
    if len_sq > 1e-10 {
        v / len_sq.sqrt()
    } else {
        Vec3::Z
    }
}

/// Composes a Source SMD local transform matrix in `glam::Mat4` column-vector form:
/// `R_col = Rz(rz) * Ry(ry) * Rx(rx)`, with translation in `w_axis` (column 3).
/// Exact transpose of C# `Matrix4x4.CreateRotationX(rx) * CreateRotationY(ry) * CreateRotationZ(rz)`
/// with translation in row 4.
#[inline]
pub fn compose_local_matrix(pos: Vec3, euler_rad: Vec3) -> Mat4 {
    let r = Mat4::from_rotation_z(euler_rad.z)
        * Mat4::from_rotation_y(euler_rad.y)
        * Mat4::from_rotation_x(euler_rad.x);
    Mat4::from_cols(r.x_axis, r.y_axis, r.z_axis, Vec4::new(pos.x, pos.y, pos.z, 1.0))
}

/// Extracts Source SMD XYZ Euler angles `(rx, ry, rz)` in radians from a pure rotation matrix
/// stored in `glam::Mat4` column-vector form: `M = Rz(rz) * Ry(ry) * Rx(rx)`.
pub fn extract_source_euler(m: Mat4) -> Vec3 {
    // Column 0 (x_axis) = [cy*cz,            cy*sz,            -sy  ]
    // Column 1 (y_axis) = [sx*sy*cz - cx*sz, sx*sy*sz + cx*cz, sx*cy]
    // Column 2 (z_axis) = [cx*sy*cz + sx*sz, cx*sy*sz - sx*cz, cx*cy]
    let sy = (-m.x_axis.z).clamp(-1.0, 1.0);
    let ry = sy.asin();
    let cy = ry.cos();

    let (rx, rz) = if cy.abs() > 1e-5 {
        (m.y_axis.z.atan2(m.z_axis.z), m.x_axis.y.atan2(m.x_axis.x))
    } else {
        // Gimbal lock
        ((-m.z_axis.y).atan2(m.y_axis.y), 0.0)
    };

    Vec3::new(rx, ry, rz)
}

/// Extracts the pure orthonormal 3x3 rotation part of a `Mat4` (zeroing translation).
pub fn extract_rotation_matrix(m: Mat4) -> Mat4 {
    let c0 = m.x_axis.truncate();
    let c1 = m.y_axis.truncate();

    let r0 = if c0.length_squared() > 1e-10 {
        c0.normalize()
    } else {
        Vec3::X
    };
    let c1_ortho = c1 - c1.dot(r0) * r0;
    let r1 = if c1_ortho.length_squared() > 1e-10 {
        c1_ortho.normalize()
    } else {
        Vec3::Y
    };
    let r2 = r0.cross(r1);

    Mat4::from_cols(
        r0.extend(0.0),
        r1.extend(0.0),
        r2.extend(0.0),
        Vec4::W,
    )
}

/// Builds a right-handed rotation matrix whose local +Z axis points along `forward_dir`
/// (used to orient `$jigglebone` bones so Source jiggle physics swings cleanly along bone length).
pub fn build_rotation_with_local_z(forward_dir: Vec3, outward_y_hint: Option<Vec3>) -> Mat4 {
    let z = if forward_dir.length_squared() > 1e-8 {
        forward_dir.normalize()
    } else {
        -Vec3::Z
    };

    if let Some(hint) = outward_y_hint {
        let y_proj = hint - hint.dot(z) * z;
        if y_proj.length_squared() > 1e-6 {
            let y_out = y_proj.normalize();
            let x_out = y_out.cross(z);
            if x_out.length_squared() > 1e-6 {
                let x_out = x_out.normalize();
                let y_out = z.cross(x_out);
                return Mat4::from_cols(
                    x_out.extend(0.0),
                    y_out.extend(0.0),
                    z.extend(0.0),
                    Vec4::W,
                );
            }
        }
    }

    let up_ref = if z.dot(Vec3::Y).abs() < 0.95 {
        Vec3::Y
    } else {
        Vec3::X
    };
    let x = up_ref.cross(z).normalize();
    let y = z.cross(x);

    Mat4::from_cols(x.extend(0.0), y.extend(0.0), z.extend(0.0), Vec4::W)
}

/// Builds a right-handed orthonormal rotation matrix from primary +X axis and a secondary +Y hint.
pub fn build_basis_from_x_and_y_hint(x_axis: Vec3, y_hint: Vec3) -> Mat4 {
    let x = if x_axis.length_squared() > 1e-10 {
        x_axis.normalize()
    } else {
        Vec3::X
    };
    let mut y = y_hint - y_hint.dot(x) * x;
    if y.length_squared() <= 1e-8 {
        let fallback = if x.dot(Vec3::Y).abs() < 0.9 {
            Vec3::Y
        } else {
            Vec3::Z
        };
        y = fallback - fallback.dot(x) * x;
    }
    let y = y.normalize();
    let z = x.cross(y);

    Mat4::from_cols(x.extend(0.0), y.extend(0.0), z.extend(0.0), Vec4::W)
}

/// Builds a right-handed orthonormal rotation matrix from primary +X axis and a secondary +Z hint.
pub fn build_basis_from_x_and_z_hint(x_axis: Vec3, z_hint: Vec3) -> Mat4 {
    let x = if x_axis.length_squared() > 1e-10 {
        x_axis.normalize()
    } else {
        Vec3::X
    };
    let mut z = z_hint - z_hint.dot(x) * x;
    if z.length_squared() <= 1e-8 {
        let fallback = if x.dot(Vec3::Z).abs() < 0.9 {
            Vec3::Z
        } else {
            Vec3::Y
        };
        z = fallback - fallback.dot(x) * x;
    }
    let z = z.normalize();
    let y = z.cross(x);

    Mat4::from_cols(x.extend(0.0), y.extend(0.0), z.extend(0.0), Vec4::W)
}

/// Builds the minimum-arc (swing-only) unit quaternion that rotates `from_direction`
/// onto `to_direction` without introducing roll/twist around the bone axis.
/// Safely handles parallel (0 deg) and anti-parallel (180 deg) degenerate cases.
pub fn create_from_to_rotation(from_direction: Vec3, to_direction: Vec3) -> Quat {
    if from_direction.length_squared() <= 1e-10 || to_direction.length_squared() <= 1e-10 {
        return Quat::IDENTITY;
    }

    let from = from_direction.normalize();
    let to = to_direction.normalize();
    let dot = from.dot(to).clamp(-1.0, 1.0);

    if dot >= 1.0 - 1e-6 {
        return Quat::IDENTITY;
    }

    if dot <= -1.0 + 1e-6 {
        let mut ortho = Vec3::X.cross(from);
        if ortho.length_squared() <= 1e-6 {
            ortho = Vec3::Y.cross(from);
        }
        return Quat::from_axis_angle(ortho.normalize(), std::f32::consts::PI);
    }

    let cross = from.cross(to);
    Quat::from_xyzw(cross.x, cross.y, cross.z, 1.0 + dot).normalize()
}

/// Unit Dual Quaternion for volume-preserving Dual Quaternion Skinning (DQS, Kavan et al.).
/// Prevents candy-wrapper wrist/elbow collapse under large bone roll rotations (~90 deg).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct DualQuaternion {
    pub real: Quat,
    pub dual: Quat,
}

impl DualQuaternion {
    pub const IDENTITY: Self = Self {
        real: Quat::IDENTITY,
        dual: Quat::from_xyzw(0.0, 0.0, 0.0, 0.0),
    };

    #[inline]
    pub const fn new(real: Quat, dual: Quat) -> Self {
        Self { real, dual }
    }

    pub fn from_rotation_translation(rotation: Quat, translation: Vec3) -> Self {
        let qr = if rotation.length_squared() > 1e-12 {
            rotation.normalize()
        } else {
            Quat::IDENTITY
        };
        let tq = Quat::from_xyzw(translation.x, translation.y, translation.z, 0.0);
        let qd = (tq * qr) * 0.5;
        Self { real: qr, dual: qd }
    }

    pub fn from_rigid_matrix(rigid_transform: Mat4) -> Self {
        let rot_mat = extract_rotation_matrix(rigid_transform);
        let qr = Quat::from_mat4(&rot_mat);
        let translation = rigid_transform.w_axis.truncate();
        Self::from_rotation_translation(qr, translation)
    }

    pub fn normalized(self) -> Self {
        let len = self.real.length();
        if len <= 1e-8 {
            return Self::IDENTITY;
        }
        let inv_len = 1.0 / len;
        let qr = self.real * inv_len;
        let mut qd = self.dual * inv_len;
        // Enforce orthogonality dot(qr, qd) == 0 for a strict unit dual quaternion
        let dot = qr.dot(qd);
        qd = Quat::from_xyzw(
            qd.x - qr.x * dot,
            qd.y - qr.y * dot,
            qd.z - qr.z * dot,
            qd.w - qr.w * dot,
        );
        Self { real: qr, dual: qd }
    }

    #[inline]
    pub fn extract_translation(self) -> Vec3 {
        let tq = (self.dual * self.real.conjugate()) * 2.0;
        Vec3::new(tq.x, tq.y, tq.z)
    }

    #[inline]
    pub fn transform_point(self, p: Vec3) -> Vec3 {
        self.real * p + self.extract_translation()
    }

    #[inline]
    pub fn transform_normal(self, n: Vec3) -> Vec3 {
        let r = self.real * n;
        if r.length_squared() > 1e-10 {
            r.normalize()
        } else {
            n
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn assert_vec3_near(a: Vec3, b: Vec3, eps: f32) {
        assert!(
            (a - b).length() <= eps,
            "expected {:?} near {:?} (diff = {})",
            a,
            b,
            (a - b).length()
        );
    }

    #[test]
    fn euler_compose_and_extract_round_trip() {
        let cases = [
            Vec3::new(0.0, 0.0, 0.0),
            Vec3::new(0.45, -0.32, 1.15),
            Vec3::new(-1.2, 0.75, -0.88),
            Vec3::new(2.1, -0.5, 1.9),
            // Gimbal lock near +90 deg pitch
            Vec3::new(0.6, std::f32::consts::FRAC_PI_2, 0.0),
        ];

        for euler in cases {
            let pos = Vec3::new(1.5, -2.25, 34.0);
            let m = compose_local_matrix(pos, euler);
            let extracted = extract_source_euler(m);
            let m2 = compose_local_matrix(pos, extracted);

            // Verify transformed probe vectors are identical
            for probe in [Vec3::X, Vec3::Y, Vec3::Z, Vec3::new(1.0, 2.0, 3.0)] {
                assert_vec3_near(m.transform_point3(probe), m2.transform_point3(probe), 1e-4);
            }
        }
    }

    #[test]
    fn hierarchy_composition_matches_csharp_row_vector_transpose() {
        // Parent and child in Source SMD convention
        let parent = compose_local_matrix(Vec3::new(1.0, 2.0, 30.0), Vec3::new(0.2, 0.3, 0.4));
        let local = compose_local_matrix(Vec3::new(5.0, -1.0, 2.5), Vec3::new(-0.5, 0.1, 0.7));
        let world = parent * local;

        let p_local = Vec3::new(0.5, -0.75, 1.25);
        let p_world_combined = world.transform_point3(p_local);
        let p_world_chained = parent.transform_point3(local.transform_point3(p_local));
        assert_vec3_near(p_world_combined, p_world_chained, 1e-5);
    }

    #[test]
    fn unity_to_rh_and_source_inches_preserve_handedness() {
        let p_unity = Vec3::new(0.25, 1.65, 0.10);
        let p_rh = unity_position_to_rh(p_unity);
        assert_vec3_near(p_rh, Vec3::new(-0.25, 1.65, 0.10), 1e-6);

        let p_src = meters_y_up_to_source_inches(p_rh, 1.0, false);
        assert_vec3_near(
            p_src,
            Vec3::new(-0.25 * METERS_TO_INCHES, -0.10 * METERS_TO_INCHES, 1.65 * METERS_TO_INCHES),
            1e-4,
        );

        let ex = direction_y_up_to_source(Vec3::X, false);
        let ey = direction_y_up_to_source(Vec3::Y, false);
        let ez = direction_y_up_to_source(Vec3::Z, false);
        assert!((ex.cross(ey).dot(ez) - 1.0).abs() < 1e-5);
    }

    #[test]
    fn basis_builders_produce_orthonormal_right_handed_frames() {
        let m_z = build_rotation_with_local_z(Vec3::new(0.3, -0.9, 0.2), Some(Vec3::new(0.0, 0.0, 1.0)));
        assert!((m_z.determinant() - 1.0).abs() < 1e-5);
        assert_vec3_near(m_z.z_axis.truncate(), Vec3::new(0.3, -0.9, 0.2).normalize(), 1e-5);

        let m_xy = build_basis_from_x_and_y_hint(Vec3::new(1.0, 1.0, 0.0), Vec3::Y);
        assert!((m_xy.determinant() - 1.0).abs() < 1e-5);

        let m_xz = build_basis_from_x_and_z_hint(Vec3::new(0.0, 1.0, 1.0), Vec3::Z);
        assert!((m_xz.determinant() - 1.0).abs() < 1e-5);
    }

    #[test]
    fn from_to_rotation_handles_normal_parallel_and_antiparallel() {
        let q1 = create_from_to_rotation(Vec3::X, Vec3::Y);
        assert_vec3_near(q1 * Vec3::X, Vec3::Y, 1e-5);

        let q2 = create_from_to_rotation(Vec3::Z, Vec3::Z);
        assert_vec3_near(q2 * Vec3::Z, Vec3::Z, 1e-5);

        let q3 = create_from_to_rotation(Vec3::X, -Vec3::X);
        assert_vec3_near(q3 * Vec3::X, -Vec3::X, 1e-5);
    }

    #[test]
    fn dual_quaternion_matches_rigid_matrix_transform() {
        let m = compose_local_matrix(Vec3::new(3.5, -4.2, 18.7), Vec3::new(0.6, -0.4, 1.1));
        let dq = DualQuaternion::from_rigid_matrix(m).normalized();
        let p = Vec3::new(1.2, -0.8, 2.3);
        let n = Vec3::new(0.3, 0.6, -0.7).normalize();

        assert_vec3_near(dq.transform_point(p), m.transform_point3(p), 1e-4);
        assert_vec3_near(dq.transform_normal(n), m.transform_vector3(n).normalize(), 1e-4);
    }
}
