//! Source Engine Left 4 Dead 2 survivor `.qc`, companion `$proportiontrick` + depth-1 shim `.qc`,
//! and first-person `v_arms` `.qc` generator.
//!
//! Integrates with `embedded.rs` (8 survivor `.qci` / `.smd` templates) to emit:
//! - `$ModelName`, `$CDMaterials`, facial-flex `$Model "head"` + `$Body` chunks + up to 31 L4N `$BodyGroup`s
//! - Adaptive `$IllumPosition`, `$EyePosition`, `$BBox`, 11+ mandatory `$Attachment`s, 17 `$HBoxSet "L4D"` boxes
//! - 4/5-chain `$IKChain`, 2 `$IKAutoPlayLock`, 4/6 `$PoseParameter`, full-reference `$bonemerge`,
//!   `$JiggleBone` (PhysBone / front-hair / skirt / leg clamping)
//! - Authentic `$Sequence`, Francis/Louis `declare_*.qci`, `$IncludeModel` + BFS depth-1 proportion shim
//! - 11-bone `$CollisionJoints` ragdoll constraints and 1P `v_arms_*.qc`

use std::collections::{HashMap, HashSet};
use std::fmt::Write as _;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use glam::{Mat4, Vec3};

use crate::embedded::{declare_sequences_qci, SurvivorCatalog};
use crate::exporters::smd_writer::{SmdExportManifest, SmdWriter};
use crate::exporters::vta_writer::VtaWriter;
use crate::exporters::RetargetedModel;
use crate::models::{
    AttachmentTemplate, ConvertOptions, PartExportMode, SmdBone, SmdSkeletonParser, SurvivorId,
    SurvivorTemplateInfo,
};
use crate::retarget::viewmodel::is_universal_vm_arm_bone;

/// Result paths and statistics returned by `QcGenerator::generate_with_companion_and_shim`.
#[derive(Debug, Clone)]
pub struct QcGenerationResult {
    pub main_qc_path: PathBuf,
    pub viewmodel_qc_path: Option<PathBuf>,
    pub proportions_qc_path: Option<PathBuf>,
    pub proportions_model_rel_path: Option<String>,
    pub proportions_shim_qc_path: Option<PathBuf>,
    pub proportions_shim_model_rel_path: Option<String>,
    pub jiggle_count: usize,
}

/// Resolved proportion-adaptive `$Attachment` entry.
#[derive(Debug, Clone, PartialEq)]
pub struct ResolvedAttachment {
    pub name: String,
    pub bone_name: String,
    pub local_offset: Vec3,
    pub rotate_angles: Vec3,
}

struct HitboxTemplate {
    group: i32,
    bone_name: &'static str,
    child_bone_name: Option<&'static str>,
    ref_min: Vec3,
    ref_max: Vec3,
    is_pelvis: bool,
}

#[derive(Debug, Clone, Copy)]
struct BoneLocalSurfaceBounds {
    valid: bool,
    min: Vec3,
    max: Vec3,
    sample_count: usize,
}

struct AdaptiveRigMetrics {
    prop_by_name: HashMap<String, SmdBone>,
    ref_by_name: HashMap<String, SmdBone>,
    bone_surface: HashMap<String, BoneLocalSurfaceBounds>,
    height_scale: f32,
    torso_scale: f32,
    head_scale: f32,
    shoulder_width_scale: f32,
    hip_width_scale: f32,
    eye_position: Vec3,
    illum_position: Vec3,
    bbox_min: Vec3,
    bbox_max: Vec3,
    has_head_front_surface: bool,
    head_front_local_y: f32,
    head_height_inches: f32,
    has_back_surface: bool,
    spine4_back_local_y: f32,
    has_waist_surface: bool,
    waist_half_width: f32,
}

impl Default for AdaptiveRigMetrics {
    fn default() -> Self {
        Self {
            prop_by_name: HashMap::new(),
            ref_by_name: HashMap::new(),
            bone_surface: HashMap::new(),
            height_scale: 1.0,
            torso_scale: 1.0,
            head_scale: 1.0,
            shoulder_width_scale: 1.0,
            hip_width_scale: 1.0,
            eye_position: Vec3::new(0.0, 0.0, 68.0),
            illum_position: Vec3::new(-2.397, 0.123, 38.156),
            bbox_min: Vec3::new(-13.0, -13.0, 0.0),
            bbox_max: Vec3::new(13.0, 13.0, 72.0),
            has_head_front_surface: false,
            head_front_local_y: -2.79,
            head_height_inches: 7.5,
            has_back_surface: false,
            spine4_back_local_y: -4.2,
            has_waist_surface: false,
            waist_half_width: 6.2,
        }
    }
}

impl AdaptiveRigMetrics {
    fn get_prop(&self, name: &str) -> Option<&SmdBone> {
        self.prop_by_name.get(&name.to_ascii_lowercase())
    }

    fn get_ref(&self, name: &str) -> Option<&SmdBone> {
        self.ref_by_name.get(&name.to_ascii_lowercase())
    }

    fn get_surface(&self, name: &str) -> Option<BoneLocalSurfaceBounds> {
        self.bone_surface.get(&name.to_ascii_lowercase()).copied()
    }

    fn get_segment_scale(&self, bone_name: &str, child_name: Option<&str>, fallback: f32) -> f32 {
        let Some(child_name) = child_name else {
            return fallback;
        };
        if let (Some(pb), Some(pc), Some(rb), Some(rc)) = (
            self.get_prop(bone_name),
            self.get_prop(child_name),
            self.get_ref(bone_name),
            self.get_ref(child_name),
        ) {
            let ref_len = rb.world_position().distance(rc.world_position());
            let prop_len = pb.world_position().distance(pc.world_position());
            if ref_len > 0.25 && prop_len > 0.15 {
                return (prop_len / ref_len).clamp(0.45, 1.45);
            }
        }
        fallback
    }
}

/// Source Engine L4D2 QC script generator.
pub struct QcGenerator;

