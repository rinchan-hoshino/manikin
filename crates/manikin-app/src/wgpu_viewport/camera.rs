//! Cross-platform 3D viewport camera math for Manikin (Source Engine Z-up inches).
//!
//! Supports:
//! - 3rd-person orbit / pan / dolly camera (avatar faces `-Y`, `+Z` up, `yaw = 0` places the
//!   camera on the `-Y` axis looking toward `+Y`, matching `Viewport3DRenderer.cs` 1:1).
//! - Auto-framing helpers for full-body, head close-up, 3/4 view, back view, and VGUI portrait
//!   photography presets (`VguiPortraitFraming`).
//! - Authentic Left 4 Dead 2 1st-person viewmodel weapon-hold camera (`51°` vertical FOV via
//!   `ViewmodelCameraSpec::DEFAULT_L4D2`).
//! - Right-handed Direct3D `[0, 1]` depth view-projection matrices and HLSL row-vector matrix
//!   packing (`mul(float4(pos, 1.0), WorldViewProj)`).

use std::collections::HashMap;
use std::f32::consts::PI;

use glam::{Mat4, Vec3};
use manikin_core::compiler::VguiPortraitFraming;
use manikin_core::models::{PartExportMode, PortraitCameraFramingPreset};
use manikin_core::source_engine::{AvatarPreviewData, ViewmodelCameraSpec};
use serde::{Deserialize, Serialize};

/// Default vertical FOV (degrees) for the 3rd-person studio orbit viewport.
pub const DEFAULT_3P_FOV_DEG: f32 = 38.0;

/// Authentic Left 4 Dead 2 survivor 1st-person viewmodel vertical FOV (`cl_viewmodelfovsurvivor`).
pub const L4D2_1P_VIEWMODEL_FOV_DEG: f32 = 51.0;

/// Minimum and maximum pitch clamp (radians) for interactive orbit dragging.
pub const ORBIT_PITCH_MIN_RAD: f32 = -1.25;
pub const ORBIT_PITCH_MAX_RAD: f32 = 1.25;
pub const ORBIT_RENDER_PITCH_LIMIT_RAD: f32 = 1.35;

/// Minimum and maximum orbit camera distance (Source inches).
pub const ORBIT_DISTANCE_MIN: f32 = 14.0;
pub const ORBIT_DISTANCE_MAX: f32 = 260.0;

/// Viewport camera preset modes matching `WorkbenchState.cs`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
pub enum CameraPreset {
    #[default]
    FullBody,
    HeadCloseup,
    ThreeQuarter,
    Back,
    FirstPersonArms,
}

/// Interactive 3rd-person orbit camera in Source Engine Z-up inches.
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct OrbitCamera {
    pub target: Vec3,
    pub yaw: f32,
    pub pitch: f32,
    pub distance: f32,
    pub fov_deg: f32,
    pub near_plane: f32,
    pub far_plane: f32,
}

impl Default for OrbitCamera {
    fn default() -> Self {
        Self {
            target: Vec3::new(0.0, 0.0, 36.0),
            yaw: 0.24,
            pitch: 0.08,
            distance: 112.0,
            fov_deg: DEFAULT_3P_FOV_DEG,
            near_plane: 0.5,
            far_plane: 1200.0,
        }
    }
}

/// Evaluated camera position and Direct3D right-handed `[0, 1]` matrices.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct CameraMatrices {
    pub eye: Vec3,
    pub target: Vec3,
    pub up: Vec3,
    pub view: Mat4,
    pub proj: Mat4,
    pub view_proj: Mat4,
    pub fov_deg: f32,
    pub near_plane: f32,
    pub far_plane: f32,
}

impl CameraMatrices {
    /// Returns `view_proj` packed in column-major order for WGSL `mat4x4<f32>` uniforms
    /// (`u.world_view_proj * vec4<f32>(pos, 1.0)`).
    #[inline]
    pub fn wgpu_view_proj(&self) -> [[f32; 4]; 4] {
        self.view_proj.to_cols_array_2d()
    }

    /// Returns `view_proj` packed for row-vector matrix multiplication (`mul(vec4(pos, 1.0), M)`).
    #[inline]
    pub fn hlsl_view_proj(&self) -> [[f32; 4]; 4] {
        mat4_to_hlsl_row_mul(self.view_proj)
    }
}

/// Packs a `glam::Mat4` (column-vector convention) into 16 floats laid out for an HLSL default
/// column-major `float4x4` multiplied on the right (`mul(float4(v, 1.0), M)`).
///
/// Proof:
/// - In `glam`, `clip = M * v` computes `clip_i = sum_j M[col=j][row=i] * v_j`.
/// - In HLSL with default column-major packing, `mul(v, H)` computes `dot(v, H_col_i)`, so
///   `H_col_i` must hold row `i` of `M` — which is column `i` of `M.transpose()`.
#[inline]
pub fn mat4_to_hlsl_row_mul(m: Mat4) -> [[f32; 4]; 4] {
    m.transpose().to_cols_array_2d()
}

