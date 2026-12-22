//! Automated 8-survivor zero-A-pose regression gate (Manikin v2 Baton M1).
//!
//! Enforces exact parity with official Valve L4D2 survivor MDLs across all 8 slots:
//! - Full official reference skeleton preservation (71/72/77/79 bones, zero loss, intact hierarchy)
//! - Exact per-survivor `$IKChain` (5 vs 4), `$PoseParameter` (6 vs 4), `$IKAutoPlayLock` (2),
//!   and full-reference `$bonemerge` coverage in root QC
//! - Fixed 4-chain `$IKChain` in `manikin_prop_*.qc` and strict末位 `manikin_prop_shim` `$IncludeModel` order
//! - Zero A-pose playable sequence stubs in `biker.qci` / `manager.qci`, real 3x4 `francis_AimMatrix_Rifle_Running`,
//!   5-ikrule `animHack`, and non-A-pose melee `idle_axe_mdl.smd` generation for Francis
//! - Complete presence of critical medical / throwable / melee / shove / incap / ledge sequences

use std::collections::{HashMap, HashSet};
use std::fs;

use glam::Vec3;
use manikin_core::embedded::{declare_sequences_qci, SurvivorCatalog};
use manikin_core::exporters::{QcGenerator, RetargetedModel, SmdExportManifest, SmdWriter};
use manikin_core::models::{
    AvatarBone, AvatarScene, ConvertOptions, HumanoidBone, RetargetOptions, SmdBone,
    SmdSkeletonParser, SurvivorId,
};
use manikin_core::retarget::{
    build_clean_core_reference_skeleton, build_core_proportion_skeleton_and_collapse,
};

fn expected_official_bone_count(kind: SurvivorId) -> usize {
    match kind {
        SurvivorId::Zoey => 72,
        SurvivorId::Rochelle => 77,
        SurvivorId::Coach => 79,
        SurvivorId::Nick
        | SurvivorId::Ellis
        | SurvivorId::Bill
        | SurvivorId::Francis
        | SurvivorId::Louis => 71,
    }
}

fn extract_qc_block<'a>(text: &'a str, header_prefix: &str) -> &'a str {
    let start = text
        .find(header_prefix)
        .unwrap_or_else(|| panic!("missing block starting with `{header_prefix}`"));
    let rest = &text[start..];
    let end = rest
        .find("\n}")
        .unwrap_or_else(|| panic!("unterminated block `{header_prefix}`"));
    &rest[..end + 2]
}

#[test]
fn all_8_survivors_preserve_exact_official_reference_skeleton_and_hierarchy() {
    for kind in SurvivorId::ALL {
        let full = SurvivorCatalog::load_reference_skeleton(kind);
        let core = build_clean_core_reference_skeleton(&full);
        let expected = expected_official_bone_count(kind);

        assert_eq!(
            full.len(),
            expected,
            "{kind:?} embedded reference SMD bone count mismatch"
        );
        assert_eq!(
            core.len(),
            expected,
            "{kind:?} build_clean_core_reference_skeleton lost official bones"
        );

        let full_by_id: HashMap<i32, &SmdBone> = full.iter().map(|b| (b.id, b)).collect();
        let core_by_id: HashMap<i32, &SmdBone> = core.iter().map(|b| (b.id, b)).collect();
        let core_by_name: HashMap<String, &SmdBone> = core
            .iter()
            .map(|b| (b.name.to_ascii_lowercase(), b))
            .collect();

        for orig in &full {
            let preserved = core_by_name
                .get(&orig.name.to_ascii_lowercase())
                .unwrap_or_else(|| panic!("{kind:?} missing official bone {}", orig.name));
            let orig_parent = if orig.parent_id >= 0 {
                full_by_id.get(&orig.parent_id).map(|p| p.name.as_str())
            } else {
                None
            };
            let core_parent = if preserved.parent_id >= 0 {
                core_by_id.get(&preserved.parent_id).map(|p| p.name.as_str())
            } else {
                None
            };
            assert_eq!(
                core_parent, orig_parent,
                "{kind:?} parent hierarchy mismatch for {}",
                orig.name
            );
        }

        // All 11 official weapon/clip/bolt bones must survive without loss
        for weapon_bone in [
            "valvebiped.weapon_bone",
            "valvebiped.l_weapon_bone",
            "valvebiped.weapon_bone_clip",
            "valvebiped.weapon_bone_extra",
            "valvebiped.weapon_bone_clip2",
            "valvebiped.weapon_bone_clip2_bullets",
            "valvebiped.weapon_bolt_l",
            "valvebiped.weapon_bone_clip_bullets",
            "valvebiped.weapon_bolt",
            "valvebiped.weapon_bolt_opposite",
            "valvebiped.weapon_charger",
        ] {
            assert!(
                core_by_name.contains_key(weapon_bone),
                "{kind:?} missing official weapon bone {weapon_bone}"
            );
        }
    }
}

