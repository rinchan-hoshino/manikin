use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

use glam::{Mat4, Vec2, Vec3, Vec4};
use manikin_cli::run_cli;
use manikin_core::audio::wav_vdat::WavVdatCodec;
use manikin_core::importers::baked_importer::ManikinBakedImporter;
use manikin_core::models::{
    AvatarBlendShapeChannel, AvatarBone, AvatarMaterial, AvatarMeshPart, AvatarScene, AvatarSubMesh,
    AvatarVertex, BoneWeight4, HumanoidBone,
};
use zip::write::SimpleFileOptions;
use zip::ZipWriter;

static TEST_DIR_SEQ: AtomicU64 = AtomicU64::new(1);

fn make_temp_dir(label: &str) -> PathBuf {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_nanos();
    let seq = TEST_DIR_SEQ.fetch_add(1, Ordering::Relaxed);
    let dir = std::env::temp_dir().join(format!(
        "manikin_cli_test_{label}_{}_{nanos}_{seq}",
        std::process::id()
    ));
    fs::create_dir_all(&dir).expect("create temp test dir");
    dir
}

fn contains_cjk_or_fullwidth(s: &str) -> bool {
    s.chars().any(|c| {
        matches!(
            c as u32,
            0x3000..=0x303F
                | 0x3040..=0x30FF
                | 0x3400..=0x4DBF
                | 0x4E00..=0x9FFF
                | 0xF900..=0xFAFF
                | 0xFF00..=0xFFEF
        )
    })
}

fn exec_cli(args: &[&str]) -> (i32, String, String) {
    let mut stdout = Vec::new();
    let mut stderr = Vec::new();
    let code = run_cli(args, &mut stdout, &mut stderr);
    (
        code,
        String::from_utf8(stdout).expect("utf8 stdout"),
        String::from_utf8(stderr).expect("utf8 stderr"),
    )
}

fn make_synthetic_humanoid_scene(name: &str) -> AvatarScene {
    let mut scene = AvatarScene {
        name: name.to_owned(),
        source_path: "/tmp/synthetic_avatar".to_owned(),
        source_format: "ManikinBaked".to_owned(),
        ..Default::default()
    };

    let bone_specs: &[(i32, i32, &str, HumanoidBone, Vec3, bool)] = &[
        (0, -1, "Hips", HumanoidBone::Hips, Vec3::new(0.0, 0.90, 0.0), false),
        (1, 0, "Spine", HumanoidBone::Spine, Vec3::new(0.0, 1.05, 0.0), false),
        (2, 1, "Chest", HumanoidBone::Chest, Vec3::new(0.0, 1.25, 0.0), false),
        (3, 2, "Neck", HumanoidBone::Neck, Vec3::new(0.0, 1.42, 0.0), false),
        (4, 3, "Head", HumanoidBone::Head, Vec3::new(0.0, 1.55, 0.0), false),
        (5, 0, "LeftUpperLeg", HumanoidBone::LeftUpperLeg, Vec3::new(0.10, 0.85, 0.0), false),
        (6, 5, "LeftLowerLeg", HumanoidBone::LeftLowerLeg, Vec3::new(0.10, 0.45, 0.0), false),
        (7, 6, "LeftFoot", HumanoidBone::LeftFoot, Vec3::new(0.10, 0.05, 0.0), false),
        (8, 0, "RightUpperLeg", HumanoidBone::RightUpperLeg, Vec3::new(-0.10, 0.85, 0.0), false),
        (9, 8, "RightLowerLeg", HumanoidBone::RightLowerLeg, Vec3::new(-0.10, 0.45, 0.0), false),
        (10, 9, "RightFoot", HumanoidBone::RightFoot, Vec3::new(-0.10, 0.05, 0.0), false),
        (11, 2, "LeftUpperArm", HumanoidBone::LeftUpperArm, Vec3::new(0.20, 1.35, 0.0), false),
        (12, 11, "LeftLowerArm", HumanoidBone::LeftLowerArm, Vec3::new(0.42, 1.35, 0.0), false),
        (13, 12, "LeftHand", HumanoidBone::LeftHand, Vec3::new(0.62, 1.35, 0.0), false),
        (14, 2, "RightUpperArm", HumanoidBone::RightUpperArm, Vec3::new(-0.20, 1.35, 0.0), false),
        (15, 14, "RightLowerArm", HumanoidBone::RightLowerArm, Vec3::new(-0.42, 1.35, 0.0), false),
        (16, 15, "RightHand", HumanoidBone::RightHand, Vec3::new(-0.62, 1.35, 0.0), false),
        (17, 4, "Hair_Back_01", HumanoidBone::None, Vec3::new(0.0, 1.50, -0.10), true),
    ];

    for &(id, parent_id, bname, role, pos, is_spring) in bone_specs {
        scene.bones.push(AvatarBone {
            index: id,
            parent_index: parent_id,
            name: bname.to_owned(),
            humanoid_role: role,
            local_position: pos,
            world_matrix: Mat4::from_translation(pos),
            is_spring_bone: is_spring,
            ..Default::default()
        });
    }

    scene.materials.push(AvatarMaterial {
        index: 0,
        name: "BodyMat".to_owned(),
        base_color: Vec4::new(0.92, 0.82, 0.78, 1.0),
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
        blend_shapes: vec![AvatarBlendShapeChannel {
            name: "vrc.v_aa".to_owned(),
            vertex_indices: vec![2],
            position_deltas: vec![Vec3::new(0.0, -0.01, 0.0)],
            normal_deltas: vec![Vec3::ZERO],
            applied_weight: 0.0,
        }],
        ..Default::default()
    });

    scene
}

