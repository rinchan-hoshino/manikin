//! 3rd-person world-model and 1st-person `v_arms` VRChat-to-L4D2 avatar retargeting orchestrator.
//!
//! Coordinates the modular retargeting passes in [`crate::retarget`]:
//! 1. Humanoid bone auto-mapping and initial blendshape baking
//! 2. Orientation detection (`flip_180`) and uniform height scaling (`64.602209"` median survivor)
//! 3. Bodygroup 31-slot enforcement, zero-scale bone sanitization, and occluded body-skin culling
//! 4. Top-down anatomical pose retargeting (`UpperArm -> Forearm -> Hand -> 30 fingers`, legs,
//!    virtual limb drivers, constraints) with Dual-Quaternion Skinning (DQS), lateral upper-arm
//!    sleeve coherence, and post-retarget foot grounding calibration
//! 5. Core ValveBiped proportion skeleton + `<= 124`-bone budget collapse (protecting active
//!    PhysBone chains) + Source `$jigglebone` solving + bone constraint remapping
//! 6. Spine/Ulna/RotationConstraint/skirt weight post-processing, anime face/eye concave normal
//!    proxy, Top-3 StudioMDL weight normalization, and `.vta` facial flex channel retargeting
//! 7. 1st-person 36-bone `v_arms` viewmodel arm isolation, intact bare-arm fallback, DQS
//!    retargeting, glove/sleeve culling, flare compression, and proximal boundary capping

use std::borrow::Cow;
use std::collections::{BTreeMap, HashMap, HashSet};

use glam::{Mat4, Vec3};
use manikin_i18n::{tr, tr_fmt, ResolvedLanguage, TrKey};

use crate::bone_mapper::HumanoidBoneAutoMapper;
use crate::embedded::SurvivorCatalog;
use crate::exporters::{
    RetargetedMeshPart, RetargetedModel, RetargetedSubMesh,
};
use crate::math::{direction_y_up_to_source, meters_y_up_to_source_inches, DualQuaternion};
use crate::models::{
    AvatarBone, AvatarMeshPart, AvatarScene, HumanoidBone, PartExportMode, RetargetOptions,
    SmdBone,
};
use crate::retarget::arms::{
    build_top_down_pose_retarget_deltas, compute_avatar_arm_drop_degrees,
    compute_reference_arm_drop_degrees,
};
use crate::retarget::bones::{
    apply_vertex_weight_post_processing, build_clean_core_reference_skeleton,
    build_core_proportion_skeleton_and_collapse, build_retargeted_bone_constraints,
    build_weight_post_process_context, create_top3_normalized_vertex,
};
use crate::retarget::cull::{
    apply_lateral_sleeve_coherent_weights, build_lateral_sleeve_coherence_context,
    cull_occluded_body_skin_parts, identify_humanoid_body_skin_candidate_parts,
    sanitize_zero_scale_bone_geometry, should_skip_lateral_sleeve_coherence,
    DEFAULT_MIN_BODY_SKIN_CANDIDATE_VERTICES,
};
use crate::retarget::dqs::blend_dual_quaternions;
use crate::retarget::height::{
    calibrate_post_retarget_grounding, collect_grounding_limb_bone_sets,
    compute_grounding_min_z, compute_height_scale_and_root_shift, has_assigned_material,
};
use crate::retarget::physbone::{
    apply_physbone_jiggle_to_proportion_skeleton, collect_active_physbone_indices,
    detect_zero_scale_bone_subtrees,
};
use crate::retarget::viewmodel::{
    build_first_person_arms_mesh, build_first_person_recommended_part_names, contains_name_ci,
    has_external_arm_covering_part_in_1p, recommend_include_in_first_person_arms,
    resolve_first_person_source_mesh,
};
use crate::retarget::vta::{
    build_face_normal_proxy_context, build_retargeted_flex_channels, has_part_face_signals,
    remap_anime_face_or_eye_normal, resolve_preserved_or_geometric_normal,
};
use crate::retarget::{
    build_bone_name_map, humanoid_to_valve_biped, CompiledRetargetContext,
    WeightPostProcessContext, HARD_MAX_BONES,
};

/// Orchestrates 3rd-person VRChat-to-L4D2 avatar retargeting and reusable live-preview context
/// compilation.
pub struct AvatarRetargetPipeline;

impl AvatarRetargetPipeline {
    /// Retargets `scene` into a 3rd-person [`RetargetedModel`] using English diagnostic warnings.
    pub fn process(scene: &mut AvatarScene, options: &RetargetOptions) -> RetargetedModel {
        Self::process_with_language(scene, options, ResolvedLanguage::En)
    }

    /// Retargets `scene` into a 3rd-person [`RetargetedModel`] with localized warnings in `lang`.
    pub fn process_with_language(
        scene: &mut AvatarScene,
        options: &RetargetOptions,
        lang: ResolvedLanguage,
    ) -> RetargetedModel {
        HumanoidBoneAutoMapper::fill_missing_humanoid_roles(scene);

        for part in &mut scene.mesh_parts {
            part.bake_initial_blend_shapes();
        }

        let survivor = SurvivorCatalog::get(options.target_survivor).clone();
        let full_ref_skeleton = SurvivorCatalog::load_reference_skeleton(options.target_survivor);
        let ref_skeleton = build_clean_core_reference_skeleton(&full_ref_skeleton);
        let ref_name_map = build_bone_name_map(&ref_skeleton);

        // 1 & 2. Detect orientation (flip_180) and compute uniform height scale + initial X/Y/Z shift.
        let height_norm =
            compute_height_scale_and_root_shift(scene, &ref_skeleton, &ref_name_map, options);
        let flip_180 = height_norm.flip_180;
        let auto_uniform_scale = height_norm.auto_uniform_scale;
        let height_scale = height_norm.height_scale;
        let mut src_bone_world_pos = height_norm.src_bone_world_pos;

        let (foot_src_bones, calf_src_bones) = collect_grounding_limb_bone_sets(scene);

        // 3. Resolve visible mesh parts, enforce Source 31-slot L4N bodygroup cap, sanitize
        //    zero-scale bone subtrees, and cull deeply occluded inner-body skin in bind-pose meters
        //    BEFORE A-pose retargeting.
        struct ResolvedPartEntry<'a> {
            part: Cow<'a, AvatarMeshPart>,
            mode: PartExportMode,
            bodygroup_group: Option<String>,
            bodygroup_option_index: i32,
        }

        let mut part_warnings: Vec<String> = Vec::new();
        let mut matched_part_names: HashSet<String> = HashSet::new();
        let mut bodygroup_count = 0usize;
        let mut seen_bodygroup_groups: HashSet<String> = HashSet::new();

        let is_zero_scale_bone = detect_zero_scale_bone_subtrees(&scene.bones);
        let mut sanitized_resolved: Vec<ResolvedPartEntry<'_>> =
            Vec::with_capacity(scene.mesh_parts.len());

        for orig_part in &scene.mesh_parts {
            let (mut mode, explicitly_configured) =
                lookup_part_mode_ci(&options.part_modes, orig_part);
            if explicitly_configured {
                matched_part_names.insert(orig_part.name.to_ascii_lowercase());
            }
            if mode == PartExportMode::Hidden {
                continue;
            }

            let mut bg_group: Option<String> = None;
            let mut bg_option_index: i32 = 1;

            if mode == PartExportMode::BodygroupToggle {
                if let Some(raw_group) =
                    lookup_str_map_ci(&options.part_bodygroup_groups, &orig_part.name)
                {
                    let trimmed = raw_group.trim();
                    if !trimmed.is_empty() {
                        bg_group = Some(trimmed.to_owned());
                    }
                }
                if let Some(raw_opt) =
                    lookup_i32_map_ci(&options.part_bodygroup_options, &orig_part.name)
                {
                    bg_option_index = raw_opt.clamp(1, 8);
                }

                let consumes_new_slot = bg_group
                    .as_ref()
                    .map(|g| !seen_bodygroup_groups.contains(&g.to_ascii_lowercase()))
                    .unwrap_or(true);

                if consumes_new_slot && bodygroup_count >= RetargetOptions::MAX_L4N_BODYGROUPS {
                    let limit_str = RetargetOptions::MAX_L4N_BODYGROUPS.to_string();
                    part_warnings.push(tr_fmt(
                        lang,
                        TrKey::RetargetBodygroupLimitExceeded,
                        &[("part", orig_part.name.as_str()), ("limit", limit_str.as_str())],
                    ));
                    mode = PartExportMode::AlwaysVisible;
                    bg_group = None;
                    bg_option_index = 1;
                } else if consumes_new_slot {
                    bodygroup_count += 1;
                    if let Some(g) = &bg_group {
                        seen_bodygroup_groups.insert(g.to_ascii_lowercase());
                    }
                }
            }

            let sanitized = match sanitize_zero_scale_bone_geometry(orig_part, &is_zero_scale_bone)
            {
                Some(cleaned) => Cow::Owned(cleaned),
                None => Cow::Borrowed(orig_part),
            };

            sanitized_resolved.push(ResolvedPartEntry {
                part: sanitized,
                mode,
                bodygroup_group: bg_group,
                bodygroup_option_index: bg_option_index,
            });
        }

        for configured_part in options.part_modes.keys() {
            if !matched_part_names.contains(&configured_part.to_ascii_lowercase()) {
                part_warnings.push(tr_fmt(
                    lang,
                    TrKey::RetargetConfiguredPartNotFound,
                    &[
                        ("part", configured_part.as_str()),
                        ("scene", scene.name.as_str()),
                    ],
                ));
            }
        }

        let resolved_part_modes: Vec<(&AvatarMeshPart, PartExportMode)> = sanitized_resolved
            .iter()
            .map(|rp| (rp.part.as_ref(), rp.mode))
            .collect();
        let mut culled_by_index = cull_occluded_body_skin_parts(
            scene,
            &resolved_part_modes,
            DEFAULT_MIN_BODY_SKIN_CANDIDATE_VERTICES,
        );
        let first_person_recommended_set = build_first_person_recommended_part_names(scene);

