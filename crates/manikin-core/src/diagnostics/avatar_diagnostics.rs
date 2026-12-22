//! Pre-flight avatar diagnostics analyzer evaluating an avatar before entering Left 4 Dead 2:
//! 1. Skeleton & skinning health (128-bone budget, core humanoid bone coverage, triangle/chunk budget,
//!    zero-weight/NaN vertices, degenerate triangles, abnormal height/scale).
//! 2. Facial blendshape coverage (blink & viseme `.vta` readiness).
//! 3. First-person (1P) viewmodel arms health (enabled, non-empty, open-cuff boundary edges).
//! 4. Material & texture integrity (missing diffuse maps, black-alpha opaque textures, abnormal
//!    resolution, `$translucent` sorting notes, stale Unity Bridge cache).
//! 5. Physics `$jigglebone` health (rest-pose invariant, wide unprotected swing clipping risk).
//! 6. Local L4D2 `addons/` survivor slot & animation table conflict detection.
//!
//! All diagnostic messages are localized across all 4 UI languages via [`manikin_i18n`].

use std::collections::{HashMap, HashSet};
use std::path::Path;

use glam::Vec3;
use manikin_i18n::{tr, tr_fmt, ResolvedLanguage, TrKey};
use serde::{Deserialize, Serialize};

use crate::diagnostics::environment_doctor::{
    AddonConflictEntry, AddonConflictKind, EnvironmentDoctorReport, L4d2AddonConflictScanner,
};
use crate::embedded::{SurvivorCatalog, BRIDGE_VERSION};
use crate::exporters::{RetargetedMeshPart, RetargetedModel};
use crate::models::{
    AvatarScene, HumanoidBone, MaterialAlphaMode, PartExportMode, RetargetOptions, SurvivorId,
};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum AvatarDiagnosticSeverity {
    Pass,
    Warning,
    Error,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum DiagnosticCategory {
    SkeletonAndSkinning,
    FacialBlendshapes,
    FirstPersonView,
    MaterialsAndTextures,
    PhysicsJiggleBones,
    L4d2AddonConflicts,
    CacheAndPipeline,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum DiagnosticFocusAction {
    #[default]
    None,
    Focus3P,
    Focus1PRifle,
    Focus1PPistol,
    Focus1PMelee,
    FocusFace,
    OpenAddonsFolder,
    RebakeUnityProject,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AvatarDiagnosticItem {
    pub code: String,
    pub category: DiagnosticCategory,
    pub severity: AvatarDiagnosticSeverity,
    pub title: String,
    pub explanation: String,
    pub cause: String,
    pub fix_suggestion: String,
    pub focus_action: DiagnosticFocusAction,
    pub focus_action_label: Option<String>,
    pub related_target: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PreFlightDiagnosticsReport {
    pub language_tag: String,
    pub target_survivor: SurvivorId,
    pub items: Vec<AvatarDiagnosticItem>,
    pub addon_conflicts: Vec<AddonConflictEntry>,
    pub headline: String,
    pub total_triangles: usize,
    pub active_triangles: usize,
    pub estimated_smd_chunks: usize,
    pub total_bones: usize,
    pub mapped_humanoid_bones: usize,
    pub phys_bone_chain_count: usize,
    pub missing_texture_count: usize,
}

impl PreFlightDiagnosticsReport {
    pub fn error_count(&self) -> usize {
        self.items
            .iter()
            .filter(|i| i.severity == AvatarDiagnosticSeverity::Error)
            .count()
    }

    pub fn warning_count(&self) -> usize {
        self.items
            .iter()
            .filter(|i| i.severity == AvatarDiagnosticSeverity::Warning)
            .count()
    }

    pub fn pass_count(&self) -> usize {
        self.items
            .iter()
            .filter(|i| i.severity == AvatarDiagnosticSeverity::Pass)
            .count()
    }

    pub fn overall_severity(&self) -> AvatarDiagnosticSeverity {
        if self.error_count() > 0 {
            AvatarDiagnosticSeverity::Error
        } else if self.warning_count() > 0 {
            AvatarDiagnosticSeverity::Warning
        } else {
            AvatarDiagnosticSeverity::Pass
        }
    }

    pub fn build_plain_text_summary(
        &self,
        avatar_name: Option<&str>,
        env_report: Option<&EnvironmentDoctorReport>,
        recent_logs: Option<&[String]>,
    ) -> String {
        let mut out = String::with_capacity(2048);
        out.push_str("=== Manikin Pre-Flight Diagnostics Summary ===\n");
        if let Some(name) = avatar_name {
            if !name.trim().is_empty() {
                out.push_str(&format!("Avatar: {name}\n"));
            }
        }
        out.push_str(&format!(
            "TargetSurvivor: {}\n",
            SurvivorCatalog::get(self.target_survivor).display_name
        ));
        out.push_str(&format!(
            "Summary: {} (Errors={}, Warnings={}, Pass={})\n\n",
            self.headline,
            self.error_count(),
            self.warning_count(),
            self.pass_count()
        ));

        for item in &self.items {
            let sev = match item.severity {
                AvatarDiagnosticSeverity::Error => "ERROR",
                AvatarDiagnosticSeverity::Warning => "WARN",
                AvatarDiagnosticSeverity::Pass => "PASS",
            };
            out.push_str(&format!(
                "[{sev}] ({:?}/{}) {}\n",
                item.category, item.code, item.title
            ));
            out.push_str(&format!("  Detail: {}\n", item.explanation));
            out.push_str(&format!("  Cause: {}\n", item.cause));
            out.push_str(&format!("  Suggestion: {}\n", item.fix_suggestion));
            if let Some(ref target) = item.related_target {
                if !target.trim().is_empty() {
                    out.push_str(&format!("  Target: {target}\n"));
                }
            }
        }

        if let Some(env) = env_report {
            out.push('\n');
            out.push_str(&env.to_plain_text_summary());
        }

        if let Some(logs) = recent_logs {
            let start = logs.len().saturating_sub(120);
            if start < logs.len() {
                out.push_str("\n=== Recent Pipeline / Compiler Logs ===\n");
                for line in &logs[start..] {
                    out.push_str(line);
                    out.push('\n');
                }
            }
        }

        out
    }
}

/// Full pre-flight analyzer for Manikin avatars.
pub struct AvatarDiagnosticsAnalyzer;

impl AvatarDiagnosticsAnalyzer {
    pub const L4D2_HARD_BONE_LIMIT: usize = 128;
    pub const L4D2_SAFE_BONE_THRESHOLD: usize = 120;
    pub const RECOMMENDED_TRIANGLE_BUDGET: usize = 60_000;
    pub const SMD_CHUNK_TRIANGLE_LIMIT: usize = 4_500;
    pub const MIN_NORMAL_HEIGHT_METERS: f32 = 0.50;
    pub const MAX_NORMAL_HEIGHT_METERS: f32 = 2.60;

    /// Core humanoid bones required for reliable L4D2 survivor retargeting.
    pub const CORE_HUMANOID_BONES: [HumanoidBone; 15] = [
        HumanoidBone::Hips,
        HumanoidBone::Spine,
        HumanoidBone::Head,
        HumanoidBone::LeftUpperArm,
        HumanoidBone::LeftLowerArm,
        HumanoidBone::LeftHand,
        HumanoidBone::RightUpperArm,
        HumanoidBone::RightLowerArm,
        HumanoidBone::RightHand,
        HumanoidBone::LeftUpperLeg,
        HumanoidBone::LeftLowerLeg,
        HumanoidBone::LeftFoot,
        HumanoidBone::RightUpperLeg,
        HumanoidBone::RightLowerLeg,
        HumanoidBone::RightFoot,
    ];

    /// Runs full pre-flight diagnostics on an `AvatarScene` and optional `RetargetedModel`.
    pub fn analyze(
        lang: ResolvedLanguage,
        scene: &AvatarScene,
        retarget_result: Option<&RetargetedModel>,
        options: &RetargetOptions,
        l4d2_addons_dir: Option<&Path>,
        ignore_vpk_path: Option<&Path>,
    ) -> PreFlightDiagnosticsReport {
        let total_triangles = scene.total_triangles();
        let active_triangles = compute_active_scene_triangles(scene, options);
        let estimated_smd_chunks = active_triangles.div_ceil(Self::SMD_CHUNK_TRIANGLE_LIMIT);
        let mapped_humanoid_bones = scene
            .bones
            .iter()
            .filter(|b| b.humanoid_role != HumanoidBone::None)
            .count();

        let mut report = PreFlightDiagnosticsReport {
            language_tag: lang.tag().to_owned(),
            target_survivor: options.target_survivor,
            items: Vec::new(),
            addon_conflicts: Vec::new(),
            headline: String::new(),
            total_triangles,
            active_triangles,
            estimated_smd_chunks,
            total_bones: retarget_result
                .map(|r| r.proportion_skeleton.len())
                .unwrap_or(scene.bones.len()),
            mapped_humanoid_bones,
            phys_bone_chain_count: scene.phys_bones.len().max(scene.spring_chains.len()),
            missing_texture_count: 0,
        };

        check_core_humanoid_bones(lang, scene, &mut report);
        check_triangle_budget(lang, active_triangles, estimated_smd_chunks, &mut report);
        check_proportions_and_scale(lang, scene, options, &mut report);
        check_facial_blendshapes(lang, scene, options, &mut report);

        if let Some(retarget) = retarget_result {
            check_skeleton_and_skinning(lang, retarget, &mut report);
            check_first_person_view(lang, retarget, options, &mut report);
            check_physics_jiggle_bones(lang, scene, retarget, &mut report);
        } else {
            check_scene_skinning_weights(lang, scene, options, &mut report);
        }

        check_materials_and_textures(lang, scene, options, &mut report);
        check_l4d2_addon_conflicts(
            lang,
            options.target_survivor,
            l4d2_addons_dir,
            ignore_vpk_path,
            &mut report,
        );

        let errors = report.error_count();
        let warnings = report.warning_count();
        let passes = report.pass_count();
        report.headline = if errors > 0 {
            let e = errors.to_string();
            let w = warnings.to_string();
            tr_fmt(
                lang,
                TrKey::DiagHeadlineError,
                &[("errors", &e), ("warnings", &w)],
            )
        } else if warnings > 0 {
            let w = warnings.to_string();
            tr_fmt(lang, TrKey::DiagHeadlineWarning, &[("warnings", &w)])
        } else {
            let p = passes.to_string();
            tr_fmt(lang, TrKey::DiagHeadlinePass, &[("passes", &p)])
        };

        report
    }
}

fn resolve_part_mode(part_name: &str, default_active: bool, options: &RetargetOptions) -> PartExportMode {
    options.part_modes.get(part_name).copied().unwrap_or(if default_active {
        PartExportMode::AlwaysVisible
    } else {
        PartExportMode::Hidden
    })
}

fn compute_active_scene_triangles(scene: &AvatarScene, options: &RetargetOptions) -> usize {
    scene
        .mesh_parts
        .iter()
        .filter(|p| resolve_part_mode(&p.name, p.default_active, options) != PartExportMode::Hidden)
        .map(|p| p.triangle_count())
        .sum()
}

fn check_core_humanoid_bones(
    lang: ResolvedLanguage,
    scene: &AvatarScene,
    report: &mut PreFlightDiagnosticsReport,
) {
    let present: HashSet<HumanoidBone> = scene
        .bones
        .iter()
        .map(|b| b.humanoid_role)
        .filter(|&r| r != HumanoidBone::None)
        .collect();

    let missing: Vec<String> = AvatarDiagnosticsAnalyzer::CORE_HUMANOID_BONES
        .iter()
        .filter(|role| !present.contains(role))
        .map(|role| format!("{role:?}"))
        .collect();

    if !missing.is_empty() {
        let count_s = missing.len().to_string();
        let bones_s = missing.iter().take(6).cloned().collect::<Vec<_>>().join(", ");
        report.items.push(AvatarDiagnosticItem {
            code: "MISSING_CORE_HUMANOID_BONES".to_owned(),
            category: DiagnosticCategory::SkeletonAndSkinning,
            severity: AvatarDiagnosticSeverity::Error,
            title: tr_fmt(
                lang,
                TrKey::DiagMissingHumanoidBonesTitle,
                &[("count", &count_s)],
            ),
            explanation: tr_fmt(
                lang,
                TrKey::DiagMissingHumanoidBonesError,
                &[("bones", &bones_s)],
            ),
            cause: tr(lang, TrKey::DiagMissingHumanoidBonesCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagMissingHumanoidBonesFix).to_owned(),
            focus_action: DiagnosticFocusAction::Focus3P,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocus3p).to_owned()),
            related_target: missing.first().cloned(),
        });
    }
}

fn check_triangle_budget(
    lang: ResolvedLanguage,
    active_triangles: usize,
    estimated_chunks: usize,
    report: &mut PreFlightDiagnosticsReport,
) {
    if active_triangles > AvatarDiagnosticsAnalyzer::RECOMMENDED_TRIANGLE_BUDGET {
        let count_s = active_triangles.to_string();
        let chunks_s = estimated_chunks.to_string();
        let limit_s = AvatarDiagnosticsAnalyzer::RECOMMENDED_TRIANGLE_BUDGET.to_string();
        let msg = tr_fmt(
            lang,
            TrKey::DiagTriangleCountWarning,
            &[
                ("count", &count_s),
                ("chunks", &chunks_s),
                ("limit", &limit_s),
            ],
        );
        report.items.push(AvatarDiagnosticItem {
            code: "TRIANGLE_BUDGET_HIGH".to_owned(),
            category: DiagnosticCategory::SkeletonAndSkinning,
            severity: AvatarDiagnosticSeverity::Warning,
            title: msg.clone(),
            explanation: msg,
            cause: tr(lang, TrKey::DiagTriangleCountCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagTriangleCountFix).to_owned(),
            focus_action: DiagnosticFocusAction::Focus3P,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocus3p).to_owned()),
            related_target: None,
        });
    }
}

