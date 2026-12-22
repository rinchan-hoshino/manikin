//! High-level facade for inspecting VRChat avatars, running pre-flight diagnostics, preparing
//! real-time previews, compiling isolated L4D2 survivor models, bundling preset voice packs,
//! packing `.vpk` add-ons, and installing them into L4D2.

use crate::audio::voice_pack_builder::VoicePackBuildOptions;
use crate::compiler::converter_vpk::{
    build_addon_vpk_file_name, copy_directory_recursive, inject_sound_content_flag,
    install_vpk_to_addons, resolve_voice_pack_zip, sanitize_base_file_name,
    stage_custom_voice_folder_into_directory, stage_voice_pack_into_directory,
    update_addon_list_txt, VoicePackResolveOutcome,
};
use crate::compiler::model_compiler::ModelCompiler;
use crate::compiler::preview_session::{
    build_preview_materials, AvatarPreviewSession, CachedVtfEntry, ConversionProgress,
    LivePreviewCompileCache, LivePreviewCompileReport,
};
use crate::compiler::steam_locator::{L4d2EnvironmentInfo, SteamLocator};
use crate::diagnostics::avatar_diagnostics::{
    AvatarDiagnosticsAnalyzer, PreFlightDiagnosticsReport,
};
use crate::diagnostics::environment_doctor::{AddonConflictEntry, L4d2AddonConflictScanner};
use crate::embedded::{SurvivorCatalog, UNITY_BRIDGE_EXPORTER_CS};
use crate::exporters::qc_generator::QcGenerator;
use crate::exporters::smd_writer::SmdWriter;
use crate::exporters::RetargetedModel;
use crate::formats::vgui_portrait::VguiPortraitComposer;
use crate::formats::vmt_generator::{AnimeVmtParams, VmtGenerator};
use crate::formats::vpk_writer::VpkWriter;
use crate::formats::vtf_writer::{VtfEncodeOptions, VtfEncodeResult, VtfWriter};
use crate::importers::factory::AvatarImporterFactory;
use crate::importers::unity_auto_bake::{UnityAutoBakeService, UnityProjectAvatarInfo};
use crate::models::{
    AvatarMaterial, AvatarPackageEntry, AvatarScene, BatchConversionReport, CompilerKind,
    ConversionReport, ConvertOptions, HumanoidBone, MaterialAlphaMode, MaterialCullMode,
    PartExportMode, PortraitSourceMode, SurvivorId, SurvivorTemplateInfo, VoiceSelection,
};
use crate::retarget::AvatarRetargetPipeline;
use crate::source_engine::vpk_loader::{
    build_preview_mesh_part, AvatarPreviewData, PreviewBone, PreviewMeshPart,
};
use glam::{Vec3, Vec4};
use manikin_i18n::{tr, tr_fmt, ResolvedLanguage, TrKey};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

/// Default per-QC compiler timeout in milliseconds (5 minutes).
const DEFAULT_COMPILE_TIMEOUT_MS: u64 = 300_000;

static UNIQUE_WORK_DIR_COUNTER: AtomicU64 = AtomicU64::new(1);

/// All 8 playable Left 4 Dead 2 survivors in canonical export order.
pub const ALL_SURVIVORS: [SurvivorId; 8] = [
    SurvivorId::Zoey,
    SurvivorId::Rochelle,
    SurvivorId::Nick,
    SurvivorId::Ellis,
    SurvivorId::Coach,
    SurvivorId::Bill,
    SurvivorId::Francis,
    SurvivorId::Louis,
];

/// Core 17 humanoid bones tracked during avatar inspection.
const CORE_HUMANOID_ROLES: [HumanoidBone; 17] = [
    HumanoidBone::Hips,
    HumanoidBone::Spine,
    HumanoidBone::Chest,
    HumanoidBone::Neck,
    HumanoidBone::Head,
    HumanoidBone::LeftUpperLeg,
    HumanoidBone::LeftLowerLeg,
    HumanoidBone::LeftFoot,
    HumanoidBone::RightUpperLeg,
    HumanoidBone::RightLowerLeg,
    HumanoidBone::RightFoot,
    HumanoidBone::LeftUpperArm,
    HumanoidBone::LeftLowerArm,
    HumanoidBone::LeftHand,
    HumanoidBone::RightUpperArm,
    HumanoidBone::RightLowerArm,
    HumanoidBone::RightHand,
];

/// Summary of a single mesh part discovered during avatar inspection.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct AvatarPartSummary {
    pub name: String,
    pub triangle_count: usize,
    pub vertex_count: usize,
    pub default_active: bool,
    pub material_names: Vec<String>,
    pub recommended_mode: PartExportMode,
}

/// Summary of a single material slot discovered during avatar inspection.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct AvatarMaterialSummary {
    pub index: i32,
    pub name: String,
    pub has_texture: bool,
    pub texture_name: String,
    pub force_alpha_test: bool,
}

/// High-level inspection report for an imported VRChat avatar scene.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct AvatarInspectResult {
    pub avatar_name: String,
    pub source_path: String,
    pub source_format: String,
    pub total_bones: usize,
    pub matched_humanoid_bones: usize,
    pub required_core_humanoid_bones: usize,
    pub matched_core_humanoid_bones: usize,
    pub spring_bone_count: usize,
    pub total_triangles: usize,
    pub total_vertices: usize,
    pub embedded_texture_count: usize,
    pub selected_entry_id: Option<String>,
    pub available_entries: Vec<AvatarPackageEntry>,
    pub parts: Vec<AvatarPartSummary>,
    pub materials: Vec<AvatarMaterialSummary>,
    pub diagnostics: Vec<String>,
}

impl AvatarInspectResult {
    pub fn core_bone_match_rate(&self) -> f32 {
        if self.required_core_humanoid_bones > 0 {
            self.matched_core_humanoid_bones as f32 / self.required_core_humanoid_bones as f32
        } else {
            0.0
        }
    }
}

/// Single bound survivor item for heterogeneous multi-character roster batch compilation.
#[derive(Debug, Clone)]
pub struct RosterCompileItem {
    pub survivor: SurvivorId,
    pub scene: AvatarScene,
    pub options: ConvertOptions,
    pub display_name: String,
}

/// Exported material bundle shared across 1..8 survivor compilations.
#[derive(Debug, Clone)]
pub struct SharedMaterialBundle {
    pub safe_namespace: String,
    pub material_sub_dir: String,
    pub materials_dir: PathBuf,
    pub material_safe_names: HashMap<i32, String>,
    pub base_material_vmts: HashMap<String, String>,
    pub exported_texture_count: usize,
}

/// Pre-encoded VGUI portrait VTF payloads and `addonimage.jpg` shared across 1..8 survivors.
#[derive(Debug, Clone)]
pub struct SharedVguiPortraits {
    pub panel_vtf: Vec<u8>,
    pub incap_vtf: Vec<u8>,
    pub lobby_vtf: Vec<u8>,
    pub select_vtf: Vec<u8>,
    pub addon_image_jpg: Vec<u8>,
}

/// Resolved Source Engine MDL compiler executable path and flavor.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ResolvedCompiler {
    pub compiler_path: PathBuf,
    pub is_neko_mdl: bool,
}

/// High-level facade for inspecting VRChat avatars, preparing live previews, compiling isolated
/// L4D2 survivor models, bundling preset voice packs, packing `.vpk` archives, and installing them.
#[derive(Debug, Clone)]
pub struct ManikinConverter {
    lang: ResolvedLanguage,
}

impl Default for ManikinConverter {
    fn default() -> Self {
        Self::new()
    }
}

impl ManikinConverter {
    pub fn new() -> Self {
        Self {
            lang: ResolvedLanguage::En,
        }
    }

    pub fn with_language(lang: ResolvedLanguage) -> Self {
        Self { lang }
    }

    pub fn language(&self) -> ResolvedLanguage {
        self.lang
    }

    pub fn set_language(&mut self, lang: ResolvedLanguage) {
        self.lang = lang;
    }

    /// Detects local Steam, L4D2, `studiomdl.exe`, `vpk.exe`, and `nekomdl.exe` paths.
    pub fn detect_environment(
        &self,
        custom_l4d2_root: Option<&str>,
        custom_nekomdl_path: Option<&str>,
    ) -> L4d2EnvironmentInfo {
        SteamLocator::locate(
            custom_l4d2_root.map(Path::new),
            custom_nekomdl_path.map(Path::new),
        )
    }

    /// Discovers VRChat avatars inside a Unity project directory via fast YAML scanning.
    pub fn list_unity_project_avatars(
        &self,
        project_path: impl AsRef<Path>,
    ) -> Vec<UnityProjectAvatarInfo> {
        UnityAutoBakeService::discover_avatars_fast(project_path)
    }

    /// Loads an [`AvatarScene`] from a baked bundle directory/manifest or Unity project directory.
    pub fn load_scene(
        &self,
        input_path: impl AsRef<Path>,
        entry_id: Option<&str>,
        custom_unity_exe_path: Option<&Path>,
        force_rebake: bool,
    ) -> Result<AvatarScene, String> {
        let p = input_path.as_ref();
        if !p.exists() {
            return Err(format!("Avatar input path not found: {}", p.display()));
        }
        AvatarImporterFactory::new()
            .import(p, entry_id, custom_unity_exe_path, force_rebake)
            .map_err(|e| e.to_string())
    }

    /// Loads and inspects an avatar from disk.
    pub fn inspect_avatar(
        &self,
        input_path: impl AsRef<Path>,
        entry_id: Option<&str>,
    ) -> Result<AvatarInspectResult, String> {
        let scene = self.load_scene(input_path, entry_id, None, false)?;
        Ok(self.inspect_scene(&scene))
    }

    /// Inspects an already-loaded [`AvatarScene`].
    pub fn inspect_scene(&self, scene: &AvatarScene) -> AvatarInspectResult {
        let mut matched_roles: HashSet<HumanoidBone> = HashSet::new();
        let mut spring_count = 0usize;
        for b in &scene.bones {
            if b.humanoid_role != HumanoidBone::None {
                matched_roles.insert(b.humanoid_role);
            }
            if b.is_spring_bone {
                spring_count += 1;
            }
        }

        let matched_core = CORE_HUMANOID_ROLES
            .iter()
            .filter(|r| matched_roles.contains(r))
            .count();
        let total_verts: usize = scene.mesh_parts.iter().map(|p| p.vertices.len()).sum();
        let tex_count = scene
            .materials
            .iter()
            .filter(|m| {
                m.main_texture
                    .as_ref()
                    .is_some_and(|t| !t.encoded_bytes.is_empty())
            })
            .count();

        let mut parts = Vec::with_capacity(scene.mesh_parts.len());
        for part in &scene.mesh_parts {
            let mut seen_mats: HashSet<i32> = HashSet::new();
            let mut material_names = Vec::new();
            for sm in &part.sub_meshes {
                if !seen_mats.insert(sm.material_index) {
                    continue;
                }
                if sm.material_index >= 0
                    && (sm.material_index as usize) < scene.materials.len()
                {
                    material_names.push(scene.materials[sm.material_index as usize].name.clone());
                }
            }
            parts.push(AvatarPartSummary {
                name: part.name.clone(),
                triangle_count: part.triangle_count(),
                vertex_count: part.vertices.len(),
                default_active: part.default_active,
                material_names,
                recommended_mode: if part.default_active {
                    PartExportMode::AlwaysVisible
                } else {
                    PartExportMode::Hidden
                },
            });
        }

        let mut materials = Vec::with_capacity(scene.materials.len());
        for mat in &scene.materials {
            let has_tex = mat
                .main_texture
                .as_ref()
                .is_some_and(|t| !t.encoded_bytes.is_empty());
            let texture_name = mat
                .main_texture
                .as_ref()
                .map(|t| t.name.clone())
                .unwrap_or_else(|| mat.texture_hint.clone());
            materials.push(AvatarMaterialSummary {
                index: mat.index,
                name: mat.name.clone(),
                has_texture: has_tex,
                texture_name,
                force_alpha_test: mat.force_alpha_test,
            });
        }

        AvatarInspectResult {
            avatar_name: scene.name.clone(),
            source_path: scene.source_path.clone(),
            source_format: scene.source_format.clone(),
            total_bones: scene.bones.len(),
            matched_humanoid_bones: matched_roles.len(),
            required_core_humanoid_bones: CORE_HUMANOID_ROLES.len(),
            matched_core_humanoid_bones: matched_core,
            spring_bone_count: spring_count,
            total_triangles: scene.total_triangles(),
            total_vertices: total_verts,
            embedded_texture_count: tex_count,
            selected_entry_id: scene.selected_entry_id.clone(),
            available_entries: scene.available_entries.clone(),
            parts,
            materials,
            diagnostics: scene.diagnostics.clone(),
        }
    }

    /// Runs full pre-flight avatar diagnostics (bone budgets, triangle budgets, textures,
    /// humanoid coverage, scale, and optional L4D2 addon conflict check).
    pub fn preflight_diagnostics(
        &self,
        scene: &AvatarScene,
        retargeted: Option<&RetargetedModel>,
        options: &ConvertOptions,
        l4d2_addons_dir: Option<&Path>,
        ignore_vpk_path: Option<&Path>,
    ) -> PreFlightDiagnosticsReport {
        AvatarDiagnosticsAnalyzer::analyze(
            self.lang,
            scene,
            retargeted,
            options,
            l4d2_addons_dir,
            ignore_vpk_path,
        )
    }

    /// Scans `addons_dir` for conflicting `.vpk` mods targeting `target_survivor`.
    pub fn scan_addon_conflicts(
        &self,
        addons_dir: Option<&Path>,
        target_survivor: SurvivorId,
        ignore_vpk_path: Option<&Path>,
    ) -> Vec<AddonConflictEntry> {
        L4d2AddonConflictScanner::scan_survivor_conflicts(
            addons_dir,
            target_survivor,
            ignore_vpk_path,
        )
    }

    /// Creates a stateful O(1) live-preview session for `scene`.
    pub fn create_preview_session(&self, scene: AvatarScene) -> AvatarPreviewSession {
        AvatarPreviewSession::new(scene)
    }

    /// Loads an avatar from disk and builds one-shot [`AvatarPreviewData`].
    pub fn prepare_preview(
        &self,
        input_path: impl AsRef<Path>,
        options: &ConvertOptions,
        entry_id: Option<&str>,
    ) -> Result<AvatarPreviewData, String> {
        let scene = self.load_scene(input_path, entry_id, None, false)?;
        Ok(self.prepare_preview_scene(&scene, options))
    }

    /// Retargets `scene` and builds GPU-ready [`AvatarPreviewData`].
    pub fn prepare_preview_scene(
        &self,
        scene: &AvatarScene,
        options: &ConvertOptions,
    ) -> AvatarPreviewData {
        let mut scene_work = scene.clone();
        let retargeted = AvatarRetargetPipeline::process(&mut scene_work, options);
        build_preview_data(&scene.name, retargeted)
    }

