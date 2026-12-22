//! Stage 4B integration & unit tests for `manikin-app::state`:
//! 1. `WorkbenchState` profile roundtrip + 4-language `Auto/En/ZhCn/ZhTw/Ja` live hot-switch
//! 2. 8-survivor `RosterMatrixState` & `RetargetOptions` mapping (incl. `64.602209"` median height & `voice_preset_id`)
//! 3. VGUI 4-portrait live preview RGBA generation (`PortraitWorkshopState`)
//! 4. `VoiceAuditionController` offline `MANIKIN_VOICE_ASSET_DIR` resolution & playback state transitions
//! 5. `AppUpdaterController` & `--print-update-config` pure GitHub JSON output with zero `acv` references
//! 6. `BackgroundJobManager` / `WorkbenchState` async roundtrip (`EnvironmentDoctor` + synthetic `"MKMB"` v2 `.manikin.zip` import & diagnostics)

use glam::{Mat4, Quat, Vec2, Vec3};
use manikin_app::state::{
    AppUpdaterController, BackgroundJobManager, JobCommand, JobEvent, PortraitWorkshopState,
    VoiceAuditionController, VoiceAuditionStatus, WorkbenchState, PORTRAIT_BG_PRESETS,
    ROSTER_ORDER,
};
use manikin_core::compiler::preview_session::LivePreviewCompileCache;
use manikin_core::importers::ManikinBakedImporter;
use manikin_core::models::{
    AvatarBone, AvatarMaterial, AvatarMeshPart, AvatarScene, AvatarSubMesh, AvatarTexture,
    AvatarVertex, BoneWeight4, HumanoidBone, PortraitBackgroundPreset, RetargetOptions, SurvivorId,
    VguiPortraitSettings, VoicePresetId,
};
use manikin_i18n::{ResolvedLanguage, TrKey, UiLanguage};
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

static TEST_DIR_SEQ: AtomicU64 = AtomicU64::new(1);

fn make_temp_dir(tag: &str) -> PathBuf {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos() as u64)
        .unwrap_or(0);
    let seq = TEST_DIR_SEQ.fetch_add(1, Ordering::Relaxed);
    let dir = std::env::temp_dir()
        .join("manikin-stage4b-tests")
        .join(format!("{tag}_{nanos:x}_{seq}"));
    std::fs::create_dir_all(&dir).expect("create temp dir");
    dir
}