        struct ActivePartEntry<'a> {
            sanitized_idx: usize,
            source: Cow<'a, AvatarMeshPart>,
            original_source: &'a AvatarMeshPart,
            was_culled: bool,
            mode: PartExportMode,
            bodygroup_group: Option<String>,
            bodygroup_option_index: i32,
            pos: Vec<Vec3>,
            pre_dqs_pos: Vec<Vec3>,
            nrm: Vec<Vec3>,
        }

        let mut active_parts: Vec<ActivePartEntry<'_>> =
            Vec::with_capacity(sanitized_resolved.len());
        for (idx, entry) in sanitized_resolved.iter().enumerate() {
            let (effective, was_culled): (Cow<'_, AvatarMeshPart>, bool) =
                match culled_by_index.remove(&idx) {
                    Some(culled) => (Cow::Owned(culled), true),
                    None => (Cow::Borrowed(entry.part.as_ref()), false),
                };
            if effective.vertices.len() < 3 {
                continue;
            }

            let vert_count = effective.vertices.len();
            let mut pos = Vec::with_capacity(vert_count);
            let mut nrm = Vec::with_capacity(vert_count);
            for v in &effective.vertices {
                pos.push(meters_y_up_to_source_inches(
                    v.position,
                    height_scale,
                    flip_180,
                ));
                nrm.push(direction_y_up_to_source(v.normal, flip_180));
            }

            active_parts.push(ActivePartEntry {
                sanitized_idx: idx,
                source: effective,
                original_source: entry.part.as_ref(),
                was_culled,
                mode: entry.mode,
                bodygroup_group: entry.bodygroup_group.clone(),
                bodygroup_option_index: entry.bodygroup_option_index,
                pos,
                pre_dqs_pos: Vec::new(),
                nrm,
            });
        }

        // Re-anchor pre-DQS grounding minZ on post-cull active parts (preserving exact X/Y shift).
        let has_any_materialed_active = active_parts
            .iter()
            .any(|ap| has_assigned_material(ap.source.as_ref()));
        let active_pos_refs: Vec<(&AvatarMeshPart, &[Vec3])> = active_parts
            .iter()
            .map(|ap| (ap.source.as_ref(), ap.pos.as_slice()))
            .collect();
        let min_z = compute_grounding_min_z(
            &active_pos_refs,
            has_any_materialed_active,
            &foot_src_bones,
            &calf_src_bones,
        );
        let mut auto_ground_shift = if min_z.is_finite() { -min_z } else { 0.0 };
        let total_z_shift = auto_ground_shift + options.ground_offset_inches;
        let root_shift = Vec3::new(
            height_norm.root_shift.x,
            height_norm.root_shift.y,
            total_z_shift,
        );

        let bone_z_delta = root_shift.z - height_norm.root_shift.z;
        if bone_z_delta.abs() > 1e-6 {
            for p in &mut src_bone_world_pos {
                p.z += bone_z_delta;
            }
        }
        for ap in &mut active_parts {
            for p in &mut ap.pos {
                *p += root_shift;
            }
            ap.pre_dqs_pos = ap.pos.clone();
        }

        // 4. Top-down 3D anatomical pose retargeting + Dual-Quaternion Skinning (DQS).
        let ref_arm_drop_deg = compute_reference_arm_drop_degrees(&ref_skeleton, &ref_name_map);
        let avatar_arm_drop_deg = compute_avatar_arm_drop_degrees(scene, &src_bone_world_pos);
        let auto_arm_fold_deg = (ref_arm_drop_deg - avatar_arm_drop_deg).clamp(-20.0, 75.0);

        let mut mesh_min = Vec3::splat(f32::INFINITY);
        let mut mesh_max = Vec3::splat(f32::NEG_INFINITY);
        for ap in &active_parts {
            for &p in &ap.pos {
                mesh_min = mesh_min.min(p);
                mesh_max = mesh_max.max(p);
            }
        }

        // Capture pre-DQS lateral upper-arm sleeve coherence before folding into A-pose.
        let lateral_sleeve_ctx = build_lateral_sleeve_coherence_context(scene, &src_bone_world_pos);

        let bone_retarget_deltas = build_top_down_pose_retarget_deltas(
            scene,
            &src_bone_world_pos,
            &ref_skeleton,
            &ref_name_map,
            options.arm_fold_angle_deg,
            mesh_min,
            mesh_max,
            Some(&mut part_warnings),
        );

        let mut bone_retarget_dqs: Vec<DualQuaternion> =
            Vec::with_capacity(bone_retarget_deltas.len());
        for (i, &delta) in bone_retarget_deltas.iter().enumerate() {
            bone_retarget_dqs.push(DualQuaternion::from_rigid_matrix(delta));
            if i < src_bone_world_pos.len() {
                src_bone_world_pos[i] = delta.transform_point3(src_bone_world_pos[i]);
            }
        }

        for ap in &mut active_parts {
            let skip_lateral_sleeve = should_skip_lateral_sleeve_coherence(ap.source.as_ref(), scene);
            for i in 0..ap.pos.len() {
                let mut pairs = ap.source.vertices[i].weights.pairs();
                if let Some(ref lsc) = lateral_sleeve_ctx {
                    if !skip_lateral_sleeve {
                        apply_lateral_sleeve_coherent_weights(&mut pairs, ap.pos[i], lsc);
                    }
                }
                let (blended_dq, has_weights) = blend_dual_quaternions(&pairs, &bone_retarget_dqs);
                if has_weights {
                    ap.pos[i] = blended_dq.transform_point(ap.pos[i]);
                    ap.nrm[i] = blended_dq.transform_normal(ap.nrm[i]);
                }
            }
        }

        // Post-retarget foot grounding calibration.
        let applied_post_ground_delta = if !active_parts.is_empty() {
            let taken_pos: Vec<Vec<Vec3>> = active_parts
                .iter_mut()
                .map(|ap| std::mem::take(&mut ap.pos))
                .collect();
            let mut grounding_pairs: Vec<(&AvatarMeshPart, Vec<Vec3>)> = active_parts
                .iter()
                .zip(taken_pos)
                .map(|(ap, pos)| (ap.source.as_ref(), pos))
                .collect();
            let delta = calibrate_post_retarget_grounding(
                scene,
                &mut src_bone_world_pos,
                &mut grounding_pairs,
                options.ground_offset_inches,
            );
            let updated_pos: Vec<Vec<Vec3>> =
                grounding_pairs.into_iter().map(|(_, pos)| pos).collect();
            for (ap, pos) in active_parts.iter_mut().zip(updated_pos) {
                ap.pos = pos;
            }
            auto_ground_shift += delta;
            delta
        } else {
            0.0
        };

        // 5. Compute per-source-bone total vertex weight across active meshes.
        let mut src_bone_weight_sum = vec![0.0f64; scene.bones.len()];
        for ap in &active_parts {
            for v in &ap.source.vertices {
                for (b, w) in v.weights.pairs() {
                    if b >= 0 && (b as usize) < src_bone_weight_sum.len() && w > 0.0 {
                        src_bone_weight_sum[b as usize] += w as f64;
                    }
                }
            }
        }

        // 6. Core ValveBiped proportion skeleton, <= 124 bone collapse (protecting active PhysBone
        //    chains), PhysBone `$jigglebone` solver, and retargeted bone constraints.
        let max_bones = options
            .max_bone_count
            .clamp(ref_skeleton.len(), HARD_MAX_BONES);
        let (proportion_skeleton, src_to_final_bone, collapsed_count, skel_warnings) =
            build_proportion_skeleton_and_jiggle(
                scene,
                &ref_skeleton,
                &src_bone_world_pos,
                &src_bone_weight_sum,
                &is_zero_scale_bone,
                max_bones,
                options,
                height_scale,
                flip_180,
                lang,
            );

        let retargeted_constraints = build_retargeted_bone_constraints(
            scene,
            &src_to_final_bone,
            ref_skeleton.len(),
            &proportion_skeleton,
        );

        // 7. Remap vertices to final bone indices, apply spine/ulna/constraint/skirt weight
        //    post-processing, anime face/eye normal proxy, Top-3 normalization, and VTA flexes.
        let weight_ctx = build_weight_post_process_context(
            scene,
            &proportion_skeleton,
            &src_to_final_bone,
            ref_skeleton.len(),
            options.skirt_thigh_blend,
            height_scale,
        );
        let face_normal_ctx = build_face_normal_proxy_context(
            scene,
            &proportion_skeleton,
            &src_bone_world_pos,
            &src_to_final_bone,
            active_parts
                .iter()
                .map(|ap| (ap.source.as_ref(), ap.pos.as_slice())),
        );

        let mut retargeted_parts: Vec<RetargetedMeshPart> = Vec::with_capacity(active_parts.len());
        let mut accum: HashMap<i32, f32> = HashMap::with_capacity(8);

        for ap in &active_parts {
            let mut r_part = RetargetedMeshPart {
                name: ap.source.name.clone(),
                export_mode: ap.mode,
                bodygroup_group: ap.bodygroup_group.clone(),
                bodygroup_option_index: ap.bodygroup_option_index,
                default_active: ap.source.default_active,
                vertices: Vec::with_capacity(ap.pos.len()),
                sub_meshes: Vec::with_capacity(ap.source.sub_meshes.len()),
                flex_channels: Vec::new(),
                ..RetargetedMeshPart::default()
            };

            let part_has_face_signals = has_part_face_signals(ap.source.as_ref(), &face_normal_ctx);
            let skip_lateral_sleeve =
                should_skip_lateral_sleeve_coherence(ap.source.as_ref(), scene);

            for i in 0..ap.pos.len() {
                accum.clear();
                let mut pairs = ap.source.vertices[i].weights.pairs();
                if let Some(ref lsc) = lateral_sleeve_ctx {
                    if !skip_lateral_sleeve {
                        apply_lateral_sleeve_coherent_weights(&mut pairs, ap.pre_dqs_pos[i], lsc);
                    }
                }

                accumulate_remapped_vertex_weights(
                    &pairs,
                    &src_to_final_bone,
                    proportion_skeleton.len(),
                    &weight_ctx,
                    &mut accum,
                );

                let v_pos = ap.pos[i];
                let v_nrm = resolve_preserved_or_geometric_normal(&ap.pos, i, ap.nrm[i]);
                let v_nrm = remap_anime_face_or_eye_normal(
                    v_pos,
                    v_nrm,
                    &pairs,
                    &src_to_final_bone,
                    part_has_face_signals,
                    &face_normal_ctx,
                );
                apply_vertex_weight_post_processing(
                    v_pos,
                    v_nrm,
                    &mut accum,
                    &proportion_skeleton,
                    &weight_ctx,
                );

                r_part.vertices.push(create_top3_normalized_vertex(
                    v_pos,
                    v_nrm,
                    ap.source.vertices[i].uv,
                    &accum,
                    weight_ctx.pelvis_id,
                ));
            }

            for sm in &ap.source.sub_meshes {
                r_part.sub_meshes.push(RetargetedSubMesh {
                    material_index: sm.material_index,
                    start_vertex: sm.start_vertex,
                    vertex_count: sm.vertex_count,
                });
            }

            if !ap.source.blend_shapes.is_empty() {
                r_part.flex_channels = build_retargeted_flex_channels(
                    ap.source.as_ref(),
                    scene.facial_mapping.as_ref(),
                    &bone_retarget_dqs,
                    height_scale,
                    flip_180,
                );
            }

            retargeted_parts.push(r_part);
        }

        // 8. Optionally build 1st-person 36-bone viewmodel arms (`v_arms`).
        let mut viewmodel_skeleton: Vec<SmdBone> = Vec::new();
        let mut first_person_arms: Option<RetargetedMeshPart> = None;
        if options.generate_first_person_arms {
            struct Included1PEntry<'a> {
                sanitized_idx: usize,
                original_source: &'a AvatarMeshPart,
                was_culled: bool,
                retargeted: &'a RetargetedMeshPart,
                mode: PartExportMode,
            }

            let mut included_1p_entries: Vec<Included1PEntry<'_>> = Vec::new();
            for (ap, r_part) in active_parts.iter().zip(retargeted_parts.iter()) {
                if ap.mode == PartExportMode::Hidden {
                    continue;
                }
                let include_in_1p = lookup_bool_map_ci(
                    &options.first_person_arm_part_overrides,
                    &ap.original_source.name,
                )
                .unwrap_or_else(|| {
                    contains_name_ci(&first_person_recommended_set, &ap.original_source.name)
                });
                if include_in_1p {
                    included_1p_entries.push(Included1PEntry {
                        sanitized_idx: ap.sanitized_idx,
                        original_source: ap.original_source,
                        was_culled: ap.was_culled,
                        retargeted: r_part,
                        mode: ap.mode,
                    });
                }
            }

            let mut first_person_arm_parts: Vec<RetargetedMeshPart> =
                Vec::with_capacity(included_1p_entries.len());
            if !included_1p_entries.is_empty() {
                let total_scene_verts: usize =
                    scene.mesh_parts.iter().map(|p| p.vertices.len()).sum();
                let min_candidate_verts = if total_scene_verts < 12_000 {
                    0
                } else {
                    DEFAULT_MIN_BODY_SKIN_CANDIDATE_VERTICES
                };
                let body_skin_indices = identify_humanoid_body_skin_candidate_parts(
                    scene,
                    &resolved_part_modes,
                    min_candidate_verts,
                );
                let included_1p_flags: Vec<(&AvatarMeshPart, bool)> = included_1p_entries
                    .iter()
                    .map(|e| (e.original_source, body_skin_indices.contains(&e.sanitized_idx)))
                    .collect();
                let has_external_arm_cover =
                    has_external_arm_covering_part_in_1p(scene, &included_1p_flags);

                for entry in &included_1p_entries {
                    let is_body_part = body_skin_indices.contains(&entry.sanitized_idx);
                    let src_for_1p = resolve_first_person_source_mesh(
                        entry.original_source,
                        is_body_part,
                        has_external_arm_cover,
                    );
                    if !entry.was_culled && std::ptr::eq(src_for_1p, entry.original_source) {
                        first_person_arm_parts.push(entry.retargeted.clone());
                    } else {
                        first_person_arm_parts.push(Self::retarget_part_geometry_only(
                            src_for_1p,
                            entry.mode,
                            height_scale,
                            flip_180,
                            root_shift,
                            applied_post_ground_delta,
                            &bone_retarget_dqs,
                            &src_to_final_bone,
                            &proportion_skeleton,
                            &weight_ctx,
                        ));
                    }
                }
            }

            viewmodel_skeleton = SurvivorCatalog::load_viewmodel_skeleton(options.target_survivor);
            if !first_person_arm_parts.is_empty() {
                first_person_arms = build_first_person_arms_mesh(
                    &first_person_arm_parts,
                    &proportion_skeleton,
                    &viewmodel_skeleton,
                    Some(&scene.materials),
                    None,
                );
            }
        }

        let mut result = RetargetedModel::new(survivor);
        result.original_bone_count = scene.bones.len();
        result.collapsed_bone_count = collapsed_count;
        result.auto_arm_fold_applied_deg = auto_arm_fold_deg;
        result.auto_ground_offset_inches = auto_ground_shift;
        result.auto_height_scale_applied = auto_uniform_scale;
        result.reference_skeleton = ref_skeleton;
        result.proportion_skeleton = proportion_skeleton;
        result.mesh_parts = retargeted_parts;
        result.materials = scene.materials.clone();
        result.bone_constraints = retargeted_constraints;
        for (grp_key, &include_blank) in &options.bodygroup_include_blank_overrides {
            let trimmed = grp_key.trim();
            if !trimmed.is_empty() {
                result
                    .bodygroup_include_blank_overrides
                    .insert(trimmed.to_owned(), include_blank);
            }
        }
        result.viewmodel_skeleton = viewmodel_skeleton;
        result.viewmodel_arms_mesh = first_person_arms;
        result.warnings.extend(part_warnings);
        result.warnings.extend(skel_warnings);

        result
    }

    /// Builds an anchored, reusable [`CompiledRetargetContext`] using English warnings.
    pub fn build_compiled_context(
        base_scene: &mut AvatarScene,
        options: &RetargetOptions,
    ) -> CompiledRetargetContext {
        Self::build_compiled_context_with_language(base_scene, options, ResolvedLanguage::En)
    }

    /// Builds an anchored, reusable [`CompiledRetargetContext`] for a scene and global retargeting
    /// parameters, with localized warnings in `lang`.
    ///
    /// Grounding, height scale, and arm-pivot envelope are anchored on the scene's `default_active`
    /// meshes (falling back to all non-empty meshes), while bone weight accumulation covers ALL
    /// mesh parts so any part can be toggled on/off in O(1) via [`Self::retarget_part`] without
    /// rebuilding the skeleton.
    pub fn build_compiled_context_with_language(
        base_scene: &mut AvatarScene,
        options: &RetargetOptions,
        lang: ResolvedLanguage,
    ) -> CompiledRetargetContext {
        HumanoidBoneAutoMapper::fill_missing_humanoid_roles(base_scene);

        for part in &mut base_scene.mesh_parts {
            part.bake_initial_blend_shapes();
        }

        let survivor = SurvivorCatalog::get(options.target_survivor).clone();
        let full_ref_skeleton = SurvivorCatalog::load_reference_skeleton(options.target_survivor);
        let ref_skeleton = build_clean_core_reference_skeleton(&full_ref_skeleton);
        let ref_name_map = build_bone_name_map(&ref_skeleton);

        // Anchor height scaling & pre-DQS grounding strictly on default-active meshes (falling back
        // to all non-empty meshes), independent of transient per-part toggle modes.
        let has_default_active_parts = base_scene
            .mesh_parts
            .iter()
            .any(|p| p.default_active && !p.vertices.is_empty());

        let mut anchor_options = options.clone();
        anchor_options.part_modes.clear();
        if !has_default_active_parts {
            for part in &base_scene.mesh_parts {
                if !part.vertices.is_empty() {
                    anchor_options
                        .part_modes
                        .insert(part.name.clone(), PartExportMode::AlwaysVisible);
                }
            }
        }

        let height_norm = compute_height_scale_and_root_shift(
            base_scene,
            &ref_skeleton,
            &ref_name_map,
            &anchor_options,
        );
        let flip_180 = height_norm.flip_180;
        let auto_uniform_scale = height_norm.auto_uniform_scale;
        let height_scale = height_norm.height_scale;
        let mut auto_ground_shift = height_norm.auto_ground_shift;
        let pre_dqs_root_shift = height_norm.root_shift;
        let mut src_bone_world_pos = height_norm.src_bone_world_pos;

        let anchor_parts: Vec<&AvatarMeshPart> = base_scene
            .mesh_parts
            .iter()
            .filter(|p| !p.vertices.is_empty() && (!has_default_active_parts || p.default_active))
            .collect();

        let ref_arm_drop_deg = compute_reference_arm_drop_degrees(&ref_skeleton, &ref_name_map);
        let avatar_arm_drop_deg = compute_avatar_arm_drop_degrees(base_scene, &src_bone_world_pos);
        let auto_arm_fold_deg = (ref_arm_drop_deg - avatar_arm_drop_deg).clamp(-20.0, 75.0);

        let mut mesh_min = Vec3::splat(f32::INFINITY);
        let mut mesh_max = Vec3::splat(f32::NEG_INFINITY);
        for part in &anchor_parts {
            for v in &part.vertices {
                let p = meters_y_up_to_source_inches(v.position, height_scale, flip_180)
                    + pre_dqs_root_shift;
                mesh_min = mesh_min.min(p);
                mesh_max = mesh_max.max(p);
            }
        }

        let lateral_sleeve_ctx =
            build_lateral_sleeve_coherence_context(base_scene, &src_bone_world_pos);

        let mut context_warnings: Vec<String> = Vec::new();
        let bone_retarget_deltas: Vec<Mat4> = build_top_down_pose_retarget_deltas(
            base_scene,
            &src_bone_world_pos,
            &ref_skeleton,
            &ref_name_map,
            options.arm_fold_angle_deg,
            mesh_min,
            mesh_max,
            Some(&mut context_warnings),
        );

        let mut bone_retarget_dqs: Vec<DualQuaternion> =
            Vec::with_capacity(bone_retarget_deltas.len());
        for (i, &delta) in bone_retarget_deltas.iter().enumerate() {
            bone_retarget_dqs.push(DualQuaternion::from_rigid_matrix(delta));
            if i < src_bone_world_pos.len() {
                src_bone_world_pos[i] = delta.transform_point3(src_bone_world_pos[i]);
            }
        }

        // Post-retarget foot grounding calibration on anchor parts.
        let post_ground_delta = if !anchor_parts.is_empty() {
            let mut transformed_anchors: Vec<(&AvatarMeshPart, Vec<Vec3>)> =
                Vec::with_capacity(anchor_parts.len());
            for &part in &anchor_parts {
                let mut transformed = Vec::with_capacity(part.vertices.len());
                for v in &part.vertices {
                    let mut p = meters_y_up_to_source_inches(v.position, height_scale, flip_180)
                        + pre_dqs_root_shift;
                    let pairs = v.weights.pairs();
                    let (blended_dq, has_weights) =
                        blend_dual_quaternions(&pairs, &bone_retarget_dqs);
                    if has_weights {
                        p = blended_dq.transform_point(p);
                    }
                    transformed.push(p);
                }
                transformed_anchors.push((part, transformed));
            }
            let delta = calibrate_post_retarget_grounding(
                base_scene,
                &mut src_bone_world_pos,
                &mut transformed_anchors,
                options.ground_offset_inches,
            );
            auto_ground_shift += delta;
            delta
        } else {
            0.0
        };

        // Accumulate bone weights across ALL mesh parts (sanitized) so toggling any part visible
        // retains full bone mapping.
        let is_zero_scale_bone = detect_zero_scale_bone_subtrees(&base_scene.bones);
        let mut src_bone_weight_sum = vec![0.0f64; base_scene.bones.len()];
        for raw_part in &base_scene.mesh_parts {
            let sanitized = sanitize_zero_scale_bone_geometry(raw_part, &is_zero_scale_bone);
            let part = sanitized.as_ref().unwrap_or(raw_part);
            for v in &part.vertices {
                for (b, w) in v.weights.pairs() {
                    if b >= 0 && (b as usize) < src_bone_weight_sum.len() && w > 0.0 {
                        src_bone_weight_sum[b as usize] += w as f64;
                    }
                }
            }
        }

        let max_bones = options
            .max_bone_count
            .clamp(ref_skeleton.len(), HARD_MAX_BONES);
        let (proportion_skeleton, src_to_final_bone, collapsed_count, skel_warnings) =
            build_proportion_skeleton_and_jiggle(
                base_scene,
                &ref_skeleton,
                &src_bone_world_pos,
                &src_bone_weight_sum,
                &is_zero_scale_bone,
                max_bones,
                options,
                height_scale,
                flip_180,
                lang,
            );

        let retargeted_constraints = build_retargeted_bone_constraints(
            base_scene,
            &src_to_final_bone,
            ref_skeleton.len(),
            &proportion_skeleton,
        );
        let weight_ctx = build_weight_post_process_context(
            base_scene,
            &proportion_skeleton,
            &src_to_final_bone,
            ref_skeleton.len(),
            options.skirt_thigh_blend,
            height_scale,
        );

        // Compute transformed anchor vertex positions for universal face-sphere calibration.
        let z_adjust = Vec3::new(0.0, 0.0, post_ground_delta);
        let mut anchor_pos_owned: Vec<Vec<Vec3>> = Vec::with_capacity(base_scene.mesh_parts.len());
        for part in &base_scene.mesh_parts {
            let mut pts = Vec::with_capacity(part.vertices.len());
            for v in &part.vertices {
                let mut p = meters_y_up_to_source_inches(v.position, height_scale, flip_180)
                    + pre_dqs_root_shift;
                let pairs = v.weights.pairs();
                let (blended_dq, has_weights) = blend_dual_quaternions(&pairs, &bone_retarget_dqs);
                if has_weights {
                    p = blended_dq.transform_point(p);
                }
                if post_ground_delta != 0.0 {
                    p += z_adjust;
                }
                pts.push(p);
            }
            anchor_pos_owned.push(pts);
        }
        let face_normal_ctx = build_face_normal_proxy_context(
            base_scene,
            &proportion_skeleton,
            &src_bone_world_pos,
            &src_to_final_bone,
            base_scene
                .mesh_parts
                .iter()
                .zip(anchor_pos_owned.iter())
                .map(|(part, pts)| (part, pts.as_slice())),
        );

        let viewmodel_skeleton = if options.generate_first_person_arms {
            SurvivorCatalog::load_viewmodel_skeleton(options.target_survivor)
        } else {
            Vec::new()
        };

        let mut warnings = context_warnings;
        warnings.extend(skel_warnings);

        CompiledRetargetContext {
            survivor,
            flip_180,
            auto_uniform_scale,
            height_scale,
            auto_arm_fold_applied_deg: auto_arm_fold_deg,
            auto_ground_offset_inches: auto_ground_shift,
            pre_dqs_root_shift,
            post_ground_delta,
            bone_retarget_dqs,
            lateral_sleeve_coherence: lateral_sleeve_ctx,
            reference_skeleton: ref_skeleton,
            proportion_skeleton,
            src_to_final_bone,
            zero_scale_bones: is_zero_scale_bone,
            collapsed_bone_count: collapsed_count,
            original_bone_count: base_scene.bones.len(),
            viewmodel_skeleton,
            bone_constraints: retargeted_constraints,
            warnings,
            weight_post_process: weight_ctx,
            face_normal_proxy: face_normal_ctx,
        }
    }

    /// Retargets a single (optionally dynamically evaluated) [`AvatarMeshPart`] using an already
    /// built [`CompiledRetargetContext`] without recomputing the skeleton or other parts.
    pub fn retarget_part(
        base_scene: &AvatarScene,
        evaluated_part: &AvatarMeshPart,
        ctx: &CompiledRetargetContext,
        mode: PartExportMode,
        bodygroup_group: Option<&str>,
        bodygroup_option_index: i32,
    ) -> RetargetedMeshPart {
        let sanitized = sanitize_zero_scale_bone_geometry(evaluated_part, &ctx.zero_scale_bones);
        let effective = sanitized.as_ref().unwrap_or(evaluated_part);

        let vert_count = effective.vertices.len();
        let mut r_part = RetargetedMeshPart {
            name: effective.name.clone(),
            export_mode: mode,
            bodygroup_group: bodygroup_group
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(str::to_owned),
            bodygroup_option_index,
            default_active: effective.default_active,
            vertices: Vec::with_capacity(vert_count),
            sub_meshes: Vec::with_capacity(effective.sub_meshes.len()),
            flex_channels: Vec::new(),
            ..RetargetedMeshPart::default()
        };

        let weight_ctx = &ctx.weight_post_process;
        let face_normal_ctx = &ctx.face_normal_proxy;
        let part_has_face_signals = has_part_face_signals(effective, face_normal_ctx);
        let skip_lateral_sleeve = should_skip_lateral_sleeve_coherence(effective, base_scene);
        let z_adjust = Vec3::new(0.0, 0.0, ctx.post_ground_delta);

        let mut pre_dqs_pos_arr = Vec::with_capacity(vert_count);
        let mut transformed_pos = Vec::with_capacity(vert_count);
        let mut transformed_nrm = Vec::with_capacity(vert_count);

        for src_vert in &effective.vertices {
            let mut pos =
                meters_y_up_to_source_inches(src_vert.position, ctx.height_scale, ctx.flip_180)
                    + ctx.pre_dqs_root_shift;
            pre_dqs_pos_arr.push(pos);
            let mut nrm = direction_y_up_to_source(src_vert.normal, ctx.flip_180);

            let mut pairs = src_vert.weights.pairs();
            if let Some(ref lsc) = ctx.lateral_sleeve_coherence {
                if !skip_lateral_sleeve {
                    apply_lateral_sleeve_coherent_weights(&mut pairs, pos, lsc);
                }
            }
            let (blended_dq, has_weights) = blend_dual_quaternions(&pairs, &ctx.bone_retarget_dqs);
            if has_weights {
                pos = blended_dq.transform_point(pos);
                nrm = blended_dq.transform_normal(nrm);
            }
            if ctx.post_ground_delta != 0.0 {
                pos += z_adjust;
            }
            transformed_pos.push(pos);
            transformed_nrm.push(nrm);
        }

        let mut accum: HashMap<i32, f32> = HashMap::with_capacity(8);
        for i in 0..vert_count {
            let src_vert = &effective.vertices[i];
            let pos = transformed_pos[i];
            let nrm =
                resolve_preserved_or_geometric_normal(&transformed_pos, i, transformed_nrm[i]);

            let mut pairs = src_vert.weights.pairs();
            if let Some(ref lsc) = ctx.lateral_sleeve_coherence {
                if !skip_lateral_sleeve {
                    apply_lateral_sleeve_coherent_weights(&mut pairs, pre_dqs_pos_arr[i], lsc);
                }
            }
            let nrm = remap_anime_face_or_eye_normal(
                pos,
                nrm,
                &pairs,
                &ctx.src_to_final_bone,
                part_has_face_signals,
                face_normal_ctx,
            );

            accum.clear();
            accumulate_remapped_vertex_weights(
                &pairs,
                &ctx.src_to_final_bone,
                ctx.proportion_skeleton.len(),
                weight_ctx,
                &mut accum,
            );

            apply_vertex_weight_post_processing(
                pos,
                nrm,
                &mut accum,
                &ctx.proportion_skeleton,
                weight_ctx,
            );

            r_part.vertices.push(create_top3_normalized_vertex(
                pos,
                nrm,
                src_vert.uv,
                &accum,
                weight_ctx.pelvis_id,
            ));
        }

        for sm in &effective.sub_meshes {
            r_part.sub_meshes.push(RetargetedSubMesh {
                material_index: sm.material_index,
                start_vertex: sm.start_vertex,
                vertex_count: sm.vertex_count,
            });
        }

        if !effective.blend_shapes.is_empty() {
            r_part.flex_channels = build_retargeted_flex_channels(
                effective,
                base_scene.facial_mapping.as_ref(),
                &ctx.bone_retarget_dqs,
                ctx.height_scale,
                ctx.flip_180,
            );
        }

        r_part
    }

    /// Geometry-only vertex/weight retargeting helper (no facial flexes, no face-normal proxy,
    /// no lateral sleeve weight transfer), used when retargeting intact 1st-person source meshes.
    #[allow(clippy::too_many_arguments)]
    pub fn retarget_part_geometry_only(
        source_part: &AvatarMeshPart,
        mode: PartExportMode,
        height_scale: f32,
        flip_180: bool,
        pre_dqs_root_shift: Vec3,
        post_ground_delta: f32,
        bone_retarget_dqs: &[DualQuaternion],
        src_to_final_bone: &[i32],
        proportion_skeleton: &[SmdBone],
        weight_ctx: &WeightPostProcessContext,
    ) -> RetargetedMeshPart {
        let vert_count = source_part.vertices.len();
        let mut transformed_pos = Vec::with_capacity(vert_count);
        let mut transformed_nrm = Vec::with_capacity(vert_count);
        let z_adjust = Vec3::new(0.0, 0.0, post_ground_delta);

        for src_vert in &source_part.vertices {
            let mut pos = meters_y_up_to_source_inches(src_vert.position, height_scale, flip_180)
                + pre_dqs_root_shift;
            let mut nrm = direction_y_up_to_source(src_vert.normal, flip_180);

            let pairs = src_vert.weights.pairs();
            let (blended_dq, has_weights) = blend_dual_quaternions(&pairs, bone_retarget_dqs);
            if has_weights {
                pos = blended_dq.transform_point(pos);
                nrm = blended_dq.transform_normal(nrm);
            }
            if post_ground_delta != 0.0 {
                pos += z_adjust;
            }
            transformed_pos.push(pos);
            transformed_nrm.push(nrm);
        }

        let mut r_part = RetargetedMeshPart {
            name: source_part.name.clone(),
            export_mode: mode,
            default_active: source_part.default_active,
            vertices: Vec::with_capacity(vert_count),
            sub_meshes: Vec::with_capacity(source_part.sub_meshes.len()),
            flex_channels: Vec::new(),
            ..RetargetedMeshPart::default()
        };

        let mut accum: HashMap<i32, f32> = HashMap::with_capacity(8);
        for i in 0..vert_count {
            accum.clear();
            let src_vert = &source_part.vertices[i];
            let pairs = src_vert.weights.pairs();

            accumulate_remapped_vertex_weights(
                &pairs,
                src_to_final_bone,
                proportion_skeleton.len(),
                weight_ctx,
                &mut accum,
            );

            let v_pos = transformed_pos[i];
            let v_nrm =
                resolve_preserved_or_geometric_normal(&transformed_pos, i, transformed_nrm[i]);
            apply_vertex_weight_post_processing(
                v_pos,
                v_nrm,
                &mut accum,
                proportion_skeleton,
                weight_ctx,
            );

            r_part.vertices.push(create_top3_normalized_vertex(
                v_pos,
                v_nrm,
                src_vert.uv,
                &accum,
                weight_ctx.pelvis_id,
            ));
        }

        for sm in &source_part.sub_meshes {
            r_part.sub_meshes.push(RetargetedSubMesh {
                material_index: sm.material_index,
                start_vertex: sm.start_vertex,
                vertex_count: sm.vertex_count,
            });
        }

        r_part
    }

    /// Computes the default recommended set of mesh part names to include in 1st-person viewmodel
    /// arms (`v_arms`).
    pub fn build_first_person_recommended_part_names(scene: &AvatarScene) -> HashSet<String> {
        build_first_person_recommended_part_names(scene)
    }

    /// Returns whether `part` is recommended by default for 1st-person viewmodel arms (`v_arms`).
    pub fn recommend_include_in_first_person_arms(
        scene: &AvatarScene,
        part: &AvatarMeshPart,
    ) -> bool {
        recommend_include_in_first_person_arms(scene, part)
    }

    /// Formats a localized one-line retargeting summary for `model` in `lang`.
    pub fn format_retarget_summary(model: &RetargetedModel, lang: ResolvedLanguage) -> String {
        format_retarget_summary(model, lang)
    }
}