    /// Loads an avatar from `input_path` and converts it to a single-survivor `.vpk`.
    pub fn convert(
        &self,
        input_path: impl AsRef<Path>,
        output_vpk_path: impl AsRef<Path>,
        options: &ConvertOptions,
        mut progress: Option<&mut dyn FnMut(ConversionProgress)>,
        cancel_flag: Option<&AtomicBool>,
        entry_id: Option<&str>,
    ) -> ConversionReport {
        let p = input_path.as_ref();
        let file_name = p
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("avatar");
        if let Some(cb) = progress.as_deref_mut() {
            cb(ConversionProgress::new(
                tr(self.lang, TrKey::ConvStageImport),
                5,
                tr_fmt(self.lang, TrKey::ConvMsgLoadingAvatar, &[("name", file_name)]),
            ));
        }

        let scene = match self.load_scene(p, entry_id, None, false) {
            Ok(s) => s,
            Err(err) => {
                let mut report = ConversionReport {
                    output_vpk_path: output_vpk_path.as_ref().display().to_string(),
                    target_survivor: options.target_survivor,
                    ..Default::default()
                };
                report.errors.push(tr_fmt(
                    self.lang,
                    TrKey::ConvErrFailedTemplate,
                    &[("error", &err)],
                ));
                return report;
            }
        };

        self.convert_scene(&scene, output_vpk_path, options, progress, cancel_flag)
    }

    /// Converts an already-loaded [`AvatarScene`] into a single-survivor `.vpk` archive
    /// (supporting `options.skip_compile` dry-run mode and preset voice pack bundling).
    pub fn convert_scene(
        &self,
        scene: &AvatarScene,
        output_vpk_path: impl AsRef<Path>,
        options: &ConvertOptions,
        mut progress: Option<&mut dyn FnMut(ConversionProgress)>,
        cancel_flag: Option<&AtomicBool>,
    ) -> ConversionReport {
        let out_vpk = absolute_path(output_vpk_path.as_ref());
        let mut report = ConversionReport {
            output_vpk_path: out_vpk.display().to_string(),
            target_survivor: options.target_survivor,
            ..Default::default()
        };

        let (work_dir, created_temp_work_dir) = resolve_working_directory(
            options.working_directory_override.as_deref(),
            "manikin",
        );
        report.working_directory = work_dir.display().to_string();

        let result = (|| -> ConversionReport {
            if is_canceled(cancel_flag) {
                report
                    .errors
                    .push(tr(self.lang, TrKey::ConvErrCanceled).to_owned());
                return report.clone();
            }

            if let Some(cb) = progress.as_deref_mut() {
                cb(ConversionProgress::new(
                    tr(self.lang, TrKey::ConvStageRetarget),
                    20,
                    tr(self.lang, TrKey::ConvMsgRetargeting),
                ));
            }

            let env = if options.skip_compile {
                L4d2EnvironmentInfo::default()
            } else {
                let env = SteamLocator::locate(
                    options.custom_l4d2_root_path.as_deref().map(Path::new),
                    options.custom_nekomdl_path.as_deref().map(Path::new),
                );
                if !env.has_l4d2() {
                    report
                        .errors
                        .push(tr(self.lang, TrKey::ConvErrL4d2NotFound).to_owned());
                    return report.clone();
                }
                env
            };

            let src_dir = work_dir.join("src");
            let sandbox_dir = work_dir.join("sandbox");
            let stage_dir = work_dir.join("vpk_stage");
            if let Err(e) = fs::create_dir_all(&src_dir)
                .and_then(|_| fs::create_dir_all(&sandbox_dir))
                .and_then(|_| fs::create_dir_all(&stage_dir))
            {
                report.errors.push(tr_fmt(
                    self.lang,
                    TrKey::ConvErrFailedTemplate,
                    &[("error", &e.to_string())],
                ));
                return report.clone();
            }

            let safe_namespace = SmdWriter::make_safe_identifier(
                if options.model_namespace.trim().is_empty() {
                    &scene.name
                } else {
                    &options.model_namespace
                },
                "avatar",
            );
            let mat_out_dir = stage_dir
                .join("materials")
                .join("models")
                .join("survivors")
                .join("manikin")
                .join(&safe_namespace);

            if is_canceled(cancel_flag) {
                report
                    .errors
                    .push(tr(self.lang, TrKey::ConvErrCanceled).to_owned());
                return report.clone();
            }
            if let Some(cb) = progress.as_deref_mut() {
                cb(ConversionProgress::new(
                    tr(self.lang, TrKey::ConvStageTextures),
                    35,
                    tr(self.lang, TrKey::ConvMsgEncodingMaterials),
                ));
            }

            let mut material_warnings = Vec::new();
            let shared_materials = match self.export_materials_to_directory(
                &scene.materials,
                options,
                &scene.name,
                &mat_out_dir,
                &mut material_warnings,
                None,
            ) {
                Ok((bundle, _, _)) => bundle,
                Err(e) => {
                    report.errors.push(tr_fmt(
                        self.lang,
                        TrKey::ConvErrFailedTemplate,
                        &[("error", &e)],
                    ));
                    return report.clone();
                }
            };

            let shared_vgui = if options.generate_vgui_icons {
                Some(self.prepare_shared_vgui_portraits(scene, options, &mut material_warnings))
            } else {
                None
            };

            let mut step_cb = |stage: &str, pct: i32, msg: String| {
                if let Some(cb) = progress.as_deref_mut() {
                    cb(ConversionProgress::new(stage, pct, msg));
                }
            };

            self.compile_and_pack_survivor(
                scene,
                &scene.name,
                &out_vpk,
                options,
                &env,
                &src_dir,
                &sandbox_dir,
                &stage_dir,
                &shared_materials,
                false,
                shared_vgui.as_ref(),
                &work_dir,
                Some(&material_warnings),
                &mut step_cb,
                cancel_flag,
            )
        })();

        if created_temp_work_dir && !options.keep_working_directory && work_dir.exists() {
            let _ = fs::remove_dir_all(&work_dir);
        }

        result
    }

    /// Loads an avatar from `input_path` and converts it into 8 independent single-survivor VPKs.
    #[allow(clippy::too_many_arguments)]
    pub fn convert_all_survivors_from_path(
        &self,
        input_path: impl AsRef<Path>,
        output_dir: impl AsRef<Path>,
        base_file_name: Option<&str>,
        options: &ConvertOptions,
        mut progress: Option<&mut dyn FnMut(ConversionProgress)>,
        cancel_flag: Option<&AtomicBool>,
        entry_id: Option<&str>,
    ) -> BatchConversionReport {
        let p = input_path.as_ref();
        let file_name = p
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("avatar");
        if let Some(cb) = progress.as_deref_mut() {
            cb(ConversionProgress::new(
                tr(self.lang, TrKey::ConvStageImport),
                2,
                tr_fmt(self.lang, TrKey::ConvMsgLoadingAvatar, &[("name", file_name)]),
            ));
        }

        let scene = match self.load_scene(p, entry_id, None, false) {
            Ok(s) => s,
            Err(err) => {
                let mut batch = BatchConversionReport {
                    output_directory: output_dir.as_ref().display().to_string(),
                    ..Default::default()
                };
                batch.errors.push(tr_fmt(
                    self.lang,
                    TrKey::ConvErrBatchFailedTemplate,
                    &[("error", &err)],
                ));
                return batch;
            }
        };

        self.convert_all_survivors(&scene, output_dir, base_file_name, options, progress, cancel_flag)
    }

    /// Converts `scene` into 8 independent single-survivor VPK add-ons while sharing VTF/VMT
    /// material encoding and VGUI portrait encoding across all 8 survivors.
    pub fn convert_all_survivors(
        &self,
        scene: &AvatarScene,
        output_dir: impl AsRef<Path>,
        base_file_name: Option<&str>,
        options: &ConvertOptions,
        mut progress: Option<&mut dyn FnMut(ConversionProgress)>,
        cancel_flag: Option<&AtomicBool>,
    ) -> BatchConversionReport {
        let out_dir_raw = output_dir.as_ref();
        if out_dir_raw.as_os_str().is_empty() {
            let mut batch = BatchConversionReport::default();
            batch
                .errors
                .push(tr(self.lang, TrKey::ConvErrOutputDirEmpty).to_owned());
            return batch;
        }

        let full_output_dir = absolute_path(out_dir_raw);
        let raw_base = base_file_name
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .or_else(|| {
                let t = options.addon_title.trim();
                if t.is_empty() { None } else { Some(t) }
            })
            .unwrap_or(&scene.name);
        let safe_base_name = sanitize_base_file_name(Some(raw_base), &scene.name);

        let (work_dir, created_temp_work_dir) = resolve_working_directory(
            options.working_directory_override.as_deref(),
            "manikin_8pack",
        );

        let mut batch = BatchConversionReport {
            output_directory: full_output_dir.display().to_string(),
            base_file_name: safe_base_name,
            working_directory: work_dir.display().to_string(),
            ..Default::default()
        };

        let run_result: Result<(), String> = (|| {
            if is_canceled(cancel_flag) {
                return Err(tr(self.lang, TrKey::ConvErrBatchCanceled).to_owned());
            }
            fs::create_dir_all(&full_output_dir).map_err(|e| e.to_string())?;
            fs::create_dir_all(&work_dir).map_err(|e| e.to_string())?;

            let env = if options.skip_compile {
                L4d2EnvironmentInfo::default()
            } else {
                let env = SteamLocator::locate(
                    options.custom_l4d2_root_path.as_deref().map(Path::new),
                    options.custom_nekomdl_path.as_deref().map(Path::new),
                );
                if !env.has_l4d2() {
                    return Err(tr(self.lang, TrKey::ConvErrL4d2NotFound).to_owned());
                }
                env
            };

            if is_canceled(cancel_flag) {
                return Err(tr(self.lang, TrKey::ConvErrBatchCanceled).to_owned());
            }
            if let Some(cb) = progress.as_deref_mut() {
                cb(ConversionProgress::new(
                    tr(self.lang, TrKey::ConvStageTextures),
                    9,
                    tr(self.lang, TrKey::ConvMsgEncodingSharedMaterials),
                ));
            }
            let shared_mat_dir = work_dir.join("shared_materials");
            let (shared_materials, _, _) = self.export_materials_to_directory(
                &scene.materials,
                options,
                &scene.name,
                &shared_mat_dir,
                &mut batch.warnings,
                None,
            )?;

            let shared_vgui = if options.generate_vgui_icons {
                if is_canceled(cancel_flag) {
                    return Err(tr(self.lang, TrKey::ConvErrBatchCanceled).to_owned());
                }
                if let Some(cb) = progress.as_deref_mut() {
                    cb(ConversionProgress::new(
                        tr(self.lang, TrKey::ConvStageVgui),
                        12,
                        tr(self.lang, TrKey::ConvMsgEncodingSharedVgui),
                    ));
                }
                Some(self.prepare_shared_vgui_portraits(scene, options, &mut batch.warnings))
            } else {
                None
            };

            let total = ALL_SURVIVORS.len();
            for (i, &survivor) in ALL_SURVIVORS.iter().enumerate() {
                if is_canceled(cancel_flag) {
                    return Err(tr(self.lang, TrKey::ConvErrBatchCanceled).to_owned());
                }
                let surv_info = SurvivorCatalog::get(survivor);
                let vpk_file_name = build_addon_vpk_file_name(Some(raw_base), survivor, Some(&scene.name));
                let out_vpk_path = full_output_dir.join(&vpk_file_name);

                let survivor_options = options.clone_with_survivor(survivor);
                let src_dir = work_dir.join(format!("src_{}", surv_info.codename));
                let sandbox_dir = work_dir.join(format!("sandbox_{}", surv_info.codename));
                let stage_dir = work_dir.join(format!("stage_{}", surv_info.codename));
                fs::create_dir_all(&src_dir).map_err(|e| e.to_string())?;
                fs::create_dir_all(&sandbox_dir).map_err(|e| e.to_string())?;
                fs::create_dir_all(&stage_dir).map_err(|e| e.to_string())?;

                let slot_start = 12 + ((i as f64) * (88.0 / total as f64)).round() as i32;
                let slot_end = 12 + (((i + 1) as f64) * (88.0 / total as f64)).round() as i32;
                let prefix = format!("[{}/{}] {}", i + 1, total, surv_info.display_name);

                let mut step_cb = |stage: &str, local_pct: i32, msg: String| {
                    let mapped_pct = slot_start
                        + ((slot_end - slot_start) as f64 * (local_pct.clamp(0, 100) as f64) / 100.0)
                            .round() as i32;
                    if let Some(cb) = progress.as_deref_mut() {
                        cb(ConversionProgress::new(
                            stage,
                            mapped_pct.clamp(12, 99),
                            format!("{prefix}: {msg}"),
                        ));
                    }
                };

                let single_report = self.compile_and_pack_survivor(
                    scene,
                    &scene.name,
                    &out_vpk_path,
                    &survivor_options,
                    &env,
                    &src_dir,
                    &sandbox_dir,
                    &stage_dir,
                    &shared_materials,
                    true,
                    shared_vgui.as_ref(),
                    &work_dir,
                    None,
                    &mut step_cb,
                    cancel_flag,
                );

                if !single_report.success {
                    let err = single_report
                        .errors
                        .first()
                        .cloned()
                        .unwrap_or_else(|| tr(self.lang, TrKey::ConvErrUnknownFailure).to_owned());
                    batch
                        .errors
                        .push(format!("{}: {err}", surv_info.display_name));
                }
                batch.reports.push(single_report);
            }

            let succeeded_str = batch.succeeded_count().to_string();
            let total_str = total.to_string();
            let dir_str = full_output_dir.display().to_string();
            let summary_msg = if batch.all_succeeded() {
                tr_fmt(
                    self.lang,
                    TrKey::ConvMsgBatchSucceeded,
                    &[
                        ("succeeded", &succeeded_str),
                        ("total", &total_str),
                        ("dir", &dir_str),
                    ],
                )
            } else {
                tr_fmt(
                    self.lang,
                    TrKey::ConvMsgBatchPartial,
                    &[("succeeded", &succeeded_str), ("total", &total_str)],
                )
            };
            if let Some(cb) = progress.as_deref_mut() {
                cb(ConversionProgress::new(
                    tr(self.lang, TrKey::ConvStageDone),
                    100,
                    summary_msg,
                ));
            }
            Ok(())
        })();

        if let Err(err) = run_result {
            batch.errors.push(err);
        }

        if created_temp_work_dir && !options.keep_working_directory && work_dir.exists() {
            let _ = fs::remove_dir_all(&work_dir);
        }

        batch
    }