fn build_synthetic_avatar_scene(name: &str) -> AvatarScene {
    let mut scene = AvatarScene {
        name: name.to_owned(),
        source_format: "ManikinBaked".to_owned(),
        ..Default::default()
    };

    let bone_specs: &[(i32, &str, HumanoidBone, Vec3)] = &[
        (-1, "Hips", HumanoidBone::Hips, Vec3::new(0.0, 0.90, 0.0)),
        (0, "Spine", HumanoidBone::Spine, Vec3::new(0.0, 1.05, 0.0)),
        (1, "Chest", HumanoidBone::Chest, Vec3::new(0.0, 1.25, 0.0)),
        (2, "Neck", HumanoidBone::Neck, Vec3::new(0.0, 1.42, 0.0)),
        (3, "Head", HumanoidBone::Head, Vec3::new(0.0, 1.56, 0.0)),
        (0, "LeftUpperLeg", HumanoidBone::LeftUpperLeg, Vec3::new(0.10, 0.86, 0.0)),
        (5, "LeftLowerLeg", HumanoidBone::LeftLowerLeg, Vec3::new(0.10, 0.45, 0.0)),
        (6, "LeftFoot", HumanoidBone::LeftFoot, Vec3::new(0.10, 0.05, 0.0)),
        (0, "RightUpperLeg", HumanoidBone::RightUpperLeg, Vec3::new(-0.10, 0.86, 0.0)),
        (8, "RightLowerLeg", HumanoidBone::RightLowerLeg, Vec3::new(-0.10, 0.45, 0.0)),
        (9, "RightFoot", HumanoidBone::RightFoot, Vec3::new(-0.10, 0.05, 0.0)),
        (2, "LeftUpperArm", HumanoidBone::LeftUpperArm, Vec3::new(0.18, 1.36, 0.0)),
        (11, "LeftLowerArm", HumanoidBone::LeftLowerArm, Vec3::new(0.42, 1.36, 0.0)),
        (12, "LeftHand", HumanoidBone::LeftHand, Vec3::new(0.64, 1.36, 0.0)),
        (2, "RightUpperArm", HumanoidBone::RightUpperArm, Vec3::new(-0.18, 1.36, 0.0)),
        (14, "RightLowerArm", HumanoidBone::RightLowerArm, Vec3::new(-0.42, 1.36, 0.0)),
        (15, "RightHand", HumanoidBone::RightHand, Vec3::new(-0.64, 1.36, 0.0)),
    ];

    for (idx, &(parent, bname, role, world_pos)) in bone_specs.iter().enumerate() {
        let local_pos = if parent >= 0 {
            world_pos - bone_specs[parent as usize].3
        } else {
            world_pos
        };
        scene.bones.push(AvatarBone {
            index: idx as i32,
            parent_index: parent,
            name: bname.to_owned(),
            local_position: local_pos,
            local_rotation: Quat::IDENTITY,
            local_scale: Vec3::ONE,
            world_matrix: Mat4::from_translation(world_pos),
            humanoid_role: role,
            is_spring_bone: false,
        });
    }

    // Minimal 4x4 PNG texture encoded via manikin_app::wgpu_viewport::png_codec
    let tex_rgba = vec![220u8, 180, 160, 255].repeat(16);
    let png_bytes = manikin_app::wgpu_viewport::rgba_to_png_bytes(&tex_rgba, 4, 4).expect("encode 4x4 png");
    scene.materials.push(AvatarMaterial {
        index: 0,
        name: "BodyMat".to_owned(),
        texture_hint: "body.png".to_owned(),
        main_texture: Some(AvatarTexture {
            name: "body.png".to_owned(),
            source_path: "textures/body.png".to_owned(),
            encoded_bytes: png_bytes,
        }),
        ..Default::default()
    });

    let verts = vec![
        AvatarVertex {
            position: Vec3::new(-0.15, 0.0, 0.0),
            normal: Vec3::Z,
            uv: Vec2::new(0.0, 0.0),
            weights: BoneWeight4::single(0),
        },
        AvatarVertex {
            position: Vec3::new(0.15, 0.0, 0.0),
            normal: Vec3::Z,
            uv: Vec2::new(1.0, 0.0),
            weights: BoneWeight4::single(0),
        },
        AvatarVertex {
            position: Vec3::new(0.0, 1.58, 0.0),
            normal: Vec3::Z,
            uv: Vec2::new(0.5, 1.0),
            weights: BoneWeight4::single(4),
        },
    ];
    scene.mesh_parts.push(AvatarMeshPart {
        name: "Body".to_owned(),
        default_active: true,
        vertices: verts,
        sub_meshes: vec![AvatarSubMesh {
            material_index: 0,
            start_vertex: 0,
            vertex_count: 3,
        }],
        ..Default::default()
    });

    scene
}

fn build_minimal_wav_bytes() -> Vec<u8> {
    // Valid 44100 Hz 16-bit mono PCM RIFF/WAVE with 16 silent samples (76 bytes total).
    let sample_rate: u32 = 44_100;
    let num_samples: u32 = 16;
    let data_bytes = num_samples * 2;
    let riff_size = 36 + data_bytes;
    let mut out = Vec::with_capacity(44 + data_bytes as usize);
    out.extend_from_slice(b"RIFF");
    out.extend_from_slice(&riff_size.to_le_bytes());
    out.extend_from_slice(b"WAVE");
    out.extend_from_slice(b"fmt ");
    out.extend_from_slice(&16u32.to_le_bytes());
    out.extend_from_slice(&1u16.to_le_bytes()); // PCM
    out.extend_from_slice(&1u16.to_le_bytes()); // mono
    out.extend_from_slice(&sample_rate.to_le_bytes());
    out.extend_from_slice(&(sample_rate * 2).to_le_bytes());
    out.extend_from_slice(&2u16.to_le_bytes());
    out.extend_from_slice(&16u16.to_le_bytes());
    out.extend_from_slice(b"data");
    out.extend_from_slice(&data_bytes.to_le_bytes());
    out.resize(44 + data_bytes as usize, 0);
    out
}

