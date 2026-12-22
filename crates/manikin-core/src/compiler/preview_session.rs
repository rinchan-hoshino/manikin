//! Stateful compiled-result cache and live-evaluation session for an [`AvatarScene`] preview.
//!
//! Decouples material decoding (once per scene) and global skeleton retargeting
//! ([`CompiledRetargetContext`]) so toggling parts is O(1) (~0ms), while dynamically re-culling
//! occluded body skin parts and rebuilding 1st-person `v_arms` only when affected parts change.

use std::collections::{BTreeMap, HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicI32, AtomicU64, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

use glam::Vec3;
use serde::{Deserialize, Serialize};

use crate::exporters::{RetargetedMeshPart, RetargetedModel, SmdWriter};
use crate::formats::vtf_writer::VtfEncodeResult;
use crate::models::{
    AvatarMaterial, AvatarMeshPart, AvatarScene, ConvertOptions, PartExportMode, SmdBone,
    SurvivorId,
};
use crate::retarget::cull::{
    cull_occluded_body_skin_parts, DEFAULT_MIN_BODY_SKIN_CANDIDATE_VERTICES,
};
use crate::retarget::viewmodel::{
    build_first_person_arms_mesh, build_first_person_recommended_part_names,
    has_external_arm_covering_part_in_1p, resolve_first_person_source_mesh,
};
use crate::retarget::{AvatarRetargetPipeline, CompiledRetargetContext};
use crate::source_engine::{
    build_preview_mesh_part, AttachmentPreviewEvaluator, AvatarPreviewData, BuiltinPoseLibrary,
    CompiledCharacterVpkLoader, DeformedFacialMesh, EvaluatedAttachmentItem, EvaluatedSkeletonPose,
    EvaluatedViewmodelPreview, FacialExpressionPreset, FacialFlexPreviewer,
    HolsteredAttachmentSlot, PreviewBone, PreviewMaterial, PreviewMeshPart, PreviewPoseKind,
    SourceAnimationCatalog, SourceAnimationSampleInfo, SourceEngineError,
    SourceJiggleBoneSimulator, SourcePoseEvaluator, SurvivorAnimationLibrary, ViewmodelActionKind,
    ViewmodelPreviewEvaluator, ViewmodelWeaponKind,
};

static SESSION_COUNTER: AtomicU64 = AtomicU64::new(1);

/// Progress notification emitted by conversion and live-preview compilation passes.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ConversionProgress {
    pub stage: String,
    pub percent: i32,
    pub message: String,
}

impl ConversionProgress {
    pub fn new(stage: impl Into<String>, percent: i32, message: impl Into<String>) -> Self {
        Self {
            stage: stage.into(),
            percent,
            message: message.into(),
        }
    }
}

/// Summary report returned after an incremental live-preview compilation into a sandbox directory.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct LivePreviewCompileReport {
    pub success: bool,
    pub sandbox_directory: String,
    pub main_mdl_relative_path: String,
    pub target_survivor: SurvivorId,
    pub vtf_reencoded_count: usize,
    pub vtf_cache_hit_count: usize,
    pub vmt_only_hot_reload: bool,
    pub prop_recompiled: bool,
    pub shim_recompiled: bool,
    pub main_mdl_recompiled: bool,
    pub viewmodel_arms_recompiled: bool,
    pub compiler_used: String,
    pub compiler_log: String,
    pub warnings: Vec<String>,
    pub errors: Vec<String>,
}

/// Cached VTF encode entry keyed by material texture content hash.
#[derive(Debug, Clone)]
pub struct CachedVtfEntry {
    pub result: VtfEncodeResult,
    pub decoded_real_texture: bool,
}

/// Persistent incremental cache for live-preview MDL/VTF/VMT compilation inside a sandbox.
#[derive(Debug, Default)]
pub struct LivePreviewCompileCache {
    pub vtf_by_content_hash: HashMap<String, CachedVtfEntry>,
    pub written_vtf_hash_by_path: HashMap<String, String>,
    pub last_target_survivor: Option<SurvivorId>,
    pub last_geometry_signature: Option<String>,
    pub last_prop_signature: Option<String>,
    pub last_viewmodel_arms_signature: Option<String>,
    pub last_main_mdl_relative_path: Option<String>,
    pub last_prop_model_relative_path: Option<String>,
    pub last_prop_shim_model_relative_path: Option<String>,
    pub last_derived_material_aliases: Option<HashMap<String, String>>,
}

impl LivePreviewCompileCache {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn clear(&mut self) {
        self.vtf_by_content_hash.clear();
        self.written_vtf_hash_by_path.clear();
        self.last_target_survivor = None;
        self.last_geometry_signature = None;
        self.last_prop_signature = None;
        self.last_viewmodel_arms_signature = None;
        self.last_main_mdl_relative_path = None;
        self.last_prop_model_relative_path = None;
        self.last_prop_shim_model_relative_path = None;
        self.last_derived_material_aliases = None;
    }
}

/// Output of a single [`AvatarPreviewSession::update_preview`] call.
#[derive(Debug, Clone)]
pub struct PreviewUpdateResult {
    pub preview_data: AvatarPreviewData,
    pub full_geometry_rebuild: bool,
    pub changed_part_names: Vec<String>,
    pub cache_hits: usize,
    pub recompiled_parts: usize,
}