    /// Compiles a heterogeneous roster of bound survivor items (1..8 different models/presets)
    /// into `{OriginalName}_{survivor}.vpk` archives in `output_dir`, optionally installing
    /// directly to L4D2 `addons` and enabling each entry in `addonlist.txt`.
    pub fn convert_roster(
        &self,
        items: &[RosterCompileItem],
        output_dir: impl AsRef<Path>,
        install_to_addons: bool,
        mut progress: Option<&mut dyn FnMut(ConversionProgress)>,
        cancel_flag: Option<&AtomicBool>,
    ) -> BatchConversionReport {
        if items.is_empty() {
            let mut batch = BatchConversionReport::default();
            batch
                .errors
                .push(tr(self.lang, TrKey::ConvErrRosterEmpty).to_owned());
            return batch;
        }

        let resolved_out_dir = if install_to_addons {
            let env = SteamLocator::locate(
                items[0].options.custom_l4d2_root_path.as_deref().map(Path::new),
                items[0].options.custom_nekomdl_path.as_deref().map(Path::new),
            );
            match env.addons_dir.as_deref().filter(|s| !s.trim().is_empty()) {
                Some(dir) => PathBuf::from(dir),
                None => {
                    let mut batch = BatchConversionReport::default();
                    batch
                        .errors
                        .push(tr(self.lang, TrKey::ConvErrAddonsDirNotFound).to_owned());
                    return batch;
                }
            }
        } else {
            let p = output_dir.as_ref();
            if p.as_os_str().is_empty() {
                let mut batch = BatchConversionReport::default();
                batch
                    .errors
                    .push(tr(self.lang, TrKey::ConvErrOutputDirEmpty).to_owned());
                return batch;
            }
            p.to_path_buf()
        };

        let full_output_dir = absolute_path(&resolved_out_dir);
        if let Err(e) = fs::create_dir_all(&full_output_dir) {
            let mut batch = BatchConversionReport {
                output_directory: full_output_dir.display().to_string(),
                base_file_name: "roster".to_owned(),
                ..Default::default()
            };
            batch.errors.push(tr_fmt(
                self.lang,
                TrKey::ConvErrBatchFailedTemplate,
                &[("error", &e.to_string())],
            ));
            return batch;
        }

        let mut batch = BatchConversionReport {
            output_directory: full_output_dir.display().to_string(),
            base_file_name: "roster".to_owned(),
            ..Default::default()
        };

        let total = items.len();
        for (i, item) in items.iter().enumerate() {
            if is_canceled(cancel_flag) {
                batch
                    .errors
                    .push(tr(self.lang, TrKey::ConvErrBatchCanceled).to_owned());
                return batch;
            }

            let surv_info = SurvivorCatalog::get(item.survivor);
            let item_opts = item.options.clone_with_survivor(item.survivor);
            let raw_name = if !item_opts.addon_title.trim().is_empty() {
                item_opts.addon_title.as_str()
            } else if !item.display_name.trim().is_empty() {
                item.display_name.as_str()
            } else {
                item.scene.name.as_str()
            };
            let vpk_file_name =
                build_addon_vpk_file_name(Some(raw_name), item.survivor, Some(&item.scene.name));
            let out_vpk_path = full_output_dir.join(&vpk_file_name);

            let slot_start = ((i as f64) * (100.0 / total as f64)).round() as i32;
            let slot_end = (((i + 1) as f64) * (100.0 / total as f64)).round() as i32;
            let idx_str = (i + 1).to_string();
            let total_str = total.to_string();
            let roster_msg = tr_fmt(
                self.lang,
                TrKey::ConvMsgCompilingRosterItem,
                &[
                    ("index", &idx_str),
                    ("total", &total_str),
                    ("survivor", surv_info.display_name),
                    ("file", &vpk_file_name),
                ],
            );

            if let Some(cb) = progress.as_deref_mut() {
                cb(ConversionProgress::new(
                    tr(self.lang, TrKey::ConvStageCompile),
                    slot_start.max(1),
                    roster_msg.clone(),
                ));
            }

            let mut sub_cb = |p: ConversionProgress| {
                let mapped_pct = slot_start
                    + ((slot_end - slot_start) as f64 * (p.percent.clamp(0, 100) as f64) / 100.0)
                        .round() as i32;
                if let Some(cb) = progress.as_deref_mut() {
                    cb(ConversionProgress::new(
                        p.stage,
                        mapped_pct.clamp(1, 99),
                        roster_msg.clone(),
                    ));
                }
            };

            let mut single_report = if install_to_addons {
                let (temp_dir, _) = resolve_working_directory(None, "mk_roster");
                let _ = fs::create_dir_all(&temp_dir);
                let temp_vpk_path = temp_dir.join(&vpk_file_name);
                let mut r = self.convert_scene(
                    &item.scene,
                    &temp_vpk_path,
                    &item_opts,
                    Some(&mut sub_cb),
                    cancel_flag,
                );
                if r.success {
                    match install_vpk_to_addons(
                        &temp_vpk_path,
                        item_opts.custom_l4d2_root_path.as_deref(),
                        true,
                        self.lang,
                    ) {
                        Ok(installed) => r.output_vpk_path = installed.display().to_string(),
                        Err(e) => {
                            r.success = false;
                            r.errors.push(e);
                        }
                    }
                }
                let _ = fs::remove_dir_all(&temp_dir);
                r
            } else {
                let r = self.convert_scene(
                    &item.scene,
                    &out_vpk_path,
                    &item_opts,
                    Some(&mut sub_cb),
                    cancel_flag,
                );
                if r.success
                    && full_output_dir
                        .file_name()
                        .and_then(|n| n.to_str())
                        .is_some_and(|n| n.eq_ignore_ascii_case("addons"))
                {
                    if let Some(left4dead2_dir) = full_output_dir.parent() {
                        let _ = update_addon_list_txt(left4dead2_dir, &vpk_file_name);
                    }
                }
                r
            };

            if !single_report.success {
                let err = single_report
                    .errors
                    .first()
                    .cloned()
                    .unwrap_or_else(|| tr(self.lang, TrKey::ConvErrUnknownFailure).to_owned());
                batch
                    .errors
                    .push(format!("{}: {err}", surv_info.display_name));
            }
            if single_report.output_vpk_path.is_empty() {
                single_report.output_vpk_path = out_vpk_path.display().to_string();
            }
            batch.reports.push(single_report);
        }

        let succeeded_str = batch.succeeded_count().to_string();
        let total_str = total.to_string();
        let summary_msg = if batch.all_succeeded() {
            tr_fmt(
                self.lang,
                TrKey::ConvMsgRosterSucceeded,
                &[("succeeded", &succeeded_str), ("total", &total_str)],
            )
        } else {
            tr_fmt(
                self.lang,
                TrKey::ConvMsgRosterPartial,
                &[("succeeded", &succeeded_str), ("total", &total_str)],
            )
        };
        if let Some(cb) = progress.as_deref_mut() {
            cb(ConversionProgress::new(
                tr(self.lang, TrKey::ConvStageDone),
                100,
                summary_msg,
            ));
        }

        batch
    }

    /// Incremental live-preview MDL compilation into a persistent sandbox directory:
    /// caches VTF encoding by content+parameter SHA-256 hash, fast-paths VMT-only edits without
    /// invoking `studiomdl`/`nekomdl`, reuses unchanged prop/shim MDLs, and recompiles 1P `v_arms`
    /// only when arm-affecting options change.
    pub fn compile_for_live_preview(
        &self,
        scene: &AvatarScene,
        options: &ConvertOptions,
        sandbox_dir: impl AsRef<Path>,
        mut cache: Option<&mut LivePreviewCompileCache>,
        mut progress: Option<&mut dyn FnMut(ConversionProgress)>,
        cancel_flag: Option<&AtomicBool>,
    ) -> LivePreviewCompileReport {
        let full_sandbox_dir = absolute_path(sandbox_dir.as_ref());
        let src_dir = full_sandbox_dir.join("_live_src");
        let surv_info = SurvivorCatalog::get(options.target_survivor);
        let mut main_mdl_rel = surv_info.model_path.replace('\\', "/");
        main_mdl_rel = main_mdl_rel.trim_start_matches('/').to_owned();
        if !main_mdl_rel.to_ascii_lowercase().starts_with("models/") {
            main_mdl_rel = format!("models/{main_mdl_rel}");
        }

        let mut report = LivePreviewCompileReport {
            sandbox_directory: full_sandbox_dir.display().to_string(),
            main_mdl_relative_path: main_mdl_rel.clone(),
            target_survivor: options.target_survivor,
            ..Default::default()
        };

        if let Err(e) = fs::create_dir_all(&full_sandbox_dir).and_then(|_| fs::create_dir_all(&src_dir)) {
            report.errors.push(tr_fmt(
                self.lang,
                TrKey::ConvErrLivePreviewFailedTemplate,
                &[("error", &e.to_string())],
            ));
            return report;
        }

        if is_canceled(cancel_flag) {
            report
                .errors
                .push(tr(self.lang, TrKey::ConvErrLivePreviewCanceled).to_owned());
            return report;
        }

        let safe_namespace = SmdWriter::make_safe_identifier(
            if options.model_namespace.trim().is_empty() {
                &scene.name
            } else {
                &options.model_namespace
            },
            "avatar",
        );
        let mat_out_dir = full_sandbox_dir
            .join("materials")
            .join("models")
            .join("survivors")
            .join("manikin")
            .join(&safe_namespace);

        if let Some(cb) = progress.as_deref_mut() {
            cb(ConversionProgress::new(
                tr(self.lang, TrKey::ConvStageTextures),
                18,
                tr(self.lang, TrKey::ConvMsgSyncingCachedMaterials),
            ));
        }

        let mut material_warnings = Vec::new();
        let (shared_materials, vtf_reencoded, vtf_cache_hits) = match self.export_materials_to_directory(
            &scene.materials,
            options,
            &scene.name,
            &mat_out_dir,
            &mut material_warnings,
            cache.as_deref_mut(),
        ) {
            Ok(v) => v,
            Err(e) => {
                report.errors.push(tr_fmt(
                    self.lang,
                    TrKey::ConvErrLivePreviewFailedTemplate,
                    &[("error", &e)],
                ));
                return report;
            }
        };
        report.vtf_reencoded_count = vtf_reencoded;
        report.vtf_cache_hit_count = vtf_cache_hits;
        report.warnings.extend(material_warnings);

        let geom_sig = build_live_geometry_signature(options);
        let prop_sig = build_live_prop_signature(options);
        let vm_sig = build_live_viewmodel_arms_signature(options);

        let main_mdl_disk_path = full_sandbox_dir.join(surv_info.model_path);
        let main_vvd_disk_path = main_mdl_disk_path.with_extension("vvd");
        let main_vtx_disk_path = with_dx90_vtx_extension(&main_mdl_disk_path);
        let existing_main_valid = main_mdl_disk_path.is_file()
            && main_vvd_disk_path.is_file()
            && main_vtx_disk_path.is_file();

        // Fast path 1: VMT-only hot reload
        if let Some(c) = cache.as_deref() {
            if existing_main_valid
                && c.last_target_survivor == Some(options.target_survivor)
                && c.last_geometry_signature.as_deref() == Some(geom_sig.as_str())
                && c.last_viewmodel_arms_signature.as_deref() == Some(vm_sig.as_str())
            {
                if let Some(aliases) = c.last_derived_material_aliases.as_ref() {
                    if !aliases.is_empty() {
                        let _ = VmtGenerator::write_derived_material_vmts(
                            &mat_out_dir,
                            aliases,
                            &shared_materials.base_material_vmts,
                        );
                    }
                }
                report.vmt_only_hot_reload = true;
                report.success = true;
                if let Some(cb) = progress.as_deref_mut() {
                    cb(ConversionProgress::new(
                        tr(self.lang, TrKey::ConvStageDone),
                        100,
                        tr(self.lang, TrKey::ConvMsgVmtHotReloaded),
                    ));
                }
                return report;
            }
        }

        let env = SteamLocator::locate(
            options.custom_l4d2_root_path.as_deref().map(Path::new),
            options.custom_nekomdl_path.as_deref().map(Path::new),
        );
        if !env.has_l4d2() {
            report
                .errors
                .push(tr(self.lang, TrKey::ConvErrL4d2NotFound).to_owned());
            return report;
        }

        if let Some(c) = cache.as_deref() {
            if c.last_target_survivor
                .is_some_and(|prev| prev != options.target_survivor)
            {
                let old_models_dir = full_sandbox_dir.join("models");
                if old_models_dir.exists() {
                    let _ = fs::remove_dir_all(&old_models_dir);
                }
            }
        }

        if is_canceled(cancel_flag) {
            report
                .errors
                .push(tr(self.lang, TrKey::ConvErrLivePreviewCanceled).to_owned());
            return report;
        }
        if let Some(cb) = progress.as_deref_mut() {
            cb(ConversionProgress::new(
                tr(self.lang, TrKey::ConvStageRetarget),
                30,
                tr(self.lang, TrKey::ConvMsgRetargeting),
            ));
        }

        let mut scene_work = scene.clone();
        let retargeted = AvatarRetargetPipeline::process(&mut scene_work, options);
        report.warnings.extend(retargeted.warnings.clone());

        let (total_tris, max_bg_verts, est_bodyparts) = compute_retargeted_budgets(&retargeted);
        let resolved_compiler = match self.resolve_compiler(
            options,
            &env,
            total_tris,
            max_bg_verts,
            est_bodyparts,
        ) {
            Ok(c) => c,
            Err(err) => {
                report.errors.push(err);
                return report;
            }
        };
        report.compiler_used = resolved_compiler.compiler_path.display().to_string();

        if is_canceled(cancel_flag) {
            report
                .errors
                .push(tr(self.lang, TrKey::ConvErrLivePreviewCanceled).to_owned());
            return report;
        }
        if let Some(cb) = progress.as_deref_mut() {
            cb(ConversionProgress::new(
                tr(self.lang, TrKey::ConvStageExport),
                45,
                tr(self.lang, TrKey::ConvMsgWritingSmdQc),
            ));
        }

        let split_for_studio = !resolved_compiler.is_neko_mdl;
        let manifest = match SmdWriter::export_all(
            &retargeted,
            &src_dir,
            &shared_materials.material_safe_names,
            split_for_studio,
            options.enable_outline,
            options.outline_width_inches,
        ) {
            Ok(m) => m,
            Err(e) => {
                report.errors.push(tr_fmt(
                    self.lang,
                    TrKey::ConvErrLivePreviewFailedTemplate,
                    &[("error", &e.to_string())],
                ));
                return report;
            }
        };
        let _ = VmtGenerator::write_derived_material_vmts(
            &mat_out_dir,
            &manifest.derived_material_aliases,
            &shared_materials.base_material_vmts,
        );
        report.warnings.extend(manifest.warnings.clone());

        let qc_res = match QcGenerator::generate_with_companion_and_shim(
            &retargeted,
            &manifest,
            options,
            &src_dir,
            &shared_materials.material_sub_dir,
        ) {
            Ok(q) => q,
            Err(e) => {
                report.errors.push(tr_fmt(
                    self.lang,
                    TrKey::ConvErrLivePreviewFailedTemplate,
                    &[("error", &e.to_string())],
                ));
                return report;
            }
        };

        let mut expected_rel_paths = vec![retargeted.survivor.model_path.to_owned()];
        if let Some(ref p) = qc_res.proportions_model_rel_path {
            expected_rel_paths.push(p.clone());
        }
        if let Some(ref s) = qc_res.proportions_shim_model_rel_path {
            expected_rel_paths.push(s.clone());
        }
        if qc_res.viewmodel_qc_path.is_some() {
            expected_rel_paths.push(retargeted.survivor.v_arms_model_path.to_owned());
        }

        if let Err(e) = ModelCompiler::prepare_sandbox_directory(
            &full_sandbox_dir,
            env.l4d2_root_path.as_deref().unwrap_or_default(),
            expected_rel_paths,
        ) {
            report.errors.push(tr_fmt(
                self.lang,
                TrKey::ConvErrLivePreviewFailedTemplate,
                &[("error", &e.to_string())],
            ));
            return report;
        }

        let mut log_aggregate = String::with_capacity(4096);
        let prop_unchanged = cache.as_deref().is_some_and(|c| {
            c.last_target_survivor == Some(options.target_survivor)
                && c.last_prop_signature.as_deref() == Some(prop_sig.as_str())
        });

        if let (Some(prop_qc), Some(prop_rel)) = (
            qc_res.proportions_qc_path.as_ref(),
            qc_res.proportions_model_rel_path.as_deref(),
        ) {
            let prop_disk_path = full_sandbox_dir.join(prop_rel);
            if !prop_unchanged || !prop_disk_path.is_file() {
                let prop_compile = ModelCompiler::compile_qc(
                    &resolved_compiler.compiler_path,
                    prop_qc,
                    &full_sandbox_dir,
                    prop_rel,
                    false,
                    DEFAULT_COMPILE_TIMEOUT_MS,
                    cancel_flag,
                    false,
                );
                report.prop_recompiled = true;
                log_aggregate.push_str("=== Proportions Companion MDL Compile ===\n");
                log_aggregate.push_str(&prop_compile.log);
                log_aggregate.push('\n');
                if !prop_compile.success {
                    report.compiler_log = log_aggregate;
                    report.errors.push(tr_fmt(
                        self.lang,
                        TrKey::ConvErrPropCompileFailed,
                        &[(
                            "error",
                            prop_compile
                                .error_message
                                .as_deref()
                                .unwrap_or(tr(self.lang, TrKey::ConvErrUnknownFailure)),
                        )],
                    ));
                    return report;
                }
            }
        }

        if let (Some(shim_qc), Some(shim_rel)) = (
            qc_res.proportions_shim_qc_path.as_ref(),
            qc_res.proportions_shim_model_rel_path.as_deref(),
        ) {
            let shim_disk_path = full_sandbox_dir.join(shim_rel);
            if !prop_unchanged || !shim_disk_path.is_file() {
                let shim_compile = ModelCompiler::compile_qc(
                    &resolved_compiler.compiler_path,
                    shim_qc,
                    &full_sandbox_dir,
                    shim_rel,
                    false,
                    DEFAULT_COMPILE_TIMEOUT_MS,
                    cancel_flag,
                    false,
                );
                report.shim_recompiled = true;
                log_aggregate.push_str("=== Proportions Depth-1 Shim MDL Compile ===\n");
                log_aggregate.push_str(&shim_compile.log);
                log_aggregate.push('\n');
                if !shim_compile.success {
                    report.compiler_log = log_aggregate;
                    report.errors.push(tr_fmt(
                        self.lang,
                        TrKey::ConvErrShimCompileFailed,
                        &[(
                            "error",
                            shim_compile
                                .error_message
                                .as_deref()
                                .unwrap_or(tr(self.lang, TrKey::ConvErrUnknownFailure)),
                        )],
                    ));
                    return report;
                }
            }
        }

        let need_main_compile = !cache.as_deref().is_some_and(|c| {
            existing_main_valid
                && c.last_target_survivor == Some(options.target_survivor)
                && c.last_geometry_signature.as_deref() == Some(geom_sig.as_str())
        });

        if need_main_compile {
            let compiler_name = resolved_compiler
                .compiler_path
                .file_name()
                .and_then(|n| n.to_str())
                .unwrap_or("compiler");
            if let Some(cb) = progress.as_deref_mut() {
                cb(ConversionProgress::new(
                    tr(self.lang, TrKey::ConvStageCompile),
                    68,
                    tr_fmt(
                        self.lang,
                        TrKey::ConvMsgCompilingSurvivor,
                        &[("compiler", compiler_name)],
                    ),
                ));
            }
            let main_compile = ModelCompiler::compile_qc(
                &resolved_compiler.compiler_path,
                &qc_res.main_qc_path,
                &full_sandbox_dir,
                retargeted.survivor.model_path,
                true,
                DEFAULT_COMPILE_TIMEOUT_MS,
                cancel_flag,
                true,
            );
            report.main_mdl_recompiled = true;
            log_aggregate.push_str("=== Survivor Model Compile ===\n");
            log_aggregate.push_str(&main_compile.log);
            log_aggregate.push('\n');
            if !main_compile.success {
                report.compiler_log = log_aggregate;
                report.errors.push(tr_fmt(
                    self.lang,
                    TrKey::ConvErrMainCompileFailed,
                    &[(
                        "error",
                        main_compile
                            .error_message
                            .as_deref()
                            .unwrap_or(tr(self.lang, TrKey::ConvErrUnknownFailure)),
                    )],
                ));
                return report;
            }
        }

        let vm_disk_path = full_sandbox_dir.join(retargeted.survivor.v_arms_model_path);
        if let (Some(vm_qc), true) = (
            qc_res.viewmodel_qc_path.as_ref(),
            options.generate_first_person_arms,
        ) {
            let vm_unchanged = cache.as_deref().is_some_and(|c| {
                c.last_target_survivor == Some(options.target_survivor)
                    && c.last_viewmodel_arms_signature.as_deref() == Some(vm_sig.as_str())
                    && vm_disk_path.is_file()
                    && vm_disk_path.with_extension("vvd").is_file()
                    && with_dx90_vtx_extension(&vm_disk_path).is_file()
            });

            if !vm_unchanged {
                if let Some(cb) = progress.as_deref_mut() {
                    cb(ConversionProgress::new(
                        tr(self.lang, TrKey::ConvStageCompile),
                        84,
                        tr(self.lang, TrKey::ConvMsgCompilingViewmodel),
                    ));
                }
                let vm_compile = ModelCompiler::compile_qc(
                    &resolved_compiler.compiler_path,
                    vm_qc,
                    &full_sandbox_dir,
                    retargeted.survivor.v_arms_model_path,
                    false,
                    DEFAULT_COMPILE_TIMEOUT_MS,
                    cancel_flag,
                    true,
                );
                report.viewmodel_arms_recompiled = true;
                log_aggregate.push_str("=== Viewmodel Arms Compile ===\n");
                log_aggregate.push_str(&vm_compile.log);
                log_aggregate.push('\n');
                if !vm_compile.success {
                    report.warnings.push(tr_fmt(
                        self.lang,
                        TrKey::ConvWarnVmCompileFailed,
                        &[(
                            "error",
                            vm_compile
                                .error_message
                                .as_deref()
                                .unwrap_or(tr(self.lang, TrKey::ConvErrUnknownFailure)),
                        )],
                    ));
                }
            }
        } else if !options.generate_first_person_arms && vm_disk_path.is_file() {
            let _ = fs::remove_file(&vm_disk_path);
        }

        if let Some(c) = cache.as_deref_mut() {
            c.last_target_survivor = Some(options.target_survivor);
            c.last_geometry_signature = Some(geom_sig);
            c.last_prop_signature = Some(prop_sig);
            c.last_viewmodel_arms_signature = Some(vm_sig);
            c.last_main_mdl_relative_path = Some(main_mdl_rel);
            c.last_prop_model_relative_path = qc_res.proportions_model_rel_path;
            c.last_prop_shim_model_relative_path = qc_res.proportions_shim_model_rel_path;
            c.last_derived_material_aliases = Some(manifest.derived_material_aliases);
        }

        report.compiler_log = log_aggregate;
        report.success = true;
        if let Some(cb) = progress.as_deref_mut() {
            cb(ConversionProgress::new(
                tr(self.lang, TrKey::ConvStageDone),
                100,
                tr(self.lang, TrKey::ConvMsgCompiledLivePreview),
            ));
        }
        report
    }