#[test]
fn group1_workbench_profile_roundtrip_and_four_language_hot_switch() {
    let tmp = make_temp_dir("g1_profile_i18n");
    let profile_path = tmp.join("workspace-profile.json");

    let mut wb = WorkbenchState::new(Some(profile_path.clone()));
    assert_eq!(wb.ui_language, UiLanguage::Auto);

    // Hot-switch across all 4 explicit UI languages + Auto without restart.
    let expected = [
        (UiLanguage::En, ResolvedLanguage::En),
        (UiLanguage::ZhCn, ResolvedLanguage::ZhCn),
        (UiLanguage::ZhTw, ResolvedLanguage::ZhTw),
        (UiLanguage::Ja, ResolvedLanguage::Ja),
    ];
    let mut labels = Vec::new();
    for (ui_lang, resolved) in expected {
        wb.set_ui_language(ui_lang);
        assert_eq!(wb.ui_language, ui_lang);
        assert_eq!(wb.resolved_language, resolved);
        assert_eq!(wb.profile.ui_language, ui_lang);
        let export_label = wb.tr(TrKey::ToolbarExportVpk);
        assert!(!export_label.trim().is_empty());
        labels.push(export_label);
    }
    // Verify all 4 resolved locales produced distinct localized strings or valid translations.
    assert_ne!(labels[0], labels[1]); // en vs zh-CN
    assert_ne!(labels[0], labels[3]); // en vs ja

    // Persist voice preset + Japanese UI language and reload into a fresh WorkbenchState.
    wb.set_voice_preset(VoicePresetId::SoftLoli);
    wb.select_survivor(SurvivorId::Rochelle);
    wb.save_profile().expect("save profile");

    let reloaded = WorkbenchState::new(Some(profile_path));
    assert_eq!(reloaded.ui_language, UiLanguage::Ja);
    assert_eq!(reloaded.resolved_language, ResolvedLanguage::Ja);
    assert_eq!(reloaded.options.voice_preset_id, VoicePresetId::SoftLoli);
    assert_eq!(reloaded.active_survivor, SurvivorId::Rochelle);

    // Switch back to Auto cleanly.
    let mut reloaded = reloaded;
    reloaded.set_ui_language(UiLanguage::Auto);
    assert_eq!(reloaded.ui_language, UiLanguage::Auto);

    let _ = std::fs::remove_dir_all(&tmp);
}

#[test]
fn group2_roster_matrix_8_survivors_and_retarget_options_mapping() {
    let tmp = make_temp_dir("g2_roster_options");
    let profile_path = tmp.join("workspace-profile.json");
    let mut wb = WorkbenchState::new(Some(profile_path.clone()));

    assert_eq!(wb.roster.slots.len(), 8);
    assert_eq!(ROSTER_ORDER.len(), 8);
    assert_eq!(wb.roster.bound_count(), 0);

    // Verify 64.602209" uniform median survivor height toggle.
    wb.set_uniform_median_survivor_height(true);
    assert!(wb.options.uniform_median_survivor_height);
    assert!(
        (wb.effective_target_head_height_inches() - 64.602_21).abs() < 1e-4,
        "expected 64.602209 median height, got {}",
        wb.effective_target_head_height_inches()
    );
    assert!(
        (RetargetOptions::UNIFORM_MEDIAN_SURVIVOR_HEAD_Z - 64.602_21).abs() < 1e-4
    );

    // Load a synthetic scene and bind it to Zoey and Ellis with distinct voice presets & titles.
    let scene = build_synthetic_avatar_scene("Kikyo");
    wb.load_scene_direct(scene, Some(tmp.join("kikyo.manikin.zip")));

    wb.select_survivor(SurvivorId::Zoey);
    wb.options.addon_title = "Kikyo Zoey".into();
    wb.set_voice_preset(VoicePresetId::SoftLoli);
    assert!(wb.bind_current_scene_to_active_survivor());

    wb.select_survivor(SurvivorId::Ellis);
    wb.options.addon_title = "Kikyo Ellis".into();
    wb.set_voice_preset(VoicePresetId::BrightBoy);
    assert!(wb.bind_current_scene_to_active_survivor());

    assert_eq!(wb.roster.bound_count(), 2);
    assert_eq!(wb.roster.enabled_bound_count(), 2);
    assert_eq!(wb.roster.slot(SurvivorId::Zoey).voice_preset_id, VoicePresetId::SoftLoli);
    assert_eq!(wb.roster.slot(SurvivorId::Ellis).voice_preset_id, VoicePresetId::BrightBoy);

    // Disable Ellis for batch export and verify ordered_enabled_bindings returns only Zoey.
    wb.roster.set_slot_batch_enabled(SurvivorId::Ellis, false);
    assert_eq!(wb.roster.enabled_bound_count(), 1);
    let enabled = wb.roster.ordered_enabled_bindings(&mut wb.profile);
    assert_eq!(enabled.len(), 1);
    assert_eq!(enabled[0].survivor, SurvivorId::Zoey);
    assert_eq!(enabled[0].voice_preset_id, VoicePresetId::SoftLoli);
    assert!(enabled[0].options_preset.uniform_median_survivor_height);

    // Switching back to Zoey restores Zoey's bound options & voice preset.
    wb.select_survivor(SurvivorId::Zoey);
    assert_eq!(wb.options.addon_title, "Kikyo Zoey");
    assert_eq!(wb.options.voice_preset_id, VoicePresetId::SoftLoli);
    assert!(wb.options.uniform_median_survivor_height);

    // Unbind Ellis cleanly.
    assert!(wb.unbind_survivor(SurvivorId::Ellis));
    assert_eq!(wb.roster.bound_count(), 1);

    let _ = std::fs::remove_dir_all(&tmp);
}

