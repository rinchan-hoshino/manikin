//! Stateful real-time Source Engine `$JiggleBone` (`STUDIO_PROC_JIGGLE = 5`) spring-damper
//! physics simulator.
//!
//! 1:1 port of C# `Manikin.Core.SourceEngine.SourceJiggleBoneSimulator` using `glam::Mat4`
//! column-vector convention (`world = parent * local`). Maintains world-space tip/base
//! positions & velocities per bone, integrates Hooke's-law spring forces + Source gravity
//! (`-386.09 in/s²`) with substepping (120 Hz target, up to 8 substeps), enforces asymmetric
//! pitch/yaw/cone/length & base-spring box constraints with bounce/friction response, and
//! reconstructs posed bone orientation matrices.

use std::collections::HashMap;

use glam::{Mat4, Vec3};

use crate::math::{create_from_to_rotation, extract_rotation_matrix, DEG_TO_RAD};
use crate::models::SmdBone;

use super::mdl_reader::{
    SourceMdlBone, SourceMdlJiggleBone, StudioJiggleFlags, StudioProcType,
};
use super::pose_evaluator::JiggleBoneStepper;

/// Source SDK `jigglebones.cpp` world gravity magnitude (`386.09 in/s²`, i.e. `9.80665 m/s²`).
pub const SOURCE_GRAVITY_INCHES_PER_SEC_SQ: f32 = 386.09;

#[derive(Debug, Clone, Copy, Default)]
struct JiggleState {
    initialized: bool,
    base_pos: Vec3,
    base_vel: Vec3,
    tip_pos: Vec3,
    tip_vel: Vec3,
}

/// Stateful real-time Source Engine `$JiggleBone` spring-damper physics simulator.
#[derive(Debug, Clone, Default)]
pub struct SourceJiggleBoneSimulator {
    states: HashMap<String, JiggleState>,
}

impl SourceJiggleBoneSimulator {
    /// Creates a new simulator with empty bone state.
    pub fn new() -> Self {
        Self {
            states: HashMap::new(),
        }
    }

    /// Resets all simulated jiggle bones to rest pose on the next evaluation frame.
    /// Call when switching animation sequences or loading a new model.
    pub fn reset_to_rest(&mut self) {
        self.states.clear();
    }

    /// Number of currently tracked jiggle bones.
    #[inline]
    pub fn active_bone_count(&self) -> usize {
        self.states.len()
    }