impl QcGenerator {
    pub const CORE_BONE_MERGE_BONES: &'static [&'static str] = &[
        "ValveBiped.Bip01_Pelvis",
        "ValveBiped.Bip01_Spine",
        "ValveBiped.Bip01_Spine1",
        "ValveBiped.Bip01_Spine2",
        "ValveBiped.Bip01_Spine4",
        "ValveBiped.Bip01_Neck1",
        "ValveBiped.Bip01_Head1",
        "ValveBiped.Bip01_L_Clavicle",
        "ValveBiped.Bip01_L_UpperArm",
        "ValveBiped.Bip01_L_Forearm",
        "ValveBiped.Bip01_L_Hand",
        "ValveBiped.Bip01_R_Clavicle",
        "ValveBiped.Bip01_R_UpperArm",
        "ValveBiped.Bip01_R_Forearm",
        "ValveBiped.Bip01_R_Hand",
        "ValveBiped.Bip01_L_Thigh",
        "ValveBiped.Bip01_L_Calf",
        "ValveBiped.Bip01_L_Foot",
        "ValveBiped.Bip01_L_Toe0",
        "ValveBiped.Bip01_R_Thigh",
        "ValveBiped.Bip01_R_Calf",
        "ValveBiped.Bip01_R_Foot",
        "ValveBiped.Bip01_R_Toe0",
        "ValveBiped.weapon_bone",
        "ValveBiped.weapon_bone_Clip",
        "ValveBiped.L_weapon_bone",
    ];

    pub const MANDATORY_ATTACHMENT_NAMES: &'static [&'static str] = &[
        "eyes",
        "mouth",
        "survivor_light",
        "bleedout",
        "medkit",
        "pills",
        "molotov",
        "eholster",
        "pistol",
        "primary",
        "melee",
    ];

    /// Writes main survivor `.qc`, optional `declare_*.qci`, optional `$proportiontrick` companion
    /// and BFS depth-1 shim `.qc`, and optional 1P `v_arms_*.qc` into `output_dir`.
    pub fn generate_with_companion_and_shim(
        model: &RetargetedModel,
        manifest: &SmdExportManifest,
        options: &ConvertOptions,
        output_dir: &Path,
        material_sub_dir: &str,
    ) -> io::Result<QcGenerationResult> {
        fs::create_dir_all(output_dir)?;

        // Write embedded DeclareSequences QCI alongside QC (only Francis & Louis declare sequences in root MDL)
        let declare_qci_name = format!("declare_{}.qci", model.survivor.codename);
        if Self::requires_root_declare_sequences(model.survivor.kind) {
            let declare_qci_path = output_dir.join(&declare_qci_name);
            let mut declare_qci_text = declare_sequences_qci(model.survivor.kind).to_owned();
            if manifest.reference_smd != "reference.smd" {
                declare_qci_text = declare_qci_text
                    .replace("\"reference.smd\"", &format!("\"{}\"", manifest.reference_smd));
            }
            fs::write(&declare_qci_path, declare_qci_text.as_bytes())?;
        }

        // Francis declares `idle_axe_mdl` in `declare_biker.qci`; emit a non-A-pose melee SMD
        // alongside the QC so `idle_axe_mdl` never falls back to A-pose `reference.smd`.
        if model.survivor.kind == SurvivorId::Francis {
            let ref_bones: Vec<SmdBone> = if !model.proportion_skeleton.is_empty() {
                (0..model.proportion_skeleton.len())
                    .map(|i| {
                        if i < model.reference_skeleton.len() {
                            model.reference_skeleton[i].clone()
                        } else {
                            model.proportion_skeleton[i].clone()
                        }
                    })
                    .collect()
            } else {
                model.reference_skeleton.clone()
            };
            if !ref_bones.is_empty() {
                SmdWriter::write_posed_skeleton_smd(
                    &output_dir.join("idle_axe_mdl.smd"),
                    &ref_bones,
                    "melee",
                )?;
            }
        }

        let mut prop_qc_path = None;
        let mut prop_model_rel_path = None;
        let mut prop_shim_qc_path = None;
        let mut prop_shim_model_rel_path = None;

        if options.enable_proportion_trick {
            let prop_rel = Self::build_proportions_model_rel_path(model.survivor.kind, material_sub_dir);
            let p_qc_path = output_dir.join(format!("manikin_prop_{}.qc", model.survivor.codename));
            let prop_qc_content =
                Self::build_proportions_companion_qc_text(model, manifest, &prop_rel);
            fs::write(&p_qc_path, prop_qc_content.as_bytes())?;

            let shim_rel =
                Self::build_proportions_shim_model_rel_path(model.survivor.kind, material_sub_dir);
            let s_qc_path =
                output_dir.join(format!("manikin_prop_shim_{}.qc", model.survivor.codename));
            let shim_qc_content = Self::build_proportions_shim_qc_text(&shim_rel, &prop_rel);
            fs::write(&s_qc_path, shim_qc_content.as_bytes())?;

            prop_qc_path = Some(p_qc_path);
            prop_model_rel_path = Some(prop_rel);
            prop_shim_qc_path = Some(s_qc_path);
            prop_shim_model_rel_path = Some(shim_rel);
        }

        let main_qc_path = output_dir.join(format!("survivor_{}.qc", model.survivor.codename));
        let (qc_content, jiggle_count) = Self::build_survivor_qc_text(
            model,
            manifest,
            options,
            material_sub_dir,
            &declare_qci_name,
            prop_shim_model_rel_path.as_deref(),
        );
        fs::write(&main_qc_path, qc_content.as_bytes())?;

        let viewmodel_qc_path = if !manifest.viewmodel_arms_chunks.is_empty() {
            let vm_path = output_dir.join(format!("v_arms_{}.qc", model.survivor.codename));
            let vm_text = Self::build_viewmodel_qc_text(
                model,
                &manifest.viewmodel_arms_chunks,
                material_sub_dir,
            );
            fs::write(&vm_path, vm_text.as_bytes())?;
            Some(vm_path)
        } else if let Some(vm_smd) = manifest
            .viewmodel_arms_smd
            .as_deref()
            .filter(|s| !s.trim().is_empty())
        {
            let vm_path = output_dir.join(format!("v_arms_{}.qc", model.survivor.codename));
            let vm_text = Self::build_viewmodel_qc_text(model, &[vm_smd.to_owned()], material_sub_dir);
            fs::write(&vm_path, vm_text.as_bytes())?;
            Some(vm_path)
        } else {
            None
        };

        Ok(QcGenerationResult {
            main_qc_path,
            viewmodel_qc_path,
            proportions_qc_path: prop_qc_path,
            proportions_model_rel_path: prop_model_rel_path,
            proportions_shim_qc_path: prop_shim_qc_path,
            proportions_shim_model_rel_path: prop_shim_model_rel_path,
            jiggle_count,
        })
    }

    /// Official L4D2 `update/pak01_dir.vpk` survivor models have `numlocalseq == 2` (`codename` +
    /// `ragdoll`) and zero `$DeclareSequence` entries for 6 of the 8 survivors; only Francis and Louis
    /// declare sequences in their root MDL.
    #[inline]
    pub const fn requires_root_declare_sequences(kind: SurvivorId) -> bool {
        matches!(kind, SurvivorId::Francis | SurvivorId::Louis)
    }

    /// Official L4D2 root survivor MDLs declare the 5th `$IKChain "ikclip"` only for L4D1
    /// survivors Zoey (`teenangst`), Francis (`biker`), and Louis (`manager`).
    #[inline]
    pub const fn uses_ikclip_chain(kind: SurvivorId) -> bool {
        matches!(
            kind,
            SurvivorId::Zoey | SurvivorId::Francis | SurvivorId::Louis
        )
    }

    /// Official L4D2 root survivor MDLs declare `move_y` and `move_x` `$PoseParameter`s only for
    /// Francis (`biker`); the other 7 survivors declare only the 4 body/head aim pose parameters.
    #[inline]
    pub const fn uses_root_move_pose_parameters(kind: SurvivorId) -> bool {
        matches!(kind, SurvivorId::Francis)
    }

    pub fn build_proportions_model_rel_path(kind: SurvivorId, material_sub_dir: &str) -> String {
        let surv = SurvivorCatalog::get(kind);
        let hash = fnv1a_32_lower(material_sub_dir);
        format!("survivors/manikin_prop_{}_{hash:08x}.mdl", surv.codename)
    }

    pub fn build_proportions_shim_model_rel_path(kind: SurvivorId, material_sub_dir: &str) -> String {
        let surv = SurvivorCatalog::get(kind);
        let hash = fnv1a_32_lower(material_sub_dir);
        format!(
            "survivors/manikin_prop_shim_{}_{hash:08x}.mdl",
            surv.codename
        )
    }

    pub fn build_proportions_shim_qc_text(
        proportions_shim_model_rel_path: &str,
        proportions_model_rel_path: &str,
    ) -> String {
        let mut sb = String::with_capacity(256);
        let _ = writeln!(sb, "$ModelName \"{proportions_shim_model_rel_path}\"");
        sb.push_str("// Zero-sequence depth-1 shim: defers proportions MDL to BFS depth-2 after XDR slot_001..048 & xnim_*.mdl\n");
        let _ = writeln!(sb, "$IncludeModel \"{proportions_model_rel_path}\"");
        sb.push('\n');
        sb
    }

    pub fn build_proportions_companion_qc_text(
        model: &RetargetedModel,
        manifest: &SmdExportManifest,
        proportions_model_rel_path: &str,
    ) -> String {
        let mut sb = String::with_capacity(4096);
        let _ = writeln!(sb, "$ModelName \"{proportions_model_rel_path}\"");
        sb.push('\n');
        sb.push_str("// Preserve full survivor reference skeleton (Neck1, Head1, fingers, toes, spine, weapon bones)\n");
        sb.push_str("// so stock studiomdl never prunes non-IK bones from the companion proportions delta.\n");

        let bones_to_keep = if !model.reference_skeleton.is_empty() {
            &model.reference_skeleton
        } else {
            &model.proportion_skeleton
        };
        let mut emitted_bones = HashSet::new();
        for b in bones_to_keep {
            if !b.name.trim().is_empty() && emitted_bones.insert(b.name.to_ascii_lowercase()) {
                let _ = writeln!(sb, "$bonemerge \"{}\"", b.name);
            }
        }
        sb.push('\n');
        sb.push_str("// Keep exact 4-chain IK order 0..3 matching official anim_*.mdl & gestures_*.mdl\n");
        sb.push_str("$IKChain \"rhand\" \"ValveBiped.Bip01_R_Hand\" knee 0.707 0.707 0\n");
        sb.push_str("$IKChain \"lhand\" \"ValveBiped.Bip01_L_Hand\" knee 0.707 0.707 0\n");
        sb.push_str("$IKChain \"rfoot\" \"ValveBiped.Bip01_R_Foot\" knee 0.707 -0.707 0\n");
        sb.push_str("$IKChain \"lfoot\" \"ValveBiped.Bip01_L_Foot\" knee 0.707 -0.707 0\n");
        sb.push('\n');
        let _ = writeln!(sb, "$Animation \"reference\" \"{}\"", manifest.reference_smd);
        let _ = writeln!(
            sb,
            "$Animation \"a_proportions\" \"{}\" subtract \"reference\" 0",
            manifest.proportions_smd
        );
        sb.push_str("$Sequence \"proportions\" \"a_proportions\" {\n");
        sb.push_str("    predelta\n");
        sb.push_str("    autoplay\n");
        sb.push_str("    ikrule \"rfoot\" release\n");
        sb.push_str("    ikrule \"lfoot\" release\n");
        sb.push_str("}\n\n");
        sb
    }

    pub fn build_survivor_qc_text(
        model: &RetargetedModel,
        manifest: &SmdExportManifest,
        options: &ConvertOptions,
        material_sub_dir: &str,
        declare_qci_name: &str,
        proportions_include_model_path: Option<&str>,
    ) -> (String, usize) {
        let mut sb = String::with_capacity(8192);
        let surv = &model.survivor;

        let _ = writeln!(sb, "$ModelName \"{}\"", surv.model_path);
        let _ = writeln!(sb, "$CDMaterials \"{material_sub_dir}\"");
        sb.push('\n');

        // Primary facial-flex head $Model block + remaining $Body chunks
        if manifest.has_facial_flexes() {
            let head_smd = manifest.head_flex_smd.as_deref().unwrap_or("head_flex.smd");
            let vta_file = manifest
                .expressions_vta
                .as_deref()
                .unwrap_or("expressions.vta");
            let _ = writeln!(sb, "$Model \"head\" \"{head_smd}\" {{");
            let _ = writeln!(sb, "    flexfile \"{vta_file}\" {{");
            sb.push_str("        defaultflex frame 0\n");
            for frame in &manifest.flex_frames {
                let _ = writeln!(
                    sb,
                    "        flex \"{}\" frame {}",
                    frame.flex_name, frame.frame_index
                );
            }
            sb.push_str("    }\n");

            let mut declared_controllers: HashSet<String> = HashSet::new();
            for frame in &manifest.flex_frames {
                let binding = VtaWriter::resolve_controller_binding(&frame.flex_name);
                for ctrl in binding.controllers {
                    if !declared_controllers.insert(ctrl.name.to_ascii_lowercase()) {
                        continue;
                    }
                    let _ = writeln!(
                        sb,
                        "    flexcontroller {} range {} {} \"{}\"",
                        ctrl.group,
                        fmt_trim_3(ctrl.range_min),
                        fmt_trim_3(ctrl.range_max),
                        ctrl.name
                    );
                }
            }

            let present_flexes: HashSet<String> = manifest
                .flex_frames
                .iter()
                .map(|f| f.flex_name.to_ascii_lowercase())
                .collect();
            for frame in &manifest.flex_frames {
                let rule_expr =
                    VtaWriter::resolve_rule_expression(&frame.flex_name, Some(&present_flexes));
                let _ = writeln!(sb, "    %{} = {rule_expr}", frame.flex_name);
            }
            sb.push_str("}\n");
        }

        // Primary body chunks (AlwaysVisible)
        for (i, chunk) in manifest.always_visible_chunks.iter().enumerate() {
            let _ = writeln!(sb, "$Body \"body_{i}\" \"{chunk}\"");
        }
        sb.push('\n');

        // Toggleable / mutually exclusive bodygroups for L4N menu (up to 31)
        if !manifest.bodygroups.is_empty() {
            for bg in &manifest.bodygroups {
                if bg.studio_smd_files.is_empty() {
                    continue;
                }
                let _ = writeln!(sb, "$BodyGroup \"{}\" {{", bg.name);
                for smd_file in &bg.studio_smd_files {
                    let _ = writeln!(sb, "    studio \"{smd_file}\"");
                }
                if bg.include_blank {
                    sb.push_str("    blank\n");
                }
                sb.push_str("}\n");
            }
            sb.push('\n');
        } else if !manifest.bodygroup_smds.is_empty() {
            for (bg_name, smd_file) in &manifest.bodygroup_smds {
                let _ = writeln!(sb, "$BodyGroup \"{bg_name}\" {{");
                let _ = writeln!(sb, "    studio \"{smd_file}\"");
                sb.push_str("    blank\n");
                sb.push_str("}\n");
            }
            sb.push('\n');
        }

        let rig_metrics = compute_adaptive_rig_metrics(model);

        sb.push_str("$MostlyOpaque\n");
        sb.push_str("$SurfaceProp \"flesh\"\n");
        sb.push_str("$Contents \"solid\"\n");
        let _ = writeln!(
            sb,
            "$IllumPosition {:.3} {:.3} {:.3}",
            rig_metrics.illum_position.x,
            rig_metrics.illum_position.y,
            rig_metrics.illum_position.z
        );
        let _ = writeln!(
            sb,
            "$EyePosition {:.2} {:.2} {:.2}",
            rig_metrics.eye_position.x, rig_metrics.eye_position.y, rig_metrics.eye_position.z
        );
        sb.push_str("$MaxEyeDeflection 30\n");
        sb.push_str("$CBox 0 0 0 0 0 0\n");
        let _ = writeln!(
            sb,
            "$BBox {:.2} {:.2} {:.2} {:.2} {:.2} {:.2}",
            rig_metrics.bbox_min.x,
            rig_metrics.bbox_min.y,
            rig_metrics.bbox_min.z,
            rig_metrics.bbox_max.x,
            rig_metrics.bbox_max.y,
            rig_metrics.bbox_max.z
        );
        sb.push('\n');

        // Adaptive Attachments (proportion & mesh-surface fitted)
        for att in build_adaptive_attachments(surv, &rig_metrics) {
            sb.push_str(&att);
            sb.push('\n');
        }
        sb.push('\n');

        // IK chains (exact per-survivor official count: 5 for Zoey/Francis/Louis, 4 for others)
        let use_ikclip = Self::uses_ikclip_chain(surv.kind);
        sb.push_str("$IKChain \"rhand\" \"ValveBiped.Bip01_R_Hand\" knee 0.707 0.707 0\n");
        sb.push_str("$IKChain \"lhand\" \"ValveBiped.Bip01_L_Hand\" knee 0.707 0.707 0\n");
        sb.push_str("$IKChain \"rfoot\" \"ValveBiped.Bip01_R_Foot\" knee 0.707 -0.707 0\n");
        sb.push_str("$IKChain \"lfoot\" \"ValveBiped.Bip01_L_Foot\" knee 0.707 -0.707 0\n");
        if use_ikclip {
            sb.push_str("$IKChain \"ikclip\" \"ValveBiped.weapon_bone_Clip\" knee 0.707 -0.707 0\n");
        }
        sb.push_str("$IKAutoPlayLock \"rfoot\" 1 0.1\n");
        sb.push_str("$IKAutoPlayLock \"lfoot\" 1 0.1\n");
        sb.push('\n');

        // Pose parameters (6 for Francis, 4 for all other 7 survivors)
        sb.push_str("$PoseParameter \"body_pitch\" -90 90 loop 360\n");
        sb.push_str("$PoseParameter \"body_yaw\" -90 90 loop 360\n");
        sb.push_str("$PoseParameter \"head_pitch\" -90 90 loop 360\n");
        sb.push_str("$PoseParameter \"head_yaw\" -90 90 loop 360\n");
        if Self::uses_root_move_pose_parameters(surv.kind) {
            sb.push_str("$PoseParameter \"move_y\" -1 1 loop 0\n");
            sb.push_str("$PoseParameter \"move_x\" -1 1 loop 0\n");
        }
        sb.push('\n');

        // Preserve full official reference skeleton via $bonemerge so nekomdl.exe / studiomdl
        // never strips unweighted official weapon/bandage/helper bones or $HBox targets.
        let bones_to_merge = if !model.reference_skeleton.is_empty() {
            &model.reference_skeleton
        } else {
            &model.proportion_skeleton
        };
        let mut emitted_bonemerge = HashSet::with_capacity(bones_to_merge.len());
        for b in bones_to_merge {
            if !b.name.trim().is_empty() && emitted_bonemerge.insert(b.name.to_ascii_lowercase()) {
                let _ = writeln!(sb, "$bonemerge \"{}\"", b.name);
            }
        }
        sb.push('\n');

        // Adaptive L4D hitboxes (17 standard bones)
        sb.push_str("$HBoxSet \"L4D\"\n");
        for hbox_line in build_adaptive_hitboxes(&rig_metrics) {
            sb.push_str(&hbox_line);
            sb.push('\n');
        }
        sb.push_str("$SkipBoneInBBox\n\n");

        // Jigglebones
        let mut jiggle_count = 0usize;
        if options.enable_jiggle_bones && options.jiggle_cone_angle_deg > 0.5 {
            let default_cone = options.jiggle_cone_angle_deg.clamp(1.0, 35.0);
            let default_stiffness = options.jiggle_stiffness.clamp(10.0, 300.0);
            let default_damping = options.jiggle_damping.clamp(1.0, 30.0);

            for b in &model.proportion_skeleton {
                if !b.is_jiggle_bone {
                    continue;
                }
                jiggle_count += 1;
                let len = b.jiggle_length_inches.clamp(2.0, 24.0);

                let (mut bone_stiffness, mut bone_damping, mut angle_limit, mut yaw_limit, mut tip_mass) =
                    if b.has_phys_bone_spec {
                        let ang = b.phys_bone_angle_limit_deg.clamp(4.0, 35.0);
                        (
                            b.phys_bone_stiffness.clamp(10.0, 300.0),
                            b.phys_bone_damping.clamp(1.0, 30.0),
                            ang,
                            b.phys_bone_yaw_limit_deg.clamp(4.0, ang),
                            b.phys_bone_tip_mass.clamp(0.0, 60.0),
                        )
                    } else if b.is_front_hair_bone {
                        let ang = default_cone.clamp(12.0, 22.0);
                        (
                            default_stiffness.clamp(45.0, 75.0),
                            default_damping.clamp(5.0, 8.0),
                            ang,
                            ang.clamp(12.0, 16.0),
                            18.0,
                        )
                    } else if b.is_skirt_bone {
                        let ang = default_cone.clamp(14.0, 22.0);
                        (
                            default_stiffness.clamp(55.0, 90.0),
                            default_damping.clamp(6.5, 11.0),
                            ang,
                            ang,
                            15.0,
                        )
                    } else {
                        let ang = default_cone.clamp(18.0, 30.0);
                        (
                            default_stiffness.clamp(35.0, 75.0),
                            default_damping.clamp(4.0, 8.0),
                            ang,
                            ang,
                            25.0,
                        )
                    };

                let leg_attached = is_leg_attached(b, &model.proportion_skeleton);
                if leg_attached {
                    angle_limit = angle_limit.min(12.0);
                    yaw_limit = yaw_limit.min(angle_limit);
                    bone_stiffness = bone_stiffness.min(60.0);
                    bone_damping = bone_damping.max(16.0);
                    tip_mass = tip_mass.min(1.5);
                }

                if len <= 3.0 && is_lower_limb_or_pelvis_attached(b, &model.proportion_skeleton) {
                    bone_stiffness = bone_stiffness.min(50.0);
                    bone_damping = bone_damping.max(16.0);
                    tip_mass = tip_mass.min(1.5);
                }

                let tip_mass_text = if (tip_mass - tip_mass.round()).abs() < 0.05 {
                    format!("{}", tip_mass.round() as i32)
                } else {
                    fmt_trim_2(tip_mass)
                };

                let _ = writeln!(sb, "$JiggleBone \"{}\" {{", b.name);
                sb.push_str("    is_flexible {\n");
                let _ = writeln!(sb, "        length {len:.2}");
                let _ = writeln!(sb, "        tip_mass {tip_mass_text}");
                let _ = writeln!(sb, "        pitch_stiffness {bone_stiffness:.0}");
                let _ = writeln!(sb, "        pitch_damping {bone_damping:.0}");
                let _ = writeln!(sb, "        yaw_stiffness {bone_stiffness:.0}");
                let _ = writeln!(sb, "        yaw_damping {bone_damping:.0}");
                sb.push_str("        along_stiffness 100\n");
                sb.push_str("        along_damping 10\n");

                if (b.has_asymmetric_pitch_constraint || b.has_asymmetric_yaw_constraint)
                    && !leg_attached
                {
                    let min_pitch = b.phys_bone_min_pitch_deg.min(0.0).clamp(-35.0, 0.0);
                    let max_pitch = b.phys_bone_max_pitch_deg.max(0.0).clamp(0.0, 35.0);
                    let min_yaw = if b.has_asymmetric_yaw_constraint {
                        b.phys_bone_min_yaw_deg.min(0.0).clamp(-35.0, 0.0)
                    } else {
                        -yaw_limit
                    };
                    let max_yaw = if b.has_asymmetric_yaw_constraint {
                        b.phys_bone_max_yaw_deg.max(0.0).clamp(0.0, 35.0)
                    } else {
                        yaw_limit
                    };
                    let eff_angle = angle_limit
                        .max(min_pitch.abs().max(max_pitch.abs()))
                        .max(min_yaw.abs().max(max_yaw.abs()));
                    let _ = writeln!(sb, "        pitch_constraint {min_pitch:.1} {max_pitch:.1}");
                    let _ = writeln!(
                        sb,
                        "        pitch_bounce {:.2}",
                        b.phys_bone_pitch_bounce.clamp(0.0, 1.0)
                    );
                    if b.phys_bone_pitch_friction > 0.01 {
                        let _ = writeln!(
                            sb,
                            "        pitch_friction {:.1}",
                            b.phys_bone_pitch_friction.clamp(0.0, 50.0)
                        );
                    }
                    let _ = writeln!(sb, "        yaw_constraint {min_yaw:.1} {max_yaw:.1}");
                    let _ = writeln!(
                        sb,
                        "        yaw_bounce {:.2}",
                        b.phys_bone_yaw_bounce.clamp(0.0, 1.0)
                    );
                    if b.phys_bone_yaw_friction > 0.01 {
                        let _ = writeln!(
                            sb,
                            "        yaw_friction {:.1}",
                            b.phys_bone_yaw_friction.clamp(0.0, 50.0)
                        );
                    }
                    let _ = writeln!(sb, "        angle_constraint {eff_angle:.1}");
                } else {
                    if yaw_limit < angle_limit - 0.5 {
                        let _ =
                            writeln!(sb, "        pitch_constraint -{angle_limit:.1} {angle_limit:.1}");
                        let _ = writeln!(sb, "        yaw_constraint -{yaw_limit:.1} {yaw_limit:.1}");
                    }
                    let _ = writeln!(sb, "        angle_constraint {angle_limit:.1}");
                }
                sb.push_str("    }\n");
                sb.push_str("}\n");
            }
            if jiggle_count > 0 {
                sb.push('\n');
            }
        }

        // Standard DeclareSequences + base sequences + proportion trick
        let _ = writeln!(
            sb,
            "$Sequence \"{}\" \"{}\" {{",
            surv.codename, manifest.reference_smd
        );
        sb.push_str("    fps 30\n");
        sb.push_str("    ikrule \"rhand\" release\n");
        sb.push_str("    ikrule \"lhand\" release\n");
        sb.push_str("    ikrule \"rfoot\" release\n");
        sb.push_str("    ikrule \"lfoot\" release\n");
        if use_ikclip {
            sb.push_str("    ikrule \"ikclip\" release\n");
        }
        sb.push_str("}\n\n");

        if !matches!(surv.kind, SurvivorId::Francis | SurvivorId::Louis) {
            let _ = writeln!(sb, "$Sequence \"ragdoll\" \"{}\" {{", manifest.reference_smd);
            sb.push_str("    fps 30\n");
            sb.push_str("    activity \"ACT_DIERAGDOLL\" 1\n");
            sb.push_str("    ikrule \"rhand\" release\n");
            sb.push_str("    ikrule \"lhand\" release\n");
            sb.push_str("    ikrule \"rfoot\" release\n");
            sb.push_str("    ikrule \"lfoot\" release\n");
            if use_ikclip {
                sb.push_str("    ikrule \"ikclip\" release\n");
            }
            sb.push_str("}\n\n");
        }

        if Self::requires_root_declare_sequences(surv.kind) {
            let _ = writeln!(sb, "$Include \"{declare_qci_name}\"");
            sb.push('\n');
        }
        let _ = writeln!(sb, "$IncludeModel \"survivors/anim_{}.mdl\"", surv.anim_set);
        let _ = writeln!(
            sb,
            "$IncludeModel \"survivors/gestures_{}.mdl\"",
            surv.anim_set
        );

        if options.enable_proportion_trick {
            let prop_rel = proportions_include_model_path
                .filter(|s| !s.trim().is_empty())
                .map(str::to_owned)
                .unwrap_or_else(|| {
                    Self::build_proportions_model_rel_path(surv.kind, material_sub_dir)
                });
            let _ = writeln!(sb, "$IncludeModel \"{prop_rel}\"");
        }
        sb.push('\n');

        // Safe ragdoll collision joints (strictly no broken $jointcollide directives)
        let _ = writeln!(sb, "$CollisionJoints \"{}\" {{", manifest.physics_smd);
        sb.push_str("    $mass 100\n");
        sb.push_str("    $inertia 10\n");
        sb.push_str("    $damping 0.05\n");
        sb.push_str("    $rotdamping 5\n");
        sb.push_str("    $rootbone \"ValveBiped.Bip01_Pelvis\"\n");
        sb.push_str("    $jointrotdamping \"ValveBiped.Bip01_Pelvis\" 3\n");
        sb.push_str("    $jointmassbias \"ValveBiped.Bip01_Spine2\" 8\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_Spine2\" x limit -15 15 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_Spine2\" y limit -15 15 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_Spine2\" z limit -20 25 0\n");
        sb.push_str("    $jointmassbias \"ValveBiped.Bip01_Head1\" 4\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_Head1\" x limit -30 30 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_Head1\" y limit -25 25 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_Head1\" z limit -30 30 0\n");
        sb.push_str("    $jointmassbias \"ValveBiped.Bip01_L_UpperArm\" 4\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_L_UpperArm\" x limit -20 25 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_L_UpperArm\" y limit -40 35 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_L_UpperArm\" z limit -80 30 0\n");
        sb.push_str("    $jointmassbias \"ValveBiped.Bip01_L_Forearm\" 3\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_L_Forearm\" x limit -40 15 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_L_Forearm\" y limit 0 0 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_L_Forearm\" z limit -120 10 0\n");
        sb.push_str("    $jointmassbias \"ValveBiped.Bip01_R_UpperArm\" 4\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_R_UpperArm\" x limit -20 25 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_R_UpperArm\" y limit -35 40 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_R_UpperArm\" z limit -80 30 0\n");
        sb.push_str("    $jointmassbias \"ValveBiped.Bip01_R_Forearm\" 3\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_R_Forearm\" x limit -15 40 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_R_Forearm\" y limit 0 0 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_R_Forearm\" z limit -120 10 0\n");
        sb.push_str("    $jointmassbias \"ValveBiped.Bip01_L_Thigh\" 6\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_L_Thigh\" x limit -25 25 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_L_Thigh\" y limit -20 20 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_L_Thigh\" z limit -65 30 0\n");
        sb.push_str("    $jointmassbias \"ValveBiped.Bip01_L_Calf\" 4\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_L_Calf\" x limit -10 10 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_L_Calf\" y limit -10 10 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_L_Calf\" z limit -10 115 0\n");
        sb.push_str("    $jointmassbias \"ValveBiped.Bip01_R_Thigh\" 6\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_R_Thigh\" x limit -25 25 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_R_Thigh\" y limit -20 20 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_R_Thigh\" z limit -65 30 0\n");
        sb.push_str("    $jointmassbias \"ValveBiped.Bip01_R_Calf\" 4\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_R_Calf\" x limit -10 10 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_R_Calf\" y limit -10 10 0\n");
        sb.push_str("    $jointconstrain \"ValveBiped.Bip01_R_Calf\" z limit -10 115 0\n");
        sb.push_str("}\n");

        (sb, jiggle_count)
    }

    pub fn build_viewmodel_qc_text(
        model: &RetargetedModel,
        vm_smd_names: &[String],
        material_sub_dir: &str,
    ) -> String {
        let mut sb = String::with_capacity(512);
        let _ = writeln!(sb, "$ModelName \"{}\"", model.survivor.v_arms_model_path);
        let _ = writeln!(sb, "$CDMaterials \"{material_sub_dir}\"");
        if vm_smd_names.len() <= 1 {
            let single_name = vm_smd_names
                .first()
                .map(String::as_str)
                .unwrap_or("v_arms.smd");
            let _ = writeln!(sb, "$Body \"arms\" \"{single_name}\"");
        } else {
            for (i, name) in vm_smd_names.iter().enumerate() {
                let _ = writeln!(sb, "$Body \"arms_{i}\" \"{name}\"");
            }
        }
        sb.push_str("$SurfaceProp \"flesh\"\n");
        sb.push_str("$Contents \"solid\"\n");
        sb.push_str("$MostlyOpaque\n");
        sb.push_str("$IllumPosition 0 0 -31\n");
        sb.push_str("$CBox 0 0 0 0 0 0\n");
        if !model.viewmodel_skeleton.is_empty() {
            let mut seen_bone_merge: HashSet<String> = HashSet::new();
            for bone in &model.viewmodel_skeleton {
                let lower = bone.name.to_ascii_lowercase();
                if is_universal_vm_arm_bone(&bone.name) && seen_bone_merge.insert(lower) {
                    let _ = writeln!(sb, "$BoneMerge \"{}\"", bone.name);
                }
            }
        }
        let seq_smd = vm_smd_names
            .first()
            .map(String::as_str)
            .unwrap_or("v_arms.smd");
        let _ = writeln!(sb, "$Sequence \"idle\" \"{seq_smd}\" fps 30");
        sb
    }

    /// Resolves proportion- and mesh-fitted attachments for inspection/preview/testing.
    pub fn resolve_adaptive_attachments(model: &RetargetedModel) -> Vec<ResolvedAttachment> {
        let metrics = compute_adaptive_rig_metrics(model);
        let surv = &model.survivor;
        let mut result = Vec::with_capacity(surv.attachments.len() + 2);
        let mut seen: HashSet<String> = HashSet::new();

        let mut collect_from_macro = |macro_line: &str| {
            if let Some(parsed) = AttachmentTemplate::parse_macro(macro_line) {
                if seen.insert(parsed.name.to_ascii_lowercase()) {
                    let adapted = compute_adaptive_attachment_offset(
                        &parsed.name,
                        &parsed.bone_name,
                        parsed.local_offset,
                        &metrics,
                    );
                    result.push(ResolvedAttachment {
                        name: parsed.name,
                        bone_name: parsed.bone_name,
                        local_offset: adapted,
                        rotate_angles: parsed.rotate_angles,
                    });
                }
            }
        };

        for &raw in &surv.attachments {
            collect_from_macro(raw);
        }
        for &mandatory in Self::MANDATORY_ATTACHMENT_NAMES {
            if let Some(macro_line) = SurvivorCatalog::attachment_macro_for(surv.kind, mandatory) {
                collect_from_macro(macro_line);
            }
        }

        result
    }
}