    /// Exports VTF textures and anime `VertexLitGeneric` VMT materials into `mat_out_dir`,
    /// optionally reusing a [`LivePreviewCompileCache`] for 0-reencode incremental hot reloads.
    pub fn export_materials_to_directory(
        &self,
        materials: &[AvatarMaterial],
        options: &ConvertOptions,
        avatar_name: &str,
        mat_out_dir: &Path,
        warnings: &mut Vec<String>,
        mut vtf_cache: Option<&mut LivePreviewCompileCache>,
    ) -> Result<(SharedMaterialBundle, usize, usize), String> {
        fs::create_dir_all(mat_out_dir).map_err(|e| e.to_string())?;

        let safe_namespace = SmdWriter::make_safe_identifier(
            if options.model_namespace.trim().is_empty() {
                avatar_name
            } else {
                &options.model_namespace
            },
            "avatar",
        );
        let material_sub_dir = format!("models/survivors/manikin/{safe_namespace}");
        let has_cache = vtf_cache.is_some();

        let write_static_vtf = |file_name: &str, producer: fn() -> Vec<u8>| -> Result<(), String> {
            let full_path = mat_out_dir.join(file_name);
            if has_cache && full_path.is_file() {
                return Ok(());
            }
            fs::write(&full_path, producer()).map_err(|e| e.to_string())
        };

        write_static_vtf("flat_normal.vtf", VtfWriter::create_flat_normal_vtf)?;
        if options.unlit_self_illum || options.enable_outline {
            write_static_vtf("lightwarp_flat.vtf", VtfWriter::create_flat_lightwarp_vtf)?;
        }
        if !options.unlit_self_illum && options.enable_anime_lightwarp {
            write_static_vtf("lightwarp_anime.vtf", VtfWriter::create_anime_lightwarp_vtf)?;
        }

        let mut base_material_vmts: HashMap<String, String> = HashMap::new();

        if options.enable_outline {
            let outline_vtf_path = mat_out_dir.join("outline_hull.vtf");
            if !(has_cache && outline_vtf_path.is_file()) {
                let res = VtfWriter::encode_solid_color(24, 20, 28, 255, 8, false);
                fs::write(&outline_vtf_path, &res.vtf_bytes).map_err(|e| e.to_string())?;
            }
            let outline_vmt = VmtGenerator::generate_outline_vmt(&material_sub_dir);
            fs::write(mat_out_dir.join("outline_hull.vmt"), outline_vmt.as_bytes())
                .map_err(|e| e.to_string())?;
            base_material_vmts.insert("outline_hull".to_owned(), outline_vmt);
        }

        let mut material_safe_names: HashMap<i32, String> = HashMap::new();
        let mut used_mat_names: HashSet<String> = HashSet::new();
        let mut exported_textures = 0usize;
        let mut vtf_reencoded_count = 0usize;
        let mut vtf_cache_hit_count = 0usize;

        for (i, mat) in materials.iter().enumerate() {
            let base_name = SmdWriter::make_safe_identifier(&mat.name, &format!("mat_{i}"));
            let mut safe_name = base_name.clone();
            let mut suffix = 1usize;
            while !used_mat_names.insert(safe_name.to_ascii_lowercase()) {
                safe_name = format!("{base_name}_{suffix}");
                suffix += 1;
            }
            material_safe_names.insert(mat.index, safe_name.clone());

            let is_explicit_opaque =
                mat.has_explicit_unity_material && mat.alpha_mode == MaterialAlphaMode::Opaque;
            let mut translucent_alpha: Option<f32> = None;
            if !is_explicit_opaque {
                if mat.base_color.w > 0.005 && mat.base_color.w < 0.98 {
                    translucent_alpha = Some(mat.base_color.w);
                } else if mat.has_explicit_unity_material && mat.base_color.w <= 0.005 {
                    translucent_alpha = Some(if mat.alpha_mode == MaterialAlphaMode::Translucent {
                        0.0
                    } else {
                        0.08
                    });
                }
            }

            let mut is_translucent = !is_explicit_opaque
                && (mat.alpha_mode == MaterialAlphaMode::Translucent
                    || translucent_alpha.is_some()
                    || (!mat.has_explicit_unity_material && mat.render_queue >= 2600));

            let max_dim = (options.max_texture_size as usize).clamp(64, 4096);
            let bake_alpha_into_fallback = translucent_alpha.is_none() && !is_explicit_opaque;
            let require_alpha_channel = !is_explicit_opaque
                && (mat.alpha_mode == MaterialAlphaMode::Cutout
                    || mat.force_alpha_test
                    || is_translucent);
            let vtf_path = mat_out_dir.join(format!("{safe_name}.vtf"));
            let vtf_path_key = vtf_path.display().to_string();
            let content_hash = if vtf_cache.is_some() {
                Some(compute_material_vtf_cache_key(
                    mat,
                    max_dim,
                    options.compress_textures,
                    is_explicit_opaque,
                    bake_alpha_into_fallback,
                    require_alpha_channel,
                ))
            } else {
                None
            };

            let (vtf_res, decoded_real_texture): (VtfEncodeResult, bool) =
                if let (Some(cache), Some(hash)) = (vtf_cache.as_deref_mut(), content_hash.as_ref())
                {
                    if let Some(cached) = cache.vtf_by_content_hash.get(hash).cloned() {
                        if cached.decoded_real_texture {
                            exported_textures += 1;
                        }
                        vtf_cache_hit_count += 1;
                        let needs_write = !vtf_path.is_file()
                            || cache.written_vtf_hash_by_path.get(&vtf_path_key) != Some(hash);
                        if needs_write {
                            fs::write(&vtf_path, &cached.result.vtf_bytes)
                                .map_err(|e| e.to_string())?;
                            cache
                                .written_vtf_hash_by_path
                                .insert(vtf_path_key.clone(), hash.clone());
                        }
                        (cached.result, cached.decoded_real_texture)
                    } else {
                        let (res, decoded) = self.encode_material_vtf(
                            mat,
                            max_dim,
                            options.compress_textures,
                            is_explicit_opaque,
                            bake_alpha_into_fallback,
                            require_alpha_channel,
                            warnings,
                        );
                        if decoded {
                            exported_textures += 1;
                        }
                        vtf_reencoded_count += 1;
                        fs::write(&vtf_path, &res.vtf_bytes).map_err(|e| e.to_string())?;
                        cache.vtf_by_content_hash.insert(
                            hash.clone(),
                            CachedVtfEntry {
                                result: res.clone(),
                                decoded_real_texture: decoded,
                            },
                        );
                        cache
                            .written_vtf_hash_by_path
                            .insert(vtf_path_key.clone(), hash.clone());
                        (res, decoded)
                    }
                } else {
                    let (res, decoded) = self.encode_material_vtf(
                        mat,
                        max_dim,
                        options.compress_textures,
                        is_explicit_opaque,
                        bake_alpha_into_fallback,
                        require_alpha_channel,
                        warnings,
                    );
                    if decoded {
                        exported_textures += 1;
                    }
                    vtf_reencoded_count += 1;
                    fs::write(&vtf_path, &res.vtf_bytes).map_err(|e| e.to_string())?;
                    (res, decoded)
                };

            let is_false_cutout_texture = decoded_real_texture
                && if mat.alpha_mode == MaterialAlphaMode::Cutout || mat.force_alpha_test {
                    !vtf_res.has_any_transparent_pixel
                } else {
                    vtf_res.is_effectively_opaque
                };
            let is_soft_gradient =
                !is_explicit_opaque && !is_false_cutout_texture && vtf_res.is_soft_gradient_overlay;
            let is_cutout = !is_explicit_opaque
                && !is_false_cutout_texture
                && (mat.alpha_mode == MaterialAlphaMode::Cutout
                    || mat.force_alpha_test
                    || (!mat.has_explicit_unity_material && vtf_res.has_alpha_cutout));

            if !is_translucent && is_soft_gradient {
                is_translucent = true;
            }

            let alpha_test = !is_translucent && options.enable_alpha_test_cutout && is_cutout;
            let allow_alpha_to_coverage = !decoded_real_texture || vtf_res.opaque_ratio < 0.70;
            let enable_no_cull = mat.cull_mode == MaterialCullMode::Off
                && !mat.name.to_ascii_lowercase().contains("outline");
            let effective_cutoff = if mat.alpha_cutoff <= 0.0005 {
                0.5
            } else {
                mat.alpha_cutoff.clamp(0.05, 0.9)
            };

            let vmt_text = VmtGenerator::generate_anime_character_vmt(
                &material_sub_dir,
                &safe_name,
                AnimeVmtParams {
                    enable_alpha_test: alpha_test,
                    enable_anime_lightwarp: options.enable_anime_lightwarp,
                    translucent_alpha,
                    force_translucent: is_translucent,
                    unlit_self_illum: options.unlit_self_illum,
                    alpha_test_reference: effective_cutoff,
                    enable_no_cull,
                    allow_alpha_to_coverage,
                },
            );
            fs::write(mat_out_dir.join(format!("{safe_name}.vmt")), vmt_text.as_bytes())
                .map_err(|e| e.to_string())?;
            base_material_vmts.insert(safe_name, vmt_text);
        }

        if !used_mat_names.contains("default_mat") {
            let def_vtf_path = mat_out_dir.join("default_mat.vtf");
            if !(has_cache && def_vtf_path.is_file()) {
                let res = VtfWriter::encode_solid_color(210, 210, 210, 255, 16, true);
                fs::write(&def_vtf_path, &res.vtf_bytes).map_err(|e| e.to_string())?;
            }
            let def_vmt = VmtGenerator::generate_anime_character_vmt(
                &material_sub_dir,
                "default_mat",
                AnimeVmtParams {
                    enable_alpha_test: false,
                    enable_anime_lightwarp: options.enable_anime_lightwarp,
                    translucent_alpha: None,
                    force_translucent: false,
                    unlit_self_illum: options.unlit_self_illum,
                    ..Default::default()
                },
            );
            fs::write(mat_out_dir.join("default_mat.vmt"), def_vmt.as_bytes())
                .map_err(|e| e.to_string())?;
            base_material_vmts.insert("default_mat".to_owned(), def_vmt);
        }

        Ok((
            SharedMaterialBundle {
                safe_namespace,
                material_sub_dir,
                materials_dir: mat_out_dir.to_path_buf(),
                material_safe_names,
                base_material_vmts,
                exported_texture_count: exported_textures,
            },
            vtf_reencoded_count,
            vtf_cache_hit_count,
        ))
    }