    /// Advances all jiggle bones in topological order by `delta_time_seconds`
    /// and updates `local_mats` and `posed_world` in place.
    pub fn step_bones(
        &mut self,
        bones: &[SmdBone],
        mdl_bones: &[SourceMdlBone],
        local_mats: &mut [Mat4],
        posed_world: &mut [Mat4],
        delta_time_seconds: f32,
    ) {
        let count = bones.len().min(local_mats.len()).min(posed_world.len());
        if count == 0 {
            return;
        }

        let dt = if delta_time_seconds.is_finite() {
            delta_time_seconds.clamp(0.0, 0.1)
        } else {
            0.0
        };
        let substeps: usize = if dt > 1e-6 {
            ((dt * 120.0).ceil() as usize).clamp(1, 8)
        } else {
            0
        };
        let sub_dt = if substeps > 0 {
            dt / (substeps as f32)
        } else {
            0.0
        };

        let mdl_jiggle_by_name: Option<HashMap<String, SourceMdlJiggleBone>> =
            if !mdl_bones.is_empty() {
                let mut map = HashMap::with_capacity(mdl_bones.len());
                for mb in mdl_bones {
                    if mb.proc_type == StudioProcType::JIGGLE {
                        if let Some(jb) = mb.jiggle_bone {
                            map.insert(mb.name.to_ascii_lowercase(), jb);
                        }
                    }
                }
                Some(map)
            } else {
                None
            };

        for i in 0..count {
            let bone = &bones[i];
            let lower_name = bone.name.to_ascii_lowercase();

            let spec = if let Some(ref map) = mdl_jiggle_by_name {
                // When compiled MDL bones are present, ONLY simulate bones with real
                // mstudiojigglebone_t records.
                map.get(&lower_name).copied()
            } else if bone.is_jiggle_bone {
                Some(Self::synthesize_spec_from_smd_bone(bone))
            } else {
                None
            };

            let Some(spec) = spec else {
                continue;
            };

            // Recompute goal world transform from current parent (parent may itself be a
            // simulated jiggle bone). Column-vector convention: world = parent * local.
            let parent_world = if bone.parent_id >= 0 && (bone.parent_id as usize) < i {
                posed_world[bone.parent_id as usize]
            } else {
                Mat4::IDENTITY
            };
            let goal_world = parent_world * local_mats[i];

            let goal_base_pos = goal_world.w_axis.truncate();
            let goal_left = normalize_or(goal_world.x_axis.truncate(), Vec3::X);
            let goal_up = normalize_or(goal_world.y_axis.truncate(), Vec3::Y);
            let goal_forward = normalize_or(goal_world.z_axis.truncate(), Vec3::Z);

            let raw_length = if spec.length > 0.05 {
                spec.length
            } else {
                bone.jiggle_length_inches
            };
            let length = raw_length.clamp(0.5, 60.0);
            let goal_tip = goal_base_pos + goal_forward * length;

            let state = self.states.entry(lower_name).or_default();

            if !state.initialized || substeps == 0 {
                state.base_pos = goal_base_pos;
                state.base_vel = Vec3::ZERO;
                state.tip_pos = goal_tip;
                state.tip_vel = Vec3::ZERO;
                state.initialized = true;
                continue;
            }

            let has_base_spring =
                spec.flags.contains(StudioJiggleFlags::HAS_BASE_SPRING) && spec.base_stiffness > 0.01;
            let is_rigid = spec.flags.contains(StudioJiggleFlags::IS_RIGID);
            let is_flexible = spec.flags.contains(StudioJiggleFlags::IS_FLEXIBLE) || !is_rigid;
            let has_length_constraint =
                is_rigid || spec.flags.contains(StudioJiggleFlags::HAS_LENGTH_CONSTRAINT);
            let has_angle_constraint =
                spec.flags.contains(StudioJiggleFlags::HAS_ANGLE_CONSTRAINT)
                    && spec.angle_limit > 1e-4;
            let has_yaw_constraint = spec.flags.contains(StudioJiggleFlags::HAS_YAW_CONSTRAINT);
            let has_pitch_constraint = spec.flags.contains(StudioJiggleFlags::HAS_PITCH_CONSTRAINT);

            let yaw_k = (if spec.yaw_stiffness > 0.0 {
                spec.yaw_stiffness
            } else {
                50.0
            })
            .clamp(1.0, 1000.0);
            let pitch_k = (if spec.pitch_stiffness > 0.0 {
                spec.pitch_stiffness
            } else {
                yaw_k
            })
            .clamp(1.0, 1000.0);
            let along_k = (if spec.along_stiffness > 0.0 {
                spec.along_stiffness
            } else {
                100.0
            })
            .clamp(1.0, 1000.0);
            let yaw_damp = spec.yaw_damping.clamp(0.5, 40.0);
            let pitch_damp = (if spec.pitch_damping > 0.0 {
                spec.pitch_damping
            } else {
                yaw_damp
            })
            .clamp(0.5, 40.0);
            let along_damp = (if spec.along_damping > 0.0 {
                spec.along_damping
            } else {
                10.0
            })
            .clamp(0.5, 40.0);

            // Source SDK jigglebones.cpp gravity: -386.09 in/s^2 along world -Z acting on tip mass.
            // Scale linearly with tip_mass (tip_mass ~ 38.6 -> full 1G = -386.09 in/s^2).
            let gravity_accel_z = if spec.tip_mass > 0.0 {
                -SOURCE_GRAVITY_INCHES_PER_SEC_SQ * (spec.tip_mass / 38.609).clamp(0.05, 3.0)
            } else {
                0.0
            };
            let gravity_accel = Vec3::new(0.0, 0.0, gravity_accel_z);

            for _ in 0..substeps {
                if has_base_spring {
                    let base_k = spec.base_stiffness.clamp(1.0, 1000.0);
                    let base_d = spec.base_damping.clamp(0.5, 40.0);
                    let base_grav_z = if spec.base_mass > 0.0 {
                        -SOURCE_GRAVITY_INCHES_PER_SEC_SQ
                            * (spec.base_mass / 38.609).clamp(0.05, 2.0)
                    } else {
                        0.0
                    };
                    let base_disp = goal_base_pos - state.base_pos;
                    state.base_vel +=
                        (base_disp * base_k + Vec3::new(0.0, 0.0, base_grav_z)) * sub_dt;
                    state.base_vel *= (-base_d * sub_dt).exp();
                    state.base_pos += state.base_vel * sub_dt;

                    let rel_base = state.base_pos - goal_base_pos;
                    let bl = clamp_ordered(
                        rel_base.dot(goal_left),
                        spec.base_min_left,
                        spec.base_max_left,
                    );
                    let bu = clamp_ordered(
                        rel_base.dot(goal_up),
                        spec.base_min_up,
                        spec.base_max_up,
                    );
                    let bf = clamp_ordered(
                        rel_base.dot(goal_forward),
                        spec.base_min_forward,
                        spec.base_max_forward,
                    );
                    state.base_pos =
                        goal_base_pos + goal_left * bl + goal_up * bu + goal_forward * bf;
                } else {
                    state.base_pos = goal_base_pos;
                    state.base_vel = Vec3::ZERO;
                }

                let current_goal_tip = state.base_pos + goal_forward * length;
                let err = current_goal_tip - state.tip_pos;

                let spring_accel = if is_flexible {
                    let e_left = err.dot(goal_left);
                    let e_up = err.dot(goal_up);
                    let e_fwd = err.dot(goal_forward);
                    goal_left * (e_left * yaw_k)
                        + goal_up * (e_up * pitch_k)
                        + goal_forward * (e_fwd * along_k)
                } else {
                    err * yaw_k.max(pitch_k)
                };

                // Integrate world-space acceleration (spring + gravity) and apply per-axis local damping
                state.tip_vel += (spring_accel + gravity_accel) * sub_dt;
                let v_left = state.tip_vel.dot(goal_left) * (-yaw_damp * sub_dt).exp();
                let v_up = state.tip_vel.dot(goal_up) * (-pitch_damp * sub_dt).exp();
                let v_fwd = state.tip_vel.dot(goal_forward) * (-along_damp * sub_dt).exp();
                state.tip_vel = goal_left * v_left + goal_up * v_up + goal_forward * v_fwd;
                state.tip_pos += state.tip_vel * sub_dt;

                // Enforce angular & length constraints in goal bone frame
                let raw_dir = state.tip_pos - state.base_pos;
                let raw_dist = raw_dir.length();
                let (mut dir, dist) = if raw_dist < 1e-5 {
                    (goal_forward, length)
                } else {
                    (raw_dir / raw_dist, raw_dist)
                };

                let mut hit_yaw_wall = false;
                let mut hit_pitch_wall = false;
                let mut yaw_wall_sign = 0.0_f32;
                let mut pitch_wall_sign = 0.0_f32;

                // Yaw / Pitch local constraints (supports asymmetric min_pitch..max_pitch & min_yaw..max_yaw)
                if has_yaw_constraint || has_pitch_constraint {
                    let mut dl = dir.dot(goal_left);
                    let mut du = dir.dot(goal_up);
                    let mut df = dir.dot(goal_forward);

                    if has_yaw_constraint && spec.max_yaw >= spec.min_yaw {
                        let yaw = dl.atan2((df * df + du * du).sqrt().max(1e-5));
                        let clamped_yaw = yaw.clamp(spec.min_yaw, spec.max_yaw);
                        if (clamped_yaw - yaw).abs() > 1e-5 {
                            hit_yaw_wall = true;
                            yaw_wall_sign = if yaw < spec.min_yaw { -1.0 } else { 1.0 };
                            let cos_y = clamped_yaw.cos();
                            let sin_y = clamped_yaw.sin();
                            let horiz = (df * df + du * du).max(1e-8).sqrt();
                            dl = sin_y;
                            df = (df / horiz) * cos_y;
                            du = (du / horiz) * cos_y;
                        }
                    }

                    if has_pitch_constraint && spec.max_pitch >= spec.min_pitch {
                        let pitch = du.atan2((df * df + dl * dl).sqrt().max(1e-5));
                        let clamped_pitch = pitch.clamp(spec.min_pitch, spec.max_pitch);
                        if (clamped_pitch - pitch).abs() > 1e-5 {
                            hit_pitch_wall = true;
                            pitch_wall_sign = if pitch < spec.min_pitch { -1.0 } else { 1.0 };
                            let cos_p = clamped_pitch.cos();
                            let sin_p = clamped_pitch.sin();
                            let horiz = (df * df + dl * dl).max(1e-8).sqrt();
                            du = sin_p;
                            df = (df / horiz) * cos_p;
                            dl = (dl / horiz) * cos_p;
                        }
                    }

                    dir = normalize_or(
                        goal_left * dl + goal_up * du + goal_forward * df,
                        goal_forward,
                    );
                }

                // Cone angle limit constraint
                let mut hit_angle_wall = false;
                if has_angle_constraint {
                    let cos_ang = dir.dot(goal_forward).clamp(-1.0, 1.0);
                    let ang = cos_ang.acos();
                    if ang > spec.angle_limit {
                        hit_angle_wall = true;
                        let perp = dir - goal_forward * cos_ang;
                        if perp.length_squared() > 1e-8 {
                            let perp = perp.normalize();
                            dir = normalize_or(
                                goal_forward * spec.angle_limit.cos()
                                    + perp * spec.angle_limit.sin(),
                                goal_forward,
                            );
                        } else {
                            dir = goal_forward;
                        }
                    }
                }

                let final_dist = if has_length_constraint {
                    length
                } else {
                    dist.clamp(length * 0.25, length * 1.75)
                };
                let constrained_tip = state.base_pos + dir * final_dist;
                if hit_yaw_wall
                    || hit_pitch_wall
                    || hit_angle_wall
                    || constrained_tip.distance_squared(state.tip_pos) > 1e-6
                {
                    state.tip_pos = constrained_tip;

                    // Source SDK constraint collision response: reflect normal velocity by bounce
                    // (0 = dead stop) and damp tangential velocity by friction to prevent wall-bounce flare.
                    let mut vl = state.tip_vel.dot(goal_left);
                    let mut vu = state.tip_vel.dot(goal_up);
                    let mut vf = state.tip_vel.dot(goal_forward);

                    if hit_yaw_wall && vl * yaw_wall_sign > 0.0 {
                        let bounce = spec.yaw_bounce.clamp(0.0, 1.0);
                        vl = -vl * bounce;
                        if spec.yaw_friction > 0.0 {
                            let fric = (-spec.yaw_friction.clamp(0.0, 50.0) * sub_dt).exp();
                            vu *= fric;
                            vf *= fric;
                        }
                    }

                    if hit_pitch_wall && vu * pitch_wall_sign > 0.0 {
                        let bounce = spec.pitch_bounce.clamp(0.0, 1.0);
                        vu = -vu * bounce;
                        if spec.pitch_friction > 0.0 {
                            let fric = (-spec.pitch_friction.clamp(0.0, 50.0) * sub_dt).exp();
                            vl *= fric;
                            vf *= fric;
                        }
                    }

                    state.tip_vel = goal_left * vl + goal_up * vu + goal_forward * vf;
                    if hit_angle_wall {
                        // Remove outward radial velocity beyond cone boundary
                        let radial = dir - goal_forward * dir.dot(goal_forward);
                        if radial.length_squared() > 1e-8 {
                            let radial = radial.normalize();
                            let v_out = state.tip_vel.dot(radial);
                            if v_out > 0.0 {
                                state.tip_vel -= radial * v_out;
                            }
                        }
                    }
                }
            }

            // Reconstruct bone world matrix from simulated tip direction.
            // Column-vector convention: apply world delta rotation on the left of goal rotation.
            let sim_dir = normalize_or(state.tip_pos - state.base_pos, goal_forward);
            let delta_world_rot = create_from_to_rotation(goal_forward, sim_dir);
            let rot_part = Mat4::from_quat(delta_world_rot) * extract_rotation_matrix(goal_world);
            let new_world = Mat4::from_cols(
                rot_part.x_axis,
                rot_part.y_axis,
                rot_part.z_axis,
                state.base_pos.extend(1.0),
            );
            posed_world[i] = new_world;

            if bone.parent_id >= 0 && (bone.parent_id as usize) < count {
                let p_mat = posed_world[bone.parent_id as usize];
                let det = p_mat.determinant();
                if det.is_finite() && det.abs() > 1e-10 {
                    local_mats[i] = p_mat.inverse() * new_world;
                } else {
                    local_mats[i] = new_world;
                }
            } else {
                local_mats[i] = new_world;
            }
        }
    }