fn check_proportions_and_scale(
    lang: ResolvedLanguage,
    scene: &AvatarScene,
    options: &RetargetOptions,
    report: &mut PreFlightDiagnosticsReport,
) {
    let mut min_y = f32::INFINITY;
    let mut max_y = f32::NEG_INFINITY;

    for part in &scene.mesh_parts {
        if resolve_part_mode(&part.name, part.default_active, options) == PartExportMode::Hidden {
            continue;
        }
        for v in &part.vertices {
            if v.position.y.is_finite() {
                min_y = min_y.min(v.position.y);
                max_y = max_y.max(v.position.y);
            }
        }
    }

    if !min_y.is_finite() || !max_y.is_finite() || max_y <= min_y {
        return;
    }

    let height_m = max_y - min_y;
    if height_m < AvatarDiagnosticsAnalyzer::MIN_NORMAL_HEIGHT_METERS
        || height_m > AvatarDiagnosticsAnalyzer::MAX_NORMAL_HEIGHT_METERS
    {
        let h_str = format!("{height_m:.2}");
        report.items.push(AvatarDiagnosticItem {
            code: "ABNORMAL_AVATAR_SCALE".to_owned(),
            category: DiagnosticCategory::SkeletonAndSkinning,
            severity: AvatarDiagnosticSeverity::Warning,
            title: tr_fmt(lang, TrKey::DiagScaleAbnormalTitle, &[("height", &h_str)]),
            explanation: tr_fmt(lang, TrKey::DiagScaleAbnormalDesc, &[("height", &h_str)]),
            cause: tr(lang, TrKey::DiagScaleAbnormalCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagScaleAbnormalFix).to_owned(),
            focus_action: DiagnosticFocusAction::Focus3P,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocus3p).to_owned()),
            related_target: None,
        });
    }
}