/// Builds GPU-ready [`PreviewMaterial`] descriptors from scene [`AvatarMaterial`]s (once per scene).
pub fn build_preview_materials(materials: &[AvatarMaterial]) -> Vec<PreviewMaterial> {
    let mut result = Vec::with_capacity(materials.len());
    for mat in materials {
        result.push(PreviewMaterial {
            index: mat.index,
            name: mat.name.clone(),
            base_color: mat.base_color,
            encoded_texture_bytes: mat.main_texture.as_ref().map(|t| t.encoded_bytes.clone()),
            force_alpha_test: mat.force_alpha_test,
            alpha_mode: mat.alpha_mode,
            alpha_cutoff: mat.alpha_cutoff,
            render_queue: mat.render_queue,
            cull_mode: mat.cull_mode,
            has_explicit_unity_material: mat.has_explicit_unity_material,
            ..Default::default()
        });
    }
    result
}

/// Exact 14-field key governing whether [`CompiledRetargetContext`] must be rebuilt.
#[derive(Debug, Clone, PartialEq, Eq)]
struct RetargetContextKey {
    target_survivor: SurvivorId,
    match_reference_height: bool,
    uniform_median_survivor_height: bool,
    height_scale_q4: i64,
    ground_offset_inches_q4: i64,
    arm_fold_angle_deg_q3: i64,
    weapon_hand_offset_q4: [i64; 3],
    max_bone_count: usize,
    max_jiggle_bone_count: usize,
    jiggle_enabled: bool,
    skirt_thigh_blend: bool,
    generate_first_person_arms: bool,
    first_person_arm_overrides_key: String,
    phys_bone_chain_overrides_key: String,
}

impl RetargetContextKey {
    fn from_options(o: &ConvertOptions) -> Self {
        Self {
            target_survivor: o.target_survivor,
            match_reference_height: o.match_reference_height,
            uniform_median_survivor_height: o.uniform_median_survivor_height,
            height_scale_q4: quantize(o.height_scale, 10_000.0),
            ground_offset_inches_q4: quantize(o.ground_offset_inches, 10_000.0),
            arm_fold_angle_deg_q3: quantize(o.arm_fold_angle_deg, 1_000.0),
            weapon_hand_offset_q4: [
                quantize(o.weapon_hand_offset.x, 10_000.0),
                quantize(o.weapon_hand_offset.y, 10_000.0),
                quantize(o.weapon_hand_offset.z, 10_000.0),
            ],
            max_bone_count: o.max_bone_count,
            max_jiggle_bone_count: o.max_jiggle_bone_count,
            jiggle_enabled: o.enable_jiggle_bones && o.jiggle_cone_angle_deg > 0.5,
            skirt_thigh_blend: o.skirt_thigh_blend,
            generate_first_person_arms: o.generate_first_person_arms,
            first_person_arm_overrides_key: build_bool_map_signature(
                &o.first_person_arm_part_overrides,
            ),
            phys_bone_chain_overrides_key: build_bool_map_signature(&o.phys_bone_chain_overrides),
        }
    }
}

fn quantize(v: f32, scale: f32) -> i64 {
    if !v.is_finite() {
        return 0;
    }
    (f64::from(v) * f64::from(scale)).round() as i64
}

fn build_bool_map_signature(map: &BTreeMap<String, bool>) -> String {
    if map.is_empty() {
        return String::new();
    }
    let mut entries: Vec<(String, char)> = map
        .iter()
        .map(|(k, &v)| (k.to_ascii_lowercase(), if v { '1' } else { '0' }))
        .collect();
    entries.sort_by(|a, b| a.0.cmp(&b.0));
    entries
        .into_iter()
        .map(|(k, v)| format!("{k}={v}"))
        .collect::<Vec<_>>()
        .join("|")
}

/// Stateful compiled-result cache for an [`AvatarScene`] preview session.
pub struct AvatarPreviewSession {
    base_scene: AvatarScene,
    cached_materials: Vec<PreviewMaterial>,
    arm_influenced_part_indices: HashSet<usize>,
    body_candidate_part_indices: HashSet<usize>,
    recommended_1p_part_names: HashSet<String>,
    cached_unculled_body_parts: HashMap<usize, RetargetedMeshPart>,
    cached_intact_1p_body_parts: HashMap<usize, RetargetedMeshPart>,
    live_compile_cache: LivePreviewCompileCache,
    default_live_sandbox_dir: PathBuf,

    active_context_key: Option<RetargetContextKey>,
    context: Option<CompiledRetargetContext>,
    preview_data: Option<AvatarPreviewData>,
    next_part_geometry_version: AtomicI32,
}

impl AvatarPreviewSession {
    /// Creates a new preview session for `base_scene`, pre-building its cached preview materials.
    pub fn new(base_scene: AvatarScene) -> Self {
        let cached_materials = build_preview_materials(&base_scene.materials);
        let safe_session_name = SmdWriter::make_safe_identifier(&base_scene.name, "avatar");
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        let seq = SESSION_COUNTER.fetch_add(1, Ordering::Relaxed);
        let default_live_sandbox_dir = std::env::temp_dir()
            .join("ManikinLivePreviewCache")
            .join(format!(
                "{safe_session_name}_{}_{seq}_{nanos:x}",
                std::process::id()
            ));

        Self {
            base_scene,
            cached_materials,
            arm_influenced_part_indices: HashSet::new(),
            body_candidate_part_indices: HashSet::new(),
            recommended_1p_part_names: HashSet::new(),
            cached_unculled_body_parts: HashMap::new(),
            cached_intact_1p_body_parts: HashMap::new(),
            live_compile_cache: LivePreviewCompileCache::new(),
            default_live_sandbox_dir,
            active_context_key: None,
            context: None,
            preview_data: None,
            next_part_geometry_version: AtomicI32::new(1),
        }
    }

    pub fn base_scene(&self) -> &AvatarScene {
        &self.base_scene
    }

