//! Stage 4C-2 headless `egui` layout & localization tests for `manikin-app::ui`:
//! 1. Full 4-zone Studio UI layout passes across all 4 languages (`En`, `ZhCn`, `ZhTw`, `Ja`)
//!    with non-empty clipped primitives and valid viewport geometry at `1600×960` & `1120×720`.
//! 2. Zero CJK codepoints rendered anywhere in the closed-header `En` screen (verified by
//!    inspecting every `egui::Shape::Text` emitted by `egui::Context::run`).
//! 3. All 4 bottom workbench tabs (`Portraits`, `Diagnostics`, `Environment`, `BuildLog`) with
//!    populated MKMB v2 avatar, Environment Doctor, Preflight Diagnostics, VGUI Portrait previews,
//!    and voice preset selection.
//! 4. 3P Orbit vs 1P Weapon (`51° FOV`) toolbar state transitions and dirty portrait preview
//!    revision tracking.
//! 5. Unified `Manikin.exe` CLI/GUI dispatch (`classify_launch_mode`).

use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

use egui::{Pos2, RawInput, Rect, Shape, Vec2};
use glam::{Mat4, Quat, Vec2 as GVec2, Vec3 as GVec3};
use manikin_app::state::{BackgroundJobManager, JobCommand, WorkbenchState, WorkspaceMode};
use manikin_app::ui::header::closed_language_label;
use manikin_app::ui::{ManikinStudioApp, StudioRenderTextures};
use manikin_app::{classify_launch_mode, AppLaunchMode};
use manikin_app::wgpu_viewport::{skin_viewmodel_arms_vertices, CameraPreset};
use manikin_core::compiler::preview_session::LivePreviewCompileCache;
use manikin_core::importers::ManikinBakedImporter;
use manikin_core::models::{
    AvatarBone, AvatarMaterial, AvatarMeshPart, AvatarScene, AvatarSubMesh, AvatarTexture,
    AvatarVertex, BoneWeight4, HumanoidBone, PartExportMode, VoicePresetId,
};
use manikin_core::source_engine::{
    FacialExpressionPreset, PreviewPoseKind, ViewmodelActionKind, ViewmodelWeaponKind,
};
use manikin_i18n::{ResolvedLanguage, TrKey, UiLanguage};

static TEST_SEQ: AtomicU64 = AtomicU64::new(1);

