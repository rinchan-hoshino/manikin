//! Embedded static assets (`UnityBridge/ManikinBakedExporter.cs` v23, 8-survivor `.qci`/`.smd`
//! templates, and `l4d2_preview_poses.json`), `BuiltinPoseLibrary`, and `SurvivorCatalog`.

use crate::models::{SmdBone, SmdSkeletonParser, SurvivorId, SurvivorTemplateInfo};
use glam::{Quat, Vec3};
use once_cell::sync::Lazy;
use std::collections::HashMap;

/// Unity Editor bridge script version (must match `ManikinBakedExporter.BridgeVersion`).
pub const BRIDGE_VERSION: i32 = 23;

/// Embedded `UnityBridge/ManikinBakedExporter.cs` source code.
pub const UNITY_BRIDGE_EXPORTER_CS: &str =
    include_str!("../../../UnityBridge/ManikinBakedExporter.cs");

/// Embedded `l4d2_preview_poses.json` source data.
pub const BUILTIN_PREVIEW_POSES_JSON: &str =
    include_str!("../templates/BuiltinPoses/l4d2_preview_poses.json");

/// Returns the embedded `$declaresequence` `.qci` template for a survivor.
pub const fn declare_sequences_qci(survivor: SurvivorId) -> &'static str {
    match survivor {
        SurvivorId::Zoey => {
            include_str!("../templates/DeclareSequences/teenangst.qci")
        }
        SurvivorId::Rochelle => {
            include_str!("../templates/DeclareSequences/producer.qci")
        }
        SurvivorId::Nick => {
            include_str!("../templates/DeclareSequences/gambler.qci")
        }
        SurvivorId::Ellis => {
            include_str!("../templates/DeclareSequences/mechanic.qci")
        }
        SurvivorId::Coach => {
            include_str!("../templates/DeclareSequences/coach.qci")
        }
        SurvivorId::Bill => {
            include_str!("../templates/DeclareSequences/namvet.qci")
        }
        SurvivorId::Francis => {
            include_str!("../templates/DeclareSequences/biker.qci")
        }
        SurvivorId::Louis => {
            include_str!("../templates/DeclareSequences/manager.qci")
        }
    }
}

/// Returns the embedded 3P reference skeleton `.smd` for a survivor.
pub const fn reference_skeleton_smd(survivor: SurvivorId) -> &'static str {
    match survivor {
        SurvivorId::Zoey => {
            include_str!("../templates/ReferenceSkeletons/teenangst.smd")
        }
        SurvivorId::Rochelle => {
            include_str!("../templates/ReferenceSkeletons/producer.smd")
        }
        SurvivorId::Nick => {
            include_str!("../templates/ReferenceSkeletons/gambler.smd")
        }
        SurvivorId::Ellis => {
            include_str!("../templates/ReferenceSkeletons/mechanic.smd")
        }
        SurvivorId::Coach => {
            include_str!("../templates/ReferenceSkeletons/coach.smd")
        }
        SurvivorId::Bill => {
            include_str!("../templates/ReferenceSkeletons/namvet.smd")
        }
        SurvivorId::Francis => {
            include_str!("../templates/ReferenceSkeletons/biker.smd")
        }
        SurvivorId::Louis => {
            include_str!("../templates/ReferenceSkeletons/manager.smd")
        }
    }
}

/// Returns the embedded 1P viewmodel arm skeleton `.smd` for a survivor.
pub const fn viewmodel_skeleton_smd(survivor: SurvivorId) -> &'static str {
    match survivor {
        SurvivorId::Zoey => {
            include_str!("../templates/ViewmodelSkeletons/teenangst.smd")
        }
        SurvivorId::Rochelle => {
            include_str!("../templates/ViewmodelSkeletons/producer.smd")
        }
        SurvivorId::Nick => {
            include_str!("../templates/ViewmodelSkeletons/gambler.smd")
        }
        SurvivorId::Ellis => {
            include_str!("../templates/ViewmodelSkeletons/mechanic.smd")
        }
        SurvivorId::Coach => {
            include_str!("../templates/ViewmodelSkeletons/coach.smd")
        }
        SurvivorId::Bill => {
            include_str!("../templates/ViewmodelSkeletons/namvet.smd")
        }
        SurvivorId::Francis => {
            include_str!("../templates/ViewmodelSkeletons/biker.smd")
        }
        SurvivorId::Louis => {
            include_str!("../templates/ViewmodelSkeletons/manager.smd")
        }
    }
}

/// A single bone's local pose (position in Source inches + local rotation quaternion).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct BuiltinBonePose {
    pub position: Vec3,
    pub rotation: Quat,
}

/// Builtin preview pose library loaded lazily from embedded `l4d2_preview_poses.json`.
pub struct BuiltinPoseLibrary {
    poses: HashMap<String, HashMap<String, BuiltinBonePose>>,
}

static BUILTIN_POSE_LIBRARY: Lazy<BuiltinPoseLibrary> = Lazy::new(|| {
    let raw: HashMap<String, HashMap<String, [f32; 7]>> =
        serde_json::from_str(BUILTIN_PREVIEW_POSES_JSON)
            .expect("embedded l4d2_preview_poses.json must be valid JSON");

    let mut poses = HashMap::with_capacity(raw.len());
    for (pose_name, bone_map) in raw {
        let mut parsed = HashMap::with_capacity(bone_map.len());
        for (bone_name, arr) in bone_map {
            let pos = Vec3::new(arr[0], arr[1], arr[2]);
            let rot = Quat::from_xyzw(arr[3], arr[4], arr[5], arr[6]).normalize();
            parsed.insert(
                bone_name,
                BuiltinBonePose {
                    position: pos,
                    rotation: rot,
                },
            );
        }
        poses.insert(pose_name, parsed);
    }
    BuiltinPoseLibrary { poses }
});

impl BuiltinPoseLibrary {
    pub const POSE_IDS: [&'static str; 7] = [
        "pistol",
        "rifle",
        "shotgun",
        "melee",
        "medkit",
        "crouch_rifle",
        "run_rifle",
    ];

    pub fn global() -> &'static Self {
        &BUILTIN_POSE_LIBRARY
    }

    pub fn pose(&self, pose_id: &str) -> Option<&HashMap<String, BuiltinBonePose>> {
        self.poses.get(pose_id)
    }

    pub fn pose_count(&self) -> usize {
        self.poses.len()
    }
}