    /// Composes and encodes the 4 VGUI portrait `.vtf` payloads and `addonimage.jpg`.
    pub fn prepare_shared_vgui_portraits(
        &self,
        scene: &AvatarScene,
        options: &ConvertOptions,
        warnings: &mut Vec<String>,
    ) -> SharedVguiPortraits {
        let usable_bytes = self.resolve_usable_portrait_bytes(scene, options, warnings);
        let panel_bytes = self.resolve_usable_panel_portrait_bytes(options, warnings);
        let incap_bytes = self.resolve_usable_incap_portrait_bytes(options, warnings);
        let portrait_cfg = &options.portrait_settings;

        if portrait_cfg.is_default() && panel_bytes.is_none() && incap_bytes.is_none() {
            let src = usable_bytes.as_deref();
            return SharedVguiPortraits {
                panel_vtf: VtfWriter::create_vgui_panel_vtf(src),
                incap_vtf: VtfWriter::create_vgui_incap_vtf(src),
                lobby_vtf: VtfWriter::create_vgui_lobby_or_select_vtf(src),
                select_vtf: VtfWriter::create_vgui_lobby_or_select_vtf(src),
                addon_image_jpg: VtfWriter::create_addon_image_jpg(src, 256, 256, 90),
            };
        }

        let mut effective_cfg = portrait_cfg.clone();
        if panel_bytes.as_ref().is_some_and(|b| !b.is_empty()) {
            effective_cfg.use_custom_panel_image = true;
        }
        if incap_bytes.as_ref().is_some_and(|b| !b.is_empty()) {
            effective_cfg.use_custom_incap_image = true;
        }
        let encoded = VguiPortraitComposer::compose_and_encode_all_with_overrides(
            usable_bytes.as_deref(),
            panel_bytes.as_deref(),
            incap_bytes.as_deref(),
            Some(&effective_cfg),
        );
        SharedVguiPortraits {
            panel_vtf: encoded.panel_vtf,
            incap_vtf: encoded.incap_vtf,
            lobby_vtf: encoded.lobby_vtf,
            select_vtf: encoded.select_vtf,
            addon_image_jpg: encoded.addon_image_jpg,
        }
    }

    /// Resolves which Source MDL compiler (`studiomdl.exe` vs `nekomdl.exe`) should be invoked.
    pub fn resolve_compiler(
        &self,
        options: &ConvertOptions,
        env: &L4d2EnvironmentInfo,
        total_triangles: usize,
        max_single_bodygroup_verts: usize,
        estimated_studio_bodyparts: usize,
    ) -> Result<ResolvedCompiler, String> {
        if let Some(custom) = options
            .custom_compiler_path
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty())
        {
            let p = Path::new(custom);
            if !p.is_file() {
                return Err(tr_fmt(
                    self.lang,
                    TrKey::ConvErrCustomCompilerMissing,
                    &[("path", custom)],
                ));
            }
            let is_neko = p
                .file_name()
                .and_then(|n| n.to_str())
                .is_some_and(|n| n.to_ascii_lowercase().contains("nekomdl"));
            return Ok(ResolvedCompiler {
                compiler_path: absolute_path(p),
                is_neko_mdl: is_neko,
            });
        }