/// Computes the 3P orbit camera eye position in Source Engine Z-up inches.
///
/// Avatar faces `-Y`, so `yaw = 0` places the camera at `(0, -distance, 0)` looking toward `+Y`.
#[inline]
pub fn compute_orbit_camera_position(target: Vec3, yaw: f32, pitch: f32, distance: f32) -> Vec3 {
    let clamped_pitch = pitch.clamp(-ORBIT_RENDER_PITCH_LIMIT_RAD, ORBIT_RENDER_PITCH_LIMIT_RAD);
    let cos_p = clamped_pitch.cos();
    let sin_p = clamped_pitch.sin();
    let offset = Vec3::new(
        yaw.sin() * cos_p * distance,
        -yaw.cos() * cos_p * distance,
        sin_p * distance,
    );
    target + offset
}

impl OrbitCamera {
    /// Computes the world-space camera eye position in Source inches.
    #[inline]
    pub fn eye_position(&self) -> Vec3 {
        compute_orbit_camera_position(self.target, self.yaw, self.pitch, self.distance)
    }

    /// Applies mouse-drag orbit rotation (`dx`, `dy` in logical pixels), matching
    /// `D3D11ViewportHost.cs` sensitivity (`0.0085` rad/px yaw, `0.0075` rad/px pitch).
    pub fn orbit_drag(&mut self, dx: f32, dy: f32) {
        self.yaw -= dx * 0.0085;
        self.pitch = (self.pitch + dy * 0.0075).clamp(ORBIT_PITCH_MIN_RAD, ORBIT_PITCH_MAX_RAD);
    }

    /// Applies mouse-drag screen-plane panning (`dx`, `dy` in logical pixels), matching
    /// `D3D11ViewportHost.cs`.
    pub fn pan_drag(&mut self, dx: f32, dy: f32) {
        let pan_scale = self.distance * 0.0014;
        let right = Vec3::new(self.yaw.cos(), self.yaw.sin(), 0.0);
        self.target -= right * (dx * pan_scale);
        self.target += Vec3::new(0.0, 0.0, dy * pan_scale);
    }

    /// Applies mouse-wheel dolly zoom (`wheel_steps > 0` zooms in by `0.90x`, `< 0` zooms out by
    /// `1.11x`), matching `D3D11ViewportHost.cs`.
    pub fn zoom_wheel(&mut self, wheel_steps: f32) {
        if wheel_steps.abs() < 1e-6 || !wheel_steps.is_finite() {
            return;
        }
        let factor = if wheel_steps > 0.0 {
            0.90_f32.powf(wheel_steps)
        } else {
            1.11_f32.powf(-wheel_steps)
        };
        self.distance = (self.distance * factor).clamp(ORBIT_DISTANCE_MIN, ORBIT_DISTANCE_MAX);
    }

    /// Auto-frames the camera onto the full avatar bounding box (Source Z-up inches).
    pub fn frame_full_body(&mut self, bounds_min: Vec3, bounds_max: Vec3) {
        let center = (bounds_min + bounds_max) * 0.5;
        let extent = (bounds_max - bounds_min).max(Vec3::splat(1.0));
        let height = extent.z.clamp(24.0, 120.0);
        let half_fov = (self.fov_deg * 0.5).to_radians();
        let fit_dist = (height * 0.58) / half_fov.tan().max(0.1);
        self.target = Vec3::new(center.x, center.y, (bounds_min.z + bounds_max.z) * 0.52);
        self.yaw = 0.24;
        self.pitch = 0.08;
        self.distance = fit_dist.clamp(48.0, 220.0);
    }

    /// Auto-frames the camera closely onto `ValveBiped.Bip01_Head1` (or fallback head height).
    pub fn frame_head(&mut self, preview: &AvatarPreviewData) {
        let frame = VguiPortraitFraming::compute_bind_pose_frame(
            preview,
            None,
            512,
            512,
            VguiPortraitFraming::DEFAULT_FOV_DEG,
        );
        self.target = frame.target + Vec3::new(0.0, 0.0, 0.8);
        self.yaw = 0.14;
        self.pitch = 0.04;
        self.distance = (frame.distance * 0.72).clamp(18.0, 72.0);
    }

    /// Applies one of the canonical viewport camera presets.
    pub fn apply_preset(&mut self, preset: CameraPreset, preview: Option<&AvatarPreviewData>) {
        let (bmin, bmax) = preview
            .map(|p| (p.bounds_min, p.bounds_max))
            .unwrap_or((Vec3::new(-13.0, -13.0, 0.0), Vec3::new(13.0, 13.0, 72.0)));

        match preset {
            CameraPreset::FullBody => {
                self.frame_full_body(bmin, bmax);
            }
            CameraPreset::HeadCloseup => {
                if let Some(p) = preview {
                    self.frame_head(p);
                } else {
                    self.target = Vec3::new(0.0, 0.0, 62.0);
                    self.yaw = 0.14;
                    self.pitch = 0.04;
                    self.distance = 32.0;
                }
            }
            CameraPreset::ThreeQuarter => {
                self.frame_full_body(bmin, bmax);
                self.yaw = 0.62;
                self.pitch = 0.12;
            }
            CameraPreset::Back => {
                self.frame_full_body(bmin, bmax);
                self.yaw = PI;
                self.pitch = 0.08;
            }
            CameraPreset::FirstPersonArms => {
                // Free-orbit inspection view around 1P arms origin when game-1P lock is toggled off.
                self.target = Vec3::new(14.0, 0.0, -5.0);
                self.yaw = 0.55;
                self.pitch = 0.18;
                self.distance = 34.0;
            }
        }
    }