fn write_synthetic_mkmb_zip(dir: &Path, name: &str) -> PathBuf {
    let scene = make_synthetic_humanoid_scene(name);
    let zip_path = dir.join(format!("{name}.manikin.zip"));
    ManikinBakedImporter::pack_bundle_to_path(&scene, &zip_path, 23, true)
        .expect("pack synthetic MKMB v2 .manikin.zip");
    zip_path
}

fn write_synthetic_voice_pack_zip(path: &Path, clip_names: &[&str]) {
    let samples = vec![0.15f32, -0.15, 0.08, -0.08, 0.0, 0.0, 0.04, -0.04];
    let wav = WavVdatCodec::encode_pcm16_mono_wav(&samples, 44100, None, None).0;
    let file = fs::File::create(path).expect("create synthetic voice pack zip");
    let mut zip = ZipWriter::new(file);
    let opts = SimpleFileOptions::default();
    for name in clip_names {
        zip.start_file(*name, opts).expect("start zip entry");
        zip.write_all(&wav).expect("write wav bytes");
    }
    zip.finish().expect("finish voice pack zip");
}

fn collect_files_recursive(root: &Path, out: &mut Vec<PathBuf>) {
    if let Ok(entries) = fs::read_dir(root) {
        for entry in entries.flatten() {
            let p = entry.path();
            if p.is_dir() {
                collect_files_recursive(&p, out);
            } else {
                out.push(p);
            }
        }
    }
}

#[test]
fn help_renders_in_all_four_languages_without_en_cjk_leaks() {
    let (code_en, out_en, err_en) = exec_cli(&["--lang", "en", "--help"]);
    assert_eq!(code_en, 0, "stderr={err_en}");
    assert!(out_en.contains("Manikin CLI"));
    assert!(out_en.contains("manikin convert"));
    assert!(
        !contains_cjk_or_fullwidth(&out_en),
        "English help leaked CJK: {out_en}"
    );

    let (code_zh_cn, out_zh_cn, _) = exec_cli(&["--lang", "zh-CN", "--help"]);
    assert_eq!(code_zh_cn, 0);
    assert!(out_zh_cn.contains("命令行工具"));
    assert!(out_zh_cn.contains("全局选项"));

    let (code_zh_tw, out_zh_tw, _) = exec_cli(&["--lang", "zh-TW", "--help"]);
    assert_eq!(code_zh_tw, 0);
    assert!(out_zh_tw.contains("命令列工具"));
    assert!(out_zh_tw.contains("全域選項"));

    let (code_ja, out_ja, _) = exec_cli(&["--lang", "ja", "--help"]);
    assert_eq!(code_ja, 0);
    assert!(out_ja.contains("アバター"));
    assert!(out_ja.contains("グローバルオプション"));

    // Convert help in English must also contain zero CJK and advertise --voice-preset
    let (code_conv_en, out_conv_en, _) = exec_cli(&["convert", "--help", "--lang=en"]);
    assert_eq!(code_conv_en, 0);
    assert!(out_conv_en.contains("--voice-preset"));
    assert!(out_conv_en.contains("--skip-compile"));
    assert!(
        !contains_cjk_or_fullwidth(&out_conv_en),
        "English convert help leaked CJK: {out_conv_en}"
    );
}