        match options.preferred_compiler {
            CompilerKind::NekoMdl => {
                if let Some(p) = env.neko_mdl_path.as_deref().filter(|_| env.has_neko_mdl()) {
                    Ok(ResolvedCompiler {
                        compiler_path: PathBuf::from(p),
                        is_neko_mdl: true,
                    })
                } else {
                    Err(tr(self.lang, TrKey::ConvErrNekoMdlMissing).to_owned())
                }
            }
            CompilerKind::StudioMdl => {
                if let Some(p) = env
                    .studio_mdl_path
                    .as_deref()
                    .filter(|_| env.has_studio_mdl())
                {
                    Ok(ResolvedCompiler {
                        compiler_path: PathBuf::from(p),
                        is_neko_mdl: false,
                    })
                } else {
                    Err(tr(self.lang, TrKey::ConvErrStudioMdlMissing).to_owned())
                }
            }
            CompilerKind::Auto => {
                let exceeds_stock = total_triangles > ConvertOptions::STUDIO_MDL_SAFE_TRIANGLE_LIMIT
                    || max_single_bodygroup_verts > SmdWriter::STUDIO_MDL_MAX_VERTICES_PER_CHUNK
                    || estimated_studio_bodyparts > ConvertOptions::MAX_TOTAL_STUDIO_BODYPARTS;

                if exceeds_stock {
                    if let Some(p) = env.neko_mdl_path.as_deref().filter(|_| env.has_neko_mdl()) {
                        return Ok(ResolvedCompiler {
                            compiler_path: PathBuf::from(p),
                            is_neko_mdl: true,
                        });
                    }
                }

                if let Some(p) = env
                    .studio_mdl_path
                    .as_deref()
                    .filter(|_| env.has_studio_mdl())
                {
                    return Ok(ResolvedCompiler {
                        compiler_path: PathBuf::from(p),
                        is_neko_mdl: false,
                    });
                }

                if let Some(p) = env.neko_mdl_path.as_deref().filter(|_| env.has_neko_mdl()) {
                    return Ok(ResolvedCompiler {
                        compiler_path: PathBuf::from(p),
                        is_neko_mdl: true,
                    });
                }

                Err(tr(self.lang, TrKey::ConvErrNeitherCompilerFound).to_owned())
            }
        }
    }

    /// Copies a `.vpk` into L4D2's `left4dead2/addons/` directory and updates `addonlist.txt`.
    pub fn install_vpk_to_addons(
        &self,
        vpk_path: impl AsRef<Path>,
        custom_l4d2_root: Option<&str>,
        overwrite: bool,
    ) -> Result<PathBuf, String> {
        install_vpk_to_addons(vpk_path.as_ref(), custom_l4d2_root, overwrite, self.lang)
    }

    /// Installs the embedded zero-dependency Unity NDMF baked export bridge script into
    /// `<UnityProjectRoot>/Assets/Editor/ManikinBakedExporter.cs`.
    pub fn install_unity_baked_exporter_bridge(
        unity_project_or_assets_dir: impl AsRef<Path>,
        overwrite: bool,
    ) -> Result<PathBuf, String> {
        let dir = unity_project_or_assets_dir.as_ref();
        if !dir.is_dir() {
            return Err(format!(
                "Unity project directory not found: {}",
                dir.display()
            ));
        }

        let full = absolute_path(dir);
        let assets_dir = if full
            .file_name()
            .and_then(|n| n.to_str())
            .is_some_and(|n| n.eq_ignore_ascii_case("Assets"))
        {
            full
        } else {
            full.join("Assets")
        };

        if !assets_dir.is_dir() {
            return Err(format!(
                "Selected folder does not contain an Assets directory: {}",
                dir.display()
            ));
        }

        let editor_dir = assets_dir.join("Editor");
        fs::create_dir_all(&editor_dir).map_err(|e| e.to_string())?;
        let dest_path = editor_dir.join("ManikinBakedExporter.cs");

        if !overwrite && dest_path.exists() {
            return Err(format!(
                "Bridge script already exists at {}",
                dest_path.display()
            ));
        }

        fs::write(&dest_path, UNITY_BRIDGE_EXPORTER_CS.as_bytes()).map_err(|e| e.to_string())?;
        Ok(dest_path)
    }

    #[allow(clippy::too_many_arguments)]
    fn compile_and_pack_survivor(
        &self,
        evaluated_scene: &AvatarScene,
        avatar_name: &str,
        output_vpk_path: &Path,
        options: &ConvertOptions,
        env: &L4d2EnvironmentInfo,
        src_dir: &Path,
        sandbox_dir: &Path,
        stage_dir: &Path,
        shared_materials: &SharedMaterialBundle,
        copy_shared_materials_to_stage: bool,
        shared_vgui: Option<&SharedVguiPortraits>,
        work_dir: &Path,
        precomputed_warnings: Option<&[String]>,
        report_step: &mut dyn FnMut(&str, i32, String),
        cancel_flag: Option<&AtomicBool>,
    ) -> ConversionReport {
        let mut report = ConversionReport {
            output_vpk_path: output_vpk_path.display().to_string(),
            target_survivor: options.target_survivor,
            working_directory: work_dir.display().to_string(),
            exported_texture_count: shared_materials.exported_texture_count,
            ..Default::default()
        };

        if let Some(warns) = precomputed_warnings {
            report.warnings.extend(warns.iter().cloned());
        }

        if is_canceled(cancel_flag) {
            report
                .errors
                .push(tr(self.lang, TrKey::ConvErrCanceled).to_owned());
            return report;
        }

        report_step(
            tr(self.lang, TrKey::ConvStageRetarget),
            15,
            tr(self.lang, TrKey::ConvMsgRetargeting).to_owned(),
        );

        let mut scene_work = evaluated_scene.clone();
        let retargeted = AvatarRetargetPipeline::process(&mut scene_work, options);
        report.original_bone_count = retargeted.original_bone_count;
        report.final_bone_count = retargeted.proportion_skeleton.len();
        report.collapsed_bone_count = retargeted.collapsed_bone_count;
        report.auto_arm_fold_applied_deg = retargeted.auto_arm_fold_applied_deg;
        report.auto_ground_offset_inches = retargeted.auto_ground_offset_inches;
        report.auto_height_scale_applied = retargeted.auto_height_scale_applied;
        report.warnings.extend(retargeted.warnings.clone());

        let (total_tris, max_bg_verts, est_bodyparts) = compute_retargeted_budgets(&retargeted);

        let resolved_compiler = if options.skip_compile {
            None
        } else {
            match self.resolve_compiler(options, env, total_tris, max_bg_verts, est_bodyparts) {
                Ok(c) => {
                    report.compiler_used = c.compiler_path.display().to_string();
                    Some(c)
                }
                Err(err) => {
                    report.errors.push(err);
                    return report;
                }
            }
        };

        // 1. Stage shared materials into this survivor's VPK staging tree
        let mat_out_dir = stage_dir
            .join("materials")
            .join("models")
            .join("survivors")
            .join("manikin")
            .join(&shared_materials.safe_namespace);
        if let Err(e) = fs::create_dir_all(&mat_out_dir) {
            report.errors.push(tr_fmt(
                self.lang,
                TrKey::ConvErrFailedTemplate,
                &[("error", &e.to_string())],
            ));
            return report;
        }
        if copy_shared_materials_to_stage {
            if let Err(e) = copy_directory_recursive(&shared_materials.materials_dir, &mat_out_dir) {
                report.errors.push(tr_fmt(
                    self.lang,
                    TrKey::ConvErrFailedTemplate,
                    &[("error", &e.to_string())],
                ));
                return report;
            }
        }

        // 2. Write survivor-named VGUI portraits
        if options.generate_vgui_icons {
            if let Some(portraits) = shared_vgui {
                if let Err(e) = write_vgui_portraits(stage_dir, &retargeted.survivor, portraits) {
                    report.errors.push(tr_fmt(
                        self.lang,
                        TrKey::ConvErrFailedTemplate,
                        &[("error", &e)],
                    ));
                    return report;
                }
            }
        }

        // 3. Export SMDs and QCs
        if is_canceled(cancel_flag) {
            report
                .errors
                .push(tr(self.lang, TrKey::ConvErrCanceled).to_owned());
            return report;
        }
        report_step(
            tr(self.lang, TrKey::ConvStageExport),
            40,
            tr(self.lang, TrKey::ConvMsgWritingSmdQc).to_owned(),
        );

        let split_for_studio = resolved_compiler
            .as_ref()
            .map(|c| !c.is_neko_mdl)
            .unwrap_or(true);
        let manifest = match SmdWriter::export_all(
            &retargeted,
            src_dir,
            &shared_materials.material_safe_names,
            split_for_studio,
            options.enable_outline,
            options.outline_width_inches,
        ) {
            Ok(m) => m,
            Err(e) => {
                report.errors.push(tr_fmt(
                    self.lang,
                    TrKey::ConvErrFailedTemplate,
                    &[("error", &e.to_string())],
                ));
                return report;
            }
        };
        if let Err(e) = VmtGenerator::write_derived_material_vmts(
            &mat_out_dir,
            &manifest.derived_material_aliases,
            &shared_materials.base_material_vmts,
        ) {
            report.errors.push(tr_fmt(
                self.lang,
                TrKey::ConvErrFailedTemplate,
                &[("error", &e.to_string())],
            ));
            return report;
        }
        report.warnings.extend(manifest.warnings.clone());
        report.exported_triangle_count = manifest.total_exported_triangles;
        report.exported_mesh_chunks = manifest.always_visible_chunks.len()
            + usize::from(manifest.head_flex_smd.is_some());
        report.exported_bodygroups = manifest.bodygroups.len();

        let qc_res = match QcGenerator::generate_with_companion_and_shim(
            &retargeted,
            &manifest,
            options,
            src_dir,
            &shared_materials.material_sub_dir,
        ) {
            Ok(q) => q,
            Err(e) => {
                report.errors.push(tr_fmt(
                    self.lang,
                    TrKey::ConvErrFailedTemplate,
                    &[("error", &e.to_string())],
                ));
                return report;
            }
        };
        report.jiggle_bone_count = qc_res.jiggle_count;

        // 4. Compile survivor + proportions companion + shim + v_arms models (or skip in dry-run)
        if options.skip_compile {
            report.skipped_compile = true;
            report_step(
                tr(self.lang, TrKey::ConvStageCompile),
                75,
                tr(self.lang, TrKey::ConvMsgSkippingCompile).to_owned(),
            );
        } else {
            let Some(compiler) = resolved_compiler.as_ref() else {
                report
                    .errors
                    .push(tr(self.lang, TrKey::ConvErrNoValidCompiler).to_owned());
                return report;
            };
            if is_canceled(cancel_flag) {
                report
                    .errors
                    .push(tr(self.lang, TrKey::ConvErrCanceled).to_owned());
                return report;
            }
            let compiler_name = compiler
                .compiler_path
                .file_name()
                .and_then(|n| n.to_str())
                .unwrap_or("compiler");
            report_step(
                tr(self.lang, TrKey::ConvStageCompile),
                62,
                tr_fmt(
                    self.lang,
                    TrKey::ConvMsgCompilingSurvivor,
                    &[("compiler", compiler_name)],
                ),
            );

            let mut expected_rel_paths = vec![retargeted.survivor.model_path.to_owned()];
            if let Some(ref p) = qc_res.proportions_model_rel_path {
                expected_rel_paths.push(p.clone());
            }
            if let Some(ref s) = qc_res.proportions_shim_model_rel_path {
                expected_rel_paths.push(s.clone());
            }
            if qc_res.viewmodel_qc_path.is_some() {
                expected_rel_paths.push(retargeted.survivor.v_arms_model_path.to_owned());
            }

            if let Err(e) = ModelCompiler::prepare_sandbox_directory(
                sandbox_dir,
                env.l4d2_root_path.as_deref().unwrap_or_default(),
                expected_rel_paths,
            ) {
                report.errors.push(tr_fmt(
                    self.lang,
                    TrKey::ConvErrFailedTemplate,
                    &[("error", &e.to_string())],
                ));
                return report;
            }

            let mut log_aggregate = String::with_capacity(8192);

            if let (Some(prop_qc), Some(prop_rel)) = (
                qc_res.proportions_qc_path.as_ref(),
                qc_res.proportions_model_rel_path.as_deref(),
            ) {
                let prop_compile = ModelCompiler::compile_qc(
                    &compiler.compiler_path,
                    prop_qc,
                    sandbox_dir,
                    prop_rel,
                    false,
                    DEFAULT_COMPILE_TIMEOUT_MS,
                    cancel_flag,
                    false,
                );
                log_aggregate.push_str("=== Proportions Companion MDL Compile ===\n");
                log_aggregate.push_str(&prop_compile.log);
                log_aggregate.push('\n');
                if !prop_compile.success {
                    report.compiler_log = log_aggregate;
                    report.errors.push(tr_fmt(
                        self.lang,
                        TrKey::ConvErrPropCompileFailed,
                        &[(
                            "error",
                            prop_compile
                                .error_message
                                .as_deref()
                                .unwrap_or(tr(self.lang, TrKey::ConvErrUnknownFailure)),
                        )],
                    ));
                    return report;
                }
            }

            if let (Some(shim_qc), Some(shim_rel)) = (
                qc_res.proportions_shim_qc_path.as_ref(),
                qc_res.proportions_shim_model_rel_path.as_deref(),
            ) {
                let shim_compile = ModelCompiler::compile_qc(
                    &compiler.compiler_path,
                    shim_qc,
                    sandbox_dir,
                    shim_rel,
                    false,
                    DEFAULT_COMPILE_TIMEOUT_MS,
                    cancel_flag,
                    false,
                );
                log_aggregate.push_str("=== Proportions Depth-1 Shim MDL Compile ===\n");
                log_aggregate.push_str(&shim_compile.log);
                log_aggregate.push('\n');
                if !shim_compile.success {
                    report.compiler_log = log_aggregate;
                    report.errors.push(tr_fmt(
                        self.lang,
                        TrKey::ConvErrShimCompileFailed,
                        &[(
                            "error",
                            shim_compile
                                .error_message
                                .as_deref()
                                .unwrap_or(tr(self.lang, TrKey::ConvErrUnknownFailure)),
                        )],
                    ));
                    return report;
                }
            }

            let main_compile = ModelCompiler::compile_qc(
                &compiler.compiler_path,
                &qc_res.main_qc_path,
                sandbox_dir,
                retargeted.survivor.model_path,
                true,
                DEFAULT_COMPILE_TIMEOUT_MS,
                cancel_flag,
                true,
            );
            log_aggregate.push_str("=== Survivor Model Compile ===\n");
            log_aggregate.push_str(&main_compile.log);
            log_aggregate.push('\n');
            if !main_compile.success {
                report.compiler_log = log_aggregate;
                report.errors.push(tr_fmt(
                    self.lang,
                    TrKey::ConvErrMainCompileFailed,
                    &[(
                        "error",
                        main_compile
                            .error_message
                            .as_deref()
                            .unwrap_or(tr(self.lang, TrKey::ConvErrUnknownFailure)),
                    )],
                ));
                return report;
            }

            let mut vm_compiled = false;
            if let Some(vm_qc) = qc_res.viewmodel_qc_path.as_ref() {
                report_step(
                    tr(self.lang, TrKey::ConvStageCompile),
                    78,
                    tr(self.lang, TrKey::ConvMsgCompilingViewmodel).to_owned(),
                );
                let vm_compile = ModelCompiler::compile_qc(
                    &compiler.compiler_path,
                    vm_qc,
                    sandbox_dir,
                    retargeted.survivor.v_arms_model_path,
                    false,
                    DEFAULT_COMPILE_TIMEOUT_MS,
                    cancel_flag,
                    true,
                );
                log_aggregate.push_str("=== Viewmodel Arms Compile ===\n");
                log_aggregate.push_str(&vm_compile.log);
                log_aggregate.push('\n');
                if vm_compile.success {
                    vm_compiled = true;
                } else {
                    report.warnings.push(tr_fmt(
                        self.lang,
                        TrKey::ConvWarnVmCompileFailed,
                        &[(
                            "error",
                            vm_compile
                                .error_message
                                .as_deref()
                                .unwrap_or(tr(self.lang, TrKey::ConvErrUnknownFailure)),
                        )],
                    ));
                }
            }

            report.generated_first_person_arms = vm_compiled;
            report.compiler_log = log_aggregate;

            // 5. Copy compiled models from sandbox into VPK staging directory
            if let Err(e) =
                copy_directory_recursive(&sandbox_dir.join("models"), &stage_dir.join("models"))
            {
                report.errors.push(tr_fmt(
                    self.lang,
                    TrKey::ConvErrFailedTemplate,
                    &[("error", &e.to_string())],
                ));
                return report;
            }
        }

        // 5b. Optional preset or custom-folder voice pack bundling
        let mut voice_bundled = false;
        if options.embed_voice_in_vpk {
            let surv_display = retargeted.survivor.display_name;
            match options.voice_selection() {
                VoiceSelection::Original => {}
                VoiceSelection::Preset(preset_id) => {
                    let preset_str = preset_id.as_str();
                    report_step(
                        tr(self.lang, TrKey::ConvStageVoice),
                        86,
                        tr_fmt(
                            self.lang,
                            TrKey::ConvMsgBundlingVoicePack,
                            &[("preset", preset_str), ("survivor", surv_display)],
                        ),
                    );

                    match resolve_voice_pack_zip(
                        options.target_survivor,
                        preset_id,
                        options.voice_pack_zip_override.as_deref(),
                        options.voice_cache_dir_override.as_deref(),
                        options.verify_voice_pack_hash,
                    ) {
                        VoicePackResolveOutcome::Resolved(resolved) => {
                            let build_opts = VoicePackBuildOptions::default();
                            match stage_voice_pack_into_directory(
                                stage_dir,
                                &resolved.pack_zip_bytes,
                                options.target_survivor,
                                preset_id,
                                &build_opts,
                            ) {
                                Ok(staged) => {
                                    report.voice_preset_bundled = Some(preset_id);
                                    report.bundled_voice_clip_count = staged.clip_count;
                                    voice_bundled = true;
                                }
                                Err(e) => {
                                    report.warnings.push(tr_fmt(
                                        self.lang,
                                        TrKey::ConvWarnVoicePackBuildFailed,
                                        &[
                                            ("preset", preset_str),
                                            ("survivor", surv_display),
                                            ("error", &e.to_string()),
                                        ],
                                    ));
                                }
                            }
                        }
                        VoicePackResolveOutcome::MissingCache {
                            expected_path,
                            download_url,
                        } => {
                            report.warnings.push(tr_fmt(
                                self.lang,
                                TrKey::ConvWarnVoicePackMissingCache,
                                &[
                                    ("preset", preset_str),
                                    ("survivor", surv_display),
                                    ("path", &expected_path.display().to_string()),
                                    ("url", &download_url),
                                ],
                            ));
                        }
                        VoicePackResolveOutcome::InvalidCache { path, error } => {
                            report.warnings.push(tr_fmt(
                                self.lang,
                                TrKey::ConvWarnVoicePackInvalidCache,
                                &[("path", &path.display().to_string()), ("error", &error)],
                            ));
                        }
                        VoicePackResolveOutcome::NotInCatalog { .. } => {
                            report.warnings.push(tr_fmt(
                                self.lang,
                                TrKey::ConvWarnVoicePackMissingCache,
                                &[
                                    ("preset", preset_str),
                                    ("survivor", surv_display),
                                    ("path", "<catalog>"),
                                    ("url", ""),
                                ],
                            ));
                        }
                    }
                }
                VoiceSelection::CustomFolder(custom_dir) => {
                    let path_display = custom_dir.display().to_string();
                    report_step(
                        tr(self.lang, TrKey::ConvStageVoice),
                        86,
                        tr_fmt(
                            self.lang,
                            TrKey::ConvMsgBundlingCustomVoiceFolder,
                            &[("path", &path_display), ("survivor", surv_display)],
                        ),
                    );

                    let build_opts = VoicePackBuildOptions::default();
                    match stage_custom_voice_folder_into_directory(
                        stage_dir,
                        &custom_dir,
                        options.target_survivor,
                        &build_opts,
                    ) {
                        Ok((_scan, staged)) => {
                            report.custom_voice_dir_bundled = Some(path_display);
                            report.bundled_voice_clip_count = staged.clip_count;
                            voice_bundled = true;
                        }
                        Err(e) => {
                            report.errors.push(tr_fmt(
                                self.lang,
                                TrKey::ConvErrCustomVoiceFolderFailed,
                                &[
                                    ("survivor", surv_display),
                                    ("path", &path_display),
                                    ("error", &e.to_string()),
                                ],
                            ));
                            return report;
                        }
                    }
                }
            }
        }

        // 6. Write addoninfo.txt, addonimage.jpg, and pack .vpk
        if is_canceled(cancel_flag) {
            report
                .errors
                .push(tr(self.lang, TrKey::ConvErrCanceled).to_owned());
            return report;
        }
        let vpk_file_label = output_vpk_path
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("addon.vpk");
        report_step(
            tr(self.lang, TrKey::ConvStagePack),
            92,
            tr_fmt(
                self.lang,
                TrKey::ConvMsgPackingVpk,
                &[("file", vpk_file_label)],
            ),
        );

        let mut addon_info =
            VmtGenerator::generate_addon_info(options, avatar_name, retargeted.survivor.display_name);
        if voice_bundled {
            addon_info = inject_sound_content_flag(&addon_info);
        }
        if let Err(e) = fs::write(stage_dir.join("addoninfo.txt"), addon_info.as_bytes()) {
            report.errors.push(tr_fmt(
                self.lang,
                TrKey::ConvErrFailedTemplate,
                &[("error", &e.to_string())],
            ));
            return report;
        }

        let addon_image_jpg = match shared_vgui {
            Some(vgui) => vgui.addon_image_jpg.clone(),
            None => {
                let usable = self.resolve_usable_portrait_bytes(
                    evaluated_scene,
                    options,
                    &mut report.warnings,
                );
                VtfWriter::create_addon_image_jpg(usable.as_deref(), 256, 256, 90)
            }
        };
        if let Err(e) = fs::write(stage_dir.join("addonimage.jpg"), &addon_image_jpg) {
            report.errors.push(tr_fmt(
                self.lang,
                TrKey::ConvErrFailedTemplate,
                &[("error", &e.to_string())],
            ));
            return report;
        }

        if let Err(e) = VpkWriter::write_from_directory(stage_dir, output_vpk_path) {
            report.errors.push(tr_fmt(
                self.lang,
                TrKey::ConvErrFailedTemplate,
                &[("error", &e.to_string())],
            ));
            return report;
        }

        report.success = true;
        report_step(
            tr(self.lang, TrKey::ConvStageDone),
            100,
            tr_fmt(
                self.lang,
                TrKey::ConvMsgCreatedVpk,
                &[("file", vpk_file_label)],
            ),
        );
        report
    }

    #[allow(clippy::too_many_arguments)]
    fn encode_material_vtf(
        &self,
        mat: &AvatarMaterial,
        max_dim: usize,
        compress: bool,
        is_explicit_opaque: bool,
        bake_alpha_into_fallback: bool,
        require_alpha_channel: bool,
        warnings: &mut Vec<String>,
    ) -> (VtfEncodeResult, bool) {
        if let Some(tex) = mat
            .main_texture
            .as_ref()
            .filter(|t| !t.encoded_bytes.is_empty())
        {
            let opts = VtfEncodeOptions {
                max_dimension: max_dim,
                compress,
                force_opaque_alpha: is_explicit_opaque,
                apply_highlight_roll_off: true,
                require_alpha_channel,
                ..Default::default()
            };
            match VtfWriter::encode_from_image_bytes(&tex.encoded_bytes, &opts) {
                Ok(res) => return (res, true),
                Err(err) => {
                    warnings.push(tr_fmt(
                        self.lang,
                        TrKey::ConvWarnTextureDecodeFailed,
                        &[("material", &mat.name), ("error", &err)],
                    ));
                }
            }
        }
        (
            encode_base_color_fallback(
                mat.base_color,
                mat.has_explicit_unity_material,
                bake_alpha_into_fallback,
            ),
            false,
        )
    }

    fn resolve_usable_portrait_bytes(
        &self,
        scene: &AvatarScene,
        options: &ConvertOptions,
        warnings: &mut Vec<String>,
    ) -> Option<Vec<u8>> {
        let mut usable: Option<Vec<u8>> = None;
        if let Some(bytes) = options
            .custom_vgui_portrait_bytes
            .as_ref()
            .filter(|b| !b.is_empty())
        {
            usable = Some(bytes.clone());
        } else if let Some(path) = options
            .custom_vgui_portrait_path
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty())
        {
            if let Ok(b) = fs::read(path) {
                if !b.is_empty() {
                    usable = Some(b);
                }
            }
        } else if options.portrait_settings.source_mode == PortraitSourceMode::LocalImage {
            if let Some(path) = options
                .portrait_settings
                .local_image_path
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
            {
                if let Ok(b) = fs::read(path) {
                    if !b.is_empty() {
                        usable = Some(b);
                    }
                }
            }
        } else if let Some(thumb) = scene
            .thumbnail_image_bytes
            .as_ref()
            .filter(|b| !b.is_empty())
        {
            usable = Some(thumb.clone());
        }

        if let Some(ref bytes) = usable {
            if let Err(err) = VtfWriter::decode_to_rgba(bytes) {
                warnings.push(tr_fmt(
                    self.lang,
                    TrKey::ConvWarnPortraitDecodeFailed,
                    &[("error", &err)],
                ));
                return None;
            }
        }
        usable
    }

    fn resolve_usable_panel_portrait_bytes(
        &self,
        options: &ConvertOptions,
        warnings: &mut Vec<String>,
    ) -> Option<Vec<u8>> {
        let mut panel: Option<Vec<u8>> = None;
        if let Some(bytes) = options
            .custom_vgui_panel_portrait_bytes
            .as_ref()
            .filter(|b| !b.is_empty())
        {
            panel = Some(bytes.clone());
        } else if let Some(path) = options
            .custom_vgui_panel_portrait_path
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty())
        {
            if let Ok(b) = fs::read(path) {
                if !b.is_empty() {
                    panel = Some(b);
                }
            }
        } else if options.portrait_settings.use_custom_panel_image {
            if let Some(path) = options
                .portrait_settings
                .custom_panel_image_path
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
            {
                if let Ok(b) = fs::read(path) {
                    if !b.is_empty() {
                        panel = Some(b);
                    }
                }
            }
        }

        if let Some(ref bytes) = panel {
            if let Err(err) = VtfWriter::decode_to_rgba(bytes) {
                warnings.push(tr_fmt(
                    self.lang,
                    TrKey::ConvWarnPortraitDecodeFailed,
                    &[("error", &err)],
                ));
                return None;
            }
        }
        panel
    }

    fn resolve_usable_incap_portrait_bytes(
        &self,
        options: &ConvertOptions,
        warnings: &mut Vec<String>,
    ) -> Option<Vec<u8>> {
        let mut incap: Option<Vec<u8>> = None;
        if let Some(bytes) = options
            .custom_vgui_incap_portrait_bytes
            .as_ref()
            .filter(|b| !b.is_empty())
        {
            incap = Some(bytes.clone());
        } else if let Some(path) = options
            .custom_vgui_incap_portrait_path
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty())
        {
            if let Ok(b) = fs::read(path) {
                if !b.is_empty() {
                    incap = Some(b);
                }
            }
        } else if options.portrait_settings.use_custom_incap_image {
            if let Some(path) = options
                .portrait_settings
                .custom_incap_image_path
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
            {
                if let Ok(b) = fs::read(path) {
                    if !b.is_empty() {
                        incap = Some(b);
                    }
                }
            }
        }

        if let Some(ref bytes) = incap {
            if let Err(err) = VtfWriter::decode_to_rgba(bytes) {
                warnings.push(tr_fmt(
                    self.lang,
                    TrKey::ConvWarnIncapPortraitDecodeFailed,
                    &[("error", &err)],
                ));
                return None;
            }
        }
        incap
    }
}