const STANDARD_L4D_HITBOXES: &[HitboxTemplate] = &[
    HitboxTemplate { group: 3, bone_name: "ValveBiped.Bip01_Pelvis", child_bone_name: Some("ValveBiped.Bip01_Spine1"), ref_min: Vec3::new(-6.0, -4.5, -4.5), ref_max: Vec3::new(6.0, 4.5, 4.5), is_pelvis: true },
    HitboxTemplate { group: 6, bone_name: "ValveBiped.Bip01_L_Thigh", child_bone_name: Some("ValveBiped.Bip01_L_Calf"), ref_min: Vec3::new(5.0, -3.4, -2.85), ref_max: Vec3::new(19.0, 2.6, 2.15), is_pelvis: false },
    HitboxTemplate { group: 6, bone_name: "ValveBiped.Bip01_L_Calf", child_bone_name: Some("ValveBiped.Bip01_L_Foot"), ref_min: Vec3::new(0.5, -1.5, -2.0), ref_max: Vec3::new(19.5, 2.5, 2.0), is_pelvis: false },
    HitboxTemplate { group: 6, bone_name: "ValveBiped.Bip01_L_Toe0", child_bone_name: None, ref_min: Vec3::new(-3.5, -0.5, -1.35), ref_max: Vec3::new(1.5, 1.5, 2.45), is_pelvis: false },
    HitboxTemplate { group: 7, bone_name: "ValveBiped.Bip01_R_Thigh", child_bone_name: Some("ValveBiped.Bip01_R_Calf"), ref_min: Vec3::new(5.0, -3.4, -2.85), ref_max: Vec3::new(19.0, 2.6, 2.15), is_pelvis: false },
    HitboxTemplate { group: 7, bone_name: "ValveBiped.Bip01_R_Calf", child_bone_name: Some("ValveBiped.Bip01_R_Foot"), ref_min: Vec3::new(0.5, -1.5, -2.0), ref_max: Vec3::new(19.5, 2.5, 2.0), is_pelvis: false },
    HitboxTemplate { group: 7, bone_name: "ValveBiped.Bip01_R_Toe0", child_bone_name: None, ref_min: Vec3::new(-3.5, -0.5, -1.35), ref_max: Vec3::new(1.5, 1.5, 2.45), is_pelvis: false },
    HitboxTemplate { group: 3, bone_name: "ValveBiped.Bip01_Spine1", child_bone_name: Some("ValveBiped.Bip01_Spine2"), ref_min: Vec3::new(-5.0, -3.0, -5.5), ref_max: Vec3::new(5.0, 5.0, 5.5), is_pelvis: false },
    HitboxTemplate { group: 2, bone_name: "ValveBiped.Bip01_Spine2", child_bone_name: Some("ValveBiped.Bip01_Spine4"), ref_min: Vec3::new(-2.5, -3.25, -5.75), ref_max: Vec3::new(11.5, 5.25, 5.75), is_pelvis: false },
    HitboxTemplate { group: 1, bone_name: "ValveBiped.Bip01_Neck1", child_bone_name: Some("ValveBiped.Bip01_Head1"), ref_min: Vec3::new(0.0, -2.0, -2.0), ref_max: Vec3::new(4.0, 2.0, 2.0), is_pelvis: false },
    HitboxTemplate { group: 1, bone_name: "ValveBiped.Bip01_Head1", child_bone_name: None, ref_min: Vec3::new(-0.8, -3.8, -3.05), ref_max: Vec3::new(7.2, 4.2, 2.45), is_pelvis: false },
    HitboxTemplate { group: 4, bone_name: "ValveBiped.Bip01_L_UpperArm", child_bone_name: Some("ValveBiped.Bip01_L_Forearm"), ref_min: Vec3::new(0.0, -1.9, -1.8), ref_max: Vec3::new(11.0, 1.7, 1.8), is_pelvis: false },
    HitboxTemplate { group: 4, bone_name: "ValveBiped.Bip01_L_Forearm", child_bone_name: Some("ValveBiped.Bip01_L_Hand"), ref_min: Vec3::new(0.5, -1.5, -1.5), ref_max: Vec3::new(11.5, 1.5, 1.5), is_pelvis: false },
    HitboxTemplate { group: 4, bone_name: "ValveBiped.Bip01_L_Hand", child_bone_name: Some("ValveBiped.Bip01_L_Finger2"), ref_min: Vec3::new(1.06, -1.29, -2.15), ref_max: Vec3::new(5.56, 0.41, 1.05), is_pelvis: false },
    HitboxTemplate { group: 5, bone_name: "ValveBiped.Bip01_R_UpperArm", child_bone_name: Some("ValveBiped.Bip01_R_Forearm"), ref_min: Vec3::new(0.0, -1.9, -1.8), ref_max: Vec3::new(11.0, 1.7, 1.8), is_pelvis: false },
    HitboxTemplate { group: 5, bone_name: "ValveBiped.Bip01_R_Forearm", child_bone_name: Some("ValveBiped.Bip01_R_Hand"), ref_min: Vec3::new(0.5, -1.5, -1.5), ref_max: Vec3::new(11.5, 1.5, 1.5), is_pelvis: false },
    HitboxTemplate { group: 5, bone_name: "ValveBiped.Bip01_R_Hand", child_bone_name: Some("ValveBiped.Bip01_R_Finger2"), ref_min: Vec3::new(1.06, -1.29, -2.15), ref_max: Vec3::new(5.56, 0.41, 1.05), is_pelvis: false },
];