#[test]
fn group3_vgui_four_portrait_live_preview_rgba_generation() {
    let tmp = make_temp_dir("g3_portraits");
    let mut workshop = PortraitWorkshopState::new();
    let mut settings = VguiPortraitSettings::default();

    // Auto 3D capture request flag sets and clears cleanly once auto 3D PNG is supplied.
    assert!(!workshop.auto_3d_capture_needed);
    workshop.request_auto_3d_capture();
    assert!(workshop.auto_3d_capture_needed);

    // Feed a 32x32 colored PNG as the auto 3D portrait source.
    let mut src_rgba = vec![0u8; 32 * 32 * 4];
    for px in src_rgba.chunks_exact_mut(4) {
        px.copy_from_slice(&[240, 120, 40, 255]);
    }
    let src_png = manikin_app::wgpu_viewport::rgba_to_png_bytes(&src_rgba, 32, 32).expect("encode png");
    workshop.set_auto_3d_png(src_png);
    assert!(!workshop.auto_3d_capture_needed);

    assert_eq!(PORTRAIT_BG_PRESETS.len(), 6);
    let preview1 = workshop.ensure_preview_generated(&settings).clone();
    assert_eq!((preview1.panel_width, preview1.panel_height), (128, 128));
    assert_eq!(preview1.panel_rgba.len(), 128 * 128 * 4);
    assert_eq!((preview1.incap_width, preview1.incap_height), (256, 128));
    assert_eq!(preview1.incap_rgba.len(), 256 * 128 * 4);
    assert_eq!((preview1.lobby_width, preview1.lobby_height), (256, 256));
    assert_eq!(preview1.lobby_rgba.len(), 256 * 256 * 4);
    assert_eq!((preview1.select_width, preview1.select_height), (256, 256));
    assert_eq!(preview1.select_rgba.len(), 256 * 256 * 4);
    assert_eq!((preview1.addonimage_width, preview1.addonimage_height), (256, 256));
    assert_eq!(preview1.addonimage_rgba.len(), 256 * 256 * 4);
    // addonimage must be opaque (alpha = 255 everywhere).
    assert!(preview1.addonimage_rgba.chunks_exact(4).all(|px| px[3] == 255));

    // Default incap portrait desaturates the subject bust (62x62 at x=20..82, y=0..62);
    // disabling `apply_incap_injured_tint` restores color.
    let incap_bust_center_idx = (31 * 256 + 51) * 4;
    let r_desat = preview1.incap_rgba[incap_bust_center_idx];
    let g_desat = preview1.incap_rgba[incap_bust_center_idx + 1];
    let b_desat = preview1.incap_rgba[incap_bust_center_idx + 2];
    assert!(
        r_desat.abs_diff(g_desat) <= 2 && g_desat.abs_diff(b_desat) <= 2 && r_desat > 40,
        "default incap subject should be desaturated grayscale, got RGB=({r_desat},{g_desat},{b_desat})"
    );
    settings.apply_incap_injured_tint = false;
    workshop.mark_dirty();
    let preview_incap_color = workshop.ensure_preview_generated(&settings).clone();
    assert_ne!(preview_incap_color.incap_rgba, preview1.incap_rgba);
    settings.apply_incap_injured_tint = true;
    workshop.mark_dirty();

    // Mutating backdrop & framing bumps preview revision and regenerates cleanly.
    workshop.set_custom_rgb([0x33, 0x66, 0x99], &mut settings);
    assert_eq!(settings.background_preset, PortraitBackgroundPreset::SolidColor);
    assert_eq!(settings.custom_background_hex, "#336699");
    workshop.set_framing(1.35, 0.15, -0.10, &mut settings);

    let preview2 = workshop.ensure_preview_generated(&settings).clone();
    assert!(preview2.revision > preview1.revision);
    assert_ne!(preview2.lobby_rgba, preview1.lobby_rgba);

    // Independent HUD panel & incap overrides support TGA files and clean restore.
    let panel_tga_path = tmp.join("panel_override.tga");
    let panel_img = image::RgbaImage::from_pixel(16, 16, image::Rgba([20, 220, 90, 255]));
    panel_img
        .save_with_format(&panel_tga_path, image::ImageFormat::Tga)
        .expect("write panel tga");
    let incap_tga_path = tmp.join("incap_override.tga");
    let incap_img = image::RgbaImage::from_pixel(16, 16, image::Rgba([40, 80, 230, 255]));
    incap_img
        .save_with_format(&incap_tga_path, image::ImageFormat::Tga)
        .expect("write incap tga");

    workshop
        .set_custom_panel_image_file(&panel_tga_path, &mut settings)
        .expect("load custom panel TGA");
    assert!(settings.use_custom_panel_image);
    workshop
        .set_custom_incap_image_file(&incap_tga_path, &mut settings)
        .expect("load custom incap TGA");
    assert!(settings.use_custom_incap_image);

    let preview_overrides = workshop.ensure_preview_generated(&settings).clone();
    assert_ne!(preview_overrides.panel_rgba, preview2.panel_rgba);
    assert_ne!(preview_overrides.incap_rgba, preview2.incap_rgba);
    assert_eq!(preview_overrides.lobby_rgba, preview2.lobby_rgba);

    workshop.clear_custom_panel_image(&mut settings);
    workshop.clear_custom_incap_image(&mut settings);
    assert!(!settings.use_custom_panel_image);
    assert!(!settings.use_custom_incap_image);

    // Local main image override and restore back to Auto 3D.
    workshop
        .set_local_image_file(&panel_tga_path, &mut settings)
        .expect("load main TGA");
    assert_eq!(
        settings.source_mode,
        manikin_core::models::PortraitSourceMode::LocalImage
    );
    workshop.restore_auto_3d_main(&mut settings);
    assert_eq!(
        settings.source_mode,
        manikin_core::models::PortraitSourceMode::Auto3D
    );
    assert!(settings.local_image_path.is_none());

    // Reset framing restores defaults without discarding source.
    workshop.reset_framing(&mut settings);
    assert!((settings.zoom - 1.0).abs() < 1e-5);
    assert!(settings.pan_x.abs() < 1e-5);
    assert!(settings.pan_y.abs() < 1e-5);

    let _ = std::fs::remove_dir_all(&tmp);
}