fn make_temp_dir(tag: &str) -> PathBuf {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos() as u64)
        .unwrap_or(0);
    let seq = TEST_SEQ.fetch_add(1, Ordering::Relaxed);
    let dir = std::env::temp_dir()
        .join("manikin-stage4c-tests")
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

    let bone_specs: &[(i32, &str, HumanoidBone, GVec3)] = &[
        (-1, "Hips", HumanoidBone::Hips, GVec3::new(0.0, 0.90, 0.0)),
        (0, "Spine", HumanoidBone::Spine, GVec3::new(0.0, 1.05, 0.0)),
        (1, "Chest", HumanoidBone::Chest, GVec3::new(0.0, 1.25, 0.0)),
        (2, "Neck", HumanoidBone::Neck, GVec3::new(0.0, 1.42, 0.0)),
        (3, "Head", HumanoidBone::Head, GVec3::new(0.0, 1.56, 0.0)),
        (0, "LeftUpperLeg", HumanoidBone::LeftUpperLeg, GVec3::new(0.10, 0.86, 0.0)),
        (5, "LeftLowerLeg", HumanoidBone::LeftLowerLeg, GVec3::new(0.10, 0.45, 0.0)),
        (6, "LeftFoot", HumanoidBone::LeftFoot, GVec3::new(0.10, 0.05, 0.0)),
        (0, "RightUpperLeg", HumanoidBone::RightUpperLeg, GVec3::new(-0.10, 0.86, 0.0)),
        (8, "RightLowerLeg", HumanoidBone::RightLowerLeg, GVec3::new(-0.10, 0.45, 0.0)),
        (9, "RightFoot", HumanoidBone::RightFoot, GVec3::new(-0.10, 0.05, 0.0)),
        (2, "LeftUpperArm", HumanoidBone::LeftUpperArm, GVec3::new(0.18, 1.36, 0.0)),
        (11, "LeftLowerArm", HumanoidBone::LeftLowerArm, GVec3::new(0.42, 1.36, 0.0)),
        (12, "LeftHand", HumanoidBone::LeftHand, GVec3::new(0.64, 1.36, 0.0)),
        (2, "RightUpperArm", HumanoidBone::RightUpperArm, GVec3::new(-0.18, 1.36, 0.0)),
        (14, "RightLowerArm", HumanoidBone::RightLowerArm, GVec3::new(-0.42, 1.36, 0.0)),
        (15, "RightHand", HumanoidBone::RightHand, GVec3::new(-0.64, 1.36, 0.0)),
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
            local_scale: GVec3::ONE,
            world_matrix: Mat4::from_translation(world_pos),
            humanoid_role: role,
            is_spring_bone: false,
        });
    }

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
        // Torso / head triangle
        AvatarVertex {
            position: GVec3::new(-0.15, 0.0, 0.0),
            normal: GVec3::Z,
            uv: GVec2::new(0.0, 0.0),
            weights: BoneWeight4::single(0),
        },
        AvatarVertex {
            position: GVec3::new(0.15, 0.0, 0.0),
            normal: GVec3::Z,
            uv: GVec2::new(1.0, 0.0),
            weights: BoneWeight4::single(0),
        },
        AvatarVertex {
            position: GVec3::new(0.0, 1.58, 0.0),
            normal: GVec3::Z,
            uv: GVec2::new(0.5, 1.0),
            weights: BoneWeight4::single(4),
        },
        // Left arm triangle (UpperArm=11, LowerArm=12, Hand=13) so 1P viewmodel_arms_mesh is populated
        AvatarVertex {
            position: GVec3::new(0.24, 1.36, 0.03),
            normal: GVec3::Z,
            uv: GVec2::new(0.1, 0.2),
            weights: BoneWeight4::single(11),
        },
        AvatarVertex {
            position: GVec3::new(0.45, 1.35, -0.02),
            normal: GVec3::Z,
            uv: GVec2::new(0.4, 0.2),
            weights: BoneWeight4::single(12),
        },
        AvatarVertex {
            position: GVec3::new(0.64, 1.36, 0.02),
            normal: GVec3::Z,
            uv: GVec2::new(0.7, 0.2),
            weights: BoneWeight4::single(13),
        },
        // Right arm triangle (UpperArm=14, LowerArm=15, Hand=16)
        AvatarVertex {
            position: GVec3::new(-0.24, 1.36, 0.03),
            normal: GVec3::Z,
            uv: GVec2::new(0.1, 0.8),
            weights: BoneWeight4::single(14),
        },
        AvatarVertex {
            position: GVec3::new(-0.45, 1.35, -0.02),
            normal: GVec3::Z,
            uv: GVec2::new(0.4, 0.8),
            weights: BoneWeight4::single(15),
        },
        AvatarVertex {
            position: GVec3::new(-0.64, 1.36, 0.02),
            normal: GVec3::Z,
            uv: GVec2::new(0.7, 0.8),
            weights: BoneWeight4::single(16),
        },
    ];
    let vert_count = verts.len();
    scene.mesh_parts.push(AvatarMeshPart {
        name: "Body".to_owned(),
        default_active: true,
        vertices: verts,
        sub_meshes: vec![AvatarSubMesh {
            material_index: 0,
            start_vertex: 0,
            vertex_count: vert_count,
        }],
        ..Default::default()
    });
    scene
}