fn check_facial_blendshapes(
    lang: ResolvedLanguage,
    scene: &AvatarScene,
    options: &RetargetOptions,
    report: &mut PreFlightDiagnosticsReport,
) {
    let mut visible_shape_count = 0usize;
    for part in &scene.mesh_parts {
        if resolve_part_mode(&part.name, part.default_active, options) == PartExportMode::Hidden {
            continue;
        }
        visible_shape_count += part.blend_shapes.len();
    }

    let mapped_count = scene
        .facial_mapping
        .as_ref()
        .map(|fm| {
            fm.viseme_blend_shapes.len()
                + usize::from(fm.blink_blend_shape.is_some())
                + usize::from(fm.look_up_blend_shape.is_some())
                + usize::from(fm.look_down_blend_shape.is_some())
        })
        .unwrap_or(0);

    let effective_count = visible_shape_count.max(mapped_count);
    if effective_count > 0 {
        let count_s = effective_count.to_string();
        report.items.push(AvatarDiagnosticItem {
            code: "FACIAL_BLENDSHAPES_OK".to_owned(),
            category: DiagnosticCategory::FacialBlendshapes,
            severity: AvatarDiagnosticSeverity::Pass,
            title: tr_fmt(lang, TrKey::DiagFacialOkTitle, &[("count", &count_s)]),
            explanation: tr(lang, TrKey::DiagFacialOkDesc).to_owned(),
            cause: tr(lang, TrKey::DiagFacialOkCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagNoActionNeeded).to_owned(),
            focus_action: DiagnosticFocusAction::FocusFace,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocusFace).to_owned()),
            related_target: None,
        });
    } else {
        report.items.push(AvatarDiagnosticItem {
            code: "FACIAL_BLENDSHAPES_MISSING".to_owned(),
            category: DiagnosticCategory::FacialBlendshapes,
            severity: AvatarDiagnosticSeverity::Warning,
            title: tr(lang, TrKey::DiagFacialMissingTitle).to_owned(),
            explanation: tr(lang, TrKey::DiagFacialMissingDesc).to_owned(),
            cause: tr(lang, TrKey::DiagFacialMissingCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagFacialMissingFix).to_owned(),
            focus_action: DiagnosticFocusAction::FocusFace,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocusFace).to_owned()),
            related_target: None,
        });
    }
}

fn check_skeleton_and_skinning(
    lang: ResolvedLanguage,
    result: &RetargetedModel,
    report: &mut PreFlightDiagnosticsReport,
) {
    let bone_count = result.proportion_skeleton.len();
    let count_s = bone_count.to_string();
    let limit_s = AvatarDiagnosticsAnalyzer::L4D2_HARD_BONE_LIMIT.to_string();

    if bone_count > AvatarDiagnosticsAnalyzer::L4D2_HARD_BONE_LIMIT {
        report.items.push(AvatarDiagnosticItem {
            code: "BONE_LIMIT_EXCEEDED".to_owned(),
            category: DiagnosticCategory::SkeletonAndSkinning,
            severity: AvatarDiagnosticSeverity::Error,
            title: tr_fmt(
                lang,
                TrKey::DiagBoneLimitExceededTitle,
                &[("count", &count_s), ("limit", &limit_s)],
            ),
            explanation: tr_fmt(
                lang,
                TrKey::DiagBoneLimitExceededDesc,
                &[("count", &count_s), ("limit", &limit_s)],
            ),
            cause: tr(lang, TrKey::DiagBoneLimitExceededCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagBoneLimitExceededFix).to_owned(),
            focus_action: DiagnosticFocusAction::Focus3P,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocus3p).to_owned()),
            related_target: None,
        });
    } else if bone_count > AvatarDiagnosticsAnalyzer::L4D2_SAFE_BONE_THRESHOLD {
        report.items.push(AvatarDiagnosticItem {
            code: "BONE_LIMIT_NEAR".to_owned(),
            category: DiagnosticCategory::SkeletonAndSkinning,
            severity: AvatarDiagnosticSeverity::Warning,
            title: tr_fmt(
                lang,
                TrKey::DiagBoneLimitNearTitle,
                &[("count", &count_s), ("limit", &limit_s)],
            ),
            explanation: tr_fmt(
                lang,
                TrKey::DiagBoneLimitNearDesc,
                &[("count", &count_s), ("limit", &limit_s)],
            ),
            cause: tr(lang, TrKey::DiagBoneLimitNearCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagBoneLimitNearFix).to_owned(),
            focus_action: DiagnosticFocusAction::Focus3P,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocus3p).to_owned()),
            related_target: None,
        });
    } else {
        report.items.push(AvatarDiagnosticItem {
            code: "BONE_LIMIT_OK".to_owned(),
            category: DiagnosticCategory::SkeletonAndSkinning,
            severity: AvatarDiagnosticSeverity::Pass,
            title: tr_fmt(
                lang,
                TrKey::DiagBoneLimitOkTitle,
                &[("count", &count_s), ("limit", &limit_s)],
            ),
            explanation: tr_fmt(
                lang,
                TrKey::DiagBoneLimitOkDesc,
                &[("count", &count_s), ("limit", &limit_s)],
            ),
            cause: tr(lang, TrKey::DiagBoneLimitOkCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagBoneLimitOkFix).to_owned(),
            focus_action: DiagnosticFocusAction::Focus3P,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocus3p).to_owned()),
            related_target: None,
        });
    }

    let mut total_verts = 0usize;
    let mut zero_weight_verts = 0usize;
    let mut degenerate_tris = 0usize;
    let mut total_tris = 0usize;
    let mut worst_part: Option<String> = None;
    let mut worst_zero_in_part = 0usize;

    for part in &result.mesh_parts {
        if part.export_mode == PartExportMode::Hidden {
            continue;
        }
        let mut part_zero = 0usize;
        for v in &part.vertices {
            total_verts += 1;
            let w_sum = v.weight0 + v.weight1 + v.weight2;
            if w_sum <= 1e-4 || !v.position.is_finite() {
                zero_weight_verts += 1;
                part_zero += 1;
            }
        }
        if part_zero > worst_zero_in_part {
            worst_zero_in_part = part_zero;
            worst_part = Some(part.name.clone());
        }

        let mut i = 0;
        while i + 2 < part.vertices.len() {
            total_tris += 1;
            let a = part.vertices[i].position;
            let b = part.vertices[i + 1].position;
            let c = part.vertices[i + 2].position;
            if (b - a).cross(c - a).length_squared() <= 1e-10 {
                degenerate_tris += 1;
            }
            i += 3;
        }
    }

    emit_skinning_health_item(
        lang,
        total_verts,
        zero_weight_verts,
        total_tris,
        degenerate_tris,
        worst_part,
        report,
    );
}