    pub fn live_compile_cache(&self) -> &LivePreviewCompileCache {
        &self.live_compile_cache
    }

    pub fn live_compile_cache_mut(&mut self) -> &mut LivePreviewCompileCache {
        &mut self.live_compile_cache
    }

    pub fn default_live_sandbox_directory(&self) -> &Path {
        &self.default_live_sandbox_dir
    }

    pub fn cached_materials(&self) -> &[PreviewMaterial] {
        &self.cached_materials
    }

    pub fn active_context(&self) -> Option<&CompiledRetargetContext> {
        self.context.as_ref()
    }

    pub fn preview_data(&self) -> Option<&AvatarPreviewData> {
        self.preview_data.as_ref()
    }

    /// Updates the preview for `options`. Uses an O(1) fast path when the 14-field
    /// `RetargetContextKey` is unchanged, dynamically re-culling body skin parts and rebuilding
    /// 1P `v_arms` only when relevant part modes changed.
    pub fn update_preview(&mut self, options: &ConvertOptions) -> PreviewUpdateResult {
        let key = RetargetContextKey::from_options(options);
        if self.context.is_none()
            || self.preview_data.is_none()
            || self.active_context_key.as_ref() != Some(&key)
        {
            return self.rebuild_full_context(options, key);
        }

        // Fast path: global retarget context is unchanged; sync part visibility in O(1).
        let (arm_visibility_changed, always_visible_changed) = {
            let preview_data = self.preview_data.as_mut().expect("checked is_some");
            sync_part_export_modes(options, preview_data, &self.arm_influenced_part_indices)
        };

        let mut changed_names: Vec<String> = Vec::new();
        let mut recompiled_parts: usize = 0;

        if always_visible_changed && !self.body_candidate_part_indices.is_empty() {
            let part_modes: Vec<PartExportMode> = self
                .preview_data
                .as_ref()
                .expect("checked is_some")
                .retargeted_model
                .as_ref()
                .expect("has retargeted")
                .mesh_parts
                .iter()
                .map(|p| p.export_mode)
                .collect();

            let part_mode_pairs: Vec<(&AvatarMeshPart, PartExportMode)> = self
                .base_scene
                .mesh_parts
                .iter()
                .enumerate()
                .map(|(i, p)| {
                    (
                        p,
                        part_modes
                            .get(i)
                            .copied()
                            .unwrap_or(PartExportMode::AlwaysVisible),
                    )
                })
                .collect();

            let culled_by_idx = cull_occluded_body_skin_parts(
                &self.base_scene,
                &part_mode_pairs,
                DEFAULT_MIN_BODY_SKIN_CANDIDATE_VERTICES,
            );

            let mut sorted_body_indices: Vec<usize> =
                self.body_candidate_part_indices.iter().copied().collect();
            sorted_body_indices.sort_unstable();

            let ctx = self.context.as_ref().expect("checked is_some");
            let mut updates: Vec<(usize, RetargetedMeshPart, PreviewMeshPart, String)> =
                Vec::with_capacity(sorted_body_indices.len());
            for b_idx in sorted_body_indices {
                let src_part = &self.base_scene.mesh_parts[b_idx];
                let effective = culled_by_idx.get(&b_idx).unwrap_or(src_part);
                let mode = part_modes[b_idx];
                let bg_group = options
                    .part_bodygroup_groups
                    .get(&src_part.name)
                    .map(String::as_str);
                let bg_opt = options
                    .part_bodygroup_options
                    .get(&src_part.name)
                    .copied()
                    .unwrap_or(1);
                let r_part = AvatarRetargetPipeline::retarget_part(
                    &self.base_scene,
                    effective,
                    ctx,
                    mode,
                    bg_group,
                    bg_opt,
                );
                let p_part = build_preview_mesh_part(&r_part, self.next_geometry_version());
                updates.push((b_idx, r_part, p_part, src_part.name.clone()));
            }

            let preview_data = self.preview_data.as_mut().expect("checked is_some");
            let retargeted = preview_data
                .retargeted_model
                .as_mut()
                .expect("has retargeted");
            for (b_idx, r_part, p_part, name) in updates {
                retargeted.mesh_parts[b_idx] = r_part;
                preview_data.parts[b_idx] = p_part;
                changed_names.push(name);
                recompiled_parts += 1;
            }
            preview_data.total_triangles = preview_data
                .parts
                .iter()
                .map(PreviewMeshPart::triangle_count)
                .sum();
        }

        let has_vm_skel = self
            .context
            .as_ref()
            .is_some_and(|c| !c.viewmodel_skeleton.is_empty());
        if (arm_visibility_changed
            || (always_visible_changed && !self.body_candidate_part_indices.is_empty()))
            && options.generate_first_person_arms
            && has_vm_skel
        {
            let selected_1p = self.build_selected_first_person_arm_parts(options);
            let ctx = self.context.as_ref().expect("checked is_some");
            let vm_mesh = if selected_1p.is_empty() {
                None
            } else {
                build_first_person_arms_mesh(
                    &selected_1p,
                    &ctx.proportion_skeleton,
                    &ctx.viewmodel_skeleton,
                    Some(&self.base_scene.materials),
                    None,
                )
            };

            let vm_preview = vm_mesh
                .as_ref()
                .map(|m| build_preview_mesh_part(m, self.next_geometry_version()));
            let preview_data = self.preview_data.as_mut().expect("checked is_some");
            let had_vm = preview_data.viewmodel_arms_part.is_some();
            if let Some(ref mut retargeted) = preview_data.retargeted_model {
                retargeted.viewmodel_arms_mesh = vm_mesh;
            }
            preview_data.viewmodel_arms_part = vm_preview;
            if had_vm || preview_data.viewmodel_arms_part.is_some() {
                changed_names.push("v_arms".to_owned());
            }
        }

        PreviewUpdateResult {
            preview_data: self.preview_data.clone().expect("checked is_some"),
            full_geometry_rebuild: false,
            changed_part_names: changed_names,
            cache_hits: 0,
            recompiled_parts,
        }
    }

