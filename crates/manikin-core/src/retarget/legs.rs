//! Leg chain pose retargeting (`Thigh -> Calf -> Foot -> Toe0`) onto ValveBiped reference axes.

use std::collections::{HashMap, HashSet};

use glam::{Mat4, Vec3};

use crate::math::create_from_to_rotation;
use crate::models::{HumanoidBone, SmdBone};
use crate::retarget::dqs::compute_rigid_delta_from_rotation;
use crate::retarget::find_bone_by_name;

const ENVELOPE_MARGIN_INCHES: f32 = 3.0;

/// Retargets one leg chain (`is_left = true` for Left, `false` for Right) top-down:
/// 1. Aligns `UpperLeg -> LowerLeg` strictly to `ReferenceSkeleton` `Thigh -> Calf` (`+X` axis).
/// 2. Aligns `LowerLeg -> Foot` strictly to `ReferenceSkeleton` `Calf -> Foot` (`+X` axis).
/// 3. Preserves the standing foot sole's horizontal ground-plane orientation (Source Z-up,
///    floor = XY plane, UP = `+Z`) with zero vertical pitch or sideways roll warping—even for
///    steeply sloped `-35°..-55°` chibi / Mamefriends / high-heel `Foot -> Toe0` bone axes or
///    unmapped toes. Only applies a pure horizontal Yaw rotation around `+Z` when the horizontal
///    ground-plane projection of `Foot -> Toe0` genuinely deviates by `> ~45°` (`horiz_dot < 0.70`).
#[allow(clippy::too_many_arguments)]
pub fn retarget_leg_chain(
    is_left: bool,
    role_to_bone: &HashMap<HumanoidBone, usize>,
    world_pos: &[Vec3],
    ref_skeleton: &[SmdBone],
    ref_name_map: &HashMap<String, usize>,
    mesh_min: Vec3,
    mesh_max: Vec3,
    deltas: &mut [Mat4],
    retargeted_bones: &mut HashSet<usize>,
) {
    let (upper_role, lower_role, foot_role, toe_role, side_prefix) = if is_left {
        (
            HumanoidBone::LeftUpperLeg,
            HumanoidBone::LeftLowerLeg,
            HumanoidBone::LeftFoot,
            HumanoidBone::LeftToes,
            "ValveBiped.Bip01_L_",
        )
    } else {
        (
            HumanoidBone::RightUpperLeg,
            HumanoidBone::RightLowerLeg,
            HumanoidBone::RightFoot,
            HumanoidBone::RightToes,
            "ValveBiped.Bip01_R_",
        )
    };

    let Some(&upper_idx) = role_to_bone.get(&upper_role) else {
        return;
    };
    let Some(&lower_idx) = role_to_bone.get(&lower_role) else {
        return;
    };
    let Some(ref_upper) =
        find_bone_by_name(ref_skeleton, ref_name_map, &format!("{side_prefix}Thigh"))
    else {
        return;
    };
    let Some(ref_lower) =
        find_bone_by_name(ref_skeleton, ref_name_map, &format!("{side_prefix}Calf"))
    else {
        return;
    };

    let upper_orig_pos = world_pos[upper_idx];
    let has_envelope = mesh_min.x.is_finite() && mesh_max.x.is_finite();
    let pivot_in_bounds = !has_envelope
        || (upper_orig_pos.x >= mesh_min.x - ENVELOPE_MARGIN_INCHES
            && upper_orig_pos.x <= mesh_max.x + ENVELOPE_MARGIN_INCHES
            && upper_orig_pos.z >= mesh_min.z - ENVELOPE_MARGIN_INCHES
            && upper_orig_pos.z <= mesh_max.z + ENVELOPE_MARGIN_INCHES);
    if !pivot_in_bounds {
        return;
    }

    let lower_orig_pos = world_pos[lower_idx];
    if lower_orig_pos.distance_squared(upper_orig_pos) <= 1e-5
        || ref_lower
            .world_position()
            .distance_squared(ref_upper.world_position())
            <= 1e-5
    {
        return;
    }

    // 1. Align UpperLeg -> LowerLeg strictly to ReferenceSkeleton Thigh -> Calf direction
    //    so L/R_Calf and L/R_Foot sit collinearly along reference bone +X with zero lateral crank offset.
    let upper_dir = (lower_orig_pos - upper_orig_pos).normalize();
    let target_upper_dir = (ref_lower.world_position() - ref_upper.world_position()).normalize();

    let foot_idx_opt = role_to_bone.get(&foot_role).copied();
    let ref_foot_opt = foot_idx_opt.and_then(|_| {
        find_bone_by_name(ref_skeleton, ref_name_map, &format!("{side_prefix}Foot"))
    });

    let has_valid_lower = match (foot_idx_opt, ref_foot_opt) {
        (Some(foot_idx), Some(ref_foot)) => {
            world_pos[foot_idx].distance_squared(lower_orig_pos) > 1e-5
                && ref_foot
                    .world_position()
                    .distance_squared(ref_lower.world_position())
                    > 1e-5
        }
        _ => false,
    };

    let upper_swing_q = create_from_to_rotation(upper_dir, target_upper_dir);
    let upper_delta_rot = Mat4::from_quat(upper_swing_q);
    let upper_target_pos = upper_orig_pos;

    deltas[upper_idx] =
        compute_rigid_delta_from_rotation(upper_delta_rot, upper_orig_pos, upper_target_pos);
    retargeted_bones.insert(upper_idx);

    let (Some(foot_idx), Some(ref_foot)) = (foot_idx_opt, ref_foot_opt) else {
        return;
    };

    let lower_target_pos =
        upper_target_pos + upper_delta_rot.transform_vector3(lower_orig_pos - upper_orig_pos);

    if !has_valid_lower {
        deltas[lower_idx] =
            compute_rigid_delta_from_rotation(upper_delta_rot, lower_orig_pos, lower_target_pos);
        retargeted_bones.insert(lower_idx);
        return;
    }

    // 2. Calf swing-only alignment on top of Thigh swing to Calf -> Foot axis
    let foot_orig_pos = world_pos[foot_idx];
    let target_lower_dir = (ref_foot.world_position() - ref_lower.world_position()).normalize();
    let lower_dir = (foot_orig_pos - lower_orig_pos).normalize();
    let lower_dir_after_upper = upper_delta_rot.transform_vector3(lower_dir);
    let lower_swing_q = create_from_to_rotation(lower_dir_after_upper, target_lower_dir);
    // Column-vector composition: apply upper_delta_rot first, then lower_swing_q
    let lower_delta_rot = Mat4::from_quat(lower_swing_q) * upper_delta_rot;

    deltas[lower_idx] =
        compute_rigid_delta_from_rotation(lower_delta_rot, lower_orig_pos, lower_target_pos);
    retargeted_bones.insert(lower_idx);

    // 3. Foot grounding orientation (Source Z-up: floor = XY plane, vertical UP = +Z):
    //    A standing avatar's foot/shoe mesh in Rest Pose is already horizontally level on the floor,
    //    even when the internal `Foot -> Toe0` bone axis slopes steeply downward (-35°..-55° on
    //    chibi / Mamefriends / short-footed / high-heeled avatars).
    //    - NEVER force vertical pitch alignment to `ref_foot_dir` (which would kink the ankle and
    //      drive the heel/slipper pom-pom below Z = 0).
    //    - Start from `Mat4::IDENTITY` so calf straightening (`lower_delta_rot`) never tilts the
    //      foot sole off the floor (zero pitch, zero roll), regardless of whether `Toes` is mapped.
    //    - Only when `Foot -> Toe0` has a non-degenerate horizontal ground-plane projection that
    //      genuinely points away from forward (`horiz_dot < 0.70`, > ~45° duck-footed/backwards),
    //      apply a pure horizontal Yaw rotation around vertical `+Z` (still zero vertical pitch).
    let foot_target_pos =
        lower_target_pos + lower_delta_rot.transform_vector3(foot_orig_pos - lower_orig_pos);
    let mut foot_delta_rot = Mat4::IDENTITY;

    if let (Some(&toe_idx), Some(ref_toe)) = (
        role_to_bone.get(&toe_role),
        find_bone_by_name(ref_skeleton, ref_name_map, &format!("{side_prefix}Toe0")),
    ) {
        let toe_dist_sq = world_pos[toe_idx].distance_squared(foot_orig_pos);
        let lower_len_sq = foot_orig_pos.distance_squared(lower_orig_pos);
        // Defense-in-depth: ignore implausibly distant toe bones (e.g. mis-mapped prop/accessory
        // bone > 1.25x calf length from the ankle) so they can never twist the foot.
        if toe_dist_sq > 1e-5
            && toe_dist_sq <= lower_len_sq * 1.5625
            && ref_toe
                .world_position()
                .distance_squared(ref_foot.world_position())
                > 1e-5
        {
            let foot_orig_dir = (world_pos[toe_idx] - foot_orig_pos).normalize();
            let ref_foot_dir = (ref_toe.world_position() - ref_foot.world_position()).normalize();
            let foot_orig_horiz = Vec3::new(foot_orig_dir.x, foot_orig_dir.y, 0.0);
            let ref_foot_horiz = Vec3::new(ref_foot_dir.x, ref_foot_dir.y, 0.0);
            // Require horizontal projection length > 1e-4 (len_sq > 1e-8)
            if foot_orig_horiz.length_squared() > 1e-8 && ref_foot_horiz.length_squared() > 1e-8 {
                let orig_h = foot_orig_horiz.normalize();
                let ref_h = ref_foot_horiz.normalize();
                let horiz_dot = orig_h.dot(ref_h).clamp(-1.0, 1.0);
                if horiz_dot < 0.70 {
                    let cross_z = orig_h.x * ref_h.y - orig_h.y * ref_h.x;
                    let yaw_rad = cross_z.atan2(horiz_dot);
                    foot_delta_rot = Mat4::from_rotation_z(yaw_rad);
                }
            }
        }
    }

    deltas[foot_idx] =
        compute_rigid_delta_from_rotation(foot_delta_rot, foot_orig_pos, foot_target_pos);
    retargeted_bones.insert(foot_idx);
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::embedded::SurvivorCatalog;
    use crate::models::SurvivorId;
    use crate::retarget::{build_bone_name_map, build_clean_core_reference_skeleton};

    #[test]
    fn leg_retarget_preserves_flat_sole_on_steep_chibi_and_heeled_feet() {
        let full_ref = SurvivorCatalog::load_reference_skeleton(SurvivorId::Zoey);
        let ref_skel = build_clean_core_reference_skeleton(&full_ref);
        let ref_map = build_bone_name_map(&ref_skel);

        let ref_thigh = find_bone_by_name(&ref_skel, &ref_map, "ValveBiped.Bip01_L_Thigh").unwrap();
        let ref_calf = find_bone_by_name(&ref_skel, &ref_map, "ValveBiped.Bip01_L_Calf").unwrap();
        let ref_foot = find_bone_by_name(&ref_skel, &ref_map, "ValveBiped.Bip01_L_Foot").unwrap();

        // Test both Kipfel (-34.57 deg) and steep chibi / Mamefriends / high-heel (-55 deg)
        for slope_deg in [34.57_f32, 55.0_f32] {
            let slope_rad = slope_deg.to_radians();
            let foot_pos = Vec3::new(5.0, 0.2, 4.0);
            let toe_len = 4.5_f32;
            let toe_pos = foot_pos
                + Vec3::new(0.0, -toe_len * slope_rad.cos(), -toe_len * slope_rad.sin());

            let world_pos = vec![
                Vec3::new(4.0, 0.0, 36.0),  // 0: LeftUpperLeg
                Vec3::new(5.0, -0.5, 19.0), // 1: LeftLowerLeg
                foot_pos,                   // 2: LeftFoot
                toe_pos,                    // 3: LeftToes (steeply downward in rest pose)
            ];
            let mut role_to_bone = HashMap::new();
            role_to_bone.insert(HumanoidBone::LeftUpperLeg, 0);
            role_to_bone.insert(HumanoidBone::LeftLowerLeg, 1);
            role_to_bone.insert(HumanoidBone::LeftFoot, 2);
            role_to_bone.insert(HumanoidBone::LeftToes, 3);

            let mut deltas = vec![Mat4::IDENTITY; 4];
            let mut retargeted = HashSet::new();
            retarget_leg_chain(
                true,
                &role_to_bone,
                &world_pos,
                &ref_skel,
                &ref_map,
                Vec3::splat(f32::INFINITY),
                Vec3::splat(f32::NEG_INFINITY),
                &mut deltas,
                &mut retargeted,
            );

            assert!(retargeted.contains(&0));
            assert!(retargeted.contains(&1));
            assert!(retargeted.contains(&2));

            // Thigh -> Calf and Calf -> Foot must still align strictly to reference axes
            let new_thigh = deltas[0].transform_point3(world_pos[0]);
            let new_calf = deltas[0].transform_point3(world_pos[1]);
            let actual_thigh_dir = (new_calf - new_thigh).normalize();
            let expected_thigh_dir =
                (ref_calf.world_position() - ref_thigh.world_position()).normalize();
            assert!(actual_thigh_dir.dot(expected_thigh_dir) > 0.9999);

            let new_calf_2 = deltas[1].transform_point3(world_pos[1]);
            let new_foot = deltas[1].transform_point3(world_pos[2]);
            assert!((new_calf - new_calf_2).length() < 1e-4);
            let actual_calf_dir = (new_foot - new_calf_2).normalize();
            let expected_calf_dir =
                (ref_foot.world_position() - ref_calf.world_position()).normalize();
            assert!(actual_calf_dir.dot(expected_calf_dir) > 0.9999);

            // Foot sole must stay 100% level (zero vertical pitch, zero roll)
            let sole_normal_after = deltas[2].transform_vector3(Vec3::Z).normalize();
            assert!(
                sole_normal_after.dot(Vec3::Z) > 0.99999,
                "slope -{slope_deg} deg must not pitch/roll foot sole: normal={sole_normal_after:?}"
            );

            // Flat sole points resting at z = 0 (heel & forefoot) must remain coplanar at equal Z
            let heel_pt = Vec3::new(foot_pos.x, foot_pos.y + 2.0, 0.0);
            let forefoot_pt = Vec3::new(foot_pos.x, foot_pos.y - 5.0, 0.0);
            let heel_after = deltas[2].transform_point3(heel_pt);
            let forefoot_after = deltas[2].transform_point3(forefoot_pt);
            assert!(
                (heel_after.z - forefoot_after.z).abs() < 1e-4,
                "slope -{slope_deg} deg sole must remain horizontal: heel_z={}, forefoot_z={}",
                heel_after.z,
                forefoot_after.z
            );
            // Foot -> Toe direction must be preserved (zero upward pitch warp)
            let orig_foot_dir = (world_pos[3] - world_pos[2]).normalize();
            let new_foot_dir =
                (deltas[2].transform_point3(world_pos[3]) - deltas[2].transform_point3(world_pos[2]))
                    .normalize();
            assert!(
                new_foot_dir.dot(orig_foot_dir) > 0.99999,
                "slope -{slope_deg} deg should preserve original foot->toe slope"
            );
        }
    }

    #[test]
    fn leg_retarget_keeps_adult_foot_level_with_splayed_apose_calf() {
        let full_ref = SurvivorCatalog::load_reference_skeleton(SurvivorId::Zoey);
        let ref_skel = build_clean_core_reference_skeleton(&full_ref);
        let ref_map = build_bone_name_map(&ref_skel);

        // Standard adult avatar (-10 deg foot slope) with splayed A-pose leg (~6 deg outward)
        let foot_pos = Vec3::new(9.0, 0.5, 3.0);
        let slope_rad = 10.0_f32.to_radians();
        let toe_pos = foot_pos + Vec3::new(0.0, -5.0 * slope_rad.cos(), -5.0 * slope_rad.sin());
        let world_pos = vec![
            Vec3::new(4.0, 0.0, 36.0),  // 0: LeftUpperLeg
            Vec3::new(7.5, -1.0, 19.0), // 1: LeftLowerLeg (splayed outward)
            foot_pos,                   // 2: LeftFoot
            toe_pos,                    // 3: LeftToes
        ];
        let mut role_to_bone = HashMap::new();
        role_to_bone.insert(HumanoidBone::LeftUpperLeg, 0);
        role_to_bone.insert(HumanoidBone::LeftLowerLeg, 1);
        role_to_bone.insert(HumanoidBone::LeftFoot, 2);
        role_to_bone.insert(HumanoidBone::LeftToes, 3);

        let mut deltas = vec![Mat4::IDENTITY; 4];
        let mut retargeted = HashSet::new();
        retarget_leg_chain(
            true,
            &role_to_bone,
            &world_pos,
            &ref_skel,
            &ref_map,
            Vec3::splat(f32::INFINITY),
            Vec3::splat(f32::NEG_INFINITY),
            &mut deltas,
            &mut retargeted,
        );

        // Straightening the splayed calf must NOT introduce sideways sole roll or pitch
        let sole_normal_after = deltas[2].transform_vector3(Vec3::Z).normalize();
        assert!(
            sole_normal_after.dot(Vec3::Z) > 0.99999,
            "splayed calf straightening tilted foot sole: {sole_normal_after:?}"
        );
        let sole_inner = deltas[2].transform_point3(Vec3::new(foot_pos.x - 1.5, foot_pos.y - 2.0, 0.0));
        let sole_outer = deltas[2].transform_point3(Vec3::new(foot_pos.x + 1.5, foot_pos.y - 2.0, 0.0));
        assert!(
            (sole_inner.z - sole_outer.z).abs() < 1e-4,
            "foot sole should have zero sideways roll: inner_z={}, outer_z={}",
            sole_inner.z,
            sole_outer.z
        );
    }

    #[test]
    fn leg_retarget_applies_pure_yaw_for_extreme_duck_footed_or_inverted_foot() {
        let full_ref = SurvivorCatalog::load_reference_skeleton(SurvivorId::Zoey);
        let ref_skel = build_clean_core_reference_skeleton(&full_ref);
        let ref_map = build_bone_name_map(&ref_skel);
        let ref_foot = find_bone_by_name(&ref_skel, &ref_map, "ValveBiped.Bip01_L_Foot").unwrap();
        let ref_toe = find_bone_by_name(&ref_skel, &ref_map, "ValveBiped.Bip01_L_Toe0").unwrap();
        let ref_dir = (ref_toe.world_position() - ref_foot.world_position()).normalize();
        let ref_h = Vec3::new(ref_dir.x, ref_dir.y, 0.0).normalize();

        let foot_pos = Vec3::new(5.0, 0.0, 3.5);
        // Case A: 80 deg sideways duck-footed with -35 deg downward slope
        // Case B: 180 deg backwards with -35 deg downward slope
        for bad_toe_offset in [
            Vec3::new(4.0, -0.7, -2.8), // sideways duck-footed
            Vec3::new(0.0, 4.0, -2.8),  // backwards
        ] {
            let world_pos = vec![
                Vec3::new(4.0, 0.0, 36.0),
                Vec3::new(5.0, -0.5, 19.0),
                foot_pos,
                foot_pos + bad_toe_offset,
            ];
            let mut role_to_bone = HashMap::new();
            role_to_bone.insert(HumanoidBone::LeftUpperLeg, 0);
            role_to_bone.insert(HumanoidBone::LeftLowerLeg, 1);
            role_to_bone.insert(HumanoidBone::LeftFoot, 2);
            role_to_bone.insert(HumanoidBone::LeftToes, 3);

            let mut deltas = vec![Mat4::IDENTITY; 4];
            let mut retargeted = HashSet::new();
            retarget_leg_chain(
                true,
                &role_to_bone,
                &world_pos,
                &ref_skel,
                &ref_map,
                Vec3::splat(f32::INFINITY),
                Vec3::splat(f32::NEG_INFINITY),
                &mut deltas,
                &mut retargeted,
            );

            // Vertical UP (+Z) must be strictly preserved (pure horizontal Yaw, zero pitch)
            let up_after = deltas[2].transform_vector3(Vec3::Z).normalize();
            assert!(
                up_after.dot(Vec3::Z) > 0.99999,
                "yaw correction must not pitch foot sole: {up_after:?}"
            );

            // Horizontal projection of transformed foot->toe must align with ref_h
            let new_dir = (deltas[2].transform_point3(world_pos[3])
                - deltas[2].transform_point3(world_pos[2]))
            .normalize();
            let new_h = Vec3::new(new_dir.x, new_dir.y, 0.0).normalize();
            assert!(
                new_h.dot(ref_h) > 0.999,
                "horizontal yaw should align to ref forward: {new_h:?} vs {ref_h:?}"
            );
            // Vertical Z component of foot->toe must be unchanged
            let orig_dir = bad_toe_offset.normalize();
            assert!((new_dir.z - orig_dir.z).abs() < 1e-4);
        }

        // Case C: Degenerate vertical foot->toe (zero horizontal projection) -> Mat4::IDENTITY
        let world_pos_deg = vec![
            Vec3::new(4.0, 0.0, 36.0),
            Vec3::new(5.0, -0.5, 19.0),
            foot_pos,
            foot_pos + Vec3::new(0.0, 0.0, -3.5),
        ];
        let mut role_to_bone = HashMap::new();
        role_to_bone.insert(HumanoidBone::LeftUpperLeg, 0);
        role_to_bone.insert(HumanoidBone::LeftLowerLeg, 1);
        role_to_bone.insert(HumanoidBone::LeftFoot, 2);
        role_to_bone.insert(HumanoidBone::LeftToes, 3);
        let mut deltas = vec![Mat4::IDENTITY; 4];
        let mut retargeted = HashSet::new();
        retarget_leg_chain(
            true,
            &role_to_bone,
            &world_pos_deg,
            &ref_skel,
            &ref_map,
            Vec3::splat(f32::INFINITY),
            Vec3::splat(f32::NEG_INFINITY),
            &mut deltas,
            &mut retargeted,
        );
        assert!(deltas[2].transform_vector3(Vec3::Z).dot(Vec3::Z) > 0.99999);
    }

    #[test]
    fn leg_retarget_keeps_foot_level_when_toes_unmapped() {
        let full_ref = SurvivorCatalog::load_reference_skeleton(SurvivorId::Zoey);
        let ref_skel = build_clean_core_reference_skeleton(&full_ref);
        let ref_map = build_bone_name_map(&ref_skel);

        let world_pos = vec![
            Vec3::new(4.0, 0.0, 36.0),  // 0: LeftUpperLeg
            Vec3::new(7.5, -1.0, 19.0), // 1: LeftLowerLeg (splayed A-pose)
            Vec3::new(9.0, 0.5, 3.0),   // 2: LeftFoot (LeftToes intentionally unmapped!)
        ];
        let mut role_to_bone = HashMap::new();
        role_to_bone.insert(HumanoidBone::LeftUpperLeg, 0);
        role_to_bone.insert(HumanoidBone::LeftLowerLeg, 1);
        role_to_bone.insert(HumanoidBone::LeftFoot, 2);

        let mut deltas = vec![Mat4::IDENTITY; 3];
        let mut retargeted = HashSet::new();
        retarget_leg_chain(
            true,
            &role_to_bone,
            &world_pos,
            &ref_skel,
            &ref_map,
            Vec3::splat(f32::INFINITY),
            Vec3::splat(f32::NEG_INFINITY),
            &mut deltas,
            &mut retargeted,
        );

        assert!(retargeted.contains(&2));
        // Even without LeftToes mapped, foot_delta_rot must be Mat4::IDENTITY (zero roll/pitch)
        let up_after = deltas[2].transform_vector3(Vec3::Z);
        let fwd_after = deltas[2].transform_vector3(-Vec3::Y);
        assert!(up_after.dot(Vec3::Z) > 0.99999);
        assert!(fwd_after.dot(-Vec3::Y) > 0.99999);
    }
}