fn check_scene_skinning_weights(
    lang: ResolvedLanguage,
    scene: &AvatarScene,
    options: &RetargetOptions,
    report: &mut PreFlightDiagnosticsReport,
) {
    let mut total_verts = 0usize;
    let mut zero_weight_verts = 0usize;
    let mut degenerate_tris = 0usize;
    let mut total_tris = 0usize;
    let mut worst_part: Option<String> = None;
    let mut worst_zero_in_part = 0usize;

    for part in &scene.mesh_parts {
        if resolve_part_mode(&part.name, part.default_active, options) == PartExportMode::Hidden {
            continue;
        }
        let mut part_zero = 0usize;
        for v in &part.vertices {
            total_verts += 1;
            let w_sum = v.weights.weight0 + v.weights.weight1 + v.weights.weight2 + v.weights.weight3;
            if w_sum <= 1e-4 || !v.position.is_finite() {
                zero_weight_verts += 1;
                part_zero += 1;
            }
        }
        if part_zero > worst_zero_in_part {
            worst_zero_in_part = part_zero;
            worst_part = Some(part.name.clone());
        }

        let mut i = 0;
        while i + 2 < part.vertices.len() {
            total_tris += 1;
            let a = part.vertices[i].position;
            let b = part.vertices[i + 1].position;
            let c = part.vertices[i + 2].position;
            if (b - a).cross(c - a).length_squared() <= 1e-10 {
                degenerate_tris += 1;
            }
            i += 3;
        }
    }

    emit_skinning_health_item(
        lang,
        total_verts,
        zero_weight_verts,
        total_tris,
        degenerate_tris,
        worst_part,
        report,
    );
}

fn emit_skinning_health_item(
    lang: ResolvedLanguage,
    total_verts: usize,
    zero_weight_verts: usize,
    total_tris: usize,
    degenerate_tris: usize,
    worst_part: Option<String>,
    report: &mut PreFlightDiagnosticsReport,
) {
    if zero_weight_verts > 0 {
        let ratio = if total_verts > 0 {
            zero_weight_verts as f32 / total_verts as f32
        } else {
            0.0
        };
        let count_s = zero_weight_verts.to_string();
        let part_label = worst_part.as_deref().unwrap_or("Unknown");
        report.items.push(AvatarDiagnosticItem {
            code: "ZERO_WEIGHT_VERTICES".to_owned(),
            category: DiagnosticCategory::SkeletonAndSkinning,
            severity: if ratio >= 0.05 {
                AvatarDiagnosticSeverity::Error
            } else {
                AvatarDiagnosticSeverity::Warning
            },
            title: tr_fmt(lang, TrKey::DiagZeroWeightVertsTitle, &[("count", &count_s)]),
            explanation: tr_fmt(
                lang,
                TrKey::DiagZeroWeightVertsDesc,
                &[("part", part_label), ("count", &count_s)],
            ),
            cause: tr(lang, TrKey::DiagZeroWeightVertsCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagZeroWeightVertsFix).to_owned(),
            focus_action: DiagnosticFocusAction::Focus3P,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocus3p).to_owned()),
            related_target: worst_part,
        });
    } else if total_tris > 0 && degenerate_tris > 32usize.max(total_tris / 10) {
        let degen_s = degenerate_tris.to_string();
        let total_s = total_tris.to_string();
        report.items.push(AvatarDiagnosticItem {
            code: "DEGENERATE_TRIANGLES".to_owned(),
            category: DiagnosticCategory::SkeletonAndSkinning,
            severity: AvatarDiagnosticSeverity::Warning,
            title: tr_fmt(
                lang,
                TrKey::DiagDegenerateTrisTitle,
                &[("degen", &degen_s), ("total", &total_s)],
            ),
            explanation: tr(lang, TrKey::DiagDegenerateTrisDesc).to_owned(),
            cause: tr(lang, TrKey::DiagDegenerateTrisCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagDegenerateTrisFix).to_owned(),
            focus_action: DiagnosticFocusAction::Focus3P,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocus3p).to_owned()),
            related_target: None,
        });
    } else {
        let tris_s = total_tris.to_string();
        report.items.push(AvatarDiagnosticItem {
            code: "SKINNING_HEALTH_OK".to_owned(),
            category: DiagnosticCategory::SkeletonAndSkinning,
            severity: AvatarDiagnosticSeverity::Pass,
            title: tr_fmt(lang, TrKey::DiagSkinningOkTitle, &[("tris", &tris_s)]),
            explanation: tr(lang, TrKey::DiagSkinningOkDesc).to_owned(),
            cause: tr(lang, TrKey::DiagSkinningOkCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagSkinningOkFix).to_owned(),
            focus_action: DiagnosticFocusAction::None,
            focus_action_label: None,
            related_target: None,
        });
    }
}

fn check_first_person_view(
    lang: ResolvedLanguage,
    result: &RetargetedModel,
    options: &RetargetOptions,
    report: &mut PreFlightDiagnosticsReport,
) {
    if !options.generate_first_person_arms {
        report.items.push(AvatarDiagnosticItem {
            code: "FP_DISABLED".to_owned(),
            category: DiagnosticCategory::FirstPersonView,
            severity: AvatarDiagnosticSeverity::Warning,
            title: tr(lang, TrKey::DiagFpDisabledTitle).to_owned(),
            explanation: tr(lang, TrKey::DiagFpDisabledDesc).to_owned(),
            cause: tr(lang, TrKey::DiagFpDisabledCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagFpDisabledFix).to_owned(),
            focus_action: DiagnosticFocusAction::Focus1PRifle,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocus1pRifle).to_owned()),
            related_target: None,
        });
        return;
    }

    let Some(arms_mesh) = result.viewmodel_arms_mesh.as_ref() else {
        push_fp_empty(lang, report);
        return;
    };
    if arms_mesh.vertices.is_empty() || result.viewmodel_skeleton.is_empty() {
        push_fp_empty(lang, report);
        return;
    }

    let (open_edges, open_part) = count_large_proximal_boundary_edges(arms_mesh);
    if open_edges >= 18 {
        let edges_s = open_edges.to_string();
        report.items.push(AvatarDiagnosticItem {
            code: "FP_OPEN_CUFF".to_owned(),
            category: DiagnosticCategory::FirstPersonView,
            severity: AvatarDiagnosticSeverity::Warning,
            title: tr_fmt(lang, TrKey::DiagFpOpenCuffTitle, &[("edges", &edges_s)]),
            explanation: tr_fmt(lang, TrKey::DiagFpOpenCuffDesc, &[("edges", &edges_s)]),
            cause: tr(lang, TrKey::DiagFpOpenCuffCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagFpOpenCuffFix).to_owned(),
            focus_action: DiagnosticFocusAction::Focus1PRifle,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocus1pRifle).to_owned()),
            related_target: open_part,
        });
    } else {
        report.items.push(AvatarDiagnosticItem {
            code: "FP_VIEW_CLEAR".to_owned(),
            category: DiagnosticCategory::FirstPersonView,
            severity: AvatarDiagnosticSeverity::Pass,
            title: tr(lang, TrKey::DiagFpViewClearTitle).to_owned(),
            explanation: tr(lang, TrKey::DiagFpViewClearDesc).to_owned(),
            cause: tr(lang, TrKey::DiagFpViewClearCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagNoActionNeeded).to_owned(),
            focus_action: DiagnosticFocusAction::Focus1PRifle,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocus1pRifle).to_owned()),
            related_target: None,
        });
    }
}

fn push_fp_empty(lang: ResolvedLanguage, report: &mut PreFlightDiagnosticsReport) {
    report.items.push(AvatarDiagnosticItem {
        code: "FP_EMPTY".to_owned(),
        category: DiagnosticCategory::FirstPersonView,
        severity: AvatarDiagnosticSeverity::Warning,
        title: tr(lang, TrKey::DiagFpEmptyTitle).to_owned(),
        explanation: tr(lang, TrKey::DiagFpEmptyDesc).to_owned(),
        cause: tr(lang, TrKey::DiagFpEmptyCause).to_owned(),
        fix_suggestion: tr(lang, TrKey::DiagFpEmptyFix).to_owned(),
        focus_action: DiagnosticFocusAction::Focus1PRifle,
        focus_action_label: Some(tr(lang, TrKey::DiagActionFocus1pRifle).to_owned()),
        related_target: None,
    });
}