fn is_canceled(cancel_flag: Option<&AtomicBool>) -> bool {
    cancel_flag.is_some_and(|f| f.load(Ordering::Relaxed))
}

fn absolute_path(p: &Path) -> PathBuf {
    if p.is_absolute() {
        p.to_path_buf()
    } else {
        std::env::current_dir()
            .map(|cwd| cwd.join(p))
            .unwrap_or_else(|_| p.to_path_buf())
    }
}

fn resolve_working_directory(override_dir: Option<&str>, prefix: &str) -> (PathBuf, bool) {
    if let Some(dir) = override_dir.map(str::trim).filter(|s| !s.is_empty()) {
        (absolute_path(Path::new(dir)), false)
    } else {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        let seq = UNIQUE_WORK_DIR_COUNTER.fetch_add(1, Ordering::Relaxed);
        let pid = std::process::id();
        let name = format!("{prefix}_{pid}_{nanos:x}_{seq}");
        (std::env::temp_dir().join(name), true)
    }
}

fn with_dx90_vtx_extension(mdl_path: &Path) -> PathBuf {
    let mut os = mdl_path.with_extension("").into_os_string();
    os.push(".dx90.vtx");
    PathBuf::from(os)
}

fn compute_retargeted_budgets(retargeted: &RetargetedModel) -> (usize, usize, usize) {
    let total_tris: usize = retargeted
        .mesh_parts
        .iter()
        .map(|p| p.vertices.len() / 3)
        .sum();

    let mut max_bg_verts = 0usize;
    let mut grouped_verts: HashMap<(String, i32), usize> = HashMap::new();
    let mut ungrouped_count = 0usize;
    let mut distinct_groups: HashSet<String> = HashSet::new();

    for p in &retargeted.mesh_parts {
        if p.export_mode != PartExportMode::BodygroupToggle {
            continue;
        }
        let grp = p
            .bodygroup_group
            .as_deref()
            .map(str::trim)
            .unwrap_or("");
        if grp.is_empty() {
            ungrouped_count += 1;
            max_bg_verts = max_bg_verts.max(p.vertices.len());
        } else {
            let key_grp = grp.to_ascii_lowercase();
            distinct_groups.insert(key_grp.clone());
            let opt = p.bodygroup_option_index.clamp(1, 8);
            *grouped_verts.entry((key_grp, opt)).or_insert(0) += p.vertices.len();
        }
    }
    for v in grouped_verts.values() {
        max_bg_verts = max_bg_verts.max(*v);
    }

    let bg_count = ungrouped_count + distinct_groups.len();
    let always_tris: usize = retargeted
        .mesh_parts
        .iter()
        .filter(|p| p.export_mode == PartExportMode::AlwaysVisible)
        .map(|p| p.vertices.len() / 3)
        .sum();
    let tris_per_chunk = (SmdWriter::STUDIO_MDL_MAX_VERTICES_PER_CHUNK / 3).max(1);
    let est_studio_chunks = always_tris.div_ceil(tris_per_chunk).max(1);

    (total_tris, max_bg_verts, est_studio_chunks + bg_count)
}

fn encode_base_color_fallback(
    base_color: Vec4,
    has_explicit_unity_material: bool,
    bake_alpha_into_vtf: bool,
) -> VtfEncodeResult {
    let mut r = (base_color.x * 255.0).round().clamp(0.0, 255.0) as u8;
    let mut g = (base_color.y * 255.0).round().clamp(0.0, 255.0) as u8;
    let mut b = (base_color.z * 255.0).round().clamp(0.0, 255.0) as u8;
    let a = if !bake_alpha_into_vtf {
        255u8
    } else if base_color.w <= 0.005 {
        if has_explicit_unity_material {
            (base_color.w.max(0.08) * 255.0).round().clamp(1.0, 255.0) as u8
        } else {
            255u8
        }
    } else {
        (base_color.w * 255.0).round().clamp(1.0, 255.0) as u8
    };

    if !has_explicit_unity_material && r == 0 && g == 0 && b == 0 {
        r = 210;
        g = 210;
        b = 210;
    }

    VtfWriter::encode_solid_color(r, g, b, a, 16, true)
}

fn compute_material_vtf_cache_key(
    mat: &AvatarMaterial,
    max_dimension: usize,
    compress: bool,
    is_explicit_opaque: bool,
    bake_alpha_into_fallback: bool,
    require_alpha_channel: bool,
) -> String {
    if let Some(tex) = mat
        .main_texture
        .as_ref()
        .filter(|t| !t.encoded_bytes.is_empty())
    {
        let digest = Sha256::digest(&tex.encoded_bytes);
        let mut hex = String::with_capacity(digest.len() * 2);
        for b in digest {
            use std::fmt::Write as _;
            let _ = write!(&mut hex, "{b:02X}");
        }
        return format!(
            "TEX|{hex}|{max_dimension}|{}|{}|{}",
            u8::from(compress),
            u8::from(is_explicit_opaque),
            u8::from(require_alpha_channel)
        );
    }

    format!(
        "SOLID|{:.4},{:.4},{:.4},{:.4}|{}|{}",
        mat.base_color.x,
        mat.base_color.y,
        mat.base_color.z,
        mat.base_color.w,
        u8::from(mat.has_explicit_unity_material),
        u8::from(bake_alpha_into_fallback)
    )
}

fn write_vgui_portraits(
    stage_dir: &Path,
    surv: &SurvivorTemplateInfo,
    portraits: &SharedVguiPortraits,
) -> Result<(), String> {
    let vgui_dir = stage_dir.join("materials").join("vgui");
    fs::create_dir_all(&vgui_dir).map_err(|e| e.to_string())?;

    let write_icon = |icon_name: &str, vtf_bytes: &[u8]| -> Result<(), String> {
        fs::write(vgui_dir.join(format!("{icon_name}.vtf")), vtf_bytes)
            .map_err(|e| e.to_string())?;
        let vmt = VmtGenerator::generate_vgui_vmt(&format!("vgui/{icon_name}"));
        fs::write(vgui_dir.join(format!("{icon_name}.vmt")), vmt.as_bytes())
            .map_err(|e| e.to_string())
    };

    write_icon(surv.vgui_panel_name, &portraits.panel_vtf)?;
    write_icon(surv.vgui_incap_name, &portraits.incap_vtf)?;
    write_icon(surv.vgui_lobby_name, &portraits.lobby_vtf)?;
    write_icon(surv.vgui_select_name, &portraits.select_vtf)?;
    Ok(())
}

fn build_live_prop_signature(o: &ConvertOptions) -> String {
    use std::fmt::Write as _;
    let mut sb = String::with_capacity(256);
    let _ = write!(
        &mut sb,
        "{:?}|{}|{}|{:.4}|{:.4}|{:.3}|{:.4},{:.4},{:.4}|{}|{}|{}|{:.3}|",
        o.target_survivor,
        o.match_reference_height,
        o.uniform_median_survivor_height,
        o.height_scale,
        o.ground_offset_inches,
        o.arm_fold_angle_deg,
        o.weapon_hand_offset.x,
        o.weapon_hand_offset.y,
        o.weapon_hand_offset.z,
        o.max_bone_count,
        o.max_jiggle_bone_count,
        o.enable_jiggle_bones,
        o.jiggle_cone_angle_deg,
    );
    for (k, v) in &o.phys_bone_chain_overrides {
        let _ = write!(&mut sb, "{k}={};", u8::from(*v));
    }
    sb
}

fn build_live_geometry_signature(o: &ConvertOptions) -> String {
    use std::fmt::Write as _;
    let mut sb = String::with_capacity(512);
    sb.push_str(&build_live_prop_signature(o));
    let _ = write!(
        &mut sb,
        "||{}|{}|{:.4}|{:.3}|{:.3}|{}|",
        o.skirt_thigh_blend,
        o.enable_outline,
        o.outline_width_inches,
        o.jiggle_stiffness,
        o.jiggle_damping,
        o.model_namespace,
    );
    for (k, v) in &o.part_modes {
        let _ = write!(&mut sb, "{k}:{:?};", v);
    }
    sb.push('|');
    for (k, v) in &o.part_bodygroup_groups {
        let _ = write!(&mut sb, "{k}:{v};");
    }
    sb.push('|');
    for (k, v) in &o.part_bodygroup_options {
        let _ = write!(&mut sb, "{k}:{v};");
    }
    sb.push('|');
    for (k, v) in &o.bodygroup_include_blank_overrides {
        let _ = write!(&mut sb, "{k}:{};", u8::from(*v));
    }
    sb
}

fn build_live_viewmodel_arms_signature(o: &ConvertOptions) -> String {
    use std::fmt::Write as _;
    let mut sb = String::with_capacity(256);
    let _ = write!(
        &mut sb,
        "{:?}|{}|{}|{}|{:.4}|{:.3}|{}|",
        o.target_survivor,
        o.generate_first_person_arms,
        o.match_reference_height,
        o.uniform_median_survivor_height,
        o.height_scale,
        o.arm_fold_angle_deg,
        o.model_namespace,
    );
    for (k, v) in &o.first_person_arm_part_overrides {
        let _ = write!(&mut sb, "{k}={};", u8::from(*v));
    }
    sb.push('|');
    for (k, v) in &o.part_modes {
        let _ = write!(&mut sb, "{k}:{:?};", v);
    }
    sb
}