#[test]
fn weapon_child_bones_scale_left_hand_and_preserve_unscaled_right_weapon_attachments() {
    let full = SurvivorCatalog::load_reference_skeleton(SurvivorId::Nick);
    let ref_skel = build_clean_core_reference_skeleton(&full);

    let mut scene = AvatarScene::default();
    let mut src_pos = Vec::new();
    let mut src_weights = Vec::new();

    let add_bone = |scene: &mut AvatarScene,
                    src_pos: &mut Vec<Vec3>,
                    src_weights: &mut Vec<f64>,
                    parent: i32,
                    name: &str,
                    role: HumanoidBone,
                    pos: Vec3|
     -> i32 {
        let idx = scene.bones.len() as i32;
        scene.bones.push(AvatarBone {
            index: idx,
            parent_index: parent,
            name: name.to_owned(),
            humanoid_role: role,
            ..Default::default()
        });
        src_pos.push(pos);
        src_weights.push(10.0);
        idx
    };

    let hips = add_bone(
        &mut scene,
        &mut src_pos,
        &mut src_weights,
        -1,
        "Hips",
        HumanoidBone::Hips,
        Vec3::new(0.0, 0.0, 36.0),
    );
    let spine = add_bone(
        &mut scene,
        &mut src_pos,
        &mut src_weights,
        hips,
        "Spine",
        HumanoidBone::Spine,
        Vec3::new(0.0, 0.0, 42.0),
    );
    let chest = add_bone(
        &mut scene,
        &mut src_pos,
        &mut src_weights,
        spine,
        "Chest",
        HumanoidBone::Chest,
        Vec3::new(0.0, 0.0, 50.0),
    );
    let l_fa = add_bone(
        &mut scene,
        &mut src_pos,
        &mut src_weights,
        chest,
        "L_Forearm",
        HumanoidBone::LeftLowerArm,
        Vec3::new(14.0, 0.0, 52.0),
    );
    let l_ha = add_bone(
        &mut scene,
        &mut src_pos,
        &mut src_weights,
        l_fa,
        "L_Hand",
        HumanoidBone::LeftHand,
        Vec3::new(22.0, 0.0, 52.0),
    );
    // Deliberately smaller left palm (~0.75x) so left_hand_scale != 1.0
    add_bone(
        &mut scene,
        &mut src_pos,
        &mut src_weights,
        l_ha,
        "L_Middle",
        HumanoidBone::LeftMiddleProximal,
        Vec3::new(24.5, 0.0, 52.0),
    );

    let res = build_core_proportion_skeleton_and_collapse(
        &scene,
        &ref_skel,
        &src_pos,
        &src_weights,
        124,
        &RetargetOptions::default(),
        None,
    );

    let ref_by_name: HashMap<String, &SmdBone> = ref_skel
        .iter()
        .map(|b| (b.name.to_ascii_lowercase(), b))
        .collect();
    let prop_by_name: HashMap<String, &SmdBone> = res
        .skeleton
        .iter()
        .map(|b| (b.name.to_ascii_lowercase(), b))
        .collect();

    // Unscaled weapon_bone* children must match rb.local_position exactly
    for unscaled in [
        "valvebiped.weapon_bone_clip",
        "valvebiped.weapon_bone_extra",
        "valvebiped.weapon_bolt",
        "valvebiped.weapon_bolt_opposite",
        "valvebiped.weapon_charger",
        "valvebiped.weapon_bone_clip_bullets",
        "valvebiped.weapon_bone_clip2_bullets",
    ] {
        let rb = ref_by_name[unscaled];
        let pb = prop_by_name[unscaled];
        assert!(
            pb.local_position.distance(rb.local_position) < 1e-5,
            "{unscaled} should keep unscaled local_position: ref={:?} prop={:?}",
            rb.local_position,
            pb.local_position
        );
    }

    // Left-hand-scaled weapon bones must share the same scale ratio as L_weapon_bone
    let ref_l_wpn = ref_by_name["valvebiped.l_weapon_bone"].local_position;
    let prop_l_wpn = prop_by_name["valvebiped.l_weapon_bone"].local_position;
    let l_scale = prop_l_wpn.length() / ref_l_wpn.length();
    for left_scaled in ["valvebiped.weapon_bone_clip2", "valvebiped.weapon_bolt_l"] {
        let rb = ref_by_name[left_scaled];
        let pb = prop_by_name[left_scaled];
        let expected_pos = rb.local_position * l_scale;
        assert!(
            pb.local_position.distance(expected_pos) < 1e-4,
            "{left_scaled} must scale by left_hand_scale ({l_scale}): expected={expected_pos:?} got={:?}",
            pb.local_position
        );
    }
}