fn count_large_proximal_boundary_edges(part: &RetargetedMeshPart) -> (usize, Option<String>) {
    if part.vertices.len() < 9 {
        return (0, None);
    }

    let mut edge_counts: HashMap<(i64, i64), usize> = HashMap::with_capacity(part.vertices.len());
    let quantize = |p: Vec3| -> i64 {
        let x = (p.x * 20.0).round() as i64 + 100_000;
        let y = (p.y * 20.0).round() as i64 + 100_000;
        let z = (p.z * 20.0).round() as i64 + 100_000;
        (x << 40) ^ (y << 20) ^ z
    };

    let mut add_edge = |a: i64, b: i64| {
        if a == b {
            return;
        }
        let key = if a < b { (a, b) } else { (b, a) };
        *edge_counts.entry(key).or_insert(0) += 1;
    };

    let mut i = 0;
    while i + 2 < part.vertices.len() {
        let k0 = quantize(part.vertices[i].position);
        let k1 = quantize(part.vertices[i + 1].position);
        let k2 = quantize(part.vertices[i + 2].position);
        add_edge(k0, k1);
        add_edge(k1, k2);
        add_edge(k2, k0);
        i += 3;
    }

    let boundary = edge_counts.values().filter(|&&c| c == 1).count();
    (boundary, Some(part.name.clone()))
}

fn check_materials_and_textures(
    lang: ResolvedLanguage,
    scene: &AvatarScene,
    options: &RetargetOptions,
    report: &mut PreFlightDiagnosticsReport,
) {
    let mut used_mat_indices = HashSet::new();
    for part in &scene.mesh_parts {
        if resolve_part_mode(&part.name, part.default_active, options) == PartExportMode::Hidden {
            continue;
        }
        for sm in &part.sub_meshes {
            if sm.material_index >= 0 {
                used_mat_indices.insert(sm.material_index as usize);
            }
        }
    }

    let mut missing_tex_mats = Vec::new();
    let mut opaque_black_alpha_mats = Vec::new();
    let mut oversized_tex_mats = Vec::new();
    let mut translucent_mats = Vec::new();

    for &idx in &used_mat_indices {
        let Some(mat) = scene.materials.get(idx) else {
            continue;
        };

        if mat.alpha_mode == MaterialAlphaMode::Translucent {
            translucent_mats.push(mat.name.clone());
        }

        let Some(tex) = mat.main_texture.as_ref() else {
            if mat.has_explicit_unity_material
                && mat.alpha_mode == MaterialAlphaMode::Opaque
                && mat.base_color.w >= 0.95
            {
                missing_tex_mats.push(mat.name.clone());
            }
            continue;
        };

        if tex.encoded_bytes.is_empty() {
            if mat.has_explicit_unity_material
                && mat.alpha_mode == MaterialAlphaMode::Opaque
                && mat.base_color.w >= 0.95
            {
                missing_tex_mats.push(mat.name.clone());
            }
            continue;
        }

        let Ok(decoded) = image::load_from_memory(&tex.encoded_bytes) else {
            missing_tex_mats.push(mat.name.clone());
            continue;
        };

        let w = decoded.width();
        let h = decoded.height();
        if w > 4096 || h > 4096 || w < 4 || h < 4 {
            oversized_tex_mats.push(format!("{} ({w}x{h})", mat.name));
        }

        if mat.alpha_mode == MaterialAlphaMode::Opaque && !mat.force_alpha_test {
            let rgba = decoded.to_rgba8();
            let raw = rgba.as_raw();
            let pixel_count = raw.len() / 4;
            let stride = (pixel_count / 4096).max(1);
            let mut sampled = 0usize;
            let mut black_alpha = 0usize;
            let mut p = 0;
            while p < pixel_count {
                sampled += 1;
                let off = p * 4;
                let (r, g, b, a) = (raw[off], raw[off + 1], raw[off + 2], raw[off + 3]);
                if a < 128 && r < 12 && g < 12 && b < 12 {
                    black_alpha += 1;
                }
                p += stride;
            }
            if sampled > 0 && (black_alpha as f32 / sampled as f32) >= 0.02 {
                opaque_black_alpha_mats.push(mat.name.clone());
            }
        }
    }

    report.missing_texture_count = missing_tex_mats.len();

    if !missing_tex_mats.is_empty() {
        let count_s = missing_tex_mats.len().to_string();
        let names = join_preview(&missing_tex_mats);
        report.items.push(AvatarDiagnosticItem {
            code: "MAT_MISSING_TEXTURE".to_owned(),
            category: DiagnosticCategory::MaterialsAndTextures,
            severity: AvatarDiagnosticSeverity::Warning,
            title: tr_fmt(lang, TrKey::DiagMatMissingTexTitle, &[("count", &count_s)]),
            explanation: tr_fmt(
                lang,
                TrKey::DiagMissingTexturesWarning,
                &[("count", &count_s), ("names", &names)],
            ),
            cause: tr(lang, TrKey::DiagMatMissingTexCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagMatMissingTexFix).to_owned(),
            focus_action: DiagnosticFocusAction::FocusFace,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocusFace).to_owned()),
            related_target: missing_tex_mats.first().cloned(),
        });
    }

    if !opaque_black_alpha_mats.is_empty() {
        let count_s = opaque_black_alpha_mats.len().to_string();
        let names = join_preview(&opaque_black_alpha_mats);
        report.items.push(AvatarDiagnosticItem {
            code: "MAT_BLACK_ALPHA_OPAQUE".to_owned(),
            category: DiagnosticCategory::MaterialsAndTextures,
            severity: AvatarDiagnosticSeverity::Warning,
            title: tr_fmt(lang, TrKey::DiagMatBlackAlphaTitle, &[("count", &count_s)]),
            explanation: tr_fmt(lang, TrKey::DiagMatBlackAlphaDesc, &[("names", &names)]),
            cause: tr(lang, TrKey::DiagMatBlackAlphaCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagMatBlackAlphaFix).to_owned(),
            focus_action: DiagnosticFocusAction::FocusFace,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocusFace).to_owned()),
            related_target: opaque_black_alpha_mats.first().cloned(),
        });
    }

    if !oversized_tex_mats.is_empty() {
        let count_s = oversized_tex_mats.len().to_string();
        let names = join_preview(&oversized_tex_mats);
        report.items.push(AvatarDiagnosticItem {
            code: "MAT_ABNORMAL_RESOLUTION".to_owned(),
            category: DiagnosticCategory::MaterialsAndTextures,
            severity: AvatarDiagnosticSeverity::Warning,
            title: tr_fmt(lang, TrKey::DiagMatOversizedTitle, &[("count", &count_s)]),
            explanation: tr_fmt(lang, TrKey::DiagMatOversizedDesc, &[("names", &names)]),
            cause: tr(lang, TrKey::DiagMatOversizedCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagMatOversizedFix).to_owned(),
            focus_action: DiagnosticFocusAction::None,
            focus_action_label: None,
            related_target: oversized_tex_mats.first().cloned(),
        });
    }

    if !translucent_mats.is_empty() {
        let count_s = translucent_mats.len().to_string();
        let names = join_preview(&translucent_mats);
        report.items.push(AvatarDiagnosticItem {
            code: "MAT_TRANSLUCENT_SORTING".to_owned(),
            category: DiagnosticCategory::MaterialsAndTextures,
            severity: AvatarDiagnosticSeverity::Warning,
            title: tr_fmt(lang, TrKey::DiagMatTranslucentTitle, &[("count", &count_s)]),
            explanation: tr_fmt(lang, TrKey::DiagMatTranslucentDesc, &[("names", &names)]),
            cause: tr(lang, TrKey::DiagMatTranslucentCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagMatTranslucentFix).to_owned(),
            focus_action: DiagnosticFocusAction::FocusFace,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocusFace).to_owned()),
            related_target: translucent_mats.first().cloned(),
        });
    }

    if scene.bridge_version > 0 && scene.bridge_version < BRIDGE_VERSION {
        let cur_s = scene.bridge_version.to_string();
        let exp_s = BRIDGE_VERSION.to_string();
        report.items.push(AvatarDiagnosticItem {
            code: "STALE_BRIDGE_CACHE".to_owned(),
            category: DiagnosticCategory::CacheAndPipeline,
            severity: AvatarDiagnosticSeverity::Warning,
            title: tr_fmt(
                lang,
                TrKey::DiagStaleBridgeTitle,
                &[("current", &cur_s), ("expected", &exp_s)],
            ),
            explanation: tr(lang, TrKey::DiagStaleBridgeDesc).to_owned(),
            cause: tr(lang, TrKey::DiagStaleBridgeCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagStaleBridgeFix).to_owned(),
            focus_action: DiagnosticFocusAction::RebakeUnityProject,
            focus_action_label: Some(tr(lang, TrKey::DiagActionRebakeUnity).to_owned()),
            related_target: None,
        });
    }

    if missing_tex_mats.is_empty()
        && opaque_black_alpha_mats.is_empty()
        && oversized_tex_mats.is_empty()
        && translucent_mats.is_empty()
    {
        let count_s = used_mat_indices.len().to_string();
        report.items.push(AvatarDiagnosticItem {
            code: "MATERIALS_OK".to_owned(),
            category: DiagnosticCategory::MaterialsAndTextures,
            severity: AvatarDiagnosticSeverity::Pass,
            title: tr_fmt(lang, TrKey::DiagMaterialsOkTitle, &[("count", &count_s)]),
            explanation: tr(lang, TrKey::DiagMaterialsOkDesc).to_owned(),
            cause: tr(lang, TrKey::DiagMaterialsOkCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagNoActionNeeded).to_owned(),
            focus_action: DiagnosticFocusAction::None,
            focus_action_label: None,
            related_target: None,
        });
    }
}