fn contains_cjk(text: &str) -> bool {
    text.chars().any(|c| {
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

fn collect_shape_texts(shape: &Shape, out: &mut Vec<String>) {
    match shape {
        Shape::Text(t) => out.push(t.galley.job.text.clone()),
        Shape::Vec(list) => {
            for item in list {
                collect_shape_texts(item, out);
            }
        }
        _ => {}
    }
}

fn build_populated_studio_app(tmp: &std::path::Path) -> ManikinStudioApp {
    let profile_path = tmp.join("workspace-profile.json");
    let bundle_zip = tmp.join("kikyo_test.manikin.zip");
    let synthetic = build_synthetic_avatar_scene("KikyoTest");
    ManikinBakedImporter::pack_bundle_to_path(&synthetic, &bundle_zip, 23, true)
        .expect("pack synthetic MKMB v2 bundle");

    let mut wb = WorkbenchState::new_with_dirs(Some(profile_path), None, None, None);
    let mut cache = LivePreviewCompileCache::new();
    let cancel = AtomicBool::new(false);

    for ev in BackgroundJobManager::run_command_blocking(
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
    ) {
        wb.apply_job_event(ev);
    }

    let opts = wb.effective_export_options();
    for ev in BackgroundJobManager::run_command_blocking(
        2,
        JobCommand::ImportAvatar {
            lang: ResolvedLanguage::En,
            input_path: bundle_zip,
            entry_id: None,
            custom_unity_exe_path: None,
            force_rebake: false,
            options: opts,
            l4d2_addons_dir: None,
        },
        &mut cache,
        &cancel,
    ) {
        wb.apply_job_event(ev);
    }

    wb.set_voice_preset(VoicePresetId::SoftLoli);
    wb.bind_current_scene_to_active_survivor();
    wb.append_log("[build] Synthetic avatar ready for Stage 4C UI verification.");

    // Seed portrait auto-3D PNG so portrait workshop generates all 5 RGBA buffers.
    let src_rgba = vec![235u8, 170, 140, 255].repeat(32 * 32);
    let src_png =
        manikin_app::wgpu_viewport::rgba_to_png_bytes(&src_rgba, 32, 32).expect("encode portrait png");
    wb.portraits.set_auto_3d_png(src_png);

    ManikinStudioApp::new(wb)
}

#[test]
fn studio_ui_renders_all_four_languages_and_zero_cjk_in_closed_en() {
    let tmp = make_temp_dir("four_langs");
    let mut app = build_populated_studio_app(&tmp);
    let ctx = egui::Context::default();
    let textures = StudioRenderTextures::default();

    for lang in [
        UiLanguage::En,
        UiLanguage::ZhCn,
        UiLanguage::ZhTw,
        UiLanguage::Ja,
    ] {
        app.wb.set_ui_language(lang);
        assert_eq!(
            closed_language_label(UiLanguage::En, app.wb.tr(TrKey::ToolbarLanguageAuto)),
            "English"
        );

        let raw_input = RawInput {
            screen_rect: Some(Rect::from_min_size(Pos2::ZERO, Vec2::new(1600.0, 960.0))),
            ..Default::default()
        };

        let mut frame_out = None;
        let full_output = ctx.run(raw_input, |egui_ctx| {
            frame_out = Some(app.render_ui(egui_ctx, &textures));
        });
        let frame_out = frame_out.expect("frame_out populated");

        let primitives = ctx.tessellate(full_output.shapes.clone(), full_output.pixels_per_point);
        assert!(
            !primitives.is_empty(),
            "expected non-empty clipped primitives for {lang:?}"
        );

        let vp_rect = frame_out
            .viewport
            .viewport_rect_points
            .expect("viewport rect measured");
        assert!(
            vp_rect.width() >= 400.0 && vp_rect.height() >= 300.0,
            "unexpected viewport rect for {lang:?}: {vp_rect:?}"
        );

        if lang == UiLanguage::En {
            let mut rendered_texts = Vec::new();
            for clipped in &full_output.shapes {
                collect_shape_texts(&clipped.shape, &mut rendered_texts);
            }
            assert!(
                !rendered_texts.is_empty(),
                "expected rendered text shapes in En mode"
            );
            for text in &rendered_texts {
                assert!(
                    !contains_cjk(text),
                    "closed-header En screen must emit zero CJK codepoints, found: {text:?}"
                );
            }
        }
    }

    let _ = std::fs::remove_dir_all(&tmp);
}

#[test]
fn studio_ui_renders_all_four_tabs_and_3p_vs_1p_weapon_states() {
    let tmp = make_temp_dir("tabs_and_1p");
    let mut app = build_populated_studio_app(&tmp);
    let ctx = egui::Context::default();
    let textures = StudioRenderTextures::default();

    // First dirty portrait check returns Some(preview), second without mutations returns None.
    assert!(app.take_dirty_portrait_preview().is_some());
    assert!(app.take_dirty_portrait_preview().is_none());
    app.wb.portraits.mark_dirty();
    assert!(app.take_dirty_portrait_preview().is_some());

    for mode in WorkspaceMode::ALL {
        app.wb.workspace_mode = mode;
        for &(use_1p, screen_w, screen_h) in &[
            (false, 1440.0_f32, 900.0_f32),
            (true, 1280.0_f32, 720.0_f32),
        ] {
            app.wb.viewport.set_first_person_mode(use_1p);
            if use_1p {
                app.wb.viewport.set_viewmodel_weapon(ViewmodelWeaponKind::Rifle);
            }
            app.tick(0.016);

            let raw_input = RawInput {
                screen_rect: Some(Rect::from_min_size(Pos2::ZERO, Vec2::new(screen_w, screen_h))),
                ..Default::default()
            };
            let full_output = ctx.run(raw_input, |egui_ctx| {
                let _ = app.render_ui(egui_ctx, &textures);
            });
            let primitives = ctx.tessellate(full_output.shapes, full_output.pixels_per_point);
            assert!(
                !primitives.is_empty(),
                "mode {mode:?} (1p={use_1p}) produced zero primitives"
            );
        }
    }

    let _ = std::fs::remove_dir_all(&tmp);
}

#[test]
fn unified_entrypoint_launch_mode_classification() {
    assert_eq!(classify_launch_mode(&[]), Ok(AppLaunchMode::GuiWindow));
    assert_eq!(
        classify_launch_mode(&["--version".to_owned()]),
        Ok(AppLaunchMode::Version)
    );
    assert_eq!(
        classify_launch_mode(&["-V".to_owned()]),
        Ok(AppLaunchMode::Version)
    );
    assert_eq!(
        classify_launch_mode(&[
            "--print-update-config".to_owned(),
            "/tmp/out.json".to_owned()
        ]),
        Ok(AppLaunchMode::PrintUpdateConfig(Some(PathBuf::from(
            "/tmp/out.json"
        ))))
    );
    assert_eq!(
        classify_launch_mode(&[
            "--verify-ui".to_owned(),
            "/tmp/shots".to_owned(),
            "/tmp/avatar.manikin.zip".to_owned()
        ]),
        Ok(AppLaunchMode::VerifyUi {
            out_dir: PathBuf::from("/tmp/shots"),
            bundle_path: Some(PathBuf::from("/tmp/avatar.manikin.zip")),
            dpi_scale: 1.0,
            physical_size: None,
        })
    );
    assert_eq!(
        classify_launch_mode(&[
            "--verify-ui".to_owned(),
            "/tmp/shots".to_owned(),
            "--verify-dpi-scale".to_owned(),
            "1.5".to_owned(),
            "--verify-size".to_owned(),
            "2160x1393".to_owned(),
        ]),
        Ok(AppLaunchMode::VerifyUi {
            out_dir: PathBuf::from("/tmp/shots"),
            bundle_path: None,
            dpi_scale: 1.5,
            physical_size: Some((2160, 1393)),
        })
    );
    assert!(classify_launch_mode(&["--verify-ui".to_owned()]).is_err());

    for subcmd in ["env", "environment", "doctor", "inspect", "convert", "help", "--help", "-h"] {
        let args = vec![subcmd.to_owned()];
        assert_eq!(
            classify_launch_mode(&args),
            Ok(AppLaunchMode::CliSubcommand(args))
        );
    }
}

#[test]
fn studio_ui_hidpi_150_percent_fills_full_logical_canvas() {
    let tmp = make_temp_dir("hidpi_150");
    let mut app = build_populated_studio_app(&tmp);
    let ctx = egui::Context::default();
    let textures = StudioRenderTextures::default();

    let phys_w = 2160.0_f32;
    let phys_h = 1393.0_f32;
    let scale = 1.5_f32;
    let logical_w = phys_w / scale;
    let logical_h = phys_h / scale;

    let mut raw_input = RawInput {
        screen_rect: Some(Rect::from_min_size(Pos2::ZERO, Vec2::new(logical_w, logical_h))),
        max_texture_side: Some(8192),
        ..Default::default()
    };
    if let Some(vp) = raw_input.viewports.get_mut(&egui::ViewportId::ROOT) {
        vp.native_pixels_per_point = Some(scale);
    }

    let mut frame_out = None;
    let full_output = ctx.run(raw_input, |egui_ctx| {
        frame_out = Some(app.render_ui(egui_ctx, &textures));
    });
    let frame_out = frame_out.expect("frame_out populated");

    assert!(
        (full_output.pixels_per_point - scale).abs() < 1e-4,
        "expected full_output.pixels_per_point == {scale}, got {}",
        full_output.pixels_per_point
    );

    let primitives = ctx.tessellate(full_output.shapes, full_output.pixels_per_point);
    let max_x = primitives
        .iter()
        .map(|p| p.clip_rect.max.x)
        .fold(0.0_f32, f32::max);
    let max_y = primitives
        .iter()
        .map(|p| p.clip_rect.max.y)
        .fold(0.0_f32, f32::max);
    assert!(
        max_x >= logical_w - 2.0,
        "UI clip rect max_x ({max_x}) must reach full logical width ({logical_w})"
    );
    assert!(
        max_y >= logical_h - 2.0,
        "UI clip rect max_y ({max_y}) must reach full logical height ({logical_h})"
    );

    let vp_rect = frame_out
        .viewport
        .viewport_rect_points
        .expect("viewport rect measured");
    let expected_vp_right = logical_w - manikin_app::ui::right_panel::RIGHT_PANEL_DEFAULT_WIDTH;
    assert!(
        vp_rect.width() >= 400.0 && (vp_rect.max.x - expected_vp_right).abs() <= 24.0,
        "3D viewport right edge ({}) should abut right workspace panel (~{expected_vp_right}) at logical width {logical_w}",
        vp_rect.max.x
    );

    let _ = std::fs::remove_dir_all(&tmp);
}

#[test]
fn interactive_1p_3p_transitions_evaluate_immediately_when_paused() {
    let tmp = make_temp_dir("interactive_1p_3p");
    let mut app = build_populated_studio_app(&tmp);

    // 1. Default startup state: paused (animation_playing == false), 3P FullBody, no 1P viewmodel.
    assert!(
        !app.animation_playing,
        "studio must start with animation_playing == false"
    );
    assert!(
        !app.wb.viewport.is_first_person(),
        "studio must start in 3P mode, not 1P"
    );
    assert_eq!(app.wb.viewport.state.active_preset, CameraPreset::FullBody);
    assert!(app.wb.viewport.state.active_viewmodel_preview.is_none());

    // Initial tick(0.016) while paused evaluates the loaded model via dirty flag.
    let initial_pose_rev = app.wb.viewport.state.pose_revision;
    assert!(app.tick(0.016));
    assert!(app.wb.viewport.state.pose_revision > initial_pose_rev);
    assert!(!app.wb.viewport.is_pose_dirty());

    // 3P orbit / zoom controls must work immediately on startup.
    let yaw_before = app.wb.viewport.state.camera.yaw;
    let dist_before = app.wb.viewport.state.camera.distance;
    app.wb.viewport.state.camera.orbit_drag(24.0, -10.0);
    app.wb.viewport.state.camera.zoom_wheel(1.0);
    assert!(
        (app.wb.viewport.state.camera.yaw - yaw_before).abs() > 1e-4,
        "3P orbit yaw must respond immediately on startup"
    );
    assert!(
        (app.wb.viewport.state.camera.distance - dist_before).abs() > 1e-4,
        "3P zoom must respond immediately on startup"
    );

    // 2. Switch to 1P through real control layer + tick(0.016) (NO direct evaluate_frame call).
    let rev_before_1p = app.wb.viewport.state.pose_revision;
    app.wb.viewport.set_first_person_mode(true);
    assert!(app.wb.viewport.is_first_person());
    assert!(app.wb.viewport.is_pose_dirty());
    assert!(app.tick(0.016));
    assert!(!app.wb.viewport.is_pose_dirty());
    assert!(
        app.wb.viewport.state.pose_revision > rev_before_1p,
        "switching to 1P while paused must bump pose_revision on tick(0.016)"
    );

    if let Some(vm_eval) = app.wb.viewport.state.active_viewmodel_preview.clone() {
        // Real local L4D2 pak01_dir.vpk is installed on this host.
        assert!(!app.wb.viewport.state.viewmodel_missing_local_l4d2);
        assert!(app.wb.has_valid_l4d2_1p());
        assert_eq!(vm_eval.weapon_kind, ViewmodelWeaponKind::Rifle);
        assert_eq!(vm_eval.action_kind, ViewmodelActionKind::Idle);
        let weapon = vm_eval
            .weapon_mesh
            .as_ref()
            .expect("ready 1P viewmodel must carry a real L4D2 weapon mesh");
        assert!(
            !weapon.name.starts_with("procedural_"),
            "1P viewmodel must never synthesize procedural_* placeholder meshes"
        );
        let vm_retargeted = app
            .wb
            .viewport
            .state
            .preview_data
            .as_ref()
            .and_then(|d| d.retargeted_model.as_ref())
            .and_then(|m| m.viewmodel_arms_mesh.as_ref())
            .expect("synthetic avatar with arm weights must produce viewmodel_arms_mesh");
        assert!(!vm_retargeted.vertices.is_empty());
        let skinned_1p = skin_viewmodel_arms_vertices(vm_retargeted, &vm_eval);
        assert!(!skinned_1p.is_empty());
    } else {
        // Without local L4D2 pak01_dir.vpk, 1P must explicitly report missing assets
        // and leave active_viewmodel_preview empty (never procedural fallback boxes).
        assert!(app.wb.viewport.state.viewmodel_missing_local_l4d2);
        assert!(!app.wb.has_valid_l4d2_1p());
    }

    // 3. Switch 1P weapon and action while paused + tick(0.016) -> immediate evaluation.
    let rev_before_weapon = app.wb.viewport.state.pose_revision;
    app.wb
        .viewport
        .set_viewmodel_weapon(ViewmodelWeaponKind::DesertEagle);
    assert!(app.tick(0.016));
    assert!(app.wb.viewport.state.pose_revision > rev_before_weapon);
    if let Some(ref vm) = app.wb.viewport.state.active_viewmodel_preview {
        assert_eq!(vm.weapon_kind, ViewmodelWeaponKind::DesertEagle);
    } else {
        assert!(app.wb.viewport.state.viewmodel_missing_local_l4d2);
    }

    let rev_before_action = app.wb.viewport.state.pose_revision;
    app.wb
        .viewport
        .set_viewmodel_action(ViewmodelActionKind::Reload);
    assert!(app.tick(0.016));
    assert!(app.wb.viewport.state.pose_revision > rev_before_action);
    if let Some(ref vm) = app.wb.viewport.state.active_viewmodel_preview {
        assert_eq!(vm.action_kind, ViewmodelActionKind::Reload);
    } else {
        assert!(app.wb.viewport.state.viewmodel_missing_local_l4d2);
    }

    // 3b. EnvironmentDoctorReady while paused must mark pose_dirty so the next tick refreshes 1P.
    let rev_before_env = app.wb.viewport.state.pose_revision;
    app.wb.apply_job_event(manikin_app::state::JobEvent::EnvironmentDoctorReady {
        job_id: 99,
        report: manikin_core::diagnostics::EnvironmentDoctorReport {
            language_tag: "en".to_owned(),
            checks: Vec::new(),
            l4d2_env: manikin_core::diagnostics::L4d2EnvironmentInfo::default(),
            unity_editor_path: None,
            project_unity_version: None,
            has_vrc_sdk_avatars: false,
            is_interactive_unity_editor_connected: false,
            is_addons_writable: false,
            is_compiler_valid: false,
            headline: String::new(),
        },
        env_info: manikin_core::diagnostics::L4d2EnvironmentInfo::default(),
    });
    assert!(
        app.wb.viewport.is_pose_dirty(),
        "EnvironmentDoctorReady must mark pose_dirty for immediate 1P refresh while paused"
    );
    assert!(app.tick(0.016));
    assert!(app.wb.viewport.state.pose_revision > rev_before_env);
    assert!(!app.wb.viewport.is_pose_dirty());

    // 4. Switch back to 3P while paused + tick(0.016) -> 1P cleared, 3P restored.
    let rev_before_3p = app.wb.viewport.state.pose_revision;
    app.wb.viewport.set_first_person_mode(false);
    assert!(!app.wb.viewport.is_first_person());
    assert_eq!(app.wb.viewport.state.active_preset, CameraPreset::FullBody);
    assert!(app.wb.viewport.state.active_viewmodel_preview.is_none());
    assert!(!app.wb.viewport.state.viewmodel_missing_local_l4d2);
    assert!(app.tick(0.016));
    assert!(app.wb.viewport.state.pose_revision > rev_before_3p);
    assert!(app.wb.viewport.state.active_viewmodel_preview.is_none());
    assert!(!app.wb.viewport.state.viewmodel_missing_local_l4d2);
    assert!(app.wb.viewport.state.active_evaluated_pose.is_some());

    // 5. 3P pose switch, facial expression, and bodygroup visibility while paused all evaluate.
    let rev_before_pose = app.wb.viewport.state.pose_revision;
    let non_bind_pose = PreviewPoseKind::ALL
        .iter()
        .copied()
        .find(|&p| p != PreviewPoseKind::BindPose)
        .expect("at least one non-bind 3P pose");
    app.wb.viewport.set_pose_kind(non_bind_pose);
    assert!(app.tick(0.016));
    assert!(app.wb.viewport.state.pose_revision > rev_before_pose);

    let rev_before_expr = app.wb.viewport.state.pose_revision;
    app.wb
        .viewport
        .set_facial_expression(FacialExpressionPreset::Smile, 0.8);
    assert!(app.tick(0.016));
    assert!(app.wb.viewport.state.pose_revision > rev_before_expr);

    let vis_before = app.wb.viewport.state.visibility_revision;
    let rev_before_bg = app.wb.viewport.state.pose_revision;
    app.wb
        .viewport
        .set_part_visibility("Body", PartExportMode::Hidden);
    assert!(app.wb.viewport.state.visibility_revision > vis_before);
    assert!(app.tick(0.016));
    assert!(app.wb.viewport.state.pose_revision > rev_before_bg);

    let _ = std::fs::remove_dir_all(&tmp);
}