    /// Synthesizes a [`SourceMdlJiggleBone`] physics specification from an [`SmdBone`]'s
    /// retargeted PhysBone fields (used when compiled MDL `mstudiojigglebone_t` records are absent).
    pub fn synthesize_spec_from_smd_bone(b: &SmdBone) -> SourceMdlJiggleBone {
        let rad_limit = b.phys_bone_angle_limit_deg.clamp(2.0, 85.0) * DEG_TO_RAD;
        let yaw_rad = b.phys_bone_yaw_limit_deg.clamp(2.0, 85.0) * DEG_TO_RAD;
        let mut flags_bits = StudioJiggleFlags::IS_FLEXIBLE.bits()
            | StudioJiggleFlags::HAS_LENGTH_CONSTRAINT.bits()
            | StudioJiggleFlags::HAS_ANGLE_CONSTRAINT.bits();
        let mut min_pitch = -rad_limit;
        let mut max_pitch = rad_limit;
        let mut min_yaw = -yaw_rad;
        let mut max_yaw = yaw_rad;

        if b.has_asymmetric_pitch_constraint || b.has_asymmetric_yaw_constraint {
            flags_bits |= StudioJiggleFlags::HAS_PITCH_CONSTRAINT.bits()
                | StudioJiggleFlags::HAS_YAW_CONSTRAINT.bits();
            let min_pitch_deg = b.phys_bone_min_pitch_deg.clamp(-85.0, 85.0);
            let max_pitch_deg = b.phys_bone_max_pitch_deg.clamp(min_pitch_deg, 85.0);
            min_pitch = min_pitch_deg * DEG_TO_RAD;
            max_pitch = max_pitch_deg * DEG_TO_RAD;
            if b.has_asymmetric_yaw_constraint {
                let min_yaw_deg = b.phys_bone_min_yaw_deg.clamp(-85.0, 85.0);
                let max_yaw_deg = b.phys_bone_max_yaw_deg.clamp(min_yaw_deg, 85.0);
                min_yaw = min_yaw_deg * DEG_TO_RAD;
                max_yaw = max_yaw_deg * DEG_TO_RAD;
            }
        }

        SourceMdlJiggleBone {
            flags: StudioJiggleFlags(flags_bits),
            length: b.jiggle_length_inches.clamp(1.0, 30.0),
            tip_mass: b.phys_bone_tip_mass.clamp(0.0, 2000.0),
            yaw_stiffness: b.phys_bone_stiffness.clamp(5.0, 800.0),
            yaw_damping: b.phys_bone_damping.clamp(1.0, 30.0),
            pitch_stiffness: b.phys_bone_stiffness.clamp(5.0, 800.0),
            pitch_damping: b.phys_bone_damping.clamp(1.0, 30.0),
            along_stiffness: 100.0,
            along_damping: 10.0,
            angle_limit: rad_limit,
            min_yaw,
            max_yaw,
            yaw_friction: b.phys_bone_yaw_friction,
            yaw_bounce: b.phys_bone_yaw_bounce,
            min_pitch,
            max_pitch,
            pitch_friction: b.phys_bone_pitch_friction,
            pitch_bounce: b.phys_bone_pitch_bounce,
            ..Default::default()
        }
    }
}