/// Formats a localized one-line retargeting summary for `model` in `lang`.
pub fn format_retarget_summary(model: &RetargetedModel, lang: ResolvedLanguage) -> String {
    let parts = model.mesh_parts.len().to_string();
    let bones = model.proportion_skeleton.len().to_string();
    let original_bones = model.original_bone_count.to_string();
    let collapsed = model.collapsed_bone_count.to_string();
    let jiggle = model
        .proportion_skeleton
        .iter()
        .filter(|b| b.is_jiggle_bone)
        .count()
        .to_string();
    let scale = format!("{:.2}", model.auto_height_scale_applied);
    let arm_fold = format!("{:.1}", model.auto_arm_fold_applied_deg);
    let fp_status = if model.viewmodel_arms_mesh.is_some() {
        tr(lang, TrKey::RetargetFirstPersonEnabled)
    } else {
        tr(lang, TrKey::RetargetFirstPersonDisabled)
    };

    tr_fmt(
        lang,
        TrKey::RetargetSummaryTemplate,
        &[
            ("survivor", model.survivor.display_name),
            ("parts", parts.as_str()),
            ("bones", bones.as_str()),
            ("original_bones", original_bones.as_str()),
            ("collapsed", collapsed.as_str()),
            ("jiggle", jiggle.as_str()),
            ("scale", scale.as_str()),
            ("arm_fold", arm_fold.as_str()),
            ("fp_status", fp_status),
        ],
    )
}