fn compute_adaptive_rig_metrics(model: &RetargetedModel) -> AdaptiveRigMetrics {
    let mut metrics = AdaptiveRigMetrics::default();
    if model.proportion_skeleton.is_empty() {
        return metrics;
    }

    let prop_skel = if model.proportion_skeleton[0].world_matrix.w_axis.w == 0.0 {
        let mut copy = model.proportion_skeleton.clone();
        SmdSkeletonParser::recompute_world_matrices(&mut copy);
        copy
    } else {
        model.proportion_skeleton.clone()
    };

    let ref_skel = if !model.reference_skeleton.is_empty()
        && model.reference_skeleton[0].world_matrix.w_axis.w == 0.0
    {
        let mut copy = model.reference_skeleton.clone();
        SmdSkeletonParser::recompute_world_matrices(&mut copy);
        copy
    } else {
        model.reference_skeleton.clone()
    };

    for b in &prop_skel {
        metrics
            .prop_by_name
            .insert(b.name.to_ascii_lowercase(), b.clone());
    }
    for b in &ref_skel {
        metrics
            .ref_by_name
            .insert(b.name.to_ascii_lowercase(), b.clone());
    }

    let measure_height = |map: &HashMap<String, SmdBone>, fallback: f32| -> f32 {
        let Some(head) = map.get("valvebiped.bip01_head1") else {
            return fallback;
        };
        let foot_z = if let (Some(lf), Some(rf)) = (
            map.get("valvebiped.bip01_l_foot"),
            map.get("valvebiped.bip01_r_foot"),
        ) {
            lf.world_position().z.min(rf.world_position().z)
        } else if let Some(pel) = map.get("valvebiped.bip01_pelvis") {
            (pel.world_position().z - 35.0).max(0.0)
        } else {
            0.0
        };
        let h = head.world_position().z - foot_z;
        if h > 10.0 {
            h
        } else {
            fallback
        }
    };

    let ref_skel_h = measure_height(&metrics.ref_by_name, 57.0);
    let prop_skel_h = measure_height(&metrics.prop_by_name, ref_skel_h);
    metrics.height_scale = (prop_skel_h / ref_skel_h).clamp(0.45, 1.45);

    let torso_seg = metrics.get_segment_scale(
        "ValveBiped.Bip01_Pelvis",
        Some("ValveBiped.Bip01_Neck1"),
        metrics.height_scale,
    );
    metrics.torso_scale = (0.65 * torso_seg + 0.35 * metrics.height_scale).clamp(0.45, 1.45);

    let neck_head_seg = metrics.get_segment_scale(
        "ValveBiped.Bip01_Neck1",
        Some("ValveBiped.Bip01_Head1"),
        metrics.height_scale,
    );
    metrics.head_scale = (0.45 * neck_head_seg + 0.55 * metrics.height_scale).clamp(0.50, 1.40);

    metrics.shoulder_width_scale = if let (Some(p_la), Some(p_ra), Some(r_la), Some(r_ra)) = (
        metrics.get_prop("ValveBiped.Bip01_L_UpperArm"),
        metrics.get_prop("ValveBiped.Bip01_R_UpperArm"),
        metrics.get_ref("ValveBiped.Bip01_L_UpperArm"),
        metrics.get_ref("ValveBiped.Bip01_R_UpperArm"),
    ) {
        let ref_w = r_la.world_position().distance(r_ra.world_position());
        let prop_w = p_la.world_position().distance(p_ra.world_position());
        if ref_w > 1.0 {
            (prop_w / ref_w).clamp(0.45, 1.45)
        } else {
            metrics.torso_scale
        }
    } else {
        metrics.torso_scale
    };

    metrics.hip_width_scale = if let (Some(p_lt), Some(p_rt), Some(r_lt), Some(r_rt)) = (
        metrics.get_prop("ValveBiped.Bip01_L_Thigh"),
        metrics.get_prop("ValveBiped.Bip01_R_Thigh"),
        metrics.get_ref("ValveBiped.Bip01_L_Thigh"),
        metrics.get_ref("ValveBiped.Bip01_R_Thigh"),
    ) {
        let ref_w = r_lt.world_position().distance(r_rt.world_position());
        let prop_w = p_lt.world_position().distance(p_rt.world_position());
        if ref_w > 1.0 {
            (prop_w / ref_w).clamp(0.45, 1.45)
        } else {
            metrics.torso_scale
        }
    } else {
        metrics.torso_scale
    };

    // Gather local surface samples for tracked ValveBiped bones + global world bounds
    let mut tracked_ids: HashMap<i32, String> = HashMap::new();
    let mut inv_world_by_bone_id: HashMap<i32, Mat4> = HashMap::new();
    for b in &prop_skel {
        let lower = b.name.to_ascii_lowercase();
        if lower.starts_with("valvebiped.bip01_") && b.world_matrix.determinant().abs() > 1e-10 {
            tracked_ids.insert(b.id, lower);
            inv_world_by_bone_id.insert(b.id, b.world_matrix.inverse());
        }
    }

    let mut bone_samples_x: HashMap<String, Vec<f32>> = HashMap::new();
    let mut bone_samples_y: HashMap<String, Vec<f32>> = HashMap::new();
    let mut bone_samples_z: HashMap<String, Vec<f32>> = HashMap::new();

    let mut world_xs: Vec<f32> = Vec::with_capacity(2048);
    let mut world_ys: Vec<f32> = Vec::with_capacity(2048);
    let mut world_min_z = f32::INFINITY;
    let mut world_max_z = f32::NEG_INFINITY;

    let total_verts: usize = model
        .mesh_parts
        .iter()
        .filter(|p| p.export_mode == PartExportMode::AlwaysVisible)
        .map(|p| p.vertices.len())
        .sum();
    let stride = if total_verts > 24_000 {
        (total_verts / 12_000).max(1)
    } else {
        1
    };

    let mut head_core_y: Vec<f32> = Vec::with_capacity(256);
    let mut head_core_x: Vec<f32> = Vec::with_capacity(256);
    let mut spine4_back_y: Vec<f32> = Vec::with_capacity(256);
    let mut waist_abs_z: Vec<f32> = Vec::with_capacity(256);

    let inv_head = metrics
        .get_prop("ValveBiped.Bip01_Head1")
        .and_then(|b| inv_world_by_bone_id.get(&b.id).copied());
    let inv_spine4 = metrics
        .get_prop("ValveBiped.Bip01_Spine4")
        .and_then(|b| inv_world_by_bone_id.get(&b.id).copied());
    let inv_spine = metrics
        .get_prop("ValveBiped.Bip01_Spine")
        .and_then(|b| inv_world_by_bone_id.get(&b.id).copied());

    for part in &model.mesh_parts {
        if part.export_mode != PartExportMode::AlwaysVisible {
            continue;
        }
        let mut i = 0usize;
        while i < part.vertices.len() {
            let v = part.vertices[i];
            i += stride;
            if !v.position.is_finite() {
                continue;
            }

            world_xs.push(v.position.x);
            world_ys.push(v.position.y);
            if v.position.z < world_min_z {
                world_min_z = v.position.z;
            }
            if v.position.z > world_max_z {
                world_max_z = v.position.z;
            }

            let mut dom_bone = v.bone0;
            let mut dom_weight = v.weight0;
            if v.link_count >= 2 && v.weight1 > dom_weight {
                dom_bone = v.bone1;
                dom_weight = v.weight1;
            }
            if v.link_count >= 3 && v.weight2 > dom_weight {
                dom_bone = v.bone2;
                dom_weight = v.weight2;
            }

            if dom_weight < 0.35 {
                continue;
            }
            let Some(b_name_lower) = tracked_ids.get(&dom_bone) else {
                continue;
            };
            let inv_m = inv_world_by_bone_id[&dom_bone];
            let lp = inv_m.transform_point3(v.position);

            bone_samples_x
                .entry(b_name_lower.clone())
                .or_default()
                .push(lp.x);
            bone_samples_y
                .entry(b_name_lower.clone())
                .or_default()
                .push(lp.y);
            bone_samples_z
                .entry(b_name_lower.clone())
                .or_default()
                .push(lp.z);

            if inv_head.is_some() && b_name_lower == "valvebiped.bip01_head1" {
                if lp.x >= -1.0 * metrics.head_scale
                    && lp.x <= 10.5 * metrics.head_scale
                    && lp.z.abs() <= 5.0 * metrics.head_scale
                    && lp.y >= -7.5 * metrics.head_scale
                    && lp.y <= 7.5 * metrics.head_scale
                {
                    head_core_x.push(lp.x);
                    head_core_y.push(lp.y);
                }
            } else if let Some(inv_s4) = inv_spine4 {
                if b_name_lower == "valvebiped.bip01_spine4"
                    || b_name_lower == "valvebiped.bip01_spine2"
                {
                    let s4p = if b_name_lower == "valvebiped.bip01_spine4" {
                        lp
                    } else {
                        inv_s4.transform_point3(v.position)
                    };
                    if s4p.x >= -7.0 * metrics.torso_scale
                        && s4p.x <= 6.0 * metrics.torso_scale
                        && s4p.z.abs() <= 6.5 * metrics.shoulder_width_scale
                        && s4p.y <= 1.0
                        && s4p.y >= -9.0 * metrics.torso_scale
                    {
                        spine4_back_y.push(s4p.y);
                    }
                } else if let Some(inv_sp) = inv_spine {
                    if b_name_lower == "valvebiped.bip01_spine"
                        || b_name_lower == "valvebiped.bip01_pelvis"
                    {
                        let sp = if b_name_lower == "valvebiped.bip01_spine" {
                            lp
                        } else {
                            inv_sp.transform_point3(v.position)
                        };
                        if sp.x >= -6.0 * metrics.torso_scale
                            && sp.x <= 5.0 * metrics.torso_scale
                            && sp.z.abs() <= 12.0 * metrics.hip_width_scale
                        {
                            waist_abs_z.push(sp.z.abs());
                        }
                    }
                }
            } else if let Some(inv_sp) = inv_spine {
                if b_name_lower == "valvebiped.bip01_spine"
                    || b_name_lower == "valvebiped.bip01_pelvis"
                {
                    let sp = if b_name_lower == "valvebiped.bip01_spine" {
                        lp
                    } else {
                        inv_sp.transform_point3(v.position)
                    };
                    if sp.x >= -6.0 * metrics.torso_scale
                        && sp.x <= 5.0 * metrics.torso_scale
                        && sp.z.abs() <= 12.0 * metrics.hip_width_scale
                    {
                        waist_abs_z.push(sp.z.abs());
                    }
                }
            }
        }
    }

    for (b_name, mut xs) in bone_samples_x {
        if xs.len() < 4 {
            continue;
        }
        let mut ys = bone_samples_y.remove(&b_name).unwrap_or_default();
        let mut zs = bone_samples_z.remove(&b_name).unwrap_or_default();
        let count = xs.len();
        metrics.bone_surface.insert(
            b_name,
            BoneLocalSurfaceBounds {
                valid: true,
                min: Vec3::new(quantile(&mut xs, 0.05), quantile(&mut ys, 0.05), quantile(&mut zs, 0.05)),
                max: Vec3::new(quantile(&mut xs, 0.95), quantile(&mut ys, 0.95), quantile(&mut zs, 0.95)),
                sample_count: count,
            },
        );
    }

    if head_core_y.len() >= 6 {
        let front_y = quantile(&mut head_core_y, 0.05);
        metrics.head_front_local_y =
            front_y.clamp(-6.0 * metrics.head_scale, -1.5 * metrics.head_scale);
        metrics.has_head_front_surface = true;
        let head_top = quantile(&mut head_core_x, 0.95);
        metrics.head_height_inches =
            head_top.clamp(4.0 * metrics.head_scale, 11.0 * metrics.head_scale);
    } else {
        metrics.head_front_local_y = -2.79 * metrics.head_scale;
        metrics.head_height_inches = 7.2 * metrics.head_scale;
    }

    if spine4_back_y.len() >= 6 {
        let back_y = quantile(&mut spine4_back_y, 0.08);
        metrics.spine4_back_local_y =
            back_y.clamp(-6.5 * metrics.torso_scale, -1.5 * metrics.torso_scale);
        metrics.has_back_surface = true;
    } else {
        metrics.spine4_back_local_y = -4.2 * metrics.torso_scale;
    }

    if waist_abs_z.len() >= 6 {
        let half_w = quantile(&mut waist_abs_z, 0.90);
        metrics.waist_half_width =
            half_w.clamp(2.8 * metrics.hip_width_scale, 9.0 * metrics.hip_width_scale);
        metrics.has_waist_surface = true;
    } else {
        metrics.waist_half_width = 6.2 * metrics.hip_width_scale;
    }

    // Compute adaptive $EyePosition
    let eye_local_offset = compute_adaptive_attachment_offset(
        "eyes",
        "ValveBiped.Bip01_Head1",
        Vec3::new(4.04, -2.79, 0.06),
        &metrics,
    );
    let eye_z = if let Some(h_bone) = metrics.get_prop("ValveBiped.Bip01_Head1") {
        let eye_world = h_bone.world_matrix.transform_point3(eye_local_offset);
        eye_world.z.clamp(24.0, 84.0)
    } else {
        (68.0 * metrics.height_scale).clamp(24.0, 84.0)
    };
    metrics.eye_position = Vec3::new(0.0, 0.0, eye_z);

    // Compute adaptive $BBox
    let estimated_top_z = if let Some(hb_top) = metrics.get_prop("ValveBiped.Bip01_Head1") {
        hb_top.world_position().z + metrics.head_height_inches
    } else {
        72.0 * metrics.height_scale
    };

    if world_xs.len() >= 12 && world_min_z.is_finite() {
        let min_x = (quantile(&mut world_xs, 0.02) - 1.5).clamp(-22.0, -6.0);
        let max_x = (quantile(&mut world_xs, 0.98) + 1.5).clamp(6.0, 22.0);
        let min_y = (quantile(&mut world_ys, 0.02) - 1.5).clamp(-22.0, -6.0);
        let max_y = (quantile(&mut world_ys, 0.98) + 1.5).clamp(6.0, 22.0);
        let min_z = world_min_z.min(0.0).clamp(-4.0, 0.0);
        let max_z = world_max_z.max(estimated_top_z).clamp(28.0, 96.0);
        metrics.bbox_min = Vec3::new(min_x, min_y, min_z);
        metrics.bbox_max = Vec3::new(max_x, max_y, max_z);
    } else {
        let xy_half = (13.0 * metrics.height_scale.sqrt()).clamp(7.5, 18.0);
        metrics.bbox_min = Vec3::new(-xy_half, -xy_half, 0.0);
        metrics.bbox_max = Vec3::new(xy_half, xy_half, estimated_top_z.clamp(28.0, 96.0));
    }

    // Compute adaptive $IllumPosition at torso center
    if let (Some(s2_bone), Some(pel_bone)) = (
        metrics.get_prop("ValveBiped.Bip01_Spine2"),
        metrics.get_prop("ValveBiped.Bip01_Pelvis"),
    ) {
        let mid = pel_bone.world_position().lerp(s2_bone.world_position(), 0.55);
        metrics.illum_position = Vec3::new(mid.x, mid.y, mid.z.clamp(12.0, 60.0));
    } else {
        metrics.illum_position = Vec3::new(
            0.5 * (metrics.bbox_min.x + metrics.bbox_max.x),
            0.5 * (metrics.bbox_min.y + metrics.bbox_max.y),
            0.52 * metrics.bbox_max.z,
        );
    }

    metrics
}