#[test]
fn invalid_language_and_voice_preset_return_localized_errors() {
    let (code_lang, _, err_lang) = exec_cli(&["--lang", "xx-INVALID", "env"]);
    assert_eq!(code_lang, 1);
    assert!(err_lang.contains("xx-INVALID"));

    let (code_vp, _, err_vp) = exec_cli(&[
        "convert",
        "dummy.manikin.zip",
        "--lang",
        "en",
        "--survivor",
        "zoey",
        "--voice-preset",
        "not_a_preset",
        "--out",
        "out.vpk",
    ]);
    assert_eq!(code_vp, 1);
    assert!(err_vp.contains("not_a_preset"));
    assert!(!contains_cjk_or_fullwidth(&err_vp));
}

#[test]
fn env_command_runs_in_english_chinese_and_json() {
    let (code_en, out_en, err_en) = exec_cli(&["env", "--lang", "en"]);
    assert!(
        code_en == 0 || code_en == 2,
        "unexpected exit code {code_en}, stderr={err_en}"
    );
    assert!(out_en.contains("Environment Doctor Report"));
    assert!(out_en.contains("Environment Doctor Checks:"));
    assert!(out_en.contains("Compile Ready"));
    assert!(
        !contains_cjk_or_fullwidth(&out_en),
        "English env output leaked CJK: {out_en}"
    );

    let (code_zh, out_zh, _) = exec_cli(&["doctor", "--lang", "zh-CN"]);
    assert!(code_zh == 0 || code_zh == 2);
    assert!(out_zh.contains("环境医生检查项"));
    assert!(out_zh.contains("编译就绪"));

    let (code_json, out_json, _) = exec_cli(&["env", "--lang", "en", "--json"]);
    assert!(code_json == 0 || code_json == 2);
    let parsed: serde_json::Value =
        serde_json::from_str(&out_json).expect("env --json must output valid JSON");
    assert_eq!(parsed["language_tag"], "en");
    assert_eq!(parsed["checks"].as_array().map(Vec::len), Some(6));
}