    fn rebuild_full_context(
        &mut self,
        options: &ConvertOptions,
        key: RetargetContextKey,
    ) -> PreviewUpdateResult {
        let ctx = AvatarRetargetPipeline::build_compiled_context(&mut self.base_scene, options);
        self.active_context_key = Some(key);

        let part_count = self.base_scene.mesh_parts.len();
        let mut resolved_modes = Vec::with_capacity(part_count);
        for src_part in &self.base_scene.mesh_parts {
            resolved_modes.push(resolve_part_mode(
                &src_part.name,
                src_part.default_active,
                options,
            ));
        }

        let part_mode_pairs: Vec<(&AvatarMeshPart, PartExportMode)> = self
            .base_scene
            .mesh_parts
            .iter()
            .zip(resolved_modes.iter().copied())
            .collect();

        let culled_by_idx = cull_occluded_body_skin_parts(
            &self.base_scene,
            &part_mode_pairs,
            DEFAULT_MIN_BODY_SKIN_CANDIDATE_VERTICES,
        );

        self.body_candidate_part_indices.clear();
        for &idx in culled_by_idx.keys() {
            self.body_candidate_part_indices.insert(idx);
        }

        self.recommended_1p_part_names.clear();
        for rec_name in build_first_person_recommended_part_names(&self.base_scene) {
            self.recommended_1p_part_names
                .insert(rec_name.to_ascii_lowercase());
        }
        self.cached_unculled_body_parts.clear();
        self.cached_intact_1p_body_parts.clear();

        let mut retargeted_parts = Vec::with_capacity(part_count);
        let mut preview_parts = Vec::with_capacity(part_count);
        let mut changed_names = Vec::with_capacity(part_count);

        let mut visible_min = Vec3::splat(f32::INFINITY);
        let mut visible_max = Vec3::splat(f32::NEG_INFINITY);
        let mut all_min = Vec3::splat(f32::INFINITY);
        let mut all_max = Vec3::splat(f32::NEG_INFINITY);
        let mut total_tris: usize = 0;

        for i in 0..part_count {
            let src_part = &self.base_scene.mesh_parts[i];
            let effective_part = culled_by_idx.get(&i).unwrap_or(src_part);
            let mode = resolved_modes[i];
            let bg_group = options
                .part_bodygroup_groups
                .get(&src_part.name)
                .map(String::as_str);
            let bg_opt = options
                .part_bodygroup_options
                .get(&src_part.name)
                .copied()
                .unwrap_or(1);
            let r_part = AvatarRetargetPipeline::retarget_part(
                &self.base_scene,
                effective_part,
                &ctx,
                mode,
                bg_group,
                bg_opt,
            );
            let p_part = build_preview_mesh_part(&r_part, self.next_geometry_version());

            let include_in_visible_bounds =
                r_part.default_active && r_part.export_mode != PartExportMode::Hidden;
            for v in &p_part.vertices {
                all_min = all_min.min(v.position);
                all_max = all_max.max(v.position);
                if include_in_visible_bounds {
                    visible_min = visible_min.min(v.position);
                    visible_max = visible_max.max(v.position);
                }
            }
            total_tris += p_part.triangle_count();

            retargeted_parts.push(r_part);
            preview_parts.push(p_part);
            changed_names.push(src_part.name.clone());
        }

        let (mut bounds_min, mut bounds_max) = if !visible_min.x.is_infinite() {
            (visible_min, visible_max)
        } else {
            (all_min, all_max)
        };
        if bounds_min.x.is_infinite() {
            bounds_min = Vec3::ZERO;
            bounds_max = Vec3::new(16.0, 16.0, 64.0);
        }

        self.rebuild_arm_influenced_part_indices(&retargeted_parts, &ctx.proportion_skeleton);

        let mut retargeted_model = RetargetedModel::new(ctx.survivor.clone());
        retargeted_model.original_bone_count = ctx.original_bone_count;
        retargeted_model.collapsed_bone_count = ctx.collapsed_bone_count;
        retargeted_model.auto_arm_fold_applied_deg = ctx.auto_arm_fold_applied_deg;
        retargeted_model.auto_ground_offset_inches = ctx.auto_ground_offset_inches;
        retargeted_model.auto_height_scale_applied = ctx.auto_uniform_scale;
        retargeted_model.reference_skeleton = ctx.reference_skeleton.clone();
        retargeted_model.proportion_skeleton = ctx.proportion_skeleton.clone();
        retargeted_model.mesh_parts = retargeted_parts;
        retargeted_model.materials = self.base_scene.materials.clone();
        retargeted_model.bone_constraints = ctx.bone_constraints.clone();
        retargeted_model.bodygroup_include_blank_overrides =
            options.bodygroup_include_blank_overrides.clone();
        retargeted_model.viewmodel_skeleton = ctx.viewmodel_skeleton.clone();
        retargeted_model.warnings = ctx.warnings.clone();

        let ref_count = ctx.reference_skeleton.len();
        let bones: Vec<PreviewBone> = ctx
            .proportion_skeleton
            .iter()
            .enumerate()
            .map(|(i, b)| PreviewBone {
                id: b.id,
                parent_id: b.parent_id,
                name: b.name.clone(),
                world_position: b.world_position(),
                is_jiggle_bone: b.is_jiggle_bone,
                is_core_valve_bone: i < ref_count,
            })
            .collect();

        let reference_bones: Vec<PreviewBone> = ctx
            .reference_skeleton
            .iter()
            .map(|rb| PreviewBone {
                id: rb.id,
                parent_id: rb.parent_id,
                name: rb.name.clone(),
                world_position: rb.world_position(),
                is_jiggle_bone: false,
                is_core_valve_bone: true,
            })
            .collect();

        let final_bone_count = ctx.proportion_skeleton.len();
        let target_survivor = ctx.survivor.kind;
        let warnings = ctx.warnings.clone();
        let original_bone_count = ctx.original_bone_count;
        let auto_arm_fold_applied_deg = ctx.auto_arm_fold_applied_deg;
        let auto_ground_offset_inches = ctx.auto_ground_offset_inches;
        let auto_height_scale_applied = ctx.auto_uniform_scale;

        self.context = Some(ctx);

        let recompiled_parts = preview_parts.len();
        let preview = AvatarPreviewData {
            avatar_name: self.base_scene.name.clone(),
            target_survivor,
            parts: preview_parts,
            viewmodel_arms_part: None,
            bones,
            reference_bones,
            materials: self.cached_materials.clone(),
            bounds_min,
            bounds_max,
            original_bone_count,
            final_bone_count,
            total_triangles: total_tris,
            auto_arm_fold_applied_deg,
            auto_ground_offset_inches,
            auto_height_scale_applied,
            use_linear_blend_skinning: false,
            is_compiled_mdl_preview: false,
            compiled_vpk_path: None,
            compiled_mdl_relative_path: None,
            compiled_mdl_bones: None,
            compiled_mdl_archive: None,
            proportion_predelta_map: None,
            retargeted_model: Some(retargeted_model),
            warnings,
        };
        self.preview_data = Some(preview);

        if options.generate_first_person_arms
            && self
                .context
                .as_ref()
                .is_some_and(|c| !c.viewmodel_skeleton.is_empty())
        {
            let selected_1p = self.build_selected_first_person_arm_parts(options);
            if !selected_1p.is_empty() {
                let ctx_ref = self.context.as_ref().expect("set above");
                let vm_mesh = build_first_person_arms_mesh(
                    &selected_1p,
                    &ctx_ref.proportion_skeleton,
                    &ctx_ref.viewmodel_skeleton,
                    Some(&self.base_scene.materials),
                    None,
                );
                let vm_preview = vm_mesh
                    .as_ref()
                    .map(|m| build_preview_mesh_part(m, self.next_geometry_version()));
                if let Some(ref mut prev) = self.preview_data {
                    if let Some(ref mut retargeted) = prev.retargeted_model {
                        retargeted.viewmodel_arms_mesh = vm_mesh;
                    }
                    prev.viewmodel_arms_part = vm_preview;
                }
            }
        }

        PreviewUpdateResult {
            preview_data: self.preview_data.clone().expect("set above"),
            full_geometry_rebuild: true,
            changed_part_names: changed_names,
            cache_hits: 0,
            recompiled_parts,
        }
    }