fn check_physics_jiggle_bones(
    lang: ResolvedLanguage,
    scene: &AvatarScene,
    result: &RetargetedModel,
    report: &mut PreFlightDiagnosticsReport,
) {
    let jiggle_bones: Vec<_> = result
        .proportion_skeleton
        .iter()
        .filter(|b| b.is_jiggle_bone)
        .collect();

    if jiggle_bones.is_empty() {
        report.items.push(AvatarDiagnosticItem {
            code: "JIGGLE_NONE".to_owned(),
            category: DiagnosticCategory::PhysicsJiggleBones,
            severity: AvatarDiagnosticSeverity::Pass,
            title: tr(lang, TrKey::DiagJiggleNoneTitle).to_owned(),
            explanation: tr(lang, TrKey::DiagJiggleNoneDesc).to_owned(),
            cause: tr(lang, TrKey::DiagJiggleNoneCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagJiggleNoneFix).to_owned(),
            focus_action: DiagnosticFocusAction::None,
            focus_action_label: None,
            related_target: None,
        });
        return;
    }

    let mut invalid_rest = Vec::new();
    let mut wide_unprotected = Vec::new();

    for jb in &jiggle_bones {
        if jb.has_asymmetric_pitch_constraint
            && (jb.phys_bone_min_pitch_deg > 0.5 || jb.phys_bone_max_pitch_deg < -0.5)
        {
            invalid_rest.push(jb.name.clone());
        } else if jb.has_asymmetric_yaw_constraint
            && (jb.phys_bone_min_yaw_deg > 0.5 || jb.phys_bone_max_yaw_deg < -0.5)
        {
            invalid_rest.push(jb.name.clone());
        }

        let max_angle = if jb.has_asymmetric_pitch_constraint {
            jb.phys_bone_min_pitch_deg
                .abs()
                .max(jb.phys_bone_max_pitch_deg.abs())
        } else {
            jb.phys_bone_angle_limit_deg
        };

        if max_angle > 45.0 && scene.phys_bone_colliders.is_empty() {
            wide_unprotected.push(jb.name.clone());
        }
    }

    if !invalid_rest.is_empty() {
        let count_s = invalid_rest.len().to_string();
        let names = join_preview(&invalid_rest);
        report.items.push(AvatarDiagnosticItem {
            code: "JIGGLE_REST_POSE_OOB".to_owned(),
            category: DiagnosticCategory::PhysicsJiggleBones,
            severity: AvatarDiagnosticSeverity::Error,
            title: tr_fmt(lang, TrKey::DiagJiggleRestOobTitle, &[("count", &count_s)]),
            explanation: tr_fmt(lang, TrKey::DiagJiggleRestOobDesc, &[("names", &names)]),
            cause: tr(lang, TrKey::DiagJiggleRestOobCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagJiggleRestOobFix).to_owned(),
            focus_action: DiagnosticFocusAction::Focus3P,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocus3p).to_owned()),
            related_target: invalid_rest.first().cloned(),
        });
    } else if !wide_unprotected.is_empty() {
        let count_s = wide_unprotected.len().to_string();
        let total_s = jiggle_bones.len().to_string();
        let names = join_preview(&wide_unprotected);
        report.items.push(AvatarDiagnosticItem {
            code: "JIGGLE_CLIPPING_RISK".to_owned(),
            category: DiagnosticCategory::PhysicsJiggleBones,
            severity: AvatarDiagnosticSeverity::Warning,
            title: tr_fmt(
                lang,
                TrKey::DiagJiggleClippingTitle,
                &[("count", &count_s), ("total", &total_s)],
            ),
            explanation: tr_fmt(lang, TrKey::DiagJiggleClippingDesc, &[("names", &names)]),
            cause: tr(lang, TrKey::DiagJiggleClippingCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagJiggleClippingFix).to_owned(),
            focus_action: DiagnosticFocusAction::Focus3P,
            focus_action_label: Some(tr(lang, TrKey::DiagActionFocus3p).to_owned()),
            related_target: wide_unprotected.first().cloned(),
        });
    } else {
        let count_s = jiggle_bones.len().to_string();
        report.items.push(AvatarDiagnosticItem {
            code: "JIGGLE_OK".to_owned(),
            category: DiagnosticCategory::PhysicsJiggleBones,
            severity: AvatarDiagnosticSeverity::Pass,
            title: tr_fmt(lang, TrKey::DiagJiggleOkTitle, &[("count", &count_s)]),
            explanation: tr(lang, TrKey::DiagJiggleOkDesc).to_owned(),
            cause: tr(lang, TrKey::DiagJiggleOkCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagNoActionNeeded).to_owned(),
            focus_action: DiagnosticFocusAction::None,
            focus_action_label: None,
            related_target: None,
        });
    }
}