/// Shared skeleton collapse + PhysBone `$jigglebone` stage used by both `process` and
/// `build_compiled_context`.
#[allow(clippy::too_many_arguments)]
fn build_proportion_skeleton_and_jiggle(
    scene: &AvatarScene,
    ref_skeleton: &[SmdBone],
    src_world_pos: &[Vec3],
    src_weight_sum: &[f64],
    is_zero_scale_bone: &[bool],
    max_bones: usize,
    options: &RetargetOptions,
    height_scale: f32,
    flip_180: bool,
    lang: ResolvedLanguage,
) -> (Vec<SmdBone>, Vec<i32>, usize, Vec<String>) {
    let mut src_children: HashMap<usize, Vec<usize>> = HashMap::new();
    let mut core_bone_indices: HashSet<usize> = HashSet::new();

    for (idx, b) in scene.bones.iter().enumerate() {
        if b.parent_index >= 0 && (b.parent_index as usize) < scene.bones.len() {
            src_children
                .entry(b.parent_index as usize)
                .or_default()
                .push(idx);
        }
        if b.humanoid_role != HumanoidBone::None
            && humanoid_to_valve_biped(b.humanoid_role).is_some()
        {
            core_bone_indices.insert(idx);
        }
    }

    let active_physbone_indices = collect_active_physbone_indices(
        scene,
        options,
        is_zero_scale_bone,
        &core_bone_indices,
        &src_children,
    );

    let mut prop_result = build_core_proportion_skeleton_and_collapse(
        scene,
        ref_skeleton,
        src_world_pos,
        src_weight_sum,
        max_bones,
        options,
        Some(&active_physbone_indices),
    );

    let src_bone_length = compute_source_bone_lengths(&scene.bones, &src_children, src_world_pos);
    let jiggle_result = apply_physbone_jiggle_to_proportion_skeleton(
        scene,
        &mut prop_result.skeleton,
        ref_skeleton.len(),
        src_world_pos,
        &prop_result.src_to_final_bone,
        src_weight_sum,
        &src_bone_length,
        options,
        height_scale,
        flip_180,
    );

    let mut warnings: Vec<String> = Vec::new();
    for w in prop_result.warnings {
        if prop_result.collapsed_count > 0 && w.starts_with("Collapsed ") {
            continue;
        }
        warnings.push(w);
    }
    if prop_result.collapsed_count > 0 {
        let collapsed_str = prop_result.collapsed_count.to_string();
        let budget_str = max_bones.to_string();
        warnings.push(tr_fmt(
            lang,
            TrKey::RetargetBonesCollapsed,
            &[
                ("collapsed", collapsed_str.as_str()),
                ("budget", budget_str.as_str()),
            ],
        ));
    }

    for w in jiggle_result.warnings {
        if jiggle_result.capped_jiggle_bone_count > 0 && w.starts_with("Capped jigglebones ") {
            continue;
        }
        warnings.push(w);
    }
    if jiggle_result.capped_jiggle_bone_count > 0 {
        let total_candidates =
            jiggle_result.jiggle_bone_count + jiggle_result.capped_jiggle_bone_count;
        let non_jiggle_bone_count = ref_skeleton
            .len()
            .max(prop_result.skeleton.len().saturating_sub(total_candidates));
        let hard_ceiling = HARD_MAX_BONES.saturating_sub(non_jiggle_bone_count);
        let budget = options.max_jiggle_bone_count.min(hard_ceiling);

        let total_str = total_candidates.to_string();
        let kept_str = jiggle_result.jiggle_bone_count.to_string();
        let budget_str = budget.to_string();
        warnings.push(tr_fmt(
            lang,
            TrKey::RetargetJiggleBonesCapped,
            &[
                ("total", total_str.as_str()),
                ("kept", kept_str.as_str()),
                ("budget", budget_str.as_str()),
            ],
        ));
    }

    (
        prop_result.skeleton,
        prop_result.src_to_final_bone,
        prop_result.collapsed_count,
        warnings,
    )
}

/// Computes per-source-bone segment lengths in Source inches: maximum distance to any child bone,
/// falling back to distance to the parent bone for leaf bones.
fn compute_source_bone_lengths(
    bones: &[AvatarBone],
    src_children: &HashMap<usize, Vec<usize>>,
    src_world_pos: &[Vec3],
) -> Vec<f32> {
    let mut lengths = vec![0.0f32; bones.len()];
    for (i, b) in bones.iter().enumerate() {
        if i >= src_world_pos.len() {
            break;
        }
        if let Some(kids) = src_children.get(&i) {
            if !kids.is_empty() {
                let mut max_d = 0.0f32;
                for &k in kids {
                    if k < src_world_pos.len() {
                        let d = src_world_pos[i].distance(src_world_pos[k]);
                        if d > max_d {
                            max_d = d;
                        }
                    }
                }
                lengths[i] = max_d;
                continue;
            }
        }
        if b.parent_index >= 0 {
            let p = b.parent_index as usize;
            if p < src_world_pos.len() {
                lengths[i] = src_world_pos[i].distance(src_world_pos[p]);
            }
        }
    }
    lengths
}