// --- Survivor Template Catalog ---

static ATTACHMENT_MACROS: Lazy<HashMap<&'static str, &'static str>> = Lazy::new(|| {
    HashMap::from([
        ("eyes", r#"$Attachment "eyes" "ValveBiped.Bip01_Head1" 4.04 -2.79 0.06 rotate 0 -89.37 -90"#),
        ("mouth", r#"$Attachment "mouth" "ValveBiped.Bip01_Head1" 0.84 -6.09 -0.16 rotate 0 -80 -90"#),
        ("molotov", r#"$Attachment "molotov" "ValveBiped.Bip01_Spine" -3.43 -2.62 7.54 rotate -63.44 -74.67 -101.41"#),
        ("pills", r#"$Attachment "pills" "ValveBiped.Bip01_Spine" -4.48 3.86 -7.36 rotate -39.75 -103.16 -81.96"#),
        ("grenade", r#"$Attachment "grenade" "ValveBiped.Bip01_Spine" -0.73 1.26 8.48 rotate -90 -175.23 0"#),
        ("pistol", r#"$Attachment "pistol" "ValveBiped.Bip01_R_Thigh" -3.16 1.95 -5.18 rotate -3.66 -0.47 88.48"#),
        ("primary", r#"$Attachment "primary" "ValveBiped.Bip01_Spine4" 2.92 -4.69 -2.5 rotate -13.7 170.19 174.29"#),
        ("medkit", r#"$Attachment "medkit" "ValveBiped.Bip01_Spine4" -1.22 -5.31 -1.25 rotate 5.03 77.16 0"#),
        ("melee", r#"$Attachment "melee" "ValveBiped.Bip01_Spine4" 2.61 -5.06 4.98 rotate 24.08 175.37 97.14"#),
        ("weapon_bone", r#"$Attachment "weapon_bone" "ValveBiped.weapon_bone" 0 0 0 rotate 0 0 0"#),
        ("l_weapon_bone", r#"$Attachment "L_weapon_bone" "ValveBiped.L_weapon_bone" 0 0 0 rotate 0 0 0"#),
        ("attach_r_shoulderbladeaim", r#"$Attachment "attach_R_shoulderBladeAim" "ValveBiped.Bip01_Spine4" -10.07 -1.33 -3.36 rotate -90 -102.85 0"#),
        ("attach_l_shoulderbladeaim", r#"$Attachment "attach_L_shoulderBladeAim" "ValveBiped.Bip01_Spine4" -10.07 -1.33 3.36 rotate -90 -102.85 0"#),
        ("r_shoulderbladeaim", r#"$Attachment "R_shoulderBladeAim" "ValveBiped.Bip01_Spine" 0 0 0 rotate 0 0 0"#),
        ("l_shoulderbladeaim", r#"$Attachment "L_shoulderBladeAim" "ValveBiped.Bip01_Spine" 0 0 0 rotate 0 0 0"#),
        ("lfoot", r#"$Attachment "lfoot" "ValveBiped.Bip01_L_Foot" 0 4.77 0 rotate 0 0 0"#),
        ("rfoot", r#"$Attachment "rfoot" "ValveBiped.Bip01_R_Foot" 0 4.77 0 rotate 0 0 0"#),
        ("muzzle_flash", r#"$Attachment "muzzle_flash" "ValveBiped.Bip01_L_Hand" 0 0 0 rotate 0 0 0"#),
        ("survivor_neck", r#"$Attachment "survivor_neck" "ValveBiped.Bip01_Neck1" 0 0 0 rotate 0 0 0"#),
        ("forward", r#"$Attachment "forward" "ValveBiped.Bip01_Head1" 1.91 -2.46 0.00 rotate 0 -72 -90"#),
        ("bleedout", r#"$Attachment "bleedout" "ValveBiped.Bip01_Pelvis" 9.07 9.55 4.78 rotate 0 0 0"#),
        ("survivor_light", r#"$Attachment "survivor_light" "ValveBiped.Bip01_Spine2" 5.73 22.92 0 rotate 0 -80 -90"#),
        ("legl_b", r#"$Attachment "legL_B" "ValveBiped.Bip01_L_Thigh" 0 0 0 rotate -90 -90 0"#),
        ("arml_b", r#"$Attachment "armL_B" "ValveBiped.Bip01_L_Forearm" 0 0 0 rotate -90 -90 0"#),
        ("arml_t", r#"$Attachment "armL_T" "ValveBiped.Bip01_L_Forearm" 0 0 0 rotate -90 -90 0"#),
        ("armr_t", r#"$Attachment "armR_T" "ValveBiped.Bip01_R_Forearm" 0 0 0 rotate -90 -90 0"#),
        ("arml", r#"$Attachment "armL" "ValveBiped.Bip01_L_Forearm" 0 0 0 rotate 0 0 0"#),
        ("legl", r#"$Attachment "legL" "ValveBiped.Bip01_L_Calf" 0 0 0 rotate 0 0 0"#),
        ("thighl", r#"$Attachment "thighL" "ValveBiped.Bip01_L_Thigh" 0 0 0 rotate 0 0 0"#),
        ("spine", r#"$Attachment "spine" "ValveBiped.Bip01_Spine" 0 0 0 rotate -90 -90 0"#),
        ("legr", r#"$Attachment "legR" "ValveBiped.Bip01_R_Thigh" 0 0 0 rotate 0 0 0"#),
        ("legr_b", r#"$Attachment "legR_B" "ValveBiped.Bip01_R_Thigh" 0 0 0 rotate -90 -90 0"#),
        ("cigarette", r#"$Attachment "cigarette" "ValveBiped.Bip01_Head1" -0.2 -5.1 1.8 rotate 0 -90 -90"#),
        ("eholster", r#"$Attachment "eholster" "ValveBiped.Bip01_L_Thigh" 5.12 -2.21 5.1 rotate 9.47 -92.11 96.8"#),
    ])
});

fn parse_official_map(lines: &[&'static str]) -> HashMap<String, &'static str> {
    let mut map = HashMap::with_capacity(lines.len());
    for &line in lines {
        if let Some(name) = line.split('"').nth(1) {
            map.insert(name.to_ascii_lowercase(), line);
        }
    }
    map
}

static OFFICIAL_ATTACHMENTS: Lazy<HashMap<SurvivorId, HashMap<String, &'static str>>> =
    Lazy::new(|| {
        let mut m = HashMap::new();
        m.insert(
            SurvivorId::Zoey,
            parse_official_map(&[
                r#"$Attachment "armL" "ValveBiped.Bip01_L_Forearm" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "bleedout" "ValveBiped.Bip01_Pelvis" 9.5 10 5 rotate 0 0 0"#,
                r#"$Attachment "eyes" "ValveBiped.Bip01_Head1" 3.04 -2.42 -0.01 rotate 0 -89.37 -90"#,
                r#"$Attachment "grenade" "ValveBiped.Bip01_Pelvis" 5.55 4.03 2.44 rotate 0 0 -90"#,
                r#"$Attachment "L_shoulderBladeAim" "ValveBiped.Bip01_Spine" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "legL" "ValveBiped.Bip01_L_Calf" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "legR" "ValveBiped.Bip01_R_Thigh" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "lfoot" "ValveBiped.Bip01_L_Foot" 0 5 0 rotate 0 0 0"#,
                r#"$Attachment "medkit" "ValveBiped.Bip01_Spine4" -0.85 -5.42 -2.32 rotate 5.03 88.01 0"#,
                r#"$Attachment "melee" "ValveBiped.Bip01_Spine4" 2.64 -4.1 4.45 rotate 24 175 97"#,
                r#"$Attachment "molotov" "ValveBiped.Bip01_Pelvis" 6.25 3.04 -2.85 rotate 26.07 5.23 -89.64"#,
                r#"$Attachment "mouth" "ValveBiped.Bip01_Head1" 0.8 -5.8 -0.15 rotate 0 -80 -90"#,
                r#"$Attachment "muzzle_flash" "ValveBiped.Bip01_L_Hand" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "pills" "ValveBiped.Bip01_Pelvis" -5.11 -0.49 3.22 rotate -0.71 177.48 91.57"#,
                r#"$Attachment "primary" "ValveBiped.Bip01_Spine4" 4.21 -2.88 -2.7 rotate -15.77 -173.22 167.93"#,
                r#"$Attachment "R_shoulderBladeAim" "ValveBiped.Bip01_Spine" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "rfoot" "ValveBiped.Bip01_R_Foot" 0 5 0 rotate 0 0 0"#,
                r#"$Attachment "spine" "ValveBiped.Bip01_Spine" 0 0 0 rotate -90 -90 0"#,
                r#"$Attachment "survivor_light" "ValveBiped.Bip01_Spine2" 6 24 0 rotate 0 0 0"#,
                r#"$Attachment "survivor_neck" "ValveBiped.Bip01_Neck1" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "thighL" "ValveBiped.Bip01_L_Thigh" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "eholster" "ValveBiped.Bip01_L_Thigh" 4.69 -1.54 5.72 rotate 3.64 -90.21 101.98"#,
            ]),
        );
        m.insert(
            SurvivorId::Rochelle,
            parse_official_map(&[
                r#"$Attachment "armL" "ValveBiped.Bip01_L_Forearm" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "attach_L_shoulderBladeAim" "ValveBiped.Bip01_Spine4" -9.36 -1.23 3.12 rotate -90 -103 0"#,
                r#"$Attachment "attach_R_shoulderBladeAim" "ValveBiped.Bip01_Spine4" -9.36 -1.23 -4.51 rotate -90 -103 0"#,
                r#"$Attachment "bleedout" "ValveBiped.Bip01_Pelvis" 8.44 8.88 4.44 rotate 0 0 0"#,
                r#"$Attachment "eyes" "ValveBiped.Bip01_Head1" 3.42 -2.36 0.05 rotate 0 -89.37 -90"#,
                r#"$Attachment "grenade" "ValveBiped.Bip01_Spine" -0.68 1.17 6.97 rotate -90 -175 0"#,
                r#"$Attachment "L_weapon_bone" "ValveBiped.L_weapon_bone" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "legL" "ValveBiped.Bip01_L_Calf" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "lfoot" "ValveBiped.Bip01_L_Foot" 0 4.44 0 rotate 0 0 0"#,
                r#"$Attachment "medkit" "ValveBiped.Bip01_Spine4" -0.65 -3.86 -1.16 rotate 5 77 0"#,
                r#"$Attachment "melee" "ValveBiped.Bip01_Spine4" 2.64 -3.47 4.45 rotate 24 -175 97"#,
                r#"$Attachment "molotov" "ValveBiped.Bip01_Spine" -3.2 -2.44 7.01 rotate -63 -75 -101"#,
                r#"$Attachment "mouth" "ValveBiped.Bip01_Head1" 0.71 -5.15 -0.13 rotate 0 -80 -90"#,
                r#"$Attachment "muzzle_flash" "ValveBiped.Bip01_L_Hand" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "pills" "ValveBiped.Bip01_Spine" -2.63 0.63 -7.56 rotate -41 -88 -87"#,
                r#"$Attachment "pistol" "ValveBiped.Bip01_R_Thigh" -2.95 1.84 -4.61 rotate -4 0 92"#,
                r#"$Attachment "primary" "ValveBiped.Bip01_Spine4" 2.71 -3.2 -2.33 rotate -14 178 174"#,
                r#"$Attachment "rfoot" "ValveBiped.Bip01_R_Foot" 0 4.44 0 rotate 0 0 0"#,
                r#"$Attachment "spine" "ValveBiped.Bip01_Spine" 0 0 0 rotate -90 -90 0"#,
                r#"$Attachment "survivor_light" "ValveBiped.Bip01_Spine2" 5.33 21.31 0 rotate 0 0 0"#,
                r#"$Attachment "survivor_neck" "ValveBiped.Bip01_Neck1" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "thighL" "ValveBiped.Bip01_L_Thigh" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "weapon_bone" "ValveBiped.weapon_bone" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "eholster" "ValveBiped.Bip01_L_Thigh" 5.12 -2.21 5.1 rotate 9.47 -92.11 96.8"#,
            ]),
        );
        m.insert(
            SurvivorId::Nick,
            parse_official_map(&[
                r#"$Attachment "armL" "ValveBiped.Bip01_L_Forearm" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "attach_L_shoulderBladeAim" "ValveBiped.Bip01_Spine4" -10.54 -1.39 3.51 rotate -90 -102.85 0"#,
                r#"$Attachment "attach_R_shoulderBladeAim" "ValveBiped.Bip01_Spine4" -10.54 -1.39 -5.08 rotate -90 -102.85 0"#,
                r#"$Attachment "bleedout" "ValveBiped.Bip01_Pelvis" 9.5 10 5 rotate 0 0 0"#,
                r#"$Attachment "eyes" "ValveBiped.Bip01_Head1" 3.56 -2.83 0.01 rotate 0 -89.37 -90"#,
                r#"$Attachment "grenade" "ValveBiped.Bip01_Spine" -2.29 1.19 8.98 rotate -90 -175.23 0"#,
                r#"$Attachment "L_weapon_bone" "ValveBiped.L_weapon_bone" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "legL" "ValveBiped.Bip01_L_Calf" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "lfoot" "ValveBiped.Bip01_L_Foot" 0 5 0 rotate 0 0 0"#,
                r#"$Attachment "medkit" "ValveBiped.Bip01_Spine4" -1.27 -5.57 -1.31 rotate 5.03 77.16 0"#,
                r#"$Attachment "melee" "ValveBiped.Bip01_Spine4" 2.73 -5.3 5.21 rotate 23.08 -177.46 100.01"#,
                r#"$Attachment "molotov" "ValveBiped.Bip01_Spine" -3.59 -2.79 7.97 rotate -63.44 -74.67 -101.41"#,
                r#"$Attachment "mouth" "ValveBiped.Bip01_Head1" 0.8 -5.8 -0.15 rotate 0 -80 -90"#,
                r#"$Attachment "muzzle_flash" "ValveBiped.Bip01_L_Hand" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "pills" "ValveBiped.Bip01_Spine" -2.96 0.71 -8.06 rotate -41.18 -88.48 -87.05"#,
                r#"$Attachment "pistol" "ValveBiped.Bip01_R_Thigh" 3.24 0.77 -5.86 rotate -4.35 3.42 83.61"#,
                r#"$Attachment "primary" "ValveBiped.Bip01_Spine4" 2.66 -5.66 -4.2 rotate -19.34 176.49 174.03"#,
                r#"$Attachment "rfoot" "ValveBiped.Bip01_R_Foot" 0 5 0 rotate 0 0 0"#,
                r#"$Attachment "spine" "ValveBiped.Bip01_Spine" 0 0 0 rotate -90 -90 0"#,
                r#"$Attachment "survivor_light" "ValveBiped.Bip01_Spine2" 6 24 0 rotate 0 0 0"#,
                r#"$Attachment "survivor_neck" "ValveBiped.Bip01_Neck1" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "thighL" "ValveBiped.Bip01_L_Thigh" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "weapon_bone" "ValveBiped.weapon_bone" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "eholster" "ValveBiped.Bip01_L_Thigh" 5.2 -2.03 5.1 rotate 9.47 -90.11 96.8"#,
            ]),
        );
        m.insert(
            SurvivorId::Ellis,
            parse_official_map(&[
                r#"$Attachment "armL" "ValveBiped.Bip01_L_Forearm" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "attach_L_shoulderBladeAim" "ValveBiped.Bip01_Spine4" -10.07 -1.33 3.36 rotate -90 -102.85 0"#,
                r#"$Attachment "attach_R_shoulderBladeAim" "ValveBiped.Bip01_Spine4" -10.07 -1.33 -4.85 rotate -90 -102.85 0"#,
                r#"$Attachment "bleedout" "ValveBiped.Bip01_Pelvis" 9.07 9.55 4.78 rotate 0 0 0"#,
                r#"$Attachment "eyes" "ValveBiped.Bip01_Head1" 2.32 -2.55 0.06 rotate 0 -89.37 -90"#,
                r#"$Attachment "grenade" "ValveBiped.Bip01_Spine" -0.73 1.26 8.48 rotate -90 -175.23 0"#,
                r#"$Attachment "L_weapon_bone" "ValveBiped.L_weapon_bone" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "legL" "ValveBiped.Bip01_L_Calf" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "lfoot" "ValveBiped.Bip01_L_Foot" 0 4.77 0 rotate 0 0 0"#,
                r#"$Attachment "medkit" "ValveBiped.Bip01_Spine4" -1.22 -5.31 -1.25 rotate 5.03 77.16 0"#,
                r#"$Attachment "melee" "ValveBiped.Bip01_Spine4" 2.61 -5.06 4.98 rotate 24.08 175.37 97.14"#,
                r#"$Attachment "molotov" "ValveBiped.Bip01_Spine" -3.43 -2.62 7.54 rotate -63.44 -74.67 -101.41"#,
                r#"$Attachment "mouth" "ValveBiped.Bip01_Head1" 0.76 -5.54 -0.14 rotate 0 -80 -90"#,
                r#"$Attachment "muzzle_flash" "ValveBiped.Bip01_L_Hand" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "pills" "ValveBiped.Bip01_Spine" -4.48 3.86 -7.36 rotate -39.75 -103.16 -81.96"#,
                r#"$Attachment "pistol" "ValveBiped.Bip01_R_Thigh" -3.16 1.95 -5.18 rotate -3.66 -0.47 88.48"#,
                r#"$Attachment "primary" "ValveBiped.Bip01_Spine4" 2.92 -4.69 -2.5 rotate -13.7 170.19 174.29"#,
                r#"$Attachment "rfoot" "ValveBiped.Bip01_R_Foot" 0 4.77 0 rotate 0 0 0"#,
                r#"$Attachment "spine" "ValveBiped.Bip01_Spine" 0 0 0 rotate -90 -90 0"#,
                r#"$Attachment "survivor_light" "ValveBiped.Bip01_Spine2" 5.73 22.92 0 rotate 0 0 0"#,
                r#"$Attachment "survivor_neck" "ValveBiped.Bip01_Neck1" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "thighL" "ValveBiped.Bip01_L_Thigh" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "weapon_bone" "ValveBiped.weapon_bone" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "eholster" "ValveBiped.Bip01_L_Thigh" 5.12 -2.21 5.1 rotate 9.47 -92.11 96.8"#,
            ]),
        );
        m.insert(
            SurvivorId::Coach,
            parse_official_map(&[
                r#"$Attachment "armL" "ValveBiped.Bip01_L_Forearm" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "bleedout" "ValveBiped.Bip01_Pelvis" 9.97 10.5 5.25 rotate 0 0 0"#,
                r#"$Attachment "eyes" "ValveBiped.Bip01_Head1" 2.92 -2.8 0 rotate 0 -89.37 -90"#,
                r#"$Attachment "grenade" "ValveBiped.Bip01_Spine" -0.81 1.39 9.32 rotate -90 -175 0"#,
                r#"$Attachment "L_weapon_bone" "ValveBiped.L_weapon_bone" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "legL" "ValveBiped.Bip01_L_Calf" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "lfoot" "ValveBiped.Bip01_L_Foot" 0 5.25 0 rotate 0 0 0"#,
                r#"$Attachment "medkit" "ValveBiped.Bip01_Spine4" -1.33 -5.85 -1.38 rotate 5 77 0"#,
                r#"$Attachment "melee" "ValveBiped.Bip01_Spine4" 2.87 -5.56 5.47 rotate 24 175 97"#,
                r#"$Attachment "molotov" "ValveBiped.Bip01_Spine" -3.78 -2.89 8.28 rotate -63 -75 -101"#,
                r#"$Attachment "mouth" "ValveBiped.Bip01_Head1" 0.84 -6.09 -0.16 rotate 0 -80 -90"#,
                r#"$Attachment "muzzle_flash" "ValveBiped.Bip01_L_Hand" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "pills" "ValveBiped.Bip01_Spine" -3.11 0.75 -8.46 rotate -41 -88 -87"#,
                r#"$Attachment "pistol" "ValveBiped.Bip01_R_Thigh" -3.49 2.17 -5.47 rotate -4 0 96"#,
                r#"$Attachment "primary" "ValveBiped.Bip01_Spine4" 3.2 -5.16 -2.75 rotate -14 170 174"#,
                r#"$Attachment "rfoot" "ValveBiped.Bip01_R_Foot" 0 5.25 0 rotate 0 0 0"#,
                r#"$Attachment "spine" "ValveBiped.Bip01_Spine" 0 0 0 rotate -90 -90 0"#,
                r#"$Attachment "survivor_light" "ValveBiped.Bip01_Spine2" 6.3 25.2 0 rotate 0 0 0"#,
                r#"$Attachment "survivor_neck" "ValveBiped.Bip01_Neck1" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "thighL" "ValveBiped.Bip01_L_Thigh" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "eholster" "ValveBiped.Bip01_L_Thigh" 5.12 -2.21 5.1 rotate 9.47 -92.11 96.8"#,
            ]),
        );
        m.insert(
            SurvivorId::Bill,
            parse_official_map(&[
                r#"$Attachment "armL" "ValveBiped.Bip01_L_Forearm" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "attach_L_shoulderBladeAim" "ValveBiped.Bip01_Spine4" -10.54 -1.39 3.51 rotate -90 -103 0"#,
                r#"$Attachment "attach_R_shoulderBladeAim" "ValveBiped.Bip01_Spine4" -10.54 -1.39 -5.08 rotate -90 -103 0"#,
                r#"$Attachment "bleedout" "ValveBiped.Bip01_Pelvis" 9.5 10 5 rotate 0 0 0"#,
                r#"$Attachment "cigarette" "ValveBiped.Bip01_Head1" -0.2 -5.1 1.8 rotate 0 -90 -90"#,
                r#"$Attachment "eyes" "ValveBiped.Bip01_Head1" 3.56 -2.83 0.01 rotate 0 -89.37 -90"#,
                r#"$Attachment "grenade" "ValveBiped.Bip01_Spine" -2.29 1.19 8.98 rotate -90 -175 0"#,
                r#"$Attachment "L_weapon_bone" "ValveBiped.L_weapon_bone" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "legL" "ValveBiped.Bip01_L_Calf" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "lfoot" "ValveBiped.Bip01_L_Foot" 0 5 0 rotate 0 0 0"#,
                r#"$Attachment "medkit" "ValveBiped.Bip01_Spine4" -1.27 -5.57 -1.31 rotate 5 77 0"#,
                r#"$Attachment "melee" "ValveBiped.Bip01_Spine4" 2.73 -5.3 5.21 rotate 23 -177 100"#,
                r#"$Attachment "molotov" "ValveBiped.Bip01_Spine" -3.59 -2.79 7.97 rotate -63 -75 -101"#,
                r#"$Attachment "mouth" "ValveBiped.Bip01_Head1" 0.8 -5.8 -0.15 rotate 0 -80 -90"#,
                r#"$Attachment "muzzle_flash" "ValveBiped.Bip01_L_Hand" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "pills" "ValveBiped.Bip01_Spine" -2.96 0.71 -8.06 rotate -41 -88 -87"#,
                r#"$Attachment "pistol" "ValveBiped.Bip01_R_Thigh" 3.31 0.69 -6.64 rotate -12 3 84"#,
                r#"$Attachment "primary" "ValveBiped.Bip01_Spine4" 3.05 -4.91 -2.62 rotate -14 170 174"#,
                r#"$Attachment "rfoot" "ValveBiped.Bip01_R_Foot" 0 5 0 rotate 0 0 0"#,
                r#"$Attachment "spine" "ValveBiped.Bip01_Spine" 0 0 0 rotate -90 -90 0"#,
                r#"$Attachment "survivor_light" "ValveBiped.Bip01_Spine2" 6 24 0 rotate 0 0 0"#,
                r#"$Attachment "survivor_neck" "ValveBiped.Bip01_Neck1" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "thighL" "ValveBiped.Bip01_L_Thigh" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "weapon_bone" "ValveBiped.weapon_bone" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "eholster" "ValveBiped.Bip01_L_Thigh" 5.2 -2.03 5.1 rotate 9.47 -90.11 96.8"#,
            ]),
        );
        m.insert(
            SurvivorId::Francis,
            parse_official_map(&[
                r#"$Attachment "armL" "ValveBiped.Bip01_L_Forearm" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "attach_L_shoulderBladeAim" "ValveBiped.Bip01_Spine4" -11.07 -1.46 3.69 rotate -90 -102.85 0"#,
                r#"$Attachment "attach_R_shoulderBladeAim" "ValveBiped.Bip01_Spine4" -11.07 -1.46 -5.33 rotate -90 -102.85 0"#,
                r#"$Attachment "bleedout" "ValveBiped.Bip01_Pelvis" 9.97 10.5 5.25 rotate 0 0 0"#,
                r#"$Attachment "eholster" "ValveBiped.Bip01_L_Thigh" 5.12 -2.21 5.1 rotate 9.47 -92.11 96.8"#,
                r#"$Attachment "eyes" "ValveBiped.Bip01_Head1" 4.04 -2.79 0.06 rotate 0 -89.37 -90"#,
                r#"$Attachment "grenade" "ValveBiped.Bip01_Spine" -0.8 1.38 9.33 rotate -90 -175.23 0"#,
                r#"$Attachment "legL" "ValveBiped.Bip01_L_Calf" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "lfoot" "ValveBiped.Bip01_L_Foot" 0 5.25 0 rotate 0 0 0"#,
                r#"$Attachment "medkit" "ValveBiped.Bip01_Spine4" -1.34 -5.84 -1.37 rotate 5.03 77.16 0"#,
                r#"$Attachment "melee" "ValveBiped.Bip01_Spine4" 3.01 -5.84 5.74 rotate 24 175 97"#,
                r#"$Attachment "molotov" "ValveBiped.Bip01_Spine" -3.78 -2.89 8.29 rotate -63.44 -74.67 -101.41"#,
                r#"$Attachment "mouth" "ValveBiped.Bip01_Head1" 0.84 -6.09 -0.16 rotate 0 -80 -90"#,
                r#"$Attachment "muzzle_flash" "ValveBiped.Bip01_L_Hand" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "pills" "ValveBiped.Bip01_Spine" -3.1 0.74 -8.47 rotate -41.18 -88.48 -87.05"#,
                r#"$Attachment "pistol" "ValveBiped.Bip01_R_Thigh" -3.47 2.15 -5.69 rotate -3.66 -0.47 88.48"#,
                r#"$Attachment "primary" "ValveBiped.Bip01_Spine4" 3.21 -5.16 -2.75 rotate -13.7 170.19 174.29"#,
                r#"$Attachment "rfoot" "ValveBiped.Bip01_R_Foot" 0 5.25 0 rotate 0 0 0"#,
                r#"$Attachment "spine" "ValveBiped.Bip01_Spine" 0 0 0 rotate -90 -90 0"#,
                r#"$Attachment "survivor_light" "ValveBiped.Bip01_Spine2" 6.3 25.2 0 rotate 0 0 0"#,
                r#"$Attachment "survivor_neck" "ValveBiped.Bip01_Neck1" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "thighL" "ValveBiped.Bip01_L_Thigh" 0 0 0 rotate 0 0 0"#,
            ]),
        );
        m.insert(
            SurvivorId::Louis,
            parse_official_map(&[
                r#"$Attachment "armL" "ValveBiped.Bip01_L_Forearm" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "attach_L_shoulderBladeAim" "ValveBiped.Bip01_Spine4" -11.07 -1.46 3.69 rotate -90 -102.85 0"#,
                r#"$Attachment "attach_R_shoulderBladeAim" "ValveBiped.Bip01_Spine4" -11.07 -1.46 -5.33 rotate -90 -102.85 0"#,
                r#"$Attachment "bleedout" "ValveBiped.Bip01_Pelvis" 9.97 10.5 5.25 rotate 0 0 0"#,
                r#"$Attachment "eyes" "ValveBiped.Bip01_Head1" 3.73 -3 0.02 rotate 0 -89.37 -90"#,
                r#"$Attachment "grenade" "ValveBiped.Bip01_Spine" -1.31 -0.67 7.9 rotate -90 -175.23 0"#,
                r#"$Attachment "legL" "ValveBiped.Bip01_L_Calf" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "lfoot" "ValveBiped.Bip01_L_Foot" 0 5.25 0 rotate 0 0 0"#,
                r#"$Attachment "medkit" "ValveBiped.Bip01_Spine4" -1.34 -5.84 -1.37 rotate 5.03 77.16 0"#,
                r#"$Attachment "melee" "ValveBiped.Bip01_Spine4" 2.74 -5.31 5.23 rotate 24 175 97"#,
                r#"$Attachment "molotov" "ValveBiped.Bip01_Spine" -3.78 -2.89 8.29 rotate -63.44 -74.67 -101.41"#,
                r#"$Attachment "mouth" "ValveBiped.Bip01_Head1" 0.84 -6.09 -0.16 rotate 0 -80 -90"#,
                r#"$Attachment "muzzle_flash" "ValveBiped.Bip01_L_Hand" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "pills" "ValveBiped.Bip01_Spine" -3.1 0.74 -8.47 rotate -41.18 -88.48 -87.05"#,
                r#"$Attachment "pistol" "ValveBiped.Bip01_R_Thigh" 2.75 0.37 -5.79 rotate -8.25 3.42 83.61"#,
                r#"$Attachment "primary" "ValveBiped.Bip01_Spine4" 3.21 -5.16 -2.75 rotate -13.7 170.19 174.29"#,
                r#"$Attachment "rfoot" "ValveBiped.Bip01_R_Foot" 0 5.25 0 rotate 0 0 0"#,
                r#"$Attachment "spine" "ValveBiped.Bip01_Spine" 0 0 0 rotate -90 -90 0"#,
                r#"$Attachment "survivor_light" "ValveBiped.Bip01_Spine2" 6.3 25.2 0 rotate 0 0 0"#,
                r#"$Attachment "survivor_neck" "ValveBiped.Bip01_Neck1" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "thighL" "ValveBiped.Bip01_L_Thigh" 0 0 0 rotate 0 0 0"#,
                r#"$Attachment "eholster" "ValveBiped.Bip01_L_Thigh" 5.12 -2.21 5.1 rotate 9.47 -92.11 96.8"#,
            ]),
        );
        m
    });

fn build_attachments(kind: SurvivorId, names: &[&str]) -> Vec<&'static str> {
    let mut seen = std::collections::HashSet::new();
    let mut out = Vec::with_capacity(names.len());
    for &n in names {
        let key = n.to_ascii_lowercase();
        if seen.insert(key.clone()) {
            if let Some(line) = SurvivorCatalog::attachment_macro_for(kind, &key) {
                out.push(line);
            }
        }
    }
    out
}

static CATALOG: Lazy<HashMap<SurvivorId, SurvivorTemplateInfo>> = Lazy::new(|| {
    let mut c = HashMap::new();
    c.insert(
        SurvivorId::Zoey,
        SurvivorTemplateInfo {
            kind: SurvivorId::Zoey,
            display_name: "Zoey",
            codename: "teenangst",
            anim_set: "teenangst",
            model_path: "survivors/survivor_teenangst.mdl",
            v_arms_model_path: "weapons/arms/v_arms_zoey.mdl",
            vgui_panel_name: "s_panel_teenangst",
            vgui_incap_name: "s_panel_teenangst_incap",
            vgui_lobby_name: "s_panel_lobby_teenangst",
            vgui_select_name: "select_zoey",
            attachments: build_attachments(
                SurvivorId::Zoey,
                &[
                    "eyes", "mouth", "legR", "legR_B", "molotov", "pills", "grenade", "pistol",
                    "eholster", "primary", "medkit", "R_shoulderBladeAim", "L_shoulderBladeAim",
                    "melee", "lfoot", "rfoot", "muzzle_flash", "survivor_neck", "forward",
                    "bleedout", "survivor_light", "legL_B", "armL_B", "armL_T", "armR_T", "armL",
                    "legL", "thighL", "spine",
                ],
            ),
        },
    );
    c.insert(
        SurvivorId::Rochelle,
        SurvivorTemplateInfo {
            kind: SurvivorId::Rochelle,
            display_name: "Rochelle",
            codename: "producer",
            anim_set: "producer",
            model_path: "survivors/survivor_producer.mdl",
            v_arms_model_path: "weapons/arms/v_arms_producer_new.mdl",
            vgui_panel_name: "s_panel_producer",
            vgui_incap_name: "s_panel_producer_incap",
            vgui_lobby_name: "s_panel_lobby_producer",
            vgui_select_name: "select_rochelle",
            attachments: build_attachments(
                SurvivorId::Rochelle,
                &[
                    "eyes", "mouth", "survivor_light", "forward", "lfoot", "rfoot", "muzzle_flash",
                    "survivor_neck", "bleedout", "legL_B", "armL_B", "armL_T", "armR_T", "armL",
                    "legL", "thighL", "spine", "pistol", "eholster", "L_weapon_bone",
                    "weapon_bone", "medkit", "primary", "melee", "molotov", "grenade", "pills",
                    "attach_R_shoulderBladeAim", "attach_L_shoulderBladeAim",
                ],
            ),
        },
    );
    c.insert(
        SurvivorId::Nick,
        SurvivorTemplateInfo {
            kind: SurvivorId::Nick,
            display_name: "Nick",
            codename: "gambler",
            anim_set: "gambler",
            model_path: "survivors/survivor_gambler.mdl",
            v_arms_model_path: "weapons/arms/v_arms_gambler_new.mdl",
            vgui_panel_name: "s_panel_gambler",
            vgui_incap_name: "s_panel_gambler_incap",
            vgui_lobby_name: "s_panel_lobby_gambler",
            vgui_select_name: "select_nick",
            attachments: build_attachments(
                SurvivorId::Nick,
                &[
                    "eyes", "mouth", "pistol", "eholster", "weapon_bone", "medkit", "primary",
                    "attach_R_shoulderBladeAim", "attach_L_shoulderBladeAim", "melee", "molotov",
                    "grenade", "pills", "lfoot", "rfoot", "muzzle_flash", "survivor_neck",
                    "forward", "bleedout", "survivor_light", "legL_B", "armL_B", "armL_T",
                    "armR_T", "armL", "legL", "thighL", "spine", "L_weapon_bone",
                ],
            ),
        },
    );
    c.insert(
        SurvivorId::Ellis,
        SurvivorTemplateInfo {
            kind: SurvivorId::Ellis,
            display_name: "Ellis",
            codename: "mechanic",
            anim_set: "mechanic",
            model_path: "survivors/survivor_mechanic.mdl",
            v_arms_model_path: "weapons/arms/v_arms_mechanic_new.mdl",
            vgui_panel_name: "s_panel_mechanic",
            vgui_incap_name: "s_panel_mechanic_incap",
            vgui_lobby_name: "s_panel_lobby_mechanic",
            vgui_select_name: "select_ellis",
            attachments: build_attachments(
                SurvivorId::Ellis,
                &[
                    "eyes", "mouth", "survivor_light", "forward", "pistol", "eholster",
                    "weapon_bone", "medkit", "primary", "attach_R_shoulderBladeAim",
                    "attach_L_shoulderBladeAim", "melee", "molotov", "grenade", "pills", "lfoot",
                    "rfoot", "muzzle_flash", "survivor_neck", "bleedout", "legL_B", "armL_B",
                    "armL_T", "armR_T", "armL", "legL", "thighL", "spine", "L_weapon_bone",
                ],
            ),
        },
    );
    c.insert(
        SurvivorId::Coach,
        SurvivorTemplateInfo {
            kind: SurvivorId::Coach,
            display_name: "Coach",
            codename: "coach",
            anim_set: "coach",
            model_path: "survivors/survivor_coach.mdl",
            v_arms_model_path: "weapons/arms/v_arms_coach_new.mdl",
            vgui_panel_name: "s_panel_coach",
            vgui_incap_name: "s_panel_coach_incap",
            vgui_lobby_name: "s_panel_lobby_coach",
            vgui_select_name: "select_coach",
            attachments: build_attachments(
                SurvivorId::Coach,
                &[
                    "eyes", "mouth", "survivor_light", "forward", "pistol", "eholster",
                    "weapon_bone", "medkit", "primary", "melee", "molotov", "grenade", "pills",
                    "L_weapon_bone", "lfoot", "rfoot", "muzzle_flash", "survivor_neck", "bleedout",
                    "legL_B", "armL_B", "armL_T", "armR_T", "armL", "legL", "thighL", "spine",
                ],
            ),
        },
    );
    c.insert(
        SurvivorId::Bill,
        SurvivorTemplateInfo {
            kind: SurvivorId::Bill,
            display_name: "Bill",
            codename: "namvet",
            anim_set: "namvet",
            model_path: "survivors/survivor_namvet.mdl",
            v_arms_model_path: "weapons/arms/v_arms_bill.mdl",
            vgui_panel_name: "s_panel_namvet",
            vgui_incap_name: "s_panel_namvet_incap",
            vgui_lobby_name: "s_panel_lobby_namvet",
            vgui_select_name: "select_bill",
            attachments: build_attachments(
                SurvivorId::Bill,
                &[
                    "eyes", "mouth", "cigarette", "melee", "pistol", "eholster", "L_weapon_bone",
                    "weapon_bone", "medkit", "primary", "attach_R_shoulderBladeAim",
                    "attach_L_shoulderBladeAim", "molotov", "grenade", "pills", "lfoot", "rfoot",
                    "muzzle_flash", "survivor_neck", "forward", "bleedout", "survivor_light",
                    "legL_B", "armL_B", "armL_T", "armR_T", "armL", "legL", "thighL", "spine",
                ],
            ),
        },
    );
    c.insert(
        SurvivorId::Francis,
        SurvivorTemplateInfo {
            kind: SurvivorId::Francis,
            display_name: "Francis",
            codename: "biker",
            anim_set: "biker",
            model_path: "survivors/survivor_biker.mdl",
            v_arms_model_path: "weapons/arms/v_arms_francis.mdl",
            vgui_panel_name: "s_panel_biker",
            vgui_incap_name: "s_panel_biker_incap",
            vgui_lobby_name: "s_panel_lobby_biker",
            vgui_select_name: "select_francis",
            attachments: build_attachments(
                SurvivorId::Francis,
                &[
                    "eyes", "mouth", "pistol", "medkit", "primary", "attach_R_shoulderBladeAim",
                    "attach_L_shoulderBladeAim", "molotov", "grenade", "pills", "melee",
                    "eholster", "lfoot", "rfoot", "muzzle_flash", "survivor_neck", "forward",
                    "bleedout", "survivor_light", "legL_B", "armL_B", "armL_T", "armR_T", "armL",
                    "legL", "thighL", "spine",
                ],
            ),
        },
    );
    c.insert(
        SurvivorId::Louis,
        SurvivorTemplateInfo {
            kind: SurvivorId::Louis,
            display_name: "Louis",
            codename: "manager",
            anim_set: "biker",
            model_path: "survivors/survivor_manager.mdl",
            v_arms_model_path: "weapons/arms/v_arms_louis.mdl",
            vgui_panel_name: "s_panel_manager",
            vgui_incap_name: "s_panel_manager_incap",
            vgui_lobby_name: "s_panel_lobby_manager",
            vgui_select_name: "select_louis",
            attachments: build_attachments(
                SurvivorId::Louis,
                &[
                    "eyes", "mouth", "pistol", "eholster", "attach_L_shoulderBladeAim",
                    "attach_R_shoulderBladeAim", "primary", "medkit", "pills", "grenade",
                    "molotov", "melee", "lfoot", "rfoot", "muzzle_flash", "survivor_neck",
                    "forward", "bleedout", "survivor_light", "legL_B", "armL_B", "armL_T",
                    "armR_T", "armL", "legL", "thighL", "spine",
                ],
            ),
        },
    );
    c
});

static MEDIAN_HEAD_HEIGHT_Z: Lazy<f32> = Lazy::new(|| {
    let mut heights = Vec::with_capacity(8);
    for kind in SurvivorId::ALL {
        let skel = SurvivorCatalog::load_reference_skeleton(kind);
        if let Some(head) = skel
            .iter()
            .find(|b| b.name.eq_ignore_ascii_case("ValveBiped.Bip01_Head1"))
        {
            let z = head.world_position().z;
            if z > 1.0 {
                heights.push(z);
            }
        }
    }
    if heights.is_empty() {
        return 64.602_21;
    }
    heights.sort_by(|a, b| a.total_cmp(b));
    let mid = heights.len() / 2;
    if heights.len() % 2 == 0 {
        (heights[mid - 1] + heights[mid]) * 0.5
    } else {
        heights[mid]
    }
});

pub struct SurvivorCatalog;

impl SurvivorCatalog {
    pub fn get(kind: SurvivorId) -> &'static SurvivorTemplateInfo {
        &CATALOG[&kind]
    }

    pub fn all() -> impl Iterator<Item = &'static SurvivorTemplateInfo> {
        SurvivorId::ALL.iter().map(|&k| &CATALOG[&k])
    }

    pub fn attachment_macro_default(name: &str) -> Option<&'static str> {
        ATTACHMENT_MACROS.get(name.to_ascii_lowercase().as_str()).copied()
    }

    pub fn attachment_macro_for(kind: SurvivorId, name: &str) -> Option<&'static str> {
        let key = name.to_ascii_lowercase();
        if let Some(official) = OFFICIAL_ATTACHMENTS.get(&kind) {
            if let Some(&line) = official.get(&key) {
                return Some(line);
            }
        }
        ATTACHMENT_MACROS.get(key.as_str()).copied()
    }

    pub fn load_reference_skeleton(kind: SurvivorId) -> Vec<SmdBone> {
        SmdSkeletonParser::parse(reference_skeleton_smd(kind))
    }

    pub fn load_viewmodel_skeleton(kind: SurvivorId) -> Vec<SmdBone> {
        SmdSkeletonParser::parse(viewmodel_skeleton_smd(kind))
    }

    pub fn median_reference_head_height_z() -> f32 {
        *MEDIAN_HEAD_HEIGHT_Z
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn embedded_unity_bridge_has_version_23() {
        assert!(UNITY_BRIDGE_EXPORTER_CS.contains("public const int BridgeVersion = 23;"));
    }

    #[test]
    fn embedded_builtin_poses_load_all_seven_poses() {
        let lib = BuiltinPoseLibrary::global();
        assert_eq!(lib.pose_count(), 7);
        for id in BuiltinPoseLibrary::POSE_IDS {
            let pose = lib.pose(id).expect("pose must exist");
            assert_eq!(pose.len(), 70);
            assert!(pose.contains_key("ValveBiped.Bip01_Pelvis"));
        }
    }

    #[test]
    fn all_eight_survivor_templates_and_skeletons_parse() {
        for kind in SurvivorId::ALL {
            let info = SurvivorCatalog::get(kind);
            assert!(!info.attachments.is_empty());
            assert!(!declare_sequences_qci(kind).is_empty());

            let ref_skel = SurvivorCatalog::load_reference_skeleton(kind);
            assert!(
                ref_skel.len() >= 50,
                "expected full reference skeleton for {:?}",
                kind
            );
            assert!(ref_skel
                .iter()
                .any(|b| b.name.eq_ignore_ascii_case("ValveBiped.Bip01_Head1")));

            let vm_skel = SurvivorCatalog::load_viewmodel_skeleton(kind);
            assert!(
                vm_skel.len() >= 30,
                "expected viewmodel skeleton for {:?}",
                kind
            );
        }

        let median_z = SurvivorCatalog::median_reference_head_height_z();
        assert!(
            (median_z - 64.602_21).abs() < 0.05,
            "unexpected median head Z: {}",
            median_z
        );
    }
}