fn compute_adaptive_attachment_offset(
    name: &str,
    bone_name: &str,
    ref_offset: Vec3,
    metrics: &AdaptiveRigMetrics,
) -> Vec3 {
    if ref_offset.length_squared() < 1e-6 {
        return Vec3::ZERO;
    }

    let lower = name.to_ascii_lowercase();
    match lower.as_str() {
        "eyes" => {
            let eye_up = if metrics.has_head_front_surface {
                (0.50 * (ref_offset.x * metrics.head_scale + 0.52 * metrics.head_height_inches))
                    .clamp(1.6, 6.2)
            } else {
                ref_offset.x * metrics.head_scale
            };
            let eye_front_y = if metrics.has_head_front_surface {
                metrics.head_front_local_y
            } else {
                ref_offset.y * metrics.head_scale
            };
            Vec3::new(eye_up, eye_front_y, ref_offset.z * metrics.head_scale)
        }
        "mouth" => {
            let mouth_up = (ref_offset.x * metrics.head_scale).clamp(0.25, 2.5);
            let mouth_front_y = if metrics.has_head_front_surface {
                (metrics.head_front_local_y - 0.55 * metrics.head_scale)
                    .clamp(-6.8 * metrics.head_scale, -1.8 * metrics.head_scale)
            } else {
                ref_offset.y * metrics.head_scale
            };
            Vec3::new(mouth_up, mouth_front_y, ref_offset.z * metrics.head_scale)
        }
        "forward" | "cigarette" => {
            let front_y = if metrics.has_head_front_surface {
                (metrics.head_front_local_y - 0.25 * metrics.head_scale)
                    .clamp(-6.5 * metrics.head_scale, -1.5 * metrics.head_scale)
            } else {
                ref_offset.y * metrics.head_scale
            };
            Vec3::new(
                ref_offset.x * metrics.head_scale,
                front_y,
                ref_offset.z * metrics.head_scale,
            )
        }
        "medkit" | "primary" | "melee" => {
            let back_pad = match lower.as_str() {
                "medkit" => 0.85 * metrics.torso_scale,
                "melee" => 0.65 * metrics.torso_scale,
                _ => 0.45 * metrics.torso_scale,
            };
            let back_y = if metrics.has_back_surface {
                (metrics.spine4_back_local_y - back_pad)
                    .clamp(-7.2 * metrics.torso_scale, -1.9 * metrics.torso_scale)
            } else {
                ref_offset.y * metrics.torso_scale
            };
            Vec3::new(
                ref_offset.x * metrics.torso_scale,
                back_y,
                ref_offset.z * metrics.shoulder_width_scale,
            )
        }
        "molotov" | "pills" | "grenade" => {
            let sign_z = if ref_offset.z >= 0.0 { 1.0 } else { -1.0 };
            let side_z = if metrics.has_waist_surface {
                sign_z * (metrics.waist_half_width + 0.65 * metrics.height_scale).clamp(3.0, 9.5)
            } else {
                ref_offset.z * metrics.hip_width_scale
            };
            let depth_scale = metrics.torso_scale.min(metrics.hip_width_scale);
            Vec3::new(
                ref_offset.x * metrics.torso_scale,
                ref_offset.y * depth_scale,
                side_z,
            )
        }
        "pistol" | "eholster" => {
            let is_left = bone_name.to_ascii_lowercase().contains("_l_");
            let calf_name = if is_left {
                "ValveBiped.Bip01_L_Calf"
            } else {
                "ValveBiped.Bip01_R_Calf"
            };
            let thigh_scale =
                metrics.get_segment_scale(bone_name, Some(calf_name), metrics.height_scale);
            let sign_z = if ref_offset.z >= 0.0 { 1.0 } else { -1.0 };
            let side_z = if let Some(tb) = metrics.get_surface(bone_name).filter(|s| s.valid) {
                let outer_z = if sign_z > 0.0 {
                    tb.max.z.max(1.5)
                } else {
                    (-tb.min.z).max(1.5)
                };
                sign_z * (outer_z + 0.45 * thigh_scale).clamp(2.0, 6.5)
            } else {
                ref_offset.z * thigh_scale
            };
            Vec3::new(
                ref_offset.x * thigh_scale,
                ref_offset.y * thigh_scale,
                side_z,
            )
        }
        "bleedout" | "lfoot" | "rfoot" => ref_offset * metrics.height_scale,
        "survivor_light" => Vec3::new(
            ref_offset.x * metrics.torso_scale,
            ref_offset.y * metrics.height_scale.clamp(0.70, 1.15),
            ref_offset.z * metrics.torso_scale,
        ),
        "attach_l_shoulderbladeaim" | "attach_r_shoulderbladeaim" => Vec3::new(
            ref_offset.x * metrics.torso_scale,
            ref_offset.y * metrics.torso_scale,
            ref_offset.z * metrics.shoulder_width_scale,
        ),
        _ => ref_offset * metrics.height_scale,
    }
}