/// Remaps a vertex's 4 source bone weights into `accum` keyed by final proportion-skeleton bone ID,
/// honoring `rotation_constraint_collapsed_src_splits` when a collapsed helper bone had a rotation
/// constraint.
fn accumulate_remapped_vertex_weights(
    pairs: &[(i32, f32)],
    src_to_final_bone: &[i32],
    proportion_bone_count: usize,
    weight_ctx: &WeightPostProcessContext,
    accum: &mut HashMap<i32, f32>,
) {
    for &(src_b, w) in pairs {
        if w <= 1e-6 {
            continue;
        }
        if let Some(&collapsed_split) = weight_ctx
            .rotation_constraint_collapsed_src_splits
            .get(&src_b)
        {
            let w_src = w * collapsed_split.source_ratio;
            let w_par = w - w_src;
            if w_par > 1e-6 {
                *accum.entry(collapsed_split.parent_core_id).or_insert(0.0) += w_par;
            }
            if w_src > 1e-6 {
                *accum.entry(collapsed_split.source_core_id).or_insert(0.0) += w_src;
            }
            continue;
        }

        let mut dst_b = if src_b >= 0 && (src_b as usize) < src_to_final_bone.len() {
            src_to_final_bone[src_b as usize]
        } else {
            weight_ctx.pelvis_id
        };
        if dst_b < 0 || (dst_b as usize) >= proportion_bone_count {
            dst_b = weight_ctx.pelvis_id;
        }
        *accum.entry(dst_b).or_insert(0.0) += w;
    }
}

fn lookup_part_mode_ci(
    map: &BTreeMap<String, PartExportMode>,
    part: &AvatarMeshPart,
) -> (PartExportMode, bool) {
    if let Some(&mode) = map.get(&part.name) {
        return (mode, true);
    }
    if let Some((_, &mode)) = map
        .iter()
        .find(|(k, _)| k.eq_ignore_ascii_case(&part.name))
    {
        return (mode, true);
    }
    let default_mode = if part.default_active {
        PartExportMode::AlwaysVisible
    } else {
        PartExportMode::Hidden
    };
    (default_mode, false)
}

fn lookup_str_map_ci<'a>(map: &'a BTreeMap<String, String>, key: &str) -> Option<&'a str> {
    if let Some(val) = map.get(key) {
        return Some(val.as_str());
    }
    map.iter()
        .find(|(k, _)| k.eq_ignore_ascii_case(key))
        .map(|(_, v)| v.as_str())
}

fn lookup_i32_map_ci(map: &BTreeMap<String, i32>, key: &str) -> Option<i32> {
    if let Some(&val) = map.get(key) {
        return Some(val);
    }
    map.iter()
        .find(|(k, _)| k.eq_ignore_ascii_case(key))
        .map(|(_, &v)| v)
}