    fn rebuild_arm_influenced_part_indices(
        &mut self,
        parts: &[RetargetedMeshPart],
        proportion_skeleton: &[SmdBone],
    ) {
        self.arm_influenced_part_indices.clear();
        let mut arm_bone_ids: HashSet<i32> = HashSet::new();
        for (i, bone) in proportion_skeleton.iter().enumerate() {
            let lower = bone.name.to_ascii_lowercase();
            if lower.contains("_upperarm")
                || lower.contains("_forearm")
                || lower.contains("_ulna")
                || lower.contains("_hand")
                || lower.contains("_finger")
                || lower.contains("_clavicle")
            {
                arm_bone_ids.insert(i as i32);
            }
        }
        if arm_bone_ids.is_empty() {
            return;
        }

        for (p_idx, part) in parts.iter().enumerate() {
            for v in &part.vertices {
                if (v.weight0 > 0.05 && arm_bone_ids.contains(&v.bone0))
                    || (v.weight1 > 0.05 && arm_bone_ids.contains(&v.bone1))
                    || (v.weight2 > 0.05 && arm_bone_ids.contains(&v.bone2))
                {
                    self.arm_influenced_part_indices.insert(p_idx);
                    break;
                }
            }
        }
    }

    fn build_selected_first_person_arm_parts(
        &mut self,
        options: &ConvertOptions,
    ) -> Vec<RetargetedMeshPart> {
        let Some(ref preview_data) = self.preview_data else {
            return Vec::new();
        };
        let Some(ref retargeted_model) = preview_data.retargeted_model else {
            return Vec::new();
        };
        let Some(ref ctx) = self.context else {
            return Vec::new();
        };

        let count = self
            .base_scene
            .mesh_parts
            .len()
            .min(retargeted_model.mesh_parts.len());

        let mut included_indices: Vec<(usize, PartExportMode)> = Vec::new();
        for i in 0..count {
            let r_part = &retargeted_model.mesh_parts[i];
            if r_part.export_mode == PartExportMode::Hidden {
                continue;
            }
            let src_part = &self.base_scene.mesh_parts[i];
            let include_in_1p = options
                .first_person_arm_part_overrides
                .get(&src_part.name)
                .copied()
                .unwrap_or_else(|| {
                    self.recommended_1p_part_names
                        .contains(&src_part.name.to_ascii_lowercase())
                });
            if !include_in_1p {
                continue;
            }
            included_indices.push((i, r_part.export_mode));
        }

        if included_indices.is_empty() {
            return Vec::new();
        }

        let included_entries: Vec<(&AvatarMeshPart, bool)> = included_indices
            .iter()
            .map(|&(i, _)| {
                (
                    &self.base_scene.mesh_parts[i],
                    self.body_candidate_part_indices.contains(&i),
                )
            })
            .collect();

        let has_external_arm_cover =
            has_external_arm_covering_part_in_1p(&self.base_scene, &included_entries);

        let mut selected = Vec::with_capacity(included_indices.len());
        for (i, mode) in included_indices {
            let is_body = self.body_candidate_part_indices.contains(&i);
            if is_body {
                let src_part = &self.base_scene.mesh_parts[i];
                let resolved_src =
                    resolve_first_person_source_mesh(src_part, true, has_external_arm_cover);
                let is_intact = src_part
                    .intact_1p_mesh
                    .as_deref()
                    .is_some_and(|intact| std::ptr::eq(resolved_src, intact));
                let bg_group = options
                    .part_bodygroup_groups
                    .get(&src_part.name)
                    .map(String::as_str);
                let bg_opt = options
                    .part_bodygroup_options
                    .get(&src_part.name)
                    .copied()
                    .unwrap_or(1);

                if is_intact {
                    let entry = self
                        .cached_intact_1p_body_parts
                        .entry(i)
                        .or_insert_with(|| {
                            AvatarRetargetPipeline::retarget_part(
                                &self.base_scene,
                                resolved_src,
                                ctx,
                                mode,
                                bg_group,
                                bg_opt,
                            )
                        });
                    selected.push(entry.clone());
                } else {
                    let entry = self.cached_unculled_body_parts.entry(i).or_insert_with(|| {
                        AvatarRetargetPipeline::retarget_part(
                            &self.base_scene,
                            src_part,
                            ctx,
                            mode,
                            bg_group,
                            bg_opt,
                        )
                    });
                    selected.push(entry.clone());
                }
            } else {
                selected.push(retargeted_model.mesh_parts[i].clone());
            }
        }
        selected
    }