fn build_adaptive_attachments(
    surv: &SurvivorTemplateInfo,
    metrics: &AdaptiveRigMetrics,
) -> Vec<String> {
    let mut result = Vec::with_capacity(surv.attachments.len() + 2);
    let mut seen: HashSet<String> = HashSet::new();

    let mut emit_from_macro = |macro_line: &str| {
        if let Some(parsed) = AttachmentTemplate::parse_macro(macro_line) {
            if !seen.insert(parsed.name.to_ascii_lowercase()) {
                return;
            }
            let adapted = compute_adaptive_attachment_offset(
                &parsed.name,
                &parsed.bone_name,
                parsed.local_offset,
                metrics,
            );
            result.push(format!(
                "$Attachment \"{}\" \"{}\" {:.2} {:.2} {:.2} rotate {:.2} {:.2} {:.2}",
                parsed.name,
                parsed.bone_name,
                adapted.x,
                adapted.y,
                adapted.z,
                parsed.rotate_angles.x,
                parsed.rotate_angles.y,
                parsed.rotate_angles.z
            ));
        } else {
            result.push(macro_line.to_owned());
        }
    };

    for &raw in &surv.attachments {
        emit_from_macro(raw);
    }
    for &mandatory in QcGenerator::MANDATORY_ATTACHMENT_NAMES {
        if let Some(macro_line) = SurvivorCatalog::attachment_macro_for(surv.kind, mandatory) {
            emit_from_macro(macro_line);
        }
    }

    result
}