impl JiggleBoneStepper for SourceJiggleBoneSimulator {
    fn step(
        &mut self,
        bones: &[SmdBone],
        mdl_bones: &[SourceMdlBone],
        local_mats: &mut [Mat4],
        posed_world: &mut [Mat4],
        delta_time_seconds: f32,
    ) {
        self.step_bones(bones, mdl_bones, local_mats, posed_world, delta_time_seconds);
    }
}

#[inline]
fn normalize_or(v: Vec3, fallback: Vec3) -> Vec3 {
    let ls = v.length_squared();
    if ls > 1e-10 && ls.is_finite() {
        v / ls.sqrt()
    } else {
        fallback
    }
}

#[inline]
fn clamp_ordered(v: f32, lo: f32, hi: f32) -> f32 {
    if lo <= hi {
        v.clamp(lo, hi)
    } else {
        v.clamp(hi, lo)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashMap;
    use std::f32::consts::FRAC_PI_2;

    use glam::Quat;

    use crate::exporters::RetargetedModel;
    use crate::models::SurvivorId;
    use crate::source_engine::{SourceBonePose, SourcePoseEvaluator};

    fn make_smd_bone(
        id: i32,
        name: &str,
        parent_id: i32,
        local_pos: Vec3,
        local_rot: Quat,
        parent_world: Mat4,
    ) -> SmdBone {
        let local_matrix = Mat4::from_rotation_translation(local_rot, local_pos);
        let world_matrix = if parent_id >= 0 {
            parent_world * local_matrix
        } else {
            local_matrix
        };
        SmdBone {
            id,
            name: name.to_owned(),
            parent_id,
            local_position: local_pos,
            local_rotation_euler: Vec3::ZERO,
            local_matrix,
            world_matrix,
            ..Default::default()
        }
    }

    #[test]
    fn gravity_droops_horizontal_hair_jiggle_bone_within_cone_limit() {
        // Horizontal bone pointing along +X (local +Z mapped to world +X via +90 deg Y rotation).
        let rot_z_to_x = Quat::from_rotation_y(FRAC_PI_2);
        let root = make_smd_bone(0, "Head", -1, Vec3::new(0.0, 0.0, 60.0), Quat::IDENTITY, Mat4::IDENTITY);
        let mut hair = make_smd_bone(1, "Hair_01", 0, Vec3::new(3.0, 0.0, 0.0), rot_z_to_x, root.world_matrix);
        hair.is_jiggle_bone = true;
        hair.jiggle_length_inches = 8.0;
        hair.phys_bone_tip_mass = 38.609; // full 1G (-386.09 in/s^2)
        hair.phys_bone_stiffness = 40.0;
        hair.phys_bone_damping = 4.0;
        hair.phys_bone_angle_limit_deg = 30.0;

        let bones = vec![root, hair];
        let mut sim = SourceJiggleBoneSimulator::new();

        // First step initializes state at rest
        let mut local_mats = vec![bones[0].local_matrix, bones[1].local_matrix];
        let mut posed_world = vec![bones[0].world_matrix, bones[1].world_matrix];
        sim.step_bones(&bones, &[], &mut local_mats, &mut posed_world, 1.0 / 60.0);
        assert_eq!(sim.active_bone_count(), 1);

        // Advance 60 frames (1 second) under gravity
        for _ in 0..60 {
            local_mats[0] = bones[0].local_matrix;
            local_mats[1] = bones[1].local_matrix;
            posed_world[0] = bones[0].world_matrix;
            posed_world[1] = posed_world[0] * local_mats[1];
            sim.step_bones(&bones, &[], &mut local_mats, &mut posed_world, 1.0 / 60.0);
        }

        // Local +Z axis of Hair_01 should droop downwards (-Z) while staying within the 30 deg cone
        let sim_fwd = posed_world[1].z_axis.truncate().normalize();
        assert!(
            sim_fwd.z < -0.15,
            "expected hair bone to droop downward under -386.09 in/s^2 gravity, got sim_fwd={sim_fwd:?}"
        );
        let angle_deg = sim_fwd.dot(Vec3::X).clamp(-1.0, 1.0).acos().to_degrees();
        assert!(
            angle_deg <= 30.2,
            "expected droop angle <= 30 deg cone limit, got {angle_deg:.2} deg"
        );

        sim.reset_to_rest();
        assert_eq!(sim.active_bone_count(), 0);
    }

    #[test]
    fn asymmetric_pitch_dead_wall_prevents_inward_penetration() {
        // Horizontal bone whose goal_up is +Z, goal_forward is +X, goal_left is +Y?
        // Using rot_y(+90): local +X -> -Z, local +Y -> +Y, local +Z -> +X.
        // Rotate by Rx(+90) * Ry(+90) so goal_forward=+X, goal_up=+Z, goal_left=+Y.
        let rot = Quat::from_rotation_x(FRAC_PI_2) * Quat::from_rotation_y(FRAC_PI_2);
        let root = make_smd_bone(0, "Pelvis", -1, Vec3::new(0.0, 0.0, 36.0), Quat::IDENTITY, Mat4::IDENTITY);
        let mut skirt = make_smd_bone(1, "Skirt_F", 0, Vec3::new(4.0, 0.0, 0.0), rot, root.world_matrix);
        skirt.is_jiggle_bone = true;
        skirt.jiggle_length_inches = 10.0;
        skirt.phys_bone_tip_mass = 60.0; // heavy downward pull (-Z == -goal_up)
        skirt.phys_bone_stiffness = 20.0;
        skirt.phys_bone_damping = 3.0;
        skirt.phys_bone_angle_limit_deg = 45.0;
        skirt.has_asymmetric_pitch_constraint = true;
        // Dead wall at -5 deg downward (-goal_up), free +40 deg upward
        skirt.phys_bone_min_pitch_deg = -5.0;
        skirt.phys_bone_max_pitch_deg = 40.0;
        skirt.phys_bone_pitch_bounce = 0.0;

        let bones = vec![root, skirt];
        let mut sim = SourceJiggleBoneSimulator::new();

        for _ in 0..90 {
            let mut local_mats = vec![bones[0].local_matrix, bones[1].local_matrix];
            let mut posed_world = vec![bones[0].world_matrix, bones[0].world_matrix * bones[1].local_matrix];
            sim.step_bones(&bones, &[], &mut local_mats, &mut posed_world, 1.0 / 60.0);

            let sim_fwd = posed_world[1].z_axis.truncate().normalize();
            let goal_up = Vec3::Z;
            let pitch_deg = sim_fwd.dot(goal_up).asin().to_degrees();
            assert!(
                pitch_deg >= -5.25,
                "asymmetric pitch dead wall breached: pitch_deg={pitch_deg:.2} < -5.0"
            );
        }
    }

    #[test]
    fn pose_evaluator_integrates_directly_with_jiggle_simulator_and_mdl_records() {
        let mut model = RetargetedModel::for_survivor(SurvivorId::Zoey);
        let rot_z_to_x = Quat::from_rotation_y(FRAC_PI_2);
        let root = make_smd_bone(0, "ValveBiped.Bip01_Head1", -1, Vec3::new(0.0, 0.0, 60.0), Quat::IDENTITY, Mat4::IDENTITY);
        let ribbon = make_smd_bone(1, "Ribbon_Tail", 0, Vec3::new(2.0, 0.0, 0.0), rot_z_to_x, root.world_matrix);
        model.reference_skeleton = vec![root.clone(), ribbon.clone()];
        model.proportion_skeleton = vec![root, ribbon];

        // Supply compiled MDL jiggle record (even though SmdBone.is_jiggle_bone == false)
        let mdl_root = SourceMdlBone {
            id: 0,
            name: "ValveBiped.Bip01_Head1".to_owned(),
            parent_id: -1,
            local_position: Vec3::new(0.0, 0.0, 60.0),
            local_quaternion: Quat::IDENTITY,
            local_euler: Vec3::ZERO,
            pos_scale: Vec3::ONE,
            rot_scale: Vec3::ONE,
            pose_to_bone: [1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0],
            q_alignment: Quat::IDENTITY,
            flags: 0,
            proc_type: StudioProcType::NONE,
            quat_interp: None,
            axis_interp: None,
            jiggle_bone: None,
        };
        let mut mdl_ribbon = mdl_root.clone();
        mdl_ribbon.id = 1;
        mdl_ribbon.name = "Ribbon_Tail".to_owned();
        mdl_ribbon.parent_id = 0;
        mdl_ribbon.proc_type = StudioProcType::JIGGLE;
        mdl_ribbon.jiggle_bone = Some(SourceMdlJiggleBone {
            flags: StudioJiggleFlags(
                StudioJiggleFlags::IS_FLEXIBLE.bits()
                    | StudioJiggleFlags::HAS_LENGTH_CONSTRAINT.bits()
                    | StudioJiggleFlags::HAS_ANGLE_CONSTRAINT.bits()
                    | StudioJiggleFlags::HAS_BASE_SPRING.bits(),
            ),
            length: 6.0,
            tip_mass: 38.609,
            yaw_stiffness: 35.0,
            yaw_damping: 4.0,
            pitch_stiffness: 35.0,
            pitch_damping: 4.0,
            along_stiffness: 100.0,
            along_damping: 10.0,
            angle_limit: 40.0 * DEG_TO_RAD,
            base_mass: 20.0,
            base_stiffness: 120.0,
            base_damping: 8.0,
            base_min_left: -1.0,
            base_max_left: 1.0,
            base_min_up: -1.0,
            base_max_up: 1.0,
            base_min_forward: -1.0,
            base_max_forward: 1.0,
            ..Default::default()
        });
        model.procedural_bones = vec![mdl_root, mdl_ribbon];

        let mut sim = SourceJiggleBoneSimulator::new();
        let anim = HashMap::from([(
            "ValveBiped.Bip01_Head1".to_owned(),
            SourceBonePose::new(Vec3::new(0.0, 0.0, 60.0), Quat::IDENTITY),
        )]);

        let mut last_pose = SourcePoseEvaluator::evaluate_pose_with_jiggle(
            &model,
            &anim,
            "JiggleInit",
            false,
            Some(&mut sim),
            1.0 / 60.0,
        );
        for _ in 0..45 {
            last_pose = SourcePoseEvaluator::evaluate_pose_with_jiggle(
                &model,
                &anim,
                "JiggleStep",
                false,
                Some(&mut sim),
                1.0 / 60.0,
            );
        }

        assert_eq!(sim.active_bone_count(), 1);
        let ribbon_world = last_pose.get_bone_world("Ribbon_Tail").unwrap();
        let ribbon_fwd = ribbon_world.z_axis.truncate().normalize();
        assert!(
            ribbon_fwd.z < -0.1,
            "MDL jiggle bone should droop under SourcePoseEvaluator + SourceJiggleBoneSimulator, got {ribbon_fwd:?}"
        );
        // Base spring should also have sagged slightly downward in -Z within [-1, 1]
        assert!(
            ribbon_world.w_axis.z < 60.0 && ribbon_world.w_axis.z >= 59.0 - 1e-3,
            "base spring Z should sag within [-1, 0], got {}",
            ribbon_world.w_axis.z
        );
    }
}