#[test]
fn all_8_survivors_emit_exact_root_and_companion_qc_ik_pose_autoplay_bonemerge_and_include_order() {
    for kind in SurvivorId::ALL {
        let mut model = RetargetedModel::for_survivor(kind);
        let full = SurvivorCatalog::load_reference_skeleton(kind);
        model.reference_skeleton = build_clean_core_reference_skeleton(&full);
        model.proportion_skeleton = model.reference_skeleton.clone();
        model.viewmodel_skeleton = SurvivorCatalog::load_viewmodel_skeleton(kind);

        let mut manifest = SmdExportManifest::default();
        manifest.always_visible_chunks.push("body_part0.smd".to_owned());

        let opts = ConvertOptions {
            target_survivor: kind,
            enable_proportion_trick: true,
            ..Default::default()
        };

        let declare_qci = format!("declare_{}.qci", model.survivor.codename);
        let shim_rel =
            QcGenerator::build_proportions_shim_model_rel_path(kind, "models/manikin/m1_gate/");
        let prop_rel =
            QcGenerator::build_proportions_model_rel_path(kind, "models/manikin/m1_gate/");

        let (qc, _) = QcGenerator::build_survivor_qc_text(
            &model,
            &manifest,
            &opts,
            "models/manikin/m1_gate/",
            &declare_qci,
            Some(&shim_rel),
        );

        let expect_ikclip = matches!(
            kind,
            SurvivorId::Zoey | SurvivorId::Francis | SurvivorId::Louis
        );
        let expected_ikchains = if expect_ikclip { 5 } else { 4 };
        let expected_pose_params = if kind == SurvivorId::Francis { 6 } else { 4 };

        assert_eq!(
            QcGenerator::uses_ikclip_chain(kind),
            expect_ikclip,
            "{kind:?} uses_ikclip_chain mismatch"
        );
        assert_eq!(
            QcGenerator::uses_root_move_pose_parameters(kind),
            kind == SurvivorId::Francis,
            "{kind:?} uses_root_move_pose_parameters mismatch"
        );

        assert_eq!(
            qc.matches("$IKChain ").count(),
            expected_ikchains,
            "{kind:?} root QC $IKChain count mismatch"
        );
        assert_eq!(
            qc.contains("$IKChain \"ikclip\""),
            expect_ikclip,
            "{kind:?} root QC ikclip presence mismatch"
        );

        assert_eq!(
            qc.matches("$IKAutoPlayLock ").count(),
            2,
            "{kind:?} root QC must emit exactly 2 $IKAutoPlayLock lines"
        );
        assert!(qc.contains("$IKAutoPlayLock \"rfoot\" 1 0.1"));
        assert!(qc.contains("$IKAutoPlayLock \"lfoot\" 1 0.1"));

        assert_eq!(
            qc.matches("$PoseParameter ").count(),
            expected_pose_params,
            "{kind:?} root QC $PoseParameter count mismatch"
        );
        assert_eq!(
            qc.contains("$PoseParameter \"move_y\""),
            kind == SurvivorId::Francis
        );
        assert_eq!(
            qc.contains("$PoseParameter \"move_x\""),
            kind == SurvivorId::Francis
        );

        // Root QC must protect 100% of reference_skeleton bones via $bonemerge
        let bonemerge_lines: HashSet<String> = qc
            .lines()
            .filter_map(|line| {
                let rest = line.strip_prefix("$bonemerge \"")?;
                let name = rest.strip_suffix('"')?;
                Some(name.to_ascii_lowercase())
            })
            .collect();
        assert_eq!(
            bonemerge_lines.len(),
            expected_official_bone_count(kind),
            "{kind:?} root QC $bonemerge count must match full official reference skeleton"
        );
        for bone in &model.reference_skeleton {
            assert!(
                bonemerge_lines.contains(&bone.name.to_ascii_lowercase()),
                "{kind:?} root QC missing $bonemerge for official bone {}",
                bone.name
            );
        }

        // Base sequence ikrule count must match root $IKChain count
        let codename_seq = extract_qc_block(&qc, &format!("$Sequence \"{}\"", model.survivor.codename));
        assert_eq!(
            codename_seq.matches("ikrule \"").count(),
            expected_ikchains,
            "{kind:?} base sequence ikrule count mismatch"
        );
        if !QcGenerator::requires_root_declare_sequences(kind) {
            let ragdoll_seq = extract_qc_block(&qc, "$Sequence \"ragdoll\"");
            assert_eq!(
                ragdoll_seq.matches("ikrule \"").count(),
                expected_ikchains,
                "{kind:?} ragdoll sequence ikrule count mismatch"
            );
        }

        // $IncludeModel order: anim_*.mdl -> gestures_*.mdl -> manikin_prop_shim_*.mdl (strictly last)
        let include_models: Vec<&str> = qc
            .lines()
            .filter(|l| l.starts_with("$IncludeModel "))
            .collect();
        assert_eq!(
            include_models.len(),
            3,
            "{kind:?} expected exactly 3 $IncludeModel lines"
        );
        assert_eq!(
            include_models[0],
            format!("$IncludeModel \"survivors/anim_{}.mdl\"", model.survivor.anim_set)
        );
        assert_eq!(
            include_models[1],
            format!(
                "$IncludeModel \"survivors/gestures_{}.mdl\"",
                model.survivor.anim_set
            )
        );
        assert_eq!(
            include_models[2],
            format!("$IncludeModel \"{shim_rel}\"")
        );

        // Companion manikin_prop_*.qc must ALWAYS emit fixed 4 $IKChain entries (no ikclip)
        let prop_qc =
            QcGenerator::build_proportions_companion_qc_text(&model, &manifest, &prop_rel);
        assert_eq!(
            prop_qc.matches("$IKChain ").count(),
            4,
            "{kind:?} companion prop QC must emit fixed 4 $IKChain entries"
        );
        assert!(
            !prop_qc.contains("ikclip"),
            "{kind:?} companion prop QC must not contain ikclip"
        );
    }
}