fn build_adaptive_hitboxes(metrics: &AdaptiveRigMetrics) -> Vec<String> {
    let mut lines = Vec::with_capacity(STANDARD_L4D_HITBOXES.len());

    for hb in STANDARD_L4D_HITBOXES {
        let seg_scale =
            metrics.get_segment_scale(hb.bone_name, hb.child_bone_name, metrics.height_scale);
        let girth_scale = (seg_scale * metrics.height_scale).sqrt().clamp(0.50, 1.35);

        let (mut min, mut max) = if hb.is_pelvis {
            (
                Vec3::new(
                    hb.ref_min.x * metrics.hip_width_scale,
                    hb.ref_min.y * metrics.torso_scale,
                    hb.ref_min.z * girth_scale,
                ),
                Vec3::new(
                    hb.ref_max.x * metrics.hip_width_scale,
                    hb.ref_max.y * metrics.torso_scale,
                    hb.ref_max.z * girth_scale,
                ),
            )
        } else if hb.bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_Head1") {
            (hb.ref_min * metrics.head_scale, hb.ref_max * metrics.head_scale)
        } else if hb.bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_Spine1")
            || hb.bone_name.eq_ignore_ascii_case("ValveBiped.Bip01_Spine2")
        {
            let width_scale = if hb.bone_name.to_ascii_lowercase().contains("spine2") {
                metrics.shoulder_width_scale
            } else {
                metrics.hip_width_scale
            };
            (
                Vec3::new(
                    hb.ref_min.x * metrics.torso_scale,
                    hb.ref_min.y * girth_scale,
                    hb.ref_min.z * width_scale,
                ),
                Vec3::new(
                    hb.ref_max.x * metrics.torso_scale,
                    hb.ref_max.y * girth_scale,
                    hb.ref_max.z * width_scale,
                ),
            )
        } else {
            (
                Vec3::new(
                    hb.ref_min.x * seg_scale,
                    hb.ref_min.y * girth_scale,
                    hb.ref_min.z * girth_scale,
                ),
                Vec3::new(
                    hb.ref_max.x * seg_scale,
                    hb.ref_max.y * girth_scale,
                    hb.ref_max.z * girth_scale,
                ),
            )
        };

        if let Some(surf) = metrics
            .get_surface(hb.bone_name)
            .filter(|s| s.valid && s.sample_count >= 8)
        {
            let clamp_safe = |v: f32, lo: f32, hi: f32| -> f32 {
                if lo <= hi {
                    v.clamp(lo, hi)
                } else {
                    0.5 * (lo + hi)
                }
            };
            let clamped_surf_min = Vec3::new(
                clamp_safe(surf.min.x, min.x * 1.4 - 1.5, max.x - 0.8),
                clamp_safe(surf.min.y, min.y * 1.4 - 1.5, max.y - 0.8),
                clamp_safe(surf.min.z, min.z * 1.4 - 1.5, max.z - 0.8),
            );
            let clamped_surf_max = Vec3::new(
                clamp_safe(surf.max.x, min.x + 0.8, max.x * 1.4 + 1.5),
                clamp_safe(surf.max.y, min.y + 0.8, max.y * 1.4 + 1.5),
                clamp_safe(surf.max.z, min.z + 0.8, max.z * 1.4 + 1.5),
            );
            min = min.lerp(clamped_surf_min, 0.35);
            max = max.lerp(clamped_surf_max, 0.35);
        }

        let ensure_min_span = |lo: &mut f32, hi: &mut f32, min_span: f32| {
            if *hi - *lo < min_span {
                let mid = 0.5 * (*lo + *hi);
                *lo = mid - 0.5 * min_span;
                *hi = mid + 0.5 * min_span;
            }
        };
        let min_span = 1.2 * metrics.height_scale.clamp(0.5, 1.0);
        ensure_min_span(&mut min.x, &mut max.x, min_span);
        ensure_min_span(&mut min.y, &mut max.y, min_span);
        ensure_min_span(&mut min.z, &mut max.z, min_span);

        lines.push(format!(
            "$HBox {} \"{}\" {:.2} {:.2} {:.2} {:.2} {:.2} {:.2}",
            hb.group, hb.bone_name, min.x, min.y, min.z, max.x, max.y, max.z
        ));
    }

    lines
}