#[test]
fn group4_voice_audition_offline_asset_dir_and_playback_transitions() {
    let tmp = make_temp_dir("g4_voice_audition");
    let cache_dir = tmp.join("cache");

    // Use real voice release assets if MANIKIN_TEST_VOICE_ASSETS_DIR is set and present,
    // otherwise create a temporary fixture WAV.
    let asset_dir = match std::env::var_os("MANIKIN_TEST_VOICE_ASSETS_DIR").map(PathBuf::from) {
        Some(dir) if dir.join("soft_loli__zoey__preview.wav").is_file() => dir,
        _ => {
            let fixture_dir = tmp.join("release-assets");
            std::fs::create_dir_all(&fixture_dir).expect("mkdir fixture");
            std::fs::write(
                fixture_dir.join("soft_loli__zoey__preview.wav"),
                build_minimal_wav_bytes(),
            )
            .expect("write fixture wav");
            fixture_dir
        }
    };

    let mut ctrl = VoiceAuditionController::new(Some(cache_dir), Some(asset_dir));
    assert_eq!(ctrl.status(), &VoiceAuditionStatus::Idle);
    assert!(!ctrl.is_playing());

    // All 9 items ("none" + 8 curated presets) must localize cleanly and detect the cached preview.
    let items_en = ctrl.list_presets_for_survivor(ResolvedLanguage::En, SurvivorId::Zoey);
    let items_ja = ctrl.list_presets_for_survivor(ResolvedLanguage::Ja, SurvivorId::Zoey);
    assert_eq!(items_en.len(), 9);
    assert_eq!(items_ja.len(), 9);
    let soft_loli_item = items_en
        .iter()
        .find(|i| i.id == VoicePresetId::SoftLoli)
        .expect("SoftLoli present");
    assert!(soft_loli_item.preview_cached, "offline preview WAV must be detected");

    // Resolve and start playback instantaneously offline.
    let resolved = ctrl
        .resolve_local_preview_path(VoicePresetId::SoftLoli, SurvivorId::Zoey)
        .expect("resolved soft_loli__zoey__preview.wav");
    assert!(resolved.is_file());

    ctrl.audition_preview(VoicePresetId::SoftLoli, SurvivorId::Zoey);
    assert!(ctrl.is_playing());
    match ctrl.status() {
        VoiceAuditionStatus::Playing {
            preset,
            survivor,
            source_path,
        } => {
            assert_eq!(*preset, VoicePresetId::SoftLoli);
            assert_eq!(*survivor, SurvivorId::Zoey);
            assert_eq!(source_path.as_deref(), Some(resolved.as_path()));
        }
        other => panic!("expected Playing status, got {other:?}"),
    }

    // Stop playback transitions cleanly back to Idle.
    ctrl.stop_playback();
    assert!(!ctrl.is_playing());
    assert_eq!(ctrl.status(), &VoiceAuditionStatus::Idle);

    // Selecting None stays Idle.
    ctrl.audition_preview(VoicePresetId::None, SurvivorId::Zoey);
    assert_eq!(ctrl.status(), &VoiceAuditionStatus::Idle);

    let _ = std::fs::remove_dir_all(&tmp);
}