    fn next_geometry_version(&self) -> i32 {
        self.next_part_geometry_version
            .fetch_add(1, Ordering::Relaxed)
            + 1
    }

    /// Loads a compiled L4D2 survivor `.vpk` directly into a true-MDL [`AvatarPreviewData`].
    pub fn load_compiled_vpk_preview(
        vpk_path: impl AsRef<Path>,
        mdl_relative_path: Option<&str>,
        external_materials_vpk_path: Option<&Path>,
    ) -> Result<AvatarPreviewData, SourceEngineError> {
        CompiledCharacterVpkLoader::load_from_vpk(
            vpk_path.as_ref(),
            mdl_relative_path,
            external_materials_vpk_path,
        )
    }

    /// Loads a compiled L4D2 survivor directory directly into a true-MDL [`AvatarPreviewData`].
    pub fn load_compiled_directory_preview(
        root_dir: impl AsRef<Path>,
        mdl_relative_path: Option<&str>,
    ) -> Result<AvatarPreviewData, SourceEngineError> {
        CompiledCharacterVpkLoader::load_from_directory(root_dir.as_ref(), mdl_relative_path)
    }

    /// Evaluates a built-in L4D2 survivor preview pose on the active retargeted model,
    /// optionally stepping a [`SourceJiggleBoneSimulator`].
    pub fn evaluate_builtin_pose(
        &self,
        pose_kind: PreviewPoseKind,
        external_l4d2_models_root: Option<&Path>,
        enable_proportion_trick: bool,
        jiggle_simulator: Option<&mut SourceJiggleBoneSimulator>,
        delta_time_seconds: f32,
    ) -> Option<EvaluatedSkeletonPose> {
        let model = self.preview_data.as_ref()?.retargeted_model.as_ref()?;
        let anim_poses =
            BuiltinPoseLibrary::get_pose(pose_kind, external_l4d2_models_root).unwrap_or_default();
        let seq_name = format!("{pose_kind:?}");
        Some(SourcePoseEvaluator::evaluate_pose_with_jiggle(
            model,
            &anim_poses,
            &seq_name,
            enable_proportion_trick,
            jiggle_simulator.map(|s| s as &mut dyn crate::source_engine::JiggleBoneStepper),
            delta_time_seconds,
        ))
    }

    /// Samples an official L4D2 sequence from `library` and evaluates it on the active retargeted
    /// model, optionally stepping a [`SourceJiggleBoneSimulator`].
    #[allow(clippy::too_many_arguments)]
    pub fn evaluate_sequence_pose(
        &self,
        library: &SurvivorAnimationLibrary,
        sequence_name: &str,
        normalized_time: f32,
        move_yaw_deg: f32,
        body_pitch_deg: f32,
        body_yaw_deg: f32,
        enable_proportion_trick: bool,
        jiggle_simulator: Option<&mut SourceJiggleBoneSimulator>,
        delta_time_seconds: f32,
    ) -> Option<(EvaluatedSkeletonPose, SourceAnimationSampleInfo)> {
        let model = self.preview_data.as_ref()?.retargeted_model.as_ref()?;
        let (anim_poses, sample_info) = SourceAnimationCatalog::sample_sequence_pose_from_library(
            library,
            sequence_name,
            normalized_time,
            move_yaw_deg,
            body_pitch_deg,
            body_yaw_deg,
        )?;
        let pose = SourcePoseEvaluator::evaluate_pose_with_jiggle(
            model,
            &anim_poses,
            sequence_name,
            enable_proportion_trick,
            jiggle_simulator.map(|s| s as &mut dyn crate::source_engine::JiggleBoneStepper),
            delta_time_seconds,
        );
        Some((pose, sample_info))
    }