#[test]
fn inspect_command_reads_synthetic_mkmb_v2_bundle_and_runs_diagnostics() {
    let dir = make_temp_dir("inspect");
    let bundle_path = write_synthetic_mkmb_zip(&dir, "SyntheticRin");
    let bundle_str = bundle_path.to_string_lossy().into_owned();

    let (code_en, out_en, err_en) =
        exec_cli(&["inspect", &bundle_str, "--survivor", "zoey", "--lang", "en"]);
    assert_eq!(code_en, 0, "stderr={err_en}");
    assert!(out_en.contains("SyntheticRin"));
    assert!(out_en.contains("18 total, 17 humanoid matched"));
    assert!(out_en.contains("1 triangles, 3 vertices, 1 mesh parts, 1 blendshapes"));
    assert!(out_en.contains("Pre-Flight Diagnostics (Zoey):"));
    assert!(
        !contains_cjk_or_fullwidth(&out_en),
        "English inspect output leaked CJK: {out_en}"
    );

    let (code_zh, out_zh, err_zh) = exec_cli(&[
        "inspect",
        "--input",
        &bundle_str,
        "--survivor",
        "rochelle",
        "--lang",
        "zh-CN",
    ]);
    assert_eq!(code_zh, 0, "stderr={err_zh}");
    assert!(out_zh.contains("预检诊断（Rochelle）"));
    assert!(out_zh.contains("形态键"));

    let (code_json, out_json, err_json) =
        exec_cli(&["inspect", &bundle_str, "--lang", "en", "--json"]);
    assert_eq!(code_json, 0, "stderr={err_json}");
    let parsed: serde_json::Value =
        serde_json::from_str(&out_json).expect("inspect --json must output valid JSON");
    assert_eq!(parsed["inspect"]["avatar_name"], "SyntheticRin");
    assert_eq!(parsed["blendshape_count"], 1);
    assert!(parsed["diagnostics"]["items"].as_array().is_some_and(|a| !a.is_empty()));

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn convert_skip_compile_stages_qc_smd_vtf_vmt_portraits_and_voice_pack() {
    let dir = make_temp_dir("convert_voice");
    let bundle_path = write_synthetic_mkmb_zip(&dir, "VoiceTestAvatar");
    let work_dir = dir.join("work");
    let out_vpk = dir.join("VoiceTestAvatar_zoey.vpk");
    let voice_dir = dir.join("voice_assets");
    fs::create_dir_all(&voice_dir).expect("create voice_assets dir");

    // Place synthetic voice pack zip using the exact catalog filename for soft_loli + zoey
    let voice_zip_path = voice_dir.join("soft_loli__teenangst.zip");
    write_synthetic_voice_pack_zip(&voice_zip_path, &["hurrah01.wav", "thanks01.wav"]);

    let bundle_str = bundle_path.to_string_lossy().into_owned();
    let work_str = work_dir.to_string_lossy().into_owned();
    let out_str = out_vpk.to_string_lossy().into_owned();
    let voice_dir_str = voice_dir.to_string_lossy().into_owned();

    let (code, stdout, stderr) = exec_cli(&[
        "convert",
        &bundle_str,
        "--skip-compile",
        "--survivor",
        "zoey",
        "--voice-preset",
        "soft_loli",
        "--voice-pack-dir",
        &voice_dir_str,
        "--no-verify-voice-hash",
        "--work-dir",
        &work_str,
        "--out",
        &out_str,
        "--portrait-bg",
        "#1E293B",
        "--lang",
        "en",
    ]);

    assert_eq!(code, 0, "stdout={stdout}\nstderr={stderr}");
    assert!(stdout.contains("Soft Loli (2 clips bundled)"), "stdout={stdout}");
    assert!(stdout.contains("(compile skipped)"), "stdout={stdout}");
    assert!(
        !contains_cjk_or_fullwidth(&stdout),
        "English convert output leaked CJK: {stdout}"
    );

    let mut staged = Vec::new();
    collect_files_recursive(&work_dir, &mut staged);
    let rel_paths: Vec<String> = staged
        .iter()
        .filter_map(|p| p.strip_prefix(&work_dir).ok())
        .map(|p| p.to_string_lossy().replace('\\', "/"))
        .collect();

    assert!(
        rel_paths.iter().any(|p| p.ends_with(".qc")),
        "expected staged .qc file, found: {rel_paths:?}"
    );
    assert!(
        rel_paths.iter().any(|p| p.ends_with(".smd")),
        "expected staged .smd file, found: {rel_paths:?}"
    );
    assert!(
        rel_paths.iter().any(|p| p.ends_with(".vtf")),
        "expected staged .vtf file, found: {rel_paths:?}"
    );
    assert!(
        rel_paths.iter().any(|p| p.ends_with(".vmt")),
        "expected staged .vmt file, found: {rel_paths:?}"
    );
    assert!(
        rel_paths
            .iter()
            .any(|p| p.contains("vgui") && p.ends_with(".vtf")),
        "expected staged VGUI portrait .vtf, found: {rel_paths:?}"
    );
    assert!(
        rel_paths
            .iter()
            .any(|p| p.ends_with("sound/player/survivor/voice/teengirl/hurrah01.wav")),
        "expected staged voice .wav, found: {rel_paths:?}"
    );
    assert!(
        rel_paths.iter().any(|p| p.ends_with("sound/sound.cache")),
        "expected staged sound/sound.cache, found: {rel_paths:?}"
    );

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn convert_all_survivors_skip_compile_succeeds_for_all_eight() {
    let dir = make_temp_dir("convert_all");
    let bundle_path = write_synthetic_mkmb_zip(&dir, "AllEightAvatar");
    let out_dir = dir.join("out_all");
    let work_dir = dir.join("work_all");

    let bundle_str = bundle_path.to_string_lossy().into_owned();
    let out_str = out_dir.to_string_lossy().into_owned();
    let work_str = work_dir.to_string_lossy().into_owned();

    let (code, stdout, stderr) = exec_cli(&[
        "convert",
        &bundle_str,
        "--skip-compile",
        "--survivor",
        "all",
        "--out",
        &out_str,
        "--work-dir",
        &work_str,
        "--uniform-median-height",
        "--lang",
        "zh-CN",
    ]);

    assert_eq!(code, 0, "stdout={stdout}\nstderr={stderr}");
    assert!(stdout.contains("8/8"), "stdout={stdout}");

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn convert_custom_voice_dir_rejects_conflict_with_voice_preset_and_empty_folder() {
    let dir = make_temp_dir("custom_voice_errors");
    let bundle_path = write_synthetic_mkmb_zip(&dir, "CustomVoiceErrAvatar");
    let empty_voice_dir = dir.join("empty_voices");
    fs::create_dir_all(&empty_voice_dir).expect("create empty voice dir");

    let bundle_str = bundle_path.to_string_lossy().into_owned();
    let empty_dir_str = empty_voice_dir.to_string_lossy().into_owned();

    // 1. Mutually exclusive flags must return a localized error immediately.
    let (code_conflict, _out, err_conflict) = exec_cli(&[
        "convert",
        &bundle_str,
        "--skip-compile",
        "--survivor",
        "zoey",
        "--voice-preset",
        "soft_loli",
        "--custom-voice-dir",
        &empty_dir_str,
        "--lang",
        "en",
    ]);
    assert_ne!(code_conflict, 0, "expected conflict exit code");
    assert!(
        err_conflict.contains("--voice-preset") && err_conflict.contains("--custom-voice-dir"),
        "expected mutual exclusion message, got: {err_conflict}"
    );

    // 2. Empty custom voice folder must abort conversion with a clear error.
    let work_dir = dir.join("work_empty");
    let out_vpk = dir.join("EmptyVoice_zoey.vpk");
    let (code_empty, _out2, err_empty) = exec_cli(&[
        "convert",
        &bundle_str,
        "--skip-compile",
        "--survivor",
        "zoey",
        "--custom-voice-dir",
        &empty_dir_str,
        "--work-dir",
        &work_dir.to_string_lossy(),
        "--out",
        &out_vpk.to_string_lossy(),
        "--lang",
        "en",
    ]);
    assert_ne!(code_empty, 0, "expected empty folder failure exit code");
    assert!(
        err_empty.contains("No supported audio files"),
        "expected explicit empty-folder error, got: {err_empty}"
    );

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn convert_custom_voice_dir_transcodes_and_bundles_into_stage() {
    let dir = make_temp_dir("custom_voice_ok");
    let bundle_path = write_synthetic_mkmb_zip(&dir, "CustomVoiceOkAvatar");
    let custom_dir = dir.join("my_zoey_voices");
    fs::create_dir_all(&custom_dir).expect("create custom voice dir");

    // Write two synthetic 22050 Hz PCM16 WAV clips (to verify resampling to 44100 Hz mono + sound.cache).
    let pcm_samples: Vec<f32> = (0..2205)
        .map(|n| (n as f32 * 0.1).sin() * 0.4)
        .collect();
    let wav_bytes = WavVdatCodec::encode_pcm16_mono_wav(&pcm_samples, 22_050, None, None).0;
    fs::write(custom_dir.join("hurrah01.wav"), &wav_bytes).expect("write hurrah01.wav");
    fs::write(custom_dir.join("thanks01.wav"), &wav_bytes).expect("write thanks01.wav");

    let work_dir = dir.join("work_custom");
    let out_vpk = dir.join("CustomVoice_zoey.vpk");

    let (code, stdout, stderr) = exec_cli(&[
        "convert",
        &bundle_path.to_string_lossy(),
        "--skip-compile",
        "--survivor",
        "zoey",
        "--custom-voice-dir",
        &custom_dir.to_string_lossy(),
        "--work-dir",
        &work_dir.to_string_lossy(),
        "--out",
        &out_vpk.to_string_lossy(),
        "--lang",
        "en",
    ]);

    assert_eq!(code, 0, "stdout={stdout}\nstderr={stderr}");
    assert!(stdout.contains("2 clips"), "stdout={stdout}");
    assert!(
        !contains_cjk_or_fullwidth(&stdout),
        "English output leaked CJK: {stdout}"
    );

    let mut staged = Vec::new();
    collect_files_recursive(&work_dir, &mut staged);
    let rel_paths: Vec<String> = staged
        .iter()
        .filter_map(|p| p.strip_prefix(&work_dir).ok())
        .map(|p| p.to_string_lossy().replace('\\', "/"))
        .collect();

    assert!(
        rel_paths
            .iter()
            .any(|p| p.ends_with("sound/player/survivor/voice/teengirl/hurrah01.wav")),
        "expected staged custom hurrah01.wav, found: {rel_paths:?}"
    );
    assert!(
        rel_paths
            .iter()
            .any(|p| p.ends_with("sound/player/survivor/voice/teengirl/thanks01.wav")),
        "expected staged custom thanks01.wav, found: {rel_paths:?}"
    );
    assert!(
        rel_paths.iter().any(|p| p.ends_with("sound/sound.cache")),
        "expected staged sound/sound.cache, found: {rel_paths:?}"
    );

    let _ = fs::remove_dir_all(&dir);
}