#[test]
fn group5_updater_print_update_config_pure_github_zero_acv() {
    let tmp = make_temp_dir("g5_updater_config");
    let out_json_path = tmp.join("update-config.json");

    // 1. Direct controller verification
    let updater = AppUpdaterController::new(Some(tmp.clone()), Some("1.0.0".into()));
    let json_direct = updater
        .format_or_write_update_config(Some(&out_json_path))
        .expect("format update config");
    assert!(out_json_path.is_file());
    assert!(json_direct.contains("https://api.github.com/repos/rinchan-hoshino/manikin/releases/latest"));
    assert!(json_direct.contains("rinchan-hoshino/manikin"));
    assert!(
        !json_direct.to_ascii_lowercase().contains("acv"),
        "update config must contain zero acv references: {json_direct}"
    );

    // 2. `--print-update-config <outPath>` CLI flag handler verification
    let cli_out_path = tmp.join("cli-update-config.json");
    let args = vec![
        "--print-update-config".to_owned(),
        cli_out_path.display().to_string(),
    ];
    let stdout_text = manikin_app::handle_cli_flags(&args)
        .expect("flag recognized")
        .expect("print-update-config succeeded");
    let file_text = std::fs::read_to_string(&cli_out_path).expect("read written json");
    assert_eq!(stdout_text.trim(), file_text.trim());

    let parsed: serde_json::Value = serde_json::from_str(&file_text).expect("valid json");
    assert_eq!(
        parsed["feed_url"].as_str(),
        Some("https://api.github.com/repos/rinchan-hoshino/manikin/releases/latest")
    );
    assert_eq!(
        parsed["github_repository"].as_str(),
        Some("rinchan-hoshino/manikin")
    );
    assert!(
        !file_text.to_ascii_lowercase().contains("acv"),
        "CLI --print-update-config must contain zero acv references: {file_text}"
    );
    assert_eq!(parsed["source_kind"].as_str(), Some("github-releases"));
    assert_eq!(parsed["channel"].as_str(), Some("github"));

    // 3. Static manifest controller configuration derives trusted origin from feed URL
    let static_updater = AppUpdaterController::new(Some(tmp.clone()), Some("1.0.0".into()))
        .with_source_kind(
            manikin_core::updater::UpdateSourceKind::StaticManifest,
            "mirror",
        )
        .with_feed_url("https://updates.example.org/manikin/latest.json", false);
    let static_cfg = static_updater.build_update_config();
    assert_eq!(
        static_cfg.source_kind,
        manikin_core::updater::UpdateSourceKind::StaticManifest
    );
    assert_eq!(static_cfg.channel, "mirror");
    assert_eq!(
        static_cfg.allowed_download_prefixes,
        vec!["https://updates.example.org/".to_owned()]
    );

    let _ = std::fs::remove_dir_all(&tmp);
}