fn build_preview_data(avatar_name: &str, retargeted: RetargetedModel) -> AvatarPreviewData {
    let mut visible_min = Vec3::splat(f32::INFINITY);
    let mut visible_max = Vec3::splat(f32::NEG_INFINITY);
    let mut all_min = Vec3::splat(f32::INFINITY);
    let mut all_max = Vec3::splat(f32::NEG_INFINITY);
    let mut total_tris = 0usize;

    let mut preview_parts: Vec<PreviewMeshPart> = Vec::with_capacity(retargeted.mesh_parts.len());
    for part in &retargeted.mesh_parts {
        let include_in_visible_bounds =
            part.default_active && part.export_mode != PartExportMode::Hidden;
        let p_part = build_preview_mesh_part(part, 1);
        for v in &p_part.vertices {
            all_min = all_min.min(v.position);
            all_max = all_max.max(v.position);
            if include_in_visible_bounds {
                visible_min = visible_min.min(v.position);
                visible_max = visible_max.max(v.position);
            }
        }
        total_tris += p_part.triangle_count();
        preview_parts.push(p_part);
    }

    let mut bounds_min = if visible_min.x.is_finite() {
        visible_min
    } else {
        all_min
    };
    let mut bounds_max = if visible_max.x.is_finite() {
        visible_max
    } else {
        all_max
    };
    if !bounds_min.x.is_finite() {
        bounds_min = Vec3::ZERO;
        bounds_max = Vec3::new(16.0, 16.0, 64.0);
    }

    let ref_count = retargeted.reference_skeleton.len();
    let bones: Vec<PreviewBone> = retargeted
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

    let reference_bones: Vec<PreviewBone> = retargeted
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

    let materials = build_preview_materials(&retargeted.materials);
    let viewmodel_arms_part = retargeted
        .viewmodel_arms_mesh
        .as_ref()
        .map(|m| build_preview_mesh_part(m, 1));
    let warnings = retargeted.warnings.clone();

    AvatarPreviewData {
        avatar_name: avatar_name.to_owned(),
        target_survivor: retargeted.survivor.kind,
        parts: preview_parts,
        viewmodel_arms_part,
        bones,
        reference_bones,
        materials,
        bounds_min,
        bounds_max,
        original_bone_count: retargeted.original_bone_count,
        final_bone_count: retargeted.proportion_skeleton.len(),
        total_triangles: total_tris,
        auto_arm_fold_applied_deg: retargeted.auto_arm_fold_applied_deg,
        auto_ground_offset_inches: retargeted.auto_ground_offset_inches,
        auto_height_scale_applied: retargeted.auto_height_scale_applied,
        use_linear_blend_skinning: false,
        is_compiled_mdl_preview: false,
        compiled_vpk_path: None,
        compiled_mdl_relative_path: None,
        compiled_mdl_bones: None,
        compiled_mdl_archive: None,
        proportion_predelta_map: None,
        retargeted_model: Some(retargeted),
        warnings,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::audio::voice_pack_builder::VoiceClipInput;
    use crate::audio::wav_vdat::WavVdatCodec;
    use crate::compiler::converter_vpk::{
        build_standalone_voice_vpk, build_standalone_voice_vpk_from_clips,
        MAX_ADDON_VPK_FILE_NAME_BYTES,
    };
    use crate::diagnostics::environment_doctor::VpkDirectoryReader;
    use crate::models::{
        AvatarBone, AvatarMeshPart, AvatarSubMesh, AvatarVertex, BoneWeight4, VoicePresetId,
    };
    use glam::{Mat4, Vec2};
    use std::io::Write as _;
    use zip::write::SimpleFileOptions;
    use zip::ZipWriter;

    fn make_temp_test_dir(tag: &str) -> PathBuf {
        let (dir, _) = resolve_working_directory(None, &format!("manikin_conv_test_{tag}"));
        fs::create_dir_all(&dir).expect("create test temp dir");
        dir
    }

    fn make_minimal_humanoid_scene(name: &str) -> AvatarScene {
        let mut scene = AvatarScene {
            name: name.to_owned(),
            source_path: "/tmp/test_avatar".to_owned(),
            source_format: "ManikinBaked".to_owned(),
            ..Default::default()
        };

        let bone_specs: &[(i32, i32, &str, HumanoidBone, Vec3)] = &[
            (0, -1, "Hips", HumanoidBone::Hips, Vec3::new(0.0, 0.90, 0.0)),
            (1, 0, "Spine", HumanoidBone::Spine, Vec3::new(0.0, 1.05, 0.0)),
            (2, 1, "Chest", HumanoidBone::Chest, Vec3::new(0.0, 1.25, 0.0)),
            (3, 2, "Neck", HumanoidBone::Neck, Vec3::new(0.0, 1.42, 0.0)),
            (4, 3, "Head", HumanoidBone::Head, Vec3::new(0.0, 1.55, 0.0)),
            (5, 0, "LeftUpperLeg", HumanoidBone::LeftUpperLeg, Vec3::new(0.10, 0.85, 0.0)),
            (6, 5, "LeftLowerLeg", HumanoidBone::LeftLowerLeg, Vec3::new(0.10, 0.45, 0.0)),
            (7, 6, "LeftFoot", HumanoidBone::LeftFoot, Vec3::new(0.10, 0.05, 0.0)),
            (8, 0, "RightUpperLeg", HumanoidBone::RightUpperLeg, Vec3::new(-0.10, 0.85, 0.0)),
            (9, 8, "RightLowerLeg", HumanoidBone::RightLowerLeg, Vec3::new(-0.10, 0.45, 0.0)),
            (10, 9, "RightFoot", HumanoidBone::RightFoot, Vec3::new(-0.10, 0.05, 0.0)),
            (11, 2, "LeftUpperArm", HumanoidBone::LeftUpperArm, Vec3::new(0.20, 1.35, 0.0)),
            (12, 11, "LeftLowerArm", HumanoidBone::LeftLowerArm, Vec3::new(0.42, 1.35, 0.0)),
            (13, 12, "LeftHand", HumanoidBone::LeftHand, Vec3::new(0.62, 1.35, 0.0)),
            (14, 2, "RightUpperArm", HumanoidBone::RightUpperArm, Vec3::new(-0.20, 1.35, 0.0)),
            (15, 14, "RightLowerArm", HumanoidBone::RightLowerArm, Vec3::new(-0.42, 1.35, 0.0)),
            (16, 15, "RightHand", HumanoidBone::RightHand, Vec3::new(-0.62, 1.35, 0.0)),
        ];

        for &(id, parent_id, bname, role, pos) in bone_specs {
            scene.bones.push(AvatarBone {
                index: id,
                parent_index: parent_id,
                name: bname.to_owned(),
                humanoid_role: role,
                local_position: pos,
                world_matrix: Mat4::from_translation(pos),
                ..Default::default()
            });
        }

        scene.materials.push(AvatarMaterial {
            index: 0,
            name: "BodyMat".to_owned(),
            base_color: Vec4::new(0.9, 0.8, 0.75, 1.0),
            ..Default::default()
        });

        let v = |pos: Vec3| AvatarVertex {
            position: pos,
            normal: Vec3::Z,
            uv: Vec2::new(0.5, 0.5),
            weights: BoneWeight4 {
                bone0: 2,
                weight0: 1.0,
                ..Default::default()
            },
        };

        scene.mesh_parts.push(AvatarMeshPart {
            name: "Body".to_owned(),
            default_active: true,
            vertices: vec![
                v(Vec3::new(-0.15, 0.0, 0.0)),
                v(Vec3::new(0.15, 0.0, 0.0)),
                v(Vec3::new(0.0, 1.60, 0.05)),
            ],
            sub_meshes: vec![AvatarSubMesh {
                material_index: 0,
                start_vertex: 0,
                vertex_count: 3,
            }],
            ..Default::default()
        });

        scene
    }

    fn make_synthetic_pcm16_wav() -> Vec<u8> {
        let samples = vec![0.15f32, -0.15, 0.08, -0.08, 0.0, 0.0, 0.04, -0.04];
        WavVdatCodec::encode_pcm16_mono_wav(&samples, 44100, None, None).0
    }

    fn make_synthetic_voice_pack_zip(clip_names: &[&str]) -> Vec<u8> {
        let wav = make_synthetic_pcm16_wav();
        let mut buf = std::io::Cursor::new(Vec::new());
        {
            let mut zip = ZipWriter::new(&mut buf);
            let opts = SimpleFileOptions::default();
            for name in clip_names {
                zip.start_file(*name, opts).expect("start zip entry");
                zip.write_all(&wav).expect("write wav into zip");
            }
            zip.finish().expect("finish zip");
        }
        buf.into_inner()
    }

    #[test]
    fn addon_vpk_file_name_respects_60_utf8_byte_budget() {
        let long_cjk = "超长测试作者前缀_非常非常非常长的中文角色名字_Ver2026_FinalEdition";
        let name = build_addon_vpk_file_name(Some(long_cjk), SurvivorId::Rochelle, None);
        assert!(
            name.len() <= MAX_ADDON_VPK_FILE_NAME_BYTES,
            "expected <= 60 UTF-8 bytes, got {} ({name})",
            name.len()
        );
        assert!(name.ends_with("_rochelle.vpk"));

        // Strips legacy prefix & duplicate survivor/codename suffixes
        let cleaned = build_addon_vpk_file_name(
            Some("manikin_zoey_Kikyo_teenangst_8pack.vpk"),
            SurvivorId::Zoey,
            None,
        );
        assert_eq!(cleaned, "Kikyo_zoey.vpk");
    }

    #[test]
    fn update_addon_list_txt_pins_new_vpk_and_strips_legacy_guid_rows() {
        let dir = make_temp_test_dir("addonlist");
        let addon_list = dir.join("addonlist.txt");
        fs::write(
            &addon_list,
            "\"AddonList\"\n{\n\t\"existing_mod.vpk\"\t\t\"1\"\n\t\"manikin_0123456789abcdef0123456789abcdef_zoey.vpk\"\t\t\"1\"\n\t\"Kikyo_zoey.vpk\"\t\t\"0\"\n}\n",
        )
        .unwrap();

        assert!(update_addon_list_txt(&dir, "Kikyo_zoey.vpk"));
        let updated = fs::read_to_string(&addon_list).unwrap();
        assert!(!updated.contains("0123456789abcdef0123456789abcdef"));
        let lines: Vec<&str> = updated.lines().collect();
        assert!(lines[2].contains("\"Kikyo_zoey.vpk\"") && lines[2].contains("\"1\""));
        assert!(updated.contains("\"existing_mod.vpk\""));
        assert_eq!(updated.matches("Kikyo_zoey.vpk").count(), 1);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn inject_sound_content_flag_is_idempotent() {
        let base = "\"AddonInfo\"\n{\n    addonSteamAppID 550\n}\n";
        let once = inject_sound_content_flag(base);
        assert!(once.contains("addonContent_Sound 1"));
        let twice = inject_sound_content_flag(&once);
        assert_eq!(once, twice);
    }

    #[test]
    fn inspect_and_preview_scene_succeeds() {
        let conv = ManikinConverter::new();
        let scene = make_minimal_humanoid_scene("RinTest");
        let inspect = conv.inspect_scene(&scene);
        assert_eq!(inspect.avatar_name, "RinTest");
        assert_eq!(inspect.matched_core_humanoid_bones, 17);
        assert!((inspect.core_bone_match_rate() - 1.0).abs() < 1e-5);
        assert_eq!(inspect.parts.len(), 1);
        assert_eq!(inspect.materials.len(), 1);

        let opts = ConvertOptions::default();
        let preview = conv.prepare_preview_scene(&scene, &opts);
        assert_eq!(preview.avatar_name, "RinTest");
        assert_eq!(preview.parts.len(), 1);
        assert!(!preview.bones.is_empty());

        let diag = conv.preflight_diagnostics(&scene, preview.retargeted_model.as_ref(), &opts, None, None);
        assert!(!diag.items.is_empty());
    }

    #[test]
    fn dry_run_convert_scene_with_voice_pack_produces_complete_vpk() {
        let dir = make_temp_test_dir("dry_run_voice");
        let voice_zip_path = dir.join("soft_loli__teenangst.zip");
        let zip_bytes = make_synthetic_voice_pack_zip(&["hurrah01.wav", "thanks01.wav"]);
        fs::write(&voice_zip_path, &zip_bytes).unwrap();

        let out_vpk = dir.join("RinTest_zoey.vpk");
        let scene = make_minimal_humanoid_scene("RinTest");
        let mut opts = ConvertOptions {
            target_survivor: SurvivorId::Zoey,
            skip_compile: true,
            generate_vgui_icons: true,
            voice_preset_id: VoicePresetId::SoftLoli,
            embed_voice_in_vpk: true,
            voice_pack_zip_override: Some(voice_zip_path.display().to_string()),
            verify_voice_pack_hash: false,
            keep_working_directory: true,
            working_directory_override: Some(dir.join("work").display().to_string()),
            ..Default::default()
        };
        opts.addon_title = "RinTest".to_owned();

        let conv = ManikinConverter::with_language(ResolvedLanguage::En);
        let mut stages = Vec::new();
        let mut cb = |p: ConversionProgress| stages.push(p.stage);
        let report = conv.convert_scene(&scene, &out_vpk, &opts, Some(&mut cb), None);

        assert!(report.success, "errors: {:?}", report.errors);
        assert!(report.skipped_compile);
        assert_eq!(report.voice_preset_bundled, Some(VoicePresetId::SoftLoli));
        assert_eq!(report.bundled_voice_clip_count, 2);
        assert!(out_vpk.is_file());
        assert!(stages.iter().any(|s| s == "Voice"));

        // Verify src SMD + QC were generated
        let src_dir = dir.join("work").join("src");
        assert!(src_dir.join("survivor_teenangst.qc").is_file());

        // Verify VPK entries include materials, VGUI, voice WAVs, sound.cache, voice_manifest.json, addoninfo.txt
        let entries = VpkDirectoryReader::list_entries(&out_vpk).expect("list VPK entries");
        assert!(entries.iter().any(|e| e == "addoninfo.txt"));
        assert!(entries.iter().any(|e| e == "addonimage.jpg"));
        assert!(entries.iter().any(|e| e == "sound/sound.cache"));
        assert!(entries.iter().any(|e| e == "voice_manifest.json"));
        assert!(entries.iter().any(|e| e.ends_with("hurrah01.wav")));
        assert!(entries.iter().any(|e| e.starts_with("materials/vgui/") && e.ends_with(".vtf")));
        assert!(entries.iter().any(|e| e.contains("materials/models/survivors/manikin/") && e.ends_with(".vmt")));

        let addon_info = fs::read_to_string(dir.join("work").join("vpk_stage").join("addoninfo.txt")).unwrap();
        assert!(addon_info.contains("addonContent_Sound 1"));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn convert_roster_exports_multiple_survivors_and_updates_addonlist() {
        let dir = make_temp_test_dir("roster");
        let addons_dir = dir.join("addons");
        fs::create_dir_all(&addons_dir).unwrap();
        fs::write(dir.join("addonlist.txt"), "\"AddonList\"\n{\n}\n").unwrap();

        let scene_a = make_minimal_humanoid_scene("Alice");
        let scene_b = make_minimal_humanoid_scene("Bob");
        let mut opts = ConvertOptions {
            skip_compile: true,
            generate_vgui_icons: false,
            ..Default::default()
        };
        opts.addon_title = String::new();

        let items = vec![
            RosterCompileItem {
                survivor: SurvivorId::Zoey,
                scene: scene_a,
                options: opts.clone(),
                display_name: "Alice".to_owned(),
            },
            RosterCompileItem {
                survivor: SurvivorId::Nick,
                scene: scene_b,
                options: opts,
                display_name: "Bob".to_owned(),
            },
        ];

        let conv = ManikinConverter::new();
        let batch = conv.convert_roster(&items, &addons_dir, false, None, None);
        assert!(batch.all_succeeded(), "errors: {:?}", batch.errors);
        assert_eq!(batch.succeeded_count(), 2);
        assert!(addons_dir.join("Alice_zoey.vpk").is_file());
        assert!(addons_dir.join("Bob_nick.vpk").is_file());

        let addon_list = fs::read_to_string(dir.join("addonlist.txt")).unwrap();
        assert!(addon_list.contains("\"Alice_zoey.vpk\""));
        assert!(addon_list.contains("\"Bob_nick.vpk\""));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn standalone_voice_vpk_from_zip_and_clips() {
        let dir = make_temp_test_dir("standalone_voice");
        let voice_zip_path = dir.join("cold_queen__producer.zip");
        fs::write(
            &voice_zip_path,
            make_synthetic_voice_pack_zip(&["alert01.wav"]),
        )
        .unwrap();

        let vpk1 = dir.join("voice_from_zip.vpk");
        let rep1 = build_standalone_voice_vpk(
            SurvivorId::Rochelle,
            VoicePresetId::CoolGirl,
            &vpk1,
            Some("Cold Queen Rochelle"),
            Some(&voice_zip_path.display().to_string()),
            None,
            false,
            &VoicePackBuildOptions::default(),
            ResolvedLanguage::En,
        );
        assert!(rep1.success, "errors: {:?}", rep1.errors);
        assert_eq!(rep1.clip_count, 1);
        let entries1 = VpkDirectoryReader::list_entries(&vpk1).unwrap();
        assert!(entries1.iter().any(|e| e == "addoninfo.txt"));
        assert!(entries1.iter().any(|e| e == "sound/sound.cache"));
        assert!(entries1.iter().any(|e| e.ends_with("alert01.wav")));

        let vpk2 = dir.join("voice_from_clips.vpk");
        let clips = vec![VoiceClipInput {
            clip_name: "yes01.wav".to_owned(),
            replacement_wav_bytes: make_synthetic_pcm16_wav(),
            vanilla_reference_wav_bytes: None,
        }];
        let rep2 = build_standalone_voice_vpk_from_clips(
            SurvivorId::Zoey,
            VoicePresetId::GenkiGirl,
            &clips,
            &vpk2,
            None,
            &VoicePackBuildOptions::default(),
        );
        assert!(rep2.success, "errors: {:?}", rep2.errors);
        assert_eq!(rep2.clip_count, 1);
        assert!(vpk2.is_file());

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn install_unity_baked_exporter_bridge_writes_script() {
        let dir = make_temp_test_dir("unity_bridge");
        fs::create_dir_all(dir.join("Assets")).unwrap();

        let installed =
            ManikinConverter::install_unity_baked_exporter_bridge(&dir, true).expect("install bridge");
        assert!(installed.is_file());
        assert_eq!(
            installed.file_name().and_then(|n| n.to_str()),
            Some("ManikinBakedExporter.cs")
        );
        let content = fs::read_to_string(&installed).unwrap();
        assert!(content.contains("ManikinBakedExporter"));

        let _ = fs::remove_dir_all(&dir);
    }
}