fn lookup_bool_map_ci(map: &BTreeMap<String, bool>, key: &str) -> Option<bool> {
    if let Some(&val) = map.get(key) {
        return Some(val);
    }
    map.iter()
        .find(|(k, _)| k.eq_ignore_ascii_case(key))
        .map(|(_, &v)| v)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::exporters::{QcGenerator, SmdWriter};
    use crate::models::{
        AvatarBlendShapeChannel, AvatarFacialMapping, AvatarMaterial, AvatarSubMesh, AvatarVertex,
        BoneWeight4, PhysBoneChainSpec, SurvivorId,
    };
    use glam::{Mat4, Quat, Vec2, Vec3};

    fn make_bone(index: i32, parent: i32, name: &str, world_pos_m: Vec3, role: HumanoidBone) -> AvatarBone {
        AvatarBone {
            index,
            parent_index: parent,
            name: name.to_owned(),
            local_position: world_pos_m,
            local_rotation: Quat::IDENTITY,
            local_scale: Vec3::ONE,
            world_matrix: Mat4::from_translation(world_pos_m),
            humanoid_role: role,
            is_spring_bone: false,
        }
    }

    fn push_quad_tri_pair(
        verts: &mut Vec<AvatarVertex>,
        p0: Vec3,
        p1: Vec3,
        p2: Vec3,
        p3: Vec3,
        normal: Vec3,
        weights: BoneWeight4,
    ) {
        let mk = |p: Vec3, u: f32, v: f32| AvatarVertex {
            position: p,
            normal,
            uv: Vec2::new(u, v),
            weights,
        };
        verts.push(mk(p0, 0.0, 0.0));
        verts.push(mk(p1, 1.0, 0.0));
        verts.push(mk(p2, 1.0, 1.0));
        verts.push(mk(p0, 0.0, 0.0));
        verts.push(mk(p2, 1.0, 1.0));
        verts.push(mk(p3, 0.0, 1.0));
    }

    fn build_synthetic_humanoid_scene() -> AvatarScene {
        let mut scene = AvatarScene {
            name: "SyntheticAvatar".to_owned(),
            ..AvatarScene::default()
        };

        // 22 core humanoid bones in Unity Y-up meters (facing +Z, ~1.50m tall head at Y=1.42m, feet at Y=0.0m)
        let bones = vec![
            make_bone(0, -1, "Hips", Vec3::new(0.0, 0.85, 0.0), HumanoidBone::Hips),
            make_bone(1, 0, "Spine", Vec3::new(0.0, 0.98, 0.0), HumanoidBone::Spine),
            make_bone(2, 1, "Chest", Vec3::new(0.0, 1.14, 0.0), HumanoidBone::Chest),
            make_bone(3, 2, "UpperChest", Vec3::new(0.0, 1.26, 0.0), HumanoidBone::UpperChest),
            make_bone(4, 3, "Neck", Vec3::new(0.0, 1.35, 0.0), HumanoidBone::Neck),
            make_bone(5, 4, "Head", Vec3::new(0.0, 1.42, 0.0), HumanoidBone::Head),
            make_bone(6, 0, "LeftUpperLeg", Vec3::new(-0.09, 0.82, 0.0), HumanoidBone::LeftUpperLeg),
            make_bone(7, 6, "LeftLowerLeg", Vec3::new(-0.09, 0.44, 0.0), HumanoidBone::LeftLowerLeg),
            make_bone(8, 7, "LeftFoot", Vec3::new(-0.09, 0.07, 0.0), HumanoidBone::LeftFoot),
            make_bone(9, 8, "LeftToes", Vec3::new(-0.09, 0.01, 0.10), HumanoidBone::LeftToes),
            make_bone(10, 0, "RightUpperLeg", Vec3::new(0.09, 0.82, 0.0), HumanoidBone::RightUpperLeg),
            make_bone(11, 10, "RightLowerLeg", Vec3::new(0.09, 0.44, 0.0), HumanoidBone::RightLowerLeg),
            make_bone(12, 11, "RightFoot", Vec3::new(0.09, 0.07, 0.0), HumanoidBone::RightFoot),
            make_bone(13, 12, "RightToes", Vec3::new(0.09, 0.01, 0.10), HumanoidBone::RightToes),
            make_bone(14, 3, "LeftShoulder", Vec3::new(-0.07, 1.30, 0.0), HumanoidBone::LeftShoulder),
            make_bone(15, 14, "LeftUpperArm", Vec3::new(-0.16, 1.28, 0.0), HumanoidBone::LeftUpperArm),
            make_bone(16, 15, "LeftLowerArm", Vec3::new(-0.40, 1.28, 0.0), HumanoidBone::LeftLowerArm),
            make_bone(17, 16, "LeftHand", Vec3::new(-0.62, 1.28, 0.0), HumanoidBone::LeftHand),
            make_bone(18, 3, "RightShoulder", Vec3::new(0.07, 1.30, 0.0), HumanoidBone::RightShoulder),
            make_bone(19, 18, "RightUpperArm", Vec3::new(0.16, 1.28, 0.0), HumanoidBone::RightUpperArm),
            make_bone(20, 19, "RightLowerArm", Vec3::new(0.40, 1.28, 0.0), HumanoidBone::RightLowerArm),
            make_bone(21, 20, "RightHand", Vec3::new(0.62, 1.28, 0.0), HumanoidBone::RightHand),
        ];
        scene.bones = bones;

        scene.materials.push(AvatarMaterial {
            name: "BodyMat".to_owned(),
            ..AvatarMaterial::default()
        });
        scene.materials.push(AvatarMaterial {
            name: "FaceMat".to_owned(),
            ..AvatarMaterial::default()
        });

        // Body mesh spanning feet (Y=0.0) to chest + arms
        let mut body_verts = Vec::new();
        // Left foot sole at Y=0.0
        push_quad_tri_pair(
            &mut body_verts,
            Vec3::new(-0.13, 0.0, -0.04),
            Vec3::new(-0.05, 0.0, -0.04),
            Vec3::new(-0.05, 0.0, 0.12),
            Vec3::new(-0.13, 0.0, 0.12),
            Vec3::NEG_Y,
            BoneWeight4::single(8),
        );
        // Right foot sole at Y=0.0
        push_quad_tri_pair(
            &mut body_verts,
            Vec3::new(0.05, 0.0, -0.04),
            Vec3::new(0.13, 0.0, -0.04),
            Vec3::new(0.13, 0.0, 0.12),
            Vec3::new(0.05, 0.0, 0.12),
            Vec3::NEG_Y,
            BoneWeight4::single(12),
        );
        // Torso front quad
        push_quad_tri_pair(
            &mut body_verts,
            Vec3::new(-0.14, 0.85, 0.09),
            Vec3::new(0.14, 0.85, 0.09),
            Vec3::new(0.14, 1.32, 0.09),
            Vec3::new(-0.14, 1.32, 0.09),
            Vec3::Z,
            BoneWeight4::single(2),
        );
        // Left & right arm quads
        push_quad_tri_pair(
            &mut body_verts,
            Vec3::new(-0.16, 1.24, 0.05),
            Vec3::new(-0.40, 1.24, 0.05),
            Vec3::new(-0.40, 1.32, 0.05),
            Vec3::new(-0.16, 1.32, 0.05),
            Vec3::Z,
            BoneWeight4::single(15),
        );
        push_quad_tri_pair(
            &mut body_verts,
            Vec3::new(0.16, 1.24, 0.05),
            Vec3::new(0.40, 1.24, 0.05),
            Vec3::new(0.40, 1.32, 0.05),
            Vec3::new(0.16, 1.32, 0.05),
            Vec3::Z,
            BoneWeight4::single(19),
        );

        let body_vert_count = body_verts.len();
        scene.mesh_parts.push(AvatarMeshPart {
            name: "Body".to_owned(),
            default_active: true,
            vertices: body_verts,
            sub_meshes: vec![AvatarSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: body_vert_count,
            }],
            ..AvatarMeshPart::default()
        });

        // Face mesh with blink + viseme blendshapes
        let mut face_verts = Vec::new();
        push_quad_tri_pair(
            &mut face_verts,
            Vec3::new(-0.08, 1.38, 0.09),
            Vec3::new(0.08, 1.38, 0.09),
            Vec3::new(0.08, 1.54, 0.09),
            Vec3::new(-0.08, 1.54, 0.09),
            Vec3::Z,
            BoneWeight4::single(5),
        );
        let face_vert_count = face_verts.len();
        let blink_ch = AvatarBlendShapeChannel {
            name: "vrc.blink_left".to_owned(),
            vertex_indices: vec![0, 1, 2],
            position_deltas: vec![
                Vec3::new(0.0, -0.008, 0.0),
                Vec3::new(0.0, -0.008, 0.0),
                Vec3::new(0.0, -0.008, 0.0),
            ],
            normal_deltas: vec![Vec3::ZERO; 3],
            applied_weight: 0.0,
        };
        let aa_ch = AvatarBlendShapeChannel {
            name: "vrc.v_aa".to_owned(),
            vertex_indices: vec![0, 1, 3],
            position_deltas: vec![
                Vec3::new(0.0, -0.012, 0.003),
                Vec3::new(0.0, -0.012, 0.003),
                Vec3::new(0.0, -0.010, 0.002),
            ],
            normal_deltas: vec![Vec3::ZERO; 3],
            applied_weight: 0.0,
        };

        scene.mesh_parts.push(AvatarMeshPart {
            name: "Face".to_owned(),
            default_active: true,
            vertices: face_verts,
            sub_meshes: vec![AvatarSubMesh {
                material_index: 1,
                start_vertex: 0,
                vertex_count: face_vert_count,
            }],
            blend_shapes: vec![blink_ch, aa_ch],
            ..AvatarMeshPart::default()
        });

        // VRChat 15-viseme array: index 10 is "aa"
        let mut visemes = vec![String::new(); 15];
        visemes[10] = "vrc.v_aa".to_owned();
        scene.facial_mapping = Some(AvatarFacialMapping {
            viseme_mesh_name: Some("Face".to_owned()),
            eyelids_mesh_name: Some("Face".to_owned()),
            blink_blend_shape: Some("vrc.blink_left".to_owned()),
            viseme_blend_shapes: visemes,
            ..AvatarFacialMapping::default()
        });

        scene
    }

    #[test]
    fn end_to_end_3p_height_match_grounding_and_vta_flexes() {
        let mut scene = build_synthetic_humanoid_scene();
        let options = RetargetOptions {
            target_survivor: SurvivorId::Zoey,
            match_reference_height: true,
            uniform_median_survivor_height: true,
            generate_first_person_arms: true,
            ..RetargetOptions::default()
        };

        let model = AvatarRetargetPipeline::process(&mut scene, &options);

        // Verify 64.602209" uniform median survivor height matching
        let expected_median_head_z = SurvivorCatalog::median_reference_head_height_z();
        assert!(
            (expected_median_head_z - 64.602_209).abs() < 0.05,
            "unexpected median head Z: {expected_median_head_z}"
        );
        let head_bone = model
            .proportion_skeleton
            .iter()
            .find(|b| b.name.eq_ignore_ascii_case("ValveBiped.Bip01_Head1"))
            .expect("Head bone must exist in proportion skeleton");
        assert!(
            (head_bone.world_position().z - expected_median_head_z).abs() < 1.5,
            "expected Head Z ~{expected_median_head_z:.2}\", got {:.2}\"",
            head_bone.world_position().z
        );

        // Verify grounding sits cleanly at Z ~= 0
        let min_vert_z = model
            .mesh_parts
            .iter()
            .flat_map(|p| p.vertices.iter())
            .map(|v| v.position.z)
            .fold(f32::INFINITY, f32::min);
        assert!(
            min_vert_z.abs() < 0.25,
            "expected grounded min vertex Z ~0.0\", got {min_vert_z:.4}\""
        );

        // Verify 1P arms stub hook is None while viewmodel skeleton is populated
        assert!(model.viewmodel_arms_mesh.is_none());
        assert!(!model.viewmodel_skeleton.is_empty());

        // Verify VTA flex channels were retargeted onto Face
        let face_part = model
            .mesh_parts
            .iter()
            .find(|p| p.name == "Face")
            .expect("Face part must be present");
        assert!(
            !face_part.flex_channels.is_empty(),
            "expected VTA flex channels on Face"
        );
        assert!(face_part
            .flex_channels
            .iter()
            .all(|ch| !ch.vertex_indices.is_empty() && ch.position_deltas.len() == ch.vertex_indices.len()));
    }

    #[test]
    fn bone_collapse_enforces_124_budget_and_protects_physbone_jiggle_chains() {
        let mut scene = build_synthetic_humanoid_scene();

        // Add 80 weighted static decorative bones under Chest (should get collapsed to stay <= 124)
        let mut deco_verts = Vec::new();
        for i in 0..80 {
            let idx = scene.bones.len() as i32;
            let pos = Vec3::new(0.05 * ((i % 5) as f32), 1.10 + 0.002 * (i as f32), -0.10);
            scene.bones.push(make_bone(
                idx,
                2,
                &format!("DecoRibbon_{i:02}"),
                pos,
                HumanoidBone::None,
            ));
            push_quad_tri_pair(
                &mut deco_verts,
                pos,
                pos + Vec3::new(0.02, 0.0, 0.0),
                pos + Vec3::new(0.02, 0.02, 0.0),
                pos + Vec3::new(0.0, 0.02, 0.0),
                Vec3::NEG_Z,
                BoneWeight4::single(idx),
            );
        }

        // Add a 4-bone PhysBone ponytail chain under Head (must be protected & emitted as $jigglebone)
        let pb_root = scene.bones.len() as i32;
        let mut pb_indices = Vec::new();
        let mut parent = 5i32; // Head
        for seg in 0..4 {
            let idx = scene.bones.len() as i32;
            let pos = Vec3::new(0.0, 1.44 - 0.10 * (seg as f32), -0.14 - 0.04 * (seg as f32));
            scene.bones.push(make_bone(
                idx,
                parent,
                &format!("HairTail_{seg}"),
                pos,
                HumanoidBone::None,
            ));
            pb_indices.push(idx);
            push_quad_tri_pair(
                &mut deco_verts,
                pos,
                pos + Vec3::new(0.03, 0.0, 0.0),
                pos + Vec3::new(0.03, -0.06, 0.0),
                pos + Vec3::new(0.0, -0.06, 0.0),
                Vec3::NEG_Z,
                BoneWeight4::single(idx),
            );
            parent = idx;
        }

        scene.phys_bones.push(PhysBoneChainSpec {
            root_bone_index: pb_root,
            pull: 0.25,
            spring: 0.35,
            gravity: 0.15,
            gravity_falloff: 0.1,
            immobile: 0.0,
            limit_type: "Angle".to_owned(),
            max_angle_x: 45.0,
            max_angle_z: 45.0,
            ..PhysBoneChainSpec::default()
        });

        // Add a second 3-bone PhysBone side-hair chain so max_jiggle_bone_count=4 triggers
        // atomic chain-group capping warning (RetargetJiggleBonesCapped).
        let pb2_root = scene.bones.len() as i32;
        let mut parent2 = 5i32; // Head
        for seg in 0..3 {
            let idx = scene.bones.len() as i32;
            let pos = Vec3::new(0.10, 1.42 - 0.09 * (seg as f32), -0.06);
            scene.bones.push(make_bone(
                idx,
                parent2,
                &format!("SideHair_{seg}"),
                pos,
                HumanoidBone::None,
            ));
            push_quad_tri_pair(
                &mut deco_verts,
                pos,
                pos + Vec3::new(0.02, 0.0, 0.0),
                pos + Vec3::new(0.02, -0.05, 0.0),
                pos + Vec3::new(0.0, -0.05, 0.0),
                Vec3::NEG_Z,
                BoneWeight4::single(idx),
            );
            parent2 = idx;
        }
        scene.phys_bones.push(PhysBoneChainSpec {
            root_bone_index: pb2_root,
            pull: 0.25,
            spring: 0.35,
            gravity: 0.15,
            gravity_falloff: 0.1,
            immobile: 0.0,
            limit_type: "Angle".to_owned(),
            max_angle_x: 40.0,
            max_angle_z: 40.0,
            ..PhysBoneChainSpec::default()
        });

        let deco_count = deco_verts.len();
        scene.mesh_parts.push(AvatarMeshPart {
            name: "HairAndRibbons".to_owned(),
            default_active: true,
            vertices: deco_verts,
            sub_meshes: vec![AvatarSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: deco_count,
            }],
            ..AvatarMeshPart::default()
        });

        let options = RetargetOptions {
            target_survivor: SurvivorId::Zoey,
            enable_jiggle_bones: true,
            max_bone_count: 124,
            max_jiggle_bone_count: 2, // Force capping warning on our 4-bone chain (or atomic cap)
            ..RetargetOptions::default()
        };

        let model_en = AvatarRetargetPipeline::process_with_language(
            &mut scene.clone(),
            &options,
            ResolvedLanguage::En,
        );
        assert!(
            model_en.proportion_skeleton.len() <= 124,
            "proportion skeleton must stay <= 124 bones, got {}",
            model_en.proportion_skeleton.len()
        );
        assert!(
            model_en.collapsed_bone_count > 0,
            "expected auxiliary bones to be collapsed"
        );
        assert!(
            model_en
                .warnings
                .iter()
                .any(|w| w.contains("Collapsed") && w.contains("124")),
            "expected localized En collapse warning, got: {:?}",
            model_en.warnings
        );

        assert!(
            model_en
                .warnings
                .iter()
                .any(|w| w.contains("Capped jigglebones")),
            "expected localized En jigglebone cap warning, got: {:?}",
            model_en.warnings
        );

        let model_ja_capped = AvatarRetargetPipeline::process_with_language(
            &mut scene.clone(),
            &options,
            ResolvedLanguage::Ja,
        );
        assert!(
            model_ja_capped
                .warnings
                .iter()
                .any(|w| w.contains("ジグルボーン")),
            "expected localized Ja jigglebone cap warning, got: {:?}",
            model_ja_capped.warnings
        );

        // Now run with generous jiggle budget to verify `$JiggleBone` emission
        let options_jiggle = RetargetOptions {
            target_survivor: SurvivorId::Zoey,
            enable_jiggle_bones: true,
            max_bone_count: 124,
            max_jiggle_bone_count: 48,
            ..RetargetOptions::default()
        };
        let model_zh = AvatarRetargetPipeline::process_with_language(
            &mut scene,
            &options_jiggle,
            ResolvedLanguage::ZhCn,
        );
        let jiggle_bones: Vec<&SmdBone> = model_zh
            .proportion_skeleton
            .iter()
            .filter(|b| b.is_jiggle_bone)
            .collect();
        assert!(
            !jiggle_bones.is_empty(),
            "expected PhysBone ponytail chain to emit $jigglebone metadata"
        );
        assert!(
            model_zh.warnings.iter().any(|w| w.contains("已折叠")),
            "expected ZhCn collapse warning, got: {:?}",
            model_zh.warnings
        );

        // Also test full SmdWriter + QcGenerator compatibility with this retargeted model!
        let tmp_dir = std::env::temp_dir().join(format!(
            "manikin_pipeline_e2e_test_{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&tmp_dir);
        let mut mat_names = HashMap::new();
        mat_names.insert(0, "body_mat".to_owned());
        mat_names.insert(1, "face_mat".to_owned());

        let manifest = SmdWriter::export_all(
            &model_zh,
            &tmp_dir,
            &mat_names,
            true,
            false,
            0.0,
        )
        .expect("SmdWriter::export_all must succeed on pipeline output");
        assert!(manifest.has_facial_flexes(), "expected VTA flex manifest");

        let qc_res = QcGenerator::generate_with_companion_and_shim(
            &model_zh,
            &manifest,
            &options_jiggle,
            &tmp_dir,
            "models/survivors/manikin_test",
        )
        .expect("QcGenerator::generate_with_companion_and_shim must succeed");
        let qc_text = std::fs::read_to_string(&qc_res.main_qc_path)
            .expect("survivor QC file should be readable");
        assert!(
            qc_text.contains("$JiggleBone"),
            "expected $JiggleBone directives in generated QC"
        );
        assert!(
            qc_text.contains("flexfile"),
            "expected flexfile VTA block in generated QC"
        );
        let _ = std::fs::remove_dir_all(&tmp_dir);
    }

    #[test]
    fn occluded_body_skin_culling_and_zero_scale_sanitization_run_in_pipeline() {
        let mut scene = build_synthetic_humanoid_scene();

        // Add a zero-scale bone under Chest and attach a hidden accessory triangle to it
        let zero_idx = scene.bones.len() as i32;
        let mut zero_bone = make_bone(
            zero_idx,
            2,
            "HiddenScaledProp",
            Vec3::new(0.0, 1.20, 0.05),
            HumanoidBone::None,
        );
        zero_bone.local_scale = Vec3::ZERO;
        scene.bones.push(zero_bone);

        // Build a full-body skin candidate (>3000 verts, torso + arm + lower leg)
        let mut skin_verts = Vec::new();
        // Dense torso front panel at Z = 0.09 (occluded by jacket at Z = 0.11)
        let cols = 28usize;
        let rows = 20usize;
        for r in 0..rows {
            for c in 0..cols {
                let x0 = -0.10 + 0.20 * (c as f32 / cols as f32);
                let x1 = -0.10 + 0.20 * ((c + 1) as f32 / cols as f32);
                let y0 = 0.92 + 0.30 * (r as f32 / rows as f32);
                let y1 = 0.92 + 0.30 * ((r + 1) as f32 / rows as f32);
                push_quad_tri_pair(
                    &mut skin_verts,
                    Vec3::new(x0, y0, 0.09),
                    Vec3::new(x1, y0, 0.09),
                    Vec3::new(x1, y1, 0.09),
                    Vec3::new(x0, y1, 0.09),
                    Vec3::Z,
                    BoneWeight4::single(2),
                );
            }
        }
        // Add exposed arm, lower leg, and zero-scale prop triangles
        push_quad_tri_pair(
            &mut skin_verts,
            Vec3::new(-0.16, 1.24, 0.05),
            Vec3::new(-0.36, 1.24, 0.05),
            Vec3::new(-0.36, 1.32, 0.05),
            Vec3::new(-0.16, 1.32, 0.05),
            Vec3::Z,
            BoneWeight4::single(15),
        );
        push_quad_tri_pair(
            &mut skin_verts,
            Vec3::new(-0.12, 0.10, 0.05),
            Vec3::new(-0.06, 0.10, 0.05),
            Vec3::new(-0.06, 0.40, 0.05),
            Vec3::new(-0.12, 0.40, 0.05),
            Vec3::Z,
            BoneWeight4::single(7),
        );
        push_quad_tri_pair(
            &mut skin_verts,
            Vec3::new(-0.02, 1.15, 0.20),
            Vec3::new(0.02, 1.15, 0.20),
            Vec3::new(0.02, 1.19, 0.20),
            Vec3::new(-0.02, 1.19, 0.20),
            Vec3::Z,
            BoneWeight4::single(zero_idx),
        );

        let initial_skin_verts = skin_verts.len();
        assert!(initial_skin_verts > DEFAULT_MIN_BODY_SKIN_CANDIDATE_VERTICES);

        // Replace Body with dense skin mesh and add an opaque outer Jacket covering Z = 0.11
        scene.mesh_parts[0] = AvatarMeshPart {
            name: "Body".to_owned(),
            default_active: true,
            vertices: skin_verts,
            sub_meshes: vec![AvatarSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: initial_skin_verts,
            }],
            ..AvatarMeshPart::default()
        };

        let mut jacket_verts = Vec::new();
        push_quad_tri_pair(
            &mut jacket_verts,
            Vec3::new(-0.14, 0.88, 0.11),
            Vec3::new(0.14, 0.88, 0.11),
            Vec3::new(0.14, 1.26, 0.11),
            Vec3::new(-0.14, 1.26, 0.11),
            Vec3::Z,
            BoneWeight4::single(2),
        );
        let jacket_count = jacket_verts.len();
        scene.mesh_parts.push(AvatarMeshPart {
            name: "OpaqueJacket".to_owned(),
            default_active: true,
            vertices: jacket_verts,
            sub_meshes: vec![AvatarSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: jacket_count,
            }],
            ..AvatarMeshPart::default()
        });

        let model = AvatarRetargetPipeline::process(&mut scene, &RetargetOptions::default());
        let body_out = model
            .mesh_parts
            .iter()
            .find(|p| p.name == "Body")
            .expect("Body part should survive with exposed triangles");

        assert!(
            body_out.vertices.len() < initial_skin_verts - 6,
            "expected both zero-scale prop AND occluded torso skin triangles to be culled (initial={initial_skin_verts}, out={})",
            body_out.vertices.len()
        );
    }

    #[test]
    fn bodygroup_limit_unmatched_part_warnings_and_summary_all_four_languages() {
        let mut scene = build_synthetic_humanoid_scene();
        let mut options = RetargetOptions::default();

        // Add 33 distinct toggle parts to exceed MAX_L4N_BODYGROUPS (31)
        for i in 0..33 {
            let name = format!("Accessory_{i:02}");
            let mut verts = Vec::new();
            push_quad_tri_pair(
                &mut verts,
                Vec3::new(-0.02, 1.20, 0.12),
                Vec3::new(0.02, 1.20, 0.12),
                Vec3::new(0.02, 1.24, 0.12),
                Vec3::new(-0.02, 1.24, 0.12),
                Vec3::Z,
                BoneWeight4::single(2),
            );
            scene.mesh_parts.push(AvatarMeshPart {
                name: name.clone(),
                default_active: true,
                vertices: verts,
                sub_meshes: vec![AvatarSubMesh {
                    material_index: 0,
                    start_vertex: 0,
                    vertex_count: 6,
                }],
                ..AvatarMeshPart::default()
            });
            options
                .part_modes
                .insert(name, PartExportMode::BodygroupToggle);
        }
        options
            .part_modes
            .insert("MissingGhostPart".to_owned(), PartExportMode::AlwaysVisible);

        for lang in ResolvedLanguage::ALL {
            let model = AvatarRetargetPipeline::process_with_language(
                &mut scene.clone(),
                &options,
                lang,
            );
            let bg_parts = model
                .mesh_parts
                .iter()
                .filter(|p| p.export_mode == PartExportMode::BodygroupToggle)
                .count();
            assert_eq!(bg_parts, RetargetOptions::MAX_L4N_BODYGROUPS);
            assert!(
                model.warnings.len() >= 3,
                "expected 2 bodygroup overflow + 1 missing part warning in {lang:?}, got {:?}",
                model.warnings
            );
            for w in &model.warnings {
                assert!(!w.contains('{') && !w.contains('}'), "unexpanded placeholder in {w}");
            }

            let summary = format_retarget_summary(&model, lang);
            assert!(!summary.is_empty());
            assert!(
                !summary.contains('{') && !summary.contains('}'),
                "unexpanded placeholder in summary: {summary}"
            );
            assert!(summary.contains(model.survivor.display_name));
        }
    }

    #[test]
    fn compiled_context_and_single_part_retarget_match_full_pipeline() {
        let mut scene_full = build_synthetic_humanoid_scene();
        let mut scene_ctx = scene_full.clone();
        let options = RetargetOptions::default();

        let full_model = AvatarRetargetPipeline::process(&mut scene_full, &options);
        let ctx = AvatarRetargetPipeline::build_compiled_context(&mut scene_ctx, &options);

        assert!(
            ctx.lateral_sleeve_coherence.is_some(),
            "humanoid scene with both arms should populate lateral_sleeve_coherence"
        );

        let face_src = &scene_ctx.mesh_parts[1];
        let single_face = AvatarRetargetPipeline::retarget_part(
            &scene_ctx,
            face_src,
            &ctx,
            PartExportMode::AlwaysVisible,
            None,
            1,
        );
        let full_face = full_model
            .mesh_parts
            .iter()
            .find(|p| p.name == "Face")
            .expect("Face part must exist in full model");

        assert_eq!(single_face.vertices.len(), full_face.vertices.len());
        assert_eq!(single_face.flex_channels.len(), full_face.flex_channels.len());
        for (a, b) in single_face.vertices.iter().zip(full_face.vertices.iter()) {
            assert!(
                a.position.distance(b.position) < 1e-3,
                "single-part retarget position diverged: {:?} vs {:?}",
                a.position,
                b.position
            );
            let (_, w0, w1, w2) = a.normalized_weights();
            assert!(((w0 + w1 + w2) - 1.0).abs() < 1e-4);
        }

        // Verify RetargetPartGeometryOnly helper produces valid top-3 normalized vertices
        let geom_only = AvatarRetargetPipeline::retarget_part_geometry_only(
            &scene_ctx.mesh_parts[0],
            PartExportMode::AlwaysVisible,
            ctx.height_scale,
            ctx.flip_180,
            ctx.pre_dqs_root_shift,
            ctx.post_ground_delta,
            &ctx.bone_retarget_dqs,
            &ctx.src_to_final_bone,
            &ctx.proportion_skeleton,
            &ctx.weight_post_process,
        );
        assert_eq!(geom_only.vertices.len(), scene_ctx.mesh_parts[0].vertices.len());
        assert!(geom_only.flex_channels.is_empty());
        assert_eq!(geom_only.sub_meshes.len(), 1);
    }

    fn build_full_humanoid_scene_with_arms_and_fingers() -> AvatarScene {
        let mut scene = build_synthetic_humanoid_scene();

        // Add left & right index finger chains so 1P viewmodel finger retargeting is exercised end-to-end
        let l_hand_idx = 17i32;
        let r_hand_idx = 21i32;
        let l_idx_prox = scene.bones.len() as i32;
        scene.bones.push(make_bone(
            l_idx_prox,
            l_hand_idx,
            "LeftIndexProximal",
            Vec3::new(-0.69, 1.28, 0.02),
            HumanoidBone::LeftIndexProximal,
        ));
        let l_idx_mid = scene.bones.len() as i32;
        scene.bones.push(make_bone(
            l_idx_mid,
            l_idx_prox,
            "LeftIndexIntermediate",
            Vec3::new(-0.73, 1.28, 0.02),
            HumanoidBone::LeftIndexIntermediate,
        ));
        let r_idx_prox = scene.bones.len() as i32;
        scene.bones.push(make_bone(
            r_idx_prox,
            r_hand_idx,
            "RightIndexProximal",
            Vec3::new(0.69, 1.28, 0.02),
            HumanoidBone::RightIndexProximal,
        ));
        let r_idx_mid = scene.bones.len() as i32;
        scene.bones.push(make_bone(
            r_idx_mid,
            r_idx_prox,
            "RightIndexIntermediate",
            Vec3::new(0.73, 1.28, 0.02),
            HumanoidBone::RightIndexIntermediate,
        ));

        // Enrich Body with forearms, hands, and finger geometry so Body is a complete humanoid skin mesh
        let body = scene
            .mesh_parts
            .iter_mut()
            .find(|p| p.name == "Body")
            .expect("missing Body");
        // Left forearm, hand, finger
        push_quad_tri_pair(
            &mut body.vertices,
            Vec3::new(-0.40, 1.25, 0.03),
            Vec3::new(-0.60, 1.25, 0.03),
            Vec3::new(-0.60, 1.31, 0.03),
            Vec3::new(-0.40, 1.31, 0.03),
            Vec3::Z,
            BoneWeight4::single(16),
        );
        push_quad_tri_pair(
            &mut body.vertices,
            Vec3::new(-0.60, 1.26, 0.02),
            Vec3::new(-0.67, 1.26, 0.02),
            Vec3::new(-0.67, 1.30, 0.02),
            Vec3::new(-0.60, 1.30, 0.02),
            Vec3::Z,
            BoneWeight4::single(l_hand_idx),
        );
        push_quad_tri_pair(
            &mut body.vertices,
            Vec3::new(-0.68, 1.27, 0.02),
            Vec3::new(-0.73, 1.27, 0.02),
            Vec3::new(-0.73, 1.29, 0.02),
            Vec3::new(-0.68, 1.29, 0.02),
            Vec3::Z,
            BoneWeight4::single(l_idx_prox),
        );
        // Right forearm, hand, finger
        push_quad_tri_pair(
            &mut body.vertices,
            Vec3::new(0.40, 1.25, 0.03),
            Vec3::new(0.60, 1.25, 0.03),
            Vec3::new(0.60, 1.31, 0.03),
            Vec3::new(0.40, 1.31, 0.03),
            Vec3::Z,
            BoneWeight4::single(20),
        );
        push_quad_tri_pair(
            &mut body.vertices,
            Vec3::new(0.60, 1.26, 0.02),
            Vec3::new(0.67, 1.26, 0.02),
            Vec3::new(0.67, 1.30, 0.02),
            Vec3::new(0.60, 1.30, 0.02),
            Vec3::Z,
            BoneWeight4::single(r_hand_idx),
        );
        push_quad_tri_pair(
            &mut body.vertices,
            Vec3::new(0.68, 1.27, 0.02),
            Vec3::new(0.73, 1.27, 0.02),
            Vec3::new(0.73, 1.29, 0.02),
            Vec3::new(0.68, 1.29, 0.02),
            Vec3::Z,
            BoneWeight4::single(r_idx_prox),
        );
        body.sub_meshes[0].vertex_count = body.vertices.len();

        scene
    }

    #[test]
    fn end_to_end_1p_v_arms_isolation_36_bones_and_smd_qc_emission() {
        use crate::retarget::viewmodel::is_universal_vm_arm_bone;

        let mut scene = build_full_humanoid_scene_with_arms_and_fingers();

        // Add tight arm-warmer sleeves hugging LeftLowerArm->LeftHand and RightLowerArm->RightHand
        let l_lower_idx = scene
            .bones
            .iter()
            .position(|b| b.humanoid_role == HumanoidBone::LeftLowerArm)
            .expect("missing LeftLowerArm");
        let r_lower_idx = scene
            .bones
            .iter()
            .position(|b| b.humanoid_role == HumanoidBone::RightLowerArm)
            .expect("missing RightLowerArm");
        let l_lower_pos = scene.bones[l_lower_idx].world_matrix.w_axis.truncate();
        let r_lower_pos = scene.bones[r_lower_idx].world_matrix.w_axis.truncate();

        let sleeve_mat_idx = scene.materials.len() as i32;
        scene.materials.push(AvatarMaterial {
            name: "SleeveMat".to_owned(),
            index: sleeve_mat_idx,
            ..AvatarMaterial::default()
        });

        let mut sleeve_verts = Vec::new();
        for (center, b_idx) in [
            (l_lower_pos + Vec3::new(-0.08, 0.0, 0.0), l_lower_idx as i32),
            (r_lower_pos + Vec3::new(0.08, 0.0, 0.0), r_lower_idx as i32),
        ] {
            for k in 0..4 {
                let off = k as f32 * 0.015;
                push_quad_tri_pair(
                    &mut sleeve_verts,
                    center + Vec3::new(-0.02 + off, -0.02, 0.03),
                    center + Vec3::new(0.02 + off, -0.02, 0.03),
                    center + Vec3::new(0.02 + off, 0.02, 0.03),
                    center + Vec3::new(-0.02 + off, 0.02, 0.03),
                    Vec3::Z,
                    BoneWeight4::single(b_idx),
                );
            }
        }
        scene.mesh_parts.push(AvatarMeshPart {
            name: "TightSleeves".to_owned(),
            default_active: true,
            sub_meshes: vec![AvatarSubMesh {
                material_index: sleeve_mat_idx,
                start_vertex: 0,
                vertex_count: sleeve_verts.len(),
            }],
            vertices: sleeve_verts,
            ..AvatarMeshPart::default()
        });

        // Add skirt weighted to Hips (must be excluded from v_arms)
        let mut skirt_verts = Vec::new();
        push_quad_tri_pair(
            &mut skirt_verts,
            Vec3::new(-0.20, 0.60, 0.14),
            Vec3::new(0.20, 0.60, 0.14),
            Vec3::new(0.18, 0.85, 0.12),
            Vec3::new(-0.18, 0.85, 0.12),
            Vec3::Z,
            BoneWeight4::single(0),
        );
        let skirt_mat_idx = scene.materials.len() as i32;
        scene.materials.push(AvatarMaterial {
            name: "SkirtMat".to_owned(),
            index: skirt_mat_idx,
            ..AvatarMaterial::default()
        });
        scene.mesh_parts.push(AvatarMeshPart {
            name: "Skirt".to_owned(),
            default_active: true,
            sub_meshes: vec![AvatarSubMesh {
                material_index: skirt_mat_idx,
                start_vertex: 0,
                vertex_count: skirt_verts.len(),
            }],
            vertices: skirt_verts,
            ..AvatarMeshPart::default()
        });

        let mut options = RetargetOptions::default();
        options.target_survivor = SurvivorId::Zoey;
        options.generate_first_person_arms = true;

        let model =
            AvatarRetargetPipeline::process_with_language(&mut scene, &options, ResolvedLanguage::En);

        assert!(
            !model.viewmodel_skeleton.is_empty(),
            "viewmodel_skeleton must be loaded when generate_first_person_arms = true"
        );
        let vm_arms = model
            .viewmodel_arms_mesh
            .as_ref()
            .expect("viewmodel_arms_mesh must be Some when generate_first_person_arms = true");
        assert_eq!(vm_arms.name, "v_arms");
        assert!(!vm_arms.vertices.is_empty());
        assert_eq!(vm_arms.vertices.len() % 3, 0);

        // Verify sleeves (sleeve_mat_idx) and body arms/hands/fingers (mat 0) were preserved,
        // while head (mat 1), skirt (skirt_mat_idx), torso, and legs were culled.
        let body_total_verts: usize = model.mesh_parts.iter().map(|p| p.vertices.len()).sum();
        assert!(
            vm_arms.vertices.len() < body_total_verts,
            "v_arms ({}) must have fewer vertices than full 3P avatar ({body_total_verts}) after culling head/torso/legs/skirt",
            vm_arms.vertices.len()
        );
        assert!(
            vm_arms.sub_meshes.iter().any(|sm| sm.material_index == 0),
            "expected bare arm/hand submesh (mat 0) in v_arms"
        );
        assert!(
            vm_arms
                .sub_meshes
                .iter()
                .any(|sm| sm.material_index == sleeve_mat_idx),
            "expected tight sleeve submesh (mat {sleeve_mat_idx}) preserved in v_arms"
        );
        assert!(
            !vm_arms.sub_meshes.iter().any(|sm| sm.material_index == 1),
            "Face/head submesh (mat 1) must be culled from v_arms"
        );
        assert!(
            !vm_arms
                .sub_meshes
                .iter()
                .any(|sm| sm.material_index == skirt_mat_idx),
            "Skirt submesh (mat {skirt_mat_idx}) must be culled from v_arms"
        );

        let valid_36_ids: HashSet<i32> = model
            .viewmodel_skeleton
            .iter()
            .filter(|b| is_universal_vm_arm_bone(&b.name))
            .map(|b| b.id)
            .collect();
        assert_eq!(valid_36_ids.len(), 36);

        for v in &vm_arms.vertices {
            assert!(v.position.is_finite());
            assert!(v.normal.is_finite());
            assert!(
                (1..=3).contains(&v.link_count),
                "v_arms vertex link_count must be in 1..=3, got {}",
                v.link_count
            );
            let (count, w0, w1, w2) = v.normalized_weights();
            assert!((1..=3).contains(&count));
            assert!(
                ((w0 + w1 + w2) - 1.0).abs() <= 1e-4,
                "v_arms weight sum must equal 1.0, got {}",
                w0 + w1 + w2
            );
            assert!(
                valid_36_ids.contains(&v.bone0),
                "v_arms bone0={} outside 36 universal bones",
                v.bone0
            );
            if v.link_count >= 2 {
                assert!(valid_36_ids.contains(&v.bone1));
            }
            if v.link_count >= 3 {
                assert!(valid_36_ids.contains(&v.bone2));
            }
        }

        // Verify localized enabled summary across En and ZhCn
        for lang in [ResolvedLanguage::En, ResolvedLanguage::ZhCn] {
            let summary = format_retarget_summary(&model, lang);
            let enabled_str = tr(lang, TrKey::RetargetFirstPersonEnabled);
            assert!(
                summary.contains(enabled_str),
                "expected '{enabled_str}' in summary for {lang:?}, got '{summary}'"
            );
        }

        // Verify real SmdWriter + QcGenerator emission for 1P v_arms
        let temp_dir = std::env::temp_dir().join(format!(
            "manikin_1p_v_arms_e2e_{}_{}",
            std::process::id(),
            vm_arms.vertices.len()
        ));
        let _ = std::fs::remove_dir_all(&temp_dir);
        std::fs::create_dir_all(&temp_dir).expect("create temp dir");

        let mut mat_names = HashMap::new();
        mat_names.insert(0, "body_mat".to_owned());
        mat_names.insert(1, "face_mat".to_owned());
        mat_names.insert(sleeve_mat_idx, "sleeve_mat".to_owned());
        mat_names.insert(skirt_mat_idx, "skirt_mat".to_owned());
        let smd_manifest =
            SmdWriter::export_all(&model, &temp_dir, &mat_names, false, false, 0.0)
                .expect("SmdWriter::export_all");
        assert!(
            smd_manifest.viewmodel_arms_smd.is_some(),
            "expected viewmodel_arms_smd in manifest"
        );
        assert!(!smd_manifest.viewmodel_arms_chunks.is_empty());
        for chunk in &smd_manifest.viewmodel_arms_chunks {
            let smd_path = temp_dir.join(chunk);
            assert!(smd_path.exists(), "missing 1P SMD chunk {}", smd_path.display());
            let content = std::fs::read_to_string(&smd_path).expect("read v_arms smd");
            assert!(content.contains("triangles"));
            assert!(content.contains("ValveBiped.Bip01_L_UpperArm"));
        }

        let convert_opts = crate::models::ConvertOptions::default();
        let qc_result = QcGenerator::generate_with_companion_and_shim(
            &model,
            &smd_manifest,
            &convert_opts,
            &temp_dir,
            "manikin_test",
        )
        .expect("QcGenerator::generate_with_companion_and_shim");
        let vm_qc_path = qc_result
            .viewmodel_qc_path
            .as_ref()
            .expect("expected viewmodel_qc_path");
        assert!(vm_qc_path.exists());
        let vm_qc_text = std::fs::read_to_string(vm_qc_path).expect("read viewmodel qc");
        assert!(vm_qc_text.contains("$ModelName"));
        assert!(vm_qc_text.contains(&model.survivor.v_arms_model_path));
        assert!(vm_qc_text.contains("$BoneMerge \"ValveBiped.Bip01_L_UpperArm\""));
        assert!(vm_qc_text.contains("$BoneMerge \"ValveBiped.Bip01_R_Hand\""));

        let _ = std::fs::remove_dir_all(&temp_dir);
    }

    #[test]
    fn first_person_disabled_leaves_viewmodel_none_and_emits_localized_summary() {
        let scene = build_full_humanoid_scene_with_arms_and_fingers();
        let mut options = RetargetOptions::default();
        options.generate_first_person_arms = false;

        for lang in [ResolvedLanguage::En, ResolvedLanguage::ZhCn] {
            let model =
                AvatarRetargetPipeline::process_with_language(&mut scene.clone(), &options, lang);
            assert!(
                model.viewmodel_arms_mesh.is_none(),
                "viewmodel_arms_mesh must be None when generate_first_person_arms = false"
            );
            assert!(
                model.viewmodel_skeleton.is_empty(),
                "viewmodel_skeleton must be empty when generate_first_person_arms = false"
            );

            let summary = format_retarget_summary(&model, lang);
            let disabled_str = tr(lang, TrKey::RetargetFirstPersonDisabled);
            let enabled_str = tr(lang, TrKey::RetargetFirstPersonEnabled);
            assert!(
                summary.contains(disabled_str),
                "expected '{disabled_str}' in summary for {lang:?}, got '{summary}'"
            );
            assert!(
                !summary.contains(enabled_str),
                "did not expect '{enabled_str}' in disabled summary for {lang:?}, got '{summary}'"
            );
        }
    }

    #[test]
    fn first_person_overrides_and_intact_bare_arm_fallback_work_end_to_end() {
        let mut scene = build_full_humanoid_scene_with_arms_and_fingers();
        let l_hand_idx = scene
            .bones
            .iter()
            .position(|b| b.humanoid_role == HumanoidBone::LeftHand)
            .expect("missing LeftHand");
        let l_hand_pos = scene.bones[l_hand_idx].world_matrix.w_axis.truncate();

        // Attach an intact_1p_mesh snapshot to Body with a distinct material index
        let intact_mat_idx = scene.materials.len() as i32;
        scene.materials.push(AvatarMaterial {
            name: "IntactBareArmMat".to_owned(),
            index: intact_mat_idx,
            ..AvatarMaterial::default()
        });
        let mut intact_verts = Vec::new();
        push_quad_tri_pair(
            &mut intact_verts,
            l_hand_pos + Vec3::new(-0.02, -0.02, 0.0),
            l_hand_pos + Vec3::new(0.02, -0.02, 0.0),
            l_hand_pos + Vec3::new(0.02, 0.02, 0.0),
            l_hand_pos + Vec3::new(-0.02, 0.02, 0.0),
            Vec3::Z,
            BoneWeight4::single(l_hand_idx as i32),
        );
        let intact_mesh = AvatarMeshPart {
            name: "Body_intact1p".to_owned(),
            default_active: true,
            sub_meshes: vec![AvatarSubMesh {
                material_index: intact_mat_idx,
                start_vertex: 0,
                vertex_count: intact_verts.len(),
            }],
            vertices: intact_verts,
            ..AvatarMeshPart::default()
        };
        let body = scene
            .mesh_parts
            .iter_mut()
            .find(|p| p.name == "Body")
            .expect("missing Body");
        body.intact_1p_mesh = Some(Box::new(intact_mesh));

        let mut options = RetargetOptions::default();
        options.generate_first_person_arms = true;

        // With no external sleeve covering Body in 1P, Body resolves to intact_1p_mesh
        let model = AvatarRetargetPipeline::process(&mut scene.clone(), &options);
        let vm = model
            .viewmodel_arms_mesh
            .as_ref()
            .expect("expected v_arms from intact_1p_mesh");
        assert!(
            vm.sub_meshes
                .iter()
                .any(|sm| sm.material_index == intact_mat_idx),
            "expected intact_1p_mesh material {intact_mat_idx} to be selected when no external sleeve is in 1P"
        );

        // Explicitly disabling Body via first_person_arm_part_overrides yields no arm geometry
        options
            .first_person_arm_part_overrides
            .insert("Body".to_owned(), false);
        let model_excluded = AvatarRetargetPipeline::process(&mut scene, &options);
        assert!(
            model_excluded.viewmodel_arms_mesh.is_none(),
            "disabling Body via override (with Face carrying no arm weights) must yield None"
        );
    }
}