#[test]
fn group6_background_jobs_env_doctor_and_mkmb_v2_zip_import_roundtrip() {
    let tmp = make_temp_dir("g6_bg_jobs");
    let profile_path = tmp.join("workspace-profile.json");
    let bundle_zip = tmp.join("synthetic_kikyo.manikin.zip");

    // Pack a real `"MKMB"` v2 `.manikin.zip` bundle using ManikinBakedImporter.
    let synthetic = build_synthetic_avatar_scene("SyntheticKikyo");
    ManikinBakedImporter::pack_bundle_to_path(&synthetic, &bundle_zip, 23, true)
        .expect("pack synthetic MKMB v2 .manikin.zip");
    assert!(bundle_zip.is_file());

    // Part A: Deterministic synchronous helper (`run_command_blocking`) for EnvironmentDoctor.
    let mut cache = LivePreviewCompileCache::new();
    let cancel = AtomicBool::new(false);
    let doctor_events = BackgroundJobManager::run_command_blocking(
        1,
        JobCommand::RunEnvironmentDoctor {
            lang: ResolvedLanguage::En,
            unity_project_path: None,
            custom_unity_exe_path: None,
            custom_l4d2_root: None,
            custom_nekomdl_path: None,
            probe_addons_write: false,
        },
        &mut cache,
        &cancel,
    );
    assert!(doctor_events
        .iter()
        .any(|e| matches!(e, JobEvent::EnvironmentDoctorReady { report, .. } if report.checks.len() == 6)));

    // Part B: Real asynchronous `mpsc` roundtrip through `WorkbenchState`.
    let mut wb = WorkbenchState::new(Some(profile_path));
    wb.trigger_environment_scan();
    let deadline = Instant::now() + Duration::from_secs(10);
    while wb.env_report.is_none() && Instant::now() < deadline {
        wb.poll_events();
        std::thread::sleep(Duration::from_millis(10));
    }
    let env_report = wb
        .env_report
        .as_ref()
        .expect("async EnvironmentDoctor completed");
    assert_eq!(env_report.checks.len(), 6);

    // Import the synthetic `"MKMB"` v2 `.manikin.zip` asynchronously and verify scene + diagnostics + viewport.
    wb.trigger_import_avatar(bundle_zip.clone(), None, false);
    let deadline = Instant::now() + Duration::from_secs(10);
    while wb.loaded_scene.is_none() && Instant::now() < deadline {
        wb.poll_events();
        std::thread::sleep(Duration::from_millis(10));
    }
    assert!(!wb.is_busy);
    let loaded = wb.loaded_scene.as_ref().expect("MKMB v2 bundle imported");
    assert_eq!(loaded.name, "SyntheticKikyo");
    assert_eq!(loaded.bones.len(), 17);

    let inspect = wb.inspect_result.as_ref().expect("inspect_result populated");
    assert_eq!(inspect.total_triangles, 1);
    assert_eq!(inspect.matched_core_humanoid_bones, 17);

    let preflight = wb
        .preflight_report
        .as_ref()
        .expect("preflight diagnostics populated");
    assert!(!preflight.items.is_empty());
    assert!(wb.viewport.state.has_model());

    let _ = std::fs::remove_dir_all(&tmp);
}