fn is_leg_attached(bone: &SmdBone, skeleton: &[SmdBone]) -> bool {
    let mut cur = bone.parent_id;
    let mut guard = 0usize;
    while cur >= 0 && (cur as usize) < skeleton.len() && guard < skeleton.len() {
        guard += 1;
        let name = &skeleton[cur as usize].name;
        if name.len() >= 11 && name[..11].eq_ignore_ascii_case("ValveBiped.") {
            let lower = name.to_ascii_lowercase();
            return lower.ends_with("_thigh")
                || lower.ends_with("_calf")
                || lower.ends_with("_foot")
                || lower.ends_with("_toe0");
        }
        cur = skeleton[cur as usize].parent_id;
    }
    false
}

fn is_lower_limb_or_pelvis_attached(bone: &SmdBone, skeleton: &[SmdBone]) -> bool {
    let mut cur = bone.parent_id;
    let mut guard = 0usize;
    while cur >= 0 && (cur as usize) < skeleton.len() && guard < skeleton.len() {
        guard += 1;
        let name = &skeleton[cur as usize].name;
        if name.len() >= 11 && name[..11].eq_ignore_ascii_case("ValveBiped.") {
            let lower = name.to_ascii_lowercase();
            return lower == "valvebiped.bip01_pelvis"
                || lower.ends_with("_thigh")
                || lower.ends_with("_calf")
                || lower.ends_with("_foot")
                || lower.ends_with("_toe0");
        }
        cur = skeleton[cur as usize].parent_id;
    }
    false
}

fn quantile(list: &mut [f32], q: f32) -> f32 {
    list.sort_by(|a, b| a.total_cmp(b));
    let idx = (((list.len() - 1) as f32 * q).round() as usize).min(list.len() - 1);
    list[idx]
}

fn fnv1a_32_lower(seed: &str) -> u32 {
    let mut hash = 2_166_136_261u32;
    for unit in seed.trim().to_lowercase().encode_utf16() {
        hash ^= unit as u32;
        hash = hash.wrapping_mul(16_777_619u32);
    }
    hash
}

fn fmt_trim_3(v: f32) -> String {
    let s = format!("{v:.3}");
    let trimmed = s.trim_end_matches('0').trim_end_matches('.');
    if trimmed == "-0" || trimmed.is_empty() {
        "0".to_owned()
    } else {
        trimmed.to_owned()
    }
}

fn fmt_trim_2(v: f32) -> String {
    let s = format!("{v:.2}");
    let trimmed = s.trim_end_matches('0').trim_end_matches('.');
    if trimmed == "-0" || trimmed.is_empty() {
        "0".to_owned()
    } else {
        trimmed.to_owned()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::exporters::smd_writer::BodygroupDefinition;

    #[test]
    fn qc_generator_emits_full_l4d2_structure_for_all_8_survivors() {
        for kind in SurvivorId::ALL {
            let mut model = RetargetedModel::for_survivor(kind);
            model.reference_skeleton = SurvivorCatalog::load_reference_skeleton(kind);
            model.proportion_skeleton = model.reference_skeleton.clone();
            model.viewmodel_skeleton = SurvivorCatalog::load_viewmodel_skeleton(kind);

            // Add a hair jigglebone attached to Head1
            let head_id = model
                .proportion_skeleton
                .iter()
                .find(|b| b.name.eq_ignore_ascii_case("ValveBiped.Bip01_Head1"))
                .map(|b| b.id)
                .unwrap_or(0);
            let jiggle_id = model.proportion_skeleton.len() as i32;
            model.proportion_skeleton.push(SmdBone {
                id: jiggle_id,
                name: "Hair_Back_01".to_owned(),
                parent_id: head_id,
                is_jiggle_bone: true,
                jiggle_length_inches: 8.5,
                ..Default::default()
            });

            let mut manifest = SmdExportManifest::default();
            manifest.always_visible_chunks.push("body_part0.smd".to_owned());
            manifest.viewmodel_arms_chunks.push("v_arms.smd".to_owned());
            for i in 0..31 {
                manifest.bodygroups.push(BodygroupDefinition {
                    name: format!("bg_{i}"),
                    studio_smd_files: vec![format!("bg_{i}.smd")],
                    include_blank: true,
                });
            }

            let opts = ConvertOptions {
                target_survivor: kind,
                enable_proportion_trick: true,
                enable_jiggle_bones: true,
                ..Default::default()
            };

            let declare_qci = format!("declare_{}.qci", model.survivor.codename);
            let shim_rel =
                QcGenerator::build_proportions_shim_model_rel_path(kind, "models/manikin/test/");
            let (qc, jiggle_count) = QcGenerator::build_survivor_qc_text(
                &model,
                &manifest,
                &opts,
                "models/manikin/test/",
                &declare_qci,
                Some(&shim_rel),
            );

            assert_eq!(jiggle_count, 1);
            assert!(qc.contains(&format!("$ModelName \"{}\"", model.survivor.model_path)));
            assert!(qc.contains("$CDMaterials \"models/manikin/test/\""));
            assert_eq!(qc.matches("$BodyGroup ").count(), 31);
            assert!(qc.contains("$HBoxSet \"L4D\""));
            assert_eq!(qc.matches("$HBox ").count(), 17);
            assert!(qc.contains("$EyePosition "));
            assert!(qc.contains("$JiggleBone \"Hair_Back_01\""));
            assert!(qc.contains("$CollisionJoints \"physics.smd\""));
            assert!(qc.contains(&format!("$IncludeModel \"{shim_rel}\"")));

            // Verify all 11 mandatory attachments are present
            for &att in QcGenerator::MANDATORY_ATTACHMENT_NAMES {
                assert!(
                    qc.contains(&format!("$Attachment \"{att}\"")),
                    "{kind:?} missing mandatory attachment {att}"
                );
            }

            // Francis & Louis include declare_*.qci and omit inline ragdoll; others emit inline ragdoll
            if QcGenerator::requires_root_declare_sequences(kind) {
                assert!(qc.contains(&format!("$Include \"{declare_qci}\"")));
                assert!(!qc.contains("$Sequence \"ragdoll\""));
            } else {
                assert!(!qc.contains(&format!("$Include \"{declare_qci}\"")));
                assert!(qc.contains("$Sequence \"ragdoll\""));
            }

            // 1P viewmodel arms QC
            let vm_qc = QcGenerator::build_viewmodel_qc_text(
                &model,
                &manifest.viewmodel_arms_chunks,
                "models/manikin/test/",
            );
            assert!(vm_qc.contains(&format!("$ModelName \"{}\"", model.survivor.v_arms_model_path)));
            assert!(vm_qc.contains("$Body \"arms\" \"v_arms.smd\""));
            assert!(vm_qc.contains("$Sequence \"idle\" \"v_arms.smd\" fps 30"));
            let mut vm_bonemerge_count = 0usize;
            for line in vm_qc.lines() {
                if let Some(rest) = line.strip_prefix("$BoneMerge \"") {
                    let bone_name = rest.trim_end_matches('"');
                    vm_bonemerge_count += 1;
                    assert!(
                        is_universal_vm_arm_bone(bone_name),
                        "{kind:?} v_arms QC must only emit $BoneMerge for the 36 universal arm/hand/finger bones, found '{bone_name}'"
                    );
                    assert!(
                        !crate::source_engine::is_viewmodel_helper_bone_name(
                            &bone_name.to_ascii_lowercase()
                        ),
                        "{kind:?} v_arms QC must never emit $BoneMerge for non-core helper bone '{bone_name}'"
                    );
                }
            }
            assert_eq!(
                vm_bonemerge_count, 36,
                "{kind:?} v_arms QC must emit exactly 36 universal $BoneMerge bones"
            );
        }
    }

    #[test]
    fn qc_generator_writes_all_files_including_companion_and_shim_to_disk() {
        let temp_dir = std::env::temp_dir().join(format!(
            "manikin_qc_disk_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&temp_dir);

        let mut model = RetargetedModel::for_survivor(SurvivorId::Francis);
        model.reference_skeleton = SurvivorCatalog::load_reference_skeleton(SurvivorId::Francis);
        model.proportion_skeleton = model.reference_skeleton.clone();
        model.viewmodel_skeleton = SurvivorCatalog::load_viewmodel_skeleton(SurvivorId::Francis);

        let mut manifest = SmdExportManifest::default();
        manifest.always_visible_chunks.push("body_part0.smd".to_owned());
        manifest.viewmodel_arms_chunks.push("v_arms.smd".to_owned());

        let opts = ConvertOptions {
            target_survivor: SurvivorId::Francis,
            enable_proportion_trick: true,
            ..Default::default()
        };

        let res = QcGenerator::generate_with_companion_and_shim(
            &model,
            &manifest,
            &opts,
            &temp_dir,
            "models/manikin/francis_test/",
        )
        .expect("generate qc");

        assert!(res.main_qc_path.exists());
        assert!(res.viewmodel_qc_path.as_ref().unwrap().exists());
        assert!(res.proportions_qc_path.as_ref().unwrap().exists());
        assert!(res.proportions_shim_qc_path.as_ref().unwrap().exists());
        assert!(temp_dir.join("declare_biker.qci").exists());

        let prop_qc = fs::read_to_string(res.proportions_qc_path.unwrap()).unwrap();
        assert!(prop_qc.contains("$Sequence \"proportions\" \"a_proportions\""));
        assert!(prop_qc.contains("predelta"));
        assert!(prop_qc.contains("autoplay"));

        let shim_qc = fs::read_to_string(res.proportions_shim_qc_path.unwrap()).unwrap();
        assert!(shim_qc.contains(res.proportions_model_rel_path.as_deref().unwrap()));

        let _ = fs::remove_dir_all(&temp_dir);
    }
}