    /// Builds right-handed Direct3D `[0, 1]` view/projection matrices for `aspect = width / height`.
    pub fn build_matrices(&self, aspect: f32) -> CameraMatrices {
        let safe_aspect = if aspect.is_finite() && aspect > 0.01 {
            aspect
        } else {
            1.0
        };
        let eye = self.eye_position();
        let view = Mat4::look_at_rh(eye, self.target, Vec3::Z);
        let proj = Mat4::perspective_rh(
            self.fov_deg.to_radians(),
            safe_aspect,
            self.near_plane,
            self.far_plane,
        );
        CameraMatrices {
            eye,
            target: self.target,
            up: Vec3::Z,
            view,
            proj,
            view_proj: proj * view,
            fov_deg: self.fov_deg,
            near_plane: self.near_plane,
            far_plane: self.far_plane,
        }
    }
}

/// Builds the authentic L4D2 1st-person viewmodel camera matrices (`cl_viewmodelfovsurvivor 51`
/// converted via Source Engine's Hor+ 4:3 horizontal-to-vertical FOV formula by default,
/// eye at Source origin looking along `+X` forward, `+Z` up).
pub fn build_first_person_viewmodel_camera(
    spec: Option<ViewmodelCameraSpec>,
    aspect: f32,
) -> CameraMatrices {
    let cam_spec = spec.unwrap_or(ViewmodelCameraSpec::DEFAULT_L4D2);
    let safe_aspect = if aspect.is_finite() && aspect > 0.01 {
        aspect
    } else {
        16.0 / 9.0
    };
    let (eye, target, up) = cam_spec.to_source_camera_basis();
    let view = Mat4::look_at_rh(eye, target, up);
    let proj = Mat4::perspective_rh(
        cam_spec.effective_vertical_fov_degrees().to_radians(),
        safe_aspect,
        cam_spec.near_plane,
        cam_spec.far_plane,
    );
    CameraMatrices {
        eye,
        target,
        up,
        view,
        proj,
        view_proj: proj * view,
        fov_deg: cam_spec.vertical_fov_degrees,
        near_plane: cam_spec.near_plane,
        far_plane: cam_spec.far_plane,
    }
}

/// Computes the deterministic 3D VGUI portrait capture camera matrices matching
/// `Viewport3DRenderer.RenderVguiPortraitPng` 1:1.
pub fn build_portrait_capture_camera(
    preview: &AvatarPreviewData,
    part_modes: Option<&HashMap<String, PartExportMode>>,
    current_orbit: &OrbitCamera,
    framing: PortraitCameraFramingPreset,
    yaw_offset_deg: f32,
    pitch_offset_deg: f32,
    extra_zoom: f32,
    width: u32,
    height: u32,
) -> CameraMatrices {
    let zoom = extra_zoom.clamp(0.5, 2.5);
    let (target, yaw, pitch, distance, fov_deg) =
        if framing == PortraitCameraFramingPreset::CurrentViewport {
            (
                current_orbit.target,
                current_orbit.yaw,
                current_orbit.pitch,
                (current_orbit.distance / zoom).clamp(8.0, 260.0),
                32.0,
            )
        } else {
            let frame = VguiPortraitFraming::compute_bind_pose_frame(
                preview,
                part_modes,
                width as i32,
                height as i32,
                VguiPortraitFraming::DEFAULT_FOV_DEG,
            );
            let yaw_off = yaw_offset_deg.to_radians();
            let pitch_off = pitch_offset_deg.to_radians();
            match framing {
                PortraitCameraFramingPreset::HeadCloseUp => (
                    frame.target + Vec3::new(0.0, 0.0, 1.35),
                    0.06 + yaw_off,
                    0.01 + pitch_off,
                    (frame.distance * 0.68) / zoom,
                    frame.fov_deg,
                ),
                PortraitCameraFramingPreset::ThreeQuarterPortrait => (
                    frame.target,
                    0.46 + yaw_off,
                    0.04 + pitch_off,
                    (frame.distance * 0.96) / zoom,
                    frame.fov_deg,
                ),
                _ => (
                    frame.target,
                    0.14 + yaw_off,
                    0.02 + pitch_off,
                    frame.distance / zoom,
                    frame.fov_deg,
                ),
            }
        };

    let cam = OrbitCamera {
        target,
        yaw,
        pitch,
        distance,
        fov_deg,
        near_plane: 1.0,
        far_plane: 600.0,
    };
    cam.build_matrices(width as f32 / height.max(1) as f32)
}