    /// Evaluates a facial expression preset on `part_index` of the active retargeted model.
    pub fn evaluate_facial_expression(
        &self,
        part_index: usize,
        preset: FacialExpressionPreset,
        weight: f32,
    ) -> Option<DeformedFacialMesh> {
        let model = self.preview_data.as_ref()?.retargeted_model.as_ref()?;
        let part = model.mesh_parts.get(part_index)?;
        Some(FacialFlexPreviewer::evaluate(part, preset, weight))
    }

    /// Evaluates 3P holstered equipment attachments on `posed_skeleton`.
    pub fn evaluate_holstered_attachments(
        &self,
        posed_skeleton: &EvaluatedSkeletonPose,
        l4d2_dir: Option<&Path>,
        slots: Option<&[HolsteredAttachmentSlot]>,
    ) -> Vec<EvaluatedAttachmentItem> {
        let Some(model) = self
            .preview_data
            .as_ref()
            .and_then(|p| p.retargeted_model.as_ref())
        else {
            return Vec::new();
        };
        AttachmentPreviewEvaluator::evaluate_holstered_attachments(
            model,
            posed_skeleton,
            l4d2_dir,
            slots,
        )
    }

    /// Evaluates the 1st-person `v_arms` + weapon viewmodel preview for the active retargeted model.
    pub fn evaluate_viewmodel_preview(
        &self,
        weapon_kind: ViewmodelWeaponKind,
        action_kind: ViewmodelActionKind,
        time_seconds: f32,
        l4d2_dir: Option<&Path>,
    ) -> Option<EvaluatedViewmodelPreview> {
        let model = self.preview_data.as_ref()?.retargeted_model.as_ref()?;
        if model.viewmodel_skeleton.is_empty() {
            return None;
        }
        ViewmodelPreviewEvaluator::evaluate(
            &model.viewmodel_skeleton,
            weapon_kind,
            action_kind,
            time_seconds,
            l4d2_dir,
        )
        .into_ready()
    }
}

fn sync_part_export_modes(
    options: &ConvertOptions,
    preview_data: &mut AvatarPreviewData,
    arm_influenced_part_indices: &HashSet<usize>,
) -> (bool, bool) {
    let mut arm_changed = false;
    let mut always_visible_changed = false;
    let Some(ref mut retargeted_model) = preview_data.retargeted_model else {
        return (false, false);
    };
    let count = preview_data.parts.len().min(retargeted_model.mesh_parts.len());
    for i in 0..count {
        let p_part = &mut preview_data.parts[i];
        let r_part = &mut retargeted_model.mesh_parts[i];
        let mode = resolve_part_mode(&p_part.name, r_part.default_active, options);
        if p_part.export_mode != mode || r_part.export_mode != mode {
            if p_part.export_mode == PartExportMode::AlwaysVisible
                || mode == PartExportMode::AlwaysVisible
            {
                always_visible_changed = true;
            }
            if arm_influenced_part_indices.contains(&i) {
                arm_changed = true;
            }
        }
        p_part.export_mode = mode;
        r_part.export_mode = mode;
    }
    (arm_changed, always_visible_changed)
}