fn check_l4d2_addon_conflicts(
    lang: ResolvedLanguage,
    target_survivor: SurvivorId,
    l4d2_addons_dir: Option<&Path>,
    ignore_vpk_path: Option<&Path>,
    report: &mut PreFlightDiagnosticsReport,
) {
    let survivor_name = SurvivorCatalog::get(target_survivor).display_name;
    let Some(addons_dir) = l4d2_addons_dir else {
        report.items.push(AvatarDiagnosticItem {
            code: "ADDONS_DIR_UNAVAILABLE".to_owned(),
            category: DiagnosticCategory::L4d2AddonConflicts,
            severity: AvatarDiagnosticSeverity::Pass,
            title: tr(lang, TrKey::DiagAddonsUnavailableTitle).to_owned(),
            explanation: tr(lang, TrKey::DiagAddonsUnavailableDesc).to_owned(),
            cause: tr(lang, TrKey::DiagAddonsUnavailableCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagAddonsUnavailableFix).to_owned(),
            focus_action: DiagnosticFocusAction::None,
            focus_action_label: None,
            related_target: None,
        });
        return;
    };

    if !addons_dir.is_dir() {
        report.items.push(AvatarDiagnosticItem {
            code: "ADDONS_DIR_UNAVAILABLE".to_owned(),
            category: DiagnosticCategory::L4d2AddonConflicts,
            severity: AvatarDiagnosticSeverity::Pass,
            title: tr(lang, TrKey::DiagAddonsUnavailableTitle).to_owned(),
            explanation: tr(lang, TrKey::DiagAddonsUnavailableDesc).to_owned(),
            cause: tr(lang, TrKey::DiagAddonsUnavailableCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagAddonsUnavailableFix).to_owned(),
            focus_action: DiagnosticFocusAction::None,
            focus_action_label: None,
            related_target: None,
        });
        return;
    }

    let conflicts = L4d2AddonConflictScanner::scan_survivor_conflicts(
        Some(addons_dir),
        target_survivor,
        ignore_vpk_path,
    );
    report.addon_conflicts = conflicts.clone();

    if conflicts.is_empty() {
        report.items.push(AvatarDiagnosticItem {
            code: "ADDON_NO_CONFLICT".to_owned(),
            category: DiagnosticCategory::L4d2AddonConflicts,
            severity: AvatarDiagnosticSeverity::Pass,
            title: tr_fmt(
                lang,
                TrKey::DiagAddonNoConflictTitle,
                &[("survivor", survivor_name)],
            ),
            explanation: tr_fmt(
                lang,
                TrKey::DiagNoConflictsInfo,
                &[("survivor", survivor_name)],
            ),
            cause: tr(lang, TrKey::DiagAddonNoConflictCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagNoActionNeeded).to_owned(),
            focus_action: DiagnosticFocusAction::OpenAddonsFolder,
            focus_action_label: Some(tr(lang, TrKey::DiagActionOpenAddons).to_owned()),
            related_target: None,
        });
        return;
    }

    let model_conflicts: Vec<&AddonConflictEntry> = conflicts
        .iter()
        .filter(|c| c.conflict_kind == AddonConflictKind::SurvivorModel)
        .collect();
    let anim_conflicts: Vec<&AddonConflictEntry> = conflicts
        .iter()
        .filter(|c| c.conflict_kind == AddonConflictKind::SurvivorAnimation)
        .collect();
    let arm_conflicts: Vec<&AddonConflictEntry> = conflicts
        .iter()
        .filter(|c| c.conflict_kind == AddonConflictKind::FirstPersonArms)
        .collect();

    if !model_conflicts.is_empty() {
        let count_s = model_conflicts.len().to_string();
        let names = model_conflicts
            .iter()
            .take(3)
            .map(|c| c.relative_key.as_str())
            .collect::<Vec<_>>()
            .join(", ");
        report.items.push(AvatarDiagnosticItem {
            code: "ADDON_SURVIVOR_SLOT_CONFLICT".to_owned(),
            category: DiagnosticCategory::L4d2AddonConflicts,
            severity: AvatarDiagnosticSeverity::Error,
            title: tr_fmt(
                lang,
                TrKey::DiagAddonModelConflictTitle,
                &[("survivor", survivor_name)],
            ),
            explanation: tr_fmt(
                lang,
                TrKey::DiagConflictDetectedWarning,
                &[
                    ("survivor", survivor_name),
                    ("count", &count_s),
                    ("names", &names),
                ],
            ),
            cause: tr_fmt(
                lang,
                TrKey::DiagAddonModelConflictCause,
                &[("path", &model_conflicts[0].conflicting_internal_path)],
            ),
            fix_suggestion: tr(lang, TrKey::DiagAddonModelConflictFix).to_owned(),
            focus_action: DiagnosticFocusAction::OpenAddonsFolder,
            focus_action_label: Some(tr(lang, TrKey::DiagActionOpenAddons).to_owned()),
            related_target: Some(model_conflicts[0].relative_key.clone()),
        });
    }

    if !anim_conflicts.is_empty() {
        let names = anim_conflicts
            .iter()
            .take(3)
            .map(|c| c.relative_key.as_str())
            .collect::<Vec<_>>()
            .join(", ");
        report.items.push(AvatarDiagnosticItem {
            code: "ADDON_ANIMATION_CONFLICT".to_owned(),
            category: DiagnosticCategory::L4d2AddonConflicts,
            severity: AvatarDiagnosticSeverity::Warning,
            title: tr_fmt(
                lang,
                TrKey::DiagAddonAnimConflictTitle,
                &[("survivor", survivor_name)],
            ),
            explanation: tr_fmt(
                lang,
                TrKey::DiagAddonAnimConflictDesc,
                &[
                    ("names", &names),
                    ("path", &anim_conflicts[0].conflicting_internal_path),
                ],
            ),
            cause: tr(lang, TrKey::DiagAddonAnimConflictCause).to_owned(),
            fix_suggestion: tr(lang, TrKey::DiagAddonAnimConflictFix).to_owned(),
            focus_action: DiagnosticFocusAction::OpenAddonsFolder,
            focus_action_label: Some(tr(lang, TrKey::DiagActionOpenAddons).to_owned()),
            related_target: Some(anim_conflicts[0].relative_key.clone()),
        });
    }

    if !arm_conflicts.is_empty() && model_conflicts.is_empty() {
        let names = arm_conflicts
            .iter()
            .take(3)
            .map(|c| c.relative_key.as_str())
            .collect::<Vec<_>>()
            .join(", ");
        report.items.push(AvatarDiagnosticItem {
            code: "ADDON_FP_ARMS_CONFLICT".to_owned(),
            category: DiagnosticCategory::L4d2AddonConflicts,
            severity: AvatarDiagnosticSeverity::Warning,
            title: tr_fmt(
                lang,
                TrKey::DiagAddonFpArmsConflictTitle,
                &[("survivor", survivor_name)],
            ),
            explanation: tr_fmt(
                lang,
                TrKey::DiagAddonFpArmsConflictDesc,
                &[("names", &names)],
            ),
            cause: tr_fmt(
                lang,
                TrKey::DiagAddonFpArmsConflictCause,
                &[("path", &arm_conflicts[0].conflicting_internal_path)],
            ),
            fix_suggestion: tr(lang, TrKey::DiagAddonFpArmsConflictFix).to_owned(),
            focus_action: DiagnosticFocusAction::OpenAddonsFolder,
            focus_action_label: Some(tr(lang, TrKey::DiagActionOpenAddons).to_owned()),
            related_target: Some(arm_conflicts[0].relative_key.clone()),
        });
    }
}