#[test]
fn biker_and_manager_have_zero_apose_playable_stubs_and_francis_emits_real_melee_idle_axe_smd() {
    let biker_qci = declare_sequences_qci(SurvivorId::Francis);
    let manager_qci = declare_sequences_qci(SurvivorId::Louis);

    // 1. biker.qci: animHack has 5 ikrules
    let anim_hack = extract_qc_block(biker_qci, "$Sequence \"animHack\"");
    assert_eq!(
        anim_hack.matches("ikrule \"").count(),
        5,
        "biker animHack must release all 5 IK chains"
    );
    assert!(anim_hack.contains("ikrule \"ikclip\" release"));

    // 2. biker.qci: francis_AimMatrix_Rifle_Running is a real 3x4 aim matrix (12x a_zero_delta)
    let aim_matrix = extract_qc_block(biker_qci, "$Sequence \"francis_AimMatrix_Rifle_Running\"");
    assert_eq!(
        aim_matrix.matches("\"a_zero_delta\"").count(),
        12,
        "francis_AimMatrix_Rifle_Running must have 12 (3x4) a_zero_delta entries"
    );
    assert!(aim_matrix.contains("blend \"body_yaw\" -90 90"));
    assert!(aim_matrix.contains("blend \"body_pitch\" -90 90"));
    assert!(aim_matrix.contains("blendwidth 3"));
    assert!(aim_matrix.contains("delta"));
    assert!(aim_matrix.contains("hidden"));
    assert!(aim_matrix.contains("fps 30"));

    // 3. biker.qci: idle_axe_mdl is NOT hidden, has 5 ikrules, and uses idle_axe_mdl.smd (not reference.smd)
    let idle_axe = extract_qc_block(biker_qci, "$Sequence \"idle_axe_mdl\"");
    assert!(
        idle_axe.contains("\"idle_axe_mdl.smd\""),
        "biker idle_axe_mdl must use idle_axe_mdl.smd"
    );
    assert!(
        !idle_axe.contains("reference.smd"),
        "biker idle_axe_mdl must never reference A-pose reference.smd"
    );
    assert!(
        !idle_axe.contains("hidden"),
        "biker idle_axe_mdl must not be hidden"
    );
    assert_eq!(
        idle_axe.matches("ikrule \"").count(),
        5,
        "biker idle_axe_mdl must release all 5 IK chains"
    );

    // 4. manager.qci: zero playable A-pose reference.smd stubs (only ragdoll uses reference.smd)
    let manager_ref_uses: Vec<&str> = manager_qci
        .lines()
        .filter(|l| l.contains("reference.smd"))
        .collect();
    assert_eq!(
        manager_ref_uses.len(),
        1,
        "manager.qci should only reference reference.smd in ragdoll, found: {manager_ref_uses:?}"
    );
    assert!(manager_ref_uses[0].contains("$Sequence \"ragdoll\""));

    // 5. Disk export for Francis generates idle_axe_mdl.smd with real non-zero melee pose offset vs A-pose
    let temp_dir = std::env::temp_dir().join(format!(
        "manikin_zero_apose_francis_{}",
        std::process::id()
    ));
    let _ = fs::remove_dir_all(&temp_dir);

    let mut model = RetargetedModel::for_survivor(SurvivorId::Francis);
    let full = SurvivorCatalog::load_reference_skeleton(SurvivorId::Francis);
    model.reference_skeleton = build_clean_core_reference_skeleton(&full);
    model.proportion_skeleton = model.reference_skeleton.clone();
    model.viewmodel_skeleton = SurvivorCatalog::load_viewmodel_skeleton(SurvivorId::Francis);

    let mat_names = HashMap::new();
    let manifest = SmdWriter::export_all(&model, &temp_dir, &mat_names, false, false, 0.0)
        .expect("SmdWriter::export_all for Francis");
    let opts = ConvertOptions {
        target_survivor: SurvivorId::Francis,
        enable_proportion_trick: true,
        ..Default::default()
    };
    QcGenerator::generate_with_companion_and_shim(
        &model,
        &manifest,
        &opts,
        &temp_dir,
        "models/manikin/francis_gate/",
    )
    .expect("QcGenerator::generate_with_companion_and_shim for Francis");

    let ref_smd_text = fs::read_to_string(temp_dir.join("reference.smd")).expect("read reference.smd");
    let axe_smd_text =
        fs::read_to_string(temp_dir.join("idle_axe_mdl.smd")).expect("read idle_axe_mdl.smd");
    let ref_parsed = SmdSkeletonParser::parse(&ref_smd_text);
    let axe_parsed = SmdSkeletonParser::parse(&axe_smd_text);

    assert_eq!(ref_parsed.len(), 71);
    assert_eq!(axe_parsed.len(), 71);

    let mut changed_bones = 0usize;
    let mut max_euler_delta = 0.0f32;
    for (r, a) in ref_parsed.iter().zip(axe_parsed.iter()) {
        assert_eq!(r.name, a.name);
        let delta = (a.local_rotation_euler - r.local_rotation_euler).length();
        if delta > 0.05 {
            changed_bones += 1;
        }
        if delta > max_euler_delta {
            max_euler_delta = delta;
        }
    }
    assert!(
        changed_bones >= 20 && max_euler_delta > 0.5,
        "idle_axe_mdl.smd must have real non-zero melee pose deviation vs reference A-pose (changed={changed_bones}, max_delta={max_euler_delta})"
    );

    let _ = fs::remove_dir_all(&temp_dir);
}

#[test]
fn all_8_survivors_cover_critical_medical_throwable_melee_shove_and_incap_sequences() {
    let required_sequences = [
        "Pills_Swallow",
        "adrenaline_use",
        "Defibrillate_Incap_Standing",
        "Defib_Revive",
        "Heal_Self",
        "Heal_Friend",
        "Melee_Sweep",
        "Melee_Shove",
        "Shoot_Standing_Grenade",
        "pour_gascan",
        "Idle_Incap",
        "GetUpFrom_Ledge",
    ];

    for kind in SurvivorId::ALL {
        let qci_lower = declare_sequences_qci(kind).to_ascii_lowercase();
        for seq in required_sequences {
            assert!(
                qci_lower.contains(&seq.to_ascii_lowercase()),
                "{kind:?} DeclareSequences template missing critical sequence pattern `{seq}`"
            );
        }
    }
}