fn resolve_part_mode(
    part_name: &str,
    default_active: bool,
    options: &ConvertOptions,
) -> PartExportMode {
    options
        .part_modes
        .get(part_name)
        .copied()
        .unwrap_or(if default_active {
            PartExportMode::AlwaysVisible
        } else {
            PartExportMode::Hidden
        })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::{
        AvatarBone, AvatarMeshPart, AvatarSubMesh, AvatarTexture, AvatarVertex, BoneWeight4,
        HumanoidBone, MaterialAlphaMode, MaterialCullMode,
    };
    use glam::{Mat4, Vec2, Vec4};

    fn make_minimal_humanoid_scene() -> AvatarScene {
        let mut scene = AvatarScene {
            name: "PreviewTestAvatar".to_owned(),
            ..Default::default()
        };
        let bone_specs: &[(&str, i32, Vec3, HumanoidBone)] = &[
            ("Hips", -1, Vec3::new(0.0, 0.90, 0.0), HumanoidBone::Hips),
            ("Spine", 0, Vec3::new(0.0, 1.05, 0.0), HumanoidBone::Spine),
            ("Chest", 1, Vec3::new(0.0, 1.25, 0.0), HumanoidBone::Chest),
            ("Neck", 2, Vec3::new(0.0, 1.42, 0.0), HumanoidBone::Neck),
            ("Head", 3, Vec3::new(0.0, 1.52, 0.0), HumanoidBone::Head),
            (
                "LeftUpperLeg",
                0,
                Vec3::new(0.10, 0.88, 0.0),
                HumanoidBone::LeftUpperLeg,
            ),
            (
                "LeftLowerLeg",
                5,
                Vec3::new(0.10, 0.45, 0.0),
                HumanoidBone::LeftLowerLeg,
            ),
            (
                "LeftFoot",
                6,
                Vec3::new(0.10, 0.06, 0.0),
                HumanoidBone::LeftFoot,
            ),
            (
                "RightUpperLeg",
                0,
                Vec3::new(-0.10, 0.88, 0.0),
                HumanoidBone::RightUpperLeg,
            ),
            (
                "RightLowerLeg",
                8,
                Vec3::new(-0.10, 0.45, 0.0),
                HumanoidBone::RightLowerLeg,
            ),
            (
                "RightFoot",
                9,
                Vec3::new(-0.10, 0.06, 0.0),
                HumanoidBone::RightFoot,
            ),
            (
                "LeftShoulder",
                2,
                Vec3::new(0.08, 1.38, 0.0),
                HumanoidBone::LeftShoulder,
            ),
            (
                "LeftUpperArm",
                11,
                Vec3::new(0.18, 1.36, 0.0),
                HumanoidBone::LeftUpperArm,
            ),
            (
                "LeftLowerArm",
                12,
                Vec3::new(0.42, 1.36, 0.0),
                HumanoidBone::LeftLowerArm,
            ),
            (
                "LeftHand",
                13,
                Vec3::new(0.64, 1.36, 0.0),
                HumanoidBone::LeftHand,
            ),
            (
                "RightShoulder",
                2,
                Vec3::new(-0.08, 1.38, 0.0),
                HumanoidBone::RightShoulder,
            ),
            (
                "RightUpperArm",
                15,
                Vec3::new(-0.18, 1.36, 0.0),
                HumanoidBone::RightUpperArm,
            ),
            (
                "RightLowerArm",
                16,
                Vec3::new(-0.42, 1.36, 0.0),
                HumanoidBone::RightLowerArm,
            ),
            (
                "RightHand",
                17,
                Vec3::new(-0.64, 1.36, 0.0),
                HumanoidBone::RightHand,
            ),
        ];

        for (idx, &(name, parent, pos, role)) in bone_specs.iter().enumerate() {
            scene.bones.push(AvatarBone {
                index: idx as i32,
                name: name.to_owned(),
                parent_index: parent,
                local_position: pos,
                world_matrix: Mat4::from_translation(pos),
                humanoid_role: role,
                ..Default::default()
            });
        }

        scene.materials.push(AvatarMaterial {
            index: 0,
            name: "BodyMat".to_owned(),
            base_color: Vec4::ONE,
            main_texture: Some(AvatarTexture {
                name: "body.png".to_owned(),
                encoded_bytes: vec![1, 2, 3, 4],
                ..Default::default()
            }),
            alpha_mode: MaterialAlphaMode::Opaque,
            cull_mode: MaterialCullMode::Back,
            has_explicit_unity_material: true,
            ..Default::default()
        });

        let make_tri = |name: &str, bone: i32, y: f32| AvatarMeshPart {
            name: name.to_owned(),
            default_active: true,
            vertices: vec![
                AvatarVertex {
                    position: Vec3::new(-0.1, y, 0.05),
                    normal: Vec3::Z,
                    uv: Vec2::ZERO,
                    weights: BoneWeight4 {
                        bone0: bone,
                        weight0: 1.0,
                        ..Default::default()
                    },
                },
                AvatarVertex {
                    position: Vec3::new(0.1, y, 0.05),
                    normal: Vec3::Z,
                    uv: Vec2::X,
                    weights: BoneWeight4 {
                        bone0: bone,
                        weight0: 1.0,
                        ..Default::default()
                    },
                },
                AvatarVertex {
                    position: Vec3::new(0.0, y + 0.15, 0.05),
                    normal: Vec3::Z,
                    uv: Vec2::Y,
                    weights: BoneWeight4 {
                        bone0: bone,
                        weight0: 1.0,
                        ..Default::default()
                    },
                },
            ],
            sub_meshes: vec![AvatarSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: 3,
            }],
            ..Default::default()
        };

        scene.mesh_parts.push(make_tri("Body", 2, 1.1));
        scene.mesh_parts.push(make_tri("Hat", 4, 1.55));
        scene
    }

    #[test]
    fn builds_preview_materials_and_uses_fast_path_on_part_toggle() {
        let scene = make_minimal_humanoid_scene();
        let mats = build_preview_materials(&scene.materials);
        assert_eq!(mats.len(), 1);
        assert_eq!(mats[0].name, "BodyMat");
        assert!(mats[0].has_explicit_unity_material);
        assert_eq!(mats[0].encoded_texture_bytes.as_deref(), Some(&[1, 2, 3, 4][..]));

        let mut session = AvatarPreviewSession::new(scene);
        let mut opts = ConvertOptions::default();

        let first = session.update_preview(&opts);
        assert!(first.full_geometry_rebuild);
        assert_eq!(first.recompiled_parts, 2);
        assert_eq!(first.preview_data.parts.len(), 2);

        // Toggling Hat visibility must hit the O(1) fast path without full rebuild.
        opts.part_modes
            .insert("Hat".to_owned(), PartExportMode::Hidden);
        let second = session.update_preview(&opts);
        assert!(!second.full_geometry_rebuild);
        assert_eq!(second.preview_data.parts[1].export_mode, PartExportMode::Hidden);

        // Changing target survivor invalidates the 14-field RetargetContextKey.
        opts.target_survivor = SurvivorId::Nick;
        let third = session.update_preview(&opts);
        assert!(third.full_geometry_rebuild);
        assert_eq!(third.preview_data.target_survivor, SurvivorId::Nick);
    }

    #[test]
    fn evaluates_builtin_pose_and_live_compile_cache_clear() {
        let scene = make_minimal_humanoid_scene();
        let mut session = AvatarPreviewSession::new(scene);
        let opts = ConvertOptions::default();
        let _ = session.update_preview(&opts);

        let pose = session
            .evaluate_builtin_pose(PreviewPoseKind::BindPose, None, true, None, 0.016)
            .expect("evaluates pose");
        assert!(!pose.bone_world_matrices.is_empty());

        session.live_compile_cache_mut().last_target_survivor = Some(SurvivorId::Zoey);
        session.live_compile_cache_mut().clear();
        assert!(session.live_compile_cache().last_target_survivor.is_none());
    }
}