fn join_preview(items: &[String]) -> String {
    items.iter().take(3).cloned().collect::<Vec<_>>().join(", ")
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::exporters::{RetargetedMeshPart, RetargetedModel, RetargetedVertex};
    use crate::models::{
        AvatarBlendShapeChannel, AvatarBone, AvatarMaterial, AvatarMeshPart, AvatarSubMesh,
        AvatarTexture, AvatarVertex, BoneWeight4, SmdBone,
    };
    use glam::Vec4;
    use image::{ImageBuffer, Rgba};
    use std::io::Cursor;

    fn make_valid_scene() -> AvatarScene {
        let mut scene = AvatarScene::default();
        scene.bridge_version = BRIDGE_VERSION;
        for (i, role) in AvatarDiagnosticsAnalyzer::CORE_HUMANOID_BONES
            .iter()
            .enumerate()
        {
            scene.bones.push(AvatarBone {
                index: i as i32,
                name: format!("{role:?}"),
                humanoid_role: *role,
                ..Default::default()
            });
        }

        // Encode a small opaque 8x8 white PNG
        let img = ImageBuffer::from_pixel(8, 8, Rgba([255u8, 255, 255, 255]));
        let mut png_bytes = Vec::new();
        img.write_to(&mut Cursor::new(&mut png_bytes), image::ImageFormat::Png)
            .unwrap();

        scene.materials.push(AvatarMaterial {
            index: 0,
            name: "BodyMat".to_owned(),
            main_texture: Some(AvatarTexture {
                name: "BodyTex".to_owned(),
                source_path: "body.png".to_owned(),
                encoded_bytes: png_bytes,
            }),
            base_color: Vec4::ONE,
            alpha_mode: MaterialAlphaMode::Opaque,
            has_explicit_unity_material: true,
            ..Default::default()
        });

        // 1.6m tall triangle mesh with a blink blendshape
        scene.mesh_parts.push(AvatarMeshPart {
            name: "Body".to_owned(),
            default_active: true,
            vertices: vec![
                AvatarVertex {
                    position: Vec3::new(0.0, 0.0, 0.0),
                    weights: BoneWeight4::single(0),
                    ..Default::default()
                },
                AvatarVertex {
                    position: Vec3::new(0.3, 1.6, 0.0),
                    weights: BoneWeight4::single(0),
                    ..Default::default()
                },
                AvatarVertex {
                    position: Vec3::new(-0.3, 1.6, 0.1),
                    weights: BoneWeight4::single(0),
                    ..Default::default()
                },
            ],
            sub_meshes: vec![AvatarSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: 3,
            }],
            blend_shapes: vec![AvatarBlendShapeChannel {
                name: "Blink".to_owned(),
                ..Default::default()
            }],
            ..Default::default()
        });

        scene
    }

    #[test]
    fn healthy_avatar_passes_in_all_four_languages_without_cjk_in_english() {
        let scene = make_valid_scene();
        let mut retarget = RetargetedModel::for_survivor(SurvivorId::Zoey);
        retarget.proportion_skeleton = (0..64)
            .map(|i| SmdBone {
                id: i,
                name: format!("Bone_{i}"),
                ..Default::default()
            })
            .collect();
        retarget.viewmodel_skeleton.push(SmdBone {
            id: 0,
            name: "ValveBiped.Bip01_L_Hand".to_owned(),
            ..Default::default()
        });
        retarget.viewmodel_arms_mesh = Some(RetargetedMeshPart {
            name: "1P_Arms".to_owned(),
            vertices: vec![
                RetargetedVertex {
                    position: Vec3::new(0.0, 0.0, 0.0),
                    weight0: 1.0,
                    link_count: 1,
                    ..Default::default()
                },
                RetargetedVertex {
                    position: Vec3::new(1.0, 0.0, 0.0),
                    weight0: 1.0,
                    link_count: 1,
                    ..Default::default()
                },
                RetargetedVertex {
                    position: Vec3::new(0.0, 1.0, 0.0),
                    weight0: 1.0,
                    link_count: 1,
                    ..Default::default()
                },
            ],
            ..Default::default()
        });
        retarget.mesh_parts.push(RetargetedMeshPart {
            name: "Body".to_owned(),
            vertices: vec![
                RetargetedVertex {
                    position: Vec3::new(0.0, 0.0, 0.0),
                    weight0: 1.0,
                    link_count: 1,
                    ..Default::default()
                },
                RetargetedVertex {
                    position: Vec3::new(10.0, 0.0, 60.0),
                    weight0: 1.0,
                    link_count: 1,
                    ..Default::default()
                },
                RetargetedVertex {
                    position: Vec3::new(-10.0, 2.0, 60.0),
                    weight0: 1.0,
                    link_count: 1,
                    ..Default::default()
                },
            ],
            ..Default::default()
        });

        let options = RetargetOptions::default();

        for lang in ResolvedLanguage::ALL {
            let report = AvatarDiagnosticsAnalyzer::analyze(
                lang,
                &scene,
                Some(&retarget),
                &options,
                None,
                None,
            );
            assert_eq!(report.error_count(), 0, "unexpected error in {lang:?}");
            assert_eq!(report.warning_count(), 0, "unexpected warning in {lang:?}");
            assert_eq!(report.overall_severity(), AvatarDiagnosticSeverity::Pass);
            assert!(report.pass_count() >= 5);

            if lang == ResolvedLanguage::En {
                let summary = report.build_plain_text_summary(Some("Kipfel"), None, None);
                assert!(
                    !summary
                        .chars()
                        .any(|c| ('\u{3000}'..='\u{9FFF}').contains(&c)),
                    "English diagnostics leaked CJK characters:\n{summary}"
                );
            }
        }
    }

    #[test]
    fn flags_bone_limit_missing_bones_zero_weights_black_alpha_stale_bridge_and_jiggle_oob() {
        let mut scene = make_valid_scene();
        scene.bones.truncate(2); // Missing most core humanoid bones
        scene.bridge_version = 10; // Stale bridge
        scene.mesh_parts[0].blend_shapes.clear(); // Missing facial blendshapes
        scene.mesh_parts[0].vertices[1].position.y = 0.2; // Abnormal scale (0.20m)
        scene.mesh_parts[0].vertices[2].position.y = 0.2;

        // Material 0: opaque texture with 100% black transparent pixels
        let black_alpha_img = ImageBuffer::from_pixel(8, 8, Rgba([0u8, 0, 0, 0]));
        let mut png_bytes = Vec::new();
        black_alpha_img
            .write_to(&mut Cursor::new(&mut png_bytes), image::ImageFormat::Png)
            .unwrap();
        scene.materials[0].main_texture.as_mut().unwrap().encoded_bytes = png_bytes;

        // Material 1: translucent + missing texture
        scene.materials.push(AvatarMaterial {
            index: 1,
            name: "LaceMat".to_owned(),
            alpha_mode: MaterialAlphaMode::Translucent,
            has_explicit_unity_material: true,
            ..Default::default()
        });
        scene.mesh_parts[0].sub_meshes.push(AvatarSubMesh {
            material_index: 1,
            start_vertex: 0,
            vertex_count: 3,
        });

        let mut retarget = RetargetedModel::for_survivor(SurvivorId::Zoey);
        // 130 bones (> 128 hard limit), with an out-of-bounds jiggle bone
        retarget.proportion_skeleton = (0..130)
            .map(|i| SmdBone {
                id: i,
                name: format!("Bone_{i}"),
                is_jiggle_bone: i == 129,
                has_asymmetric_pitch_constraint: i == 129,
                phys_bone_min_pitch_deg: 5.0,
                phys_bone_max_pitch_deg: 30.0,
                ..Default::default()
            })
            .collect();
        // Zero-weight vertex
        retarget.mesh_parts.push(RetargetedMeshPart {
            name: "BrokenPart".to_owned(),
            vertices: vec![
                RetargetedVertex::default(),
                RetargetedVertex::default(),
                RetargetedVertex::default(),
            ],
            ..Default::default()
        });

        let mut options = RetargetOptions::default();
        options.generate_first_person_arms = false;

        let report = AvatarDiagnosticsAnalyzer::analyze(
            ResolvedLanguage::En,
            &scene,
            Some(&retarget),
            &options,
            None,
            None,
        );

        let codes: HashSet<&str> = report.items.iter().map(|i| i.code.as_str()).collect();
        assert!(codes.contains("MISSING_CORE_HUMANOID_BONES"));
        assert!(codes.contains("ABNORMAL_AVATAR_SCALE"));
        assert!(codes.contains("FACIAL_BLENDSHAPES_MISSING"));
        assert!(codes.contains("BONE_LIMIT_EXCEEDED"));
        assert!(codes.contains("ZERO_WEIGHT_VERTICES"));
        assert!(codes.contains("FP_DISABLED"));
        assert!(codes.contains("MAT_BLACK_ALPHA_OPAQUE"));
        assert!(codes.contains("MAT_TRANSLUCENT_SORTING"));
        assert!(codes.contains("STALE_BRIDGE_CACHE"));
        assert!(codes.contains("JIGGLE_REST_POSE_OOB"));
        assert_eq!(report.overall_severity(), AvatarDiagnosticSeverity::Error);
    }
}
